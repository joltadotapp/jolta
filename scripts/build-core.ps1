# Builds the Rust core as a DLL for Windows ARM64, generates the UniFFI C#
# bindings, and copies changed files into windows/JoltaFFI (keeping dotnet
# builds incremental). Also builds jolta.exe and jolta-mcp.exe.
#
#   scripts/build-core.ps1            debug build (aarch64-pc-windows-msvc)
#   scripts/build-core.ps1 -Release   release build (aarch64-pc-windows-msvc)
[CmdletBinding()]
param(
    [switch]$Release,
    [string]$Target = "aarch64-pc-windows-msvc"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Pkg = Join-Path $Root "windows\JoltaFFI"
$GeneratedDir = Join-Path $Pkg "Generated"
$NativeDir = Join-Path $Pkg "native"
$HelpersDir = Join-Path $Root "windows\Helpers"

# Ensure LLVM clang/libclang (required by ring and llama-cpp-sys-2 bindgen on Windows ARM64)
# is on PATH / LIBCLANG_PATH if installed locally.
$LocalLlvm = Join-Path $env:LOCALAPPDATA "Programs\LLVM\bin"
if ((Test-Path (Join-Path $LocalLlvm "clang.exe")) -and ($env:PATH -notlike "*$LocalLlvm*")) {
    $env:PATH = "$LocalLlvm;$env:PATH"
}
if (-not $env:LIBCLANG_PATH -and (Test-Path (Join-Path $LocalLlvm "libclang.dll"))) {
    $env:LIBCLANG_PATH = $LocalLlvm
}

# Ensure CMake from Visual Studio Build Tools is on PATH for building jolta-ai (llama.cpp).
if (-not (Get-Command cmake -ErrorAction SilentlyContinue)) {
    $vswhere = "C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $vsPath = & $vswhere -latest -products * -property installationPath
        if ($vsPath) {
            $vsCmake = Join-Path $vsPath "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin"
            if (Test-Path (Join-Path $vsCmake "cmake.exe")) {
                $env:PATH = "$vsCmake;$env:PATH"
            }
        }
    }
}

$Profile = if ($Release) { "release" } else { "debug" }
$CargoFlags = @("--target", $Target)
if ($Release) { $CargoFlags += "--release" }

function Copy-IfChanged {
    param([string]$Source, [string]$Destination)
    $destDir = Split-Path -Parent $Destination
    if (-not (Test-Path $destDir)) {
        New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    }
    if (Test-Path $Destination) {
        $srcHash = (Get-FileHash -Algorithm SHA256 $Source).Hash
        $dstHash = (Get-FileHash -Algorithm SHA256 $Destination).Hash
        if ($srcHash -eq $dstHash) {
            return $false
        }
    }
    Copy-Item -Force $Source $Destination
    return $true
}

Push-Location $Root
try {
    Write-Host "Building jolta-ffi ($Profile, $Target)..."
    & cargo build -p jolta-ffi --lib @CargoFlags
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $DllPath = Join-Path $Root "target\$Target\$Profile\jolta_ffi.dll"
    if (-not (Test-Path $DllPath)) {
        throw "Expected DLL not found: $DllPath"
    }

    $WorkDir = Join-Path $Root "target\jolta-ffi-cs"
    if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
    New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

    Write-Host "Generating C# bindings with uniffi-bindgen-cs..."
    $UniffiConfig = Join-Path $Pkg "uniffi.toml"
    $BindgenArgs = @("--library", $DllPath, "--out-dir", $WorkDir, "--no-format")
    if (Test-Path $UniffiConfig) {
        $BindgenArgs += @("--config", $UniffiConfig)
    }
    & uniffi-bindgen-cs @BindgenArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $changedCs = 0
    foreach ($file in (Get-ChildItem -Path $WorkDir -Filter "*.cs")) {
        if (Copy-IfChanged $file.FullName (Join-Path $GeneratedDir $file.Name)) {
            $changedCs++
        }
    }
    $changedDll = Copy-IfChanged $DllPath (Join-Path $NativeDir "jolta_ffi.dll")

    Write-Host "Building jolta-cli and jolta-mcp ($Profile, $Target)..."
    & cargo build -p jolta-cli -p jolta-mcp @CargoFlags
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # jolta-ai runs local Gemma 4 models via llama.cpp. Always release: llama.cpp is unusable in debug.
    # On MSVC ARM64, ggml-cpu requires GGML_NATIVE=ON (which llama-cpp-sys-2 enables when target-cpu=native)
    # unless building with clang-cl + GGML_CPU_ARM_ARCH.
    Write-Host "Building jolta-ai (release, $Target)..."
    $prevRustFlags = $env:RUSTFLAGS
    try {
        if ($Target -eq "aarch64-pc-windows-msvc" -and -not $env:RUSTFLAGS -and -not $env:CMAKE_C_COMPILER) {
            $env:RUSTFLAGS = "-C target-cpu=native"
        }
        & cargo build -p jolta-ai --target $Target --release
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally {
        if ($null -eq $prevRustFlags) {
            Remove-Item Env:RUSTFLAGS -ErrorAction SilentlyContinue
        } else {
            $env:RUSTFLAGS = $prevRustFlags
        }
    }

    Copy-IfChanged (Join-Path $Root "target\$Target\$Profile\jolta.exe") (Join-Path $HelpersDir "jolta.exe") | Out-Null
    Copy-IfChanged (Join-Path $Root "target\$Target\$Profile\jolta-mcp.exe") (Join-Path $HelpersDir "jolta-mcp.exe") | Out-Null
    Copy-IfChanged (Join-Path $Root "target\$Target\release\jolta-ai.exe") (Join-Path $HelpersDir "jolta-ai.exe") | Out-Null

    Write-Host "JoltaFFI, jolta.exe, jolta-mcp.exe and jolta-ai.exe (${Profile}: $Target) updated ($changedCs C# file(s) changed, DLL changed: $changedDll)."
}
finally {
    Pop-Location
}
