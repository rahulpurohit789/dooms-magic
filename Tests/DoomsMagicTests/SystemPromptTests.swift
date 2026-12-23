import XCTest
@testable import DoomsMagic

@MainActor
final class SystemPromptTests: XCTestCase {
    private func wait(_ fronts: [String?], limit: Duration = .seconds(5)) async throws -> (waited: Bool, looks: Int, told: Int) {
        var looks = 0
        var told = 0
        let waited = try await SystemPrompt.wait(limit: limit, poll: .milliseconds(1), waiting: { told += 1 }) {
            defer { looks += 1 }
            return fronts[min(looks, fronts.count - 1)]
        }
        return (waited, looks, told)
    }

    func testNothingIsWaitedForWithoutAPrompt() async throws {
        let result = try await wait(["net.whatsapp.WhatsApp"])
        XCTAssertFalse(result.waited)
        XCTAssertEqual(result.looks, 1)
        XCTAssertEqual(result.told, 0)
    }

    func testAPromptIsWaitedOutTogetherWithTheOneThatFollows() async throws {
        let prompt = "com.apple.SecurityAgent"
        let result = try await wait([prompt, prompt, "net.whatsapp.WhatsApp", prompt, "net.whatsapp.WhatsApp"])
        XCTAssertTrue(result.waited)
        XCTAssertEqual(result.told, 1)
        XCTAssertGreaterThanOrEqual(result.looks, 7)
    }

    func testAPromptNobodyAnswersEndsTheRequest() async {
        do {
            _ = try await wait(["com.apple.SecurityAgent"], limit: .milliseconds(30))
            XCTFail("it went on")
        } catch { XCTAssertTrue(error.localizedDescription.contains("macOS dialog"), error.localizedDescription) }
    }

    func testOnlySystemPromptsCount() {
        XCTAssertTrue(SystemPrompt.isOne("com.apple.LocalAuthentication.UIAgent"))
        XCTAssertTrue(SystemPrompt.isOne("com.apple.UserNotificationCenter"))
        XCTAssertFalse(SystemPrompt.isOne("com.apple.Spotlight"))
        XCTAssertFalse(SystemPrompt.isOne(nil))
    }
}
