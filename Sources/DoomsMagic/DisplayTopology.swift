import AppKit
import CoreGraphics

enum DisplayDirection: String, Equatable, Sendable {
    case left, right, above, below
}

enum DisplayTargetPreference: Equatable, Sendable {
    case anySecondary
    case external
    case direction(DisplayDirection)
    case primary
}

struct DisplayDescriptor: Equatable, Identifiable, Sendable {
    let id: CGDirectDisplayID
    let bounds: CGRect
    let frame: CGRect
    let visibleFrame: CGRect
    let isMain: Bool
    let isBuiltin: Bool
    let isMirrored: Bool
    let mirrorMasterID: CGDirectDisplayID?
    let isOnline: Bool
    let name: String

    init(
        id: CGDirectDisplayID,
        bounds: CGRect,
        frame: CGRect,
        visibleFrame: CGRect? = nil,
        isMain: Bool = false,
        isBuiltin: Bool = false,
        isMirrored: Bool = false,
        mirrorMasterID: CGDirectDisplayID? = nil,
        isOnline: Bool = true,
        name: String = "Display"
    ) {
        self.id = id
        self.bounds = bounds
        self.frame = frame
        self.visibleFrame = visibleFrame ?? frame
        self.isMain = isMain
        self.isBuiltin = isBuiltin
        self.isMirrored = isMirrored
        self.mirrorMasterID = mirrorMasterID
        self.isOnline = isOnline
        self.name = name
    }

    @MainActor
    init(screen: NSScreen) {
        let number = screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? CGDirectDisplayID ?? CGMainDisplayID()
        let mirrorTarget = CGDisplayMirrorsDisplay(number)
        let inMirrorSet = CGDisplayIsInMirrorSet(number) != 0
        self.id = number
        self.bounds = CGDisplayBounds(number)
        self.frame = screen.frame
        self.visibleFrame = screen.visibleFrame
        self.isMain = (number == CGMainDisplayID()) || (screen == NSScreen.screens.first)
        self.isBuiltin = CGDisplayIsBuiltin(number) != 0
        self.isMirrored = inMirrorSet || mirrorTarget != kCGNullDirectDisplay
        self.mirrorMasterID = mirrorTarget == kCGNullDirectDisplay ? nil : mirrorTarget
        self.isOnline = CGDisplayIsOnline(number) != 0
        self.name = screen.localizedName
    }

    var desktop: Desktop {
        Desktop(descriptor: self)
    }

    func mirrors(_ other: DisplayDescriptor) -> Bool {
        if id == other.id { return false }
        if mirrorMasterID == other.id || other.mirrorMasterID == id { return true }
        if isMirrored && other.isMirrored && frame.equalTo(other.frame) { return true }
        if isMirrored && bounds.equalTo(other.bounds) { return true }
        return false
    }
}

extension Desktop {
    init(descriptor: DisplayDescriptor) {
        self.init(id: descriptor.id, bounds: descriptor.bounds, frame: descriptor.frame)
    }
}

enum DisplayTopologyState: Equatable, Sendable {
    case empty
    case singleDisplay(primary: DisplayDescriptor)
    case mirrored(primary: DisplayDescriptor, mirrored: [DisplayDescriptor])
    case extended(primary: DisplayDescriptor, secondaries: [DisplayDescriptor])
    case hostDisconnected(hostID: CGDirectDisplayID, available: [DisplayDescriptor])
}

enum DisplayTopologyValidation: Equatable, Sendable {
    case valid(DisplayDescriptor)
    case empty
    case hostMissing(hostID: CGDirectDisplayID)
    case singleDisplayOnly
    case disconnected(expectedID: CGDirectDisplayID)
    case mirrored(displayID: CGDirectDisplayID, mirrorMasterID: CGDirectDisplayID?)
    case overlapsPrimary(displayID: CGDirectDisplayID)
    case geometryChanged(expectedBounds: CGRect, actualBounds: CGRect, expectedFrame: CGRect, actualFrame: CGRect)

    var isValid: Bool {
        if case .valid = self { return true }
        return false
    }

