import XCTest
@testable import DoomsMagic

final class ProviderDiscoveryTests: XCTestCase {
    override func tearDown() {
        CatalogFixture.reset()
        super.tearDown()
    }

    private func fixtureSession() -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [CatalogFixture.self]
        return URLSession(configuration: config, delegate: RedirectPolicy(), delegateQueue: nil)
    }

    func testOpenAIDiscoveryProvenanceAndRecommendation() async throws {
        CatalogFixture.handler = { request in
            XCTAssertEqual(request.url?.absoluteString, "https://api.openai.com/v1/models")
            XCTAssertEqual(request.value(forHTTPHeaderField: "Authorization"), "Bearer dummy-openai-key")
            let body = """
            {
              "data": [
                {"id": "text-embedding-3-large"},
                {"id": "whisper-1"},
                {"id": "o1-mini"},
                {"id": "gpt-4o-mini", "context_window": 128000},
                {"id": "gpt-4.1", "context_window": 1000000, "capabilities": {"vision": true, "structured_outputs": true}, "speed_tiers": ["default", "fastest"]}
              ]
            }
            """
            return (200, Data(body.utf8))
        }

        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint)
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "dummy-openai-key",
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(catalog.status, .listed)
        XCTAssertNil(catalog.error)
        XCTAssertEqual(catalog.candidates.map(\.id), ["gpt-4.1", "gpt-4o-mini", "o1-mini"])
        XCTAssertEqual(catalog.recommendation?.modelID, "gpt-4.1")
        XCTAssertEqual(catalog.recommendation?.screenContext, true)
        XCTAssertEqual(catalog.recommendation?.allowActions, true)

        let flagship = try XCTUnwrap(catalog.candidate(id: "gpt-4.1"))
        XCTAssertEqual(flagship.capabilities.vision.supported, true)
        XCTAssertEqual(flagship.capabilities.vision.provenance, .apiMetadata)
        XCTAssertEqual(flagship.capabilities.pace.available, [.standard, .fastest])
        XCTAssertEqual(flagship.capabilities.pace.provenance, .apiMetadata)

        let mini = try XCTUnwrap(catalog.candidate(id: "gpt-4o-mini"))
        XCTAssertEqual(mini.capabilities.vision.supported, true)
        XCTAssertEqual(mini.capabilities.vision.provenance, .inferred)
        XCTAssertEqual(mini.capabilities.pace.available, [.unavailable])
        XCTAssertEqual(mini.capabilities.pace.provenance, .unknown)

        let textOnly = try XCTUnwrap(catalog.candidate(id: "o1-mini"))
        XCTAssertEqual(textOnly.availability, .limited)
        XCTAssertEqual(textOnly.capabilities.vision.supported, false)
        XCTAssertEqual(textOnly.capabilities.desktopActions.supported, false)

        let screenTool = try XCTUnwrap(catalog.tools.first { $0.kind == .screenContext })
        XCTAssertTrue(screenTool.available)
        XCTAssertEqual(screenTool.provenance, .apiMetadata)
    }

    func testAnthropicPaginationAndCapabilities() async throws {
        CatalogFixture.handler = { request in
            XCTAssertEqual(request.value(forHTTPHeaderField: "x-api-key"), "dummy-anthropic-key")
            XCTAssertEqual(request.value(forHTTPHeaderField: "anthropic-version"), "2023-06-01")
            if request.url?.query?.contains("after_id=claude-3-5-haiku") == true {
                let page2 = """
                {"data":[{"id":"claude-sonnet-4-20250514","display_name":"Claude Sonnet 4","max_input_tokens":200000}],"has_more":false}
                """
                return (200, Data(page2.utf8))
            }
            let page1 = """
            {"data":[{"id":"claude-3-5-haiku","display_name":"Claude 3.5 Haiku"}],"has_more":true,"last_id":"claude-3-5-haiku"}
            """
            return (200, Data(page1.utf8))
        }

        let settings = Settings(provider: .anthropic, endpoint: Provider.anthropic.endpoint)
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "dummy-anthropic-key",
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(catalog.status, .listed)
        XCTAssertEqual(catalog.candidates.count, 2)
        XCTAssertEqual(catalog.recommendation?.modelID, "claude-sonnet-4-20250514")
        XCTAssertEqual(catalog.recommendedCandidate?.displayName, "Claude Sonnet 4")
        XCTAssertEqual(catalog.recommendedCandidate?.capabilities.vision.provenance, .inferred)
    }

    func testGeminiPaginationAndGenerateContentFiltering() async throws {
        CatalogFixture.handler = { request in
            XCTAssertEqual(request.url?.path, "/v1beta/models")
            XCTAssertEqual(request.value(forHTTPHeaderField: "x-goog-api-key"), "dummy-gemini-key")
            if request.url?.query?.contains("pageToken=p2") == true {
                let page2 = """
                {
                  "models": [
                    {"name": "models/gemini-2.5-pro", "displayName": "Gemini 2.5 Pro", "inputTokenLimit": 1048576, "supportedGenerationMethods": ["generateContent"]}
                  ]
                }
                """
                return (200, Data(page2.utf8))
            }
            let page1 = """
            {
              "models": [
                {"name": "models/embedding-001", "supportedGenerationMethods": ["embedContent"]},
                {"name": "models/gemini-2.0-flash", "displayName": "Gemini 2.0 Flash", "supportedGenerationMethods": ["generateContent"]}
              ],
              "nextPageToken": "p2"
            }
            """
            return (200, Data(page1.utf8))
        }

        let settings = Settings(provider: .gemini, endpoint: Provider.gemini.endpoint)
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "dummy-gemini-key",
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(catalog.status, .listed)
        XCTAssertEqual(catalog.candidates.map(\.id), ["gemini-2.5-pro", "gemini-2.0-flash"])
        XCTAssertEqual(catalog.recommendation?.modelID, "gemini-2.5-pro")
        XCTAssertEqual(catalog.recommendedCandidate?.capabilities.text.provenance, .apiMetadata)
    }

    func testKeyWithLimitedModelsAndEmptyCompatibleCatalog() async throws {
        CatalogFixture.handler = { _ in
            let body = #"{"data":[{"id":"o1-mini"}]}"#
            return (200, Data(body.utf8))
        }

        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint)
        let limited = try await ProviderCatalog.discover(
            settings: settings,
            key: "restricted-key",
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(limited.status, .listed)
        XCTAssertEqual(limited.recommendation?.modelID, "o1-mini")
        XCTAssertEqual(limited.recommendation?.screenContext, false)
        XCTAssertEqual(limited.recommendation?.allowActions, false)
        XCTAssertFalse(limited.gaps.isEmpty)
        XCTAssertEqual(limited.tools.first { $0.kind == .screenContext }?.available, false)

        CatalogFixture.handler = { _ in
            let body = #"{"data":[{"id":"text-embedding-3-small"}]}"#
            return (200, Data(body.utf8))
        }
        let empty = try await ProviderCatalog.discover(
            settings: settings,
            key: "embeddings-only-key",
            session: fixtureSession(),
            maxRetries: 0
        )
        XCTAssertEqual(empty.status, .emptyCatalog)
        XCTAssertTrue(empty.candidates.isEmpty)
        XCTAssertNil(empty.recommendation)
        XCTAssertTrue(empty.gaps.first?.contains("compatible") == true)
    }

    func testProviderWithNoListingAPIAndSafeProbe() async throws {
        CatalogFixture.handler = { request in
            if request.url?.path.hasSuffix("/models") == true {
                return (404, Data(#"{"error":"not found"}"#.utf8))
            }
            let reply = #"{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}"#
            return (200, Data(reply.utf8))
        }

        let settings = Settings(provider: .chat, endpoint: "http://127.0.0.1:8090/v1/chat/completions", model: "local-vision")
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "",
            probeIfUnlisted: true,
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(catalog.status, .noListingAPI)
        XCTAssertNil(catalog.error)
        XCTAssertEqual(catalog.probe?.status, .verified)
        XCTAssertEqual(catalog.probe?.verifiedStructuredAction, true)
        XCTAssertEqual(catalog.recommendation?.modelID, "local-vision")
        XCTAssertEqual(catalog.recommendation?.provenance, .verifiedProbe)
    }

    func testCustomToolEndpointDiscoveryAndNoListingFallback() async throws {
        CatalogFixture.handler = { request in
            XCTAssertEqual(request.url?.absoluteString, "http://127.0.0.1:9090/v1/models")
            let body = #"{"data":[{"id":"qwen-tools-7b"}]}"#
            return (200, Data(body.utf8))
        }

        let toolSettings = Settings(provider: .tools, endpoint: "http://127.0.0.1:9090/v1/chat/completions")
        let listed = try await ProviderCatalog.discover(
            settings: toolSettings,
            key: "",
            session: fixtureSession(),
            maxRetries: 0
        )

        XCTAssertEqual(listed.status, .listed)
        XCTAssertEqual(listed.recommendation?.modelID, "qwen-tools-7b")
        XCTAssertEqual(listed.recommendation?.screenContext, false)
        XCTAssertEqual(listed.recommendation?.allowActions, false)
        XCTAssertEqual(listed.tools.first { $0.kind == .macTools }?.available, true)
        XCTAssertEqual(listed.tools.first { $0.kind == .screenContext }?.available, false)

        // Custom JSON endpoint has no listing API and supports safe text probe
        var customSettings = Settings(provider: .custom, endpoint: "http://127.0.0.1:9091/step", model: "my-tool")
        customSettings.responsePath = "out.action"
        CatalogFixture.handler = { request in
            XCTAssertEqual(request.url?.absoluteString, "http://127.0.0.1:9091/step")
            let body = #"{"out":{"action":{"action":"done","message":"ok"}}}"#
            return (200, Data(body.utf8))
        }
        let customCatalog = try await ProviderCatalog.discover(
            settings: customSettings,
            key: "",
            probeIfUnlisted: true,
            session: fixtureSession(),
            maxRetries: 0
        )
        XCTAssertEqual(customCatalog.status, .noListingAPI)
        XCTAssertEqual(customCatalog.probe?.status, .verified)
        XCTAssertEqual(customCatalog.tools.first { $0.kind == .customAdapter }?.available, true)
    }

    func testDeniedAccessDistinctFromConnectionFailureAndKeyNotLeaked() async throws {
        let secret = "sk-fixture-secret-never-log-12345"
        CatalogFixture.handler = { _ in (401, Data(#"{"error":"unauthorized"}"#.utf8)) }

        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint)
        let denied = try await ProviderCatalog.discover(
            settings: settings,
            key: secret,
            session: fixtureSession(),
            maxRetries: 2,
            retryDelay: .milliseconds(10)
        )

        XCTAssertEqual(denied.status, .accessDenied)
        XCTAssertFalse(denied.retryable)
        XCTAssertNotNil(denied.error)
        XCTAssertEqual(CatalogFixture.requestCount, 1, "Auth failures must not be retried")
        XCTAssertFalse(denied.summary.contains(secret))
        XCTAssertFalse(denied.gaps.joined().contains(secret))

        CatalogFixture.reset()
        CatalogFixture.handler = { _ in (503, Data()) }
        let failed = try await ProviderCatalog.discover(
            settings: settings,
            key: secret,
            session: fixtureSession(),
            maxRetries: 0
        )
        XCTAssertEqual(failed.status, .connectionFailed)
        XCTAssertTrue(failed.retryable)
    }

    func testRetriesOnTransientFailureSucceeds() async throws {
        CatalogFixture.handler = { _ in
            if CatalogFixture.requestCount == 1 {
                return (503, Data())
            }
            return (200, Data(#"{"data":[{"id":"gpt-4o"}]}"#.utf8))
        }

        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint)
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "dummy-key",
            session: fixtureSession(),
            maxRetries: 2,
            retryDelay: .milliseconds(10)
        )

        XCTAssertEqual(catalog.status, .listed)
        XCTAssertEqual(CatalogFixture.requestCount, 2)
        XCTAssertEqual(catalog.recommendation?.modelID, "gpt-4o")
    }

    func testCancellationDuringSlowDiscovery() async {
        CatalogFixture.delaySeconds = 1.5
        CatalogFixture.handler = { _ in (200, Data(#"{"data":[{"id":"gpt-4o"}]}"#.utf8)) }

        let session = fixtureSession()
        let task = Task {
            try await ProviderCatalog.discover(
                settings: Settings(provider: .chat, endpoint: Provider.chat.endpoint),
                key: "dummy-key",
                session: session,
                maxRetries: 0
            )
        }

        try? await Task.sleep(for: .milliseconds(40))
        task.cancel()

        do {
            _ = try await task.value
            XCTFail("Expected CancellationError")
        } catch is CancellationError {
            // Expected
        } catch {
            XCTFail("Unexpected error: \(error)")
        }
    }

    @MainActor
    func testChangingProviderDuringSlowRequestIgnoresStaleResult() async throws {
        CatalogFixture.perRequestDelay = { request in
            request.url?.host == "api.openai.com" ? 0.35 : 0.01
        }
        CatalogFixture.handler = { request in
            if request.url?.host == "api.openai.com" {
                return (200, Data(#"{"data":[{"id":"gpt-4o"}]}"#.utf8))
            }
            return (200, Data(#"{"data":[{"id":"claude-sonnet-4-20250514"}]}"#.utf8))
        }

        let controller = ProviderDiscoveryController(session: fixtureSession(), maxRetries: 0)
        let slowTask = controller.startDiscovery(
            settings: Settings(provider: .chat, endpoint: Provider.chat.endpoint),
            key: "openai-key"
        )
        try await Task.sleep(for: .milliseconds(25))

        // User switches provider while OpenAI request is still in flight.
        let fastTask = controller.startDiscovery(
            settings: Settings(provider: .anthropic, endpoint: Provider.anthropic.endpoint),
            key: "anthropic-key"
        )

        let fastResult = await fastTask.value
        let slowResult = await slowTask.value

        XCTAssertNil(slowResult)
        XCTAssertEqual(fastResult?.provider, .anthropic)
        XCTAssertEqual(controller.catalog?.provider, .anthropic)
        XCTAssertEqual(controller.catalog?.recommendation?.modelID, "claude-sonnet-4-20250514")
        XCTAssertFalse(controller.isDiscovering)
    }

    func testSafeTextProbeClassifications() async throws {
        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint, model: "gpt-4o")
        let client = try Client(settings, key: "dummy-key", session: fixtureSession())

        // Verified structured JSON action and text-only (no image bytes sent)
        CatalogFixture.handler = { request in
            let body = String(decoding: request.httpBody ?? Data(), as: UTF8.self)
            XCTAssertFalse(body.contains("image_url"))
            return (200, Data(#"{"choices":[{"finish_reason":"stop","message":{"content":"{\"action\":\"done\",\"message\":\"ok\"}"}}]}"#.utf8))
        }
        let verified = try await client.probe()
        XCTAssertEqual(verified.status, .verified)
        XCTAssertTrue(verified.isUsable)
        XCTAssertTrue(verified.verifiedStructuredAction)

        // Plain text response (reachable but not strict Doom's Magic Action JSON)
        CatalogFixture.handler = { _ in
            (200, Data(#"{"choices":[{"finish_reason":"stop","message":{"content":"Hello there"}}]}"#.utf8))
        }
        let textOnly = try await client.probe()
        XCTAssertEqual(textOnly.status, .reachableTextOnly)
        XCTAssertTrue(textOnly.isUsable)
        XCTAssertFalse(textOnly.verifiedStructuredAction)

        // Access denied
        CatalogFixture.handler = { _ in (403, Data()) }
        let denied = try await client.probe()
        XCTAssertEqual(denied.status, .accessDenied)
        XCTAssertFalse(denied.isUsable)

        // Model unavailable
        CatalogFixture.handler = { _ in (404, Data()) }
        let missing = try await client.probe()
        XCTAssertEqual(missing.status, .modelUnavailable)
        XCTAssertFalse(missing.isUsable)

        // Rate limited
        CatalogFixture.handler = { _ in (429, Data()) }
        let limited = try await client.probe()
        XCTAssertEqual(limited.status, .rateLimited)
        XCTAssertFalse(limited.isUsable)
    }

    func testProfilePersistenceWithDiscoverySnapshotAcrossRelaunch() async throws {
        let suite = UUID().uuidString
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }

        CatalogFixture.handler = { _ in
            let body = #"{"data":[{"id":"gpt-4.1","capabilities":{"vision":true},"speed_tiers":["default","fastest"]}]}"#
            return (200, Data(body.utf8))
        }

        let settings = Settings(provider: .chat, endpoint: Provider.chat.endpoint, keyScope: UUID())
        let catalog = try await ProviderCatalog.discover(
            settings: settings,
            key: "dummy",
            session: fixtureSession(),
            maxRetries: 0
        )
        let recommendation = try XCTUnwrap(catalog.recommendation)

        var profile = ModelProfile(settings: settings)
        profile.apply(recommendation, from: catalog)
        profile.recordProbe(ProbeResult(
            status: .verified,
            provider: .chat,
            endpoint: Provider.chat.endpoint,
            model: "gpt-4.1",
            httpStatus: 200,
            latencyMs: 42,
            message: "Verified",
            verifiedStructuredAction: true,
            provenance: .verifiedProbe
        ))

        var library = ModelLibrary()
        library.use(profile)
        try library.save(to: defaults)

        let reloaded = ModelLibrary.load(from: defaults)
        let restored = try XCTUnwrap(reloaded.active)
        XCTAssertEqual(restored.settings.model, "gpt-4.1")
        XCTAssertEqual(restored.settings.usesScreen, true)
        XCTAssertEqual(restored.settings.allowActions, true)
        XCTAssertEqual(restored.discovery?.status, .listed)
        XCTAssertEqual(restored.discovery?.pace, .standard)
        XCTAssertEqual(restored.discovery?.provenance, .verifiedProbe)
        XCTAssertEqual(restored.discovery?.lastProbe?.status, .verified)
    }
}

private final class CatalogFixture: URLProtocol {
    private static let lock = NSLock()
    private static var _handler: ((URLRequest) -> (Int, Data))?
    private static var _delaySeconds: TimeInterval = 0
    private static var _perRequestDelay: ((URLRequest) -> TimeInterval)?
    private static var _requestCount = 0

    private var cancelled = false

    static var handler: ((URLRequest) -> (Int, Data))? {
        get { lock.withLock { _handler } }
        set { lock.withLock { _handler = newValue } }
    }

    static var delaySeconds: TimeInterval {
        get { lock.withLock { _delaySeconds } }
        set { lock.withLock { _delaySeconds = newValue } }
    }

    static var perRequestDelay: ((URLRequest) -> TimeInterval)? {
        get { lock.withLock { _perRequestDelay } }
        set { lock.withLock { _perRequestDelay = newValue } }
    }

    static var requestCount: Int {
        lock.withLock { _requestCount }
    }

    static func reset() {
        lock.withLock {
            _handler = nil
            _delaySeconds = 0
            _perRequestDelay = nil
            _requestCount = 0
        }
    }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        let (handler, delay) = Self.lock.withLock { () -> (((URLRequest) -> (Int, Data))?, TimeInterval) in
            Self._requestCount += 1
            let d = Self._perRequestDelay?(request) ?? Self._delaySeconds
            return (Self._handler, d)
        }

        let deliver = { [weak self] in
            guard let self, !self.cancelled, let url = self.request.url else { return }
            let (status, data) = handler?(self.request) ?? (500, Data())
            let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: nil, headerFields: nil)!
            self.client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            self.client?.urlProtocol(self, didLoad: data)
            self.client?.urlProtocolDidFinishLoading(self)
        }

        if delay > 0 {
            DispatchQueue.global().asyncAfter(deadline: .now() + delay, execute: deliver)
        } else {
            deliver()
        }
    }

    override func stopLoading() {
        cancelled = true
    }
}
