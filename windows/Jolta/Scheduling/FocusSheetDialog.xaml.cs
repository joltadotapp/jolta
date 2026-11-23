using JoltaFFI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Jolta.Scheduling;

/// <summary>
/// Graphite Focus Time dialog backed by Rust's focus FFI
/// (FocusDraft, FocusPlan, AddFocus), mirroring apple/Jolta/FocusSheet.swift.
/// Prefills start/calendar from the next free working-hours stretch.
/// </summary>
public sealed partial class FocusSheetDialog : ContentDialog
{
    private sealed record LengthOption(long Minutes, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CalendarOption(CalendarInfo Calendar)
    {
        public override string ToString() => Calendar.Name;
    }

    private sealed record DeclineOption(AwayDeclines Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly LengthOption[] Lengths =
    [
        new(30, "30 minutes"),
        new(60, "1 hour"),
        new(90, "1½ hours"),
        new(120, "2 hours"),
        new(180, "3 hours"),
        new(240, "4 hours"),
    ];

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly Action<SavedEdit>? _onCreated;

    private DateTimeOffset _startDate = DateTimeOffset.Now;
    private TimeSpan _startTime = new(9, 0, 0);
    private long _minutes = 120;
    private long _calendarId;
    private AwayDeclines _declines = AwayDeclines.NewInvitations;
    private bool _doNotDisturb;

    private CalendarInfo[] _writableCalendars = [];
    private FocusPlan? _plan;
    private string? _failure;
    private bool _loaded;
    private bool _working;
    private bool _suppressEvents;

    public SavedEdit? CreatedEdit { get; private set; }

    public FocusSheetDialog(
        AppModel model,
        ThemeStore themeStore,
        Action<SavedEdit>? onCreated = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _onCreated = onCreated;

        InitializeComponent();

        foreach (var len in Lengths)
        {
            LengthCombo.Items.Add(len);
        }

        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.NewInvitations, "New invitations"));
        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.Everything, "New invitations and my meetings"));
        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.Nothing, "Nothing"));

        ApplyTheme();
        LoadInitialDraft();
    }

    public void ApplyTheme()
    {
        var t = _themeStore.Active;
        SchedulingHelpers.ApplyDialogTheme(this, t, maxWidth: 520);

        StartsLabel.Foreground = t.Text2Brush;
        ForLabel.Foreground = t.Text2Brush;
        CalendarLabel.Foreground = t.Text2Brush;
        DeclineLabel.Foreground = t.Text2Brush;
        EndTimeText.Foreground = t.Text3Brush;

        LengthCombo.Background = t.BgBrush;
        LengthCombo.BorderBrush = t.LineBrush;
        LengthCombo.Foreground = t.TextBrush;

        CalendarCombo.Background = t.BgBrush;
        CalendarCombo.BorderBrush = t.LineBrush;
        CalendarCombo.Foreground = t.TextBrush;

        DeclineCombo.Background = t.BgBrush;
        DeclineCombo.BorderBrush = t.LineBrush;
        DeclineCombo.Foreground = t.TextBrush;

        PlanLineBorder.Background = t.BgBrush;
        PlanLineBorder.BorderBrush = t.LineBrush;
        PlanLineText.Foreground = t.Text2Brush;

        ProblemText.Foreground = t.Text3Brush;
        ErrorText.Foreground = t.DangerTextBrush;
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        StartDatePicker.Focus(FocusState.Programmatic);
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_working && args.Result == ContentDialogResult.None)
        {
            args.Cancel = true;
        }
    }

    private void OnDialogPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && KeyRouter.IsKeyDown(VirtualKey.Control) && CanAdd())
        {
            e.Handled = true;
            if (CommitFocusTime())
            {
                Hide();
            }
        }
    }

    private void LoadInitialDraft()
    {
        _suppressEvents = true;
        try
        {
            var draft = _model.Core.FocusDraft(_minutes);
            var startLocal = DateTimeOffset.FromUnixTimeSeconds(draft.Start).ToLocalTime();
            _startDate = new DateTimeOffset(startLocal.Date, startLocal.Offset);
            _startTime = startLocal.TimeOfDay;

            long draftMinutes = Math.Max(15, (draft.End - draft.Start) / 60);
            if (Lengths.Any(l => l.Minutes == draftMinutes))
            {
                _minutes = draftMinutes;
            }

            _calendarId = draft.CalendarId;
            _declines = draft.Declines;
            _doNotDisturb = draft.DoNotDisturb;

            LoadCalendars();
            _plan = _model.Core.FocusPlan(draft);
            SyncControlsFromState();
        }
        catch (Exception ex)
        {
            _failure = SchedulingHelpers.FormatError(ex);
            LoadCalendars();
            SyncControlsFromState();
        }
        finally
        {
            _loaded = true;
            _suppressEvents = false;
        }

        UpdateUi();
    }

    private void LoadCalendars()
    {
        CalendarCombo.Items.Clear();
        try
        {
            var list = _model.Core.Calendars();
            _writableCalendars = list.Accounts
                .SelectMany(a => a.Calendars)
                .Concat(list.OtherCalendars)
                .Where(c => c.Writable && (c.Shown || c.Id == _calendarId))
                .ToArray();
        }
        catch
        {
            _writableCalendars = [];
        }

        foreach (var cal in _writableCalendars)
        {
            CalendarCombo.Items.Add(new CalendarOption(cal));
        }

        CalendarRow.Visibility = _writableCalendars.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncControlsFromState()
    {
        StartDatePicker.Date = _startDate;
        StartTimePicker.Time = _startTime;

        for (int i = 0; i < LengthCombo.Items.Count; i++)
        {
            if (LengthCombo.Items[i] is LengthOption opt && opt.Minutes == _minutes)
            {
                LengthCombo.SelectedIndex = i;
                break;
            }
        }

        for (int i = 0; i < CalendarCombo.Items.Count; i++)
        {
            if (CalendarCombo.Items[i] is CalendarOption opt && opt.Calendar.Id == _calendarId)
            {
                CalendarCombo.SelectedIndex = i;
                break;
            }
        }
        if (CalendarCombo.SelectedIndex < 0 && CalendarCombo.Items.Count > 0)
        {
            CalendarCombo.SelectedIndex = 0;
            if (CalendarCombo.SelectedItem is CalendarOption first)
            {
                _calendarId = first.Calendar.Id;
            }
        }

        for (int i = 0; i < DeclineCombo.Items.Count; i++)
        {
            if (DeclineCombo.Items[i] is DeclineOption opt && opt.Value == _declines)
            {
                DeclineCombo.SelectedIndex = i;
                break;
            }
        }

        DndCheck.IsChecked = _doNotDisturb;
    }

    private FocusRequest BuildCurrentRequest()
    {
        long startUnix = SchedulingHelpers.ToLocalUnixSeconds(_startDate, _startTime);
        return new FocusRequest(_calendarId, startUnix, startUnix + _minutes * 60, _declines, _doNotDisturb);
    }

    private void Replan()
    {
        if (!_loaded) return;
        try
        {
            _plan = _model.Core.FocusPlan(BuildCurrentRequest());
            _failure = null;
        }
        catch (Exception ex)
        {
            _failure = SchedulingHelpers.FormatError(ex);
        }

        UpdateUi();
    }

    private bool CanAdd() =>
        _loaded && !_working && _plan is not null && string.IsNullOrEmpty(_plan.Problem);

    private void UpdateUi()
    {
        long startUnix = SchedulingHelpers.ToLocalUnixSeconds(_startDate, _startTime);
        EndTimeText.Text = $"until {SchedulingHelpers.FormatClock(startUnix + _minutes * 60)}";

        bool showGoogleOptions = _plan?.Declines == true;
        DeclineRow.Visibility = showGoogleOptions ? Visibility.Visible : Visibility.Collapsed;
        DndRow.Visibility = showGoogleOptions ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(_plan?.Line))
        {
            PlanLineText.Text = _plan.Line;
            PlanLineBorder.Visibility = Visibility.Visible;
        }
        else
        {
            PlanLineBorder.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_plan?.Problem))
        {
            ProblemText.Text = _plan.Problem;
            ProblemText.Visibility = Visibility.Visible;
        }
        else
        {
            ProblemText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_failure))
        {
            ErrorText.Text = _failure;
            ErrorText.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorText.Visibility = Visibility.Collapsed;
        }

        IsPrimaryButtonEnabled = CanAdd();
    }

    // MARK: - Field Events

    private void OnStartDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressEvents || args.NewDate is not { } date) return;
        _startDate = date;
        Replan();
    }

    private void OnStartTimeChanged(object? sender, TimePickerValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _startTime = e.NewTime;
        Replan();
    }

    private void OnLengthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (LengthCombo.SelectedItem is LengthOption opt)
        {
            _minutes = opt.Minutes;
            Replan();
        }
    }

    private void OnCalendarChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (CalendarCombo.SelectedItem is CalendarOption opt)
        {
            _calendarId = opt.Calendar.Id;
            Replan();
        }
    }

    private void OnDeclineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (DeclineCombo.SelectedItem is DeclineOption opt)
        {
            _declines = opt.Value;
            Replan();
        }
    }

    private void OnDndChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _doNotDisturb = DndCheck.IsChecked == true;
        Replan();
    }

    // MARK: - Save

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!CommitFocusTime())
        {
            args.Cancel = true;
        }
    }

    private bool CommitFocusTime()
    {
        if (!CanAdd()) return false;

        _working = true;
        _failure = null;
        UpdateUi();

        try
        {
            var r = BuildCurrentRequest();
            var saved = _model.Core.AddFocus(r.CalendarId, r.Start, r.End, r.Declines, r.DoNotDisturb);
            CreatedEdit = saved;
            if (!string.IsNullOrWhiteSpace(saved.Message))
            {
                _model.ShowToast(saved.Message);
            }
            _onCreated?.Invoke(saved);
            return true;
        }
        catch (Exception ex)
        {
            _failure = SchedulingHelpers.FormatError(ex);
            return false;
        }
        finally
        {
            _working = false;
            UpdateUi();
        }
    }
}
