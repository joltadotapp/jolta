// Omarchy theme palettes and WCAG contrast-settling ported from
// apple/Jolta/OmarchyThemes.swift and apple/Jolta/ThemePalette.swift.
//
// The theme colors below come from Omarchy (https://github.com/basecamp/omarchy),
// used under its MIT license:
//
// Copyright (c) David Heinemeier Hansson
//
// Permission is hereby granted, free of charge, to any person obtaining
// a copy of this software and associated documentation files (the
// "Software"), to deal in the Software without restriction, including
// without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to
// the following conditions:
//
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
// OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
// WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//
// Catppuccin Frappé and Macchiato come from Catppuccin's palette
// (https://github.com/catppuccin/palette), mapped onto Omarchy's names,
// used under its MIT license:
//
// MIT License
//
// Copyright (c) 2021 Catppuccin
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using Windows.UI;

namespace Jolta.Settings;

/// <summary>
/// Curated Omarchy color palettes settled to WCAG 2 contrast targets against every
/// Jolta surface (plain, selected, and hovered), ready for <see cref="ThemeStore.RegisterPalettes"/>.
/// </summary>
public static class OmarchyPalettes
{
    private readonly record struct OmarchyDef(
        string Id,
        string Name,
        bool IsDark,
        uint Background,
        uint DarkBackground,
        uint LighterBackground,
        uint Foreground,
        uint Selection,
        uint Accent,
        uint Yellow,
        uint Blue,
        uint Cyan,
        uint Green,
        uint Magenta,
        uint Orange);

