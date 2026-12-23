// A messaging app to practise on. It sends nothing: "sent" messages are lines in the file named by its first argument.
// It is awkward in the ways real ones are. Its text fields call themselves static text, as WhatsApp's do, its chats are
// buttons whose names go on with their last message, and typing opens a list of suggestions in a window of its own.
import AppKit

let outbox = URL(fileURLWithPath: CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "/dev/null")

final class Field: NSTextView {
    var search = false
    var submit: () -> Void = {}
    var edited: () -> Void = {}
    override func accessibilityRole() -> NSAccessibility.Role? { .staticText }
    override func accessibilitySubrole() -> NSAccessibility.Subrole? { search ? .searchField : nil }
    override func accessibilityLabel() -> String? { search ? "Search" : "Type a message" }
    override func insertNewline(_ sender: Any?) { submit() }
    override func didChangeText() { super.didChangeText(); edited() }
}

final class Messenger: NSObject, NSApplicationDelegate {
    let chats = [("Ana Lopez", "Can you send the invoice today?"), ("Ben Ode", "I will pay you back for the order tomorrow"),
                 ("Cleo Park", "Please delete the old photos when you can")]
    var window: NSWindow!
    let search = Field(frame: NSRect(x: 20, y: 540, width: 260, height: 26))
    let composer = Field(frame: NSRect(x: 320, y: 20, width: 560, height: 30))
    let header = NSTextField(labelWithString: "No chat open")
    let sent = NSTextField(wrappingLabelWithString: "")
    var rows: [NSButton] = []
    var open: String?
    var popup: NSPanel?

    func applicationDidFinishLaunching(_ note: Notification) {
        window = NSWindow(contentRect: NSRect(x: 260, y: 180, width: 900, height: 600),
                          styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
        window.title = "Practice Messenger"
        let view = window.contentView!
        search.search = true
        search.edited = { [unowned self] in filter(); suggest() }
        search.submit = { [unowned self] in
            if let first = rows.first(where: { !$0.isHidden }) { show(chats[first.tag].0) }
        }
        composer.submit = { [unowned self] in send() }
        for field in [search, composer] {
            field.font = .systemFont(ofSize: 15)
            field.backgroundColor = .textBackgroundColor
            view.addSubview(field)
        }
        for (index, chat) in chats.enumerated() {
            let row = NSButton(title: "\(chat.0)   \(chat.1)", target: self, action: #selector(choose(_:)))
            row.tag = index
            row.setAccessibilityLabel("\(chat.0), \(chat.1)")
            row.frame = NSRect(x: 20, y: 480 - index * 50, width: 280, height: 40)
            rows.append(row)
            view.addSubview(row)
        }
        // With a second argument it says something a while later that is soon gone.
        let idle = NSButton(title: "Stickers", target: self, action: CommandLine.arguments.count > 2 ? #selector(flash) : nil)
        idle.frame = NSRect(x: 760, y: 540, width: 110, height: 30)
        idle.setButtonType(.momentaryChange)
        idle.isBordered = false
        view.addSubview(idle)
        header.frame = NSRect(x: 320, y: 540, width: 400, height: 30)
        header.font = .boldSystemFont(ofSize: 20)
        sent.frame = NSRect(x: 320, y: 80, width: 560, height: 420)
        sent.font = .systemFont(ofSize: 18)
        view.addSubview(header)
        view.addSubview(sent)
        let menu = NSMenu()
        let edit = NSMenuItem()
        edit.submenu = NSMenu(title: "Edit")
        edit.submenu?.addItem(withTitle: "Find", action: #selector(find), keyEquivalent: "f").target = self
        menu.addItem(NSMenuItem())
        menu.addItem(edit)
        NSApp.mainMenu = menu
        window.makeKeyAndOrderFront(nil)
        window.makeFirstResponder(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc func flash() {
        let box = NSTextField(labelWithString: "Stickers are not available")
        box.frame = NSRect(x: 330, y: 260, width: 500, height: 90)
        box.font = .boldSystemFont(ofSize: 34)
        box.drawsBackground = true
        box.backgroundColor = .systemRed
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(1200)) { [unowned self] in window.contentView?.addSubview(box) }
        DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(2100)) { box.removeFromSuperview() }
    }

    @objc func find() { window.makeFirstResponder(search) }
    @objc func choose(_ row: NSButton) { show(chats[row.tag].0) }

    func filter() {
        let words = search.string.lowercased()
        for row in rows { row.isHidden = !words.isEmpty && !chats[row.tag].0.lowercased().contains(words) }
    }

    /// The suggestions: a window of the app's own, in front of the main one, that grows with every letter.
    func suggest() {
        let length = search.string.count
        guard length > 0 else { popup?.orderOut(nil); return }
        let panel = popup ?? NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.level = .normal
        panel.backgroundColor = .controlBackgroundColor
        popup = panel
        for turn in 0...4 {
            DispatchQueue.main.asyncAfter(deadline: .now() + .milliseconds(70 * turn)) { [unowned self] in
                guard !search.string.isEmpty else { return }
                let height = CGFloat(40 + 14 * length + 12 * turn)
                panel.setFrame(NSRect(x: window.frame.minX + 330, y: window.frame.minY + 420 - height, width: 300, height: height), display: true)
                panel.orderFront(nil)
            }
        }
    }

    func show(_ name: String) {
        open = name
        header.stringValue = name
        search.string = ""
        filter()
        popup?.orderOut(nil)
        window.makeFirstResponder(composer)
    }

    func send() {
        guard let open, !composer.string.isEmpty else { return }
        let line = "\(open): \(composer.string)\n"
        sent.stringValue += line
        composer.string = ""
        let old = (try? String(contentsOf: outbox, encoding: .utf8)) ?? ""
        try? (old + line).write(to: outbox, atomically: true, encoding: .utf8)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ app: NSApplication) -> Bool { true }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let messenger = Messenger()
app.delegate = messenger
app.run()
