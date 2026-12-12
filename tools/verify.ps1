param(
    [switch]$SkipGodot,
    [string]$GodotConsolePath = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "RmClient.sln"
$appPath = Join-Path $repoRoot "src\RmClient.App"

function Find-ConsoleInDirectory([string]$Directory) {
    if ([string]::IsNullOrWhiteSpace($Directory) -or -not (Test-Path $Directory -PathType Container)) {
        return $null
    }
    $mono = Get-ChildItem $Directory -Recurse -File -Filter "*mono*_console.exe" -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty FullName
    return $mono
}

function Resolve-GodotConsole([string]$ExplicitPath) {
    # 1. Explicit parameter (file or directory)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (Test-Path $ExplicitPath -PathType Leaf) {
            return (Resolve-Path $ExplicitPath).Path
        }
        $fromDir = Find-ConsoleInDirectory $ExplicitPath
        if ($fromDir) { return $fromDir }
        throw "Godot console executable not found at explicit path: $ExplicitPath"
    }

    # 2. GODOT_PATH environment variable (file's parent dir or directory)
    if (-not [string]::IsNullOrWhiteSpace($env:GODOT_PATH)) {
        if (Test-Path $env:GODOT_PATH -PathType Leaf) {
            $parent = Split-Path $env:GODOT_PATH -Parent
            $fromParent = Find-ConsoleInDirectory $parent
            if ($fromParent) { return $fromParent }
            if ($env:GODOT_PATH -like "*_console.exe") { return $env:GODOT_PATH }
        }
        else {
            $fromEnvDir = Find-ConsoleInDirectory $env:GODOT_PATH
            if ($fromEnvDir) { return $fromEnvDir }
        }
    }

    # 3. Common installation directories (WinGet Mono package, CI cache, Program Files)
    $searchRoots = @()
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $wingetPackages = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
        if (Test-Path $wingetPackages) {
            $searchRoots += Get-ChildItem $wingetPackages -Directory -Filter "GodotEngine.GodotEngine.Mono*" -ErrorAction SilentlyContinue |
                Select-Object -ExpandProperty FullName
        }
    }
    $searchRoots += "C:\godot-4.7.2-mono"
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $searchRoots += Get-ChildItem $env:ProgramFiles -Directory -Filter "Godot*" -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty FullName
    }

    foreach ($root in $searchRoots) {
        $found = Find-ConsoleInDirectory $root
        if ($found) { return $found }
    }

    # 4. Fallback to PATH (warn if WinGet Links shim)
    $cmd = Get-Command "godot_console" -ErrorAction SilentlyContinue
    if ($cmd -and (Test-Path $cmd.Source)) {
        if ($cmd.Source -like "*\WinGet\Links\*") {
            Write-Warning "Using WinGet shim ($($cmd.Source)); if headless .NET hangs, pass -GodotConsolePath to the real *_console.exe."
        }
        return $cmd.Source
    }

    throw "Godot 4.7.2 .NET console binary not found. Pass -GodotConsolePath, set GODOT_PATH, or install Godot .NET."
}

