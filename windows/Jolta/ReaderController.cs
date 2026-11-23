using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using JoltaFFI;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace Jolta;

/// <summary>
/// One reused, locked-down WebView2 for rendering sanitized message bodies.
/// Independent defense-in-depth layers on top of the Rust core sanitizer:
/// - Isolated ephemeral user data folder + InPrivate profile
/// - Page JavaScript, DevTools, script dialogs, host objects, web messages, autofill OFF
/// - Strict CSP on the single static shell document (`default-src 'none'; img-src cid: data: x-remote:; style-src 'unsafe-inline'; font-src data:`)
/// - Fast host-side DOM swap via ExecuteScriptAsync (sub-15ms subsequent opens!)
/// - Custom scheme registrations for `cid:` (served from Rust core) and `x-remote:` (blocked unless message allowed, fetched cookieless & referrer-free)
/// - WebResourceRequested filter "*" blocks every external request (0 network hits)
/// - NavigationStarting cancels every post-shell navigation and routes x-attachment / x-rsvp / x-join / external links
/// </summary>
public sealed class ReaderController
{
    private const string ShellHtml = """
        <!DOCTYPE html>
        <html>
        <head>
        <meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src cid: data: x-remote:; style-src 'unsafe-inline'; font-src data:;">
        <style id="jolta-theme"></style>
        <style id="jolta-images"></style>
        </head>
        <body></body>
        </html>
        """;

