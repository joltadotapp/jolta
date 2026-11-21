using System.Diagnostics;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace Jolta;

internal sealed class SpikeCoreListener : CoreListener
{
    public void OnEvent(CoreEvent @event)
    {
        // Spike is read-only against synthetic data; events are ignored.
    }
}

public sealed partial class MainWindow : Window
{
    private readonly Core _core;
    private readonly PagedThreadSource _source;
    private readonly ReaderController _reader;
    private GraphiteTheme _theme;
    private int _focusedIndex = -1;
    private bool _reportedLaunch;
    private bool _firstOpenRecorded;
    private long _openSeq;
    private readonly List<string> _timings = new();

    public MainWindow()
    {
        InitializeComponent();

        var opts = LaunchOptions.Current;
        _theme = opts.StartLight ? GraphiteTheme.Light : GraphiteTheme.Dark;

        ConfigureWindowChrome();

        var openCoreSw = Stopwatch.StartNew();
        _core = Core.Open(opts.DataDir, new SpikeCoreListener());
        openCoreSw.Stop();
        RecordTiming($"core_open_ms={openCoreSw.Elapsed.TotalMilliseconds:F2}");

        _reader = new ReaderController(ReaderWebView, _core, _theme);
        _source = new PagedThreadSource(_core, opts.InitialQuery, _theme);
        ThreadListView.ItemsSource = _source;

        LoadSidebarInfo();
        ApplyTheme();

        if (!string.IsNullOrEmpty(opts.InitialQuery))
        {
            SearchBox.Text = opts.InitialQuery;
        }

        if (_source.Count > 0)
        {
            SetFocusRow(0, scrollIntoView: false);
        }

        RootGrid.Loaded += OnRootLoaded;
        Closed += OnWindowClosed;
    }

    private void ConfigureWindowChrome()
    {
        Title = "Jolta";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);

