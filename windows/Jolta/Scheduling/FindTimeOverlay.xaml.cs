using Jolta.Accounts;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Jolta.Scheduling;

/// <summary>
/// Graphite Find a Time &amp; Availability overlay mirroring apple/Jolta/FindTime.swift.
/// Supports conversation thread (propose/invite), compose ("Insert my availability" / "Hold these times"),
/// event editor ("Find a time for guests"), and invitation proposal flows.
/// All free/busy calculation, timezone detection, and slot ranking stay in Rust via JoltaFFI.Core.
/// </summary>
public sealed partial class FindTimeOverlay : UserControl
{
    private enum PurposeKind
    {
        Thread,
        Compose,
        People,
        Invitation,
    }

    private enum PhaseKind
    {
        Loading,
        Ready,
        CalendarOff,
        Failed,
    }

    private static readonly long[] DurationSteps = [15, 30, 45, 60, 90];
    private const uint DaysToQuery = 5;
    private const int MaxHolds = 5;
    private const double NameColumnWidth = 144;
    private const double PersonRowHeight = 30;
    private const double PersonRowTotalHeight = 36;
    private const double TickRoom = 8;

    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action? _onClosed;

    private bool _isOpen;
    private long _sessionSeq;
    private PurposeKind _purpose;
    private PhaseKind _phase = PhaseKind.Loading;

    // Purpose-specific context
    private long _threadId;
    private Action<EventDraft>? _onInvite;
    private Action<long, long>? _onPropose;

    private long _accountId;
    private string _toAddresses = "";
    private long? _composeDraftId;
    private Action<string, IReadOnlyList<TimeSlot>?, string?>? _onInsert;

    private PersonRecord[] _peopleInput = [];
    private string? _initialRoomEmail;
    private Action<TimeSlot, string?>? _onPick;

    private long _invitationMessageId;
    private string _invitationOrganizer = "";

    // Loaded state
    private FindTimeInfo? _info;
    private long _calendarOffAccountId;
    private string _calendarOffAddress = "";
    private bool _calendarOffNeedsConsent;
    private bool _turningOnCalendar;
    private string _errorMessage = "";

    private readonly List<PersonRow> _rooms = [];
    private int _pendingRooms;
    private FindTimeSlot[] _slots = [];
    private int _selectedSlot;
    private long _minutes = 30;
    private bool _theirHours = true;

    private TheirZone? _theirZone;
    private TimeSlot[] _theirOff = [];
    private bool _lookingUpZone;
    private HoldChoice? _holdChoice;
    private bool _holding;
    private readonly List<FindTimeSlot> _picked = [];

    private bool _suppressToggles;
    private bool _roomDialogOpen;

    public bool IsOpen => _isOpen;

    private bool ForAvailability => _purpose == PurposeKind.Compose;
    private bool ListsStretches => ForAvailability && !_holding;
    private bool OffersInvite => _purpose == PurposeKind.Thread;
    private bool CanAddRoom => !ForAvailability && _phase == PhaseKind.Ready;
    private bool ShowsHoursToggle => !ForAvailability && _phase == PhaseKind.Ready && (_info?.People.Any(p => p.Hours is not null) == true);

