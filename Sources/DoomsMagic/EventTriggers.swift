import Foundation

struct TriggerTargetContext: Equatable, Codable, Hashable, Sendable {
    var appName: String?
    var bundleIdentifier: String?
    var windowTitle: String?
    var documentIdentifier: String?

    init(
        appName: String? = nil,
        bundleIdentifier: String? = nil,
        windowTitle: String? = nil,
        documentIdentifier: String? = nil
    ) {
        self.appName = appName
        self.bundleIdentifier = bundleIdentifier
        self.windowTitle = windowTitle
        self.documentIdentifier = documentIdentifier
    }

    var isEmpty: Bool {
        appName == nil && bundleIdentifier == nil && windowTitle == nil && documentIdentifier == nil
    }

    func matches(_ active: TriggerTargetContext) -> Bool {
        if let appName, !Self.equal(appName, active.appName) { return false }
        if let bundleIdentifier, !Self.equal(bundleIdentifier, active.bundleIdentifier) { return false }
        if let windowTitle, !Self.equal(windowTitle, active.windowTitle) { return false }
        if let documentIdentifier, !Self.equal(documentIdentifier, active.documentIdentifier) { return false }
        return true
    }

    private static func equal(_ expected: String, _ actual: String?) -> Bool {
        guard let actual else { return false }
        return expected.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            == actual.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }
}

struct VisualStateEvent: Identifiable, Equatable, Codable, Sendable {
    var id: UUID
    var subject: String?
    var state: String
    var confidence: Double
    var certainty: SignalCertainty
    var timestamp: Double
    var sourceApp: String?
    var uncertaintyNote: String?

    init(
        id: UUID = UUID(),
        subject: String? = nil,
        state: String,
        confidence: Double,
        certainty: SignalCertainty,
        timestamp: Double,
        sourceApp: String? = nil,
        uncertaintyNote: String? = nil
    ) {
        self.id = id
        self.subject = subject
        self.state = state
        self.confidence = confidence
        self.certainty = certainty
        self.timestamp = timestamp
        self.sourceApp = sourceApp
        self.uncertaintyNote = uncertaintyNote
    }
}

enum TriggerSignal: Equatable, Sendable {
    case audio(AudioTriggerEvent)
    case visual(VisualStateEvent)
    case gameWinner(eventID: UUID, winner: String, move: String, certainty: SignalCertainty, timestamp: Double, uncertaintyNote: String?)

    var id: UUID {
        switch self {
        case .audio(let event): return event.id
        case .visual(let event): return event.id
        case .gameWinner(let eventID, _, _, _, _, _): return eventID
        }
    }

    var timestamp: Double {
        switch self {
        case .audio(let event): return event.timestamp
        case .visual(let event): return event.timestamp
        case .gameWinner(_, _, _, _, let timestamp, _): return timestamp
        }
    }

    var certainty: SignalCertainty {
        switch self {
        case .audio(let event): return event.certainty
        case .visual(let event): return event.certainty
        case .gameWinner(_, _, _, let certainty, _, _): return certainty
        }
    }

    var uncertaintyNote: String? {
        switch self {
        case .audio(let event): return event.uncertaintyNote
        case .visual(let event): return event.uncertaintyNote
        case .gameWinner(_, _, _, _, _, let note): return note
        }
    }
}

enum EventCondition: Equatable, Codable, Hashable, Sendable {
    case audio(AudioCueKind, minimumCertainty: SignalCertainty = .moderate)
    case visualState(subject: String?, state: String, minimumCertainty: SignalCertainty = .moderate)
    case gameWinner(player: String, minimumCertainty: SignalCertainty = .moderate)

    var minimumCertainty: SignalCertainty {
        switch self {
        case .audio(_, let min), .visualState(_, _, let min), .gameWinner(_, let min):
            return min
        }
    }

    func matchesKind(_ signal: TriggerSignal) -> Bool {
        switch (self, signal) {
        case (.audio(let cue, _), .audio(let event)):
            return cue == event.cue
        case (.visualState(let expectedSubject, let expectedState, _), .visual(let event)):
            let stateMatches = Self.normalized(expectedState) == Self.normalized(event.state)
            guard stateMatches else { return false }
            if let expectedSubject {
                guard let actualSubject = event.subject else { return false }
                return Self.normalized(expectedSubject) == Self.normalized(actualSubject)
            }
            return true
        case (.gameWinner(let expectedPlayer, _), .gameWinner(_, let actualWinner, _, _, _, _)):
            return Self.normalized(expectedPlayer) == Self.normalized(actualWinner)
        default:
            return false
        }
    }

