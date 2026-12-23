import XCTest
@testable import DoomsMagic

@MainActor
private final class ScriptedProbe: HumanInputProbe, @unchecked Sendable {
    var pointers: [CGPoint?] = []
    var ages: [Double?] = []
    var lastPointer: CGPoint? = CGPoint(x: 100, y: 100)
    var lastAge: Double? = 10

    func currentPointerLocation() -> CGPoint? {
        if !pointers.isEmpty { lastPointer = pointers.removeFirst() }
        return lastPointer
    }

    func secondsSinceLastHardwareInput() -> Double? {
        if !ages.isEmpty { lastAge = ages.removeFirst() }
        return lastAge
    }
}

final class TakeoverProbeTests: XCTestCase {
    @MainActor
    private func monitor(_ probe: ScriptedProbe, clock: @escaping () -> ContinuousClock.Instant) -> HumanTakeoverMonitor {
        HumanTakeoverMonitor(probe: probe, pointerTolerance: 16, syntheticGraceWindow: .milliseconds(45),
                             yieldCooldown: .milliseconds(500), now: clock)
    }

    @MainActor
    func testHugeIdleReadingsAreNotInputAndDoNotTrap() {
        let probe = ScriptedProbe()
        var now = ContinuousClock.now
        let monitor = monitor(probe) { now }
        monitor.recordSyntheticPointer(at: CGPoint(x: 100, y: 100))
        for age in [Double.greatestFiniteMagnitude, 1e300, 1.8e19, 4.2e9, .infinity, .nan] {
            probe.ages = [age]
            now += .milliseconds(200)
            XCTAssertNil(monitor.checkTakeover(), "age \(age)")
        }
    }

    @MainActor
    func testNegativeIdleReadingsAreNotInput() {
        let probe = ScriptedProbe()
        var now = ContinuousClock.now
        let monitor = monitor(probe) { now }
        for age in [-0.01, -1, -Double.greatestFiniteMagnitude, -Double.infinity] {
            probe.ages = [age]
            now += .milliseconds(200)
            XCTAssertNil(monitor.checkTakeover(), "age \(age)")
        }
        probe.ages = [0.05]
        now += .milliseconds(200)
        XCTAssertEqual(monitor.checkTakeover()?.kind, .hardwareInput)
    }

    @MainActor
    func testDegeneratePointerReadingsDoNotTrap() {
        let probe = ScriptedProbe()
        var now = ContinuousClock.now
        let monitor = monitor(probe) { now }
        monitor.recordSyntheticPointer(at: CGPoint(x: 100, y: 100))
        let readings: [CGPoint?] = [
            CGPoint(x: CGFloat.nan, y: 0), CGPoint(x: CGFloat.infinity, y: 5),
            CGPoint(x: -CGFloat.infinity, y: CGFloat.infinity), nil
        ]
        for reading in readings {
            probe.pointers = [reading]
            now += .seconds(1)
            XCTAssertNil(monitor.checkTakeover())
        }
        // A finite but enormous jump is a takeover with a bounded detail.
        probe.pointers = [CGPoint(x: CGFloat.greatestFiniteMagnitude / 2, y: CGFloat.greatestFiniteMagnitude / 2)]
        now += .seconds(1)
        XCTAssertEqual(monitor.checkTakeover()?.kind, .pointerMoved)
    }

    @MainActor
    func testNonFiniteExpectedPointerIsIgnored() {
        let probe = ScriptedProbe()
        var now = ContinuousClock.now
        let monitor = monitor(probe) { now }
        monitor.recordSyntheticPointer(at: CGPoint(x: CGFloat.infinity, y: 0))
        probe.pointers = [CGPoint(x: 400, y: 400)]
        XCTAssertNil(monitor.checkTakeover())
        probe.pointers = [CGPoint(x: CGFloat.nan, y: CGFloat.nan)]
        monitor.resumeAssistantControl()
        probe.pointers = [CGPoint(x: 900, y: 900)]
        now += .seconds(1)
        XCTAssertNil(monitor.checkTakeover())
    }

    @MainActor
    func testRealPointerMoveDuringTaskYieldsThenCoolsDown() {
        let probe = ScriptedProbe()
        var now = ContinuousClock.now
        let monitor = monitor(probe) { now }
        monitor.recordSyntheticPointer(at: CGPoint(x: 100, y: 100))
        probe.pointers = [CGPoint(x: 160, y: 100)]
        XCTAssertEqual(monitor.checkTakeover()?.kind, .pointerMoved)
        XCTAssertTrue(monitor.isHumanInControl)
        now += .seconds(1)
        XCTAssertFalse(monitor.isHumanInControl)
    }

    func testInputAgeAndDistanceHelpers() {
        XCTAssertNil(HumanTakeoverMonitor.inputAge(.nan))
        XCTAssertNil(HumanTakeoverMonitor.inputAge(-1))
        XCTAssertNil(HumanTakeoverMonitor.inputAge(.infinity))
        XCTAssertEqual(HumanTakeoverMonitor.inputAge(1e300), 1e300)
        XCTAssertNil(HumanTakeoverMonitor.pointerDistance(from: .zero, to: CGPoint(x: CGFloat.nan, y: 0)))
        XCTAssertNil(HumanTakeoverMonitor.pointerDistance(
            from: CGPoint(x: -CGFloat.greatestFiniteMagnitude, y: 0),
            to: CGPoint(x: CGFloat.greatestFiniteMagnitude, y: 0)))
        XCTAssertEqual(HumanTakeoverMonitor.points(.infinity), 0)
        XCTAssertEqual(HumanTakeoverMonitor.points(1e300), 1_000_000)
    }
}
