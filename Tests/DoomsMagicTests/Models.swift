import XCTest
@testable import DoomsMagic

final class Models: XCTestCase {
    func testMigrationSwitchAndRemoval() throws {
        let suite = UUID().uuidString
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let legacy = Data(#"{"provider":"OpenAI compatible","endpoint":"https://example.com/chat","model":"first","allowActions":false,"template":"{}","responsePath":"","authHeader":"Authorization","bearer":true}"#.utf8)
        defaults.set(legacy, forKey: "settings")
        var models = ModelLibrary.load(from: defaults)
        let first = try XCTUnwrap(models.active)
        XCTAssertTrue(first.settings.usesScreen)
        XCTAssertEqual(try first.settings.account(), "OpenAI compatible https://example.com/chat")
        var second = ModelProfile()
        XCTAssertFalse(second.settings.usesScreen)
        second.settings.endpoint = first.settings.endpoint
        second.settings.model = "second"
        models.use(second)
        try models.save(to: defaults)
        models = ModelLibrary.load(from: defaults)
        XCTAssertEqual(models.active, second)
        XCTAssertNotEqual(try first.settings.account(), try second.settings.account())
        models.use(first)
        XCTAssertEqual(models.profiles.count, 2)
        models.remove(first)
        try models.save(to: defaults)
        let restored = ModelLibrary.load(from: defaults)
        XCTAssertNil(restored.active)
        XCTAssertEqual(restored.profiles, [second])
    }

    func testSwitchRoutesToSelectedModel() throws {
        var library = ModelLibrary()
        var primary = ModelProfile()
        primary.settings.model = "first"
        var alternative = ModelProfile()
        alternative.settings.model = "second"
        for profile in [primary, alternative, primary] {
            library.use(profile)
            let settings = try XCTUnwrap(library.active?.settings)
            let request = try Client(settings, key: "").request(prompt: "Hello", jpeg: Data())
            let body = try JSONSerialization.jsonObject(with: XCTUnwrap(request.httpBody)) as? [String: Any]
            XCTAssertEqual(body?["model"] as? String, profile.settings.model)
        }
        let before = try primary.settings.account()
        XCTAssertNotEqual(before, try alternative.settings.account())
        primary.settings.endpoint = "https://example.org/other"
        library.use(primary)
        XCTAssertEqual(library.profiles.count, 2)
        XCTAssertNotEqual(before, try primary.settings.account())
    }
}
