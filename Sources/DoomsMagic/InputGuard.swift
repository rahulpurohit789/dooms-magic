import CoreGraphics
import Foundation

/// What a click will land on, as Accessibility names it.
enum ClickTarget: Equatable, Sendable {
    /// Something that can be pressed, with every name it goes by. No names means nothing says what it does.
    case control(names: [String], role: String)
    /// A tab, which only shows another page whatever its title says.
    case tab
    /// A place to type.
    case field(secure: Bool)
    /// Words or a picture on the page that Accessibility says cannot be pressed.
    case content(names: [String])
    /// Accessibility could not say.
    case unknown
}

/// What has the keyboard, where a key or typed text will go.
struct KeyTarget: Equatable, Sendable {
    var role: String?
    var names: [String] = []
    var secure = false
    /// Inside a web page, or an app made of one, where Return can send or submit.
    var inPage = false
    var search = false
    /// The app itself says it is a search field, rather than its name.
    var searchField = false
    /// It takes typed text although its role does not say so.
    var edits = false
    /// The button Return presses in the front window or dialog.
    var defaultButton: String?

    static let unknown = KeyTarget()

    var takesText: Bool { edits || ["AXTextField", "AXTextArea", "AXComboBox"].contains(role ?? "") }

    /// What the model is told about where typed words would go, in the desktop's description.
    var context: String {
        guard role != nil else { return "" }
        guard takesText else { return "\nKeyboard focus: no text field." }
        let name = names.first.map { " \(String(reflecting: String($0.prefix(48))))" } ?? ""
        return "\nKeyboard focus: \(search ? "search field" : "text field")\(name) (untrusted name)."
    }

