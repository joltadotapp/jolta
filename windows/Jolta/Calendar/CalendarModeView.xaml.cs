using System.Globalization;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Text;

namespace Jolta.Calendar;

public sealed partial class CalendarModeView : UserControl
{
    private AppModel? _appModel;
    private ThemeStore? _themeStore;
    private CalendarModel? _calendarModel;
    private EventDraft? _activeDraft;
    private EventOccurrence? _editingOccurrence;
    private bool _hasInitialScrolled;
    private bool _dialogOpen;

    public CalendarModel CalendarModel =>
        _calendarModel ?? throw new InvalidOperationException("CalendarModeView.Initialize must be called first.");

    public void RevealEvent(EventOccurrence occurrence)
    {
        _calendarModel?.RevealEvent(occurrence);
    }

    public CalendarModeView()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore)
    {
        DetachHandlers();

        _appModel = model;
        _themeStore = themeStore;
        _calendarModel = new CalendarModel(model);

        _appModel.CoreEventReceived += _calendarModel.HandleCoreEvent;
        _themeStore.Changed += ApplyTheme;

        _calendarModel.CalendarsChanged += OnCalendarsChanged;
        _calendarModel.OccurrencesChanged += OnOccurrencesChanged;
        _calendarModel.TodayChanged += RefreshHeaderNextMeeting;
        _calendarModel.SelectionChanged += OnSelectionChanged;
        _calendarModel.DetailChanged += OnDetailChanged;
        _calendarModel.ClockTicked += OnClockTicked;

        var tz = TimeZoneInfo.Local;
        FooterTimezoneText.Text = $"Times in {tz.StandardName}";
        var offset = tz.GetUtcOffset(DateTimeOffset.Now);
        GutterTimezoneText.Text = $"UTC{(offset >= TimeSpan.Zero ? "+" : "-")}{offset:hh}";

        ApplyTheme();
        RebuildSidebar();
        RefreshAllViews();
        ScrollToCurrentTimeOrWorkStart();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHandlers();
        _calendarModel?.Dispose();
    }

    private void DetachHandlers()
    {
        if (_appModel is not null && _calendarModel is not null)
        {
            _appModel.CoreEventReceived -= _calendarModel.HandleCoreEvent;
        }
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
        if (_calendarModel is not null)
        {
            _calendarModel.CalendarsChanged -= OnCalendarsChanged;
            _calendarModel.OccurrencesChanged -= OnOccurrencesChanged;
            _calendarModel.TodayChanged -= RefreshHeaderNextMeeting;
            _calendarModel.SelectionChanged -= OnSelectionChanged;
            _calendarModel.DetailChanged -= OnDetailChanged;
            _calendarModel.ClockTicked -= OnClockTicked;
        }
    }

    // MARK: - Keyboard handling

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (_calendarModel is null || _dialogOpen) return false;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);

        if (alt) return false;

        // Escape always closes editor -> detail -> selection, even from text inputs.
        if (e.Key == VirtualKey.Escape)
        {
            if (_activeDraft is not null)
            {
                CloseEditor();
                e.Handled = true;
                return true;
            }
            if (_calendarModel.SelectedDetail is not null)
            {
                _calendarModel.CloseDetail();
                e.Handled = true;
                return true;
            }
            if (_calendarModel.SelectedId is not null)
            {
                _calendarModel.SelectOccurrence(null);
                e.Handled = true;
                return true;
            }
            return false;
        }

        // Ctrl+Enter saves while the inline editor is open.
        if (ctrl && e.Key == VirtualKey.Enter && _activeDraft is not null)
        {
            _ = SaveEditorAsync();
            e.Handled = true;
            return true;
        }

        if (ctrl) return false;

        // Yield to text boxes / combo boxes while the user is typing in the editor.
        if (_activeDraft is not null || IsTextControlFocused())
        {
            return false;
        }

        // 1–9 toggles calendar visibility.
        if (!shift && e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9)
        {
            int num = (int)e.Key - (int)VirtualKey.Number0;
            _calendarModel.ToggleCalendarByNumber(num);
            e.Handled = true;
            return true;
        }

        switch (e.Key)
        {
            case VirtualKey.T when !shift:
                _calendarModel.GoToday();
                ScrollToCurrentTimeOrWorkStart();
                e.Handled = true;
                return true;

            case VirtualKey.J when !shift:
                _calendarModel.NextPeriod();
                e.Handled = true;
                return true;

            case VirtualKey.K when !shift:
                _calendarModel.PreviousPeriod();
                e.Handled = true;
                return true;

            case VirtualKey.D when !shift:
                _calendarModel.SetViewMode(CalendarViewMode.Day);
                e.Handled = true;
                return true;

            case VirtualKey.X when !shift:
                _calendarModel.SetViewMode(CalendarViewMode.WorkWeek);
                e.Handled = true;
                return true;

            case VirtualKey.W when !shift:
                _calendarModel.SetViewMode(CalendarViewMode.Week);
                e.Handled = true;
                return true;

            case VirtualKey.A when !shift:
                _calendarModel.SetViewMode(CalendarViewMode.Agenda);
                e.Handled = true;
                return true;

            case VirtualKey.C when !shift:
                OpenNewEventEditor();
                e.Handled = true;
                return true;

            case VirtualKey.E when !shift:
                if ((_calendarModel.SelectedOccurrence ?? _calendarModel.DetailOccurrence) is { } toEdit)
                {
                    OpenEditEventEditor(toEdit);
                    e.Handled = true;
                    return true;
                }
                return false;

            case VirtualKey.Y when !shift:
                return TryQuickAnswer(InvitationAnswer.Accept, e);

            case VirtualKey.M:
                return TryQuickAnswer(InvitationAnswer.Maybe, e);

            case VirtualKey.N when !shift:
                return TryQuickAnswer(InvitationAnswer.Decline, e);

            case VirtualKey.Delete:
            case VirtualKey.Back:
                if ((_calendarModel.SelectedOccurrence ?? _calendarModel.DetailOccurrence) is { } toDelete)
                {
                    _ = DeleteOccurrenceAsync(toDelete);
                    e.Handled = true;
                    return true;
                }
                return false;

            case VirtualKey.Enter:
                if (_calendarModel.SelectedOccurrence is { } selected)
                {
                    _calendarModel.OpenDetail(selected);
                }
                else
                {
                    _calendarModel.SelectNext(0);
                    if (_calendarModel.SelectedOccurrence is { } first)
                    {
                        _calendarModel.OpenDetail(first);
                    }
                }
                e.Handled = true;
                return true;

            case VirtualKey.Down:
                _calendarModel.SelectNext(1);
                e.Handled = true;
                return true;

            case VirtualKey.Up:
                _calendarModel.SelectNext(-1);
                e.Handled = true;
                return true;

            case VirtualKey.Right:
                _calendarModel.NextPeriod();
                e.Handled = true;
                return true;

            case VirtualKey.Left:
                _calendarModel.PreviousPeriod();
                e.Handled = true;
                return true;
        }

        return false;
    }

    private bool TryQuickAnswer(InvitationAnswer answer, KeyRoutedEventArgs e)
    {
        if (_calendarModel is null) return false;
        var target = _calendarModel.SelectedOccurrence ?? _calendarModel.DetailOccurrence;
        if (target is null || !_calendarModel.CanAnswer(target)) return false;

        _ = AnswerOccurrenceAsync(target, answer);
        e.Handled = true;
        return true;
    }

    private bool IsTextControlFocused()
    {
        if (XamlRoot is null) return false;
        return KeyRouter.IsElementTextInput(FocusManager.GetFocusedElement(XamlRoot));
    }

    // MARK: - Theme

    public void ApplyTheme()
    {
        if (_themeStore is null) return;
        var t = _themeStore.Active;

        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = t.BgBrush;

        SidebarGrid.Background = t.SideBrush;
        SidebarDivider.Background = t.LineBrush;

        NewEventButton.Background = t.RaiseBrush;
        NewEventButton.BorderBrush = t.LineBrush;
        NewEventButton.Foreground = t.TextBrush;
        NewEventKeyBadge.Background = t.KbdBrush;
        NewEventKeyText.Foreground = t.KbdTextBrush;

        MainAreaGrid.Background = t.BgBrush;
        HeaderGrid.Background = t.BgBrush;
        HeaderGrid.BorderBrush = t.Line2Brush;
        PeriodTitleText.Foreground = t.TextBrush;
        PeriodSubtitleText.Foreground = t.Text3Brush;

        foreach (var btn in new[] { PrevPeriodButton, TodayButton, NextPeriodButton })
        {
            btn.Background = t.RaiseBrush;
            btn.BorderBrush = t.LineBrush;
            btn.Foreground = t.TextBrush;
        }
        TodayKeyHint.Foreground = t.Text3Brush;

        HeaderNextMeetingText.Foreground = t.Text2Brush;
        ViewSwitcherTrack.Background = t.SideBrush;
        ViewSwitcherTrack.BorderBrush = t.Line2Brush;

        ErrorBanner.Background = t.RaiseBrush;
        ErrorBanner.BorderBrush = t.LineBrush;
        ErrorBannerText.Foreground = t.DangerTextBrush;
        RetryButton.Background = t.BgBrush;
        RetryButton.BorderBrush = t.LineBrush;
        RetryButton.Foreground = t.TextBrush;

        DayHeaderStrip.Background = t.BgBrush;
        DayHeaderStrip.BorderBrush = t.Line2Brush;
        GutterTimezoneText.Foreground = t.Text3Brush;

        AllDayStrip.Background = t.BgBrush;
        AllDayStrip.BorderBrush = t.Line2Brush;
        AllDayLabel.Foreground = t.Text3Brush;

        FooterGrid.Background = t.SideBrush;
        FooterGrid.BorderBrush = t.Line2Brush;
        FooterHintsText.Foreground = t.Text3Brush;
        FooterTimezoneText.Foreground = t.Text3Brush;

        InspectorDivider.Background = t.LineBrush;
        InspectorPaneGrid.Background = t.ReaderBrush;

        // Editor theme
        EditorHeaderTitle.Foreground = t.TextBrush;
        EditorCloseButton.Background = t.RaiseBrush;
        EditorCloseButton.BorderBrush = t.LineBrush;
        EditorCloseButton.Foreground = t.Text2Brush;

        EditorNoticeBanner.Background = t.RaiseBrush;
        EditorNoticeBanner.BorderBrush = t.LineBrush;
        EditorNoticeText.Foreground = t.WarningTextBrush;

        foreach (var lbl in new[]
        {
            EditorTitleLabel, EditorCalendarLabel, EditorStartLabel,
            EditorEndLabel, EditorLocationLabel, EditorAttendeesLabel, EditorDescriptionLabel
        })
        {
            lbl.Foreground = t.Text3Brush;
        }

        foreach (var box in new[]
        {
            EditorTitleBox, EditorStartTimeBox, EditorEndTimeBox,
            EditorLocationBox, EditorAttendeesBox, EditorDescriptionBox
        })
        {
            box.Background = t.BgBrush;
            box.BorderBrush = t.LineBrush;
            box.Foreground = t.TextBrush;
            box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        }

        EditorAllDayCheck.Foreground = t.Text2Brush;
        EditorDeleteButton.Background = t.BgBrush;
        EditorDeleteButton.BorderBrush = t.LineBrush;
        EditorDeleteButton.Foreground = t.DangerTextBrush;

        EditorCancelButton.Background = t.RaiseBrush;
        EditorCancelButton.BorderBrush = t.LineBrush;
        EditorCancelButton.Foreground = t.Text2Brush;

        EditorSaveButton.Background = t.AccentBrush;
        EditorSaveButton.BorderBrush = t.AccentBrush;
        EditorSaveButton.Foreground = t.OnAccentBrush;

        if (_calendarModel is not null)
        {
            RebuildSidebar();
            RefreshHeader();
            RefreshMainView();
            RefreshInspector();
        }
    }

    // MARK: - Model callbacks

    private void OnCalendarsChanged() => RebuildSidebar();

    private void OnOccurrencesChanged() => RefreshAllViews();

    private void OnSelectionChanged()
    {
        RefreshMainView();
    }

    private void OnDetailChanged()
    {
        if (_calendarModel?.SelectedDetail is not null && _activeDraft is not null)
        {
            _activeDraft = null;
            _editingOccurrence = null;
        }
        RefreshInspector();
        RefreshMainView();
    }

    private void OnClockTicked()
    {
        RefreshHeaderNextMeeting();
        if (_calendarModel?.ViewMode != CalendarViewMode.Agenda)
        {
            RenderTimeGrid();
        }
    }

    private void RefreshAllViews()
    {
        RefreshHeader();
        RefreshErrorBanner();
        RefreshMainView();
        RefreshInspector();
    }

    // MARK: - Sidebar rendering

    private void RebuildSidebar()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        SidebarCalendarsPanel.Children.Clear();

        SidebarCalendarsPanel.Children.Add(new TextBlock
        {
            Text = "CALENDARS",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.Text3Brush,
            Margin = new Thickness(8, 6, 8, 6),
        });

        var groups = _calendarModel.Groups;
        if (groups.Count == 0)
        {
            SidebarCalendarsPanel.Children.Add(new TextBlock
            {
                Text = "No calendars yet.",
                FontSize = 12,
                Foreground = t.Text3Brush,
                Margin = new Thickness(8, 4, 8, 4),
            });
            return;
        }

        foreach (var group in groups)
        {
            var headerGrid = new Grid { Margin = new Thickness(8, 10, 8, 4) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleTb = new TextBlock
            {
                Text = group.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(titleTb, 0);
            headerGrid.Children.Add(titleTb);

            if (!string.IsNullOrEmpty(group.Detail))
            {
                var detailTb = new TextBlock
                {
                    Text = group.Detail,
                    FontSize = 10.5,
                    Foreground = t.Text3Brush,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(detailTb, 1);
                headerGrid.Children.Add(detailTb);
            }
            SidebarCalendarsPanel.Children.Add(headerGrid);

            foreach (var entry in group.Calendars)
            {
                SidebarCalendarsPanel.Children.Add(MakeCalendarRow(entry, t));
            }
        }
    }

    private UIElement MakeCalendarRow(CalendarEntry entry, GraphiteTheme t)
    {
        var cal = entry.Info;
        var rowGrid = new Grid
        {
            Height = 28,
            Padding = new Thickness(6, 0, 6, 0),
            CornerRadius = new CornerRadius(5),
            Background = t.TransparentBrush,
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var swatch = new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(2, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = cal.Shown ? CalendarColorHelper.BarBrush(cal.Color, t, onSideSurface: true) : t.TransparentBrush,
            BorderBrush = cal.Shown ? CalendarColorHelper.BarBrush(cal.Color, t, onSideSurface: true) : t.Text3Brush,
            BorderThickness = new Thickness(1.5),
        };
        Grid.SetColumn(swatch, 0);
        rowGrid.Children.Add(swatch);

        var namePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        namePanel.Children.Add(new TextBlock
        {
            Text = cal.Name,
            FontSize = 12.5,
            Foreground = cal.Shown ? t.Text2Brush : t.Text3Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrEmpty(cal.SyncError))
        {
            var err = new TextBlock
            {
                Text = "!",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = t.WarningTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(err, cal.SyncError);
            namePanel.Children.Add(err);
        }
        Grid.SetColumn(namePanel, 1);
        rowGrid.Children.Add(namePanel);

        if (entry.Number is { } num)
        {
            var keycap = new Border
            {
                Background = t.KbdBrush,
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = num.ToString(CultureInfo.InvariantCulture),
                    FontSize = 10,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.KbdTextBrush,
                },
            };
            Grid.SetColumn(keycap, 2);
            rowGrid.Children.Add(keycap);
        }

        rowGrid.PointerEntered += (_, _) => rowGrid.Background = t.HoverFillBrush;
        rowGrid.PointerExited += (_, _) => rowGrid.Background = t.TransparentBrush;
        rowGrid.PointerPressed += (_, _) => _calendarModel?.SetCalendarVisible(cal.Id, !cal.Shown);
        ToolTipService.SetToolTip(rowGrid, cal.Shown ? $"Hide {cal.Name}" : $"Show {cal.Name}");

        return rowGrid;
    }

    // MARK: - Header rendering

    private void RefreshHeader()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;

        if (_calendarModel.Days.Count > 0)
        {
            var first = _calendarModel.Days[0].Start;
            switch (_calendarModel.ViewMode)
            {
                case CalendarViewMode.Day:
                    PeriodTitleText.Text = first.ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture);
                    PeriodSubtitleText.Text = "";
                    break;
                case CalendarViewMode.WorkWeek:
                case CalendarViewMode.Week:
                    int isoWeek = ISOWeek.GetWeekOfYear(first);
                    PeriodTitleText.Text = first.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
                    PeriodSubtitleText.Text = $"Week {isoWeek}";
                    break;
                case CalendarViewMode.Agenda:
                    PeriodTitleText.Text = first.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
                    PeriodSubtitleText.Text = $"Next {CalendarLayoutHelper.AgendaDays} days";
                    break;
            }
        }

        StyleSwitcherButton(ViewDayButton, ViewDayKey, _calendarModel.ViewMode == CalendarViewMode.Day, t);
        StyleSwitcherButton(ViewWorkWeekButton, ViewWorkWeekKey, _calendarModel.ViewMode == CalendarViewMode.WorkWeek, t);
        StyleSwitcherButton(ViewWeekButton, ViewWeekKey, _calendarModel.ViewMode == CalendarViewMode.Week, t);
        StyleSwitcherButton(ViewAgendaButton, ViewAgendaKey, _calendarModel.ViewMode == CalendarViewMode.Agenda, t);

        RefreshHeaderNextMeeting();
    }

    private static void StyleSwitcherButton(Button button, TextBlock keyText, bool active, GraphiteTheme t)
    {
        button.Background = active ? t.RaiseBrush : t.TransparentBrush;
        button.BorderBrush = active ? t.LineBrush : t.TransparentBrush;
        button.Foreground = active ? t.TextBrush : t.Text2Brush;
        keyText.Foreground = active ? t.AccentTextBrush : t.Text3Brush;
    }

    private void RefreshHeaderNextMeeting()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        var next = _calendarModel.NextMeeting;

        if (next is null)
        {
            HeaderNextMeetingPanel.Visibility = Visibility.Collapsed;
            return;
        }

        string countdown = CalendarLayoutHelper.FormatCountdown(next.Start, next.End, _calendarModel.Now);
        string title = string.IsNullOrWhiteSpace(next.Title) ? "(no title)" : next.Title;
        HeaderNextMeetingText.Text = $"{title} {countdown}";

        string shortProv = CalendarLayoutHelper.FormatProviderShort(next.Meeting.Provider);
        HeaderNextMeetingJoinButton.Content = string.IsNullOrEmpty(shortProv) ? "Join" : $"Join {shortProv}";

        bool live = CalendarLayoutHelper.IsLive(next.Start, next.End, _calendarModel.Now);
        HeaderNextMeetingJoinButton.Background = live ? t.AccentBrush : t.RaiseBrush;
        HeaderNextMeetingJoinButton.BorderBrush = live ? t.AccentBrush : t.LineBrush;
        HeaderNextMeetingJoinButton.Foreground = live ? t.OnAccentBrush : t.TextBrush;

        HeaderNextMeetingPanel.Visibility = Visibility.Visible;
    }

    private void RefreshErrorBanner()
    {
        if (_calendarModel is null) return;
        if (string.IsNullOrWhiteSpace(_calendarModel.LastError))
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            ErrorBannerText.Text = _calendarModel.LastError;
            ErrorBanner.Visibility = Visibility.Visible;
        }
    }

    // MARK: - Main Grid / Agenda rendering

    private void RefreshMainView()
    {
        if (_calendarModel is null) return;
        bool isAgenda = _calendarModel.ViewMode == CalendarViewMode.Agenda;
        TimeGridContainer.Visibility = isAgenda ? Visibility.Collapsed : Visibility.Visible;
        AgendaScrollViewer.Visibility = isAgenda ? Visibility.Visible : Visibility.Collapsed;

        if (isAgenda)
        {
            RenderAgenda();
        }
        else
        {
            RenderDayHeaders();
            RenderAllDayStrip();
            RenderHourLabels();
            RenderTimeGrid();
        }
    }

    private void RenderDayHeaders()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        var days = _calendarModel.Days;

        DayHeadersGrid.Children.Clear();
        DayHeadersGrid.ColumnDefinitions.Clear();

        for (int i = 0; i < days.Count; i++)
        {
            DayHeadersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var day = days[i];

            var cell = new Border
            {
                BorderBrush = t.Line2Brush,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Padding = new Thickness(8, 0, 8, 0),
            };

            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            sp.Children.Add(new TextBlock
            {
                Text = day.Start.ToString("ddd", CultureInfo.CurrentCulture).ToUpperInvariant(),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = day.IsToday ? t.AccentTextBrush : t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });

            if (day.IsToday)
            {
                sp.Children.Add(new Border
                {
                    Background = t.AccentBrush,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(7, 1, 7, 2),
                    Child = new TextBlock
                    {
                        Text = day.Start.Day.ToString(CultureInfo.InvariantCulture),
                        FontSize = 11.5,
                        FontWeight = FontWeights.Bold,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = t.OnAccentBrush,
                    },
                });
            }
            else
            {
                sp.Children.Add(new TextBlock
                {
                    Text = day.Start.Day.ToString(CultureInfo.InvariantCulture),
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            cell.Child = sp;
            var capturedDay = day;
            cell.PointerPressed += (_, _) =>
            {
                if (_calendarModel.ViewMode != CalendarViewMode.Day)
                {
                    _calendarModel.GoToDate(capturedDay.Start);
                    _calendarModel.SetViewMode(CalendarViewMode.Day);
                }
            };
            Grid.SetColumn(cell, i);
            DayHeadersGrid.Children.Add(cell);
        }
    }

    private void RenderAllDayStrip()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        var days = _calendarModel.Days;
        var lanes = CalendarLayoutHelper.PackLanes(_calendarModel.Occurrences, days);

        if (lanes.Count == 0)
        {
            AllDayStrip.Visibility = Visibility.Collapsed;
            return;
        }

        AllDayStrip.Visibility = Visibility.Visible;
        AllDayLanesGrid.Children.Clear();
        AllDayLanesGrid.ColumnDefinitions.Clear();
        AllDayLanesGrid.RowDefinitions.Clear();

        for (int c = 0; c < days.Count; c++)
        {
            AllDayLanesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        int maxVisibleLanes = days.Count == 1 ? int.MaxValue : CalendarLayoutHelper.MaxAllDayLanes;
        int shownLaneCount = lanes.Max(l => l.Lane) + 1;
        bool hasOverflow = shownLaneCount > maxVisibleLanes;
        int rowCount = Math.Min(shownLaneCount, maxVisibleLanes) + (hasOverflow ? 1 : 0);

        for (int r = 0; r < rowCount; r++)
        {
            AllDayLanesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        foreach (var laneItem in lanes)
        {
            if (laneItem.Lane >= maxVisibleLanes) continue;
            var occ = laneItem.Occurrence;
            bool selected = _calendarModel.SelectedId == occ.Id;

            var pill = new Border
            {
                Margin = new Thickness(3, 1.5, 3, 1.5),
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(4),
                Background = CalendarColorHelper.AllDayFillBrush(occ.Color, t),
                BorderBrush = selected ? t.AccentBrush : CalendarColorHelper.BarBrush(occ.Color, t),
                BorderThickness = selected ? new Thickness(2) : new Thickness(2.5, 0, 0, 0),
                Opacity = occ.IsPast(_calendarModel.Now) || occ.IsDeclined ? 0.62 : 1.0,
            };

            var tb = new TextBlock
            {
                Text = occ.Title,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (occ.IsCancelled || occ.IsDeclined)
            {
                tb.TextDecorations = TextDecorations.Strikethrough;
            }
            pill.Child = tb;

            var captured = occ;
            pill.PointerPressed += (_, args) =>
            {
                args.Handled = true;
                _calendarModel.OpenDetail(captured);
            };
            pill.DoubleTapped += (_, args) =>
            {
                args.Handled = true;
                OpenEditEventEditor(captured);
            };

            Grid.SetRow(pill, laneItem.Lane);
            Grid.SetColumn(pill, laneItem.FirstDay);
            Grid.SetColumnSpan(pill, Math.Max(1, laneItem.LastDay - laneItem.FirstDay + 1));
            AllDayLanesGrid.Children.Add(pill);
        }

        if (hasOverflow)
        {
            for (int d = 0; d < days.Count; d++)
            {
                int hiddenCount = lanes.Count(l => l.Lane >= maxVisibleLanes && l.FirstDay <= d && l.LastDay >= d);
                if (hiddenCount <= 0) continue;

                var moreTb = new TextBlock
                {
                    Text = $"+{hiddenCount} more",
                    FontSize = 10.5,
                    Foreground = t.Text3Brush,
                    Margin = new Thickness(6, 1, 4, 2),
                };
                var targetDay = days[d];
                moreTb.PointerPressed += (_, _) =>
                {
                    _calendarModel.GoToDate(targetDay.Start);
                    _calendarModel.SetViewMode(CalendarViewMode.Day);
                };
                Grid.SetRow(moreTb, maxVisibleLanes);
                Grid.SetColumn(moreTb, d);
                AllDayLanesGrid.Children.Add(moreTb);
            }
        }
    }

    private void RenderHourLabels()
    {
        if (_themeStore is null) return;
        var t = _themeStore.Active;
        HourLabelsCanvas.Children.Clear();

        for (int hour = 1; hour < 24; hour++)
        {
            var tb = new TextBlock
            {
                Text = $"{hour:00}:00",
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text3Brush,
                Width = CalendarLayoutHelper.GutterWidth - 8,
                TextAlignment = TextAlignment.Right,
            };
            Canvas.SetLeft(tb, 0);
            Canvas.SetTop(tb, hour * CalendarLayoutHelper.HourHeight - 7);
            HourLabelsCanvas.Children.Add(tb);
        }
    }

    private void OnTimeGridCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderTimeGrid();
    }

    private void RenderTimeGrid()
    {
        if (_calendarModel is null || _themeStore is null) return;
        double width = TimeGridCanvas.ActualWidth;
        if (width <= 1) return;

        var t = _themeStore.Active;
        var days = _calendarModel.Days;
        if (days.Count == 0) return;

        TimeGridCanvas.Children.Clear();
        double totalHeight = 24 * CalendarLayoutHelper.HourHeight;
        double colWidth = width / days.Count;
        var offHoursBrush = CalendarColorHelper.OffHoursBrush(t);

        // 1. Off-hours shading & day column separators
        for (int d = 0; d < days.Count; d++)
        {
            double x = d * colWidth;
            var workSpan = _calendarModel.WorkSpan(days[d]);
            if (workSpan is null)
            {
                AddRect(x, 0, colWidth, totalHeight, offHoursBrush);
            }
            else
            {
                double startY = workSpan.Value.StartMinutes / 60.0 * CalendarLayoutHelper.HourHeight;
                double endY = workSpan.Value.EndMinutes / 60.0 * CalendarLayoutHelper.HourHeight;
                if (startY > 0) AddRect(x, 0, colWidth, startY, offHoursBrush);
                if (endY < totalHeight) AddRect(x, endY, colWidth, totalHeight - endY, offHoursBrush);
            }

            // Vertical day column hairline
            AddRect(x, 0, 1, totalHeight, t.Line2Brush);
        }

        // 2. Horizontal hour lines
        for (int hour = 1; hour < 24; hour++)
        {
            double y = hour * CalendarLayoutHelper.HourHeight;
            AddRect(0, y, width, 1, t.Line2Brush);
        }

        // 3. Timed event blocks (proportional to start/end minutes)
        var placed = CalendarLayoutHelper.PackTimed(_calendarModel.Occurrences, days);
        foreach (var item in placed)
        {
            var occ = item.Occurrence;
            double colSlotWidth = (colWidth - 6) / Math.Max(1, item.Columns);
            double blockLeft = item.DayIndex * colWidth + 3 + item.Column * colSlotWidth;
            double blockWidth = Math.Max(22, colSlotWidth * item.Span - 2);
            double blockTop = item.TopMinutes / 60.0 * CalendarLayoutHelper.HourHeight + 1;
            double blockHeight = Math.Max(16, (item.BottomMinutes - item.TopMinutes) / 60.0 * CalendarLayoutHelper.HourHeight - 2);

            bool selected = _calendarModel.SelectedId == occ.Id;
            bool dimmed = occ.IsPast(_calendarModel.Now) || occ.IsDeclined;

            var barBrush = CalendarColorHelper.BarBrush(occ.Color, t);
            var fillBrush = occ.IsFree ? t.BgBrush : CalendarColorHelper.FillBrush(occ.Color, t);

            var card = new Border
            {
                Width = blockWidth,
                Height = blockHeight,
                CornerRadius = new CornerRadius(4),
                Background = fillBrush,
                BorderBrush = selected ? t.AccentBrush : (occ.IsFree ? barBrush : t.Line2Brush),
                BorderThickness = selected ? new Thickness(2) : new Thickness(1),
                Opacity = dimmed ? 0.62 : 1.0,
            };

            var innerGrid = new Grid();
            innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var colorStripe = new Border
            {
                Background = barBrush,
                CornerRadius = new CornerRadius(2, 0, 0, 2),
            };
            Grid.SetColumn(colorStripe, 0);
            innerGrid.Children.Add(colorStripe);

            var textPanel = new StackPanel
            {
                Padding = new Thickness(5, blockHeight < 26 ? 1 : 3, 4, 2),
                Spacing = 1,
            };

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            if (occ.IsUnanswered)
            {
                titleRow.Children.Add(new Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = t.AccentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            var titleTb = new TextBlock
            {
                Text = occ.Title,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (occ.IsCancelled || occ.IsDeclined)
            {
                titleTb.TextDecorations = TextDecorations.Strikethrough;
            }
            titleRow.Children.Add(titleTb);
            textPanel.Children.Add(titleRow);

            if (blockHeight >= 34)
            {
                string meta = occ.Start.HasValue
                    ? CalendarLayoutHelper.FormatClock(occ.Start.Value)
                    : "";
                if (!string.IsNullOrWhiteSpace(occ.Subtitle))
                {
                    meta = string.IsNullOrEmpty(meta) ? occ.Subtitle : $"{meta} · {occ.Subtitle}";
                }
                if (!string.IsNullOrEmpty(meta))
                {
                    textPanel.Children.Add(new TextBlock
                    {
                        Text = meta,
                        FontSize = 10.5,
                        Foreground = t.Text2Brush,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }
            }

            Grid.SetColumn(textPanel, 1);
            innerGrid.Children.Add(textPanel);
            card.Child = innerGrid;

            var captured = occ;
            card.PointerPressed += (_, args) =>
            {
                args.Handled = true;
                _calendarModel.OpenDetail(captured);
            };
            card.DoubleTapped += (_, args) =>
            {
                args.Handled = true;
                OpenEditEventEditor(captured);
            };

            ToolTipService.SetToolTip(card, $"{occ.Title}\n{occ.TimeRangeText}");

            Canvas.SetLeft(card, blockLeft);
            Canvas.SetTop(card, blockTop);
            TimeGridCanvas.Children.Add(card);
        }

        // 4. Current-time orange accent line across today's column
        int todayIdx = -1;
        for (int i = 0; i < days.Count; i++)
        {
            if (days[i].IsToday) { todayIdx = i; break; }
        }
        if (todayIdx >= 0)
        {
            var localNow = _calendarModel.Now.LocalDateTime;
            double minutes = localNow.Hour * 60 + localNow.Minute;
            double nowY = minutes / 60.0 * CalendarLayoutHelper.HourHeight;
            double todayX = todayIdx * colWidth;

            var nowDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = t.AccentBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(nowDot, todayX - 3.5);
            Canvas.SetTop(nowDot, nowY - 3.5);
            TimeGridCanvas.Children.Add(nowDot);

            var nowLine = new Rectangle
            {
                Width = colWidth,
                Height = 2,
                Fill = t.AccentBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(nowLine, todayX);
            Canvas.SetTop(nowLine, nowY - 0.5);
            TimeGridCanvas.Children.Add(nowLine);
        }

        if (!_hasInitialScrolled)
        {
            _hasInitialScrolled = true;
            ScrollToCurrentTimeOrWorkStart();
        }
    }

    private void AddRect(double x, double y, double width, double height, Brush fill)
    {
        var rect = new Rectangle
        {
            Width = Math.Max(0, width),
            Height = Math.Max(0, height),
            Fill = fill,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        TimeGridCanvas.Children.Add(rect);
    }

    private void OnTimeGridPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_calendarModel is null || _calendarModel.Days.Count == 0) return;
        double width = TimeGridCanvas.ActualWidth;
        if (width <= 1) return;

        var pt = e.GetCurrentPoint(TimeGridCanvas);
        if (!pt.Properties.IsLeftButtonPressed) return;

        // Clicking empty space closes detail if open; double-click creates an event there.
        if (_calendarModel.SelectedDetail is not null)
        {
            _calendarModel.CloseDetail();
        }
        else if (_activeDraft is null && ReferenceEquals(e.OriginalSource, TimeGridCanvas))
        {
            int dayIdx = Math.Clamp((int)(pt.Position.X / (width / _calendarModel.Days.Count)), 0, _calendarModel.Days.Count - 1);
            int minute = Math.Clamp((int)(pt.Position.Y / CalendarLayoutHelper.HourHeight * 60.0), 0, 23 * 60 + 30);
            OpenNewEventEditorAt(_calendarModel.Days[dayIdx], minute);
        }
    }

    private void ScrollToCurrentTimeOrWorkStart()
    {
        double targetHour = _calendarModel is not null && _calendarModel.Days.Any(d => d.IsToday)
            ? Math.Max(0, DateTime.Now.Hour - 1.5)
            : (_calendarModel?.WorkingHours.Start ?? 8 * 60) / 60.0 - 0.5;
        double offset = Math.Clamp(targetHour * CalendarLayoutHelper.HourHeight, 0, 18 * CalendarLayoutHelper.HourHeight);
        HoursScrollViewer.ChangeView(null, offset, null, disableAnimation: true);
    }

    // MARK: - Agenda rendering

    private void RenderAgenda()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        AgendaItemsPanel.Children.Clear();

        int totalRows = 0;
        foreach (var day in _calendarModel.Days)
        {
            var dayEvents = _calendarModel.Occurrences.Where(e => e.CoversDay(day)).ToList();
            if (dayEvents.Count == 0) continue;

            totalRows += dayEvents.Count;
            string dayTitle = (day.IsToday ? "Today, " : "") + day.Start.ToString("dddd d MMMM", CultureInfo.CurrentCulture);
            AgendaItemsPanel.Children.Add(new TextBlock
            {
                Text = dayTitle,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = day.IsToday ? t.AccentTextBrush : t.Text2Brush,
                Margin = new Thickness(6, 14, 6, 4),
            });

            foreach (var occ in dayEvents)
            {
                AgendaItemsPanel.Children.Add(MakeAgendaRow(occ, t));
            }
        }

        if (totalRows == 0)
        {
            var empty = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 8,
                Margin = new Thickness(0, 72, 0, 0),
            };
            empty.Children.Add(new TextBlock
            {
                Text = $"Nothing in these {CalendarLayoutHelper.AgendaDays} days",
                FontSize = 13.5,
                Foreground = t.Text2Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            empty.Children.Add(new TextBlock
            {
                Text = "Press C to create an event",
                FontSize = 12,
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            AgendaItemsPanel.Children.Add(empty);
        }
    }

    private UIElement MakeAgendaRow(EventOccurrence occ, GraphiteTheme t)
    {
        bool selected = _calendarModel?.SelectedId == occ.Id;
        bool dimmed = _calendarModel is not null && (occ.IsPast(_calendarModel.Now) || occ.IsDeclined);

        var row = new Grid
        {
            Height = 42,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            Background = selected ? t.FocusFillBrush : t.TransparentBrush,
            BorderBrush = selected ? t.AccentBrush : t.Line2Brush,
            BorderThickness = selected ? new Thickness(1.5) : new Thickness(0, 0, 0, 1),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var timeTb = new TextBlock
        {
            Text = occ.IsLong ? "all day" : occ.TimeRangeText,
            FontSize = 11.5,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = t.Text3Brush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        Grid.SetColumn(timeTb, 0);
        row.Children.Add(timeTb);

        var barBrush = CalendarColorHelper.BarBrush(occ.Color, t);
        var bar = new Border
        {
            Width = 3,
            Height = 22,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = occ.IsFree ? t.TransparentBrush : barBrush,
            BorderBrush = occ.IsFree ? barBrush : t.TransparentBrush,
            BorderThickness = occ.IsFree ? new Thickness(1) : new Thickness(0),
            Opacity = dimmed ? 0.55 : 1.0,
        };
        Grid.SetColumn(bar, 1);
        row.Children.Add(bar);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        var titleTb = new TextBlock
        {
            Text = occ.Title,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = dimmed ? t.Text2Brush : t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (occ.IsCancelled || occ.IsDeclined) titleTb.TextDecorations = TextDecorations.Strikethrough;
        titleStack.Children.Add(titleTb);

        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(occ.Subtitle)) subParts.Add(occ.Subtitle);
        if (occ.IsTentative) subParts.Add("tentative");
        if (occ.IsDeclined) subParts.Add("declined");
        if (occ.IsCancelled) subParts.Add("cancelled");
        if (subParts.Count > 0)
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", subParts),
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(titleStack, 2);
        row.Children.Add(titleStack);

        if (!string.IsNullOrWhiteSpace(occ.JoinUrl) && occ.Start.HasValue && occ.End.HasValue && !dimmed && _calendarModel is not null)
        {
            bool live = CalendarLayoutHelper.IsLive(occ.Start.Value.ToUnixTimeSeconds(), occ.End.Value.ToUnixTimeSeconds(), _calendarModel.Now);
            var joinBtn = new Button
            {
                Content = "Join",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Height = 24,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = live ? t.AccentBrush : t.RaiseBrush,
                BorderBrush = live ? t.AccentBrush : t.LineBrush,
                Foreground = live ? t.OnAccentBrush : t.TextBrush,
                IsTabStop = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            joinBtn.Click += (_, _) => _calendarModel.JoinOccurrence(occ);
            Grid.SetColumn(joinBtn, 3);
            row.Children.Add(joinBtn);
        }

        row.PointerEntered += (_, _) => { if (!selected) row.Background = t.HoverFillBrush; };
        row.PointerExited += (_, _) => { if (!selected) row.Background = t.TransparentBrush; };
        row.PointerPressed += (_, _) => _calendarModel?.OpenDetail(occ);
        row.DoubleTapped += (_, _) => OpenEditEventEditor(occ);

        return row;
    }

    // MARK: - Right Inspector (Event Detail + Inline Event Editor)

    private void RefreshInspector()
    {
        if (_calendarModel is null || _themeStore is null) return;

        bool showEditor = _activeDraft is not null;
        bool showDetail = !showEditor && _calendarModel.SelectedDetail is not null && _calendarModel.DetailOccurrence is not null;
        bool showPane = showEditor || showDetail;

        InspectorDividerCol.Width = showPane ? new GridLength(1) : new GridLength(0);
        InspectorCol.Width = showPane ? new GridLength(360) : new GridLength(0);
        InspectorPaneGrid.Visibility = showPane ? Visibility.Visible : Visibility.Collapsed;
        EditorScrollViewer.Visibility = showEditor ? Visibility.Visible : Visibility.Collapsed;
        DetailScrollViewer.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;

        if (showDetail && _calendarModel.SelectedDetail is { } detail && _calendarModel.DetailOccurrence is { } occ)
        {
            RenderEventDetail(detail, occ);
        }
    }

    private void RenderEventDetail(EventDetail detail, EventOccurrence occ)
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        DetailContentPanel.Children.Clear();

        // Title + Close button
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (detail.Visibility is EventVisibility.Private or EventVisibility.Confidential)
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = "🔒",
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var titleTb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(detail.Title) ? "(no title)" : detail.Title,
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            IsTextSelectionEnabled = true,
        };
        if (detail.Status == EventStatus.Cancelled) titleTb.TextDecorations = TextDecorations.Strikethrough;
        titleStack.Children.Add(titleTb);
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        var closeBtn = new Button
        {
            Content = "✕",
            FontSize = 11,
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.Text2Brush,
            IsTabStop = false,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8, 0, 0, 0),
        };
        closeBtn.Click += (_, _) => _calendarModel.CloseDetail();
        Grid.SetColumn(closeBtn, 1);
        headerGrid.Children.Add(closeBtn);
        DetailContentPanel.Children.Add(headerGrid);

        // When + repeat line
        var whenParts = new List<string>();
        switch (detail.Time)
        {
            case EventTime.Timed timed:
                var startDt = DateTimeOffset.FromUnixTimeSeconds(timed.Start).ToLocalTime();
                whenParts.Add(startDt.ToString("ddd d MMM yyyy", CultureInfo.CurrentCulture));
                whenParts.Add(timed.Text);
                break;
            case EventTime.AllDay allDay:
                whenParts.Add(allDay.FirstDay == allDay.LastDay
                    ? allDay.FirstDay
                    : $"{allDay.FirstDay} to {allDay.LastDay}");
                whenParts.Add("All day");
                break;
        }
        if (!string.IsNullOrWhiteSpace(detail.Repeat)) whenParts.Add(detail.Repeat);

        DetailContentPanel.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", whenParts),
            FontSize = 12,
            Foreground = t.Text2Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        // Kind / status / sync badges
        var badges = new List<string>();
        if (!string.IsNullOrWhiteSpace(detail.KindLine)) badges.Add(detail.KindLine);
        if (detail.Status == EventStatus.Cancelled) badges.Add("Cancelled");
        else if (detail.MyResponse == EventResponse.Declined) badges.Add("You declined");
        else if (detail.Status == EventStatus.Tentative || detail.ShowAs == ShowAs.Tentative) badges.Add("Tentative");
        else if (detail.ShowAs == ShowAs.Free && string.IsNullOrWhiteSpace(detail.KindLine)) badges.Add("Shows as free");
        if (detail.NotSynced) badges.Add("Not synced yet");

        if (badges.Count > 0)
        {
            DetailContentPanel.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", badges),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = t.Text3Brush,
            });
        }

        // Conflict banner
        if (detail.Conflict is { } conflict)
        {
            var conflictCard = new Border
            {
                Background = t.RaiseBrush,
                BorderBrush = t.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
            };
            var conflictStack = new StackPanel { Spacing = 6 };
            conflictStack.Children.Add(new TextBlock
            {
                Text = conflict.Message,
                FontSize = 12,
                Foreground = t.Text2Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            var applyBtn = new Button
            {
                Content = conflict.Action,
                FontSize = 11.5,
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = t.BgBrush,
                BorderBrush = t.LineBrush,
                Foreground = t.TextBrush,
                IsTabStop = false,
            };
            applyBtn.Click += (_, _) => _calendarModel.ApplyMine(conflict.Op);
            conflictStack.Children.Add(applyBtn);
            conflictCard.Child = conflictStack;
            DetailContentPanel.Children.Add(conflictCard);
        }

        // RSVP bar (when answerable)
        if (detail.CanAnswer)
        {
            var rsvpPanel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 2) };
            rsvpPanel.Children.Add(new TextBlock
            {
                Text = "RSVP",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.Text3Brush,
            });
            var rsvpRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            rsvpRow.Children.Add(MakeRsvpButton("Accept", "Y", detail.MyResponse == EventResponse.Accepted, t,
                () => _ = AnswerOccurrenceAsync(occ, InvitationAnswer.Accept)));
            rsvpRow.Children.Add(MakeRsvpButton("Maybe", "M", detail.MyResponse == EventResponse.Tentative, t,
                () => _ = AnswerOccurrenceAsync(occ, InvitationAnswer.Maybe)));
            rsvpRow.Children.Add(MakeRsvpButton("Decline", "N", detail.MyResponse == EventResponse.Declined, t,
                () => _ = AnswerOccurrenceAsync(occ, InvitationAnswer.Decline)));
            rsvpPanel.Children.Add(rsvpRow);
            DetailContentPanel.Children.Add(rsvpPanel);
        }

        // Online meeting join actions
        if (detail.Meeting is { } meeting)
        {
            bool live = detail.Time is EventTime.Timed tm &&
                        CalendarLayoutHelper.IsLive(tm.Start, tm.End, _calendarModel.Now);
            string shortName = CalendarLayoutHelper.FormatProviderShort(meeting.Provider);

            var meetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 2) };
            var joinBtn = new Button
            {
                Content = string.IsNullOrEmpty(shortName) ? "Join Meeting" : $"Join {shortName}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = live ? t.AccentBrush : t.RaiseBrush,
                BorderBrush = live ? t.AccentBrush : t.LineBrush,
                Foreground = live ? t.OnAccentBrush : t.TextBrush,
                IsTabStop = false,
            };
            joinBtn.Click += (_, _) => _calendarModel.JoinMeeting(meeting);
            meetRow.Children.Add(joinBtn);

            var copyBtn = new Button
            {
                Content = "Copy Link",
                FontSize = 12,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = t.RaiseBrush,
                BorderBrush = t.LineBrush,
                Foreground = t.Text2Brush,
                IsTabStop = false,
            };
            copyBtn.Click += (_, _) =>
            {
                var pkg = new DataPackage();
                pkg.SetText(meeting.JoinUrl);
                Clipboard.SetContent(pkg);
                _calendarModel.NotifyToast("Copied meeting link");
            };
            meetRow.Children.Add(copyBtn);
            DetailContentPanel.Children.Add(meetRow);
        }

        // Fact rows
        var factsStack = new StackPanel { Spacing = 0 };

        if (detail.Meeting is { } m)
        {
            string info = CalendarLayoutHelper.FormatProviderName(m.Provider);
            if (!string.IsNullOrWhiteSpace(m.MeetingId)) info += $" · ID {m.MeetingId}";
            factsStack.Children.Add(MakeFactRow("Meeting", info, t));
            if (!string.IsNullOrWhiteSpace(m.Passcode))
            {
                factsStack.Children.Add(MakeFactRow("Passcode", m.Passcode, t, mono: true));
            }
        }

        if (!string.IsNullOrWhiteSpace(detail.Location) && detail.Location != detail.Meeting?.JoinUrl)
        {
            factsStack.Children.Add(MakeFactRow("Location", detail.Location, t));
        }

        if (detail.Organizer is { } org)
        {
            string orgDisplay = string.IsNullOrWhiteSpace(org.Name) ? org.Address : $"{org.Name} ({org.Address})";
            factsStack.Children.Add(MakeFactRow("Organizer", orgDisplay, t));
        }

        var calParts = new List<string> { detail.CalendarName };
        if (occ.Copies > 1) calParts.Add($"also in {occ.Copies - 1} other");
        if (CalendarLayoutHelper.FormatAlarms(detail.Alarms) is { } alarmText) calParts.Add(alarmText);
        factsStack.Children.Add(MakeFactRow("Calendar", string.Join(" · ", calParts), t, swatchHex: detail.CalendarColor));

        if (!string.IsNullOrWhiteSpace(detail.Responses) || detail.Attendees.Length > 0)
        {
            var attendeesStack = new StackPanel { Spacing = 4 };
            if (!string.IsNullOrWhiteSpace(detail.Responses))
            {
                attendeesStack.Children.Add(new TextBlock
                {
                    Text = detail.Responses,
                    FontSize = 12,
                    Foreground = t.TextBrush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                });
            }

            foreach (var group in detail.Attendees)
            {
                string label = CalendarLayoutHelper.FormatResponseWord(group.Response);
                string names = string.Join(", ", group.People.Select(p =>
                    p.IsMe ? "you" : string.IsNullOrWhiteSpace(p.Name) ? p.Address : p.Name));
                attendeesStack.Children.Add(new TextBlock
                {
                    Text = $"{label}: {names}",
                    FontSize = 11.5,
                    Foreground = t.Text2Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    IsTextSelectionEnabled = true,
                });
            }

            if (detail.Rooms.Length > 0)
            {
                string rooms = string.Join(", ", detail.Rooms.Select(r => string.IsNullOrWhiteSpace(r.Name) ? r.Address : r.Name));
                attendeesStack.Children.Add(new TextBlock
                {
                    Text = $"Rooms: {rooms}",
                    FontSize = 11.5,
                    Foreground = t.Text3Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                });
            }

            factsStack.Children.Add(MakeFactRowElement("Guests", attendeesStack, t));
        }

        DetailContentPanel.Children.Add(factsStack);

        // Description
        string plainDesc = CalendarLayoutHelper.StripHtmlToPlainText(detail.DescriptionHtml);
        if (!string.IsNullOrWhiteSpace(plainDesc))
        {
            DetailContentPanel.Children.Add(new Border
            {
                BorderBrush = t.Line2Brush,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 10, 0, 0),
                Child = new TextBlock
                {
                    Text = plainDesc,
                    FontSize = 12,
                    Foreground = t.Text2Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    IsTextSelectionEnabled = true,
                },
            });
        }

        // Bottom actions: Edit / Delete / Email Guests
        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var editBtn = new Button
        {
            Content = "Edit (E)",
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.TextBrush,
            IsTabStop = false,
        };
        editBtn.Click += (_, _) => OpenEditEventEditor(occ);
        actionsRow.Children.Add(editBtn);

        if (_calendarModel.SelectedDeletable)
        {
            var deleteBtn = new Button
            {
                Content = "Delete",
                FontSize = 12,
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = t.RaiseBrush,
                BorderBrush = t.LineBrush,
                Foreground = t.DangerTextBrush,
                IsTabStop = false,
            };
            deleteBtn.Click += (_, _) => _ = DeleteOccurrenceAsync(occ);
            actionsRow.Children.Add(deleteBtn);
        }

        if (detail.EmailGuests)
        {
            var emailBtn = new Button
            {
                Content = "Email Guests",
                FontSize = 12,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                Background = t.TransparentBrush,
                BorderBrush = t.LineBrush,
                Foreground = t.Text2Brush,
                IsTabStop = false,
            };
            emailBtn.Click += (_, _) => _calendarModel.EmailGuests(occ);
            actionsRow.Children.Add(emailBtn);
        }

        DetailContentPanel.Children.Add(actionsRow);
    }

    private static Button MakeRsvpButton(string label, string key, bool chosen, GraphiteTheme t, Action onClick)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        if (chosen)
        {
            content.Children.Add(new TextBlock
            {
                Text = "✓",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = t.AccentTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = t.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new TextBlock
        {
            Text = key,
            FontSize = 10,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var btn = new Button
        {
            Content = content,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = chosen ? t.FocusFillBrush : t.RaiseBrush,
            BorderBrush = chosen ? t.AccentBrush : t.LineBrush,
            IsTabStop = false,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static UIElement MakeFactRow(string label, string value, GraphiteTheme t, bool mono = false, string? swatchHex = null)
    {
        FrameworkElement valueEl;
        var textBlock = new TextBlock
        {
            Text = value,
            FontSize = 12,
            FontFamily = mono ? new FontFamily("Cascadia Mono, Consolas") : FontFamily.XamlAutoFontFamily,
            Foreground = t.Text2Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
            IsTextSelectionEnabled = true,
        };
        if (swatchHex is not null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(2.5),
                Background = CalendarColorHelper.BarBrush(swatchHex, t),
                VerticalAlignment = VerticalAlignment.Center,
            });
            sp.Children.Add(textBlock);
            valueEl = sp;
        }
        else
        {
            valueEl = textBlock;
        }
        return MakeFactRowElement(label, valueEl, t);
    }

    private static UIElement MakeFactRowElement(string label, FrameworkElement valueElement, GraphiteTheme t)
    {
        var border = new Border
        {
            BorderBrush = t.Line2Brush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 7, 0, 7),
        };
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = t.Text3Brush,
        };
        Grid.SetColumn(lbl, 0);
        grid.Children.Add(lbl);

        Grid.SetColumn(valueElement, 1);
        grid.Children.Add(valueElement);

        border.Child = grid;
        return border;
    }

    // MARK: - Inline Event Editor

    private void OpenNewEventEditor()
    {
        if (_calendarModel is null) return;
        try
        {
            var draft = _calendarModel.NewDraft();
            OpenEditorWithDraft(draft, null);
        }
        catch (Exception ex)
        {
            _calendarModel.NotifyToast(ex.Message);
        }
    }

    private void OpenNewEventEditorAt(CalendarDay day, int minuteOfDay)
    {
        if (_calendarModel is null) return;
        try
        {
            var draft = _calendarModel.NewDraftAt(day, minuteOfDay);
            OpenEditorWithDraft(draft, null);
        }
        catch (Exception ex)
        {
            _calendarModel.NotifyToast(ex.Message);
        }
    }

    private void OpenEditEventEditor(EventOccurrence occ)
    {
        if (_calendarModel is null) return;
        try
        {
            var draft = _calendarModel.DraftForEvent(occ);
            OpenEditorWithDraft(draft, occ);
        }
        catch (Exception ex)
        {
            _calendarModel.NotifyToast(ex.Message);
        }
    }

    private void OpenEditorWithDraft(EventDraft draft, EventOccurrence? occurrence)
    {
        if (_calendarModel is null) return;
        _activeDraft = draft;
        _editingOccurrence = occurrence;
        _calendarModel.CloseDetail();

        bool isNew = draft.Base is null;
        EditorHeaderTitle.Text = isNew ? "New Event" : "Edit Event";
        EditorDeleteButton.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(draft.Notice))
        {
            EditorNoticeText.Text = draft.Notice;
            EditorNoticeBanner.Visibility = Visibility.Visible;
        }
        else
        {
            EditorNoticeBanner.Visibility = Visibility.Collapsed;
        }

        // Populate writable calendar selector
        EditorCalendarCombo.Items.Clear();
        var calendars = _calendarModel.WritableCalendars.ToList();
        if (!calendars.Any(c => c.Id == draft.CalendarId) && _calendarModel.FindCalendar(draft.CalendarId) is { } currentCal)
        {
            calendars.Insert(0, currentCal);
        }

        int selectedIndex = 0;
        for (int i = 0; i < calendars.Count; i++)
        {
            var cal = calendars[i];
            EditorCalendarCombo.Items.Add(new ComboBoxItem
            {
                Content = cal.Name,
                Tag = cal.Id,
            });
            if (cal.Id == (draft.MoveTo ?? draft.CalendarId)) selectedIndex = i;
        }
        if (EditorCalendarCombo.Items.Count > 0) EditorCalendarCombo.SelectedIndex = selectedIndex;
        EditorCalendarCombo.IsEnabled = !draft.Locks.Contains(DraftField.Calendar);

        EditorTitleBox.Text = draft.Title;
        EditorTitleBox.IsEnabled = !draft.Locks.Contains(DraftField.Title);

        switch (draft.Time)
        {
            case OccurrenceTime.AllDay allDay:
                EditorAllDayCheck.IsChecked = true;
                EditorStartDatePicker.Date = CalendarLayoutHelper.ParseDayKey(allDay.FirstDay) ?? DateTime.Today;
                EditorEndDatePicker.Date = CalendarLayoutHelper.ParseDayKey(allDay.LastDay) ?? DateTime.Today;
                EditorStartTimeBox.Text = "09:00";
                EditorEndTimeBox.Text = "09:30";
                break;

            case OccurrenceTime.Timed timed:
                EditorAllDayCheck.IsChecked = false;
                var startDt = DateTimeOffset.FromUnixTimeSeconds(timed.Start).ToLocalTime();
                var endDt = DateTimeOffset.FromUnixTimeSeconds(timed.End).ToLocalTime();
                EditorStartDatePicker.Date = startDt.Date;
                EditorEndDatePicker.Date = endDt.Date;
                EditorStartTimeBox.Text = CalendarLayoutHelper.FormatClock(startDt);
                EditorEndTimeBox.Text = CalendarLayoutHelper.FormatClock(endDt);
                break;
        }

        bool timeLocked = draft.Locks.Contains(DraftField.Time);
        EditorAllDayCheck.IsEnabled = !timeLocked;
        EditorStartDatePicker.IsEnabled = !timeLocked;
        EditorEndDatePicker.IsEnabled = !timeLocked;
        EditorStartTimeBox.IsEnabled = !timeLocked;
        EditorEndTimeBox.IsEnabled = !timeLocked;
        UpdateTimeFieldVisibility();

        EditorLocationBox.Text = draft.Location;
        EditorLocationBox.IsEnabled = !draft.Locks.Contains(DraftField.Location);

        EditorAttendeesBox.Text = string.Join(", ", draft.People.Where(p => !p.IsMe).Select(p => p.Address));
        EditorAttendeesBox.IsEnabled = !draft.Locks.Contains(DraftField.People);

        EditorDescriptionBox.Text = draft.Description;
        EditorDescriptionBox.IsEnabled = !draft.Locks.Contains(DraftField.Description);

        RefreshInspector();
        EditorTitleBox.Focus(FocusState.Programmatic);
    }

    private void CloseEditor()
    {
        _activeDraft = null;
        _editingOccurrence = null;
        RefreshInspector();
    }

    private void UpdateTimeFieldVisibility()
    {
        bool allDay = EditorAllDayCheck.IsChecked == true;
        EditorStartTimeBox.Visibility = allDay ? Visibility.Collapsed : Visibility.Visible;
        EditorEndTimeBox.Visibility = allDay ? Visibility.Collapsed : Visibility.Visible;
        EditorStartTimeCol.Width = allDay ? new GridLength(0) : new GridLength(96);
        EditorEndTimeCol.Width = allDay ? new GridLength(0) : new GridLength(96);
    }

    private EventDraft? BuildUpdatedDraft(out string? parseError)
    {
        parseError = null;
        if (_activeDraft is null) return null;

        long pickedCalId = _activeDraft.CalendarId;
        if (EditorCalendarCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is long id)
        {
            pickedCalId = id;
        }

        bool isNew = _activeDraft.Base is null;
        long calendarId = isNew ? pickedCalId : _activeDraft.CalendarId;
        long? moveTo = !isNew && pickedCalId != _activeDraft.CalendarId ? pickedCalId : null;

        OccurrenceTime time;
        var startDate = (EditorStartDatePicker.Date ?? DateTimeOffset.Now).Date;
        var endDate = (EditorEndDatePicker.Date ?? startDate).Date;

        if (EditorAllDayCheck.IsChecked == true)
        {
            if (endDate < startDate) endDate = startDate;
            time = new OccurrenceTime.AllDay(
                CalendarLayoutHelper.DayKey(startDate),
                CalendarLayoutHelper.DayKey(endDate));
        }
        else
        {
            if (!TryParseTimeOfDay(EditorStartTimeBox.Text, out var startTod))
            {
                parseError = "Enter a valid start time such as 09:30.";
                return null;
            }
            if (!TryParseTimeOfDay(EditorEndTimeBox.Text, out var endTod))
            {
                parseError = "Enter a valid end time such as 10:00.";
                return null;
            }
            var startLocal = new DateTimeOffset(startDate.Add(startTod));
            var endLocal = new DateTimeOffset(endDate.Add(endTod));
            if (endLocal <= startLocal)
            {
                parseError = "End time must be after start time.";
                return null;
            }
            time = new OccurrenceTime.Timed(startLocal.ToUnixTimeSeconds(), endLocal.ToUnixTimeSeconds());
        }

        // Merge attendee list while preserving existing DraftPerson metadata where unchanged.
        var existingByAddr = _activeDraft.People
            .GroupBy(p => p.Address, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var people = new List<DraftPerson>();
        foreach (var me in _activeDraft.People.Where(p => p.IsMe))
        {
            people.Add(me);
        }

        var rawAddresses = EditorAttendeesBox.Text
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var seen = new HashSet<string>(people.Select(p => p.Address), StringComparer.OrdinalIgnoreCase);
        foreach (var addr in rawAddresses)
        {
            if (string.IsNullOrWhiteSpace(addr) || !seen.Add(addr)) continue;
            if (existingByAddr.TryGetValue(addr, out var existing))
            {
                people.Add(existing);
            }
            else
            {
                people.Add(new DraftPerson("", addr, AttendeeRole.Required, EventResponse.NeedsAction, "", false));
            }
        }

        return _activeDraft with
        {
            CalendarId = calendarId,
            MoveTo = moveTo,
            Title = EditorTitleBox.Text.Trim(),
            Time = time,
            Location = EditorLocationBox.Text.Trim(),
            People = people.ToArray(),
            Description = EditorDescriptionBox.Text,
        };
    }

    private static bool TryParseTimeOfDay(string text, out TimeSpan result)
    {
        string trimmed = (text ?? "").Trim();
        if (TimeSpan.TryParseExact(trimmed, ["h\\:mm", "hh\\:mm", "h\\.mm", "hh\\.mm"], CultureInfo.InvariantCulture, out result) &&
            result >= TimeSpan.Zero && result < TimeSpan.FromHours(24))
        {
            return true;
        }
        if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out var dt))
        {
            result = dt.TimeOfDay;
            return true;
        }
        result = default;
        return false;
    }

    private async Task SaveEditorAsync()
    {
        if (_calendarModel is null || _activeDraft is null) return;

        var updated = BuildUpdatedDraft(out var parseError);
        if (updated is null)
        {
            ShowEditorNotice(parseError ?? "Unable to read event fields.");
            return;
        }

        try
        {
            var problems = _calendarModel.CheckDraft(updated);
            var blocking = problems.FirstOrDefault(p => p.Blocking);
            if (blocking is not null)
            {
                ShowEditorNotice(blocking.Text);
                return;
            }

            var plan = _calendarModel.PlanSave(updated);
            if (plan.Unchanged)
            {
                CloseEditor();
                return;
            }

            EditScope? scope = null;
            if (plan.Scopes.Length > 0)
            {
                scope = await PromptScopeAsync("Change repeating event", plan.Prompt ?? "Which events should change?", plan.Scopes);
                if (scope is null) return;
            }

            NotifyChoice? notify = null;
            if (plan.Dialog is { } dialog)
            {
                var (confirmed, chosenNotify) = await PromptNotifyAsync(dialog);
                if (!confirmed) return;
                notify = chosenNotify;
            }

            await _calendarModel.SaveEventAsync(updated, scope, notify, null);
            CloseEditor();
        }
        catch (Exception ex)
        {
            ShowEditorNotice(ex.Message);
        }
    }

    private async Task DeleteEditorAsync()
    {
        if (_calendarModel is null || _activeDraft is null || _activeDraft.Base is null) return;

        try
        {
            var plan = _calendarModel.PlanDeleteDraft(_activeDraft);
            if (plan.Refusal is not null)
            {
                ShowEditorNotice(plan.Refusal);
                return;
            }

            EditScope? scope = null;
            if (plan.Scopes.Length > 0)
            {
                scope = await PromptScopeAsync("Delete repeating event", plan.Prompt ?? $"Delete {plan.Title}?", plan.Scopes);
                if (scope is null) return;
            }

            if (plan.Decline is { } decline && _editingOccurrence is not null)
            {
                bool proceed = await PromptConfirmAsync(decline.Title, decline.Body, "Decline and Remove");
                if (!proceed) return;
                await _calendarModel.DeclineAndRemoveAsync(_editingOccurrence, occurrenceOnly: scope == EditScope.This, tell: true);
                CloseEditor();
                return;
            }

            var cancelInfo = plan.Cancel.FirstOrDefault(c => c.Scope == (scope ?? EditScope.All));
            if (cancelInfo is not null)
            {
                bool proceed = await PromptConfirmAsync(cancelInfo.Title, cancelInfo.Body, "Cancel Meeting");
                if (!proceed) return;
            }

            await _calendarModel.DeleteDraftAsync(_activeDraft, scope, null);
            CloseEditor();
        }
        catch (Exception ex)
        {
            ShowEditorNotice(ex.Message);
        }
    }

    private async Task DeleteOccurrenceAsync(EventOccurrence occ)
    {
        if (_calendarModel is null) return;
        try
        {
            var plan = _calendarModel.PlanDelete(occ);
            if (plan.Refusal is not null)
            {
                _calendarModel.NotifyToast(plan.Refusal);
                return;
            }

            EditScope? scope = null;
            if (plan.Scopes.Length > 0)
            {
                scope = await PromptScopeAsync("Delete repeating event", plan.Prompt ?? $"Delete {occ.Title}?", plan.Scopes);
                if (scope is null) return;
            }

            if (plan.Decline is { } decline)
            {
                bool proceed = await PromptConfirmAsync(decline.Title, decline.Body, "Decline and Remove");
                if (!proceed) return;
                await _calendarModel.DeclineAndRemoveAsync(occ, occurrenceOnly: scope == EditScope.This, tell: true);
                return;
            }

            var cancelInfo = plan.Cancel.FirstOrDefault(c => c.Scope == (scope ?? EditScope.All));
            if (cancelInfo is not null)
            {
                bool proceed = await PromptConfirmAsync(cancelInfo.Title, cancelInfo.Body, "Cancel Meeting");
                if (!proceed) return;
            }

            await _calendarModel.DeleteEventAsync(occ, scope, null);
        }
        catch (Exception ex)
        {
            _calendarModel.NotifyToast(ex.Message);
        }
    }

    private async Task AnswerOccurrenceAsync(EventOccurrence occ, InvitationAnswer answer)
    {
        if (_calendarModel is null) return;
        try
        {
            await _calendarModel.AnswerInvitationAsync(occ, answer);
        }
        catch (Exception ex)
        {
            _calendarModel.NotifyToast(ex.Message);
        }
    }

    private void ShowEditorNotice(string text)
    {
        EditorNoticeText.Text = text;
        EditorNoticeBanner.Visibility = Visibility.Visible;
    }

    // MARK: - Confirmation Dialogs

    private async Task<EditScope?> PromptScopeAsync(string title, string body, ScopeChoice[] choices)
    {
        if (XamlRoot is null || _dialogOpen) return choices.FirstOrDefault()?.Scope;
        _dialogOpen = true;
        try
        {
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.WrapWholeWords });
            var radioGroup = new RadioButtons();
            foreach (var choice in choices)
            {
                radioGroup.Items.Add(new RadioButton
                {
                    Content = string.IsNullOrWhiteSpace(choice.Detail) ? choice.Label : $"{choice.Label} — {choice.Detail}",
                    Tag = choice.Scope,
                });
            }
            radioGroup.SelectedIndex = 0;
            stack.Children.Add(radioGroup);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = stack,
                PrimaryButtonText = "Continue",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };

            var res = await dialog.ShowAsync();
            if (res != ContentDialogResult.Primary) return null;
            if (radioGroup.SelectedItem is RadioButton rb && rb.Tag is EditScope selectedScope)
            {
                return selectedScope;
            }
            return choices[0].Scope;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task<(bool Confirmed, NotifyChoice? Notify)> PromptNotifyAsync(UpdateDialogInfo info)
    {
        var sendChoice = info.Choices.FirstOrDefault(c => c.Notify is not null && c.Notify != NotifyChoice.None);
        var silentChoice = info.Choices.FirstOrDefault(c => c.Notify == NotifyChoice.None);

        if (XamlRoot is null || _dialogOpen)
        {
            return (true, sendChoice?.Notify ?? silentChoice?.Notify);
        }

        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = info.Title,
                Content = new TextBlock { Text = info.Body, TextWrapping = TextWrapping.WrapWholeWords },
                PrimaryButtonText = sendChoice?.Label ?? "Send Update",
                SecondaryButtonText = silentChoice?.Label ?? "Save Without Sending",
                CloseButtonText = "Keep Editing",
                DefaultButton = ContentDialogButton.Primary,
            };

            var res = await dialog.ShowAsync();
            return res switch
            {
                ContentDialogResult.Primary => (true, sendChoice?.Notify ?? NotifyChoice.All),
                ContentDialogResult.Secondary => (true, silentChoice?.Notify ?? NotifyChoice.None),
                _ => (false, null),
            };
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task<bool> PromptConfirmAsync(string title, string body, string confirmLabel)
    {
        if (XamlRoot is null || _dialogOpen) return true;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = new TextBlock { Text = body, TextWrapping = TextWrapping.WrapWholeWords },
                PrimaryButtonText = confirmLabel,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // MARK: - Button click handlers

    private void OnNewEventClick(object sender, RoutedEventArgs e) => OpenNewEventEditor();
    private void OnPrevPeriodClick(object sender, RoutedEventArgs e) => _calendarModel?.PreviousPeriod();
    private void OnTodayClick(object sender, RoutedEventArgs e)
    {
        _calendarModel?.GoToday();
        ScrollToCurrentTimeOrWorkStart();
    }
    private void OnNextPeriodClick(object sender, RoutedEventArgs e) => _calendarModel?.NextPeriod();
    private void OnViewDayClick(object sender, RoutedEventArgs e) => _calendarModel?.SetViewMode(CalendarViewMode.Day);
    private void OnViewWorkWeekClick(object sender, RoutedEventArgs e) => _calendarModel?.SetViewMode(CalendarViewMode.WorkWeek);
    private void OnViewWeekClick(object sender, RoutedEventArgs e) => _calendarModel?.SetViewMode(CalendarViewMode.Week);
    private void OnViewAgendaClick(object sender, RoutedEventArgs e) => _calendarModel?.SetViewMode(CalendarViewMode.Agenda);
    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        _calendarModel?.ReloadCalendars();
        _calendarModel?.Refresh();
    }
    private void OnHeaderJoinNextClick(object sender, RoutedEventArgs e)
    {
        if (_calendarModel?.NextMeeting is { } next)
        {
            _calendarModel.JoinMeeting(next.Meeting);
        }
    }
    private void OnEditorAllDayChanged(object sender, RoutedEventArgs e) => UpdateTimeFieldVisibility();
    private void OnEditorSaveClick(object sender, RoutedEventArgs e) => _ = SaveEditorAsync();
    private void OnEditorDeleteClick(object sender, RoutedEventArgs e) => _ = DeleteEditorAsync();
    private void OnEditorCancelClick(object sender, RoutedEventArgs e) => CloseEditor();
}
