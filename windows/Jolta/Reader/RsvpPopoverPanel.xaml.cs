using System.Globalization;
using Jolta.Calendar;
using JoltaFFI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI.Core;

namespace Jolta.Reader;

/// <summary>
/// Inline RSVP popover and action dispatcher handling every `x-rsvp:&lt;messageId&gt;/&lt;action&gt;`
/// link on invitation and proposal cards (matching apple/Jolta/Invitations.swift and AddToCalendar.swift).
/// </summary>
public sealed partial class RsvpPopoverPanel : UserControl
{
    private enum PanelKind
    {
        None,
        Note,
        Scope,
        Calendars,
        Propose,
    }

    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action<EventDraft>? _onOpenDraft;

    private PanelKind _kind = PanelKind.None;
    private long? _activeMessageId;
    private long? _trackedThreadId;
    private string _note = "";
    private bool _quiet;
    private bool _occurrenceOnly;
    private bool _busy;

    private AddChoice[] _addChoices = [];
    private int _addHighlightIndex;

    private DateTimeOffset _proposeStart;
    private DateTimeOffset _proposeEnd;
    private TimeSpan _proposeDuration = TimeSpan.FromMinutes(30);
    private bool _updatingProposeFields;

    /// <summary>
    /// Optional reader controller reference so choices and sending states reflect live on the card.
    /// </summary>
    public ReaderController? Reader { get; set; }

    public bool IsOpen => _kind != PanelKind.None && Visibility == Visibility.Visible;

    public event EventHandler<EventDraft>? OpenDraftRequested;
    public event EventHandler<ProposalDraft>? ProposalDraftRequested;
    public event Action? Dismissed;

