# Jolta for Windows

Native WinUI 3 + Windows App SDK desktop client backed by the shared Rust core (`crates/core`, `crates/ffi`) via UniFFI C# bindings (`windows/JoltaFFI`).

## Prerequisites

- **Windows 10 (19041+) or Windows 11** (`ARM64` or `x64`)
- **Rust toolchain** matching `rust-toolchain.toml` (with `aarch64-pc-windows-msvc` and/or `x86_64-pc-windows-msvc` targets)
- **Visual Studio 2022 Build Tools** with the Desktop C++ workload (ARM64 + x64), CMake, Ninja, and the **Windows 10/11 SDK** (provides `makeappx.exe` and `signtool.exe`)
- **LLVM (`clang-cl` / `libclang`)** for `ring`, `llama-cpp-sys-2` bindgen, and portable ARM64 (`armv8.2-a+fp16+dotprod`) builds (auto-detected from `%LOCALAPPDATA%\Programs\LLVM\bin`)
- **LunarG Vulkan SDK** (optional, for GPU-accelerated Gemma 4 via `ggml-vulkan.dll`; auto-detected from `%LOCALAPPDATA%\VulkanSDK\*-<arch>` or `$env:VULKAN_SDK`). Pass `-NoVulkan` to build CPU-only.
- **`.NET 10 SDK`** (`net10.0-windows10.0.22621.0`)
- **`uniffi-bindgen-cs`** on `PATH` (matching UniFFI `0.31.2`)

## Build & Run

1. Build the Rust FFI library, regenerate C# bindings, and build `jolta.exe`, `jolta-mcp.exe`, and `jolta-ai.exe` (with dynamic CPU backends + optional `ggml-vulkan.dll`):

   ```powershell
   scripts/build-core.ps1                       # debug (host arch)
   scripts/build-core.ps1 -Release              # release (host arch)
   scripts/build-core.ps1 -Release -Arch both   # release (portable ARM64 + multi-variant x64)
   ```

2. Build and run the WinUI 3 app:

   ```powershell
   dotnet build windows/Jolta/Jolta.csproj -c Release -p:Platform=ARM64
   dotnet build windows/Jolta/Jolta.csproj -c Release -p:Platform=x64
   ```

   Launch the built binary directly from `windows\Jolta\bin\ARM64\Release\net10.0-windows10.0.22621.0\win-arm64\Jolta.exe` (pass `--data-dir <path>` to use an isolated profile).

3. Run the privacy leak check and automated UI journeys:

   ```powershell
   scripts/leak-check.ps1
   scripts/ui-tests.ps1
   ```

## Icons & Visual Assets

All Windows icon and MSIX tile assets live in `windows/Jolta/Assets/` (`jolta.ico`, `StoreLogo.png`, `Square44x44Logo.png`, `Square44x44Logo.targetsize-24_altform-unplated.png`, `Square44x44Logo.targetsize-48_altform-unplated.png`, `Square150x150Logo.png`, `Wide310x150Logo.png`, `SplashScreen.png`, `BadgeLogo.png`). `windows/Jolta/Jolta.csproj` embeds `Assets\jolta.ico` as `<ApplicationIcon>` and copies `Assets\**` into every build output, and `scripts/release.ps1` packages them into every MSIX and portable ZIP.

## Packaging & Release

`scripts/release.ps1` validates OAuth client IDs (`%USERPROFILE%\jolta-devid\oauth-clients.env`, `$env:JOLTA_CLIENTS_FILE`, or `JOLTA_GOOGLE_CLIENT_ID` / `JOLTA_GOOGLE_CLIENT_SECRET` / `JOLTA_MICROSOFT_CLIENT_ID`), builds a self-contained Release payload, stages arch-verified `jolta_ffi.dll`, `jolta-ai.exe`, `llama.dll`, dynamic `ggml*.dll` backends (ARMv8.0 baseline + ARMv8.2+fp16+dotprod on ARM64, multi-variant CPU on x64, plus optional `ggml-vulkan.dll`), app-local Visual C++ CRT DLLs (`Microsoft.VC143.CRT`), `jolta-mcp.exe`, `bin\jolta.exe`, and `Assets\*`, renders `windows/Jolta/Package.appxmanifest.template` and `windows/Jolta/Jolta.appinstaller.template`, and writes artifacts to `dist/windows/`:

Note on Microsoft SDK licensing: `Microsoft.WindowsAppSDK` and the staged Visual C++ runtime redistributables (`vcruntime140.dll`, `vcruntime140_1.dll`, `msvcp140*.dll`, `concrt140.dll`) are official Microsoft OS platform runtimes redistributed under Microsoft's Windows App SDK and Visual Studio Redistributable license terms (recorded as an explicit platform-SDK exception in `AGENTS.md`).

