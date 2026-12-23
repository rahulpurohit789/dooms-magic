import AppKit
import ScreenCaptureKit
import XCTest
@testable import DoomsMagic

/// Times reading the screen as it is now. Runs only with DOOMSMAGIC_LIVE_TIMINGS=1: it looks at the real screen, keeps
/// nothing, presses nothing and prints only times and sizes.
final class LiveTimings: XCTestCase {
    private func median(_ label: String, _ count: Int = 9, _ body: () async throws -> String?) async throws {
        var times: [Double] = []
        var note: String?
        for _ in 0..<count {
            let start = ContinuousClock.now
            note = try await body()
            times.append((ContinuousClock.now - start) / .milliseconds(1))
        }
        times.sort()
        print(String(format: "LIVE %@: median %.1f ms, slowest %.1f ms%@", label, times[count / 2], times[count - 1],
                     note.map { " · " + $0 } ?? ""))
    }

    @MainActor
    func testReadingTheScreen() async throws {
        guard ProcessInfo.processInfo.environment["DOOMSMAGIC_LIVE_TIMINGS"] == "1" else { throw XCTSkip("Reads the real screen") }
        let screen = try XCTUnwrap(NSScreen.main)
        let display = Desktop(screen: screen)
        let bounds = display.bounds
        try await median("window list") { "\(Workspace(display).windows.count) windows" }
        try await median("lookup of what can be captured") {
            "\(try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true).windows.count) windows"
        }
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let shown = try XCTUnwrap(content.displays.first { $0.displayID == display.id })
        let filter = SCContentFilter(display: shown, excludingApplications: [], exceptingWindows: [])
        let config = SCStreamConfiguration()
        let scale = min(1, 1600 / max(bounds.width, bounds.height))
        config.width = Int(bounds.width * scale)
        config.height = Int(bounds.height * scale)
        try await median("capture of the display") {
            let image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
            return "\(image.width)x\(image.height)"
        }
        let image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config)
        try await median("JPEG of the display") {
            let data = NSBitmapImageRep(cgImage: image).representation(using: .jpeg, properties: [.compressionFactor: 0.82])
            return "\((data?.count ?? 0) / 1024) KB"
        }
        // Doom's Magic leaves itself out of its pictures, for which it needs a window of its own.
        _ = NSApplication.shared
        let own = NSPanel(contentRect: CGRect(x: 4, y: 4, width: 4, height: 4), styleMask: [.borderless, .nonactivatingPanel],
                          backing: .buffered, defer: false)
        own.level = .statusBar
        own.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary]
        own.orderFrontRegardless()
        defer { own.close() }
        try await Task.sleep(for: .milliseconds(300))
        // The live watch: how soon it shows something, what a look costs, and whether a quiet screen keeps it going.
        let began = ContinuousClock.now
        display.beginWatching()
        while display.stillFor == nil, ContinuousClock.now - began < .seconds(3) { try await Task.sleep(for: .milliseconds(5)) }
        print("LIVE watch ready after \(Int((ContinuousClock.now - began) / .milliseconds(1))) ms")
        try await median("screenshot from the watch", 15) { "\(try await display.screenshot(of: .whole).jpeg.count / 1024) KB" }
        try await median("sample from the watch", 15) { "\(try await display.thumbnail().count) cells" }
        var (looks, gone) = (0, 0)
        for _ in 0..<60 {
            try await Task.sleep(for: .milliseconds(50))
            looks += 1
            if display.stillFor == nil { gone += 1 }
        }
        print("LIVE watch missing in \(gone) of \(looks) looks over 3 s")
        display.endWatching()
        XCTAssertNil(display.stillFor)
        try await median("screenshot without the watch", 9) { "\(try await display.screenshot(of: .whole).jpeg.count / 1024) KB" }
        let state = Workspace(display)
        ControlPublishing.shared.isOn = true
        ControlPublishing.shared.ask(state.front)
        try await Task.sleep(for: .seconds(4))
        defer {
            ControlPublishing.shared.restore()
            ControlPublishing.shared.isOn = false
        }
        try await median("control scan of \(state.frontBundle ?? "?")", 5) {
            "\(await NativeControl.scan(pid: state.front, display: bounds).count) controls"
        }
    }
}