    private static func normalized(_ text: String) -> String {
        text.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    }
}

enum ConsequentialActionClassifier {
    private static let consequentialPatterns = [
        #"\bsend\b"#,
        #"\bhit\s+send\b"#,
        #"\bsubmit\b"#,
        #"\bdelete\b"#,
        #"\bremove\b"#,
        #"\berase\b"#,
        #"\btrash\b"#,
        #"\bpurchase\b"#,
        #"\bbuy\b"#,
        #"\bpay\b"#,
        #"\bcheckout\b"#,
        #"\border\b"#,
        #"\bpost\b"#,
        #"\bpublish\b"#,
        #"\btweet\b"#,
        #"\btransfer\b"#,
        #"\bwire\b"#,
        #"\bmerge\b"#,
        #"\bdeploy\b"#,
        #"\bshare\s+publicly\b"#
    ]

    static func requiresReview(for action: String) -> Bool {
        let lower = action.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !lower.isEmpty else { return false }
        for pattern in consequentialPatterns {
            if lower.range(of: pattern, options: .regularExpression) != nil {
                return true
            }
        }
        return false
    }
}

struct EventTrigger: Identifiable, Equatable, Codable, Sendable {
    var id: UUID
    var condition: EventCondition
    var action: String
    var enabled: Bool
    var oneShot: Bool
    var cooldown: Double
    var expectedTarget: TriggerTargetContext?
    var requiresReviewOverride: Bool?

    init(
        id: UUID = UUID(),
        condition: EventCondition,
        action: String,
        enabled: Bool = true,
        oneShot: Bool = false,
        cooldown: Double = 0.8,
        expectedTarget: TriggerTargetContext? = nil,
        requiresReviewOverride: Bool? = nil
    ) {
        self.id = id
        self.condition = condition
        self.action = action
        self.enabled = enabled
        self.oneShot = oneShot
        self.cooldown = cooldown
        self.expectedTarget = expectedTarget
        self.requiresReviewOverride = requiresReviewOverride
    }

    var requiresReview: Bool {
        requiresReviewOverride ?? ConsequentialActionClassifier.requiresReview(for: action)
    }

    static func from(rule: Rule, expectedTarget: TriggerTargetContext? = nil) -> EventTrigger? {
        guard case .sound(let cue) = rule.trigger else { return nil }
        return EventTrigger(
            id: rule.id,
            condition: .audio(AudioCueKind(cue), minimumCertainty: .moderate),
            action: rule.task,
            enabled: rule.enabled,
            expectedTarget: expectedTarget
        )
    }
}

enum TriggerRejectionReason: Equatable, Sendable {
    case duplicateEvent(UUID)
    case suppressed(String)
    case noMatchingTrigger
    case triggerPaused(UUID)
    case insufficientCertainty(actual: SignalCertainty, required: SignalCertainty, note: String?)
    case cooldownActive(remaining: Double)
    case targetChanged(expected: TriggerTargetContext, actual: TriggerTargetContext)
    case cancelled
}

struct TriggerTrace: Identifiable, Equatable, Sendable {
    var id: UUID
    var triggerID: UUID?
    var transientTimestamp: Double
    var markerTimestamp: Double?
    var reviewRequired: Bool
    var reviewApproved: Bool?
    var dispatchedTimestamp: Double?
    var observedOutcome: String?
    var sentFeedbackObserved: Bool
    var certainty: SignalCertainty
    var uncertaintyNote: String?

    init(
        id: UUID,
        triggerID: UUID? = nil,
        transientTimestamp: Double,
        markerTimestamp: Double? = nil,
        reviewRequired: Bool = false,
        reviewApproved: Bool? = nil,
        dispatchedTimestamp: Double? = nil,
        observedOutcome: String? = nil,
        sentFeedbackObserved: Bool = false,
        certainty: SignalCertainty,
        uncertaintyNote: String? = nil
    ) {
        self.id = id
        self.triggerID = triggerID
        self.transientTimestamp = transientTimestamp
        self.markerTimestamp = markerTimestamp
        self.reviewRequired = reviewRequired
        self.reviewApproved = reviewApproved
        self.dispatchedTimestamp = dispatchedTimestamp
        self.observedOutcome = observedOutcome
        self.sentFeedbackObserved = sentFeedbackObserved
        self.certainty = certainty
        self.uncertaintyNote = uncertaintyNote
    }
}