        AppWindow.Resize(new SizeInt32(1280, 820));
    }

    private void LoadSidebarInfo()
    {
        try
        {
            var accounts = _core.Accounts();
            AccountAddress.Text = accounts.Length > 0 ? accounts[0].Address : "(no account)";
            AllMailCount.Text = _core.QueryCount("").ToString("N0");
            InboxCount.Text = _core.QueryCount("in:inbox").ToString("N0");
            UnreadCount.Text = _core.QueryCount("is:unread").ToString("N0");
            StarredCount.Text = _core.QueryCount("is:starred").ToString("N0");
        }
        catch (Exception ex)
        {
            AccountAddress.Text = ex.Message;
        }
        UpdateCountBadge();
    }

    private void UpdateCountBadge()
    {
        CountBadge.Text = $"{_source.Count:N0} threads · {_source.CachedPageCount}p cached";
    }

    private void ApplyTheme()
    {
        RootGrid.RequestedTheme = _theme.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = _theme.BgBrush;
        TitleBarGrid.Background = _theme.SideBrush;
        TitleBarGrid.BorderBrush = _theme.LineBrush;
        WordmarkText.Foreground = _theme.TextBrush;
        SpikeBadge.Foreground = _theme.Text3Brush;
        CountBadge.Foreground = _theme.Text3Brush;

        SearchBox.Background = _theme.RaiseBrush;
        SearchBox.BorderBrush = _theme.LineBrush;
        SearchBox.Foreground = _theme.TextBrush;
        SearchBox.Resources["TextControlBorderBrushFocused"] = _theme.AccentBrush;

        ThemeButton.Content = _theme.IsDark ? "Light" : "Dark";
        ThemeButton.Background = _theme.RaiseBrush;
        ThemeButton.BorderBrush = _theme.LineBrush;
        ThemeButton.Foreground = _theme.Text2Brush;

        SidebarGrid.Background = _theme.SideBrush;
        SidebarSectionMail.Foreground = _theme.Text3Brush;
        AccountLabel.Foreground = _theme.Text3Brush;
        AccountAddress.Foreground = _theme.Text2Brush;

        StyleNavButton(NavAllMail, AllMailCount, _source.Query == "");
        StyleNavButton(NavInbox, InboxCount, _source.Query == "in:inbox");
        StyleNavButton(NavUnread, UnreadCount, _source.Query == "is:unread");
        StyleNavButton(NavStarred, StarredCount, _source.Query == "is:starred");

        Divider1.Background = _theme.LineBrush;
        Divider2.Background = _theme.LineBrush;
        ListPaneGrid.Background = _theme.BgBrush;
        ReaderPaneGrid.Background = _theme.ReaderBrush;
        ReaderHeaderGrid.Background = _theme.ReaderBrush;
        ReaderHeaderGrid.BorderBrush = _theme.Line2Brush;
        ReaderSubjectText.Foreground = _theme.TextBrush;
        ReaderMetaText.Foreground = _theme.Text3Brush;
        ReaderEmptyTitle.Foreground = _theme.Text2Brush;
        ReaderEmptySub.Foreground = _theme.Text3Brush;

        FooterGrid.Background = _theme.SideBrush;
        FooterGrid.BorderBrush = _theme.LineBrush;
        FooterHints.Foreground = _theme.Text3Brush;
        FooterStats.Foreground = _theme.Text3Brush;

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = _theme.Text2;
        titleBar.ButtonHoverForegroundColor = _theme.Text;
        titleBar.ButtonHoverBackgroundColor = _theme.HoverFill;

        _source.SetTheme(_theme);
        _ = _reader.ApplyThemeAsync(_theme);
    }

    private void StyleNavButton(Button button, TextBlock count, bool active)
    {
        button.Background = active ? _theme.FocusFillBrush : new SolidColorBrush(Colors.Transparent);
        button.Foreground = active ? _theme.TextBrush : _theme.Text2Brush;
        count.Foreground = active ? _theme.Text2Brush : _theme.Text3Brush;
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        // Always start keyboard focus on the message list, never the search box.
        ThreadListView.Focus(FocusState.Programmatic);

        if (!_reportedLaunch)
        {
            _reportedLaunch = true;
            // Wait for the first real CompositionTarget.Rendering frame after Loaded.
            EventHandler<object>? onFrame = null;
            onFrame = (_, _) =>
            {
                CompositionTarget.Rendering -= onFrame;
                var managedMs = Program.LaunchClock.Elapsed.TotalMilliseconds;
                var wallMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                RecordTiming($"launch_to_first_rows wall_ms={wallMs:F1} managed_ms={managedMs:F1} threads={_source.Count} pages_fetched={_source.PagesFetched}");
                FooterStats.Text = $"launch {wallMs:F0} ms";
                UpdateCountBadge();
            };
            CompositionTarget.Rendering += onFrame;
        }

        // Pre-warm the single reused WebView2 in the background right after first paint.
        var opts = LaunchOptions.Current;
        if (opts.OpenFirst && _source.Count > 0)
        {
            await OpenFocusedThreadAsync();

            if (opts.LeakCheckDonePath is not null)
            {
                await Task.Delay(2500);
                var status = _reader.LastLoadSucceeded ? "finished" : "failed";
                var summary = $"{status} html_chars={ReaderMetaText.Text} blocked={_reader.BlockedRequestCount} cid_served={_reader.CidServedCount}";
                RecordTiming($"leak_check={summary}");
                FlushTimings();
                await File.WriteAllTextAsync(opts.LeakCheckDonePath, summary + Environment.NewLine);
                Close();
                return;
            }
        }
        else
        {
            _ = _reader.EnsureInitializedAsync();
        }

        if (opts.ScrollTest && _source.Count > 0)
        {
            await Task.Delay(500);
            await RunScrollTestAsync();
            FlushTimings();
            Close();
            return;
        }

        if (opts.AutoExitMs > 0)
        {
            await Task.Delay(opts.AutoExitMs);
            RecordMemorySample("auto_exit");
            FlushTimings();
            Close();
        }
    }

    private void SetFocusRow(int index, bool scrollIntoView = true)
    {
        if (_source.Count == 0) return;
        index = Math.Clamp(index, 0, _source.Count - 1);
        _focusedIndex = index;
        _source.SetFocusedIndex(index);
        if (scrollIntoView && _source.GetItem(index) is { } item)
        {
            ThreadListView.ScrollIntoView(item, ScrollIntoViewAlignment.Default);
        }
        UpdateCountBadge();
    }

    private async Task OpenFocusedThreadAsync()
    {
        if (_focusedIndex < 0 || _focusedIndex >= _source.Count) return;
        var item = _source.GetItem(_focusedIndex);
        if (item is null) return;

        long seq = Interlocked.Increment(ref _openSeq);
        var totalSw = Stopwatch.StartNew();

        var coreSw = Stopwatch.StartNew();
        int utcOffset = (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).TotalSeconds;
        ThreadView view;
        try
        {
            view = await _core.OpenThread(item.ThreadId, GraphiteTheme.ReaderBaseCss, utcOffset);
        }
        catch (Exception ex)
        {
            ReaderSubjectText.Text = $"Error opening thread: {ex.Message}";
            return;
        }
        coreSw.Stop();

        if (seq != _openSeq) return;

        ReaderSubjectText.Text = string.IsNullOrEmpty(view.Subject) ? "(no subject)" : view.Subject;
        ReaderEmptyState.Visibility = Visibility.Collapsed;
        ReaderWebView.Visibility = Visibility.Visible;

        double webMs = await _reader.ShowHtmlAsync(view.Html, _theme);
        if (seq != _openSeq) return;

        totalSw.Stop();
        string kind = _firstOpenRecorded ? "subsequent_open" : "first_open";
        _firstOpenRecorded = true;

        ReaderMetaText.Text = $"{view.MessageCount} msg · {view.Html.Length:N0}B · {totalSw.Elapsed.TotalMilliseconds:F1}ms";
        FooterStats.Text = $"open {totalSw.Elapsed.TotalMilliseconds:F1} ms (core {coreSw.Elapsed.TotalMilliseconds:F1} + web {webMs:F1})";
        RecordTiming($"{kind}_ms={totalSw.Elapsed.TotalMilliseconds:F2} core_ms={coreSw.Elapsed.TotalMilliseconds:F2} dom_ms={_reader.LastDomContentLoadedMs:F2} web_ms={webMs:F2} thread_id={item.ThreadId} html_len={view.Html.Length}");
        RecordMemorySample(kind);
    }

    private async Task RunScrollTestAsync()
    {
        var scrollViewer = FindDescendant<ScrollViewer>(ThreadListView);
        if (scrollViewer is null)
        {
            RecordTiming("scroll_test=error_no_scrollviewer");
            return;
        }

        int totalRows = _source.Count;
        // Sample 200 screen-sized jumps evenly across the entire 65k-thread list (row 0 -> end).
        const int steps = 200;
        int stride = Math.Max(1, totalRows / steps);
        var times = new List<double>(steps);
        var sw = new Stopwatch();

        for (int s = 0; s < steps; s++)
        {
            int targetRow = Math.Min(totalRows - 1, s * stride);
            sw.Restart();
            scrollViewer.ChangeView(null, targetRow * 40.0, null, disableAnimation: true);
            ThreadListView.UpdateLayout();
            var frameTcs = new TaskCompletionSource<bool>();
            EventHandler<object>? onFrame = null;
            onFrame = (_, _) =>
            {
                CompositionTarget.Rendering -= onFrame;
                frameTcs.TrySetResult(true);
            };
            CompositionTarget.Rendering += onFrame;
            await frameTcs.Task;
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        double Pct(double q) => times[Math.Min(times.Count - 1, (int)Math.Round((times.Count - 1) * q))];
        RecordTiming($"scroll_test rows={totalRows} steps={times.Count} p50_ms={Pct(0.50):F2} p95_ms={Pct(0.95):F2} p99_ms={Pct(0.99):F2} max_ms={times[^1]:F2} pages_fetched={_source.PagesFetched} cached_pages={_source.CachedPageCount}");
        RecordMemorySample("after_scroll_test");
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // While typing in search, only Escape leaves the search box.
        if (SearchBox.FocusState != FocusState.Unfocused)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                ThreadListView.Focus(FocusState.Programmatic);
            }
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J:
            case VirtualKey.Down:
                e.Handled = true;
                SetFocusRow(_focusedIndex + 1);
                break;
            case VirtualKey.K:
            case VirtualKey.Up:
                e.Handled = true;
                SetFocusRow(_focusedIndex - 1);
                break;
            case VirtualKey.Enter:
                e.Handled = true;
                _ = OpenFocusedThreadAsync();
                break;
            case (VirtualKey)191: // '/'
                e.Handled = true;
                SearchBox.Focus(FocusState.Keyboard);
                SearchBox.SelectAll();
                break;
            case VirtualKey.T:
                e.Handled = true;
                ToggleTheme();
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                ThreadListView.Focus(FocusState.Programmatic);
                break;
        }
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ApplyQuery(SearchBox.Text.Trim());
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string q })
        {
            SearchBox.Text = q;
            ApplyQuery(q);
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private void ApplyQuery(string query)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            _source.Reload(query);
            sw.Stop();
            if (_source.Count > 0) SetFocusRow(0);
            ApplyTheme();
            UpdateCountBadge();
            FooterStats.Text = $"query {sw.Elapsed.TotalMilliseconds:F1} ms · {_source.Count:N0} threads";
        }
        catch (Exception ex)
        {
            FooterStats.Text = ex.Message;
        }
    }

    private void OnThreadItemClick(object sender, ItemClickEventArgs e)
    {
        int idx = _source.IndexOf(e.ClickedItem);
        if (idx >= 0)
        {
            SetFocusRow(idx, scrollIntoView: false);
            _ = OpenFocusedThreadAsync();
        }
    }

    private void OnToggleThemeClick(object sender, RoutedEventArgs e) => ToggleTheme();

    private void ToggleTheme()
    {
        _theme = _theme.IsDark ? GraphiteTheme.Light : GraphiteTheme.Dark;
        ApplyTheme();
    }

    private void RecordMemorySample(string label)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.Refresh();
            double appWs = self.WorkingSet64 / (1024.0 * 1024.0);
            double appPriv = self.PrivateMemorySize64 / (1024.0 * 1024.0);
            RecordTiming($"mem_{label} app_ws_mb={appWs:F1} app_private_mb={appPriv:F1} pid={self.Id}");
        }
        catch { }
    }

    private void RecordTiming(string line)
    {
        _timings.Add(line);
        FlushTimings();
    }

    private void FlushTimings()
    {
        var path = LaunchOptions.Current.TimingLogPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            File.WriteAllLines(path, _timings);
        }
        catch { }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        RecordMemorySample("close");
        FlushTimings();
        _core.Dispose();
        _reader.CleanupUserData();
    }
}
