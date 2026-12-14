using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Jolta;

public enum ThemeModePreference
{
    System,
    Dark,
    Light,
}

public enum ReadingSize
{
    Small,
    Standard,
    Large,
    Larger,
}

/// <summary>
/// Graphite theme tokens matching apple/Jolta/ThemePalette.swift and DESIGN.md:
/// monochrome chrome with one orange accent reserved strictly for keyboard focus.
/// </summary>
public sealed class GraphiteTheme
{
    public string Id { get; }
    public string Name { get; }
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
    public Color OnAccent { get; }
    public Color Star { get; }
    public Color Danger { get; }
    public Color DangerText { get; }
    public Color WarningText { get; }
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
    public SolidColorBrush OnAccentBrush { get; }
    public SolidColorBrush StarBrush { get; }
    public SolidColorBrush DangerBrush { get; }
    public SolidColorBrush DangerTextBrush { get; }
    public SolidColorBrush WarningTextBrush { get; }
    public SolidColorBrush FocusFillBrush { get; }
    public SolidColorBrush HoverFillBrush { get; }
    public SolidColorBrush KbdBrush { get; }
    public SolidColorBrush KbdTextBrush { get; }
    public SolidColorBrush TransparentBrush { get; } = new(Microsoft.UI.Colors.Transparent);