    private static readonly OmarchyDef[] Definitions =
    [
        new("catppuccin-frappe", "Catppuccin Frappé", true, 0x303446, 0x242734, 0x414559, 0xC6D0F5, 0x51576D, 0x8CAAEE, 0xE5C890, 0x8CAAEE, 0x81C8BE, 0xA6D189, 0xF4B8E4, 0xEF9F76),
        new("catppuccin-latte", "Catppuccin Latte", false, 0xEFF1F5, 0xE3E4E8, 0xDCE0E8, 0x4C4F69, 0xCCD0DA, 0x1E66F5, 0xDF8E1D, 0x1E66F5, 0x179299, 0x40A02B, 0xEA76CB, 0xD84E2B),
        new("catppuccin-macchiato", "Catppuccin Macchiato", true, 0x24273A, 0x1B1D2C, 0x363A4F, 0xCAD3F5, 0x494D64, 0x8AADF4, 0xEED49F, 0x8AADF4, 0x8BD5CA, 0xA6DA95, 0xF5BDE6, 0xF5A97F),
        new("catppuccin", "Catppuccin Mocha", true, 0x1E1E2E, 0x161622, 0x313244, 0xCDD6F4, 0x45475A, 0x89B4FA, 0xF9E2AF, 0x89B4FA, 0x94E2D5, 0xA6E3A1, 0xF5C2E7, 0xF6B6AB),
        new("ethereal", "Ethereal", true, 0x060B1E, 0x040816, 0x131A3A, 0xFFCEAD, 0x252E56, 0x7D82D9, 0xE9BB4F, 0x7D82D9, 0xA3BFD1, 0x92A593, 0xC89DC1, 0xEB8B54),
        new("everforest", "Everforest", true, 0x2D353B, 0x21272C, 0x343F44, 0xD3C6AA, 0x3D484D, 0x7FBBB3, 0xDBBC7F, 0x7FBBB3, 0x83C092, 0xA7C080, 0xD699B6, 0xE09D7F),
        new("flexoki-light", "Flexoki Light", false, 0xFFFCF0, 0xF2EFE4, 0xE6E4D9, 0x100F0F, 0xCECDC3, 0x205EA6, 0xD0A215, 0x205EA6, 0x3AA99F, 0x879A39, 0xCE5D97, 0xD0772B),
        new("gruvbox", "Gruvbox", true, 0x282828, 0x1E1E1E, 0x3C3836, 0xD4BE98, 0x504945, 0x7DAEA3, 0xD8A657, 0x7DAEA3, 0x89B482, 0xA9B665, 0xD3869B, 0xE1875C),
        new("hackerman", "Hackerman", true, 0x0B0C16, 0x080910, 0x151828, 0xDDF7FF, 0x1F253A, 0x82FB9C, 0x50F7D4, 0x829DD4, 0x7CF8F7, 0x4FE88F, 0x86A7DF, 0x50F7A3),
        new("jade-horse", "Jade Horse", true, 0x142620, 0x0F1E19, 0x203B31, 0xDFEDE5, 0x2B5147, 0x8BCBB1, 0xC5CC91, 0x96B7D0, 0x86C7C5, 0x8BCBB1, 0xB7A1C8, 0xD2AB8D),
        new("kanagawa", "Kanagawa", true, 0x1F1F28, 0x17171E, 0x223249, 0xDCD7BA, 0x363646, 0xDCD7BA, 0xC0A36E, 0x7E9CD8, 0x6A9589, 0x76946A, 0x957FB8, 0xC17158),
        new("last-horizon", "Last Horizon", true, 0x0C0B0C, 0x090809, 0x0C0B0C, 0xFAFCFB, 0x584E51, 0xB59790, 0x6B5E73, 0xB59790, 0xA5A0B6, 0x87A9B0, 0xC4D8E2, 0x6B5E73),
        new("lumon", "Lumon", true, 0x16242D, 0x101B21, 0x1B2D40, 0xD6E2EE, 0x243D56, 0x8BC9EB, 0x6FA4C9, 0x6FB8E3, 0xB4E4F6, 0x5E95BC, 0x8BC9EB, 0x8BC9EB),
        new("lupine", "Lupine", false, 0xFAFAFA, 0xECECEC, 0xF5F5F5, 0x212121, 0xD0D0D0, 0x3264EB, 0x026FDE, 0x3264EB, 0x0C67DE, 0x4A2FD0, 0x8A4AD7, 0x026FDE),
        new("matte-black", "Matte Black", true, 0x121212, 0x0D0D0D, 0x1E1E1E, 0xBEBEBE, 0x2A2A2A, 0xE68E0D, 0xB91C1C, 0xE68E0D, 0xBEBEBE, 0xFFC107, 0xD35F5F, 0xC63D3D),
        new("miasma", "Miasma", true, 0x222222, 0x191919, 0x2C2C2C, 0xC2C2B0, 0x383838, 0x78824B, 0xB36D43, 0x78824B, 0xC9A554, 0x5F875F, 0xBB7744, 0x8D6242),
        new("nord", "Nord", true, 0x2E3440, 0x222730, 0x3B4252, 0xD8DEE9, 0x434C5E, 0x81A1C1, 0xEBCB8B, 0x81A1C1, 0x88C0D0, 0xA3BE8C, 0xB48EAD, 0xD5967A),
        new("retro-82", "Retro 82", true, 0x05182E, 0x031222, 0x0A2540, 0xF6DCAC, 0x134E5A, 0xFAA968, 0xE97B3C, 0x3F8F8A, 0x8CBFB8, 0x028391, 0x3F8F8A, 0xFAA968),
        new("ristretto", "Ristretto", true, 0x2C2525, 0x211B1B, 0x3D2F2A, 0xE6D9DB, 0x403E41, 0xF38D70, 0xF9CC6C, 0xF38D70, 0x85DACC, 0xADDA78, 0xA8A9EB, 0xFB9A77),
        new("rose-pine", "Rose Pine", false, 0xFAF4ED, 0xEDE7E1, 0xF2E9E1, 0x575279, 0xDFDAD9, 0x56949F, 0xEA9D34, 0x56949F, 0xD7827E, 0x286983, 0x907AA9, 0xCF8057),
        new("solitude", "Solitude", true, 0x101315, 0x0C0E10, 0x101315, 0xCACCCC, 0x343D41, 0x798186, 0xD9DBDC, 0x798186, 0x707070, 0x9FA5A9, 0xAEAEAE, 0xD9DBDC),
        new("starship", "Starship", true, 0x1C1C1E, 0x161618, 0x2C2C2E, 0xF5F5F7, 0x3A3A3C, 0xFF9F0A, 0xFFC27A, 0x8FB8DE, 0xA6DCEF, 0xFF9F0A, 0xFF8FA3, 0xFF6A3D),
        new("tokyo-night", "Tokyo Night", true, 0x1A1B26, 0x13141C, 0x24283B, 0xA9B1D6, 0x292E42, 0x7AA2F7, 0xE0AF68, 0x7AA2F7, 0x449DAB, 0x9ECE6A, 0xAD8EE6, 0xEB927B),
        new("vantablack", "Vantablack", true, 0x000000, 0x090909, 0x1A1A1A, 0xFFFFFF, 0x1A1A1A, 0x8D8D8D, 0xCECECE, 0x8D8D8D, 0xB0B0B0, 0xB6B6B6, 0x9B9B9B, 0xB9B9B9),
        new("white", "White", false, 0xFFFFFF, 0xF5F5F5, 0xC0C0C0, 0x000000, 0xC0C0C0, 0x6E6E6E, 0x4A4A4A, 0x1A1A1A, 0x3E3E3E, 0x3A3A3A, 0x2E2E2E, 0x4A4A4A),
    ];

