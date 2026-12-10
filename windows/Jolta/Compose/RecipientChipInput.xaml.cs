using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace Jolta.Compose;

/// <summary>
/// Flow panel for recipient pill chips plus a trailing inline TextBox that stretches
/// to fill the remaining horizontal width of the last row (wrapping to a new row if narrow).
/// </summary>
public sealed class ChipWrapPanel : Panel
{
    public double HorizontalSpacing { get; set; } = 6;
    public double VerticalSpacing { get; set; } = 4;
    public Thickness Padding { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width)
            ? 10000
            : Math.Max(0, availableSize.Width - Padding.Left - Padding.Right);

        double x = 0;
        double y = 0;
        double rowHeight = 0;
        double usedWidth = 0;

        int count = Children.Count;
        for (int i = 0; i < count; i++)
        {
            var child = Children[i];
            bool isLast = i == count - 1;

            if (isLast && child is TextBox)
            {
                double minInputWidth = 110;
                double remaining = double.IsInfinity(availableSize.Width) ? minInputWidth : maxWidth - x;
                if (x > 0 && remaining < minInputWidth)
                {
                    y += rowHeight + VerticalSpacing;
                    x = 0;
                    rowHeight = 0;
                    remaining = double.IsInfinity(availableSize.Width) ? minInputWidth : maxWidth;
                }

                double targetW = Math.Max(minInputWidth, remaining);
                child.Measure(new Size(targetW, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
                usedWidth = Math.Max(usedWidth, x + Math.Min(targetW, maxWidth));
                x += targetW;
            }
            else
            {
                child.Measure(new Size(maxWidth, double.PositiveInfinity));
                double w = Math.Min(child.DesiredSize.Width, maxWidth);
                double h = child.DesiredSize.Height;

                if (x > 0 && x + w > maxWidth)
                {
                    y += rowHeight + VerticalSpacing;
                    x = 0;
                    rowHeight = 0;
                }

                rowHeight = Math.Max(rowHeight, h);
                usedWidth = Math.Max(usedWidth, x + w);
                x += w + HorizontalSpacing;
            }
        }

        double totalHeight = y + rowHeight + Padding.Top + Padding.Bottom;
        double totalWidth = double.IsInfinity(availableSize.Width)
            ? usedWidth + Padding.Left + Padding.Right
            : availableSize.Width;

        return new Size(Math.Max(0, totalWidth), Math.Max(0, totalHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = Math.Max(0, finalSize.Width - Padding.Left - Padding.Right);
        double x = 0;
        double y = 0;
        double rowHeight = 0;

        int count = Children.Count;
        var rowItems = new List<(UIElement Child, double X, double Width, double Height)>();

        void FlushRow(double rowY, double rHeight)
        {
            foreach (var item in rowItems)
            {
                double offsetY = rowY + Math.Max(0, (rHeight - item.Height) / 2.0);
                item.Child.Arrange(new Rect(Padding.Left + item.X, Padding.Top + offsetY, item.Width, item.Height));
            }
            rowItems.Clear();
        }

        for (int i = 0; i < count; i++)
        {
            var child = Children[i];
            bool isLast = i == count - 1;

            if (isLast && child is TextBox)
            {
                double remaining = maxWidth - x;
                double minInputWidth = 110;
                if (x > 0 && remaining < minInputWidth)
                {
                    FlushRow(y, rowHeight);
                    y += rowHeight + VerticalSpacing;
                    x = 0;
                    rowHeight = 0;
                    remaining = maxWidth;
                }

                double w = Math.Max(1, remaining);
                double h = child.DesiredSize.Height;
                rowHeight = Math.Max(rowHeight, h);
                rowItems.Add((child, x, w, h));
                x += w;
            }
            else
            {
                double w = Math.Min(child.DesiredSize.Width, maxWidth);
                double h = child.DesiredSize.Height;
                if (x > 0 && x + w > maxWidth)
                {
                    FlushRow(y, rowHeight);
                    y += rowHeight + VerticalSpacing;
                    x = 0;
                    rowHeight = 0;
                }

                rowHeight = Math.Max(rowHeight, h);
                rowItems.Add((child, x, w, h));
                x += w + HorizontalSpacing;
            }
        }

        FlushRow(y, rowHeight);
        return finalSize;
    }
}

/// <summary>
/// Graphite-styled recipient pill chip input with inline entry box, paste splitting,
/// Backspace removal, and live Rust-backed autocomplete (<see cref="Core.SuggestAddresses"/>
/// and <see cref="Core.ForgetAddress"/>).
/// </summary>
public sealed partial class RecipientChipInput : UserControl
{
    private readonly List<string> _chips = [];
    private GraphiteTheme _theme = GraphiteTheme.Dark;
    private Func<Core?>? _getCore;
    private Func<long?>? _getAccountId;
    private Func<string>? _getAllRecipients;

    private PersonInfo[] _suggestions = [];
    private int _selectedSuggestionIndex;
    private bool _suggestionsDismissed;
    private bool _isPointerOverPopup;
    private bool _suppressEntryChanged;

    public event Action? AddressesChanged;
    public event Action? InputGotFocus;
    public event Action? InputLostFocus;

    public bool HasInputFocus => EntryBox.FocusState != FocusState.Unfocused;
    public bool IsSuggestionsOpen => SuggestionsPopup.IsOpen && _suggestions.Length > 0;

    public string PlaceholderText
    {
        get => EntryBox.PlaceholderText;
        set
        {
            _placeholder = value;
            UpdatePlaceholder();
        }
    }
    private string _placeholder = "";

    /// <summary>
    /// Comma-separated address string synced with <see cref="ComposeData.To"/>,
    /// <see cref="ComposeData.Cc"/>, or <see cref="ComposeData.Bcc"/>.
    /// Includes any uncommitted text currently typed in the inline entry box.
    /// </summary>
    public string AddressesText
    {
        get
        {
            var items = new List<string>(_chips);
            string pending = (EntryBox.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(pending))
            {
                items.AddRange(ComposeHelpers.SplitAddressList(pending));
            }
            return string.Join(", ", items);
        }
        set
        {
            _chips.Clear();
            foreach (string entry in ComposeHelpers.SplitAddressList(value))
            {
                AddChipInternal(entry);
            }

            _suppressEntryChanged = true;
            EntryBox.Text = "";
            _suppressEntryChanged = false;

            HideSuggestions();
            RebuildChips();
            UpdatePlaceholder();
        }
    }

    public RecipientChipInput()
    {
        InitializeComponent();
        ApplyTheme(_theme);
    }

    public void Configure(
        Func<Core?> getCore,
        Func<long?> getAccountId,
        Func<string> getAllRecipients)
    {
        _getCore = getCore;
        _getAccountId = getAccountId;
        _getAllRecipients = getAllRecipients;
    }

    public void FocusInput()
    {
        EntryBox.Focus(FocusState.Programmatic);
        EntryBox.SelectionStart = EntryBox.Text?.Length ?? 0;
        EntryBox.SelectionLength = 0;
    }

    public void CommitPendingInput()
    {
        string raw = (EntryBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(raw)) return;

        bool changed = false;
        foreach (string entry in ComposeHelpers.SplitAddressList(raw))
        {
            if (AddChipInternal(entry)) changed = true;
        }

        _suppressEntryChanged = true;
        EntryBox.Text = "";
        _suppressEntryChanged = false;

        HideSuggestions();
        RebuildChips();
        UpdatePlaceholder();

        if (changed) AddressesChanged?.Invoke();
    }

    public void HideSuggestions()
    {
        _suggestions = [];
        _selectedSuggestionIndex = 0;
        SuggestionsListPanel.Children.Clear();
        SuggestionsPopup.IsOpen = false;
    }

    /// <summary>
    /// Handles suggestion list keyboard navigation when this input has focus.
    /// Returns true if the key was consumed.
    /// </summary>
    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!IsSuggestionsOpen) return false;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);
        if (ctrl || alt) return false;

        int visibleCount = Math.Min(_suggestions.Length, 8);
        if (visibleCount <= 0) return false;

        switch (e.Key)
        {
            case VirtualKey.Down:
                _selectedSuggestionIndex = (_selectedSuggestionIndex + 1) % visibleCount;
                RenderSuggestions();
                e.Handled = true;
                return true;

            case VirtualKey.Up:
                _selectedSuggestionIndex = (_selectedSuggestionIndex - 1 + visibleCount) % visibleCount;
                RenderSuggestions();
                e.Handled = true;
                return true;

            case VirtualKey.Enter:
            case VirtualKey.Tab:
                AcceptSuggestion(_suggestions[Math.Clamp(_selectedSuggestionIndex, 0, visibleCount - 1)]);
                e.Handled = true;
                return true;

            case VirtualKey.Escape:
                _suggestionsDismissed = true;
                HideSuggestions();
                e.Handled = true;
                return true;
        }

        return false;
    }

