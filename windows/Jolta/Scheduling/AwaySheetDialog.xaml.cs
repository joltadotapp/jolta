using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Jolta.Scheduling;

/// <summary>
/// Graphite Out-of-Office dialog backed by Rust's away planning FFI
/// (AwayDraft, AwayPlan, SetAway, EndAway, CheckAway), mirroring apple/Jolta/AwaySheet.swift.
/// </summary>
public sealed partial class AwaySheetDialog : ContentDialog
{
    private sealed record AudienceOption(AwayAudience Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record DeclineOption(AwayDeclines Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly long? _initialAccountId;
    private readonly Action? _onOpenCalendarSettings;

    private bool _allDay = true;
    private DateTimeOffset _fromDate = DateTimeOffset.Now;
    private TimeSpan _fromTime = new(9, 0, 0);
    private DateTimeOffset _untilDate = DateTimeOffset.Now;
    private TimeSpan _untilTime = new(17, 0, 0);
    private string _message = "";
    private AwayAudience _audience = AwayAudience.Everyone;
    private AwayDeclines _declines = AwayDeclines.NewInvitations;

    private readonly HashSet<long> _ticked = [];
    private AwayRow[] _rows = [];
    private string? _problem;
    private string? _failure;
    private bool _loaded;
    private bool _working;
    private bool _closed;
    private bool _suppressEvents;

    public bool Changed { get; private set; }
    public string? ResultToast { get; private set; }

    public AwaySheetDialog(
        AppModel model,
        ThemeStore themeStore,
        long? accountId = null,
        Action? onOpenCalendarSettings = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _initialAccountId = accountId;
        _onOpenCalendarSettings = onOpenCalendarSettings;

        _suppressEvents = true;
        InitializeComponent();
        _suppressEvents = false;

        AudienceCombo.Items.Add(new AudienceOption(AwayAudience.Everyone, "Everyone gets the reply"));
        AudienceCombo.Items.Add(new AudienceOption(AwayAudience.Contacts, "Only your contacts"));
        AudienceCombo.Items.Add(new AudienceOption(AwayAudience.Organization, "Nobody outside"));

        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.NewInvitations, "New invitations"));
        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.Everything, "New invitations and my meetings"));
        DeclineCombo.Items.Add(new DeclineOption(AwayDeclines.Nothing, "Nothing"));

        ApplyTheme();
        LoadInitialDraft();
    }

    public void ApplyTheme()
    {
        var t = _themeStore.Active;
        SchedulingHelpers.ApplyDialogTheme(this, t, maxWidth: 620);

        FromLabel.Foreground = t.Text2Brush;
        UntilLabel.Foreground = t.Text2Brush;
        ReplyLabel.Foreground = t.Text2Brush;
        AudienceLabel.Foreground = t.Text2Brush;
        DeclineLabel.Foreground = t.Text2Brush;
        IncludedLabel.Foreground = t.Text3Brush;
        OnGoogleLabel.Foreground = t.Text3Brush;

        SchedulingHelpers.StyleTextInput(ReplyBox, t);

        AudienceCombo.Background = t.BgBrush;
        AudienceCombo.BorderBrush = t.LineBrush;
        AudienceCombo.Foreground = t.TextBrush;

        DeclineCombo.Background = t.BgBrush;
        DeclineCombo.BorderBrush = t.LineBrush;
        DeclineCombo.Foreground = t.TextBrush;

        AccountsCard.Background = t.BgBrush;
        AccountsCard.BorderBrush = t.LineBrush;

        WorkingRing.Foreground = t.AccentBrush;
        WorkingText.Foreground = t.Text2Brush;
        ProblemText.Foreground = t.Text3Brush;
        ErrorText.Foreground = t.DangerTextBrush;

        if (_loaded)
        {
            RenderRows();
        }
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        FromDatePicker.Focus(FocusState.Programmatic);
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_working && args.Result == ContentDialogResult.None)
        {
            args.Cancel = true;
            return;
        }
        _closed = true;
    }

    private void OnDialogPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && KeyRouter.IsKeyDown(VirtualKey.Control) && CanTurnOn())
        {
            e.Handled = true;
            _ = ApplyAndCloseFromShortcutAsync();
        }
    }

    private void LoadInitialDraft()
    {
        _suppressEvents = true;
        try
        {
            var draft = _model.Core.AwayDraft(_initialAccountId);
            _allDay = draft.AllDay;

            var fromLocal = DateTimeOffset.FromUnixTimeSeconds(draft.From).ToLocalTime();
            var untilLocal = DateTimeOffset.FromUnixTimeSeconds(draft.Until).ToLocalTime();
            _fromDate = new DateTimeOffset(fromLocal.Date, fromLocal.Offset);
            _fromTime = fromLocal.TimeOfDay;
            _untilDate = new DateTimeOffset(untilLocal.Date, untilLocal.Offset);
            _untilTime = untilLocal.TimeOfDay;

            _message = draft.Message;
            _audience = draft.Audience;
            _declines = draft.Declines;

            var plan = _model.Core.AwayPlan(draft);
            _rows = plan.Rows;
            _problem = plan.Problem;

            _ticked.Clear();
            if (draft.AccountIds.Length > 0)
            {
                foreach (long id in draft.AccountIds) _ticked.Add(id);
            }
            else
            {
                foreach (var row in plan.Rows)
                {
                    if (row.Ticked) _ticked.Add(row.AccountId);
                }
            }

            SyncControlsFromState();
        }
        catch (Exception ex)
        {
            _failure = SchedulingHelpers.FormatError(ex);
        }
        finally
        {
            _loaded = true;
            _suppressEvents = false;
        }

        UpdateUi();
    }

    private void SyncControlsFromState()
    {
        AllDayCheck.IsChecked = _allDay;
        FromDatePicker.Date = _fromDate;
        FromTimePicker.Time = _fromTime;
        UntilDatePicker.Date = _untilDate;
        UntilTimePicker.Time = _untilTime;
        ReplyBox.Text = _message;

        for (int i = 0; i < AudienceCombo.Items.Count; i++)
        {
            if (AudienceCombo.Items[i] is AudienceOption opt && opt.Value == _audience)
            {
                AudienceCombo.SelectedIndex = i;
                break;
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
    }

    private AwayRequest BuildCurrentRequest()
    {
        long fromUnix = SchedulingHelpers.ToLocalUnixSeconds(_fromDate, _allDay ? TimeSpan.Zero : _fromTime);
        long untilUnix = SchedulingHelpers.ToLocalUnixSeconds(_untilDate, _allDay ? TimeSpan.Zero : _untilTime);
        long[] ids = _ticked.OrderBy(id => id).ToArray();
        return new AwayRequest(ids, _allDay, fromUnix, untilUnix, _message, _audience, _declines);
    }

    private void Replan()
    {
        if (!_loaded) return;
        try
        {
            var plan = _model.Core.AwayPlan(BuildCurrentRequest());
            _rows = plan.Rows;
            _problem = plan.Problem;
            _failure = null;
        }
        catch (Exception ex)
        {
            _failure = SchedulingHelpers.FormatError(ex);
        }

        UpdateUi();
    }

    private bool CanTurnOn() =>
        _loaded &&
        !_working &&
        string.IsNullOrEmpty(_problem) &&
        _rows.Any(r => r.Enabled && _ticked.Contains(r.AccountId));

    private long[] ActiveAwayAccountIds() =>
        _rows.Where(r => !string.IsNullOrWhiteSpace(r.Current)).Select(r => r.AccountId).ToArray();

    private void UpdateUi()
    {
        FromTimePicker.Visibility = _allDay ? Visibility.Collapsed : Visibility.Visible;
        UntilTimePicker.Visibility = _allDay ? Visibility.Collapsed : Visibility.Visible;
        IncludedLabel.Visibility = _allDay ? Visibility.Visible : Visibility.Collapsed;

        var tickedRows = _rows.Where(r => r.Enabled && _ticked.Contains(r.AccountId)).ToArray();
        AudienceRow.Visibility = tickedRows.Any(r => r.SetsReplies) ? Visibility.Visible : Visibility.Collapsed;
        DeclineRow.Visibility = tickedRows.Any(r => r.DeclinesInvitations) ? Visibility.Visible : Visibility.Collapsed;

        WorkingPanel.Visibility = _working ? Visibility.Visible : Visibility.Collapsed;
        WorkingRing.IsActive = _working;

        FromDatePicker.IsEnabled = !_working;
        FromTimePicker.IsEnabled = !_working;
        UntilDatePicker.IsEnabled = !_working;
        UntilTimePicker.IsEnabled = !_working;
        AllDayCheck.IsEnabled = !_working;
        ReplyBox.IsEnabled = !_working;
        AudienceCombo.IsEnabled = !_working;
        DeclineCombo.IsEnabled = !_working;

        if (!string.IsNullOrWhiteSpace(_problem))
        {
            ProblemText.Text = _problem;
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

        IsPrimaryButtonEnabled = CanTurnOn();

        var activeIds = ActiveAwayAccountIds();
        if (activeIds.Length > 0)
        {
            SecondaryButtonText = "Turn Off";
            IsSecondaryButtonEnabled = !_working;
        }
        else
        {
            SecondaryButtonText = "";
            IsSecondaryButtonEnabled = false;
        }

        RenderRows();
    }

    private void RenderRows()
    {
        var t = _themeStore.Active;
        AccountsStack.Children.Clear();

        if (_loaded && _rows.Length == 0)
        {
            AccountsStack.Children.Add(new TextBlock
            {
                Text = "No account has a calendar Jolta can write to.",
                FontSize = 12.5,
                Foreground = t.Text3Brush,
                Margin = new Thickness(12),
            });
            return;
        }

        for (int i = 0; i < _rows.Length; i++)
        {
            var row = _rows[i];
            if (i > 0)
            {
                AccountsStack.Children.Add(new Border
                {
                    Height = 1,
                    Background = t.LineBrush,
                });
            }

            AccountsStack.Children.Add(BuildAccountRow(row, t));
        }
    }

    private Grid BuildAccountRow(AwayRow row, GraphiteTheme t)
    {
        var grid = new Grid
        {
            Padding = new Thickness(12, 10, 12, 10),
            ColumnSpacing = 10,
            Opacity = row.Enabled ? 1.0 : 0.72,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new CheckBox
        {
            MinWidth = 0,
            IsChecked = _ticked.Contains(row.AccountId),
            IsEnabled = row.Enabled && !_working,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -2, 0, 0),
        };
        long capturedId = row.AccountId;
        check.Checked += (_, _) =>
        {
            if (_ticked.Add(capturedId))
            {
                UpdateUi();
            }
        };
        check.Unchecked += (_, _) =>
        {
            if (_ticked.Remove(capturedId))
            {
                UpdateUi();
            }
        };
        Grid.SetColumn(check, 0);
        grid.Children.Add(check);

        var detailStack = new StackPanel { Spacing = 3 };

        // Address · Provider
        var headerText = new TextBlock
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        headerText.Inlines.Add(new Run
        {
            Text = row.Address,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
        });
        headerText.Inlines.Add(new Run
        {
            Text = $" · {row.Provider}",
            Foreground = t.Text2Brush,
        });
        detailStack.Children.Add(headerText);

        // Per-account live action preview line
        detailStack.Children.Add(new TextBlock
        {
            Text = row.Line,
            FontSize = 12,
            Foreground = row.Enabled ? t.Text2Brush : t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        // External link and/or Turn On Calendar link
        if (!string.IsNullOrWhiteSpace(row.LinkTitle) && !string.IsNullOrWhiteSpace(row.LinkUrl) || row.CalendarOff)
        {
            var linksRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Margin = new Thickness(-6, 1, 0, 0),
            };

            if (!string.IsNullOrWhiteSpace(row.LinkTitle) && !string.IsNullOrWhiteSpace(row.LinkUrl))
            {
                string linkUrl = row.LinkUrl;
                var linkBtn = new Button
                {
                    Content = $"{row.LinkTitle} ↗",
                    Height = 24,
                    Padding = new Thickness(6, 0, 6, 0),
                    FontSize = 11.5,
                    BorderThickness = new Thickness(0),
                };
                SchedulingHelpers.StyleQuietButton(linkBtn, t);
                linkBtn.Click += (_, _) => SchedulingHelpers.OpenExternalUrl(linkUrl);
                linksRow.Children.Add(linkBtn);
            }

            if (row.CalendarOff)
            {
                var calBtn = new Button
                {
                    Content = "Turn On Calendar",
                    Height = 24,
                    Padding = new Thickness(6, 0, 6, 0),
                    FontSize = 11.5,
                    BorderThickness = new Thickness(0),
                };
                SchedulingHelpers.StyleQuietButton(calBtn, t);
                calBtn.Click += (_, _) =>
                {
                    Hide();
                    if (_onOpenCalendarSettings is not null)
                    {
                        _onOpenCalendarSettings();
                    }
                    else
                    {
                        _model.RequestSettings("calendar");
                    }
                };
                linksRow.Children.Add(calBtn);
            }

            detailStack.Children.Add(linksRow);
        }

        // Active away indicator + inline Turn Off button
        if (!string.IsNullOrWhiteSpace(row.Current))
        {
            var activeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 3, 0, 0),
            };
            activeRow.Children.Add(new TextBlock
            {
                Text = row.Current,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = t.AccentTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var turnOffBtn = new Button
            {
                Content = "Turn Off",
                Height = 24,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                FontSize = 11.5,
                IsEnabled = !_working,
            };
            SchedulingHelpers.StyleSecondaryButton(turnOffBtn, t);
            turnOffBtn.Click += (_, _) => _ = TurnOffAccountsAsync([capturedId]);
            activeRow.Children.Add(turnOffBtn);
            detailStack.Children.Add(activeRow);
        }

        Grid.SetColumn(detailStack, 1);
        grid.Children.Add(detailStack);

        return grid;
    }

    // MARK: - Field Events

    private void OnFromDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressEvents || args.NewDate is not { } newDate) return;
        _fromDate = newDate;
        ClampUntilAfterFrom();
        Replan();
    }

    private void OnFromTimeChanged(object? sender, TimePickerValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _fromTime = e.NewTime;
        ClampUntilAfterFrom();
        Replan();
    }

    private void OnUntilDateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressEvents || args.NewDate is not { } newDate) return;
        _untilDate = newDate;
        Replan();
    }

    private void OnUntilTimeChanged(object? sender, TimePickerValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _untilTime = e.NewTime;
        Replan();
    }

    private void OnAllDayChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        _allDay = AllDayCheck.IsChecked == true;
        ClampUntilAfterFrom();
        Replan();
    }

    private void OnReplyTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _message = ReplyBox.Text ?? "";
    }

    private void OnAudienceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        if (AudienceCombo.SelectedItem is AudienceOption opt)
        {
            _audience = opt.Value;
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

    private void ClampUntilAfterFrom()
    {
        long fromUnix = SchedulingHelpers.ToLocalUnixSeconds(_fromDate, _allDay ? TimeSpan.Zero : _fromTime);
        long untilUnix = SchedulingHelpers.ToLocalUnixSeconds(_untilDate, _allDay ? TimeSpan.Zero : _untilTime);
        if (untilUnix >= fromUnix) return;

        long bumped = _allDay ? fromUnix : fromUnix + 3600;
        var dt = DateTimeOffset.FromUnixTimeSeconds(bumped).ToLocalTime();
        _untilDate = new DateTimeOffset(dt.Date, dt.Offset);
        _untilTime = dt.TimeOfDay;

        _suppressEvents = true;
        try
        {
            UntilDatePicker.Date = _untilDate;
            UntilTimePicker.Time = _untilTime;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    // MARK: - Apply & Turn Off

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!CanTurnOn())
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            bool ok = await ApplyAwayAsync();
            if (!ok)
            {
                args.Cancel = true;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnSecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var active = ActiveAwayAccountIds();
        if (active.Length == 0 || _working) return;

        var deferral = args.GetDeferral();
        try
        {
            await TurnOffAccountsAsync(active);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task ApplyAndCloseFromShortcutAsync()
    {
        if (await ApplyAwayAsync() && !_closed)
        {
            Hide();
        }
    }

    private async Task<bool> ApplyAwayAsync()
    {
        _working = true;
        _failure = null;
        UpdateUi();

        try
        {
            var req = BuildCurrentRequest();
            string toast = await _model.Core.SetAway(req);
            Changed = true;
            ResultToast = toast;
            try { _model.Core.CheckAway(); } catch { }
            if (!string.IsNullOrWhiteSpace(toast))
            {
                _model.ShowToast(toast);
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _failure = SchedulingHelpers.FormatError(ex);
            }
            return false;
        }
        finally
        {
            _working = false;
            if (!_closed)
            {
                UpdateUi();
            }
        }
    }

    private async Task TurnOffAccountsAsync(long[] accountIds)
    {
        if (_working || accountIds.Length == 0) return;

        _working = true;
        _failure = null;
        UpdateUi();

        try
        {
            string toast = await _model.Core.EndAway(accountIds);
            Changed = true;
            ResultToast = toast;
            try { _model.Core.CheckAway(); } catch { }
            if (!string.IsNullOrWhiteSpace(toast))
            {
                _model.ShowToast(toast);
            }
            if (!_closed)
            {
                Replan();
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _failure = SchedulingHelpers.FormatError(ex);
            }
        }
        finally
        {
            _working = false;
            if (!_closed)
            {
                UpdateUi();
            }
        }
    }
}