    private static readonly HttpClient RemoteImageClient = new(new HttpClientHandler
    {
        UseCookies = false,
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly WebView2 _webView;
    private readonly Core _core;
    private readonly string _userDataFolder;

    private bool _initialized;
    private bool _shellLoaded;
    private Task? _initTask;
    private bool _allowShellLoad;
    private string? _lastHtml;
    private GraphiteTheme _theme;
    private ReadingSize _textSize = ReadingSize.Standard;
    private HashSet<long> _allowedRemoteImages = new();
    private double _zoom = 1.0;
    private TaskCompletionSource<bool>? _pendingShellLoad;

    public int BlockedRequestCount { get; private set; }
    public int CidServedCount { get; private set; }
    public int RemoteImageServedCount { get; private set; }
    public bool LastLoadSucceeded { get; private set; }
    public double LastDomContentLoadedMs { get; private set; }

    public event Action<long, uint>? AttachmentClicked;
    public event Action<long>? SaveAllAttachmentsClicked;
    public event Action<long, string>? RsvpClicked;
    public event Action<string>? JoinMeetingClicked;
    public event Action<string>? ExternalLinkClicked;

    public ReaderController(WebView2 webView, Core core, GraphiteTheme theme)
    {
        _webView = webView;
        _core = core;
        _theme = theme;
        _userDataFolder = Path.Combine(Path.GetTempPath(), "jolta-win-webview2", $"p-{Environment.ProcessId}");
    }

    public Task EnsureInitializedAsync()
    {
        if (_initialized && _shellLoaded) return Task.CompletedTask;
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
        core.NavigationCompleted += OnNavigationCompleted;

        _initialized = true;

        // Load the locked-down empty shell document once; all conversations swap into it via host DOM injection.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingShellLoad = tcs;
        _allowShellLoad = true;
        _webView.NavigateToString(ShellHtml);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reg = cts.Token.Register(() => tcs.TrySetResult(false));
        _shellLoaded = await tcs.Task;
    }

    public async Task<double> ShowHtmlAsync(
        string html,
        GraphiteTheme theme,
        ReadingSize textSize = ReadingSize.Standard,
        HashSet<long>? allowedRemoteImages = null,
        long? startMessageId = null)
    {
        _theme = theme;
        _textSize = textSize;
        _allowedRemoteImages = allowedRemoteImages is not null ? new HashSet<long>(allowedRemoteImages) : new HashSet<long>();
        _lastHtml = html;

        await EnsureInitializedAsync();

        var sw = Stopwatch.StartNew();
        LastDomContentLoadedMs = -1;

        var themeCss = theme.ReaderThemeCss(textSize);
        var imagesCss = BuildRemoteImageCss(_allowedRemoteImages);

        // Host-side DOM swap runs even with page IsScriptEnabled = false, keeping
        // the locked-down CSP shell alive and avoiding ~90ms full document navigations.
        var htmlJson = JsonSerializer.Serialize(html);
        var themeJson = JsonSerializer.Serialize(themeCss);
        var imagesJson = JsonSerializer.Serialize(imagesCss);
        var startIdJson = startMessageId is { } sid ? JsonSerializer.Serialize("m" + sid) : "null";
        var zoomStr = _zoom.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        var script = $$"""
            (() => {
              const doc = new DOMParser().parseFromString({{htmlJson}}, "text/html");
              const head = document.head;
              for (const old of [...head.querySelectorAll("style:not([id])")]) old.remove();
              const themeEl = document.getElementById("jolta-theme");
              for (const s of [...doc.head.querySelectorAll("style")]) {
                const copy = document.createElement("style");
                copy.textContent = s.textContent;
                head.insertBefore(copy, themeEl);
              }
              if (themeEl) themeEl.textContent = {{themeJson}};
              const imgEl = document.getElementById("jolta-images");
              if (imgEl) imgEl.textContent = {{imagesJson}};

              const body = document.body;
              body.replaceChildren(...[...doc.body.childNodes].map(n => document.importNode(n, true)));
              document.documentElement.style.zoom = "{{zoomStr}}";

              const fit = (el) => {
                if (!el || !el.clientWidth) return;
                el.style.zoom = "";
                for (const img of el.querySelectorAll("img")) {
                  const fitted = img.getBoundingClientRect().width;
                  img.classList.add("jolta-natural");
                  const natural = img.getBoundingClientRect().width;
                  img.classList.remove("jolta-natural");
                  img.classList.toggle("jolta-fit", natural > fitted + 1);
                }
                if (el.classList.contains("jolta-wide")) {
                  const scale = el.clientWidth / el.scrollWidth;
                  if (scale < 1 && scale >= 0.5) el.style.zoom = String(scale);
                }
              };
              document.querySelectorAll(".jolta-body").forEach(fit);

              const startId = {{startIdJson}};
              const target = startId ? document.getElementById(startId)?.closest("details.jolta-message") : null;
              if (target) {
                target.scrollIntoView({ block: "start", behavior: "instant" });
              } else {
                window.scrollTo(0, 0);
              }
              return document.body.children.length;
            })()
            """;

        try
        {
            var result = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            LastLoadSucceeded = !string.IsNullOrEmpty(result) && result != "null";
            LastDomContentLoadedMs = sw.Elapsed.TotalMilliseconds;
        }
        catch
        {
            LastLoadSucceeded = false;
        }

        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    public async Task ApplyThemeAsync(GraphiteTheme theme, ReadingSize textSize = ReadingSize.Standard)
    {
        _theme = theme;
        _textSize = textSize;
        if (!_initialized || !_shellLoaded) return;
        var themeJson = JsonSerializer.Serialize(theme.ReaderThemeCss(textSize));
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(
                $"(() => {{ const el = document.getElementById('jolta-theme'); if (el) el.textContent = {themeJson}; }})()");
        }
        catch { }
    }

    public async Task SetZoomAsync(double zoom)
    {
        _zoom = zoom;
        if (!_initialized || !_shellLoaded) return;
        var zoomStr = zoom.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync($"document.documentElement.style.zoom = '{zoomStr}';");
        }
        catch { }
    }

    public async Task ScrollPagesAsync(int pages)
    {
        if (!_initialized || !_shellLoaded) return;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(
                $"window.scrollBy({{ top: {pages} * Math.max(120, window.innerHeight - 44), behavior: 'smooth' }});");
        }
        catch { }
    }