    public RsvpPopoverPanel()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Action<EventDraft>? onOpenDraft = null)
    {
        Unsubscribe();
        _model = model;
        _themeStore = themeStore;
        _onOpenDraft = onOpenDraft;

        _model.OpenThreadChanged += OnOpenThreadChanged;
        _themeStore.Changed += ApplyTheme;
        ApplyTheme();
    }

    public void HandleRsvpAction(long messageId, string action)
    {
        if (_model is null) return;
        EnsureTrackedThread();

        var normalized = (action ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized)) return;

        switch (normalized)
        {
            case "accept":
                Dismiss();
                _ = AnswerInvitationAsync(messageId, InvitationAnswer.Accept);
                break;

            case "maybe":
                Dismiss();
                _ = AnswerInvitationAsync(messageId, InvitationAnswer.Maybe);
                break;

            case "decline":
                Dismiss();
                _ = AnswerInvitationAsync(messageId, InvitationAnswer.Decline);
                break;

            case "quiet":
                Dismiss();
                _activeMessageId = messageId;
                _quiet = !_quiet;
                ReflectCurrentChoices(messageId, pending: null);
                break;

            case "note":
                if (_kind == PanelKind.Note && _activeMessageId == messageId)
                {
                    Dismiss();
                    return;
                }
                OpenNotePanel(messageId);
                break;

            case "scope":
                if (_kind == PanelKind.Scope && _activeMessageId == messageId)
                {
                    Dismiss();
                    return;
                }
                OpenScopePanel(messageId);
                break;

            case "add":
                if (_kind == PanelKind.Calendars && _activeMessageId == messageId)
                {
                    Dismiss();
                    return;
                }
                _ = OpenAddCalendarPanelAsync(messageId);
                break;

            case "update":
                Dismiss();
                _ = UpdateAddedCopyAsync(messageId);
                break;

            case "remove":
                Dismiss();
                _ = RemoveCancelledAsync(messageId);
                break;

            case "propose":
                if (_kind == PanelKind.Propose && _activeMessageId == messageId)
                {
                    Dismiss();
                    return;
                }
                OpenProposePanel(messageId);
                break;

            case "accept-proposal":
                Dismiss();
                _ = AcceptProposalAsync(messageId);
                break;

            case "decline-proposal":
                Dismiss();
                _ = DeclineProposalAsync(messageId);
                break;
        }
    }

    public void Dismiss()
    {
        if (_kind == PanelKind.None && Visibility == Visibility.Collapsed) return;
        _kind = PanelKind.None;
        NotePanel.Visibility = Visibility.Collapsed;
        ScopePanel.Visibility = Visibility.Collapsed;
        AddCalendarPanel.Visibility = Visibility.Collapsed;
        ProposePanel.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
        Dismissed?.Invoke();
    }

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!IsOpen) return false;

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
            return true;
        }

        if (_kind == PanelKind.Scope)
        {
            if (e.Key is VirtualKey.Up or VirtualKey.Down)
            {
                e.Handled = true;
                SetScope(!_occurrenceOnly);
                return true;
            }
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Dismiss();
                return true;
            }
        }
        else if (_kind == PanelKind.Calendars && _addChoices.Length > 0)
        {
            if (e.Key == VirtualKey.Up)
            {
                e.Handled = true;
                _addHighlightIndex = (_addHighlightIndex - 1 + _addChoices.Length) % _addChoices.Length;
                RenderCalendarChoices();
                return true;
            }
            if (e.Key == VirtualKey.Down)
            {
                e.Handled = true;
                _addHighlightIndex = (_addHighlightIndex + 1) % _addChoices.Length;
                RenderCalendarChoices();
                return true;
            }
            if (e.Key == VirtualKey.Enter && _activeMessageId is { } msgId)
            {
                e.Handled = true;
                var choice = _addChoices[Math.Clamp(_addHighlightIndex, 0, _addChoices.Length - 1)];
                Dismiss();
                _ = AddToCalendarAsync(msgId, choice.CalendarId);
                return true;
            }
        }

        return false;
    }

    public void ApplyTheme()
    {
        var theme = _themeStore?.Active ?? GraphiteTheme.Dark;
        PopoverCard.Background = theme.RaiseBrush;
        PopoverCard.BorderBrush = theme.LineBrush;

        NoteHeaderText.Foreground = theme.Text3Brush;
        ScopeHeaderText.Foreground = theme.Text3Brush;
        AddHeaderText.Foreground = theme.Text3Brush;
        ProposeHeaderText.Foreground = theme.Text3Brush;
        ProposeToLabel.Foreground = theme.Text3Brush;
        ProposeFooterLabel.Foreground = theme.Text3Brush;
        NoteQuietHintText.Foreground = theme.Text3Brush;
        NoteQuietCheckBox.Foreground = theme.Text2Brush;

        StyleCloseButton(NoteCloseButton, theme);
        StyleCloseButton(ScopeCloseButton, theme);
        StyleCloseButton(AddCloseButton, theme);
        StyleCloseButton(ProposeCloseButton, theme);

        StyleInputBox(NoteTextBox, theme);
        StyleInputBox(ProposeStartTimeBox, theme);
        StyleInputBox(ProposeEndTimeBox, theme);
        StyleInputBox(ProposeNoteBox, theme);

        StyleNoteButtons(theme);
        StyleScopeButtons(theme);
        StyleProposeButtons(theme);
        UpdateProposeSummary();
        if (_kind == PanelKind.Calendars)
        {
            RenderCalendarChoices();
        }
    }

    // MARK: - Panel Openers

    private void OpenNotePanel(long messageId)
    {
        _activeMessageId = messageId;
        var inv = FindInvitation(messageId);
        var organizer = OrganizerLabel(inv);

        NoteHeaderText.Text = $"Note to {organizer}";
        NoteTextBox.Text = _note;
        NoteQuietCheckBox.IsChecked = _quiet;
        NoteQuietHintText.Text = $"Don't send a reply is on, so {organizer} won't see this note.";
        NoteQuietHintText.Visibility = _quiet ? Visibility.Visible : Visibility.Collapsed;

        ShowPanel(PanelKind.Note);
        StyleNoteButtons(_themeStore?.Active ?? GraphiteTheme.Dark);
        NoteTextBox.Focus(FocusState.Programmatic);
        NoteTextBox.SelectionStart = NoteTextBox.Text.Length;
    }

    private void OpenScopePanel(long messageId)
    {
        _activeMessageId = messageId;
        var inv = FindInvitation(messageId);
        ScopeSingleText.Text = !string.IsNullOrWhiteSpace(inv?.OccurrenceDay)
            ? $"Only {inv.OccurrenceDay}"
            : "This event";

        ShowPanel(PanelKind.Scope);
        StyleScopeButtons(_themeStore?.Active ?? GraphiteTheme.Dark);
    }

    private async Task OpenAddCalendarPanelAsync(long messageId)
    {
        if (_model is null) return;
        _activeMessageId = messageId;
        try
        {
            var choices = await _model.Core.AddChoices(messageId);
            if (choices.Length == 0)
            {
                _model.ShowToast("Jolta has no calendar it can add this meeting to.");
                return;
            }

            _addChoices = choices;
            _addHighlightIndex = 0;
            for (int i = 0; i < choices.Length; i++)
            {
                if (choices[i].IsDefault)
                {
                    _addHighlightIndex = i;
                    break;
                }
            }

            ShowPanel(PanelKind.Calendars);
            RenderCalendarChoices();
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    private void OpenProposePanel(long messageId)
    {
        _activeMessageId = messageId;
        var inv = FindInvitation(messageId);
        var organizer = OrganizerLabel(inv);

        ProposeHeaderText.Text = $"New time for {organizer}";
        ProposeNoteBox.PlaceholderText = $"Note to {organizer} (optional)";
        ProposeNoteBox.Text = "";

        if (inv?.NewTime is { } slot && slot.End > slot.Start)
        {
            _proposeStart = DateTimeOffset.FromUnixTimeSeconds(slot.Start).ToLocalTime();
            _proposeEnd = DateTimeOffset.FromUnixTimeSeconds(slot.End).ToLocalTime();
            _proposeDuration = _proposeEnd - _proposeStart;
        }
        else
        {
            var now = DateTimeOffset.Now;
            int rem = 30 - (now.Minute % 30);
            _proposeStart = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Offset).AddMinutes(rem);
            _proposeDuration = TimeSpan.FromMinutes(30);
            _proposeEnd = _proposeStart + _proposeDuration;
        }

        _updatingProposeFields = true;
        try
        {
            ProposeDatePicker.Date = _proposeStart;
            ProposeStartTimeBox.Text = _proposeStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            ProposeEndTimeBox.Text = _proposeEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingProposeFields = false;
        }

        ShowPanel(PanelKind.Propose);
        UpdateProposeSummary();
        StyleProposeButtons(_themeStore?.Active ?? GraphiteTheme.Dark);
        ProposeStartTimeBox.Focus(FocusState.Programmatic);
        ProposeStartTimeBox.SelectAll();
    }

    private void ShowPanel(PanelKind kind)
    {
        _kind = kind;
        NotePanel.Visibility = kind == PanelKind.Note ? Visibility.Visible : Visibility.Collapsed;
        ScopePanel.Visibility = kind == PanelKind.Scope ? Visibility.Visible : Visibility.Collapsed;
        AddCalendarPanel.Visibility = kind == PanelKind.Calendars ? Visibility.Visible : Visibility.Collapsed;
        ProposePanel.Visibility = kind == PanelKind.Propose ? Visibility.Visible : Visibility.Collapsed;
        Visibility = Visibility.Visible;
    }

    // MARK: - Core Async Operations

    private async Task AnswerInvitationAsync(long messageId, InvitationAnswer answer)
    {
        if (_model is null || _busy) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        var options = new AnswerOptions(
            Note: _note.Trim(),
            Notify: !_quiet,
            OccurrenceOnly: _occurrenceOnly);

        ReflectCurrentChoices(messageId, pending: answer);
        try
        {
            var text = await _model.Core.AnswerInvitation(messageId, answer, options);
            ResetChoices();
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? DefaultDoneLabel(answer) : text);
        }
        catch (Exception ex)
        {
            ReflectCurrentChoices(messageId, pending: null);
            _model.ShowToast($"Couldn't respond: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task AddToCalendarAsync(long messageId, long? calendarId)
    {
        if (_model is null || _busy) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, true);

        try
        {
            var text = await _model.Core.AddToCalendar(messageId, calendarId);
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "Added to calendar" : text);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
        finally
        {
            if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, false);
            _busy = false;
        }
    }

    private async Task UpdateAddedCopyAsync(long messageId)
    {
        if (_model is null || _busy) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, true);

        try
        {
            var text = await _model.Core.UpdateAddedCopy(messageId);
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "Calendar event updated" : text);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
        finally
        {
            if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, false);
            _busy = false;
        }
    }

    private async Task RemoveCancelledAsync(long messageId)
    {
        if (_model is null || _busy) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, true);

        try
        {
            var text = await _model.Core.RemoveCancelled(messageId);
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "Removed from calendar" : text);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
        finally
        {
            if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, false);
            _busy = false;
        }
    }

    private async Task ProposeNewTimeAsync(long messageId, InvitationAnswer answer)
    {
        if (_model is null || _busy || !IsProposeTimeValid) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        var noteText = (ProposeNoteBox.Text ?? "").Trim();
        long startUnix = _proposeStart.ToUnixTimeSeconds();
        long endUnix = _proposeEnd.ToUnixTimeSeconds();

        Dismiss();
        ReflectCurrentChoices(messageId, pending: answer);
        try
        {
            var text = await _model.Core.ProposeNewTime(messageId, answer, startUnix, endUnix, noteText);
            ResetChoices();
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "New time proposed" : text);
        }
        catch (Exception ex)
        {
            ReflectCurrentChoices(messageId, pending: null);
            _model.ShowToast(ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task AcceptProposalAsync(long messageId)
    {
        if (_model is null || _busy) return;
        _busy = true;
        if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, true);

        try
        {
            var proposal = await _model.Core.AcceptProposal(messageId);
            _onOpenDraft?.Invoke(proposal.Draft);
            OpenDraftRequested?.Invoke(this, proposal.Draft);
            ProposalDraftRequested?.Invoke(this, proposal);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
        finally
        {
            if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, false);
            _busy = false;
        }
    }

    private async Task DeclineProposalAsync(long messageId)
    {
        if (_model is null || _busy) return;
        _busy = true;
        long? threadId = _model.OpenThread?.ThreadId;
        if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, true);

        try
        {
            var text = await _model.Core.DeclineProposal(messageId);
            await RefreshThreadIfStillOpenAsync(threadId);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "Proposal declined" : text);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
        finally
        {
            if (Reader is not null) _ = Reader.SetCardSendingAsync(messageId, false);
            _busy = false;
        }
    }

    private async Task RefreshThreadIfStillOpenAsync(long? threadId)
    {
        if (_model is null || threadId is not { } tid) return;
        if (_model.SelectedThreadId == tid)
        {
            await _model.OpenThreadAsync(tid);
        }
    }

    // MARK: - UI Event Handlers

    private void OnScrimPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Dismiss();
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Dismiss();

    private void OnNoteBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        _note = NoteTextBox.Text ?? "";
        if (_activeMessageId is { } msgId)
        {
            ReflectCurrentChoices(msgId, pending: null);
        }
    }

    private void OnQuietCheckChanged(object sender, RoutedEventArgs e)
    {
        _quiet = NoteQuietCheckBox.IsChecked == true;
        NoteQuietHintText.Visibility = _quiet ? Visibility.Visible : Visibility.Collapsed;
        if (_activeMessageId is { } msgId)
        {
            ReflectCurrentChoices(msgId, pending: null);
        }
    }

    private void OnNoteBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
            return;
        }
        if (e.Key == VirtualKey.Enter && _activeMessageId is { } msgId)
        {
            e.Handled = true;
            var standard = StandardAnswer(FindInvitation(msgId));
            Dismiss();
            _ = AnswerInvitationAsync(msgId, standard);
        }
    }

    private void OnNoteAcceptClick(object sender, RoutedEventArgs e)
    {
        if (_activeMessageId is not { } msgId) return;
        Dismiss();
        _ = AnswerInvitationAsync(msgId, InvitationAnswer.Accept);
    }

    private void OnNoteMaybeClick(object sender, RoutedEventArgs e)
    {
        if (_activeMessageId is not { } msgId) return;
        Dismiss();
        _ = AnswerInvitationAsync(msgId, InvitationAnswer.Maybe);
    }

    private void OnNoteDeclineClick(object sender, RoutedEventArgs e)
    {
        if (_activeMessageId is not { } msgId) return;
        Dismiss();
        _ = AnswerInvitationAsync(msgId, InvitationAnswer.Decline);
    }

    private void OnScopeSeriesClick(object sender, RoutedEventArgs e)
    {
        SetScope(false);
        Dismiss();
    }

    private void OnScopeSingleClick(object sender, RoutedEventArgs e)
    {
        SetScope(true);
        Dismiss();
    }

    private void SetScope(bool occurrenceOnly)
    {
        _occurrenceOnly = occurrenceOnly;
        StyleScopeButtons(_themeStore?.Active ?? GraphiteTheme.Dark);
        if (_activeMessageId is { } msgId)
        {
            ReflectCurrentChoices(msgId, pending: null);
        }
    }

    private void OnProposeDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_updatingProposeFields || args.NewDate is not { } picked) return;
        var localDay = picked.LocalDateTime.Date;
        var offset = TimeZoneInfo.Local.GetUtcOffset(localDay);
        var startTod = _proposeStart.LocalDateTime.TimeOfDay;
        _proposeStart = new DateTimeOffset(localDay + startTod, offset);
        _proposeEnd = _proposeStart + _proposeDuration;

        _updatingProposeFields = true;
        try
        {
            ProposeEndTimeBox.Text = _proposeEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingProposeFields = false;
        }
        UpdateProposeSummary();
    }

    private void OnProposeStartTimeChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingProposeFields) return;
        if (TryParseClock(ProposeStartTimeBox.Text, out var tod))
        {
            var localDay = _proposeStart.LocalDateTime.Date;
            var offset = TimeZoneInfo.Local.GetUtcOffset(localDay + tod);
            _proposeStart = new DateTimeOffset(localDay + tod, offset);
            _proposeEnd = _proposeStart + _proposeDuration;

            _updatingProposeFields = true;
            try
            {
                ProposeEndTimeBox.Text = _proposeEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            finally
            {
                _updatingProposeFields = false;
            }
        }
        UpdateProposeSummary();
    }

    private void OnProposeEndTimeChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingProposeFields) return;
        if (TryParseClock(ProposeEndTimeBox.Text, out var tod))
        {
            var localDay = _proposeStart.LocalDateTime.Date;
            var offset = TimeZoneInfo.Local.GetUtcOffset(localDay + tod);
            _proposeEnd = new DateTimeOffset(localDay + tod, offset);
            if (_proposeEnd > _proposeStart)
            {
                _proposeDuration = _proposeEnd - _proposeStart;
            }
        }
        UpdateProposeSummary();
    }

    private void OnProposeTimeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
            return;
        }
        if (e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            int delta = e.Key == VirtualKey.Up ? 15 : -15;
            if (ReferenceEquals(sender, ProposeStartTimeBox))
            {
                _proposeStart = _proposeStart.AddMinutes(delta);
                _proposeEnd = _proposeStart + _proposeDuration;
                SyncProposeInputs();
                e.Handled = true;
            }
            else if (ReferenceEquals(sender, ProposeEndTimeBox))
            {
                _proposeEnd = _proposeEnd.AddMinutes(delta);
                if (_proposeEnd > _proposeStart) _proposeDuration = _proposeEnd - _proposeStart;
                SyncProposeInputs();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == VirtualKey.Enter && _activeMessageId is { } msgId && IsProposeTimeValid)
        {
            e.Handled = true;
            var answer = IsAltDown() ? InvitationAnswer.Decline : InvitationAnswer.Maybe;
            _ = ProposeNewTimeAsync(msgId, answer);
        }
    }

    private void OnProposeNoteKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Dismiss();
            return;
        }
        if (e.Key == VirtualKey.Enter && _activeMessageId is { } msgId && IsProposeTimeValid)
        {
            e.Handled = true;
            var answer = IsAltDown() ? InvitationAnswer.Decline : InvitationAnswer.Maybe;
            _ = ProposeNewTimeAsync(msgId, answer);
        }
    }

    private void OnProposeMaybeClick(object sender, RoutedEventArgs e)
    {
        if (_activeMessageId is { } msgId && IsProposeTimeValid)
        {
            _ = ProposeNewTimeAsync(msgId, InvitationAnswer.Maybe);
        }
    }

    private void OnProposeDeclineClick(object sender, RoutedEventArgs e)
    {
        if (_activeMessageId is { } msgId && IsProposeTimeValid)
        {
            _ = ProposeNewTimeAsync(msgId, InvitationAnswer.Decline);
        }
    }

    // MARK: - Helpers & Styling

    private bool IsProposeTimeValid =>
        TryParseClock(ProposeStartTimeBox.Text, out _) &&
        TryParseClock(ProposeEndTimeBox.Text, out _) &&
        _proposeEnd > _proposeStart;

    private void SyncProposeInputs()
    {
        _updatingProposeFields = true;
        try
        {
            ProposeDatePicker.Date = _proposeStart;
            ProposeStartTimeBox.Text = _proposeStart.ToString("HH:mm", CultureInfo.InvariantCulture);
            ProposeEndTimeBox.Text = _proposeEnd.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        finally
        {
            _updatingProposeFields = false;
        }
        UpdateProposeSummary();
    }

    private void UpdateProposeSummary()
    {
        var theme = _themeStore?.Active ?? GraphiteTheme.Dark;
        bool valid = IsProposeTimeValid;
        ProposeMaybeButton.IsEnabled = valid;
        ProposeDeclineButton.IsEnabled = valid;

        if (!TryParseClock(ProposeStartTimeBox.Text, out _) || !TryParseClock(ProposeEndTimeBox.Text, out _))
        {
            ProposeSummaryText.Text = "Enter times as HH:mm (for example 14:30)";
            ProposeSummaryText.Foreground = theme.AccentTextBrush;
            return;
        }

        if (_proposeEnd <= _proposeStart)
        {
            ProposeSummaryText.Text = "The new time ends before it starts";
            ProposeSummaryText.Foreground = theme.AccentTextBrush;
            return;
        }

        var span = _proposeEnd - _proposeStart;
        string spanText = FormatDuration(span);
        string startDay = _proposeStart.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);
        string endDay = _proposeEnd.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);
        ProposeSummaryText.Text = startDay == endDay
            ? $"{startDay} \u00b7 {spanText}"
            : $"{startDay} to {endDay} \u00b7 {spanText}";
        ProposeSummaryText.Foreground = theme.Text3Brush;
    }

    private void RenderCalendarChoices()
    {
        CalendarsStack.Children.Clear();
        if (_activeMessageId is not { } msgId) return;

        var theme = _themeStore?.Active ?? GraphiteTheme.Dark;

        for (int i = 0; i < _addChoices.Length; i++)
        {
            int idx = i;
            var choice = _addChoices[i];
            bool highlighted = idx == _addHighlightIndex;

            var row = new Grid
            {
                ColumnSpacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = CalendarColorHelper.BarBrush(choice.Color, theme),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(dot, 0);
            row.Children.Add(dot);

            var labels = new StackPanel { Spacing = 0 };
            labels.Children.Add(new TextBlock
            {
                Text = choice.Name,
                FontSize = 13,
                Foreground = theme.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
            labels.Children.Add(new TextBlock
            {
                Text = choice.Account,
                FontSize = 11,
                Foreground = theme.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
            Grid.SetColumn(labels, 1);
            row.Children.Add(labels);

            var btn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 40,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(highlighted ? 1 : 0),
                BorderBrush = highlighted ? theme.AccentBrush : theme.TransparentBrush,
                Background = highlighted ? theme.FocusFillBrush : theme.TransparentBrush,
                IsTabStop = false,
            };

            btn.PointerEntered += (_, _) =>
            {
                if (_addHighlightIndex != idx)
                {
                    _addHighlightIndex = idx;
                    RenderCalendarChoices();
                }
            };

            var capturedCalId = choice.CalendarId;
            btn.Click += (_, _) =>
            {
                Dismiss();
                _ = AddToCalendarAsync(msgId, capturedCalId);
            };

            CalendarsStack.Children.Add(btn);
        }
    }

    private void StyleCloseButton(Button btn, GraphiteTheme theme)
    {
        btn.Background = theme.TransparentBrush;
        btn.Foreground = theme.Text3Brush;
    }

    private void StyleInputBox(TextBox box, GraphiteTheme theme)
    {
        box.Background = theme.BgBrush;
        box.Foreground = theme.TextBrush;
        box.BorderBrush = theme.LineBrush;
    }

    private void StyleNoteButtons(GraphiteTheme theme)
    {
        var standard = _activeMessageId is { } id ? StandardAnswer(FindInvitation(id)) : InvitationAnswer.Accept;
        StyleActionButton(NoteAcceptButton, theme, primary: standard == InvitationAnswer.Accept);
        StyleActionButton(NoteMaybeButton, theme, primary: standard == InvitationAnswer.Maybe);
        StyleActionButton(NoteDeclineButton, theme, primary: standard == InvitationAnswer.Decline);
    }

    private void StyleScopeButtons(GraphiteTheme theme)
    {
        ScopeSeriesButton.Background = !_occurrenceOnly ? theme.FocusFillBrush : theme.TransparentBrush;
        ScopeSeriesText.Foreground = theme.TextBrush;
        ScopeSeriesCheck.Foreground = theme.AccentTextBrush;
        ScopeSeriesCheck.Opacity = !_occurrenceOnly ? 1.0 : 0.0;

        ScopeSingleButton.Background = _occurrenceOnly ? theme.FocusFillBrush : theme.TransparentBrush;
        ScopeSingleText.Foreground = theme.TextBrush;
        ScopeSingleCheck.Foreground = theme.AccentTextBrush;
        ScopeSingleCheck.Opacity = _occurrenceOnly ? 1.0 : 0.0;
    }

    private void StyleProposeButtons(GraphiteTheme theme)
    {
        StyleActionButton(ProposeDeclineButton, theme, primary: false);
        StyleActionButton(ProposeMaybeButton, theme, primary: true);
    }

    private static void StyleActionButton(Button button, GraphiteTheme theme, bool primary)
    {
        if (primary)
        {
            button.Background = theme.AccentBrush;
            button.BorderBrush = theme.AccentBrush;
            button.Foreground = theme.OnAccentBrush;
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = theme.TransparentBrush;
            button.BorderBrush = theme.LineBrush;
            button.Foreground = theme.TextBrush;
            button.FontWeight = FontWeights.Medium;
        }
    }

    private void ReflectCurrentChoices(long messageId, InvitationAnswer? pending)
    {
        if (Reader is null) return;
        var inv = FindInvitation(messageId);
        var chosen = pending ?? MapResponse(inv?.Answer);
        _ = Reader.ReflectRsvpStateAsync(
            messageId,
            chosen,
            sending: pending is not null,
            quiet: _quiet,
            note: _note,
            occurrenceOnly: _occurrenceOnly,
            occurrenceDay: inv?.OccurrenceDay);
    }

    private InvitationInfo? FindInvitation(long messageId) =>
        _model?.OpenThread?.Invitations.FirstOrDefault(i => i.MessageId == messageId);

    private static InvitationAnswer? MapResponse(EventResponse? response) => response switch
    {
        EventResponse.Accepted => InvitationAnswer.Accept,
        EventResponse.Tentative => InvitationAnswer.Maybe,
        EventResponse.Declined => InvitationAnswer.Decline,
        _ => null,
    };

    private static InvitationAnswer StandardAnswer(InvitationInfo? invitation) =>
        MapResponse(invitation?.Answer) ?? InvitationAnswer.Accept;

    private static string OrganizerLabel(InvitationInfo? invitation) =>
        !string.IsNullOrWhiteSpace(invitation?.Organizer) ? invitation.Organizer : "the organizer";

    private static string DefaultDoneLabel(InvitationAnswer answer) => answer switch
    {
        InvitationAnswer.Accept => "Accepted",
        InvitationAnswer.Maybe => "Maybe",
        InvitationAnswer.Decline => "Declined",
        _ => "Responded",
    };

    private static bool TryParseClock(string? text, out TimeSpan result)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            result = default;
            return false;
        }
        var trimmed = text.Trim();
        string[] formats = ["H:mm", "HH:mm", "h:mm tt", "hh:mm tt", "H.mm", "HH.mm"];
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.CurrentCulture, DateTimeStyles.None, out var dt) ||
            DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            result = dt.TimeOfDay;
            return true;
        }
        result = default;
        return false;
    }

    private static string FormatDuration(TimeSpan span)
    {
        var parts = new List<string>(3);
        int days = (int)span.TotalDays;
        int hours = span.Hours;
        int minutes = span.Minutes;
        if (days > 0) parts.Add(days == 1 ? "1 day" : $"{days} days");
        if (hours > 0) parts.Add(hours == 1 ? "1 hour" : $"{hours} hours");
        if (minutes > 0 || parts.Count == 0) parts.Add(minutes == 1 ? "1 minute" : $"{minutes} minutes");
        return string.Join(", ", parts);
    }

    private static bool IsAltDown() =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) != 0;

    private void EnsureTrackedThread()
    {
        var current = _model?.OpenThread?.ThreadId;
        if (current != _trackedThreadId)
        {
            _trackedThreadId = current;
            ResetChoices();
        }
    }

    private void ResetChoices()
    {
        _note = "";
        _quiet = false;
        _occurrenceOnly = false;
    }

    private void OnOpenThreadChanged()
    {
        var current = _model?.OpenThread?.ThreadId;
        if (current != _trackedThreadId)
        {
            _trackedThreadId = current;
            ResetChoices();
            Dismiss();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unsubscribe();

    private void Unsubscribe()
    {
        if (_model is not null)
        {
            _model.OpenThreadChanged -= OnOpenThreadChanged;
        }
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
    }
}
