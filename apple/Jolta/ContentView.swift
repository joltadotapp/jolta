@preconcurrency import JoltaFFI
import SwiftUI

struct ContentView: View {
    let model: AppModel
    @AppStorage(AppModel.key("ListWidth")) private var listWidth = Double(Theme.listWidth)
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        GeometryReader { geo in
            let columns = MailColumns(width: geo.size.width, sidebar: !model.sidebarCollapsed, panel: model.showsDayPanel, listWidth: listWidth)
            let calendarFits = CalendarModeView.sidebarFits(model, width: geo.size.width)
            let fits = model.mode == .calendar ? calendarFits : columns.sidebarFits
            let sidebar = model.mode == .calendar ? calendarFits && !model.sidebarCollapsed : columns.sidebar
            ZStack(alignment: .topLeading) {
                if model.mode == .calendar {
                    CalendarModeView(model: model, showsSidebar: sidebar)
                } else {
                    mail(columns)
                }
                // Over the list and reader; the list stays underneath for the keys.
                if model.isInboxZero, model.mode == .mail {
                    let side: CGFloat = columns.sidebar ? Theme.sidebarWidth : 0
                    InboxZero(compose: { model.startCompose() })
                        // The scene covers the list, and with it the list's toast.
                        .overlay(alignment: .bottom) { ToastLayer(model: model) }
                        .frame(width: geo.size.width - side - (columns.panel ? MailColumns.panel : 0), height: geo.size.height)
                        .padding(.leading, side)
                        .transition(.opacity)
                }
                // The sidebar holds the mode switcher; without it, it sits beside the window buttons.
                if !sidebar {
                    ModeSwitcher(model: model).padding(.top, 5).padding(.leading, ModeSwitcher.besideWindowButtons)
                }
            }
            .frame(width: geo.size.width, height: geo.size.height, alignment: .topLeading)
            .onChange(of: columns.single, initial: true) { _, single in model.singleColumn = single }
            .onChange(of: fits, initial: true) { _, fits in model.sidebarFits = fits }
        }
        .sheet(isPresented: Binding(get: { model.showsCalendarIntro }, set: { if !$0 { model.finishCalendarIntro() } })) {
            CalendarIntroSheet(model: model)
        }
        .sheet(item: Binding(get: { model.awaySheet }, set: { model.awaySheet = $0 })) { request in
            AwaySheet(model: model, request: request) { model.awaySheet = nil }
        }
        .sheet(item: Binding(get: { model.focusSheet }, set: { model.focusSheet = $0 })) { _ in
            FocusSheet(model: model) { model.focusSheet = nil }
        }
        .sheet(isPresented: Binding(get: { model.addingIMAP }, set: { model.addingIMAP = $0 })) {
            AddIMAPAccount(model: model) { added in
                model.addingIMAP = false
                if let added { model.notify("Added \(added.address). Jolta is syncing it now.") }
            }
        }
        .animation(Theme.motion(.easeInOut(duration: 0.4)), value: model.isInboxZero)
        .onChange(of: model.settingsRequest, initial: true) { _, page in
            // The settings window takes the request and switches to the page.
            if page != nil { openWindow(id: "settings") }
        }
        .background(Color(Theme.bg))
        .background(MainWindowReader())
        .confirmation(Binding(get: { model.confirmEmpty.map(emptyTrash) }, set: { if $0 == nil { model.confirmEmpty = nil } }))
        .foregroundStyle(Color(Theme.text))
        .font(.system(size: 13))
        .ignoresSafeArea()
        // Each overlay animates inside its own stack, so what a command
        // changes in the window behind doesn't move with the panel.
        .overlay {
            let presented = model.palette != nil || model.showsHelp || model.findTime != nil
            ZStack {
                if presented {
                    Color.black.opacity(model.palette == .themes ? 0 : 0.35)
                        .contentShape(Rectangle())
                        .ignoresSafeArea()
                        .onTapGesture {
                            model.palette = nil
                            model.showsHelp = false
                            model.findTime = nil
                            model.returnKeyboard()
                        }
                        .transition(.opacity)
                }
            }
            .animation(Theme.quick, value: presented)
        }
        .overlay {
            ZStack {
                if let request = model.findTime {
                    FindTimePanel(model: model, request: request).id(request).transition(.panel())
                }
            }
            .animation(Theme.quick, value: model.findTime)
        }
        .overlay(alignment: .top) {
            ZStack(alignment: .top) {
                if let mode = model.palette, mode == .quickEvent || mode == .goToDate {
                    QuickCreateView(model: model, mode: mode)
                        .id(mode)
                        .padding(.top, 110)
                        .transition(.panel())
                } else if model.palette == .themes {
                    let leading = model.sidebarFits && !model.sidebarCollapsed
                    PaletteView(model: model, mode: .themes)
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: leading ? .leading : .trailing)
                        .padding(.horizontal, 12)
                        .padding(.vertical, 42)
                        .transition(.opacity)
                } else if let mode = model.palette {
                    PaletteView(model: model, mode: mode)
                        .id(mode)
                        .padding(.top, 110)
                        .transition(.panel())
                } else if model.showsHelp {
                    GeometryReader { geo in
                        HelpView(model: model, window: geo.size)
                            .frame(maxWidth: .infinity)
                            .padding(.top, HelpView.top(in: geo.size))
                    }
                    .transition(.panel())
                }
            }
            .animation(Theme.quick, value: model.palette)
            .animation(Theme.quick, value: model.showsHelp)
        }
    }
}