- `Jolta-<version>-<arch>.msix` — MSIX installer package (`mailto:` handler, AppNotification COM activator, `jolta.exe` and `jolta-mcp.exe` AppExecutionAliases)
- `Jolta-<version>-<arch>-portable.zip` — unpackaged portable archive
- `Jolta-<arch>.appinstaller` — MSIX auto-update feed XML
- `SHA256SUMS.txt` — SHA-256 checksums for every artifact

### Unsigned build (staging / portable ZIP test)

```powershell
scripts/release.ps1 -Arch arm64 -AllowMissingOAuth            # local dev pack without OAuth env
scripts/release.ps1 -Arch arm64 -SkipCore -AllowMissingOAuth  # reuse existing Rust build
scripts/release.ps1 -Arch both -Version 0.7.12                # ARM64 + x64 with OAuth clients
```

### Local MSIX sideloading (self-signed test certificate)

Windows requires a trusted signature to install an `.msix` with `Add-AppxPackage`. For local testing:

```powershell
# Create a local code-signing cert once and trust it for the current user:
$cert = New-SelfSignedCertificate -Type Custom `
    -Subject "CN=Jolta Dev" `
    -KeyUsage DigitalSignature `
    -FriendlyName "Jolta Local Dev" `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")

# Build and sign the MSIX (Publisher is auto-detected from the cert Subject):
scripts/release.ps1 -Arch arm64 -CertThumbprint $cert.Thumbprint

# Trust the cert (elevated PowerShell) and sideload:
# Export-Certificate -Cert $cert -FilePath $env:TEMP\jolta-dev.cer
# Import-Certificate -FilePath $env:TEMP\jolta-dev.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Add-AppxPackage dist\windows\Jolta-*-arm64.msix
```

### Authenticode release signing

Sign with a certificate in the Windows certificate store or a `.pfx` file (keep passwords in an environment variable, never on the command line or in the repo):

```powershell
# Certificate store
scripts/release.ps1 -Arch both -Version 0.7.12 -CertThumbprint <SHA1_THUMBPRINT>

# PFX file
$env:JOLTA_PFX_PASSWORD = "..."
scripts/release.ps1 -Arch both -Version 0.7.12 `
    -PfxPath C:\path\to\codesign.pfx `
    -PfxPasswordEnv JOLTA_PFX_PASSWORD
```

### Publishing a public release (`jolta.app` + GitHub)

`scripts/release.ps1 -Public` builds and signs both `arm64` and `x64` by default, uploads the release artifacts to the Cloudflare R2 bucket `jolta-releases` (served by `site/src/worker.js`), verifies the live `jolta.app` URLs, and creates or updates the `v<version>` GitHub release:

```powershell
# Log in to Cloudflare and GitHub once:
cd site
npm ci
npx wrangler login
cd ..
gh auth login

# Build, sign, and publish both arm64 + x64 to jolta.app and GitHub:
scripts/release.ps1 -Version 0.7.13 -Public -CertThumbprint <SHA1_THUMBPRINT>

# Or publish unsigned portable ZIPs only (before an Authenticode cert is configured):
scripts/release.ps1 -Version 0.7.13 -Public -PortableOnly
```

A `-Public` run requires a clean working tree on a commit already pushed to `origin/main`, an explicit `-Version`, OAuth client IDs, and either an Authenticode signing certificate (`-CertThumbprint` or `-PfxPath`) or `-PortableOnly`. If `scripts/release.sh <version> --public` already created the `v<version>` tag and GitHub release on the same commit, `release.ps1 -Public` attaches the Windows artifacts to that release.

### MSIX AppInstaller Auto-Updates

The rendered `Jolta-<arch>.appinstaller` feed aligns with `site/src/worker.js`'s `/updates/` and `/download/` R2 bucket prefixes:

- Auto-update feeds (`max-age=300`):
  - `https://jolta.app/updates/windows/Jolta-x64.appinstaller`
  - `https://jolta.app/updates/windows/Jolta-arm64.appinstaller`
- Versioned immutable packages (`max-age=31536000, immutable`):
  - `https://jolta.app/updates/windows/Jolta-<version>-x64.msix` (and `-arm64.msix`)
  - `https://jolta.app/updates/windows/Jolta-<version>-x64-portable.zip` (and `-arm64-portable.zip`)
  - `https://jolta.app/updates/windows/Jolta-<version>-SHA256SUMS.txt`
- Latest downloads (`max-age=300`):
  - `https://jolta.app/download/Jolta-x64.appinstaller` and `Jolta-arm64.appinstaller`
  - `https://jolta.app/download/Jolta-x64.msix` and `Jolta-arm64.msix`
  - `https://jolta.app/download/Jolta-x64-portable.zip` and `Jolta-arm64-portable.zip`

Installed copies check for updates on launch (at most every 12 hours, non-blocking) and via Windows' automatic background task. Pass `-FeedBaseUrl https://<host>/windows/` for a private test feed.
