using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.Text;

namespace Jolta.Calendar;

/// <summary>
/// Compact "Today beside Mail" side panel (300px wide, toggled via Shift+C).
/// Shows the next meeting with a live Join button, all-day items, and today's schedule.
/// </summary>
public sealed partial class DayPanelView : UserControl
{
    private CalendarModel? _calendarModel;
    private ThemeStore? _themeStore;
    private Action<EventOccurrence>? _onOpenEvent;
    private Action? _upNextJoinAction;
    private EventOccurrence? _upNextOccurrence;

    public DayPanelView()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(
        CalendarModel calendarModel,
        ThemeStore themeStore,
        Action<EventOccurrence>? onOpenEvent)
    {
        DetachHandlers();

        _calendarModel = calendarModel;
        _themeStore = themeStore;
        _onOpenEvent = onOpenEvent;

        _calendarModel.TodayChanged += Refresh;
        _calendarModel.ClockTicked += Refresh;
        _themeStore.Changed += ApplyTheme;

        ApplyTheme();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHandlers();
    }

    private void DetachHandlers()
    {
        if (_calendarModel is not null)
        {
            _calendarModel.TodayChanged -= Refresh;
            _calendarModel.ClockTicked -= Refresh;
        }
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
    }

    public void ApplyTheme()
    {
        if (_themeStore is null) return;
        var t = _themeStore.Active;

        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = t.SideBrush;
        RootGrid.BorderBrush = t.LineBrush;

        HeaderPanel.Background = t.SideBrush;
        HeaderPanel.BorderBrush = t.Line2Brush;
        TodayTitleText.Foreground = t.TextBrush;
        TodayDateText.Foreground = t.Text3Brush;

        UpNextCard.Background = t.RaiseBrush;
        UpNextCard.BorderBrush = t.LineBrush;
        UpNextTitleText.Foreground = t.TextBrush;
        UpNextDetailText.Foreground = t.Text2Brush;

        AllDayContainer.Background = t.SideBrush;
        AllDayContainer.BorderBrush = t.Line2Brush;

        FooterGrid.Background = t.SideBrush;
        FooterGrid.BorderBrush = t.Line2Brush;
        FooterHintText.Foreground = t.Text3Brush;

        Refresh();
    }

    public void Refresh()
    {
        if (_calendarModel is null || _themeStore is null) return;
        var t = _themeStore.Active;
        var now = _calendarModel.Now;

        TodayDateText.Text = now.LocalDateTime.ToString("ddd d MMM", CultureInfo.CurrentCulture);

        RefreshUpNextCard(t, now);
        RefreshAllDayStrip(t);
        RefreshTodaySchedule(t, now);
    }

