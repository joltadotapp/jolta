# Builds and packages Jolta for Windows (MSIX, portable ZIP, AppInstaller feed, SHA-256 checksums).
#
#   scripts/release.ps1                                          # arm64 unsigned build
#   scripts/release.ps1 -Arch arm64 -SkipCore                    # reuse existing Rust core/helpers
#   scripts/release.ps1 -Arch both -Version 0.7.12               # arm64 + x64
#   scripts/release.ps1 -CertThumbprint <SHA1>                   # sign with cert in Windows store
#   scripts/release.ps1 -PfxPath C:\certs\jolta.pfx -PfxPasswordEnv JOLTA_PFX_PASSWORD
[CmdletBinding()]
param(
    [ValidateSet("arm64", "x64", "both")]
    [string]$Arch = "arm64",

    [string]$Version = "",

    [switch]$SkipCore,

    [string]$CertThumbprint = "",

    [string]$PfxPath = "",

    [string]$PfxPasswordEnv = "",

    [string]$TimestampUrl = "http://timestamp.digicert.com",

    [string]$Publisher = "",

    [string]$ToastActivatorClsid = "4b9e6c8a-2f10-4f7c-9e2a-6d7a0c1b4e11",

    [string]$OutputDir = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Csproj = Join-Path $Root "windows\Jolta\Jolta.csproj"
$AssetsDir = Join-Path $Root "windows\Jolta\Assets"
$ManifestTemplate = Join-Path $Root "windows\Jolta\Package.appxmanifest.template"
$AppInstallerTemplate = Join-Path $Root "windows\Jolta\Jolta.appinstaller.template"
$HelpersDir = Join-Path $Root "windows\Helpers"
$NativeDir = Join-Path $Root "windows\JoltaFFI\native"

if (-not $OutputDir) {
    $OutputDir = Join-Path $Root "dist\windows"
}

if ($CertThumbprint -and $PfxPath) {
    throw "Specify either -CertThumbprint or -PfxPath, not both."
}

$ShouldSign = [bool]($CertThumbprint -or $PfxPath)

function Resolve-MsixVersion {
    param([string]$RequestedVersion, [string]$RepoRoot)

    $raw = $RequestedVersion.Trim()
    if (-not $raw) {
        try {
            $tag = (& git -C $RepoRoot describe --tags --abbrev=0 --match "v*" 2>$null)
            if ($LASTEXITCODE -eq 0 -and $tag) {
                $raw = ($tag | Select-Object -First 1).Trim()
            }
        } catch { }
    }
    if (-not $raw) {
        $cargoToml = Get-Content (Join-Path $RepoRoot "Cargo.toml") -Raw
        if ($cargoToml -match '(?ms)\[workspace\.package\].*?^\s*version\s*=\s*"([^"]+)"') {
            $raw = $Matches[1].Trim()
        }
    }
    if (-not $raw) {
        throw "Could not determine version from git tags or Cargo.toml; pass -Version explicitly."
    }

    $clean = $raw -replace '^v', ''
    if ($clean -match '^([0-9]+(?:\.[0-9]+){1,3})[-+].*$') {
        Write-Warning "Stripping pre-release/build metadata from '$raw' for MSIX 4-part version."
        $clean = $Matches[1]
    }

    $parts = @($clean.Split('.'))
    if ($parts.Count -lt 2 -or $parts.Count -gt 4) {
        throw "Version '$RequestedVersion' ('$clean') must have 2 to 4 numeric components."
    }
    while ($parts.Count -lt 4) {
        $parts += "0"
    }
    foreach ($p in $parts) {
        $n = 0
        if (-not [int]::TryParse($p, [ref]$n) -or $n -lt 0 -or $n -gt 65535) {
            throw "Invalid MSIX version component '$p' in '$clean' (must be 0..65535)."
        }
    }
    return ($parts -join ".")
}

function Find-WindowsSdkTool {
    param([string]$ToolName)

    $kitRoots = @(
        "C:\Program Files (x86)\Windows Kits\10\bin",
        "C:\Program Files\Windows Kits\10\bin"
    )
    $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $archOrder = switch ($hostArch) {
        "arm64" { @("arm64", "x64", "x86") }
        "x64"   { @("x64", "x86") }
        default { @("x86", "x64") }
    }

    foreach ($kitRoot in $kitRoots) {
        if (-not (Test-Path $kitRoot)) { continue }
        $versions = Get-ChildItem -Path $kitRoot -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } | Sort-Object { [Version]$_.Name } -Descending
        foreach ($verDir in $versions) {
            foreach ($archDir in $archOrder) {
                $candidate = Join-Path $verDir.FullName (Join-Path $archDir $ToolName)
                if (Test-Path $candidate) {
                    return $candidate
                }
            }
        }
    }

    $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }
    return $null
}

