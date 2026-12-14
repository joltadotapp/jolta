using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Jolta;

internal static class ThemePreview
{
    internal static Border Inbox(GraphiteTheme theme, GraphiteTheme active)
    {
        var rows = new StackPanel { Background = theme.BgBrush };
        rows.Children.Add(Message(theme.TextBrush, 21, 31, false));
        rows.Children.Add(Message(theme.TextBrush, 27, 24, true));
        rows.Children.Add(Message(theme.Text2Brush, 16, 29, false));

        return new Border
        {
            Child = rows,
            Padding = new Thickness(8, 0, 0, 0),
            Background = theme.SideBrush,
            BorderBrush = active.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
        };

        Border Message(SolidColorBrush sender, int senderWidth, int subjectWidth, bool selected)
        {
            var lines = new StackPanel { Spacing = 2, Margin = new Thickness(4, 2, 4, 2) };
            lines.Children.Add(new Border { Background = sender, Height = 2, Width = senderWidth, HorizontalAlignment = HorizontalAlignment.Left });
            lines.Children.Add(new Border { Background = theme.Text3Brush, Height = 1, Width = subjectWidth, HorizontalAlignment = HorizontalAlignment.Left });
            return new Border
            {
                Child = lines,
                Background = selected ? theme.FocusFillBrush : theme.TransparentBrush,
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = selected ? theme.AccentBrush : theme.TransparentBrush,
            };
        }
    }
}
