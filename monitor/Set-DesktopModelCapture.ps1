[CmdletBinding()]
param(
    [switch]$Disable,
    [switch]$Status
)

$ErrorActionPreference = 'Stop'
$name = 'CODEX_CLI_PATH'
$folder = Join-Path $env:LOCALAPPDATA 'OpenAIProxyMonitor\desktop-capture'
$target = Join-Path $folder 'CodexModelCapture.exe'
$userValue = [Environment]::GetEnvironmentVariable($name, 'User')
$machineValue = [Environment]::GetEnvironmentVariable($name, 'Machine')

if ($Status) {
    [pscustomobject]@{
        EnabledForNormalLaunch = $userValue -eq $target
        CaptureInstalled = Test-Path -LiteralPath $target -PathType Leaf
        OtherUserOverride = ![string]::IsNullOrWhiteSpace($userValue) -and $userValue -ne $target
        MachineOverride = ![string]::IsNullOrWhiteSpace($machineValue)
    }
    return
}

if ($Disable) {
    if ($userValue -eq $target) {
        [Environment]::SetEnvironmentVariable($name, $null, 'User')
        if ([Environment]::GetEnvironmentVariable($name, 'User')) { throw 'Could not disable the capture override.' }
    }
    Write-Output 'The next Codex desktop launch uses its standard startup if no other override is configured.'
    return
}

if ((![string]::IsNullOrWhiteSpace($userValue) -and $userValue -ne $target) -or
    ![string]::IsNullOrWhiteSpace($machineValue)) {
    throw 'A different Codex CLI override is already configured. Review it before enabling desktop model capture.'
}

$package = Get-AppxPackage -Name OpenAI.Codex |
    Where-Object PackageFamilyName -EQ 'OpenAI.Codex_2p2nqsd0c76g0' |
    Sort-Object Version -Descending | Select-Object -First 1
if (!$package) { throw 'The registered Codex desktop package could not be found.' }

function Get-CachedNativeVersion {
    $native = Join-Path $package.InstallLocation 'app\resources\codex.exe'
    $bundled = Get-Item -LiteralPath $native
    $cacheRoot = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\bin'
    $nativeForCheck = $null
    if (Test-Path -LiteralPath $cacheRoot -PathType Container) {
        $cached = @(Get-ChildItem -LiteralPath $cacheRoot -Directory | Sort-Object LastWriteTimeUtc -Descending |
            ForEach-Object { Get-Item -LiteralPath (Join-Path $_.FullName 'codex.exe') -ErrorAction SilentlyContinue } |
            Where-Object { $_.Length -eq $bundled.Length -and !$_.PSIsContainer })
        if ($cached.Count) {
            $bundledHash = (Get-FileHash -LiteralPath $native -Algorithm SHA256).Hash
            foreach ($item in $cached) {
                if ((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -eq $bundledHash) {
                    $nativeForCheck = $item.FullName
                    break
                }
            }
        }
    }
    if (!$nativeForCheck) { throw 'The collector did not prepare a matching cached runtime.' }
    $nativeOutput = @(& $nativeForCheck --version)
    $nativeExit = $LASTEXITCODE
    $expectedVersion = $nativeOutput | Select-Object -First 1
    if ($nativeExit -ne 0 -or $expectedVersion -notmatch '^codex-cli ') { throw 'The official Codex binary did not respond.' }
    return $expectedVersion
}

New-Item -ItemType Directory -Force -Path $folder | Out-Null
$tag = [guid]::NewGuid().ToString('N')
$candidate = Join-Path $folder ('capture-'+$tag+'.exe')
$rollback = Join-Path $folder ('capture-previous-'+$tag+'.exe')
$swapped = $false
try {
    & (Join-Path $PSScriptRoot 'ModelCapture\build.ps1') -OutputPath $candidate | Out-Null

    # Test the same automatic native-runtime selection used by a fresh normal launch.
    $previousNative = $env:CODEX_MODEL_CAPTURE_REAL
    $previousMode = $env:CODEX_MODEL_CAPTURE_DESKTOP
    try {
        $env:CODEX_MODEL_CAPTURE_REAL = $null
        $env:CODEX_MODEL_CAPTURE_DESKTOP = $null
        $wrapperOutput = @(& $candidate --version)
        $wrapperExit = $LASTEXITCODE
        $version = $wrapperOutput | Select-Object -First 1
        $expectedVersion = Get-CachedNativeVersion
        if ($wrapperExit -ne 0 -or $version -ne $expectedVersion) {
            throw 'The collector did not select the registered desktop Codex version.'
        }
    } finally {
        $env:CODEX_MODEL_CAPTURE_REAL = $previousNative
        $env:CODEX_MODEL_CAPTURE_DESKTOP = $previousMode
    }

    if (Test-Path -LiteralPath $target -PathType Leaf) {
        [IO.File]::Replace($candidate, $target, $rollback)
    } else {
        [IO.File]::Move($candidate, $target)
    }
    $swapped = $true
    [Environment]::SetEnvironmentVariable($name, $target, 'User')
    if ([Environment]::GetEnvironmentVariable($name, 'User') -ne $target) {
        throw 'The user-scoped startup setting could not be verified.'
    }
} catch {
    if ($swapped -and (Test-Path -LiteralPath $rollback -PathType Leaf)) {
        Copy-Item -LiteralPath $rollback -Destination $target -Force
    }
    [Environment]::SetEnvironmentVariable($name, $userValue, 'User')
    throw
}

[pscustomobject]@{ EnabledForNormalLaunch = $true; NativeVersion = $expectedVersion; Capture = $target }
