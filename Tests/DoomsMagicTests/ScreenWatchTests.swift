import AppKit
import CoreVideo
import XCTest
@testable import DoomsMagic

final class ScreenWatchTests: XCTestCase {
    private let whole = CGRect(x: 0, y: 0, width: 1, height: 1)
    private let blank = [UInt8](repeating: 200, count: Thumbnail.width * Thumbnail.height)

    /// The screen with a box in it, given in cells.
    private func box(_ x: Range<Int>, _ y: Range<Int>, _ value: UInt8 = 20) -> [UInt8] {
        var pixels = blank
        for row in y { for column in x { pixels[row * Thumbnail.width + column] = value } }
        return pixels
    }

    func testOnlyWhatIsOnNeitherLookCameAndWent() {
        let message = box(40..<60, 10..<14)
        XCTAssertTrue(Passing.shows(message, before: blank, after: blank, in: whole))
        XCTAssertFalse(Passing.shows(message, before: blank, after: message, in: whole), "still there")
        XCTAssertFalse(Passing.shows(message, before: message, after: blank, in: whole), "seen already")
        XCTAssertFalse(Passing.shows(box(40..<41, 10..<12), before: blank, after: blank, in: whole), "a caret")
        XCTAssertFalse(Passing.shows(message, before: blank, after: blank, in: CGRect(x: 0, y: 0.5, width: 1, height: 0.5)), "elsewhere")
        XCTAssertFalse(Passing.shows([], before: blank, after: blank, in: whole))
    }

    func testChangeIsAShareOfTheRegion() {
        let left = box(0..<64, 0..<80)
        XCTAssertEqual(Passing.change(from: blank, to: left, in: whole).share, 0.5, accuracy: 0.001)
        XCTAssertEqual(Passing.change(from: blank, to: left, in: CGRect(x: 0.5, y: 0, width: 0.5, height: 1)).cells, 0)
        XCTAssertEqual(Passing.change(from: blank, to: blank, in: whole).cells, 0)
        XCTAssertEqual(Passing.change(from: [], to: blank, in: whole).cells, 0)
        XCTAssertEqual(Passing.change(from: blank, to: left, in: CGRect(x: 2, y: 2, width: 1, height: 1)).cells, 0)
    }

    /// A frame of the stream and a single capture of the same screen have to give the same small picture.
    func testAFrameAndACaptureShrinkAlike() throws {
        let (width, height) = (640, 400)
        var made: CVPixelBuffer?
        CVPixelBufferCreate(nil, width, height, kCVPixelFormatType_32BGRA,
                            [kCVPixelBufferCGImageCompatibilityKey: true, kCVPixelBufferCGBitmapContextCompatibilityKey: true] as CFDictionary, &made)
        let buffer = try XCTUnwrap(made)
        CVPixelBufferLockBaseAddress(buffer, [])
        let space = CGColorSpaceCreateDeviceRGB()
        let context = try XCTUnwrap(CGContext(data: CVPixelBufferGetBaseAddress(buffer), width: width, height: height, bitsPerComponent: 8,
                                              bytesPerRow: CVPixelBufferGetBytesPerRow(buffer), space: space,
                                              bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue))
        context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
        context.setFillColor(CGColor(red: 0.8, green: 0.1, blue: 0.2, alpha: 1))
        context.fill(CGRect(x: 0, y: 300, width: 320, height: 100))
        let image = try XCTUnwrap(context.makeImage())
        CVPixelBufferUnlockBaseAddress(buffer, [])
        let frame = try XCTUnwrap(Thumbnail.of(buffer))
        XCTAssertEqual(frame, try XCTUnwrap(Thumbnail.of(image)))
        XCTAssertTrue(ReadyContext.sameScreen(frame, try XCTUnwrap(Thumbnail.of(image))))
        XCTAssertLessThan(frame[5 * Thumbnail.width + 10], 120, "the red box is at the top left")
        XCTAssertGreaterThan(frame[70 * Thumbnail.width + 100], 240)
    }

    func testWithNoStreamThereIsNothingLive() {
        let watch = ScreenWatch()
        let key = ScreenWatch.Key(displayID: 1, bounds: CGRect(x: 0, y: 0, width: 100, height: 100))
        XCTAssertNil(watch.picture(key))
        XCTAssertNil(watch.thumbnail(key))
        XCTAssertNil(watch.stillFor(key))
        XCTAssertNil(watch.passing(key, from: blank, since: .now, to: blank, in: .whole))
        watch.end()
    }