    private static IReadOnlyList<GraphiteTheme>? _all;

    /// <summary>
    /// All curated Omarchy palettes, settled to WCAG contrast targets.
    /// Must be accessed on the UI thread (creates WinUI <see cref="Microsoft.UI.Xaml.Media.SolidColorBrush"/> instances).
    /// </summary>
    public static IReadOnlyList<GraphiteTheme> All => _all ??= BuildAll();

    private static IReadOnlyList<GraphiteTheme> BuildAll()
    {
        var result = new GraphiteTheme[Definitions.Length];
        for (int i = 0; i < Definitions.Length; i++)
        {
            result[i] = BuildSettledTheme(Definitions[i]);
        }
        return result;
    }

    private static GraphiteTheme BuildSettledTheme(OmarchyDef o)
    {
        uint bg = o.Background;
        uint fg = o.Id switch
        {
            "rose-pine" => 0x393449,
            "catppuccin-frappe" => 0xEDF0FF,
            "catppuccin-latte" => 0x36394E,
            "nord" => 0xECF1FA,
            "catppuccin-macchiato" => 0xDCE2FF,
            "everforest" => 0xF1E5C9,
            "gruvbox" => 0xF3DAAF,
            "miasma" => 0xD0D0BD,
            "tokyo-night" => 0xC4CDF5,
            _ => o.Foreground,
        };
        bool dark = o.IsDark;

        // Last Horizon and Solitude give no lighter surface, so lift slightly toward foreground.
        uint lifted = Contrast(o.LighterBackground, bg) >= 1.05 ? o.LighterBackground : Mix(bg, fg, 0.07);

        uint side = o.DarkBackground;
        uint reader = dark ? Mix(bg, lifted, 0.3) : Mix(bg, 0xFFFFFF, 0.5);
        uint raise = dark ? lifted : Mix(bg, 0xFFFFFF, 0.7);
        uint line = Mix(bg, fg, o.Id == "vantablack" ? 0.27 : 0.12);
        uint line2 = Mix(bg, fg, o.Id == "vantablack" ? 0.19 : 0.07);
        uint text = fg;
        uint text2 = Mix(fg, bg, 0.3);
        uint text3 = Mix(fg, bg, 0.45);
        uint accent = o.Id == "kanagawa" ? o.Blue : o.Accent;
        uint star = o.Yellow;
        uint accentText = accent;
        uint kbd = Mix(bg, fg, 0.13);
        uint kbdText = Mix(fg, bg, 0.3);
        const uint danger = 0xC9302C;
        uint dangerText = dark ? 0xFF6369u : 0xC9302Cu;
        uint warningText = o.Orange;

        ReadOnlySpan<uint> surfaces = [bg, side, reader, raise];

        double fillAlpha = FindTintAlpha(surfaces, text, 1.22);
        double hoverAlpha = FindTintAlpha(surfaces, text, 1.05);

        uint[] backdrops =
        [
            bg, side, reader, raise,
            Mix(bg, text, fillAlpha), Mix(side, text, fillAlpha), Mix(reader, text, fillAlpha), Mix(raise, text, fillAlpha),
            Mix(bg, text, hoverAlpha), Mix(side, text, hoverAlpha), Mix(reader, text, hoverAlpha), Mix(raise, text, hoverAlpha),
        ];

        text2 = Readable(text2, text, backdrops, 4.5);
        text3 = Readable(text3, text, backdrops, 4.5);
        text2 = Readable(text2, text, [text3], 1.22);
        accentText = Readable(accentText, text, backdrops, 4.5);
        dangerText = Readable(dangerText, text, backdrops, 4.5);
        warningText = Readable(warningText, text, backdrops, 4.5);
        accent = Readable(accent, text, backdrops, 3.0);
        star = Readable(star, text, backdrops, 3.0);
        line = Readable(line, text, surfaces, 1.1);
        line2 = Readable(line2, text, [bg], 1.08);
        kbdText = Readable(kbdText, text, [kbd, Mix(kbd, text, fillAlpha)], 4.5);

        uint onAccent = Contrast(0xFFFFFF, accent) >= 4.5 || Contrast(0xFFFFFF, accent) >= Contrast(0x000000, accent)
            ? 0xFFFFFFu
            : 0x000000u;

        Color focusFill = WithAlpha(text, fillAlpha);
        Color hoverFill = WithAlpha(text, hoverAlpha);

        return new GraphiteTheme(
            id: o.Id,
            name: o.Name,
            isDark: dark,
            bg: GraphiteTheme.Hex(bg),
            side: GraphiteTheme.Hex(side),
            reader: GraphiteTheme.Hex(reader),
            raise: GraphiteTheme.Hex(raise),
            line: GraphiteTheme.Hex(line),
            line2: GraphiteTheme.Hex(line2),
            text: GraphiteTheme.Hex(text),
            text2: GraphiteTheme.Hex(text2),
            text3: GraphiteTheme.Hex(text3),
            accent: GraphiteTheme.Hex(accent),
            accentText: GraphiteTheme.Hex(accentText),
            onAccent: GraphiteTheme.Hex(onAccent),
            star: GraphiteTheme.Hex(star),
            danger: GraphiteTheme.Hex(danger),
            dangerText: GraphiteTheme.Hex(dangerText),
            warningText: GraphiteTheme.Hex(warningText),
            focusFill: focusFill,
            hoverFill: hoverFill,
            kbd: GraphiteTheme.Hex(kbd),
            kbdText: GraphiteTheme.Hex(kbdText));
    }

