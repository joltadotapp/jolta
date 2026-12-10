using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;

namespace Jolta.Platform;

public enum UpdatePhase
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Verifying,
    Installing,
    Error,
}

public sealed record UpdateAsset(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size);

public sealed record UpdateManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("publishedAt")] string? PublishedAt,
    [property: JsonPropertyName("releaseNotesUrl")] string? ReleaseNotesUrl,
    [property: JsonPropertyName("arm64")] UpdateAsset? Arm64,
    [property: JsonPropertyName("x64")] UpdateAsset? X64);

public sealed record UpdateState(
    UpdatePhase Phase,
    string CurrentVersion,
    string? AvailableVersion = null,
    string? StatusText = null,
    string? ErrorText = null,
    double DownloadProgress = 0,
    string? ReleaseNotesUrl = null);

/// <summary>
/// Checks <c>https://jolta.app/updates/windows/latest.json</c> for newer Windows releases,
/// downloads the architecture-matched signed <c>Jolta-Setup-*.exe</c>, verifies both its
/// SHA-256 hash and its Authenticode trust chain + Layer7 publisher before launching it
/// silently to update and relaunch Jolta.
/// </summary>
public sealed class WindowsUpdater : IDisposable
{
    public const string DefaultFeedUrl = "https://jolta.app/updates/windows/latest.json";

    // Exact X.500 RDN set for CN=Layer7, O=Layer7, L=Zedelgem, S=West-Vlaanderen, C=BE
    private static readonly Dictionary<string, string> ExpectedPublisherRdns = new(StringComparer.Ordinal)
    {
        ["2.5.4.3"] = "Layer7",          // CN
        ["2.5.4.10"] = "Layer7",         // O
        ["2.5.4.7"] = "Zedelgem",        // L
        ["2.5.4.8"] = "West-Vlaanderen", // S
        ["2.5.4.6"] = "BE",              // C
    };

