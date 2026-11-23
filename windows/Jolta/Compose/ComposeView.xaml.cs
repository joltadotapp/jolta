using JoltaFFI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Jolta.Compose;

/// <summary>
/// Full Graphite-styled mail compose surface hosted inside the reader pane.
/// Handles new messages, replies, reply-all, forwards, drafts, attachments,
/// snippet expansion, recipient autocomplete, undo send, scheduled send,
/// and follow-up reminders — delegating all mail logic to JoltaFFI.Core.
/// </summary>
public sealed partial class ComposeView : UserControl
{
    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Func<IntPtr>? _getWindowHandle;
    private Action? _onClosed;

    private ComposeData? _draft;
    private MailSender[] _senders = [];
    private bool _suppressSync;
    private bool _showCcBcc;
    private int _openFlyoutCount;

    // Schedule & follow-up reminder state
    private long? _scheduledAt;
    private string? _scheduledLabel;
    private long? _remindAt;
    private string? _remindLabel;

    // Debounced autosave (2 seconds after last edit)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autosaveTimer;

    // Attachment size cache (loaded off UI thread)
    private readonly Dictionary<string, string> _attachmentSizes = new(StringComparer.OrdinalIgnoreCase);
    private int _sizeLookupSeq;

    // Recipient autocomplete state
    private TextBox? _activeRecipientBox;
    private PersonInfo[] _suggestions = [];
    private int _selectedSuggestionIndex;
    private bool _suggestionsDismissed;

    public bool IsOpen => _draft is not null && Visibility == Visibility.Visible;

    public ComposeView()
    {
        InitializeComponent();
        _autosaveTimer = DispatcherQueue.CreateTimer();
        _autosaveTimer.Interval = TimeSpan.FromSeconds(2);
        _autosaveTimer.IsRepeating = false;
        _autosaveTimer.Tick += (_, _) => SaveDraftNow(showStatus: true);
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Func<IntPtr> getWindowHandle, Action onClosed)
    {
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }

        _model = model;
        _themeStore = themeStore;
        _getWindowHandle = getWindowHandle;
        _onClosed = onClosed;

