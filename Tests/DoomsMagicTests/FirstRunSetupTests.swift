import XCTest
@testable import DoomsMagic

private final class FakePermissionClient: PermissionClient {
    var screenRecording = false
    var accessibility = false
    var microphone: PermissionGrant = .notDetermined
    var speechRecognition: PermissionGrant = .notDetermined

    var requestOrder: [String] = []
    var openedPanes: [String] = []
    var revealCount = 0
    var relaunchCount = 0

    var grantMicOnRequest = false
    var grantSpeechOnRequest = false
    var grantAccessibilityOnRequest = false
    var grantScreenOnRequest = false

    func snapshot(requestedScreen: Bool, requestedControl: Bool) -> PermissionSnapshot {
        PermissionSnapshot(
            screenRecording: screenRecording,
            accessibility: accessibility,
            microphone: microphone,
            speechRecognition: speechRecognition,
            requestedScreen: requestedScreen,
            requestedControl: requestedControl
        )
    }

    func requestMicrophone() async {
        requestOrder.append("mic")
        microphone = grantMicOnRequest ? .granted : .denied
    }

    func requestRecognition() async {
        requestOrder.append("speech")
        speechRecognition = grantSpeechOnRequest ? .granted : .denied
    }

    func requestAccessibility() -> Bool {
        requestOrder.append("accessibility")
        if grantAccessibilityOnRequest { accessibility = true }
        return accessibility
    }

    func requestScreenRecording() -> Bool {
        requestOrder.append("screen")
        if grantScreenOnRequest { screenRecording = true }
        return screenRecording
    }

    func openSettings(pane: String) {
        openedPanes.append(pane)
    }

    func revealAppInFinder() {
        revealCount += 1
    }

    func relaunchApp() {
        relaunchCount += 1
    }
}

private final class FakeKeyStore: KeyStore {
    var entries: [String: String] = [:]
    var failReads = false
    var failWrites = false
    var reads = 0

    func contains(account: String) -> Bool { entries[account] != nil }

    func read(account: String) throws -> String {
        reads += 1
        if failReads { throw UserIssue("Keychain access denied.") }
        return entries[account] ?? ""
    }

    func write(_ key: String, account: String) throws {
        if failWrites { throw UserIssue("Unable to save API key in Keychain.") }
        if key.isEmpty {
            entries.removeValue(forKey: account)
        } else {
            entries[account] = key
        }
    }
}

private actor AttemptCounter {
    private var value = 0
    func next() -> Int {
        value += 1
        return value
    }
}

final class FirstRunSetupTests: XCTestCase {
    private func makeDefaults() throws -> (UserDefaults, String) {
        let suite = "doomsmagic.n02.test.\(UUID().uuidString)"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        return (defaults, suite)
    }

    private func makeCandidate(
        id: String,
        name: String,
        provider: Provider = .chat,
        vision: Bool = true,
        actions: Bool = true,
        score: Int = 90
    ) -> ModelCandidate {
        let caps = ModelCapabilities(
            text: CapabilityValue(true, provenance: .apiMetadata),
            vision: CapabilityValue(vision, provenance: .apiMetadata),
            structuredJSON: CapabilityValue(true, provenance: .inferred),
            tools: CapabilityValue(true, provenance: .apiMetadata),
            desktopActions: CapabilityValue(actions, provenance: .inferred),
            pace: PaceCapability(available: [.standard, .fastest], recommended: .standard, provenance: .inferred, note: nil)
        )
        return ModelCandidate(
            id: id,
            displayName: name,
            provider: provider,
            availability: .available,
            capabilities: caps,
            provenance: .apiMetadata,
            contextWindow: 128_000,
            notes: [],
            rankScore: score
        )
    }

    private func makeCatalog(
        provider: Provider = .chat,
        endpoint: String = Provider.chat.endpoint,
        status: CatalogDiscoveryStatus = .listed,
        candidates: [ModelCandidate] = [],
        recommendation: ModelRecommendation? = nil,
        summary: String = "Discovered models.",
        gaps: [String] = [],
        retryable: Bool = false
    ) -> ModelCatalog {
        ModelCatalog(
            requestToken: UUID(),
            provider: provider,
            endpoint: endpoint,
            catalogEndpoint: "https://api.openai.com/v1/models",
            status: status,
            candidates: candidates,
            tools: [
                DiscoveredTool(
                    id: "screen",
                    kind: .screenContext,
                    title: "Screen Context",
                    available: true,
                    provenance: .apiMetadata,
                    detail: "Vision screenshots supported."
                )
            ],
            recommendation: recommendation,
            probe: nil,
            summary: summary,
            gaps: gaps,
            fetchedAt: Date(),
            retryable: retryable
        )
    }

