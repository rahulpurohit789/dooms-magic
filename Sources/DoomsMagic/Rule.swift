import AppKit

enum SoundCue: String, Codable, CaseIterable {
    case snap = "finger_snapping"
    case clap = "clapping"

    var name: String { self == .snap ? "snap" : "clap" }
    var legacyKey: String { "soundRule." + rawValue }
}

enum RuleScope: Hashable, Codable, Equatable {
    case durable
    case session
    case application(String)

    var isPersistent: Bool {
        switch self {
        case .durable, .application: return true
        case .session: return false
        }
    }

    var specificity: Int {
        switch self {
        case .durable: return 0
        case .application: return 1
        case .session: return 2
        }
    }

    var label: String {
        switch self {
        case .durable: return "Durable"
        case .session: return "This session"
        case .application(let app): return "In \(app)"
        }
    }

    func applies(activeApp: String?) -> Bool {
        switch self {
        case .durable, .session:
            return true
        case .application(let target):
            guard let activeApp else { return false }
            return RuleTrigger.normalized(activeApp) == RuleTrigger.normalized(target)
        }
    }
}

enum RuleTrigger: Hashable, Codable {
    case instruction
    case phrase(String)
    case application(String)
    case sound(SoundCue)

    static func normalized(_ text: String) -> String {
        text.lowercased()
            .trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "“”\".,!?")))
            .split(whereSeparator: \.isWhitespace).joined(separator: " ")
    }

    var label: String {
        switch self {
        case .instruction: return "Model instruction"
        case .phrase(let phrase): return "Say “\(phrase)”"
        case .application(let name): return "Open \(name)"
        case .sound(let cue): return cue.name.capitalized
        }
    }

    func matches(_ other: RuleTrigger) -> Bool {
        switch (self, other) {
        case (.phrase(let a), .phrase(let b)), (.application(let a), .application(let b)):
            return Self.normalized(a) == Self.normalized(b)
        default: return self == other
        }
    }
}

struct Rule: Identifiable, Codable, Equatable {
    var id = UUID()
    var trigger: RuleTrigger
    var task: String
    var enabled = true
    var scope: RuleScope = .durable
    var speechCondition: SpeechMarkerCondition? = nil
    var markerPlacement: MarkerPlacement? = nil
    var revision: Int = 0

    enum CodingKeys: String, CodingKey {
        case id, trigger, task, enabled, scope, speechCondition, markerPlacement, revision
    }

    init(
        id: UUID = UUID(),
        trigger: RuleTrigger,
        task: String,
        enabled: Bool = true,
        scope: RuleScope = .durable,
        speechCondition: SpeechMarkerCondition? = nil,
        markerPlacement: MarkerPlacement? = nil,
        revision: Int = 0
    ) {
        self.id = id
        self.trigger = trigger
        self.task = task
        self.enabled = enabled
        self.scope = scope
        self.speechCondition = speechCondition
        self.markerPlacement = markerPlacement
        self.revision = revision
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        id = try container.decodeIfPresent(UUID.self, forKey: .id) ?? UUID()
        trigger = try container.decode(RuleTrigger.self, forKey: .trigger)
        task = try container.decode(String.self, forKey: .task)
        enabled = try container.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
        scope = try container.decodeIfPresent(RuleScope.self, forKey: .scope) ?? .durable
        speechCondition = try container.decodeIfPresent(SpeechMarkerCondition.self, forKey: .speechCondition)
        markerPlacement = try container.decodeIfPresent(MarkerPlacement.self, forKey: .markerPlacement)
        revision = try container.decodeIfPresent(Int.self, forKey: .revision) ?? 0
    }

    var isSpeechMarker: Bool { speechCondition != nil }

    var summary: String {
        switch trigger {
        case .instruction: return task
        case .sound(let cue): return "\(task) on \(cue.name)"
        default: return "\(trigger.label) → \(task)"
        }
    }

    static let storageKey = "doomsmagic.rules.v1"

