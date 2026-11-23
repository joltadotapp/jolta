using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Jolta.Palette;

/// <summary>
/// Calm Graphite Inbox Zero scenery inspired by apple/Jolta/Scenery.swift and InboxZero.swift:
/// time-of-day sky gradient, optional night stars, layered minimalist geometric hills,
/// subtle amber bolt, and New Message (C) action.
/// </summary>
public sealed partial class InboxZeroView : UserControl
{
    private readonly record struct SkyPalette(
        Color Top,
        Color Bottom,
        Color BackHill,
        Color FarHill,
        Color NearHill,
        Color Ink,
        Color StarColor,
        bool ShowStars,
        double GlowOpacity);

    private GraphiteTheme _theme = GraphiteTheme.Dark;
    private DispatcherTimer? _hourTimer;
    private int _renderedHour = -1;

    public event Action? ComposeClicked;

    public InboxZeroView()
    {
        InitializeComponent();
        ApplyTheme(GraphiteTheme.Dark);
    }

    public void ApplyTheme(GraphiteTheme theme)
    {
        _theme = theme ?? GraphiteTheme.Dark;
        RootGrid.RequestedTheme = _theme.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        Redraw();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Redraw();
        StartHourTimer();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopHourTimer();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Redraw();
    }

    private void OnComposeClick(object sender, RoutedEventArgs e)
    {
        ComposeClicked?.Invoke();
    }

    private void StartHourTimer()
    {
        if (_hourTimer is not null) return;
        _hourTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _hourTimer.Tick += (_, _) =>
        {
            if (DateTime.Now.Hour != _renderedHour)
            {
                Redraw();
            }
        };
        _hourTimer.Start();
    }

    private void StopHourTimer()
    {
        if (_hourTimer is null) return;
        _hourTimer.Stop();
        _hourTimer = null;
    }

    private void Redraw()
    {
        int hour = DateTime.Now.Hour;
        _renderedHour = hour;
        var sky = ComputeSky(_theme, hour);

        // Sky gradient background on RootGrid so it renders even before first layout pass.
        var skyBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
        };
        skyBrush.GradientStops.Add(new GradientStop { Color = sky.Top, Offset = 0.0 });
        skyBrush.GradientStops.Add(new GradientStop { Color = sky.Bottom, Offset = 0.82 });
        skyBrush.GradientStops.Add(new GradientStop { Color = sky.Bottom, Offset = 1.0 });
        RootGrid.Background = skyBrush;

        // Amber bolt + soft glow (per DESIGN.md: amber belongs strictly to the bolt)
        var boltFill = new LinearGradientBrush
        {
            StartPoint = new Point(0.25, 0.0),
            EndPoint = new Point(0.7, 1.0),
        };
        boltFill.GradientStops.Add(new GradientStop { Color = GraphiteTheme.Hex(0xFFE066), Offset = 0.0 });
        boltFill.GradientStops.Add(new GradientStop { Color = GraphiteTheme.Hex(0xFFC020), Offset = 0.45 });
        boltFill.GradientStops.Add(new GradientStop { Color = GraphiteTheme.Hex(0xFF8A00), Offset = 1.0 });
        BoltPath.Fill = boltFill;
        BoltPath.Stroke = new SolidColorBrush(WithAlpha(GraphiteTheme.Hex(0xC86A00), 0.65));

        var glowColor = GraphiteTheme.Hex(0xFFDB73);
        var glowBrush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        glowBrush.GradientStops.Add(new GradientStop { Color = WithAlpha(glowColor, sky.GlowOpacity), Offset = 0.0 });
        glowBrush.GradientStops.Add(new GradientStop { Color = WithAlpha(glowColor, sky.GlowOpacity * 0.45), Offset = 0.38 });
        glowBrush.GradientStops.Add(new GradientStop { Color = WithAlpha(glowColor, 0.0), Offset = 1.0 });
        BoltGlow.Fill = glowBrush;

        // Typography & Compose button in sky ink
        var inkBrush = new SolidColorBrush(sky.Ink);
        TitleText.Foreground = inkBrush;
        SubtitleText.Foreground = inkBrush;
        ComposeLabel.Foreground = inkBrush;
        ComposeKeyText.Foreground = new SolidColorBrush(WithAlpha(sky.Ink, 0.82));
        ComposeKeyCap.BorderBrush = new SolidColorBrush(WithAlpha(sky.Ink, 0.45));
        ComposeKeyCap.Background = new SolidColorBrush(WithAlpha(sky.Ink, 0.06));
        ComposeButton.Background = new SolidColorBrush(WithAlpha(sky.Ink, 0.13));
        ComposeButton.BorderBrush = new SolidColorBrush(WithAlpha(sky.Ink, 0.22));
        ComposeButton.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(WithAlpha(sky.Ink, 0.20));
        ComposeButton.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(WithAlpha(sky.Ink, 0.26));
        ComposeButton.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(WithAlpha(sky.Ink, 0.34));