    public async Task<bool> FindAsync(string query, bool backwards)
    {
        if (!_initialized || !_shellLoaded) return false;
        if (string.IsNullOrEmpty(query))
        {
            try { await _webView.CoreWebView2.ExecuteScriptAsync("window.getSelection()?.removeAllRanges();"); } catch { }
            return false;
        }
        try
        {
            var qJson = JsonSerializer.Serialize(query);
            var back = backwards ? "true" : "false";
            var res = await _webView.CoreWebView2.ExecuteScriptAsync(
                $"window.find({qJson}, false, {back}, true, false, false, false)");
            return res == "true";
        }
        catch
        {
            return false;
        }
    }

    private static string BuildRemoteImageCss(HashSet<long> allowed)
    {
        var exclusions = string.Concat(allowed.OrderBy(id => id).Select(id => $":not([src^=\"x-remote:{id}/\"])"));
        return $"body:not(#jolta-a):not(#jolta-b) .jolta-body img[src^=\"x-remote:\"]{exclusions} {{ display: none !important; }}";
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        var uri = args.Uri ?? "";
        if (_allowShellLoad && (uri == "about:blank" || uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
        {
            _allowShellLoad = false;
            return;
        }

        // Cancel every post-shell navigation (meta refresh, form submit, link click, redirect).
        args.Cancel = true;

        if (!args.IsUserInitiated) return;
        DispatchLink(uri);
    }

    private void OnFrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        args.Cancel = true;
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.IsUserInitiated && !string.IsNullOrEmpty(args.Uri))
        {
            DispatchLink(args.Uri);
        }
    }

    private void DispatchLink(string uri)
    {
        if (uri.StartsWith("x-attachment:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["x-attachment:".Length..];
            var parts = rest.Split('/');
            if (parts.Length == 2 && long.TryParse(parts[0], out long msgId))
            {
                if (parts[1] == "all")
                {
                    SaveAllAttachmentsClicked?.Invoke(msgId);
                }
                else if (uint.TryParse(parts[1], out uint index))
                {
                    AttachmentClicked?.Invoke(msgId, index);
                }
            }
            return;
        }

        if (uri.StartsWith("x-rsvp:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["x-rsvp:".Length..];
            var parts = rest.Split('/');
            if (parts.Length == 2 && long.TryParse(parts[0], out long msgId))
            {
                RsvpClicked?.Invoke(msgId, parts[1]);
            }
            return;
        }

        if (uri.StartsWith("x-join:", StringComparison.OrdinalIgnoreCase))
        {
            JoinMeetingClicked?.Invoke(uri);
            return;
        }

        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
        {
            ExternalLinkClicked?.Invoke(parsed.AbsoluteUri);
        }
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _pendingShellLoad?.TrySetResult(args.IsSuccess);
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var uri = args.Request.Uri ?? "";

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
            catch { }
            finally
            {
                args.Response ??= sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                deferral.Complete();
            }
            return;
        }

        // Serve x-remote:<messageId>/<httpUrl> ONLY when the user allowed or trusted this message.
        if (uri.StartsWith("x-remote:", StringComparison.OrdinalIgnoreCase))
        {
            var path = uri["x-remote:".Length..];
            int slash = path.IndexOf('/');
            if (slash > 0 &&
                long.TryParse(path[..slash], out long messageId) &&
                _allowedRemoteImages.Contains(messageId) &&
                Uri.TryCreate(path[(slash + 1)..], UriKind.Absolute, out var target) &&
                (target.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                var deferral = args.GetDeferral();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, target);
                    req.Headers.Referrer = null;
                    using var resp = await RemoteImageClient.SendAsync(req);
                    if (resp.IsSuccessStatusCode)
                    {
                        var bytes = await resp.Content.ReadAsByteArrayAsync();
                        var stream = new InMemoryRandomAccessStream();
                        await stream.WriteAsync(bytes.AsBuffer());
                        stream.Seek(0);
                        var mime = resp.Content.Headers.ContentType?.MediaType ?? "image/gif";
                        args.Response = sender.Environment.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {mime}");
                        RemoteImageServedCount++;
                        return;
                    }
                }
                catch { }
                finally
                {
                    args.Response ??= sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                    deferral.Complete();
                }
                return;
            }
        }

        // Block ALL other / unallowed remote requests.
        BlockedRequestCount++;
        args.Response = sender.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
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
        catch { }
    }
}
