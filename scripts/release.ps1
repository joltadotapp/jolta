# Builds and packages Jolta for Windows (Setup EXE, portable ZIP, latest.json update feed,
# SHA-256 checksums, and optional MSIX), and optionally publishes a signed release to
# jolta.app (Cloudflare R2) and GitHub Releases.
#
#   scripts/release.ps1                                          # arm64 unsigned build
#   scripts/release.ps1 -Arch arm64 -SkipCore                    # reuse existing Rust core/helpers
#   scripts/release.ps1 -Arch both -Version 0.7.13               # arm64 + x64 local package
#   scripts/release.ps1 -CertThumbprint <SHA1>                   # sign with cert in Windows store
#   scripts/release.ps1 -PfxPath C:\certs\jolta.pfx -PfxPasswordEnv JOLTA_PFX_PASSWORD
#   scripts/release.ps1 -ArtifactSigningMetadata windows\artifact-signing-metadata.json
#                                                                # sign with Azure Artifact Signing (OIDC / az login)
#   scripts/release.ps1 -Version 0.7.16 -Public -ArtifactSigningMetadata windows\artifact-signing-metadata.json
#                                                                # sign arm64 + x64, upload to jolta.app & GitHub
[CmdletBinding()]
param(
    [ValidateSet("arm64", "x64", "both")]
    [string]$Arch = "arm64",

    [string]$Version = "",

    [switch]$Public,

    [switch]$PortableOnly,

    [switch]$IncludeMsix,

    [string]$FeedBaseUrl = "https://jolta.app/updates/windows/",

    [switch]$SkipCore,

    [string]$CertThumbprint = "",

    [string]$PfxPath = "",

    [string]$PfxPasswordEnv = "",

    [string]$ArtifactSigningMetadata = "",

    [string]$ArtifactSigningDlib = "",

    [string]$TimestampUrl = "http://timestamp.digicert.com",

    [string]$Publisher = "",

    [string]$ToastActivatorClsid = "4b9e6c8a-2f10-4f7c-9e2a-6d7a0c1b4e11",

    [string]$ClientsFile = "",

    [switch]$AllowMissingOAuth,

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
$InnoScript = Join-Path $Root "windows\Jolta\Jolta.iss"
$HelpersDir = Join-Path $Root "windows\Helpers"
$NativeDir = Join-Path $Root "windows\JoltaFFI\native"

$PublicFeedUrl = "https://jolta.app/updates/windows/"
$FeedBaseUrl = $FeedBaseUrl.Trim()
if (-not $FeedBaseUrl) {
    $FeedBaseUrl = $PublicFeedUrl
}
if (-not $FeedBaseUrl.EndsWith("/")) {
    $FeedBaseUrl += "/"
}
if ($FeedBaseUrl -notmatch '^https?://') {
    throw "Invalid -FeedBaseUrl '$FeedBaseUrl'. Expected an https:// (or http:// for local testing) URL."
}

if ($Public -and -not $PSBoundParameters.ContainsKey("Arch")) {
    $Arch = "both"
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $Root "dist\windows"
}

$DefaultArtifactSigningPublisher = "CN=Layer7, O=Layer7, L=Zedelgem, S=West-Vlaanderen, C=BE"
$DefaultArtifactSigningTimestampUrl = "http://timestamp.acs.microsoft.com"

$signingModeCount = @($CertThumbprint, $PfxPath, $ArtifactSigningMetadata | Where-Object { $_ }).Count
if ($signingModeCount -gt 1) {
    throw "Specify only one signing mode: -CertThumbprint, -PfxPath, or -ArtifactSigningMetadata."
}

$UseArtifactSigning = [bool]$ArtifactSigningMetadata
if ($UseArtifactSigning -and -not $PSBoundParameters.ContainsKey("TimestampUrl")) {
    $TimestampUrl = $DefaultArtifactSigningTimestampUrl
}
if ($UseArtifactSigning -and -not $TimestampUrl.Trim()) {
    throw "Azure Artifact Signing issues short-lived certificates and requires a -TimestampUrl (for example, $DefaultArtifactSigningTimestampUrl)."
}

$ShouldSign = [bool]($CertThumbprint -or $PfxPath -or $UseArtifactSigning)
if ($ShouldSign -and $AllowMissingOAuth) {
    throw "-AllowMissingOAuth cannot be used with signed releases."
}
if ($Public) {
    if (-not $Version.Trim()) {
        throw "-Public requires an explicit -Version (for example, -Version 0.7.16)."
    }
    if (-not $ShouldSign -and -not $PortableOnly) {
        throw "-Public requires a signed release (-ArtifactSigningMetadata, -CertThumbprint, or -PfxPath), or pass -PortableOnly to publish portable ZIPs only."
    }
    if ($AllowMissingOAuth) {
        throw "-AllowMissingOAuth cannot be used with -Public releases."
    }
    if ($FeedBaseUrl -ne $PublicFeedUrl) {
        throw "-Public releases must use the public feed URL ($PublicFeedUrl)."
    }
}

function Read-EnvValueFromFile {
    param([string]$FilePath, [string]$Key)
    if (-not $FilePath -or -not (Test-Path $FilePath)) { return "" }
    foreach ($line in (Get-Content -Path $FilePath)) {
        if ($line -match "^\s*$([regex]::Escape($Key))\s*=\s*(.+?)\s*$") {
            return $Matches[1].Trim().Trim('"').Trim("'")
        }
    }
    return ""
}

function Resolve-OAuthClients {
    param([string]$ExplicitFile)
    $file = $ExplicitFile
    if (-not $file -and $env:JOLTA_CLIENTS_FILE) { $file = $env:JOLTA_CLIENTS_FILE }
    if (-not $file) {
        $devidFile = Join-Path $env:USERPROFILE "jolta-devid\oauth-clients.env"
        $localAppFile = Join-Path $env:LOCALAPPDATA "Jolta\oauth-clients.env"
        $file = if (Test-Path $devidFile) { $devidFile } elseif (Test-Path $localAppFile) { $localAppFile } else { $devidFile }
    }

    $googleId = if ($env:JOLTA_GOOGLE_CLIENT_ID) { $env:JOLTA_GOOGLE_CLIENT_ID.Trim() } else { Read-EnvValueFromFile -FilePath $file -Key "GOOGLE_CLIENT_ID" }
    $googleSecret = if ($env:JOLTA_GOOGLE_CLIENT_SECRET) { $env:JOLTA_GOOGLE_CLIENT_SECRET.Trim() } else { Read-EnvValueFromFile -FilePath $file -Key "GOOGLE_CLIENT_SECRET" }
    $msId = if ($env:JOLTA_MICROSOFT_CLIENT_ID) { $env:JOLTA_MICROSOFT_CLIENT_ID.Trim() } else { Read-EnvValueFromFile -FilePath $file -Key "MICROSOFT_CLIENT_ID" }

    return @{
        File            = $file
        GoogleId        = $googleId
        GoogleSecret    = $googleSecret
        MicrosoftId     = $msId
        Complete        = [bool]($googleId -and $googleSecret -and $msId)
    }
}

function Get-PeArchitecture {
    param([string]$FilePath)
    if (-not (Test-Path $FilePath)) {
        throw "Expected binary missing: $FilePath"
    }
    $bytes = [System.IO.File]::ReadAllBytes($FilePath)
    if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "Not a valid PE binary (missing MZ header): $FilePath"
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $bytes.Length -or
        $bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or
        $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        throw "Not a valid PE binary (missing PE signature): $FilePath"
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    switch ($machine) {
        0xAA64 { return "arm64" }
        0x8664 { return "x64" }
        0x014C { return "x86" }
        default { return ("unknown(0x{0:X4})" -f $machine) }
    }
}

function Assert-PeArchitecture {
    param([string]$FilePath, [string]$ExpectedArch)
    $actual = Get-PeArchitecture -FilePath $FilePath
    if ($actual -ne $ExpectedArch) {
        throw ("Architecture mismatch in {0}: expected {1}, found {2}." -f $FilePath, $ExpectedArch, $actual)
    }
}

function Assert-DllContainsOAuthClients {
    param([string]$DllPath, [hashtable]$OAuth)
    $bytes = [System.IO.File]::ReadAllBytes($DllPath)
    $latin = [System.Text.Encoding]::Latin1.GetString($bytes)
    if (-not $latin.Contains($OAuth.GoogleId) -or -not $latin.Contains($OAuth.GoogleSecret) -or -not $latin.Contains($OAuth.MicrosoftId)) {
        throw "Staged $DllPath was compiled without all configured OAuth client settings (Google ID, Google Secret, Microsoft ID). Re-run without -SkipCore (or set JOLTA_GOOGLE_CLIENT_ID / JOLTA_GOOGLE_CLIENT_SECRET / JOLTA_MICROSOFT_CLIENT_ID)."
    }
}

function Find-VcRedistCrtDir {
    param([string]$ArchName)
    $vsBases = @(
        "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Redist\MSVC",
        "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Redist\MSVC",
        "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Redist\MSVC",
        "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Redist\MSVC"
    )
    foreach ($base in $vsBases) {
        if (-not (Test-Path $base)) { continue }
        $versions = Get-ChildItem -Path $base -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+' } |
            Sort-Object Name -Descending
        foreach ($v in $versions) {
            $candidate = Join-Path $v.FullName "$ArchName\Microsoft.VC143.CRT"
            if (Test-Path (Join-Path $candidate "vcruntime140.dll")) {
                return $candidate
            }
        }
    }
    return $null
}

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
    param(
        [string]$ToolName,
        [string]$PreferredArch = ""
    )

    $kitRoots = @(
        "C:\Program Files (x86)\Windows Kits\10\bin",
        "C:\Program Files\Windows Kits\10\bin"
    )
    if ($PreferredArch) {
        $archOrder = @($PreferredArch.ToLowerInvariant())
    } else {
        $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
        $archOrder = switch ($hostArch) {
            "arm64" { @("arm64", "x64", "x86") }
            "x64"   { @("x64", "x86") }
            default { @("x86", "x64") }
        }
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

    if (-not $PreferredArch) {
        $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
        if ($cmd) {
            return $cmd.Source
        }
    }
    return $null
}

function Find-ArtifactSigningDlib {
    param([string]$ExplicitPath = "")

    $direct = if ($ExplicitPath) { $ExplicitPath } elseif ($env:ARTIFACT_SIGNING_DLIB) { $env:ARTIFACT_SIGNING_DLIB } else { "" }
    if ($direct) {
        if (-not (Test-Path $direct)) {
            throw "Artifact Signing dlib not found at '$direct'."
        }
        return (Resolve-Path $direct).Path
    }

    $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $archOrder = switch ($hostArch) {
        "arm64" { @("arm64", "x64", "x86") }
        "x64"   { @("x64", "x86") }
        default { @("x86", "x64") }
    }

    $roots = @(
        (Join-Path $env:LOCALAPPDATA "Microsoft\MicrosoftArtifactSigningClientTools"),
        (Join-Path $env:LOCALAPPDATA "Microsoft\MicrosoftTrustedSigningClientTools"),
        (Join-Path $env:APPDATA "Microsoft\MicrosoftArtifactSigningClientTools"),
        (Join-Path $env:APPDATA "Microsoft\MicrosoftTrustedSigningClientTools"),
        "C:\Program Files\MicrosoftArtifactSigningClientTools",
        "C:\Program Files\MicrosoftTrustedSigningClientTools",
        "C:\Program Files (x86)\MicrosoftArtifactSigningClientTools",
        "C:\Program Files (x86)\MicrosoftTrustedSigningClientTools"
    )

    foreach ($root in $roots) {
        if (-not $root -or -not (Test-Path $root)) { continue }
        foreach ($archDir in $archOrder) {
            $archCandidate = Join-Path $root (Join-Path $archDir "Azure.CodeSigning.Dlib.dll")
            if (Test-Path $archCandidate) {
                return (Resolve-Path $archCandidate).Path
            }
        }
        $flatCandidate = Join-Path $root "Azure.CodeSigning.Dlib.dll"
        if (Test-Path $flatCandidate) {
            return (Resolve-Path $flatCandidate).Path
        }
        $nested = Get-ChildItem -Path $root -Recurse -Filter "Azure.CodeSigning.Dlib.dll" -File -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($nested) {
            return $nested.FullName
        }
    }

    $nugetBase = Join-Path $env:USERPROFILE ".nuget\packages\microsoft.trusted.signing.client"
    if (Test-Path $nugetBase) {
        $versions = Get-ChildItem -Path $nugetBase -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending
        foreach ($ver in $versions) {
            foreach ($archDir in $archOrder) {
                $candidate = Join-Path $ver.FullName "bin\$archDir\Azure.CodeSigning.Dlib.dll"
                if (Test-Path $candidate) {
                    return (Resolve-Path $candidate).Path
                }
            }
        }
    }

    return $null
}

function Find-DotnetRootForArch {
    param([string]$TargetArch)

    $candidates = New-Object System.Collections.Generic.List[string]
    if ($TargetArch -eq "x64") {
        if ($env:DOTNET_ROOT_X64) { $candidates.Add($env:DOTNET_ROOT_X64) }
        $candidates.Add((Join-Path $env:USERPROFILE ".dotnet-x64"))
        $candidates.Add("C:\Program Files\dotnet\x64")
    } elseif ($TargetArch -eq "arm64") {
        if ($env:DOTNET_ROOT_ARM64) { $candidates.Add($env:DOTNET_ROOT_ARM64) }
    }
    if ($env:DOTNET_ROOT) { $candidates.Add($env:DOTNET_ROOT) }
    $candidates.Add("C:\Program Files\dotnet")
    $candidates.Add((Join-Path $env:USERPROFILE ".dotnet"))
    if ($TargetArch -eq "x86") {
        $candidates.Add("C:\Program Files (x86)\dotnet")
    }

    $seen = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    foreach ($dir in $candidates) {
        if (-not $dir -or -not $seen.Add($dir)) { continue }
        $dotnetExe = Join-Path $dir "dotnet.exe"
        if (-not (Test-Path $dotnetExe)) { continue }
        if ((Get-PeArchitecture -FilePath $dotnetExe) -eq $TargetArch) {
            $runtimeBase = Join-Path $dir "shared\Microsoft.NETCore.App"
            if (Test-Path $runtimeBase) {
                $hasNet8OrNewer = Get-ChildItem -Path $runtimeBase -Directory -ErrorAction SilentlyContinue |
                    Where-Object { $_.Name -match '^(\d+)\.' -and [int]$Matches[1] -ge 8 } |
                    Select-Object -First 1
                if ($hasNet8OrNewer) {
                    return (Resolve-Path $dir).Path
                }
            }
        }
    }
    return $null
}

function Resolve-Publisher {
    param(
        [string]$ExplicitPublisher,
        [string]$Thumbprint,
        [string]$PfxFile,
        [string]$PfxPassword,
        [bool]$ArtifactSigning
    )

    if ($ExplicitPublisher) {
        return $ExplicitPublisher
    }

    if ($ArtifactSigning) {
        return $DefaultArtifactSigningPublisher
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

function Get-SignArgs {
    param(
        [string]$Thumbprint,
        [string]$PfxFile,
        [string]$PfxPassword,
        [string]$MetadataPath,
        [string]$DlibPath,
        [string]$TsUrl
    )

    $signArgs = @("sign", "/v", "/fd", "SHA256")
    if ($TsUrl) {
        $signArgs += @("/tr", $TsUrl, "/td", "SHA256")
    }
    if ($MetadataPath) {
        $signArgs += @("/dlib", $DlibPath, "/dmdf", $MetadataPath)
    } elseif ($Thumbprint) {
        $signArgs += @("/sha1", ($Thumbprint -replace '\s+', ''))
    } elseif ($PfxFile) {
        $signArgs += @("/f", (Resolve-Path $PfxFile).Path)
        if ($PfxPassword) {
            $signArgs += @("/p", $PfxPassword)
        }
    }
    return ,$signArgs
}

# Inno Setup signs the uninstaller it embeds in Setup.exe by running this command,
# with $f replaced by the quoted file name and $q by a quote character.
function Get-InnoSignCommand {
    param(
        [string]$SignToolPath,
        [string[]]$SignArgs
    )

    $parts = @('$q' + $SignToolPath + '$q')
    foreach ($arg in $SignArgs) {
        if ($arg -match '[\s"]') {
            $parts += ('$q' + $arg + '$q')
        } else {
            $parts += $arg
        }
    }
    $parts += '$f'
    return ($parts -join ' ')
}

function Invoke-SignFile {
    param(
        [string]$SignToolPath,
        [string]$FilePath,
        [string]$Thumbprint,
        [string]$PfxFile,
        [string]$PfxPassword,
        [string]$MetadataPath,
        [string]$DlibPath,
        [string]$DlibDotnetRoot,
        [string]$TsUrl
    )

    $signArgs = Get-SignArgs -Thumbprint $Thumbprint -PfxFile $PfxFile -PfxPassword $PfxPassword -MetadataPath $MetadataPath -DlibPath $DlibPath -TsUrl $TsUrl
    $signArgs += $FilePath

    Write-Host "Signing $(Split-Path -Leaf $FilePath)..."
    $prevDotnetRoot = $env:DOTNET_ROOT
    try {
        if ($DlibDotnetRoot) {
            $env:DOTNET_ROOT = $DlibDotnetRoot
        }
        & $SignToolPath @signArgs
        if ($LASTEXITCODE -ne 0) {
            throw "signtool.exe failed on $FilePath (exit code $LASTEXITCODE)."
        }
    } finally {
        $env:DOTNET_ROOT = $prevDotnetRoot
    }
}

function Assert-SignedFile {
    param(
        [string]$SignToolPath,
        [string]$FilePath,
        [string]$ExpectedPublisher,
        [bool]$RequireTimestamp = $true
    )

    Write-Host "Verifying signature on $(Split-Path -Leaf $FilePath)..."
    $output = (& $SignToolPath verify /pa /v $FilePath 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "signtool verify /pa /v failed on ${FilePath}:`n$output"
    }
    if ($RequireTimestamp -and $output -notmatch 'The signature is timestamped:|Timestamp:') {
        throw "Signed file $FilePath is missing a verified RFC 3161 timestamp:`n$output"
    }
    if ($ExpectedPublisher -match '(?:^|,\s*)CN=([^,]+)') {
        $expectedCn = $Matches[1].Trim()
        if ($expectedCn -and $output -notmatch [regex]::Escape($expectedCn)) {
            throw "Signed file $FilePath does not show expected signer '$expectedCn':`n$output"
        }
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

function Resolve-WranglerPath {
    param([string]$RepoRoot)
    $siteDir = Join-Path $RepoRoot "site"
    $candidates = @(
        (Join-Path $siteDir "node_modules\.bin\wrangler.cmd"),
        (Join-Path $siteDir "node_modules\.bin\wrangler")
    )
    $found = Find-FirstExisting $candidates
    if (-not $found) {
        Write-Host "Installing Cloudflare wrangler in site/..."
        & npm --prefix $siteDir ci --no-fund --no-audit
        if ($LASTEXITCODE -ne 0) {
            throw "npm --prefix site ci failed (exit code $LASTEXITCODE)."
        }
        $found = Find-FirstExisting $candidates
    }
    if (-not $found) {
        throw "wrangler not found under $siteDir\node_modules\.bin."
    }
    return $found
}

function Test-RemoteUrlExists {
    param([string]$Url)
    try {
        $resp = Invoke-WebRequest -Uri $Url -Method Head -MaximumRedirection 5 -UseBasicParsing -ErrorAction Stop
        return ($resp.StatusCode -ge 200 -and $resp.StatusCode -lt 300)
    } catch {
        $status = $null
        if ($_.Exception -and $_.Exception.Response) {
            try { $status = [int]$_.Exception.Response.StatusCode } catch { }
        }
        if ($status -eq 404) {
            return $false
        }
        throw "Could not check '$Url': $($_.Exception.Message)"
    }
}

function Invoke-R2Put {
    param(
        [string]$WranglerPath,
        [string]$WranglerConfig,
        [string]$Key,
        [string]$FilePath,
        [string]$ContentType
    )
    Write-Host "Uploading jolta-releases/$Key..."
    & $WranglerPath r2 object put "jolta-releases/$Key" --file $FilePath --content-type $ContentType --remote --config $WranglerConfig | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "wrangler r2 object put failed for $Key (exit code $LASTEXITCODE)."
    }
}

$OAuth = Resolve-OAuthClients -ExplicitFile $ClientsFile
if (-not $OAuth.Complete) {
    if (-not $AllowMissingOAuth) {
        throw ("OAuth client settings missing. Put GOOGLE_CLIENT_ID, GOOGLE_CLIENT_SECRET, and MICROSOFT_CLIENT_ID in '{0}' (or set JOLTA_GOOGLE_CLIENT_ID, JOLTA_GOOGLE_CLIENT_SECRET, JOLTA_MICROSOFT_CLIENT_ID). Pass -AllowMissingOAuth only for local unsigned dev builds." -f $OAuth.File)
    }
    Write-Warning "Building unsigned dev package without embedded OAuth client IDs (-AllowMissingOAuth)."
} else {
    $env:JOLTA_GOOGLE_CLIENT_ID = $OAuth.GoogleId
    $env:JOLTA_GOOGLE_CLIENT_SECRET = $OAuth.GoogleSecret
    $env:JOLTA_MICROSOFT_CLIENT_ID = $OAuth.MicrosoftId
}

function Find-InnoSetupCompiler {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 7\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 7\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 7\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) {
            return (Resolve-Path $c).Path
        }
    }
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$MsixVersion = Resolve-MsixVersion -RequestedVersion $Version -RepoRoot $Root
$TagVersion = if ($Version.Trim()) { $Version.Trim() -replace '^v', '' } else { $MsixVersion }
$Iscc = $null
$MakeAppx = $null
if (-not $PortableOnly) {
    $Iscc = Find-InnoSetupCompiler
    if (-not $Iscc) {
        throw "Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 7 (https://github.com/jrsoftware/issrc/releases/latest)."
    }
    if ($IncludeMsix) {
        $MakeAppx = Find-WindowsSdkTool "makeappx.exe"
        if (-not $MakeAppx) {
            throw "makeappx.exe not found. Install the Windows 10/11 SDK."
        }
    }
}

$SignTool = $null
$SignToolArch = ""
$PfxPassword = ""
$ResolvedMetadataPath = ""
$ResolvedDlibPath = ""
$DlibArch = ""
$DlibDotnetRoot = ""
$SigningSummary = "unsigned (sideload/dev)"
if ($ShouldSign) {
    if ($UseArtifactSigning) {
        if (-not (Test-Path $ArtifactSigningMetadata)) {
            throw "Artifact Signing metadata file not found: $ArtifactSigningMetadata"
        }
        $ResolvedMetadataPath = (Resolve-Path $ArtifactSigningMetadata).Path
        $metaObj = Get-Content -Path $ResolvedMetadataPath -Raw | ConvertFrom-Json
        foreach ($prop in @("Endpoint", "CodeSigningAccountName", "CertificateProfileName")) {
            if (-not $metaObj.PSObject.Properties[$prop] -or -not ([string]$metaObj.$prop).Trim()) {
                throw "Artifact Signing metadata '$ResolvedMetadataPath' is missing required field '$prop'."
            }
        }
        $ResolvedDlibPath = Find-ArtifactSigningDlib -ExplicitPath $ArtifactSigningDlib
        if (-not $ResolvedDlibPath) {
            throw "Azure.CodeSigning.Dlib.dll not found. Install 'Microsoft.Azure.ArtifactSigningClientTools' (or Microsoft.Trusted.Signing.Client) or pass -ArtifactSigningDlib <path>."
        }
        $DlibArch = Get-PeArchitecture -FilePath $ResolvedDlibPath
        $DlibDotnetRoot = Find-DotnetRootForArch -TargetArch $DlibArch
        if (-not $DlibDotnetRoot) {
            throw "No $DlibArch .NET 8+ runtime found for Azure.CodeSigning.Dlib.dll ($DlibArch). Install one (for example: dotnet-install.ps1 -Runtime dotnet -Channel 8.0 -Architecture $DlibArch -InstallDir `"$env:USERPROFILE\.dotnet-$DlibArch`")."
        }
        $SignTool = Find-WindowsSdkTool -ToolName "signtool.exe" -PreferredArch $DlibArch
        if (-not $SignTool) {
            throw "signtool.exe ($DlibArch) not found to match $ResolvedDlibPath. Install the Windows 10/11 SDK."
        }
        $SignToolArch = Get-PeArchitecture -FilePath $SignTool
        if ($SignToolArch -ne $DlibArch) {
            throw "signtool.exe ($SignToolArch) does not match Azure.CodeSigning.Dlib.dll ($DlibArch)."
        }
        $SigningSummary = "Azure Artifact Signing ($($metaObj.CodeSigningAccountName)/$($metaObj.CertificateProfileName) via $($metaObj.Endpoint))"
    } else {
        $SignTool = Find-WindowsSdkTool "signtool.exe"
        if (-not $SignTool) {
            throw "signtool.exe not found. Install the Windows 10/11 SDK."
        }
        $SignToolArch = Get-PeArchitecture -FilePath $SignTool
        if ($PfxPasswordEnv) {
            $PfxPassword = [Environment]::GetEnvironmentVariable($PfxPasswordEnv)
            if (-not $PfxPassword) {
                throw "Environment variable '$PfxPasswordEnv' is empty or not set."
            }
        }
        $SigningSummary = if ($CertThumbprint) { "certificate store ($CertThumbprint)" } else { "PFX ($PfxPath)" }
    }
}

$ResolvedPublisher = Resolve-Publisher -ExplicitPublisher $Publisher -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -ArtifactSigning $UseArtifactSigning
$XmlPublisher = [System.Security.SecurityElement]::Escape($ResolvedPublisher)
$XmlFeedBaseUrl = [System.Security.SecurityElement]::Escape($FeedBaseUrl)

$ArchList = if ($Arch -eq "both") { @("arm64", "x64") } else { @($Arch) }
$Wrangler = $null
$WranglerConfig = Join-Path $Root "site\wrangler.jsonc"
$TagExists = $false

if ($Public) {
    if ($TagVersion -match '\s') {
        throw "Invalid -Version '$Version': version cannot contain whitespace."
    }
    $Wrangler = Resolve-WranglerPath -RepoRoot $Root
    $whoamiOut = (& $Wrangler whoami --config $WranglerConfig 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $whoamiOut -notmatch "You are logged in") {
        throw "Log in to Cloudflare first: cd site && npx wrangler login"
    }
    $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $ghCmd) {
        throw "GitHub CLI (gh) not found. Install gh and run 'gh auth login'."
    }
    & gh auth status *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "Log in to GitHub first: gh auth login"
    }
    $dirty = (& git -C $Root status --porcelain)
    if ($dirty) {
        throw "Commit first: a public release is built from a clean tree."
    }
    & git -C $Root fetch -q origin main --tags
    if ($LASTEXITCODE -ne 0) {
        throw "git fetch origin main --tags failed."
    }
    & git -C $Root merge-base --is-ancestor HEAD origin/main
    if ($LASTEXITCODE -ne 0) {
        throw "Push first: HEAD isn't on GitHub's main."
    }
    & git -C $Root rev-parse -q --verify "refs/tags/v$TagVersion" *> $null
    if ($LASTEXITCODE -eq 0) {
        $tagCommit = (& git -C $Root rev-parse "refs/tags/v$TagVersion^{commit}").Trim()
        $headCommit = (& git -C $Root rev-parse HEAD).Trim()
        if ($tagCommit -ne $headCommit) {
            throw "The tag v$TagVersion already exists on a different commit ($tagCommit vs HEAD $headCommit); pick a new version or check out v$TagVersion."
        }
        $TagExists = $true
    }
    foreach ($a in $ArchList) {
        $urlsToCheck = @("${PublicFeedUrl}Jolta-$MsixVersion-$a-portable.zip")
        if (-not $PortableOnly) {
            $urlsToCheck = @("${PublicFeedUrl}Jolta-Setup-$MsixVersion-$a.exe") + $urlsToCheck
        }
        foreach ($publishedUrl in $urlsToCheck) {
            if (Test-RemoteUrlExists -Url $publishedUrl) {
                throw "Jolta $MsixVersion ($a) is already published at $publishedUrl; pick a new version."
            }
        }
    }
}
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
Write-Host "  Version:   $MsixVersion (tag v$TagVersion)"
Write-Host "  Arch:      $($ArchList -join ', ')"
Write-Host "  Feed URL:  $FeedBaseUrl"
Write-Host "  Publisher: $ResolvedPublisher"
Write-Host "  Signing:   $SigningSummary"
if ($ShouldSign) {
    Write-Host "  SignTool:  $SignTool ($SignToolArch)"
    Write-Host "  Timestamp: $TimestampUrl"
    if ($UseArtifactSigning) {
        Write-Host "  Metadata:  $ResolvedMetadataPath"
        Write-Host "  Dlib:      $ResolvedDlibPath ($DlibArch)"
        Write-Host "  Dotnet:    $DlibDotnetRoot ($DlibArch)"
    }
}
Write-Host "  Publish:   $(if ($Public) { if ($PortableOnly) { 'public portable ZIPs (jolta.app R2 + GitHub)' } else { 'public (jolta.app R2 + GitHub)' } } else { 'local only' })"
if ($Iscc) {
    Write-Host "  InnoSetup: $Iscc"
}
if ($MakeAppx) {
    Write-Host "  MakeAppx:  $MakeAppx"
}
Write-Host "  Output:    $OutputDir"

$ProducedFiles = New-Object System.Collections.Generic.List[string]
$ArchArtifacts = @{}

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
                "-p:Version=$TagVersion" `
                "-p:AssemblyVersion=$MsixVersion" `
                "-p:FileVersion=$MsixVersion" `
                "-p:PublishDir=$publishDirArg"
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet publish failed for $a (exit code $LASTEXITCODE)."
            }

            # Strip debug symbols from release payload.
            Get-ChildItem -Path $stageDir -Filter "*.pdb" -Recurse -File | Remove-Item -Force

            # Ensure WinUI compiled XAML (.xbf) and resource index (Jolta.pri) were published.
            foreach ($requiredUiFile in @("App.xbf", "MainWindow.xbf", "Jolta.pri")) {
                $uiPath = Join-Path $stageDir $requiredUiFile
                if (-not (Test-Path $uiPath)) {
                    throw "Published payload for $a is missing required WinUI file '$requiredUiFile'. Check Jolta.csproj publish targets."
                }
            }

            $archNativeDir = Join-Path $NativeDir $a
            $archHelpersDir = Join-Path $HelpersDir $a
            $cargoTargetBase = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $Root "target" }

            # Ensure Rust FFI DLL is staged (strictly arch-specific, never flat host fallback).
            $ffiSrc = Find-FirstExisting @(
                (Join-Path $archNativeDir "jolta_ffi.dll"),
                (Join-Path $cargoTargetBase "$rustTarget\release\jolta_ffi.dll")
            )
            if (-not $ffiSrc) {
                throw "Missing $a jolta_ffi.dll. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            $stagedFfi = Join-Path $stageDir "jolta_ffi.dll"
            Copy-Item -Force $ffiSrc $stagedFfi
            Assert-PeArchitecture -FilePath $stagedFfi -ExpectedArch $a
            if ($OAuth.Complete) {
                Assert-DllContainsOAuthClients -DllPath $stagedFfi -OAuth $OAuth
            }

            # Stage Rust CLI in bin\jolta.exe (avoids NTFS case collision with Jolta.exe).
            $cliSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta.exe"),
                (Join-Path $cargoTargetBase "$rustTarget\release\jolta.exe")
            )
            if (-not $cliSrc) {
                throw "Missing $a jolta.exe. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            $stageBin = Join-Path $stageDir "bin"
            New-Item -ItemType Directory -Force -Path $stageBin | Out-Null
            $stagedCli = Join-Path $stageBin "jolta.exe"
            Copy-Item -Force $cliSrc $stagedCli
            Assert-PeArchitecture -FilePath $stagedCli -ExpectedArch $a

            # Stage MCP stdio bridge at root (matches SettingsWindow.McpHelperPath and AppExecutionAlias).
            $mcpSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta-mcp.exe"),
                (Join-Path $cargoTargetBase "$rustTarget\release\jolta-mcp.exe")
            )
            if (-not $mcpSrc) {
                throw "Missing $a jolta-mcp.exe. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            $stagedMcp = Join-Path $stageDir "jolta-mcp.exe"
            Copy-Item -Force $mcpSrc $stagedMcp
            Assert-PeArchitecture -FilePath $stagedMcp -ExpectedArch $a

            # Stage local AI helper plus llama.dll and dynamic ggml*.dll backends (CPU variants + optional Vulkan GPU).
            $aiSrc = Find-FirstExisting @(
                (Join-Path $archHelpersDir "jolta-ai.exe"),
                (Join-Path $cargoTargetBase "ai\$rustTarget\release\jolta-ai.exe")
            )
            if (-not $aiSrc) {
                throw "Missing $a jolta-ai.exe. Run scripts/build-core.ps1 -Release -Arch $a first."
            }
            $stagedAi = Join-Path $stageDir "jolta-ai.exe"
            Copy-Item -Force $aiSrc $stagedAi
            Assert-PeArchitecture -FilePath $stagedAi -ExpectedArch $a

            foreach ($aiDllDir in @(
                $archHelpersDir,
                (Join-Path $cargoTargetBase "ai\$rustTarget\release")
            )) {
                if (Test-Path $aiDllDir) {
                    Get-ChildItem -Path $aiDllDir -File -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -eq "llama.dll" -or $_.Name -like "ggml*.dll" } |
                        ForEach-Object {
                            $dest = Join-Path $stageDir $_.Name
                            Copy-Item -Force $_.FullName $dest
                            Assert-PeArchitecture -FilePath $dest -ExpectedArch $a
                        }
                }
            }

            # Stage arch-matched Visual C++ runtime DLLs (app-local CRT deployment per Microsoft VS Redist terms)
            # so clean Windows machines without VC++ Redistributable installed can load jolta_ffi.dll and jolta-ai.exe.
            $vcCrtDir = Find-VcRedistCrtDir -ArchName $a
            if (-not $vcCrtDir) {
                throw "Missing Visual C++ redistributable CRT directory for $a (VC\Redist\MSVC\*\$a\Microsoft.VC143.CRT). Install VS 2022 C++ Build Tools redistributables."
            }
            $requiredCrt = @("vcruntime140.dll", "msvcp140.dll")
            if ($a -eq "x64") { $requiredCrt += "vcruntime140_1.dll" }
            $crtFiles = @(
                "vcruntime140.dll",
                "msvcp140.dll",
                "msvcp140_1.dll",
                "msvcp140_2.dll",
                "msvcp140_atomic_wait.dll",
                "concrt140.dll"
            )
            if ($a -eq "x64") { $crtFiles += "vcruntime140_1.dll" }
            foreach ($crtName in $crtFiles) {
                $srcCrt = Join-Path $vcCrtDir $crtName
                if (Test-Path $srcCrt) {
                    $dstCrt = Join-Path $stageDir $crtName
                    Copy-Item -Force $srcCrt $dstCrt
                    Assert-PeArchitecture -FilePath $dstCrt -ExpectedArch $a
                    # Also stage vcruntime DLLs beside bin\jolta.exe so invoking the CLI from
                    # another working directory on a clean machine resolves its CRT directly.
                    if ($crtName -like "vcruntime140*.dll") {
                        $dstBinCrt = Join-Path $stageBin $crtName
                        Copy-Item -Force $srcCrt $dstBinCrt
                        Assert-PeArchitecture -FilePath $dstBinCrt -ExpectedArch $a
                    }
                } elseif ($requiredCrt -contains $crtName) {
                    throw "Required Visual C++ runtime DLL '$crtName' not found in $vcCrtDir"
                }
            }

            Assert-PeArchitecture -FilePath (Join-Path $stageDir "Jolta.exe") -ExpectedArch $a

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
                    (Join-Path $stageDir "Jolta.dll"),
                    (Join-Path $stageDir "JoltaFFI.dll"),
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
                        Invoke-SignFile -SignToolPath $SignTool -FilePath $targetFile -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -MetadataPath $ResolvedMetadataPath -DlibPath $ResolvedDlibPath -DlibDotnetRoot $DlibDotnetRoot -TsUrl $TimestampUrl
                    }
                }
                foreach ($ownFile in @("Jolta.exe", "Jolta.dll", "JoltaFFI.dll")) {
                    Assert-SignedFile -SignToolPath $SignTool -FilePath (Join-Path $stageDir $ownFile) -ExpectedPublisher $ResolvedPublisher -RequireTimestamp ([bool]$TimestampUrl)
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

            # Smoke-test the extracted portable ZIP on the host architecture when running in an interactive desktop session
            # (skip in Session 0 Windows services / GitHub Actions runners where WinUI 3 cannot create a visible window).
            $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
            if ($a -eq $hostArch -and [Environment]::UserInteractive -and -not $env:GITHUB_ACTIONS) {
                $smokeRoot = Join-Path $env:TEMP ("jolta-smoke-{0}-{1}" -f $a, $PID)
                $smokeApp = Join-Path $smokeRoot "app"
                $smokeData = Join-Path $smokeRoot "data"
                New-Item -ItemType Directory -Force -Path $smokeApp, $smokeData | Out-Null
                try {
                    Write-Host "Smoke-testing extracted portable ZIP ($a)..."
                    [System.IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $smokeApp)
                    $smokeProc = Start-Process -FilePath (Join-Path $smokeApp "Jolta.exe") -ArgumentList "--data-dir", $smokeData -PassThru
                    try {
                        $deadline = [DateTime]::UtcNow.AddSeconds(20)
                        $windowOpened = $false
                        while ([DateTime]::UtcNow -lt $deadline) {
                            if ($smokeProc.WaitForExit(250)) {
                                throw "Portable Jolta.exe ($a) exited immediately during smoke test with code $($smokeProc.ExitCode)."
                            }
                            $smokeProc.Refresh()
                            if ($smokeProc.MainWindowHandle -ne [IntPtr]::Zero) {
                                $windowOpened = $true
                                break
                            }
                        }
                        if (-not $windowOpened) {
                            throw "Portable Jolta.exe ($a) stayed alive but did not create a window within 20s."
                        }
                    } finally {
                        if (-not $smokeProc.HasExited) {
                            Stop-Process -Id $smokeProc.Id -Force -ErrorAction SilentlyContinue
                            $smokeProc.WaitForExit(3000) | Out-Null
                        }
                    }
                } finally {
                    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $smokeRoot
                }
            }

            $ProducedFiles.Add($zipPath)

            $setupExePath = $null
            $msixPath = $null
            $appInstallerPath = $null
            if (-not $PortableOnly) {
                # Build standard Windows .exe installer via Inno Setup (per-user by default, no MSIX/App Installer required).
                $setupBaseName = "Jolta-Setup-$MsixVersion-$a"
                $setupExePath = Join-Path $OutputDir "$setupBaseName.exe"
                if (Test-Path $setupExePath) { Remove-Item -Force $setupExePath }
                Write-Host "Building installer: $setupBaseName.exe..."
                $isccSignArgs = @()
                if ($ShouldSign) {
                    $innoSignArgs = Get-SignArgs -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -MetadataPath $ResolvedMetadataPath -DlibPath $ResolvedDlibPath -TsUrl $TimestampUrl
                    $isccSignArgs = @(
                        ("/Sjoltasign=" + (Get-InnoSignCommand -SignToolPath $SignTool -SignArgs $innoSignArgs)),
                        "/DMySignTool=joltasign"
                    )
                }
                $prevIsccDotnetRoot = $env:DOTNET_ROOT
                if ($ShouldSign -and $DlibDotnetRoot) {
                    $env:DOTNET_ROOT = $DlibDotnetRoot
                }
                try {
                    & $Iscc `
                        "/Q" `
                        @isccSignArgs `
                        "/DMyAppVersion=$TagVersion" `
                        "/DMyFileVersion=$MsixVersion" `
                        "/DMyAppArch=$a" `
                        "/DMyStageDir=$stageDir" `
                        "/DMyOutputDir=$OutputDir" `
                        "/DMyOutputBase=$setupBaseName" `
                        $InnoScript
                    $isccExit = $LASTEXITCODE
                } finally {
                    $env:DOTNET_ROOT = $prevIsccDotnetRoot
                }
                if ($isccExit -ne 0 -or -not (Test-Path $setupExePath)) {
                    throw "ISCC.exe failed for $a (exit code $isccExit)."
                }

                if ($ShouldSign) {
                    Invoke-SignFile -SignToolPath $SignTool -FilePath $setupExePath -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -MetadataPath $ResolvedMetadataPath -DlibPath $ResolvedDlibPath -DlibDotnetRoot $DlibDotnetRoot -TsUrl $TimestampUrl
                    Assert-SignedFile -SignToolPath $SignTool -FilePath $setupExePath -ExpectedPublisher $ResolvedPublisher -RequireTimestamp ([bool]$TimestampUrl)
                }
                $ProducedFiles.Add($setupExePath)
            }

            if (-not $PortableOnly -and $IncludeMsix) {
                # Render AppxManifest.xml from template and pack optional MSIX.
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
                    Invoke-SignFile -SignToolPath $SignTool -FilePath $msixPath -Thumbprint $CertThumbprint -PfxFile $PfxPath -PfxPassword $PfxPassword -MetadataPath $ResolvedMetadataPath -DlibPath $ResolvedDlibPath -DlibDotnetRoot $DlibDotnetRoot -TsUrl $TimestampUrl
                    Assert-SignedFile -SignToolPath $SignTool -FilePath $msixPath -ExpectedPublisher $ResolvedPublisher -RequireTimestamp ([bool]$TimestampUrl)
                }
                $ProducedFiles.Add($msixPath)

                # Render AppInstaller auto-update feed XML.
                $appInstallerContent = (Get-Content -Path $AppInstallerTemplate -Raw) `
                    -replace '\{\{FEED_BASE_URL\}\}', $XmlFeedBaseUrl `
                    -replace '\{\{VERSION\}\}', $MsixVersion `
                    -replace '\{\{ARCH\}\}', $a `
                    -replace '\{\{PUBLISHER\}\}', $XmlPublisher
                $appInstallerPath = Join-Path $OutputDir "Jolta-$a.appinstaller"
                Write-Utf8NoBom -Path $appInstallerPath -Content $appInstallerContent
                $ProducedFiles.Add($appInstallerPath)
            }

            $ArchArtifacts[$a] = @{
                SetupExe     = $setupExePath
                Msix         = $msixPath
                Zip          = $zipPath
                AppInstaller = $appInstallerPath
            }
        }
        finally {
            if (Test-Path $stageDir) {
                Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue
            }
        }
    }

    # Write latest.json update feed for the in-app Windows updater.
    $latestJsonPath = $null
    if (-not $PortableOnly) {
        $latestObj = [ordered]@{
            version         = $TagVersion
            publishedAt     = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
            releaseNotesUrl = "https://github.com/joltadotapp/jolta/releases/tag/v$TagVersion"
        }
        foreach ($a in $ArchList) {
            $setupFile = $ArchArtifacts[$a].SetupExe
            if ($setupFile -and (Test-Path $setupFile)) {
                $setupItem = Get-Item $setupFile
                $setupHash = (Get-FileHash -Algorithm SHA256 -Path $setupFile).Hash.ToLowerInvariant()
                $latestObj[$a] = [ordered]@{
                    url    = "${FeedBaseUrl}$($setupItem.Name)"
                    sha256 = $setupHash
                    size   = [long]$setupItem.Length
                }
            }
        }
        $latestJsonPath = Join-Path $OutputDir "latest.json"
        Write-Utf8NoBom -Path $latestJsonPath -Content (($latestObj | ConvertTo-Json -Depth 4) + "`n")
        $ProducedFiles.Add($latestJsonPath)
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

    if ($Public) {
        Write-Host ""
        Write-Host "=== Publishing to jolta.app (Cloudflare R2) ==="

        # Upload versioned immutable packages first so live update feeds never point at 404s.
        foreach ($a in $ArchList) {
            $art = $ArchArtifacts[$a]
            if (-not $PortableOnly -and $art.SetupExe) {
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "updates/windows/Jolta-Setup-$MsixVersion-$a.exe" `
                    -FilePath $art.SetupExe -ContentType "application/vnd.microsoft.portable-executable"
            }
            if (-not $PortableOnly -and $IncludeMsix -and $art.Msix) {
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "updates/windows/Jolta-$MsixVersion-$a.msix" `
                    -FilePath $art.Msix -ContentType "application/msix"
            }
            Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                -Key "updates/windows/Jolta-$MsixVersion-$a-portable.zip" `
                -FilePath $art.Zip -ContentType "application/zip"
        }
        Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
            -Key "updates/windows/Jolta-$MsixVersion-SHA256SUMS.txt" `
            -FilePath $checksumPath -ContentType "text/plain; charset=utf-8"

        # Publish the live auto-update feeds and unversioned latest downloads.
        if (-not $PortableOnly -and $latestJsonPath) {
            Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                -Key "updates/windows/latest.json" `
                -FilePath $latestJsonPath -ContentType "application/json; charset=utf-8"
        }
        foreach ($a in $ArchList) {
            $art = $ArchArtifacts[$a]
            if (-not $PortableOnly -and $art.SetupExe) {
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "download/Jolta-Setup-$a.exe" `
                    -FilePath $art.SetupExe -ContentType "application/vnd.microsoft.portable-executable"
            }
            if (-not $PortableOnly -and $IncludeMsix -and $art.Msix) {
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "updates/windows/Jolta-$a.appinstaller" `
                    -FilePath $art.AppInstaller -ContentType "application/appinstaller"
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "download/Jolta-$a.appinstaller" `
                    -FilePath $art.AppInstaller -ContentType "application/appinstaller"
                Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                    -Key "download/Jolta-$a.msix" `
                    -FilePath $art.Msix -ContentType "application/msix"
            }
            Invoke-R2Put -WranglerPath $Wrangler -WranglerConfig $WranglerConfig `
                -Key "download/Jolta-$a-portable.zip" `
                -FilePath $art.Zip -ContentType "application/zip"
        }

        Write-Host "Verifying live jolta.app URLs..."
        if (-not $PortableOnly -and $latestJsonPath) {
            $latestUrl = "${PublicFeedUrl}latest.json"
            $latestResp = Invoke-WebRequest -Uri $latestUrl -UseBasicParsing -ErrorAction Stop
            if ($latestResp.Content -notmatch [regex]::Escape("`"version`": `"$TagVersion`"")) {
                throw "jolta.app does not serve $TagVersion in $latestUrl."
            }
        }
        foreach ($a in $ArchList) {
            $checkUrls = New-Object System.Collections.Generic.List[string]
            if (-not $PortableOnly) {
                $checkUrls.Add("${PublicFeedUrl}Jolta-Setup-$MsixVersion-$a.exe")
                $checkUrls.Add("https://jolta.app/download/Jolta-Setup-$a.exe")
            }
            if (-not $PortableOnly -and $IncludeMsix) {
                $checkUrls.Add("${PublicFeedUrl}Jolta-$MsixVersion-$a.msix")
                $checkUrls.Add("https://jolta.app/download/Jolta-$a.appinstaller")
                $checkUrls.Add("https://jolta.app/download/Jolta-$a.msix")
            }
            $checkUrls.Add("${PublicFeedUrl}Jolta-$MsixVersion-$a-portable.zip")
            $checkUrls.Add("https://jolta.app/download/Jolta-$a-portable.zip")
            foreach ($checkUrl in $checkUrls) {
                if (-not (Test-RemoteUrlExists -Url $checkUrl)) {
                    throw "jolta.app does not serve $checkUrl."
                }
            }
        }

        Write-Host ""
        Write-Host "=== Publishing to GitHub release v$TagVersion ==="
        $ghChecksums = Join-Path $OutputDir "SHA256SUMS-windows.txt"
        Copy-Item -Force $checksumPath $ghChecksums

        $ghAssets = New-Object System.Collections.Generic.List[string]
        foreach ($a in $ArchList) {
            $art = $ArchArtifacts[$a]
            if (-not $PortableOnly -and $art.SetupExe) {
                $ghAssets.Add($art.SetupExe)
            }
            if (-not $PortableOnly -and $IncludeMsix -and $art.Msix) {
                $ghAssets.Add($art.Msix)
                $ghAssets.Add($art.AppInstaller)
            }
            $ghAssets.Add($art.Zip)
        }
        if (-not $PortableOnly -and $latestJsonPath) {
            $ghAssets.Add($latestJsonPath)
        }
        $ghAssets.Add($ghChecksums)

        & gh release view "v$TagVersion" *> $null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "Attaching Windows artifacts to existing GitHub release v$TagVersion..."
            & gh release upload "v$TagVersion" @ghAssets --clobber
            if ($LASTEXITCODE -ne 0) {
                throw "gh release upload failed for v$TagVersion (exit code $LASTEXITCODE)."
            }
        } else {
            if (-not $TagExists) {
                & git -C $Root tag "v$TagVersion" HEAD
                if ($LASTEXITCODE -ne 0) {
                    throw "git tag v$TagVersion failed."
                }
                $env:GIT_TERMINAL_PROMPT = "0"
                $env:GCM_INTERACTIVE = "never"
                & git -C $Root -c credential.helper= -c 'credential.helper=!gh auth git-credential' push -q origin "v$TagVersion"
                if ($LASTEXITCODE -ne 0) {
                    throw "git push origin v$TagVersion failed."
                }
            }

            $previousTag = (& git -C $Root describe --tags --abbrev=0 --match "v*" --exclude "v$TagVersion" HEAD 2>$null)
            if ($LASTEXITCODE -ne 0) { $previousTag = "" } else { $previousTag = ($previousTag | Select-Object -First 1).Trim() }

            $notesLines = New-Object System.Collections.Generic.List[string]
            $notesLines.Add("Downloads:")
            $notesLines.Add("- Mac (Apple silicon, macOS 15.4 or later): https://jolta.app/download/Jolta.zip")
            if ($PortableOnly) {
                $notesLines.Add("- Windows x64 (Windows 10 or 11, portable zip): https://jolta.app/download/Jolta-x64-portable.zip")
                $notesLines.Add("- Windows ARM64 (Windows 10 or 11, portable zip): https://jolta.app/download/Jolta-arm64-portable.zip")
            } else {
                $notesLines.Add("- Windows x64 (Windows 10 or 11): https://jolta.app/download/Jolta-Setup-x64.exe (portable: https://jolta.app/download/Jolta-x64-portable.zip)")
                $notesLines.Add("- Windows ARM64 (Windows 10 or 11): https://jolta.app/download/Jolta-Setup-arm64.exe (portable: https://jolta.app/download/Jolta-arm64-portable.zip)")
                $notesLines.Add("")
                $notesLines.Add("Installed copies update themselves.")
            }
            if ($previousTag) {
                $notesLines.Add("")
                $notesLines.Add("Changes since $($previousTag -replace '^v', ''):")
                $notesLines.Add("")
                $logLines = & git -C $Root log --no-merges --reverse --format="- %s" "$previousTag..HEAD"
                foreach ($line in $logLines) {
                    $notesLines.Add($line)
                }
            }

            $notesPath = Join-Path $env:TEMP ("jolta-release-notes-{0}.md" -f $PID)
            try {
                Write-Utf8NoBom -Path $notesPath -Content (($notesLines -join "`n") + "`n")
                & gh release create "v$TagVersion" @ghAssets --title "Jolta $TagVersion" --notes-file $notesPath --verify-tag
                if ($LASTEXITCODE -ne 0) {
                    throw "gh release create failed for v$TagVersion (exit code $LASTEXITCODE)."
                }
            } finally {
                Remove-Item -Force -ErrorAction SilentlyContinue $notesPath
            }
        }

        Write-Host ""
        Write-Host "Jolta $TagVersion (Windows $MsixVersion, $($ArchList -join ', ')) is public:"
        if (-not $PortableOnly) {
            Write-Host "  Feed:     ${PublicFeedUrl}latest.json"
        }
        foreach ($a in $ArchList) {
            if (-not $PortableOnly) {
                Write-Host "  Setup:    https://jolta.app/download/Jolta-Setup-$a.exe"
            }
            Write-Host "  Portable: https://jolta.app/download/Jolta-$a-portable.zip"
        }
        Write-Host "  GitHub:   v$TagVersion"
    }
}
finally {
    Pop-Location
}
