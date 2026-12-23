import XCTest
@testable import DoomsMagic

/// Which apps get real key strokes. Words placed through Accessibility show in a browser's address bar but are not taken
/// for typed, so Return after them opened nothing.
final class TypingWayTests: XCTestCase {
    private var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("typing-way-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }

    override func tearDown() { try? FileManager.default.removeItem(at: folder) }

    private func app(_ name: String, parts: [String] = [], info: [String: Any] = [:]) throws -> URL {
        let app = folder.appendingPathComponent(name + ".app")
        try FileManager.default.createDirectory(at: app.appendingPathComponent("Contents/Frameworks"), withIntermediateDirectories: true)
        for part in parts {
            try FileManager.default.createDirectory(at: app.appendingPathComponent("Contents/Frameworks/" + part), withIntermediateDirectories: true)
        }
        var info = info
        info["CFBundleIdentifier"] = "test." + name
        try PropertyListSerialization.data(fromPropertyList: info, format: .xml, options: 0)
            .write(to: app.appendingPathComponent("Contents/Info.plist"))
        return app
    }

    func testBrowsersGetKeyStrokes() {
        for bundle in ["com.google.Chrome", "com.apple.Safari", "org.mozilla.firefox"] {
            XCTAssertTrue(TypingWay.needsKeys(bundle: bundle, at: nil), bundle)
        }
        XCTAssertFalse(TypingWay.needsKeys(bundle: "com.apple.Notes", at: nil))
    }

    func testAppsMadeOfABrowserGetKeyStrokesUnderAnyName() throws {
        let electron = try app("Chat", parts: ["Chat Helper (Renderer).app"])
        let renamed = try app("Renamed", parts: ["Own Framework.framework/Versions/A/Helpers/Renamed (Renderer).app"])
        let native = try app("Native", parts: ["Sparkle.framework/Versions/B"])
        XCTAssertTrue(TypingWay.needsKeys(bundle: "test.Chat", at: electron))
        XCTAssertTrue(TypingWay.needsKeys(bundle: "test.Renamed", at: renamed))
        XCTAssertFalse(TypingWay.needsKeys(bundle: "test.Native", at: native))
    }

    func testAppsFromIPadGetKeyStrokes() throws {
        let catalyst = try app("Pad", info: ["UIDeviceFamily": [2, 6]])
        XCTAssertTrue(TypingWay.needsKeys(bundle: "test.Pad", at: catalyst))
    }
}
