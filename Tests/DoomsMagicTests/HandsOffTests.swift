import XCTest
@testable import DoomsMagic

/// A request waits while the person uses the Mac and goes on once they let go.
@MainActor
final class HandsOffTests: XCTestCase {
    private final class Probe: HumanInputProbe, @unchecked Sendable {
        let started = ContinuousClock.now
        var busyFor: Duration = .zero
        var moves = false
        var escapeAfter: Duration?
        private var age: Duration { ContinuousClock.now - started }
        func currentPointerLocation() -> CGPoint? {
            CGPoint(x: moves && age < busyFor ? Double(age / .milliseconds(1)) : 500, y: 100)
        }
        func secondsSinceLastHardwareInput() -> Double? { !moves && age < busyFor ? 0.01 : 60 }
        func escapeIsDown() -> Bool { escapeAfter.map { age >= $0 } ?? false }
    }

    private func wait(_ probe: Probe, limit: Duration = .seconds(2), inFront: () -> Bool = { true }) async throws -> (Bool, Duration) {
        let monitor = HumanTakeoverMonitor(probe: probe)
        let started = ContinuousClock.now
        let done = try await monitor.handsOff(quiet: .milliseconds(150), limit: limit, inFront: inFront)
        return (done, ContinuousClock.now - started)
    }

    func testItGoesOnOnceTheMouseRests() async throws {
        let probe = Probe()
        probe.moves = true
        probe.busyFor = .milliseconds(300)
        let (done, took) = try await wait(probe)
        XCTAssertTrue(done)
        XCTAssertGreaterThanOrEqual(took, .milliseconds(420))
    }

    func testItGoesOnOnceTheKeyboardRests() async throws {
        let probe = Probe()
        probe.busyFor = .milliseconds(300)
        let (done, took) = try await wait(probe)
        XCTAssertTrue(done)
        XCTAssertGreaterThanOrEqual(took, .milliseconds(420))
    }

    func testItWaitsForTheAppToComeBackAndGivesUpInTheEnd() async throws {
        let started = ContinuousClock.now
        let (back, _) = try await wait(Probe()) { ContinuousClock.now - started > .milliseconds(250) }
        XCTAssertTrue(back)
        let (away, _) = try await wait(Probe(), limit: .milliseconds(400)) { false }
        XCTAssertFalse(away)
    }

    func testEscapeEndsTheRequest() async throws {
        let probe = Probe()
        probe.busyFor = .seconds(5)
        probe.escapeAfter = .milliseconds(100)
        do {
            _ = try await wait(probe)
            XCTFail("Escape did not stop it")
        } catch { XCTAssertEqual(error.localizedDescription, "Stopped.") }
    }

    func testAskingToKeepControlIsNotAPause() async throws {
        let monitor = HumanTakeoverMonitor(probe: Probe())
        let started = ContinuousClock.now
        XCTAssertFalse(monitor.yielded(since: started))
        monitor.markHumanControl()
        XCTAssertFalse(monitor.yielded(since: started))
        let done = try await monitor.handsOff(quiet: .milliseconds(50), limit: .milliseconds(300)) { true }
        XCTAssertFalse(done)
        XCTAssertTrue(monitor.explicitHumanControl)
    }

    func testAMovedMouseIsAPause() {
        let probe = Probe()
        let monitor = HumanTakeoverMonitor(probe: probe)
        let started = ContinuousClock.now
        monitor.recordSyntheticPointer(at: CGPoint(x: 10, y: 10))
        XCTAssertNotNil(monitor.checkTakeover())
        XCTAssertTrue(monitor.yielded(since: started))
        XCTAssertFalse(monitor.yielded(since: ContinuousClock.now))
    }
}