    public static readonly GraphiteTheme Dark = new(
        id: "graphite-dark",
        name: "Graphite Dark",
        isDark: true,
        bg: Hex(0x121214),
        side: Hex(0x0C0C0E),
        reader: Hex(0x161619),
        raise: Hex(0x1D1D21),
        line: Hex(0x26262B),
        line2: Hex(0x1C1C20),
        text: Hex(0xECECEE),
        text2: Hex(0xAAAAB1),
        text3: Hex(0x9999A2),
        accent: Hex(0xFF6B2C),
        accentText: Hex(0xFF8A55),
        onAccent: Hex(0x000000),
        star: Hex(0xFFC233),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xFE686E),
        warningText: Hex(0xFFB224),
        focusFill: Color.FromArgb(26, 0xEC, 0xEC, 0xEE),
        hoverFill: Color.FromArgb(8, 0xEC, 0xEC, 0xEE),
        kbd: Hex(0x2A2A30),
        kbdText: Hex(0xB4B4BC));

    public static readonly GraphiteTheme Light = new(
        id: "graphite-light",
        name: "Graphite Light",
        isDark: false,
        bg: Hex(0xFBFBFA),
        side: Hex(0xF3F3F1),
        reader: Hex(0xFFFEFB),
        raise: Hex(0xFFFFFF),
        line: Hex(0xE5E5E2),
        line2: Hex(0xEFEFEC),
        text: Hex(0x17171A),
        text2: Hex(0x54545C),
        text3: Hex(0x616169),
        accent: Hex(0xDB4F1A),
        accentText: Hex(0xAF390A),
        onAccent: Hex(0x000000),
        star: Hex(0xA37507),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xB52D2A),
        warningText: Hex(0x875801),
        focusFill: Color.FromArgb(26, 0x17, 0x17, 0x1A),
        hoverFill: Color.FromArgb(6, 0x17, 0x17, 0x1A),
        kbd: Hex(0xECECEA),
        kbdText: Hex(0x4A4A52));

    public static readonly GraphiteTheme Paper = new(
        id: "graphite-paper",
        name: "Graphite Paper",
        isDark: false,
        bg: Hex(0xF8F3E9),
        side: Hex(0xEEE6D8),
        reader: Hex(0xFFFAF1),
        raise: Hex(0xFFFCF6),
        line: Hex(0xD8CFBD),
        line2: Hex(0xE6DECF),
        text: Hex(0x29251F),
        text2: Hex(0x51493E),
        text3: Hex(0x62594E),
        accent: Hex(0xC3470F),
        accentText: Hex(0xA2360E),
        onAccent: Hex(0xFFFFFF),
        star: Hex(0xA06A06),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xA72E29),
        warningText: Hex(0x7B5205),
        focusFill: Color.FromArgb(28, 0x29, 0x25, 0x1F),
        hoverFill: Color.FromArgb(8, 0x29, 0x25, 0x1F),
        kbd: Hex(0xEDE4D5),
        kbdText: Hex(0x4D4336));

    public static readonly GraphiteTheme Glacier = new(
        id: "glacier",
        name: "Glacier",
        isDark: false,
        bg: Hex(0xF1F6FC),
        side: Hex(0xE3ECF6),
        reader: Hex(0xF9FCFF),
        raise: Hex(0xFFFFFF),
        line: Hex(0xC9D7E7),
        line2: Hex(0xDCE6F1),
        text: Hex(0x112941),
        text2: Hex(0x334E68),
        text3: Hex(0x4A5F75),
        accent: Hex(0x24599B),
        accentText: Hex(0x174D8B),
        onAccent: Hex(0xFFFFFF),
        star: Hex(0xA26D08),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xAA2F30),
        warningText: Hex(0x7E5507),
        focusFill: Color.FromArgb(28, 0x11, 0x29, 0x41),
        hoverFill: Color.FromArgb(8, 0x11, 0x29, 0x41),
        kbd: Hex(0xDCE8F4),
        kbdText: Hex(0x2F4865));

    public static readonly GraphiteTheme HighContrastLight = new(
        id: "high-contrast-light",
        name: "High Contrast Light",
        isDark: false,
        bg: Hex(0xFFFFFF),
        side: Hex(0xF5F5F5),
        reader: Hex(0xFFFFFF),
        raise: Hex(0xFFFFFF),
        line: Hex(0x797979),
        line2: Hex(0x949494),
        text: Hex(0x000000),
        text2: Hex(0x272727),
        text3: Hex(0x444444),
        accent: Hex(0x003BC4),
        accentText: Hex(0x002C9C),
        onAccent: Hex(0xFFFFFF),
        star: Hex(0x8F4A00),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xB92C28),
        warningText: Hex(0x895900),
        focusFill: Color.FromArgb(23, 0x00, 0x00, 0x00),
        hoverFill: Color.FromArgb(6, 0x00, 0x00, 0x00),
        kbd: Hex(0xEFEFEF),
        kbdText: Hex(0x171717));

    public static readonly GraphiteTheme HighContrastDark = new(
        id: "high-contrast-dark",
        name: "High Contrast Dark",
        isDark: true,
        bg: Hex(0x000000),
        side: Hex(0x090909),
        reader: Hex(0x000000),
        raise: Hex(0x111111),
        line: Hex(0x747474),
        line2: Hex(0x626262),
        text: Hex(0xFFFFFF),
        text2: Hex(0xE3E3E3),
        text3: Hex(0xC6C6C6),
        accent: Hex(0x52E4FF),
        accentText: Hex(0x71EDFF),
        onAccent: Hex(0x000000),
        star: Hex(0xFFDB47),
        danger: Hex(0xC9302C),
        dangerText: Hex(0xFF6369),
        warningText: Hex(0xFFB224),
        focusFill: Color.FromArgb(28, 0xFF, 0xFF, 0xFF),
        hoverFill: Color.FromArgb(9, 0xFF, 0xFF, 0xFF),
        kbd: Hex(0x232323),
        kbdText: Hex(0xFFFFFF));

    public GraphiteTheme(
        string id, string name, bool isDark,
        Color bg, Color side, Color reader, Color raise, Color line, Color line2,
        Color text, Color text2, Color text3, Color accent, Color accentText, Color onAccent,
        Color star, Color danger, Color dangerText, Color warningText,
        Color focusFill, Color hoverFill, Color kbd, Color kbdText)
    {
        Id = id; Name = name; IsDark = isDark;
        Bg = bg; Side = side; Reader = reader; Raise = raise; Line = line; Line2 = line2;
        Text = text; Text2 = text2; Text3 = text3; Accent = accent; AccentText = accentText; OnAccent = onAccent;
        Star = star; Danger = danger; DangerText = dangerText; WarningText = warningText;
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
        OnAccentBrush = new SolidColorBrush(onAccent);
        StarBrush = new SolidColorBrush(star);
        DangerBrush = new SolidColorBrush(danger);
        DangerTextBrush = new SolidColorBrush(dangerText);
        WarningTextBrush = new SolidColorBrush(warningText);
        FocusFillBrush = new SolidColorBrush(focusFill);
        HoverFillBrush = new SolidColorBrush(hoverFill);
        KbdBrush = new SolidColorBrush(kbd);
        KbdTextBrush = new SolidColorBrush(kbdText);
    }

    public static Color Hex(uint rgb) =>
        Color.FromArgb(0xFF, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    private static string ToCssHex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    public string ReaderThemeCss(ReadingSize size = ReadingSize.Standard)
    {
        double scale = ThemeStore.ScaleFactor(size);
        int bodyPx = (int)Math.Round(14.0 * scale);
        int linePx = (int)Math.Round(22.0 * scale);
        return
            $":root {{ color-scheme: {(IsDark ? "dark" : "light")}; " +
            $"--bg:{ToCssHex(Reader)}; --tx:{ToCssHex(Text)}; --tx2:{ToCssHex(Text2)}; --tx3:{ToCssHex(Text3)}; " +
            $"--line2:{ToCssHex(Line2)}; --acc:{ToCssHex(Accent)}; --acctx:{ToCssHex(AccentText)}; --onacc:{ToCssHex(OnAccent)}; " +
            $"--fill:color-mix(in srgb, var(--tx) 9%, transparent); }} " +
            $"html, body {{ font-size: {bodyPx}px; line-height: {linePx}px; }}";
    }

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
        .jolta-vip { flex: none; margin-left: -8px; padding: 0 5px; border-radius: 4px; box-shadow: inset 0 0 0 1px var(--tx3);
          color: var(--tx2); font-size: 9.5px; font-weight: 600; letter-spacing: .05em; line-height: 15px; }
        .jolta-sig { flex: none; margin-left: -8px; display: inline-flex; align-items: center; gap: 3px; padding: 0 5px;
          border-radius: 4px; box-shadow: inset 0 0 0 1px var(--tx3); color: var(--tx2); font-size: 9.5px; font-weight: 600;
          letter-spacing: .05em; line-height: 15px; }
        .jolta-sig.jolta-muted { color: var(--tx3); box-shadow: inset 0 0 0 1px color-mix(in oklab, var(--tx3) 55%, transparent); }
        .jolta-sig.jolta-warn { color: var(--acctx); box-shadow: inset 0 0 0 1px var(--acc); }
        .jolta-snippet { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; color: var(--tx3); }
        .jolta-actions { display: none; }
        .jolta-date { color: var(--tx3); font: 11.5px "Cascadia Mono", Consolas, monospace; }
        .jolta-to { display: none; }
        .jolta-message[open] > summary { height: auto; flex-wrap: wrap; padding-top: 18px; row-gap: 2px; }
        .jolta-message[open] .jolta-from { width: auto; font-size: 13.5px; }
        .jolta-message[open] .jolta-snippet { visibility: hidden; }
        .jolta-message[open] .jolta-actions { display: inline-flex; align-items: center; gap: 2px; flex: none; margin: -2px 0; opacity: 0; }
        .jolta-message[open]:hover .jolta-actions, .jolta-message[open] .jolta-actions:focus-within { opacity: 1; }
        .jolta-action { display: inline-flex; align-items: center; justify-content: center; width: 24px; height: 24px; border-radius: 6px;
          color: var(--tx3); text-decoration: none; cursor: default; }
        .jolta-action:hover { background: var(--fill); color: var(--tx); }
        .jolta-action:focus { outline: none; }
        .jolta-action:focus-visible { outline: 2px solid var(--acc); outline-offset: 1px; }
        @media (prefers-reduced-motion: no-preference) {
          .jolta-actions { transition: opacity .16s ease; }
          .jolta-action { transition: background-color .16s ease, color .16s ease; }
        }
        .jolta-message[open] .jolta-to { display: block; flex-basis: 100%; color: var(--tx3); font-size: 12.5px;
          overflow: hidden; text-overflow: ellipsis; }
        .jolta-sigline { display: none; }
        .jolta-message[open] .jolta-sigline { display: block; flex-basis: 100%; color: var(--tx3); font-size: 12.5px;
          line-height: 18px; white-space: normal; }
        .jolta-message[open] .jolta-sigline.jolta-warn { color: var(--acctx); }
        .jolta-notice { margin: 0 0 18px; color: var(--tx2); }
        .jolta-body { padding: 14px 0 24px; max-width: 68ch; overflow-wrap: anywhere; }
        .jolta-body img { max-width: 100%; height: auto; }
        .jolta-body.jolta-wide { max-width: 100%; width: fit-content; margin: 0 auto; overflow-x: auto; overflow-wrap: break-word; }
        .jolta-body.jolta-wide td img { max-width: none; }
        .jolta-body img.jolta-fit { height: auto !important; }
        .jolta-body img.jolta-fit:not(.jolta-full):not(a[href] img) { cursor: zoom-in; }
        .jolta-body img.jolta-natural, .jolta-body img.jolta-full { max-width: none !important; }
        .jolta-body img.jolta-full { cursor: zoom-out; }
        .jolta-body:has(img.jolta-full) { max-width: 100%; overflow-x: auto; }
        .jolta-body a { color: inherit; text-decoration-color: var(--tx3); }
        .jolta-quote { color: var(--tx3); }
        .jolta-quoted { margin: 8px 0 0; }
        .jolta-quoted > summary { list-style: none; display: inline-flex; align-items: center; height: 14px; padding: 0 7px;
          border-radius: 7px; background: var(--fill); color: var(--tx2); font: 700 9px/14px "Segoe UI", system-ui;
          letter-spacing: 1px; cursor: default; user-select: none; }
        .jolta-quoted > summary::-webkit-details-marker { display: none; }
        .jolta-quoted > summary:hover, .jolta-quoted[open] > summary { color: var(--tx); background: color-mix(in srgb, var(--tx) 16%, transparent); }
        .jolta-quoted[open] > summary { margin-bottom: 10px; }
        .jolta-files { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 18px; }
        .jolta-file { display: flex; align-items: center; gap: 9px; height: 40px; padding: 0 12px 0 9px; max-width: 100%;
          border-radius: 9px; box-shadow: inset 0 0 0 1px var(--line2); text-decoration: none; color: var(--tx); cursor: default; }
        .jolta-file svg { flex: none; color: var(--tx3); }
        .jolta-file span { display: flex; flex-direction: column; min-width: 0; }
        .jolta-file b { font-weight: 500; font-size: 12.5px; line-height: 16px; max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .jolta-file small { color: var(--tx3); font-size: 11.5px; line-height: 15px; }
        .jolta-save-all { margin-left: 4px; padding: 4px 8px; border-radius: 6px; font-size: 12.5px; color: var(--tx2);
          text-decoration: none; cursor: default; }
        .jolta-save-all:hover, .jolta-file:hover { background: var(--fill); }
        .jolta-clip { display: inline-flex; align-items: center; gap: 3px; color: var(--tx3); font-size: 11.5px; margin-right: 10px; }
        .jolta-message[open] .jolta-clip { display: none; }
        .jolta-invite { margin: 14px 0 0; width: min(100%, 520px); box-sizing: border-box; padding: 14px 16px; border-radius: 10px;
          box-shadow: inset 0 0 0 1px var(--line2); color: var(--tx2); font-size: 12.5px; line-height: 18px; }
        .jolta-invite + .jolta-invite { margin-top: 8px; }
        .jolta-invite svg { flex: none; color: var(--tx3); }
        .jolta-invite-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; margin-bottom: 6px; }
        .jolta-invite-label { display: inline-flex; align-items: center; gap: 6px; color: var(--tx3); font-size: 11px; font-weight: 600; }
        .jolta-invite-answer { padding: 0 6px; border-radius: 5px; box-shadow: inset 0 0 0 1px var(--line2); font-size: 11px; line-height: 16px; }
        .jolta-invite-title { color: var(--tx); font-size: 15px; line-height: 21px; font-weight: 600; }
        .jolta-invite-cancelled .jolta-invite-title { color: var(--tx2); text-decoration: line-through; text-decoration-color: var(--tx3); }
        .jolta-invite-when { margin-top: 2px; color: var(--tx); font-size: 13px; font-variant-numeric: tabular-nums; }
        .jolta-invite-elsewhere, .jolta-invite-was { color: var(--tx3); font-variant-numeric: tabular-nums; }
        .jolta-invite-facts { display: flex; flex-wrap: wrap; gap: 2px 16px; margin-top: 10px; }
        .jolta-invite-facts span { display: inline-flex; align-items: center; gap: 6px; }
        .jolta-invite-people { display: flex; align-items: center; gap: 6px; margin-top: 6px; }
        .jolta-invite-people b { color: var(--tx); font-weight: 500; }
        .jolta-invite-note, .jolta-invite-free { margin-top: 10px; }
        .jolta-invite-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-top: 12px; }
        .jolta-rsvp { display: inline-flex; gap: 6px; }
        .jolta-rsvp a, .jolta-join, .jolta-remove { display: inline-flex; align-items: center; gap: 6px; height: 26px; box-sizing: border-box;
          padding: 0 10px; border-radius: 6px; box-shadow: inset 0 0 0 1px var(--line2); color: var(--tx); font-weight: 500; text-decoration: none; cursor: default; }
        .jolta-rsvp a:hover, .jolta-join:hover, .jolta-remove:hover { background: var(--fill); }
        .jolta-rsvp kbd { min-width: 16px; height: 16px; box-sizing: border-box; padding: 0 4px; border-radius: 4px; text-align: center;
          box-shadow: inset 0 0 0 1px var(--line2); color: var(--tx3); font: 10.5px/16px "Cascadia Mono", Consolas, monospace; }
        .jolta-rsvp svg { display: none; }
        .jolta-rsvp a.jolta-chosen { font-weight: 600; background: color-mix(in oklab, var(--tx) 11%, var(--bg));
          box-shadow: inset 0 0 0 1px color-mix(in oklab, var(--tx) 40%, transparent); }
        .jolta-rsvp a.jolta-chosen svg { display: block; color: var(--tx); }
        .jolta-join.jolta-live { background: var(--acc); color: var(--onacc); box-shadow: none; }
        .jolta-new-mark { flex: none; margin-left: -8px; padding: 0 5px; border-radius: 4px; box-shadow: inset 0 0 0 1px var(--tx3);
          color: var(--tx2); font-size: 10px; font-weight: 600; letter-spacing: .03em; line-height: 15px; }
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

    /// <summary>`14:00` today, `Fri 08:00` this week, `3 Nov` later.</summary>
    public static string WakeDate(long unix)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        var now = DateTimeOffset.Now;
        if (dt.Date == now.Date) return dt.ToString("HH:mm", CultureInfo.CurrentCulture);
        if ((dt - now).TotalDays is >= 0 and < 6) return dt.ToString("ddd HH:mm", CultureInfo.CurrentCulture);
        return ShortDate(unix);
    }
}

