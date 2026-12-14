param(
    [string]$Version = "0.2.0",
    [string]$OutputDir = "",
    [string]$GodotPath = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\release-v$Version"
}

function Resolve-GodotBinary([string]$ExplicitPath) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath) -and (Test-Path $ExplicitPath -PathType Leaf)) {
        return (Resolve-Path $ExplicitPath).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($env:GODOT_PATH) -and (Test-Path $env:GODOT_PATH -PathType Leaf)) {
        return (Resolve-Path $env:GODOT_PATH).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $wingetPackages = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
        if (Test-Path $wingetPackages) {
            $found = Get-ChildItem $wingetPackages -Recurse -File -Filter "*mono_win64.exe" -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -notlike "*_console.exe" } |
                Select-Object -First 1 -ExpandProperty FullName
            if ($found) { return $found }
        }
    }
    throw "Godot 4.7.2 .NET binary not found. Pass -GodotPath or set GODOT_PATH."
}

function Resolve-InnoSetup {
    $cmd = Get-Command "iscc" -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path $cmd.Source)) { return $cmd.Source }
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path $candidate -PathType Leaf)) {
            return $candidate
        }
    }
    throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install -e --id JRSoftware.InnoSetup"
}

function Invoke-Checked {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList
    )
    & $FilePath @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($ArgumentList -join ' ')"
    }
}

