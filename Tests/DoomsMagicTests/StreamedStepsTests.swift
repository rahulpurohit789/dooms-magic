import XCTest
@testable import DoomsMagic

final class StepBatchTests: XCTestCase {
    func testFinishedStepsAreFoundWhileTheReplyGrows() throws {
        let reply = #"{"steps":[{"action":"key","text":"cmd+t"},{"action":"type","text":"a } ] \" b"},{"action":"key","text":"return"}]}"#
        XCTAssertEqual(StepBatch.objects(in: String(reply.prefix(30)))?.steps, [])
        let first = try XCTUnwrap(StepBatch.objects(in: String(reply.prefix(50))))
        XCTAssertEqual(first.steps, [#"{"action":"key","text":"cmd+t"}"#])
        XCTAssertFalse(first.closed)
        let all = try XCTUnwrap(StepBatch.objects(in: reply))
        XCTAssertEqual(all.steps.count, 3)
        XCTAssertTrue(all.closed)
        XCTAssertNotNil(StepBatch.objects(in: "```json\n" + reply))
    }

    func testNothingRunsOutOfAnExplanation() {
        XCTAssertNil(StepBatch.objects(in: #"I could send {"steps":[{"action":"key","text":"return"}]}"#))
        XCTAssertNil(StepBatch.objects(in: #"<think>{"steps":[{"action":"key","text":"return"}]}"#))
        XCTAssertNil(StepBatch.objects(in: #"{"action":"key","text":"return"}"#))
    }

    func testOnlyStepsThatNeedNoLookMayFollow() {
        XCTAssertTrue(StepBatch.canFollow(Action(action: .type, text: "a")))
        XCTAssertTrue(StepBatch.canFollow(Action(action: .click, control: 2)))
        XCTAssertFalse(StepBatch.canFollow(Action(action: .click, x: 0.5, y: 0.5)))
        XCTAssertFalse(StepBatch.canFollow(Action(action: .done, message: "Done")))
        XCTAssertFalse(StepBatch.canFollow(Action(action: .open, text: "Mail")))
    }
}

/// Replies over a stand-in connection that sends each piece on its own, with a pause before chosen ones.
final class StreamedReplyTests: XCTestCase {
    private let batch = #"{"steps":[{"action":"key","text":"cmd+t"},{"action":"type","text":"weather"},{"action":"click","x":0.5,"y":0.5},{"action":"key","text":"return"}]}"#

    override func setUp() { PieceFixture.reset() }

    private func client(_ provider: Provider = .chat, model: String = UUID().uuidString) throws -> Client {
        let endpoint: String
        switch provider {
        case .anthropic: endpoint = "http://127.0.0.1:9/v1/messages"
        case .gemini: endpoint = "http://127.0.0.1:9/v1beta/models/\(model):generateContent"
        default: endpoint = "http://127.0.0.1:9/v1/chat/completions"
        }
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [PieceFixture.self]
        return try Client(Settings(provider: provider, endpoint: endpoint, model: model, allowActions: true), key: "fixture",
                          session: URLSession(configuration: config))
    }

    private func steps(_ client: Client, strict: Bool = false) throws -> StepFeed {
        try client.steps(prompt: "open a tab and search for weather", jpeg: Data([0xFF, 0xD8]), previous: [], history: [],
                         expectsAction: true, strict: strict)
    }

    private func rest(of feed: StepFeed) async throws -> [Action] {
        var all: [Action] = []
        while let step = try await feed.next() { all.append(step) }
        return all
    }

    private func chatEvents(_ text: String, finish: String? = "stop") -> [String] {
        var events = stride(from: 0, to: text.count, by: 9).map { start -> String in
            let piece = String(text.dropFirst(start).prefix(9))
            return line(["choices": [["delta": ["content": piece]]]])
        }
        if let finish { events += [line(["choices": [["delta": [:] as [String: Any], "finish_reason": finish]]]), "data: [DONE]\n\n"] }
        return events
    }

    private func line(_ event: [String: Any]) -> String {
        "data: " + String(decoding: try! JSONSerialization.data(withJSONObject: event), as: UTF8.self) + "\n\n"
    }

    func testTheFirstStepArrivesBeforeTheReplyIsFinished() async throws {
        PieceFixture.answers = [.init(pieces: chatEvents(batch), pauseBefore: 8, pause: 0.6)]
        let started = ContinuousClock.now
        let feed = try steps(try client())
        let first = try await feed.next()
        XCTAssertEqual(first?.text, "cmd+t")
        XCTAssertLessThan(ContinuousClock.now - started, .milliseconds(500))
        // The click at a place needs a look first, so the list ends before it, and what is after it never runs.
        let others = try await rest(of: feed)
        XCTAssertEqual(others.map(\.text), ["weather"])
        XCTAssertTrue(PieceFixture.bodies[0].contains("\"stream\":true"))
        XCTAssertTrue(PieceFixture.bodies[0].contains("steps"))
    }

    func testAStrictRequestAsksForOneStepInOnePiece() async throws {
        PieceFixture.answers = [.init(pieces: [line(["x": 1])], status: 200,
                                      whole: #"{"choices":[{"message":{"content":"{\"action\":\"key\",\"text\":\"return\"}"},"finish_reason":"stop"}]}"#)]
        let all = try await rest(of: try steps(try client(), strict: true))
        XCTAssertEqual(all.map(\.text), ["return"])
        XCTAssertFalse(PieceFixture.bodies[0].contains("\"stream\":true"))
    }

    func testSingleStepAndCutOffReplies() async throws {
        PieceFixture.answers = [.init(pieces: chatEvents(#"{"action":"key","text":"cmd+t"}"#))]
        let one = try await rest(of: try steps(try client()))
        XCTAssertEqual(one.map(\.text), ["cmd+t"])
        // A connection that closes early is a reply cut off, not a finished one.
        for finish in [nil, "length"] as [String?] {
            PieceFixture.answers = [.init(pieces: chatEvents(#"{"action":"key","text":"cm"#, finish: finish))]
            do {
                _ = try await rest(of: try steps(try client()))
                XCTFail("Expected a cut off reply")
            } catch let issue as ModelReplyIssue { XCTAssertEqual(issue.kind, .cutOff) }
        }
    }

    func testAServerThatCannotStreamIsAskedTheOrdinaryWayAndRemembered() async throws {
        let whole = #"{"choices":[{"message":{"content":"{\"action\":\"key\",\"text\":\"cmd+t\"}"},"finish_reason":"stop"}]}"#
        PieceFixture.answers = [.init(pieces: [], status: 400, whole: #"{"error":{"message":"stream is not supported"}}"#),
                                .init(pieces: [], whole: whole), .init(pieces: [], whole: whole)]
        let model = UUID().uuidString
        for _ in 0..<2 {
            let all = try await rest(of: try steps(try client(model: model)))
            XCTAssertEqual(all.map(\.text), ["cmd+t"])
        }
        XCTAssertEqual(PieceFixture.bodies.map { $0.contains("\"stream\":true") }, [true, false, false])
    }

    func testMessagesAndGeminiStreams() async throws {
        let start = line(["type": "message_start", "message": ["usage": ["input_tokens": 5]]])
        let text = line(["type": "content_block_delta", "delta": ["type": "text_delta", "text": batch]])
        let stop = line(["type": "message_delta", "delta": ["stop_reason": "end_turn"], "usage": ["output_tokens": 7]])
        PieceFixture.answers = [.init(pieces: [start, text, stop]),
                                .init(pieces: [line(["candidates": [["content": ["parts": [["text": batch]]], "finishReason": "STOP"]]])])]
        let messages = try await rest(of: try steps(try client(.anthropic)))
        XCTAssertEqual(messages.map(\.text), ["cmd+t", "weather"])
        let gemini = try await rest(of: try steps(try client(.gemini)))
        XCTAssertEqual(gemini.map(\.text), ["cmd+t", "weather"])
        XCTAssertTrue(PieceFixture.urls[1].contains(":streamGenerateContent"))
        XCTAssertTrue(PieceFixture.urls[1].contains("alt=sse"))
    }

    func testAnErrorInTheStreamIsReported() async throws {
        PieceFixture.answers = [.init(pieces: [line(["error": ["message": "Overloaded"]])])]
        do {
            _ = try await rest(of: try steps(try client()))
            XCTFail("Expected the error")
        } catch { XCTAssertTrue(error.localizedDescription.contains("Overloaded"), error.localizedDescription) }
    }

    func testStoppingEndsTheWait() async throws {
        PieceFixture.answers = [.init(pieces: chatEvents(batch), pauseBefore: 0, pause: 5)]
        let feed = try steps(try client())
        let waiting = Task { try await feed.next() }
        try await Task.sleep(for: .milliseconds(100))
        let started = ContinuousClock.now
        waiting.cancel()
        do {
            _ = try await waiting.value
            XCTFail("Expected a cancellation")
        } catch { XCTAssertTrue(error is CancellationError, "\(error)") }
        XCTAssertLessThan(ContinuousClock.now - started, .seconds(1))
    }
}

/// Answers each request with the next entry: server-sent pieces, or a whole body.
final class PieceFixture: URLProtocol, @unchecked Sendable {
    struct Answer {
        var pieces: [String]
        var pauseBefore = -1
        var pause = 0.0
        var status = 200
        var whole: String?
    }

    private static let lock = NSLock()
    nonisolated(unsafe) private static var _answers: [Answer] = []
    nonisolated(unsafe) private static var _bodies: [String] = []
    nonisolated(unsafe) private static var _urls: [String] = []
    static var answers: [Answer] {
        get { lock.withLock { _answers } }
        set { lock.withLock { _answers = newValue } }
    }
    static var bodies: [String] { lock.withLock { _bodies } }
    static var urls: [String] { lock.withLock { _urls } }
    static func reset() { lock.withLock { (_answers, _bodies, _urls) = ([], [], []) } }

    private let ended = NSLock()
    private var stopped = false

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        var body = request.httpBody ?? Data()
        if body.isEmpty, let stream = request.httpBodyStream {
            stream.open()
            var buffer = [UInt8](repeating: 0, count: 4096)
            while case let count = stream.read(&buffer, maxLength: buffer.count), count > 0 { body.append(contentsOf: buffer[..<count]) }
            stream.close()
        }
        let answer = Self.lock.withLock { () -> Answer in
            Self._bodies.append(String(decoding: body, as: UTF8.self))
            Self._urls.append(request.url!.absoluteString)
            return Self._answers.isEmpty ? Answer(pieces: [], status: 500, whole: "{}") : Self._answers.removeFirst()
        }
        let type = answer.whole == nil ? "text/event-stream" : "application/json"
        let response = HTTPURLResponse(url: request.url!, statusCode: answer.status, httpVersion: nil, headerFields: ["Content-Type": type])!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        if let whole = answer.whole {
            client?.urlProtocol(self, didLoad: Data(whole.utf8))
            client?.urlProtocolDidFinishLoading(self)
            return
        }
        Thread.detachNewThread { [self] in
            for (index, piece) in answer.pieces.enumerated() {
                if index == answer.pauseBefore { Thread.sleep(forTimeInterval: answer.pause) }
                guard !ended.withLock({ stopped }) else { return }
                client?.urlProtocol(self, didLoad: Data(piece.utf8))
            }
            if !ended.withLock({ stopped }) { client?.urlProtocolDidFinishLoading(self) }
        }
    }

    override func stopLoading() { ended.withLock { stopped = true } }
}
