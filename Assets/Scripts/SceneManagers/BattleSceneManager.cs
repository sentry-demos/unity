using System;
using System.Runtime.InteropServices;
using Sentry.Unity;
using UnityEngine;
using UnityEngine.InputSystem;

public class BattleSceneManager : MonoBehaviour
{
    [Header("Game Properties")]
    [SerializeField]
    [Tooltip("Designer-tunable numbers for this battle: spawn rates, ramps, formation, milestones")]
    private BattleTuning _tuning;

    [SerializeField]
    [Tooltip("The current level")]
    private int _currentLevel = 0;

    [SerializeField]
    [Tooltip("Starting XP")]
    private float _xp = 0;

    [SerializeField]
    [Tooltip("The level up UI prefab to spawn")]
    private GameObject _levelUpUI;

    [SerializeField]
    [Tooltip("The parent UI element containing the active pickups")]
    private ActivePickupsUI _activePickupsUI;

    [SerializeField]
    [Tooltip("The HUD for this scene")]
    private HUD _hud;

    [Header("Components")]
    [SerializeField]
    [Tooltip("Spawns enemies; driven from this manager's Update")]
    private EnemySpawner _enemySpawner;

    [SerializeField]
    [Tooltip("Spawns pickups; driven from this manager's Update")]
    private PickupSpawner _pickupSpawner;

    [SerializeField]
    [Tooltip("Background music, started and stopped with the game state")]
    private BattleAudioManager _audio;

    private DemoConfiguration _demoConfig;

    // the player's accumulated score so far
    private int _score = 0;

    public int GetScore() => _score;


    private LevelProgression _progression;
    private DifficultyCurve _difficulty;
    private SpawnDirector _spawnDirector;
    private BattleMetrics _metrics;

    private enum GameState
    {
        Playing,
        GameOver,
        Paused
    }

    public bool IsPlaying => _gameState == GameState.Playing;

    private GameState _gameState;

    private float _gameStartTime;
    private bool _isDeathEnemyPresent = false;

    // Intentional crash: enter the d-pad sequence Up Up Down Down Left Right Left Right in
    // order. A wrong direction or a pause longer than CrashSeqTimeout resets progress.
    // Deliberately obscure so it can't be hit by accident; routes through the same crash
    // path as CrashOnGameOver (SaveScoreToDisk) for the same clean, named native frame.
    private const float CrashSeqTimeout = 2f;
    private InputAction _crashSeqUp;
    private InputAction _crashSeqDown;
    private InputAction _crashSeqLeft;
    private InputAction _crashSeqRight;
    // Direction codes: 0 = Up, 1 = Down, 2 = Left, 3 = Right
    private static readonly int[] CrashSequence = { 0, 0, 1, 1, 2, 3, 2, 3 };
    private int _crashSeqIndex = 0;
    private float _crashSeqLastInputTime = 0f;

    private void Awake()
    {
        _demoConfig = DemoConfiguration.Load();

        if (_tuning == null)
        {
            // Every spawn rule reads from this, so there is no sensible partial behaviour to
            // fall back to. Fail here rather than as a NullReferenceException mid-run.
            Debug.LogError(
                $"{nameof(BattleSceneManager)} on '{name}' has no {nameof(BattleTuning)} "
                    + "assigned. Assign the BattleTuning asset in the inspector.",
                this
            );
            enabled = false;
            return;
        }

        _progression = new LevelProgression(_tuning.LevelMilestones, _currentLevel, _xp);
        _difficulty = new DifficultyCurve(DifficultyCurve.Settings.From(_tuning));
        _spawnDirector = new SpawnDirector();
        _metrics = new BattleMetrics();
        _enemySpawner.Initialize(_difficulty, new WaveFormation(_tuning));

        InputSystem.actions.FindActionMap("Player").Enable();
        InputSystem.actions.FindActionMap("UI").Disable();
    }