enum TriggerDispatchDecision: Equatable, Sendable {
    case fire(trigger: EventTrigger, signal: TriggerSignal, requiresReview: Bool, trace: TriggerTrace)
    case rejected(reason: TriggerRejectionReason, trace: TriggerTrace)
}

@MainActor
final class EventTriggerEngine {
    private(set) var triggers: [EventTrigger] = []
    private(set) var traces: [TriggerTrace] = []
    private(set) var isSuppressed = false
    private(set) var suppressionReason: String?
    private var consumedEventIDs: Set<UUID> = []
    private var lastFiredByTrigger: [UUID: Double] = [:]
    private var pendingReview: [UUID: (trigger: EventTrigger, signal: TriggerSignal)] = [:]

    var pendingReviewIDs: Set<UUID> { Set(pendingReview.keys) }

    func register(_ trigger: EventTrigger) {
        if let index = triggers.firstIndex(where: { $0.id == trigger.id }) {
            triggers[index] = trigger
        } else {
            triggers.append(trigger)
        }
    }

    func sync(rules: [Rule]) {
        let ruleTriggers = rules.compactMap { EventTrigger.from(rule: $0) }
        let ruleIDs = Set(ruleTriggers.map(\.id))
        triggers.removeAll { !ruleIDs.contains($0.id) }
        for item in ruleTriggers {
            register(item)
        }
    }

    func pause(id: UUID) {
        guard let index = triggers.firstIndex(where: { $0.id == id }) else { return }
        triggers[index].enabled = false
    }

    func resume(id: UUID) {
        guard let index = triggers.firstIndex(where: { $0.id == id }) else { return }
        triggers[index].enabled = true
    }

    func remove(id: UUID) {
        triggers.removeAll { $0.id == id }
        lastFiredByTrigger.removeValue(forKey: id)
        for (signalID, item) in pendingReview where item.trigger.id == id {
            pendingReview.removeValue(forKey: signalID)
            updateTrace(signalID: signalID) { trace in
                trace.reviewApproved = false
                trace.observedOutcome = "cancelled: trigger removed"
            }
        }
    }

    func setSuppressed(_ value: Bool, reason: String? = nil) {
        isSuppressed = value
        suppressionReason = value ? (reason ?? "suppressed") : nil
    }

    func cancelPending() {
        let ids = Array(pendingReview.keys)
        pendingReview.removeAll()
        for signalID in ids {
            updateTrace(signalID: signalID) { trace in
                trace.reviewApproved = false
                trace.observedOutcome = "cancelled before commitment"
            }
        }
    }

    func evaluate(
        _ signal: TriggerSignal,
        activeTarget: TriggerTargetContext = TriggerTargetContext(),
        now: Double? = nil
    ) -> TriggerDispatchDecision {
        let markerTime = now ?? signal.timestamp
        var trace = TriggerTrace(
            id: signal.id,
            transientTimestamp: signal.timestamp,
            markerTimestamp: markerTime,
            certainty: signal.certainty,
            uncertaintyNote: signal.uncertaintyNote
        )

        if consumedEventIDs.contains(signal.id) {
            trace.observedOutcome = "ignored duplicate event"
            traces.append(trace)
            return .rejected(reason: .duplicateEvent(signal.id), trace: trace)
        }

        if isSuppressed {
            let reason = suppressionReason ?? "monitoring suppressed"
            trace.observedOutcome = "suppressed: \(reason)"
            traces.append(trace)
            return .rejected(reason: .suppressed(reason), trace: trace)
        }

        let candidates = triggers.filter { $0.condition.matchesKind(signal) }
        guard !candidates.isEmpty else {
            trace.observedOutcome = "no matching trigger"
            traces.append(trace)
            return .rejected(reason: .noMatchingTrigger, trace: trace)
        }

        guard let triggerIndex = triggers.firstIndex(where: { $0.enabled && $0.condition.matchesKind(signal) }) else {
            let pausedID = candidates[0].id
            trace.triggerID = pausedID
            trace.observedOutcome = "trigger paused"
            traces.append(trace)
            return .rejected(reason: .triggerPaused(pausedID), trace: trace)
        }

        let trigger = triggers[triggerIndex]
        trace.triggerID = trigger.id

        if signal.certainty < trigger.condition.minimumCertainty {
            trace.observedOutcome = "below required certainty"
            traces.append(trace)
            return .rejected(
                reason: .insufficientCertainty(
                    actual: signal.certainty,
                    required: trigger.condition.minimumCertainty,
                    note: signal.uncertaintyNote
                ),
                trace: trace
            )
        }

        if let expected = trigger.expectedTarget, !expected.isEmpty, !expected.matches(activeTarget) {
            trace.observedOutcome = "rejected: active target changed"
            traces.append(trace)
            return .rejected(reason: .targetChanged(expected: expected, actual: activeTarget), trace: trace)
        }

        if let lastTime = lastFiredByTrigger[trigger.id] {
            let elapsed = markerTime - lastTime
            if elapsed < trigger.cooldown {
                let remaining = max(0, trigger.cooldown - elapsed)
                trace.observedOutcome = "rejected: cooldown active"
                traces.append(trace)
                return .rejected(reason: .cooldownActive(remaining: remaining), trace: trace)
            }
        }

        // One authorized event fires at most once.
        consumedEventIDs.insert(signal.id)
        lastFiredByTrigger[trigger.id] = markerTime
        if trigger.oneShot {
            triggers[triggerIndex].enabled = false
        }

        let needsReview = trigger.requiresReview
        trace.reviewRequired = needsReview
        if needsReview {
            pendingReview[signal.id] = (trigger, signal)
            trace.observedOutcome = "stopped before commitment; awaiting user review"
        } else {
            trace.dispatchedTimestamp = markerTime
            trace.observedOutcome = "dispatched harmless action"
        }
        traces.append(trace)
        return .fire(trigger: trigger, signal: signal, requiresReview: needsReview, trace: trace)
    }

