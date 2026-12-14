// Checks every theme's colors against the contrast they need on every surface
// they are drawn on. Run it with scripts/theme-contrast.sh.

import Foundation

/// Text that has to be read: WCAG AA for small text.
let textRatio = 4.5
/// A mark that has to be seen: the keyboard cursor, a star.
let markRatio = 3.0

var failures: [String] = []

func check(_ theme: ThemePalette, _ what: String, _ a: UInt32, _ b: UInt32, atLeast wanted: Double) {
    let ratio = contrast(a, b)
    if ratio < wanted {
        failures.append("\(theme.name): \(what) is \((ratio * 100).rounded() / 100), needs \(wanted)")
    }
}

let additions: [String: ThemeMode] = [
    "graphite-paper": .light, "glacier": .light,
    "high-contrast-light": .light, "high-contrast-dark": .dark,
]
for (id, mode) in additions where ThemePalette.named(id)?.mode != mode {
    failures.append("Missing \(mode) theme \(id)")
}
if Set(ThemePalette.all.map(\.id)).count != ThemePalette.all.count {
    failures.append("Theme IDs must be unique")
}

for theme in ThemePalette.all {
    let t = theme.tokens
    let plain: [(String, UInt32)] = [("bg", t.bg), ("side", t.side), ("reader", t.reader), ("raise", t.raise)]
    // A selected or hovered row can sit on any of them.
    let selected = plain.map { ("fill on \($0.0)", t.filled($0.1)) }
    let hovered = plain.map { ("hover on \($0.0)", t.hovered($0.1)) }
    for (name, surface) in plain + selected + hovered {
        check(theme, "text on \(name)", t.text, surface, atLeast: textRatio)
        check(theme, "text2 on \(name)", t.text2, surface, atLeast: textRatio)
        check(theme, "text3 on \(name)", t.text3, surface, atLeast: textRatio)
        check(theme, "accentText on \(name)", t.accentText, surface, atLeast: textRatio)
        check(theme, "accent on \(name)", t.accent, surface, atLeast: markRatio)
        check(theme, "star on \(name)", t.star, surface, atLeast: markRatio)
        check(theme, "dangerText on \(name)", t.dangerText, surface, atLeast: textRatio)
        check(theme, "warningText on \(name)", t.warningText, surface, atLeast: textRatio)
    }
    for (name, surface) in plain {
        check(theme, "fill against \(name)", t.filled(surface), surface, atLeast: 1.2)
        check(theme, "hover against \(name)", t.hovered(surface), surface, atLeast: 1.04)
        check(theme, "line against \(name)", t.line, surface, atLeast: 1.1)
    }
    check(theme, "line2 against bg", t.line2, t.bg, atLeast: 1.08)
    check(theme, "kbdText on kbd", t.kbdText, t.kbd, atLeast: textRatio)
    check(theme, "onAccent on accent", t.onAccent, t.accent, atLeast: textRatio)
    check(theme, "white on danger", 0xFFFFFF, t.danger, atLeast: textRatio)
    for (name, surface) in plain {
        check(theme, "selection against hover on \(name)", t.filled(surface), t.hovered(surface), atLeast: 1.12)
    }
    check(theme, "primary against secondary", t.text, t.text2, atLeast: 1.18)
    check(theme, "secondary against preview", t.text2, t.text3, atLeast: 1.18)
    if contrast(t.text, t.bg) <= contrast(t.text2, t.bg) || contrast(t.text2, t.bg) <= contrast(t.text3, t.bg) {
        failures.append("\(theme.name): text hierarchy is reversed")
    }
    if t.accent == t.text { failures.append("\(theme.name): focus matches the text") }
    if theme.id.hasPrefix("high-contrast-") {
        for (name, surface) in plain + selected + hovered {
            check(theme, "high contrast preview on \(name)", t.text3, surface, atLeast: 7)
        }
        check(theme, "high contrast divider", t.line, t.bg, atLeast: 3)
    }
}

// The same themes as macOS's Increase Contrast shows them: the dimmer text
// at 7:1, or at the theme's own text where that is less, and hairlines that
// show on every surface. Nothing else changes, so the checks above hold.
for theme in ThemePalette.all {
    let t = theme.tokens.contrasted
    let plain: [(String, UInt32)] = [("bg", t.bg), ("side", t.side), ("reader", t.reader), ("raise", t.raise)]
    let selected = plain.map { ("fill on \($0.0)", t.filled($0.1)) }
    let hovered = plain.map { ("hover on \($0.0)", t.hovered($0.1)) }
    for (name, surface) in plain + selected + hovered {
        let reach = min(ThemeTokens.contrastedText, contrast(t.text, surface))
        check(theme, "high contrast text2 on \(name)", t.text2, surface, atLeast: reach)
        check(theme, "high contrast text3 on \(name)", t.text3, surface, atLeast: reach)
    }
    for (name, surface) in plain {
        check(theme, "high contrast line against \(name)", t.line, surface, atLeast: ThemeTokens.contrastedLine)
        check(theme, "high contrast line2 against \(name)", t.line2, surface, atLeast: ThemeTokens.contrastedLine)
    }
    check(theme, "high contrast kbdText on kbd", t.kbdText, t.kbd, atLeast: min(ThemeTokens.contrastedText, contrast(t.text, t.kbd)))
}

if CommandLine.arguments.contains("--print") {
    for theme in ThemePalette.all {
        let t = theme.tokens
        func hex(_ c: UInt32) -> String { String(format: "%06X", c) }
        print("\(theme.name): fill \(t.fillAlpha) hover \(t.hoverAlpha) text \(hex(t.text)) text2 \(hex(t.text2)) text3 \(hex(t.text3)) accent \(hex(t.accent)) accentText \(hex(t.accentText)) star \(hex(t.star)) line \(hex(t.line)) text:text3 \((contrast(t.text, t.text3) * 100).rounded() / 100)")
    }
}

if failures.isEmpty {
    print("\(ThemePalette.all.count) themes pass, also with Increase Contrast")
} else {
    failures.forEach { print($0) }
    print("\(failures.count) failures")
    exit(1)
}
