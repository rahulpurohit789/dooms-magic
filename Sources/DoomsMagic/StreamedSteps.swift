import Foundation

/// Several actions in one reply: {"steps":[…]}. The first runs like any single action. Each one after it was chosen
/// before the ones ahead of it ran, so it may only be one that needs no fresh look, and it is checked again before it runs.
enum StepBatch {
    static let maximum = 4

    static let instruction = """
    When you are already sure of the next few actions and none of them needs a new look at the screen, return them together \
    in order, at most \(maximum), e.g. {"steps":[{"action":"key","text":"cmd+t"},{"action":"type","text":"weather"},{"action":"key","text":"return"}]}. \
    After the first, use only type, key, scroll or a listed control ID. Stop before anything that depends on what appears.
    """

    /// Whether an action may follow another without a new look. A place on the screen may have moved by then.
    static func canFollow(_ step: Action) -> Bool {
        switch step.action {
        case .type, .key, .scroll: return true
        case .click: return step.control != nil
        case .point, .highlight, .open, .wait, .done: return false
        }
    }

    /// The finished actions of a reply that is a batch, or nil when it is not one. Only a reply that starts as a batch
    /// counts, so nothing runs out of an explanation or a reasoning block. `closed` is true once the list has ended.
    static func objects(in reply: String) -> (steps: [String], closed: Bool)? {
        guard let start = reply.range(of: #"^\s*(?:```[A-Za-z]*\s*)?\{\s*"steps"\s*:\s*\["#, options: .regularExpression) else { return nil }
        var steps: [String] = []
        var depth = 0
        var begin = start.upperBound
        var inString = false
        var escaped = false
        var index = start.upperBound
        while index < reply.endIndex {
            let character = reply[index]
            if inString {
                if escaped { escaped = false }
                else if character == "\\" { escaped = true }
                else if character == "\"" { inString = false }
            } else if character == "\"" {
                inString = true
            } else if character == "{" {
                if depth == 0 { begin = index }
                depth += 1
            } else if character == "}" {
                depth -= 1
                if depth == 0 { steps.append(String(reply[begin...index])) }
                if depth < 0 { return (steps, true) }
            } else if character == "]", depth == 0 {
                return (steps, true)
            }
            index = reply.index(after: index)
        }
        return (steps, false)
    }
}

/// Puts a streamed reply back together. What it ends with is the body the same request gives without streaming, so the
/// reply is decoded, checked and counted in the one way there is.
struct StreamAssembler {
    let provider: Provider
    private(set) var text = ""
    private var finish: String?
    private var refusal: String?
    private var usage: [String: Any] = [:]
    private var failure: [String: Any]?
    private var blocked: Any?
    private var ended = false

    init(provider: Provider) { self.provider = provider }

    /// Whether the provider said the reply was finished. A connection that just closes has cut it off.
    var isComplete: Bool { ended || finish != nil || failure != nil || blocked != nil }

    mutating func take(line: String) {
        guard line.hasPrefix("data:") else { return }
        let payload = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
        if payload == "[DONE]" { ended = true; return }
        guard let event = (try? JSONSerialization.jsonObject(with: Data(payload.utf8))) as? [String: Any] else { return }
        if let error = event["error"] as? [String: Any] { failure = error; return }
        switch provider {
        case .anthropic: anthropic(event)
        case .gemini: gemini(event)
        default: chat(event)
        }
    }

    private mutating func chat(_ event: [String: Any]) {
        if let counts = event["usage"] as? [String: Any] { usage = counts }
        guard let choice = (event["choices"] as? [[String: Any]])?.first else { return }
        let delta = choice["delta"] as? [String: Any]
        text += delta?["content"] as? String ?? ""
        if let words = delta?["refusal"] as? String { refusal = (refusal ?? "") + words }
        if let reason = choice["finish_reason"] as? String { finish = reason }
    }

    private mutating func anthropic(_ event: [String: Any]) {
        if let message = event["message"] as? [String: Any], let counts = message["usage"] as? [String: Any] { usage = counts }
        if let counts = event["usage"] as? [String: Any] { usage.merge(counts) { $1 } }
        guard let delta = event["delta"] as? [String: Any] else { return }
        if delta["type"] as? String == "text_delta" { text += delta["text"] as? String ?? "" }
        if let reason = delta["stop_reason"] as? String { finish = reason }
    }

    private mutating func gemini(_ event: [String: Any]) {
        if let counts = event["usageMetadata"] as? [String: Any] { usage = counts }
        if let feedback = event["promptFeedback"] as? [String: Any], feedback["blockReason"] != nil { blocked = feedback }
        guard let candidate = (event["candidates"] as? [[String: Any]])?.first else { return }
        let parts = (candidate["content"] as? [String: Any])?["parts"] as? [[String: Any]] ?? []
        text += parts.filter { $0["thought"] as? Bool != true }.compactMap { $0["text"] as? String }.joined()
        if let reason = candidate["finishReason"] as? String { finish = reason }
    }