/// <summary>
/// Central theme manager supporting Graphite Dark/Light, Windows system theme tracking,
/// live preview (for palette/settings), and reading text size.
/// </summary>
public sealed class ThemeStore
{
    private readonly UISettings _uiSettings = new();
    private DispatcherQueue? _dispatcher;
    private readonly List<GraphiteTheme> _palettes = [
        GraphiteTheme.Dark, GraphiteTheme.Light, GraphiteTheme.Paper, GraphiteTheme.Glacier,
        GraphiteTheme.HighContrastLight, GraphiteTheme.HighContrastDark
    ];

    public ThemeModePreference Preference { get; private set; } = ThemeModePreference.Dark;
    public GraphiteTheme DarkPalette { get; private set; } = GraphiteTheme.Dark;
    public GraphiteTheme LightPalette { get; private set; } = GraphiteTheme.Light;
    public GraphiteTheme? PreviewPalette { get; private set; }
    public ReadingSize TextSize { get; private set; } = ReadingSize.Standard;

    public IReadOnlyList<GraphiteTheme> AllPalettes => _palettes;

    public event Action? Changed;

    public ThemeStore()
    {
        var opts = LaunchOptions.Current;
        if (opts.StartLight)
            Preference = ThemeModePreference.Light;
        else if (opts.StartDark)
            Preference = ThemeModePreference.Dark;
        else
            Preference = ThemeModePreference.Dark;
    }

