import XCTest
@testable import DoomsMagic

/// Controls read while a request is being said are used only for the very screen they were read from.
@MainActor
final class ReadyContextTests: XCTestCase {
    private let window = WindowState(pid: 7, id: 1, bounds: CGRect(x: 0, y: 0, width: 800, height: 600), title: "Notes")
    private let start = ContinuousClock.now
    private let screen = [UInt8](repeating: 100, count: 128 * 80)

    private func holds(front: pid_t = 7, windows: [WindowState]? = nil, revision: Int = 3, pixels: [UInt8]? = nil,
                       after: Duration = .seconds(2)) -> Bool {
        let kept = ReadyContext.Kept(front: 7, windows: [window], revision: 3, pixels: screen, controls: [], at: start)
        return ReadyContext.holds(kept, front: front, windows: windows ?? [window], revision: revision,
                                  pixels: pixels ?? screen, now: start + after)
    }

    func testTheSameScreenIsUsed() {
        XCTAssertTrue(holds())
        // A cursor that blinked, and small noise everywhere.
        var blink = screen
        blink[400] = 0
        blink[528] = 0
        XCTAssertTrue(holds(pixels: blink))
        XCTAssertTrue(holds(pixels: screen.map { $0 + 5 }))
    }

    func testAnythingElseIsReadAgain() {
        XCTAssertFalse(holds(front: 8))
        let moved = WindowState(pid: 7, id: 1, bounds: CGRect(x: 9, y: 0, width: 800, height: 600))
        XCTAssertFalse(holds(windows: [moved]))
        XCTAssertFalse(holds(windows: []))
        XCTAssertFalse(holds(revision: 4))
        XCTAssertFalse(holds(after: .seconds(21)))
        XCTAssertFalse(holds(pixels: []))
        var line = screen
        for index in 1000..<1010 { line[index] = 20 }
        XCTAssertFalse(holds(pixels: line))
    }

    func testNothingKeptGivesNothing() {
        XCTAssertNil(ReadyContext().take(front: 7, windows: [window], revision: 3, pixels: screen))
    }
}

final class PageMediaSignalTests: XCTestCase {
    private let window = CGRect(x: 0, y: 0, width: 1000, height: 800)

    private func signals(_ role: String, _ label: String, _ frame: CGRect) -> Bool {
        !RecursiveShareAnalyzer.mediaSignals(role: role, identifier: nil, label: label, frame: frame, window: window).isEmpty
    }

    func testAPageNamedAfterAVideoIsStillAPage() {
        XCTAssertFalse(signals("AXWebArea", "Video player settings", CGRect(x: 0, y: 80, width: 1000, height: 720)))
        XCTAssertFalse(signals("AXWindow", "Video player", window))
    }

    func testAPlayerInsideThePageStillCounts() {
        XCTAssertTrue(signals("AXGroup", "Video player", CGRect(x: 100, y: 100, width: 480, height: 270)))
    }
}