    var issue: UserIssue? {
        switch self {
        case .valid:
            return nil
        case .empty:
            return UserIssue("No active displays are available.")
        case .hostMissing:
            return UserIssue("The primary display changed. Try again.")
        case .singleDisplayOnly:
            return UserIssue("Connect a second display in extended desktop mode.")
        case .disconnected:
            return UserIssue("The second display disconnected. Reconnect it or continue on the main screen.")
        case .mirrored:
            return UserIssue("Displays are mirrored. Turn off mirroring and use extended desktop mode.")
        case .overlapsPrimary:
            return UserIssue("The second display overlaps the main display. Arrange displays in extended desktop mode.")
        case .geometryChanged:
            return UserIssue("The second display changed. Try again.")
        }
    }
}

enum DisplayFallbackReason: String, Equatable, Sendable {
    case singleDisplay
    case mirrored
    case disconnected
    case overlapsPrimary
}

enum DisplayResolution: Equatable, Sendable {
    case secondary(Desktop, descriptor: DisplayDescriptor)
    case fallbackToPrimary(Desktop, reason: DisplayFallbackReason)

    var display: Desktop {
        switch self {
        case .secondary(let desktop, _): return desktop
        case .fallbackToPrimary(let desktop, _): return desktop
        }
    }

    var isFallback: Bool {
        if case .fallbackToPrimary = self { return true }
        return false
    }
}

extension Desktop: Equatable {
    static func == (lhs: Desktop, rhs: Desktop) -> Bool {
        lhs.id == rhs.id && lhs.bounds == rhs.bounds && lhs.frame == rhs.frame
    }
}

struct DisplayTopology: Equatable, Sendable {
    let displays: [DisplayDescriptor]

    init(displays: [DisplayDescriptor]) {
        self.displays = displays
    }

    @MainActor
    static func current() -> DisplayTopology {
        DisplayTopology(displays: NSScreen.screens.map { DisplayDescriptor(screen: $0) })
    }

    var onlineDisplays: [DisplayDescriptor] {
        displays.filter(\.isOnline)
    }

    func descriptor(for id: CGDirectDisplayID) -> DisplayDescriptor? {
        onlineDisplays.first { $0.id == id }
    }

    func classify(host: Desktop) -> DisplayTopologyState {
        let active = onlineDisplays
        guard !active.isEmpty else { return .empty }
        guard let primary = active.first(where: { $0.id == host.id }) else {
            return .hostDisconnected(hostID: host.id, available: active)
        }
        let others = active.filter { $0.id != primary.id }
        guard !others.isEmpty else {
            if primary.isMirrored {
                return .mirrored(primary: primary, mirrored: [])
            }
            return .singleDisplay(primary: primary)
        }
        let extended = others.filter { !$0.mirrors(primary) && !$0.frame.intersects(primary.frame) }
        if !extended.isEmpty {
            return .extended(primary: primary, secondaries: extended)
        }
        let mirrored = others.filter { $0.mirrors(primary) || $0.isMirrored || primary.isMirrored }
        if !mirrored.isEmpty {
            return .mirrored(primary: primary, mirrored: mirrored)
        }
        return .mirrored(primary: primary, mirrored: others)
    }

    func validateSecondary(_ target: Desktop, against host: Desktop? = nil) -> DisplayTopologyValidation {
        let active = onlineDisplays
        guard !active.isEmpty else { return .empty }
        let primary: DisplayDescriptor?
        if let host {
            guard let foundHost = active.first(where: { $0.id == host.id }) else {
                return .hostMissing(hostID: host.id)
            }
            primary = foundHost
        } else {
            primary = active.first(where: { $0.isMain && $0.id != target.id })
        }

        guard let candidate = active.first(where: { $0.id == target.id }) else {
            if let host, active.count == 1, active[0].id == host.id {
                return .disconnected(expectedID: target.id)
            }
            return .disconnected(expectedID: target.id)
        }

        if let primary {
            if candidate.mirrors(primary) || (candidate.isMirrored && candidate.frame.equalTo(primary.frame)) {
                return .mirrored(displayID: candidate.id, mirrorMasterID: candidate.mirrorMasterID ?? primary.id)
            }
            if candidate.frame.intersects(primary.frame) {
                return .overlapsPrimary(displayID: candidate.id)
            }
        } else if candidate.isMirrored && active.count == 1 {
            return .mirrored(displayID: candidate.id, mirrorMasterID: candidate.mirrorMasterID)
        }

        if candidate.frame != target.frame || candidate.bounds != target.bounds {
            return .geometryChanged(
                expectedBounds: target.bounds,
                actualBounds: candidate.bounds,
                expectedFrame: target.frame,
                actualFrame: candidate.frame
            )
        }
        return .valid(candidate)
    }