        // Redraw geometric stars & layered hills on Canvas
        double w = RootGrid.ActualWidth;
        double h = RootGrid.ActualHeight;
        SceneryCanvas.Children.Clear();
        if (w <= 1 || h <= 1) return;

        // Deterministic star scatter across top 75% (matching InboxZero.swift)
        if (sky.ShowStars)
        {
            double[] opacities = [0.28, 0.50, 0.78];
            var starBrushes = opacities
                .Select(a => new SolidColorBrush(WithAlpha(sky.StarColor, a)))
                .ToArray();

            for (int i = 0; i < 66; i++)
            {
                double x = ((i * 7919) % 1000) / 1000.0 * w;
                double y = ((i * 104729) % 1000) / 1000.0 * h * 0.72;
                double size = (i % 3) == 2 ? 2.2 : 1.5;
                var star = new Ellipse
                {
                    Width = size,
                    Height = size,
                    Fill = starBrushes[i % 3],
                };
                Canvas.SetLeft(star, x);
                Canvas.SetTop(star, y);
                SceneryCanvas.Children.Add(star);
            }
        }

        // Three minimalist layered hill planes (back haze -> far -> near)
        SceneryCanvas.Children.Add(BuildHillPath(
            w, h,
            baseRatio: 0.74,
            c1xRatio: 0.22, c1yOffset: -42,
            c2xRatio: 0.58, c2yOffset: 26,
            endYOffset: -24,
            crestColor: sky.BackHill,
            footColor: Mix(sky.BackHill, sky.Bottom, 0.45)));

        SceneryCanvas.Children.Add(BuildHillPath(
            w, h,
            baseRatio: 0.80,
            c1xRatio: 0.30, c1yOffset: -64,
            c2xRatio: 0.65, c2yOffset: 36,
            endYOffset: -18,
            crestColor: sky.FarHill,
            footColor: Mix(sky.FarHill, sky.Bottom, 0.28)));

