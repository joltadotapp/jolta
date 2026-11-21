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

# Ensure LLVM clang (required by ring on Windows ARM64) is on PATH if installed locally.
$LocalLlvm = Join-Path $env:LOCALAPPDATA "Programs\LLVM\bin"
if ((Test-Path (Join-Path $LocalLlvm "clang.exe")) -and ($env:PATH -notlike "*$LocalLlvm*")) {
    $env:PATH = "$LocalLlvm;$env:PATH"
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

    Copy-IfChanged (Join-Path $Root "target\$Target\$Profile\jolta.exe") (Join-Path $HelpersDir "jolta.exe") | Out-Null
    Copy-IfChanged (Join-Path $Root "target\$Target\$Profile\jolta-mcp.exe") (Join-Path $HelpersDir "jolta-mcp.exe") | Out-Null

    Write-Host "JoltaFFI, jolta.exe and jolta-mcp.exe (${Profile}: $Target) updated ($changedCs C# file(s) changed, DLL changed: $changedDll)."
}
finally {
    Pop-Location
}