    // Start is called before the first frame update
    private void Start()
    {
        _gameState = GameState.Playing;
        Time.timeScale = 1; // in case time scale was set to 0 (e.g. on death)

        _hud.SetXp(_progression.XpProgress);

        _spawnDirector.Start(Time.time);
        _gameStartTime = Time.time;

        _metrics.RunStarted(Time.time, _progression.CurrentLevel);

        _hud.SetCurrentLevel(_progression.CurrentLevel);

        // The actual crash is fired from Update() once the d-pad crash sequence is entered
        // (see CrashSequence / CheckForceCrash). Missing actions just disable the trigger.
        _crashSeqUp = InputSystem.actions.FindAction("CrashSeqUp");
        _crashSeqDown = InputSystem.actions.FindAction("CrashSeqDown");
        _crashSeqLeft = InputSystem.actions.FindAction("CrashSeqLeft");
        _crashSeqRight = InputSystem.actions.FindAction("CrashSeqRight");
        _crashSeqIndex = 0;
    }

    // Intentional crash trigger. Fires only after the exact d-pad sequence Up Up Down Down
    // Left Right Left Right is entered in order (a wrong direction or a pause > CrashSeqTimeout
    // resets), so it can't be hit by accident. NOTE: like CrashOnGameOver, this only crashes in
    // a player build; in the Editor SaveScoreToDisk just logs.
    private void CheckForceCrash()
    {
        var pressed = -1;
        var pressedCount = 0;
        if (_crashSeqUp != null && _crashSeqUp.WasPressedThisFrame())
        { pressed = 0; pressedCount++; }
        if (_crashSeqDown != null && _crashSeqDown.WasPressedThisFrame())
        { pressed = 1; pressedCount++; }
        if (_crashSeqLeft != null && _crashSeqLeft.WasPressedThisFrame())
        { pressed = 2; pressedCount++; }
        if (_crashSeqRight != null && _crashSeqRight.WasPressedThisFrame())
        { pressed = 3; pressedCount++; }

        if (pressedCount == 0)
        {
            return;
        }

        // More than one direction in the same frame (e.g. a diagonal) - treat as a miss and
        // start over.
        if (pressedCount > 1)
        {
            _crashSeqIndex = 0;
            return;
        }

        // Reset progress if the player paused too long since the last input.
        if (Time.unscaledTime - _crashSeqLastInputTime > CrashSeqTimeout)
        {
            _crashSeqIndex = 0;
        }
        _crashSeqLastInputTime = Time.unscaledTime;

        if (pressed == CrashSequence[_crashSeqIndex])
        {
            _crashSeqIndex++;
            if (_crashSeqIndex >= CrashSequence.Length)
            {
                Debug.Log("ForceCrash triggered via d-pad sequence.");
                _crashSeqIndex = 0;
                SaveScoreToDisk();
            }
        }
        else
        {
            // Wrong direction: reset, but let this press start a fresh attempt if it happens
            // to be the first input of the sequence.
            _crashSeqIndex = (pressed == CrashSequence[0]) ? 1 : 0;
        }
    }

    // GameEvents is static, so subscriptions outlive the scene. "Try Again" reloads
    // BattleScene, and subscribing in Start() without ever unsubscribing left the previous
    // instance registered -- score, XP and pickups all counted once per attempt made.
    private void OnEnable()
    {
        GameEvents.EnemyDestroyed += OnEnemyDestroyed;
        GameEvents.PickupGrabbed += OnPickupGrabbed;
        GameEvents.PlayerDeath += OnPlayerDeath;
        GameEvents.XpEarned += OnXpEarned;
        GameEvents.TryAgain += OnTryAgain;
        GameEvents.Quit += OnQuit;
    }

    private void OnDisable()
    {
        GameEvents.EnemyDestroyed -= OnEnemyDestroyed;
        GameEvents.PickupGrabbed -= OnPickupGrabbed;
        GameEvents.PlayerDeath -= OnPlayerDeath;
        GameEvents.XpEarned -= OnXpEarned;
        GameEvents.TryAgain -= OnTryAgain;
        GameEvents.Quit -= OnQuit;
    }

