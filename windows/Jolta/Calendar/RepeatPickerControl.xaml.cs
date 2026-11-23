using System.Globalization;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Jolta.Calendar;

/// <summary>
/// Recurrence / repeat picker wired directly to Rust's <see cref="Core.RepeatEditor"/>,
/// <see cref="Core.CustomRule"/>, and <see cref="Core.DescribeRule"/>.
/// Mirrors apple/Jolta/RepeatPopover.swift.
/// </summary>
public sealed partial class RepeatPickerControl : UserControl
{
    private static readonly (uint Weekday, string Letter, string Name)[] WeekdaySpecs =
    [
        (1, "M", "Monday"),
        (2, "T", "Tuesday"),
        (3, "W", "Wednesday"),
        (4, "T", "Thursday"),
        (5, "F", "Friday"),
        (6, "S", "Saturday"),
        (7, "S", "Sunday"),
    ];

    private Core? _core;
    private EventDraft? _draft;
    private GraphiteTheme _theme = GraphiteTheme.Dark;
    private RepeatPreset[] _presets = [];
    private RepeatPresetKind? _selectedPreset;
    private bool _isCustom;
    private CustomRepeat _custom = new(1, RepeatUnit.Week, [1], false, new RepeatEnds.Never());
    private string? _keptRule;
    private bool _changedCustom;
    private string? _currentRule;
    private RuleSummary _summary = new(null, [], null);
    private string? _failure;
    private bool _suppressEvents;

    private readonly List<Button> _weekdayButtons = [];

    public string? SelectedRule => _currentRule;
    public RuleSummary CurrentSummary => _summary;
    public bool CanApply => _failure is null && _summary.Refusal is null;

    /// <summary>Raised when the user confirms a recurrence choice: (rrule, humanSummary).</summary>
    public event Action<string?, string?>? DoneClicked;

    /// <summary>Raised when the user cancels without applying changes.</summary>
    public event Action? CancelClicked;

    public RepeatPickerControl()
    {
        InitializeComponent();
    }

