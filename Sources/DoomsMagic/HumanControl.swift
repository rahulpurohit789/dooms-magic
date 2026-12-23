import AppKit
import Carbon.HIToolbox
import Foundation

enum PrivacyPauseReason: Equatable, Sendable {
    case secureInputActive
    case signInPrompt(String)
    case userRequested

    var message: String {
        switch self {
        case .secureInputActive:
            return "Paused while macOS Secure Input is active. Resume when finished."
        case .signInPrompt:
            return "Paused for private sign-in. Sign in yourself, then resume."
        case .userRequested:
            return "Paused for privacy. Resume when ready."
        }
    }
}

enum StopSource: Equatable, Sendable {
    case dedicatedStopControl
    case spokenCommand(String)
    case keyboardShortcut
}

enum ContentionReason: Equatable, Sendable {
    case humanPointerMoved(distance: Double)
    case humanMouseClick
    case humanKeyInput
    case frontmostAppChanged(expectedPID: pid_t, actualPID: pid_t)
    case humanRequestedRelease(String)

    var message: String {
        switch self {
        case .humanPointerMoved:
            return "Yielded pointer because you moved the mouse."
        case .humanMouseClick:
            return "Yielded pointer because you clicked."
        case .humanKeyInput:
            return "Yielded control because you are typing."
        case .frontmostAppChanged:
            return "Yielded control because the active app changed."
        case .humanRequestedRelease:
            return "Released pointer control."
        }
    }
}

enum ControlOwner: Equatable, Sendable {
    case idle
    case human(displayID: CGDirectDisplayID?)
    case assistant(workerID: UUID, targetPID: pid_t?, displayID: CGDirectDisplayID)
    case pausedForPrivacy(PrivacyPauseReason)
    case stopped(StopSource)
}

enum ControlReleaseIntent: Equatable, Sendable {
    case stopTask(phrase: String)
    case releasePointer(phrase: String)
    case privateSignIn(phrase: String)
}

enum ControlDecision: Equatable, Sendable {
    case allowed
    case yieldToHuman(ContentionReason)
    case pausedForPrivacy(PrivacyPauseReason)
    case stopped(StopSource)
    case busyWithAnotherAssistant(ownerWorkerID: UUID)

    var isAllowed: Bool {
        if case .allowed = self { return true }
        return false
    }

    var issue: UserIssue? {
        switch self {
        case .allowed:
            return nil
        case .yieldToHuman(let reason):
            return UserIssue(reason.message)
        case .pausedForPrivacy(let reason):
            return UserIssue(reason.message)
        case .stopped:
            return UserIssue("Stopped. Send a new request to continue.")
        case .busyWithAnotherAssistant:
            return UserIssue("Another assistant currently owns desktop input.")
        }
    }
}

struct PointerContentionEvent: Equatable, Sendable {
    let reason: ContentionReason
    let displayID: CGDirectDisplayID?
    let workerID: UUID?
    let timestamp: ContinuousClock.Instant
    let releaseNotice: String
}

struct ControlTimelineEvent: Equatable, Sendable {
    enum Kind: String, Equatable, Sendable {
        case assistantStarted
        case hostChangeCommitted
        case releaseRequested
        case contentionDetected
        case targetChanged
        case privacyPaused
        case privacyResumed
        case dedicatedStopPressed
        case stopCompleted
    }

    let kind: Kind
    let at: ContinuousClock.Instant
    let workerID: UUID?
    let displayID: CGDirectDisplayID?
    let detail: String
}

struct ControlHandoffComparison: Equatable, Sendable {
    let lastHostChangeAt: ContinuousClock.Instant?
    let releaseRequestAt: ContinuousClock.Instant?
    let targetChangedAt: ContinuousClock.Instant?
    let stopPressedAt: ContinuousClock.Instant?
    let stopCompletedAt: ContinuousClock.Instant?

    var spokenHandoffDelay: Duration? {
        guard let releaseRequestAt, let targetChangedAt, targetChangedAt >= releaseRequestAt else { return nil }
        return releaseRequestAt.duration(to: targetChangedAt)
    }

    var postRequestHostDrift: Duration? {
        guard let releaseRequestAt, let lastHostChangeAt else { return nil }
        guard lastHostChangeAt > releaseRequestAt else { return .zero }
        return releaseRequestAt.duration(to: lastHostChangeAt)
    }