function Resolve-Publisher {
    param(
        [string]$ExplicitPublisher,
        [string]$Thumbprint,
        [string]$PfxFile,
        [string]$PfxPassword
    )

    if ($ExplicitPublisher) {
        return $ExplicitPublisher
    }

    if ($Thumbprint) {
        $norm = ($Thumbprint -replace '\s+', '').ToUpperInvariant()
        foreach ($store in @("Cert:\CurrentUser\My\$norm", "Cert:\LocalMachine\My\$norm")) {
            if (Test-Path $store) {
                $cert = Get-Item $store
                if ($cert.Subject) { return $cert.Subject }
            }
        }
        throw "Certificate with thumbprint '$Thumbprint' not found in CurrentUser\My or LocalMachine\My."
    }

    if ($PfxFile) {
        $resolvedPfx = (Resolve-Path $PfxFile).Path
        $cert = if ($PfxPassword) {
            [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile($resolvedPfx, $PfxPassword)
        } else {
            [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile($resolvedPfx, $null)
        }
        try {
            if ($cert.Subject) { return $cert.Subject }
        } finally {
            $cert.Dispose()
        }
    }

    return "CN=Jolta"
}

function Invoke-SignFile {
    param(
        [string]$SignToolPath,
        [string]$FilePath,
        [string]$Thumbprint,
        [string]$PfxFile,
        [string]$PfxPassword,
        [string]$TsUrl
    )

    $signArgs = @("sign", "/fd", "SHA256")
    if ($Thumbprint) {
        $signArgs += @("/sha1", ($Thumbprint -replace '\s+', ''))
    } elseif ($PfxFile) {
        $signArgs += @("/f", (Resolve-Path $PfxFile).Path)
        if ($PfxPassword) {
            $signArgs += @("/p", $PfxPassword)
        }
    }
    if ($TsUrl) {
        $signArgs += @("/tr", $TsUrl, "/td", "SHA256")
    }
    $signArgs += $FilePath

    Write-Host "Signing $(Split-Path -Leaf $FilePath)..."
    & $SignToolPath @signArgs
    if ($LASTEXITCODE -ne 0) {
        throw "signtool.exe failed on $FilePath (exit code $LASTEXITCODE)."
    }
}

function Find-FirstExisting {
    param([string[]]$Candidates)
    foreach ($c in $Candidates) {
        if ($c -and (Test-Path $c)) {
            return $c
        }
    }
    return $null
}

function Write-Utf8NoBom {
    param([string]$Path, [string]$Content)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

$MsixVersion = Resolve-MsixVersion -RequestedVersion $Version -RepoRoot $Root
$MakeAppx = Find-WindowsSdkTool "makeappx.exe"
if (-not $MakeAppx) {
    throw "makeappx.exe not found. Install the Windows 10/11 SDK."
}

$SignTool = $null
$PfxPassword = ""
if ($ShouldSign) {
    $SignTool = Find-WindowsSdkTool "signtool.exe"
    if (-not $SignTool) {
        throw "signtool.exe not found. Install the Windows 10/11 SDK."
    }
    if ($PfxPasswordEnv) {
        $PfxPassword = [Environment]::GetEnvironmentVariable($PfxPasswordEnv)
        if (-not $PfxPassword) {
            throw "Environment variable '$PfxPasswordEnv' is empty or not set."
        }
    }
}

$ResolvedPublisher = Resolve-Publisher -ExplicitPublisher $Publisher -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword
$XmlPublisher = [System.Security.SecurityElement]::Escape($ResolvedPublisher)

$ArchList = if ($Arch -eq "both") { @("arm64", "x64") } else { @($Arch) }
$ArchConfig = @{
    "arm64" = @{
        RustTarget     = "aarch64-pc-windows-msvc"
        Rid            = "win-arm64"
        DotnetPlatform = "ARM64"
    }
    "x64" = @{
        RustTarget     = "x86_64-pc-windows-msvc"
        Rid            = "win-x64"
        DotnetPlatform = "x64"
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path

Write-Host "Jolta Windows release"
Write-Host "  Version:   $MsixVersion"
Write-Host "  Arch:      $($ArchList -join ', ')"
Write-Host "  Publisher: $ResolvedPublisher"
Write-Host "  Signing:   $(if ($ShouldSign) { 'enabled' } else { 'unsigned (sideload/dev)' })"
Write-Host "  MakeAppx:  $MakeAppx"
Write-Host "  Output:    $OutputDir"

$ProducedFiles = New-Object System.Collections.Generic.List[string]

Push-Location $Root
try {
    foreach ($a in $ArchList) {
        $cfg = $ArchConfig[$a]
        $rustTarget = $cfg.RustTarget
        $rid = $cfg.Rid
        $dotnetPlatform = $cfg.DotnetPlatform

        Write-Host ""
        Write-Host "=== Packaging $a ($rid / $rustTarget) ==="

        if (-not $SkipCore) {
            & (Join-Path $PSScriptRoot "build-core.ps1") -Release -Arch $a
            if ($LASTEXITCODE -ne 0) {
                throw "scripts/build-core.ps1 failed for $a (exit code $LASTEXITCODE)."
            }
        }

        $stageDir = Join-Path $Root "target\release-stage-$a"
        if (Test-Path $stageDir) {
            Remove-Item -Recurse -Force $stageDir
        }
        New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

        try {
            $publishDirArg = ($stageDir.TrimEnd('\').Replace('\', '/')) + "/"
            Write-Host "Publishing Jolta.csproj ($dotnetPlatform, $rid, self-contained)..."
            & dotnet publish $Csproj `
                -c Release `
                -r $rid `
                --self-contained true `
                "-p:Platform=$dotnetPlatform" `
                "-p:PlatformTarget=$dotnetPlatform" `
                "-p:RuntimeIdentifier=$rid" `
                "-p:RuntimeIdentifiers=$rid" `
                "-p:PublishDir=$publishDirArg"
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed for $a (exit code $LASTEXITCODE)."
            }

            # Strip debug symbols from release payload.
            Get-ChildItem -Path $stageDir -Filter "*.pdb" -Recurse -File | Remove-Item -Force

            $archNativeDir = Join-Path $NativeDir $a
            $archHelpersDir = Join-Path $HelpersDir $a

            # Ensure Rust FFI DLL is staged.
            $ffiSrc = Find-FirstExisting @(
                (Join-Path $archNativeDir "jolta_ffi.dll"),
                (Join-Path $Root "target\$rustTarget\release\jolta_ffi.dll"),
                (Join-Path $NativeDir "jolta_ffi.dll")
            )
            if (-not $ffiSrc) {
                throw "Missing jolta_ffi.dll for $a. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            Copy-Item -Force $ffiSrc (Join-Path $stageDir "jolta_ffi.dll")

            # Stage Rust CLI in bin\jolta.exe (avoids NTFS case collision with Jolta.exe).
            $cliSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta.exe"),
                (Join-Path $Root "target\$rustTarget\release\jolta.exe"),
                (Join-Path $HelpersDir "jolta.exe")
            )
            if (-not $cliSrc) {
                throw "Missing jolta.exe for $a. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            $stageBin = Join-Path $stageDir "bin"
            New-Item -ItemType Directory -Force -Path $stageBin | Out-Null
            Copy-Item -Force $cliSrc (Join-Path $stageBin "jolta.exe")

            # Stage MCP stdio bridge at root (matches SettingsWindow.McpHelperPath and AppExecutionAlias).
            $mcpSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta-mcp.exe"),
                (Join-Path $Root "target\$rustTarget\release\jolta-mcp.exe"),
                (Join-Path $HelpersDir "jolta-mcp.exe")
            )
            if (-not $mcpSrc) {
                throw "Missing jolta-mcp.exe for $a. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            Copy-Item -Force $mcpSrc (Join-Path $stageDir "jolta-mcp.exe")

            # Stage local AI helper plus llama.dll and dynamic ggml*.dll backends (CPU variants + optional Vulkan GPU).
            $aiSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta-ai.exe"),
                (Join-Path $Root "target\ai\$rustTarget\release\jolta-ai.exe"),
                (Join-Path $Root "target\$rustTarget\release\jolta-ai.exe"),
                (Join-Path $HelpersDir "jolta-ai.exe")
            )
            if ($aiSrc) {
                Copy-Item -Force $aiSrc (Join-Path $stageDir "jolta-ai.exe")
            } else {
                Write-Warning "jolta-ai.exe not found for $a; local on-device AI will be unavailable in this package."
            }

            foreach ($aiDllDir in @(
                $archHelpersDir,
                (Join-Path $Root "target\ai\$rustTarget\release")
            )) {
                if (Test-Path $aiDllDir) {
                    Get-ChildItem -Path $aiDllDir -File -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -eq "llama.dll" -or $_.Name -like "ggml*.dll" } |
                        ForEach-Object {
                            Copy-Item -Force $_.FullName (Join-Path $stageDir $_.Name)
                        }
                }
            }

            # Stage Windows icon and MSIX visual assets.
            if (-not (Test-Path $AssetsDir)) {
                throw "Missing Assets directory: $AssetsDir"
            }
            $stageAssets = Join-Path $stageDir "Assets"
            New-Item -ItemType Directory -Force -Path $stageAssets | Out-Null
            Copy-Item -Force (Join-Path $AssetsDir "*") $stageAssets

            # Authenticode-sign executables and native DLLs before zipping/packing.
            if ($ShouldSign) {
                $signTargets = [System.Collections.Generic.List[string]]@(
                    (Join-Path $stageDir "Jolta.exe"),
                    (Join-Path $stageDir "jolta_ffi.dll"),
                    (Join-Path $stageDir "jolta-mcp.exe"),
                    (Join-Path $stageDir "jolta-ai.exe"),
                    (Join-Path $stageBin "jolta.exe")
                )
                Get-ChildItem -Path $stageDir -File -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -eq "llama.dll" -or $_.Name -like "ggml*.dll" } |
                    ForEach-Object { $signTargets.Add($_.FullName) }
                foreach ($targetFile in $signTargets) {
                    if (Test-Path $targetFile) {
                        Invoke-SignFile -SignToolPath $SignTool -FilePath $targetFile -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -TsUrl $TimestampUrl
                    }
                }
            }

            # Create portable ZIP before writing MSIX-only AppxManifest.xml.
            $zipPath = Join-Path $OutputDir "Jolta-$MsixVersion-$a-portable.zip"
            if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
            Write-Host "Creating portable ZIP: $(Split-Path -Leaf $zipPath)..."
            [System.IO.Compression.ZipFile]::CreateFromDirectory(
                $stageDir,
                $zipPath,
                [System.IO.Compression.CompressionLevel]::Optimal,
                $false
            )
            $ProducedFiles.Add($zipPath)

            # Render AppxManifest.xml from template and pack MSIX.
            $manifestContent = (Get-Content -Path $ManifestTemplate -Raw) `
                -replace '\{\{VERSION\}\}', $MsixVersion `
                -replace '\{\{ARCH\}\}', $a `
                -replace '\{\{PUBLISHER\}\}', $XmlPublisher `
                -replace '\{\{TOAST_ACTIVATOR_CLSID\}\}', $ToastActivatorClsid
            Write-Utf8NoBom -Path (Join-Path $stageDir "AppxManifest.xml") -Content $manifestContent

            $msixPath = Join-Path $OutputDir "Jolta-$MsixVersion-$a.msix"
            if (Test-Path $msixPath) { Remove-Item -Force $msixPath }
            Write-Host "Packing MSIX: $(Split-Path -Leaf $msixPath)..."
            & $MakeAppx pack /o /d $stageDir /p $msixPath
            if ($LASTEXITCODE -ne 0) {
                throw "makeappx.exe failed for $a (exit code $LASTEXITCODE)."
            }

            if ($ShouldSign) {
                Invoke-SignFile -SignToolPath $SignTool -FilePath $msixPath -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -TsUrl $TimestampUrl
            }
            $ProducedFiles.Add($msixPath)

            # Render AppInstaller auto-update feed XML.
            $appInstallerContent = (Get-Content -Path $AppInstallerTemplate -Raw) `
                -replace '\{\{VERSION\}\}', $MsixVersion `
                -replace '\{\{ARCH\}\}', $a `
                -replace '\{\{PUBLISHER\}\}', $XmlPublisher
            $appInstallerPath = Join-Path $OutputDir "Jolta-$a.appinstaller"
            Write-Utf8NoBom -Path $appInstallerPath -Content $appInstallerContent
            $ProducedFiles.Add($appInstallerPath)
        }
        finally {
            if (Test-Path $stageDir) {
                Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
            }
        }
    }

    # Write SHA-256 checksums for all artifacts generated in this run.
    $checksumLines = foreach ($filePath in $ProducedFiles) {
        $hash = (Get-FileHash -Algorithm SHA256 -Path $filePath).Hash.ToLowerInvariant()
        "$hash  $(Split-Path -Leaf $filePath)"
    }
    $checksumPath = Join-Path $OutputDir "SHA256SUMS.txt"
    Write-Utf8NoBom -Path $checksumPath -Content (($checksumLines -join "`n") + "`n")
    $ProducedFiles.Add($checksumPath)

    Write-Host ""
    Write-Host "Release artifacts written to ${OutputDir}:"
    foreach ($f in $ProducedFiles) {
        $item = Get-Item $f
        $sizeMb = [Math]::Round($item.Length / 1MB, 2)
        Write-Host ("  {0,-44} {1,8} MB" -f $item.Name, $sizeMb)
    }
}
finally {
    Pop-Location
}