        _themeStore.Changed += ApplyTheme;
        ApplyTheme();
    }

    public void Open(ComposeData data)
    {
        if (_model is null) return;

        // Preserve any unsaved work if another compose session was active.
        if (_draft is not null && !ComposeHelpers.IsEmpty(_draft) && _draft.DraftId != data.DraftId)
        {
            SyncFieldsToDraft();
            SaveDraftNow(showStatus: false);
        }

        _autosaveTimer?.Stop();
        HideSuggestions();

        _draft = data with { Body = ComposeHelpers.NormalizeLineEndings(data.Body) };
        _scheduledAt = null;
        _scheduledLabel = null;
        _remindAt = null;
        _remindLabel = null;

        _suppressSync = true;
        try
        {
            PopulateSenders(_draft);

            ToBox.Text = _draft.To;
            CcBox.Text = _draft.Cc;
            BccBox.Text = _draft.Bcc;
            SubjectBox.Text = _draft.Subject;
            BodyTextBox.Text = _draft.Body;

            _showCcBcc = !string.IsNullOrWhiteSpace(_draft.Cc) || !string.IsNullOrWhiteSpace(_draft.Bcc);
            UpdateCcBccVisibility();
            UpdateHeaderTitle();
            UpdateScheduleAndReminderUi();
            HideError();
            DraftStatusText.Visibility = Visibility.Collapsed;
            RefreshAttachmentStrip();
        }
        finally
        {
            _suppressSync = false;
        }

        Visibility = Visibility.Visible;
        ApplyTheme();

        // Warm recipient index in the background so the first keystroke is instant.
        var core = _model.Core;
        _ = Task.Run(() =>
        {
            try { _ = core.SuggestAddresses("", null, ""); } catch { }
        });

        // Put focus where the user types next: To if empty, else after what was written above signature/quote.
        var initialDraft = _draft;
        DispatcherQueue.TryEnqueue(() => FocusInitialField(initialDraft));
    }

    public void StartNew()
    {
        if (_model is null) return;
        long? mailboxId = _model.Source is ListSource.Mailbox m ? m.Id : null;
        ComposeData data;
        try
        {
            data = _model.Core.NewCompose(mailboxId);
        }
        catch
        {
            data = ComposeHelpers.Blank;
        }
        Open(data);
    }

    public async Task StartReplyAsync(ReplyMode mode, long threadId)
    {
        if (_model is null) return;
        try
        {
            var data = await _model.Core.ReplyCompose(threadId, mode, _model.UtcOffsetSeconds);
            Open(data);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    public async Task OpenDraftForThreadAsync(long threadId)
    {
        if (_model is null) return;
        try
        {
            var draft = await _model.Core.OpenDraft(threadId);
            if (draft is null)
            {
                await _model.OpenThreadAsync(threadId);
                return;
            }
            if (IsOpen && _draft?.DraftId is { } curId && curId == draft.DraftId) return;
            Open(draft);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    /// <summary>
    /// Opens a draft by its local draft id (for example from an agent draft notification).
    /// </summary>
    public void OpenDraftById(long draftId)
    {
        if (_model is null) return;
        try
        {
            var draft = _model.Core.Draft(draftId);
            if (draft is not null)
            {
                Open(draft);
            }
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    /// <summary>
    /// Cancels a scheduled outbox entry and opens it for editing while preserving its schedule.
    /// </summary>
    public void OpenScheduled(ScheduledInfo scheduled)
    {
        if (_model is null) return;
        if (IsOpen) CloseAndSave();

        ComposeData? back;
        try
        {
            back = _model.Core.CancelSend(scheduled.Token);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
            return;
        }

        if (back is null)
        {
            _model.ShowToast("Already sent");
            return;
        }

        Open(back);
        _scheduledAt = scheduled.SendAt;
        _scheduledLabel = ComposeHelpers.FormatWhen(scheduled.SendAt);
        UpdateScheduleAndReminderUi();
        _model.ReloadAccountsAsync();
    }

    /// <summary>
    /// Saves the active draft (or re-schedules an edited scheduled message) and closes compose.
    /// </summary>
    public void CloseAndSave()
    {
        if (_model is null || _draft is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        _autosaveTimer?.Stop();
        SyncFieldsToDraft();

        // If editing a previously scheduled message, Esc puts it back on schedule.
        if (_scheduledAt is { } schedAt && !ComposeHelpers.IsEmpty(_draft))
        {
            bool dueNow = schedAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 10;
            if (dueNow)
                SendMessage(sendAt: null, scheduleLabel: null);
            else
                SendMessage(sendAt: schedAt, scheduleLabel: _scheduledLabel ?? ComposeHelpers.FormatWhen(schedAt));
            return;
        }

        bool hasContent = !ComposeHelpers.IsEmpty(_draft);
        if (hasContent)
        {
            SaveDraftNow(showStatus: false);
        }

        CloseInternal();

        if (hasContent)
        {
            _model.ShowToast("Saved to Drafts");
        }
    }

    /// <summary>
    /// Intercepts keyboard shortcuts while compose is open.
    /// Returns true to prevent KeyRouter from running background triage commands.
    /// </summary>
    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!IsOpen) return false;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);

        // Recipient suggestion navigation takes priority while dropdown is visible.
        if (SuggestionsOverlay.Visibility == Visibility.Visible && _suggestions.Length > 0 && !ctrl && !alt)
        {
            int visibleCount = Math.Min(_suggestions.Length, 8);
            switch (e.Key)
            {
                case VirtualKey.Down:
                    _selectedSuggestionIndex = (_selectedSuggestionIndex + 1) % visibleCount;
                    RenderSuggestions();
                    e.Handled = true;
                    return true;
                case VirtualKey.Up:
                    _selectedSuggestionIndex = (_selectedSuggestionIndex - 1 + visibleCount) % visibleCount;
                    RenderSuggestions();
                    e.Handled = true;
                    return true;
                case VirtualKey.Enter:
                case VirtualKey.Tab:
                    AcceptSuggestion(_suggestions[Math.Clamp(_selectedSuggestionIndex, 0, visibleCount - 1)]);
                    e.Handled = true;
                    return true;
                case VirtualKey.Escape:
                    _suggestionsDismissed = true;
                    HideSuggestions();
                    e.Handled = true;
                    return true;
            }
        }

        if (ctrl && !alt)
        {
            switch (e.Key)
            {
                case VirtualKey.Enter:
                    e.Handled = true;
                    SendMessage(sendAt: null, scheduleLabel: null);
                    return true;

                case VirtualKey.S when !shift:
                    e.Handled = true;
                    SyncFieldsToDraft();
                    SaveDraftNow(showStatus: true);
                    return true;

                case VirtualKey.A when shift:
                    e.Handled = true;
                    _ = AttachFilesAsync();
                    return true;

                case VirtualKey.B when !shift && BodyTextBox.FocusState != FocusState.Unfocused:
                    e.Handled = true;
                    ApplyInlineFormat("**");
                    return true;

                case VirtualKey.I when !shift && BodyTextBox.FocusState != FocusState.Unfocused:
                    e.Handled = true;
                    ApplyInlineFormat("*");
                    return true;

                case VirtualKey.Number8 when shift && BodyTextBox.FocusState != FocusState.Unfocused:
                    e.Handled = true;
                    ApplyLineFormat("- ", ["- ", "* ", "• "]);
                    return true;

                // Allow global app shortcuts through to KeyRouter.
                case VirtualKey.K when !shift:
                case VirtualKey.S when shift:
                case VirtualKey.T when shift:
                    return false;
            }

            // Let standard editing Ctrl chords (C, V, X, Z, Y, A, arrows, Backspace) reach controls untouched,
            // while blocking mail-list Ctrl shortcuts (Ctrl+U unsubscribe, Ctrl+F find, Ctrl+J summarize).
            return true;
        }

        if (e.Key == VirtualKey.Escape && !ctrl && !alt)
        {
            if (_openFlyoutCount > 0)
            {
                // Let the open MenuFlyout close first.
                return true;
            }
            e.Handled = true;
            CloseAndSave();
            return true;
        }

        // Keep all other keys inside compose so single-key triage commands (E, #, J, K, etc.)
        // never fire against the thread list while composing — even if focus is on a button or ComboBox.
        return true;
    }

    public void ApplyTheme()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        ComposeRootGrid.Background = t.ReaderBrush;

        HeaderBar.Background = t.ReaderBrush;
        HeaderBar.BorderBrush = t.Line2Brush;
        HeaderTitleText.Foreground = t.TextBrush;
        DraftStatusText.Foreground = t.Text3Brush;

        FromRow.BorderBrush = t.Line2Brush;
        FromLabel.Foreground = t.Text3Brush;
        FromComboBox.Background = t.RaiseBrush;
        FromComboBox.BorderBrush = t.LineBrush;
        FromComboBox.Foreground = t.TextBrush;

        ToRow.BorderBrush = ToBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.Line2Brush;
        CcRow.BorderBrush = CcBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.Line2Brush;
        BccRow.BorderBrush = BccBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.Line2Brush;
        SubjectRow.BorderBrush = SubjectBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.Line2Brush;

        ToLabel.Foreground = t.Text3Brush;
        CcLabel.Foreground = t.Text3Brush;
        BccLabel.Foreground = t.Text3Brush;
        SubjectLabel.Foreground = t.Text3Brush;

        StyleBorderlessTextBox(ToBox, t);
        StyleBorderlessTextBox(CcBox, t);
        StyleBorderlessTextBox(BccBox, t);
        StyleBorderlessTextBox(SubjectBox, t);
        StyleBorderlessTextBox(BodyTextBox, t);

        CcBccToggleButton.Background = t.TransparentBrush;
        CcBccToggleButton.Foreground = t.Text3Brush;

        ScheduleBanner.BorderBrush = t.Line2Brush;
        ScheduleBannerIcon.Foreground = t.Text3Brush;
        ScheduleBannerText.Foreground = t.Text2Brush;
        ClearScheduleButton.Background = t.TransparentBrush;
        ClearScheduleButton.Foreground = t.Text3Brush;

        ReminderBanner.BorderBrush = t.Line2Brush;
        ReminderBannerIcon.Foreground = t.AccentTextBrush;
        ReminderBannerText.Foreground = t.Text2Brush;
        ClearReminderButton.Background = t.TransparentBrush;
        ClearReminderButton.Foreground = t.Text3Brush;

        FormatToolbar.Background = t.ReaderBrush;
        FormatToolbar.BorderBrush = t.Line2Brush;
        ToolbarDivider1.Background = t.LineBrush;
        foreach (var btn in new[] { BoldButton, ItalicButton, QuoteButton, BulletButton, SnippetButton, AttachButton })
        {
            btn.Background = t.TransparentBrush;
            btn.Foreground = t.Text2Brush;
        }

        ErrorBanner.Background = t.RaiseBrush;
        ErrorBanner.BorderBrush = t.DangerBrush;
        ErrorBannerText.Foreground = t.DangerTextBrush;
        DismissErrorButton.Background = t.TransparentBrush;
        DismissErrorButton.Foreground = t.DangerTextBrush;

        ActionBar.Background = t.BgBrush;
        ActionBar.BorderBrush = t.LineBrush;

        SendButton.Background = t.AccentBrush;
        SendButton.Foreground = t.OnAccentBrush;
        SendButton.Resources["ButtonBackground"] = t.AccentBrush;
        SendButton.Resources["ButtonBackgroundPointerOver"] = t.AccentBrush;
        SendButton.Resources["ButtonBackgroundPressed"] = t.AccentBrush;
        SendButton.Resources["ButtonForeground"] = t.OnAccentBrush;
        SendButton.Resources["ButtonForegroundPointerOver"] = t.OnAccentBrush;
        SendButton.Resources["ButtonForegroundPressed"] = t.OnAccentBrush;
        SendButtonLabel.Foreground = t.OnAccentBrush;
        SendButtonShortcut.Foreground = t.OnAccentBrush;

        StyleSecondaryButton(SendLaterButton, t);
        StyleSecondaryButton(SaveCloseButton, t);
        StyleSecondaryButton(DiscardButton, t);
        ApplyRemindButtonTheme(t);

        SuggestionsOverlay.Background = t.RaiseBrush;
        SuggestionsOverlay.BorderBrush = t.LineBrush;

        if (_draft is not null)
        {
            RefreshAttachmentStrip();
        }
        if (SuggestionsOverlay.Visibility == Visibility.Visible)
        {
            RenderSuggestions();
        }
    }

    private static void StyleBorderlessTextBox(TextBox box, GraphiteTheme t)
    {
        box.Background = t.TransparentBrush;
        box.Foreground = t.TextBrush;
        box.PlaceholderForeground = t.Text3Brush;
        box.Resources["TextControlBackground"] = t.TransparentBrush;
        box.Resources["TextControlBackgroundPointerOver"] = t.TransparentBrush;
        box.Resources["TextControlBackgroundFocused"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrush"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrushPointerOver"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrushFocused"] = t.TransparentBrush;
        box.Resources["TextControlForeground"] = t.TextBrush;
        box.Resources["TextControlForegroundPointerOver"] = t.TextBrush;
        box.Resources["TextControlForegroundFocused"] = t.TextBrush;
    }

    private static void StyleSecondaryButton(Button btn, GraphiteTheme t)
    {
        btn.Background = t.RaiseBrush;
        btn.BorderBrush = t.LineBrush;
        btn.Foreground = t.Text2Brush;
    }

    private void ApplyRemindButtonTheme(GraphiteTheme t)
    {
        if (_remindAt is not null)
        {
            RemindButton.Background = t.FocusFillBrush;
            RemindButton.BorderBrush = t.AccentBrush;
            RemindButton.Foreground = t.AccentTextBrush;
        }
        else
        {
            StyleSecondaryButton(RemindButton, t);
        }
    }

    // MARK: - Focus & Initialization Helpers

    private void FocusInitialField(ComposeData data)
    {
        if (!IsOpen) return;

        if (string.IsNullOrWhiteSpace(data.To))
        {
            ToBox.Focus(FocusState.Programmatic);
            ToBox.SelectionStart = ToBox.Text.Length;
            ToBox.SelectionLength = 0;
            return;
        }

        BodyTextBox.Focus(FocusState.Programmatic);
        int caret = 0;
        if (_model is not null && !string.IsNullOrEmpty(data.Body))
        {
            try
            {
                string written = ComposeHelpers.NormalizeLineEndings(_model.Core.Written(data.Body, data.AccountId));
                if (!string.IsNullOrEmpty(written))
                {
                    string bodyText = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text);
                    int idx = bodyText.IndexOf(written, StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        caret = Math.Min(bodyText.Length, idx + written.Length);
                    }
                }
            }
            catch { }
        }
        BodyTextBox.SelectionStart = caret;
        BodyTextBox.SelectionLength = 0;
    }

    private void PopulateSenders(ComposeData data)
    {
        FromComboBox.Items.Clear();
        _senders = [];
        if (_model is null)
        {
            FromRow.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            _senders = _model.Core.Senders();
        }
        catch
        {
            _senders = [];
        }

        if (_senders.Length == 0)
        {
            FromRow.Visibility = Visibility.Collapsed;
            return;
        }

        FromRow.Visibility = Visibility.Visible;
        foreach (var s in _senders)
        {
            FromComboBox.Items.Add(ComposeHelpers.FormatSenderDisplay(s));
        }

        int match = -1;
        if (data.AccountId is { } accId)
        {
            match = Array.FindIndex(_senders, s =>
                s.AccountId == accId &&
                string.Equals(s.Alias, data.From, StringComparison.OrdinalIgnoreCase));
            if (match < 0)
            {
                match = Array.FindIndex(_senders, s => s.AccountId == accId && s.Alias is null);
            }
        }
        FromComboBox.SelectedIndex = match >= 0 ? match : 0;
    }

    private void UpdateCcBccVisibility()
    {
        CcRow.Visibility = _showCcBcc ? Visibility.Visible : Visibility.Collapsed;
        BccRow.Visibility = _showCcBcc ? Visibility.Visible : Visibility.Collapsed;
        CcBccToggleButton.Visibility = _showCcBcc ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateHeaderTitle()
    {
        string subj = _draft?.Subject.Trim() ?? "";
        HeaderTitleText.Text = string.IsNullOrEmpty(subj) ? "New message" : subj;
    }

    private void UpdateScheduleAndReminderUi()
    {
        if (_scheduledAt is not null && !string.IsNullOrEmpty(_scheduledLabel))
        {
            ScheduleBannerText.Text = $"Scheduled for {_scheduledLabel}. Esc keeps it scheduled.";
            ScheduleBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ScheduleBanner.Visibility = Visibility.Collapsed;
        }

        if (_remindAt is not null && !string.IsNullOrEmpty(_remindLabel))
        {
            ReminderBannerText.Text = $"Back in your inbox on {_remindLabel} if nobody replies";
            ReminderBanner.Visibility = Visibility.Visible;
            RemindButtonText.Text = $"Remind: {_remindLabel}";
        }
        else
        {
            ReminderBanner.Visibility = Visibility.Collapsed;
            RemindButtonText.Text = "Remind";
        }

        ApplyRemindButtonTheme(_themeStore?.Active ?? GraphiteTheme.Dark);
    }

    private void ShowError(string message)
    {
        ErrorBannerText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorBannerText.Text = "";
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    // MARK: - Field Sync & Debounced Autosave

    private void SyncFieldsToDraft()
    {
        if (_draft is null) return;
        _draft = _draft with
        {
            To = ToBox.Text ?? "",
            Cc = CcBox.Text ?? "",
            Bcc = BccBox.Text ?? "",
            Subject = SubjectBox.Text ?? "",
            Body = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text),
        };
    }

    private void OnDraftEdited()
    {
        if (_suppressSync || _draft is null) return;
        SyncFieldsToDraft();
        HideError();
        ScheduleAutosave();
    }

    private void ScheduleAutosave()
    {
        if (_autosaveTimer is null || _draft is null) return;
        _autosaveTimer.Stop();
        if (!ComposeHelpers.IsEmpty(_draft))
        {
            _autosaveTimer.Start();
        }
    }

    private void SaveDraftNow(bool showStatus)
    {
        if (_model is null || _draft is null) return;
        if (ComposeHelpers.IsEmpty(_draft)) return;

        try
        {
            long id = _model.Core.SaveDraft(_draft);
            if (_draft.DraftId != id)
            {
                _draft = _draft with { DraftId = id };
            }
            if (showStatus)
            {
                DraftStatusText.Text = $"Draft saved {DateTime.Now:HH:mm}";
                DraftStatusText.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private void CloseInternal()
    {
        _autosaveTimer?.Stop();
        HideSuggestions();
        _draft = null;
        _scheduledAt = null;
        _scheduledLabel = null;
        _remindAt = null;
        _remindLabel = null;
        HideError();
        Visibility = Visibility.Collapsed;
        _onClosed?.Invoke();
    }

    // MARK: - Send, Schedule, Remind, Discard

    private void SendMessage(long? sendAt, string? scheduleLabel)
    {
        if (_model is null || _draft is null) return;

        _autosaveTimer?.Stop();
        SyncFieldsToDraft();
        HideError();

        var draftToSend = _draft;
        long? remindAt = _remindAt;
        string? remindLabel = _remindLabel;

        try
        {
            long token = _model.Core.Send(draftToSend, sendAt, remindAt);

            string toastText = scheduleLabel is not null
                ? $"Scheduled for {scheduleLabel}"
                : "Sending in {seconds}";
            if (!string.IsNullOrEmpty(remindLabel))
            {
                toastText += $", reminder {remindLabel}";
            }

            CloseInternal();

            DateTimeOffset? countdown = scheduleLabel is null
                ? DateTimeOffset.UtcNow.AddSeconds(10)
                : null;
            _model.ShowToast(toastText, new UndoTarget.Send(token), countdownUntil: countdown);
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            // Keep compose open so the user can fix recipients, subject, or attachments.
            ShowError(ex.Message);
        }
    }

    private void DiscardCurrentDraft()
    {
        if (_model is null || _draft is null) return;

        _autosaveTimer?.Stop();
        SyncFieldsToDraft();
        var discarded = _draft;

        if (discarded.DraftId is { } id)
        {
            try { _model.Core.DiscardDraft(id); } catch { }
        }

        CloseInternal();

        if (!ComposeHelpers.IsEmpty(discarded))
        {
            _model.ShowToast("Message discarded", new UndoTarget.DiscardDraft(discarded));
        }
    }

    // MARK: - Recipient Autocomplete

    private void RefreshSuggestions(TextBox box)
    {
        if (_model is null || _draft is null || _suggestionsDismissed)
        {
            HideSuggestions();
            return;
        }

        string token = ComposeHelpers.CurrentRecipientToken(box.Text);
        if (string.IsNullOrEmpty(token))
        {
            HideSuggestions();
            return;
        }

        try
        {
            string allRecipients = ComposeHelpers.JoinRecipients(ToBox.Text, CcBox.Text, BccBox.Text);
            _suggestions = _model.Core.SuggestAddresses(token, _draft.AccountId, allRecipients);
        }
        catch
        {
            _suggestions = [];
        }

        if (_suggestions.Length == 0)
        {
            HideSuggestions();
            return;
        }

        _activeRecipientBox = box;
        _selectedSuggestionIndex = 0;
        PositionSuggestionsUnder(box);
        RenderSuggestions();
        SuggestionsOverlay.Visibility = Visibility.Visible;
    }

    private void PositionSuggestionsUnder(TextBox box)
    {
        try
        {
            var transform = box.TransformToVisual(ComposeRootGrid);
            Point origin = transform.TransformPoint(new Point(0, box.ActualHeight + 2));
            double maxLeft = Math.Max(0, ComposeRootGrid.ActualWidth - SuggestionsOverlay.Width - 16);
            double left = Math.Clamp(origin.X, 0, maxLeft);
            SuggestionsOverlay.Margin = new Thickness(left, origin.Y, 0, 0);
        }
        catch { }
    }

    private void RenderSuggestions()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        SuggestionsListPanel.Children.Clear();

        int count = Math.Min(_suggestions.Length, 8);
        for (int i = 0; i < count; i++)
        {
            var person = _suggestions[i];
            bool selected = i == _selectedSuggestionIndex;

            var rowGrid = new Grid { Height = 30, Padding = new Thickness(6, 0, 4, 0) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (selected)
            {
                var caret = new Polygon
                {
                    Points = [new Point(0, 0), new Point(5, 4), new Point(0, 8)],
                    Fill = t.AccentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                rowGrid.Children.Add(caret);
            }

            var textStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (!string.IsNullOrWhiteSpace(person.Name))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = person.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = t.TextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 155,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            textStack.Children.Add(new TextBlock
            {
                Text = person.Address,
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            var forgetBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = t.TransparentBrush,
                Foreground = t.Text3Brush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
            };
            ToolTipService.SetToolTip(forgetBtn, $"Don't suggest {person.Address} until you write to it again");
            var capturedAddr = person.Address;
            forgetBtn.Click += (_, _) =>
            {
                try { _model?.Core.ForgetAddress(capturedAddr); } catch { }
                if (_activeRecipientBox is not null)
                {
                    RefreshSuggestions(_activeRecipientBox);
                }
            };
            Grid.SetColumn(forgetBtn, 2);
            rowGrid.Children.Add(forgetBtn);

            var pickBtn = new Button
            {
                Content = rowGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = selected ? t.FocusFillBrush : t.TransparentBrush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
            };
            var capturedPerson = person;
            int capturedIndex = i;
            pickBtn.PointerEntered += (_, _) =>
            {
                if (_selectedSuggestionIndex != capturedIndex)
                {
                    _selectedSuggestionIndex = capturedIndex;
                    RenderSuggestions();
                }
            };
            pickBtn.Click += (_, _) => AcceptSuggestion(capturedPerson);
            SuggestionsListPanel.Children.Add(pickBtn);
        }
    }

    private void AcceptSuggestion(PersonInfo person)
    {
        if (_activeRecipientBox is not { } box) return;

        string updated = ComposeHelpers.AcceptRecipient(box.Text ?? "", person);
        _suppressSync = true;
        box.Text = updated;
        box.SelectionStart = updated.Length;
        box.SelectionLength = 0;
        _suppressSync = false;

        HideSuggestions();
        OnDraftEdited();
        box.Focus(FocusState.Programmatic);
    }

    private void HideSuggestions()
    {
        _suggestions = [];
        _selectedSuggestionIndex = 0;
        SuggestionsListPanel.Children.Clear();
        SuggestionsOverlay.Visibility = Visibility.Collapsed;
    }

    // MARK: - Formatting, Snippets & Attachments

    private void ApplyInlineFormat(string marker)
    {
        string normalized = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text);
        var (text, selStart, selLength) = ComposeHelpers.ToggleInlineMarker(
            normalized,
            BodyTextBox.SelectionStart,
            BodyTextBox.SelectionLength,
            marker);

        ApplyBodyEdit(text, selStart, selLength);
    }

    private void ApplyLineFormat(string prefix, string[] removablePrefixes)
    {
        string normalized = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text);
        var (text, selStart, selLength) = ComposeHelpers.ToggleLinePrefix(
            normalized,
            BodyTextBox.SelectionStart,
            BodyTextBox.SelectionLength,
            prefix,
            removablePrefixes);

        ApplyBodyEdit(text, selStart, selLength);
    }

    private void InsertSnippet(SnippetInfo snippet)
    {
        if (_model is null || _draft is null) return;
        SyncFieldsToDraft();

        string expanded;
        try
        {
            expanded = ComposeHelpers.NormalizeLineEndings(_model.Core.ExpandSnippet(snippet.Body, _draft.To));
        }
        catch
        {
            expanded = ComposeHelpers.NormalizeLineEndings(snippet.Body);
        }

        string current = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text);
        int start = Math.Clamp(BodyTextBox.SelectionStart, 0, current.Length);
        int len = Math.Clamp(BodyTextBox.SelectionLength, 0, current.Length - start);

        string updated = current[..start] + expanded + current[(start + len)..];
        ApplyBodyEdit(updated, start + expanded.Length, 0);
    }

    private void ApplyBodyEdit(string updatedText, int selStart, int selLength)
    {
        _suppressSync = true;
        BodyTextBox.Text = updatedText;
        BodyTextBox.SelectionStart = Math.Clamp(selStart, 0, updatedText.Length);
        BodyTextBox.SelectionLength = Math.Clamp(selLength, 0, Math.Max(0, updatedText.Length - selStart));
        _suppressSync = false;

        OnDraftEdited();
        BodyTextBox.Focus(FocusState.Programmatic);
    }

    private async Task AttachFilesAsync()
    {
        if (_model is null || _draft is null || _getWindowHandle is null) return;

        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List,
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, _getWindowHandle());

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0 || _draft is null) return;

            var list = _draft.Attachments.ToList();
            bool added = false;
            foreach (var file in files)
            {
                if (list.Any(existing => string.Equals(existing.Path, file.Path, StringComparison.OrdinalIgnoreCase)))
                    continue;
                string mime = ComposeHelpers.GuessMimeType(file.Name, file.ContentType);
                list.Add(new ComposeFile(file.Name, mime, file.Path));
                added = true;
            }

            if (added)
            {
                _draft = _draft with { Attachments = list.ToArray() };
                RefreshAttachmentStrip();
                ScheduleAutosave();
            }
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't attach file: {ex.Message}");
        }
    }

    private void RemoveAttachmentAt(int index)
    {
        if (_draft is null || index < 0 || index >= _draft.Attachments.Length) return;
        var list = _draft.Attachments.ToList();
        list.RemoveAt(index);
        _draft = _draft with { Attachments = list.ToArray() };
        RefreshAttachmentStrip();
        ScheduleAutosave();
    }

    private void RefreshAttachmentStrip()
    {
        AttachmentChipsPanel.Children.Clear();
        if (_draft is null || _draft.Attachments.Length == 0)
        {
            AttachmentStrip.Visibility = Visibility.Collapsed;
            return;
        }

        AttachmentStrip.Visibility = Visibility.Visible;
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        var missingPaths = new List<string>();

        for (int i = 0; i < _draft.Attachments.Length; i++)
        {
            var file = _draft.Attachments[i];
            int capturedIndex = i;

            var chipGrid = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
            };

            chipGrid.Children.Add(new TextBlock
            {
                Text = "\uE723",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var metaStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            metaStack.Children.Add(new TextBlock
            {
                Text = file.Name,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = t.TextBrush,
                MaxWidth = 200,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (_attachmentSizes.TryGetValue(file.Path, out string? sizeLabel) && !string.IsNullOrEmpty(sizeLabel))
            {
                metaStack.Children.Add(new TextBlock
                {
                    Text = sizeLabel,
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text3Brush,
                });
            }
            else
            {
                missingPaths.Add(file.Path);
            }
            chipGrid.Children.Add(metaStack);

            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 11.5,
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = t.TransparentBrush,
                Foreground = t.Text3Brush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(removeBtn, $"Remove {file.Name}");
            removeBtn.Click += (_, _) => RemoveAttachmentAt(capturedIndex);
            chipGrid.Children.Add(removeBtn);

            var chip = new Border
            {
                Child = chipGrid,
                Background = t.BgBrush,
                BorderBrush = t.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 4, 6, 4),
            };
            ToolTipService.SetToolTip(chip, file.Path);
            AttachmentChipsPanel.Children.Add(chip);
        }

        if (missingPaths.Count > 0)
        {
            LoadAttachmentSizesAsync(missingPaths);
        }
    }

    private void LoadAttachmentSizesAsync(List<string> paths)
    {
        int seq = Interlocked.Increment(ref _sizeLookupSeq);
        _ = Task.Run(() =>
        {
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
            {
                try
                {
                    var fi = new FileInfo(p);
                    if (fi.Exists)
                    {
                        found[p] = ComposeHelpers.FormatByteSize(fi.Length);
                    }
                }
                catch { }
            }
            if (found.Count == 0) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (seq != _sizeLookupSeq || _draft is null) return;
                foreach (var (k, v) in found)
                {
                    _attachmentSizes[k] = v;
                }
                RefreshAttachmentStrip();
            });
        });
    }

    // MARK: - Custom Schedule & Reminder Dialog

    private async Task ShowCustomTimeDialogAsync(bool isSchedule)
    {
        if (_model is null || XamlRoot is null) return;
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        var defaultTarget = DateTimeOffset.Now.Date.AddDays(1).AddHours(9);

        var naturalBox = new TextBox
        {
            PlaceholderText = isSchedule
                ? "Quick type: tomorrow 9am, mon 8:30, in 2h"
                : "Quick type: in 3 days, fri, next week",
            FontSize = 12.5,
        };
        var parsedPreview = new TextBlock
        {
            FontSize = 11.5,
            Foreground = t.AccentTextBrush,
            Visibility = Visibility.Collapsed,
        };
        var datePicker = new CalendarDatePicker
        {
            Header = "Date",
            Date = defaultTarget,
            MinDate = DateTimeOffset.Now.Date,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var timePicker = new TimePicker
        {
            Header = "Time",
            Time = new TimeSpan(9, 0, 0),
            ClockIdentifier = "24HourClock",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var validationText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = t.DangerTextBrush,
            Visibility = Visibility.Collapsed,
        };

        long? naturalUnix = null;
        naturalBox.TextChanged += (_, _) =>
        {
            validationText.Visibility = Visibility.Collapsed;
            string raw = naturalBox.Text.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                naturalUnix = null;
                parsedPreview.Visibility = Visibility.Collapsed;
                return;
            }
            try
            {
                naturalUnix = _model.Core.ParseTime(raw, _model.UtcOffsetSeconds);
            }
            catch
            {
                naturalUnix = null;
            }
            if (naturalUnix is { } ts)
            {
                parsedPreview.Text = $"Will trigger: {ComposeHelpers.FormatWhen(ts)}";
                parsedPreview.Visibility = Visibility.Visible;
            }
            else
            {
                parsedPreview.Text = "Not recognized yet — use the date & time pickers below";
                parsedPreview.Visibility = Visibility.Visible;
            }
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(naturalBox);
        panel.Children.Add(parsedPreview);
        panel.Children.Add(datePicker);
        panel.Children.Add(timePicker);
        panel.Children.Add(validationText);

        var dialog = new ContentDialog
        {
            Title = isSchedule ? "Schedule send" : "Remind if no reply",
            Content = panel,
            PrimaryButtonText = isSchedule ? "Schedule" : "Set reminder",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light,
        };

        long chosenUnix = 0;
        string chosenLabel = "";
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (naturalUnix is { } parsed && parsed > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30)
            {
                chosenUnix = parsed;
                chosenLabel = ComposeHelpers.FormatWhen(parsed);
                return;
            }

            if (datePicker.Date is not { } pickedDate)
            {
                validationText.Text = "Pick a date and time in the future.";
                validationText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            var localDate = pickedDate.LocalDateTime.Date + timePicker.Time;
            var dto = new DateTimeOffset(localDate, TimeZoneInfo.Local.GetUtcOffset(localDate));
            if (dto <= DateTimeOffset.Now.AddMinutes(1))
            {
                validationText.Text = "Choose a time in the future.";
                validationText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            chosenUnix = dto.ToUnixTimeSeconds();
            chosenLabel = ComposeHelpers.FormatWhen(dto, DateTimeOffset.Now);
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || chosenUnix <= 0) return;

        if (isSchedule)
        {
            SendMessage(sendAt: chosenUnix, scheduleLabel: chosenLabel);
        }
        else
        {
            _remindAt = chosenUnix;
            _remindLabel = chosenLabel;
            UpdateScheduleAndReminderUi();
        }
    }

    // MARK: - XAML Event Handlers

    private void OnFromSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSync || _model is null || _draft is null) return;
        int idx = FromComboBox.SelectedIndex;
        if (idx < 0 || idx >= _senders.Length) return;

        var chosen = _senders[idx];
        long? oldAccount = _draft.AccountId;
        string updatedBody = ComposeHelpers.NormalizeLineEndings(BodyTextBox.Text);

        if (oldAccount != chosen.AccountId)
        {
            try
            {
                updatedBody = ComposeHelpers.NormalizeLineEndings(
                    _model.Core.SwapSignature(updatedBody, oldAccount, chosen.AccountId));
            }
            catch { }

            int caret = BodyTextBox.SelectionStart;
            _suppressSync = true;
            BodyTextBox.Text = updatedBody;
            BodyTextBox.SelectionStart = Math.Min(caret, updatedBody.Length);
            BodyTextBox.SelectionLength = 0;
            _suppressSync = false;
        }

        _draft = _draft with
        {
            AccountId = chosen.AccountId,
            From = chosen.Alias,
            Body = updatedBody,
        };
        HideError();
        ScheduleAutosave();
    }

    private void OnShowCcBccClick(object sender, RoutedEventArgs e)
    {
        _showCcBcc = true;
        UpdateCcBccVisibility();
        CcBox.Focus(FocusState.Programmatic);
    }

    private void OnRecipientTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSync) return;
        _suggestionsDismissed = false;
        OnDraftEdited();
        if (sender is TextBox box && box.FocusState != FocusState.Unfocused)
        {
            RefreshSuggestions(box);
        }
    }

    private void OnRecipientGotFocus(object sender, RoutedEventArgs e)
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        if (ReferenceEquals(sender, ToBox)) ToRow.BorderBrush = t.AccentBrush;
        else if (ReferenceEquals(sender, CcBox)) CcRow.BorderBrush = t.AccentBrush;
        else if (ReferenceEquals(sender, BccBox)) BccRow.BorderBrush = t.AccentBrush;

        if (sender is TextBox box)
        {
            _suggestionsDismissed = false;
            RefreshSuggestions(box);
        }
    }

    private void OnRecipientLostFocus(object sender, RoutedEventArgs e)
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        if (ReferenceEquals(sender, ToBox)) ToRow.BorderBrush = t.Line2Brush;
        else if (ReferenceEquals(sender, CcBox)) CcRow.BorderBrush = t.Line2Brush;
        else if (ReferenceEquals(sender, BccBox)) BccRow.BorderBrush = t.Line2Brush;

        if (ReferenceEquals(sender, _activeRecipientBox))
        {
            HideSuggestions();
        }
    }

    private void OnSubjectTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSync) return;
        OnDraftEdited();
        UpdateHeaderTitle();
    }

    private void OnSubjectGotFocus(object sender, RoutedEventArgs e)
    {
        SubjectRow.BorderBrush = (_themeStore?.Active ?? GraphiteTheme.Dark).AccentBrush;
    }

    private void OnSubjectLostFocus(object sender, RoutedEventArgs e)
    {
        SubjectRow.BorderBrush = (_themeStore?.Active ?? GraphiteTheme.Dark).Line2Brush;
    }

    private void OnBodyTextChanged(object sender, TextChangedEventArgs e)
    {
        OnDraftEdited();
    }

    private void OnClearScheduleClick(object sender, RoutedEventArgs e)
    {
        _scheduledAt = null;
        _scheduledLabel = null;
        UpdateScheduleAndReminderUi();
        ScheduleAutosave();
    }

    private void OnClearReminderClick(object sender, RoutedEventArgs e)
    {
        _remindAt = null;
        _remindLabel = null;
        UpdateScheduleAndReminderUi();
    }

    private void OnBoldClick(object sender, RoutedEventArgs e) => ApplyInlineFormat("**");
    private void OnItalicClick(object sender, RoutedEventArgs e) => ApplyInlineFormat("*");
    private void OnQuoteClick(object sender, RoutedEventArgs e) => ApplyLineFormat("> ", ["> ", ">"]);
    private void OnBulletListClick(object sender, RoutedEventArgs e) => ApplyLineFormat("- ", ["- ", "* ", "• "]);

    private void OnAttachClick(object sender, RoutedEventArgs e) => _ = AttachFilesAsync();
    private void OnDismissErrorClick(object sender, RoutedEventArgs e) => HideError();
    private void OnSendClick(object sender, RoutedEventArgs e) => SendMessage(sendAt: null, scheduleLabel: null);
    private void OnSaveCloseClick(object sender, RoutedEventArgs e) => CloseAndSave();
    private void OnDiscardClick(object sender, RoutedEventArgs e) => DiscardCurrentDraft();

    private void OnSnippetFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        SnippetMenuFlyout.Items.Clear();
        if (_model is null) return;

        SnippetInfo[] snippets;
        try
        {
            snippets = _model.Core.Snippets();
        }
        catch
        {
            snippets = [];
        }

        if (snippets.Length == 0)
        {
            SnippetMenuFlyout.Items.Add(new MenuFlyoutItem { Text = "No snippets yet", IsEnabled = false });
            return;
        }

        foreach (var snippet in snippets)
        {
            var captured = snippet;
            var item = new MenuFlyoutItem { Text = snippet.Name };
            item.Click += (_, _) => InsertSnippet(captured);
            SnippetMenuFlyout.Items.Add(item);
        }
    }

    private void OnSendLaterFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        SendLaterFlyout.Items.Clear();
        var now = DateTimeOffset.Now;

        var laterToday = ComposeHelpers.ComputeLaterToday(now);
        var tomorrowMorning = ComposeHelpers.ComputeTomorrowMorning(now);
        var nextMonday = ComposeHelpers.ComputeNextMondayMorning(now);

        AddTimeMenuItem(SendLaterFlyout, $"Later Today (+3h) · {laterToday.Label}", () => SendMessage(laterToday.Unix, laterToday.Label));
        AddTimeMenuItem(SendLaterFlyout, $"Tomorrow 08:00 · {tomorrowMorning.Label}", () => SendMessage(tomorrowMorning.Unix, tomorrowMorning.Label));
        AddTimeMenuItem(SendLaterFlyout, $"Next Monday 08:00 · {nextMonday.Label}", () => SendMessage(nextMonday.Unix, nextMonday.Label));
        SendLaterFlyout.Items.Add(new MenuFlyoutSeparator());
        AddTimeMenuItem(SendLaterFlyout, "Custom date & time…", () => _ = ShowCustomTimeDialogAsync(isSchedule: true));
    }

    private void OnRemindFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        RemindFlyout.Items.Clear();
        var now = DateTimeOffset.Now;

        var in1Day = ComposeHelpers.ComputeRemindInDays(now, 1);
        var in3Days = ComposeHelpers.ComputeRemindInDays(now, 3);
        var in1Week = ComposeHelpers.ComputeRemindInDays(now, 7);

        AddTimeMenuItem(RemindFlyout, $"In 1 day · {in1Day.Label}", () => SetReminder(in1Day.Unix, in1Day.Label));
        AddTimeMenuItem(RemindFlyout, $"In 3 days · {in3Days.Label}", () => SetReminder(in3Days.Unix, in3Days.Label));
        AddTimeMenuItem(RemindFlyout, $"In 1 week · {in1Week.Label}", () => SetReminder(in1Week.Unix, in1Week.Label));
        RemindFlyout.Items.Add(new MenuFlyoutSeparator());
        AddTimeMenuItem(RemindFlyout, "Custom date & time…", () => _ = ShowCustomTimeDialogAsync(isSchedule: false));
        AddTimeMenuItem(RemindFlyout, "None", () => SetReminder(null, null));
    }

    private void OnFlyoutClosed(object? sender, object e)
    {
        _openFlyoutCount = Math.Max(0, _openFlyoutCount - 1);
    }

    private void SetReminder(long? unix, string? label)
    {
        _remindAt = unix;
        _remindLabel = label;
        UpdateScheduleAndReminderUi();
    }

    private static void AddTimeMenuItem(MenuFlyout flyout, string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        flyout.Items.Add(item);
    }
}