    private void OnPickupGrabbed(PickupCollected pickup)
    {
        SetScore(_score + pickup.ScoreValue);

        // active effects get denoted in the UI
        if (pickup.EffectDuration > 0)
        {
            _activePickupsUI.Add(pickup.Icon, pickup.EffectDuration);
        }
    }

    private void OnXpEarned(int xp)
    {
        GameMetrics.RecordXpEarned(xp);

        _progression.AddXp(xp);
        _hud.SetXp(_progression.XpProgress);

        // xp picked up also adds to score
        // this is important late game -- even if xp doesn't help you level up,
        // at least it adds to score
        AddScore(xp);
    }

    private void OnQuit()
    {
        _metrics.RunEnded("quit", Time.time, _score, _progression.CurrentLevel);

        Application.Quit();
    }

    private void OnTryAgain()
    {
        // reload this scene
        UnityEngine.SceneManagement.SceneManager.LoadScene(
            "BattleScene",
            UnityEngine.SceneManagement.LoadSceneMode.Single
        );
    }

    private void OnEnemyDestroyed(int scoreValue)
    {
        SetScore(_score + scoreValue);
    }

    /// <summary>
    /// Hands control to the player or to the menus. Setting timeScale to 0 stops every
    /// time-based operation, which is what actually freezes the game.
    /// </summary>
    private void SetPlayerInControl(bool playerInControl)
    {
        var playerMap = InputSystem.actions.FindActionMap("Player");
        var uiMap = InputSystem.actions.FindActionMap("UI");

        Time.timeScale = playerInControl ? 1 : 0;

        if (playerInControl)
        {
            playerMap.Enable();
            uiMap.Disable();
            _audio.PlayMusic();
        }
        else
        {
            playerMap.Disable();
            uiMap.Enable();
            _audio.StopMusic();
        }
    }

    public void PauseGame()
    {
        _gameState = GameState.Paused;
        SetPlayerInControl(false);

        _hud.ShowPause();
    }

    public void UnpauseGame()
    {
        _gameState = GameState.Playing;
        SetPlayerInControl(true);

        _hud.HidePause();
    }

    private void OnPlayerDeath()
    {
        _gameState = GameState.GameOver;
        SetPlayerInControl(false);

        _hud.ShowGameOver();

        _metrics.RunEnded("death", Time.time, _score, _progression.CurrentLevel);

        if (_demoConfig != null && _demoConfig.CrashOnGameOver)
        {
            Debug.Log("Saving score to disk.");
            SaveScoreToDisk();
        }
    }

    // INTENTIONAL: save_score_to_disk crashes on purpose, to demo native crash capture.
    // Gated on DemoConfiguration.CrashOnGameOver. See CONTRIBUTING.md.
    private void SaveScoreToDisk()
    {
        // Emitted and flushed before the process goes away, so the metric arrives even
        // though nothing after the native call ever runs.
        GameMetrics.Count(GameMetrics.RunCrashPathEntered, 1);
        SentrySdk.Flush(TimeSpan.FromSeconds(2));

#if !UNITY_EDITOR
        Debug.Log("Calling into Native Save Utils.");

        // The log lines below are mirrored in .github/scripts/lib/DemoRun.psm1: they are how
        // the demo run tells a real crash from one the process survived.
        try
        {
            Debug.Log("Attempting save_score_to_disk...");
            save_score_to_disk(_score);
            Debug.Log("save_score_to_disk completed without crash - this should not happen!");
        }
        catch (System.Exception e)
        {
            Debug.Log("save_score_to_disk threw exception: " + e.Message);
        }

        Debug.Log("ForceCrash also failed - this should not be reached!");
#else
        Debug.Log("If this was not the Editor, the score would be saved 'natively'.");
#endif
    }

    // NativeSaver.c
    [DllImport("__Internal")]
    private static extern void save_score_to_disk(int score);

    private void SetScore(int score)
    {
        _score = score;
        _hud.SetScore(_score);
    }

    private void AddScore(int score)
    {
        SetScore(_score + score);
    }