    func approvePending(
        signalID: UUID,
        activeTarget: TriggerTargetContext = TriggerTargetContext(),
        at time: Double
    ) -> TriggerDispatchDecision {
        guard let item = pendingReview.removeValue(forKey: signalID) else {
            let trace = TriggerTrace(
                id: signalID,
                transientTimestamp: time,
                markerTimestamp: time,
                observedOutcome: "approval rejected: already consumed or cancelled",
                certainty: .uncertain
            )
            traces.append(trace)
            return .rejected(reason: .duplicateEvent(signalID), trace: trace)
        }

        if let expected = item.trigger.expectedTarget, !expected.isEmpty, !expected.matches(activeTarget) {
            updateTrace(signalID: signalID) { trace in
                trace.reviewApproved = false
                trace.observedOutcome = "approval aborted: active target changed"
            }
            let updated = traces.last(where: { $0.id == signalID }) ?? TriggerTrace(
                id: signalID,
                triggerID: item.trigger.id,
                transientTimestamp: item.signal.timestamp,
                markerTimestamp: time,
                reviewRequired: true,
                reviewApproved: false,
                observedOutcome: "approval aborted: active target changed",
                certainty: item.signal.certainty
            )
            return .rejected(reason: .targetChanged(expected: expected, actual: activeTarget), trace: updated)
        }

        updateTrace(signalID: signalID) { trace in
            trace.reviewApproved = true
            trace.dispatchedTimestamp = time
            trace.observedOutcome = "approved by user for single execution"
        }
        let updated = traces.last(where: { $0.id == signalID }) ?? TriggerTrace(
            id: signalID,
            triggerID: item.trigger.id,
            transientTimestamp: item.signal.timestamp,
            markerTimestamp: time,
            reviewRequired: true,
            reviewApproved: true,
            dispatchedTimestamp: time,
            observedOutcome: "approved by user for single execution",
            certainty: item.signal.certainty
        )
        return .fire(trigger: item.trigger, signal: item.signal, requiresReview: false, trace: updated)
    }

    func denyPending(signalID: UUID, at time: Double) {
        pendingReview.removeValue(forKey: signalID)
        updateTrace(signalID: signalID) { trace in
            trace.reviewApproved = false
            trace.observedOutcome = "denied by user at \(String(format: "%.3f", time))s"
        }
    }

    func recordOutcome(signalID: UUID, outcome: String, sentFeedbackObserved: Bool = false) {
        updateTrace(signalID: signalID) { trace in
            trace.observedOutcome = outcome
            trace.sentFeedbackObserved = sentFeedbackObserved
        }
    }

    private func updateTrace(signalID: UUID, mutate: (inout TriggerTrace) -> Void) {
        guard let index = traces.lastIndex(where: { $0.id == signalID }) else { return }
        mutate(&traces[index])
    }
}