/// Which of mail's columns a window shows, and how wide. A window too
/// narrow for all of them loses the Today panel first, then the sidebar, and
/// under `singleBelow` shows one column: the list, or the reader over it.
struct MailColumns: Equatable {
    static let listMin: CGFloat = 380
    static let readerMin: CGFloat = 480
    static let readerMinBesidePanel: CGFloat = 360
    static let panel: CGFloat = 300
    /// The list's least beside the reader once the sidebar is gone too.
    static let tightListMin: CGFloat = 340
    static let singleBelow: CGFloat = 760

    let sidebar: Bool
    /// The sidebar would show if it weren't folded away by hand.
    let sidebarFits: Bool
    let panel: Bool
    let single: Bool
    let list: CGFloat
    let reader: CGFloat

    init(width: CGFloat, sidebar wantsSidebar: Bool, panel wantsPanel: Bool, listWidth: Double) {
        sidebarFits = width >= Theme.sidebarWidth + Self.listMin + Self.readerMin
        guard width >= Self.singleBelow else {
            (sidebar, panel, single, list, reader) = (false, false, true, width, width)
            return
        }
        let side = wantsSidebar && sidebarFits ? Theme.sidebarWidth : 0
        let panel = wantsPanel && width >= side + Self.listMin + Self.readerMinBesidePanel + Self.panel
        let rest = width - side - (panel ? Self.panel : 0)
        // The reader keeps its least, down to what the tightest list leaves it.
        let reader = panel ? Self.readerMinBesidePanel : min(Self.readerMin, rest - Self.tightListMin)
        list = min(max(CGFloat(listWidth), Self.listMin), rest - reader)
        self.reader = rest - list
        self.panel = panel
        sidebar = side > 0
        single = false
    }
}

/// The line between list and reader. Dragging it sets the list's width;
/// a double click goes back to the default. An AppKit view, so it gets the
/// clicks ahead of the message list's table underneath.
struct ColumnResizer: NSViewRepresentable {
    @Binding var width: Double
    /// The list's width on screen, which a narrow window makes less than
    /// the one stored: a drag starts from what the user sees.
    let shown: Double

    func makeNSView(context: Context) -> Handle { Handle() }

    func updateNSView(_ handle: Handle, context: Context) {
        handle.width = shown
        handle.onChange = { width = $0 }
    }

    final class Handle: NSView {
        var width = 0.0
        var onChange: (Double) -> Void = { _ in }
        private var start: (x: CGFloat, width: Double)? { didSet { needsDisplay = true } }
        private var hovering = false { didSet { if hovering != oldValue { needsDisplay = true } } }
        private var hoverArea: NSTrackingArea?

        override var mouseDownCanMoveWindow: Bool { false }

        override func resetCursorRects() {
            addCursorRect(bounds, cursor: .columnResize)
        }

        override func updateTrackingAreas() {
            super.updateTrackingAreas()
            if let hoverArea { removeTrackingArea(hoverArea) }
            let area = NSTrackingArea(rect: .zero, options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect], owner: self)
            addTrackingArea(area)
            hoverArea = area
        }

        override func mouseEntered(with event: NSEvent) { hovering = true }
        override func mouseExited(with event: NSEvent) { hovering = false }

        override func draw(_ dirtyRect: NSRect) {
            let held = hovering || start != nil
            (held ? Theme.text3 : Theme.line2).setFill()
            let line: CGFloat = held ? 3 : 1
            NSRect(x: bounds.midX - line / 2, y: 0, width: line, height: bounds.height).fill()
        }

        override func mouseDown(with event: NSEvent) {
            if event.clickCount == 2 {
                onChange(Double(Theme.listWidth))
            } else {
                start = (event.locationInWindow.x, width)
            }
        }

        override func mouseDragged(with event: NSEvent) {
            guard let start else { return }
            onChange(min(max(start.width + event.locationInWindow.x - start.x, MailColumns.listMin), 900))
        }

        override func mouseUp(with event: NSEvent) {
            start = nil
        }
    }
}

extension ContentView {
    private func mail(_ columns: MailColumns) -> some View {
        let inset: CGFloat = columns.sidebar ? 0 : ModeSwitcher.headerInset
        // In one column the list and the reader lie side by side, each as
        // wide as the window, and the pair slides: the list stays in the
        // window for the keys while the reader is over it.
        let readerOver = columns.single && (model.readerUp || model.writing)
        return HStack(spacing: 0) {
            if columns.sidebar {
                Sidebar(model: model)
                    .frame(width: Theme.sidebarWidth)
                    .background(Color(Theme.side))
                    .overlay(alignment: .trailing) { Rectangle().fill(Color(Theme.line2)).frame(width: 1) }
                    .transition(.move(edge: .leading))
            }
            if model.needsAccount {
                Welcome(model: model)
            } else {
                HStack(spacing: 0) {
                    ListColumn(model: model, width: columns.list)
                        .frame(width: columns.list)
                        .overlay(alignment: .trailing) {
                            if !columns.single { ColumnResizer(width: $listWidth, shown: columns.list).frame(width: 9).offset(x: 4) }
                        }
                        .zIndex(1)
                        .environment(\.headerInset, inset)
                        .allowsHitTesting(!readerOver)
                        .accessibilityHidden(readerOver)
                    ReaderColumn(model: model)
                        .frame(width: columns.reader)
                        .background(Color(Theme.reader))
                        // The list's toast is out of the window with the list.
                        .overlay(alignment: .bottom) {
                            if readerOver { ToastLayer(model: model).padding(.bottom, model.writing ? ComposeView.actionBarHeight : 0) }
                        }
                        .environment(\.headerInset, columns.single ? inset : 0)
                        .allowsHitTesting(!columns.single || readerOver)
                        .accessibilityHidden(columns.single && !readerOver)
                }
                .offset(x: readerOver ? -columns.list : 0)
                .frame(width: columns.single ? columns.list : columns.list + columns.reader, alignment: .leading)
                .clipped()
                .animation(Theme.settle, value: readerOver)
                if columns.panel {
                    DayPanel(model: model)
                        .frame(width: MailColumns.panel)
                        .transition(.move(edge: .trailing))
                }
            }
        }
        .animation(Theme.settle, value: model.showsDayPanel)
    }

