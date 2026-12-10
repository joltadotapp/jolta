using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using JoltaFFI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace Jolta;

/// <summary>
/// A hovered external link split so the real destination host (including punycode)
/// stands out even when userinfo, a long subdomain, or a long query tries to hide it.
/// </summary>
public sealed record ReaderLinkPreview(string Url, string Prefix, string Host, string Suffix)
{
    public static ReaderLinkPreview? TryCreate(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var parsed)) return null;

        string scheme = parsed.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "mailto")) return null;

        // Use ASCII/punycode authority representation so homograph IDNs stay visibly xn--...
        string raw = parsed.AbsoluteUri;
        if (scheme == "mailto")
        {
            const string mailtoPrefix = "mailto:";
            string rest = raw.Length >= mailtoPrefix.Length ? raw[mailtoPrefix.Length..] : "";
            int q = rest.IndexOf('?');
            if (q >= 0)
            {
                return new ReaderLinkPreview(raw, mailtoPrefix, rest[..q], rest[q..]);
            }
            return new ReaderLinkPreview(raw, mailtoPrefix, rest, "");
        }

        int schemeSep = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep >= 0)
        {
            int authorityStart = schemeSep + 3;
            int authorityEnd = raw.IndexOfAny(['/', '?', '#'], authorityStart);
            if (authorityEnd < 0) authorityEnd = raw.Length;

            int atIdx = raw.LastIndexOf('@', authorityEnd - 1, authorityEnd - authorityStart);
            int hostStart = atIdx >= 0 ? atIdx + 1 : authorityStart;
            int hostEnd;
            if (hostStart < authorityEnd && raw[hostStart] == '[')
            {
                int close = raw.IndexOf(']', hostStart, authorityEnd - hostStart);
                hostEnd = close >= 0 ? close + 1 : authorityEnd;
            }
            else
            {
                int colon = raw.IndexOf(':', hostStart, authorityEnd - hostStart);
                hostEnd = colon >= 0 ? colon : authorityEnd;
            }

            if (hostStart < hostEnd)
            {
                return new ReaderLinkPreview(
                    raw,
                    raw[..hostStart],
                    raw[hostStart..hostEnd],
                    raw[hostEnd..]);
            }
        }

        return new ReaderLinkPreview(raw, "", raw, "");
    }
}

/// <summary>
/// One reused, locked-down WebView2 for rendering sanitized message bodies.
/// Independent defense-in-depth layers on top of the Rust core sanitizer:
/// - Isolated ephemeral user data folder + InPrivate profile
/// - Page JavaScript, DevTools, script dialogs, host objects, web messages, autofill OFF
/// - Strict CSP on the single static shell document (`default-src 'none'; img-src cid: data: x-remote:; style-src 'unsafe-inline'; font-src data:`)
/// - Fast host-side DOM swap and in-place live thread updates via ExecuteScriptAsync
/// - Custom scheme registrations for `cid:` (served from Rust core) and `x-remote:` (blocked unless message allowed, fetched cookieless & referrer-free)
/// - WebResourceRequested filter "*" blocks every external request (0 network hits)
/// - NavigationStarting cancels every post-shell navigation and routes x-attachment / x-rsvp / x-join / external links
/// - Custom ContextMenuRequested clears all default Chromium items and shows only Jolta's Graphite actions
/// </summary>
public sealed class ReaderController
{
    private const string ShellHtml = """
        <!DOCTYPE html>
        <html>
        <head>
        <meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src cid: data: x-remote:; style-src 'unsafe-inline'; font-src data:;">
        <meta name="jolta-page" content="0">
        <style id="jolta-theme"></style>
        <style id="jolta-images"></style>
        </head>
        <body></body>
        </html>
        """;