    // _currentLevel and _xp are the inspector-set starting values; LevelProgression owns
    // both once Awake has handed them over.
    public int GetCurrentLevel() => _progression.CurrentLevel;

    // PlayerInput wires its UnityEvents to started, performed *and* canceled, so this runs
    // three times per press unless it filters. That matters here because pausing disables the
    // Player map, which cancels the very action being handled and would toggle straight back.
    public void OnPause(InputAction.CallbackContext context)
    {
        if (!context.performed)
        {
            return;
        }

        // Don't allow pausing if the level up UI is active (it already pauses the game)
        if (_levelUpUI.activeSelf)
        {
            return;
        }

        if (_gameState == GameState.Playing)
        {
            PauseGame();
        }
        else if (_gameState == GameState.Paused)
        {
            UnpauseGame();
        }
    }

    // Update is called once per frame
    private void Update()
    {
        // Checked before the playing-state gate so the crash demo also works while paused or
        // on the game-over screen.
        CheckForceCrash();

        if (_gameState != GameState.Playing)
        {
            return;
        }

        var now = Time.time;
        var level = _progression.CurrentLevel;

        _metrics.Tick(
            now,
            Time.unscaledDeltaTime,
            _enemySpawner.EnemiesAlive,
            _pickupSpawner.OnScreen
        );

        if (_demoConfig != null && _demoConfig.HangOnLevelUp)
        {
            // INTENTIONAL: the slowdown during a wave, see EnemyRouter.
            _enemySpawner.CheckStaleRoutes();
        }

        if (!_isDeathEnemyPresent && (now - _gameStartTime > _tuning.DeathAppearanceTime))
        {
            _isDeathEnemyPresent = true;
            _enemySpawner.SpawnDeath();
            _metrics.DeathEnemySpawned(now);

            // the death enemy resets the clock, so waves double again ahead of the next one
            _gameStartTime = now;
        }

        if (_spawnDirector.ShouldSpawnEnemy(now, _difficulty.EnemySpawnRate))
        {
            _enemySpawner.SpawnRandomWave(level);
        }

        if (
            _spawnDirector.ShouldSpawnWave(
                now,
                _difficulty.LinearHeadSpawnRate,
                _difficulty.AreLinearHeadWavesUnlocked(level)
            )
        )
        {
            _enemySpawner.SpawnLinearWave(
                _difficulty.WaveSize(level),
                _difficulty.IsDoubleWave(now - _gameStartTime)
            );
        }

        if (_spawnDirector.ShouldRampUpSpawnRate(now, _tuning.SpawnRampUpInterval))
        {
            _difficulty.RampUpSpawnRates();
            _metrics.DifficultyRamped(_difficulty.EnemySpawnRate, _difficulty.LinearHeadSpawnRate);
        }

        if (_spawnDirector.ShouldRampUpHitPoints(now, _tuning.HpRampUpInterval))
        {
            _difficulty.RampUpHitPoints();
            _metrics.HitPointsRamped(_difficulty.EnemyHitPointModifier);

            Debug.Log("Enemy HP modifier is now " + _difficulty.EnemyHitPointModifier);
        }

        if (
            _spawnDirector.ShouldSpawnPickup(
                now,
                _tuning.PickupSpawnRate,
                _pickupSpawner.OnScreen,
                _tuning.MaxPickupsOnScreen
            )
        )
        {
            _pickupSpawner.Spawn();
        }

        if (_progression.TryLevelUp())
        {
            Debug.Log("GameManager.Update: Level Up!");

            _metrics.LevelUp(_progression.CurrentLevel, now);

            _hud.SetCurrentLevel(_progression.CurrentLevel);

            // reset xp bar to 0 after leveling up
            _hud.SetXp(0);

            if (_demoConfig != null && _demoConfig.HangOnLevelUp)
            {
                // INTENTIONAL: the app hang, see EnemyRouter.
                _enemySpawner.RerouteEnemies();
            }

            _levelUpUI.SetActive(true);
        }
    }
}