    private func emptyTrash(_ list: ListSource) -> Confirmation {
        let accounts = model.trashFolders(list).compactMap { box in model.accounts.first { $0.id == box.accountId }?.title }
        return Confirmation(
            title: "Empty Trash?",
            message: "Everything in Trash in \(ListFormatter.localizedString(byJoining: accounts)) is deleted for good, on this Mac and on the server. You can't undo this.",
            action: "Empty Trash") { [model] in model.emptyTrash(list) }
    }
}

// MARK: - Sidebar

struct Sidebar: View {
    let model: AppModel
    @AppStorage(AppModel.key("AccountsCollapsed")) private var accountsCollapsed = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            // The window buttons sit here; the list scrolls below them, not under them.
            TitleBarArea().frame(height: 44)
                .overlay(alignment: .topLeading) { ModeSwitcher(model: model).padding(.top, 5).padding(.leading, ModeSwitcher.leading) }
            ScrollView {
                VStack(alignment: .leading, spacing: 1) {
                    NavRow(icon: "tray", title: "Inbox", count: model.unreadCount("in:inbox"),
                           selected: model.source == .unifiedInbox) { model.source = .unifiedInbox }
                        .contextMenu { ListActions(model: model, list: .unifiedInbox) }
                    NavRow(icon: "star", title: "Starred", count: 0,
                           selected: model.source == .starred) { model.source = .starred }
                    if !model.roles.isEmpty {
                        GroupLabel("Mailboxes")
                        ForEach(model.roles, id: \.self) { role in
                            NavRow(icon: Self.icon(role), title: role.capitalized,
                                   count: role == "drafts" ? 0 : model.unreadCount("in:\(role)"),
                                   selected: model.source == .role(role)) { model.source = .role(role) }
                                .contextMenu { ListActions(model: model, list: .role(role)) }
                        }
                    }
                    if !model.scheduled.isEmpty {
                        GroupLabel("Scheduled")
                        ForEach(model.scheduled, id: \.token) { s in
                            NavRow(icon: nil, title: s.subject.isEmpty ? "(no subject)" : s.subject, count: 0, selected: false,
                                   time: Self.wake(s.sendAt)) { model.editScheduled(s) }
                                .help("Jolta sends it then if it's running, otherwise as soon as it opens. Click to edit it.")
                        }
                    }
                    if !model.snoozed.isEmpty {
                        GroupLabel("Next to wake")
                        ForEach(model.snoozed.prefix(5), id: \.threadId) { s in
                            NavRow(icon: nil, title: s.subject, count: 0,
                                   selected: model.source == .role("snoozed") && model.selectedThreadID == s.threadId,
                                   time: Self.wake(s.wakeAt)) {
                                model.source = .role("snoozed")
                                model.open(threadID: s.threadId)
                            }
                        }
                    }
                    if !model.accounts.isEmpty {
                        GroupLabel("Accounts", collapsed: $accountsCollapsed,
                                   count: model.accounts.flatMap(\.mailboxes).filter { !$0.hidden && ($0.role == nil || $0.role == "inbox") }
                                       .reduce(0) { $0 + Int($1.unread) })
                    }
                    if !model.accounts.isEmpty, !accountsCollapsed {
                        ForEach(model.accounts) { section in
                            let folders = section.mailboxes.filter { $0.role == nil || $0.role == "inbox" }
                            let hidden = folders.filter(\.hidden)
                            AccountHeader(title: section.title, provider: section.account.provider,
                                          syncing: model.syncing.contains(section.id))
                                .contextMenu {
                                    if hidden.isEmpty {
                                        Text("No hidden folders")
                                    } else {
                                        Menu("Show Hidden Folder") {
                                            ForEach(hidden, id: \.id) { box in
                                                Button(box.name) { model.setHidden(box, false) }
                                            }
                                        }
                                    }
                                }
                            ForEach(folders.filter { !$0.hidden }, id: \.id) { box in
                                NavRow(icon: nil, title: box.name, count: Int(box.unread),
                                       selected: model.source == .mailbox(id: box.id, name: box.name), indent: 26) {
                                    model.source = .mailbox(id: box.id, name: box.name)
                                }
                                .accessibilityIdentifier("mailbox-\(section.account.address)/\(box.name)")
                                .contextMenu {
                                    ListActions(model: model, list: .mailbox(id: box.id, name: box.name))
                                    if box.role != "inbox" {
                                        Divider()
                                        Button("Hide Folder") { model.setHidden(box, true) }
                                    }
                                }
                            }
                        }
                    }
                }
                .padding(.horizontal, 10)
                .padding(.top, 8)
                .padding(.bottom, 12)
            }
            .scrollIndicators(.never)
            SyncFooter(model: model)
        }
    }

    private static let wakeTime: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm"
        return f
    }()

    private static let wakeDay: DateFormatter = {
        let f = DateFormatter()
        f.setLocalizedDateFormatFromTemplate("EEE HH:mm")
        return f
    }()

    /// `14:00` today, `Fri 08` this week, `3 Nov` later.
    static func wake(_ unix: Int64) -> String {
        let date = Date(timeIntervalSince1970: TimeInterval(unix))
        if Calendar.current.isDateInToday(date) { return wakeTime.string(from: date) }
        if date.timeIntervalSinceNow < 6 * 86_400 { return wakeDay.string(from: date) }
        return Theme.shortDate(unix)
    }

    static func icon(_ role: String) -> String {
        switch role {
        case "snoozed": "clock"
        case "inbox": "tray"
        case "drafts": "pencil"
        case "sent": "paperplane"
        case "archive": "archivebox"
        case "spam": "xmark.bin"
        case "trash": "trash"
        default: "folder"
        }
    }
}

