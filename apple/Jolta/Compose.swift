@preconcurrency import JoltaFFI
import SwiftUI
import UniformTypeIdentifiers

/// Writing a message, in place of the reader. ⌘↩ sends (after the undo
/// window), Esc sets it aside as a draft while other mail is read.
struct ComposeView: View {
    @Bindable var model: AppModel
    @State private var showCc = false
    /// Attachment sizes by path, read off the main thread: a file on a slow share must not stall typing.
    @State private var fileSizes: [String: String] = [:]
    @FocusState private var focus: Field?
    @State private var saveTask: Task<Void, Never>?
    /// Writing with AI (⌘J), while its bar is open.
    @State private var writer: AIWriter?

    enum Field { case to, cc, bcc, subject, body, ai }

    private var draft: Binding<ComposeData> {
        // A field that commits as the view closes must not reopen a discarded or sent message.
        Binding(get: { model.compose ?? ComposeData.blank }, set: {
            guard model.compose != nil else { return }
            if model.compose != $0 { model.composeError = nil }
            model.compose = $0
            scheduleSave()
        })
    }

    private var hasRecipient: Bool {
        let d = draft.wrappedValue
        return [d.to, d.cc, d.bcc].contains { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
    }

    /// Each account that can send, with its aliases.
    @State private var senders: [MailSender] = []
    @AppStorage(AppModel.key("showsFormatBar")) private var showsFormatBar = true
    @Environment(\.headerInset) private var headerInset

    /// Set aside, and once the draft is in Drafts, when it got there. The
    /// time goes first, then the key, as the pane narrows.
    private func headerTrail(showsSaved: Bool, showsKey: Bool) -> some View {
        HStack(spacing: 10) {
            if showsSaved, let saved = model.composeSavedAt {
                Text("Draft saved \(Date(timeIntervalSince1970: TimeInterval(saved)).formatted(date: .omitted, time: .shortened))")
                    .font(.system(size: 11.5))
                    .foregroundStyle(Color(Theme.text3))
                    .accessibilityIdentifier("compose-saved")
            }
            // Esc reaches it through onExitCommand, after the sheets and bars it closes first.
            KitButton(title: "Set aside", key: "esc", kind: .quiet, showsKey: showsKey) {
                // The AI bar doesn't come back with the message: the keyboard leaves it for the body.
                if focus == .ai { closeWriter() } else { writer?.stop(); writer = nil }
                model.setComposeAside()
            }
                .help("Set aside (Esc)")
        }
        .fixedSize()
    }

    static let actionBarHeight = Theme.control + 20

    /// Send and what goes with it, below the text. Send Later, Remind and
    /// Discard lose their words first, then Send its key, then the bar its
    /// room, to fit beside the Today panel.
    private func actionBar(titles: Bool, sendKey: Bool, tight: Bool = false) -> some View {
        HStack(spacing: tight ? 2 : 6) {
            KitButton(title: "Send", key: "⌘↩", kind: .primary, showsKey: sendKey) { model.sendCompose() }
                // ⌘Return is Find a time's Invite while its panel is up.
                .keyboardShortcut(model.findTime == nil ? KeyboardShortcut(.return, modifiers: .command) : nil)
                .disabled(!hasRecipient)
                .help(hasRecipient ? "Send (⌘↩)" : "Add a recipient to send")
            KitButton(title: "Send later", key: "⇧⌘L", icon: model.composeSchedule == nil ? "clock" : "clock.fill",
                      showsTitle: titles, showsKey: false) { model.palette = .sendLater }
                .keyboardShortcut("l", modifiers: [.command, .shift])
                .help("Send later (⇧⌘L)")
                .accessibilityIdentifier("⇧⌘L")
            KitButton(title: "Remind", key: "⇧⌘H", icon: model.composeReminder == nil ? "bell" : "bell.fill",
                      showsTitle: titles, showsKey: false) { model.palette = .remind }
                .keyboardShortcut("h", modifiers: [.command, .shift])
                .help("Remind me if no reply (⇧⌘H)")
                .accessibilityIdentifier("⇧⌘H")
            Rectangle().fill(Color(Theme.line)).frame(width: 1, height: 18).padding(.horizontal, 4)
            ActionButton(icon: "paperclip", title: "Attach", key: "⇧⌘A", showsTitle: false, showsKey: false) { attach() }
                .keyboardShortcut("a", modifiers: [.command, .shift])
            KitButton(title: "Insert inline image", icon: "photo", kind: .quiet, showsTitle: false) { insertInlineImage() }
                .help("Insert inline image")
                .accessibilityIdentifier("compose-inline-image")
            ActionButton(icon: "text.badge.plus", title: "Insert snippet", key: "⌘;", showsTitle: false, showsKey: false) { model.palette = .snippets }
                .keyboardShortcut(";", modifiers: .command)
            ActionButton(icon: "sparkles", title: "Write with AI", key: "⌘J", showsTitle: false, showsKey: false) { writeWithAI() }
                .keyboardShortcut("j", modifiers: .command)
            Spacer(minLength: tight ? 4 : 12)
            ActionButton(icon: "trash", title: "Discard", key: "⌘⌫", showsTitle: titles, showsKey: false) { model.discardCompose() }
                .keyboardShortcut(.delete, modifiers: .command)
        }
        .padding(.horizontal, tight ? 16 : Theme.gutter)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 12) {
                Text(draft.wrappedValue.subject.isEmpty ? "New message" : draft.wrappedValue.subject)
                    .font(.system(size: 13, weight: .semibold))
                    .lineLimit(1)
                Spacer(minLength: 0)
                ViewThatFits(in: .horizontal) {
                    headerTrail(showsSaved: true, showsKey: true)
                    headerTrail(showsSaved: true, showsKey: false)
                    headerTrail(showsSaved: false, showsKey: false)
                }
            }
            .padding(.leading, max(Theme.gutter, headerInset))
            .padding(.trailing, 16)
            .frame(height: Theme.headerHeight)
            .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }

