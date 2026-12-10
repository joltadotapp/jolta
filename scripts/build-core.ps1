# Builds the Rust core as a DLL for Windows (ARM64 and/or x64), generates the
# UniFFI C# bindings, and copies changed files into windows/JoltaFFI and
# windows/Helpers/<arch> (keeping dotnet builds incremental).
#
#   scripts/build-core.ps1                       debug ARM64 build
#   scripts/build-core.ps1 -Release              release ARM64 build
#   scripts/build-core.ps1 -Release -Arch x64    release x64 cross-compile
#   scripts/build-core.ps1 -Release -Arch both   release ARM64 + x64 builds
#   scripts/build-core.ps1 -Release -NoVulkan    CPU-only dynamic backends
[CmdletBinding()]
param(
    [switch]$Release,
    [ValidateSet("arm64", "x64", "both")]
    [string]$Arch = "arm64",
    [string]$Target = "",
    [switch]$NoVulkan
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Pkg = Join-Path $Root "windows\JoltaFFI"
$GeneratedDir = Join-Path $Pkg "Generated"
$NativeDir = Join-Path $Pkg "native"
$HelpersDir = Join-Path $Root "windows\Helpers"

# Ensure LLVM clang / clang-cl / libclang are on PATH / LIBCLANG_PATH if installed locally.
$LocalLlvm = Join-Path $env:LOCALAPPDATA "Programs\LLVM\bin"
if ((Test-Path (Join-Path $LocalLlvm "clang.exe")) -and ($env:PATH -notlike "*$LocalLlvm*")) {
    $env:PATH = "$LocalLlvm;$env:PATH"
}
if (-not $env:LIBCLANG_PATH -and (Test-Path (Join-Path $LocalLlvm "libclang.dll"))) {
    $env:LIBCLANG_PATH = $LocalLlvm
}

# Locate Visual Studio Build Tools (for CMake, Ninja, and vcvarsall.bat).
$VsPath = $null
$vswhere = "C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $VsPath = & $vswhere -latest -products * -property installationPath
}
if ($VsPath) {
    $vsCmake = Join-Path $VsPath "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin"
    $vsNinja = Join-Path $VsPath "Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja"
    foreach ($dir in @($vsCmake, $vsNinja)) {
        if ((Test-Path $dir) -and ($env:PATH -notlike "*$dir*")) {
            $env:PATH = "$dir;$env:PATH"
        }
    }
}

$Profile = if ($Release) { "release" } else { "debug" }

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

function Find-VulkanSdk {
    param([string]$ArchName)
    $candidates = @()
    $localBase = Join-Path $env:LOCALAPPDATA "VulkanSDK"
    if (Test-Path $localBase) {
        $candidates += Get-ChildItem $localBase -Directory | Where-Object { $_.Name -like "*-$ArchName" } | Sort-Object Name -Descending | ForEach-Object { $_.FullName }
    }
    if ($env:VULKAN_SDK -and (Test-Path (Join-Path $env:VULKAN_SDK "Lib\vulkan-1.lib"))) {
        # Only reuse env:VULKAN_SDK when its name doesn't explicitly belong to the other arch.
        $otherArch = if ($ArchName -eq "arm64") { "-x64" } else { "-arm64" }
        if (-not $env:VULKAN_SDK.ToLowerInvariant().EndsWith($otherArch)) {
            $candidates += $env:VULKAN_SDK
        }
    }
    if (Test-Path "C:\VulkanSDK") {
        $candidates += Get-ChildItem "C:\VulkanSDK" -Directory | Sort-Object Name -Descending | ForEach-Object { $_.FullName }
    }
    foreach ($c in $candidates) {
        if ((Test-Path (Join-Path $c "Lib\vulkan-1.lib")) -and (Test-Path (Join-Path $c "Bin\glslc.exe"))) {
            return $c
        }
    }
    return $null
}