struct GroupLabel: View {
    let title: String
    /// A group that folds away by clicking its label.
    var collapsed: Binding<Bool>?
    /// Unread mail inside the group, shown while it is folded away.
    var count = 0
    @State private var hovering = false

    init(_ title: String, collapsed: Binding<Bool>? = nil, count: Int = 0) {
        self.title = title
        self.collapsed = collapsed
        self.count = count
    }

    var body: some View {
        if let collapsed {
            Button { withAnimation(Theme.quick) { collapsed.wrappedValue.toggle() } } label: {
                HStack(spacing: 5) {
                    label
                    // Shown on hover, as in Finder, and always while folded so the hidden rows are findable.
                    Image(systemName: "chevron.right")
                        .font(.system(size: 8.5, weight: .bold))
                        .rotationEffect(.degrees(collapsed.wrappedValue ? 0 : 90))
                        .opacity(hovering || collapsed.wrappedValue ? 1 : 0)
                    Spacer()
                    if collapsed.wrappedValue, count > 0 {
                        Text("\(count)").font(.system(size: 11).monospacedDigit())
                    }
                }
                .foregroundStyle(Color(Theme.text3))
                .padding(.horizontal, 10)
                .padding(.top, 18)
                .padding(.bottom, 6)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .onHover { hovering = $0 }
            .help(collapsed.wrappedValue ? "Show \(title.lowercased())" : "Hide \(title.lowercased())")
        } else {
            label
                .foregroundStyle(Color(Theme.text3))
                .padding(.horizontal, 10)
                .padding(.top, 18)
                .padding(.bottom, 6)
        }
    }

    private var label: some View {
        Text(title).font(.system(size: 11, weight: .semibold))
    }
}

struct NavRow: View {
    let icon: String?
    let title: String
    let count: Int
    let selected: Bool
    /// The keyboard is on the selected row, which then shows the caret.
    var marked = false
    var indent: CGFloat = 0
    /// When a scheduled or snoozed row is due, in place of an icon.
    var time: String?
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 10) {
                if let time {
                    Text(time)
                        .font(.system(size: Theme.caption, design: .monospaced))
                        .foregroundStyle(Color(Theme.text3))
                        .frame(width: 74, alignment: .leading)
                }
                if let icon {
                    Image(systemName: icon)
                        .font(.system(size: 13))
                        .frame(width: 16)
                        .foregroundStyle(Color(selected ? Theme.text : Theme.text3))
                }
                // A name cut short shows in full under the pointer. A scheduled
                // or snoozed row keeps its own tooltip.
                ViewThatFits(in: .horizontal) {
                    Text(title).fixedSize()
                    if time == nil { Text(title).lineLimit(1).help(title) } else { Text(title).lineLimit(1) }
                }
                .fontWeight(selected ? .medium : .regular)
                .foregroundStyle(Color(selected ? Theme.text : Theme.text2))
                Spacer(minLength: 4)
                if count > 0 {
                    Text("\(count)")
                        .font(.system(size: 12).monospacedDigit())
                        .foregroundStyle(Color(Theme.text3))
                }
            }
            .padding(.leading, 10 + indent)
            .padding(.trailing, 10)
            .frame(height: 28)
            .contentShape(Rectangle())
            // The mail sidebar's selection is not where the keyboard is, so no caret.
            .selectedRow(selected, marked: marked, hovering: hovering)
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

struct AccountHeader: View {
    let title: String
    let provider: String
    let syncing: Bool

    var body: some View {
        // The address names the account; a long one keeps its domain, which
        // tells one person's accounts apart, and the provider steps aside.
        ViewThatFits(in: .horizontal) {
            row(showsProvider: true)
            row(showsProvider: false)
        }
        .padding(.horizontal, 10)
        .frame(height: 28)
        .help("\(title), \(provider)")
    }

    private func row(showsProvider: Bool) -> some View {
        HStack(spacing: 8) {
            Text(title).fontWeight(.medium).lineLimit(1).truncationMode(.middle)
                .fixedSize(horizontal: showsProvider, vertical: false)
            Spacer(minLength: 4)
            if syncing {
                ProgressView().controlSize(.mini)
            }
            if showsProvider {
                Text(provider).font(.system(size: 11)).foregroundStyle(Color(Theme.text3)).fixedSize()
            }
        }
    }
}

struct SyncFooter: View {
    let model: AppModel

    private var status: String {
        if model.waitingForEngine { return "Another program is syncing. Jolta takes over when it stops." }
        if !model.syncing.isEmpty { return "Syncing…" }
        if let date = model.lastSynced { return "All accounts synced, \(date.formatted(date: .omitted, time: .shortened))" }
        return model.accounts.isEmpty ? "No accounts yet" : "Up to date"
    }

    /// What went wrong: a line that names it, the reason, and everything in
    /// full for the tooltip.
    private var problem: (title: String, reason: String, full: String, color: NSColor)? {
        let name = { (id: Int64) in model.accounts.first { $0.account.id == id }?.account.address ?? "An account" }
        let failures = model.syncErrors.sorted { $0.key < $1.key }
        if let first = failures.first {
            let more = failures.count > 1 ? " (and \(failures.count - 1) more)" : ""
            return ("\(name(first.key)) can't sync", first.value + more,
                    failures.map { "\(name($0.key)): \($0.value)" }.joined(separator: "\n"), Theme.warningText)
        }
        if let error = model.lastError { return ("Jolta couldn't read its data", error, error, Theme.dangerText) }
        return nil
    }