    public FindTimeOverlay()
    {
        _suppressToggles = true;
        InitializeComponent();
        _suppressToggles = false;
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Action onClosed)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _onClosed = onClosed ?? throw new ArgumentNullException(nameof(onClosed));
        ApplyTheme();
    }

    public void OpenForThread(long threadId, Action<EventDraft> onInvite, Action<long, long>? onPropose = null)
    {
        if (_model is null || _themeStore is null) return;
        ResetState(PurposeKind.Thread, 30);
        _threadId = threadId;
        _onInvite = onInvite;
        _onPropose = onPropose;
        BeginOpen();
    }

    public void OpenForCompose(
        long accountId,
        string toAddresses,
        Action<string, IReadOnlyList<TimeSlot>?, string?> onInsert)
    {
        OpenForCompose(accountId, toAddresses, onInsert, draftId: null);
    }

    public void OpenForCompose(
        long accountId,
        string toAddresses,
        Action<string, IReadOnlyList<TimeSlot>?, string?> onInsert,
        long? draftId)
    {
        if (_model is null || _themeStore is null) return;
        ResetState(PurposeKind.Compose, 30);
        _accountId = accountId;
        _toAddresses = toAddresses ?? "";
        _composeDraftId = draftId;
        _onInsert = onInsert;
        BeginOpen();
    }

    public void OpenForPeople(
        long accountId,
        string[] emails,
        string? roomEmail,
        Action<TimeSlot, string?> onPick)
    {
        if (_model is null || _themeStore is null) return;
        ResetState(PurposeKind.People, 30);
        _accountId = accountId;
        _peopleInput = (emails ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(e => new PersonRecord(e, e))
            .ToArray();
        _initialRoomEmail = string.IsNullOrWhiteSpace(roomEmail) ? null : roomEmail.Trim();
        _onPick = onPick;
        BeginOpen();
    }

    public void OpenForInvitation(long messageId, string organizer, long minutes, Action<long, long> onPropose)
    {
        if (_model is null || _themeStore is null) return;
        ResetState(PurposeKind.Invitation, minutes > 0 ? minutes : 30);
        _invitationMessageId = messageId;
        _invitationOrganizer = organizer ?? "";
        _onPropose = onPropose;
        BeginOpen();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _sessionSeq++;
        _isOpen = false;
        Visibility = Visibility.Collapsed;
        _onClosed?.Invoke();
    }

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!_isOpen) return false;
        if (_roomDialogOpen) return false;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
            return true;
        }

        if (e.Key == VirtualKey.Enter && !alt)
        {
            e.Handled = true;
            if (ctrl && OffersInvite)
            {
                InviteSelected();
            }
            else
            {
                _ = PickSelectedAsync();
            }
            return true;
        }

        if (!ctrl && !alt)
        {
            switch (e.Key)
            {
                case VirtualKey.Right:
                case VirtualKey.Down:
                case VirtualKey.J:
                    e.Handled = true;
                    MoveSelection(1);
                    return true;

                case VirtualKey.Left:
                case VirtualKey.Up:
                case VirtualKey.K:
                    e.Handled = true;
                    MoveSelection(-1);
                    return true;

                case VirtualKey.Subtract:
                case (VirtualKey)189: // '-' / '_'
                    e.Handled = true;
                    StepLength(-1);
                    return true;

                case VirtualKey.Add:
                case (VirtualKey)187: // '=' / '+'
                    e.Handled = true;
                    StepLength(1);
                    return true;

                case VirtualKey.O when ShowsHoursToggle:
                    e.Handled = true;
                    _theirHours = !_theirHours;
                    SyncToggleControls();
                    Suggest();
                    RenderAll();
                    return true;

                case VirtualKey.R when CanAddRoom:
                    e.Handled = true;
                    _ = OpenRoomPickerAsync();
                    return true;

                case VirtualKey.H when ForAvailability:
                    e.Handled = true;
                    ToggleHolding();
                    return true;

                case VirtualKey.Space when _holding:
                    e.Handled = true;
                    TogglePickAtCursor();
                    return true;
            }
        }

        // Keep keyboard shortcuts away from background mail KeyRouter while modal.
        return true;
    }

    public void ApplyTheme()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        OverlayRoot.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        Backdrop.Background = new SolidColorBrush(Color.FromArgb(0x61, 0, 0, 0));

        PanelBorder.Background = t.RaiseBrush;
        PanelBorder.BorderBrush = t.LineBrush;

        HeaderGrid.BorderBrush = t.Line2Brush;
        HeaderIcon.Foreground = t.Text3Brush;
        TitleText.Foreground = t.TextBrush;

        SchedulingHelpers.StyleSecondaryButton(ZoneButton, t);
        ZonePrefixText.Foreground = t.Text3Brush;
        ZoneCityText.Foreground = t.TextBrush;
        ZoneSourceText.Foreground = t.Text3Brush;
        ZoneChevron.Foreground = t.Text3Brush;

        SchedulingHelpers.StyleSecondaryButton(AddRoomButton, t);
        AddRoomPlus.Foreground = t.Text2Brush;
        AddRoomLabel.Foreground = t.TextBrush;
        AddRoomKeyCapHost.Child = SchedulingHelpers.CreateKeyCap("R", t);

        TheirHoursLabel.Foreground = t.Text2Brush;
        TheirHoursKeyCapHost.Child = SchedulingHelpers.CreateKeyCap("O", t);

        DurationPill.Background = t.BgBrush;
        DurationPill.BorderBrush = t.LineBrush;
        SchedulingHelpers.StyleQuietButton(ShorterButton, t);
        SchedulingHelpers.StyleQuietButton(LongerButton, t);
        DurationText.Foreground = t.TextBrush;

        SchedulingHelpers.StyleQuietButton(CloseButton, t);

        LoadingRing.Foreground = t.AccentBrush;
        LoadingText.Foreground = t.Text3Brush;
        ErrorMessageText.Foreground = t.Text2Brush;
        SchedulingHelpers.StyleSecondaryButton(RetryButton, t);

        CalendarOffTitle.Foreground = t.TextBrush;
        CalendarOffBody.Foreground = t.Text2Brush;
        SchedulingHelpers.StylePrimaryButton(TurnOnCalendarButton, t);

        SlotsStripBorder.Background = t.BgBrush;
        SlotsStripBorder.BorderBrush = t.Line2Brush;
        SlotsStripHeader.Foreground = t.Text3Brush;

        FooterGrid.BorderBrush = t.Line2Brush;
        FooterStatusText.Foreground = t.TextBrush;
        FooterMissingText.Foreground = t.Text3Brush;
        HoldKeyCapHost.Child = SchedulingHelpers.CreateKeyCap("H", t);

        if (OffersInvite)
        {
            SchedulingHelpers.StyleSecondaryButton(PickActionButton, t);
            SchedulingHelpers.StylePrimaryButton(InviteActionButton, t);
            PickActionLabel.Foreground = t.TextBrush;
            InviteActionLabel.Foreground = t.OnAccentBrush;
        }
        else
        {
            SchedulingHelpers.StylePrimaryButton(PickActionButton, t);
            PickActionLabel.Foreground = t.OnAccentBrush;
        }

        PickKeyCapHost.Child = SchedulingHelpers.CreateKeyCap("↩", t);
        InviteKeyCapHost.Child = SchedulingHelpers.CreateKeyCap("Ctrl+↩", t);

        if (_isOpen)
        {
            RenderAll();
        }
    }

    // MARK: - Lifecycle & Loading

    private void ResetState(PurposeKind purpose, long initialMinutes)
    {
        _sessionSeq++;
        _purpose = purpose;
        _phase = PhaseKind.Loading;
        _info = null;
        _errorMessage = "";
        _calendarOffAccountId = 0;
        _calendarOffAddress = "";
        _calendarOffNeedsConsent = false;
        _turningOnCalendar = false;

        _rooms.Clear();
        _pendingRooms = 0;
        _slots = [];
        _selectedSlot = 0;
        _minutes = initialMinutes;
        _theirHours = true;

        _theirZone = null;
        _theirOff = [];
        _lookingUpZone = purpose == PurposeKind.Compose;
        _holdChoice = null;
        _holding = false;
        _picked.Clear();

        _onInvite = null;
        _onPropose = null;
        _onInsert = null;
        _onPick = null;
        _composeDraftId = null;
        _peopleInput = [];
        _initialRoomEmail = null;
    }

    private void BeginOpen()
    {
        _isOpen = true;
        Visibility = Visibility.Visible;
        SyncToggleControls();
        ApplyTheme();
        RenderAll();

        long seq = _sessionSeq;
        if (ForAvailability)
        {
            _ = LoadTheirZoneAsync(seq);
        }
        _ = LoadAsync(seq);
    }

    private async Task LoadAsync(long seq)
    {
        if (_model is null) return;
        _phase = PhaseKind.Loading;
        _errorMessage = "";

        if (ForAvailability)
        {
            try
            {
                _holdChoice = _model.Core.HoldChoice(_accountId);
            }
            catch
            {
                _holdChoice = null;
            }
        }

        RenderAll();

        try
        {
            FindTimeOutcome outcome = _purpose switch
            {
                PurposeKind.Thread => await _model.Core.FindTimeForThread(_threadId, DaysToQuery),
                PurposeKind.Invitation => await _model.Core.FindTimeForInvitation(_invitationMessageId, DaysToQuery),
                PurposeKind.Compose => await _model.Core.FindTimeForMe(_accountId, DaysToQuery),
                PurposeKind.People => await _model.Core.FindTimeForPeople(
                    _accountId,
                    _peopleInput,
                    string.IsNullOrWhiteSpace(_initialRoomEmail) ? [] : [_initialRoomEmail],
                    DaysToQuery),
                _ => throw new InvalidOperationException("Unsupported FindTime purpose"),
            };

            if (seq != _sessionSeq || !_isOpen) return;

            switch (outcome)
            {
                case FindTimeOutcome.Ready ready:
                    _rooms.Clear();
                    _rooms.AddRange(ready.Info.People.Where(p => p.IsRoom));
                    _info = ready.Info with
                    {
                        People = ready.Info.People.Where(p => !p.IsRoom).ToArray(),
                    };
                    _phase = PhaseKind.Ready;
                    ShadeTheirDay();
                    Suggest();
                    break;

                case FindTimeOutcome.CalendarOff off:
                    _calendarOffAccountId = off.AccountId;
                    _calendarOffAddress = off.Address;
                    _calendarOffNeedsConsent = off.NeedsConsent;
                    _phase = PhaseKind.CalendarOff;
                    break;
            }
        }
        catch (Exception ex)
        {
            if (seq != _sessionSeq || !_isOpen) return;
            _phase = PhaseKind.Failed;
            _errorMessage = SchedulingHelpers.FormatError(ex);
        }

        RenderAll();
    }

    private async Task LoadTheirZoneAsync(long seq)
    {
        if (_model is null || !ForAvailability) return;
        _lookingUpZone = true;
        RenderHeaderAndFooter();

        try
        {
            var zone = await _model.Core.TheirZone(_accountId, _toAddresses);
            if (seq != _sessionSeq || !_isOpen) return;
            _theirZone = zone;
            ShadeTheirDay();
        }
        catch
        {
            if (seq != _sessionSeq || !_isOpen) return;
            _theirZone = null;
            _theirOff = [];
        }
        finally
        {
            if (seq == _sessionSeq && _isOpen)
            {
                _lookingUpZone = false;
                RenderAll();
            }
        }
    }

    private void ShadeTheirDay()
    {
        if (_model is null || _phase != PhaseKind.Ready || _info is null || _theirZone is null)
        {
            _theirOff = [];
            return;
        }

        try
        {
            _theirOff = _model.Core.OutsideHours(_info, _theirZone.Hours);
        }
        catch
        {
            _theirOff = [];
        }
    }

    private FindTimeInfo WithRooms(FindTimeInfo info)
    {
        if (_rooms.Count == 0) return info;
        var all = new PersonRow[info.People.Length + _rooms.Count];
        Array.Copy(info.People, all, info.People.Length);
        for (int i = 0; i < _rooms.Count; i++)
        {
            all[info.People.Length + i] = _rooms[i];
        }
        return info with { People = all };
    }

    private void Suggest()
    {
        if (_model is null || _phase != PhaseKind.Ready || _info is null)
        {
            _slots = [];
            _selectedSlot = 0;
            return;
        }

        try
        {
            _slots = ListsStretches
                ? _model.Core.FreeTimes(_info, _minutes)
                : _model.Core.FindTimeSlots(WithRooms(_info), _minutes, !ForAvailability && _theirHours);
        }
        catch
        {
            _slots = [];
        }

        _selectedSlot = _slots.Length == 0 ? 0 : Math.Clamp(_selectedSlot, 0, _slots.Length - 1);
    }

    // MARK: - Rendering

    private void SyncToggleControls()
    {
        _suppressToggles = true;
        try
        {
            TheirHoursToggle.IsOn = _theirHours;
            HoldToggle.IsOn = _holding;
        }
        finally
        {
            _suppressToggles = false;
        }
    }

    private void RenderAll()
    {
        RenderHeaderAndFooter();

        LoadingPanel.Visibility = _phase == PhaseKind.Loading ? Visibility.Visible : Visibility.Collapsed;
        LoadingRing.IsActive = _phase == PhaseKind.Loading;
        ErrorPanel.Visibility = _phase == PhaseKind.Failed ? Visibility.Visible : Visibility.Collapsed;
        CalendarOffPanel.Visibility = _phase == PhaseKind.CalendarOff ? Visibility.Visible : Visibility.Collapsed;
        ReadyPanel.Visibility = _phase == PhaseKind.Ready ? Visibility.Visible : Visibility.Collapsed;

        switch (_phase)
        {
            case PhaseKind.Failed:
                ErrorMessageText.Text = _errorMessage;
                break;

            case PhaseKind.CalendarOff:
                CalendarOffTitle.Text = $"Calendar is off for {_calendarOffAddress}";
                CalendarOffBody.Text =
                    $"Find a time asks {_calendarOffAddress}'s calendar provider when other people are busy. Turn calendar on for it to see them.";
                TurnOnCalendarButton.IsEnabled = !_turningOnCalendar;
                TurnOnCalendarButton.Content = _turningOnCalendar
                    ? (_calendarOffNeedsConsent ? "Continue in your browser…" : "Turning on…")
                    : "Turn On Calendar";
                break;

            case PhaseKind.Ready:
                RenderTimeline();
                RenderSlotsStrip();
                break;
        }
    }

    private void RenderHeaderAndFooter()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        TitleText.Text = _purpose switch
        {
            PurposeKind.Compose => "Insert my availability",
            PurposeKind.Invitation when !string.IsNullOrWhiteSpace(_invitationOrganizer) => $"Find a new time for {_invitationOrganizer}",
            PurposeKind.Invitation => "Find a new time",
            _ => "Find a time",
        };

        DurationText.Text = SchedulingHelpers.FormatLength(_minutes);
        ToolTipService.SetToolTip(
            DurationPill,
            ForAvailability ? "The shortest free time to list (− and +)" : "Meeting length (− and +)");

        // Timezone chip (compose mode)
        if (ForAvailability && _theirZone is { } zone)
        {
            ZoneButton.Visibility = Visibility.Visible;
            ZoneCityText.Text = zone.Zone.City;
            ZoneSourceText.Text = FormatZoneSource(zone);
            ToolTipService.SetToolTip(ZoneButton, $"The clock the times go into the message on, for {zone.Address}");
            ZoneButton.Flyout = BuildZoneFlyout(zone);
        }
        else
        {
            ZoneButton.Visibility = Visibility.Collapsed;
            ZoneButton.Flyout = null;
        }

        AddRoomButton.Visibility = CanAddRoom ? Visibility.Visible : Visibility.Collapsed;
        TheirHoursPanel.Visibility = ShowsHoursToggle ? Visibility.Visible : Visibility.Collapsed;

        // Footer status & hold switch
        FooterMissingText.Visibility = Visibility.Collapsed;
        if (_phase == PhaseKind.Ready)
        {
            if (_holding)
            {
                FooterStatusText.Text = _picked.Count == 0
                    ? $"Pick up to {MaxHolds} times"
                    : _picked.Count == 1
                        ? "1 time picked"
                        : $"{_picked.Count} times picked";
                FooterStatusText.Foreground = t.Text2Brush;
            }
            else if (ForAvailability)
            {
                FooterStatusText.Text = _slots.Length == 0
                    ? $"No free time in the next {DaysToQuery} working days"
                    : $"{_slots.Length} free {(_slots.Length == 1 ? "stretch" : "stretches")} in the next {DaysToQuery} working days";
                FooterStatusText.Foreground = t.Text2Brush;
            }
            else if (_slots.Length > 0 && _selectedSlot >= 0 && _selectedSlot < _slots.Length)
            {
                var slot = _slots[_selectedSlot];
                FooterStatusText.Text = SchedulingHelpers.FormatSlotSpan(slot.Start, slot.End);
                FooterStatusText.Foreground = t.TextBrush;
                if (slot.Missing.Length > 0)
                {
                    FooterMissingText.Text = $"Not known: {string.Join(", ", slot.Missing)}";
                    FooterMissingText.Visibility = Visibility.Visible;
                }
            }
            else
            {
                FooterStatusText.Text = $"No time in the next {DaysToQuery} working days suits everyone";
                FooterStatusText.Foreground = t.Text2Brush;
            }
        }
        else
        {
            FooterStatusText.Text = "";
        }

        if (ForAvailability)
        {
            HoldTogglePanel.Visibility = Visibility.Visible;
            string? reason = _holdChoice?.Reason;
            bool canHold = _holdChoice is not null && reason is null;
            HoldToggle.IsEnabled = canHold;
            HoldToggleLabel.Foreground = canHold ? t.Text2Brush : t.Text3Brush;
            ToolTipService.SetToolTip(
                HoldTogglePanel,
                reason ?? $"Hold the picked times as tentative events in {_holdChoice?.Calendar ?? "your calendar"} once the message leaves, until someone books one (H)");
        }
        else
        {
            HoldTogglePanel.Visibility = Visibility.Collapsed;
        }

        // Footer hints
        FooterHintsStack.Children.Clear();
        if (!ListsStretches)
        {
            FooterHintsStack.Children.Add(SchedulingHelpers.CreateKeyHint("←→", "move", t));
        }
        if (_holding)
        {
            FooterHintsStack.Children.Add(SchedulingHelpers.CreateKeyHint("space", "pick", t));
        }
        FooterHintsStack.Children.Add(SchedulingHelpers.CreateKeyHint("− +", "length", t));

        // Action buttons
        PickActionLabel.Text = _purpose switch
        {
            PurposeKind.Thread => "Reply with this time",
            PurposeKind.Compose when _holding => _picked.Count == 1 ? "Hold 1 time" : $"Hold {_picked.Count} times",
            PurposeKind.Compose => "Insert Availability",
            _ => "Use this time",
        };

        bool readyAndIdle = _phase == PhaseKind.Ready && _slots.Length > 0 && _pendingRooms == 0 && !_lookingUpZone;
        PickActionButton.IsEnabled = readyAndIdle && (!_holding || _picked.Count > 0);

        InviteActionButton.Visibility = OffersInvite ? Visibility.Visible : Visibility.Collapsed;
        InviteActionButton.IsEnabled = _phase == PhaseKind.Ready && _slots.Length > 0 && _pendingRooms == 0;
    }

    private MenuFlyout BuildZoneFlyout(TheirZone zone)
    {
        var flyout = new MenuFlyout();

        if (!string.IsNullOrWhiteSpace(zone.MailOffset) && zone.Matching.Length > 0)
        {
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = $"{zone.MailOffset} on their last mail",
                IsEnabled = false,
            });
            foreach (var choice in zone.Matching)
            {
                var captured = choice;
                var item = new MenuFlyoutItem { Text = captured.City };
                item.Click += (_, _) => PickZone(captured.Zone, zone.Address);
                flyout.Items.Add(item);
            }
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        var mineItem = new MenuFlyoutItem { Text = $"My time, {zone.Mine.City}" };
        mineItem.Click += (_, _) => PickZone(zone.Mine.Zone, zone.Address);
        flyout.Items.Add(mineItem);

        var allSub = new MenuFlyoutSubItem { Text = "All zones" };
        foreach (var choice in zone.All)
        {
            var captured = choice;
            var item = new MenuFlyoutItem { Text = $"{captured.City}   {captured.Offset}" };
            item.Click += (_, _) => PickZone(captured.Zone, zone.Address);
            allSub.Items.Add(item);
        }
        flyout.Items.Add(allSub);

        return flyout;
    }

    private static string FormatZoneSource(TheirZone zone) => zone.Source switch
    {
        ZoneSource.Picked => "· picked for them",
        ZoneSource.WorkingHours => "· from their Outlook working hours",
        ZoneSource.LastMail => $"· {zone.MailOffset ?? ""} on their last mail",
        ZoneSource.Mine => "· same as yours",
        _ => "",
    };

    private void RenderTimeline()
    {
        if (_info is null) return;
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        double totalWidth = TimelineRoot.ActualWidth > 200 ? TimelineRoot.ActualWidth : 828;
        double gridWidth = Math.Max(200, totalWidth - NameColumnWidth);

        var days = _info.Days;
        int dayCount = Math.Max(days.Length, 1);
        double colSlotWidth = gridWidth / dayCount;

        // 1. Day column headers
        DayHeaderGrid.Children.Clear();
        DayHeaderGrid.ColumnDefinitions.Clear();
        DayHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NameColumnWidth) });
        for (int i = 0; i < days.Length; i++)
        {
            DayHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var day = days[i];
            var headerStack = new StackPanel
            {
                Spacing = 2,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            headerStack.Children.Add(new TextBlock
            {
                Text = day.Title,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.Text2Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var clocksGrid = new Grid();
            clocksGrid.Children.Add(new TextBlock
            {
                Text = SchedulingHelpers.FormatClock(day.Start),
                FontSize = 10,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
            clocksGrid.Children.Add(new TextBlock
            {
                Text = SchedulingHelpers.FormatClock(day.End),
                FontSize = 10,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            headerStack.Children.Add(clocksGrid);
            Grid.SetColumn(headerStack, i + 1);
            DayHeaderGrid.Children.Add(headerStack);
        }

        // 2. Person & room rows
        var people = ForAvailability
            ? _info.People.Where(p => p.IsMe).ToList()
            : _info.People.Concat(_rooms).ToList();

        PersonRowsStack.Children.Clear();
        foreach (var person in people)
        {
            var rowGrid = new Grid { Height = PersonRowTotalHeight };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NameColumnWidth) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var nameBox = new StackPanel
            {
                Spacing = 1,
                Padding = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var nameTop = new Grid();
            nameTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            nameTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = person.Name,
                FontSize = 12.5,
                FontWeight = person.IsMe ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(nameText, 0);
            nameTop.Children.Add(nameText);

            if (person.IsRoom)
            {
                string roomAddr = person.Address;
                var removeBtn = new Button
                {
                    Width = 20,
                    Height = 20,
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Content = new TextBlock
                    {
                        Text = "\uE711",
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 8.5,
                        Foreground = t.Text3Brush,
                    },
                };
                SchedulingHelpers.StyleQuietButton(removeBtn, t);
                ToolTipService.SetToolTip(removeBtn, $"Remove {person.Name}");
                removeBtn.Click += (_, _) => RemoveRoom(roomAddr);
                Grid.SetColumn(removeBtn, 1);
                nameTop.Children.Add(removeBtn);
            }

            nameBox.Children.Add(nameTop);

            string? subtitle = person.IsRoom
                ? (person.Note ?? person.Unknown)
                : (person.Unknown ?? person.Note);
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                nameBox.Children.Add(new TextBlock
                {
                    Text = subtitle,
                    FontSize = 10,
                    Foreground = t.Text3Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            string? tip = person.Unknown ?? person.Note;
            ToolTipService.SetToolTip(nameBox, tip is not null ? $"{person.Address}: {tip}" : person.Address);
            Grid.SetColumn(nameBox, 0);
            rowGrid.Children.Add(nameBox);

            var rowCanvas = BuildPersonTimelineCanvas(person, days, gridWidth, PersonRowHeight, t);
            rowCanvas.VerticalAlignment = VerticalAlignment.Center;
            if (!string.IsNullOrEmpty(person.Unknown))
            {
                ToolTipService.SetToolTip(rowCanvas, person.Unknown);
            }
            Grid.SetColumn(rowCanvas, 1);
            rowGrid.Children.Add(rowCanvas);

            PersonRowsStack.Children.Add(rowGrid);
        }

        // 3. Slots overlay over all person rows
        double overlayHeight = Math.Max(PersonRowTotalHeight, people.Count * PersonRowTotalHeight) + TickRoom;
        SlotsOverlayCanvas.Width = gridWidth;
        SlotsOverlayCanvas.Height = overlayHeight;
        SlotsOverlayCanvas.Children.Clear();
        DrawSlotsOverlay(days, gridWidth, overlayHeight, colSlotWidth, t);

        // 4. Recipient working-day row under user's row (compose mode when foreign zone)
        TheirDayRowHost.Children.Clear();
        if (ForAvailability && _theirZone is { } zone && zone.Source != ZoneSource.Mine)
        {
            TheirDayRowHost.Visibility = Visibility.Visible;
            var theirGrid = new Grid { Height = 26 };
            theirGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NameColumnWidth) });
            theirGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var left = new StackPanel
            {
                Spacing = 1,
                Padding = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            left.Children.Add(new TextBlock
            {
                Text = zone.Zone.City,
                FontSize = 11,
                Foreground = t.Text2Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            left.Children.Add(new TextBlock
            {
                Text = $"Their {SchedulingHelpers.FormatMinutesClock(zone.Hours.Start)} to {SchedulingHelpers.FormatMinutesClock(zone.Hours.End)}",
                FontSize = 10,
                Foreground = t.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(left, 0);
            theirGrid.Children.Add(left);

            var theirRow = new PersonRow(
                zone.Address,
                "Their day",
                false,
                false,
                [],
                null,
                zone.Hours,
                _theirOff,
                null);
            var bar = BuildPersonTimelineCanvas(theirRow, days, gridWidth, 12, t);
            bar.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(bar, 1);
            theirGrid.Children.Add(bar);

            ToolTipService.SetToolTip(theirGrid, $"{zone.Address}'s working day on their clock");
            TheirDayRowHost.Children.Add(theirGrid);
        }
        else
        {
            TheirDayRowHost.Visibility = Visibility.Collapsed;
        }
    }

    private static Canvas BuildPersonTimelineCanvas(
        PersonRow person,
        WorkingDay[] days,
        double totalWidth,
        double rowHeight,
        GraphiteTheme t)
    {
        var canvas = new Canvas
        {
            Width = totalWidth,
            Height = rowHeight,
        };

        int count = Math.Max(days.Length, 1);
        double colSlotWidth = totalWidth / count;
        var busyFillBrush = new SolidColorBrush(SchedulingHelpers.BusyFill(t, person.IsRoom));
        var busyBarBrush = new SolidColorBrush(SchedulingHelpers.BusyBar(t, person.IsRoom));
        var oooBrush = new SolidColorBrush(SchedulingHelpers.WithAlpha(SchedulingHelpers.BusyBar(t, person.IsRoom), 0x8C));
        var elsewhereBrush = new SolidColorBrush(SchedulingHelpers.WithAlpha(SchedulingHelpers.BusyBar(t, person.IsRoom), 0x99));

        for (int i = 0; i < days.Length; i++)
        {
            var day = days[i];
            double colX = i * colSlotWidth + 2;
            double colW = Math.Max(4, colSlotWidth - 4);

            var colCanvas = new Canvas
            {
                Width = colW,
                Height = rowHeight,
                Clip = new RectangleGeometry { Rect = new Rect(0, 0, colW, rowHeight) },
            };

            // Base day background
            colCanvas.Children.Add(new Border
            {
                Width = colW,
                Height = rowHeight,
                CornerRadius = new CornerRadius(5),
                Background = t.BgBrush,
            });

            // Unknown busy times -> diagonal hatching (\)
            if (person.Unknown is not null)
            {
                for (double x = 0; x < colW + rowHeight; x += 8)
                {
                    colCanvas.Children.Add(new Line
                    {
                        X1 = x,
                        Y1 = 0,
                        X2 = x - rowHeight,
                        Y2 = rowHeight,
                        Stroke = t.LineBrush,
                        StrokeThickness = 1,
                    });
                }
            }

            // Outside working hours -> shaded band with opposite diagonal lines (/)
            foreach (var off in person.OutsideHours)
            {
                if (!TrySpan(off.Start, off.End, day, colW, out double rx, out double rw)) continue;
                var shadeHost = new Canvas
                {
                    Width = rw,
                    Height = rowHeight,
                    Clip = new RectangleGeometry { Rect = new Rect(0, 0, rw, rowHeight) },
                };
                shadeHost.Children.Add(new Rectangle
                {
                    Width = rw,
                    Height = rowHeight,
                    Fill = t.HoverFillBrush,
                });
                for (double x = -rowHeight; x < rw; x += 7)
                {
                    shadeHost.Children.Add(new Line
                    {
                        X1 = x,
                        Y1 = 0,
                        X2 = x + rowHeight,
                        Y2 = rowHeight,
                        Stroke = t.Line2Brush,
                        StrokeThickness = 1,
                    });
                }
                Canvas.SetLeft(shadeHost, rx);
                Canvas.SetTop(shadeHost, 0);
                colCanvas.Children.Add(shadeHost);
            }

            // Busy blocks
            foreach (var b in person.Busy)
            {
                if (!TrySpan(b.Start, b.End, day, colW, out double rx, out double rw)) continue;

                if (b.Kind == BusyKind.Elsewhere)
                {
                    var outline = new Border
                    {
                        Width = rw,
                        Height = rowHeight,
                        CornerRadius = new CornerRadius(4),
                        BorderBrush = elsewhereBrush,
                        BorderThickness = new Thickness(1),
                    };
                    Canvas.SetLeft(outline, rx);
                    Canvas.SetTop(outline, 0);
                    colCanvas.Children.Add(outline);
                }
                else
                {
                    var blockHost = new Canvas
                    {
                        Width = rw,
                        Height = rowHeight,
                        Clip = new RectangleGeometry { Rect = new Rect(0, 0, rw, rowHeight) },
                    };

                    blockHost.Children.Add(new Border
                    {
                        Width = rw,
                        Height = rowHeight,
                        CornerRadius = new CornerRadius(4),
                        Background = b.Kind == BusyKind.OutOfOffice ? oooBrush : busyFillBrush,
                    });

                    if (b.Kind == BusyKind.Tentative)
                    {
                        for (double x = 0; x < rw + rowHeight; x += 8)
                        {
                            blockHost.Children.Add(new Line
                            {
                                X1 = x,
                                Y1 = 0,
                                X2 = x - rowHeight,
                                Y2 = rowHeight,
                                Stroke = t.BgBrush,
                                StrokeThickness = 2.5,
                            });
                        }
                    }

                    // 3px leading indicator bar
                    blockHost.Children.Add(new Rectangle
                    {
                        Width = Math.Min(3, rw),
                        Height = rowHeight,
                        Fill = busyBarBrush,
                    });

                    Canvas.SetLeft(blockHost, rx);
                    Canvas.SetTop(blockHost, 0);
                    colCanvas.Children.Add(blockHost);
                }
            }

            // Column border frame
            colCanvas.Children.Add(new Border
            {
                Width = colW,
                Height = rowHeight,
                CornerRadius = new CornerRadius(5),
                BorderBrush = t.Line2Brush,
                BorderThickness = new Thickness(0.75),
            });

            Canvas.SetLeft(colCanvas, colX);
            Canvas.SetTop(colCanvas, 0);
            canvas.Children.Add(colCanvas);
        }

        return canvas;
    }

    private void DrawSlotsOverlay(
        WorkingDay[] days,
        double totalWidth,
        double overlayHeight,
        double colSlotWidth,
        GraphiteTheme t)
    {
        double bandTop = 2;
        double bandHeight = Math.Max(16, overlayHeight - TickRoom - 4);
        var accentFill = new SolidColorBrush(SchedulingHelpers.WithAlpha(t.Accent, 0x3D));
        var holdFill = new SolidColorBrush(SchedulingHelpers.WithAlpha(t.Accent, 0x30));
        var neutralFill = t.FocusFillBrush;

        var pickedStarts = _holding
            ? _picked.Select(p => p.Start).ToHashSet()
            : null;

        for (int dayIdx = 0; dayIdx < days.Length; dayIdx++)
        {
            var day = days[dayIdx];
            double colX = dayIdx * colSlotWidth + 2;
            double colW = Math.Max(4, colSlotWidth - 4);

            for (int n = 0; n < _slots.Length; n++)
            {
                var slot = _slots[n];
                if (!TrySpan(slot.Start, slot.End, day, colW, out double rx, out double rw)) continue;

                double left = colX + rx;
                int capturedIndex = n;

                if (pickedStarts is not null)
                {
                    bool isPicked = pickedStarts.Contains(slot.Start);
                    bool isCursor = n == _selectedSlot;

                    var box = new Border
                    {
                        Width = rw,
                        Height = bandHeight,
                        CornerRadius = new CornerRadius(4),
                        Background = isPicked ? holdFill : neutralFill,
                        BorderBrush = isCursor || isPicked ? t.AccentBrush : t.LineBrush,
                        BorderThickness = new Thickness(isCursor ? 2 : isPicked ? 1.5 : 1),
                    };

                    if (isPicked)
                    {
                        box.Child = new TextBlock
                        {
                            Text = "✓",
                            FontSize = 10.5,
                            FontWeight = FontWeights.Bold,
                            Foreground = t.AccentBrush,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                    }

                    box.PointerPressed += (_, e) =>
                    {
                        e.Handled = true;
                        _selectedSlot = capturedIndex;
                        TogglePickAtCursor();
                    };

                    Canvas.SetLeft(box, left);
                    Canvas.SetTop(box, bandTop);
                    SlotsOverlayCanvas.Children.Add(box);
                }
                else if (ListsStretches)
                {
                    var band = new Border
                    {
                        Width = rw,
                        Height = bandHeight,
                        CornerRadius = new CornerRadius(4),
                        Background = neutralFill,
                        IsHitTestVisible = false,
                    };
                    Canvas.SetLeft(band, left);
                    Canvas.SetTop(band, bandTop);
                    SlotsOverlayCanvas.Children.Add(band);
                }
                else if (n == _selectedSlot)
                {
                    var selectedBox = new Border
                    {
                        Width = rw,
                        Height = bandHeight,
                        CornerRadius = new CornerRadius(5),
                        Background = accentFill,
                        BorderBrush = t.AccentBrush,
                        BorderThickness = new Thickness(2),
                    };
                    Canvas.SetLeft(selectedBox, left);
                    Canvas.SetTop(selectedBox, bandTop);
                    SlotsOverlayCanvas.Children.Add(selectedBox);
                }
                else
                {
                    var tick = new Border
                    {
                        Width = Math.Max(rw, 4),
                        Height = 4,
                        CornerRadius = new CornerRadius(2),
                        Background = t.Text3Brush,
                    };
                    tick.PointerPressed += (_, e) =>
                    {
                        e.Handled = true;
                        _selectedSlot = capturedIndex;
                        RenderAll();
                    };
                    Canvas.SetLeft(tick, left);
                    Canvas.SetTop(tick, bandTop + bandHeight + 3);
                    SlotsOverlayCanvas.Children.Add(tick);
                }
            }
        }
    }

    private void RenderSlotsStrip()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        SlotsStripStack.Children.Clear();

        if (_slots.Length == 0 || ListsStretches)
        {
            SlotsStripBorder.Visibility = Visibility.Collapsed;
            return;
        }

        SlotsStripBorder.Visibility = Visibility.Visible;
        SlotsStripHeader.Text = _holding
            ? $"CANDIDATE TIMES ({_picked.Count}/{MaxHolds} HELD · CLICK OR SPACE TO TOGGLE)"
            : $"SUGGESTED TIMES ({_slots.Length})";

        var pickedStarts = _holding ? _picked.Select(p => p.Start).ToHashSet() : null;
        int limit = Math.Min(_slots.Length, 16);

        for (int i = 0; i < limit; i++)
        {
            int idx = i;
            var slot = _slots[i];
            bool isSelected = i == _selectedSlot;
            bool isPicked = pickedStarts?.Contains(slot.Start) == true;

            var startLocal = DateTimeOffset.FromUnixTimeSeconds(slot.Start).ToLocalTime();
            string label = $"{startLocal:ddd d} · {SchedulingHelpers.FormatClock(slot.Start)}–{SchedulingHelpers.FormatClock(slot.End)}";
            if (isPicked) label = $"✓ {label}";

            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 4, 9, 4),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                BorderBrush = isSelected || isPicked ? t.AccentBrush : t.LineBrush,
                Background = isPicked
                    ? new SolidColorBrush(SchedulingHelpers.WithAlpha(t.Accent, 0x26))
                    : isSelected
                        ? t.FocusFillBrush
                        : t.RaiseBrush,
                Child = new TextBlock
                {
                    Text = label,
                    FontSize = 11.5,
                    FontWeight = isSelected || isPicked ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = isSelected || isPicked ? t.TextBrush : t.Text2Brush,
                },
            };

            chip.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                _selectedSlot = idx;
                if (_holding)
                {
                    TogglePickAtCursor();
                }
                else
                {
                    RenderAll();
                }
            };

            SlotsStripStack.Children.Add(chip);
        }
    }

    private static bool TrySpan(long start, long end, WorkingDay day, double colWidth, out double x, out double width)
    {
        long a = Math.Max(start, day.Start);
        long b = Math.Min(end, day.End);
        if (a >= b)
        {
            x = 0;
            width = 0;
            return false;
        }

        long span = Math.Max(day.End - day.Start, 1);
        double x1 = colWidth * (a - day.Start) / span;
        double x2 = colWidth * (b - day.Start) / span;
        x = x1;
        width = Math.Max(x2 - x1, 2);
        return true;
    }

    // MARK: - User Actions

    private void MoveSelection(int delta)
    {
        if (_slots.Length == 0 || ListsStretches) return;
        _selectedSlot = Math.Clamp(_selectedSlot + delta, 0, _slots.Length - 1);
        RenderAll();
    }

    private void StepLength(int delta)
    {
        long? next = delta < 0
            ? DurationSteps.LastOrDefault(v => v < _minutes)
            : DurationSteps.FirstOrDefault(v => v > _minutes);

        if (next is > 0 && next.Value != _minutes)
        {
            _minutes = next.Value;
            _picked.Clear();
            Suggest();
            RenderAll();
        }
    }

    private void ToggleHolding()
    {
        if (_holdChoice is null || _holdChoice.Reason is not null)
        {
            _model?.ShowToast(_holdChoice?.Reason ?? "Jolta can't hold times for this account");
            SyncToggleControls();
            return;
        }

        _holding = !_holding;
        _picked.Clear();
        _selectedSlot = 0;
        SyncToggleControls();
        Suggest();
        RenderAll();
    }

    private void TogglePickAtCursor()
    {
        if (_slots.Length == 0 || _selectedSlot < 0 || _selectedSlot >= _slots.Length) return;
        var slot = _slots[_selectedSlot];
        int existing = _picked.FindIndex(s => s.Start == slot.Start);
        if (existing >= 0)
        {
            _picked.RemoveAt(existing);
        }
        else if (_picked.Count < MaxHolds)
        {
            _picked.Add(slot);
            _picked.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        else
        {
            _model?.ShowToast($"Jolta holds up to {MaxHolds} times for one message");
        }

        RenderAll();
    }

    private void PickZone(string zoneName, string address)
    {
        if (_model is null) return;
        try
        {
            _model.Core.SetTheirZone(address, zoneName);
        }
        catch (Exception ex)
        {
            _model.ShowToast(SchedulingHelpers.FormatError(ex));
            return;
        }

        _ = LoadTheirZoneAsync(_sessionSeq);
    }

    private async Task OpenRoomPickerAsync()
    {
        if (_model is null || _themeStore is null || !CanAddRoom || _info is null || XamlRoot is null) return;

        var slot = _slots.Length > 0 && _selectedSlot >= 0 && _selectedSlot < _slots.Length
            ? _slots[_selectedSlot]
            : null;
        long fallbackStart = _info.Days.Length > 0
            ? _info.Days[0].Start
            : DateTimeOffset.Now.ToUnixTimeSeconds();

        var dialog = new RoomPickerDialog(
            _model,
            _themeStore,
            _info.AccountId,
            slot: slot,
            fallbackStart: fallbackStart,
            takenAddresses: _rooms.Select(r => r.Address))
        {
            XamlRoot = XamlRoot,
        };

        _roomDialogOpen = true;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            _roomDialogOpen = false;
        }

        if (!string.IsNullOrWhiteSpace(dialog.SelectedRoomAddress))
        {
            await AddRoomAsync(dialog.SelectedRoomAddress);
        }
    }

    private async Task AddRoomAsync(string address)
    {
        if (_model is null || _info is null || _info.Days.Length == 0) return;
        if (_rooms.Any(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase))) return;

        long seq = _sessionSeq;
        long firstStart = _info.Days[0].Start;
        long lastEnd = _info.Days[^1].End;

        _pendingRooms++;
        RenderHeaderAndFooter();

        try
        {
            var rows = await _model.Core.RoomAvailability(_info.AccountId, [address], firstStart, lastEnd);
            if (seq != _sessionSeq || !_isOpen) return;
            foreach (var row in rows)
            {
                if (!_rooms.Any(r => string.Equals(r.Address, row.Address, StringComparison.OrdinalIgnoreCase)))
                {
                    _rooms.Add(row);
                }
            }
            Suggest();
        }
        catch (Exception ex)
        {
            if (seq == _sessionSeq)
            {
                _model.ShowToast(SchedulingHelpers.FormatError(ex));
            }
        }
        finally
        {
            if (seq == _sessionSeq)
            {
                _pendingRooms = Math.Max(0, _pendingRooms - 1);
                RenderAll();
            }
        }
    }

    private void RemoveRoom(string address)
    {
        _rooms.RemoveAll(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase));
        Suggest();
        RenderAll();
    }

    private async Task PickSelectedAsync()
    {
        if (_model is null || _phase != PhaseKind.Ready || _info is null || _slots.Length == 0 || _pendingRooms > 0 || _lookingUpZone)
            return;

        var slot = _slots[Math.Clamp(_selectedSlot, 0, _slots.Length - 1)];

        switch (_purpose)
        {
            case PurposeKind.Thread:
                if (_onPropose is { } proposeCallback)
                {
                    Close();
                    proposeCallback(slot.Start, slot.End);
                }
                else
                {
                    long threadId = _threadId;
                    Close();
                    try
                    {
                        var draft = await _model.Core.ReplyProposing(threadId, slot.Start, slot.End, _model.UtcOffsetSeconds);
                        _model.RequestCompose(draft);
                    }
                    catch (Exception ex)
                    {
                        _model.ShowToast(SchedulingHelpers.FormatError(ex));
                    }
                }
                break;

            case PurposeKind.Invitation:
                {
                    var cb = _onPropose;
                    Close();
                    cb?.Invoke(slot.Start, slot.End);
                    break;
                }

            case PurposeKind.Compose when _holding:
                {
                    if (_picked.Count == 0) return;
                    var pickedSlots = _picked.Select(p => new TimeSlot(p.Start, p.End)).ToArray();
                    string? zone = _theirZone?.Zone.Zone;
                    string text;
                    try
                    {
                        text = _model.Core.HoldText(pickedSlots, zone);
                        if (_composeDraftId is { } draftId)
                        {
                            _model.Core.HoldTimes(draftId, _accountId, pickedSlots, zone);
                        }
                    }
                    catch (Exception ex)
                    {
                        _model.ShowToast(SchedulingHelpers.FormatError(ex));
                        return;
                    }

                    var insertCb = _onInsert;
                    Close();
                    insertCb?.Invoke(text, pickedSlots, zone);
                    break;
                }

            case PurposeKind.Compose:
                {
                    string? zone = _theirZone?.Zone.Zone;
                    string text;
                    try
                    {
                        text = _model.Core.AvailabilityText(_info, _minutes, zone);
                    }
                    catch (Exception ex)
                    {
                        _model.ShowToast(SchedulingHelpers.FormatError(ex));
                        return;
                    }

                    var insertCb = _onInsert;
                    Close();
                    insertCb?.Invoke(text, null, zone);
                    break;
                }

            case PurposeKind.People:
                {
                    var pickCb = _onPick;
                    string? roomAddress = _rooms.FirstOrDefault()?.Address;
                    Close();
                    pickCb?.Invoke(new TimeSlot(slot.Start, slot.End), roomAddress);
                    break;
                }
        }
    }

    private void InviteSelected()
    {
        if (_model is null || !OffersInvite || _phase != PhaseKind.Ready || _info is null || _slots.Length == 0 || _pendingRooms > 0)
            return;

        var slot = _slots[Math.Clamp(_selectedSlot, 0, _slots.Length - 1)];
        var guests = _info.People
            .Where(p => !p.IsMe && !p.IsRoom)
            .Select(p => new PersonRecord(p.Name, p.Address))
            .ToArray();
        var roomRecords = _rooms
            .Select(r => new PersonRecord(r.Name, r.Address))
            .ToArray();

        try
        {
            var draft = _model.Core.InviteDraft(_info.AccountId, _threadId, guests, roomRecords, slot.Start, slot.End);
            var inviteCb = _onInvite;
            Close();
            inviteCb?.Invoke(draft);
        }
        catch (Exception ex)
        {
            _model.ShowToast(SchedulingHelpers.FormatError(ex));
        }
    }

    private async Task TurnOnCalendarAsync()
    {
        if (_model is null || _turningOnCalendar) return;

        long seq = _sessionSeq;
        long accountId = _calendarOffAccountId;
        bool needsConsent = _calendarOffNeedsConsent;

        _turningOnCalendar = true;
        RenderAll();

        try
        {
            if (needsConsent)
            {
                var oauth = new OAuthCoordinator(_model);
                bool consented = await oauth.ConnectCalendarAsync(accountId);
                if (seq != _sessionSeq || !_isOpen) return;
                if (!consented)
                {
                    _turningOnCalendar = false;
                    RenderAll();
                    return;
                }
            }

            await _model.Core.SetCalendarEnabled(accountId, true);
            if (seq != _sessionSeq || !_isOpen) return;
            _turningOnCalendar = false;
            await LoadAsync(seq);
        }
        catch (Exception ex)
        {
            if (seq != _sessionSeq || !_isOpen) return;
            _turningOnCalendar = false;
            _model.ShowToast(SchedulingHelpers.FormatError(ex));
            RenderAll();
        }
    }

    // MARK: - UI Event Handlers

    private void OnBackdropPointerPressed(object sender, PointerRoutedEventArgs e) => Close();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
    private void OnShorterClick(object sender, RoutedEventArgs e) => StepLength(-1);
    private void OnLongerClick(object sender, RoutedEventArgs e) => StepLength(1);
    private void OnAddRoomClick(object sender, RoutedEventArgs e) => _ = OpenRoomPickerAsync();
    private void OnRetryClick(object sender, RoutedEventArgs e) => _ = LoadAsync(_sessionSeq);
    private void OnTurnOnCalendarClick(object sender, RoutedEventArgs e) => _ = TurnOnCalendarAsync();
    private void OnPickActionClick(object sender, RoutedEventArgs e) => _ = PickSelectedAsync();
    private void OnInviteActionClick(object sender, RoutedEventArgs e) => InviteSelected();

    private void OnTheirHoursToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggles || !_isOpen) return;
        _theirHours = TheirHoursToggle.IsOn;
        Suggest();
        RenderAll();
    }

    private void OnHoldToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggles || !_isOpen) return;
        if (HoldToggle.IsOn != _holding)
        {
            ToggleHolding();
        }
    }

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isOpen && _phase == PhaseKind.Ready)
        {
            RenderTimeline();
        }
    }
}