        SceneryCanvas.Children.Add(BuildHillPath(
            w, h,
            baseRatio: 0.87,
            c1xRatio: 0.45, c1yOffset: -48,
            c2xRatio: 0.80, c2yOffset: 34,
            endYOffset: 10,
            crestColor: sky.NearHill,
            footColor: sky.NearHill));
    }

    private static Microsoft.UI.Xaml.Shapes.Path BuildHillPath(
        double w,
        double h,
        double baseRatio,
        double c1xRatio,
        double c1yOffset,
        double c2xRatio,
        double c2yOffset,
        double endYOffset,
        Color crestColor,
        Color footColor)
    {
        double baseY = h * baseRatio;
        var figure = new PathFigure
        {
            StartPoint = new Point(0, h),
            IsClosed = true,
            IsFilled = true,
        };
        figure.Segments.Add(new LineSegment { Point = new Point(0, baseY) });
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(w * c1xRatio, baseY + c1yOffset),
            Point2 = new Point(w * c2xRatio, baseY + c2yOffset),
            Point3 = new Point(w, baseY + endYOffset),
        });
        figure.Segments.Add(new LineSegment { Point = new Point(w, h) });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        Brush fill;
        if (crestColor == footColor)
        {
            fill = new SolidColorBrush(crestColor);
        }
        else
        {
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0.0),
                EndPoint = new Point(0.5, 1.0),
            };
            grad.GradientStops.Add(new GradientStop { Color = crestColor, Offset = 0.0 });
            grad.GradientStops.Add(new GradientStop { Color = footColor, Offset = 1.0 });
            fill = grad;
        }

        return new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = geometry,
            Fill = fill,
        };
    }

    /// <summary>
    /// Computes sky and hill colors from the active GraphiteTheme and hour of day,
    /// matching apple/Jolta/Scenery.swift.
    /// </summary>
    private static SkyPalette ComputeSky(GraphiteTheme theme, int hour)
    {
        // SceneryHues.graphite from apple/Jolta/Scenery.swift
        Color hBlue = GraphiteTheme.Hex(0x5FA8E8);
        Color hCyan = GraphiteTheme.Hex(0x8FD0F0);
        Color hGreen = GraphiteTheme.Hex(0x8DBF8A);
        Color hMagenta = GraphiteTheme.Hex(0x8E6AA8);
        Color hOrange = GraphiteTheme.Hex(0xF08A5D);

        bool isDawn = hour is >= 5 and < 9;
        bool isDay = hour is >= 9 and < 17;
        bool isDusk = hour is >= 17 and < 21;

        if (theme.IsDark)
        {
            // Dark themes keep the sky calm and dark at every hour: the clock tints
            // theme.Bg and theme.Side gently rather than lighting up a dark screen.
            Color bg = theme.Bg;
            Color deep = theme.Side;

            Color top, bottom, far, near;
            double glow;
            bool stars;

            if (isDawn)
            {
                top = Mix(deep, hBlue, 0.12);
                bottom = Mix(bg, hOrange, 0.24);
                far = Mix(bg, hMagenta, 0.20);
                near = Mix(deep, hMagenta, 0.09);
                glow = 0.34;
                stars = true;
            }
            else if (isDay)
            {
                top = Mix(deep, hBlue, 0.22);
                bottom = Mix(bg, hCyan, 0.20);
                far = Mix(bg, hGreen, 0.22);
                near = Mix(deep, hGreen, 0.10);
                glow = 0.22;
                stars = false;
            }
            else if (isDusk)
            {
                top = Mix(deep, hMagenta, 0.12);
                bottom = Mix(bg, hOrange, 0.28);
                far = Mix(bg, hMagenta, 0.18);
                near = Mix(deep, hMagenta, 0.08);
                glow = 0.38;
                stars = true;
            }
            else
            {
                top = Mix(deep, hBlue, 0.05);
                bottom = Mix(bg, hBlue, 0.14);
                far = Mix(bg, hBlue, 0.12);
                near = Mix(deep, hBlue, 0.055);
                glow = 0.45;
                stars = true;
            }

            Color back = Mix(far, bottom, 0.48);
            return new SkyPalette(top, bottom, back, far, near, theme.Text, theme.Text, stars, glow);
        }
        else
        {
            // Light theme uses Graphite Light's hand-drawn skies from Scenery.swift
            Color top, bottom, far, near, ink;
            double glow;
            bool stars;

            if (isDawn)
            {
                top = GraphiteTheme.Hex(0x5B6EA8);
                bottom = GraphiteTheme.Hex(0xF2B48A);
                far = GraphiteTheme.Hex(0x6E6A8E);
                near = GraphiteTheme.Hex(0x48466A);
                ink = GraphiteTheme.Hex(0xFFFFFF);
                glow = 0.36;
                stars = false;
            }
            else if (isDay)
            {
                top = GraphiteTheme.Hex(0x5FA8E8);
                bottom = GraphiteTheme.Hex(0xCFE8F7);
                far = GraphiteTheme.Hex(0x8DBF8A);
                near = GraphiteTheme.Hex(0x5F9A63);
                ink = GraphiteTheme.Hex(0x17304A);
                glow = 0.20;
                stars = false;
            }
            else if (isDusk)
            {
                top = GraphiteTheme.Hex(0x2E3A78);
                bottom = GraphiteTheme.Hex(0xF08A5D);
                far = GraphiteTheme.Hex(0x6B4F7A);
                near = GraphiteTheme.Hex(0x3B2E52);
                ink = GraphiteTheme.Hex(0xFFFFFF);
                glow = 0.40;
                stars = false;
            }
            else
            {
                top = GraphiteTheme.Hex(0x0B1026);
                bottom = GraphiteTheme.Hex(0x26305A);
                far = GraphiteTheme.Hex(0x1C2244);
                near = GraphiteTheme.Hex(0x121630);
                ink = GraphiteTheme.Hex(0xFFFFFF);
                glow = 0.48;
                stars = true;
            }

            Color back = Mix(far, bottom, 0.48);
            return new SkyPalette(top, bottom, back, far, near, ink, GraphiteTheme.Hex(0xFFFFFF), stars, glow);
        }
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Round(a.R + (b.R - a.R) * t);
        byte g = (byte)Math.Round(a.G + (b.G - a.G) * t);
        byte bl = (byte)Math.Round(a.B + (b.B - a.B) * t);
        return Color.FromArgb(0xFF, r, g, bl);
    }

    private static Color WithAlpha(Color c, double alpha) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), c.R, c.G, c.B);
}