    func testWaitsGetFurtherApart() {
        XCTAssertEqual(LiveRule.pause(afterWakes: 0), .zero)
        XCTAssertEqual(LiveRule.pause(afterWakes: 1), .seconds(1))
        XCTAssertEqual(LiveRule.pause(afterWakes: 3), .seconds(4))
        XCTAssertEqual(LiveRule.pause(afterWakes: 40), .seconds(30))
    }

    func testTheAreaAroundAClickStaysOnTheDisplay() throws {
        XCTAssertNil(LiveRule.aroundTarget(Action(action: .click, control: 2)))
        let corner = try XCTUnwrap(LiveRule.aroundTarget(Action(action: .click, x: 0, y: 1)))
        XCTAssertTrue(whole.contains(corner))
        XCTAssertFalse(Passing.cells(in: corner).isEmpty)
    }

    func testAWaitIsCheckedAndIsNoInput() throws {
        XCTAssertNoThrow(try Action(action: .wait).validated())
        XCTAssertFalse(Action(action: .wait).needsInput)
        XCTAssertFalse(StepBatch.canFollow(Action(action: .wait)))
        func decoded(_ json: String) throws -> Action { try JSONDecoder().decode(Action.self, from: Data(json.utf8)).validated() }
        XCTAssertEqual(try decoded(#"{"action":"wait","seconds":60,"x":0.1,"y":0.1,"width":0.5,"height":0.2}"#).seconds, 60)
        XCTAssertThrowsError(try decoded(#"{"action":"wait","seconds":0}"#))
        XCTAssertThrowsError(try decoded(#"{"action":"wait","seconds":601}"#))
        XCTAssertThrowsError(try decoded(#"{"action":"wait","x":0.1,"y":0.1}"#))
        XCTAssertThrowsError(try decoded(#"{"action":"wait","x":0.8,"y":0.1,"width":0.5,"height":0.2}"#))
    }

    func testAnOvertakenReplyIsLeft() async throws {
        let slow = StepFeed { give in
            try await Task.sleep(for: .seconds(5))
            give(Action(action: .done, message: "Late"))
        }
        let started = ContinuousClock.now
        let left = try await slow.next { true }
        XCTAssertTrue(left.overtaken)
        XCTAssertLessThan(ContinuousClock.now - started, .seconds(1))
        let quick = StepFeed { give in give(Action(action: .done, message: "Here")) }
        let kept = try await quick.next { try? await Task.sleep(for: .seconds(5)); return false }
        XCTAssertFalse(kept.overtaken)
        XCTAssertEqual(kept.action?.message, "Here")
        let steady = StepFeed { give in
            try await Task.sleep(for: .milliseconds(100))
            give(Action(action: .done, message: "Still here"))
        }
        let steadied = try await steady.next { false }
        XCTAssertEqual(steadied.action?.message, "Still here")
    }

    func testTheSecondPictureFollowsTheScreen() throws {
        for (provider, endpoint) in [(Provider.chat, "http://127.0.0.1:9/v1/chat/completions"), (.anthropic, "http://127.0.0.1:9/v1/messages"),
                                     (.gemini, "http://127.0.0.1:9/v1beta/models/m:generateContent")] {
            let client = try Client(Settings(provider: provider, endpoint: endpoint, model: "m", allowActions: true), key: "fixture")
            XCTAssertTrue(client.takesTwoPictures)
            func pictures(_ jpeg: Data, _ passing: Data) throws -> [Int] {
                let body = String(decoding: try XCTUnwrap(client.request(prompt: "p", jpeg: jpeg, passing: passing).httpBody), as: UTF8.self)
                    .replacingOccurrences(of: "\\/", with: "/")
                return [Data("first".utf8), Data("second".utf8)].compactMap { picture in
                    body.range(of: picture.base64EncodedString()).map { body.distance(from: body.startIndex, to: $0.lowerBound) }
                }
            }
            let both = try pictures(Data("first".utf8), Data("second".utf8))
            XCTAssertEqual(both.count, 2)
            XCTAssertEqual(both, both.sorted())
            XCTAssertEqual(try pictures(Data("first".utf8), Data()).count, 1)
            XCTAssertEqual(try pictures(Data(), Data("second".utf8)).count, 0, "nothing goes when the screen may not")
        }
    }
}
