using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// INTENTIONAL: the slowdown and the app hang this demo exists to show off.
/// </summary>
/// <remarks>
/// <para>
/// Enemies route to the player across a grid laid over the spawn area, and the routes are
/// cached until the next level up. Three mistakes a real game makes give the run its shape:
/// </para>
/// <list type="bullet">
/// <item>During a wave, an enemy with no cached route plans one every frame and never stores
/// it. Each new spawn adds a route search to every frame, so the frame rate sags as the wave
/// goes on.</item>
/// <item>At level up, the router rebuilds everything: it samples the obstacles, plans a route
/// for every enemy and ranks them by threat. Each stage is an anytime job that does its work
/// once, then keeps refining until its time budget runs out. The budgets were meant for a
/// worker thread, but the rebuild runs on the main thread, so the game freezes for all of
/// them: just past the 5 s app-hang timeout, on any machine.</item>
/// <item>After the rebuild, every enemy alive has a cached route and the game runs smoothly,
/// until new spawns pile up again.</item>
/// </list>
/// <para>
/// Gated on <see cref="DemoConfiguration.HangOnLevelUp"/>, so Sentry's app-hang tracking has
/// something to catch. The routes go nowhere: the hang is the point. See CONTRIBUTING.md.
/// </para>
/// </remarks>
public static class EnemyRouter
{
    // Cells per side of the routing grid.
    private const int GridSide = 48;

    private const float DiagonalCost = 1.41421356f;

    // Points sampled along each line-of-sight check.
    private const int LineOfSightSteps = 64;

    // How far from the player the approach points of the route stage lie.
    private const float ApproachRadius = 1.5f;

    private const float GoldenAngle = 2.39996323f;

    // The rebuild's stages, in order. Together just past the 5 s app-hang timeout.
    private static readonly TimeSpan ObstacleBudget = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan RouteBudget = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ThreatBudget = TimeSpan.FromSeconds(2.0);

    // Each enemy's route, as grid cells from the player back to the enemy.
    private static readonly Dictionary<Transform, List<int>> RouteCache = new();

    // The obstacle map of the last rebuild, which the routes of a wave are planned on.
    private static bool[] _obstacleMap;

    private static readonly Collider2D[] Neighbours = new Collider2D[64];

    /// <summary>
    /// Every frame of a wave: plans a route for each enemy that has no cached route, and drops it.
    /// </summary>
    public static void CheckStaleRoutes(Transform enemies, Bounds area, Vector2 target)
    {
        var stopwatch = Stopwatch.StartNew();
        var stale = 0;

        if (_obstacleMap == null)
        {
            _obstacleMap = new bool[GridSide * GridSide];
            SampleObstacles(area, _obstacleMap, 0);
        }

        foreach (Transform enemy in enemies)
        {
            if (RouteCache.ContainsKey(enemy))
            {
                continue;
            }

            stale++;
            PlanRoute(area, _obstacleMap, enemy.position, target, out _);
        }

        if (Time.frameCount % 300 == 0)
        {
            Debug.Log(
                $"EnemyRouter: {stale} of {enemies.childCount} enemies have no cached route, "
                    + $"checked in {stopwatch.Elapsed.TotalMilliseconds:F1} ms this frame"
            );
        }
    }