function Invoke-Godot {
    param(
        [string]$GodotBin,
        [string[]]$ArgumentList
    )
    $quoted = ($ArgumentList | ForEach-Object {
        if ($_ -match '\s') { "`"$_`"" } else { $_ }
    }) -join ' '
    $proc = Start-Process -FilePath $GodotBin -ArgumentList $quoted -Wait -PassThru -NoNewWindow
    if ($proc.ExitCode -ne 0) {
        throw "Godot failed with exit code $($proc.ExitCode): $GodotBin $quoted"
    }
}

function Ensure-WindowsExportTemplates([string]$TemplatesDir, [string]$CacheRoot) {
    $required = @(
        "windows_release_x86_64.exe",
        "windows_debug_x86_64.exe",
        "version.txt"
    )
    $missing = $required | Where-Object { -not (Test-Path (Join-Path $TemplatesDir $_) -PathType Leaf) }
    if ($missing.Count -eq 0) {
        Write-Host "=== [1/6] Godot 4.7.2 Mono Windows export templates already present ==="
        return
    }

    Write-Host "=== [1/6] Preparing Godot 4.7.2 Mono Windows export templates ==="
    New-Item -ItemType Directory -Force -Path $TemplatesDir | Out-Null

    $wslHasTpz = $false
    if (Get-Command "wsl" -ErrorAction SilentlyContinue) {
        $prevPref = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $null = wsl -d Ubuntu-24.04 -- bash -c 'test -s "$HOME/.cache/rm27-release-build/Godot_v4.7.2-stable_mono_export_templates.tpz"' 2>$null
            if ($LASTEXITCODE -eq 0) {
                $wslHasTpz = $true
            }
        }
        finally {
            $ErrorActionPreference = $prevPref
        }
    }

    if ($wslHasTpz) {
        $winPathForward = ($TemplatesDir -replace '\\', '/')
        $prevPref = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $wslDestLines = wsl -d Ubuntu-24.04 -- wslpath -u "$winPathForward" 2>$null
            $wslExit = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prevPref
        }
        $wslDest = ($wslDestLines | Where-Object { $_ -match '^/' } | Select-Object -Last 1)
        if ($wslExit -eq 0 -and -not [string]::IsNullOrWhiteSpace($wslDest)) {
            $wslDest = $wslDest.Trim()
            $prevPref = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                wsl -d Ubuntu-24.04 -- bash -c 'unzip -oq -j "$HOME/.cache/rm27-release-build/Godot_v4.7.2-stable_mono_export_templates.tpz" "templates/windows_*x86_64*.exe" "templates/version.txt" -d "$1"' _ "$wslDest" 2>$null
                $unzipExit = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $prevPref
            }
            if ($unzipExit -eq 0) {
                return
            }
        }
    }

    $tpzPath = Join-Path $CacheRoot "Godot_v4.7.2-stable_mono_export_templates.tpz"
    $tpzUrl = "https://github.com/godotengine/godot/releases/download/4.7.2-stable/Godot_v4.7.2-stable_mono_export_templates.tpz"
    if (-not (Test-Path $tpzPath -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path $CacheRoot | Out-Null
        Write-Host "Downloading export templates from $tpzUrl ..."
        $prevProg = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try {
            Invoke-WebRequest -Uri $tpzUrl -OutFile "$tpzPath.part"
        }
        finally {
            $ProgressPreference = $prevProg
        }
        Move-Item -Force "$tpzPath.part" $tpzPath
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($tpzPath)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -match '^templates/(windows_.*x86_64.*\.exe|version\.txt)$') {
                $destFile = Join-Path $TemplatesDir $Matches[1]
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destFile, $true)
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

$godotBin = Resolve-GodotBinary $GodotPath
$isccBin = Resolve-InnoSetup
$dotnetCmd = Get-Command "dotnet" -ErrorAction Stop
$pythonCmd = Get-Command "python" -ErrorAction Stop

$cacheRoot = Join-Path $env:TEMP "rm27-release-build"
$stageRoot = Join-Path $cacheRoot "stage-windows-v$Version"
$appStage = Join-Path $stageRoot "app"
$templatesDir = Join-Path $env:APPDATA "Godot\export_templates\4.7.2.stable.mono"
$appDir = Join-Path $repoRoot "src\RmClient.App"
$presetsPath = Join-Path $appDir "export_presets.cfg"
$hadPresets = Test-Path $presetsPath

Ensure-WindowsExportTemplates -TemplatesDir $templatesDir -CacheRoot $cacheRoot

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
if (Test-Path $stageRoot) {
    Remove-Item -Recurse -Force $stageRoot
}
New-Item -ItemType Directory -Force -Path $appStage | Out-Null

$presetsContent = @'
[preset.0]

name="Windows Desktop"
platform="Windows Desktop"
runnable=true
advanced_options=false
dedicated_server=false
custom_features=""
export_filter="all_resources"
include_filter=""
exclude_filter=""
export_path=""
patches=PackedStringArray()
encryption_include_filters=""
encryption_exclude_filters=""
seed=0
encrypt_pck=false
encrypt_directory=false
script_export_mode=2

[preset.0.options]

custom_template/debug=""
custom_template/release=""
debug/export_console_wrapper=0
binary_format/embed_pck=false
texture_format/s3tc_bptc=true
texture_format/etc2_astc=false
binary_format/architecture="x86_64"
dotnet/embed_build_outputs=false
'@

try {
    Write-Host "=== [2/6] Building .NET solution and exporting Windows x64 release ==="
    Invoke-Checked $dotnetCmd.Source @("build", (Join-Path $repoRoot "RmClient.sln"), "-c", "Release")

    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($presetsPath, ($presetsContent -replace "`r`n", "`n"), $utf8NoBom)

    Invoke-Godot $godotBin @("--headless", "--path", $appDir, "--import")
    Invoke-Godot $godotBin @("--headless", "--path", $appDir, "--export-release", "Windows Desktop", (Join-Path $appStage "RmClient.exe"))
}
finally {
    if (-not $hadPresets -and (Test-Path $presetsPath)) {
        Remove-Item -Force $presetsPath
    }
}

Write-Host "=== [3/6] Staging native video library and LGPL redistribution kit ==="
$nativeDll = Join-Path $appStage "rm_video.dll"
if (-not (Test-Path $nativeDll -PathType Leaf)) {
    Copy-Item (Join-Path $appDir "addons\rm_video\bin\rm_video.dll") $nativeDll
}
Invoke-Checked $pythonCmd.Source @((Join-Path $repoRoot "tools\native\stage_redistribution.py"), "windows", $appStage)

$requiredOutputs = @(
    "RmClient.exe",
    "RmClient.pck",
    "rm_video.dll",
    "prebuilt.json",
    "data_RmClient.App_windows_x86_64\RmClient.App.dll",
    "data_RmClient.App_windows_x86_64\coreclr.dll"
)
foreach ($rel in $requiredOutputs) {
    $full = Join-Path $appStage $rel
    if (-not (Test-Path $full)) {
        throw "Missing expected exported file: $full"
    }
}

Write-Host "=== [4/6] Running isolated headless self-test on exported Windows binary ==="
$tmpWork = Join-Path $stageRoot "selftest-home"
New-Item -ItemType Directory -Force -Path $tmpWork | Out-Null
$proc = Start-Process -FilePath (Join-Path $appStage "RmClient.exe") `
    -ArgumentList @("--headless", "--", "--static-demo", "--self-test") `
    -WorkingDirectory $tmpWork `
    -Wait -PassThru -NoNewWindow
if ($proc.ExitCode -ne 0) {
    throw "Exported Windows binary self-test failed with exit code $($proc.ExitCode)."
}
Write-Host "Exported Windows binary self-test passed."

Write-Host "=== [5/6] Building portable Windows .zip bundle ==="
$portableName = "CustomClient-RM27-v$Version-windows-x64-portable"
$portableStage = Join-Path $stageRoot $portableName
New-Item -ItemType Directory -Force -Path $portableStage | Out-Null
Copy-Item -Recurse -Force "$appStage\*" $portableStage

$runBat = "@echo off`r`nstart `"`" `"%~dp0RmClient.exe`" %*`r`n"
[System.IO.File]::WriteAllText((Join-Path $portableStage "run.bat"), $runBat, [System.Text.Encoding]::ASCII)

$readmeWin = @"
RoboMaster Custom Client RM27 v$Version (Windows x64 Portable)

Quick Start:
1. Double-click RmClient.exe (or run.bat) to launch in demo mode.
2. Live referee connection example:
   RmClient.exe -- --mqtt --mqtt-client-id=3 --role=primary --relay-port=13333
"@
[System.IO.File]::WriteAllText((Join-Path $portableStage "README-Windows.txt"), $readmeWin, (New-Object System.Text.UTF8Encoding($false)))

$zipOut = Join-Path $OutputDir "$portableName.zip"
if (Test-Path $zipOut) { Remove-Item -Force $zipOut }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($portableStage, $zipOut, [System.IO.Compression.CompressionLevel]::Optimal, $true)

Write-Host "=== [6/6] Building Inno Setup one-click Windows installer .exe ==="
$setupBaseName = "CustomClient-RM27-v$Version-windows-x64-setup"
$issPath = Join-Path $stageRoot "installer.iss"
$issContent = @"
[Setup]
AppId={{7D6B9E2E-6F38-4E4F-9C4D-9B2B2E41027A}
AppName=RoboMaster Custom Client RM27
AppVersion=$Version
AppPublisher=PnX-HKUSTGZ
AppPublisherURL=https://github.com/PnX-HKUSTGZ/CustomClient-RM27
DefaultDirName={autopf}\CustomClient-RM27
DefaultGroupName=RoboMaster Custom Client RM27
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=$OutputDir
OutputBaseFilename=$setupBaseName
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "$appStage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\RoboMaster Custom Client RM27"; Filename: "{app}\RmClient.exe"
Name: "{group}\Uninstall RoboMaster Custom Client RM27"; Filename: "{uninstallexe}"
Name: "{autodesktop}\RoboMaster Custom Client RM27"; Filename: "{app}\RmClient.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\RmClient.exe"; Description: "{cm:LaunchProgram,RoboMaster Custom Client RM27}"; Flags: nowait postinstall skipifsilent
"@
[System.IO.File]::WriteAllText($issPath, $issContent, (New-Object System.Text.UTF8Encoding($false)))

Invoke-Checked $isccBin @($issPath)

Write-Host "Windows packages created in: $OutputDir"
Write-Host "  - $OutputDir\$setupBaseName.exe"
Write-Host "  - $zipOut"
