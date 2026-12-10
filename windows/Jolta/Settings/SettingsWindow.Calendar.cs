using Jolta.Calendar;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    private static readonly (string Name, string Hex)[] CalendarSwatches =
    [
        ("Blue", "#4f6fae"),
        ("Green", "#3f8a5e"),
        ("Sand", "#8a7a5a"),
        ("Plum", "#9a5a8a"),
        ("Coral", "#c0504d"),
        ("Amber", "#d08a2e"),
        ("Teal", "#2e9aa8"),
        ("Indigo", "#7a6fd0"),
    ];

    private static readonly (string ShortLabel, string FullLabel)[] WorkingDayLabels =
    [
        ("M", "Monday"),
        ("T", "Tuesday"),
        ("W", "Wednesday"),
        ("T", "Thursday"),
        ("F", "Friday"),
        ("S", "Saturday"),
        ("S", "Sunday"),
    ];

    // Calendar page state
    private CalendarList _calendarList = new([], []);
    private readonly Dictionary<long, string> _calendarWorkingByAccount = new();
    private readonly Dictionary<long, (string Text, bool IsError)> _calendarAccountMessages = new();
    private string _newLocalCalendarName = "";
    private string _newLocalCalendarColor = CalendarSwatches[0].Hex;
    private (string Text, bool IsError)? _localCalendarStatus;
    private string _subscribeUrlDraft = "";
    private bool _subscribingCalendar;
    private (string Text, bool IsError)? _subscribeStatus;
    private long? _defaultCalendarId;
    private long _defaultEventLengthMinutes = 30;
    private bool _fileResponses;
    private string? _calendarDefaultsError;
    private WorkingHoursInfo? _workingHours;
    private bool _workingHoursCustom;
    private string? _workingHoursError;
    private string _zoomLinkSaved = "";
    private string _zoomLinkDraft = "";
    private string? _zoomLinkError;
    private string? _zoomLinkStatus;
    private List<AwayInfo> _awayAccounts = [];
    private readonly HashSet<long> _turningOffAwayIds = new();
    private (string Text, bool IsError)? _awayStatus;
    private string? _calendarLoadError;

    // =========================================================================
    // MARK: - Calendar Page
    // =========================================================================

    private void LoadCalendarData(bool checkAway = false)
    {
        try
        {
            _calendarList = _model.Core.Calendars();
            _calendarLoadError = null;
        }
        catch (Exception ex)
        {
            _calendarList = new([], []);
            _calendarLoadError = FormatCoreError(ex);
        }

        try
        {
            _defaultCalendarId = _model.Core.DefaultCalendar();
            _defaultEventLengthMinutes = _model.Core.DefaultEventLength();
            _fileResponses = _model.Core.FileResponses();
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
        }

        try
        {
            var custom = _model.Core.WorkingHours();
            _workingHoursCustom = custom is not null;
            _workingHours = custom ?? _model.Core.StandardWorkingHours();
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursCustom = false;
            _workingHours = new WorkingHoursInfo([true, true, true, true, true, false, false], 9 * 60, 17 * 60, TimeZoneInfo.Local.Id);
            _workingHoursError = FormatCoreError(ex);
        }

        try
        {
            string savedZoom = _model.Core.ZoomLink() ?? "";
            if (_zoomLinkDraft == _zoomLinkSaved)
            {
                _zoomLinkDraft = savedZoom;
            }
            _zoomLinkSaved = savedZoom;
        }
        catch (Exception ex)
        {
            _zoomLinkError = FormatCoreError(ex);
        }

        try
        {
            _awayAccounts = [.. _model.Core.AwayAccounts()];
        }
        catch (Exception ex)
        {
            _awayAccounts = [];
            _awayStatus = (FormatCoreError(ex), true);
        }

        if (checkAway)
        {
            try { _model.Core.CheckAway(); } catch { }
        }
    }

    private void BuildCalendarPage()
    {
        if (!string.IsNullOrEmpty(_calendarLoadError))
        {
            PageContainer.Children.Add(MakeSection("Calendar", [MakeMessageBlock(_calendarLoadError, isError: true)]));
        }

        // 1. Accounts
        var accountRows = new List<UIElement>();
        if (_calendarList.Accounts.Length == 0)
        {
            accountRows.Add(MakeInfoRow("No accounts yet", "Add an account in Settings, or subscribe to a calendar below."));
        }
        else
        {
            foreach (var acct in _calendarList.Accounts)
            {
                long accountId = acct.Account.Id;
                bool working = _calendarWorkingByAccount.TryGetValue(accountId, out var workingText);
                bool hasMsg = _calendarAccountMessages.TryGetValue(accountId, out var acctMsg);
                string detail = working
                    ? workingText!
                    : hasMsg
                        ? acctMsg.Text
                        : FormatCalendarAccountDetail(acct);
                bool detailErr = !working && hasMsg && acctMsg.IsError;

                var controls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var captured = acct;
                if (acct.NeedsConsent && !acct.CalendarOn)
                {
                    controls.Children.Add(MakeSmallButton(
                        working ? "Connecting…" : "Connect Calendar",
                        () => _ = SetAccountCalendarEnabledAsync(captured, on: true),
                        enabled: !working));
                }

                var toggle = MakeToggleSwitch(
                    acct.CalendarOn,
                    on =>
                    {
                        if (on == captured.CalendarOn) return;
                        _ = SetAccountCalendarEnabledAsync(captured, on);
                    },
                    enabled: !working);
                controls.Children.Add(toggle);

                accountRows.Add(MakeSettingRow(acct.Account.Address, detail, controls, detailIsError: detailErr));
            }
        }

        PageContainer.Children.Add(MakeSection(
            "Accounts",
            accountRows,
            footer: "Calendar is off for every account until you turn it on. Turning it off removes the account's calendars from Jolta; the server keeps them."));

        // 2. Per-account synced calendar lists
        foreach (var acct in _calendarList.Accounts)
        {
            if (!acct.CalendarOn || acct.Calendars.Length == 0) continue;
            var rows = acct.Calendars.Select(BuildCalendarRow).ToList();
            PageContainer.Children.Add(MakeSection(acct.Account.Address, rows));
        }

        // 3. On this PC only (local calendars + create form)
        var localCalendars = _calendarList.OtherCalendars.Where(c => c.Kind != CalendarKind.Webcal).ToList();
        var localRows = localCalendars.Select(BuildCalendarRow).ToList();
        localRows.Add(BuildNewLocalCalendarRow());
        PageContainer.Children.Add(MakeSection(
            "On this PC only",
            localRows,
            footer: "Events in a calendar on this PC stay here: they don't reach your phone or any server."));

        // 4. Subscriptions (webcal:// / https://)
        var subscriptions = _calendarList.OtherCalendars.Where(c => c.Kind == CalendarKind.Webcal).ToList();
        var subRows = new List<UIElement>();
        foreach (var sub in subscriptions)
        {
            subRows.Add(BuildCalendarRow(sub));
        }
        subRows.Add(BuildSubscribeCalendarRow());
        PageContainer.Children.Add(MakeSection(
            "Subscriptions",
            subRows,
            footer: "Subscriptions are read-only. Jolta checks webcal:// and https:// feeds for changes every few hours."));

        // 5. New events defaults
        var writable = _calendarList.Accounts
            .SelectMany(a => a.Calendars)
            .Concat(_calendarList.OtherCalendars)
            .Where(c => c.Writable)
            .ToList();

        var calOptions = new List<(string Label, long Value)>();
        if (_defaultCalendarId is null || !writable.Any(c => c.Id == _defaultCalendarId.Value))
        {
            calOptions.Add(("None", -1L));
        }
        foreach (var c in writable)
        {
            calOptions.Add((c.Name, c.Id));
        }
        long selectedCalId = _defaultCalendarId is { } defId && writable.Any(c => c.Id == defId) ? defId : -1L;
        var defaultCalCombo = MakeComboBox(calOptions, selectedCalId, SetDefaultCalendar);
        defaultCalCombo.IsEnabled = writable.Count > 0;

        var durationValues = new List<long> { 15, 30, 45, 60, 90, 120 };
        if (_defaultEventLengthMinutes > 0 && !durationValues.Contains(_defaultEventLengthMinutes))
        {
            durationValues.Add(_defaultEventLengthMinutes);
            durationValues.Sort();
        }
        var durationOptions = durationValues
            .Select(m => (FormatEventLengthLabel(m), m))
            .ToList();
        var durationCombo = MakeComboBox(durationOptions, _defaultEventLengthMinutes, SetDefaultEventLength);

        var newEventRows = new List<UIElement>
        {
            MakeSettingRow("Default calendar", "C and double-click make events here.", defaultCalCombo),
            MakeSettingRow("Default length", "How long a new event lasts.", durationCombo),
        };
        if (!string.IsNullOrEmpty(_calendarDefaultsError))
        {
            newEventRows.Add(MakeMessageBlock(_calendarDefaultsError, isError: true));
        }
        PageContainer.Children.Add(MakeSection("New events", newEventRows));

        // 6. Zoom / Video Calls
        var zoomRows = new List<UIElement>();
        var zoomControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var zoomBox = MakeTextBox(_zoomLinkDraft, "https://zoom.us/j/…", width: 220, mono: true);
        var zoomSaveBtn = MakeSmallButton(
            "Save",
            SaveZoomLink,
            enabled: !string.Equals(_zoomLinkDraft.Trim(), _zoomLinkSaved, StringComparison.Ordinal));
        zoomBox.TextChanged += (_, _) =>
        {
            _zoomLinkDraft = zoomBox.Text;
            zoomSaveBtn.IsEnabled = !string.Equals(_zoomLinkDraft.Trim(), _zoomLinkSaved, StringComparison.Ordinal);
        };
        zoomBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                SaveZoomLink();
            }
        };
        zoomControls.Children.Add(zoomBox);
        zoomControls.Children.Add(zoomSaveBtn);
        if (!string.IsNullOrEmpty(_zoomLinkSaved))
        {
            zoomControls.Children.Add(MakeSmallButton("Clear", ClearZoomLink));
        }

        string zoomDetail = !string.IsNullOrEmpty(_zoomLinkError)
            ? _zoomLinkError
            : !string.IsNullOrEmpty(_zoomLinkStatus)
                ? _zoomLinkStatus
                : "Add video call offers it as Zoom in every calendar.";
        zoomRows.Add(MakeSettingRow(
            "Zoom personal link",
            zoomDetail,
            zoomControls,
            detailIsError: !string.IsNullOrEmpty(_zoomLinkError)));

        zoomRows.Add(MakeInfoRow(
            "Automatic meeting links",
            "Google Meet links are generated automatically on Google calendars and Microsoft Teams links on Microsoft 365 calendars when you add a video call."));

        PageContainer.Children.Add(MakeSection(
            "Zoom",
            zoomRows,
            footer: "Zoom suggests this link only for people you meet regularly: anyone who has it can join while you're in another meeting on it."));

        // 7. Invitations
        var fileResponsesToggle = MakeToggleSwitch(_fileResponses, SetFileResponses);
        PageContainer.Children.Add(MakeSection(
            "Invitations",
            [MakeSettingRow(
                "File responses automatically",
                "Replies to your meetings that only say yes, no or maybe go to the archive. Replies with a note stay in the inbox.",
                fileResponsesToggle)]));

        // 8. Out of office
        var awayRows = new List<UIElement>
        {
            MakeSettingRow(
                "Set out of office",
                "Set automatic replies on Microsoft 365 and add an out-of-office event across your calendars.",
                MakeSmallButton("Set Out of Office…", OpenAwaySheet)),
        };

        if (_awayAccounts.Count == 0)
        {
            awayRows.Add(MakeInfoRow(
                "No Google or Microsoft 365 accounts",
                "Jolta reads automatic replies from Gmail and Microsoft 365 accounts."));
        }
        else
        {
            foreach (var row in _awayAccounts)
            {
                var captured = row;
                bool turningOff = _turningOffAwayIds.Contains(row.AccountId);

                var rightControls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                rightControls.Children.Add(MakeAwayStateBadge(row.State));

                if (row.State is AwayState.CalendarOff)
                {
                    var calAcct = _calendarList.Accounts.FirstOrDefault(a => a.Account.Id == row.AccountId);
                    if (calAcct is not null)
                    {
                        bool acctBusy = _calendarWorkingByAccount.ContainsKey(row.AccountId);
                        rightControls.Children.Add(MakeSmallButton(
                            acctBusy ? "Turning on…" : "Turn On Calendar",
                            () => _ = SetAccountCalendarEnabledAsync(calAcct, on: true),
                            enabled: !acctBusy));
                    }
                }
                else if (!row.Editable)
                {
                    string btnLabel = string.IsNullOrWhiteSpace(row.SettingsTitle) ? "Open Settings" : row.SettingsTitle;
                    rightControls.Children.Add(MakeSmallButton(btnLabel, () => OpenExternalUrl(captured.SettingsUrl)));
                }
                else if (row.State is AwayState.On)
                {
                    rightControls.Children.Add(MakeSmallButton(
                        turningOff ? "Turning off…" : "Turn Off",
                        () => _ = TurnOffAwayAsync(captured),
                        enabled: !turningOff));
                }
                else
                {
                    rightControls.Children.Add(MakeSmallButton("Edit…", OpenAwaySheet));
                }

                awayRows.Add(MakeSettingRow(row.Address, row.Detail, rightControls));
            }
        }

        if (_awayStatus is { } awayMsg)
        {
            awayRows.Add(MakeMessageBlock(awayMsg.Text, isError: awayMsg.IsError));
        }

        PageContainer.Children.Add(MakeSection(
            "Out of office",
            awayRows,
            footer: "Jolta shows a line over the mail list while automatic replies are on. On Microsoft 365 it sets them and turns them off; Gmail's vacation responder is changed in Gmail. Turning out of office off early also ends its events now."));

        // 9. Working hours
        if (_workingHours is not null)
        {
            PageContainer.Children.Add(MakeSection(
                "Working hours",
                [BuildWorkingHoursBlock(_workingHours)],
                footer: "Find a time and Insert my availability suggest times inside these hours. Until you set them, Jolta uses your Outlook working hours on Microsoft 365, else Monday to Friday, 9:00 to 17:00."));
        }
    }

    private UIElement BuildCalendarRow(CalendarInfo info)
    {
        var t = _themeStore.Active;
        long calId = info.Id;

        var rowGrid = new Grid
        {
            Padding = new Thickness(16, 10, 16, 10),
            ColumnSpacing = 12,
            MinHeight = 48,
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var swatchBtn = MakeCalendarColorButton(info.Color, includeServerDefault: info.AccountId is not null, hex =>
        {
            RunCalendarMutation(() => _model.Core.SetCalendarColor(calId, hex));
        });
        Grid.SetColumn(swatchBtn, 0);
        rowGrid.Children.Add(swatchBtn);

        var meta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = info.Name,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        string summary;
        bool hasSyncErr = !string.IsNullOrWhiteSpace(info.SyncError);
        if (hasSyncErr)
        {
            summary = info.SyncError!;
        }
        else
        {
            summary = info.Events == 1 ? "1 event" : $"{info.Events} events";
            if (info.Synced is { } syncedUnix)
            {
                summary += $", synced {FormatTimestamp(syncedUnix)}";
            }
        }

        meta.Children.Add(new TextBlock
        {
            Text = summary,
            FontSize = 12,
            Foreground = hasSyncErr ? t.DangerTextBrush : t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        Grid.SetColumn(meta, 1);
        rowGrid.Children.Add(meta);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (info.Kind == CalendarKind.Local && _calendarList.Accounts.Length > 0)
        {
            var accounts = _calendarList.Accounts.Select(a => a.Account).ToList();
            var fromOptions = new List<(string Label, long Value)>();
            if (info.SendFrom is null || !accounts.Any(a => a.Id == info.SendFrom.Value))
            {
                fromOptions.Add(("Invitations from…", -1L));
            }
            foreach (var a in accounts)
            {
                fromOptions.Add((a.Address, a.Id));
            }
            long currentFrom = info.SendFrom is { } sf && accounts.Any(a => a.Id == sf) ? sf : -1L;
            var fromCombo = MakeComboBox(fromOptions, currentFrom, accId =>
            {
                if (accId >= 0)
                {
                    RunCalendarMutation(() => _model.Core.SetSendFrom(calId, accId));
                }
            });
            fromCombo.MinWidth = 140;
            fromCombo.MaxWidth = 180;
            ToolTipService.SetToolTip(fromCombo, "The account Jolta emails this calendar's guests from");
            right.Children.Add(fromCombo);
        }

        right.Children.Add(MakeCompactCheckBox("Show", info.Shown, "Show this calendar and sync it", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarShown(calId, on))));
        right.Children.Add(MakeCompactCheckBox("Busy", info.CountsAsBusy, "Counts as busy: its events block time", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarBusy(calId, on))));
        right.Children.Add(MakeCompactCheckBox("Remind", info.Notify, "Show reminders for this calendar's events", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarNotify(calId, on))));

        if (info.AccountId is null)
        {
            var captured = info;
            var removeBtn = MakeDangerButton("Remove", () => _ = RemoveCalendarAsync(captured));
            ToolTipService.SetToolTip(removeBtn, "Remove this calendar");
            right.Children.Add(removeBtn);
        }

        Grid.SetColumn(right, 2);
        rowGrid.Children.Add(right);
        return rowGrid;
    }

    private UIElement BuildNewLocalCalendarRow()
    {
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var colorBtn = MakeCalendarColorButton(_newLocalCalendarColor, includeServerDefault: false, hex =>
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                _newLocalCalendarColor = hex;
                RebuildCurrentPage();
            }
        });
        controls.Children.Add(colorBtn);

        var nameBox = MakeTextBox(_newLocalCalendarName, "Name", width: 160);
        var createBtn = MakeSmallButton(
            "Create",
            CreateLocalCalendar,
            enabled: !string.IsNullOrWhiteSpace(_newLocalCalendarName));
        nameBox.TextChanged += (_, _) =>
        {
            _newLocalCalendarName = nameBox.Text;
            createBtn.IsEnabled = !string.IsNullOrWhiteSpace(_newLocalCalendarName);
        };
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && !string.IsNullOrWhiteSpace(_newLocalCalendarName))
            {
                e.Handled = true;
                CreateLocalCalendar();
            }
        };

        controls.Children.Add(nameBox);
        controls.Children.Add(createBtn);

        string detail = _localCalendarStatus?.Text ?? "For private plans, or when you have no calendar account.";
        bool isErr = _localCalendarStatus?.IsError == true;
        return MakeSettingRow("New calendar on this PC", detail, controls, detailIsError: isErr);
    }

    private UIElement BuildSubscribeCalendarRow()
    {
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var urlBox = MakeTextBox(_subscribeUrlDraft, "webcal://", width: 210, mono: true);
        urlBox.IsEnabled = !_subscribingCalendar;
        var subBtn = MakeSmallButton(
            _subscribingCalendar ? "Adding…" : "Add",
            () => _ = SubscribeCalendarAsync(),
            enabled: !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft));
        urlBox.TextChanged += (_, _) =>
        {
            _subscribeUrlDraft = urlBox.Text;
            subBtn.IsEnabled = !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft);
        };
        urlBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft))
            {
                e.Handled = true;
                _ = SubscribeCalendarAsync();
            }
        };

        controls.Children.Add(urlBox);
        controls.Children.Add(subBtn);

        string detail = _subscribeStatus?.Text ?? "A feed address such as webcal://… from a holiday or sports calendar.";
        bool isErr = _subscribeStatus?.IsError == true;
        return MakeSettingRow("Add a calendar subscription", detail, controls, detailIsError: isErr);
    }

    private UIElement BuildWorkingHoursBlock(WorkingHoursInfo hours)
    {
        var t = _themeStore.Active;
        var panel = new StackPanel { Spacing = 10 };

        // Top row: M T W T F S S day pills on left, Start..End pickers on right (matching macOS WorkingHoursRow)
        var topRow = new Grid { ColumnSpacing = 12 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var daysRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (int i = 0; i < WorkingDayLabels.Length; i++)
        {
            int dayIdx = i;
            bool isOn = dayIdx < hours.Days.Length && hours.Days[dayIdx];
            var dayBtn = new Button
            {
                Content = WorkingDayLabels[dayIdx].ShortLabel,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Width = 28,
                Height = 26,
                Padding = new Thickness(0),
                Background = isOn ? t.FocusFillBrush : t.TransparentBrush,
                BorderBrush = t.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Foreground = isOn ? t.TextBrush : t.Text3Brush,
            };
            ToolTipService.SetToolTip(dayBtn, WorkingDayLabels[dayIdx].FullLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dayBtn, WorkingDayLabels[dayIdx].FullLabel);
            dayBtn.Click += (_, _) => ToggleWorkingDay(dayIdx, !isOn);
            daysRow.Children.Add(dayBtn);
        }
        Grid.SetColumn(daysRow, 0);
        topRow.Children.Add(daysRow);

        var timesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var startOptions = BuildTimeOfDayOptions(hours.Start, includeEndOfDay: false);
        var startCombo = MakeComboBox(startOptions, hours.Start, startMin =>
        {
            if (_workingHours is null || _workingHours.Start == startMin) return;
            SaveWorkingHours(_workingHours with { Start = startMin });
        });
        startCombo.MinWidth = 96;
        timesRow.Children.Add(startCombo);

        timesRow.Children.Add(new TextBlock
        {
            Text = "to",
            FontSize = 12,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var endOptions = BuildTimeOfDayOptions(hours.End, includeEndOfDay: true);
        var endCombo = MakeComboBox(endOptions, hours.End, endMin =>
        {
            if (_workingHours is null || _workingHours.End == endMin) return;
            SaveWorkingHours(_workingHours with { End = endMin });
        });
        endCombo.MinWidth = 96;
        timesRow.Children.Add(endCombo);

        Grid.SetColumn(timesRow, 2);
        topRow.Children.Add(timesRow);
        panel.Children.Add(topRow);

        var bottomRow = new Grid { ColumnSpacing = 12 };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string zoneText = string.IsNullOrWhiteSpace(hours.Zone) ? TimeZoneInfo.Local.Id : hours.Zone;
        string statusLine = !string.IsNullOrEmpty(_workingHoursError)
            ? _workingHoursError
            : _workingHoursCustom
                ? $"Set here, in {zoneText}."
                : $"Not set; these are the defaults, in {zoneText}.";
        var statusText = new TextBlock
        {
            Text = statusLine,
            FontSize = 12,
            Foreground = !string.IsNullOrEmpty(_workingHoursError) ? t.DangerTextBrush : t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(statusText, 0);
        bottomRow.Children.Add(statusText);

        if (_workingHoursCustom)
        {
            var resetBtn = MakeSmallButton("Use Defaults", ResetWorkingHours);
            Grid.SetColumn(resetBtn, 1);
            bottomRow.Children.Add(resetBtn);
        }

        panel.Children.Add(bottomRow);
        return MakeBlock(panel);
    }

    private Button MakeCalendarColorButton(string? currentHex, bool includeServerDefault, Action<string?> onPick)
    {
        var t = _themeStore.Active;
        var swatchRect = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(3),
            Background = CalendarColorHelper.BarBrush(currentHex, t),
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(0.5),
        };

        var flyout = new MenuFlyout();
        foreach (var (name, hex) in CalendarSwatches)
        {
            string capturedHex = hex;
            var item = new MenuFlyoutItem { Text = $"{name} ({hex})" };
            item.Click += (_, _) => onPick(capturedHex);
            flyout.Items.Add(item);
        }

        if (includeServerDefault)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var resetItem = new MenuFlyoutItem { Text = "The Server's Color" };
            resetItem.Click += (_, _) => onPick(null);
            flyout.Items.Add(resetItem);
        }

        var btn = new Button
        {
            Content = swatchRect,
            Flyout = flyout,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Background = t.TransparentBrush,
            BorderBrush = t.Line2Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(btn, "Calendar color");
        return btn;
    }

    private CheckBox MakeCompactCheckBox(string label, bool isChecked, string tooltip, Action<bool> onChanged)
    {
        var t = _themeStore.Active;
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            FontSize = 12,
            Foreground = t.Text2Brush,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(cb, tooltip);
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private Border MakeAwayStateBadge(AwayState state)
    {
        var t = _themeStore.Active;
        var (text, fg) = state switch
        {
            AwayState.On => ("On", t.WarningTextBrush),
            AwayState.Later => ("Scheduled", t.AccentTextBrush),
            AwayState.CalendarOff => ("Calendar off", t.Text3Brush),
            AwayState.Unknown => ("Unknown", t.Text3Brush),
            _ => ("Off", t.Text3Brush),
        };
        return new Border
        {
            Background = t.KbdBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = fg,
            },
        };
    }

    private async Task SetAccountCalendarEnabledAsync(CalendarAccount account, bool on)
    {
        long id = account.Account.Id;
        if (_calendarWorkingByAccount.ContainsKey(id)) return;

        _calendarAccountMessages.Remove(id);
        _calendarWorkingByAccount[id] = on && account.NeedsConsent
            ? "Continue in your browser…"
            : on
                ? "Finding calendars…"
                : "Turning off…";
        RebuildCurrentPage();

        try
        {
            if (on && account.NeedsConsent)
            {
                if (_onConnectCalendar is not null)
                {
                    await _onConnectCalendar(id);
                }
                else
                {
                    await RunCalendarConsentDirectAsync(id);
                }
                _calendarAccountMessages[id] = ("Calendar is on. Jolta is syncing it.", false);
            }
            else
            {
                await _model.Core.SetCalendarEnabled(id, on);
                if (on)
                {
                    _calendarAccountMessages[id] = ("Calendar is on. Jolta is syncing it.", false);
                }
            }
        }
        catch (Exception ex)
        {
            _calendarAccountMessages[id] = (FormatCoreError(ex), true);
        }
        finally
        {
            _calendarWorkingByAccount.Remove(id);
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private async Task RunCalendarConsentDirectAsync(long accountId)
    {
        SignIn? session = null;
        try
        {
            session = await _model.Core.BeginCalendarConsent(accountId);
            string url = session.Url();
            if (!string.IsNullOrWhiteSpace(url))
            {
                OpenExternalUrl(url);
            }
            _ = await session.Finish();
        }
        finally
        {
            if (session is not null)
            {
                try { session.Dispose(); } catch { }
            }
        }
    }

    private void CreateLocalCalendar()
    {
        string name = _newLocalCalendarName.Trim();
        if (string.IsNullOrEmpty(name)) return;

        try
        {
            var created = _model.Core.NewCalendarHere(name, _newLocalCalendarColor);
            _newLocalCalendarName = "";
            _localCalendarStatus = ($"Created \"{created.Name}\".", false);
        }
        catch (Exception ex)
        {
            _localCalendarStatus = (FormatCoreError(ex), true);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private async Task SubscribeCalendarAsync()
    {
        string url = _subscribeUrlDraft.Trim();
        if (string.IsNullOrEmpty(url) || _subscribingCalendar) return;

        _subscribingCalendar = true;
        _subscribeStatus = null;
        RebuildCurrentPage();

        try
        {
            var info = await _model.Core.SubscribeCalendar(url);
            if (!string.IsNullOrWhiteSpace(info.SyncError))
            {
                _subscribeStatus = ($"Added {info.Name}, but the first download failed: {info.SyncError}", true);
            }
            else
            {
                string eventsLabel = info.Events == 1 ? "1 event" : $"{info.Events} events";
                _subscribeStatus = ($"Added {info.Name} with {eventsLabel}.", false);
            }
            _subscribeUrlDraft = "";
        }
        catch (Exception ex)
        {
            _subscribeStatus = (FormatCoreError(ex), true);
        }
        finally
        {
            _subscribingCalendar = false;
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private async Task RemoveCalendarAsync(CalendarInfo info)
    {
        string message = info.Kind == CalendarKind.Local
            ? "Its events are deleted. They exist only on this PC, so this can't be undone."
            : "Its events leave Jolta. You can subscribe again later.";
        if (!await ConfirmAsync($"Remove {info.Name}?", message, "Remove"))
        {
            return;
        }

        try
        {
            _model.Core.RemoveCalendar(info.Id);
            if (info.Kind == CalendarKind.Webcal) _subscribeStatus = null;
            else _localCalendarStatus = null;
        }
        catch (Exception ex)
        {
            string err = FormatCoreError(ex);
            if (info.Kind == CalendarKind.Webcal) _subscribeStatus = (err, true);
            else _localCalendarStatus = (err, true);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private void RunCalendarMutation(Action action)
    {
        try
        {
            action();
            _calendarLoadError = null;
        }
        catch (Exception ex)
        {
            _calendarLoadError = FormatCoreError(ex);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private void SetDefaultCalendar(long calendarId)
    {
        if (calendarId < 0) return;
        try
        {
            _model.Core.SetDefaultCalendar(calendarId);
            _defaultCalendarId = calendarId;
            _calendarDefaultsError = null;
            LoadCalendarData();
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void SetDefaultEventLength(long minutes)
    {
        try
        {
            _model.Core.SetDefaultEventLength(minutes);
            _defaultEventLengthMinutes = minutes;
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void SetFileResponses(bool on)
    {
        try
        {
            _model.Core.SetFileResponses(on);
            _fileResponses = on;
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void ToggleWorkingDay(int dayIndex, bool enabled)
    {
        if (_workingHours is null || dayIndex < 0 || dayIndex >= 7) return;
        var days = new bool[7];
        for (int i = 0; i < 7; i++)
        {
            days[i] = i < _workingHours.Days.Length && _workingHours.Days[i];
        }
        if (days[dayIndex] == enabled) return;
        days[dayIndex] = enabled;
        SaveWorkingHours(_workingHours with { Days = days });
    }

    private void SaveWorkingHours(WorkingHoursInfo next)
    {
        try
        {
            _model.Core.SetWorkingHours(next);
            _workingHours = next;
            _workingHoursCustom = true;
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void ResetWorkingHours()
    {
        try
        {
            _model.Core.SetWorkingHours(null);
            _workingHoursCustom = false;
            _workingHours = _model.Core.StandardWorkingHours();
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void SaveZoomLink()
    {
        string typed = _zoomLinkDraft.Trim();
        try
        {
            _model.Core.SetZoomLink(string.IsNullOrEmpty(typed) ? null : typed);
            _zoomLinkSaved = _model.Core.ZoomLink() ?? "";
            _zoomLinkDraft = _zoomLinkSaved;
            _zoomLinkError = null;
            _zoomLinkStatus = string.IsNullOrEmpty(_zoomLinkSaved) ? "Zoom link cleared." : "Saved.";
        }
        catch (Exception ex)
        {
            _zoomLinkError = FormatCoreError(ex);
            _zoomLinkStatus = null;
        }
        RebuildCurrentPage();
    }

    private void ClearZoomLink()
    {
        _zoomLinkDraft = "";
        SaveZoomLink();
    }

    private void OpenAwaySheet()
    {
        if (_onOpenAwaySheet is not null)
        {
            _onOpenAwaySheet.Invoke();
            return;
        }
        _model.ShowToast("Open Out of Office from the main window or command palette.");
    }

    private async Task TurnOffAwayAsync(AwayInfo info)
    {
        if (!_turningOffAwayIds.Add(info.AccountId)) return;
        _awayStatus = null;
        RebuildCurrentPage();

        try
        {
            string toast = await _model.Core.TurnOffAway(info.AccountId);
            if (!string.IsNullOrWhiteSpace(toast))
            {
                _awayStatus = (toast, false);
            }
        }
        catch (Exception ex)
        {
            _awayStatus = (FormatCoreError(ex), true);
        }
        finally
        {
            _turningOffAwayIds.Remove(info.AccountId);
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private static string FormatCalendarAccountDetail(CalendarAccount acct)
    {
        if (acct.CalendarOn)
        {
            int shown = acct.Calendars.Count(c => c.Shown);
            return $"{acct.Account.Provider}. {shown} of {acct.Calendars.Length} calendars shown.";
        }
        if (acct.NeedsConsent)
        {
            string vendor = string.Equals(acct.Account.Kind, "gmail", StringComparison.OrdinalIgnoreCase)
                ? "Google"
                : "Microsoft";
            return $"{acct.Account.Provider}. Turning it on asks {vendor} for calendar access in your browser.";
        }
        return $"{acct.Account.Provider}. Uses the account's password for CalDAV.";
    }

    private static string FormatEventLengthLabel(long minutes) => minutes switch
    {
        60 => "1 hour",
        90 => "1.5 hours",
        120 => "2 hours",
        _ => $"{minutes} minutes",
    };

    private static List<(string Label, uint Value)> BuildTimeOfDayOptions(uint currentMinutes, bool includeEndOfDay)
    {
        var values = new List<uint>();
        uint max = includeEndOfDay ? 24u * 60u : 23u * 60u + 30u;
        for (uint m = 0; m <= max; m += 30)
        {
            values.Add(m);
        }
        if (currentMinutes <= 24u * 60u && !values.Contains(currentMinutes))
        {
            values.Add(currentMinutes);
            values.Sort();
        }
        return values.Select(m => ($"{m / 60:00}:{m % 60:00}", m)).ToList();
    }
}
