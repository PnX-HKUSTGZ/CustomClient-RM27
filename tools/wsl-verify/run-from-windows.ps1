param(
    [ValidateSet("verify", "setup", "sim", "sim-gui", "sim-multi")]
    [string]$Mode = "verify",
    [string]$Distro = "Ubuntu-24.04",
    [switch]$SkipSetup,
    [switch]$SkipGui,
    [switch]$Quick,
    [string]$VideoDecoder = "auto",
    [string[]]$ExtraArgs = @()
)

$ErrorActionPreference = "Stop"
$env:WSL_UTF8 = "1"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$wslPathRaw = & wsl.exe -d $Distro -- wslpath -a $repoRoot
$wslRepoRoot = ($wslPathRaw | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($wslRepoRoot)) {
    throw "Failed to resolve WSL path for repository: $repoRoot"
}

$verifyRoot = "$wslRepoRoot/tools/wsl-verify"

switch ($Mode) {
    "setup" {
        $scriptPath = "$verifyRoot/setup.sh"
        $scriptArgs = @() + $ExtraArgs
    }
    "verify" {
        $scriptPath = "$verifyRoot/verify-all.sh"
        $scriptArgs = @("--video-decoder=$VideoDecoder")
        if ($SkipSetup) { $scriptArgs += "--skip-setup" }
        if ($SkipGui) { $scriptArgs += "--skip-gui" }
        if ($Quick) { $scriptArgs += "--quick" }
        if ($ExtraArgs.Count -gt 0) { $scriptArgs += $ExtraArgs }
    }
    default {
        $scriptPath = "$verifyRoot/launch-sim.sh"
        $scriptArgs = @("--mode=$Mode", "--video-decoder=$VideoDecoder")
        if ($ExtraArgs.Count -gt 0) { $scriptArgs += $ExtraArgs }
    }
}

Write-Host "[WSL:$Distro] bash $scriptPath $($scriptArgs -join ' ')"
& wsl.exe -d $Distro -- bash $scriptPath @scriptArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
