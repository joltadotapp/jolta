using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using JoltaFFI;
using Windows.Foundation;
using Windows.System;

namespace Jolta.Scheduling;

/// <summary>
/// Graphite room picker dialog backed by Rust's room FFI methods:
/// directory rooms grouped by room list, recent rooms from past meetings,
/// manual room email entry, free-at-slot filter, minimum capacity filter,
/// and 5-hour availability bars.
/// </summary>
public sealed partial class RoomPickerDialog : ContentDialog
{
    private sealed record CapacityOption(uint Minimum, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RoomGroup(string Id, string Title, List<RoomInfo> Rooms);

    private static readonly uint[] CapacitySizes = [0, 2, 4, 6, 8, 12, 20];
    private static readonly HashSet<long> AskedConsentAccounts = [];

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly long _accountId;
    private readonly FindTimeSlot? _slot;
    private readonly long _barStart;
    private readonly long _barEnd;
    private readonly HashSet<string> _taken;

    private readonly Dictionary<string, PersonRow> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RoomInfo> _flatRooms = [];
    private readonly List<FrameworkElement> _rowElements = [];

    private RoomsOutcome? _outcome;
    private string _query = "";
    private bool _freeOnly = true;
    private uint _minimumCapacity;
    private int _selectedIndex;
    private string? _askingMessage;
    private string? _failureMessage;
    private Action? _noticeAction;
    private bool _loading;
    private bool _closed;
    private CancellationTokenSource? _typedLookupCts;
    private SignIn? _activeConsent;

    public string? SelectedRoomAddress { get; private set; }
    public string? SelectedRoomName { get; private set; }
    public RoomInfo? SelectedRoom { get; private set; }

    public RoomPickerDialog(
        AppModel model,
        ThemeStore themeStore,
        long accountId,
        FindTimeSlot? slot = null,
        long? fallbackStart = null,
        IEnumerable<string>? takenAddresses = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _accountId = accountId;
        _slot = slot;
        _taken = new HashSet<string>(
            (takenAddresses ?? []).Select(a => a.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        long anchor = slot?.Start ?? fallbackStart ?? DateTimeOffset.Now.ToUnixTimeSeconds();
        var anchorLocal = DateTimeOffset.FromUnixTimeSeconds(anchor).ToLocalTime();
        var hourStart = new DateTimeOffset(
            anchorLocal.Year, anchorLocal.Month, anchorLocal.Day, anchorLocal.Hour, 0, 0, anchorLocal.Offset);
        _barStart = hourStart.ToUnixTimeSeconds() - 2 * 3600;
        _barEnd = _barStart + 5 * 3600;

        InitializeComponent();

        foreach (uint size in CapacitySizes)
        {
            CapacityCombo.Items.Add(new CapacityOption(size, size == 0 ? "Any size" : $"{size}+ people"));
        }
        CapacityCombo.SelectedIndex = 0;

        if (_slot is not null)
        {
            FreeFilterButton.Visibility = Visibility.Visible;
            FreeFilterLabel.Text = $"Free at {SchedulingHelpers.FormatClock(_slot.Start)} to {SchedulingHelpers.FormatClock(_slot.End)}";
        }

        BarWindowText.Text = $"Bars show {SchedulingHelpers.FormatClock(_barStart)} to {SchedulingHelpers.FormatClock(_barEnd)}";

        ApplyTheme();
        RebuildList();
    }

    public void ApplyTheme()
    {
        var t = _themeStore.Active;
        SchedulingHelpers.ApplyDialogTheme(this, t, maxWidth: 520);

        SearchBorder.Background = t.BgBrush;
        SearchBorder.BorderBrush = t.LineBrush;
        SearchIcon.Foreground = t.Text3Brush;
        SchedulingHelpers.StyleFramelessTextInput(SearchBox, t);
        LoadingRing.Foreground = t.AccentBrush;

        UpdateFreeChipStyle(t);

        CapacityCombo.Background = t.BgBrush;
        CapacityCombo.BorderBrush = t.LineBrush;
        CapacityCombo.Foreground = t.TextBrush;

        NoticeBorder.Background = t.BgBrush;
        NoticeBorder.BorderBrush = t.LineBrush;
        NoticeTitle.Foreground = t.TextBrush;
        NoticeBody.Foreground = t.Text2Brush;
        SchedulingHelpers.StyleSecondaryButton(NoticeActionButton, t);

        ListContainer.Background = t.BgBrush;
        ListContainer.BorderBrush = t.LineBrush;

        FooterHints.Children.Clear();
        FooterHints.Children.Add(SchedulingHelpers.CreateKeyHint("↑↓", "move", t));
        FooterHints.Children.Add(SchedulingHelpers.CreateKeyHint("↩", "add room", t));
        BarWindowText.Foreground = t.Text3Brush;

        RenderNotice();
        RebuildList();
    }

    private void UpdateFreeChipStyle(GraphiteTheme t)
    {
        FreeFilterButton.Background = _freeOnly ? t.FocusFillBrush : t.TransparentBrush;
        FreeFilterButton.BorderBrush = _freeOnly ? t.AccentBrush : t.LineBrush;
        FreeFilterLabel.Foreground = _freeOnly ? t.TextBrush : t.Text2Brush;
        FreeFilterCheck.Foreground = t.AccentBrush;
        FreeFilterCheck.Visibility = _freeOnly ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        SearchBox.Focus(FocusState.Programmatic);
        await LoadRoomsAsync();
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        _closed = true;
        _typedLookupCts?.Cancel();
        if (_activeConsent is { } consent)
        {
            _activeConsent = null;
            try { consent.Cancel(); } catch { }
        }
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_flatRooms.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _flatRooms.Count)
        {
            args.Cancel = true;
            return;
        }

        CommitRoom(_flatRooms[_selectedIndex], hideDialog: false);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _query = SearchBox.Text ?? "";
        _selectedIndex = 0;
        RebuildList();
        ScheduleTypedLookup();
    }

    private void OnSearchPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down)
        {
            e.Handled = true;
            MoveSelection(1);
        }
        else if (e.Key == VirtualKey.Up)
        {
            e.Handled = true;
            MoveSelection(-1);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            if (_flatRooms.Count > 0 && _selectedIndex >= 0 && _selectedIndex < _flatRooms.Count)
            {
                e.Handled = true;
                CommitRoom(_flatRooms[_selectedIndex], hideDialog: true);
            }
        }
    }