    private const string FitHelperJs = """
        const zoomBody = (body) => {
          body.style.zoom = "";
          if (!body.classList.contains("jolta-wide") || body.querySelector("img.jolta-full")) return;
          const scale = body.clientWidth / body.scrollWidth;
          if (scale < 1 && scale >= 0.5) body.style.zoom = String(scale);
        };
        const fit = (body) => {
          if (!body || !body.clientWidth) return;
          body.style.zoom = "";
          const full = [...body.querySelectorAll("img.jolta-full")];
          for (const img of full) img.classList.remove("jolta-full");
          for (const img of body.querySelectorAll("img")) {
            const fitted = img.getBoundingClientRect().width;
            img.classList.add("jolta-natural");
            const natural = img.getBoundingClientRect().width;
            img.classList.remove("jolta-natural");
            img.classList.toggle("jolta-fit", natural > fitted + 1);
            if (natural > fitted + 1 && full.includes(img)) img.classList.add("jolta-full");
          }
          zoomBody(body);
        };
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
    private long _generation;
    private GraphiteTheme _theme;
    private ReadingSize _textSize = ReadingSize.Standard;
    private HashSet<long> _allowedRemoteImages = new();
    private double _zoom = 1.0;
    private TaskCompletionSource<bool>? _pendingShellLoad;
    private CancellationTokenSource? _refitDebounceCts;

    public int BlockedRequestCount { get; private set; }
    public int CidServedCount { get; private set; }
    public int RemoteImageServedCount { get; private set; }
    public bool LastLoadSucceeded { get; private set; }
    public double LastDomContentLoadedMs { get; private set; }

    /// <summary>
    /// Optional provider for extra items appended to the reader's custom context menu
    /// (e.g. Load Images, Always Load Images from sender, Stop Loading Images from sender).
    /// </summary>
    public Func<IReadOnlyList<(string Label, Action Handler)>>? ExtraMenuItemsProvider { get; set; }

    public event Action<long, uint>? AttachmentClicked;
    public event Action<long>? SaveAllAttachmentsClicked;
    public event Action<long, string>? RsvpClicked;
    public event Action<long, ReplyMode>? ReplyMessageClicked;
    public event Action<string>? JoinMeetingClicked;
    public event Action<string>? ExternalLinkClicked;
    public event Action<ReaderLinkPreview?>? HoveredLinkChanged;
    public event Action? WebView2RuntimeMissing;

    public ReaderController(WebView2 webView, Core core, GraphiteTheme theme)
    {
        _webView = webView;
        _core = core;
        _theme = theme;
        _userDataFolder = Path.Combine(Path.GetTempPath(), "jolta-win-webview2", $"p-{Environment.ProcessId}");
        _webView.SizeChanged += OnWebViewSizeChanged;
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

        try
        {
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch
        {
            _initTask = null;
            WebView2RuntimeMissing?.Invoke();
            return;
        }

        CoreWebView2Environment env;
        try
        {
            env = await CoreWebView2Environment.CreateWithOptionsAsync(
                browserExecutableFolder: null,
                userDataFolder: _userDataFolder,
                options: envOptions);
        }
        catch
        {
            _initTask = null;
            WebView2RuntimeMissing?.Invoke();
            return;
        }

        var controllerOptions = env.CreateCoreWebView2ControllerOptions();
        controllerOptions.IsInPrivateModeEnabled = true;

        await _webView.EnsureCoreWebView2Async(env, controllerOptions);

        var core = _webView.CoreWebView2;
        var settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        // Enabled solely so ContextMenuRequested fires; OnContextMenuRequested immediately clears
        // all default Chromium items and populates only Jolta's own Graphite actions.
        settings.AreDefaultContextMenusEnabled = true;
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
        core.ContextMenuRequested += OnContextMenuRequested;
        core.StatusBarTextChanged += OnStatusBarTextChanged;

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
        long generation = ++_generation;
        HoveredLinkChanged?.Invoke(null);

        await EnsureInitializedAsync();

        var sw = Stopwatch.StartNew();
        LastDomContentLoadedMs = -1;

        var themeCss = BuildThemeCss(theme, textSize);
        var imagesCss = BuildRemoteImageCss(_allowedRemoteImages);

        // Host-side DOM swap runs even with page IsScriptEnabled = false, keeping
        // the locked-down CSP shell alive and avoiding ~90ms full document navigations.
        var htmlJson = JsonSerializer.Serialize(html);
        var themeJson = JsonSerializer.Serialize(themeCss);
        var imagesJson = JsonSerializer.Serialize(imagesCss);
        var startIdJson = startMessageId is { } sid ? JsonSerializer.Serialize("m" + sid) : "null";
        var genJson = JsonSerializer.Serialize(generation.ToString(CultureInfo.InvariantCulture));
        var zoomStr = _zoom.ToString("0.###", CultureInfo.InvariantCulture);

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
              let pageMeta = head.querySelector('meta[name="jolta-page"]');
              if (!pageMeta) {
                pageMeta = document.createElement("meta");
                pageMeta.name = "jolta-page";
                head.appendChild(pageMeta);
              }
              pageMeta.content = {{genJson}};
              if (themeEl) themeEl.textContent = {{themeJson}};
              const imgEl = document.getElementById("jolta-images");
              if (imgEl) imgEl.textContent = {{imagesJson}};

              const body = document.body;
              body.replaceChildren(...[...doc.body.childNodes].map(n => document.importNode(n, true)));
              document.documentElement.style.zoom = "{{zoomStr}}";

              {{FitHelperJs}}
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

    /// <summary>
    /// Updates the currently shown conversation DOM in place without reloading:
    /// preserves scroll anchor, expanded/collapsed &lt;details.jolta-message&gt; state,
    /// text selection, and loaded images; updates changed messages, adds newly arrived
    /// messages with `.jolta-new` and a "New" badge, updates `#jolta-images`, and returns
    /// the IDs of newly added messages whose summary header is below the viewport.
    /// Falls back to a full DOM swap if an in-place patch cannot be applied cleanly.
    /// </summary>
    public async Task<long[]> UpdateHtmlInPlaceAsync(string html, HashSet<long>? allowedRemoteImages = null)
    {
        if (allowedRemoteImages is not null)
        {
            _allowedRemoteImages = new HashSet<long>(allowedRemoteImages);
        }

        if (!_initialized || !_shellLoaded || string.IsNullOrEmpty(_lastHtml))
        {
            await ShowHtmlAsync(html, _theme, _textSize, _allowedRemoteImages);
            return [];
        }

        long generation = _generation;
        string previousHtml = _lastHtml;
        string imagesCss = BuildRemoteImageCss(_allowedRemoteImages);

        var htmlJson = JsonSerializer.Serialize(html);
        var prevJson = JsonSerializer.Serialize(previousHtml);
        var imagesJson = JsonSerializer.Serialize(imagesCss);
        var genJson = JsonSerializer.Serialize(generation.ToString(CultureInfo.InvariantCulture));

        var script = $$"""
            (() => {
              const pageMeta = document.head.querySelector('meta[name="jolta-page"]');
              if (!pageMeta || pageMeta.content !== {{genJson}}) return null;

              const parse = (text) => new DOMParser().parseFromString(text, "text/html");
              const fresh = parse({{htmlJson}});
              const key = (d) => d.querySelector(":scope > .jolta-body")?.id;
              const shape = (d) => { const c = d.cloneNode(true); c.removeAttribute("open"); return c.outerHTML; };

              const before = new Map([...parse({{prevJson}}).querySelectorAll("body > details.jolta-message")].map((d) => [key(d), shape(d)]));
              const wanted = [...fresh.querySelectorAll("body > details.jolta-message")];
              const styles = [...document.head.querySelectorAll("style:not([id])")];
              const freshStyles = [...fresh.head.querySelectorAll("style:not([id])")];
              if (styles.length !== freshStyles.length || wanted.length === 0 || wanted.some((d) => !key(d))) return null;

              const ids = new Set(wanted.map(key));
              const live = [...document.querySelectorAll("body > details.jolta-message")];
              const anchor = live.find((d) => ids.has(key(d)) && d.getBoundingClientRect().bottom > 0);
              const anchorKey = anchor && key(anchor);
              const top = anchor?.getBoundingClientRect().top ?? 0;

              // Mark previously-new messages whose summary was already visible before this arrival as seen.
              for (const d of document.querySelectorAll("details.jolta-new")) {
                const s = d.querySelector(":scope > summary");
                if (s) {
                  const r = s.getBoundingClientRect();
                  if (r.top >= 0 && r.bottom <= window.innerHeight) d.classList.add("jolta-seen");
                }
              }

              freshStyles.forEach((s, i) => { if (styles[i].textContent !== s.textContent) styles[i].textContent = s.textContent; });
              const imgEl = document.getElementById("jolta-images");
              if (imgEl) imgEl.textContent = {{imagesJson}};

              for (const d of live) {
                if (!ids.has(key(d))) d.remove();
              }

              {{FitHelperJs}}

              const added = [];
              let previousNode = null;
              for (const d of wanted) {
                const id = key(d);
                let node = document.getElementById(id)?.closest("body > details.jolta-message");
                if (!node || before.get(id) !== shape(d)) {
                  const next = document.importNode(d, true);
                  const isNew = !node || node.classList.contains("jolta-new");
                  if (isNew) {
                    next.classList.add("jolta-new");
                    if (node && node.classList.contains("jolta-seen")) next.classList.add("jolta-seen");
                    if (!next.querySelector(":scope > summary > .jolta-new-mark")) {
                      next.querySelector(":scope > summary > .jolta-from")?.insertAdjacentHTML("afterend", '<span class="jolta-new-mark">New</span>');
                    }
                  }
                  if (node) {
                    next.open = node.open;
                    node.replaceWith(next);
                  } else {
                    added.push(next);
                  }
                  node = next;
                }
                if (previousNode ? previousNode.nextElementSibling !== node : document.body.firstElementChild !== node) {
                  if (previousNode) previousNode.after(node); else document.body.prepend(node);
                }
                if (node.open) fit(node.querySelector(":scope > .jolta-body"));
                previousNode = node;
              }

              // Earlier new messages that were already viewed lose their "New" badge when newer ones arrive.
              if (added.length > 0) {
                for (const d of document.querySelectorAll("details.jolta-new.jolta-seen")) {
                  d.classList.remove("jolta-new", "jolta-seen");
                  d.querySelector(":scope > summary > .jolta-new-mark")?.remove();
                }
              }

              const moved = anchorKey && document.getElementById(anchorKey);
              if (moved) {
                const movedMsg = moved.closest("details.jolta-message");
                if (movedMsg) window.scrollBy(0, movedMsg.getBoundingClientRect().top - top);
              }

              const belowIds = [];
              for (const d of added) {
                const summary = d.querySelector(":scope > summary");
                const k = key(d);
                if (!summary || !k) continue;
                const rect = summary.getBoundingClientRect();
                if (rect.bottom > window.innerHeight) {
                  belowIds.push(k.slice(1));
                } else {
                  d.classList.add("jolta-seen");
                }
              }
              return belowIds;
            })()
            """;

        try
        {
            var raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(raw) || raw == "null")
            {
                if (_generation == generation)
                {
                    await ShowHtmlAsync(html, _theme, _textSize, _allowedRemoteImages);
                }
                return [];
            }

            if (_generation == generation)
            {
                _lastHtml = html;
            }

            var parsed = JsonSerializer.Deserialize<string[]>(raw);
            if (parsed is null || parsed.Length == 0) return [];

            var result = new List<long>(parsed.Length);
            foreach (var s in parsed)
            {
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
                {
                    result.Add(id);
                }
            }
            return result.ToArray();
        }
        catch
        {
            if (_generation == generation)
            {
                await ShowHtmlAsync(html, _theme, _textSize, _allowedRemoteImages);
            }
            return [];
        }
    }

    /// <summary>
    /// Scrolls the specified message's header into view and marks any "New" badge as seen.
    /// </summary>
    public async Task RevealMessageAsync(long messageId, bool smooth = true)
    {
        if (!_initialized || !_shellLoaded) return;
        var idJson = JsonSerializer.Serialize("m" + messageId.ToString(CultureInfo.InvariantCulture));
        var behavior = smooth ? "smooth" : "instant";
        var script = $$"""
            (() => {
              const details = document.getElementById({{idJson}})?.closest("details.jolta-message");
              if (!details) return;
              details.scrollIntoView({ block: "start", behavior: "{{behavior}}" });
              if (details.classList.contains("jolta-new")) {
                details.classList.add("jolta-seen");
              }
            })()
            """;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Toggles full-size zoom on a fitted image (`.jolta-fit` outside links) at the given
    /// viewport coordinates, keeping the clicked point anchored in place. Works cleanly with
    /// page JavaScript disabled (`IsScriptEnabled = false`).
    /// </summary>
    public async Task ToggleImageZoomAtAsync(double x, double y)
    {
        if (!_initialized || !_shellLoaded) return;
        var xStr = x.ToString("0.###", CultureInfo.InvariantCulture);
        var yStr = y.ToString("0.###", CultureInfo.InvariantCulture);
        var zoomStr = (_zoom > 0 ? _zoom : 1.0).ToString("0.###", CultureInfo.InvariantCulture);

        var script = $$"""
            (() => {
              const z = {{zoomStr}};
              const x = {{xStr}};
              const y = {{yStr}};
              let cx = x, cy = y;
              let el = document.elementFromPoint(cx, cy);
              if (!(el && el.matches && el.matches("img.jolta-fit")) && z !== 1) {
                cx = x / z;
                cy = y / z;
                el = document.elementFromPoint(cx, cy);
              }
              const img = el && el.matches && el.matches("img.jolta-fit") ? el : null;
              if (!img || img.closest("a[href]")) return false;
              const body = img.closest(".jolta-body");
              if (!body) return false;
              const was = img.getBoundingClientRect();
              const rx = was.width > 0 ? (cx - was.left) / was.width : 0.5;
              const ry = was.height > 0 ? (cy - was.top) / was.height : 0.5;
              img.classList.toggle("jolta-full");
              body.style.zoom = "";
              if (body.classList.contains("jolta-wide") && !body.querySelector("img.jolta-full")) {
                const scale = body.clientWidth / body.scrollWidth;
                if (scale < 1 && scale >= 0.5) body.style.zoom = String(scale);
              }
              const now = img.getBoundingClientRect();
              body.scrollLeft += now.left + rx * now.width - cx;
              window.scrollBy(0, now.top + ry * now.height - cy);
              return true;
            })()
            """;

        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Refits `.jolta-fit` image markers and `.jolta-wide` layout scaling across all open
    /// message bodies (e.g. after resize or newly decoded images).
    /// </summary>
    public async Task RefitLayoutAsync()
    {
        if (!_initialized || !_shellLoaded || string.IsNullOrEmpty(_lastHtml)) return;
        var script = $$"""
            (() => {
              {{FitHelperJs}}
              document.querySelectorAll(".jolta-body").forEach(fit);
            })()
            """;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Expands or collapses messages by id.
    /// </summary>
    public async Task ExpandMessagesAsync(IReadOnlyDictionary<long, bool> states)
    {
        if (!_initialized || !_shellLoaded || states.Count == 0) return;
        var map = states.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value);
        var mapJson = JsonSerializer.Serialize(map);
        var script = $$"""
            (() => {
              {{FitHelperJs}}
              const states = {{mapJson}};
              for (const [id, open] of Object.entries(states)) {
                const details = document.getElementById("m" + id)?.closest("details.jolta-message");
                if (details) {
                  details.open = !!open;
                  if (details.open) fit(details.querySelector(":scope > .jolta-body"));
                }
              }
            })()
            """;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Reflects pending RSVP choices and sending state onto an invitation card in place.
    /// </summary>
    public async Task ReflectRsvpStateAsync(
        long messageId,
        InvitationAnswer? chosen,
        bool sending,
        bool quiet,
        string note,
        bool occurrenceOnly,
        string? occurrenceDay)
    {
        if (!_initialized || !_shellLoaded) return;
        var idJson = JsonSerializer.Serialize(messageId.ToString(CultureInfo.InvariantCulture));
        var chosenStr = chosen switch
        {
            InvitationAnswer.Accept => "accept",
            InvitationAnswer.Maybe => "maybe",
            InvitationAnswer.Decline => "decline",
            _ => "",
        };
        var chosenJson = JsonSerializer.Serialize(chosenStr);
        var noteJson = JsonSerializer.Serialize((note ?? "").Trim());
        var dayJson = JsonSerializer.Serialize(occurrenceDay ?? "");
        var sendingJs = sending ? "true" : "false";
        var quietJs = quiet ? "true" : "false";
        var onlyJs = occurrenceOnly ? "true" : "false";

        var script = $$"""
            (() => {
              const card = document.querySelector(`[data-rsvp="${{{idJson}}}"]`);
              if (!card) return;
              card.classList.toggle("jolta-sending", {{sendingJs}});
              const chosen = {{chosenJson}};
              for (const b of card.querySelectorAll(".jolta-rsvp a")) {
                const on = b.dataset.answer === chosen;
                b.classList.toggle("jolta-chosen", on);
                b.setAttribute("aria-pressed", String(on));
                const span = b.querySelector("span");
                if (span) span.textContent = on ? (b.dataset.done || span.textContent) : (b.dataset.label || span.textContent);
              }
              const quietLink = card.querySelector(".jolta-rsvp-quiet");
              if (quietLink) quietLink.classList.toggle("jolta-on", {{quietJs}});
              const note = {{noteJson}};
              const noteLink = card.querySelector(".jolta-rsvp-note");
              if (noteLink) {
                noteLink.textContent = note ? "Note: " + note : "Add a note";
                noteLink.classList.toggle("jolta-on", !!note);
              }
              const scope = card.querySelector(".jolta-rsvp-scope");
              if (scope) {
                const day = {{dayJson}};
                const only = {{onlyJs}};
                const span = scope.querySelector("span");
                if (span) span.textContent = only ? (day ? "Only " + day : "This event only") : "Whole series";
                scope.classList.toggle("jolta-on", only);
              }
            })()
            """;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Toggles the visual sending state on an invitation or proposal card.
    /// </summary>
    public async Task SetCardSendingAsync(long messageId, bool sending)
    {
        if (!_initialized || !_shellLoaded) return;
        var idJson = JsonSerializer.Serialize(messageId.ToString(CultureInfo.InvariantCulture));
        var sendingJs = sending ? "true" : "false";
        var script = $$"""
            (() => {
              const card = document.querySelector(`[data-rsvp="${{{idJson}}}"]`);
              if (card) card.classList.toggle("jolta-sending", {{sendingJs}});
            })()
            """;
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    /// <summary>
    /// Returns the bounding client rect of an element inside the reader viewport, or null if absent.
    /// </summary>
    public async Task<(double Left, double Top, double Width, double Height)?> GetElementRectAsync(string selector)
    {
        if (!_initialized || !_shellLoaded || string.IsNullOrEmpty(selector)) return null;
        var selectorJson = JsonSerializer.Serialize(selector);
        var script = $$"""
            (() => {
              const el = document.querySelector({{selectorJson}});
              if (!el) return null;
              const r = el.getBoundingClientRect();
              return [r.left, r.top, r.width, r.height];
            })()
            """;
        try
        {
            var raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(raw) || raw == "null") return null;
            var arr = JsonSerializer.Deserialize<double[]>(raw);
            if (arr is { Length: 4 })
            {
                return (arr[0], arr[1], arr[2], arr[3]);
            }
        }
        catch { }
        return null;
    }

    public async Task ApplyThemeAsync(GraphiteTheme theme, ReadingSize textSize = ReadingSize.Standard)
    {
        _theme = theme;
        _textSize = textSize;
        if (!_initialized || !_shellLoaded) return;
        var themeJson = JsonSerializer.Serialize(BuildThemeCss(theme, textSize));
        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(
                $"(() => {{ const el = document.getElementById('jolta-theme'); if (el) el.textContent = {themeJson}; }})()");
        }
        catch { }
    }

    /// <summary>
    /// Extends the theme CSS with macOS Reader.swift parity tokens: 28px left/right gutter
    /// aligned with the reader toolbar & subject, and a top hairline on the first message
    /// so no separate bottom border is needed on the reader subject header.
    /// </summary>
    private static string BuildThemeCss(GraphiteTheme theme, ReadingSize textSize) =>
        theme.ReaderThemeCss(textSize) +
        " body { padding: 0 28px 40px; } .jolta-message:first-child { border-top: 1px solid var(--line2); }";

    public async Task SetZoomAsync(double zoom)
    {
        _zoom = zoom;
        if (!_initialized || !_shellLoaded) return;
        var zoomStr = zoom.ToString("0.###", CultureInfo.InvariantCulture);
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

    private void OnContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        // Strip every built-in browser menu item (Inspect, Reload, Save As, Print, View Source, etc.).
        args.MenuItems.Clear();

        var env = sender.Environment;
        var target = args.ContextMenuTarget;

        string externalUri = "";
        bool hasValidLink = target.HasLinkUri &&
            TryParseAllowedExternalLink(target.LinkUri, out externalUri);
        bool hasSelection = target.HasSelection;
        IReadOnlyList<(string Label, Action Handler)>? extras = null;
        try
        {
            extras = ExtraMenuItemsProvider?.Invoke();
        }
        catch { }
        bool hasExtras = extras is { Count: > 0 };

        if (hasValidLink)
        {
            var linkUri = externalUri;
            var openItem = env.CreateContextMenuItem("Open Link\u2026", null, CoreWebView2ContextMenuItemKind.Command);
            openItem.CustomItemSelected += (_, _) => ExternalLinkClicked?.Invoke(linkUri);
            args.MenuItems.Add(openItem);

            var copyLinkItem = env.CreateContextMenuItem("Copy Link", null, CoreWebView2ContextMenuItemKind.Command);
            copyLinkItem.CustomItemSelected += (_, _) => CopyTextToClipboard(linkUri);
            args.MenuItems.Add(copyLinkItem);

            if (hasSelection || hasExtras)
            {
                args.MenuItems.Add(env.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
            }
        }

        if (hasSelection)
        {
            var copyItem = env.CreateContextMenuItem("Copy", null, CoreWebView2ContextMenuItemKind.Command);
            copyItem.CustomItemSelected += (_, _) => _ = CopySelectionAsync();
            args.MenuItems.Add(copyItem);

            if (hasExtras)
            {
                args.MenuItems.Add(env.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
            }
        }

        if (hasExtras && extras is not null)
        {
            foreach (var (label, handler) in extras)
            {
                if (string.IsNullOrEmpty(label) || label == "-")
                {
                    args.MenuItems.Add(env.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
                    continue;
                }
                var action = handler;
                var item = env.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
                item.CustomItemSelected += (_, _) => action();
                args.MenuItems.Add(item);
            }
        }

        if (args.MenuItems.Count == 0)
        {
            args.Handled = true;
        }
    }

    private async Task CopySelectionAsync()
    {
        if (!_initialized || !_shellLoaded) return;
        try
        {
            var raw = await _webView.CoreWebView2.ExecuteScriptAsync("window.getSelection()?.toString() ?? ''");
            var text = JsonSerializer.Deserialize<string>(raw);
            if (!string.IsNullOrEmpty(text))
            {
                CopyTextToClipboard(text);
            }
        }
        catch { }
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch { }
    }

    private static bool TryParseAllowedExternalLink(string? rawUri, out string normalizedUri)
    {
        if (!string.IsNullOrEmpty(rawUri) &&
            Uri.TryCreate(rawUri, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             parsed.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
        {
            normalizedUri = parsed.AbsoluteUri;
            return true;
        }
        normalizedUri = "";
        return false;
    }

    private void OnWebViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized || !_shellLoaded || string.IsNullOrEmpty(_lastHtml)) return;
        ScheduleRefitLayout();
    }

    private void ScheduleRefitLayout()
    {
        _refitDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _refitDebounceCts = cts;
        var dispatcher = _webView.DispatcherQueue;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80, cts.Token);
                if (cts.IsCancellationRequested) return;
                dispatcher?.TryEnqueue(() =>
                {
                    if (!cts.IsCancellationRequested)
                    {
                        _ = RefitLayoutAsync();
                    }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void OnStatusBarTextChanged(CoreWebView2 sender, object args)
    {
        HoveredLinkChanged?.Invoke(ReaderLinkPreview.TryCreate(sender.StatusBarText));
    }

    private static string BuildRemoteImageCss(HashSet<long> allowed)
    {
        var exclusions = string.Concat(allowed.OrderBy(id => id).Select(id => $":not([src^=\"x-remote:{id}/\"])"));
        var blocked = $"body:not(#jolta-a):not(#jolta-b) .jolta-body img[src^=\"x-remote:\"]{exclusions}";
        var sized = $"body:not(#jolta-a):not(#jolta-b) .jolta-body.jolta-wide img[src^=\"x-remote:\"]:is([width], [style*=\"width\"]){exclusions}";
        return $"{blocked} {{ display: none !important; }} {sized} {{ display: block !important; visibility: hidden !important; height: 0 !important; }}";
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

        if (uri.StartsWith("x-reply:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["x-reply:".Length..];
            var parts = rest.Split('/');
            if (parts.Length == 2 && long.TryParse(parts[0], out long msgId))
            {
                ReplyMode? mode = parts[1].ToLowerInvariant() switch
                {
                    "reply" => ReplyMode.Reply,
                    "reply-all" => ReplyMode.ReplyAll,
                    "forward" => ReplyMode.Forward,
                    _ => null,
                };
                if (mode is { } m)
                {
                    ReplyMessageClicked?.Invoke(msgId, m);
                }
            }
            return;
        }

        if (uri.StartsWith("x-join:", StringComparison.OrdinalIgnoreCase))
        {
            JoinMeetingClicked?.Invoke(uri);
            return;
        }

        if (TryParseAllowedExternalLink(uri, out string externalUri))
        {
            ExternalLinkClicked?.Invoke(externalUri);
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
                    ScheduleRefitLayout();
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
                        ScheduleRefitLayout();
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
        _refitDebounceCts?.Cancel();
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
