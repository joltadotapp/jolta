import SwiftUI

/// Settings › Appearance: a theme for each macOS appearance, or one theme
/// always. The page answers the arrow keys on its own, so it works from the
/// keyboard without macOS's keyboard navigation: ↑↓ move between the rows,
/// ←→ change the one marked. The settings window gives it the keyboard.
struct AppearanceSettings: View {
    let focus: FocusState<SettingsFocus?>.Binding
    private let store = ThemeStore.shared
    @Environment(\.colorScheme) private var scheme
    @State private var marked = Row.follow

    private var focused: Bool { focus.wrappedValue == .page }

    private enum Row: Hashable { case follow, light, dark, always, textSize }

    private var choice: ThemeChoice { store.choice }

    private var rows: [Row] { (choice.fixed == nil ? [.follow, .light, .dark] : [.follow, .always]) + [.textSize] }

    private var current: Row { rows.contains(marked) ? marked : .follow }

    private var footer: String {
        if let fixed = choice.fixed {
            return "Jolta shows \(fixed.name) whether macOS is light or dark. Its windows, menus and scroll bars stay \(fixed.mode.rawValue) too."
        }
        // While Jolta matches macOS, the window's scheme is macOS's.
        let shown = choice.shown(scheme == .dark ? .dark : .light)
        return "Jolta switches between these with macOS. It shows \(shown.name) now."
    }

    var body: some View {
        SettingsScroll {
            VStack(alignment: .leading, spacing: 14) {
                SettingsSection("Theme", footer: footer) {
                    SettingsBlock {
                        HStack(spacing: 8) {
                            ChoiceCard(title: "Match macOS", detail: "One theme for light mode, one for dark",
                                       icon: "circle.lefthalf.filled", selected: choice.fixed == nil) { follow(true) }
                            ChoiceCard(title: "Always use one theme", detail: "The same theme in light and dark mode",
                                       icon: "paintpalette", selected: choice.fixed != nil) { follow(false) }
                        }
                    }
                    .modifier(MarkedSettingsRow(on: focused && current == .follow))
                    if let fixed = choice.fixed {
                        themeRow(.always, title: "Theme", detail: "Every theme, light and dark.", selected: fixed)
                    } else {
                        themeRow(.light, title: "Light", detail: "While macOS is in light mode.", selected: choice.light)
                        themeRow(.dark, title: "Dark", detail: "While macOS is in dark mode.", selected: choice.dark)
                    }
                }
                SettingsSection("Text") {
                    SettingsRow(title: "Text size", detail: "The conversations in the list and the mail you read. ⌘+ and ⌘- zoom the open conversation until you quit.") {
                        Picker("Text size", selection: Binding(get: { store.textSize }, set: { store.textSize = $0 })) {
                            ForEach(ReadingSize.allCases) { Text($0.name).tag($0) }
                        }
                        .settingsMenu()
                        .accessibilityIdentifier("text-size")
                    }
                    .modifier(MarkedSettingsRow(on: focused && current == .textSize))
                }
                HStack(spacing: 16) {
                    HStack(spacing: 5) { KeyCap(key: "↑"); KeyCap(key: "↓"); Text("choose a row") }
                    HStack(spacing: 5) { KeyCap(key: "←"); KeyCap(key: "→"); Text("change it") }
                }
                .font(.system(size: Theme.small))
                .foregroundStyle(Color(Theme.text3))
                .padding(.horizontal, 4)
                .opacity(focused ? 1 : 0)
            }
            .focusable()
            .focused(focus, equals: .page)
            .focusEffectDisabled()
            .onKeyPress(keys: [.upArrow, .downArrow, .leftArrow, .rightArrow]) { press in
                switch press.key {
                case .upArrow: move(-1)
                case .downArrow: move(1)
                case .leftArrow: change(-1)
                default: change(1)
                }
                return .handled
            }
        }
    }

    private func themes(_ row: Row) -> [ThemePalette] {
        switch row {
        case .light: ThemePalette.pickerOrder.filter { $0.mode == .light }
        case .dark: ThemePalette.pickerOrder.filter { $0.mode == .dark }
        case .always, .follow, .textSize: ThemePalette.pickerOrder
        }
    }