    public void Load(Core core, EventDraft draft, GraphiteTheme theme)
    {
        _core = core;
        _draft = draft;
        _theme = theme;

        var editor = core.RepeatEditor(draft);
        _presets = editor.Presets;
        _selectedPreset = editor.Selected;
        _isCustom = !editor.Selected.HasValue;
        _custom = editor.Custom;
        _keptRule = editor.CustomFits ? null : draft.Rule;
        _changedCustom = false;
        _currentRule = draft.Rule;
        _summary = editor.Summary;
        _failure = null;

        _suppressEvents = true;
        try
        {
            MonthDayRadio.Content = editor.MonthDayLabel;
            MonthWeekdayRadio.Content = editor.MonthWeekdayLabel;

            EveryCountBox.Text = Math.Max(1u, _custom.Every).ToString(CultureInfo.InvariantCulture);
            PopulateUnitCombo();
            BuildWeekdayButtons();
            SyncCustomControls();
            BuildPresetList();
            UpdateSummaryDisplay();
            ApplyTheme(theme);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void ApplyTheme(GraphiteTheme theme)
    {
        _theme = theme;
        var t = theme;

        OuterBorder.Background = t.RaiseBrush;
        OuterBorder.BorderBrush = t.LineBrush;
        HeaderText.Foreground = t.TextBrush;

        CustomSectionBorder.BorderBrush = t.Line2Brush;
        EveryLabel.Foreground = t.Text2Brush;
        EndsLabel.Foreground = t.Text3Brush;
        EndsAfterTimesLabel.Foreground = t.Text2Brush;
        CustomErrorText.Foreground = t.DangerTextBrush;

        foreach (var box in new[] { EveryCountBox, EndsAfterCountBox })
        {
            box.Background = t.BgBrush;
            box.BorderBrush = t.LineBrush;
            box.Foreground = t.TextBrush;
            box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        }

        foreach (var rb in new[] { MonthDayRadio, MonthWeekdayRadio, EndsNeverRadio, EndsOnRadio, EndsAfterRadio })
        {
            rb.Foreground = t.TextBrush;
        }

        SummaryBorder.BorderBrush = t.Line2Brush;
        SummarySentenceText.Foreground = t.TextBrush;
        SummaryNextDatesText.Foreground = t.Text3Brush;
        SummaryRefusalText.Foreground = t.DangerTextBrush;

        CancelButton.Background = t.BgBrush;
        CancelButton.BorderBrush = t.LineBrush;
        CancelButton.Foreground = t.Text2Brush;

        DoneButton.Background = t.AccentBrush;
        DoneButton.BorderBrush = t.AccentBrush;
        DoneButton.Foreground = t.OnAccentBrush;

        StyleWeekdayButtons();
        BuildPresetList();
    }

    private DateTime DraftStartDate()
    {
        if (_draft is null) return DateTime.Today;
        return _draft.Time switch
        {
            OccurrenceTime.Timed tm => DateTimeOffset.FromUnixTimeSeconds(tm.Start).LocalDateTime.Date,
            OccurrenceTime.AllDay ad => CalendarLayoutHelper.ParseDayKey(ad.FirstDay) ?? DateTime.Today,
            _ => DateTime.Today,
        };
    }

    private DateTime DefaultEndDate() => DraftStartDate().AddDays(28);

    private void PopulateUnitCombo()
    {
        uint count = Math.Max(1u, _custom.Every);
        UnitCombo.Items.Clear();
        RepeatUnit[] units = [RepeatUnit.Day, RepeatUnit.Week, RepeatUnit.Month, RepeatUnit.Year];
        int selectedIdx = 0;
        for (int i = 0; i < units.Length; i++)
        {
            var u = units[i];
            UnitCombo.Items.Add(new ComboBoxItem
            {
                Content = UnitWord(u, count),
                Tag = u,
            });
            if (u == _custom.Unit) selectedIdx = i;
        }
        UnitCombo.SelectedIndex = selectedIdx;
    }

    private static string UnitWord(RepeatUnit unit, uint count)
    {
        bool one = count == 1;
        return unit switch
        {
            RepeatUnit.Day => one ? "day" : "days",
            RepeatUnit.Week => one ? "week" : "weeks",
            RepeatUnit.Month => one ? "month" : "months",
            RepeatUnit.Year => one ? "year" : "years",
            _ => "days",
        };
    }

    private void BuildPresetList()
    {
        PresetListPanel.Children.Clear();
        var t = _theme;

        foreach (var preset in _presets)
        {
            bool isSelected = !_isCustom && _selectedPreset == preset.Kind;
            bool disabled = preset.Refusal is not null;

            var row = MakePresetRow(
                label: preset.Label,
                refusal: preset.Refusal,
                selected: isSelected,
                disabled: disabled,
                t: t,
                onClick: () =>
                {
                    if (disabled) return;
                    _isCustom = false;
                    _selectedPreset = preset.Kind;
                    UpdateFromCore();
                });
            PresetListPanel.Children.Add(row);
        }

        var customRow = MakePresetRow(
            label: "Custom…",
            refusal: null,
            selected: _isCustom,
            disabled: false,
            t: t,
            onClick: () =>
            {
                _isCustom = true;
                _selectedPreset = null;
                UpdateFromCore();
            });
        PresetListPanel.Children.Add(customRow);

        CustomSectionBorder.Visibility = _isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private static UIElement MakePresetRow(
        string label,
        string? refusal,
        bool selected,
        bool disabled,
        GraphiteTheme t,
        Action onClick)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 4, 7, 4),
            Background = selected ? t.FocusFillBrush : t.TransparentBrush,
            BorderBrush = selected ? t.AccentBrush : t.TransparentBrush,
            BorderThickness = new Thickness(1),
            Opacity = disabled ? 0.55 : 1.0,
        };

        var stack = new StackPanel { Spacing = 1 };
        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        // Radio indicator circle
        var outerCircle = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(7),
            BorderBrush = selected ? t.AccentBrush : t.Text3Brush,
            BorderThickness = new Thickness(selected ? 1.5 : 1),
            Background = t.BgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = selected
                ? new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = t.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
                : null,
        };
        topRow.Children.Add(outerCircle);

        topRow.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = disabled ? t.Text3Brush : t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(topRow);