    public void AttachDispatcher(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
    }

    public void RegisterPalettes(IEnumerable<GraphiteTheme> extras)
    {
        foreach (var p in extras)
        {
            if (!_palettes.Any(existing => existing.Id == p.Id))
            {
                _palettes.Add(p);
            }
        }
    }

    public void ApplySavedPrefs(ThemeModePreference pref, string darkId, string lightId, ReadingSize textSize)
    {
        var opts = LaunchOptions.Current;
        if (!opts.StartLight && !opts.StartDark)
        {
            Preference = pref;
        }
        DarkPalette = _palettes.FirstOrDefault(p => p.IsDark && p.Id == darkId) ?? GraphiteTheme.Dark;
        LightPalette = _palettes.FirstOrDefault(p => !p.IsDark && p.Id == lightId) ?? GraphiteTheme.Light;
        TextSize = textSize;
        PreviewPalette = null;
        Changed?.Invoke();
    }

    public bool IsSystemDark
    {
        get
        {
            try
            {
                var bg = _uiSettings.GetColorValue(UIColorType.Background);
                return (5 * bg.G + 2 * bg.R + bg.B) < (8 * 128);
            }
            catch
            {
                return true;
            }
        }
    }

    public GraphiteTheme Active
    {
        get
        {
            if (PreviewPalette is not null) return PreviewPalette;
            return Preference switch
            {
                ThemeModePreference.Dark => DarkPalette,
                ThemeModePreference.Light => LightPalette,
                _ => IsSystemDark ? DarkPalette : LightPalette,
            };
        }
    }

