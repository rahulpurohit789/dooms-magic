import Foundation

/// A message whose person and exact words the user said themselves: "message Omar Khan hi on WhatsApp". Saying it was
/// the approval, so sending it does not ask again. When the words, the chat or the text box do not match what was said,
/// the send asks as before.
enum SpokenSend {
    static let key = "sendsSpokenMessages"

    static var enabled: Bool {
        let defaults = UserDefaults.standard
        return defaults.bool(forKey: AccessSetup.automaticKey) && (defaults.object(forKey: key) as? Bool ?? true)
    }

    /// Something Doom's Magic did since the last send.
    struct Step: Equatable, Sendable {
        let action: Action
        /// What Accessibility called the thing clicked. Empty when it had no name.
        var names: [String] = []
    }

    /// The message and its person when the user said both and the steps match them. `field` is the text in the box about to
    /// be sent, and `title` the window's title, when they can be read.
    static func given(_ request: String, steps: [Step], app: String?, title: String?, field: String?) -> String? {
        guard let typedAt = steps.lastIndex(where: { $0.action.needsInput }), steps[typedAt].action.action == .type else { return nil }
        let message = words(steps[typedAt].action.text ?? "")
        let asked = words(request)
        guard !message.isEmpty, let place = lastPlace(of: message, in: asked) else { return nil }
        // An older draft in the box would go out with it.
        if let field, case let held = words(field), !held.isEmpty, held != message { return nil }

        let rest = Array(asked[..<place]) + ["|"] + Array(asked[(place + message.count)...])
        let around = " " + rest.joined(separator: " ") + " "
        guard around.range(of: holds, options: .regularExpression) == nil,
              around.range(of: verbs, options: .regularExpression) != nil else { return nil }
        let people = rest.filter { !stock.contains($0) && !words(app ?? "").contains($0) }
        guard !people.isEmpty else { return nil }

        let before = steps[..<typedAt]
        let typed = before.filter { $0.action.action == .type }.map { words($0.action.text ?? "") }
        // Anything else that was typed came from the user's words too.
        guard typed.allSatisfy({ !$0.isEmpty && lastPlace(of: $0, in: rest) != nil }) else { return nil }
        // The person is what was searched for, or everyone named when nothing was.
        let person = typed.last ?? people
        guard person.contains(where: people.contains) else { return nil }

        let since = before.lastIndex { $0.action.action == .type }.map { before[($0 + 1)...] } ?? before
        let clicks = since.filter { $0.action.action == .click }
        // The last thing clicked that may be a chat has to be that person's.
        if let chat = clicks.last(where: { !$0.names.isEmpty && !$0.names.allSatisfy(isFurniture) }) {
            guard chat.names.contains(where: { names($0, person) }) else { return nil }
        } else if typed.isEmpty {
            // Nothing was searched for and no chat with a name was opened: the window or the model has to name the person.
            let said = clicks.filter { $0.names.isEmpty }.compactMap(\.action.message)
            guard ([title].compactMap { $0 } + said).contains(where: { Set(person).isSubset(of: words($0)) }) else { return nil }
        }
        return person.joined(separator: " ") + "\n" + message.joined(separator: " ")
    }

    /// Whether the window is one where people write to each other: a messaging app, or its page in a browser.
    static func isChat(_ app: InputGuard.App, title: String?) -> Bool {
        InputGuard.isMessaging(app) || ShortcutRequest.isBrowser(app.bundle)
            && title?.range(of: #"(?i)\b(whatsapp|telegram|messenger|slack|discord|google chat|teams)\b"#, options: .regularExpression) != nil
    }

    /// Whether this press is the one that sends: Return, a button called Send, or one with no name.
    static func sends(_ step: Action, click: ClickTarget) -> Bool {
        if step.action == .key { return KeyShortcut.named(step.text ?? "")?.text == "return" }
        guard step.action == .click else { return false }
        switch click {
        case .unknown: return true
        case .control(let names, _), .content(let names):
            return names.isEmpty || names.contains { ["send", "send message", "send now"].contains($0.lowercased()) }
        case .tab, .field: return false
        }
    }

    /// Lowercase words without punctuation, so "Hi, I'm late!" and "hi i'm late" are the same.
    static func words(_ text: String) -> [String] {
        AppName.folded(text).lowercased().replacingOccurrences(of: "’", with: "'").replacingOccurrences(of: "'", with: "")
            .split { !$0.isLetter && !$0.isNumber }.map(String.init)
    }

    private static func lastPlace(of part: [String], in whole: [String]) -> Int? {
        guard !part.isEmpty, part.count <= whole.count else { return nil }
        return (0...(whole.count - part.count)).last { Array(whole[$0..<($0 + part.count)]) == part }
    }

    /// A chat's button goes on with its last message, which may name anyone, so only its start counts.
    private static func names(_ label: String, _ person: [String]) -> Bool {
        let start = label.split(whereSeparator: { $0 == "," || $0.isNewline }).first.map(String.init) ?? label
        return Set(person).isSubset(of: words(start).prefix(6))
    }

    /// The parts of a messaging app that are no chat.
    private static func isFurniture(_ name: String) -> Bool {
        name.range(of: #"(?i)^\W*(type|write|compose|enter|send|search|new|all|unread|favou?rites?|groups?|contacts?|chats?|messages?|people|clear|close|cancel|back|ask)\b"#,
                   options: .regularExpression) != nil
    }

    /// The user wants to see it first, or does not want it sent.
    private static let holds = #" (dont|do not|never|without sending|not send|unsent|drafts?|ask me|check with me|show me|let me|before (you )?send(ing)?|only type|just type) "#
    private static let verbs = #" (message|messages|messaging|send|text|tell|write|say|saying|reply|respond|whatsapp|dm|ping|email|mail) "#

    /// Words of a request to send something that name nobody.
    private static let stock: Set<String> = Set("""
        | a an the and then to for on in at via using with from of please can could would you will just now ok okay hey bro \
        open go launch start use find search click press type enter app application chat conversation message messages messaging \
        send text tell write say saying says said reply respond dm ping email mail that this it him her them they he she me my \
        i we us our your new quick short exactly words whatsapp telegram messenger slack discord signal teams browser chrome safari \
        doomsmagic want need like
        """.split(separator: " ").map(String.init))
}