    var body: some View {
        Group {
            if let problem {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 8) {
                        Circle().fill(Color(problem.color)).frame(width: 6, height: 6)
                        Text(problem.title).foregroundStyle(Color(Theme.text2)).lineLimit(1).truncationMode(.middle)
                    }
                    HStack(spacing: 8) {
                        Text(problem.reason).lineLimit(1).padding(.leading, 14)
                        Spacer(minLength: 0)
                        // Another account's long sync doesn't hold up a retry of a failing one.
                        KitButton(title: "Sync Now", size: .small) { model.core.syncNow() }
                            .disabled(model.syncErrors.keys.allSatisfy(model.syncing.contains))
                    }
                }
                .help(problem.full)
            } else {
                HStack(spacing: 8) {
                    Circle().fill(Color(Theme.text2)).frame(width: 6, height: 6)
                    Text(status).lineLimit(2)
                }
                .help(model.waitingForEngine ? "Another program, such as jolta watch, is syncing this data folder. Jolta takes over when it stops." : "")
            }
        }
        .font(.system(size: Theme.small))
        .foregroundStyle(Color(Theme.text3))
        .padding(.horizontal, 20)
        .padding(.vertical, 12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .overlay(alignment: .top) { Rectangle().fill(Color(Theme.line2)).frame(height: 1).padding(.horizontal, 10) }
    }
}

/// What a folder's context menu offers for the whole list.
struct ListActions: View {
    let model: AppModel
    let list: ListSource

    var body: some View {
        Button("Mark All as Read") { model.markAllRead(list) }
        if !model.trashFolders(list).isEmpty {
            Button("Empty Trash…") { model.confirmEmpty = list }
        }
    }
}

// MARK: - List column

struct ListColumn: View {
    @Bindable var model: AppModel
    let width: CGFloat
    @Environment(\.headerInset) private var headerInset

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Text(model.search.isEmpty ? model.source.title : "Search")
                    .font(.system(size: 15, weight: .semibold))
                    .tracking(-0.15)
                    .lineLimit(1)
                    .layoutPriority(1)
                let unread = model.unreadCount(model.query)
                // A narrow list drops the unread count rather than wrap it.
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 0) {
                        if unread > 0 {
                            Text("\(unread) unread").font(.system(size: 12)).foregroundStyle(Color(Theme.text3)).fixedSize()
                        }
                        Spacer(minLength: 0)
                    }
                    Spacer(minLength: 0)
                }
                // Beside the window buttons a narrow list has no room for it.
                if width - max(Theme.gutter, headerInset) >= 300 { SortMenu(model: model) }
                SearchField(model: model)
            }
            .padding(.leading, max(Theme.gutter, headerInset))
            .padding(.trailing, 20)
            .frame(height: Theme.headerHeight)
            .background(TitleBarArea())
            if model.showsSections {
                SectionBar(model: model)
            } else if model.showsSearchScope {
                SearchScopeBar(model: model)
            }
            ForEach(model.away, id: \.accountId) { AwayStrip(info: $0, model: model) }
            MessageList(model: model)
                .overlay {
                    if model.listCount == 0 { EmptyList(model: model) }
                }
                .overlay(alignment: .bottom) { ToastLayer(model: model) }
            KeyFooter()
        }
    }
}

/// During a search: all mail or only the open folder, as tabs where the
/// inbox shows its sections.
struct SearchScopeBar: View {
    @Bindable var model: AppModel

    var body: some View {
        let search = model.search.trimmingCharacters(in: .whitespaces)
        TabStrip(hint: "switch", scrolls: false) {
            SectionTab(name: "All mail", unread: model.unreadCount(searchWithin(list: "", search: search)),
                       selected: model.searchScope == .allMail) { model.searchScope = .allMail }
                .fixedSize()
                .accessibilityIdentifier("search-scope-all")
            SectionTab(name: model.source.title, unread: model.unreadCount(searchWithin(list: model.source.query, search: search)),
                       selected: model.searchScope == .list) { model.searchScope = .list }
                .accessibilityIdentifier("search-scope-list")
        }
    }
}

struct SectionBar: View {
    @Bindable var model: AppModel

    var body: some View {
        let tabs: [SectionInfo?] = [nil] + model.sections.map { Optional($0) }
        TabStrip(hint: "next") { self.tabs(tabs) }
    }

    private func tabs(_ tabs: [SectionInfo?]) -> some View {
        ForEach(tabs, id: \.?.id) { c in
            SectionTab(name: c?.name ?? "Everything", unread: model.unreadCount(["in:inbox", c?.query ?? ""].joined(separator: " ")),
                       selected: model.section?.id == c?.id) { model.section = c }
        }
    }
}

/// A row of tabs under the list header, with the key that moves between them.
private struct TabStrip<Tabs: View>: View {
    let hint: String
    /// Tabs that outgrow a narrow list scroll sideways; otherwise their
    /// names shorten with an ellipsis.
    var scrolls = true
    @ViewBuilder let tabs: Tabs

    var body: some View {
        HStack(spacing: 0) {
            if scrolls {
                ScrollView(.horizontal) {
                    HStack(spacing: 0) { tabs }
                }
                .scrollIndicators(.never)
                .scrollBounceBehavior(.basedOnSize)
            } else {
                HStack(spacing: 0) { tabs }
                    .layoutPriority(1)
                Spacer(minLength: 0)
            }
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 5) {
                    KeyCap(key: "⇥")
                    Text(hint).font(.system(size: Theme.small)).foregroundStyle(Color(Theme.text3))
                }
                .fixedSize()
                .padding(.leading, 8)
                Color.clear.frame(width: 0, height: 0)
            }
            .padding(.bottom, 8)
            .padding(.trailing, 9)
        }
        .font(.system(size: Theme.body))
        // A tab's words sit 9 points inside it.
        .padding(.leading, Theme.gutter - 9)
        .padding(.trailing, 11)
        .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
    }
}

