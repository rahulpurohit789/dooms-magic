import XCTest
@testable import DoomsMagic

/// Sizes measured in Chrome: while an address is typed its suggestions are a window of its own, in front, that grows and goes.
final class KeyWindowTests: XCTestCase {
    private let bounds = CGRect(x: 0, y: 0, width: 1512, height: 982)
    private let main = WindowState(pid: 7, id: 1, bounds: CGRect(x: 20, y: 60, width: 1200, height: 840))
    private let step = Action(action: .key, text: "return")

    private func popup(_ height: CGFloat) -> WindowState {
        WindowState(pid: 7, id: 2, bounds: CGRect(x: 120, y: 120, width: 905, height: height))
    }

    private func state(_ windows: [WindowState], key: CGRect?) -> Workspace {
        Workspace(front: 7, frontName: "Chrome", frontBundle: "com.google.Chrome", windows: windows, keyFrame: key)
    }

    func testReturnGoesThroughWhileSuggestionsGrowAndGo() {
        let before = state([popup(218), main], key: main.bounds)
        XCTAssertTrue(before.matches(state([popup(298), main], key: main.bounds), step: step, bounds: bounds))
        XCTAssertTrue(before.matches(state([main], key: main.bounds), step: step, bounds: bounds))
        XCTAssertEqual(before.primaryWindow(for: 7)?.id, 1)
    }

    func testReturnIsHeldWhenTheKeyboardMovedToADialog() {
        let dialog = WindowState(pid: 7, id: 3, bounds: CGRect(x: 500, y: 300, width: 400, height: 200))
        let before = state([main], key: main.bounds)
        XCTAssertFalse(before.matches(state([dialog, main], key: dialog.bounds), step: step, bounds: bounds))
    }

    func testReturnIsHeldWhenAnotherWindowOfTheSameSizeTookItsPlace() {
        let twin = WindowState(pid: 7, id: 9, bounds: main.bounds)
        XCTAssertFalse(state([main, twin], key: main.bounds).matches(state([twin, main], key: main.bounds), step: step, bounds: bounds))
    }

    func testABrowserInFullScreenIsSeveralWindowsAndStillMatches() {
        let strip = WindowState(pid: 7, id: 4, bounds: CGRect(x: 0, y: 0, width: 1512, height: 41))
        let page = WindowState(pid: 7, id: 5, bounds: CGRect(x: 0, y: 121, width: 1512, height: 861))
        let before = state([strip, page], key: bounds)
        XCTAssertTrue(before.matches(state([popup(300), strip, page], key: bounds), step: step, bounds: bounds))
    }

    func testClicksStillNeedTheWindowThatWasUnderThePointer() {
        let click = Action(action: .click, x: 0.3, y: 0.3)
        XCTAssertFalse(state([popup(298), main], key: main.bounds).matches(state([main], key: main.bounds), step: click, bounds: bounds))
    }

    func testWithoutAccessibilityTheFirstWindowCountsAsBefore() {
        XCTAssertFalse(state([popup(218), main], key: nil).matches(state([main], key: nil), step: step, bounds: bounds))
    }
}