        if (!string.IsNullOrWhiteSpace(refusal))
        {
            stack.Children.Add(new TextBlock
            {
                Text = refusal,
                FontSize = 10.5,
                Foreground = t.Text3Brush,
                Margin = new Thickness(21, 0, 0, 0),
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }

        border.Child = stack;

        if (!disabled)
        {
            border.PointerEntered += (_, _) => { if (!selected) border.Background = t.HoverFillBrush; };
            border.PointerExited += (_, _) => { if (!selected) border.Background = t.TransparentBrush; };
            border.PointerPressed += (_, args) =>
            {
                args.Handled = true;
                onClick();
            };
        }

        return border;
    }

    private void BuildWeekdayButtons()
    {
        WeekdaysPanel.Children.Clear();
        _weekdayButtons.Clear();

        foreach (var (weekday, letter, name) in WeekdaySpecs)
        {
            var btn = new Button
            {
                Content = letter,
                Tag = weekday,
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                IsTabStop = false,
            };
            ToolTipService.SetToolTip(btn, name);
            uint capturedDay = weekday;
            btn.Click += (_, _) => ToggleWeekday(capturedDay);
            _weekdayButtons.Add(btn);
            WeekdaysPanel.Children.Add(btn);
        }
        StyleWeekdayButtons();
    }

    private void StyleWeekdayButtons()
    {
        var t = _theme;
        var active = new HashSet<uint>(_custom.Weekdays);
        foreach (var btn in _weekdayButtons)
        {
            if (btn.Tag is not uint day) continue;
            bool on = active.Contains(day);
            btn.Background = on ? t.AccentBrush : t.BgBrush;
            btn.BorderBrush = on ? t.AccentBrush : t.LineBrush;
            btn.Foreground = on ? t.OnAccentBrush : t.Text2Brush;
        }
    }

    private void ToggleWeekday(uint weekday)
    {
        var days = new HashSet<uint>(_custom.Weekdays);
        if (days.Contains(weekday))
        {
            if (days.Count <= 1) return;
            days.Remove(weekday);
        }
        else
        {
            days.Add(weekday);
        }
        var sorted = days.OrderBy(d => d).ToArray();
        _custom = _custom with { Weekdays = sorted };
        _changedCustom = true;
        _isCustom = true;
        _selectedPreset = null;
        StyleWeekdayButtons();
        UpdateFromCore();
    }

    private void SyncCustomControls()
    {
        CustomSectionBorder.Visibility = _isCustom ? Visibility.Visible : Visibility.Collapsed;
        WeekdaysPanel.Visibility = _custom.Unit == RepeatUnit.Week ? Visibility.Visible : Visibility.Collapsed;
        MonthlyModePanel.Visibility = _custom.Unit == RepeatUnit.Month ? Visibility.Visible : Visibility.Collapsed;

        MonthDayRadio.IsChecked = !_custom.ByWeekday;
        MonthWeekdayRadio.IsChecked = _custom.ByWeekday;

        switch (_custom.Ends)
        {
            case RepeatEnds.On onEnd:
                EndsOnRadio.IsChecked = true;
                EndsOnDatePicker.Date = CalendarLayoutHelper.ParseDayKey(onEnd.Day) ?? DefaultEndDate();
                EndsAfterCountBox.Text = "10";
                break;

            case RepeatEnds.After afterEnd:
                EndsAfterRadio.IsChecked = true;
                EndsOnDatePicker.Date = DefaultEndDate();
                EndsAfterCountBox.Text = Math.Max(1u, afterEnd.Count).ToString(CultureInfo.InvariantCulture);
                break;

            default:
                EndsNeverRadio.IsChecked = true;
                EndsOnDatePicker.Date = DefaultEndDate();
                EndsAfterCountBox.Text = "10";
                break;
        }

        StyleWeekdayButtons();
    }

    private void UpdateFromCore()
    {
        if (_core is null || _draft is null) return;

        _failure = null;
        if (!_isCustom && _selectedPreset is { } presetKind)
        {
            _currentRule = _presets.FirstOrDefault(p => p.Kind == presetKind)?.Rule;
        }
        else
        {
            if (_keptRule is not null && !_changedCustom)
            {
                _currentRule = _keptRule;
            }
            else
            {
                try
                {
                    _currentRule = _core.CustomRule(_draft, _custom);
                }
                catch (Exception ex)
                {
                    _currentRule = null;
                    _failure = ex.Message;
                }
            }
        }

        try
        {
            _summary = _core.DescribeRule(_draft, _currentRule);
        }
        catch (Exception ex)
        {
            _summary = new RuleSummary(null, [], null);
            _failure = ex.Message;
        }

        BuildPresetList();
        UpdateSummaryDisplay();
    }

    private void UpdateSummaryDisplay()
    {
        SummarySentenceText.Text = string.IsNullOrWhiteSpace(_summary.Text) ? "Does not repeat" : _summary.Text;

        if (_summary.Next.Length > 0)
        {
            SummaryNextDatesText.Text = "Next: " + string.Join(", ", _summary.Next);
            SummaryNextDatesText.Visibility = Visibility.Visible;
        }
        else
        {
            SummaryNextDatesText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_failure))
        {
            CustomErrorText.Text = _failure;
            CustomErrorText.Visibility = Visibility.Visible;
        }
        else
        {
            CustomErrorText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_summary.Refusal))
        {
            SummaryRefusalText.Text = _summary.Refusal;
            SummaryRefusalText.Visibility = Visibility.Visible;
        }
        else
        {
            SummaryRefusalText.Visibility = Visibility.Collapsed;
        }