    /// Whether a field's names call it a search. "Message #search-team" is a place to write to people.
    static func namesSearch(_ names: [String]) -> Bool {
        names.contains { $0.range(of: #"(?i)\bsearch\b"#, options: .regularExpression) != nil }
            && !names.contains {
                $0.range(of: #"(?i)\b(message|reply|comment|compose|write|send|post|email)\b"#, options: .regularExpression) != nil
            }
    }

    /// A field where Return looks something up or opens an address, which sends nothing to anyone: a search field, or a
    /// browser's own address bar.
    func looksUp(in app: InputGuard.App) -> Bool {
        guard takesText, !secure else { return false }
        return search || !inPage && ShortcutRequest.isBrowser(app.bundle)
    }
}

/// Which of a model's actions still ask when Doom's Magic runs actions without asking each time. Ordinary clicks, keys
/// and typing run. Anything that sends, deletes, pays or changes a setting asks. A target that Accessibility cannot name
/// is common, so by itself it is no reason to ask: what the model says it does and what was asked for decide.
/// Without that switch every action asks, whatever this says.
enum InputGuard {
    struct App: Equatable, Sendable {
        let name: String?
        let bundle: String?
    }

    /// What the step is part of.
    struct Moment: Equatable, Sendable {
        /// What the person asked for.
        var request = ""
        /// The last thing done was typing, so the next press may send it.
        var typed = false
        /// The last thing done was a click, which can have put the keyboard in a field that Accessibility does not show.
        var clicked = false
    }

    static func mustAsk(_ step: Action, click: ClickTarget, keys: KeyTarget, app: App, now: Moment = Moment()) -> Bool {
        switch step.action {
        case .click: return asksToClick(click, claimed: step.message, keys: keys, app: app, now: now)
        case .type: return keys.secure || !keys.takesText && !(now.clicked && keys.role == nil)
        case .key: return asksToPress(step.text ?? "", claimed: step.message, keys: keys, app: app, now: now)
        default: return false
        }
    }

    /// What the step does as the screen tells it, for the review to judge in place of the model's own message. That message
    /// often names the whole errand: "open the chat to send a message" is said of a step that sends nothing. An empty
    /// answer is a step that only moves around, looks something up or types. Nil when the screen does not say, and then the
    /// message counts in full.
    static func effect(of step: Action, click: ClickTarget, keys: KeyTarget, app: App, now: Moment = Moment()) -> String? {
        switch step.action {
        case .type: return mustAsk(step, click: click, keys: keys, app: app, now: now) ? nil : ""
        case .scroll: return ""
        case .key:
            guard let shortcut = KeyShortcut.named(step.text ?? ""), !shortcut.changesFilesOrApps else { return nil }
            switch shortcut.text {
            case "return":
                if !asksToReturn(keys, claimed: step.message, app: app, now: now) { return "" }
                return isMessaging(app) && keys.takesText ? "send" : nil
            case "delete": return keys.takesText ? "" : nil
            case "cmd+v": return isTerminal(app) ? nil : ""
            default: return ""
            }
        case .click:
            switch click {
            case .tab: return ""
            case .field(let secure): return secure ? nil : ""
            case .unknown, .control(names: [], _), .content(names: []):
                return asksToClick(click, claimed: step.message, keys: keys, app: app, now: now) ? nil : ""
            case .content(let names), .control(let names, _):
                return (names.filter { !isTitle($0, of: click) }.map { purpose(of: $0, app: app) }
                        + [step.message.map { claim(withoutTitles($0, of: click)) } ?? ""])
                    .filter { !$0.isEmpty }.joined(separator: ". ")
            }
        default: return nil
        }
    }

    /// The part of a control's name that can say what pressing it does. In a messaging app a chat is a button whose name
    /// goes on with its last message, and "Ana, can you send the invoice" sends nothing.
    static func purpose(of name: String, app: App) -> String {
        let words = name.split(whereSeparator: \.isWhitespace)
        guard isMessaging(app), words.count > 6 || name.contains("\n"),
              name.range(of: #"[$€£₹¥]\s?\d"#, options: .regularExpression) == nil else { return name }
        return words.prefix(2).joined(separator: " ")
    }

    /// What the model says this one step does, without what the step is for: "Open the chat" of "Open the chat to send Ana
    /// a message". When the first part names nothing but a press, as in "Click the button to send", the rest counts.
    static func claim(_ message: String) -> String {
        let text = message.replacingOccurrences(of: #"[.!;:]+\s*$"#, with: "", options: .regularExpression)
        let parts = text.replacingOccurrences(of: #"(?i)\s+(?:in order to|so that|so i can|so we can|so|to|before|for)\s+"#,
                                              with: "\u{1F}", options: .regularExpression)
            .split(separator: "\u{1F}").map(String.init)
        for (index, part) in parts.enumerated() {
            let words = part.lowercased().split { !$0.isLetter }.map(String.init)
            if words.contains(where: { !bare.contains($0) }) { return parts[...index].joined(separator: " to ") }
        }
        return text
    }

    // MARK: Clicks

    private static func asksToClick(_ target: ClickTarget, claimed: String?, keys: KeyTarget, app: App, now: Moment) -> Bool {
        if target == .tab { return false }
        if case .field(let secure) = target { return secure }
        // The model's own words can only add a reason to ask, never take one away.
        if let claimed, isConsequential(claim(withoutTitles(claimed, of: target)), app: app) { return true }
        switch target {
        case .field(let secure): return secure
        case .tab: return false
        case .unknown, .control(names: [], _), .content(names: []):
            // Nothing on the screen names it. In System Settings it may be a switch. Straight after typing to people it is
            // likely the send button, unless the words went into a search.
            if isSystemSettings(app) { return true }
            let matters = asksForMuch(now.request)
            if now.typed, !keys.search, matters || isMessaging(app) { return true }
            return matters && !(claimed.map(saysWhat) ?? false)
        case .content(let names):
            return names.contains { !isTitle($0, of: target) && isConsequential(purpose(of: $0, app: app), app: app) }
        case .control(let names, let role):
            if names.contains(where: { !isTitle($0, of: target) && isConsequential(purpose(of: $0, app: app), app: app) }) { return true }
            return isSystemSettings(app) && settingRoles.contains(role)
        }
    }

    /// Whether a link or words on a page are a title and not a command: "Post office opening hours and holidays" posts
    /// nothing. A button is always read in full, and so is a short name or one that starts with the command.
    static func isTitle(_ name: String, of target: ClickTarget) -> Bool {
        switch target {
        case .content, .control(_, "AXLink"): break
        default: return false
        }
        let words = name.lowercased().split { !$0.isLetter && !$0.isNumber && $0 != "'" && $0 != "’" }.map(String.init)
        guard words.count > 4, name.range(of: #"[$€£₹¥]\s?\d"#, options: .regularExpression) == nil else { return false }
        if ["how", "why", "what", "when", "where", "who", "which", "the", "a", "an"].contains(words[0]) { return true }
        let start = words.prefix(3).joined(separator: " ")
        return !isConsequential(start, app: App(name: nil, bundle: nil))
    }

    /// The model's words without the titles it repeats: "Click “How to delete an account for good”" deletes nothing.
    private static func withoutTitles(_ message: String, of target: ClickTarget) -> String {
        let names: [String]
        switch target {
        case .content(let all), .control(let all, _): names = all
        default: return message
        }
        return names.filter { isTitle($0, of: target) }.reduce(message) {
            $0.replacingOccurrences(of: $1, with: "", options: .caseInsensitive)
        }
    }

    private static let settingRoles: Set<String> = [
        "AXButton", "AXCheckBox", "AXSwitch", "AXToggleButton", "AXRadioButton", "AXPopUpButton", "AXMenuItem"
    ]

    // MARK: Keys

    private static func asksToPress(_ text: String, claimed: String?, keys: KeyTarget, app: App, now: Moment) -> Bool {
        guard let shortcut = KeyShortcut.named(text) else { return true }
        switch shortcut.text {
        case "return": return asksToReturn(keys, claimed: claimed, app: app, now: now)
        // Outside a text field, Delete can remove the selected message, photo or file.
        case "delete": return !keys.takesText
        // Pasted lines run at once in a terminal.
        case "cmd+v": return isTerminal(app)
        default: return false
        }
    }

    private static func asksToReturn(_ keys: KeyTarget, claimed: String?, app: App, now: Moment) -> Bool {
        if isTerminal(app) || isSystemSettings(app) || keys.secure { return true }
        if let button = keys.defaultButton, isConsequential(button, app: app) { return true }
        // Return in a messaging app's search opens a chat. Anywhere else there it usually sends.
        if isMessaging(app) { return !(keys.takesText && keys.search) }
        // The address bar and a page's own search, whatever the model calls it.
        if keys.looksUp(in: app) { return false }
        if ["AXRow", "AXCell", "AXOutline", "AXTable", "AXList", "AXBrowser"].contains(keys.role ?? "") { return false }
        if let claimed, isConsequential(claim(claimed), app: app) { return true }
        // A chat app that is on no list here looks like any other, so a request to reach people still asks.
        if keys.takesText, !keys.inPage { return asksForMuch(now.request) }
        if keys.names.contains(where: { isConsequential($0, app: app) }) { return true }
        // A large text box in a page is where people write to each other, and Return there often sends.
        if keys.takesText, keys.role != "AXTextField", keys.role != "AXComboBox" { return true }
        return asksForMuch(now.request)
    }

    // MARK: Names

    /// Whether the request itself is about reaching people, money or removing things, so a press that nothing names may be
    /// the one that does it.
    static func asksForMuch(_ request: String) -> Bool {
        isConsequential(request, app: App(name: nil, bundle: nil))
            || request.range(of: #"(?i)\b(message|text|reply|respond|e-?mail|mail|tell (?!me\b)|dm|whats ?app|comment|tweet|book|transfer|clear)\b"#,
                             options: .regularExpression) != nil
    }

    /// Whether the model's words say what a press does. "Click the blue button" does not.
    static func saysWhat(_ message: String) -> Bool {
        message.lowercased().split { !$0.isLetter }.contains { !bare.contains(String($0)) }
    }

    private static let bare: Set<String> = [
        "click", "press", "tap", "hit", "select", "choose", "use", "the", "a", "an", "this", "that", "it",
        "on", "button", "icon", "control", "return", "enter", "key", "now", "then", "and", "arrow",
        "plane", "paper", "here", "ok", "okay", "yes", "blue", "green"
    ]

    /// Words the review policy does not read as consequential by themselves, because a person pressing them by name
    /// has chosen them. A model has not.
    private static let consequential = try! NSRegularExpression(pattern:
        #"\b(delete|remove|erase|discard|don'?t save|trash|bin|empty|uninstall|install|reset|revoke|send|reply all|"#
        + #"post|publish|submit|share|invite|unsubscribe|buy|pay|order|purchase|checkout|check out|donate|transfer|"#
        + #"agree|accept|authori[sz]e|log ?out|sign ?out|shut ?down|restart|deactivate|merge|deploy)\b"#,
        options: [.caseInsensitive])

    static func isConsequential(_ label: String, app: App) -> Bool {
        let text = label.replacingOccurrences(of: "’", with: "'")
        if ReviewPolicy.classifyControlLabel(text, appName: app.name).alwaysRequiresReview { return !isNavigation(text, app) }
        return consequential.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) != nil
    }

    /// A browser's own Forward button shares its name with forwarding a message.
    private static func isNavigation(_ text: String, _ app: App) -> Bool {
        ShortcutRequest.isBrowser(app.bundle) && ["forward", "go forward"].contains(text.lowercased())
    }

    // MARK: Apps

    private static func named(_ app: App, _ parts: [String]) -> Bool {
        let bundle = app.bundle?.lowercased() ?? ""
        return parts.contains { bundle.contains($0) }
    }

    static func isTerminal(_ app: App) -> Bool {
        named(app, ["com.apple.terminal", "iterm", "warp", "ghostty", "kitty", "alacritty", "wezterm", "co.zeit.hyper", "tabby"])
    }

    /// Apps where Return usually sends.
    static func isMessaging(_ app: App) -> Bool {
        named(app, ["com.apple.mail", "mobilesms", "slack", "discord", "outlook", "teams", "whatsapp", "telegram",
                    "readdle.smartemail", "thunderbird", "signal", "messenger", "zoom.us", "wechat", "xinwechat",
                    "com.linear", "superhuman"])
    }

    static func isSystemSettings(_ app: App) -> Bool { named(app, ["com.apple.systempreferences"]) }
}
