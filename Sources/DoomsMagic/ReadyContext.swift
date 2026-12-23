import AppKit
import ApplicationServices

/// Asks apps to publish their controls. Apps built on Electron, such as Slack, Discord or Teams, list none to
/// Accessibility until something asks, and then take a few seconds to build the list. So Doom's Magic asks as soon as such
/// an app comes to the front, well before a request needs it, and takes the setting back when it quits.
@MainActor
final class ControlPublishing {
    static let shared = ControlPublishing()
    private static let attribute = "AXManualAccessibility"
    /// Set when the app launches. Tests leave it off, so they change no setting of another app.
    var isOn = false
    /// The apps Doom's Magic turned this on for. An app that already had it on is left alone.
    private var turnedOn: Set<pid_t> = []
    private var checked: Set<pid_t> = []

    func ask(_ pid: pid_t) {
        guard isOn, pid > 0, pid != getpid(), !checked.contains(pid), AXIsProcessTrusted() else { return }
        checked.insert(pid)
        // Off the main thread: an app that is busy would hold Doom's Magic up.
        Task.detached(priority: .userInitiated) {
            guard Self.turnOn(pid) else { return }
            await MainActor.run { _ = Self.shared.turnedOn.insert(pid) }
        }
    }

    /// A process number can be given to another app later, so it is forgotten when its app quits.
    func forget(_ pid: pid_t) {
        turnedOn.remove(pid)
        checked.remove(pid)
    }

    func restore() {
        for pid in turnedOn where NSRunningApplication(processIdentifier: pid)?.isTerminated == false {
            let app = AXUIElementCreateApplication(pid)
            AXUIElementSetMessagingTimeout(app, 0.1)
            AXUIElementSetAttributeValue(app, Self.attribute as CFString, kCFBooleanFalse)
        }
        turnedOn = []
        checked = []
    }

    private nonisolated static func turnOn(_ pid: pid_t) -> Bool {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.5)
        // Chrome lists the links and buttons of its pages once something asks the app itself for its role.
        var role: CFTypeRef?
        AXUIElementCopyAttributeValue(app, kAXRoleAttribute as CFString, &role)
        var settable: DarwinBoolean = false
        guard AXUIElementIsAttributeSettable(app, attribute as CFString, &settable) == .success, settable.boolValue else { return false }
        var value: CFTypeRef?
        if AXUIElementCopyAttributeValue(app, attribute as CFString, &value) == .success, value as? Bool == true { return false }
        return AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanTrue) == .success
    }
}

/// The front window's controls, read while a request is still being said or typed, so its first step need not wait for
/// them. A step always takes its own screenshot, which costs no more than checking an older one. The kept controls are
/// used only when that screenshot shows the same screen and the same windows; otherwise they are read again.
@MainActor
final class ReadyContext {
    struct Kept {
        let front: pid_t
        let windows: [WindowState]
        let revision: Int
        let pixels: [UInt8]
        let controls: [NativeControl]
        let at: ContinuousClock.Instant
    }

    nonisolated static let maximumAge: Duration = .seconds(20)
    private var kept: Kept?
    private var task: Task<Void, Never>?

    /// Reads the front window now. `revision` counts the changes Doom's Magic itself makes to the desktop.
    func prepare(_ display: Desktop, revision: Int) {
        guard task == nil else { return }
        let state = Workspace(display)
        guard state.front > 0, state.front != getpid() else { return }
        task = Task { [weak self] in
            defer { self?.task = nil }
            async let scan = NativeControl.scan(pid: state.front, display: display.bounds)
            guard let pixels = try? await display.thumbnail() else { return }
            let controls = await scan
            // A window that changed while it was read would pair the controls with another picture.
            let after = Workspace(display)
            guard !Task.isCancelled, !controls.isEmpty, after.front == state.front, after.windows == state.windows else { return }
            self?.kept = Kept(front: state.front, windows: state.windows, revision: revision, pixels: pixels,
                              controls: controls, at: .now)
        }
    }

    /// The kept controls, once, if the screen is still the one they were read from.
    func take(front: pid_t, windows: [WindowState], revision: Int, pixels: [UInt8],
              now: ContinuousClock.Instant = .now) -> [NativeControl]? {
        defer { kept = nil }
        guard let kept, Self.holds(kept, front: front, windows: windows, revision: revision, pixels: pixels, now: now) else { return nil }
        return kept.controls
    }

    func clear() {
        task?.cancel()
        kept = nil
    }

    nonisolated static func holds(_ kept: Kept, front: pid_t, windows: [WindowState], revision: Int, pixels: [UInt8],
                      now: ContinuousClock.Instant) -> Bool {
        kept.front == front && kept.windows == windows && kept.revision == revision
            && now - kept.at <= maximumAge && sameScreen(kept.pixels, pixels)
    }

    /// Stricter than the check for whether an action did something: a blinking cursor passes, a changed line does not.
    nonisolated static func sameScreen(_ before: [UInt8], _ after: [UInt8]) -> Bool {
        guard !before.isEmpty, before.count == after.count else { return false }
        var changed = 0
        for (a, b) in zip(before, after) where abs(Int(a) - Int(b)) > 6 {
            changed += 1
            if changed > 2 { return false }
        }
        return true
    }
}
