import AppKit
import XCTest
@testable import DoomsMagic

final class PicturePixelsTests: XCTestCase {
    private func jpeg(_ width: Int, _ height: Int) -> Data {
        let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height, bitsPerSample: 8, samplesPerPixel: 4,
                                   hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
        return rep.representation(using: .jpeg, properties: [:])!
    }

    private func client(_ provider: Provider) throws -> Client {
        var settings = Settings()
        settings.provider = provider
        settings.model = "m"
        settings.allowActions = true
        return try Client(settings, key: "k")
    }

    private func words(_ request: URLRequest) throws -> String {
        let body = try XCTUnwrap(JSONSerialization.jsonObject(with: XCTUnwrap(request.httpBody)) as? [String: Any])
        let parts = try XCTUnwrap(((body["messages"] as? [[String: Any]])?.first?["content"]) as? [[String: Any]])
        return try XCTUnwrap(parts.compactMap { $0["text"] as? String }.first)
    }

    /// The sizes the provider's own guide gives.
    func testAPictureIsMadeAsSmallAsTheProviderWouldMakeIt() {
        XCTAssertEqual(PicturePixels.fitted(1920, 1080), PicturePixels(width: 1456, height: 819))
        XCTAssertEqual(PicturePixels.fitted(1075, 1520), PicturePixels(width: 924, height: 1307))
        XCTAssertEqual(PicturePixels.fitted(1216, 856), PicturePixels(width: 1216, height: 856))
        XCTAssertEqual(PicturePixels(jpeg: PicturePixels.fitting(jpeg(1512, 982))), PicturePixels.fitted(1512, 982))
        let small = jpeg(300, 200)
        XCTAssertEqual(PicturePixels.fitting(small), small)
    }

    func testPlacesGoOutAndComeBackAsTheSamePlace() {
        let size = PicturePixels(width: 1216, height: 856)
        let click = Action(action: .click, x: 0.0932, y: 0.3065)
        let told = size.pixels(click)
        XCTAssertEqual(told.x, 113)
        XCTAssertEqual(told.y, 262)
        let read = size.fractions(told)
        XCTAssertEqual(read.x ?? 0, 0.0932, accuracy: 0.001)
        XCTAssertEqual(read.y ?? 0, 0.3065, accuracy: 0.001)
        // Fractions still count as fractions, and a place outside the picture is turned down.
        XCTAssertEqual(size.fractions(click), click)
        XCTAssertThrowsError(try size.fractions(Action(action: .click, x: 1300, y: 20)).validated())
        XCTAssertNoThrow(try size.fractions(Action(action: .highlight, x: 1000, y: 800, width: 217, height: 56)).validated())
    }

    func testOnlyClaudeIsAskedForPixels() throws {
        let asked = try client(.anthropic).pixels(of: jpeg(400, 300))
        XCTAssertEqual(asked, PicturePixels(width: 400, height: 300))
        XCTAssertNil(try client(.chat).pixels(of: jpeg(400, 300)))
        let history = [Action(action: .click, x: 0.5, y: 0.5)]
        let pixels = try Client.instruction(prompt: "p", previous: [], history: history, control: true, pixels: asked)
        XCTAssertTrue(pixels.contains("400 wide and 300 high"), pixels)
        XCTAssertTrue(pixels.contains("\"x\":200") && pixels.contains("\"y\":150"), pixels)
        XCTAssertFalse(pixels.contains("0...1"))
        XCTAssertTrue(try Client.instruction(prompt: "p", previous: [], history: history, control: true).contains("fractions 0...1"))
    }

    func testAPixelReplyIsReadAsAPlaceInThePicture() throws {
        let reply = #"{"content":[{"type":"text","text":"{\"action\":\"click\",\"x\":113,\"y\":262}"}]}"#
        let action = try client(.anthropic).decode(Data(reply.utf8), pixels: PicturePixels(width: 1216, height: 856))
        XCTAssertEqual(action.x ?? 0, 113.0 / 1216, accuracy: 0.0001)
        XCTAssertEqual(action.y ?? 0, 262.0 / 856, accuracy: 0.0001)
    }
}