private struct SectionTab: View {
    let name: String
    let unread: Int
    let selected: Bool
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 5) {
                Text(name)
                    .lineLimit(1)
                    .fontWeight(selected ? .medium : .regular)
                    .foregroundStyle(Color(selected ? Theme.text : hovering ? Theme.text2 : Theme.text3))
                if unread > 0 {
                    Text("\(unread)").font(.system(size: Theme.small).monospacedDigit()).foregroundStyle(Color(Theme.text3))
                }
            }
            .padding(.top, 6)
            .padding(.bottom, 8)
            .overlay(alignment: .bottom) {
                Rectangle().fill(Color(selected ? Theme.text2 : .clear)).frame(height: 1.5)
            }
            // The whole tab is the target, not just the letters.
            .padding(.horizontal, 9)
            .background {
                // Clear of the line that marks the selected tab.
                RoundedRectangle(cornerRadius: Theme.radiusControl).fill(Color(hovering && !selected ? Theme.hover : .clear))
                    .padding(.horizontal, 2)
                    .padding(.top, 2)
                    .padding(.bottom, 5)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

/// What an empty list means: nothing there, nothing found, or not
/// downloaded yet (a first sync works through folders one at a time).
struct EmptyList: View {
    let model: AppModel

    var body: some View {
        let pending = model.unsyncedSource
        VStack(spacing: 8) {
            if !pending.isEmpty {
                ProgressView().controlSize(.small)
                Text("Downloading \(model.source.title)…").foregroundStyle(Color(Theme.text2))
                Text(model.syncing.isEmpty
                     ? "Jolta hasn't downloaded this folder yet. It starts on the next sync."
                     : "Jolta is downloading this folder next. Mail shows up here as it arrives.")
                    .font(.system(size: 12))
                    .foregroundStyle(Color(Theme.text3))
                    .multilineTextAlignment(.center)
                    .frame(maxWidth: 260)
            } else {
                Text(model.search.isEmpty ? "No conversations" : "No matches for “\(model.search)”")
                    .foregroundStyle(Color(Theme.text3))
                if model.searchLooksLikeRequest {
                    Text("Press ⌘J in the search field to search with AI.")
                        .font(.system(size: 12))
                        .foregroundStyle(Color(Theme.text3))
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .allowsHitTesting(false)
    }
}

/// Date, sender or subject; choosing the current key again flips its direction.
struct SortMenu: View {
    @Bindable var model: AppModel
    @State private var hovering = false

    var body: some View {
        let sort = model.sort
        Menu {
            ForEach([SortKey.date, .sender, .subject], id: \.self) { key in
                Toggle(Self.name(key), isOn: Binding(
                    get: { sort.key == key },
                    set: { _ in model.sort = ListSort(key: key, reversed: sort.key == key && !sort.reversed) }))
            }
            Divider()
            Picker("Direction", selection: Binding(get: { sort.reversed }, set: { model.sort = ListSort(key: sort.key, reversed: $0) })) {
                Text(sort.key == .date ? "Newest First" : "A to Z").tag(false)
                Text(sort.key == .date ? "Oldest First" : "Z to A").tag(true)
            }
            .pickerStyle(.inline)
            .labelsHidden()
        } label: {
            HStack(spacing: 4) {
                Text(Self.name(sort.key))
                Image(systemName: sort.reversed ? "arrow.up" : "arrow.down").font(.system(size: 9.5, weight: .semibold))
            }
            .font(.system(size: 12))
            .foregroundStyle(Color(Theme.text3))
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
        .fixedSize()
        // The tint reaches 6 points past the words without moving them.
        .padding(.horizontal, 6)
        .frame(height: Theme.controlSmall)
        .background(RoundedRectangle(cornerRadius: Theme.radiusControl).fill(Color(hovering ? Theme.hover : .clear)))
        .onHover { hovering = $0 }
        .padding(.horizontal, -6)
        .help("Sort conversations")
    }

    static func name(_ key: SortKey) -> String {
        switch key {
        case .date: "Date"
        case .sender: "Sender"
        case .subject: "Subject"
        }
    }
}

struct SearchField: View {
    @Bindable var model: AppModel
    @FocusState private var focused: Bool

    var body: some View {
        HStack(spacing: 7) {
            Image(systemName: "magnifyingglass").font(.system(size: Theme.small)).foregroundStyle(Color(Theme.text3))
            TextField("Search", text: $model.search)
                .textFieldStyle(.plain)
                .font(.system(size: 12))
                .focused($focused)
                .onSubmit { model.requestListFocus() }
                .onExitCommand {
                    model.search = ""
                    model.requestListFocus()
                }
            if model.aiSearching {
                ProgressView().controlSize(.mini).help("Searching with AI…")
            } else if focused && model.searchLooksLikeRequest {
                KeyCap(key: "⌘J").help("Search with AI")
            } else if !focused {
                KeyCap(key: "/")
            }
            if !model.search.isEmpty {
                Button { model.search = "" } label: {
                    Image(systemName: "xmark.circle.fill").font(.system(size: Theme.small)).foregroundStyle(Color(Theme.text3))
                        .frame(width: Theme.controlSmall, height: Theme.controlSmall).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .padding(.horizontal, -5)
                .help("Clear the search")
                .accessibilityLabel("Clear the search")
            }
        }
        .frame(minWidth: 114, idealWidth: 180, maxWidth: 180)
        .fieldBox(focused: focused)
        .onChange(of: model.focusSearchRequest) { focused = true }
        .onChange(of: focused) { _, now in model.searchFocused = now }
    }
}

/// The toast at the foot of whatever it is laid over, with its actions.
struct ToastLayer: View {
    let model: AppModel

    var body: some View {
        ZStack(alignment: .bottom) {
            if let toast = model.toast {
                ToastView(toast: toast, undo: { model.undo() }, review: { model.reviewDraft($0) }, release: { model.releaseHolds($0) })
                    .padding(.bottom, 14)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(Theme.settle, value: model.toast)
    }
}

struct ToastView: View {
    let toast: Toast
    let undo: () -> Void
    var review: (Int64) -> Void = { _ in }
    var release: (String) -> Void = { _ in }

    var body: some View {
        HStack(spacing: 12) {
            TimelineView(.periodic(from: .now, by: toast.until == nil ? 3600 : 0.5)) { context in
                Text(toast.text(at: context.date))
                    .lineLimit(toast.isLong ? 2 : 1)
                    .truncationMode(toast.isLong ? .tail : .middle)
                    .multilineTextAlignment(.leading)
                    .monospacedDigit()
            }
            .frame(maxWidth: 420)
            .help(toast.text(at: .now))
            if toast.undo != nil {
                Button(action: undo) {
                    HStack(spacing: 6) { Text("Undo"); KeyCap(key: "Z") }.frame(height: Theme.controlSmall).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel("Undo")
            }
            if let draft = toast.review {
                Button { review(draft) } label: { Text("Review").frame(height: Theme.controlSmall).contentShape(Rectangle()) }
                    .buttonStyle(.plain)
                    .fontWeight(.medium)
                    .accessibilityLabel("Review the draft")
            }
            if let set = toast.release {
                Button { release(set) } label: { Text("Release").frame(height: Theme.controlSmall).contentShape(Rectangle()) }
                    .buttonStyle(.plain)
                    .fontWeight(.medium)
                    .accessibilityLabel("Release these holds")
                    .help("Release these holds now")
                    .accessibilityIdentifier("toast-release")
            }
        }
        .font(.system(size: Theme.body))
        .foregroundStyle(Color(Theme.text))
        .fixedSize()
        .padding(.horizontal, 14)
        .padding(.vertical, toast.isLong ? 8 : 0)
        .frame(minHeight: 36)
        .menuPanel()
    }
}

struct KeyFooter: View {
    var body: some View {
        // A narrow list keeps the first hints and the palette's.
        ViewThatFits(in: .horizontal) {
            row(all: true)
            row(all: false)
        }
        .font(.system(size: Theme.small))
        .foregroundStyle(Color(Theme.text3))
        .padding(.leading, Theme.gutter)
        .padding(.trailing, 20)
        .frame(height: 34)
        .overlay(alignment: .top) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
    }

    private func row(all: Bool) -> some View {
        HStack(spacing: 14) {
            hint(["J", "K"], "move")
            hint(["E"], "archive")
            if all {
                hint(["R"], "reply")
                hint(["Z"], "undo")
            }
            Spacer(minLength: 0)
            HStack(spacing: 5) { KeyCap(key: "⌘K"); Text("commands") }.fixedSize()
        }
    }

    private func hint(_ keys: [String], _ label: String) -> some View {
        HStack(spacing: 5) {
            ForEach(keys, id: \.self) { KeyCap(key: $0) }
            Text(label)
        }
        .fixedSize()
    }
}

// MARK: - Reader column

/// A toolbar's action: an icon, its name and its key.
struct ActionButton: View {
    let icon: String
    let title: String
    let key: String
    var showsTitle = true
    var showsKey = true
    var iconTint: Color?
    let action: () -> Void

    var body: some View {
        KitButton(title: title, key: key, icon: icon, kind: .quiet, showsTitle: showsTitle, showsKey: showsKey, iconTint: iconTint, action: action)
            .help(showsKey ? title : "\(title) (\(key))")
            // Its key names it for UI tests, also when the hint is hidden.
            .accessibilityIdentifier(key)
    }
}

struct ReaderColumn: View {
    let model: AppModel
    @Environment(\.headerInset) private var headerInset

    /// `titles` names the triage buttons, `replyTitles` the reply ones, which
    /// lose their words first when the reader narrows.
    private func actions(titles: Bool, replyTitles: Bool) -> some View {
        HStack(spacing: 4) {
            ActionButton(icon: "archivebox", title: "Archive", key: "E", showsTitle: titles) { model.act(.archive, label: "Archived") }
            ActionButton(icon: "trash", title: "Trash", key: "#", showsTitle: titles) { model.act(.trash, label: "Moved to Trash") }
            // As U: what it does follows the conversation under the cursor.
            let unread = (model.cursorRow?.unreadCount ?? 0) > 0
            ActionButton(icon: unread ? "envelope.open" : "envelope.badge", title: unread ? "Read" : "Unread", key: "U", showsTitle: titles) {
                model.run(.toggleRead)
            }
            let starred = model.cursorRow?.flagged == true
            ActionButton(icon: starred ? "star.fill" : "star", title: starred ? "Unstar" : "Star", key: "S", showsTitle: titles,
                         iconTint: starred ? Color(Theme.star) : nil) { model.run(.star) }
            if !model.isMultiSelection {
                Rectangle().fill(Color(Theme.line)).frame(width: 1, height: 16).padding(.horizontal, 2)
                ActionButton(icon: model.defaultReply.icon, title: model.defaultReply.buttonTitle, key: "R", showsTitle: replyTitles) {
                    model.reply(model.defaultReply.mode)
                }
                ActionButton(icon: "arrowshape.turn.up.right", title: "Forward", key: "F", showsTitle: replyTitles) { model.reply(.forward) }
            }
        }
        .fixedSize()
    }

    private func bar(titles: Bool, replyTitles: Bool, position: Bool, jk: Bool) -> some View {
        HStack(spacing: 4) {
            if model.singleColumn {
                ActionButton(icon: "chevron.left", title: "Back to the List", key: "esc", showsTitle: false, showsKey: false) { _ = model.backToList() }
            }
            if model.openThread != nil || model.isMultiSelection {
                actions(titles: titles, replyTitles: replyTitles)
            }
            Spacer(minLength: 12)
            if position, model.cursor.count > 0, !model.isMultiSelection {
                Text("\(model.cursor.row + 1) of \(model.cursor.count)")
                    .font(.system(size: 12).monospacedDigit())
                    .foregroundStyle(Color(Theme.text3))
                    .fixedSize()
                    .padding(.trailing, 6)
            }
            // With nothing open, the reader's own hint says what J does.
            if jk, model.openThread != nil { HStack(spacing: 3) { KeyCap(key: "K"); KeyCap(key: "J") } }
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            if model.writing {
                ComposeView(model: model)
                    .id(model.composeSession)
                    .transition(.opacity)
            } else {
                toolbar
                content
                if model.composeAside { DraftBar(model: model) }
            }
        }
        .animation(Theme.quick, value: model.writing)
    }

    private var toolbar: some View {
        // A narrowing reader sheds, in turn, the reply buttons' words, the
        // position, the J K hint and the triage buttons' words.
        ViewThatFits(in: .horizontal) {
            bar(titles: true, replyTitles: true, position: true, jk: true)
            bar(titles: true, replyTitles: false, position: true, jk: true)
            bar(titles: true, replyTitles: false, position: false, jk: true)
            bar(titles: true, replyTitles: false, position: false, jk: false)
            bar(titles: false, replyTitles: false, position: true, jk: true)
            bar(titles: false, replyTitles: false, position: false, jk: false)
        }
        // A toolbar button's icon sits 7 points inside it.
        .padding(.leading, max(Theme.gutter - 7, headerInset))
        .padding(.trailing, 20)
        .frame(height: Theme.headerHeight)
        .background(TitleBarArea())
        .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
    }

    @ViewBuilder private var content: some View {
        if model.isMultiSelection {
            VStack(spacing: 6) {
                Text("\(model.selectedThreads.count) conversations selected")
                    .font(.system(size: 15, weight: .medium))
                    .foregroundStyle(Color(Theme.text2))
                Text("Archive, Trash, Unread, Star and VIP (!) act on all of them.")
                    .font(.system(size: 12))
                    .foregroundStyle(Color(Theme.text3))
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if let failure = model.openFailure {
            VStack(spacing: 8) {
                Text("Jolta couldn't open this conversation").font(.system(size: Theme.title, weight: .medium)).foregroundStyle(Color(Theme.text2))
                Text(failure.message)
                    .font(.system(size: Theme.small))
                    .foregroundStyle(Color(Theme.dangerText))
                    .multilineTextAlignment(.center)
                    .textSelection(.enabled)
                    .frame(maxWidth: 420)
                KitButton(title: "Retry") { model.open(threadID: failure.threadID) }
                    .padding(.top, 6)
                    .accessibilityIdentifier("reader-retry")
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if let thread = model.openThread {
            if let summary = model.summary, summary.threadID == thread.threadId {
                SummaryCard(summary: summary, label: model.ai.label) { model.openSettings(.ai) }
                    .animation(Theme.quick, value: summary.state)
            }
            ReaderView(thread: thread, model: model, onAttachment: model.openAttachment,
                       onSaveAll: { model.saveAttachments(message: $0) }, onUnsubscribe: model.unsubscribe)
        } else {
            // Rows but none open: at launch, or after the open one left by
            // itself. An empty list says so itself.
            VStack(spacing: 10) {
                if model.selectedThreadID != nil {
                    Text("Loading conversation…").foregroundStyle(Color(Theme.text3))
                } else if model.listCount > 0 {
                    Text("No conversation open").foregroundStyle(Color(Theme.text3))
                    HStack(spacing: 5) {
                        KeyCap(key: "J")
                        KeyCap(key: "↩")
                        Text("open the first one").font(.system(size: Theme.small)).foregroundStyle(Color(Theme.text3))
                    }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }
}

/// The message set aside, under the reader: C or Resume brings it back,
/// Esc in the list saves it to Drafts.
private struct DraftBar: View {
    let model: AppModel

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "square.and.pencil").foregroundStyle(Color(Theme.text3))
            Text(subject)
                .foregroundStyle(Color(Theme.text2))
                .lineLimit(1)
                .truncationMode(.tail)
            Spacer(minLength: 8)
            KitButton(title: "Discard", icon: "trash", kind: .quiet, size: .small, showsTitle: false) { model.discardCompose() }
                .help("Discard the message")
                .accessibilityIdentifier("draft-discard")
            KitButton(title: "Resume", key: "C", size: .small) { model.resumeCompose() }
                .accessibilityIdentifier("draft-resume")
        }
        .font(.system(size: Theme.body))
        .padding(.leading, Theme.gutter)
        .padding(.trailing, 14)
        .frame(height: 44)
        .background(Color(Theme.reader))
        .overlay(alignment: .top) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
        .transition(.move(edge: .bottom).combined(with: .opacity))
    }

    private var subject: String {
        let subject = model.compose?.subject.trimmingCharacters(in: .whitespaces) ?? ""
        return subject.isEmpty ? "New message" : subject
    }
}
