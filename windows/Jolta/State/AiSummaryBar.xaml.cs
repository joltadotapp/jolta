using JoltaFFI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Jolta.State;

/// <summary>
/// Compact Graphite collapsible summary card sitting at the top of the reader,
/// mirroring <c>apple/Jolta/AI.swift</c>. All AI summarization and natural-language
/// search translation stay in Rust (<see cref="Core"/>).
/// </summary>
public sealed partial class AiSummaryBar : UserControl
{
    private const int AutoSummaryDelayMs = 400;
    private const int SkeletonRowCount = 4;
    private static readonly double[] SkeletonRowWidths = [0.88, 0.96, 0.74, 0.62];

    private enum SummaryState
    {
        Hidden,
        Working,
        Done,
        NotSetUp,
        Failed,
    }

    private AppModel? _model;
    private ThemeStore? _themeStore;
    private ThreadView? _currentThread;
    private AiTask? _activeTask;
    private CancellationTokenSource? _autoDelayCts;

    private long _runId;
    private SummaryState _state = SummaryState.Hidden;
    private AiPhase _phase = AiPhase.Starting;
    private string _text = "";
    private string _replacedText = "";
    private string _modelLabel = "";
    private string _activeLabel = "";
    private string _errorMessage = "";
    private bool _outdated;
    private bool _collapsed;
    private bool _unloaded;