            VStack(spacing: 0) {
                if senders.count > 1 {
                    FieldRow(label: "From") {
                        Picker("", selection: sender) {
                            SenderMenuItems(senders: senders)
                        }
                        .labelsHidden()
                        .accessibilityIdentifier("compose-from")
                        .pickerStyle(.menu)
                        .fixedSize()
                    }
                }
                FieldRow(label: "To") {
                    recipientField(draft.to, .to)
                    if !showCc {
                        Button { showCc = true; focus = .cc } label: {
                            Text("Cc Bcc").frame(height: Theme.controlSmall).contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .font(.system(size: 12))
                        .foregroundStyle(Color(Theme.text3))
                        .accessibilityLabel("Add Cc and Bcc")
                    }
                }
                .zIndex(focus == .to ? 1 : 0)
                if showCc {
                    FieldRow(label: "Cc") { recipientField(draft.cc, .cc) }
                        .zIndex(focus == .cc ? 1 : 0)
                    FieldRow(label: "Bcc") { recipientField(draft.bcc, .bcc) }
                        .zIndex(focus == .bcc ? 1 : 0)
                }
                FieldRow(label: "Subject") {
                    TextField("", text: draft.subject)
                        .accessibilityIdentifier("compose-subject")
                        .focused($focus, equals: .subject)
                        // The body is an AppKit text view, outside SwiftUI's focus order.
                        .onKeyPress(.tab) {
                            guard let body = RichTextView.messageBody else { return .ignored }
                            body.window?.makeFirstResponder(body)
                            return .handled
                        }
                    if !showsFormatBar {
                        Button { showsFormatBar = true } label: {
                            Text("Aa").frame(minWidth: Theme.controlSmall, minHeight: Theme.controlSmall).contentShape(Rectangle())
                        }
                            .buttonStyle(.plain)
                            .font(.system(size: 12))
                            .foregroundStyle(Color(Theme.text3))
                            .help("Show formatting  ⌥⌘T")
                            .accessibilityLabel("Show formatting")
                            .accessibilityIdentifier("format-show")
                    }
                }
                if let schedule = model.composeSchedule {
                    HStack(spacing: 8) {
                        Image(systemName: "clock").foregroundStyle(Color(Theme.text3))
                        Text("Scheduled for \(schedule.label). Esc keeps it scheduled.").foregroundStyle(Color(Theme.text2))
                        Button { model.composeSchedule = nil } label: {
                            Image(systemName: "xmark").font(.system(size: 9.5, weight: .semibold))
                                .frame(width: Theme.controlSmall, height: Theme.controlSmall).contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .foregroundStyle(Color(Theme.text3))
                        .padding(.leading, -7)
                        .help("Don't send it then; keep it as a draft")
                        .accessibilityLabel("Don't send it then")
                        Spacer()
                    }
                    .font(.system(size: Theme.body))
                    .frame(height: 34)
                    .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
                }
                if let reminder = model.composeReminder {
                    HStack(spacing: 8) {
                        Image(systemName: "bell").foregroundStyle(Color(Theme.text3))
                        Text("Back in your inbox on \(reminder.label) if nobody replies").foregroundStyle(Color(Theme.text2))
                        Button { model.composeReminder = nil } label: {
                            Image(systemName: "xmark").font(.system(size: 9.5, weight: .semibold))
                                .frame(width: Theme.controlSmall, height: Theme.controlSmall).contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .foregroundStyle(Color(Theme.text3))
                        .padding(.leading, -7)
                        .help("No reminder")
                        .accessibilityLabel("Remove the reminder")
                        Spacer()
                    }
                    .font(.system(size: Theme.body))
                    .frame(height: 34)
                    .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
                }
                ImageSizeBar(model: model, changed: scheduleSave)
            }
            .padding(.horizontal, Theme.gutter)
            .textFieldStyle(.plain)
            // Suggestions hang over the subject and the body.
            .zIndex(1)

            // Above the text, as the reader shows a received message's files.
            if !draft.wrappedValue.attachments.isEmpty {
                ScrollView(.horizontal) {
                    HStack(spacing: 8) {
                        ForEach(Array(draft.wrappedValue.attachments.enumerated()), id: \.offset) { i, file in
                            HStack(spacing: 9) {
                                FileIcon(core: model.core, name: file.name, mimeType: file.mimeType)
                                VStack(alignment: .leading, spacing: 0) {
                                    Text(file.name).font(.system(size: 12.5, weight: .medium)).lineLimit(1).frame(maxWidth: 220, alignment: .leading)
                                    if let size = fileSizes[file.path] {
                                        Text(size).font(.system(size: 11.5)).foregroundStyle(Color(Theme.text3))
                                    }
                                }
                                Button { model.compose?.attachments.remove(at: i); scheduleSave() } label: {
                                    Image(systemName: "xmark").font(.system(size: 10, weight: .semibold))
                                        .frame(width: Theme.controlSmall, height: Theme.controlSmall).contentShape(Rectangle())
                                }
                                .buttonStyle(.plain)
                                .foregroundStyle(Color(Theme.text3))
                                // The glyph stays where it was in the chip.
                                .padding(.horizontal, -7)
                                .help("Remove \(file.name)")
                                .accessibilityLabel("Remove \(file.name)")
                            }
                            .padding(.leading, 9)
                            .padding(.trailing, 12)
                            .frame(height: 40)
                            .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(Color(Theme.line2), lineWidth: 1))
                        }
                    }
                    .padding(.horizontal, Theme.gutter)
                }
                .scrollIndicators(.never)
                .padding(.top, 14)
                .padding(.bottom, 6)
                .task(id: draft.wrappedValue.attachments.map(\.path)) {
                    let paths = draft.wrappedValue.attachments.map(\.path)
                    let sizes = await Task.detached { Self.sizes(of: paths) }.value
                    // A newer list started its own lookup; this one is stale.
                    guard !Task.isCancelled else { return }
                    fileSizes = sizes
                }
            }

            if let writer {
                WriteBar(writer: writer, model: model, focused: $focus) { closeWriter() }
                    .onChange(of: model.compose?.body) { _, body in
                        // Editing a finished draft keeps it.
                        if writer.state == .done, body != writer.lastBody { self.writer = nil }
                    }
            }

            if showsFormatBar {
                FormatBar()
            }

            if let error = model.composeError {
                Text(error)
                    .font(.system(size: Theme.body))
                    .foregroundStyle(Color(Theme.dangerText))
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, Theme.gutter)
                    .padding(.top, 12)
                    .accessibilityIdentifier("compose-error")
            }

            // The cursor starts where the user types next: where it was when
            // the message was set aside, else To until it names someone, then
            // the end of what they wrote, above the signature and any quote.
            RichTextEditor(text: draft.body, core: model.core, isMessageBody: true) { body in
                switch model.takeResumePlace() {
                case .field(let field):
                    if field == .cc || field == .bcc { showCc = true }
                    focus = field
                    return
                case .body(let range):
                    body.window?.makeFirstResponder(body)
                    let cursor = NSRange(location: min(range.location, body.string.utf16.count), length: 0)
                    body.setSelectedRange(cursor)
                    body.scrollRangeToVisible(cursor)
                    return
                case nil: break
                }
                guard let c = model.compose, !c.to.isEmpty else { focus = .to; return }
                body.focus(after: model.core.written(body: c.body, accountId: c.accountId), core: model.core)
            }
                .padding(.horizontal, Theme.gutter)
                .padding(.top, 14)
                .environment(\.pasteTarget, pasteTarget)

            ViewThatFits(in: .horizontal) {
                actionBar(titles: true, sendKey: true)
                actionBar(titles: false, sendKey: true)
                actionBar(titles: false, sendKey: false)
                actionBar(titles: false, sendKey: false, tight: true)
            }
            .frame(height: Self.actionBarHeight)
            .overlay(alignment: .top) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
        }
        .background(Color(Theme.reader))
        .onAppear {
            // The first suggestion reads all sent mail; do it before the first keystroke.
            let core = model.core
            Task.detached(priority: .utility) { _ = try? core.suggestAddresses(typed: "", accountId: nil, recipients: "") }
            showCc = !(model.compose?.cc.isEmpty ?? true) || !(model.compose?.bcc.isEmpty ?? true)
        }
        .onExitCommand {
            // Esc closes the shortcut sheet or Find a time, then the palette,
            // then stops, undoes or closes AI writing, and only then sets the
            // message aside.
            if model.showsHelp { model.showsHelp = false; return }
            if model.findTime != nil { model.findTime = nil; return }
            if model.palette != nil { model.palette = nil; return }
            guard let writer else { return model.setComposeAside() }
            switch writer.state {
            case .working: writer.stop()
            case .done: writer.undo(model: model); closeWriter()
            default: closeWriter()
            }
        }
        .onChange(of: focus, initial: true) { _, field in model.composeFocus = field }
        .onDisappear { saveTask?.cancel() }
        .task(id: "\(model.accounts.map(\.id)) \(model.sendersRevision)") { senders = (try? model.core.senders()) ?? [] }
    }

    /// ⌘J: opens the AI bar, or writes again from the same instruction.
    private func writeWithAI() {
        if let writer, writer.state != .asking {
            writer.write(model: model)
        } else if writer == nil {
            writer = AIWriter()
            focus = .ai
        }
    }

    private func closeWriter() {
        writer?.stop()
        writer = nil
        if let body = RichTextView.messageBody { body.window?.makeFirstResponder(body) }
        scheduleSave()
    }

    /// The From account or alias; another account swaps the signature in the body.
    private var sender: Binding<SenderKey?> {
        Binding(get: {
            guard let compose = model.compose, let account = compose.accountId else { return nil }
            // A draft from an alias removed since sends from the account.
            let key = SenderKey(accountId: account, alias: compose.from)
            return senders.contains { SenderKey($0) == key } ? key : SenderKey(accountId: account, alias: nil)
        }, set: { key in
            guard let key, let compose = model.compose else { return }
            if compose.accountId != key.accountId {
                model.compose?.body = (try? model.core.swapSignature(body: compose.body, fromAccount: compose.accountId, toAccount: key.accountId)) ?? compose.body
            }
            model.compose?.accountId = key.accountId
            model.compose?.from = senders.first { SenderKey($0) == key }?.alias
            scheduleSave()
        })
    }

    private func recipientField(_ text: Binding<String>, _ field: Field) -> some View {
        let d = draft.wrappedValue
        return RecipientField(text: text, core: model.core, account: d.accountId,
                              recipients: [d.to, d.cc, d.bcc].joined(separator: ", "), active: focus == field)
            .accessibilityIdentifier("compose-\(field)")
            .focused($focus, equals: field)
    }

    /// Saves the draft a few seconds after the last edit.
    private func scheduleSave() {
        saveTask?.cancel()
        saveTask = Task {
            try? await Task.sleep(for: .seconds(3))
            guard !Task.isCancelled else { return }
            model.saveDraft()
        }
    }

    /// The file's size on disk, as the reader shows a received file's.
    private nonisolated static func sizes(of paths: [String]) -> [String: String] {
        var sizes: [String: String] = [:]
        for path in paths {
            guard let bytes = (try? FileManager.default.attributesOfItem(atPath: path))?[.size] as? UInt64 else { continue }
            sizes[path] = ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)
        }
        return sizes
    }

    private var pasteTarget: PasteTarget {
        PasteTarget(core: model.core, attach: attach, failed: model.notify)
    }

    /// Pictures from disk go in at the cursor, as a pasted one does.
    private func insertInlineImage() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        // What ImageIO reads; an SVG would only be attached.
        panel.allowedContentTypes = [.png, .jpeg, .gif, .tiff, .heic, .webP, .bmp] + [UTType("public.avif")].compactMap { $0 }
        guard panel.runModal() == .OK, let body = RichTextView.messageBody else { return }
        body.window?.makeFirstResponder(body)
        body.insertFiles(panel.urls, into: pasteTarget)
    }

    private func attach() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.canChooseDirectories = false
        guard panel.runModal() == .OK else { return }
        attach(panel.urls)
    }

    private func attach(_ urls: [URL]) {
        for url in urls {
            let type = UTType(filenameExtension: url.pathExtension)?.preferredMIMEType ?? "application/octet-stream"
            model.compose?.attachments.append(ComposeFile(name: url.lastPathComponent, mimeType: type, path: url.path))
        }
        scheduleSave()
    }
}

