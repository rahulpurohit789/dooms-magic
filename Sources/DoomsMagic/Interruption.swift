import Foundation

enum Interruption: Equatable, Sendable {
    case stopTask(target: String?)
    case stopAll
    case emergencyStop
    case pause
    case handBack
    case endVoice
    case contextCheck

    struct Effect: Equatable, Sendable {
        let cancelActiveWorker: Bool
        let cancelAllWorkers: Bool
        let stopVoice: Bool
        let silenceReply: Bool
        let dismissPendingApproval: Bool
        let preserveOverlays: Bool
        let leaveFieldAvailable: Bool
        let undoesHostActions: Bool
        let durable: Bool
        let fieldLabel: String
    }

    var effect: Effect {
        switch self {
        case .stopTask:
            return Effect(
                cancelActiveWorker: true,
                cancelAllWorkers: false,
                stopVoice: false,
                silenceReply: true,
                dismissPendingApproval: true,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: true,
                fieldLabel: "Control computer"
            )
        case .stopAll:
            return Effect(
                cancelActiveWorker: true,
                cancelAllWorkers: true,
                stopVoice: false,
                silenceReply: true,
                dismissPendingApproval: true,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: true,
                fieldLabel: "Control computer"
            )
        case .emergencyStop:
            return Effect(
                cancelActiveWorker: true,
                cancelAllWorkers: true,
                stopVoice: true,
                silenceReply: true,
                dismissPendingApproval: true,
                preserveOverlays: false,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: true,
                fieldLabel: "Control computer"
            )
        case .pause:
            return Effect(
                cancelActiveWorker: false,
                cancelAllWorkers: false,
                stopVoice: false,
                silenceReply: true,
                dismissPendingApproval: false,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: false,
                fieldLabel: "Paused"
            )
        case .handBack:
            return Effect(
                cancelActiveWorker: false,
                cancelAllWorkers: false,
                stopVoice: false,
                silenceReply: false,
                dismissPendingApproval: false,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: false,
                fieldLabel: "Control computer"
            )
        case .endVoice:
            return Effect(
                cancelActiveWorker: false,
                cancelAllWorkers: false,
                stopVoice: true,
                silenceReply: true,
                dismissPendingApproval: false,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: true,
                fieldLabel: "Control computer"
            )
        case .contextCheck:
            return Effect(
                cancelActiveWorker: false,
                cancelAllWorkers: false,
                stopVoice: false,
                silenceReply: false,
                dismissPendingApproval: false,
                preserveOverlays: true,
                leaveFieldAvailable: true,
                undoesHostActions: false,
                durable: false,
                fieldLabel: "Control computer"
            )
        }
    }

    static func parse(_ input: String) -> Interruption? {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }

        let stripped = stripLeadingAddress(trimmed)
        let normalized = normalize(stripped)
        guard !normalized.isEmpty else { return nil }

        if matchesContextCheck(normalized) {
            return .contextCheck
        }

        if matchesEmergencyStop(normalized) {
            return .emergencyStop
        }

        if matchesEndVoice(normalized) {
            return .endVoice
        }

        if matchesStopAll(normalized) {
            return .stopAll
        }

        if matchesHandBack(normalized) {
            return .handBack
        }

        if matchesPause(normalized) {
            return .pause
        }

        if let target = matchStopTask(original: stripped, normalized: normalized) {
            return .stopTask(target: target.isEmpty ? nil : target)
        }