    public void ToggleDarkLight()
    {
        Preference = Active.IsDark ? ThemeModePreference.Light : ThemeModePreference.Dark;
        PreviewPalette = null;
        Changed?.Invoke();
    }

    public void SetPreference(ThemeModePreference preference)
    {
        if (Preference == preference && PreviewPalette is null) return;
        Preference = preference;
        PreviewPalette = null;
        Changed?.Invoke();
    }

    public void PickPalette(GraphiteTheme palette)
    {
        if (palette.IsDark)
        {
            DarkPalette = palette;
            Preference = ThemeModePreference.Dark;
        }
        else
        {
            LightPalette = palette;
            Preference = ThemeModePreference.Light;
        }
        PreviewPalette = null;
        Changed?.Invoke();
    }

    public void StartPreview(GraphiteTheme palette)
    {
        if (PreviewPalette?.Id == palette.Id) return;
        PreviewPalette = palette;
        Changed?.Invoke();
    }

    public void EndPreview()
    {
        if (PreviewPalette is null) return;
        PreviewPalette = null;
        Changed?.Invoke();
    }

    public void SetTextSize(ReadingSize size)
    {
        if (TextSize == size) return;
        TextSize = size;
        Changed?.Invoke();
    }

    public static double ScaleFactor(ReadingSize size) => size switch
    {
        ReadingSize.Small => 0.92,
        ReadingSize.Large => 1.12,
        ReadingSize.Larger => 1.24,
        _ => 1.0,
    };

    private void OnSystemColorValuesChanged(UISettings sender, object args)
    {
        if (Preference != ThemeModePreference.System) return;
        _dispatcher?.TryEnqueue(() => Changed?.Invoke());
    }
}
