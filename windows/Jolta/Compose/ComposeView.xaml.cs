using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace Jolta.Compose;

/// <summary>
/// Full Graphite-styled WYSIWYG mail compose surface hosted inside the reader pane.
/// Handles new messages, replies, reply-all, forwards, drafts, rich text formatting,
/// recipient pill chips with Rust-backed autocomplete, inline pasted/dropped images,
/// attachments, snippet expansion, undo send, scheduled send, and follow-up reminders —
/// delegating all mail and body-format logic to JoltaFFI.Core.
/// </summary>
public sealed partial class ComposeView : UserControl
{
    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Func<IntPtr>? _getWindowHandle;
    private Action? _onClosed;

    private static readonly TextFont?[] OrderedFonts =
    [
        null,
        TextFont.Arial,
        TextFont.Verdana,
        TextFont.Tahoma,
        TextFont.Trebuchet,
        TextFont.Georgia,
        TextFont.Times,
        TextFont.Courier,
    ];

    private static readonly TextSize?[] OrderedSizes =
    [
        TextSize.Small,
        null,
        TextSize.Large,
        TextSize.Huge,
    ];

    // Persisted across compose sessions in-process (unpackaged WinUI 3 cannot use ApplicationData.LocalSettings).
    private static bool _showsFormatBar = true;

    private readonly RichBodyBridge _bridge = new();
    private ComposeData? _draft;
    private MailSender[] _senders = [];
    private bool _suppressSync;
    private bool _showCcBcc;
    private int _openFlyoutCount;
    private bool _isDialogOpen;
    private GraphiteTheme? _appliedTheme;
    private double _captionRightInset = 148;
    private int _formatBarTier;

    // Schedule & follow-up reminder state
    private long? _scheduledAt;
    private string? _scheduledLabel;
    private long? _remindAt;
    private string? _remindLabel;

    // Debounced autosave (2 seconds after last edit)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autosaveTimer;

    // Inline image size bar state (debounced 300ms via Core.MessageSizes)
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _imageSizeTimer;
    private MessageSize[] _messageSizes = [];
    private ImageSizeChoice? _fittingImageSize;
    private int _imageSizeLookupSeq;

    // Attachment size cache (loaded off UI thread)
    private readonly Dictionary<string, string> _attachmentSizes = new(StringComparer.OrdinalIgnoreCase);
    private int _sizeLookupSeq;

    // Inline Write with AI (Ctrl+J) state
    private enum AiWriterState
    {
        Closed,
        Asking,
        Working,
        Done,
        NotSetUp,
        Failed,
    }

    private AiWriterState _aiState = AiWriterState.Closed;
    private AiPhase _aiPhase = AiPhase.Starting;
    private AiTask? _aiTask;
    private long _aiRunId;
    private string? _aiOriginalBody;
    private string? _aiLastBody;
    private string? _aiLastInstruction;
    private string _aiModelLabel = "";
    private string _aiErrorMessage = "";
    private bool _unloaded;

    private bool IsAiWriterOpen => _aiState != AiWriterState.Closed;

    private enum ResumeField
    {
        None,
        To,
        Cc,
        Bcc,
        Subject,
        Body,
    }

    private ResumeField _resumeField = ResumeField.None;
    private int _resumeBodyStart;

    public bool IsOpen => _draft is not null && Visibility == Visibility.Visible;
    public bool HasDraft => _draft is not null;
    public bool IsAside => _draft is not null && Visibility != Visibility.Visible;
    public string DraftSubjectDisplay
    {
        get
        {
            var s = SubjectBox?.Text?.Trim();
            if (string.IsNullOrEmpty(s)) s = _draft?.Subject?.Trim();
            return string.IsNullOrEmpty(s) ? "New message" : s;
        }
    }

    public event Action? AsideChanged;

    private bool IsBodyFocused => BodyRichEditBox.FocusState != FocusState.Unfocused;
    private bool HasRecipient => ComposeHelpers.HasAnyRecipient(
        ToChipInput.AddressesText,
        CcChipInput.AddressesText,
        BccChipInput.AddressesText);

    public ComposeView()
    {
        InitializeComponent();

        _autosaveTimer = DispatcherQueue.CreateTimer();
        _autosaveTimer.Interval = TimeSpan.FromSeconds(2);
        _autosaveTimer.IsRepeating = false;
        _autosaveTimer.Tick += (_, _) => SaveDraftNow(showStatus: true);

        _imageSizeTimer = DispatcherQueue.CreateTimer();
        _imageSizeTimer.Interval = TimeSpan.FromMilliseconds(300);
        _imageSizeTimer.IsRepeating = false;
        _imageSizeTimer.Tick += (_, _) => RunImageSizeLookup();

        WireRecipientChipInput(ToChipInput, ToRow);
        WireRecipientChipInput(CcChipInput, CcRow);
        WireRecipientChipInput(BccChipInput, BccRow);

        UpdateFormatBarVisibility();
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// Reserves left/right padding on <see cref="HeaderBar"/> so header controls stay clear of
    /// the top-left mode switcher (single-column mode) and Windows min/max/close caption buttons.
    /// </summary>
    public void SetCaptionInset(double rightInset, double leftInset = 28)
    {
        _captionRightInset = Math.Max(16, rightInset);
        HeaderBar.Padding = new Thickness(Math.Max(20, leftInset), 0, _captionRightInset, 0);
    }

    public FrameworkElement TitleBarPassthroughElement => SetAsideButton;

    private void WireRecipientChipInput(RecipientChipInput chipInput, Grid row)
    {
        chipInput.Configure(
            getCore: () => _model?.Core,
            getAccountId: () => _draft?.AccountId,
            getAllRecipients: () => ComposeHelpers.JoinRecipients(
                ToChipInput.AddressesText,
                CcChipInput.AddressesText,
                BccChipInput.AddressesText));

        chipInput.AddressesChanged += () =>
        {
            if (!_suppressSync) OnDraftEdited();
        };
        chipInput.InputGotFocus += () =>
        {
            var t = _themeStore?.Active ?? GraphiteTheme.Dark;
            row.BorderBrush = t.AccentBrush;
        };
        chipInput.InputLostFocus += () =>
        {
            var t = _themeStore?.Active ?? GraphiteTheme.Dark;
            row.BorderBrush = t.Line2Brush;
        };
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
        bool isSameSavedDraft = _draft is not null &&
            _draft.DraftId is { } currentId &&
            data.DraftId is { } incomingId &&
            currentId == incomingId;
        if (_draft is not null && !isSameSavedDraft)
        {
            if (!FlushDraftBeforeClose(out _))
            {
                return;
            }
        }

        _autosaveTimer?.Stop();
        _imageSizeTimer?.Stop();
        _messageSizes = [];
        _fittingImageSize = null;
        CloseAiWriter(focusBody: false);
        HideAllSuggestions();

        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        _draft = data with { Body = ComposeHelpers.NormalizeLineEndings(data.Body) };
        _scheduledAt = null;
        _scheduledLabel = null;
        _remindAt = null;
        _remindLabel = null;

        _suppressSync = true;
        try
        {
            PopulateSenders(_draft);

            ToChipInput.AddressesText = _draft.To;
            CcChipInput.AddressesText = _draft.Cc;
            BccChipInput.AddressesText = _draft.Bcc;
            SubjectBox.Text = _draft.Subject;
            _bridge.LoadBody(BodyRichEditBox, _model.Core, _draft.Body, t);

            _showCcBcc = !string.IsNullOrWhiteSpace(_draft.Cc) || !string.IsNullOrWhiteSpace(_draft.Bcc);
            UpdateCcBccVisibility();
            UpdateHeaderTitle();
            UpdateScheduleAndReminderUi();
            UpdateFormatBarVisibility();
            RefreshImageSizeBarUi();
            HideError();
            DraftStatusText.Visibility = Visibility.Collapsed;
            RefreshAttachmentStrip();
        }
        finally
        {
            _suppressSync = false;
        }

        Visibility = Visibility.Visible;
        _resumeField = ResumeField.None;
        _appliedTheme = t;
        ApplyTheme();
        UpdateSendButtonState();
        UpdateFormatToolbarLayout(FormatToolbar.ActualWidth);
        RefreshFormatToolbarState();
        ScheduleImageSizeRefresh();
        AsideChanged?.Invoke();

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

    public async Task StartReplyMessageAsync(ReplyMode mode, long messageId)
    {
        if (_model is null) return;
        try
        {
            var data = await _model.Core.ReplyMessageCompose(messageId, mode, _model.UtcOffsetSeconds);
            Open(data);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    /// <summary>
    /// Minimizes the active message into the set-aside bar so the user can read or copy
    /// from other conversations and return to the exact cursor position with C or Resume.
    /// </summary>
    public void SetAside()
    {
        if (_model is null || _draft is null || !IsOpen) return;

        // Remember which field (and body caret offset) had focus so Resume restores it.
        if (ToChipInput.HasInputFocus) _resumeField = ResumeField.To;
        else if (CcChipInput.HasInputFocus) _resumeField = ResumeField.Cc;
        else if (BccChipInput.HasInputFocus) _resumeField = ResumeField.Bcc;
        else if (SubjectBox.FocusState != FocusState.Unfocused) _resumeField = ResumeField.Subject;
        else if (IsBodyFocused)
        {
            _resumeField = ResumeField.Body;
            _resumeBodyStart = BodyRichEditBox.Document.Selection.StartPosition;
        }
        else
        {
            _resumeField = ResumeField.None;
        }

        _autosaveTimer?.Stop();
        CloseAiWriter(focusBody: false);
        HideAllSuggestions();
        CommitAllPendingRecipients();
        SyncFieldsToDraft();
        if (ShouldPersistDraft())
        {
            SaveDraftNow(showStatus: false);
        }

        Visibility = Visibility.Collapsed;
        AsideChanged?.Invoke();
    }

    /// <summary>
    /// Brings a set-aside draft back into the compose pane and restores focus/cursor.
    /// </summary>
    public void Resume()
    {
        if (_model is null || _draft is null) return;

        Visibility = Visibility.Visible;
        ApplyTheme();
        UpdateFormatBarVisibility();
        UpdateSendButtonState();
        UpdateFormatToolbarLayout(FormatToolbar.ActualWidth);
        RefreshFormatToolbarState();
        ScheduleImageSizeRefresh();
        AsideChanged?.Invoke();

        var field = _resumeField;
        int bodyPos = _resumeBodyStart;
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (field)
            {
                case ResumeField.To:
                    ToChipInput.FocusInput();
                    break;
                case ResumeField.Cc:
                    _showCcBcc = true;
                    UpdateCcBccVisibility();
                    CcChipInput.FocusInput();
                    break;
                case ResumeField.Bcc:
                    _showCcBcc = true;
                    UpdateCcBccVisibility();
                    BccChipInput.FocusInput();
                    break;
                case ResumeField.Subject:
                    SubjectBox.Focus(FocusState.Programmatic);
                    SubjectBox.SelectionStart = SubjectBox.Text.Length;
                    break;
                case ResumeField.Body:
                    BodyRichEditBox.Focus(FocusState.Programmatic);
                    BodyRichEditBox.Document.Selection.SetRange(bodyPos, bodyPos);
                    break;
                default:
                    if (_draft is not null) FocusInitialField(_draft);
                    break;
            }
        });
    }

    /// <summary>
    /// Discards the active or set-aside draft with undo support.
    /// </summary>
    public void DiscardActiveOrAside() => DiscardCurrentDraft();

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
        if (IsOpen || IsAside)
        {
            CloseAndSave();
            if (_draft is not null) return;
        }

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
        CommitAllPendingRecipients();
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

        bool shouldSave = ShouldPersistDraft();
        if (shouldSave && !SaveDraftNow(showStatus: false, out _))
        {
            return;
        }

        CloseInternal();

        if (shouldSave)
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
        if (_isDialogOpen) return true;

        // Recipient autocomplete navigation takes priority when any chip dropdown is open.
        if (ToChipInput.IsSuggestionsOpen && ToChipInput.HandlePreviewKeyDown(e)) return true;
        if (CcChipInput.IsSuggestionsOpen && CcChipInput.HandlePreviewKeyDown(e)) return true;
        if (BccChipInput.IsSuggestionsOpen && BccChipInput.HandlePreviewKeyDown(e)) return true;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);

        if (ctrl && alt && !shift && e.Key == VirtualKey.T)
        {
            e.Handled = true;
            ToggleFormatBar();
            return true;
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
                    CommitAllPendingRecipients();
                    SyncFieldsToDraft();
                    SaveDraftNow(showStatus: true);
                    return true;

                case VirtualKey.A when shift:
                    e.Handled = true;
                    _ = AttachFilesAsync();
                    return true;

                case VirtualKey.J when !shift:
                    e.Handled = true;
                    TriggerWriteWithAi();
                    return true;

                case (VirtualKey)186 when !shift: // OEM_1 (Ctrl+;)
                    e.Handled = true;
                    SnippetMenuFlyout.ShowAt(SnippetButton);
                    return true;

                case VirtualKey.L when shift:
                    e.Handled = true;
                    SendLaterFlyout.ShowAt(SendLaterButton);
                    return true;

                case VirtualKey.H when shift:
                    e.Handled = true;
                    RemindFlyout.ShowAt(RemindButton);
                    return true;

                case VirtualKey.Back when shift:
                    e.Handled = true;
                    DiscardCurrentDraft();
                    return true;

                case VirtualKey.B when !shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleBold(BodyRichEditBox, core));
                    return true;

                case VirtualKey.I when !shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleItalic(BodyRichEditBox, core));
                    return true;

