using System.Diagnostics;
using System.Globalization;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Jolta.Scheduling;

/// <summary>
/// Shared Graphite visual and formatting helpers for scheduling sheets and dialogs.
/// </summary>
internal static class SchedulingHelpers
{
    public static readonly Color RoomAccentColor = GraphiteTheme.Hex(0x3F8F6B);

    public static string FormatError(Exception ex) => ex switch
    {
        CoreException.SignIn s => s.message,
        CoreException.Failed f => f.message,
        CoreException.Query q => q.message,
        CoreException.NotFound n => n.message,
        _ => ex.Message,
    };

    public static string FormatClock(long unixSeconds)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
        return dt.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FormatMinutesClock(uint minutes) =>
        $"{minutes / 60:D2}:{minutes % 60:D2}";

    public static string FormatSlotSpan(long startUnix, long endUnix)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(startUnix).ToLocalTime();
        return $"{start.ToString("ddd d MMM", CultureInfo.CurrentCulture)}, {FormatClock(startUnix)} to {FormatClock(endUnix)}";
    }

    public static string FormatLength(long minutes) =>
        minutes < 60
            ? $"{minutes} min"
            : minutes % 60 == 0
                ? $"{minutes / 60} h"
                : $"{minutes / 60} h {minutes % 60}";

    public static string[] PreferredLanguages()
    {
        var list = new List<string> { "en" };
        void AddIfNew(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            if (!list.Any(existing => string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(tag);
            }
        }

        AddIfNew(CultureInfo.CurrentUICulture.Name);
        AddIfNew(CultureInfo.CurrentCulture.Name);
        return list.ToArray();
    }

    public static void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    public static Color WithAlpha(Color c, byte alpha) =>
        Color.FromArgb(alpha, c.R, c.G, c.B);

    public static Color BusyFill(GraphiteTheme t, bool isRoom)
    {
        if (isRoom)
        {
            return Color.FromArgb(t.IsDark ? (byte)0x42 : (byte)0x30, RoomAccentColor.R, RoomAccentColor.G, RoomAccentColor.B);
        }

        return t.IsDark
            ? Color.FromArgb(0x36, 0xEC, 0xEC, 0xEE)
            : Color.FromArgb(0x22, 0x17, 0x17, 0x1A);
    }

    public static Color BusyBar(GraphiteTheme t, bool isRoom)
    {
        if (isRoom)
        {
            return RoomAccentColor;
        }

        return t.IsDark
            ? GraphiteTheme.Hex(0x8D8D97)
            : GraphiteTheme.Hex(0x66666E);
    }

    public static void ApplyDialogTheme(ContentDialog dialog, GraphiteTheme t, double maxWidth = 600)
    {
        dialog.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        dialog.Background = t.RaiseBrush;
        dialog.BorderBrush = t.LineBrush;
        dialog.Foreground = t.TextBrush;

        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        dialog.Resources["ContentDialogBackground"] = t.RaiseBrush;
        dialog.Resources["ContentDialogTopOverlay"] = t.RaiseBrush;
        dialog.Resources["ContentDialogBorderBrush"] = t.LineBrush;
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = t.Line2Brush;
        dialog.Resources["AccentButtonBackground"] = t.AccentBrush;
        dialog.Resources["AccentButtonBackgroundPointerOver"] = t.AccentBrush;
        dialog.Resources["AccentButtonBackgroundPressed"] = t.AccentBrush;
        dialog.Resources["AccentButtonForeground"] = t.OnAccentBrush;
        dialog.Resources["AccentButtonForegroundPointerOver"] = t.OnAccentBrush;
        dialog.Resources["AccentButtonForegroundPressed"] = t.OnAccentBrush;
    }

    public static void StyleTextInput(TextBox box, GraphiteTheme t)
    {
        box.Background = t.BgBrush;
        box.BorderBrush = t.LineBrush;
        box.Foreground = t.TextBrush;
        box.Resources["TextControlBackground"] = t.BgBrush;
        box.Resources["TextControlBackgroundPointerOver"] = t.BgBrush;
        box.Resources["TextControlBackgroundFocused"] = t.BgBrush;
        box.Resources["TextControlBorderBrush"] = t.LineBrush;
        box.Resources["TextControlBorderBrushPointerOver"] = t.LineBrush;
        box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        box.Resources["TextControlForeground"] = t.TextBrush;
        box.Resources["TextControlForegroundPointerOver"] = t.TextBrush;
        box.Resources["TextControlForegroundFocused"] = t.TextBrush;
        box.Resources["TextControlPlaceholderForeground"] = t.Text3Brush;
    }

    public static void StyleFramelessTextInput(TextBox box, GraphiteTheme t)
    {
        box.Background = t.TransparentBrush;
        box.BorderBrush = t.TransparentBrush;
        box.Foreground = t.TextBrush;
        box.Resources["TextControlBackground"] = t.TransparentBrush;
        box.Resources["TextControlBackgroundPointerOver"] = t.TransparentBrush;
        box.Resources["TextControlBackgroundFocused"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrush"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrushPointerOver"] = t.TransparentBrush;
        box.Resources["TextControlBorderBrushFocused"] = t.TransparentBrush;
        box.Resources["TextControlForeground"] = t.TextBrush;
        box.Resources["TextControlForegroundPointerOver"] = t.TextBrush;
        box.Resources["TextControlForegroundFocused"] = t.TextBrush;
        box.Resources["TextControlPlaceholderForeground"] = t.Text3Brush;
        box.Resources["TextControlPlaceholderForegroundPointerOver"] = t.Text3Brush;
        box.Resources["TextControlPlaceholderForegroundFocused"] = t.Text3Brush;
    }

    public static void StyleSecondaryButton(Button button, GraphiteTheme t)
    {
        button.Background = t.BgBrush;
        button.BorderBrush = t.LineBrush;
        button.Foreground = t.TextBrush;
        button.FocusVisualPrimaryBrush = t.AccentBrush;
        button.Resources["ButtonBackground"] = t.BgBrush;
        button.Resources["ButtonBackgroundPointerOver"] = t.HoverFillBrush;
        button.Resources["ButtonBackgroundPressed"] = t.FocusFillBrush;
        button.Resources["ButtonBorderBrush"] = t.LineBrush;
        button.Resources["ButtonBorderBrushPointerOver"] = t.LineBrush;
        button.Resources["ButtonBorderBrushPressed"] = t.LineBrush;
        button.Resources["ButtonForeground"] = t.TextBrush;
        button.Resources["ButtonForegroundPointerOver"] = t.TextBrush;
        button.Resources["ButtonForegroundPressed"] = t.TextBrush;
    }

    public static void StylePrimaryButton(Button button, GraphiteTheme t)
    {
        button.Background = t.AccentBrush;
        button.BorderBrush = t.AccentBrush;
        button.Foreground = t.OnAccentBrush;
        button.FocusVisualPrimaryBrush = t.AccentBrush;
        button.Resources["ButtonBackground"] = t.AccentBrush;
        button.Resources["ButtonBackgroundPointerOver"] = t.AccentBrush;
        button.Resources["ButtonBackgroundPressed"] = t.AccentBrush;
        button.Resources["ButtonBorderBrush"] = t.AccentBrush;
        button.Resources["ButtonBorderBrushPointerOver"] = t.AccentBrush;
        button.Resources["ButtonBorderBrushPressed"] = t.AccentBrush;
        button.Resources["ButtonForeground"] = t.OnAccentBrush;
        button.Resources["ButtonForegroundPointerOver"] = t.OnAccentBrush;
        button.Resources["ButtonForegroundPressed"] = t.OnAccentBrush;
    }

    public static void StyleQuietButton(Button button, GraphiteTheme t)
    {
        button.Background = t.TransparentBrush;
        button.BorderBrush = t.TransparentBrush;
        button.Foreground = t.Text2Brush;
        button.FocusVisualPrimaryBrush = t.AccentBrush;
        button.Resources["ButtonBackground"] = t.TransparentBrush;
        button.Resources["ButtonBackgroundPointerOver"] = t.HoverFillBrush;
        button.Resources["ButtonBackgroundPressed"] = t.FocusFillBrush;
        button.Resources["ButtonBorderBrush"] = t.TransparentBrush;
        button.Resources["ButtonBorderBrushPointerOver"] = t.TransparentBrush;
        button.Resources["ButtonBorderBrushPressed"] = t.TransparentBrush;
        button.Resources["ButtonForeground"] = t.Text2Brush;
        button.Resources["ButtonForegroundPointerOver"] = t.TextBrush;
        button.Resources["ButtonForegroundPressed"] = t.TextBrush;
    }

    public static Border CreateKeyCap(string key, GraphiteTheme t)
    {
        return new Border
        {
            Background = t.KbdBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = key,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontWeight = FontWeights.Medium,
                Foreground = t.KbdTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static StackPanel CreateKeyHint(string keys, string label, GraphiteTheme t)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(CreateKeyCap(keys, t));
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    public static long ToLocalUnixSeconds(DateTimeOffset datePart, TimeSpan timePart)
    {
        var localDate = datePart.LocalDateTime.Date.Add(timePart);
        var offset = TimeZoneInfo.Local.GetUtcOffset(localDate);
        return new DateTimeOffset(localDate, offset).ToUnixTimeSeconds();
    }
}