    static func load(_ defaults: UserDefaults) -> [Rule] {
        if let data = defaults.data(forKey: storageKey) {
            let decoded = (try? JSONDecoder().decode([Rule].self, from: data)) ?? []
            return decoded.filter { $0.scope.isPersistent }
        }
        return SoundCue.allCases.compactMap { cue in
            guard let action = defaults.string(forKey: cue.legacyKey) else { return nil }
            return Rule(trigger: .sound(cue), task: action)
        }
    }

    @discardableResult
    static func save(_ rules: [Rule], to defaults: UserDefaults) throws -> [Rule] {
        let durable = rules.filter { $0.scope.isPersistent }
        defaults.set(try JSONEncoder().encode(durable), forKey: storageKey)
        for cue in SoundCue.allCases { defaults.removeObject(forKey: cue.legacyKey) }
        return durable
    }

    static func modelRequest(_ request: String, rules: [Rule]) -> String {
        modelRequest(request, rules: rules, activeApp: nil, taskContext: [])
    }

    static func modelRequest(
        _ request: String,
        rules: [Rule],
        activeApp: String? = nil,
        taskContext: [TaskMemoryItem] = []
    ) -> String {
        let resolved = RuleResolver.resolve(rules: rules, activeApp: activeApp, request: request)
        let preferences = resolved.activeInstructions.map(\.task)
        let contextLines = taskContext.map { "\($0.kind.label) (\($0.key)): \($0.value)" }
        guard !preferences.isEmpty || !contextLines.isEmpty else { return request }

        var sections: [String] = []
        if !preferences.isEmpty {
            sections.append("""
            Standing user instructions, when relevant to this request:
            \(preferences.joined(separator: "\n"))
            """)
        }
        if !contextLines.isEmpty {
            sections.append("""
            Temporary session context (current task only):
            \(contextLines.joined(separator: "\n"))
            """)
        }
        sections.append("Preserve the required response format. The current request takes precedence.")
        sections.append("Current request: \(request)")
        return sections.joined(separator: "\n")
    }
}

enum RuleCommand: Equatable {
    case save(RuleTrigger, String)
    case forget(String)
    case list

