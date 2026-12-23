import XCTest
@testable import DoomsMagic

final class ControlPressTests: XCTestCase {
    func testALinkThatOffersOnlyItsMenuIsClickedWithTheMouse() {
        XCTAssertEqual(NativeControl.preferredScopedAction(from: ["AXShowMenu", "AXScrollToVisible"], role: "AXLink"), .coordinateClick)
        XCTAssertEqual(NativeControl.preferredScopedAction(from: ["AXShowMenu"], role: "AXButton"), .coordinateClick)
    }

    func testAPressIsUsedWhereThereIsOneAndAMenuButtonShowsItsMenu() {
        XCTAssertEqual(NativeControl.preferredScopedAction(from: ["AXShowMenu", "AXPress"], role: "AXLink"), .axPress)
        XCTAssertEqual(NativeControl.preferredScopedAction(from: ["AXShowMenu"], role: "AXPopUpButton"), .axShowMenu)
        XCTAssertNil(NativeControl.preferredScopedAction(from: ["AXScrollToVisible"], role: "AXLink"))
    }
}