    private func themeRow(_ row: Row, title: String, detail: String, selected: ThemePalette) -> some View {
        SettingsRow(title: title, detail: detail) {
            Picker(title, selection: Binding(get: { selected.id }, set: { id in ThemePalette.named(id).map { choose($0, in: row) } })) {
                if row == .always {
                    Section("Dark") { themeOptions(.dark) }
                    Section("Light") { themeOptions(.light) }
                } else {
                    themeOptions(row)
                }
            }
            .settingsMenu()
        }
        .modifier(MarkedSettingsRow(on: focused && current == row))
    }

    private func themeOptions(_ row: Row) -> some View {
        ForEach(themes(row)) { theme in
            Label { Text(theme.name) } icon: { Image(nsImage: theme.menuPreview).renderingMode(.original) }
                .tag(theme.id)
        }
    }

    private func choose(_ theme: ThemePalette, in row: Row) {
        store.update { row == .always ? $0.showAlways(theme) : $0.set(theme) }
    }

    /// "Always use one theme" starts from the theme on screen, so nothing changes until another is chosen.
    private func follow(_ macOS: Bool) {
        let shown = store.shown
        store.update { macOS ? $0.matchMacOS() : $0.showAlways(shown) }
    }

    private func move(_ step: Int) {
        let i = rows.firstIndex(of: current) ?? 0
        marked = rows[min(max(i + step, 0), rows.count - 1)]
    }

    private func change(_ step: Int) {
        if current == .follow { return follow(step < 0) }
        if current == .textSize {
            let sizes = ReadingSize.allCases
            let i = (sizes.firstIndex(of: store.textSize) ?? 1) + step
            if sizes.indices.contains(i) { store.textSize = sizes[i] }
            return
        }
        let selected = current == .always ? choice.fixed : current == .dark ? choice.dark : choice.light
        let list = themes(current)
        guard let i = list.firstIndex(where: { $0 == selected }) else { return }
        choose(list[min(max(i + step, 0), list.count - 1)], in: current)
    }
}

extension ThemePalette {
    fileprivate var menuPreview: NSImage {
        let preview = inboxPreview
        return NSImage(size: NSSize(width: 36, height: 18), flipped: false) { bounds in
            preview.draw(in: bounds.divided(atDistance: 30, from: .minXEdge).slice)
            return true
        }
    }

    var inboxPreview: NSImage {
        let t = tokens
        return NSImage(size: NSSize(width: 44, height: 26), flipped: true) { bounds in
            func block(_ color: UInt32, _ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat, radius: CGFloat = 0.5) {
                NSColor(hex: color).setFill()
                NSBezierPath(roundedRect: NSRect(x: x, y: y, width: w, height: h), xRadius: radius, yRadius: radius).fill()
            }

            let edge = NSBezierPath(roundedRect: bounds.insetBy(dx: 0.5, dy: 0.5), xRadius: 4, yRadius: 4)
            edge.addClip()
            block(t.bg, 0, 0, 44, 26)
            block(t.side, 0, 0, 10, 26)
            block(t.accent, 2, 4, 6, 3, radius: 1.5)
            for y: CGFloat in [10, 13, 16] { block(t.text3, 3, y, 4, 1) }
            block(t.filled(t.bg), 11, 9, 32, 8, radius: 2)
            block(t.accent, 11, 10, 1.5, 6)
            for y: CGFloat in [4, 11, 19] {
                block(t.text, 16, y, y == 11 ? 14 : 10, 1.5)
                block(t.text3, 16, y + 3, y == 19 ? 18 : 22, 1)
            }
            block(t.accent, 13, 4, 2, 2, radius: 1)
            block(t.star, 37, 11, 2, 2, radius: 1)
            NSColor(hex: t.text, alpha: 0.18).setStroke()
            edge.stroke()
            return true
        }
    }
}

/// The row the arrow keys change: filled, with the accent marker the palette uses.
struct MarkedSettingsRow: ViewModifier {
    let on: Bool

    func body(content: Content) -> some View {
        // Inset, so the fill stays clear of the card's edge and its dividers.
        content.background { Color.clear.selectedRow(on, radius: Theme.radiusControl).padding(3) }
    }
}