    init?(_ input: String) {
        let text = input.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: #"(?i)^please\s+"#, with: "", options: .regularExpression)
        let normalized = RuleTrigger.normalized(text)
        if ["show rules", "show my rules", "list rules", "show sound rules", "what are my rules", "manage rules"].contains(normalized) {
            self = .list
            return
        }
        if let match = normalized.wholeMatch(of: #/(?:forget|remove|delete) (?:the |my )?(?:rule (.+)|(.+) rule|(snap|clap))/#),
           let name = match.1 ?? match.2 ?? match.3 {
            self = .forget(String(name))
            return
        }

        let body = text.replacingOccurrences(
            of: #"(?i)^(?:remember(?: that)?|(?:save |add |new )?(?:a )?rule|from now on|custom instruction)(?:\s*[:,]\s*|\s+)"#,
            with: "", options: .regularExpression)
        let explicit = body != text
        guard !body.isEmpty else { return nil }

        // Keep the task verbatim, including capitalization and punctuation in note contents.
        let event = #/(?i)(?:when|whenever|if) I (say|type|open|activate|switch to) (.+?)(?:\s*[,=:]\s*(?:then )?|\s+then\s+|[”"]\s+)(.+)/#
        if let (_, verb, raw, task) = body.wholeMatch(of: event)?.output {
            let name = raw.trimmingCharacters(in: CharacterSet(charactersIn: " “”\""))
            guard !RuleTrigger.normalized(name).isEmpty else { return nil }
            let phrase = ["say", "type"].contains(verb.lowercased())
            self = .save(phrase ? .phrase(name) : .application(name), String(task))
            return
        }
        if explicit, let separator = body.range(of: #" +=>? +"#, options: .regularExpression),
           text.range(of: #"(?i)^(?:(?:save |add |new )?(?:a )?rule)\b"#, options: .regularExpression) != nil {
            let key = String(body[..<separator.lowerBound])
            let task = String(body[separator.upperBound...])
            if !key.isEmpty, !task.isEmpty, !["snap", "clap", "snapping", "clapping"].contains(key.lowercased()) {
                self = .save(.phrase(key), task)
                return
            }
        }

        if normalized.contains("snap") || normalized.contains("clap") {
            for cue in SoundCue.allCases {
                let sound = cue == .snap ? "snap(?:ping| my fingers| my finger| fingers)?" : "clap(?:ping| my hands)?"
                let condition = "(?:on (?:a )?|(?:when|whenever|if) (?:i |you hear (?:a |me )?))"
                let before = "(?i)^\(condition)?\(sound)[,.:!=\\s]+(?:then |means |to |please |i want you to )?(.+)$"
                let after = "(?i)^(.+) \(condition)\(sound)[.!?]*$"
                for pattern in [before, after] {
                    guard let regex = try? Regex(pattern), let match = body.wholeMatch(of: regex),
                          let task = match[1].substring else { continue }
                    let command = String(task)
                    let native = NativeRuleAction(command)
                    guard explicit || native != nil || body.range(of: #"(?i)^(when|whenever|if|on) |="#, options: .regularExpression) != nil else { continue }
                    self = .save(.sound(cue), native?.rawValue ?? command)
                    return
                }
            }
        }
        let conditional = normalized.hasPrefix("when ") && normalized.contains(",") && !body.hasSuffix("?")
        let standingPreference = normalized.hasPrefix("prefer ") && !body.hasSuffix("?")
        if explicit || conditional || standingPreference || normalized.hasPrefix("always ") ||
            normalized.hasPrefix("never ") || normalized.hasPrefix("whenever ") {
            self = .save(.instruction, body)
            return
        }
        return nil
    }
}

// These state changes are handled locally. All other tasks use the normal request router.
enum NativeRuleAction: String {
    case exit = "Exit full screen"
    case enter = "Enter full screen"
    case dismiss = "Dismiss reply"
    case stop = "Stop listening"

    init?(_ task: String) {
        switch RuleTrigger.normalized(task).replacingOccurrences(of: "-", with: " ")
            .replacingOccurrences(of: "fullscreen", with: "full screen") {
        case "exit full screen", "exit full screen mode", "leave full screen", "un full screen",
             "unfull screen", "get out of full screen": self = .exit
        case "enter full screen", "go full screen", "full screen": self = .enter
        case "dismiss reply", "dismiss the reply", "hide the reply": self = .dismiss
        case "stop listening": self = .stop
        default: return nil
        }
    }
}

@MainActor
extension NativeControl {
    // A saved gesture requests a state, never a toggle. A second snap is a no-op.
    static func setFullScreen(_ enabled: Bool) throws -> Bool {
        guard AXIsProcessTrusted() else { throw UserIssue("Enable Accessibility in Doom's Magic → Permissions.") }
        let workspace = NSWorkspace.shared
        guard let pid = workspace.frontmostApplication?.processIdentifier, pid != getpid(),
              let window = focusedWindow(pid) else { throw UserIssue("Bring a window to the front.") }
        let attribute = "AXFullScreen" as CFString
        var current: CFTypeRef?
        guard AXUIElementCopyAttributeValue(window, attribute, &current) == .success,
              let state = current as? Bool else { throw UserIssue("This window doesn’t support full screen.") }
        guard state != enabled else { return false }
        var writable = DarwinBoolean(false)
        guard AXUIElementIsAttributeSettable(window, attribute, &writable) == .success, writable.boolValue,
              let focused = focusedWindow(pid), CFEqual(focused, window),
              workspace.frontmostApplication?.processIdentifier == pid,
              AXUIElementSetAttributeValue(window, attribute, enabled as CFBoolean) == .success else {
            throw UserIssue("Couldn’t change full screen in the focused window.")
        }
        return true
    }
}
