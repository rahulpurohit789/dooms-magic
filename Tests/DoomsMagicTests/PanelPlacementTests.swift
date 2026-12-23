import XCTest
@testable import DoomsMagic

final class PanelPlacementTests: XCTestCase {
    private let frames: [CGRect] = [
        CGRect(x: 0, y: 0, width: 1024, height: 743),          // runner, 1x
        CGRect(x: 0, y: 0, width: 1512, height: 944),          // laptop at 2x, points
        CGRect(x: -1920, y: 0, width: 1920, height: 1055),     // display left of the primary
        CGRect(x: 1512, y: -1440, width: 2560, height: 1415),  // display above and right
        CGRect(x: 0, y: 0, width: 60, height: 40),             // smaller than the panel
        CGRect(x: 10, y: 10, width: 0, height: 0)              // degenerate
    ]

    private func assertFinite(_ point: CGPoint, _ message: String, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertTrue(point.x.isFinite && point.y.isFinite, message, file: file, line: line)
    }

    func testDragStaysInsideEveryFrameEvenWhenThePanelIsLarger() {
        let translations = [CGSize.zero, CGSize(width: 5000, height: -5000), CGSize(width: -5000, height: 5000),
                            CGSize(width: CGFloat.infinity, height: CGFloat.nan),
                            CGSize(width: CGFloat.greatestFiniteMagnitude, height: -CGFloat.greatestFiniteMagnitude)]
        for frame in frames {
            for size in [CGSize(width: 90, height: 90), CGSize(width: 520, height: 700), CGSize(width: 4000, height: 3000)] {
                for translation in translations {
                    let start = CGPoint(x: frame.midX, y: frame.maxY - 2)
                    let result = PanelPlacement.dragged(from: start, translation: translation, in: frame,
                                                        panelWidth: size.width, panelHeight: size.height)
                    assertFinite(result.anchor, "\(frame) \(size) \(translation)")
                    XCTAssertGreaterThanOrEqual(result.anchor.x, frame.minX - 1)
                    XCTAssertLessThanOrEqual(result.anchor.x, frame.maxX + 1)
                    XCTAssertLessThanOrEqual(result.anchor.y, frame.maxY.rounded() + 1)
                    let again = PanelPlacement.anchor(for: result.dock, in: frame, panelWidth: size.width)
                    assertFinite(again, "dock \(result.dock) in \(frame)")
                }
            }
        }
    }

    func testDockAnchorsAreFiniteForEveryDock() {
        let docks: [PanelDock] = [.topCenter, .topLeft, .topRight, .custom(xRatio: 0.5, yRatio: 0.5),
                                  .custom(xRatio: .nan, yRatio: .infinity), .custom(xRatio: -3, yRatio: 9)]
        for frame in frames {
            for dock in docks {
                for width in [CGFloat(0), 90, 138, 10_000] {
                    assertFinite(PanelPlacement.anchor(for: dock, in: frame, panelWidth: width), "\(dock) \(frame)")
                }
            }
        }
    }

    func testReclampingADockedPanelDoesNotDependOnHoverWidth() {
        // A panel docked at the left edge is reclamped with its measured width on every resize.
        // The mark row has one width, so hovering cannot move a docked mark.
        let frame = CGRect(x: 0, y: 0, width: 1512, height: 944)
        let docked = PanelPlacement.dragged(from: CGPoint(x: 20, y: 942), translation: .zero, in: frame,
                                            panelWidth: Controls.markRowWidth + 28, panelHeight: 90)
        let reclamped = PanelPlacement.dragged(from: docked.anchor, translation: .zero, in: frame,
                                               panelWidth: Controls.markRowWidth + 28, panelHeight: 90)
        XCTAssertEqual(docked.anchor, reclamped.anchor)
        XCTAssertEqual(docked.dock, .topLeft)
    }

    func testHoverCannotChangeTheMarkRow() {
        // The close affordance sits inside the fixed row, so it shows without growing the row.
        let markLeft = (Controls.markRowWidth - Controls.markSize) / 2
        XCTAssertGreaterThanOrEqual(markLeft + Controls.closeOffset, 0)
        XCTAssertLessThanOrEqual(markLeft + Controls.closeOffset + 24, Controls.markRowWidth)
    }

    func testScreenTranslationFlipsAndRejectsNonFinite() {
        XCTAssertEqual(PanelPlacement.screenTranslation(from: CGPoint(x: 100, y: 500), to: CGPoint(x: 160, y: 420)),
                       CGSize(width: 60, height: 80))
        XCTAssertEqual(PanelPlacement.screenTranslation(from: CGPoint(x: -1900, y: 20), to: CGPoint(x: -1950, y: 70)),
                       CGSize(width: -50, height: -50))
        let bad = PanelPlacement.screenTranslation(from: .zero, to: CGPoint(x: CGFloat.nan, y: CGFloat.infinity))
        XCTAssertEqual(bad, .zero)
    }

    func testCursorHomeOnDisplaysWithOtherOrigins() {
        for frame in frames {
            let home = PanelPlacement.cursorHome(for: CGPoint(x: frame.midX, y: frame.maxY - 2), in: frame)
            assertFinite(home, "\(frame)")
            XCTAssertEqual(home.x, frame.width / 2 + 31, accuracy: 0.001)
            XCTAssertEqual(home.y, 51, accuracy: 0.001)
        }
    }
}
