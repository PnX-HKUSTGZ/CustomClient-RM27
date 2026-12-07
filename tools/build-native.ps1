$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    git submodule update --init -- src/RmClient.Native/third_party/godot-cpp
    if ($LASTEXITCODE) { throw 'Could not initialize the pinned godot-cpp checkout' }
    $ffmpeg = python tools/native/prepare.py
    if ($LASTEXITCODE) { throw 'FFmpeg restore failed' }
    $compiler = (Get-Command g++.exe -CommandType Application | Select-Object -First 1).Source
    cmake --preset windows "-DCMAKE_CXX_COMPILER:FILEPATH=$compiler" "-DFFMPEG_ROOT:PATH=$ffmpeg"
    if ($LASTEXITCODE) { throw 'CMake configuration failed' }
    cmake --build --preset windows
    if ($LASTEXITCODE) { throw 'Native build failed' }
} finally { Pop-Location }
