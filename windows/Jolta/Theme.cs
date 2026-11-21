using System.Globalization;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Jolta;

/// <summary>
/// Graphite theme tokens matching apple/Jolta/ThemePalette.swift and DESIGN.md:
/// monochrome chrome with one orange accent reserved strictly for keyboard focus.
/// </summary>
public sealed class GraphiteTheme
{
    public bool IsDark { get; }
    public Color Bg { get; }
    public Color Side { get; }
    public Color Reader { get; }
    public Color Raise { get; }
    public Color Line { get; }
    public Color Line2 { get; }
    public Color Text { get; }
    public Color Text2 { get; }
    public Color Text3 { get; }
    public Color Accent { get; }
    public Color AccentText { get; }
    public Color Star { get; }
    public Color FocusFill { get; }
    public Color HoverFill { get; }
    public Color Kbd { get; }
    public Color KbdText { get; }

    public SolidColorBrush BgBrush { get; }
    public SolidColorBrush SideBrush { get; }
    public SolidColorBrush ReaderBrush { get; }
    public SolidColorBrush RaiseBrush { get; }
    public SolidColorBrush LineBrush { get; }
    public SolidColorBrush Line2Brush { get; }
    public SolidColorBrush TextBrush { get; }
    public SolidColorBrush Text2Brush { get; }
    public SolidColorBrush Text3Brush { get; }
    public SolidColorBrush AccentBrush { get; }
    public SolidColorBrush AccentTextBrush { get; }
    public SolidColorBrush StarBrush { get; }
    public SolidColorBrush FocusFillBrush { get; }
    public SolidColorBrush KbdBrush { get; }
    public SolidColorBrush KbdTextBrush { get; }

    public static readonly GraphiteTheme Dark = new(
        isDark: true,
        bg: Hex(0x121214),
        side: Hex(0x0C0C0E),
        reader: Hex(0x161619),
        raise: Hex(0x1D1D21),
        line: Hex(0x26262B),
        line2: Hex(0x1C1C20),
        text: Hex(0xECECEE),
        text2: Hex(0xA6A6AE),
        text3: Hex(0x8D8D97),
        accent: Hex(0xFF6B2C),
        accentText: Hex(0xFF8A55),
        star: Hex(0xFFC233),
        focusFill: Color.FromArgb(0x18, 0xEC, 0xEC, 0xEE),
        hoverFill: Color.FromArgb(0x0D, 0xEC, 0xEC, 0xEE),
        kbd: Hex(0x2A2A30),
        kbdText: Hex(0xB4B4BC));

    public static readonly GraphiteTheme Light = new(
        isDark: false,
        bg: Hex(0xFBFBFA),
        side: Hex(0xF3F3F1),
        reader: Hex(0xFFFFFF),
        raise: Hex(0xFFFFFF),
        line: Hex(0xE5E5E2),
        line2: Hex(0xEFEFEC),
        text: Hex(0x17171A),
        text2: Hex(0x55555D),
        text3: Hex(0x66666E),
        accent: Hex(0xE5521A),
        accentText: Hex(0xB23A0A),
        star: Hex(0xD99A00),
        focusFill: Color.FromArgb(0x12, 0x17, 0x17, 0x1A),
        hoverFill: Color.FromArgb(0x09, 0x17, 0x17, 0x1A),
        kbd: Hex(0xECECEA),
        kbdText: Hex(0x4A4A52));

    private GraphiteTheme(
        bool isDark, Color bg, Color side, Color reader, Color raise, Color line, Color line2,
        Color text, Color text2, Color text3, Color accent, Color accentText, Color star,
        Color focusFill, Color hoverFill, Color kbd, Color kbdText)
    {
        IsDark = isDark;
        Bg = bg; Side = side; Reader = reader; Raise = raise; Line = line; Line2 = line2;
        Text = text; Text2 = text2; Text3 = text3; Accent = accent; AccentText = accentText; Star = star;
        FocusFill = focusFill; HoverFill = hoverFill; Kbd = kbd; KbdText = kbdText;

        BgBrush = new SolidColorBrush(bg);
        SideBrush = new SolidColorBrush(side);
        ReaderBrush = new SolidColorBrush(reader);
        RaiseBrush = new SolidColorBrush(raise);
        LineBrush = new SolidColorBrush(line);
        Line2Brush = new SolidColorBrush(line2);
        TextBrush = new SolidColorBrush(text);
        Text2Brush = new SolidColorBrush(text2);
        Text3Brush = new SolidColorBrush(text3);
        AccentBrush = new SolidColorBrush(accent);
        AccentTextBrush = new SolidColorBrush(accentText);
        StarBrush = new SolidColorBrush(star);
        FocusFillBrush = new SolidColorBrush(focusFill);
        KbdBrush = new SolidColorBrush(kbd);
        KbdTextBrush = new SolidColorBrush(kbdText);
    }