    @MainActor
    func testPermissionsPartialGrantsAndRecoveryHints() async throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let client = FakePermissionClient()
        let coordinator = PermissionsCoordinator(client: client, defaults: defaults, pollInterval: .milliseconds(5))

        // Fresh launch: typed prompts work immediately even with nothing granted.
        XCTAssertTrue(coordinator.snapshot.canTypeCommands)
        XCTAssertFalse(coordinator.snapshot.canCaptureScreen)
        XCTAssertFalse(coordinator.snapshot.canControlDesktop)
        XCTAssertFalse(coordinator.snapshot.canUseVoice)
        XCTAssertEqual(coordinator.snapshot.disabledCapabilities, [
            "Screen visibility",
            "Desktop editing & clicks",
            "Voice input"
        ])

        // Grant Screen Recording only; skip Microphone and deny Accessibility.
        client.grantScreenOnRequest = true
        await coordinator.request(.screenRecording)
        await coordinator.request(.accessibility)

        XCTAssertTrue(coordinator.snapshot.canCaptureScreen)
        XCTAssertFalse(coordinator.snapshot.canControlDesktop)
        XCTAssertFalse(coordinator.snapshot.canUseVoice)
        XCTAssertTrue(coordinator.snapshot.canTypeCommands)
        XCTAssertTrue(coordinator.snapshot.hasPartialGrants)
        XCTAssertFalse(coordinator.snapshot.needsRelaunchHint)

        let axStatus = coordinator.snapshot.status(for: .accessibility)
        XCTAssertEqual(axStatus.grant, .needsSettings)
        XCTAssertTrue(axStatus.canRevealApp)
        XCTAssertNotNil(axStatus.recoveryHint)

        coordinator.openSettings(for: .accessibility)
        coordinator.revealAppInFinder()
        XCTAssertEqual(client.openedPanes, ["Accessibility"])
        XCTAssertEqual(client.revealCount, 1)