    private void OnFreeFilterClick(object sender, RoutedEventArgs e)
    {
        _freeOnly = !_freeOnly;
        _selectedIndex = 0;
        UpdateFreeChipStyle(_themeStore.Active);
        RebuildList();
    }

    private void OnCapacitySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CapacityCombo.SelectedItem is CapacityOption opt)
        {
            _minimumCapacity = opt.Minimum;
            _selectedIndex = 0;
            RebuildList();
        }
    }

    private void OnNoticeActionClick(object sender, RoutedEventArgs e)
    {
        _noticeAction?.Invoke();
    }

    private void MoveSelection(int delta)
    {
        if (_flatRooms.Count == 0) return;
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, _flatRooms.Count - 1);
        RebuildList();
        ScrollSelectedIntoView();
    }

    private void ScrollSelectedIntoView()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rowElements.Count) return;
        var el = _rowElements[_selectedIndex];
        el.StartBringIntoView();
    }

    private void CommitRoom(RoomInfo room, bool hideDialog)
    {
        SelectedRoom = room;
        SelectedRoomAddress = room.Address;
        SelectedRoomName = string.IsNullOrWhiteSpace(room.Name) ? room.Address : room.Name;
        if (hideDialog)
        {
            Hide();
        }
    }

    private void SetLoading(bool loading)
    {
        _loading = loading;
        bool active = _loading || _askingMessage is not null;
        LoadingRing.IsActive = active;
        LoadingRing.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadRoomsAsync()
    {
        if (_closed) return;
        SetLoading(true);
        _failureMessage = null;
        RenderNotice();

        try
        {
            var current = _model.Core.Rooms(_accountId);
            if (_closed) return;
            _outcome = current;
            RenderNotice();
            RebuildList();

            await LookUpAvailabilityAsync(current.Rooms.Select(r => r.Address));
            if (_closed) return;

            if (current.Access is RoomAccess.NotAsked && !AskedConsentAccounts.Contains(_accountId))
            {
                await AskConsentAsync();
                return;
            }

            if (current.Stale)
            {
                var refreshed = await _model.Core.RefreshRooms(_accountId);
                if (_closed) return;
                _outcome = refreshed;
                RenderNotice();
                RebuildList();
                await LookUpAvailabilityAsync(refreshed.Rooms.Select(r => r.Address));
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _failureMessage = SchedulingHelpers.FormatError(ex);
                RenderNotice();
            }
        }
        finally
        {
            if (!_closed)
            {
                SetLoading(false);
            }
        }
    }

    private async Task AskConsentAsync()
    {
        if (_closed) return;
        AskedConsentAccounts.Add(_accountId);
        _askingMessage = "Continue in your browser: Microsoft asks whether Jolta may read your organization's rooms.";
        _failureMessage = null;
        SetLoading(true);
        RenderNotice();

        SignIn? session = null;
        try
        {
            session = await _model.Core.BeginRoomsConsent(_accountId);
            if (_closed)
            {
                try { session.Cancel(); } catch { }
                return;
            }

            _activeConsent = session;
            SchedulingHelpers.OpenExternalUrl(session.Url());
            try
            {
                await session.Finish();
            }
            catch
            {
                // Refusal or cancellation is reflected in Core.Rooms().Access.
            }

            if (_closed) return;
            var current = _model.Core.Rooms(_accountId);
            _outcome = current;
            _askingMessage = null;
            RenderNotice();
            RebuildList();
            await LookUpAvailabilityAsync(current.Rooms.Select(r => r.Address));
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _askingMessage = null;
                _failureMessage = SchedulingHelpers.FormatError(ex);
                RenderNotice();
            }
        }
        finally
        {
            if (session is not null)
            {
                if (ReferenceEquals(_activeConsent, session)) _activeConsent = null;
                try { session.Dispose(); } catch { }
            }
            if (!_closed)
            {
                _askingMessage = null;
                SetLoading(false);
                RenderNotice();
            }
        }
    }

    private async Task LookUpAvailabilityAsync(IEnumerable<string> addresses)
    {
        var missing = addresses
            .Where(a => !string.IsNullOrWhiteSpace(a) && !_busy.ContainsKey(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length == 0 || _closed) return;

        try
        {
            var rows = await _model.Core.RoomAvailability(_accountId, missing, _barStart, _barEnd);
            if (_closed) return;
            foreach (var row in rows)
            {
                _busy[row.Address] = row;
            }
            RebuildList();
        }
        catch
        {
            // Keep rooms listed even if free/busy lookup fails.
        }
    }

    private void ScheduleTypedLookup()
    {
        _typedLookupCts?.Cancel();
        var typed = GetTypedRoom();
        if (typed is null) return;

        var cts = new CancellationTokenSource();
        _typedLookupCts = cts;
        var address = typed.Address;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, cts.Token);
                if (cts.IsCancellationRequested) return;
                DispatcherQueue?.TryEnqueue(async () =>
                {
                    if (_closed || cts.IsCancellationRequested) return;
                    if (string.Equals(GetTypedRoom()?.Address, address, StringComparison.OrdinalIgnoreCase))
                    {
                        await LookUpAvailabilityAsync([address]);
                    }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void RenderNotice()
    {
        _noticeAction = null;
        NoticeActionButton.Visibility = Visibility.Collapsed;
        NoticeBody.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrEmpty(_askingMessage))
        {
            NoticeTitle.Text = _askingMessage;
            NoticeBorder.Visibility = Visibility.Visible;
            return;
        }

        if (!string.IsNullOrEmpty(_failureMessage))
        {
            NoticeTitle.Text = "Couldn't read the rooms";
            NoticeBody.Text = _failureMessage;
            NoticeBody.Visibility = Visibility.Visible;
            NoticeActionButton.Content = "Try Again";
            NoticeActionButton.Visibility = Visibility.Visible;
            _noticeAction = () => _ = LoadRoomsAsync();
            NoticeBorder.Visibility = Visibility.Visible;
            return;
        }

        if (_outcome is null)
        {
            NoticeBorder.Visibility = Visibility.Collapsed;
            return;
        }

        switch (_outcome.Access)
        {
            case RoomAccess.Refused r:
                string reason = r.Reason.EndsWith('.') ? r.Reason : r.Reason + ".";
                NoticeTitle.Text = "Room lists need your admin's OK";
                NoticeBody.Text =
                    $"Your organization lets only an admin allow Jolta to read its rooms (permission \"Read all company places\"). Microsoft said: {reason}";
                NoticeBody.Visibility = Visibility.Visible;
                NoticeActionButton.Content = "Ask for Access";
                NoticeActionButton.Visibility = Visibility.Visible;
                _noticeAction = () => _ = AskConsentAsync();
                NoticeBorder.Visibility = Visibility.Visible;
                break;

            case RoomAccess.NotAsked:
                NoticeTitle.Text = "Room lists need your OK";
                NoticeBody.Text = "Jolta asks Microsoft to read your organization's rooms, with their size and building.";
                NoticeBody.Visibility = Visibility.Visible;
                NoticeActionButton.Content = "Ask for Access";
                NoticeActionButton.Visibility = Visibility.Visible;
                _noticeAction = () => _ = AskConsentAsync();
                NoticeBorder.Visibility = Visibility.Visible;
                break;

            case RoomAccess.Granted when _outcome.NoneListed:
                NoticeTitle.Text = "Your organization hasn't set up room lists";
                NoticeBody.Text = "Rooms from your meetings and a typed address still work.";
                NoticeBody.Visibility = Visibility.Visible;
                NoticeBorder.Visibility = Visibility.Visible;
                break;

            default:
                NoticeBorder.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private RoomInfo? GetTypedRoom()
    {
        string q = _query.Trim().ToLowerInvariant();
        if (!IsAddress(q)) return null;
        if (_taken.Contains(q)) return null;
        if ((_outcome?.Rooms ?? []).Any(r => string.Equals(r.Address, q, StringComparison.OrdinalIgnoreCase))) return null;
        return new RoomInfo(q, q, null, null, null, null, false, RoomOrigin.Typed);
    }

    private bool IsRoomFree(string address)
    {
        if (_slot is null) return true;
        return IsRoomFreeAt(address, _slot);
    }

    private bool IsRoomFreeAt(string address, FindTimeSlot slot)
    {
        if (!_busy.TryGetValue(address, out var row)) return true;
        return !row.Busy.Any(b => b.Kind != BusyKind.Elsewhere && b.Start < slot.End && b.End > slot.Start);
    }

    private List<RoomGroup> BuildGroups()
    {
        string q = _query.Trim();
        var shown = (_outcome?.Rooms ?? []).Where(r =>
            !_taken.Contains(r.Address) &&
            (string.IsNullOrEmpty(q) ||
             r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             r.Address.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             (r.Place?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)) &&
            (_minimumCapacity == 0 || (r.Capacity is null || r.Capacity.Value >= _minimumCapacity)) &&
            (!_freeOnly || _slot is null || IsRoomFree(r.Address))
        ).ToList();

        var groups = new List<RoomGroup>();
        var directory = shown.Where(r => r.Origin == RoomOrigin.Directory).ToList();

        var listNames = new List<string>();
        foreach (var r in directory)
        {
            if (!string.IsNullOrWhiteSpace(r.List) && !listNames.Contains(r.List))
            {
                listNames.Add(r.List);
            }
        }

        foreach (var name in listNames)
        {
            groups.Add(new RoomGroup(
                $"list-{name}",
                name.ToUpperInvariant(),
                directory.Where(r => r.List == name).ToList()));
        }

        var unlisted = directory.Where(r => string.IsNullOrWhiteSpace(r.List)).ToList();
        if (unlisted.Count > 0)
        {
            groups.Add(new RoomGroup("unlisted", groups.Count == 0 ? "ROOMS" : "OTHER ROOMS", unlisted));
        }

        var recent = shown.Where(r => r.Origin == RoomOrigin.Recent).ToList();
        if (recent.Count > 0)
        {
            groups.Add(new RoomGroup("recent", groups.Count == 0 ? "RECENT ROOMS" : "RECENT", recent));
        }

        if (GetTypedRoom() is { } typed)
        {
            groups.Add(new RoomGroup("typed", "TYPED ADDRESS", [typed]));
        }

        return groups;
    }

    private void RebuildList()
    {
        var t = _themeStore.Active;
        var groups = BuildGroups();
        _flatRooms.Clear();
        _rowElements.Clear();
        RoomsStack.Children.Clear();

        foreach (var g in groups)
        {
            _flatRooms.AddRange(g.Rooms);
        }

        if (_flatRooms.Count == 0)
        {
            _selectedIndex = 0;
            IsPrimaryButtonEnabled = false;

            if (_outcome is not null)
            {
                string empty = (_outcome.Rooms.Length > 0)
                    ? "No room fits. Change the filters, or type a room's address."
                    : "No rooms yet: none on your meetings of the last 180 days. Type a room's address.";
                RoomsStack.Children.Add(new TextBlock
                {
                    Text = empty,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    Margin = new Thickness(12, 14, 12, 10),
                });
            }
            return;
        }

        _selectedIndex = Math.Clamp(_selectedIndex, 0, _flatRooms.Count - 1);
        IsPrimaryButtonEnabled = true;

        int flatIdx = 0;
        foreach (var g in groups)
        {
            RoomsStack.Children.Add(new TextBlock
            {
                Text = g.Title,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.Text3Brush,
                Margin = new Thickness(12, 10, 12, 4),
            });

            foreach (var room in g.Rooms)
            {
                int index = flatIdx++;
                bool current = index == _selectedIndex;
                var rowEl = BuildRoomRow(room, g.Id, current, index, t);
                _rowElements.Add(rowEl);
                RoomsStack.Children.Add(rowEl);
            }
        }
    }

    private Border BuildRoomRow(RoomInfo room, string groupId, bool current, int index, GraphiteTheme t)
    {
        _busy.TryGetValue(room.Address, out var state);
        bool busyAtSlot = _slot is not null && !IsRoomFreeAt(room.Address, _slot);

        string detail;
        if (room.Origin == RoomOrigin.Typed)
        {
            detail = state?.Unknown ?? "Typed address";
        }
        else if (busyAtSlot && _slot is not null)
        {
            detail = $"Busy at {SchedulingHelpers.FormatClock(_slot.Start)}";
        }
        else if (groupId.StartsWith("list-", StringComparison.Ordinal) || groupId == "unlisted")
        {
            detail = room.Equipment ?? room.Place ?? room.Address;
        }
        else
        {
            detail = room.Place ?? "From your meetings";
        }

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });

        // Orange focus caret for keyboard-selected row
        var caret = new Polygon
        {
            Points = [new Point(0, 0), new Point(5, 4), new Point(0, 8)],
            Fill = t.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = current ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetColumn(caret, 0);
        grid.Children.Add(caret);

        var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(new TextBlock
        {
            Text = room.Name,
            FontSize = 12.5,
            FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = busyAtSlot ? t.Text3Brush : t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        nameStack.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11,
            Foreground = t.Text3Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(nameStack, 1);
        grid.Children.Add(nameStack);

        var capText = new TextBlock
        {
            Text = room.Capacity is { } c ? c.ToString() : "–",
            FontSize = 11,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Foreground = t.Text3Brush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(capText, room.Capacity is { } cap ? $"Seats {cap}" : "Size not known");
        Grid.SetColumn(capText, 2);
        grid.Children.Add(capText);

        var bar = BuildRoomBar(state, t);
        Grid.SetColumn(bar, 3);
        grid.Children.Add(bar);

        var border = new Border
        {
            Background = current ? t.FocusFillBrush : t.TransparentBrush,
            Padding = new Thickness(8, 6, 12, 6),
            Child = grid,
        };
        ToolTipService.SetToolTip(border, room.Address);

        border.PointerEntered += (_, _) =>
        {
            if (index != _selectedIndex) border.Background = t.HoverFillBrush;
        };
        border.PointerExited += (_, _) =>
        {
            border.Background = index == _selectedIndex ? t.FocusFillBrush : t.TransparentBrush;
        };
        border.PointerPressed += (_, _) =>
        {
            _selectedIndex = index;
            RebuildList();
        };
        border.DoubleTapped += (_, _) =>
        {
            CommitRoom(room, hideDialog: true);
        };

        return border;
    }

    private Border BuildRoomBar(PersonRow? state, GraphiteTheme t)
    {
        const double barWidth = 116;
        const double barHeight = 14;
        long span = Math.Max(_barEnd - _barStart, 1);

        var canvas = new Canvas
        {
            Width = barWidth,
            Height = barHeight,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, barWidth, barHeight) },
        };

        double ToX(long unix) => barWidth * (unix - _barStart) / span;

        if (state?.Unknown is not null)
        {
            for (double x = 0; x < barWidth + barHeight; x += 6)
            {
                canvas.Children.Add(new Line
                {
                    X1 = x,
                    Y1 = 0,
                    X2 = x - barHeight,
                    Y2 = barHeight,
                    Stroke = t.LineBrush,
                    StrokeThickness = 1,
                });
            }
        }

        if (state is not null)
        {
            var roomFill = new SolidColorBrush(SchedulingHelpers.BusyBar(t, isRoom: true));
            foreach (var b in state.Busy)
            {
                if (b.End <= _barStart || b.Start >= _barEnd) continue;
                double a = ToX(Math.Max(b.Start, _barStart));
                double e = ToX(Math.Min(b.End, _barEnd));
                var rect = new Border
                {
                    Width = Math.Max(e - a, 2),
                    Height = barHeight - 4,
                    CornerRadius = new CornerRadius(2),
                    Background = roomFill,
                };
                Canvas.SetLeft(rect, a);
                Canvas.SetTop(rect, 2);
                canvas.Children.Add(rect);
            }
        }

        if (_slot is not null && _slot.End > _barStart && _slot.Start < _barEnd)
        {
            double a = ToX(Math.Max(_slot.Start, _barStart));
            double e = ToX(Math.Min(_slot.End, _barEnd));
            double w = Math.Max(e - a, 2);

            var mark = new Rectangle
            {
                Width = w,
                Height = barHeight,
                Fill = new SolidColorBrush(SchedulingHelpers.WithAlpha(t.Accent, 0x28)),
            };
            Canvas.SetLeft(mark, a);
            Canvas.SetTop(mark, 0);
            canvas.Children.Add(mark);

            canvas.Children.Add(new Line
            {
                X1 = a,
                Y1 = 0,
                X2 = a,
                Y2 = barHeight,
                Stroke = t.AccentBrush,
                StrokeThickness = 1.5,
            });
            canvas.Children.Add(new Line
            {
                X1 = a + w,
                Y1 = 0,
                X2 = a + w,
                Y2 = barHeight,
                Stroke = t.AccentBrush,
                StrokeThickness = 1.5,
            });
        }

        var container = new Border
        {
            Width = barWidth,
            Height = barHeight,
            CornerRadius = new CornerRadius(4),
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(0.75),
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas,
        };
        if (!string.IsNullOrEmpty(state?.Unknown))
        {
            ToolTipService.SetToolTip(container, state.Unknown);
        }

        return container;
    }

    public static bool IsAddress(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Contains(' ')) return false;
        int at = s.IndexOf('@');
        if (at <= 0 || at != s.LastIndexOf('@')) return false;
        string domain = s[(at + 1)..];
        return domain.Contains('.') && !domain.StartsWith('.') && !domain.EndsWith('.');
    }
}
