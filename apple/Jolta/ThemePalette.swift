import Foundation

nonisolated enum ThemeMode: String, Sendable {
    case dark, light
}

/// The colors every view draws with, as sRGB `0xRRGGBB`.
nonisolated struct ThemeTokens: Equatable, Sendable {
    var bg, side, reader, raise, line, line2, text, text2, text3, accent: UInt32
    /// A selected row and a hovered one are the text color laid over the
    /// surface at these strengths, so they show on every surface alike.
    var fillAlpha = 0.0, hoverAlpha = 0.0
    /// A starred conversation's star: the app icon's amber in Graphite, not a second accent.
    var star: UInt32
    var accentText, kbd, kbdText: UInt32
    /// Text on an accent-filled button.
    var onAccent: UInt32 = 0
    /// A destructive button's fill, under white text, and error text.
    var danger: UInt32 = 0xC9302C, dangerText: UInt32
    /// Text that warns without an error.
    var warningText: UInt32
    /// The empty inbox's sky, hills and bolt.
    var scenery: Scenery
}

nonisolated struct ThemePalette: Identifiable, Equatable, Sendable {
    let id: String
    let name: String
    let mode: ThemeMode
    let tokens: ThemeTokens

    static let all: [ThemePalette] = [graphiteDark, graphiteLight, paper, glacier, highContrastLight, highContrastDark] + OmarchyTheme.all.map {
        ThemePalette(id: $0.id, name: $0.name, mode: $0.mode, tokens: ThemeTokens(omarchy: $0).settled)
    }

    static func named(_ id: String) -> ThemePalette? { all.first { $0.id == id } }

    static let graphiteDark = ThemePalette(id: "graphite-dark", name: "Graphite Dark", mode: .dark, tokens: ThemeTokens(
        bg: 0x121214, side: 0x0C0C0E, reader: 0x161619, raise: 0x1D1D21, line: 0x26262B, line2: 0x1C1C20,
        text: 0xECECEE, text2: 0xA6A6AE, text3: 0x8D8D97, accent: 0xFF6B2C,
        star: 0xFFC233, accentText: 0xFF8A55, kbd: 0x2A2A30, kbdText: 0xB4B4BC, dangerText: 0xFF6369, warningText: 0xFFB224,
        scenery: Scenery(mode: .dark, bg: 0x121214, deep: 0x0C0C0E, fg: 0xECECEE, hues: .graphite).withGraphiteBolt).settled)

    static let graphiteLight = ThemePalette(id: "graphite-light", name: "Graphite Light", mode: .light, tokens: ThemeTokens(
        bg: 0xFBFBFA, side: 0xF3F3F1, reader: 0xFFFEFB, raise: 0xFFFFFF, line: 0xE5E5E2, line2: 0xEFEFEC,
        text: 0x17171A, text2: 0x55555D, text3: 0x66666E, accent: 0xE5521A,
        star: 0xD99A00, accentText: 0xB23A0A, kbd: 0xECECEA, kbdText: 0x4A4A52, dangerText: 0xC9302C, warningText: 0x8A5A00,
        scenery: .graphiteLight).settled)

    static let paper = ThemePalette(id: "graphite-paper", name: "Graphite Paper", mode: .light, tokens: ThemeTokens(
        bg: 0xF8F3E9, side: 0xEEE6D8, reader: 0xFFFAF1, raise: 0xFFFCF6, line: 0xD8CFBD, line2: 0xE6DECF,
        text: 0x29251F, text2: 0x51493E, text3: 0x6B6256, accent: 0xC3470F,
        star: 0xBC7A00, accentText: 0xAA370D, kbd: 0xEDE4D5, kbdText: 0x4D4336, dangerText: 0xC9302C, warningText: 0x8A5A00,
        scenery: Scenery(mode: .light, bg: 0xF8F3E9, deep: 0xEEE6D8, fg: 0x29251F, hues: .graphite)).settled)

    static let glacier = ThemePalette(id: "glacier", name: "Glacier", mode: .light, tokens: ThemeTokens(
        bg: 0xF1F6FC, side: 0xE3ECF6, reader: 0xF9FCFF, raise: 0xFFFFFF, line: 0xC9D7E7, line2: 0xDCE6F1,
        text: 0x112941, text2: 0x334E68, text3: 0x566B81, accent: 0x24599B,
        star: 0xB67600, accentText: 0x174D8B, kbd: 0xDCE8F4, kbdText: 0x2F4865, dangerText: 0xC9302C, warningText: 0x8A5A00,
        scenery: Scenery(mode: .light, bg: 0xF1F6FC, deep: 0xE3ECF6, fg: 0x112941, hues: .graphite)).settled)

    static let highContrastLight = ThemePalette(id: "high-contrast-light", name: "High Contrast Light", mode: .light, tokens: ThemeTokens(
        bg: 0xFFFFFF, side: 0xF5F5F5, reader: 0xFFFFFF, raise: 0xFFFFFF, line: 0x797979, line2: 0x949494,
        text: 0x000000, text2: 0x272727, text3: 0x444444, accent: 0x003BC4,
        star: 0x8F4A00, accentText: 0x002C9C, kbd: 0xEFEFEF, kbdText: 0x171717, dangerText: 0xC9302C, warningText: 0x8A5A00,
        scenery: Scenery(mode: .light, bg: 0xFFFFFF, deep: 0xF5F5F5, fg: 0x000000, hues: .graphite)).settled)

    static let highContrastDark = ThemePalette(id: "high-contrast-dark", name: "High Contrast Dark", mode: .dark, tokens: ThemeTokens(
        bg: 0x000000, side: 0x090909, reader: 0x000000, raise: 0x111111, line: 0x747474, line2: 0x626262,
        text: 0xFFFFFF, text2: 0xE3E3E3, text3: 0xC6C6C6, accent: 0x52E4FF,
        star: 0xFFDB47, accentText: 0x71EDFF, kbd: 0x232323, kbdText: 0xFFFFFF, dangerText: 0xFF6369, warningText: 0xFFB224,
        scenery: Scenery(mode: .dark, bg: 0x000000, deep: 0x090909, fg: 0xFFFFFF, hues: .graphite)).settled)
}

