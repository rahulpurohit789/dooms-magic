import AppKit
import SwiftUI
import XCTest
@testable import DoomsMagic

final class BorderlessHostingTests: XCTestCase {
    @MainActor
    func testHostingViewNeverSizesItsWindowOrReadsSafeArea() {
        let view = BorderlessHosting.view(Text("Doom's Magic").frame(width: 333.3, height: 101.7))
        XCTAssertTrue(view.sizingOptions.isEmpty)
        XCTAssertTrue(view.safeAreaRegions.isEmpty)
    }

    @MainActor
    func testBorderlessPanelKeepsItsFrameWhenContentChangesSize() {
        let panel = NSPanel(contentRect: CGRect(x: 100, y: 100, width: 300, height: 200),
                            styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.contentView = BorderlessHosting.view(Color.clear.frame(width: 961.37, height: 677.9))
        panel.layoutIfNeeded()
        XCTAssertEqual(panel.frame, CGRect(x: 100, y: 100, width: 300, height: 200))
    }

    /// Every hosting view in a borderless panel goes through BorderlessHosting.
    func testNoBareHostingViewsInSources() throws {
        let sources = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("Sources/DoomsMagic")
        // The movie desk is a titled window and keeps its own hosting view.
        let allowed: Set<String> = ["BorderlessHosting.swift", "MovieStudio.swift"]
        let files = try FileManager.default.contentsOfDirectory(at: sources, includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "swift" && !allowed.contains($0.lastPathComponent) }
        XCTAssertFalse(files.isEmpty)
        for file in files {
            let text = try String(contentsOf: file, encoding: .utf8)
            XCTAssertFalse(text.contains("NSHostingView("), "\(file.lastPathComponent) builds a bare NSHostingView")
        }
    }

    func testCommandPanelFrameIsWholeOnThePixelGrid() {
        for scale in [CGFloat(1), 2] {
            let frame = PanelPlacement.panelFrame(anchor: CGPoint(x: 756.25, y: 911.5),
                                                  size: CGSize(width: 138.5, height: 131.3), scale: scale)
            for value in [frame.minX, frame.minY, frame.width, frame.height] {
                XCTAssertEqual((value * scale).rounded(), value * scale, accuracy: 0.0001)
            }
            XCTAssertEqual(frame.maxY, 911.5, accuracy: 1)
            XCTAssertEqual(frame.midX, 756.25, accuracy: 1)
        }
        let degenerate = PanelPlacement.panelFrame(anchor: CGPoint(x: CGFloat.nan, y: 0), size: .zero, scale: 2)
        XCTAssertTrue(degenerate.minX.isFinite && degenerate.width >= 1)
    }
}
