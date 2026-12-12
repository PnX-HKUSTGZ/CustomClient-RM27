param([switch]$BuildNative)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if ($BuildNative) {
        & "$PSScriptRoot/build-native.ps1"
        Copy-Item -LiteralPath build/native/windows/bin/rm_video.dll -Destination src/RmClient.App/addons/rm_video/bin/rm_video.dll
    }
    dotnet build RmClient.sln
    if ($LASTEXITCODE) { throw 'Client build failed' }
    Push-Location src/RmClient.Native/tests/godot_receiver
    try {
        dotnet build RmUdpStreamer.sln
        if ($LASTEXITCODE) { throw 'Receiver build failed' }
    } finally { Pop-Location }
} finally { Pop-Location }