    private static Color Hex(uint rgb) =>
        Color.FromArgb(0xFF, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    private static string ToCssHex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    public string ReaderThemeCss() =>
        $":root {{ color-scheme: {(IsDark ? "dark" : "light")}; " +
        $"--bg:{ToCssHex(Reader)}; --tx:{ToCssHex(Text)}; --tx2:{ToCssHex(Text2)}; --tx3:{ToCssHex(Text3)}; " +
        $"--line2:{ToCssHex(Line2)}; --acc:{ToCssHex(Accent)}; --acctx:{ToCssHex(AccentText)}; --onacc:#ffffff; " +
        $"--fill:color-mix(in srgb, var(--tx) 9%, transparent); }}";

    /// <summary>Matches apple/Jolta/Reader.swift ReaderStyle.css for consistent message rendering.</summary>
    public const string ReaderBaseCss = """
        :root { color-scheme: light dark; }
        html, body { margin: 0; padding: 0; background: var(--bg); color: var(--tx);
          font: 14px/22px "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif; }
        body { padding: 0 24px 40px; }
        ::selection { background: color-mix(in oklab, var(--acc) 30%, transparent); }
        .jolta-message { border-top: 1px solid var(--line2); }
        .jolta-message:first-child { border-top: none; }
        .jolta-message > summary { list-style: none; cursor: default; display: flex; gap: 14px; align-items: center;
          height: 42px; white-space: nowrap; font-size: 13px; }
        .jolta-message > summary::-webkit-details-marker { display: none; }
        .jolta-from { font-weight: 600; width: 120px; flex: none; overflow: hidden; text-overflow: ellipsis; }
        .jolta-snippet { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; color: var(--tx3); }
        .jolta-date { color: var(--tx3); font: 11.5px "Cascadia Mono", Consolas, monospace; }
        .jolta-to { display: none; }
        .jolta-message[open] > summary { height: auto; flex-wrap: wrap; padding-top: 18px; row-gap: 2px; }
        .jolta-message[open] .jolta-from { width: auto; font-size: 13.5px; }
        .jolta-message[open] .jolta-snippet { visibility: hidden; }
        .jolta-message[open] .jolta-to { display: block; flex-basis: 100%; color: var(--tx3); font-size: 12.5px;
          overflow: hidden; text-overflow: ellipsis; }
        .jolta-body { padding: 14px 0 24px; max-width: 68ch; overflow-wrap: anywhere; }
        .jolta-body img { max-width: 100%; height: auto; }
        .jolta-body a { color: inherit; text-decoration-color: var(--tx3); }
        .jolta-quote { color: var(--tx3); }
        .jolta-quoted { margin: 8px 0 0; }
        .jolta-quoted > summary { list-style: none; display: inline-flex; align-items: center; height: 14px; padding: 0 7px;
          border-radius: 7px; background: var(--fill); color: var(--tx2); font: 700 9px/14px "Segoe UI", system-ui;
          letter-spacing: 1px; cursor: default; user-select: none; }
        .jolta-quoted > summary::-webkit-details-marker { display: none; }
        .jolta-files { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 18px; }
        .jolta-file { display: flex; align-items: center; gap: 9px; height: 40px; padding: 0 12px 0 9px;
          border-radius: 9px; box-shadow: inset 0 0 0 1px var(--line2); text-decoration: none; color: var(--tx); }
        .jolta-notice { margin: 0 0 18px; color: var(--tx2); }
        body:not(#jolta-a):not(#jolta-b) .jolta-body img[src^="x-remote:"] { display: none !important; }
        """;

    /// <summary>Today: 09:32. This week: Tue. This year: 26 Oct. Older: 26/10/24.</summary>
    public static string ShortDate(long unix)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        var now = DateTimeOffset.Now;
        if (dt.Date == now.Date) return dt.ToString("HH:mm", CultureInfo.CurrentCulture);
        var days = (now.Date - dt.Date).Days;
        if (days > 0 && days < 7) return dt.ToString("ddd", CultureInfo.CurrentCulture);
        if (dt.Year == now.Year) return dt.ToString("d MMM", CultureInfo.CurrentCulture);
        return dt.ToString("dd/MM/yy", CultureInfo.CurrentCulture);
    }
}
