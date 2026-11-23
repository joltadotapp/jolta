using System.Globalization;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Jolta.Scheduling;

/// <summary>
/// Graphite palette-style overlay supporting both Quick Create ("quickEvent", Q)
/// and Go to Date ("goToDate", G), mirroring apple/Jolta/QuickCreate.swift.
/// All natural-language parsing and draft synthesis stays in Rust via JoltaFFI.Core.
/// </summary>
public sealed partial class QuickCreateOverlay : UserControl
{
    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action<EventDraft>? _onDraftCreated;
    private Action<DateTime>? _onDatePicked;
    private Action? _onClosed;

    private string _mode = "quickEvent";
    private bool _isOpen;
    private bool _reading;
    private bool _suppressTextChanged;
    private QuickPreview? _preview;
    private DateTime? _parsedDay;
    private CancellationTokenSource? _pendingDraftCts;

    public bool IsOpen => _isOpen;
    public QuickDraftInfo? LastDraftInfo { get; private set; }

    private bool IsCreating => string.Equals(_mode, "quickEvent", StringComparison.OrdinalIgnoreCase);

    public QuickCreateOverlay()
    {
        InitializeComponent();
    }

    public void Initialize(
        AppModel model,
        ThemeStore themeStore,
        Action<EventDraft> onDraftCreated,
        Action<DateTime> onDatePicked,
        Action onClosed)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _onDraftCreated = onDraftCreated ?? throw new ArgumentNullException(nameof(onDraftCreated));
        _onDatePicked = onDatePicked ?? throw new ArgumentNullException(nameof(onDatePicked));
        _onClosed = onClosed ?? throw new ArgumentNullException(nameof(onClosed));
        ApplyTheme();
    }

    public void Open(string mode)
    {
        if (_model is null || _themeStore is null) return;

        _pendingDraftCts?.Cancel();
        _pendingDraftCts = null;
        _reading = false;
        _preview = null;
        _parsedDay = null;
        LastDraftInfo = null;

        _mode = NormalizeMode(mode);
        _isOpen = true;
        Visibility = Visibility.Visible;

        _suppressTextChanged = true;
        try
        {
            InputBox.Text = "";
        }
        finally
        {
            _suppressTextChanged = false;
        }

        InputBox.IsEnabled = true;
        ReadingRing.IsActive = false;
        ReadingRing.Visibility = Visibility.Collapsed;

        ConfigureChrome();
        ApplyTheme();
        RenderPreview();
        FocusInput();
    }

    public void Close()
    {
        if (!_isOpen) return;

        _pendingDraftCts?.Cancel();
        _pendingDraftCts = null;
        _reading = false;
        _isOpen = false;
        _preview = null;
        _parsedDay = null;

        ReadingRing.IsActive = false;
        ReadingRing.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;

        _onClosed?.Invoke();
    }

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!_isOpen) return false;

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
            return true;
        }

        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SubmitAsync();
            return true;
        }

        // Keep all keys out of KeyRouter while modal, while leaving e.Handled = false
        // so InputBox receives normal text entry and editing chords.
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
        SchedulingHelpers.StyleFramelessTextInput(InputBox, t);
        ReadingRing.Foreground = t.AccentBrush;

        FooterGrid.BorderBrush = t.Line2Brush;
        LanguagesHint.Foreground = t.Text3Brush;
        RebuildFooter(t);

        if (_isOpen)
        {
            RenderPreview();
        }
    }

    private static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), "goToDate", StringComparison.OrdinalIgnoreCase)
            ? "goToDate"
            : "quickEvent";

    private void ConfigureChrome()
    {
        if (IsCreating)
        {
            HeaderIcon.Text = "\uE8F5"; // Calendar add-like icon
            InputBox.PlaceholderText = "Lunch with Jan fri 12:30 at Mok";
            LanguagesHint.Visibility = Visibility.Visible;
        }
        else
        {
            HeaderIcon.Text = "\uE787"; // Calendar icon
            InputBox.PlaceholderText = "Go to… fri, 14 dec, morgen, mardi prochain";
            LanguagesHint.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildFooter(GraphiteTheme t)
    {
        FooterHints.Children.Clear();
        FooterHints.Children.Add(SchedulingHelpers.CreateKeyHint("↩", IsCreating ? "open in the editor" : "go", t));
        FooterHints.Children.Add(SchedulingHelpers.CreateKeyHint("esc", "close", t));
    }

    private void FocusInput()
    {
        InputBox.Focus(FocusState.Programmatic);
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_isOpen && !_reading)
            {
                InputBox.Focus(FocusState.Programmatic);
            }
        });
    }

    private void OnBackdropPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Close();
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged || !_isOpen || _model is null) return;
        RefreshParsedState();
        RenderPreview();
    }

    private void RefreshParsedState()
    {
        if (_model is null) return;
        string text = InputBox.Text ?? "";
        var languages = SchedulingHelpers.PreferredLanguages();

        if (IsCreating)
        {
            try
            {
                _preview = _model.Core.QuickParse(text, languages);
            }
            catch
            {
                _preview = null;
            }
        }
        else
        {
            try
            {
                string? iso = _model.Core.GoToDate(text, languages);
                if (!string.IsNullOrEmpty(iso) &&
                    DateTime.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    _parsedDay = dt;
                }
                else
                {
                    _parsedDay = null;
                }
            }
            catch
            {
                _parsedDay = null;
            }
        }
    }

    private void RenderPreview()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        PreviewStack.Children.Clear();

        if (IsCreating)
        {
            RenderQuickEventPreview(t);
        }
        else
        {
            RenderGoToDatePreview(t);
        }
    }

    private void RenderQuickEventPreview(GraphiteTheme t)
    {
        string text = InputBox.Text ?? "";
        if (_preview is null || string.IsNullOrWhiteSpace(text))
        {
            PreviewStack.Children.Add(new TextBlock
            {
                Text = "Type what, when, with whom and where, in English, Dutch or French: “Standup morgen 9u30”, “Déjeuner avec Jan vendredi 12h30”.",
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            return;
        }

        // Marked line with field-tinted spans matching QuickCreate.swift
        PreviewStack.Children.Add(BuildMarkedText(text, _preview.Parts, t));

        // Structured parsed event summary
        var cardGrid = new Grid { ColumnSpacing = 8 };
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var calIcon = new TextBlock
        {
            Text = "\uE787",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12,
            Foreground = t.Text3Brush,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(calIcon, 0);
        cardGrid.Children.Add(calIcon);

        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_preview.Title) ? "(no title)" : _preview.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        string whenText = _preview.HasTime ? _preview.When : $"{_preview.When} · no day or time yet";
        details.Children.Add(BuildDetailRow("\uE823", whenText, PartTint(QuickPartKind.When, t), !_preview.HasTime, t));

        if (!string.IsNullOrWhiteSpace(_preview.Repeat))
        {
            details.Children.Add(BuildDetailRow("\uE8EE", _preview.Repeat, PartTint(QuickPartKind.Repeat, t), false, t));
        }

        if (!string.IsNullOrWhiteSpace(_preview.Location))
        {
            details.Children.Add(BuildDetailRow("\uE707", _preview.Location, PartTint(QuickPartKind.Place, t), false, t));
        }

        if (_preview.People.Length > 0)
        {
            details.Children.Add(BuildPeopleRow(_preview.People, t));
        }

        Grid.SetColumn(details, 1);
        cardGrid.Children.Add(details);
        PreviewStack.Children.Add(cardGrid);

        if (_preview.AsksAi)
        {
            var aiRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            aiRow.Children.Add(new TextBlock
            {
                Text = "\uE734",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            aiRow.Children.Add(new TextBlock
            {
                Text = "The AI reads the rest when you press Enter.",
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            PreviewStack.Children.Add(aiRow);
        }
    }

    private void RenderGoToDatePreview(GraphiteTheme t)
    {
        if (_parsedDay is { } day)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock
            {
                Text = "\uE72A",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12,
                Foreground = t.AccentBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = day.ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture),
                FontSize = 13.5,
                FontWeight = FontWeights.Medium,
                Foreground = t.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            PreviewStack.Children.Add(row);
        }
        else
        {
            bool empty = string.IsNullOrEmpty(InputBox.Text);
            PreviewStack.Children.Add(new TextBlock
            {
                Text = empty
                    ? "A day in English, Dutch or French: “fri”, “next tue”, “14 dec”, “overmorgen”, “2027-01-04”."
                    : "That isn't a day yet.",
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }
    }

    private static TextBlock BuildMarkedText(string text, QuickPart[] parts, GraphiteTheme t)
    {
        var tb = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.WrapWholeWords,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        int at = 0;
        foreach (var part in parts)
        {
            int start = (int)part.Start;
            int end = (int)part.End;
            if (start < at || end > text.Length || end <= start) continue;

            if (start > at)
            {
                tb.Inlines.Add(new Run
                {
                    Text = text[at..start],
                    Foreground = t.Text2Brush,
                });
            }

            tb.Inlines.Add(new Run
            {
                Text = text[start..end],
                Foreground = new SolidColorBrush(PartTint(part.Kind, t)),
                FontWeight = FontWeights.SemiBold,
            });
            at = end;
        }

        if (at < text.Length)
        {
            tb.Inlines.Add(new Run
            {
                Text = text[at..],
                Foreground = t.Text2Brush,
            });
        }

        return tb;
    }

    private static StackPanel BuildDetailRow(string glyph, string text, Color tint, bool muted, GraphiteTheme t)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10.5,
            Width = 14,
            Foreground = new SolidColorBrush(tint),
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = muted ? t.Text3Brush : t.Text2Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private static StackPanel BuildPeopleRow(QuickPerson[] people, GraphiteTheme t)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = "\uE716",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 10.5,
            Width = 14,
            Foreground = new SolidColorBrush(PartTint(QuickPartKind.Person, t)),
            VerticalAlignment = VerticalAlignment.Center,
        });

        for (int i = 0; i < people.Length; i++)
        {
            var p = people[i];
            if (p.Person is { } found)
            {
                string label = string.IsNullOrWhiteSpace(found.Name) ? found.Address : found.Name;
                row.Children.Add(new TextBlock
                {
                    Text = i < people.Length - 1 ? $"{label}," : label,
                    FontSize = 12,
                    Foreground = t.Text2Brush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                var unresolved = new TextBlock
                {
                    Text = $"{p.Typed}?",
                    FontSize = 12,
                    Foreground = t.DangerTextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTipService.SetToolTip(
                    unresolved,
                    $"You'll choose who {p.Typed} is in the editor; nobody is invited by a guess.");
                row.Children.Add(unresolved);
            }
        }

        return row;
    }

    private static Color PartTint(QuickPartKind kind, GraphiteTheme t) => kind switch
    {
        QuickPartKind.When => t.Accent,
        QuickPartKind.Person => GraphiteTheme.Hex(0x2E9E6A),
        QuickPartKind.Place => GraphiteTheme.Hex(0x3B82C4),
        QuickPartKind.Repeat => GraphiteTheme.Hex(0x8E5CD9),
        _ => t.Text2,
    };

    private async Task SubmitAsync()
    {
        if (!_isOpen || _reading || _model is null) return;

        if (!IsCreating)
        {
            if (_parsedDay is not { } day) return;
            Close();
            _onDatePicked?.Invoke(day);
            return;
        }

        string line = InputBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(line)) return;

        _reading = true;
        InputBox.IsEnabled = false;
        ReadingRing.IsActive = true;
        ReadingRing.Visibility = Visibility.Visible;

        _pendingDraftCts?.Cancel();
        var cts = new CancellationTokenSource();
        _pendingDraftCts = cts;

        try
        {
            var draftInfo = await _model.Core.QuickDraft(line, SchedulingHelpers.PreferredLanguages());
            if (cts.IsCancellationRequested || !_isOpen) return;

            LastDraftInfo = draftInfo;
            _reading = false;
            Close();
            _onDraftCreated?.Invoke(draftInfo.Draft);
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !_isOpen) return;
            _reading = false;
            InputBox.IsEnabled = true;
            ReadingRing.IsActive = false;
            ReadingRing.Visibility = Visibility.Collapsed;
            _model.ShowToast(SchedulingHelpers.FormatError(ex));
            FocusInput();
        }
    }
}