        DoneButton.IsEnabled = CanApply;
    }

    private void OnEveryCountTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (uint.TryParse(EveryCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint n) && n > 0)
        {
            if (_custom.Every != n)
            {
                _custom = _custom with { Every = n };
                _changedCustom = true;
                _isCustom = true;
                _selectedPreset = null;
                _suppressEvents = true;
                try { PopulateUnitCombo(); } finally { _suppressEvents = false; }
                UpdateFromCore();
            }
        }
    }

    private void OnUnitSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (UnitCombo.SelectedItem is ComboBoxItem cbi && cbi.Tag is RepeatUnit unit && _custom.Unit != unit)
        {
            _custom = _custom with { Unit = unit };
            _changedCustom = true;
            _isCustom = true;
            _selectedPreset = null;
            WeekdaysPanel.Visibility = unit == RepeatUnit.Week ? Visibility.Visible : Visibility.Collapsed;
            MonthlyModePanel.Visibility = unit == RepeatUnit.Month ? Visibility.Visible : Visibility.Collapsed;
            UpdateFromCore();
        }
    }

    private void OnMonthModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        bool byWeekday = MonthWeekdayRadio.IsChecked == true;
        if (_custom.ByWeekday != byWeekday)
        {
            _custom = _custom with { ByWeekday = byWeekday };
            _changedCustom = true;
            _isCustom = true;
            _selectedPreset = null;
            UpdateFromCore();
        }
    }

    private void OnEndsModeChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        RepeatEnds nextEnds;
        if (EndsOnRadio.IsChecked == true)
        {
            var dt = (EndsOnDatePicker.Date ?? new DateTimeOffset(DefaultEndDate())).Date;
            nextEnds = new RepeatEnds.On(CalendarLayoutHelper.DayKey(dt));
        }
        else if (EndsAfterRadio.IsChecked == true)
        {
            uint count = uint.TryParse(EndsAfterCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsed) && parsed > 0
                ? parsed
                : 10u;
            nextEnds = new RepeatEnds.After(count);
        }
        else
        {
            nextEnds = new RepeatEnds.Never();
        }

        if (!Equals(_custom.Ends, nextEnds))
        {
            _custom = _custom with { Ends = nextEnds };
            _changedCustom = true;
            _isCustom = true;
            _selectedPreset = null;
            UpdateFromCore();
        }
    }

    private void OnEndsOnDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressEvents || !args.NewDate.HasValue) return;
        _suppressEvents = true;
        try { EndsOnRadio.IsChecked = true; } finally { _suppressEvents = false; }

        _custom = _custom with { Ends = new RepeatEnds.On(CalendarLayoutHelper.DayKey(args.NewDate.Value.Date)) };
        _changedCustom = true;
        _isCustom = true;
        _selectedPreset = null;
        UpdateFromCore();
    }

    private void OnEndsAfterCountTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (uint.TryParse(EndsAfterCountBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint n) && n > 0)
        {
            _suppressEvents = true;
            try { EndsAfterRadio.IsChecked = true; } finally { _suppressEvents = false; }

            _custom = _custom with { Ends = new RepeatEnds.After(n) };
            _changedCustom = true;
            _isCustom = true;
            _selectedPreset = null;
            UpdateFromCore();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelClicked?.Invoke();

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        if (!CanApply) return;
        DoneClicked?.Invoke(_currentRule, _summary.Text);
    }
}