/// The colors of an Omarchy theme that Jolta's tokens are made from.
/// `OmarchyThemes.swift` holds them, written by `scripts/omarchy-themes.py`.
nonisolated struct OmarchyTheme: Sendable {
    let id: String
    let name: String
    let mode: ThemeMode
    let background, darkBackground, lighterBackground, foreground, selection, accent, yellow: UInt32
    let blue, cyan, green, magenta, orange: UInt32
}

nonisolated extension ThemeTokens {
    /// The tokens as Omarchy's colors give them, before `settled` checks
    /// them against the surfaces.
    init(omarchy o: OmarchyTheme) {
        let bg = o.background
        let fg: UInt32 = switch o.id {
        case "rose-pine": 0x393449
        case "catppuccin-frappe": 0xEDF0FF
        case "catppuccin-latte": 0x36394E
        case "nord": 0xECF1FA
        case "catppuccin-macchiato": 0xDCE2FF
        case "everforest": 0xF1E5C9
        case "gruvbox": 0xF3DAAF
        case "miasma": 0xD0D0BD
        case "tokyo-night": 0xC4CDF5
        default: o.foreground
        }
        let focus = o.id == "kanagawa" ? o.blue : o.accent
        let dark = o.mode == .dark
        // Last Horizon and Solitude give no lighter surface, so the palette would melt into the window.
        let lifted = contrast(o.lighterBackground, bg) >= 1.05 ? o.lighterBackground : mix(bg, fg, 0.07)
        let hues = SceneryHues(blue: o.blue, cyan: o.cyan, green: o.green, magenta: o.magenta, orange: o.orange, yellow: o.yellow)
        self.init(
            bg: bg,
            side: o.darkBackground,
            reader: dark ? mix(bg, lifted, 0.3) : mix(bg, 0xFFFFFF, 0.5),
            raise: dark ? lifted : mix(bg, 0xFFFFFF, 0.7),
            line: mix(bg, fg, o.id == "vantablack" ? 0.27 : 0.12),
            line2: mix(bg, fg, o.id == "vantablack" ? 0.19 : 0.07),
            text: fg,
            // Omarchy's own dimmer text colors fall below 4.5:1 in most themes,
            // so the secondary text colors are mixed from the foreground.
            text2: mix(fg, bg, 0.3),
            text3: mix(fg, bg, 0.45),
            accent: focus,
            star: o.yellow,
            accentText: focus,
            kbd: mix(bg, fg, 0.13),
            kbdText: mix(fg, bg, 0.3),
            dangerText: dark ? 0xFF6369 : 0xC9302C,
            warningText: o.orange,
            scenery: Scenery(mode: o.mode, bg: bg, deep: o.darkBackground, fg: fg, hues: hues))
    }

    /// The four surfaces everything is drawn on.
    var surfaces: [UInt32] { [bg, side, reader, raise] }

    /// `surface` under a selected row's fill, and under a hovered row's.
    func filled(_ surface: UInt32) -> UInt32 { mix(surface, text, fillAlpha) }
    func hovered(_ surface: UInt32) -> UInt32 { mix(surface, text, hoverAlpha) }

    /// Every background that text and marks can sit on: each surface, plain,
    /// selected and hovered.
    var backdrops: [UInt32] { surfaces + surfaces.map(filled) + surfaces.map(hovered) }

    /// The tokens with every color that has to be read or seen moved, as
    /// little as it takes, until it is: on each surface, plain, selected and
    /// hovered. A color checked against the window's background alone goes
    /// grey on a selected row.
    var settled: ThemeTokens {
        var t = self
        // The weakest tint that shows on the surface where it shows least.
        func alpha(_ wanted: Double) -> Double {
            stride(from: 0.02, through: 0.3, by: 0.005).first { a in
                t.surfaces.allSatisfy { contrast(mix($0, t.text, a), $0) >= wanted }
            } ?? 0.3
        }
        t.fillAlpha = alpha(1.22)
        t.hoverAlpha = alpha(1.05)
        let on = t.backdrops
        t.text3 = readable(t.text3, toward: t.text, on: on, contrast: 4.5)
        t.text2 = readable(t.text2, toward: t.text, on: on, contrast: 4.5)
        t.text2 = readable(t.text2, toward: t.text, on: t.text3, contrast: 1.22)
        t.accentText = readable(t.accentText, toward: t.text, on: on, contrast: 4.5)
        t.dangerText = readable(t.dangerText, toward: t.text, on: on, contrast: 4.5)
        t.warningText = readable(t.warningText, toward: t.text, on: on, contrast: 4.5)
        t.accent = readable(t.accent, toward: t.text, on: on, contrast: 3)
        t.star = readable(t.star, toward: t.text, on: on, contrast: 3)
        t.line = readable(t.line, toward: t.text, on: t.surfaces, contrast: 1.1)
        t.line2 = readable(t.line2, toward: t.text, on: [t.bg], contrast: 1.08)
        t.kbdText = readable(t.kbdText, toward: t.text, on: [t.kbd, t.filled(t.kbd)], contrast: 4.5)
        // Black or white, whichever reads better; one of them always reaches 4.5.
        t.onAccent = contrast(0xFFFFFF, t.accent) >= 4.5 || contrast(0xFFFFFF, t.accent) >= contrast(0x000000, t.accent) ? 0xFFFFFF : 0x000000
        return t
    }

    /// What the two dimmer text colors reach while macOS's Increase
    /// Contrast is on, and the hairlines.
    static let contrastedText = 7.0
    static let contrastedLine = 1.3

    /// The settled tokens pushed further for Increase Contrast: the dimmer
    /// text colors to 7:1 on every surface, plain, selected and hovered, and
    /// the hairlines to 1.3:1. A theme whose own text is under 7:1 somewhere
    /// gets its text color for them, which is the most it has.
    var contrasted: ThemeTokens {
        var t = self
        let on = t.backdrops
        t.text2 = readable(t.text2, toward: t.text, on: on, contrast: Self.contrastedText)
        t.text3 = readable(t.text3, toward: t.text, on: on, contrast: Self.contrastedText)
        t.kbdText = readable(t.kbdText, toward: t.text, on: [t.kbd, t.filled(t.kbd)], contrast: Self.contrastedText)
        t.line = readable(t.line, toward: t.text, on: t.surfaces, contrast: Self.contrastedLine)
        t.line2 = readable(t.line2, toward: t.text, on: t.surfaces, contrast: Self.contrastedLine)
        return t
    }
}

