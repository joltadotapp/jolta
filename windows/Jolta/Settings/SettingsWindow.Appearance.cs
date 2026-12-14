using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    // =========================================================================
    // MARK: - Appearance Page
    // =========================================================================

    private void BuildAppearancePage()
    {
        var t = _themeStore.Active;
        bool followWindows = _themeStore.Preference == ThemeModePreference.System;

        var themeRows = new List<UIElement>();

        // Side-by-side Match Windows / Always use one theme choice cards
        var modeGrid = new Grid { ColumnSpacing = 8 };
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var matchCard = MakeChoiceCard(
            "Match Windows",
            "One theme for light mode, one for dark",
            selected: followWindows,
            onClick: () => _themeStore.SetPreference(ThemeModePreference.System),
            glyph: "\uE793");
        Grid.SetColumn(matchCard, 0);
        modeGrid.Children.Add(matchCard);

        var fixedCard = MakeChoiceCard(
            "Always use one theme",
            "The same theme in light and dark mode",
            selected: !followWindows,
            onClick: () => _themeStore.SetPreference(
                _themeStore.Active.IsDark ? ThemeModePreference.Dark : ThemeModePreference.Light),
            glyph: "\uE790");
        Grid.SetColumn(fixedCard, 1);
        modeGrid.Children.Add(fixedCard);

        themeRows.Add(MakeBlock(modeGrid));

        foreach (var group in ThemeChoice.Options(_themeStore.AllPalettes).GroupBy(p => p.IsDark))
        {
            bool dark = group.Key;
            var saved = dark ? _themeStore.DarkPalette : _themeStore.LightPalette;
            themeRows.Add(BuildPalettePickerSectionBlock(
                dark ? "Dark" : "Light",
                followWindows
                    ? $"While Windows is in {(dark ? "dark" : "light")} mode."
                    : "Use this theme in both Windows modes.",
                group.ToList(),
                selectedId: followWindows ? saved.Id : t.Id,
                onPick: palette =>
                {
                    if (followWindows)
                        _themeStore.ApplySavedPrefs(ThemeModePreference.System,
                            dark ? palette.Id : _themeStore.DarkPalette.Id,
                            dark ? _themeStore.LightPalette.Id : palette.Id,
                            _themeStore.TextSize);
                    else
                        _themeStore.PickPalette(palette);
                }));
        }

        string themeFooter = followWindows
            ? $"Jolta switches between these with Windows. It shows {t.Name} now."
            : $"Jolta shows {t.Name} whether Windows is light or dark.";

        PageContainer.Children.Add(MakeSection("Theme", themeRows, footer: themeFooter));

        // Text section (Reading text size: Small / Default / Large)
        var sizeOptions = new List<(string Label, ReadingSize Value)>
        {
            ("Small", ReadingSize.Small),
            ("Default", ReadingSize.Standard),
            ("Large", ReadingSize.Large),
        };
        if (_themeStore.TextSize == ReadingSize.Larger)
        {
            sizeOptions.Add(("Larger", ReadingSize.Larger));
        }

        var sizeCombo = MakeComboBox(sizeOptions, _themeStore.TextSize, size => _themeStore.SetTextSize(size));

        double previewPx = Math.Round(13.5 * ThemeStore.ScaleFactor(_themeStore.TextSize), 1);
        var previewText = new TextBlock
        {
            Text = "The quick brown fox jumps over the lazy dog. 09:42 · Inbox",
            FontSize = previewPx,
            Foreground = t.Text2Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        };

        PageContainer.Children.Add(MakeSection(
            "Text",
            [
                MakeSettingRow(
                    "Reading text size",
                    "The conversations in the list and the mail you read. Ctrl+ and Ctrl- zoom the open conversation until you quit.",
                    sizeCombo),
                MakeBlock(previewText),
            ]));
    }

    private UIElement BuildPalettePickerSectionBlock(
        string heading,
        string detail,
        IReadOnlyList<GraphiteTheme> palettes,
        string selectedId,
        Action<GraphiteTheme> onPick)
    {
        var t = _themeStore.Active;
        var container = new StackPanel { Spacing = 10 };

        var headerStack = new StackPanel { Spacing = 2 };
        headerStack.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        });
        headerStack.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 12,
            Foreground = t.Text3Brush,
        });
        container.Children.Add(headerStack);
        container.Children.Add(BuildPaletteGrid(palettes, selectedId, onPick));

        return MakeBlock(container);
    }

    private UIElement BuildPaletteGrid(
        IReadOnlyList<GraphiteTheme> palettes,
        string selectedId,
        Action<GraphiteTheme> onPick)
    {
        var t = _themeStore.Active;
        const int cols = 3;
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        int rows = (palettes.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < palettes.Count; i++)
        {
            var palette = palettes[i];
            bool active = palette.Id == selectedId;

            var tileContent = new StackPanel { Spacing = 7 };

            tileContent.Children.Add(ThemePreview.Inbox(palette, t));

            var nameText = new TextBlock
            {
                Text = palette.Name,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            tileContent.Children.Add(nameText);

            var pRef = palette;
            var btn = new Button
            {
                Content = tileContent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 9, 10, 9),
                Background = active ? t.FocusFillBrush : t.BgBrush,
                BorderBrush = active ? t.Text3Brush : t.LineBrush,
                BorderThickness = new Thickness(active ? 1.5 : 1),
                CornerRadius = new CornerRadius(8),
            };
            btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(active ? t.FocusFill : t.HoverFill);
            btn.Click += (_, _) => onPick(pRef);

            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            grid.Children.Add(btn);
        }

        return grid;
    }
}