    private static Color WithAlpha(uint rgb, double alpha)
    {
        byte a = (byte)Math.Clamp(Math.Round(alpha * 255.0, MidpointRounding.AwayFromZero), 0, 255);
        return Color.FromArgb(a, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
    }

    /// <summary>
    /// Weakest tint alpha (0.02..0.30 in 0.005 steps) that reaches <paramref name="wanted"/> contrast on every surface.
    /// </summary>
    private static double FindTintAlpha(ReadOnlySpan<uint> surfaces, uint text, double wanted)
    {
        for (int i = 0; i <= 56; i++)
        {
            double a = 0.02 + i * 0.005;
            bool ok = true;
            for (int s = 0; s < surfaces.Length; s++)
            {
                if (Contrast(Mix(surfaces[s], text, a), surfaces[s]) < wanted)
                {
                    ok = false;
                    break;
                }
            }
            if (ok) return a;
        }
        return 0.3;
    }

    /// <summary>
    /// Moves <paramref name="color"/> toward <paramref name="target"/> in 1% steps until its contrast
    /// against every backdrop in <paramref name="backgrounds"/> is at least <paramref name="wanted"/>.
    /// </summary>
    public static uint Readable(uint color, uint target, ReadOnlySpan<uint> backgrounds, double wanted)
    {
        for (int step = 0; step <= 100; step++)
        {
            uint candidate = Mix(color, target, step / 100.0);
            bool ok = true;
            for (int i = 0; i < backgrounds.Length; i++)
            {
                if (Contrast(candidate, backgrounds[i]) < wanted)
                {
                    ok = false;
                    break;
                }
            }
            if (ok) return candidate;
        }
        return target;
    }

    /// <summary>Per sRGB channel, rounded, matching Swift ThemePalette.mix.</summary>
    public static uint Mix(uint a, uint b, double t)
    {
        uint r = MixChannel((a >> 16) & 0xFF, (b >> 16) & 0xFF, t);
        uint g = MixChannel((a >> 8) & 0xFF, (b >> 8) & 0xFF, t);
        uint bl = MixChannel(a & 0xFF, b & 0xFF, t);
        return (r << 16) | (g << 8) | bl;
    }

    private static uint MixChannel(uint x, uint y, double t)
    {
        double mixed = x * (1.0 - t) + y * t;
        int rounded = (int)Math.Round(mixed, MidpointRounding.AwayFromZero);
        return (uint)Math.Clamp(rounded, 0, 255);
    }

    /// <summary>WCAG 2 relative luminance, 0 for black to 1 for white.</summary>
    public static double Luminance(uint c)
    {
        double r = Linearize((c >> 16) & 0xFF);
        double g = Linearize((c >> 8) & 0xFF);
        double b = Linearize(c & 0xFF);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(uint channel)
    {
        double v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    /// <summary>WCAG 2 contrast ratio, 1 to 21.</summary>
    public static double Contrast(uint a, uint b)
    {
        double la = Luminance(a);
        double lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
