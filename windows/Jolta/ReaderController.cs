using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using JoltaFFI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace Jolta;

/// <summary>
/// One reused, locked-down WebView2 for rendering sanitized message bodies.
/// Independent defense-in-depth layers on top of the Rust core sanitizer:
/// - Isolated ephemeral user data folder + InPrivate profile
/// - Script, DevTools, script dialogs, host objects, context menus, autofill OFF
/// - Custom scheme registrations for `cid:` (served from core) and `x-remote:` (blocked)
/// - WebResourceRequested filter "*" blocks every external request (0 network hits)
/// - NavigationStarting cancels every post-load navigation; user-clicked http/https links
///   open in the default system browser
/// - FrameNavigationStarting and NewWindowRequested blocked
/// </summary>
public sealed class ReaderController
{
    private readonly WebView2 _webView;
    private readonly Core _core;
    private readonly string _userDataFolder;

    private bool _initialized;
    private Task? _initTask;
    private bool _allowNextDocumentLoad;
    private string? _lastHtml;
    private GraphiteTheme _theme;
    private TaskCompletionSource<bool>? _pendingLoad;
    private Stopwatch? _navClock;

    public int BlockedRequestCount { get; private set; }
    public int CidServedCount { get; private set; }
    public bool LastLoadSucceeded { get; private set; }
    public double LastDomContentLoadedMs { get; private set; }

    public ReaderController(WebView2 webView, Core core, GraphiteTheme theme)
    {
        _webView = webView;
        _core = core;
        _theme = theme;
        _userDataFolder = Path.Combine(Path.GetTempPath(), "jolta-win-webview2", $"p-{Environment.ProcessId}");
    }

    public Task EnsureInitializedAsync()
    {
        if (_initialized) return Task.CompletedTask;
        return _initTask ??= InitializeInternalAsync();
    }

    private async Task InitializeInternalAsync()
    {
        Directory.CreateDirectory(_userDataFolder);

        var cidScheme = new CoreWebView2CustomSchemeRegistration("cid")
        {
            HasAuthorityComponent = false,
            TreatAsSecure = 0,
        };
        var remoteScheme = new CoreWebView2CustomSchemeRegistration("x-remote")
        {
            HasAuthorityComponent = false,
            TreatAsSecure = 0,
        };

        var envOptions = new CoreWebView2EnvironmentOptions
        {
            CustomSchemeRegistrations = new List<CoreWebView2CustomSchemeRegistration> { cidScheme, remoteScheme },
        };

        var env = await CoreWebView2Environment.CreateWithOptionsAsync(
            browserExecutableFolder: null,
            userDataFolder: _userDataFolder,
            options: envOptions);

        var controllerOptions = env.CreateCoreWebView2ControllerOptions();
        controllerOptions.IsInPrivateModeEnabled = true;

        await _webView.EnsureCoreWebView2Async(env, controllerOptions);

        var core = _webView.CoreWebView2;
        var settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsStatusBarEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsZoomControlEnabled = false;

        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("cid:*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("x-remote:*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DOMContentLoaded += OnDomContentLoaded;
        core.NavigationCompleted += OnNavigationCompleted;

        _initialized = true;
    }

    public async Task<double> ShowHtmlAsync(string html, GraphiteTheme theme)
    {
        _theme = theme;
        _lastHtml = html;

        await EnsureInitializedAsync();

        var sw = Stopwatch.StartNew();
        _navClock = sw;
        LastDomContentLoadedMs = -1;
        var decorated = InjectThemeCss(html, theme);

        _pendingLoad?.TrySetCanceled();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingLoad = tcs;

        _allowNextDocumentLoad = true;
        _webView.NavigateToString(decorated);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reg = cts.Token.Register(() => tcs.TrySetResult(false));
        LastLoadSucceeded = await tcs.Task;

        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    public async Task ApplyThemeAsync(GraphiteTheme theme)
    {
        _theme = theme;
        if (_lastHtml is not null && _initialized)
        {
            await ShowHtmlAsync(_lastHtml, theme);
        }
    }

    private static string InjectThemeCss(string html, GraphiteTheme theme)
    {
        var style = $"<style id=\"jolta-theme\">{theme.ReaderThemeCss()}</style>";
        int idx = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? html.Insert(idx, style) : style + html;
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        var uri = args.Uri ?? "";
        // Allow ONLY the NavigateToString load we explicitly initiated.
        if (_allowNextDocumentLoad && (uri == "about:blank" || uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
        {
            _allowNextDocumentLoad = false;
            return;
        }

        // Cancel every post-load navigation (meta refresh, form submit, link click, redirect).
        args.Cancel = true;

        if (args.IsUserInitiated && Uri.TryCreate(uri, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
        {
            OpenExternalUri(parsed.AbsoluteUri);
        }
    }

    private void OnFrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        // Never allow embedded frames to navigate anywhere.
        args.Cancel = true;
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.IsUserInitiated && Uri.TryCreate(args.Uri, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            OpenExternalUri(parsed.AbsoluteUri);
        }
    }

    private void OnDomContentLoaded(CoreWebView2 sender, CoreWebView2DOMContentLoadedEventArgs args)
    {
        if (_navClock is { } sw && LastDomContentLoadedMs < 0)
        {
            LastDomContentLoadedMs = sw.Elapsed.TotalMilliseconds;
        }
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _pendingLoad?.TrySetResult(args.IsSuccess);
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var uri = args.Request.Uri ?? "";

        // Allow inline document & data URLs (already sanitized by the Rust core).
        if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Serve inline cid:<messageId>/<contentId> assets locally from the Rust core.
        if (uri.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
        {
            var deferral = args.GetDeferral();
            try
            {
                var path = uri["cid:".Length..];
                int slash = path.IndexOf('/');
                if (slash > 0 && long.TryParse(path[..slash], out long messageId))
                {
                    var cid = Uri.UnescapeDataString(path[(slash + 1)..]);
                    var attachment = await _core.InlineImage(messageId, cid);
                    var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(attachment.Bytes.AsBuffer());
                    stream.Seek(0);
                    var mime = string.IsNullOrWhiteSpace(attachment.MimeType) ? "application/octet-stream" : attachment.MimeType;
                    args.Response = sender.Environment.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {mime}");
                    CidServedCount++;
                    return;
                }
            }
            catch
            {
                // Fall through to empty response if attachment missing.
            }
            finally
            {
                if (args.Response is null)
                {
                    args.Response = sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                }
                deferral.Complete();
            }
            return;
        }

        // Block ALL remote / x-remote / unexpected network requests.
        BlockedRequestCount++;
        args.Response = sender.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
    }

    private static void OpenExternalUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors in spike.
        }
    }

    public void CleanupUserData()
    {
        try
        {
            if (Directory.Exists(_userDataFolder))
            {
                Directory.Delete(_userDataFolder, recursive: true);
            }
        }
        catch
        {
            // WebView2 child process may still be shutting down.
        }
    }
}
