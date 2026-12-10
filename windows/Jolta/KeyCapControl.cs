using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;

namespace Jolta;

public enum KeyCapKind
{
    /// <summary>Filled neutral key plate, matching macOS KeyCap.Style.plate.</summary>
    Plate,
    /// <summary>Accent-outlined key cap for the focused row, matching macOS KeyCap.Style.focused.</summary>
    Focused,
    /// <summary>Subtle hairline-outlined key cap inside quiet toolbar buttons, matching macOS KeyCap.Style.inherit.</summary>
    Inherit,
}

/// <summary>
/// Crisp optical-centered keycap pill matching apple/Jolta/Kit.swift KeyCap:
/// 17px height, min 17px width, 4px corner radius, 10.5px Medium glyph optically centered.
/// </summary>
public sealed class KeyCapControl : ContentControl
{
    public static readonly DependencyProperty KeyTextProperty = DependencyProperty.Register(
        nameof(KeyText),
        typeof(string),
        typeof(KeyCapControl),
        new PropertyMetadata("", OnKeyTextChanged));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind),
        typeof(KeyCapKind),
        typeof(KeyCapControl),
        new PropertyMetadata(KeyCapKind.Plate, OnKindChanged));

    private readonly Border _border;
    private readonly TextBlock _text;
    private GraphiteTheme? _theme;

    public KeyCapControl()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        _text = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            LineHeight = 11,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 1),
        };

        _border = new Border
        {
            MinWidth = 17,
            Height = 17,
            Padding = new Thickness(4, 0, 4, 0),
            CornerRadius = new CornerRadius(4),
            Child = _text,
        };

        Content = _border;
        ApplyTheme(GraphiteTheme.Dark);
    }

    public KeyCapControl(string key, KeyCapKind kind = KeyCapKind.Plate, GraphiteTheme? theme = null)
        : this()
    {
        KeyText = key;
        Kind = kind;
        if (theme is not null)
        {
            ApplyTheme(theme);
        }
    }

    public string KeyText
    {
        get => (string)GetValue(KeyTextProperty);
        set => SetValue(KeyTextProperty, value);
    }

    public KeyCapKind Kind
    {
        get => (KeyCapKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public void ApplyTheme(GraphiteTheme theme)
    {
        _theme = theme;
        switch (Kind)
        {
            case KeyCapKind.Focused:
                _border.Background = theme.TransparentBrush;
                _border.BorderThickness = new Thickness(1);
                _border.BorderBrush = theme.AccentBrush;
                _text.Foreground = theme.AccentTextBrush;
                break;
            case KeyCapKind.Inherit:
                _border.Background = theme.TransparentBrush;
                _border.BorderThickness = new Thickness(1);
                _border.BorderBrush = new SolidColorBrush(Color.FromArgb(0x78, theme.Text2.R, theme.Text2.G, theme.Text2.B));
                _text.Foreground = theme.Text2Brush;
                break;
            default:
                _border.Background = theme.KbdBrush;
                _border.BorderThickness = new Thickness(0);
                _border.BorderBrush = theme.TransparentBrush;
                _text.Foreground = theme.KbdTextBrush;
                break;
        }
    }

    public static void ApplyThemeRecursive(DependencyObject root, GraphiteTheme theme)
    {
        if (root is KeyCapControl cap)
        {
            cap.ApplyTheme(theme);
            return;
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            ApplyThemeRecursive(VisualTreeHelper.GetChild(root, i), theme);
        }
        if (root is ContentControl { Content: DependencyObject content } && count == 0)
        {
            ApplyThemeRecursive(content, theme);
        }
        else if (root is Border { Child: DependencyObject child } && count == 0)
        {
            ApplyThemeRecursive(child, theme);
        }
        else if (root is Panel panel && count == 0)
        {
            foreach (var c in panel.Children)
            {
                ApplyThemeRecursive(c, theme);
            }
        }
    }

    private static void OnKeyTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeyCapControl c)
        {
            c._text.Text = e.NewValue as string ?? "";
        }
    }

    private static void OnKindChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeyCapControl c && c._theme is not null)
        {
            c.ApplyTheme(c._theme);
        }
    }
}

/// <summary>
/// Single-line Subject + Snippet inline presenter for message list rows so a long subject
/// and its trailing preview share one clean truncation boundary with an ellipsis at the edge.
/// </summary>
public sealed class SubjectSnippetView : ContentControl
{
    public static readonly DependencyProperty SubjectProperty = DependencyProperty.Register(
        nameof(Subject),
        typeof(string),
        typeof(SubjectSnippetView),
        new PropertyMetadata("", OnChanged));

    public static readonly DependencyProperty SnippetProperty = DependencyProperty.Register(
        nameof(Snippet),
        typeof(string),
        typeof(SubjectSnippetView),
        new PropertyMetadata("", OnChanged));

    public static readonly DependencyProperty SubjectWeightProperty = DependencyProperty.Register(
        nameof(SubjectWeight),
        typeof(FontWeight),
        typeof(SubjectSnippetView),
        new PropertyMetadata(FontWeights.Normal, OnChanged));

    public static readonly DependencyProperty PrimaryBrushProperty = DependencyProperty.Register(
        nameof(PrimaryBrush),
        typeof(Brush),
        typeof(SubjectSnippetView),
        new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty TertiaryBrushProperty = DependencyProperty.Register(
        nameof(TertiaryBrush),
        typeof(Brush),
        typeof(SubjectSnippetView),
        new PropertyMetadata(null, OnChanged));

    private readonly TextBlock _text;
    private readonly Run _subjectRun;
    private readonly Run _snippetRun;

    public SubjectSnippetView()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;

        _subjectRun = new Run();
        _snippetRun = new Run();
        _text = new TextBlock
        {
            FontSize = 13,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _text.Inlines.Add(_subjectRun);
        _text.Inlines.Add(_snippetRun);
        Content = _text;
    }

    public string Subject
    {
        get => (string)GetValue(SubjectProperty);
        set => SetValue(SubjectProperty, value);
    }

    public string Snippet
    {
        get => (string)GetValue(SnippetProperty);
        set => SetValue(SnippetProperty, value);
    }

    public FontWeight SubjectWeight
    {
        get => (FontWeight)GetValue(SubjectWeightProperty);
        set => SetValue(SubjectWeightProperty, value);
    }

    public Brush? PrimaryBrush
    {
        get => (Brush?)GetValue(PrimaryBrushProperty);
        set => SetValue(PrimaryBrushProperty, value);
    }

    public Brush? TertiaryBrush
    {
        get => (Brush?)GetValue(TertiaryBrushProperty);
        set => SetValue(TertiaryBrushProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SubjectSnippetView v)
        {
            v._subjectRun.Text = v.Subject ?? "";
            v._subjectRun.FontWeight = v.SubjectWeight;
            if (v.PrimaryBrush is { } pb) v._subjectRun.Foreground = pb;

            v._snippetRun.Text = v.Snippet ?? "";
            if (v.TertiaryBrush is { } tb) v._snippetRun.Foreground = tb;
        }
    }
}