private struct FieldRow<Content: View>: View {
    let label: String
    @ViewBuilder let content: Content

    var body: some View {
        HStack(spacing: 12) {
            Text(label)
                .font(.system(size: Theme.body))
                .foregroundStyle(Color(Theme.text3))
                .frame(width: 52, alignment: .leading)
            content
        }
        .font(.system(size: Theme.body))
        .frame(maxWidth: .infinity, alignment: .leading)
        .frame(height: 40)
        .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
    }
}

extension ComposeData {
    static let blank = ComposeData(accountId: nil, from: nil, to: "", cc: "", bcc: "", subject: "", body: "", inReplyTo: nil,
                                   references: [], replyingTo: nil, attachments: [], draftId: nil, imageSize: .actual)

    var isEmpty: Bool {
        to.isEmpty && cc.isEmpty && bcc.isEmpty && subject.isEmpty && attachments.isEmpty
            && body.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }
}

/// An attachment's format icon, drawn from the core's SVG so the reader and
/// compose show the same one.
struct FileIcon: View {
    let core: Core
    let name: String
    let mimeType: String

    var body: some View {
        let outline = Self.hex(Theme.text3)
        let svg = core.fileIconSvg(name: name, mimeType: mimeType, outline: outline)
        if let image = NSImage(data: Data(svg.utf8)) {
            Image(nsImage: image).frame(width: 20, height: 24)
        } else {
            Image(systemName: "doc").foregroundStyle(Color(Theme.text3))
        }
    }