    /// <summary>
    /// True when the running executable belongs to a Jolta Setup installation (which writes
    /// a Jolta-specific <c>.jolta-installed</c> marker next to <c>Jolta.exe</c>). Portable ZIP
    /// copies omit this file and link users to the portable ZIP download instead of running Setup.
    /// </summary>
    public static bool IsInstalledCopy =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, ".jolta-installed"));

    public static string PortableDownloadUrl =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "https://jolta.app/download/Jolta-arm64-portable.zip"
            : "https://jolta.app/download/Jolta-x64-portable.zip";

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly DispatcherQueue _dispatcher;
    private readonly Action _requestShutdown;
    private readonly string _feedUrl;
    private readonly bool _customFeedAllowed;
    private readonly string _currentVersionText;
    private readonly Version _currentVersion;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private UpdateManifest? _pendingManifest;
    private UpdateAsset? _pendingAsset;
    private string? _downloadedInstallerPath;
    private CancellationTokenSource? _cts;
    private Timer? _periodicTimer;
    private bool _notifiedAvailable;
    private bool _disposed;

    public UpdateState State { get; private set; }

    public event Action<UpdateState>? StateChanged;
    public event Action<string>? BackgroundUpdateFound;

    public WindowsUpdater(DispatcherQueue dispatcher, Action requestShutdown)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _requestShutdown = requestShutdown ?? throw new ArgumentNullException(nameof(requestShutdown));

        string? envFeed = Environment.GetEnvironmentVariable("JOLTA_UPDATE_FEED_URL");
        if (!string.IsNullOrWhiteSpace(envFeed))
        {
            _feedUrl = envFeed.Trim();
            _customFeedAllowed = true;
        }
        else
        {
            _feedUrl = DefaultFeedUrl;
            _customFeedAllowed = false;
        }

        _currentVersionText = ReadCurrentVersionString();
        _currentVersion = ParseVersion(_currentVersionText) ?? new Version(0, 0, 0, 0);
        State = new UpdateState(UpdatePhase.Idle, _currentVersionText);
    }

    /// <summary>
    /// Starts a quiet startup update check (15s after launch) and repeats every 12 hours.
    /// Skipped for MSIX-packaged installs (handled by Windows App Installer) or when
    /// <c>JOLTA_DISABLE_UPDATE_CHECK</c> is set.
    /// </summary>
    public void StartBackgroundChecks()
    {
        if (_disposed || WindowsNotifier.IsPackaged) return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JOLTA_DISABLE_UPDATE_CHECK"))) return;
        if (_periodicTimer is not null) return;

        _periodicTimer = new Timer(
            _ => _ = CheckForUpdatesAsync(userInitiated: false),
            null,
            TimeSpan.FromSeconds(15),
            TimeSpan.FromHours(12));
    }

    public async Task CheckForUpdatesAsync(bool userInitiated = true)
    {
        if (_disposed) return;
        if (!await _gate.WaitAsync(0)) return;

        try
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = _cts.Token;

            if (userInitiated)
            {
                PublishState(new UpdateState(UpdatePhase.Checking, _currentVersionText, StatusText: "Checking for updates…"));
            }

            using var resp = await Http.GetAsync(_feedUrl, ct);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct);

            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                throw new InvalidDataException("Update feed returned an invalid manifest.");
            }

            var remoteVersion = ParseVersion(manifest.Version)
                ?? throw new InvalidDataException($"Invalid version '{manifest.Version}' in update feed.");

            var asset = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? manifest.Arm64
                : manifest.X64;

            if (asset is null || string.IsNullOrWhiteSpace(asset.Url) || string.IsNullOrWhiteSpace(asset.Sha256))
            {
                if (userInitiated)
                {
                    PublishState(new UpdateState(UpdatePhase.UpToDate, _currentVersionText, StatusText: "You're up to date."));
                }
                return;
            }

            ValidateDownloadUrl(asset.Url);

            if (remoteVersion > _currentVersion)
            {
                _pendingManifest = manifest;
                _pendingAsset = asset;
                string label = $"Jolta {manifest.Version} is available.";
                PublishState(new UpdateState(
                    UpdatePhase.Available,
                    _currentVersionText,
                    AvailableVersion: manifest.Version,
                    StatusText: label,
                    ReleaseNotesUrl: manifest.ReleaseNotesUrl));

                if (!userInitiated && !_notifiedAvailable)
                {
                    _notifiedAvailable = true;
                    string ver = manifest.Version;
                    _dispatcher.TryEnqueue(() => BackgroundUpdateFound?.Invoke(ver));
                }
            }
            else if (userInitiated)
            {
                _pendingManifest = null;
                _pendingAsset = null;
                PublishState(new UpdateState(UpdatePhase.UpToDate, _currentVersionText, StatusText: "You're up to date."));
            }
        }
        catch (OperationCanceledException)
        {
            if (userInitiated)
            {
                PublishState(new UpdateState(UpdatePhase.Error, _currentVersionText, ErrorText: "Update check timed out."));
            }
        }
        catch (Exception ex)
        {
            if (userInitiated)
            {
                PublishState(new UpdateState(UpdatePhase.Error, _currentVersionText, ErrorText: $"Could not check for updates: {ex.Message}"));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DownloadAndInstallAsync()
    {
        if (_disposed) return;
        var manifest = _pendingManifest;
        var asset = _pendingAsset;
        if (manifest is null || asset is null)
        {
            await CheckForUpdatesAsync(userInitiated: true);
            manifest = _pendingManifest;
            asset = _pendingAsset;
            if (manifest is null || asset is null) return;
        }

        if (!await _gate.WaitAsync(0)) return;

        string? tempPath = null;
        try
        {
            ValidateDownloadUrl(asset.Url);

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var ct = _cts.Token;

            string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            string safeVer = new string(manifest.Version.Where(c => char.IsDigit(c) || c == '.').ToArray());
            tempPath = Path.Combine(Path.GetTempPath(), $"Jolta-Setup-{safeVer}-{arch}.exe");

            PublishState(new UpdateState(
                UpdatePhase.Downloading,
                _currentVersionText,
                AvailableVersion: manifest.Version,
                StatusText: $"Downloading Jolta {manifest.Version}…",
                DownloadProgress: 0,
                ReleaseNotesUrl: manifest.ReleaseNotesUrl));

            using (var resp = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;

                await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPercent = -1;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;

                    if (totalBytes > 0)
                    {
                        int pct = (int)Math.Clamp(downloaded * 100L / totalBytes, 0, 100);
                        if (pct != lastPercent)
                        {
                            lastPercent = pct;
                            PublishState(new UpdateState(
                                UpdatePhase.Downloading,
                                _currentVersionText,
                                AvailableVersion: manifest.Version,
                                StatusText: $"Downloading Jolta {manifest.Version}… {pct}%",
                                DownloadProgress: pct / 100.0,
                                ReleaseNotesUrl: manifest.ReleaseNotesUrl));
                        }
                    }
                }

                byte[] actualHash = hasher.GetHashAndReset();
                byte[] expectedHash = Convert.FromHexString(asset.Sha256.Trim());
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException("Downloaded installer failed SHA-256 verification.");
                }
            }

            PublishState(new UpdateState(
                UpdatePhase.Verifying,
                _currentVersionText,
                AvailableVersion: manifest.Version,
                StatusText: "Verifying signature…",
                DownloadProgress: 1.0,
                ReleaseNotesUrl: manifest.ReleaseNotesUrl));

            VerifyAuthenticodeSignature(tempPath);

            _downloadedInstallerPath = tempPath;
            tempPath = null; // Handed off to the installer launch.

            PublishState(new UpdateState(
                UpdatePhase.Installing,
                _currentVersionText,
                AvailableVersion: manifest.Version,
                StatusText: $"Installing Jolta {manifest.Version}…",
                DownloadProgress: 1.0,
                ReleaseNotesUrl: manifest.ReleaseNotesUrl));

            LaunchInstallerAndExit(_downloadedInstallerPath);
        }
        catch (Exception ex)
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
            PublishState(new UpdateState(
                UpdatePhase.Error,
                _currentVersionText,
                AvailableVersion: manifest.Version,
                ErrorText: $"Update failed: {ex.Message}",
                ReleaseNotesUrl: manifest.ReleaseNotesUrl));
        }
        finally
        {
            _gate.Release();
        }
    }

    private void LaunchInstallerAndExit(string installerPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS /SP-",
            UseShellExecute = true,
        };
        Process.Start(psi);
        _dispatcher.TryEnqueue(() => _requestShutdown());
    }

    private void ValidateDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException($"Invalid update URL: {url}");
        }
        if (_customFeedAllowed)
        {
            if (uri.Scheme is not ("https" or "http"))
            {
                throw new InvalidDataException($"Unsupported update URL scheme: {uri.Scheme}");
            }
            return;
        }
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "jolta.app", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Refusing update download from untrusted host '{uri.Host}'.");
        }
    }

    /// <summary>
    /// Validates the Windows Authenticode trust chain (<c>WinVerifyTrust</c>) and checks that
    /// the exact leaf signing certificate validated by <c>WinVerifyTrust</c> matches the full
    /// Layer7 publisher subject (<c>CN=Layer7, O=Layer7, L=Zedelgem, S=West-Vlaanderen, C=BE</c>).
    /// </summary>
    public static void VerifyAuthenticodeSignature(string filePath)
    {
        (int status, X500DistinguishedName? signerSubject) = VerifyTrustAndReadSigner(filePath);
        if (status != 0)
        {
            throw new UnauthorizedAccessException($"Installer Authenticode signature is not trusted (WinVerifyTrust 0x{status:X8}).");
        }
        if (signerSubject is null)
        {
            throw new UnauthorizedAccessException("Could not read the signing certificate validated by WinVerifyTrust.");
        }
        if (!MatchesExactPublisher(signerSubject))
        {
            throw new UnauthorizedAccessException($"Installer is signed by unexpected publisher '{signerSubject.Name}'.");
        }
    }

    private static bool MatchesExactPublisher(X500DistinguishedName subjectName)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rdn in subjectName.EnumerateRelativeDistinguishedNames(reversed: false))
        {
            if (rdn.HasMultipleElements) return false;
            string? oid = rdn.GetSingleElementType().Value;
            string? val = rdn.GetSingleElementValue();
            if (string.IsNullOrEmpty(oid) || val is null) return false;
            if (!seen.TryAdd(oid, val)) return false;
        }
        if (seen.Count != ExpectedPublisherRdns.Count) return false;
        foreach (var (oid, expectedValue) in ExpectedPublisherRdns)
        {
            if (!seen.TryGetValue(oid, out var actualValue) ||
                !string.Equals(actualValue, expectedValue, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    public static string ReadCurrentVersionString()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.1.0";
    }

    public static Version? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string clean = raw.Trim().TrimStart('v', 'V');
        int dashIdx = clean.IndexOfAny(['-', '+']);
        if (dashIdx > 0) clean = clean[..dashIdx];

        string[] parts = clean.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return null;
        int[] nums = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0) return null;
        }
        return new Version(nums[0], nums[1], nums[2], nums[3]);
    }

    private void PublishState(UpdateState next)
    {
        State = next;
        _dispatcher.TryEnqueue(() => StateChanged?.Invoke(next));
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Jolta/{ReadCurrentVersionString()} (Windows)");
        return client;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _periodicTimer?.Dispose(); } catch { }
        _periodicTimer = null;
        try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        _cts = null;
        _gate.Dispose();
    }

    // =========================================================================
    // MARK: - Win32 WinVerifyTrust P/Invoke
    // =========================================================================

    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdRevocationCheckChain = 0x00000040;

    private static (int Status, X500DistinguishedName? SignerSubject) VerifyTrustAndReadSigner(string filePath)
    {
        IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero,
            };
            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdRevocationCheckChain,
            };

            Guid action = WintrustActionGenericVerifyV2;
            int result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            X500DistinguishedName? signerSubject = null;

            try
            {
                if (result == 0 && data.hWVTStateData != IntPtr.Zero)
                {
                    IntPtr provData = WTHelperProvDataFromStateData(data.hWVTStateData);
                    if (provData != IntPtr.Zero)
                    {
                        IntPtr signer = WTHelperGetProvSignerFromChain(provData, 0, false, 0);
                        if (signer != IntPtr.Zero)
                        {
                            IntPtr provCertPtr = WTHelperGetProvCertFromChain(signer, 0);
                            if (provCertPtr != IntPtr.Zero)
                            {
                                var provCert = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(provCertPtr);
                                if (provCert.pCert != IntPtr.Zero)
                                {
                                    using var cert = new X509Certificate2(provCert.pCert);
                                    signerSubject = cert.SubjectName;
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                data.dwStateAction = WtdStateActionClose;
                _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            }

            return (result, signerSubject);
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hWnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner,
        uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);
}
