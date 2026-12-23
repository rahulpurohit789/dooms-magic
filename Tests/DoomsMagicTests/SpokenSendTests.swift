import XCTest
@testable import DoomsMagic

/// A message goes out without a question only when the user said its words and its person and the steps match both.
final class SpokenSendTests: XCTestCase {
    private func type(_ text: String) -> SpokenSend.Step { .init(action: Action(action: .type, text: text)) }
    private func click(_ names: String..., saying: String? = nil) -> SpokenSend.Step {
        .init(action: Action(action: .click, x: 0.2, y: 0.2, message: saying), names: names)
    }
    private func goes(_ request: String, _ steps: [SpokenSend.Step], title: String? = "WhatsApp", field: String? = nil) -> Bool {
        SpokenSend.given(request, steps: steps, app: "WhatsApp", title: title, field: field) != nil
    }

    func testTheSaidWordsToTheSaidPersonGo() {
        let steps = [type("Omar Khan"), click("Omar Khan, See you tomorrow"), click("Type a message"), type("Hi, I am running late!")]
        XCTAssertTrue(goes("Open WhatsApp and message Omar Khan hi I am running late", steps))
        XCTAssertTrue(goes("Send hi I am running late to Omar Khan on WhatsApp", steps, field: "Hi, I am running late!"))
        // Opened with Return from the search, from the list by name, and by a chat that has no name.
        XCTAssertTrue(goes("message Omar Khan hi", [type("Omar"), .init(action: Action(action: .key, text: "return")), type("Hi")]))
        XCTAssertTrue(goes("message Omar Khan hi", [click("Omar Khan"), type("hi")]))
        XCTAssertTrue(goes("message Omar Khan hi", [click(saying: "Open the chat with Omar Khan"), type("hi")]))
        XCTAssertTrue(goes("message Ana hi", [type("hi")], title: "Ana Lopez"))
    }

    func testOtherWordsAsk() {
        let ana = click("Ana Lopez")
        XCTAssertFalse(goes("tell Ana that I will be late", [ana, type("I'll be late")]))
        XCTAssertFalse(goes("wish Ana a happy birthday", [ana, type("Happy birthday!")]))
        XCTAssertFalse(goes("reply to Ana", [ana, type("Sounds good")]))
        XCTAssertFalse(goes("message Ana hi", [ana, type("👍")]))
        // Part of a word is not the word.
        XCTAssertFalse(goes("message Ana highway", [ana, type("hi")]))
    }

    func testAnotherOrUnknownChatAsks() {
        XCTAssertFalse(goes("message Omar Khan hi", [type("Omar Khan"), click("Omar Malik"), type("hi")]))
        XCTAssertFalse(goes("message Omar Khan hi", [type("Omar"), click("Aman Gupta"), type("hi")]))
        XCTAssertFalse(goes("message Omar Khan hi", [type("Aman"), click("Aman Gupta"), type("hi")]))
        // The person's name in someone else's last message is not their chat.
        XCTAssertFalse(goes("message Ana hi", [click("Ben Ode, Ana says hello"), type("hi")]))
        // A chat that was open already, and a person nobody named.
        XCTAssertFalse(goes("message Ana hi", [type("hi")]))
        XCTAssertFalse(goes("message her hi", [click("Ana Lopez"), type("hi")]))
    }

    func testAskingToSeeItFirstAsks() {
        let steps = [click("Ana Lopez"), type("hi")]
        for request in ["type hi to Ana but don't send it", "draft a message to Ana saying hi", "message Ana hi but ask me first",
                        "message Ana hi and show me before sending"] {
            XCTAssertFalse(goes(request, steps), request)
        }
        // The same words inside the message hold nothing back.
        XCTAssertTrue(goes("message Ana don't ask me", [click("Ana Lopez"), type("Don’t ask me")]))
    }

    func testAnOldDraftOrStepsAfterTypingAsk() {
        let steps = [click("Ana Lopez"), type("hi")]
        XCTAssertFalse(goes("message Ana hi", steps, field: "you are wrong hi"))
        XCTAssertFalse(goes("message Ana hi", steps + [click("Ben Ode")]))
        XCTAssertFalse(goes("message Ana hi", []))
        XCTAssertFalse(goes("open Ana hi", steps))
    }

    func testTheSecondPersonNeedsTheirOwnChat() {
        let request = "message Ana hi and message Ben hello"
        XCTAssertFalse(goes(request, [type("hello")]))
        XCTAssertTrue(goes(request, [type("Ben"), click("Ben Ode"), type("hello")]))
    }

    func testOnlyASendInAChatCounts() {
        let whatsApp = InputGuard.App(name: "WhatsApp", bundle: "net.whatsapp.WhatsApp")
        let chrome = InputGuard.App(name: "Google Chrome", bundle: "com.google.Chrome")
        XCTAssertTrue(SpokenSend.isChat(whatsApp, title: nil))
        XCTAssertTrue(SpokenSend.isChat(chrome, title: "(3) WhatsApp - Google Chrome"))
        XCTAssertFalse(SpokenSend.isChat(chrome, title: "Checkout"))
        let press = Action(action: .click, x: 0.5, y: 0.5)
        XCTAssertTrue(SpokenSend.sends(Action(action: .key, text: "return"), click: .unknown))
        XCTAssertTrue(SpokenSend.sends(press, click: .control(names: ["Send"], role: "AXButton")))
        XCTAssertFalse(SpokenSend.sends(press, click: .control(names: ["Delete"], role: "AXButton")))
        XCTAssertFalse(SpokenSend.sends(Action(action: .key, text: "delete"), click: .unknown))
    }
}