    public void ApplyTheme(GraphiteTheme t)
    {
        _theme = t;
        RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;

        EntryBox.Background = t.TransparentBrush;
        EntryBox.Foreground = t.TextBrush;
        EntryBox.PlaceholderForeground = t.Text3Brush;
        EntryBox.Resources["TextControlBackground"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlBackgroundPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlBackgroundFocused"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlBorderBrush"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlBorderBrushPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        EntryBox.Resources["TextControlForeground"] = new SolidColorBrush(t.Text);
        EntryBox.Resources["TextControlForegroundPointerOver"] = new SolidColorBrush(t.Text);
        EntryBox.Resources["TextControlForegroundFocused"] = new SolidColorBrush(t.Text);

        SuggestionsBorder.Background = t.RaiseBrush;
        SuggestionsBorder.BorderBrush = t.LineBrush;

        RebuildChips();
        if (SuggestionsPopup.IsOpen)
        {
            RenderSuggestions();
        }
    }

    private bool AddChipInternal(string entry)
    {
        string trimmed = entry.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        string key = ComposeHelpers.ExtractAddressKey(trimmed);
        if (_chips.Any(existing => ComposeHelpers.ExtractAddressKey(existing) == key))
            return false;

        _chips.Add(trimmed);
        return true;
    }

    private void RemoveChipAt(int index)
    {
        if (index < 0 || index >= _chips.Count) return;
        _chips.RemoveAt(index);
        RebuildChips();
        UpdatePlaceholder();
        AddressesChanged?.Invoke();
    }

    private void UpdatePlaceholder()
    {
        EntryBox.PlaceholderText = _chips.Count == 0 ? _placeholder : "";
    }

    private void RebuildChips()
    {
        // Keep EntryBox as the final child in ChipsHostPanel; remove only chip elements before it.
        for (int i = ChipsHostPanel.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(ChipsHostPanel.Children[i], EntryBox))
            {
                ChipsHostPanel.Children.RemoveAt(i);
            }
        }

        var t = _theme;
        for (int i = 0; i < _chips.Count; i++)
        {
            string entry = _chips[i];
            int capturedIndex = i;
            var (displayLabel, tooltip) = ComposeHelpers.ParseRecipientChipDisplay(entry);

            var contentStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
            };

            contentStack.Children.Add(new TextBlock
            {
                Text = displayLabel,
                FontSize = 12,
                Foreground = t.TextBrush,
                MaxWidth = 210,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                Width = 17,
                Height = 17,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8.5),
                BorderThickness = new Thickness(0),
                Background = t.TransparentBrush,
                Foreground = t.Text3Brush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(removeBtn, $"Remove {tooltip}");
            removeBtn.Click += (_, _) =>
            {
                RemoveChipAt(capturedIndex);
                FocusInput();
            };
            contentStack.Children.Add(removeBtn);

            var chip = new Border
            {
                Child = contentStack,
                Height = 24,
                Padding = new Thickness(9, 0, 4, 0),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Background = t.IsDark ? t.RaiseBrush : t.BgBrush,
                BorderBrush = t.LineBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(chip, tooltip);

            ChipsHostPanel.Children.Insert(i, chip);
        }
    }

    // MARK: - Live Autocomplete (Core.SuggestAddresses / Core.ForgetAddress)

    private void RefreshSuggestions()
    {
        if (_suggestionsDismissed || !HasInputFocus)
        {
            HideSuggestions();
            return;
        }

        var core = _getCore?.Invoke();
        string typed = (EntryBox.Text ?? "").Trim();
        if (core is null || string.IsNullOrEmpty(typed))
        {
            HideSuggestions();
            return;
        }

        try
        {
            string allRecipients = _getAllRecipients?.Invoke() ?? AddressesText;
            _suggestions = core.SuggestAddresses(typed, _getAccountId?.Invoke(), allRecipients);
        }
        catch
        {
            _suggestions = [];
        }

        if (_suggestions.Length == 0)
        {
            HideSuggestions();
            return;
        }

        _selectedSuggestionIndex = 0;
        SuggestionsPopup.HorizontalOffset = 0;
        SuggestionsPopup.VerticalOffset = Math.Max(34, RootGrid.ActualHeight + 2);
        RenderSuggestions();
        SuggestionsPopup.IsOpen = true;
    }

    private void RenderSuggestions()
    {
        var t = _theme;
        SuggestionsBorder.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        SuggestionsBorder.Background = t.RaiseBrush;
        SuggestionsBorder.BorderBrush = t.LineBrush;
        SuggestionsListPanel.Children.Clear();

        int count = Math.Min(_suggestions.Length, 8);
        for (int i = 0; i < count; i++)
        {
            var person = _suggestions[i];
            bool selected = i == _selectedSuggestionIndex;

            var rowGrid = new Grid { Height = 30, Padding = new Thickness(6, 0, 4, 0) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (selected)
            {
                rowGrid.Children.Add(new Polygon
                {
                    Points = [new Point(0, 0), new Point(5, 4), new Point(0, 8)],
                    Fill = t.AccentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                });
            }

            var textStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (!string.IsNullOrWhiteSpace(person.Name))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = person.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = t.TextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 155,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            textStack.Children.Add(new TextBlock
            {
                Text = person.Address,
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            var forgetBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = t.TransparentBrush,
                Foreground = t.Text3Brush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
            };
            ToolTipService.SetToolTip(forgetBtn, $"Don't suggest {person.Address} until you write to it again");
            string capturedAddr = person.Address;
            forgetBtn.Click += (_, _) =>
            {
                try { _getCore?.Invoke()?.ForgetAddress(capturedAddr); } catch { }
                RefreshSuggestions();
                FocusInput();
            };
            Grid.SetColumn(forgetBtn, 2);
            rowGrid.Children.Add(forgetBtn);

            var pickBtn = new Button
            {
                Content = rowGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Background = selected ? t.FocusFillBrush : t.TransparentBrush,
                IsTabStop = false,
                AllowFocusOnInteraction = false,
            };

            var capturedPerson = person;
            int capturedIndex = i;
            pickBtn.PointerEntered += (_, _) =>
            {
                if (_selectedSuggestionIndex != capturedIndex)
                {
                    _selectedSuggestionIndex = capturedIndex;
                    RenderSuggestions();
                }
            };
            pickBtn.Click += (_, _) => AcceptSuggestion(capturedPerson);
            SuggestionsListPanel.Children.Add(pickBtn);
        }
    }

    private void AcceptSuggestion(PersonInfo person)
    {
        string formatted = ComposeHelpers.FormatPersonEntry(person);
        AddChipInternal(formatted);

        _suppressEntryChanged = true;
        EntryBox.Text = "";
        _suppressEntryChanged = false;

        HideSuggestions();
        RebuildChips();
        UpdatePlaceholder();
        AddressesChanged?.Invoke();
        FocusInput();
    }

    // MARK: - Input Event Handlers

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!HasInputFocus)
        {
            FocusInput();
        }
    }

    private void OnEntryTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEntryChanged) return;