    public AiSummaryBar()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore)
    {
        DetachHandlers();

        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _unloaded = false;

        _themeStore.Changed += ApplyTheme;
        _model.CoreEventReceived += OnCoreEventReceived;

        ApplyTheme();
    }

    /// <summary>
    /// Resets summary state for the newly opened thread. Shows a cached summary immediately,
    /// and when AI + AutoSummary are enabled on a long thread, schedules automatic summarization.
    /// </summary>
    public void OnThreadOpened(ThreadView? thread)
    {
        CancelRunningWork();
        _currentThread = thread;
        _text = "";
        _replacedText = "";
        _modelLabel = "";
        _activeLabel = "";
        _errorMessage = "";
        _outdated = false;
        _state = SummaryState.Hidden;

        if (_model is null || thread is null)
        {
            RenderState();
            return;
        }

        SummaryInfo? cached = TryGetCachedSummary(thread.ThreadId);
        if (cached is not null && !string.IsNullOrWhiteSpace(cached.Text))
        {
            _text = cached.Text;
            _modelLabel = cached.Model;
            _outdated = !cached.Current;
            _state = SummaryState.Done;
        }

        RenderState();

        AiSettingsInfo? settings = TryGetAiSettings();
        if (settings?.Provider is null || !settings.AutoSummary)
        {
            return;
        }

        long threadId = thread.ThreadId;
        string label = settings.Label;
        var cts = new CancellationTokenSource();
        _autoDelayCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                bool due = cached is not null ? !cached.Current : await _model.Core.SummaryDue(threadId);
                if (!due || token.IsCancellationRequested) return;

                // Reserve the summary card's place immediately with skeleton lines so the
                // conversation below doesn't jump while the model starts and streams.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_unloaded || token.IsCancellationRequested || _currentThread?.ThreadId != threadId) return;
                    if (_state == SummaryState.Hidden)
                    {
                        _activeLabel = string.IsNullOrWhiteSpace(label) ? "AI" : label;
                        _state = SummaryState.Working;
                        _phase = AiPhase.Starting;
                        RenderState();
                    }
                });

                await Task.Delay(AutoSummaryDelayMs, token);
                if (token.IsCancellationRequested) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_unloaded || token.IsCancellationRequested || _currentThread?.ThreadId != threadId)
                    {
                        return;
                    }
                    StartSummarize(threadId, automatic: true, fresh: false, label: label);
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    /// <summary>
    /// Manually summarizes the currently open thread (e.g. via <c>Ctrl+J</c>).
    /// Shows an inline setup prompt if AI is disabled.
    /// </summary>
    public void SummarizeNow()
    {
        if (_model is null) return;

        var thread = _currentThread ?? _model.OpenThread;
        if (thread is null) return;

        if (_currentThread?.ThreadId != thread.ThreadId)
        {
            OnThreadOpened(thread);
        }

        _collapsed = false;

        AiSettingsInfo? settings = TryGetAiSettings();
        if (settings?.Provider is null)
        {
            CancelRunningWork();
            _state = SummaryState.NotSetUp;
            _errorMessage = "";
            RenderState();
            return;
        }

        bool fresh = _state == SummaryState.Done && !_outdated;
        StartSummarize(thread.ThreadId, automatic: false, fresh: fresh, label: settings.Label);
    }

    /// <summary>
    /// Converts a plain-language search request into a parsed Jolta search query via Rust AI.
    /// Returns <see langword="null"/> when AI is off, empty, or an error occurs.
    /// </summary>
    public static async Task<string?> SearchWithAiAsync(AppModel model, string naturalQuery)
    {
        if (model is null || string.IsNullOrWhiteSpace(naturalQuery))
        {
            return null;
        }

        string request = naturalQuery.Trim();
        try
        {
            var settings = model.Core.AiSettings();
            if (settings.Provider is null)
            {
                model.ShowToast("Searching with AI needs a model. Choose one in Settings › AI.");
                model.RequestSettings("ai");
                return null;
            }
        }
        catch (Exception ex)
        {
            model.ShowToast($"Couldn't read AI settings: {ex.Message}");
            return null;
        }

        try
        {
            string? query = await model.Core.AiSearchQuery(request, model.UtcOffsetSeconds);
            return string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        }
        catch (Exception ex)
        {
            model.ShowToast($"AI search failed: {ex.Message}");
            return null;
        }
    }

    public void ApplyTheme()
    {
        if (_themeStore is null) return;
        var t = _themeStore.Active;

        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        CardBorder.Background = t.RaiseBrush;
        CardBorder.BorderBrush = t.LineBrush;

        SparkleGlyph.Foreground = t.Text2Brush;
        TitleText.Foreground = t.Text2Brush;
        ModelLabelText.Foreground = t.Text3Brush;
        WorkingRing.Foreground = t.Text2Brush;
        WorkingStatusText.Foreground = t.Text3Brush;

        foreach (var btn in new[] { RefreshButton, ToggleCollapseButton, CloseButton })
        {
            btn.Background = t.TransparentBrush;
            btn.Foreground = t.Text3Brush;
        }

        NotSetUpText.Foreground = t.Text2Brush;
        EnableAiButton.Background = t.BgBrush;
        EnableAiButton.BorderBrush = t.LineBrush;
        EnableAiButton.Foreground = t.TextBrush;

        ErrorText.Foreground = t.Text2Brush;
        RetryButton.Background = t.BgBrush;
        RetryButton.BorderBrush = t.LineBrush;
        RetryButton.Foreground = t.TextBrush;
        ErrorSettingsButton.Background = t.BgBrush;
        ErrorSettingsButton.BorderBrush = t.LineBrush;
        ErrorSettingsButton.Foreground = t.Text2Brush;

        RenderBullets();
    }

    private void StartSummarize(long threadId, bool automatic, bool fresh, string label)
    {
        if (_model is null) return;

        CancelRunningWork();
        if (automatic && _state == SummaryState.Done && !_outdated)
        {
            return;
        }

        long runId = ++_runId;
        if (_state != SummaryState.Working)
        {
            _replacedText = _text;
        }
        if (fresh)
        {
            _text = "";
        }
        _activeLabel = string.IsNullOrWhiteSpace(label) ? "AI" : label;
        _errorMessage = "";

        if (!automatic || !string.IsNullOrEmpty(_text) || _state == SummaryState.Working)
        {
            _state = SummaryState.Working;
            _phase = AiPhase.Starting;
            RenderState();
        }

        var listener = new SummaryAiListener(
            DispatcherQueue,
            onPhase: phase =>
            {
                if (_unloaded || runId != _runId || _activeTask is null) return;
                _state = SummaryState.Working;
                _phase = phase;
                RenderState();
            },
            onText: text =>
            {
                if (_unloaded || runId != _runId || _activeTask is null) return;
                _state = SummaryState.Working;
                _phase = AiPhase.Writing;
                _text = text;
                _modelLabel = _activeLabel;
                _outdated = false;
                RenderState();
            },
            onFinish: outcome =>
            {
                if (_unloaded || runId != _runId) return;
                FinishSummarize(outcome, automatic);
            });

        try
        {
            _activeTask = _model.Core.Summarize(threadId, automatic, fresh, listener);
        }
        catch (Exception ex)
        {
            _activeTask = null;
            _state = automatic && !string.IsNullOrEmpty(_text) ? SummaryState.Done : SummaryState.Failed;
            _errorMessage = ex.Message;
            RenderState();
        }
    }

    private void FinishSummarize(AiOutcome outcome, bool automatic)
    {
        DisposeActiveTask(cancel: false);

        switch (outcome)
        {
            case AiOutcome.Done done:
                _text = done.Text;
                _modelLabel = done.Model;
                _outdated = false;
                _errorMessage = "";
                _state = SummaryState.Done;
                break;

            case AiOutcome.NotNeeded:
                if (string.IsNullOrEmpty(_text))
                {
                    _state = SummaryState.Hidden;
                }
                else
                {
                    _state = SummaryState.Done;
                }
                break;

            case AiOutcome.NotSetUp:
                _state = automatic ? SummaryState.Hidden : SummaryState.NotSetUp;
                break;

            case AiOutcome.Cancelled:
                _state = string.IsNullOrEmpty(_text) ? SummaryState.Hidden : SummaryState.Done;
                break;

            case AiOutcome.Failed failed:
                if (automatic && !string.IsNullOrEmpty(_text))
                {
                    _state = SummaryState.Done;
                }
                else
                {
                    _errorMessage = failed.Message;
                    _state = SummaryState.Failed;
                }
                break;
        }

        RenderState();
    }

    private void RenderState()
    {
        if (_state == SummaryState.Hidden)
        {
            WorkingRing.IsActive = false;
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;

        bool showModelLabel = _state == SummaryState.Done && !string.IsNullOrWhiteSpace(_modelLabel);
        ModelLabelText.Visibility = showModelLabel ? Visibility.Visible : Visibility.Collapsed;
        if (showModelLabel)
        {
            ModelLabelText.Text = _outdated
                ? $"{_modelLabel} · new messages since"
                : _modelLabel;
        }

        bool isWorking = _state == SummaryState.Working;
        bool showSpinner = isWorking && !(_phase == AiPhase.Writing && !string.IsNullOrEmpty(_text));
        WorkingPanel.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;
        WorkingRing.IsActive = showSpinner;
        if (showSpinner)
        {
            WorkingStatusText.Text = FormatPhase(_phase, _activeLabel);
        }

        RefreshButton.Visibility = _state == SummaryState.Done ? Visibility.Visible : Visibility.Collapsed;

        CollapseGlyph.Text = _collapsed ? "\uE70D" : "\uE70E";
        ToolTipService.SetToolTip(ToggleCollapseButton, _collapsed ? "Show summary" : "Hide summary");

        BodyHost.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (_collapsed)
        {
            return;
        }

        NotSetUpPanel.Visibility = _state == SummaryState.NotSetUp ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = _state == SummaryState.Failed ? Visibility.Visible : Visibility.Collapsed;

        if (_state == SummaryState.Failed)
        {
            ErrorText.Text = string.IsNullOrWhiteSpace(_errorMessage)
                ? "Couldn't summarize this conversation."
                : _errorMessage;
            bool mentionsSettings = _errorMessage.Contains("Settings", StringComparison.OrdinalIgnoreCase)
                || _errorMessage.Contains("key", StringComparison.OrdinalIgnoreCase)
                || _errorMessage.Contains("model", StringComparison.OrdinalIgnoreCase);
            ErrorSettingsButton.Visibility = mentionsSettings ? Visibility.Visible : Visibility.Collapsed;
        }

        bool showBullets = _state is SummaryState.Done or SummaryState.Working &&
            (_state == SummaryState.Working || !string.IsNullOrWhiteSpace(_text));
        BulletsPanel.Visibility = showBullets ? Visibility.Visible : Visibility.Collapsed;
        if (showBullets)
        {
            RenderBullets();
        }
    }

    private void RenderBullets()
    {
        BulletsPanel.Children.Clear();
        if (_themeStore is null) return;

        var t = _themeStore.Active;
        var textBrush = _outdated ? t.Text2Brush : t.TextBrush;
        var lines = string.IsNullOrWhiteSpace(_text) ? new List<string>() : ParseBulletLines(_text);

        foreach (string line in lines)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bullet = new TextBlock
            {
                Text = "•",
                FontSize = 13,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(bullet, 0);
            row.Children.Add(bullet);

            var content = new TextBlock
            {
                FontSize = 13,
                LineHeight = 19,
                Foreground = textBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
                IsTextSelectionEnabled = true,
            };
            AppendFormattedInlineText(content.Inlines, line);
            Grid.SetColumn(content, 1);
            row.Children.Add(content);

            BulletsPanel.Children.Add(row);
        }

        // While streaming or waiting for the model, pad with skeleton rows up to at least
        // 4 lines (or the previous summary's line count on refresh) so the email below
        // shifts at most once when the summary completes.
        if (_state == SummaryState.Working)
        {
            int targetRows = SkeletonRowCount;
            if (!string.IsNullOrWhiteSpace(_replacedText))
            {
                targetRows = Math.Max(targetRows, ParseBulletLines(_replacedText).Count);
            }

            for (int i = lines.Count; i < targetRows; i++)
            {
                var skelRow = new Grid { ColumnSpacing = 8, Height = 19 };
                skelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                skelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new TextBlock
                {
                    Text = "•",
                    FontSize = 13,
                    Foreground = t.LineBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(dot, 0);
                skelRow.Children.Add(dot);

                double frac = SkeletonRowWidths[i % SkeletonRowWidths.Length];
                var bar = new Border
                {
                    Height = 10,
                    Width = Math.Round(420 * frac),
                    MaxWidth = 520,
                    CornerRadius = new CornerRadius(5),
                    Background = t.Line2Brush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.7,
                };
                Grid.SetColumn(bar, 1);
                skelRow.Children.Add(bar);

                BulletsPanel.Children.Add(skelRow);
            }
        }
    }

    /// <summary>
    /// Strips leading markdown bullet prefixes and keeps plain inline formatting
    /// (<c>**bold**</c>) without rendering untrusted links.
    /// </summary>
    private static List<string> ParseBulletLines(string raw)
    {
        var result = new List<string>();
        foreach (string part in raw.Split('\n'))
        {
            string line = part.Trim();
            if (line.StartsWith("- ", StringComparison.Ordinal)
                || line.StartsWith("* ", StringComparison.Ordinal)
                || line.StartsWith("• ", StringComparison.Ordinal))
            {
                line = line[2..].TrimStart();
            }

            if (!string.IsNullOrEmpty(line))
            {
                result.Add(line);
            }
        }
        return result;
    }

    private static void AppendFormattedInlineText(InlineCollection inlines, string text)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            int open = text.IndexOf("**", pos, StringComparison.Ordinal);
            if (open < 0)
            {
                inlines.Add(new Run { Text = text[pos..] });
                break;
            }

            int close = text.IndexOf("**", open + 2, StringComparison.Ordinal);
            if (close < 0)
            {
                inlines.Add(new Run { Text = text[pos..] });
                break;
            }

            if (open > pos)
            {
                inlines.Add(new Run { Text = text[pos..open] });
            }

            string boldSegment = text[(open + 2)..close];
            if (!string.IsNullOrEmpty(boldSegment))
            {
                inlines.Add(new Run { Text = boldSegment, FontWeight = FontWeights.SemiBold });
            }

            pos = close + 2;
        }
    }

    private static string FormatPhase(AiPhase phase, string label) => phase switch
    {
        AiPhase.Starting => $"Starting {label}…",
        AiPhase.Reading => "Reading the conversation…",
        AiPhase.Writing => "Writing…",
        _ => "Working…",
    };

    private SummaryInfo? TryGetCachedSummary(long threadId)
    {
        if (_model is null) return null;
        try { return _model.Core.CachedSummary(threadId); }
        catch { return null; }
    }

    private AiSettingsInfo? TryGetAiSettings()
    {
        if (_model is null) return null;
        try { return _model.Core.AiSettings(); }
        catch { return null; }
    }

    private void OnCoreEventReceived(CoreEvent ev)
    {
        if (_unloaded || ev is not CoreEvent.ListsChanged) return;
        if (_state != SummaryState.Done || _currentThread is null) return;

        var saved = TryGetCachedSummary(_currentThread.ThreadId);
        if (saved is null || saved.Current) return;

        _outdated = true;
        RenderState();

        var settings = TryGetAiSettings();
        if (settings?.Provider is not null && settings.AutoSummary)
        {
            StartSummarize(_currentThread.ThreadId, automatic: true, fresh: false, label: settings.Label);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_currentThread is null) return;
        var settings = TryGetAiSettings();
        if (settings?.Provider is null)
        {
            _state = SummaryState.NotSetUp;
            RenderState();
            return;
        }
        _collapsed = false;
        StartSummarize(_currentThread.ThreadId, automatic: false, fresh: true, label: settings.Label);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        OnRefreshClick(sender, e);
    }

    private void OnToggleCollapseClick(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        RenderState();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        CancelRunningWork();
        _state = SummaryState.Hidden;
        RenderState();
    }

    private void OnOpenAiSettingsClick(object sender, RoutedEventArgs e)
    {
        _model?.RequestSettings("ai");
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _unloaded = true;
        CancelRunningWork();
        DetachHandlers();
    }

    private void CancelRunningWork()
    {
        _runId++;
        if (_autoDelayCts is not null)
        {
            try { _autoDelayCts.Cancel(); } catch { }
            _autoDelayCts.Dispose();
            _autoDelayCts = null;
        }
        DisposeActiveTask(cancel: true);
    }

    private void DisposeActiveTask(bool cancel)
    {
        var task = _activeTask;
        _activeTask = null;
        if (task is null) return;

        if (cancel)
        {
            try { task.Cancel(); } catch { }
        }
        try { task.Dispose(); } catch { }
    }

    private void DetachHandlers()
    {
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
        if (_model is not null)
        {
            _model.CoreEventReceived -= OnCoreEventReceived;
        }
    }

    private sealed class SummaryAiListener : AiListener
    {
        private readonly DispatcherQueue _dispatcher;
        private readonly Action<AiPhase> _onPhase;
        private readonly Action<string> _onText;
        private readonly Action<AiOutcome> _onFinish;

        public SummaryAiListener(
            DispatcherQueue dispatcher,
            Action<AiPhase> onPhase,
            Action<string> onText,
            Action<AiOutcome> onFinish)
        {
            _dispatcher = dispatcher;
            _onPhase = onPhase;
            _onText = onText;
            _onFinish = onFinish;
        }

        public void OnPhase(AiPhase phase) => _dispatcher.TryEnqueue(() => _onPhase(phase));
        public void OnText(string text) => _dispatcher.TryEnqueue(() => _onText(text));
        public void OnFinish(AiOutcome outcome) => _dispatcher.TryEnqueue(() => _onFinish(outcome));
    }
}