        return nil
    }

    private static func stripLeadingAddress(_ text: String) -> String {
        let name = #"(?:"# + AppName.pattern + #"|skydive)[,.\s]+"#
        let pattern = #"(?i)^(?:hey|ok|okay|yo|please|uh|um)[,.\s]+(?:"# + name + ")?|^" + name
        var current = text
        while let range = current.range(of: pattern, options: .regularExpression) {
            let next = String(current[range.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
            if next == current { break }
            current = next
        }
        return current
    }

    private static func normalize(_ text: String) -> String {
        let lowered = text.lowercased()
            .replacingOccurrences(of: "’", with: "'")
            .replacingOccurrences(of: "‘", with: "'")
        let cleaned = lowered.replacingOccurrences(
            of: #"[^a-z0-9'\s]"#,
            with: " ",
            options: .regularExpression
        )
        return cleaned
            .split(whereSeparator: \.isWhitespace)
            .joined(separator: " ")
    }

    private static func matchesContextCheck(_ text: String) -> Bool {
        let exact: Set<String> = [
            "did you know what we were just talking about",
            "do you know what we were just talking about",
            "do you remember what we were just talking about",
            "do you remember what we were talking about",
            "what were we just talking about",
            "what were we talking about",
            "do you remember what we were doing",
            "what were we just doing",
            "did you lose context",
            "did you miss the context"
        ]
        if exact.contains(text) { return true }
        let pattern = #"^(?:do|did) you (?:know|remember) what we were (?:just )?(?:talking about|working on|doing)$"#
        return text.range(of: pattern, options: .regularExpression) != nil
    }

    private static func matchesEmergencyStop(_ text: String) -> Bool {
        let exact: Set<String> = [
            "emergency stop",
            "kill all",
            "hard stop"
        ]
        return exact.contains(text)
    }

    private static func matchesEndVoice(_ text: String) -> Bool {
        let exact: Set<String> = [
            "hang up",
            "hang up now",
            "end the call",
            "end call",
            "end voice",
            "end voice mode",
            "stop listening",
            "turn off mic",
            "turn off microphone",
            "turn off the mic",
            "turn off the microphone",
            "mute mic",
            "mute microphone",
            "disconnect",
            "disconnect voice",
            "disconnect now",
            "can we hang up",
            "can we hang up and end the call",
            "could we hang up and end the call",
            "let's hang up",
            "lets hang up",
            "let's hang up and end the call",
            "lets hang up and end the call",
            "please hang up",
            "hang up and end the call"
        ]
        if exact.contains(text) { return true }
        let pattern = #"^(?:(?:can|could|shall) (?:we|you) |let'?s |please )?(?:hang up(?: and end (?:the )?call)?|end (?:the )?(?:call|voice(?: mode| session)?)|stop listening|disconnect(?: voice)?)(?: please| now)?$"#
        return text.range(of: pattern, options: .regularExpression) != nil
    }

    private static func matchesStopAll(_ text: String) -> Bool {
        let exact: Set<String> = [
            "stop all",
            "stop everything",
            "cancel all",
            "cancel everything",
            "abort all",
            "abort everything",
            "stop all tasks",
            "cancel all tasks"
        ]
        return exact.contains(text)
    }

    private static func matchesHandBack(_ text: String) -> Bool {
        let exact: Set<String> = [
            "hand back",
            "hand control back",
            "hand back control",
            "give me control",
            "give me back control",
            "give control back",
            "i'll take over",
            "ill take over",
            "i will take over",
            "let me take over",
            "take over",
            "my turn",
            "i got it",
            "i've got it",
            "ive got it",
            "i'll drive",
            "i will drive",
            "let me drive"
        ]
        return exact.contains(text)
    }

    private static func matchesPause(_ text: String) -> Bool {
        let exact: Set<String> = [
            "pause",
            "pause task",
            "pause working",
            "pause for a second",
            "pause for a sec",
            "hold on",
            "hold on a second",
            "hold on a sec",
            "wait",
            "wait a second",
            "wait a sec",
            "wait a moment",
            "one second",
            "one sec",
            "freeze"
        ]
        return exact.contains(text)
    }

    private static func matchStopTask(original: String, normalized: String) -> String? {
        let bare: Set<String> = [
            "stop",
            "stop it",
            "stop that",
            "stop now",
            "stop please",
            "stop working",
            "stop the task",
            "stop task",
            "stop this",
            "cancel",
            "cancel it",
            "cancel that",
            "cancel task",
            "cancel the task",
            "abort",
            "abort task",
            "abort the task",
            "never mind",
            "nevermind"
        ]
        if bare.contains(normalized) { return "" }

        // Reject host-domain media/calendar commands so "stop the music" or "cancel the meeting"
        // continue to route to their normal handlers.
        let excludedTargets = [
            "music", "song", "track", "playlist", "video", "movie", "playback", "audio",
            "timer", "alarm", "meeting", "event", "appointment", "calendar", "recording",
            "download", "export"
        ]

        let prefixPattern = #"(?i)^(?:please\s+)?(?:stop|cancel|abort)\s+(.+?)(?:\s+please|\s+now)?[.!?]*$"#
        guard let regex = try? NSRegularExpression(pattern: prefixPattern),
              let match = regex.firstMatch(in: original, range: NSRange(original.startIndex..., in: original)),
              let targetRange = Range(match.range(at: 1), in: original)
        else { return nil }

        let rawTarget = String(original[targetRange]).trimmingCharacters(in: .whitespacesAndNewlines)
        let normTarget = normalize(rawTarget)
        guard !normTarget.isEmpty else { return "" }

        let tokens = normTarget.split(separator: " ").map(String.init)
        if let first = tokens.first, excludedTargets.contains(first) { return nil }
        if tokens.count >= 2, tokens[0] == "the" || tokens[0] == "my" || tokens[0] == "this",
           excludedTargets.contains(tokens[1]) {
            return nil
        }

        // Targeted task stops like "stop drawing in Excalidraw" or "stop editing"
        let actionPrefixes = [
            "drawing", "painting", "typing", "clicking", "scrolling", "editing",
            "moving", "playing", "running", "searching", "writing", "working"
        ]
        if let first = tokens.first, actionPrefixes.contains(first) {
            return rawTarget
        }

        return nil
    }
}

struct EscapeKeyHandler: Equatable, Sendable {
    struct Context: Equatable, Sendable {
        let compact: Bool
        let hasCaretFocus: Bool
        let draftIsEmpty: Bool
        let hasActiveTask: Bool
        let isListening: Bool

        init(
            compact: Bool,
            hasCaretFocus: Bool = false,
            draftIsEmpty: Bool = true,
            hasActiveTask: Bool = false,
            isListening: Bool = false
        ) {
            self.compact = compact
            self.hasCaretFocus = hasCaretFocus
            self.draftIsEmpty = draftIsEmpty
            self.hasActiveTask = hasActiveTask
            self.isListening = isListening
        }
    }

    enum Decision: Equatable, Sendable {
        case clearDraft(hint: String)
        case foldField
        case stopActive
        case emergencyStop
        case hideOverlay
    }

    let doubleTapWindow: TimeInterval
    private(set) var lastEscapeTimestamp: TimeInterval?

    init(doubleTapWindow: TimeInterval = 1.0) {
        self.doubleTapWindow = max(0.1, doubleTapWindow)
    }

    mutating func reset() {
        lastEscapeTimestamp = nil
    }

    mutating func handleEscape(at now: TimeInterval, context: Context) -> Decision {
        if let previous = lastEscapeTimestamp, now >= previous, (now - previous) <= doubleTapWindow {
            lastEscapeTimestamp = nil
            return .emergencyStop
        }
        lastEscapeTimestamp = now

        if !context.compact {
            if context.hasCaretFocus && !context.draftIsEmpty {
                let hint = context.hasActiveTask
                    ? "Draft cleared. Press Esc again within 1s or click Stop to cancel active work."
                    : ""
                return .clearDraft(hint: hint)
            }
            return .foldField
        }

        if context.hasActiveTask || context.isListening {
            return .stopActive
        }

        return .hideOverlay
    }
}

@MainActor
final class HumanTakeoverTracker {
    enum UserInputKind: Equatable, Sendable {
        case pointerMove
        case keyPress
        case appSwitch
    }

    enum ControlOwner: Equatable, Sendable {
        case assistant
        case userTemporary(until: TimeInterval, lastInput: UserInputKind)
        case userDurable
    }

    let cooldown: TimeInterval
    private(set) var owner: ControlOwner = .assistant
    private(set) var takeoverCount = 0

    init(cooldown: TimeInterval = 1.5) {
        self.cooldown = max(0.05, cooldown)
    }

    func recordUserInput(_ kind: UserInputKind, at now: TimeInterval) {
        if case .userDurable = owner { return }
        takeoverCount += 1
        owner = .userTemporary(until: now + cooldown, lastInput: kind)
    }

    func recordExplicitStop() {
        owner = .userDurable
    }

    func beginNewTask() {
        owner = .assistant
    }

    @discardableResult
    func evaluate(at now: TimeInterval) -> ControlOwner {
        if case .userTemporary(let until, _) = owner, now >= until {
            owner = .assistant
        }
        return owner
    }

    func canAssistantAct(at now: TimeInterval) -> Bool {
        evaluate(at: now) == .assistant
    }
}

struct OperationToken: Equatable, Hashable, Sendable {
    let workerID: UUID
    let generation: UInt64
    let globalEpoch: UInt64
    let taskID: UUID
}

enum InvalidationReason: String, Equatable, Sendable {
    case stopped
    case cancelled
    case superseded
    case timedOut
    case disconnected
    case emergencyStop
}

struct StaleResultError: Error, LocalizedError, Equatable, Sendable {
    let token: OperationToken
    let reason: InvalidationReason

    var errorDescription: String? {
        "Ignored late result for invalidated operation (\(reason.rawValue))."
    }
}

@MainActor
final class OperationGuard {
    private var workerGenerations: [UUID: UInt64] = [:]
    private var workerReasons: [UUID: InvalidationReason] = [:]
    private var globalEpoch: UInt64 = 0
    private var globalReason: InvalidationReason = .stopped
    private(set) var discardedLateResultCount = 0

    func begin(for workerID: UUID) -> OperationToken {
        let next = (workerGenerations[workerID] ?? 0) + 1
        workerGenerations[workerID] = next
        workerReasons.removeValue(forKey: workerID)
        return OperationToken(
            workerID: workerID,
            generation: next,
            globalEpoch: globalEpoch,
            taskID: UUID()
        )
    }

    func invalidate(workerID: UUID, reason: InvalidationReason) {
        workerGenerations[workerID] = (workerGenerations[workerID] ?? 0) + 1
        workerReasons[workerID] = reason
    }

    func invalidateAll(reason: InvalidationReason) {
        globalEpoch += 1
        globalReason = reason
        for workerID in workerGenerations.keys {
            workerGenerations[workerID] = (workerGenerations[workerID] ?? 0) + 1
            workerReasons[workerID] = reason
        }
    }

    func isCurrent(_ token: OperationToken) -> Bool {
        token.globalEpoch == globalEpoch && workerGenerations[token.workerID] == token.generation
    }

    func accept<T>(_ value: T, for token: OperationToken) -> Result<T, StaleResultError> {
        guard isCurrent(token) else {
            discardedLateResultCount += 1
            let reason = workerReasons[token.workerID] ?? globalReason
            return .failure(StaleResultError(token: token, reason: reason))
        }
        return .success(value)
    }
}