                case VirtualKey.U when !shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleUnderline(BodyRichEditBox, core));
                    return true;

                case VirtualKey.X when shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleStrike(BodyRichEditBox, core));
                    return true;

                case VirtualKey.K when IsBodyFocused: // Ctrl+K and Ctrl+Shift+K
                    e.Handled = true;
                    _ = ShowLinkDialogAsync();
                    return true;

                case VirtualKey.Number8 when shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleBlock(BodyRichEditBox, core, LineKind.Bullet, ActiveTheme));
                    return true;

                case VirtualKey.Number7 when shift && IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleBlock(BodyRichEditBox, core, LineKind.Number, ActiveTheme));
                    return true;

                case (VirtualKey)219 when !shift && IsBodyFocused: // OEM_4 (Ctrl+[)
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.IndentSelection(BodyRichEditBox, core, -1, ActiveTheme));
                    return true;

                case (VirtualKey)221 when !shift && IsBodyFocused: // OEM_6 (Ctrl+])
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.IndentSelection(BodyRichEditBox, core, 1, ActiveTheme));
                    return true;

                case (VirtualKey)222 when !shift && IsBodyFocused: // OEM_7 (Ctrl+')
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ToggleBlock(BodyRichEditBox, core, LineKind.Quote, ActiveTheme));
                    return true;

                case (VirtualKey)220 when !shift && IsBodyFocused: // OEM_5 (Ctrl+\)
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.ClearFormatting(BodyRichEditBox, core, ActiveTheme));
                    return true;

                case (VirtualKey)187 when IsBodyFocused: // OEM_PLUS (Ctrl+= / Ctrl++)
                case VirtualKey.Add when IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.StepSize(BodyRichEditBox, core, 1));
                    return true;

                case (VirtualKey)189 when IsBodyFocused: // OEM_MINUS (Ctrl+-)
                case VirtualKey.Subtract when IsBodyFocused:
                    e.Handled = true;
                    RunBodyFormat(core => _bridge.StepSize(BodyRichEditBox, core, -1));
                    return true;

                // Allow global app shortcuts through to KeyRouter when not handled by body editor.
                case VirtualKey.K when !shift:
                case VirtualKey.N when !shift:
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
                return true;
            }
            if (IsAiWriterOpen)
            {
                e.Handled = true;
                HandleAiWriterEscape();
                return true;
            }
            e.Handled = true;
            SetAside();
            return true;
        }

        // Keep all other keys inside compose so single-key triage commands (E, #, J, K, etc.)
        // never fire against the thread list while composing.
        return true;
    }

    public void ApplyTheme()
    {
        var t = ActiveTheme;
        var prevTheme = _appliedTheme;
        bool themeSwitchedWhileOpen = IsOpen && _model is not null && _draft is not null &&
            prevTheme is not null && !string.Equals(prevTheme.Id, t.Id, StringComparison.Ordinal);
        _appliedTheme = t;

        RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        ComposeRootGrid.Background = t.ReaderBrush;

        HeaderBar.Background = t.ReaderBrush;
        HeaderBar.BorderBrush = t.Line2Brush;
        HeaderBar.Padding = new Thickness(28, 0, _captionRightInset, 0);
        HeaderTitleText.Foreground = t.TextBrush;
        DraftStatusText.Foreground = t.Text3Brush;
        StyleQuietButton(SetAsideButton, t, t.Text2Brush);
        SetAsideLabelText.Foreground = t.Text2Brush;
        SetAsideKeycap.Background = t.KbdBrush;
        SetAsideKeycap.BorderBrush = t.Line2Brush;
        SetAsideKeycapText.Foreground = t.KbdTextBrush;

        FromRow.BorderBrush = t.Line2Brush;
        FromLabel.Foreground = t.Text3Brush;
        FromComboBox.Background = t.RaiseBrush;
        FromComboBox.BorderBrush = t.LineBrush;
        FromComboBox.Foreground = t.TextBrush;

        ToRow.BorderBrush = ToChipInput.HasInputFocus ? t.AccentBrush : t.Line2Brush;
        CcRow.BorderBrush = CcChipInput.HasInputFocus ? t.AccentBrush : t.Line2Brush;
        BccRow.BorderBrush = BccChipInput.HasInputFocus ? t.AccentBrush : t.Line2Brush;
        SubjectRow.BorderBrush = SubjectBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.Line2Brush;

        ToLabel.Foreground = t.Text3Brush;
        CcLabel.Foreground = t.Text3Brush;
        BccLabel.Foreground = t.Text3Brush;
        SubjectLabel.Foreground = t.Text3Brush;

        ToChipInput.ApplyTheme(t);
        CcChipInput.ApplyTheme(t);
        BccChipInput.ApplyTheme(t);
        StyleBorderlessTextBox(SubjectBox, t);
        StyleBorderlessRichEditBox(BodyRichEditBox, t);

        StyleQuietButton(CcBccToggleButton, t, t.Text3Brush);
        StyleQuietButton(ShowFormatBarButton, t, t.Text3Brush);

        ScheduleBanner.BorderBrush = t.Line2Brush;
        ScheduleBannerIcon.Foreground = t.Text3Brush;
        ScheduleBannerText.Foreground = t.Text2Brush;
        StyleQuietButton(ClearScheduleButton, t, t.Text3Brush);

        ReminderBanner.BorderBrush = t.Line2Brush;
        ReminderBannerIcon.Foreground = t.AccentTextBrush;
        ReminderBannerText.Foreground = t.Text2Brush;
        StyleQuietButton(ClearReminderButton, t, t.Text3Brush);

        ImageSizeBar.BorderBrush = t.Line2Brush;
        ImageSizeIcon.Foreground = t.Text3Brush;
        ImageSizeTotalText.Foreground = t.Text2Brush;
        StyleSecondaryButton(ImageSizePickerButton, t);
        ImageSizePickerText.Foreground = t.Text2Brush;
        ImageSizeWarningText.Foreground = t.AccentTextBrush;
        StyleSecondaryButton(ImageSizeUseFittingButton, t);

        FormatToolbar.Background = t.ReaderBrush;
        FormatToolbar.BorderBrush = t.Line2Brush;
        foreach (var divider in new[]
        {
            FormatDividerFont, FormatDividerColors, FormatDividerAlign,
            FormatDividerLists, FormatDividerIndents, FormatDividerExtras, FormatDividerMore,
        })
        {
            divider.Background = t.LineBrush;
        }

        foreach (var btn in new[]
        {
            FontMenuButton, SizeMenuButton,
            BoldButton, ItalicButton, UnderlineButton, StrikeButton,
            ColorButton, HighlightButton,
            AlignLeftButton, AlignCenterButton, AlignRightButton, AlignMenuButton,
            BulletButton, NumberedButton, OutdentButton, IndentButton,
            QuoteButton, LinkButton, ClearFormatButton,
            FormatMoreButton, HideFormatBarButton,
        })
        {
            StyleQuietButton(btn, t, t.Text2Brush);
        }
        OutdentPath.Stroke = t.Text2Brush;
        IndentPath.Stroke = t.Text2Brush;

        AiWriterBar.Background = t.RaiseBrush;
        AiWriterBar.BorderBrush = t.LineBrush;
        AiWriterIcon.Foreground = t.Text2Brush;
        StyleBorderlessTextBox(AiPromptBox, t);
        AiWorkingRing.Foreground = t.Text2Brush;
        AiStatusText.Foreground = _aiState == AiWriterState.Failed ? t.DangerTextBrush : t.Text3Brush;
        StyleAiPrimaryButton(AiWriteSubmitButton, t);
        StyleAiPrimaryButton(AiKeepButton, t);
        StyleSecondaryButton(AiStopButton, t);
        StyleSecondaryButton(AiTryAgainButton, t);
        StyleSecondaryButton(AiUndoButton, t);
        StyleSecondaryButton(AiOpenSettingsButton, t);
        StyleQuietButton(AiCloseButton, t, t.Text3Brush);

        ErrorBanner.Background = t.RaiseBrush;
        ErrorBanner.BorderBrush = t.DangerBrush;
        ErrorBannerText.Foreground = t.DangerTextBrush;
        StyleQuietButton(DismissErrorButton, t, t.DangerTextBrush);

        ActionBar.Background = t.BgBrush;
        ActionBar.BorderBrush = t.Line2Brush;
        ActionBarDivider.Background = t.LineBrush;

        SendButton.Background = t.AccentBrush;
        SendButton.Foreground = t.OnAccentBrush;
        SendButton.Resources["ButtonBackground"] = new SolidColorBrush(t.Accent);
        SendButton.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.Accent);
        SendButton.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.Accent);
        SendButton.Resources["ButtonBackgroundDisabled"] = new SolidColorBrush(t.Accent);
        SendButton.Resources["ButtonForeground"] = new SolidColorBrush(t.OnAccent);
        SendButton.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.OnAccent);
        SendButton.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.OnAccent);
        SendButton.Resources["ButtonForegroundDisabled"] = new SolidColorBrush(t.OnAccent);
        SendButtonLabel.Foreground = t.OnAccentBrush;
        SendButtonKeycap.Background = new SolidColorBrush(Color.FromArgb(0x2E, t.OnAccent.R, t.OnAccent.G, t.OnAccent.B));
        SendButtonShortcut.Foreground = t.OnAccentBrush;
        UpdateSendButtonState();

        StyleSecondaryButton(SendLaterButton, t);
        ApplyRemindButtonTheme(t);
        foreach (var btn in new[] { AttachButton, InlineImageButton, SnippetButton, AiWriteButton, DiscardButton })
        {
            StyleQuietButton(btn, t, t.Text2Brush);
        }
        SetToolbarButtonActive(AiWriteButton, IsAiWriterOpen, t);

        if (themeSwitchedWhileOpen && _model is not null && _draft is not null)
        {
            ApplyBodyThemeInPlace(t, prevTheme);
        }

        if (_draft is not null)
        {
            RefreshAttachmentStrip();
        }
        RefreshFormatToolbarState();
    }

    private GraphiteTheme ActiveTheme => _themeStore?.Active ?? GraphiteTheme.Dark;

    private void ApplyBodyThemeInPlace(GraphiteTheme newTheme, GraphiteTheme? prevTheme)
    {
        if (_model is null || _draft is null) return;
        _suppressSync = true;
        try
        {
            _bridge.ApplyTheme(BodyRichEditBox, _model.Core, newTheme, prevTheme);
        }
        finally
        {
            _suppressSync = false;
        }
    }

    private static void StyleBorderlessTextBox(TextBox box, GraphiteTheme t)
    {
        box.Background = t.TransparentBrush;
        box.Foreground = t.TextBrush;
        box.PlaceholderForeground = t.Text3Brush;
        box.Resources["TextControlBackground"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBackgroundPointerOver"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBackgroundFocused"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBorderBrush"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlForeground"] = new SolidColorBrush(t.Text);
        box.Resources["TextControlForegroundPointerOver"] = new SolidColorBrush(t.Text);
        box.Resources["TextControlForegroundFocused"] = new SolidColorBrush(t.Text);
    }

    private static void StyleBorderlessRichEditBox(RichEditBox box, GraphiteTheme t)
    {
        // Use opaque ReaderBrush matching unhighlighted run BackgroundColor so Light & Dark text is razor-sharp.
        box.Background = t.ReaderBrush;
        box.Foreground = t.TextBrush;
        box.SelectionHighlightColor = t.AccentBrush;
        box.SelectionHighlightColorWhenNotFocused = t.FocusFillBrush;
        box.Resources["TextControlBackground"] = new SolidColorBrush(t.Reader);
        box.Resources["TextControlBackgroundPointerOver"] = new SolidColorBrush(t.Reader);
        box.Resources["TextControlBackgroundFocused"] = new SolidColorBrush(t.Reader);
        box.Resources["TextControlBorderBrush"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(Colors.Transparent);
        box.Resources["TextControlForeground"] = new SolidColorBrush(t.Text);
        box.Resources["TextControlForegroundPointerOver"] = new SolidColorBrush(t.Text);
        box.Resources["TextControlForegroundFocused"] = new SolidColorBrush(t.Text);
        box.Resources["TextControlPlaceholderForeground"] = new SolidColorBrush(t.Text3);
        box.Resources["TextControlPlaceholderForegroundPointerOver"] = new SolidColorBrush(t.Text3);
        box.Resources["TextControlPlaceholderForegroundFocused"] = new SolidColorBrush(t.Text3);
    }

    private static void StyleQuietButton(Button btn, GraphiteTheme t, SolidColorBrush foreground)
    {
        btn.Background = t.TransparentBrush;
        btn.Foreground = foreground;
        btn.Resources["ButtonBackground"] = new SolidColorBrush(Colors.Transparent);
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.HoverFill);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonBorderBrush"] = new SolidColorBrush(Colors.Transparent);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Colors.Transparent);
        btn.Resources["ButtonForeground"] = new SolidColorBrush(foreground.Color);
        btn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.Text);
    }

    private static void StyleSecondaryButton(Button btn, GraphiteTheme t)
    {
        btn.Background = t.RaiseBrush;
        btn.BorderBrush = t.LineBrush;
        btn.Foreground = t.Text2Brush;
        btn.Resources["ButtonBackground"] = new SolidColorBrush(t.Raise);
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.HoverFill);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonBorderBrush"] = new SolidColorBrush(t.Line);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(t.Line);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(t.Line);
        btn.Resources["ButtonForeground"] = new SolidColorBrush(t.Text2);
        btn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.Text);
    }

    private static void StyleAiPrimaryButton(Button btn, GraphiteTheme t)
    {
        btn.Background = t.TextBrush;
        btn.BorderBrush = t.TextBrush;
        btn.Foreground = t.BgBrush;
        btn.Resources["ButtonBackground"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonForeground"] = new SolidColorBrush(t.Bg);
        btn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.Bg);
        btn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.Bg);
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
            ToChipInput.FocusInput();
            return;
        }

        BodyRichEditBox.Focus(FocusState.Programmatic);
        if (_model is not null)
        {
            _bridge.FocusAfterWritten(BodyRichEditBox, _model.Core, data.Body, data.AccountId);
        }
        RefreshFormatToolbarState();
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

        // Match macOS Compose.swift: only show the From row when > 1 sender is configured.
        FromRow.Visibility = _senders.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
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

        ApplyRemindButtonTheme(ActiveTheme);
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

    private void HideAllSuggestions()
    {
        ToChipInput.HideSuggestions();
        CcChipInput.HideSuggestions();
        BccChipInput.HideSuggestions();
    }

    private void CommitAllPendingRecipients()
    {
        _suppressSync = true;
        try
        {
            ToChipInput.CommitPendingInput();
            CcChipInput.CommitPendingInput();
            BccChipInput.CommitPendingInput();
        }
        finally
        {
            _suppressSync = false;
        }
    }

    // MARK: - Field Sync & Debounced Autosave

    private void SyncFieldsToDraft()
    {
        if (_draft is null || _model is null) return;
        string body = _bridge.SerializeBody(BodyRichEditBox, _model.Core, ActiveTheme);
        _draft = _draft with
        {
            To = ToChipInput.AddressesText,
            Cc = CcChipInput.AddressesText,
            Bcc = BccChipInput.AddressesText,
            Subject = SubjectBox.Text ?? "",
            Body = body,
        };
    }

    private void UpdateSendButtonState()
    {
        bool canSend = HasRecipient;
        SendButton.IsEnabled = canSend;
        SendButton.Opacity = canSend ? 1.0 : 0.45;
        ToolTipService.SetToolTip(SendButton, canSend ? "Send (Ctrl+Enter)" : "Add a recipient to send");
    }

    private void UpdateFormatBarVisibility()
    {
        FormatToolbar.Visibility = _showsFormatBar ? Visibility.Visible : Visibility.Collapsed;
        ShowFormatBarButton.Visibility = _showsFormatBar ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleFormatBar()
    {
        _showsFormatBar = !_showsFormatBar;
        UpdateFormatBarVisibility();
        if (_showsFormatBar)
        {
            UpdateFormatToolbarLayout(FormatToolbar.ActualWidth);
            RefreshFormatToolbarState();
        }
    }

    private void OnDraftEdited()
    {
        if (_suppressSync || _draft is null) return;
        SyncFieldsToDraft();
        UpdateSendButtonState();
        HideError();
        ScheduleAutosave();
        ScheduleImageSizeRefresh();
    }

    private bool ShouldPersistDraft() =>
        _draft is not null && (_draft.DraftId is not null || !ComposeHelpers.IsEmpty(_draft));

    private void ScheduleAutosave()
    {
        if (_autosaveTimer is null || _draft is null) return;
        _autosaveTimer.Stop();
        if (ShouldPersistDraft())
        {
            _autosaveTimer.Start();
        }
    }

    /// <summary>
    /// Synchronously flushes any active (or set-aside) compose draft before the window closes
    /// or another draft opens. Returns false with an error message if saving to the core failed.
    /// </summary>
    public bool FlushDraftBeforeClose(out string? error)
    {
        error = null;
        _autosaveTimer?.Stop();
        if (_model is null || _draft is null) return true;

        CommitAllPendingRecipients();
        SyncFieldsToDraft();
        if (!ShouldPersistDraft()) return true;

        return SaveDraftNow(showStatus: false, out error);
    }

    private void SaveDraftNow(bool showStatus) => SaveDraftNow(showStatus, out _);

    private bool SaveDraftNow(bool showStatus, out string? error)
    {
        error = null;
        if (_model is null || _draft is null) return true;
        if (!ShouldPersistDraft()) return true;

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
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            ShowError($"Couldn't save draft: {ex.Message}");
            return false;
        }
    }

    private void CloseInternal()
    {
        _autosaveTimer?.Stop();
        _imageSizeTimer?.Stop();
        _messageSizes = [];
        _fittingImageSize = null;
        ImageSizeBar.Visibility = Visibility.Collapsed;
        CloseAiWriter(focusBody: false);
        HideAllSuggestions();
        _draft = null;
        _scheduledAt = null;
        _scheduledLabel = null;
        _remindAt = null;
        _remindLabel = null;
        HideError();
        _resumeField = ResumeField.None;
        Visibility = Visibility.Collapsed;
        AsideChanged?.Invoke();
        _onClosed?.Invoke();
    }

    // MARK: - Send, Schedule, Remind, Discard

    private void SendMessage(long? sendAt, string? scheduleLabel)
    {
        if (_model is null || _draft is null) return;

        _autosaveTimer?.Stop();
        DisposeAiTask(cancel: true);
        CommitAllPendingRecipients();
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
            ShowError(ex.Message);
        }
    }

    private void DiscardCurrentDraft()
    {
        if (_model is null || _draft is null) return;

        _autosaveTimer?.Stop();
        CloseAiWriter(focusBody: false);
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

    // MARK: - WYSIWYG Formatting Toolbar & Link Dialog

    private void RunBodyFormat(Action<Core> action)
    {
        if (_model is null) return;
        BodyRichEditBox.Focus(FocusState.Programmatic);
        action(_model.Core);
        RefreshFormatToolbarState();
        OnDraftEdited();
    }

    private void RefreshFormatToolbarState()
    {
        var t = ActiveTheme;
        if (_model is null || !IsOpen)
        {
            FontButtonText.Text = "Default";
            SizeButtonText.Text = "Normal";
            ColorIndicatorBar.Background = t.LineBrush;
            HighlightIndicatorBar.Background = t.LineBrush;
            return;
        }

        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, t);

        FontButtonText.Text = ComposeHelpers.FormatFontName(snap.Font);
        SizeButtonText.Text = ComposeHelpers.FormatSizeName(snap.Size);

        SetToolbarButtonActive(BoldButton, snap.Bold, t);
        SetToolbarButtonActive(ItalicButton, snap.Italic, t);
        SetToolbarButtonActive(UnderlineButton, snap.Underline, t);
        SetToolbarButtonActive(StrikeButton, snap.Strike, t);
        SetToolbarButtonActive(AlignLeftButton, snap.Align == TextAlign.Left, t);
        SetToolbarButtonActive(AlignCenterButton, snap.Align == TextAlign.Center, t);
        SetToolbarButtonActive(AlignRightButton, snap.Align == TextAlign.Right, t);
        AlignMenuGlyph.Text = snap.Align switch
        {
            TextAlign.Center => "\uE8E3",
            TextAlign.Right => "\uE8E2",
            _ => "\uE8E4",
        };
        SetToolbarButtonActive(BulletButton, snap.LineKind == LineKind.Bullet, t);
        SetToolbarButtonActive(NumberedButton, snap.LineKind == LineKind.Number, t);
        SetToolbarButtonActive(QuoteButton, snap.LineKind == LineKind.Quote, t);
        SetToolbarButtonActive(LinkButton, snap.HasLink, t);

        var choices = _bridge.GetChoices(_model.Core);
        if (snap.Color is { } tc)
        {
            var match = choices.Colors.FirstOrDefault(c => c.Color == tc);
            ColorIndicatorBar.Background = match is not null
                ? new SolidColorBrush(RichBodyBridge.ParseHexColor(match.Hex, t.Text))
                : t.LineBrush;
        }
        else
        {
            ColorIndicatorBar.Background = t.LineBrush;
        }

        if (snap.Highlight is { } th)
        {
            var match = choices.Highlights.FirstOrDefault(h => h.Highlight == th);
            HighlightIndicatorBar.Background = match is not null
                ? new SolidColorBrush(RichBodyBridge.ParseHexColor(match.Hex, t.Line))
                : t.LineBrush;
        }
        else
        {
            HighlightIndicatorBar.Background = t.LineBrush;
        }
    }

    private void UpdateFormatToolbarLayout(double availableWidth)
    {
        if (availableWidth <= 0) return;

        // Tiers match apple/Jolta/FormatBar.swift progressive collapse:
        // 0: full bar (all groups, no overflow menu)
        // 1: align buttons collapse to AlignMenuButton; Extras move to overflow
        // 2: Font/Size & Align move to overflow
        // 3: minimal (B/I/U + TextColor + Lists visible; rest in overflow)
        int tier = availableWidth >= 700 ? 0
                 : availableWidth >= 560 ? 1
                 : availableWidth >= 400 ? 2
                 : 3;

        _formatBarTier = tier;

        bool showFont = tier <= 1;
        bool showStrike = tier <= 2;
        bool showHighlight = tier <= 2;
        bool showAlignFull = tier == 0;
        bool showAlignMenu = tier == 1;
        bool showIndents = tier <= 2;
        bool showExtras = tier == 0;
        bool showMore = tier > 0;

        FormatGroupFont.Visibility = showFont ? Visibility.Visible : Visibility.Collapsed;
        FormatDividerFont.Visibility = showFont ? Visibility.Visible : Visibility.Collapsed;
        StrikeButton.Visibility = showStrike ? Visibility.Visible : Visibility.Collapsed;
        HighlightButton.Visibility = showHighlight ? Visibility.Visible : Visibility.Collapsed;
        FormatDividerAlign.Visibility = (showAlignFull || showAlignMenu) ? Visibility.Visible : Visibility.Collapsed;
        FormatGroupAlign.Visibility = showAlignFull ? Visibility.Visible : Visibility.Collapsed;
        AlignMenuButton.Visibility = showAlignMenu ? Visibility.Visible : Visibility.Collapsed;
        FormatDividerIndents.Visibility = showIndents ? Visibility.Visible : Visibility.Collapsed;
        FormatGroupIndents.Visibility = showIndents ? Visibility.Visible : Visibility.Collapsed;
        FormatDividerExtras.Visibility = showExtras ? Visibility.Visible : Visibility.Collapsed;
        FormatGroupExtras.Visibility = showExtras ? Visibility.Visible : Visibility.Collapsed;
        FormatDividerMore.Visibility = showMore ? Visibility.Visible : Visibility.Collapsed;
        FormatMoreButton.Visibility = showMore ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetToolbarButtonActive(Button btn, bool active, GraphiteTheme t)
    {
        btn.Background = active ? t.FocusFillBrush : t.TransparentBrush;
        btn.Foreground = active ? t.TextBrush : t.Text2Brush;
        btn.Resources["ButtonBackground"] = new SolidColorBrush(active ? t.FocusFill : Colors.Transparent);
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(active ? t.FocusFill : t.HoverFill);
        btn.Resources["ButtonForeground"] = new SolidColorBrush(active ? t.Text : t.Text2);
    }

    private void PopulateFontMenuItems(IList<MenuFlyoutItemBase> items, TextFont? activeFont)
    {
        foreach (var font in OrderedFonts)
        {
            var captured = font;
            var item = new ToggleMenuFlyoutItem
            {
                Text = ComposeHelpers.FormatFontName(captured),
                IsChecked = activeFont == captured,
            };
            item.Click += (_, _) => RunBodyFormat(c => _bridge.SetFont(BodyRichEditBox, c, captured));
            items.Add(item);
        }
    }

    private void PopulateSizeMenuItems(IList<MenuFlyoutItemBase> items, TextSize? activeSize)
    {
        foreach (var size in OrderedSizes)
        {
            var captured = size;
            var item = new ToggleMenuFlyoutItem
            {
                Text = ComposeHelpers.FormatSizeName(captured),
                IsChecked = activeSize == captured,
            };
            item.Click += (_, _) => RunBodyFormat(c => _bridge.SetSize(BodyRichEditBox, c, captured));
            items.Add(item);
        }
    }

    private void PopulateAlignMenuItems(IList<MenuFlyoutItemBase> items, TextAlign activeAlign)
    {
        (string Title, TextAlign Value)[] options =
        [
            ("Align Left", TextAlign.Left),
            ("Center", TextAlign.Center),
            ("Align Right", TextAlign.Right),
        ];

        foreach (var (title, align) in options)
        {
            var captured = align;
            var item = new ToggleMenuFlyoutItem
            {
                Text = title,
                IsChecked = activeAlign == captured,
            };
            item.Click += (_, _) => RunBodyFormat(c => _bridge.SetAlign(BodyRichEditBox, c, captured));
            items.Add(item);
        }
    }

    // MARK: - Inline Image Size Bar (Core.MessageSizes)

    private void ScheduleImageSizeRefresh()
    {
        if (_imageSizeTimer is null || _model is null || _draft is null || !IsOpen) return;
        if (!_bridge.HasInlineImages)
        {
            _imageSizeTimer.Stop();
            if (_messageSizes.Length > 0)
            {
                _messageSizes = [];
                _fittingImageSize = null;
                RefreshImageSizeBarUi();
            }
            return;
        }
        _imageSizeTimer.Stop();
        _imageSizeTimer.Start();
    }

    private void RunImageSizeLookup()
    {
        if (_model is null || _draft is null || !IsOpen) return;
        var core = _model.Core;
        var snapshot = _draft;
        int seq = Interlocked.Increment(ref _imageSizeLookupSeq);

        _ = Task.Run(() =>
        {
            MessageSize[] measured;
            try
            {
                measured = core.MessageSizes(snapshot);
            }
            catch
            {
                measured = [];
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_unloaded || seq != _imageSizeLookupSeq || _draft is null) return;
                _messageSizes = measured;
                RefreshImageSizeBarUi();
            });
        });
    }

    private void RefreshImageSizeBarUi()
    {
        if (_draft is null || _messageSizes.Length == 0)
        {
            _fittingImageSize = null;
            ImageSizeBar.Visibility = Visibility.Collapsed;
            return;
        }

        var chosen = _messageSizes.FirstOrDefault(m => m.Size == _draft.ImageSize) ?? _messageSizes[^1];
        ImageSizeTotalText.Text = $"Message size {ComposeHelpers.FormatByteSize(chosen.Bytes)}";
        ImageSizePickerText.Text = $"Image size: {ComposeHelpers.FormatImageSizeName(chosen.Size)}";

        if (!chosen.Fits)
        {
            var fitting = _messageSizes.LastOrDefault(m => m.Fits);
            _fittingImageSize = fitting?.Size;
            ImageSizeWarningText.Text = fitting is null
                ? "Over Microsoft 365's usual 35 MB limit, even at Small"
                : "Over Microsoft 365's usual 35 MB limit";
            ImageSizeWarningText.Visibility = Visibility.Visible;

            if (fitting is not null)
            {
                ImageSizeUseFittingButton.Content = $"Use {ComposeHelpers.FormatImageSizeName(fitting.Size)}";
                ImageSizeUseFittingButton.Visibility = Visibility.Visible;
            }
            else
            {
                ImageSizeUseFittingButton.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _fittingImageSize = null;
            ImageSizeWarningText.Visibility = Visibility.Collapsed;
            ImageSizeUseFittingButton.Visibility = Visibility.Collapsed;
        }

        ImageSizeBar.Visibility = Visibility.Visible;
    }

    private void ChooseImageSize(ImageSizeChoice size)
    {
        if (_draft is null) return;
        _draft = _draft with { ImageSize = size };
        RefreshImageSizeBarUi();
        ScheduleAutosave();
    }

    private async Task ShowLinkDialogAsync()
    {
        if (_model is null || XamlRoot is null || _isDialogOpen) return;

        var t = ActiveTheme;
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, t);
        string selectedText = _bridge.GetSelectedVisibleText(BodyRichEditBox);
        string initialUrl = snap.LinkUrl ?? "";
        if (string.IsNullOrEmpty(initialUrl) &&
            (selectedText.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             selectedText.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            initialUrl = selectedText;
        }

        var urlBox = new TextBox
        {
            Header = "Address",
            PlaceholderText = "https://example.com",
            Text = initialUrl,
            FontSize = 13,
        };
        var textBox = new TextBox
        {
            Header = "Text to display (optional)",
            PlaceholderText = "Link label",
            Text = selectedText,
            FontSize = 13,
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(urlBox);
        panel.Children.Add(textBox);

        var dialog = new ContentDialog
        {
            Title = snap.HasLink ? "Edit Link" : "Insert Link",
            Content = panel,
            PrimaryButtonText = snap.HasLink ? "Update" : "Insert",
            SecondaryButtonText = snap.HasLink ? "Remove" : "",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light,
        };

        _isDialogOpen = true;
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (result == ContentDialogResult.Primary)
        {
            string url = (urlBox.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(url))
            {
                _bridge.ApplyLink(BodyRichEditBox, url, textBox.Text, t);
                OnDraftEdited();
            }
        }
        else if (result == ContentDialogResult.Secondary && snap.HasLink)
        {
            _bridge.RemoveLinkAtSelection(BodyRichEditBox, t);
            OnDraftEdited();
        }

        BodyRichEditBox.Focus(FocusState.Programmatic);
        RefreshFormatToolbarState();
    }

    private void PopulateColorSwatches()
    {
        ColorSwatchesPanel.Children.Clear();
        if (_model is null) return;
        var t = ActiveTheme;
        var choices = _bridge.GetChoices(_model.Core);
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, t);

        ColorSwatchesPanel.Children.Add(BuildSwatchButton(
            label: "None",
            fill: null,
            selected: snap.Color is null,
            theme: t,
            onPick: () =>
            {
                ColorFlyout.Hide();
                RunBodyFormat(core => _bridge.SetTextColor(BodyRichEditBox, core, null, ActiveTheme));
            }));

        foreach (var choice in choices.Colors)
        {
            var captured = choice.Color;
            ColorSwatchesPanel.Children.Add(BuildSwatchButton(
                label: ComposeHelpers.FormatColorName(captured),
                fill: RichBodyBridge.ParseHexColor(choice.Hex, t.Text),
                selected: snap.Color == captured,
                theme: t,
                onPick: () =>
                {
                    ColorFlyout.Hide();
                    RunBodyFormat(core => _bridge.SetTextColor(BodyRichEditBox, core, captured, ActiveTheme));
                }));
        }
    }

    private void PopulateHighlightSwatches()
    {
        HighlightSwatchesPanel.Children.Clear();
        if (_model is null) return;
        var t = ActiveTheme;
        var choices = _bridge.GetChoices(_model.Core);
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, t);

        HighlightSwatchesPanel.Children.Add(BuildSwatchButton(
            label: "None",
            fill: null,
            selected: snap.Highlight is null,
            theme: t,
            onPick: () =>
            {
                HighlightFlyout.Hide();
                RunBodyFormat(core => _bridge.SetHighlight(BodyRichEditBox, core, null, ActiveTheme));
            }));

        foreach (var choice in choices.Highlights)
        {
            var captured = choice.Highlight;
            HighlightSwatchesPanel.Children.Add(BuildSwatchButton(
                label: ComposeHelpers.FormatHighlightName(captured),
                fill: RichBodyBridge.ParseHexColor(choice.Hex, t.Line),
                selected: snap.Highlight == captured,
                theme: t,
                onPick: () =>
                {
                    HighlightFlyout.Hide();
                    RunBodyFormat(core => _bridge.SetHighlight(BodyRichEditBox, core, captured, ActiveTheme));
                }));
        }
    }

    private static Button BuildSwatchButton(string label, Color? fill, bool selected, GraphiteTheme theme, Action onPick)
    {
        var dot = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = fill is { } c ? new SolidColorBrush(c) : theme.ReaderBrush,
            BorderBrush = selected ? theme.TextBrush : theme.LineBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
        };
        if (fill is null)
        {
            dot.Child = new TextBlock
            {
                Text = "×",
                FontSize = 10,
                Foreground = theme.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var btn = new Button
        {
            Content = dot,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(0),
            Background = theme.TransparentBrush,
            IsTabStop = false,
            AllowFocusOnInteraction = false,
        };
        ToolTipService.SetToolTip(btn, label);
        btn.Click += (_, _) => onPick();
        return btn;
    }

    // MARK: - Snippets, Inline Images (Paste / Drop / Pick) & Attachments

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

        _bridge.InsertBodyAtSelection(BodyRichEditBox, _model.Core, expanded, ActiveTheme);
        OnDraftEdited();
        BodyRichEditBox.Focus(FocusState.Programmatic);
        RefreshFormatToolbarState();
    }

    private async Task PickAndInsertInlineImageAsync()
    {
        if (_model is null || _draft is null || _getWindowHandle is null) return;

        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail,
            };
            foreach (string ext in new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, _getWindowHandle());

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0 || _draft is null) return;

            foreach (var file in files)
            {
                await _bridge.InsertImageFileAsync(BodyRichEditBox, file);
            }

            OnDraftEdited();
            BodyRichEditBox.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't insert image: {ex.Message}");
        }
    }

    private async Task HandleClipboardBitmapAsync(DataPackageView data)
    {
        try
        {
            var bitmapRef = await data.GetBitmapAsync();
            if (bitmapRef is null) return;
            await _bridge.InsertClipboardBitmapAsync(BodyRichEditBox, bitmapRef, "Pasted image.png");
            OnDraftEdited();
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't paste image: {ex.Message}");
        }
    }

    private async Task HandleClipboardBitmapOrTextAsync(DataPackageView data)
    {
        try
        {
            string text = (await data.GetTextAsync() ?? "").Trim();
            bool justALink = !string.IsNullOrEmpty(text) &&
                             !text.Any(char.IsWhiteSpace) &&
                             (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              text.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(text) || justALink)
            {
                await HandleClipboardBitmapAsync(data);
                return;
            }

            // Paste clean plain text when clipboard carries both text and a screenshot preview (e.g. spreadsheets).
            var sel = BodyRichEditBox.Document.Selection;
            sel.SetText(TextSetOptions.None, ComposeHelpers.NormalizeLineEndings(text));
            int end = sel.EndPosition;
            sel.SetRange(end, end);
            OnDraftEdited();
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't paste clipboard content: {ex.Message}");
        }
    }

    private async Task HandleStorageItemsAsync(DataPackageView data)
    {
        if (_draft is null) return;
        try
        {
            var items = await data.GetStorageItemsAsync();
            if (items is null || items.Count == 0) return;

            var attachList = new List<StorageFile>();
            bool insertedInline = false;

            foreach (var item in items)
            {
                if (item is not StorageFile file) continue;
                if (ComposeHelpers.IsImageExtension(file.Name))
                {
                    await _bridge.InsertImageFileAsync(BodyRichEditBox, file);
                    insertedInline = true;
                }
                else
                {
                    attachList.Add(file);
                }
            }

            if (attachList.Count > 0)
            {
                AddStorageFileAttachments(attachList);
            }

            if (insertedInline)
            {
                OnDraftEdited();
            }
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't insert dropped files: {ex.Message}");
        }
    }

    private void AddStorageFileAttachments(IEnumerable<StorageFile> files)
    {
        if (_draft is null) return;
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
            ScheduleImageSizeRefresh();
        }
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

            AddStorageFileAttachments(files);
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
        ScheduleImageSizeRefresh();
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
        var t = ActiveTheme;
        var missingPaths = new List<string>();

        for (int i = 0; i < _draft.Attachments.Length; i++)
        {
            var file = _draft.Attachments[i];
            int capturedIndex = i;

            var chipGrid = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 9,
                VerticalAlignment = VerticalAlignment.Center,
            };

            chipGrid.Children.Add(BuildAttachmentFileIcon(file, t));

            var metaStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            metaStack.Children.Add(new TextBlock
            {
                Text = file.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = t.TextBrush,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (_attachmentSizes.TryGetValue(file.Path, out string? sizeLabel) && !string.IsNullOrEmpty(sizeLabel))
            {
                metaStack.Children.Add(new TextBlock
                {
                    Text = sizeLabel,
                    FontSize = 11.5,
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
                FontSize = 12,
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0),
                IsTabStop = false,
                AllowFocusOnInteraction = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            StyleQuietButton(removeBtn, t, t.Text3Brush);
            ToolTipService.SetToolTip(removeBtn, $"Remove {file.Name}");
            removeBtn.Click += (_, _) => RemoveAttachmentAt(capturedIndex);
            chipGrid.Children.Add(removeBtn);

            var chip = new Border
            {
                Child = chipGrid,
                Height = 40,
                Background = t.ReaderBrush,
                BorderBrush = t.Line2Brush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(9, 0, 8, 0),
            };
            ToolTipService.SetToolTip(chip, file.Path);
            AttachmentChipsPanel.Children.Add(chip);
        }

        if (missingPaths.Count > 0)
        {
            LoadAttachmentSizesAsync(missingPaths);
        }
    }

    /// <summary>
    /// Renders the 20×24 folded-page file icon driven by <see cref="Core.FileIconSvg"/> so format
    /// families, band colors, and short labels match macOS and the reader HTML identically.
    /// </summary>
    private UIElement BuildAttachmentFileIcon(ComposeFile file, GraphiteTheme t)
    {
        string svg = "";
        if (_model is not null)
        {
            try
            {
                svg = _model.Core.FileIconSvg(file.Name, file.MimeType, ComposeHelpers.ToCssHex(t.Text3));
            }
            catch { }
        }

        var (bandHex, label) = ComposeHelpers.ParseFileIconSvgMetadata(svg);

        var canvas = new Canvas
        {
            Width = 20,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };

        // Page outline matching crates/core/src/file_icon.rs (20x24 viewBox)
        var pageGeom = new PathGeometry();
        var outer = new PathFigure { StartPoint = new Point(4, 1.5), IsClosed = true };
        outer.Segments.Add(new LineSegment { Point = new Point(12.5, 1.5) });
        outer.Segments.Add(new LineSegment { Point = new Point(17.5, 6.5) });
        outer.Segments.Add(new LineSegment { Point = new Point(17.5, 21) });
        outer.Segments.Add(new ArcSegment
        {
            Point = new Point(16, 22.5),
            Size = new Size(1.5, 1.5),
            SweepDirection = SweepDirection.Clockwise,
        });
        outer.Segments.Add(new LineSegment { Point = new Point(4, 22.5) });
        outer.Segments.Add(new ArcSegment
        {
            Point = new Point(2.5, 21),
            Size = new Size(1.5, 1.5),
            SweepDirection = SweepDirection.Clockwise,
        });
        outer.Segments.Add(new LineSegment { Point = new Point(2.5, 3) });
        outer.Segments.Add(new ArcSegment
        {
            Point = new Point(4, 1.5),
            Size = new Size(1.5, 1.5),
            SweepDirection = SweepDirection.Clockwise,
        });
        pageGeom.Figures.Add(outer);

        var fold = new PathFigure { StartPoint = new Point(12.5, 1.5), IsClosed = false };
        fold.Segments.Add(new LineSegment { Point = new Point(12.5, 6.5) });
        fold.Segments.Add(new LineSegment { Point = new Point(17.5, 6.5) });
        pageGeom.Figures.Add(fold);

        canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = pageGeom,
            Stroke = t.Text3Brush,
            StrokeThickness = 1.2,
            StrokeLineJoin = PenLineJoin.Round,
        });

        double labelFontSize = label.Length switch
        {
            <= 3 => 6.0,
            4 => 5.0,
            _ => 4.3,
        };

        if (!string.IsNullOrEmpty(bandHex))
        {
            var bandColor = RichBodyBridge.ParseHexColor(bandHex, t.Line);
            var band = new Border
            {
                Width = 17,
                Height = 8.5,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(bandColor),
            };
            if (!string.IsNullOrEmpty(label))
            {
                band.Child = new TextBlock
                {
                    Text = label,
                    FontSize = labelFontSize,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x12, 0x12, 0x14)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }
            Canvas.SetLeft(band, 1.5);
            Canvas.SetTop(band, 11.5);
            canvas.Children.Add(band);
        }
        else if (!string.IsNullOrEmpty(label))
        {
            var tag = new Border
            {
                Width = 17,
                Height = 8.5,
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = labelFontSize,
                    FontWeight = FontWeights.Bold,
                    Foreground = t.Text3Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Canvas.SetLeft(tag, 1.5);
            Canvas.SetTop(tag, 11.5);
            canvas.Children.Add(tag);
        }

        return canvas;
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
        if (_model is null || XamlRoot is null || _isDialogOpen) return;
        var t = ActiveTheme;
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

        _isDialogOpen = true;
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }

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
        var t = ActiveTheme;
        string updatedBody = _bridge.SerializeBody(BodyRichEditBox, _model.Core, t);

        if (oldAccount != chosen.AccountId)
        {
            try
            {
                updatedBody = ComposeHelpers.NormalizeLineEndings(
                    _model.Core.SwapSignature(updatedBody, oldAccount, chosen.AccountId));
            }
            catch { }

            int caret = BodyRichEditBox.Document.Selection.StartPosition;
            _suppressSync = true;
            try
            {
                _bridge.LoadBody(BodyRichEditBox, _model.Core, updatedBody, t);
                BodyRichEditBox.Document.Selection.SetRange(caret, caret);
            }
            finally
            {
                _suppressSync = false;
            }
        }

        _draft = _draft with
        {
            AccountId = chosen.AccountId,
            From = chosen.Alias,
            Body = updatedBody,
        };
        HideError();
        ScheduleAutosave();
        ScheduleImageSizeRefresh();
    }

    private void OnShowCcBccClick(object sender, RoutedEventArgs e)
    {
        _showCcBcc = true;
        UpdateCcBccVisibility();
        CcChipInput.FocusInput();
    }

    private void OnSubjectTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSync) return;
        OnDraftEdited();
        UpdateHeaderTitle();
    }

    private void OnSubjectPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Tab && !KeyRouter.IsKeyDown(VirtualKey.Shift) && !KeyRouter.IsKeyDown(VirtualKey.Control))
        {
            e.Handled = true;
            BodyRichEditBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnSubjectGotFocus(object sender, RoutedEventArgs e)
    {
        SubjectRow.BorderBrush = ActiveTheme.AccentBrush;
    }

    private void OnSubjectLostFocus(object sender, RoutedEventArgs e)
    {
        SubjectRow.BorderBrush = ActiveTheme.Line2Brush;
    }

    private void OnBodyTextChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSync) return;
        // Editing a finished AI draft keeps it and dismisses the writer bar, matching macOS.
        if (_aiState == AiWriterState.Done)
        {
            CloseAiWriter(focusBody: false);
        }
        OnDraftEdited();
        RefreshFormatToolbarState();
    }

    private void OnBodySelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSync) return;
        RefreshFormatToolbarState();
    }

    private void OnBodyPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_model is null) return;
        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);
        if (ctrl || alt) return;

        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        if (e.Key is VirtualKey.Enter or VirtualKey.Tab or VirtualKey.Back)
        {
            if (_bridge.HandleListKey(BodyRichEditBox, _model.Core, e.Key, shift, ActiveTheme))
            {
                e.Handled = true;
                RefreshFormatToolbarState();
                OnDraftEdited();
            }
        }
    }

    private void OnBodyPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.StorageItems))
            {
                e.Handled = true;
                _ = HandleStorageItemsAsync(content);
                return;
            }

            if (content.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled = true;
                if (!content.Contains(StandardDataFormats.Text))
                {
                    _ = HandleClipboardBitmapAsync(content);
                }
                else
                {
                    _ = HandleClipboardBitmapOrTextAsync(content);
                }
            }
        }
        catch { }
    }

    private void OnComposeDragOver(object sender, DragEventArgs e)
    {
        if (!IsOpen) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Bitmap))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Insert image or attach file";
            e.DragUIOverride.IsCaptionVisible = true;
            e.Handled = true;
        }
    }

    private void OnComposeDrop(object sender, DragEventArgs e)
    {
        if (!IsOpen) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.Handled = true;
            _ = HandleStorageItemsAsync(e.DataView);
        }
        else if (e.DataView.Contains(StandardDataFormats.Bitmap))
        {
            e.Handled = true;
            _ = HandleClipboardBitmapAsync(e.DataView);
        }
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

    private void OnSetAsideClick(object sender, RoutedEventArgs e) => SetAside();
    private void OnShowFormatBarClick(object sender, RoutedEventArgs e)
    {
        _showsFormatBar = true;
        UpdateFormatBarVisibility();
        UpdateFormatToolbarLayout(FormatToolbar.ActualWidth);
        RefreshFormatToolbarState();
    }
    private void OnHideFormatBarClick(object sender, RoutedEventArgs e)
    {
        _showsFormatBar = false;
        UpdateFormatBarVisibility();
    }
    private void OnFormatToolbarSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateFormatToolbarLayout(e.NewSize.Width);

    private void OnBoldClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleBold(BodyRichEditBox, c));
    private void OnItalicClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleItalic(BodyRichEditBox, c));
    private void OnUnderlineClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleUnderline(BodyRichEditBox, c));
    private void OnStrikeClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleStrike(BodyRichEditBox, c));
    private void OnAlignLeftClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.SetAlign(BodyRichEditBox, c, TextAlign.Left));
    private void OnAlignCenterClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.SetAlign(BodyRichEditBox, c, TextAlign.Center));
    private void OnAlignRightClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.SetAlign(BodyRichEditBox, c, TextAlign.Right));
    private void OnOutdentClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.IndentSelection(BodyRichEditBox, c, -1, ActiveTheme));
    private void OnIndentClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.IndentSelection(BodyRichEditBox, c, 1, ActiveTheme));
    private void OnLinkClick(object sender, RoutedEventArgs e) => _ = ShowLinkDialogAsync();
    private void OnBulletListClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleBlock(BodyRichEditBox, c, LineKind.Bullet, ActiveTheme));
    private void OnNumberedListClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleBlock(BodyRichEditBox, c, LineKind.Number, ActiveTheme));
    private void OnQuoteClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ToggleBlock(BodyRichEditBox, c, LineKind.Quote, ActiveTheme));
    private void OnClearFormatClick(object sender, RoutedEventArgs e) => RunBodyFormat(c => _bridge.ClearFormatting(BodyRichEditBox, c, ActiveTheme));
    private void OnInsertInlineImageClick(object sender, RoutedEventArgs e) => _ = PickAndInsertInlineImageAsync();

    private void OnFontFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        FontMenuFlyout.Items.Clear();
        if (_model is null) return;
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, ActiveTheme);
        PopulateFontMenuItems(FontMenuFlyout.Items, snap.Font);
    }

    private void OnSizeFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        SizeMenuFlyout.Items.Clear();
        if (_model is null) return;
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, ActiveTheme);
        PopulateSizeMenuItems(SizeMenuFlyout.Items, snap.Size);
    }

    private void OnAlignFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        AlignMenuFlyout.Items.Clear();
        if (_model is null) return;
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, ActiveTheme);
        PopulateAlignMenuItems(AlignMenuFlyout.Items, snap.Align);
    }

    private void OnFormatMoreFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        FormatMoreFlyout.Items.Clear();
        if (_model is null) return;

        var t = ActiveTheme;
        var choices = _bridge.GetChoices(_model.Core);
        var snap = _bridge.ReadFormatSnapshot(BodyRichEditBox, _model.Core, t);

        bool hasFont = _formatBarTier <= 1;
        bool hasStrike = _formatBarTier <= 2;
        bool hasHighlight = _formatBarTier <= 2;
        bool hasAlign = _formatBarTier <= 1;
        bool hasIndents = _formatBarTier <= 2;

        if (!hasFont)
        {
            var fontSub = new MenuFlyoutSubItem { Text = "Font" };
            PopulateFontMenuItems(fontSub.Items, snap.Font);
            FormatMoreFlyout.Items.Add(fontSub);

            var sizeSub = new MenuFlyoutSubItem { Text = "Size" };
            PopulateSizeMenuItems(sizeSub.Items, snap.Size);
            FormatMoreFlyout.Items.Add(sizeSub);
        }

        if (!hasStrike)
        {
            var strikeItem = new ToggleMenuFlyoutItem { Text = "Strikethrough", IsChecked = snap.Strike };
            strikeItem.Click += (_, _) => RunBodyFormat(c => _bridge.ToggleStrike(BodyRichEditBox, c));
            FormatMoreFlyout.Items.Add(strikeItem);
        }

        if (!hasHighlight)
        {
            var hlSub = new MenuFlyoutSubItem { Text = "Highlight" };
            var noneItem = new ToggleMenuFlyoutItem { Text = "None", IsChecked = snap.Highlight is null };
            noneItem.Click += (_, _) => RunBodyFormat(c => _bridge.SetHighlight(BodyRichEditBox, c, null, ActiveTheme));
            hlSub.Items.Add(noneItem);

            foreach (var choice in choices.Highlights)
            {
                var captured = choice.Highlight;
                var hItem = new ToggleMenuFlyoutItem
                {
                    Text = ComposeHelpers.FormatHighlightName(captured),
                    IsChecked = snap.Highlight == captured,
                };
                hItem.Click += (_, _) => RunBodyFormat(c => _bridge.SetHighlight(BodyRichEditBox, c, captured, ActiveTheme));
                hlSub.Items.Add(hItem);
            }
            FormatMoreFlyout.Items.Add(hlSub);
        }

        if (!hasAlign)
        {
            var alignSub = new MenuFlyoutSubItem { Text = "Alignment" };
            PopulateAlignMenuItems(alignSub.Items, snap.Align);
            FormatMoreFlyout.Items.Add(alignSub);
        }

        if (!hasIndents)
        {
            var outdentItem = new MenuFlyoutItem { Text = "Decrease Indentation" };
            outdentItem.Click += (_, _) => RunBodyFormat(c => _bridge.IndentSelection(BodyRichEditBox, c, -1, ActiveTheme));
            FormatMoreFlyout.Items.Add(outdentItem);

            var indentItem = new MenuFlyoutItem { Text = "Increase Indentation" };
            indentItem.Click += (_, _) => RunBodyFormat(c => _bridge.IndentSelection(BodyRichEditBox, c, 1, ActiveTheme));
            FormatMoreFlyout.Items.Add(indentItem);
        }

        if (FormatMoreFlyout.Items.Count > 0)
        {
            FormatMoreFlyout.Items.Add(new MenuFlyoutSeparator());
        }

        var quoteItem = new ToggleMenuFlyoutItem { Text = "Quote", IsChecked = snap.LineKind == LineKind.Quote };
        quoteItem.Click += (_, _) => RunBodyFormat(c => _bridge.ToggleBlock(BodyRichEditBox, c, LineKind.Quote, ActiveTheme));
        FormatMoreFlyout.Items.Add(quoteItem);

        var linkItem = new MenuFlyoutItem { Text = snap.HasLink ? "Edit Link…" : "Add Link…" };
        linkItem.Click += (_, _) => _ = ShowLinkDialogAsync();
        FormatMoreFlyout.Items.Add(linkItem);

        var clearItem = new MenuFlyoutItem { Text = "Clear Formatting" };
        clearItem.Click += (_, _) => RunBodyFormat(c => _bridge.ClearFormatting(BodyRichEditBox, c, ActiveTheme));
        FormatMoreFlyout.Items.Add(clearItem);
    }

    private void OnImageSizeFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        ImageSizeFlyout.Items.Clear();
        if (_draft is null || _messageSizes.Length == 0) return;

        foreach (var option in _messageSizes)
        {
            var captured = option.Size;
            var item = new ToggleMenuFlyoutItem
            {
                Text = ComposeHelpers.FormatImageSizeOptionLabel(option),
                IsChecked = _draft.ImageSize == captured,
            };
            item.Click += (_, _) => ChooseImageSize(captured);
            ImageSizeFlyout.Items.Add(item);
        }
    }

    private void OnUseFittingImageSizeClick(object sender, RoutedEventArgs e)
    {
        if (_fittingImageSize is { } size)
        {
            ChooseImageSize(size);
        }
    }

    private void OnColorFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        PopulateColorSwatches();
    }

    private void OnHighlightFlyoutOpening(object? sender, object e)
    {
        _openFlyoutCount++;
        PopulateHighlightSwatches();
    }

    private void OnAttachClick(object sender, RoutedEventArgs e) => _ = AttachFilesAsync();
    private void OnDismissErrorClick(object sender, RoutedEventArgs e) => HideError();
    private void OnSendClick(object sender, RoutedEventArgs e) => SendMessage(sendAt: null, scheduleLabel: null);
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

    // MARK: - Inline Write with AI (Ctrl+J)

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _unloaded = true;
        _autosaveTimer?.Stop();
        _imageSizeTimer?.Stop();
        DisposeAiTask(cancel: true);
    }

    private void TriggerWriteWithAi()
    {
        if (_model is null || _draft is null || !IsOpen) return;

        if (_aiState == AiWriterState.Closed)
        {
            AiSettingsInfo? settings = TryReadAiSettings();
            _aiOriginalBody = null;
            _aiLastBody = null;
            _aiLastInstruction = null;
            _aiErrorMessage = "";
            _aiModelLabel = settings is not null && !string.IsNullOrWhiteSpace(settings.Label) ? settings.Label : "AI";
            AiPromptBox.Text = "";
            AiPromptBox.PlaceholderText = _draft.ReplyingTo is not null
                ? "What should the reply say? Rough notes are fine, or leave blank."
                : "Say what the message should say, or leave blank to polish your notes…";
            _aiState = settings?.Provider is null ? AiWriterState.NotSetUp : AiWriterState.Asking;
            UpdateAiWriterUi();
            FocusAiPromptBox();
            return;
        }

        if (_aiState == AiWriterState.NotSetUp)
        {
            AiSettingsInfo? settings = TryReadAiSettings();
            if (settings?.Provider is not null)
            {
                _aiModelLabel = string.IsNullOrWhiteSpace(settings.Label) ? "AI" : settings.Label;
                _aiState = AiWriterState.Asking;
                UpdateAiWriterUi();
            }
            FocusAiPromptBox();
            return;
        }

        if (_aiState == AiWriterState.Asking)
        {
            FocusAiPromptBox();
            return;
        }

        // Ctrl+J while Done / Failed / Working rewrites from the same instruction.
        StartAiDraft();
    }

    private void StartAiDraft()
    {
        if (_model is null || _draft is null || !IsOpen) return;

        AiSettingsInfo? settings = TryReadAiSettings();
        if (settings?.Provider is null)
        {
            DisposeAiTask(cancel: true);
            _aiState = AiWriterState.NotSetUp;
            _aiErrorMessage = "";
            UpdateAiWriterUi();
            return;
        }

        DisposeAiTask(cancel: true);
        long runId = ++_aiRunId;

        CommitAllPendingRecipients();
        SyncFieldsToDraft();

        string baseBody = _aiOriginalBody ?? _draft.Body;
        _aiOriginalBody = baseBody;

        var request = _draft with { Body = baseBody };
        string instruction = AiPromptBox.Text ?? "";
        _aiLastInstruction = instruction;
        _aiModelLabel = string.IsNullOrWhiteSpace(settings.Label) ? "AI" : settings.Label;
        _aiPhase = AiPhase.Starting;
        _aiErrorMessage = "";
        _aiState = AiWriterState.Working;
        UpdateAiWriterUi();

        var core = _model.Core;
        long? accountId = request.AccountId;

        var listener = new ComposeAiListener(
            DispatcherQueue,
            onPhase: phase =>
            {
                if (_unloaded || runId != _aiRunId || _aiState != AiWriterState.Working || _aiTask is null || !IsOpen) return;
                _aiPhase = phase;
                UpdateAiWriterUi();
            },
            onText: text =>
            {
                if (_unloaded || runId != _aiRunId || _aiState != AiWriterState.Working || _aiTask is null || !IsOpen) return;
                _aiPhase = AiPhase.Writing;
                ApplyAiWrittenText(core, baseBody, accountId, text);
                UpdateAiWriterUi();
            },
            onFinish: outcome =>
            {
                if (_unloaded || runId != _aiRunId || !IsOpen) return;
                FinishAiDraft(core, baseBody, accountId, outcome);
            });

        try
        {
            _aiTask = core.DraftMessage(request, instruction, listener);
        }
        catch (Exception ex)
        {
            _aiTask = null;
            _aiErrorMessage = ex.Message;
            _aiState = AiWriterState.Failed;
            UpdateAiWriterUi();
        }
    }

    private void FinishAiDraft(Core core, string baseBody, long? accountId, AiOutcome outcome)
    {
        DisposeAiTask(cancel: false);

        switch (outcome)
        {
            case AiOutcome.Done done:
                ApplyAiWrittenText(core, baseBody, accountId, done.Text);
                if (!string.IsNullOrWhiteSpace(done.Model))
                {
                    _aiModelLabel = done.Model;
                }
                _aiErrorMessage = "";
                _aiState = AiWriterState.Done;
                ScheduleAutosave();
                break;

            case AiOutcome.NotSetUp:
                _aiState = AiWriterState.NotSetUp;
                break;

            case AiOutcome.Cancelled:
                _aiState = _aiLastBody is null ? AiWriterState.Asking : AiWriterState.Done;
                break;

            case AiOutcome.NotNeeded:
                _aiState = AiWriterState.Asking;
                break;

            case AiOutcome.Failed failed:
                _aiErrorMessage = failed.Message;
                _aiState = AiWriterState.Failed;
                break;
        }

        UpdateAiWriterUi();
    }

    private void ApplyAiWrittenText(Core core, string baseBody, long? accountId, string text)
    {
        if (_draft is null) return;
        string updated;
        try
        {
            updated = ComposeHelpers.NormalizeLineEndings(core.WithWritten(baseBody, accountId, text));
        }
        catch
        {
            return;
        }

        _aiLastBody = updated;
        _draft = _draft with { Body = updated };

        _suppressSync = true;
        try
        {
            _bridge.LoadBody(BodyRichEditBox, core, updated, ActiveTheme);
            _bridge.FocusAfterWritten(BodyRichEditBox, core, updated, accountId);
        }
        finally
        {
            _suppressSync = false;
        }
        RefreshFormatToolbarState();
    }

    private void StopAiDraft()
    {
        _aiRunId++;
        DisposeAiTask(cancel: true);
        if (_aiState == AiWriterState.Working)
        {
            _aiState = _aiLastBody is null ? AiWriterState.Asking : AiWriterState.Done;
            UpdateAiWriterUi();
        }
    }

    private void UndoAiDraftAndClose()
    {
        _aiRunId++;
        DisposeAiTask(cancel: true);

        if (_aiOriginalBody is { } original && _draft is not null && _model is not null)
        {
            _draft = _draft with { Body = original };
            _suppressSync = true;
            try
            {
                _bridge.LoadBody(BodyRichEditBox, _model.Core, original, ActiveTheme);
                _bridge.FocusAfterWritten(BodyRichEditBox, _model.Core, original, _draft.AccountId);
            }
            finally
            {
                _suppressSync = false;
            }
            RefreshFormatToolbarState();
        }

        CloseAiWriter(focusBody: true);
    }

    private void KeepAiDraftAndClose()
    {
        CloseAiWriter(focusBody: true);
        ScheduleAutosave();
    }

    private void CloseAiWriter(bool focusBody)
    {
        _aiRunId++;
        DisposeAiTask(cancel: true);
        _aiOriginalBody = null;
        _aiLastBody = null;
        _aiLastInstruction = null;
        _aiErrorMessage = "";
        _aiState = AiWriterState.Closed;
        UpdateAiWriterUi();

        if (focusBody && IsOpen)
        {
            BodyRichEditBox.Focus(FocusState.Programmatic);
            RefreshFormatToolbarState();
        }
    }

    private void HandleAiWriterEscape()
    {
        switch (_aiState)
        {
            case AiWriterState.Working:
                StopAiDraft();
                break;
            case AiWriterState.Done:
                UndoAiDraftAndClose();
                break;
            default:
                CloseAiWriter(focusBody: true);
                break;
        }
    }

    private void UpdateAiWriterUi()
    {
        var t = ActiveTheme;
        bool open = IsAiWriterOpen;
        AiWriterBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SetToolbarButtonActive(AiWriteButton, open, t);

        if (!open)
        {
            AiWorkingRing.IsActive = false;
            return;
        }

        bool isWorking = _aiState == AiWriterState.Working;
        bool isDone = _aiState == AiWriterState.Done;
        bool isNotSetUp = _aiState == AiWriterState.NotSetUp;
        bool isFailed = _aiState == AiWriterState.Failed;

        AiWriteSubmitButton.Visibility = !isWorking && !isDone ? Visibility.Visible : Visibility.Collapsed;
        AiWriteSubmitButton.IsEnabled = !isNotSetUp;
        AiStopButton.Visibility = isWorking ? Visibility.Visible : Visibility.Collapsed;
        AiKeepButton.Visibility = isDone ? Visibility.Visible : Visibility.Collapsed;
        AiTryAgainButton.Visibility = isDone ? Visibility.Visible : Visibility.Collapsed;
        AiUndoButton.Visibility = isDone ? Visibility.Visible : Visibility.Collapsed;
        AiCloseButton.Visibility = isWorking ? Visibility.Collapsed : Visibility.Visible;

        string? status = _aiState switch
        {
            AiWriterState.Working => FormatAiPhase(_aiPhase, _aiModelLabel),
            AiWriterState.Done => $"Written by {_aiModelLabel}. Edit it like your own text, or change the instruction and press Enter.",
            AiWriterState.NotSetUp => "AI not set up — choose a model in Settings › AI.",
            AiWriterState.Failed => string.IsNullOrWhiteSpace(_aiErrorMessage) ? "Couldn't draft this message." : _aiErrorMessage,
            _ => null,
        };

        bool showStatus = !string.IsNullOrEmpty(status);
        AiStatusRow.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
        AiWorkingRing.Visibility = isWorking ? Visibility.Visible : Visibility.Collapsed;
        AiWorkingRing.IsActive = isWorking;
        AiStatusText.Text = status ?? "";
        AiStatusText.Foreground = isFailed ? t.DangerTextBrush : t.Text3Brush;
        AiOpenSettingsButton.Visibility = isNotSetUp ||
            (isFailed && (_aiErrorMessage.Contains("Settings", StringComparison.OrdinalIgnoreCase) ||
                          _aiErrorMessage.Contains("key", StringComparison.OrdinalIgnoreCase) ||
                          _aiErrorMessage.Contains("model", StringComparison.OrdinalIgnoreCase)))
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void FocusAiPromptBox()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsOpen && IsAiWriterOpen)
            {
                AiPromptBox.Focus(FocusState.Programmatic);
                AiPromptBox.SelectionStart = AiPromptBox.Text.Length;
            }
        });
    }

    private AiSettingsInfo? TryReadAiSettings()
    {
        if (_model is null) return null;
        try { return _model.Core.AiSettings(); }
        catch { return null; }
    }

    private void DisposeAiTask(bool cancel)
    {
        var task = _aiTask;
        _aiTask = null;
        if (task is null) return;
        if (cancel)
        {
            try { task.Cancel(); } catch { }
        }
        try { task.Dispose(); } catch { }
    }

    private static string FormatAiPhase(AiPhase phase, string label) => phase switch
    {
        AiPhase.Starting => $"Starting {label}…",
        AiPhase.Reading => "Reading the conversation…",
        AiPhase.Writing => "Writing…",
        _ => "Working…",
    };

    private void OnAiWriteButtonClick(object sender, RoutedEventArgs e) => TriggerWriteWithAi();
    private void OnAiWriteSubmitClick(object sender, RoutedEventArgs e) => StartAiDraft();
    private void OnAiStopClick(object sender, RoutedEventArgs e) => StopAiDraft();
    private void OnAiKeepClick(object sender, RoutedEventArgs e) => KeepAiDraftAndClose();
    private void OnAiTryAgainClick(object sender, RoutedEventArgs e) => StartAiDraft();
    private void OnAiUndoClick(object sender, RoutedEventArgs e) => UndoAiDraftAndClose();
    private void OnAiCloseClick(object sender, RoutedEventArgs e) => CloseAiWriter(focusBody: true);
    private void OnAiOpenSettingsClick(object sender, RoutedEventArgs e) => _model?.RequestSettings("ai");

    private void OnAiPromptPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);
        if (ctrl || shift || alt) return;

        e.Handled = true;
        if (_aiState == AiWriterState.Done &&
            string.Equals(AiPromptBox.Text ?? "", _aiLastInstruction ?? "", StringComparison.Ordinal))
        {
            KeepAiDraftAndClose();
            return;
        }

        if (_aiState != AiWriterState.Working)
        {
            StartAiDraft();
        }
    }

    private sealed class ComposeAiListener : AiListener
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
        private readonly Action<AiPhase> _onPhase;
        private readonly Action<string> _onText;
        private readonly Action<AiOutcome> _onFinish;

        public ComposeAiListener(
            Microsoft.UI.Dispatching.DispatcherQueue dispatcher,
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