    var postStopHostDrift: Duration? {
        guard let stopPressedAt, let lastHostChangeAt else { return nil }
        guard lastHostChangeAt > stopPressedAt else { return .zero }
        return stopPressedAt.duration(to: lastHostChangeAt)
    }

    var dedicatedStopLatency: Duration? {
        guard let stopPressedAt, let stopCompletedAt, stopCompletedAt >= stopPressedAt else { return nil }
        return stopPressedAt.duration(to: stopCompletedAt)
    }

    var dedicatedStopWasFaster: Bool? {
        guard let stopLatency = dedicatedStopLatency, let handoffDelay = spokenHandoffDelay else { return nil }
        return stopLatency < handoffDelay
    }
}

@MainActor
final class HumanControlCoordinator: ObservableObject {
    @Published private(set) var owner: ControlOwner = .idle
    @Published private(set) var lastContention: PointerContentionEvent?
    @Published private(set) var releasePrompt: String?
    @Published private(set) var timeline: [ControlTimelineEvent] = []

    let pointerMoveThreshold: Double
    let humanCooldown: Duration

    private let clock: () -> ContinuousClock.Instant
    private let secureInputCheck: () -> Bool
    private var lastHumanActivityAt: ContinuousClock.Instant?
    private var lastHumanReason: ContentionReason = .humanPointerMoved(distance: 0)
    private var lastAssistantPoint: CGPoint?
    private var lastAssistantDisplayID: CGDirectDisplayID?
    private var sideDeskWorkers: [UUID: CGDirectDisplayID] = [:]

    init(
        pointerMoveThreshold: Double = 24.0,
        humanCooldown: Duration = .seconds(1.5),
        clock: @escaping () -> ContinuousClock.Instant = { ContinuousClock.now },
        secureInputCheck: @escaping () -> Bool = { IsSecureEventInputEnabled() }
    ) {
        self.pointerMoveThreshold = pointerMoveThreshold
        self.humanCooldown = humanCooldown
        self.clock = clock
        self.secureInputCheck = secureInputCheck
    }

    func registerSideDeskWorker(_ workerID: UUID, on displayID: CGDirectDisplayID) {
        sideDeskWorkers[workerID] = displayID
    }

    func unregisterSideDeskWorker(_ workerID: UUID) {
        sideDeskWorkers.removeValue(forKey: workerID)
    }

    func beginAssistantControl(
        workerID: UUID,
        targetPID: pid_t?,
        displayID: CGDirectDisplayID,
        usesSharedInput: Bool,
        initialPoint: CGPoint? = nil
    ) -> ControlDecision {
        let decision = canAssistantAct(
            workerID: workerID,
            expectedPID: targetPID,
            currentFrontPID: targetPID,
            displayID: displayID,
            usesSharedInput: usesSharedInput
        )
        guard decision.isAllowed else { return decision }

        if usesSharedInput {
            owner = .assistant(workerID: workerID, targetPID: targetPID, displayID: displayID)
            lastAssistantPoint = initialPoint
            lastAssistantDisplayID = displayID
            releasePrompt = nil
            appendEvent(.assistantStarted, workerID: workerID, displayID: displayID, detail: "Shared pointer acquired")
        } else {
            registerSideDeskWorker(workerID, on: displayID)
            appendEvent(.assistantStarted, workerID: workerID, displayID: displayID, detail: "Secondary SideDesk surface")
        }
        return .allowed
    }

    func finishAssistantControl(workerID: UUID) {
        sideDeskWorkers.removeValue(forKey: workerID)
        if case .assistant(let currentID, _, _) = owner, currentID == workerID {
            owner = .idle
            lastAssistantPoint = nil
            lastAssistantDisplayID = nil
        }
    }

    func updateAssistantPointer(_ point: CGPoint, on displayID: CGDirectDisplayID) {
        lastAssistantPoint = point
        lastAssistantDisplayID = displayID
    }

