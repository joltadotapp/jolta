# Jolta for Windows

Native WinUI 3 + Windows App SDK desktop client backed by the shared Rust core (`crates/core`, `crates/ffi`) via UniFFI C# bindings (`windows/JoltaFFI`).

## Prerequisites

- **Windows 10 (19041+) or Windows 11** (`ARM64` or `x64`)
- **Rust toolchain** matching `rust-toolchain.toml` (with `aarch64-pc-windows-msvc` and/or `x86_64-pc-windows-msvc` targets)
- **Visual Studio 2022 Build Tools** with the Desktop C++ workload, CMake, and the **Windows 10/11 SDK** (provides `makeappx.exe` and `signtool.exe`)
- **LLVM (`clang` / `libclang`)** for `ring` and `llama-cpp-sys-2` bindgen (auto-detected from `%LOCALAPPDATA%\Programs\LLVM\bin`)
- **`.NET 10 SDK`** (`net10.0-windows10.0.22621.0`)
- **`uniffi-bindgen-cs`** on `PATH` (matching UniFFI `0.31.2`)

## Build & Run

1. Build the Rust FFI library, regenerate C# bindings, and build `jolta.exe`, `jolta-mcp.exe`, and `jolta-ai.exe`:

   ```powershell
   scripts/build-core.ps1             # debug (aarch64-pc-windows-msvc)
   scripts/build-core.ps1 -Release    # release
   ```

2. Build and run the WinUI 3 app:

   ```powershell
   dotnet build windows/Jolta/Jolta.csproj -c Debug -p:Platform=ARM64
   dotnet build windows/Jolta/Jolta.csproj -c Release -p:Platform=ARM64
   ```

   Launch the built binary directly from `windows\Jolta\bin\ARM64\Debug\net10.0-windows10.0.22621.0\win-arm64\Jolta.exe` (pass `--data-dir <path>` to use an isolated profile).

3. Run the privacy leak check (verifies all 25 remote-resource vectors in `tests/fixtures/hostile.eml` stay blocked in WebView2):

   ```powershell
   scripts/leak-check.ps1
   ```

## Wiring Icons & Assets into `Jolta.csproj`

All Windows icon and MSIX tile assets live in `windows/Jolta/Assets/` (`jolta.ico`, `StoreLogo.png`, `Square44x44Logo.png`, `Square44x44Logo.targetsize-24_altform-unplated.png`, `Square44x44Logo.targetsize-48_altform-unplated.png`, `Square150x150Logo.png`, `Wide310x150Logo.png`, `SplashScreen.png`, `BadgeLogo.png`).

`scripts/release.ps1` copies `windows/Jolta/Assets\*` automatically into every MSIX and portable ZIP. To also embed `jolta.ico` into `Jolta.exe` and copy `Assets\` during unpackaged `dotnet build` runs, add these lines to `windows/Jolta/Jolta.csproj`:

```xml
<!-- Inside <PropertyGroup> -->
<ApplicationIcon>Assets\jolta.ico</ApplicationIcon>

<!-- Inside <Project> -->
<ItemGroup>
  <Content Include="Assets\**" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## Packaging & Release

`scripts/release.ps1` builds a self-contained Release payload, stages `jolta_ffi.dll`, `jolta-ai.exe` (and any `ggml-*.dll`), `jolta-mcp.exe`, `bin\jolta.exe`, and `Assets\*`, renders `windows/Jolta/Package.appxmanifest.template` and `windows/Jolta/Jolta.appinstaller.template`, and writes artifacts to `dist/windows/`:

- `Jolta-<version>-<arch>.msix` — MSIX installer package (`mailto:` handler, AppNotification COM activator, `jolta.exe` and `jolta-mcp.exe` AppExecutionAliases)
- `Jolta-<version>-<arch>-portable.zip` — unpackaged portable archive
- `Jolta-<arch>.appinstaller` — MSIX auto-update feed XML
- `SHA256SUMS.txt` — SHA-256 checksums for every artifact

### Unsigned build (staging / portable ZIP test)

```powershell
scripts/release.ps1 -Arch arm64
scripts/release.ps1 -Arch arm64 -SkipCore        # reuse existing Rust build
scripts/release.ps1 -Arch both -Version 0.7.12   # ARM64 + x64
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

### MSIX AppInstaller Auto-Updates

The rendered `Jolta-<arch>.appinstaller` feed aligns with `site/src/worker.js`'s `/updates/` and `/download/` R2 bucket prefixes:

- `https://jolta.app/updates/windows/Jolta-arm64.appinstaller` (and `Jolta-x64.appinstaller`)
- `https://jolta.app/download/Jolta-<version>-arm64.msix` (and `-x64.msix`)

Installed copies check for updates on launch (at most every 12 hours, non-blocking) and via Windows' automatic background task.
