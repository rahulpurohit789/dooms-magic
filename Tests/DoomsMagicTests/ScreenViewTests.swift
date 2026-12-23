import CoreGraphics
import XCTest
@testable import DoomsMagic

final class ScreenViewTests: XCTestCase {
    private let bounds = CGRect(x: 100, y: 50, width: 1000, height: 800)
    private let window = CGRect(x: 300, y: 250, width: 400, height: 300)

    private func choose(_ request: String, acts: Bool = true, again: Bool = false, frames: [CGRect]? = nil) -> ScreenView {
        ScreenView.choose(request: request, asksToAct: acts, askedAgain: again, frames: frames ?? [window], bounds: bounds)
    }

    func testWorkInTheFrontAppShowsItsWindowsOnly() {
        let view = choose("press reload")
        XCTAssertFalse(view.isWhole)
        XCTAssertTrue(view.frame(in: bounds).contains(window))
        XCTAssertLessThan(view.region.width * view.region.height, 0.2)
        // An open menu outside the window is part of the app.
        let menu = CGRect(x: 650, y: 500, width: 200, height: 200)
        XCTAssertTrue(choose("press reload", frames: [window, menu]).frame(in: bounds).contains(menu))
    }

    func testAnythingWiderShowsTheWholeDisplay() {
        XCTAssertTrue(choose("what is this", acts: false).isWhole)
        XCTAssertTrue(choose("press reload", again: true).isWhole)
        XCTAssertTrue(choose("press reload", frames: []).isWhole)
        XCTAssertTrue(choose("press reload", frames: [bounds]).isWhole)
        XCTAssertTrue(choose("press reload", frames: [CGRect(x: 300, y: 250, width: 60, height: 40)]).isWhole)
        for request in ["click the Dock icon", "open the menu", "click the other window", "drag it to the desktop"] {
            XCTAssertTrue(choose(request).isWhole, request)
        }
    }

    func testPlacesGoToTheDisplayAndBack() throws {
        let view = ScreenView(region: CGRect(x: 0.2, y: 0.4, width: 0.5, height: 0.25))
        let seen = Action(action: .click, x: 0.5, y: 0.5)
        let placed = view.onDisplay(seen)
        XCTAssertEqual(try XCTUnwrap(placed.x), 0.45, accuracy: 1e-9)
        XCTAssertEqual(try XCTUnwrap(placed.y), 0.525, accuracy: 1e-9)
        let back = view.inPicture(placed)
        XCTAssertEqual(try XCTUnwrap(back.x), 0.5, accuracy: 1e-9)
        XCTAssertEqual(try XCTUnwrap(back.y), 0.5, accuracy: 1e-9)
        // Something done outside the picture has no place in it.
        XCTAssertNil(view.inPicture(Action(action: .click, x: 0.9, y: 0.9)).x)
        XCTAssertEqual(ScreenView.whole.onDisplay(seen), seen)
    }

    func testCutPictureAndItsViewAgree() throws {
        let context = try XCTUnwrap(CGContext(data: nil, width: 200, height: 100, bitsPerComponent: 8, bytesPerRow: 0,
                                              space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue))
        let image = try XCTUnwrap(context.makeImage())
        let (part, view) = LiveDesktopDriver.cut(image, to: ScreenView(region: CGRect(x: 0.101, y: 0.2, width: 0.5, height: 0.5)))
        XCTAssertEqual(Double(part.width), view.region.width * 200, accuracy: 1e-6)
        XCTAssertEqual(Double(part.height), view.region.height * 100, accuracy: 1e-6)
        XCTAssertLessThanOrEqual(view.region.minX, 0.101)
        XCTAssertGreaterThanOrEqual(view.region.maxX, 0.601)
        XCTAssertTrue(LiveDesktopDriver.cut(image, to: .whole).1.isWhole)
    }

    func testThePictureIsLeftOutOnlyForAControlTheListNames() {
        let controls = ["Reload", "Save As…", "Cancel"]
        XCTAssertTrue(PictureNeed.listIsEnough(request: "press reload", controls: controls))
        XCTAssertTrue(PictureNeed.listIsEnough(request: "Click Save As", controls: controls))
        XCTAssertFalse(PictureNeed.listIsEnough(request: "press submit", controls: controls))
        XCTAssertFalse(PictureNeed.listIsEnough(request: "press the red reload", controls: controls))
        XCTAssertFalse(PictureNeed.listIsEnough(request: "press the second reload", controls: controls))
        XCTAssertFalse(PictureNeed.listIsEnough(request: "press reload", controls: controls + ["Reload"]))
        XCTAssertFalse(PictureNeed.listIsEnough(request: "press reload", controls: []))
    }
}