function Get-VsEnvForArch {
    param([string]$ArchName)
    if (-not $VsPath) { return @{} }
    $vcvars = Join-Path $VsPath "VC\Auxiliary\Build\vcvarsall.bat"
    if (-not (Test-Path $vcvars)) { return @{} }
    $hostArch = if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "arm64" } else { "amd64" }
    $targetVcArch = if ($ArchName -eq "arm64") { "arm64" } else { "x64" }
    $pair = if ($hostArch -eq $targetVcArch) { $targetVcArch } else { "${hostArch}_${targetVcArch}" }

    $lines = cmd.exe /c "`"$vcvars`" $pair >nul 2>&1 && set"
    $envMap = @{}
    foreach ($line in $lines) {
        $eq = $line.IndexOf('=')
        if ($eq -gt 0) {
            $envMap[$line.Substring(0, $eq)] = $line.Substring($eq + 1)
        }
    }
    return $envMap
}

function Invoke-WithEnv {
    param([hashtable]$Overrides, [scriptblock]$Body)
    $saved = @{}
    foreach ($k in $Overrides.Keys) {
        $saved[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
        [Environment]::SetEnvironmentVariable($k, $Overrides[$k], "Process")
    }
    try {
        & $Body
    }
    finally {
        foreach ($k in $saved.Keys) {
            if ($null -eq $saved[$k]) {
                Remove-Item "Env:$k" -ErrorAction SilentlyContinue
            } else {
                [Environment]::SetEnvironmentVariable($k, $saved[$k], "Process")
            }
        }
    }
}

# Resolve list of (ArchName, TargetTriple) pairs to build.
$Jobs = @()
if (-not [string]::IsNullOrWhiteSpace($Target)) {
    $a = if ($Target -like "x86_64-*") { "x64" } else { "arm64" }
    $Jobs += ,@($a, $Target)
} elseif ($Arch -eq "both") {
    $Jobs += ,@("arm64", "aarch64-pc-windows-msvc")
    $Jobs += ,@("x64", "x86_64-pc-windows-msvc")
} elseif ($Arch -eq "x64") {
    $Jobs += ,@("x64", "x86_64-pc-windows-msvc")
} else {
    $Jobs += ,@("arm64", "aarch64-pc-windows-msvc")
}

$HostArch = if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "arm64" } else { "x64" }
$BindingsGenerated = $false

function Mount-ShortDrive {
    param([string]$TargetPath)
    if (-not (Test-Path $TargetPath)) {
        New-Item -ItemType Directory -Force -Path $TargetPath | Out-Null
    }
    foreach ($letter in @('J','K','L','M','X','Y','Z','W','V','U')) {
        if (-not (Test-Path "${letter}:\")) {
            & subst "${letter}:" $TargetPath
            if ($LASTEXITCODE -eq 0) {
                return "${letter}:"
            }
        }
    }
    return $null
}

$CargoTargetBase = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $Root "target" }
$AiRealTargetDir = Join-Path $CargoTargetBase "ai"
$AiShortDrive = Mount-ShortDrive -TargetPath $AiRealTargetDir
$AiTargetDir = if ($AiShortDrive) { "$AiShortDrive\" } else { $AiRealTargetDir }

Push-Location $Root
try {
    foreach ($job in $Jobs) {
        $archName = $job[0]
        $triple = $job[1]
        $cargoFlags = @("--target", $triple)
        if ($Release) { $cargoFlags += "--release" }

        Write-Host "=== Building Rust core for $archName ($Profile, $triple) ==="
        & cargo build -p jolta-ffi --lib @cargoFlags
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        $dllPath = Join-Path $CargoTargetBase "$triple\$Profile\jolta_ffi.dll"
        if (-not (Test-Path $dllPath)) {
            throw "Expected DLL not found: $dllPath"
        }

        $changedCs = 0
        if (-not $BindingsGenerated) {
            $workDir = Join-Path $CargoTargetBase "jolta-ffi-cs"
            if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir }
            New-Item -ItemType Directory -Force -Path $workDir | Out-Null

            Write-Host "Generating C# bindings with uniffi-bindgen-cs..."
            $uniffiConfig = Join-Path $Pkg "uniffi.toml"
            $bindgenArgs = @("--library", $dllPath, "--out-dir", $workDir, "--no-format")
            if (Test-Path $uniffiConfig) {
                $bindgenArgs += @("--config", $uniffiConfig)
            }
            & uniffi-bindgen-cs @bindgenArgs
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

            foreach ($file in (Get-ChildItem -Path $workDir -Filter "*.cs")) {
                if (Copy-IfChanged $file.FullName (Join-Path $GeneratedDir $file.Name)) {
                    $changedCs++
                }
            }
            $BindingsGenerated = $true
        }

        $archNativeDir = Join-Path $NativeDir $archName
        $changedDll = Copy-IfChanged $dllPath (Join-Path $archNativeDir "jolta_ffi.dll")
        if ($archName -eq $HostArch) {
            Copy-IfChanged $dllPath (Join-Path $NativeDir "jolta_ffi.dll") | Out-Null
        }

        Write-Host "Building jolta-cli and jolta-mcp ($Profile, $triple)..."
        & cargo build -p jolta-cli -p jolta-mcp @cargoFlags
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        # Build jolta-ai with dynamic-backends (portable ARM64 / multi-variant x64 CPU + optional Vulkan GPU).
        # Always release: llama.cpp is unusable in debug.
        # Uses the short subst drive ($AiTargetDir -> target\ai) so ggml-vulkan's nested ExternalProject
        # (vulkan-shaders-gen) stays well below Windows's 250-char CMake object path limit.
        $vkSdk = if ($NoVulkan) { $null } else { Find-VulkanSdk -ArchName $archName }
        $aiArgs = @("build", "-p", "jolta-ai", "--target", $triple, "--release")
        $envOverrides = @{
            "CARGO_TARGET_DIR" = $AiTargetDir
        }

        if ($vkSdk) {
            $aiArgs += @("--features", "vulkan")
            $envOverrides["VULKAN_SDK"] = $vkSdk
            $envOverrides["PATH"] = "$(Join-Path $vkSdk 'Bin');$($env:PATH)"
            Write-Host "Building jolta-ai (release, $triple, dynamic CPU variants + Vulkan GPU via $vkSdk)..."
        } else {
            Write-Host "Building jolta-ai (release, $triple, dynamic CPU variants, no Vulkan SDK found)..."
        }

        # On ARM64, GGML_CPU_ALL_VARIANTS doesn't support Windows yet upstream, so we enable
        # GGML_BACKEND_DL=ON and build TWO dynamic CPU backends via clang-cl + Ninja:
        #   1) ggml-cpu-armv80.dll (baseline armv8-a — runs on every Windows 10/11 ARM64 CPU)
        #   2) ggml-cpu-armv82-dotprod.dll (armv8.2-a+fp16+dotprod — selected at runtime by jolta-ai.exe)
        # plus optional ggml-vulkan.dll. ggml_backend_load_best("cpu") picks the best supported DLL at runtime.
        $clangCl = (Get-Command clang-cl.exe -ErrorAction SilentlyContinue)?.Source
        $ninja = (Get-Command ninja.exe -ErrorAction SilentlyContinue)?.Source
        if ($archName -eq "arm64" -and $clangCl -and $ninja) {
            $vsEnv = Get-VsEnvForArch -ArchName "arm64"
            foreach ($key in @("INCLUDE", "LIB", "LIBPATH")) {
                if ($vsEnv.ContainsKey($key)) { $envOverrides[$key] = $vsEnv[$key] }
            }
            if ($vsEnv.ContainsKey("Path")) {
                $prefix = if ($vkSdk) { "$(Join-Path $vkSdk 'Bin');$LocalLlvm;" } else { "$LocalLlvm;" }
                $envOverrides["PATH"] = "$prefix$($vsEnv['Path'])"
            }
            $envOverrides["CMAKE_GENERATOR"] = "Ninja"
            $envOverrides["CMAKE_C_COMPILER"] = $clangCl.Replace('\', '/')
            $envOverrides["CMAKE_CXX_COMPILER"] = $clangCl.Replace('\', '/')
            $envOverrides["CMAKE_C_COMPILER_TARGET"] = "aarch64-pc-windows-msvc"
            $envOverrides["CMAKE_CXX_COMPILER_TARGET"] = "aarch64-pc-windows-msvc"
            $envOverrides["CMAKE_SYSTEM_PROCESSOR"] = "ARM64"
            $envOverrides["CC_aarch64_pc_windows_msvc"] = $clangCl
            $envOverrides["CXX_aarch64_pc_windows_msvc"] = $clangCl
            $envOverrides["CXXFLAGS"] = "/EHsc"
            $envOverrides["GGML_BACKEND_DL"] = "ON"
            $envOverrides["GGML_CPU_ARM_ARCH"] = "armv8-a"
            Write-Host "  Using clang-cl + Ninja for ARM64 baseline (armv8-a) + dotprod (armv8.2-a+fp16+dotprod) + dynamic backends"
        } elseif ($archName -eq "x64") {
            # Use Ninja + MSVC x64 toolchain (from vcvarsall) so ggml-vulkan's nested ExternalProject
            # avoids MSBuild's deep .tlog paths and compiles all x64 CPU variants + Vulkan in parallel.
            $vsEnv = Get-VsEnvForArch -ArchName "x64"
            foreach ($key in @("INCLUDE", "LIB", "LIBPATH")) {
                if ($vsEnv.ContainsKey($key)) { $envOverrides[$key] = $vsEnv[$key] }
            }
            if ($vsEnv.ContainsKey("Path")) {
                $prefix = if ($vkSdk) { "$(Join-Path $vkSdk 'Bin');$LocalLlvm;" } else { "$LocalLlvm;" }
                $envOverrides["PATH"] = "$prefix$($vsEnv['Path'])"
            }
            if ($ninja) {
                $envOverrides["CMAKE_GENERATOR"] = "Ninja"
                $envOverrides["CMAKE_C_COMPILER"] = "cl.exe"
                $envOverrides["CMAKE_CXX_COMPILER"] = "cl.exe"
                $envOverrides["CXXFLAGS"] = "/EHsc"
            }
        }

        Invoke-WithEnv -Overrides $envOverrides -Body {
            & cargo @aiArgs
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }

        $archHelpersDir = Join-Path $HelpersDir $archName
        New-Item -ItemType Directory -Force -Path $archHelpersDir | Out-Null

        Copy-IfChanged (Join-Path $CargoTargetBase "$triple\$Profile\jolta.exe") (Join-Path $archHelpersDir "jolta.exe") | Out-Null
        Copy-IfChanged (Join-Path $CargoTargetBase "$triple\$Profile\jolta-mcp.exe") (Join-Path $archHelpersDir "jolta-mcp.exe") | Out-Null
        Copy-IfChanged (Join-Path $AiRealTargetDir "$triple\release\jolta-ai.exe") (Join-Path $archHelpersDir "jolta-ai.exe") | Out-Null

        # Copy llama.dll / ggml*.dll (runtime core libs + dynamic CPU variants + ggml-vulkan.dll).
        # Clear stale ggml*.dll from the arch helper folder first so removed variants don't linger.
        Get-ChildItem $archHelpersDir -Filter "ggml*.dll" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        $copiedBackends = @()
        $relDir = Join-Path $AiRealTargetDir "$triple\release"
        $copyBackendDll = {
            param([System.IO.FileInfo]$dll)
            $destName = if ($archName -eq "arm64" -and $dll.Name -eq "ggml-cpu.dll") { "ggml-cpu-armv80.dll" } else { $dll.Name }
            Copy-IfChanged $dll.FullName (Join-Path $archHelpersDir $destName) | Out-Null
            return $destName
        }
        foreach ($dll in (Get-ChildItem $relDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq "llama.dll" -or $_.Name -like "ggml*.dll" })) {
            $copiedBackends += (& $copyBackendDll $dll)
        }
        $sysBuildDir = Get-ChildItem (Join-Path $relDir "build") -Directory -Filter "llama-cpp-sys-2-*" -ErrorAction SilentlyContinue |
            Where-Object { Test-Path (Join-Path $_.FullName "out") } |
            Sort-Object LastWriteTime -Descending |
            Select-Object -First 1
        if ($sysBuildDir) {
            foreach ($sub in @("out\backends", "out\bin")) {
                $dirPath = Join-Path $sysBuildDir.FullName $sub
                if (Test-Path $dirPath) {
                    foreach ($dll in (Get-ChildItem $dirPath -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq "llama.dll" -or $_.Name -like "ggml*.dll" })) {
                        $copiedBackends += (& $copyBackendDll $dll)
                    }
                }
            }
        }

        # Build the optimized ARMv8.2+fp16+dotprod CPU backend DLL alongside the ARMv8.0 baseline.
        if ($archName -eq "arm64" -and $clangCl -and $ninja -and $sysBuildDir) {
            $cachePath = Join-Path $sysBuildDir.FullName "out\build\CMakeCache.txt"
            $llamaSrc = $null
            if (Test-Path $cachePath) {
                $match = Select-String -Path $cachePath -Pattern '^CMAKE_HOME_DIRECTORY:INTERNAL=(.+)$' | Select-Object -First 1
                if ($match) { $llamaSrc = $match.Matches[0].Groups[1].Value.Trim() }
            }
            if ($llamaSrc -and (Test-Path $llamaSrc)) {
                $optBuildDir = Join-Path $AiTargetDir "arm64-cpu-dotprod"
                if (Test-Path $optBuildDir) { Remove-Item -Recurse -Force $optBuildDir }
                $optEnv = @{}
                foreach ($k in $envOverrides.Keys) { $optEnv[$k] = $envOverrides[$k] }
                $optEnv["GGML_CPU_ARM_ARCH"] = "armv8.2-a+fp16+dotprod"
                $clangClSlash = $clangCl.Replace('\', '/')
                Write-Host "  Building ARM64 optimized CPU backend (ggml-cpu-armv82-dotprod.dll)..."
                Invoke-WithEnv -Overrides $optEnv -Body {
                    & cmake -S $llamaSrc -B $optBuildDir -G Ninja `
                        "-DCMAKE_BUILD_TYPE=Release" `
                        "-DCMAKE_C_COMPILER=$clangClSlash" `
                        "-DCMAKE_CXX_COMPILER=$clangClSlash" `
                        "-DCMAKE_C_COMPILER_TARGET=aarch64-pc-windows-msvc" `
                        "-DCMAKE_CXX_COMPILER_TARGET=aarch64-pc-windows-msvc" `
                        "-DCMAKE_SYSTEM_PROCESSOR=ARM64" `
                        "-DBUILD_SHARED_LIBS=ON" `
                        "-DGGML_BACKEND_DL=ON" `
                        "-DGGML_NATIVE=OFF" `
                        "-DGGML_CPU=ON" `
                        "-DGGML_CPU_ARM_ARCH=armv8.2-a+fp16+dotprod" `
                        "-DGGML_VULKAN=OFF" `
                        "-DGGML_OPENMP=OFF" `
                        "-DLLAMA_BUILD_TESTS=OFF" `
                        "-DLLAMA_BUILD_EXAMPLES=OFF" `
                        "-DLLAMA_BUILD_SERVER=OFF" `
                        "-DLLAMA_BUILD_TOOLS=OFF" `
                        "-DLLAMA_BUILD_APP=OFF" `
                        "-DLLAMA_BUILD_COMMON=OFF" `
                        "-DLLAMA_CURL=OFF"
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                    & cmake --build $optBuildDir --target ggml-cpu --parallel
                    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                }
                $optDll = Get-ChildItem -Path $optBuildDir -Recurse -Filter "ggml-cpu.dll" -File -ErrorAction SilentlyContinue | Select-Object -First 1
                if (-not $optDll) {
                    throw "Expected optimized ARM64 ggml-cpu.dll in $optBuildDir"
                }
                Copy-IfChanged $optDll.FullName (Join-Path $archHelpersDir "ggml-cpu-armv82-dotprod.dll") | Out-Null
                $copiedBackends += "ggml-cpu-armv82-dotprod.dll"
            }
        }

        # Keep top-level windows/Helpers mirrored with host arch for convenience scripts (leak-check, cli).
        if ($archName -eq $HostArch) {
            Copy-IfChanged (Join-Path $archHelpersDir "jolta.exe") (Join-Path $HelpersDir "jolta.exe") | Out-Null
            Copy-IfChanged (Join-Path $archHelpersDir "jolta-mcp.exe") (Join-Path $HelpersDir "jolta-mcp.exe") | Out-Null
            Copy-IfChanged (Join-Path $archHelpersDir "jolta-ai.exe") (Join-Path $HelpersDir "jolta-ai.exe") | Out-Null
        }

        $backendSummary = if ($copiedBackends.Count -gt 0) { ($copiedBackends | Sort-Object -Unique) -join ", " } else { "static" }
        Write-Host "Updated $archName ($Profile): DLL changed=$changedDll, C# changed=$changedCs, AI backends=[$backendSummary]"
    }
}
finally {
    Pop-Location
    if ($AiShortDrive) {
        & subst $AiShortDrive /D 2>$null | Out-Null
    }
}
