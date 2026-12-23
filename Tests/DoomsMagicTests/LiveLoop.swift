import AppKit
import XCTest
@testable import DoomsMagic

/// Runs one whole request against a local stand-in for a model and times it. Runs only with DOOMSMAGIC_LIVE_LOOP set to the
/// port of scripts/bench/model_stub.py. It reads the real front window, but its input goes to a recorder: nothing is
/// clicked, typed or scrolled on this Mac. The model's times are simulated, so only the difference between runs means anything.
@MainActor
final class LiveLoop: XCTestCase {
    func testARequestWithThreeSteps() async throws {
        guard let port = ProcessInfo.processInfo.environment["DOOMSMAGIC_LIVE_LOOP"] else { throw XCTSkip("Needs a local stand-in for a model") }
        UserDefaults.standard.register(defaults: [AccessSetup.automaticKey: true])
        let driver = RecordingDriver()
        let screen = try XCTUnwrap(NSScreen.main)
        let id = Desktop(screen: screen).id
        let desktop = Desktop(id: id, bounds: CGDisplayBounds(id), driver: driver)
        var times: [String] = []
        for run in 0..<3 {
            let session = Session(desktop: desktop, takeover: HumanTakeoverMonitor(probe: StillProbe()))
            session.launchSettings = Settings(provider: .chat, endpoint: "http://127.0.0.1:\(port)/v1/chat/completions",
                                              model: "stand-in", allowActions: true, screenContext: true, keyScope: UUID())
            driver.scrolls = []
            let started = ContinuousClock.now
            session.submit("scroll through run \(run) slowly and stop at the pricing table")
            await session.current.task?.value
            let whole = ContinuousClock.now - started
            XCTAssertNil(session.current.error, session.current.error ?? "")
            XCTAssertEqual(driver.scrolls.map(\.0), [-300, -200, -100])
            let first = driver.scrolls.first.map { ($0.1 - started) / .milliseconds(1) } ?? -1
            let last = driver.scrolls.last.map { ($0.1 - started) / .milliseconds(1) } ?? -1
            times.append(String(format: "first action %.0f ms, third %.0f ms, finished %.0f ms", first, last, whole / .milliseconds(1)))
            session.stop()
        }
        times.forEach { print("LOOP " + $0) }
    }
}

@MainActor
private final class StillProbe: HumanInputProbe {
    func currentPointerLocation() -> CGPoint? { nil }
    func secondsSinceLastHardwareInput() -> Double? { 60 }
}

/// A made-up screen that changes once for each action, and no input at all.
@MainActor
private final class RecordingDriver: DesktopDriver, @unchecked Sendable {
    private let live = LiveDesktopDriver()
    var scrolls: [(Int, ContinuousClock.Instant)] = []
    private var shown: UInt8 { scrolls.count % 2 == 0 ? 40 : 200 }
    private func frame() -> [UInt8] { [UInt8](repeating: shown, count: 128 * 80) }

    func isAccessibilityTrusted() -> Bool { live.isAccessibilityTrusted() }
    nonisolated func isScreenCaptureAuthorized() -> Bool { CGPreflightScreenCaptureAccess() }
    func displayBounds(for id: CGDirectDisplayID) -> CGRect { live.displayBounds(for: id) }
    func frontmostPID() -> pid_t? { live.frontmostPID() }
    func currentPointerLocation() -> CGPoint? { nil }
    func hasVisibleWindow(pid: pid_t, windowID: CGWindowID?, in bounds: CGRect) -> Bool { true }
    func verifyHit(_ point: CGPoint, pid: pid_t) throws {}
    nonisolated func captureScreen(displayID: CGDirectDisplayID, expectedBounds: CGRect) async throws -> (jpeg: Data, pixels: [UInt8]) {
        (Data([0xFF, 0xD8, 0xFF, 0xD9]), await frame())
    }
    nonisolated func observationSampler(displayID: CGDirectDisplayID, expectedBounds: CGRect) -> ObservationSampler {
        { [self] in await frame() }
    }
    func postMouseMove(to point: CGPoint) throws {}
    func postMouseClick(at point: CGPoint, button: MouseButton, clicks: Int, modifiers: KeyModifiers) throws {}
    func postMouseDown(at point: CGPoint, button: MouseButton, modifiers: KeyModifiers) throws {}
    func postMouseDrag(to point: CGPoint, button: MouseButton) throws {}
    func postMouseUp(at point: CGPoint, button: MouseButton, modifiers: KeyModifiers) throws {}
    func postScroll(at point: CGPoint, deltaY: Int, deltaX: Int) throws { scrolls.append((deltaY, .now)) }
    func postKeyDown(code: CGKeyCode, modifiers: KeyModifiers, units: [UniChar]) throws {}
    func postKeyUp(code: CGKeyCode, modifiers: KeyModifiers, units: [UniChar]) throws {}
    func insertAXText(_ text: String, into pid: pid_t) throws -> Bool { true }
}