    /// <summary>At level up: rebuilds the obstacle map, every route and the threat ranking.</summary>
    public static void Rebuild(Transform enemies, Bounds area, Vector2 target)
    {
        var stopwatch = Stopwatch.StartNew();

        var alive = new List<Transform>(enemies.childCount);
        foreach (Transform enemy in enemies)
        {
            alive.Add(enemy);
        }

        RouteCache.Clear();

        _obstacleMap = RebuildObstacleMap(area);
        var routes = RerouteAll(alive, area, _obstacleMap, target);
        var rankings = RankThreats(alive, target);

        Debug.Log(
            $"EnemyRouter: rebuilt routes for {alive.Count} enemies ({routes} plans, "
                + $"{rankings} rankings) in {stopwatch.ElapsedMilliseconds} ms"
        );
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasLineOfSight(Vector2 from, Vector2 to)
    {
        for (var i = 1; i < LineOfSightSteps; i++)
        {
            var point = Vector2.Lerp(from, to, (float)i / LineOfSightSteps);
            if (Physics2D.OverlapPoint(point) != null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Samples the obstacles in every cell, one more point per cell each pass, so thin
    /// obstacles aren't missed.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool[] RebuildObstacleMap(Bounds area)
    {
        var budget = Stopwatch.StartNew();
        var blocked = new bool[GridSide * GridSide];
        var pass = 0;

        do
        {
            SampleObstacles(area, blocked, pass);
            pass++;
        } while (budget.Elapsed < ObstacleBudget);

        return blocked;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SampleObstacles(Bounds area, bool[] blocked, int pass)
    {
        var cellSize = new Vector2(area.size.x / GridSide, area.size.y / GridSide);

        // A different point inside each cell every pass.
        var offset = new Vector2(Fraction(pass * 0.618034f), Fraction(pass * 0.381966f + 0.5f));

        for (var y = 0; y < GridSide; y++)
        {
            for (var x = 0; x < GridSide; x++)
            {
                var point = new Vector2(
                    area.min.x + (x + offset.x) * cellSize.x,
                    area.min.y + (y + offset.y) * cellSize.y
                );
                blocked[y * GridSide + x] |= Physics2D.OverlapPoint(point) != null;
            }
        }
    }

    /// <summary>
    /// Plans a route for every enemy, then keeps trying other approach points around the
    /// player, keeping each enemy's shortest route.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RerouteAll(List<Transform> alive, Bounds area, bool[] blocked, Vector2 target)
    {
        if (alive.Count == 0)
        {
            return 0;
        }

        var budget = Stopwatch.StartNew();
        var bestCost = new float[alive.Count];
        var plans = 0;

        do
        {
            var index = plans % alive.Count;
            var enemy = alive[index];

            var angle = plans * GoldenAngle;
            var approach = target + ApproachRadius * new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));

            var route = PlanRoute(area, blocked, enemy.position, approach, out var cost);
            if (plans < alive.Count || cost < bestCost[index])
            {
                bestCost[index] = cost;
                RouteCache[enemy] = route;
            }

            plans++;
        } while (plans < alive.Count || budget.Elapsed < RouteBudget);

        return plans;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<int> PlanRoute(Bounds area, bool[] blocked, Vector2 from, Vector2 to, out float cost)
    {
        return FindPath(blocked, CellAt(area, from), CellAt(area, to), out cost);
    }

    /// <summary>Dijkstra over the grid, eight neighbours per cell.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<int> FindPath(bool[] blocked, int start, int goal, out float pathCost)
    {
        var cost = new float[blocked.Length];
        var cameFrom = new int[blocked.Length];
        for (var i = 0; i < cost.Length; i++)
        {
            cost[i] = float.MaxValue;
            cameFrom[i] = -1;
        }

        // Lists rather than a priority queue and a set: every lookup scans them.
        var open = new List<int> { start };
        var visited = new List<int>();
        cost[start] = 0;

        while (open.Count > 0)
        {
            var cell = PopCheapest(open, cost);
            if (cell == goal)
            {
                break;
            }

            visited.Add(cell);

            var cellX = cell % GridSide;
            var cellY = cell / GridSide;

            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    var x = cellX + dx;
                    var y = cellY + dy;
                    if ((dx == 0 && dy == 0) || x < 0 || y < 0 || x >= GridSide || y >= GridSide)
                    {
                        continue;
                    }

                    // The player's collider would otherwise block the goal.
                    var neighbour = y * GridSide + x;
                    if ((blocked[neighbour] && neighbour != goal) || visited.Contains(neighbour))
                    {
                        continue;
                    }

                    var step = dx != 0 && dy != 0 ? DiagonalCost : 1f;
                    if (cost[cell] + step < cost[neighbour])
                    {
                        if (!open.Contains(neighbour))
                        {
                            open.Add(neighbour);
                        }

                        cost[neighbour] = cost[cell] + step;
                        cameFrom[neighbour] = cell;
                    }
                }
            }
        }

        pathCost = cost[goal];

        var path = new List<int>();
        for (var cell = goal; cell != -1; cell = cameFrom[cell])
        {
            path.Add(cell);
        }

        return path;
    }

    private static int PopCheapest(List<int> open, float[] cost)
    {
        var best = 0;
        for (var i = 1; i < open.Count; i++)
        {
            if (cost[open[i]] < cost[open[best]])
            {
                best = i;
            }
        }

        var cell = open[best];
        open.RemoveAt(best);
        return cell;
    }

    /// <summary>
    /// Sorts the enemies by threat, each pass weighing a wider crowd around each one.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RankThreats(List<Transform> alive, Vector2 target)
    {
        if (alive.Count == 0)
        {
            return 0;
        }

        var budget = Stopwatch.StartNew();
        var ranked = new List<Transform>(alive);
        var passes = 0;

        do
        {
            var crowdRadius = 1f + 0.25f * (passes % 8);

            // Scores every enemy again on each comparison instead of once per pass.
            ranked.Sort((a, b) => ScoreThreat(b, target, crowdRadius).CompareTo(ScoreThreat(a, target, crowdRadius)));
            passes++;
        } while (budget.Elapsed < ThreatBudget);

        return passes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float ScoreThreat(Transform enemy, Vector2 target, float crowdRadius)
    {
        Vector2 position = enemy.position;
        var crowd = Physics2D.OverlapCircleNonAlloc(position, crowdRadius, Neighbours);
        var exposed = HasLineOfSight(position, target) ? 2f : 1f;

        return exposed * (1f + crowd) / (1f + Vector2.Distance(position, target));
    }

    private static int CellAt(Bounds area, Vector2 point)
    {
        var x = Mathf.Clamp((int)((point.x - area.min.x) / area.size.x * GridSide), 0, GridSide - 1);
        var y = Mathf.Clamp((int)((point.y - area.min.y) / area.size.y * GridSide), 0, GridSide - 1);
        return y * GridSide + x;
    }

    private static float Fraction(float value) => value - Mathf.Floor(value);
}