    /// The whole reply as the provider's ordinary response body.
    func body() throws -> Data {
        if let failure {
            throw UserIssue((failure["message"] as? String).map { "The model stopped: \($0)" } ?? "The model stopped before it finished.")
        }
        let root: [String: Any]
        switch provider {
        case .anthropic:
            root = ["content": [["type": "text", "text": text]], "stop_reason": isComplete ? finish ?? "end_turn" : "max_tokens", "usage": usage]
        case .gemini:
            if let blocked, text.isEmpty { root = ["promptFeedback": blocked] }
            else {
                root = ["candidates": [["content": ["parts": [["text": text]]], "finishReason": isComplete ? finish ?? "STOP" : "MAX_TOKENS"]],
                        "usageMetadata": usage]
            }
        default:
            var message: [String: Any] = ["content": text]
            if let refusal { message["refusal"] = refusal }
            root = ["choices": [["message": message, "finish_reason": isComplete ? finish ?? "stop" : "length"]], "usage": usage]
        }
        return try JSONSerialization.data(withJSONObject: root)
    }
}

/// Asking for a reply piece by piece, for the providers that offer it.
enum StreamedExchange {
    private static let lock = NSLock()
    private static var refused: Set<String> = []

    private static func entry(_ request: URLRequest, _ model: String) -> String { (request.url?.absoluteString ?? "") + " " + model }

    /// The same request, asking for the reply in pieces, or nil where that is not offered or was turned down before.
    static func streaming(_ request: URLRequest, provider: Provider, model: String) -> URLRequest? {
        guard !lock.withLock({ refused.contains(entry(request, model)) }), let sent = request.httpBody,
              var body = (try? JSONSerialization.jsonObject(with: sent)) as? [String: Any] else { return nil }
        var streamed = request
        switch provider {
        case .chat:
            body["stream"] = true
            body["stream_options"] = ["include_usage": true]
        case .anthropic:
            body["stream"] = true
        case .gemini:
            guard let url = request.url, url.path.hasSuffix(":generateContent"),
                  var parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return nil }
            parts.percentEncodedPath = parts.percentEncodedPath.replacingOccurrences(of: ":generateContent", with: ":streamGenerateContent")
            parts.queryItems = (parts.queryItems ?? []) + [URLQueryItem(name: "alt", value: "sse")]
            streamed.url = parts.url
        case .tools, .custom, .demo: return nil
        }
        guard let data = try? JSONSerialization.data(withJSONObject: body) else { return nil }
        streamed.httpBody = data
        return streamed
    }

    /// Remembers until the app quits that this server does not stream.
    static func remember(refusedBy request: URLRequest, model: String) {
        lock.withLock { _ = refused.insert(entry(request, model)) }
    }

    /// Whether to send the request again the ordinary way after a streamed one was turned down: the server named
    /// streaming, or a field the ordinary way already knows how to leave out.
    static func shouldAskWhole(status: Int, data: Data) -> (again: Bool, streamingRefused: Bool) {
        guard [400, 404, 405, 422, 501].contains(status) else { return (false, false) }
        let named = String(decoding: data.prefix(4096), as: UTF8.self).lowercased().contains("stream")
        return (named || !ChatCompletionFields.refused(status: status, data: data).isEmpty, named)
    }
}

/// The actions of one reply, handed over as each is complete. The first is awaited like any reply. The ones after it
/// arrive while the first is already running.
final class StepFeed: @unchecked Sendable {
    private let task: Task<Void, Never>
    private var iterator: AsyncThrowingStream<Action, Error>.Iterator

    init(_ produce: @escaping @Sendable (@escaping @Sendable (Action) -> Void) async throws -> Void) {
        let (stream, continuation) = AsyncThrowingStream<Action, Error>.makeStream()
        iterator = stream.makeAsyncIterator()
        task = Task {
            do {
                try await produce { continuation.yield($0) }
                continuation.finish()
            } catch { continuation.finish(throwing: error) }
        }
    }

    /// The next action, or nil at the end of the reply. Used by one task at a time.
    func next() async throws -> Action? {
        try await withTaskCancellationHandler {
            let next = try await iterator.next()
            // A stopped request also ends the stream, which is not the end of the reply.
            if next == nil { try Task.checkCancellation() }
            return next
        } onCancel: { task.cancel() }
    }

    /// The next action, or nothing when `overtaken` says first that the reply is no longer worth waiting for. The reply
    /// is then stopped.
    func next(unless overtaken: @escaping @Sendable () async -> Bool) async throws -> (action: Action?, overtaken: Bool) {
        try await withThrowingTaskGroup(of: (action: Action?, overtaken: Bool)?.self) { group in
            group.addTask { (try await self.next(), false) }
            group.addTask { await overtaken() ? (nil, true) : nil }
            defer { group.cancelAll() }
            while let result = try await group.next() {
                guard let result else { continue }
                if result.overtaken { stop() }
                return result
            }
            throw CancellationError()
        }
    }

    /// Stops the rest of the reply.
    func stop() { task.cancel() }

    deinit { task.cancel() }
}