    func canAssistantAct(
        workerID: UUID,
        expectedPID: pid_t? = nil,
        currentFrontPID: pid_t? = nil,
        displayID: CGDirectDisplayID,
        usesSharedInput: Bool
    ) -> ControlDecision {
        if case .stopped(let source) = owner {
            return .stopped(source)
        }
        if case .pausedForPrivacy(let reason) = owner {
            return .pausedForPrivacy(reason)
        }
        if usesSharedInput && secureInputCheck() {
            pauseForPrivacy(.secureInputActive)
            return .pausedForPrivacy(.secureInputActive)
        }
        // Non-disruptive SideDesk work does not inject HID events or compete for the shared pointer.
        if !usesSharedInput {
            return .allowed
        }
        if case .assistant(let ownerID, _, _) = owner, ownerID != workerID {
            return .busyWithAnotherAssistant(ownerWorkerID: ownerID)
        }
        if case .human = owner, let lastHumanActivityAt {
            let elapsed = lastHumanActivityAt.duration(to: clock())
            if elapsed < humanCooldown {
                return .yieldToHuman(lastHumanReason)
            }
        }
        if let expectedPID, let currentFrontPID, expectedPID != currentFrontPID {
            let reason = ContentionReason.frontmostAppChanged(expectedPID: expectedPID, actualPID: currentFrontPID)
            recordContention(reason, displayID: displayID, workerID: workerID)
            return .yieldToHuman(reason)
        }
        return .allowed
    }

    func recordHostChange(workerID: UUID, displayID: CGDirectDisplayID, detail: String = "") {
        appendEvent(.hostChangeCommitted, workerID: workerID, displayID: displayID, detail: detail)
    }

    @discardableResult
    func observeHumanPointer(
        at point: CGPoint,
        on displayID: CGDirectDisplayID?,
        buttonDown: Bool = false
    ) -> PointerContentionEvent? {
        guard case .assistant(let workerID, _, let assistantDisplay) = owner else {
            return nil
        }
        let distance: Double
        if let lastAssistantPoint, lastAssistantDisplayID == displayID {
            distance = hypot(Double(point.x - lastAssistantPoint.x), Double(point.y - lastAssistantPoint.y))
        } else {
            distance = pointerMoveThreshold
        }
        guard buttonDown || distance >= pointerMoveThreshold else { return nil }
        let reason: ContentionReason = buttonDown ? .humanMouseClick : .humanPointerMoved(distance: distance)
        return recordContention(reason, displayID: displayID ?? assistantDisplay, workerID: workerID)
    }

    @discardableResult
    func observeHumanTyping(on displayID: CGDirectDisplayID?, activePID: pid_t? = nil) -> PointerContentionEvent? {
        guard case .assistant(let workerID, _, let assistantDisplay) = owner else {
            // Primary display typing while workers only draw into SideDesk is not contention.
            return nil
        }
        return recordContention(.humanKeyInput, displayID: displayID ?? assistantDisplay, workerID: workerID)
    }

    func requestRelease(phrase: String, displayID: CGDirectDisplayID? = nil) {
        let now = clock()
        let activeWorker: UUID?
        if case .assistant(let workerID, _, _) = owner {
            activeWorker = workerID
        } else {
            activeWorker = nil
        }
        appendEvent(.releaseRequested, workerID: activeWorker, displayID: displayID, detail: phrase)
        let reason = ContentionReason.humanRequestedRelease(phrase)
        lastHumanActivityAt = now
        lastHumanReason = reason
        owner = .human(displayID: displayID)
        let event = PointerContentionEvent(
            reason: reason,
            displayID: displayID,
            workerID: activeWorker,
            timestamp: now,
            releaseNotice: "Released pointer control. You have the mouse."
        )
        lastContention = event
        releasePrompt = event.releaseNotice
    }

    func pauseForPrivacy(_ reason: PrivacyPauseReason) {
        owner = .pausedForPrivacy(reason)
        releasePrompt = reason.message
        appendEvent(.privacyPaused, workerID: nil, displayID: nil, detail: reason.message)
    }

    func resumeAfterPrivacyPause() {
        guard case .pausedForPrivacy = owner else { return }
        owner = .idle
        releasePrompt = nil
        appendEvent(.privacyResumed, workerID: nil, displayID: nil, detail: "Resumed by user")
    }

    func recordTargetChange(detail: String, displayID: CGDirectDisplayID? = nil) {
        appendEvent(.targetChanged, workerID: nil, displayID: displayID, detail: detail)
    }

