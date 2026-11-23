using System.Globalization;
using Jolta.Calendar;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.Text;

namespace Jolta.Reader;

/// <summary>
/// Displays time slots held by a sent email in the open conversation (matching HoldsLineView
/// in apple/Jolta/Reader.swift): booked slots carry a checkmark, taken slots are struck through,
/// held slots can be picked as cursor, and Book (B) / Release All act through the Rust core.
/// </summary>
public sealed partial class HoldsLineView : UserControl
{
    private const string HoldsHue = "#8a7a5a";

    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action<EventDraft>? _onBookDraft;
    private long? _threadId;
    private HoldLine? _line;
    private long? _cursorStart;
    private HoldNotice? _lastReleaseNotice;

    public event EventHandler<EventDraft>? BookHoldRequested;

    public HoldLine? CurrentLine => _line;

    public HoldSlotRow? SelectedSlot
    {
        get
        {
            if (_line is null) return null;
            HoldSlotRow? firstHeld = null;
            foreach (var slot in _line.Slots)
            {
                if (slot.State != HoldState.Held) continue;
                firstHeld ??= slot;
                if (_cursorStart is { } cur && slot.Start == cur) return slot;
            }
            return firstHeld;
        }
    }

    public HoldsLineView()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Action<EventDraft>? onBookDraft = null)
    {
        Unsubscribe();
        _model = model;
        _themeStore = themeStore;
        _onBookDraft = onBookDraft;

        _model.CoreEventReceived += OnCoreEventReceived;
        _themeStore.Changed += ApplyTheme;
        ApplyTheme();
    }

    public void RefreshForThread(long? threadId)
    {
        _threadId = threadId;
        if (_model is null || threadId is not { } tid)
        {
            _line = null;
            _cursorStart = null;
            Visibility = Visibility.Collapsed;
            SlotsPanel.Children.Clear();
            return;
        }

        HoldLine? next = null;
        try
        {
            next = _model.Core.HoldsForThread(tid);
        }
        catch
        {
            next = null;
        }

        if (next?.SetId != _line?.SetId)
        {
            _cursorStart = null;
        }
        _line = next;
        RenderLine();
    }

    public void BookCurrentHold()
    {
        if (_model is null) return;
        var slot = SelectedSlot;
        if (_line is null || slot is null)
        {
            _model.ShowToast("No held time to book in this conversation");
            return;
        }

        try
        {
            var draft = _model.Core.BookHold(_line.SetId, slot.Start);
            _onBookDraft?.Invoke(draft);
            BookHoldRequested?.Invoke(this, draft);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    public void ReleaseAllHolds()
    {
        if (_model is null || _line is null) return;
        try
        {
            var notice = _model.Core.ReleaseHolds(_line.SetId);
            _lastReleaseNotice = notice;
            _model.ShowToast(string.IsNullOrWhiteSpace(notice.Text) ? "Holds released" : notice.Text);
            RefreshForThread(_threadId);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    public void UndoLastRelease()
    {
        if (_model is null || _lastReleaseNotice is not { } notice || notice.Undo.Length == 0) return;
        _lastReleaseNotice = null;
        try
        {
            var text = _model.Core.UndoHoldRelease(notice.SetId, notice.Undo);
            _model.ShowToast(string.IsNullOrWhiteSpace(text) ? "Holds restored" : text);
            RefreshForThread(_threadId);
        }
        catch (Exception ex)
        {
            _model.ShowToast(ex.Message);
        }
    }

    public void ApplyTheme()
    {
        var theme = _themeStore?.Active ?? GraphiteTheme.Dark;
        CardBorder.Background = theme.RaiseBrush;
        CardBorder.BorderBrush = theme.LineBrush;
        HoldSwatch.Background = CalendarColorHelper.BarBrush(HoldsHue, theme);
        TitleText.Foreground = theme.TextBrush;
        AskText.Foreground = theme.Text2Brush;

        BookButton.Background = theme.FocusFillBrush;
        BookButton.BorderBrush = theme.LineBrush;
        BookLabelText.Foreground = theme.TextBrush;
        BookKeycapBorder.Background = theme.KbdBrush;
        BookKeycapText.Foreground = theme.KbdTextBrush;

        ReleaseAllButton.Background = theme.TransparentBrush;
        ReleaseAllButton.BorderBrush = theme.LineBrush;
        ReleaseAllButton.Foreground = theme.Text2Brush;

        RenderChips();
    }

    private void RenderLine()
    {
        if (_line is null)
        {
            Visibility = Visibility.Collapsed;
            SlotsPanel.Children.Clear();
            return;
        }

        Visibility = Visibility.Visible;
        TitleText.Text = _line.Title;

        if (!string.IsNullOrWhiteSpace(_line.Ask))
        {
            AskText.Text = _line.Ask;
            AskText.Visibility = Visibility.Visible;
        }
        else
        {
            AskText.Text = "";
            AskText.Visibility = Visibility.Collapsed;
        }

        UpdateBookButton();
        RenderChips();
    }

    private void UpdateBookButton()
    {
        var cursor = SelectedSlot;
        if (cursor is not null)
        {
            BookLabelText.Text = $"Book {FormatShortSlot(cursor)}";
            BookButton.Visibility = Visibility.Visible;
        }
        else
        {
            BookButton.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderChips()
    {
        SlotsPanel.Children.Clear();
        if (_line is null) return;

        var theme = _themeStore?.Active ?? GraphiteTheme.Dark;
        var cursor = SelectedSlot;

        foreach (var slot in _line.Slots)
        {
            bool isCurrent = slot.State == HoldState.Held && cursor is not null && slot.Start == cursor.Start;
            bool isBooked = slot.State == HoldState.Booked;
            bool isTaken = slot.State == HoldState.Taken;

            var contentPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (isBooked)
            {
                contentPanel.Children.Add(new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = theme.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }

            contentPanel.Children.Add(new TextBlock
            {
                Text = slot.Label,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = (isCurrent || isBooked) ? theme.TextBrush : theme.Text2Brush,
                TextDecorations = isTaken ? TextDecorations.Strikethrough : TextDecorations.None,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var capturedStart = slot.Start;
            var chipButton = new Button
            {
                Content = contentPanel,
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(isCurrent ? 1.5 : 1),
                BorderBrush = isCurrent ? theme.AccentBrush : theme.LineBrush,
                Background = isCurrent ? theme.FocusFillBrush : theme.TransparentBrush,
                Opacity = isTaken ? 0.5 : 1.0,
                IsEnabled = slot.State == HoldState.Held,
                IsTabStop = false,
            };

            ToolTipService.SetToolTip(
                chipButton,
                slot.State switch
                {
                    HoldState.Taken => "No longer free",
                    HoldState.Booked => "Booked",
                    _ => "Held",
                });

            if (slot.State == HoldState.Held)
            {
                chipButton.Click += (_, _) =>
                {
                    _cursorStart = capturedStart;
                    UpdateBookButton();
                    RenderChips();
                };
            }

            SlotsPanel.Children.Add(chipButton);
        }
    }

    private static string FormatShortSlot(HoldSlotRow slot)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(slot.Start).ToLocalTime();
        return dt.ToString("ddd HH:mm", CultureInfo.CurrentCulture);
    }

    private void OnBookClick(object sender, RoutedEventArgs e) => BookCurrentHold();

    private void OnReleaseAllClick(object sender, RoutedEventArgs e) => ReleaseAllHolds();

    private void OnCoreEventReceived(CoreEvent ev)
    {
        if (_threadId is null) return;
        if (ev is CoreEvent.CalendarChanged or CoreEvent.ListsChanged)
        {
            RefreshForThread(_threadId);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unsubscribe();

    private void Unsubscribe()
    {
        if (_model is not null)
        {
            _model.CoreEventReceived -= OnCoreEventReceived;
        }
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
    }
}