    private void RefreshUpNextCard(GraphiteTheme t, DateTimeOffset now)
    {
        _upNextJoinAction = null;
        _upNextOccurrence = null;

        if (_calendarModel is null)
        {
            UpNextCard.Visibility = Visibility.Collapsed;
            return;
        }

        // Prefer online meeting from Rust Core's NextMeeting if it is today.
        if (_calendarModel.NextMeeting is { } next &&
            DateTimeOffset.FromUnixTimeSeconds(next.Start).LocalDateTime.Date == now.LocalDateTime.Date)
        {
            bool live = CalendarLayoutHelper.IsLive(next.Start, next.End, now);
            UpNextLabelText.Text = CalendarLayoutHelper.FormatUpNextLabel(next.Start, next.End, now);
            UpNextLabelText.Foreground = live ? t.AccentTextBrush : t.Text3Brush;
            UpNextTitleText.Text = string.IsNullOrWhiteSpace(next.Title) ? "(no title)" : next.Title;
            UpNextDetailText.Text = CalendarLayoutHelper.FormatProviderName(next.Meeting.Provider);

            string shortProv = CalendarLayoutHelper.FormatProviderShort(next.Meeting.Provider);
            UpNextJoinButton.Content = string.IsNullOrEmpty(shortProv) ? "Join" : $"Join {shortProv}";
            UpNextJoinButton.Background = live ? t.AccentBrush : t.BgBrush;
            UpNextJoinButton.BorderBrush = live ? t.AccentBrush : t.LineBrush;
            UpNextJoinButton.Foreground = live ? t.OnAccentBrush : t.TextBrush;
            UpNextJoinButton.Visibility = Visibility.Visible;

            _upNextJoinAction = () => _calendarModel.JoinMeeting(next.Meeting);
            _upNextOccurrence = _calendarModel.TodayOccurrences.FirstOrDefault(e => e.EventId == next.EventId);
            UpNextCard.Visibility = Visibility.Visible;
            return;
        }

        // Otherwise show the current or next timed event today.
        var upcoming = _calendarModel.TodayOccurrences.FirstOrDefault(e =>
            !e.IsLong && e.Start.HasValue && e.End.HasValue &&
            e.End.Value > now && !e.IsDeclined && !e.IsCancelled);

        if (upcoming is null || !upcoming.Start.HasValue || !upcoming.End.HasValue)
        {
            UpNextCard.Visibility = Visibility.Collapsed;
            return;
        }

        long sUnix = upcoming.Start.Value.ToUnixTimeSeconds();
        long eUnix = upcoming.End.Value.ToUnixTimeSeconds();
        bool isLive = CalendarLayoutHelper.IsLive(sUnix, eUnix, now);

        UpNextLabelText.Text = CalendarLayoutHelper.FormatUpNextLabel(sUnix, eUnix, now);
        UpNextLabelText.Foreground = isLive ? t.AccentTextBrush : t.Text3Brush;
        UpNextTitleText.Text = upcoming.Title;
        UpNextDetailText.Text = string.IsNullOrWhiteSpace(upcoming.Subtitle)
            ? upcoming.TimeRangeText
            : upcoming.Subtitle;

        if (!string.IsNullOrWhiteSpace(upcoming.JoinUrl))
        {
            UpNextJoinButton.Content = "Join";
            UpNextJoinButton.Background = isLive ? t.AccentBrush : t.BgBrush;
            UpNextJoinButton.BorderBrush = isLive ? t.AccentBrush : t.LineBrush;
            UpNextJoinButton.Foreground = isLive ? t.OnAccentBrush : t.TextBrush;
            UpNextJoinButton.Visibility = Visibility.Visible;
            var cap = upcoming;
            _upNextJoinAction = () => _calendarModel.JoinOccurrence(cap);
        }
        else
        {
            UpNextJoinButton.Visibility = Visibility.Collapsed;
        }

        _upNextOccurrence = upcoming;
        UpNextCard.Visibility = Visibility.Visible;
    }

    private void RefreshAllDayStrip(GraphiteTheme t)
    {
        if (_calendarModel is null) return;
        AllDayContainer.Children.Clear();

        var allDay = _calendarModel.TodayOccurrences.Where(e => e.IsLong).ToList();
        if (allDay.Count == 0)
        {
            AllDayContainer.Visibility = Visibility.Collapsed;
            return;
        }

        AllDayContainer.Visibility = Visibility.Visible;
        foreach (var occ in allDay)
        {
            var pill = new Border
            {
                Background = CalendarColorHelper.AllDayFillBrush(occ.Color, t, onSideSurface: true),
                BorderBrush = CalendarColorHelper.BarBrush(occ.Color, t, onSideSurface: true),
                BorderThickness = new Thickness(2.5, 0, 0, 0),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 3, 7, 3),
                Opacity = occ.IsDeclined ? 0.6 : 1.0,
            };
            var titleTb = new TextBlock
            {
                Text = occ.Title,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (occ.IsCancelled || occ.IsDeclined) titleTb.TextDecorations = TextDecorations.Strikethrough;
            pill.Child = titleTb;

            var captured = occ;
            pill.PointerPressed += (_, _) => _onOpenEvent?.Invoke(captured);
            AllDayContainer.Children.Add(pill);
        }
    }