    func pressDedicatedStop(source: StopSource = .dedicatedStopControl, onHalt: (() -> Void)? = nil) {
        appendEvent(.dedicatedStopPressed, workerID: nil, displayID: nil, detail: "Dedicated Stop pressed")
        owner = .stopped(source)
        sideDeskWorkers.removeAll()
        lastAssistantPoint = nil
        lastAssistantDisplayID = nil
        releasePrompt = nil
        onHalt?()
        appendEvent(.stopCompleted, workerID: nil, displayID: nil, detail: "Assistant halted")
    }

    func resetAfterStop() {
        if case .stopped = owner {
            owner = .idle
            releasePrompt = nil
        }
    }

    func handoffComparison() -> ControlHandoffComparison {
        let lastHostChangeAt = timeline.last(where: { $0.kind == .hostChangeCommitted })?.at
        let releaseRequestAt = timeline.last(where: { $0.kind == .releaseRequested })?.at
        let targetChangedAt = timeline.last(where: { $0.kind == .targetChanged })?.at
        let stopPressedAt = timeline.last(where: { $0.kind == .dedicatedStopPressed })?.at
        let stopCompletedAt = timeline.last(where: { $0.kind == .stopCompleted })?.at
        return ControlHandoffComparison(
            lastHostChangeAt: lastHostChangeAt,
            releaseRequestAt: releaseRequestAt,
            targetChangedAt: targetChangedAt,
            stopPressedAt: stopPressedAt,
            stopCompletedAt: stopCompletedAt
        )
    }

    static func detectReleaseIntent(_ input: String) -> ControlReleaseIntent? {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        let lower = trimmed.lowercased()

        let privacyPatterns = [
            #"\bsign[\s-]?in privately\b"#,
            #"\bpause for (?:sign[\s-]?in|login|password)\b"#,
            #"\bsign[\s-]?in required\b"#
        ]
        for pattern in privacyPatterns {
            if lower.range(of: pattern, options: .regularExpression) != nil {
                return .privateSignIn(phrase: trimmed)
            }
        }

        let releasePatterns = [
            #"\blet go of (?:the )?(?:mouse|pointer|cursor)\b"#,
            #"\bgive me (?:back )?(?:the )?(?:mouse|pointer|cursor|control)\b"#,
            #"\b(?:i(?:'ll| will) take over|my turn|hands off)\b"#,
            #"\brelease (?:the )?(?:mouse|pointer|cursor|control)\b"#
        ]
        for pattern in releasePatterns {
            if lower.range(of: pattern, options: .regularExpression) != nil {
                return .releasePointer(phrase: trimmed)
            }
        }

        let stopPatterns = [
            #"\bstop playing(?: the game)?\b"#,
            #"\bstop moving (?:the )?(?:mouse|pointer|cursor)\b"#,
            #"\bstop controlling\b"#
        ]
        for pattern in stopPatterns {
            if lower.range(of: pattern, options: .regularExpression) != nil {
                return .stopTask(phrase: trimmed)
            }
        }
        return nil
    }

    static func detectPrivacyCue(in screenText: String) -> PrivacyPauseReason? {
        let lower = screenText.lowercased()
        let cues = [
            "sign-in required",
            "sign in privately",
            "please sign in privately",
            "enter your password",
            "two-factor authentication",
            "passkey required"
        ]
        for cue in cues where lower.contains(cue) {
            return .signInPrompt(cue)
        }
        return nil
    }

    @discardableResult
    private func recordContention(
        _ reason: ContentionReason,
        displayID: CGDirectDisplayID?,
        workerID: UUID?
    ) -> PointerContentionEvent {
        let now = clock()
        lastHumanActivityAt = now
        lastHumanReason = reason
        owner = .human(displayID: displayID)
        let notice = "\(reason.message) Press Stop to cancel or let go of the mouse to hand back control."
        let event = PointerContentionEvent(
            reason: reason,
            displayID: displayID,
            workerID: workerID,
            timestamp: now,
            releaseNotice: notice
        )
        lastContention = event
        releasePrompt = notice
        appendEvent(.contentionDetected, workerID: workerID, displayID: displayID, detail: reason.message)
        return event
    }

    private func appendEvent(
        _ kind: ControlTimelineEvent.Kind,
        workerID: UUID?,
        displayID: CGDirectDisplayID?,
        detail: String
    ) {
        timeline.append(ControlTimelineEvent(
            kind: kind,
            at: clock(),
            workerID: workerID,
            displayID: displayID,
            detail: detail
        ))
    }
}