function Format-WindowsArgument([string]$Arg) {
    if ($null -eq $Arg -or $Arg.Length -eq 0) {
        return '""'
    }
    if ($Arg -notmatch '[\s"]') {
        return $Arg
    }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    for ($i = 0; $i -lt $Arg.Length; $i++) {
        $c = $Arg[$i]
        if ($c -eq '\') {
            $backslashes++
        }
        elseif ($c -eq '"') {
            [void]$sb.Append('\', $backslashes * 2 + 1)
            [void]$sb.Append('"')
            $backslashes = 0
        }
        else {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes)
                $backslashes = 0
            }
            [void]$sb.Append($c)
        }
    }
    if ($backslashes -gt 0) {
        [void]$sb.Append('\', $backslashes * 2)
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Invoke-ProcessCaptured([string]$FilePath, [string[]]$Arguments, [int]$TimeoutSeconds) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    if ($psi.PSObject.Properties['ArgumentList']) {
        foreach ($arg in $Arguments) {
            $psi.ArgumentList.Add($arg)
        }
    }
    else {
        $psi.Arguments = ($Arguments | ForEach-Object { Format-WindowsArgument $_ }) -join ' '
    }

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    if (-not $proc.Start()) {
        throw "Failed to start process: $FilePath"
    }

    try {
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
            try { $proc.Kill() } catch {}
            return @{ TimedOut = $true; ExitCode = -1; StdOut = ""; StdErr = "" }
        }
        $proc.WaitForExit()
        return @{
            TimedOut = $false
            ExitCode = $proc.ExitCode
            StdOut = $outTask.GetAwaiter().GetResult()
            StdErr = $errTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $proc.Dispose()
    }
}

function Test-GodotMonoBinary([string]$CandidatePath) {
    if ([string]::IsNullOrWhiteSpace($CandidatePath) -or -not (Test-Path $CandidatePath -PathType Leaf)) {
        return $null
    }
    try {
        $res = Invoke-ProcessCaptured $CandidatePath @("--version") 15
        if (-not $res.TimedOut -and $res.ExitCode -eq 0 -and ($res.StdOut + "`n" + $res.StdErr) -match '\.mono\.') {
            return [pscustomobject]@{
                Path = $CandidatePath
                Version = ($res.StdOut + $res.StdErr).Trim()
            }
        }
    }
    catch {
    }
    return $null
}

function Resolve-RunnableGodot([string]$CandidatePath) {
    $direct = Test-GodotMonoBinary $CandidatePath
    if ($direct) {
        return $direct
    }
    if (-not [string]::IsNullOrWhiteSpace($CandidatePath) -and $CandidatePath -like "*_console.exe") {
        $dir = Split-Path $CandidatePath -Parent
        $guiName = (Split-Path $CandidatePath -Leaf) -replace '_console\.exe$', '.exe'
        $guiCandidate = Join-Path $dir $guiName
        $gui = Test-GodotMonoBinary $guiCandidate
        if ($gui) {
            Write-Warning "Godot console wrapper ($CandidatePath) could not run; falling back to $guiCandidate."
            return $gui
        }
    }
    return $null
}

Write-Host "=== 1. dotnet build ==="
dotnet build $slnPath --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

Write-Host "=== 2. dotnet test ==="
dotnet test $slnPath --no-build --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed (exit $LASTEXITCODE)" }

if ($SkipGodot) {
    Write-Host "Skipping Godot headless checks (-SkipGodot)."
    exit 0
}

$resolvedCandidate = Resolve-GodotConsole $GodotConsolePath
$runnable = Resolve-RunnableGodot $resolvedCandidate
if (-not $runnable) {
    throw "Resolved Godot binary is not a runnable .NET/Mono build: $resolvedCandidate"
}
$resolvedGodot = $runnable.Path
Write-Host "Using Godot binary: $resolvedGodot ($($runnable.Version))"

function Invoke-GodotHeadless([string]$StepName, [string[]]$GodotArgs, [int]$TimeoutSeconds, [string]$RequiredOutputPattern = "") {
    $res = Invoke-ProcessCaptured $resolvedGodot $GodotArgs $TimeoutSeconds
    if ($res.TimedOut) {
        throw "$StepName timed out after ${TimeoutSeconds}s"
    }
    $outText = $res.StdOut
    $errText = $res.StdErr
    if ($outText) { Write-Host $outText }
    if ($errText) { Write-Host $errText }
    if ($res.ExitCode -ne 0) {
        throw "$StepName failed (exit $($res.ExitCode))"
    }
    $combined = $outText + "`n" + $errText
    if ($combined -match '(?m)^(SCRIPT ERROR|ERROR:|\[SelfTest FAIL\])') {
        throw "$StepName emitted error output"
    }
    if (-not [string]::IsNullOrEmpty($RequiredOutputPattern) -and $combined -notmatch $RequiredOutputPattern) {
        throw "$StepName did not emit expected completion marker ($RequiredOutputPattern)"
    }
}

Write-Host "=== 3. Godot --headless --import ==="
Invoke-GodotHeadless "Godot import" @("--headless", "--path", $appPath, "--import") 120

Write-Host "=== 4. Godot --headless C# --self-test ==="
Invoke-GodotHeadless "Godot self-test" @("--headless", "--path", $appPath, "--", "--static-demo", "--self-test") 120 '(?m)Godot C# SelfTest summary:.*,\s*0 failed\.\r?$'

Write-Host "=== 5. Standalone Godot receiver ==="
python "$PSScriptRoot/native/verify_receiver.py" $resolvedGodot
if ($LASTEXITCODE -ne 0) { throw "Receiver verification failed (exit $LASTEXITCODE)" }

Write-Host "All verification checks passed."
