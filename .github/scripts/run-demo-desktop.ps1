param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Windows', 'Linux', 'macOS')]
    [string]$Platform,

    [Parameter(Mandatory = $true)]
    [string]$ExecutablePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ExecutablePath)) {
    throw "Executable not found: $ExecutablePath"
}

Import-Module "$PSScriptRoot/../../app-runner/app-runner/SentryAppRunner.psm1"
Import-Module "$PSScriptRoot/lib/DemoRun.psm1" -Force

if ($Platform -eq 'macOS') {
    # The artifact upload/download round trip drops the executable bit and the
    # quarantine-free extended attributes the bundle needs to launch.
    & chmod +x $ExecutablePath
    & xattr -cr (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $ExecutablePath)))
}

if ($Platform -eq 'Linux') {
    & chmod +x $ExecutablePath

    $crashHandler = Join-Path (Split-Path $ExecutablePath) 'sentry-crash'
    if (-not (Test-Path $crashHandler)) {
        throw "sentry-crash not found next to executable: $crashHandler"
    }
    & chmod +x $crashHandler
}

$runner = $ExecutablePath
# A fixed window rather than the build's full-screen default. On a 1080p display the
# camera sees the whole spawn area, and the game's search for an off-screen spawn
# point never ends: the macOS runner's player hung that way.
$arguments = @('-demo', '-logFile', '-', '-screen-fullscreen', '0', '-screen-width', '1280', '-screen-height', '720')

if ([string]::IsNullOrEmpty($env:SENTRY_DSN)) {
    throw 'SENTRY_DSN is not set: the player would run with Sentry off.'
}

# app-runner hands the player's output back only once it exits, and forwards each
# line through Write-Debug as it comes. Showing those lines keeps a player that
# hangs from leaving an empty log behind.
$global:DebugPreference = 'Continue'

Connect-Device -Platform Local
try {
    $result = Invoke-DeviceApp -ExecutablePath $runner -Arguments $arguments
    $result.Output | Tee-Object -FilePath desktop-player.log

    Assert-DemoRun -Result $result -Platform $Platform
} finally {
    Disconnect-Device
}

# The player is meant to die in a native crash, so it always leaves a non-zero
# $LASTEXITCODE behind. Failures leave through the throws above, never through the
# exit code, so say so explicitly rather than inheriting the crash's status.
exit 0