    /// A theme color as `#rrggbb` in the app's current appearance.
    private static func hex(_ color: NSColor) -> String {
        var out = "#888888"
        NSApp.effectiveAppearance.performAsCurrentDrawingAppearance {
            guard let c = color.usingColorSpace(.sRGB) else { return }
            out = String(format: "#%02x%02x%02x", Int(c.redComponent * 255), Int(c.greenComponent * 255), Int(c.blueComponent * 255))
        }
        return out
    }
}

/// While the message shows pasted images: what it comes to, and the size its
/// images go out at, as Apple Mail offers it. Over Microsoft 365's usual
/// limit, it says so and offers the largest size under it.
private struct ImageSizeBar: View {
    @Bindable var model: AppModel
    let changed: () -> Void
    @State private var sizes: [MessageSize] = []

    /// What the built message depends on, apart from the image size.
    private struct Inputs: Equatable {
        let body: String
        let headers: [String]
        let files: [String]
        let account: Int64?
    }

    private var inputs: Inputs? {
        model.compose.map {
            Inputs(body: $0.body, headers: [$0.to, $0.cc, $0.bcc, $0.subject], files: $0.attachments.map(\.path), account: $0.accountId)
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            if let compose = model.compose, let chosen = sizes.first(where: { $0.size == compose.imageSize }) {
                HStack(spacing: 8) {
                    Image(systemName: "photo").foregroundStyle(Color(Theme.text3))
                    Text("Message size \(Self.bytes(chosen.bytes))")
                        .foregroundStyle(Color(Theme.text2))
                        .accessibilityIdentifier("compose-message-size")
                    Menu {
                        ForEach(sizes, id: \.size) { option in
                            Button(Self.label(option)) { choose(option.size) }
                        }
                    } label: {
                        Text("Image size: \(Self.name(chosen.size))")
                    }
                    .menuStyle(.borderlessButton)
                    .fixedSize()
                    .accessibilityIdentifier("compose-image-size")
                    if !chosen.fits {
                        let fitting = sizes.last(where: \.fits)
                        Text(fitting == nil ? "Over Microsoft 365's usual 35 MB limit, even at Small" : "Over Microsoft 365's usual 35 MB limit")
                            .foregroundStyle(Color(Theme.accentText))
                        if let fitting {
                            KitButton(title: "Use \(Self.name(fitting.size))", size: .small) { choose(fitting.size) }
                        }
                    }
                    Spacer()
                }
                .font(.system(size: Theme.body))
                .frame(height: 34)
                .overlay(alignment: .bottom) { Rectangle().fill(Color(Theme.line2)).frame(height: 1) }
            }
        }
        .task(id: inputs) {
            guard let compose = model.compose else { return sizes = [] }
            try? await Task.sleep(for: .milliseconds(300))
            guard !Task.isCancelled else { return }
            let core = model.core
            let measured = await Task.detached(priority: .userInitiated) { (try? core.messageSizes(compose: compose)) ?? [] }.value
            if !Task.isCancelled { sizes = measured }
        }
    }

    private func choose(_ size: ImageSizeChoice) {
        model.compose?.imageSize = size
        changed()
    }

    private static func name(_ size: ImageSizeChoice) -> String {
        switch size {
        case .small: "Small"
        case .medium: "Medium"
        case .large: "Large"
        case .actual: "Actual Size"
        }
    }

    private static func label(_ option: MessageSize) -> String {
        let side = option.longestSide.map { " (\($0) px)" } ?? ""
        return "\(name(option.size))\(side) · \(bytes(option.bytes))" + (option.fits ? "" : " · too large")
    }

    private static func bytes(_ count: UInt64) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(count), countStyle: .file)
    }
}