        string text = EntryBox.Text ?? "";
        if (ComposeHelpers.ContainsUnquotedAddressSeparator(text))
        {
            bool endsWithSep = text.TrimEnd().EndsWith(',') || text.TrimEnd().EndsWith(';') || text.EndsWith('\n') || text.EndsWith('\r');
            var parts = ComposeHelpers.SplitAddressList(text);
            string remainder = "";

            if (!endsWithSep && parts.Count > 1)
            {
                remainder = parts[^1];
                parts.RemoveAt(parts.Count - 1);
            }
            else if (!endsWithSep && parts.Count == 1)
            {
                remainder = parts[0];
                parts.Clear();
            }

            foreach (string part in parts)
            {
                AddChipInternal(part);
            }

            _suppressEntryChanged = true;
            EntryBox.Text = remainder;
            EntryBox.SelectionStart = remainder.Length;
            EntryBox.SelectionLength = 0;
            _suppressEntryChanged = false;

            RebuildChips();
            UpdatePlaceholder();
        }

        _suggestionsDismissed = false;
        AddressesChanged?.Invoke();
        RefreshSuggestions();
    }

    private void OnEntryPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);
        if (ctrl || alt) return;

        // If suggestion dropdown is open, let it consume Up/Down/Enter/Tab/Escape first.
        if (HandlePreviewKeyDown(e)) return;

        string pending = (EntryBox.Text ?? "").Trim();

        if (e.Key == VirtualKey.Enter && !string.IsNullOrEmpty(pending))
        {
            CommitPendingInput();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Tab && !string.IsNullOrEmpty(pending))
        {
            CommitPendingInput();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Back &&
            string.IsNullOrEmpty(EntryBox.Text) &&
            _chips.Count > 0)
        {
            RemoveChipAt(_chips.Count - 1);
            e.Handled = true;
        }
    }

    private void OnEntryPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return;
            e.Handled = true;
            _ = PasteAddressesAsync(data);
        }
        catch { }
    }

    private async Task PasteAddressesAsync(DataPackageView data)
    {
        try
        {
            string pasted = await data.GetTextAsync();
            if (string.IsNullOrWhiteSpace(pasted)) return;

            if (ComposeHelpers.ContainsUnquotedAddressSeparator(pasted))
            {
                string combined = string.IsNullOrWhiteSpace(EntryBox.Text)
                    ? pasted
                    : EntryBox.Text + ", " + pasted;

                foreach (string part in ComposeHelpers.SplitAddressList(combined))
                {
                    AddChipInternal(part);
                }

                _suppressEntryChanged = true;
                EntryBox.Text = "";
                _suppressEntryChanged = false;

                HideSuggestions();
                RebuildChips();
                UpdatePlaceholder();
                AddressesChanged?.Invoke();
                FocusInput();
            }
            else
            {
                string current = EntryBox.Text ?? "";
                int start = Math.Clamp(EntryBox.SelectionStart, 0, current.Length);
                int len = Math.Clamp(EntryBox.SelectionLength, 0, current.Length - start);
                string next = current[..start] + pasted.Trim() + current[(start + len)..];

                _suppressEntryChanged = true;
                EntryBox.Text = next;
                EntryBox.SelectionStart = start + pasted.Trim().Length;
                EntryBox.SelectionLength = 0;
                _suppressEntryChanged = false;

                _suggestionsDismissed = false;
                AddressesChanged?.Invoke();
                RefreshSuggestions();
            }
        }
        catch { }
    }

    private void OnEntryGotFocus(object sender, RoutedEventArgs e)
    {
        _suggestionsDismissed = false;
        InputGotFocus?.Invoke();
        RefreshSuggestions();
    }

    private void OnEntryLostFocus(object sender, RoutedEventArgs e)
    {
        if (!_isPointerOverPopup)
        {
            CommitPendingInput();
            HideSuggestions();
        }
        InputLostFocus?.Invoke();
    }

    private void OnPopupPointerEntered(object sender, PointerRoutedEventArgs e) => _isPointerOverPopup = true;
    private void OnPopupPointerExited(object sender, PointerRoutedEventArgs e) => _isPointerOverPopup = false;
}