/// `color` moved toward `target` in 1% steps until its contrast against `bg`
/// is at least `contrast` and at most `atMost`; `target` itself when nothing
/// on the way is.
nonisolated func readable(_ color: UInt32, toward target: UInt32, on bg: UInt32, contrast wanted: Double, atMost limit: Double = .infinity) -> UInt32 {
    for step in 0...100 {
        let c = mix(color, target, Double(step) / 100)
        let ratio = contrast(c, bg)
        if ratio >= wanted, ratio <= limit { return c }
    }
    return target
}

/// `color` moved toward `target` in 1% steps until its contrast against each
/// of `backgrounds` is at least `contrast`; `target` itself when nothing on
/// the way is.
nonisolated func readable(_ color: UInt32, toward target: UInt32, on backgrounds: [UInt32], contrast wanted: Double) -> UInt32 {
    for step in 0...100 {
        let c = mix(color, target, Double(step) / 100)
        if backgrounds.allSatisfy({ contrast(c, $0) >= wanted }) { return c }
    }
    return target
}

/// Per sRGB channel, rounded, as Omarchy's `mix a b t` does.
nonisolated func mix(_ a: UInt32, _ b: UInt32, _ t: Double) -> UInt32 {
    [16, 8, 0].reduce(0) { out, shift in
        let x = Double((a >> shift) & 0xFF), y = Double((b >> shift) & 0xFF)
        return out | UInt32((x * (1 - t) + y * t).rounded()) << shift
    }
}

/// WCAG 2 relative luminance, 0 for black to 1 for white.
nonisolated func luminance(_ c: UInt32) -> Double {
    let linear = [16, 8, 0].map { shift -> Double in
        let v = Double((c >> shift) & 0xFF) / 255
        return v <= 0.04045 ? v / 12.92 : pow((v + 0.055) / 1.055, 2.4)
    }
    return 0.2126 * linear[0] + 0.7152 * linear[1] + 0.0722 * linear[2]
}

/// WCAG 2 contrast ratio, 1 to 21.
nonisolated func contrast(_ a: UInt32, _ b: UInt32) -> Double {
    let (la, lb) = (luminance(a), luminance(b))
    return (max(la, lb) + 0.05) / (min(la, lb) + 0.05)
}