        // Revoke Screen Recording (e.g. after ad-hoc build replacement) -> relaunch hint surfaces.
        client.screenRecording = false
        coordinator.refresh()
        XCTAssertTrue(coordinator.snapshot.needsRelaunchHint)
        XCTAssertTrue(coordinator.snapshot.status(for: .screenRecording).needsRelaunch)
        coordinator.relaunchApp()
        XCTAssertEqual(client.relaunchCount, 1)
    }

    @MainActor
    func testPermissionsSetupAllRequestsScreenLastAndSupportsCancellation() async throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }

        let client = FakePermissionClient()
        client.grantMicOnRequest = true
        client.grantSpeechOnRequest = true
        client.grantAccessibilityOnRequest = true
        client.grantScreenOnRequest = true

        let coordinator = PermissionsCoordinator(client: client, defaults: defaults, pollInterval: .milliseconds(5))
        coordinator.setupAll = true
        await coordinator.runSetupAll()

        XCTAssertEqual(client.requestOrder, ["mic", "speech", "accessibility", "screen"])
        XCTAssertTrue(coordinator.snapshot.allGranted)
        XCTAssertFalse(coordinator.setupAll)

        // Cancellation while waiting on Accessibility settings stops before Screen Recording.
        let (defaults2, suite2) = try makeDefaults()
        defer { defaults2.removePersistentDomain(forName: suite2) }
        let blockedClient = FakePermissionClient()
        blockedClient.grantMicOnRequest = true
        blockedClient.grantSpeechOnRequest = true
        blockedClient.grantAccessibilityOnRequest = false

        let coordinator2 = PermissionsCoordinator(client: blockedClient, defaults: defaults2, pollInterval: .milliseconds(10))
        coordinator2.startSetupAll()
        try await Task.sleep(for: .milliseconds(40))
        XCTAssertTrue(coordinator2.waitingForSettings)
        coordinator2.cancelSetupAll()
        XCTAssertFalse(coordinator2.setupAll)
        XCTAssertFalse(coordinator2.waitingForSettings)
        XCTAssertFalse(blockedClient.requestOrder.contains("screen"))
    }

    @MainActor
    func testFreshInstallDiscoverProbeSaveAndRelaunchWithN01Catalog() async throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = FakeKeyStore()

        let mini = makeCandidate(id: "gpt-4.1-mini", name: "GPT-4.1 Mini", score: 80)
        let recommended = makeCandidate(id: "gpt-4.1", name: "GPT-4.1", score: 100)
        let rec = ModelRecommendation(
            modelID: "gpt-4.1",
            provider: .chat,
            screenContext: true,
            allowActions: true,
            reason: "Supports vision and structured actions.",
            gaps: [],
            provenance: .apiMetadata
        )
        let fixtureCatalog = makeCatalog(
            candidates: [mini, recommended],
            recommendation: rec,
            summary: "Discovered 2 compatible models."
        )
        let fixtureProbe = ProbeResult(
            status: .verified,
            provider: .chat,
            endpoint: Provider.chat.endpoint,
            model: "gpt-4.1",
            httpStatus: 200,
            latencyMs: 142,
            message: "Verified text probe.",
            verifiedStructuredAction: true,
            provenance: .verifiedProbe
        )

        let model = ProfileSetupModel(
            library: ModelLibrary(),
            keyStore: store,
            defaults: defaults,
            discoverAction: { _, key in
                XCTAssertEqual(key, "sk-test-fixture-123456")
                return fixtureCatalog
            },
            probeAction: { settings, key in
                XCTAssertEqual(settings.model, "gpt-4.1")
                XCTAssertEqual(key, "sk-test-fixture-123456")
                return fixtureProbe
            }
        )

        XCTAssertTrue(model.isFreshInstall)
        XCTAssertTrue(Preferences.needsModelSetup(library: model.library))

        model.key = "sk-test-fixture-123456"
        model.startDiscovery()
        try await waitUntil {
            if case .loaded = model.discovery { return true }
            return false
        }

        // Discovery chooses a model. Only applying the recommendation opts into its capabilities.
        XCTAssertEqual(model.draft.settings.model, "gpt-4.1")
        XCTAssertFalse(model.draft.settings.usesScreen)
        XCTAssertFalse(model.draft.settings.allowActions)
        model.applyRecommendation(rec)
        XCTAssertTrue(model.draft.settings.usesScreen)
        XCTAssertTrue(model.draft.settings.allowActions)
        XCTAssertEqual(model.draft.discovery?.provenance, .apiMetadata)

        // Safe text probe verifies connection and updates provenance on the profile.
        model.startProbe()
        try await waitUntil {
            if case .succeeded = model.probe { return true }
            return false
        }
        XCTAssertEqual(model.draft.discovery?.provenance, .verifiedProbe)
        XCTAssertEqual(model.draft.discovery?.lastProbe?.latencyMs, 142)

        let saved = try model.save()
        XCTAssertFalse(Preferences.needsModelSetup(library: saved))

        // Simulate relaunch: reload library from UserDefaults and verify profile, discovery snapshot, and key survive.
        let reloaded = ModelLibrary.load(from: defaults)
        let active = try XCTUnwrap(reloaded.active)
        XCTAssertEqual(active.settings.model, "gpt-4.1")
        XCTAssertEqual(active.discovery?.provenance, .verifiedProbe)
        XCTAssertEqual(try store.read(account: active.settings.account()), "sk-test-fixture-123456")

        let reducedCatalog = makeCatalog(candidates: [mini])
        let relaunchedModel = ProfileSetupModel(library: reloaded, keyStore: store, defaults: defaults,
                                                discoverAction: { _, _ in reducedCatalog })
        XCTAssertFalse(relaunchedModel.isFreshInstall)
        XCTAssertEqual(relaunchedModel.draft.id, active.id)
        XCTAssertTrue(relaunchedModel.hasStoredKey)
        XCTAssertEqual(try relaunchedModel.resolveEffectiveKey(), "sk-test-fixture-123456")
        relaunchedModel.startDiscovery()
        try await waitUntil { relaunchedModel.loadedCatalog != nil }
        XCTAssertEqual(relaunchedModel.unlistedModelID, "gpt-4.1")
        XCTAssertNil(relaunchedModel.draft.discovery)
        XCTAssertTrue(relaunchedModel.manualEntryExpanded)
        relaunchedModel.selectCandidate(mini)
        XCTAssertNil(relaunchedModel.unlistedModelID)
        XCTAssertEqual(relaunchedModel.draft.settings.model, mini.id)
    }

    @MainActor
    func testProviderKeyStaysBoundToOriginalDestination() throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = FakeKeyStore()
        let profile = ModelProfile(settings: Settings(provider: .chat, endpoint: Provider.chat.endpoint,
                                                      model: "chat", keyScope: UUID()))
        var library = ModelLibrary()
        library.use(profile)
        try store.write("fixture", account: profile.settings.account())
        let model = ProfileSetupModel(library: library, keyStore: store, defaults: defaults)
        model.key = "unsaved"
        model.draft.settings.endpoint = "https://different.example/v1/chat/completions"
        model.endpointChanged()
        XCTAssertEqual(try model.resolveEffectiveKey(), "")
        let saved = try XCTUnwrap(model.save().active)
        XCTAssertEqual(try store.read(account: saved.settings.account()), "")
    }

    @MainActor
    func testExistingProfileEditAndChangedTargetMigratesKey() throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = FakeKeyStore()

        let profile = ModelProfile(settings: Settings(
            provider: .gemini,
            endpoint: Provider.gemini.endpoint,
            model: "gemini-2.5-flash",
            keyScope: UUID()
        ))
        var library = ModelLibrary()
        library.use(profile)
        try library.save(to: defaults)
        let oldAccount = try profile.settings.account()
        try store.write("gm-secret-fixture-9876", account: oldAccount)

        // Switching Gemini model ID changes the URL/account; saved key migrates automatically.
        let model = ProfileSetupModel(library: library, keyStore: store, defaults: defaults)
        model.draft.name = "Gemini Pro"
        model.draft.settings.model = "gemini-2.5-pro"
        let updated = try model.save()
        let newActive = try XCTUnwrap(updated.active)
        let newAccount = try newActive.settings.account()

        XCTAssertNotEqual(oldAccount, newAccount)
        XCTAssertEqual(try store.read(account: oldAccount), "")
        XCTAssertEqual(try store.read(account: newAccount), "gm-secret-fixture-9876")
        XCTAssertEqual(newActive.title, "Gemini Pro")

        // Delete removes both profile and stored key.
        let afterDelete = try model.delete()
        XCTAssertNil(afterDelete?.active)
        XCTAssertEqual(try store.read(account: newAccount), "")
    }

    @MainActor
    func testDiscoveryFailureRetryCancellationAndSecretSanitization() async throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = FakeKeyStore()

        let counter = AttemptCounter()
        let secret = "sk-super-secret-value-9999"
        let claudeCandidate = makeCandidate(id: "claude-sonnet-4", name: "Claude Sonnet 4", provider: .anthropic)
        let claudeRec = ModelRecommendation(
            modelID: "claude-sonnet-4",
            provider: .anthropic,
            screenContext: true,
            allowActions: true,
            reason: "Recommended Anthropic model.",
            gaps: [],
            provenance: .apiMetadata
        )
        let claudeCatalog = makeCatalog(
            provider: .anthropic,
            endpoint: Provider.anthropic.endpoint,
            candidates: [claudeCandidate],
            recommendation: claudeRec,
            summary: "Discovered 1 model."
        )
        let failedCatalog = makeCatalog(
            status: .accessDenied,
            summary: "Unauthorized for key \(secret)",
            gaps: ["Check key \(secret) in provider dashboard."],
            retryable: true
        )

        let model = ProfileSetupModel(
            library: ModelLibrary(),
            keyStore: store,
            defaults: defaults,
            discoverAction: { _, _ in
                let attempt = await counter.next()
                if attempt == 1 {
                    return failedCatalog
                }
                if attempt == 2 {
                    try await Task.sleep(for: .milliseconds(250))
                    return failedCatalog
                }
                return claudeCatalog
            },
            probeAction: { settings, key in
                ProbeResult(
                    status: .accessDenied,
                    provider: settings.provider,
                    endpoint: settings.endpoint,
                    model: settings.model,
                    httpStatus: 401,
                    latencyMs: 55,
                    message: "Rejected key \(key)",
                    verifiedStructuredAction: false,
                    provenance: .verifiedProbe
                )
            }
        )

        // 1. Failed catalog discovery sanitizes secret and opens manual fallback.
        model.key = secret
        model.startDiscovery()
        try await waitUntil {
            if case .failed = model.discovery { return true }
            return false
        }
        if case .failed(let message, let retryable, let gaps) = model.discovery {
            XCTAssertTrue(retryable)
            XCTAssertFalse(message.contains(secret))
            XCTAssertTrue(message.contains("[redacted]"))
            XCTAssertTrue(gaps.allSatisfy { !$0.contains(secret) })
        } else {
            XCTFail("Expected failed discovery")
        }
        XCTAssertTrue(model.manualEntryExpanded)

        // 2. Cancelled discovery suppresses stale response.
        model.startDiscovery()
        try await Task.sleep(for: .milliseconds(20))
        model.cancelDiscovery()
        XCTAssertEqual(model.discovery, .cancelled)

        // 3. Retry after switching provider succeeds cleanly.
        model.selectProvider(.anthropic)
        model.key = secret
        model.startDiscovery()
        try await waitUntil {
            if case .loaded = model.discovery { return true }
            return false
        }
        XCTAssertEqual(model.draft.settings.model, "claude-sonnet-4")

        // 4. Failed probe also sanitizes secret.
        model.startProbe()
        try await waitUntil {
            if case .failed = model.probe { return true }
            return false
        }
        if case .failed(let message, let result) = model.probe {
            XCTAssertEqual(result?.status, .accessDenied)
            XCTAssertFalse(message.contains(secret))
            XCTAssertTrue(message.contains("[redacted]"))
        } else {
            XCTFail("Expected failed probe")
        }
    }

    @MainActor
    func testDeniedKeychainDoesNotCorruptLibraryAndPermissionWarningsMatchState() throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = FakeKeyStore()
        store.failWrites = true

        let model = ProfileSetupModel(library: ModelLibrary(), keyStore: store, defaults: defaults)
        model.draft.settings.model = "gpt-4.1"
        model.key = "sk-fixture-key"

        XCTAssertThrowsError(try model.save())
        XCTAssertTrue(model.library.profiles.isEmpty)

        // Permission warnings reflect mismatch between profile settings and macOS grants.
        model.draft.settings.screenContext = true
        model.draft.settings.allowActions = true
        let noPerms = PermissionSnapshot.empty
        XCTAssertEqual(model.permissionWarnings(for: noPerms).count, 2)

        let screenOnly = PermissionSnapshot(
            screenRecording: true,
            accessibility: false,
            microphone: .notDetermined,
            speechRecognition: .notDetermined,
            requestedScreen: true,
            requestedControl: true
        )
        XCTAssertEqual(model.permissionWarnings(for: screenOnly).count, 1)

        let bothGranted = PermissionSnapshot(
            screenRecording: true,
            accessibility: true,
            microphone: .notDetermined,
            speechRecognition: .notDetermined,
            requestedScreen: true,
            requestedControl: true
        )
        XCTAssertTrue(model.permissionWarnings(for: bothGranted).isEmpty)
    }

    @MainActor
    private func waitUntil(timeout: Duration = .seconds(2), condition: @MainActor () -> Bool) async throws {
        let deadline = ContinuousClock.now + timeout
        while !condition() {
            if ContinuousClock.now >= deadline {
                XCTFail("Timed out waiting for condition")
                return
            }
            try await Task.sleep(for: .milliseconds(10))
        }
    }

    /// A Keychain that asks first would ask again for every redraw after a refusal.
    @MainActor
    func testShowingThatAKeyIsSavedNeverReadsIt() throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let profile = ModelProfile(settings: Settings(provider: .chat, endpoint: "https://fixture.invalid/v1/chat/completions",
                                                      model: "fixture", keyScope: UUID()))
        var library = ModelLibrary()
        library.use(profile)
        let keys = FakeKeyStore()
        keys.entries[try profile.settings.account()] = "fixture"
        keys.failReads = true
        let model = ProfileSetupModel(library: library, keyStore: keys, defaults: defaults)
        for _ in 0..<5 { XCTAssertEqual(model.keyStatusLabel, "Using saved Keychain key.") }
        XCTAssertEqual(keys.reads, 0)
    }

    /// After a permission reset the app is in no list, although it asked once before.
    @MainActor
    func testOpeningAPermissionPageAsksAgainSoTheAppIsListed() async throws {
        let (defaults, suite) = try makeDefaults()
        defer { defaults.removePersistentDomain(forName: suite) }
        let client = FakePermissionClient()
        client.accessibility = true
        client.microphone = .granted
        client.speechRecognition = .granted
        let coordinator = PermissionsCoordinator(client: client, defaults: defaults, pollInterval: .milliseconds(5))
        coordinator.requestedScreen = true
        coordinator.setupAll = true
        await coordinator.runSetupAll()
        XCTAssertEqual(client.requestOrder, ["screen"])
        XCTAssertEqual(client.openedPanes, [PermissionKind.screenRecording.settingsPane])
        coordinator.openSettings(for: .screenRecording)
        XCTAssertEqual(client.requestOrder, ["screen", "screen"])
        // What is already allowed is not asked for.
        coordinator.openSettings(for: .accessibility)
        XCTAssertEqual(client.requestOrder, ["screen", "screen"])
    }
}