    private void RefreshTodaySchedule(GraphiteTheme t, DateTimeOffset now)
    {
        if (_calendarModel is null) return;
        EventsListPanel.Children.Clear();

        var timed = _calendarModel.TodayOccurrences
            .Where(e => !e.IsLong && e.Start.HasValue && e.End.HasValue)
            .OrderBy(e => e.Start!.Value)
            .ToList();

        if (timed.Count == 0)
        {
            var empty = new StackPanel
            {
                Margin = new Thickness(6, 36, 6, 0),
                Spacing = 4,
            };
            empty.Children.Add(new TextBlock
            {
                Text = "Nothing else scheduled today",
                FontSize = 12.5,
                Foreground = t.Text2Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            empty.Children.Add(new TextBlock
            {
                Text = "Enjoy the quiet day",
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            EventsListPanel.Children.Add(empty);
            return;
        }

        bool insertedNowRule = false;
        foreach (var occ in timed)
        {
            var start = occ.Start!.Value;
            var end = occ.End!.Value;

            if (!insertedNowRule && start > now)
            {
                EventsListPanel.Children.Add(MakeNowIndicator(t, now));
                insertedNowRule = true;
            }

            bool isCurrent = now >= start && now < end;
            if (isCurrent) insertedNowRule = true;

            EventsListPanel.Children.Add(MakeEventRow(occ, isCurrent, occ.IsPast(now), t));
        }

        if (!insertedNowRule)
        {
            EventsListPanel.Children.Add(MakeNowIndicator(t, now));
        }
    }

    private static UIElement MakeNowIndicator(GraphiteTheme t, DateTimeOffset now)
    {
        var grid = new Grid { Margin = new Thickness(2, 4, 2, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var timeTb = new TextBlock
        {
            Text = CalendarLayoutHelper.FormatClock(now),
            FontSize = 10,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontWeight = FontWeights.SemiBold,
            Foreground = t.AccentTextBrush,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(timeTb, 0);
        grid.Children.Add(timeTb);

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = t.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(dot, 1);
        grid.Children.Add(dot);

        var line = new Border
        {
            Height = 1.5,
            Background = t.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(line, 2);
        grid.Children.Add(line);

        return grid;
    }

    private UIElement MakeEventRow(EventOccurrence occ, bool isCurrent, bool isPast, GraphiteTheme t)
    {
        bool dimmed = isPast || occ.IsDeclined;
        var barBrush = CalendarColorHelper.BarBrush(occ.Color, t, onSideSurface: true);

        var card = new Border
        {
            Padding = new Thickness(8, 7, 8, 7),
            CornerRadius = new CornerRadius(5),
            Background = isCurrent ? t.FocusFillBrush : t.TransparentBrush,
            BorderBrush = isCurrent ? t.AccentBrush : t.Line2Brush,
            BorderThickness = new Thickness(1),
            Opacity = dimmed ? 0.6 : 1.0,
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bar = new Border
        {
            CornerRadius = new CornerRadius(1.5),
            Background = occ.IsFree ? t.TransparentBrush : barBrush,
            BorderBrush = occ.IsFree ? barBrush : t.TransparentBrush,
            BorderThickness = occ.IsFree ? new Thickness(1) : new Thickness(0),
        };
        Grid.SetColumn(bar, 0);
        grid.Children.Add(bar);

        var infoStack = new StackPanel { Spacing = 2 };
        var titleTb = new TextBlock
        {
            Text = occ.Title,
            FontSize = 12.5,
            FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (occ.IsCancelled || occ.IsDeclined) titleTb.TextDecorations = TextDecorations.Strikethrough;
        infoStack.Children.Add(titleTb);

        string sub = occ.TimeRangeText;
        if (!string.IsNullOrWhiteSpace(occ.Subtitle)) sub += $" · {occ.Subtitle}";
        infoStack.Children.Add(new TextBlock
        {
            Text = sub,
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = t.Text3Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        if (!string.IsNullOrWhiteSpace(occ.JoinUrl) && !isPast && !occ.IsDeclined && !occ.IsCancelled)
        {
            var joinBtn = new Button
            {
                Content = "Join",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Height = 22,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Background = isCurrent ? t.AccentBrush : t.RaiseBrush,
                BorderBrush = isCurrent ? t.AccentBrush : t.LineBrush,
                Foreground = isCurrent ? t.OnAccentBrush : t.TextBrush,
                IsTabStop = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            joinBtn.Click += (_, _) => _calendarModel?.JoinOccurrence(occ);
            Grid.SetColumn(joinBtn, 2);
            grid.Children.Add(joinBtn);
        }

        card.Child = grid;
        card.PointerEntered += (_, _) => { if (!isCurrent) card.Background = t.HoverFillBrush; };
        card.PointerExited += (_, _) => { if (!isCurrent) card.Background = t.TransparentBrush; };
        card.PointerPressed += (_, _) => _onOpenEvent?.Invoke(occ);

        return card;
    }

    private void OnUpNextJoinClick(object sender, RoutedEventArgs e)
    {
        if (_upNextJoinAction is not null)
        {
            _upNextJoinAction();
        }
        else if (_upNextOccurrence is not null)
        {
            _onOpenEvent?.Invoke(_upNextOccurrence);
        }
    }
}
