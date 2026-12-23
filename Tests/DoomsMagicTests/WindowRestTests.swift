import XCTest
@testable import DoomsMagic

final class WindowRestTests: XCTestCase {
    private let screen = CGRect(x: 0, y: 0, width: 1512, height: 982)
    private let place = CGRect(x: 221, y: 33, width: 1291, height: 883)

    private func workspace(_ bounds: CGRect, front: pid_t = 67, bundle: String = "net.whatsapp.WhatsApp") -> Workspace {
        Workspace(front: front, frontName: "WhatsApp", frontBundle: bundle, windows: [WindowState(pid: front, id: 9, bounds: bounds)])
    }

    /// The places a window goes through when its app comes forward from another app's full-screen space.
    @MainActor
    func testWaitsUntilASlidingWindowStays() async throws {
        var slide = [-1100, -850, -453, -65, 64, 169].map { place.offsetBy(dx: CGFloat($0), dy: 0) }
        var last: CGRect?
        let rested = try await WindowRest.wait(rest: .milliseconds(60), poll: .milliseconds(5)) {
            last = slide.isEmpty ? place : slide.removeFirst()
            return last
        }
        XCTAssertTrue(rested)
        XCTAssertEqual(last, place)
    }

    @MainActor
    func testAWindowThatNeverStaysOrNeverShowsEndsAtTheDeadline() async throws {
        var x: CGFloat = 0
        let moving = try await WindowRest.wait(rest: .milliseconds(40), poll: .milliseconds(5), timeout: .milliseconds(150)) {
            x += 10
            return self.place.offsetBy(dx: x, dy: 0)
        }
        XCTAssertFalse(moving)
        let missing = try await WindowRest.wait(rest: .milliseconds(40), poll: .milliseconds(5), timeout: .milliseconds(150)) { nil }
        XCTAssertFalse(missing)
    }

    func testAPointOfDriftStillMatchesAndASlideDoesNot() throws {
        let click = try Action(action: .click, x: 0.5, y: 0.5).validated()
        XCTAssertTrue(workspace(place).matches(workspace(place.offsetBy(dx: 1, dy: -1)), step: click, bounds: screen))
        XCTAssertFalse(workspace(place).matches(workspace(place.offsetBy(dx: 12, dy: 0)), step: click, bounds: screen))
    }

    /// A step is planned again only in the app it was meant for.
    func testLooksAgainOnlyWhileTheSameAppIsInFront() {
        XCTAssertTrue(workspace(place.offsetBy(dx: -900, dy: 0)).sameApp(as: workspace(place)))
        XCTAssertFalse(workspace(place).sameApp(as: workspace(place, front: 88, bundle: "com.google.Chrome")))
    }
}