    func resolveSecondary(
        than host: Desktop,
        preference: DisplayTargetPreference = .anySecondary,
        allowSingleDisplayFallback: Bool = false
    ) throws -> DisplayResolution {
        switch classify(host: host) {
        case .empty:
            throw DisplayTopologyValidation.empty.issue!
        case .hostDisconnected(let hostID, _):
            throw DisplayTopologyValidation.hostMissing(hostID: hostID).issue!
        case .singleDisplay:
            if allowSingleDisplayFallback {
                return .fallbackToPrimary(host, reason: .singleDisplay)
            }
            throw DisplayTopologyValidation.singleDisplayOnly.issue!
        case .mirrored(let primary, let mirrored):
            if allowSingleDisplayFallback {
                return .fallbackToPrimary(host, reason: .mirrored)
            }
            let targetID = mirrored.first?.id ?? primary.id
            throw DisplayTopologyValidation.mirrored(displayID: targetID, mirrorMasterID: primary.id).issue!
        case .extended(let primary, let secondaries):
            let chosen = pickSecondary(from: secondaries, relativeTo: primary, preference: preference)
            return .secondary(chosen.desktop, descriptor: chosen)
        }
    }

    private func pickSecondary(
        from secondaries: [DisplayDescriptor],
        relativeTo primary: DisplayDescriptor,
        preference: DisplayTargetPreference
    ) -> DisplayDescriptor {
        let sorted = secondaries.sorted { lhs, rhs in
            if lhs.isBuiltin != rhs.isBuiltin { return !lhs.isBuiltin }
            if lhs.frame.minX != rhs.frame.minX { return lhs.frame.minX < rhs.frame.minX }
            return lhs.id < rhs.id
        }
        switch preference {
        case .anySecondary, .primary:
            return sorted[0]
        case .external:
            return sorted.first(where: { !$0.isBuiltin }) ?? sorted[0]
        case .direction(let direction):
            let matching = sorted.filter { candidate in
                switch direction {
                case .left: return candidate.frame.midX < primary.frame.midX
                case .right: return candidate.frame.midX > primary.frame.midX
                case .above: return candidate.frame.midY > primary.frame.midY
                case .below: return candidate.frame.midY < primary.frame.midY
                }
            }
            return matching.first ?? sorted[0]
        }
    }
}

@MainActor
protocol DisplayTopologyProviding {
    func currentTopology() -> DisplayTopology
}

@MainActor
struct SystemDisplayTopologyProvider: DisplayTopologyProviding {
    nonisolated init() {}
    func currentTopology() -> DisplayTopology {
        DisplayTopology.current()
    }
}

struct PrimaryFocusSnapshot: Equatable, Sendable {
    let pid: pid_t?
    let bundleIdentifier: String?
    let localizedName: String?
}

struct PrimaryFocusCheck: Equatable, Sendable {
    let before: PrimaryFocusSnapshot
    let after: PrimaryFocusSnapshot
    let selfPID: pid_t

    var preserved: Bool {
        if after.pid == selfPID && before.pid != selfPID { return false }
        if let beforePID = before.pid, let afterPID = after.pid {
            return beforePID == afterPID
        }
        return after.pid != selfPID
    }
}

@MainActor
protocol PrimaryFocusProbing {
    func frontmostApp() -> PrimaryFocusSnapshot
}

@MainActor
struct SystemPrimaryFocusProbe: PrimaryFocusProbing {
    nonisolated init() {}
    func frontmostApp() -> PrimaryFocusSnapshot {
        let app = NSWorkspace.shared.frontmostApplication
        return PrimaryFocusSnapshot(
            pid: app?.processIdentifier,
            bundleIdentifier: app?.bundleIdentifier,
            localizedName: app?.localizedName
        )
    }
}

struct DisplayHandoffResult: Equatable, Sendable {
    let fromDisplayID: CGDirectDisplayID
    let toDisplayID: CGDirectDisplayID
    let preservedTitle: String?
    let focusPreserved: Bool
    let timestamp: Date
}

enum SideDeskTopologyEvent: Equatable, Sendable {
    case unchanged(DisplayDescriptor)
    case repositioned(DisplayDescriptor)
    case disconnected(expectedID: CGDirectDisplayID, fallbackDisplay: Desktop?, preservedContent: Bool)
    case becameMirrored(displayID: CGDirectDisplayID, preservedContent: Bool)
    case invalid(DisplayTopologyValidation, preservedContent: Bool)
}
