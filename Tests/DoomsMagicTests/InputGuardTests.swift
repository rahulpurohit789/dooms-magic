import XCTest
@testable import DoomsMagic

/// When actions run without asking each time, ordinary ones run and the ones that matter still ask.
final class InputGuardTests: XCTestCase {
    private let safari = InputGuard.App(name: "Safari", bundle: "com.apple.Safari")
    private let notes = InputGuard.App(name: "Notes", bundle: "com.apple.Notes")
    private let mail = InputGuard.App(name: "Mail", bundle: "com.apple.mail")
    private let terminal = InputGuard.App(name: "Terminal", bundle: "com.apple.Terminal")
    private let settings = InputGuard.App(name: "System Settings", bundle: "com.apple.systempreferences")

    private func click(_ target: ClickTarget, _ message: String? = nil, in app: InputGuard.App? = nil) -> Bool {
        InputGuard.mustAsk(Action(action: .click, x: 0.5, y: 0.5, message: message), click: target, keys: .unknown, app: app ?? safari)
    }

    private func key(_ text: String, _ keys: KeyTarget = .unknown, in app: InputGuard.App? = nil) -> Bool {
        InputGuard.mustAsk(Action(action: .key, text: text), click: .unknown, keys: keys, app: app ?? safari)
    }

    func testOrdinaryClicksRun() {
        XCTAssertFalse(click(.control(names: ["Reload this page"], role: "AXButton")))
        XCTAssertFalse(click(.control(names: ["Bookmarks"], role: "AXMenuButton")))
        XCTAssertFalse(click(.control(names: ["Read more"], role: "AXLink"), "Click the article"))
        XCTAssertFalse(click(.field(secure: false)))
        XCTAssertFalse(click(.content(names: ["Chapter one"])))
        XCTAssertFalse(click(.control(names: ["Forward"], role: "AXButton")))
    }

    func testTabsNeverAskWhateverTheirTitleSays() {
        XCTAssertFalse(click(.tab))
        XCTAssertFalse(click(.tab, "Click the tab “Order confirmation – pay now”"))
    }

    func testClicksThatMatterAsk() {
        for name in ["Send", "Send now", "Delete", "Move to Trash", "Empty Bin", "Buy now", "Place order", "Pay $20", "Publish",
                     "Submit", "Don’t Save", "Erase All Content", "Install", "Sign out", "Unsubscribe", "Remove", "Share"] {
            XCTAssertTrue(click(.control(names: [name], role: "AXButton")), name)
        }
        // Forwarding a message is not a browser's Forward button.
        XCTAssertTrue(click(.control(names: ["Forward"], role: "AXButton"), in: mail))
        // Any of its names is enough, such as the help text of an icon.
        XCTAssertTrue(click(.control(names: ["paperplane", "Send message"], role: "AXButton")))
    }

    private let nameless: [ClickTarget] = [.unknown, .control(names: [], role: "AXButton"), .content(names: [])]

    private func click(_ target: ClickTarget, _ message: String?, for request: String, typed: Bool = false, search: Bool = false,
                       in app: InputGuard.App? = nil) -> Bool {
        InputGuard.mustAsk(Action(action: .click, x: 0.5, y: 0.5, message: message), click: target,
                           keys: KeyTarget(role: "AXTextArea", search: search), app: app ?? safari,
                           now: InputGuard.Moment(request: request, typed: typed))
    }

    func testAnUnnamedPlaceRunsInAnOrdinaryRequest() {
        for target in nameless {
            XCTAssertFalse(click(target, nil, for: "open YouTube and play some jazz"))
            XCTAssertFalse(click(target, "Click the first video", for: "open YouTube and play some jazz"))
            XCTAssertFalse(click(target, "Open Ana’s chat to send the message", for: "message Ana hello"))
            // The chat found by typing a name into the search.
            XCTAssertFalse(click(target, "Open Ana’s chat", for: "message Ana hello", typed: true, search: true, in: whatsApp))
        }
        XCTAssertTrue(click(.field(secure: true)))
    }

    func testAnUnnamedPlaceThatMaySendStillAsks() {
        for target in nameless {
            XCTAssertTrue(click(target, "Send the message", for: "open the menu"))
            XCTAssertTrue(click(target, "Delete the photo", for: "open the menu"))
            // Words that say nothing, or none, in a request that reaches people or spends money.
            XCTAssertTrue(click(target, "Click the green arrow button", for: "message Ana hello"))
            XCTAssertTrue(click(target, nil, for: "buy the blue shoes"))
            // Straight after typing the message, whatever the model calls it.
            XCTAssertTrue(click(target, "Finish up", for: "message Ana hello", typed: true))
            XCTAssertTrue(click(target, "Finish up", for: "say hello", typed: true, in: whatsApp))
            XCTAssertTrue(click(target, "Turn it on", for: "open the menu", in: settings))
        }
    }

    func testATitleIsNotACommand() {
        let title = "Post office opening hours and holidays"
        for name in ["How to delete an account for good", "The best way to order pizza online", "Our guide to where you can buy tickets"] {
            XCTAssertFalse(click(.control(names: [name], role: "AXLink"), "Click “\(name)”"), name)
            XCTAssertFalse(asks(decision(Action(action: .click, x: 0.5, y: 0.5, message: "Click “\(name)”"),
                                         click: .control(names: [name], role: "AXLink"), in: chrome, prompt: "open the article")), name)
        }
        // One that starts like a command, a short one, one with a price and every button still ask.
        XCTAssertTrue(click(.control(names: [title], role: "AXLink")))
        XCTAssertTrue(click(.control(names: ["Delete my account"], role: "AXLink")))
        XCTAssertTrue(click(.control(names: ["Continue here to pay $20 with your card"], role: "AXLink")))
        XCTAssertTrue(click(.control(names: ["How to delete an account for good"], role: "AXButton")))
        // The model's words count in full beyond the title.
        XCTAssertTrue(click(.control(names: ["The best way to order pizza online"], role: "AXLink"), "Buy the pizza"))
    }

    func testReturnAsksOnlyWhereItMaySend() {
        func press(_ keys: KeyTarget, _ message: String?, _ request: String, in app: InputGuard.App? = nil) -> Bool {
            asks(decision(Action(action: .key, text: "return", message: message), keys, in: app ?? chrome, prompt: request))
        }
        let field = KeyTarget(role: "AXTextField", names: ["From"], inPage: true)
        XCTAssertFalse(press(field, "Confirm the city", "find trains from Pune to Mumbai"))
        XCTAssertFalse(press(.unknown, "Open the result", "find trains from Pune to Mumbai"))
        XCTAssertTrue(press(field, "Place the order", "find trains from Pune to Mumbai"))
        XCTAssertTrue(press(field, "Confirm", "message Ana hello"))
        XCTAssertTrue(press(KeyTarget(role: "AXTextArea", inPage: true), "Confirm", "say hello"))
        // A chat app that no list knows.
        let chat = InputGuard.App(name: "Chatty", bundle: "com.example.chatty")
        XCTAssertTrue(press(KeyTarget(role: "AXTextArea"), "Confirm", "message Ana hello", in: chat))
        XCTAssertFalse(press(KeyTarget(role: "AXTextArea"), "New line", "write a poem", in: notes))
    }

    func testTheModelsWordsAddAReasonAndNeverRemoveOne() {
        XCTAssertTrue(click(.control(names: ["OK"], role: "AXButton"), "Send the message"))
        XCTAssertTrue(click(.control(names: ["Delete"], role: "AXButton"), "Open the menu"))
    }

    func testSystemSettingsControlsAsk() {
        XCTAssertTrue(click(.control(names: ["Wi-Fi"], role: "AXSwitch"), in: settings))
        XCTAssertTrue(click(.control(names: ["Firewall"], role: "AXCheckBox"), in: settings))
        XCTAssertFalse(click(.control(names: ["Displays"], role: "AXRow"), in: settings))
    }

    func testOrdinaryKeysRun() {
        for text in ["cmd+t", "cmd+w", "cmd+c", "ctrl+tab", "tab", "escape", "down", "pagedown", "cmd+l", "cmd+f"] {
            XCTAssertFalse(key(text), text)
        }
        XCTAssertFalse(key("cmd+v"))
        XCTAssertFalse(key("delete", KeyTarget(role: "AXTextArea")))
        // The address bar, a page's own search field and a list.
        XCTAssertFalse(key("return", KeyTarget(role: "AXTextField")))
        XCTAssertFalse(key("return", KeyTarget(role: "AXTextField", inPage: true, search: true)))
        XCTAssertFalse(key("return", KeyTarget(role: "AXRow"), in: notes))
    }

    func testKeysThatCanSendDeleteOrRunAsk() {
        XCTAssertTrue(key("return", KeyTarget(role: "AXTextArea"), in: mail))
        XCTAssertTrue(key("return", KeyTarget(role: "AXTextArea", inPage: true)))
        XCTAssertTrue(key("return", KeyTarget(role: "AXTextArea"), in: terminal))
        XCTAssertTrue(key("return", KeyTarget(role: "AXTextField", secure: true)))
        XCTAssertTrue(key("return", KeyTarget(role: "AXTextField", defaultButton: "Delete"), in: notes))
        XCTAssertTrue(key("return", KeyTarget(role: "AXButton", names: ["Send"])))
        XCTAssertTrue(key("delete", KeyTarget(role: "AXTable"), in: mail))
        XCTAssertTrue(key("cmd+v", KeyTarget(role: "AXTextArea"), in: terminal))
        XCTAssertTrue(key("launch-missiles"))
    }

    func testTypingRunsInAFieldAndAsksElsewhere() {
        func type(_ keys: KeyTarget) -> Bool {
            InputGuard.mustAsk(Action(action: .type, text: "delete the send button"), click: .unknown, keys: keys, app: notes)
        }
        XCTAssertFalse(type(KeyTarget(role: "AXTextArea")))
        XCTAssertTrue(type(KeyTarget(role: "AXTextField", secure: true)))
        // Letters typed at a list can trigger the app's one-key commands.
        XCTAssertTrue(type(KeyTarget(role: "AXTable")))
        XCTAssertTrue(type(.unknown))
        // A click just before can have opened a field that Accessibility does not show. A list is no such field.
        func afterClick(_ keys: KeyTarget) -> Bool {
            InputGuard.mustAsk(Action(action: .type, text: "hello"), click: .unknown, keys: keys, app: notes, now: InputGuard.Moment(clicked: true))
        }
        XCTAssertFalse(afterClick(.unknown))
        XCTAssertTrue(afterClick(KeyTarget(role: "AXTable")))
        XCTAssertTrue(afterClick(KeyTarget(role: "AXTextField", secure: true)))
    }

    func testThePolicyHonoursTheReasonToAsk() {
        let context = ReviewContext(prompt: "open the menu", provider: .chat, appName: "Safari", automaticActionsEnabled: true)
        let step = Action(action: .click, x: 0.5, y: 0.5)
        guard case .allow = ReviewPolicy.evaluate(action: step, context: context) else { return XCTFail("An ordinary click asked") }
        guard case .requireReview = ReviewPolicy.evaluate(action: step, context: context, asks: true) else {
            return XCTFail("A target that cannot be named did not ask")
        }
        guard case .allow = ReviewPolicy.evaluate(action: step, controlName: "Post your order", context: context, switchesTab: true) else {
            return XCTFail("A tab asked because of its title")
        }
        guard case .allow = ReviewPolicy.evaluate(action: Action(action: .type, text: "send the report"), context: context) else {
            return XCTFail("Typed words were read as a button")
        }
    }

    func testEveryActionStillAsksWithoutTheSwitch() {
        let context = ReviewContext(prompt: "open the menu", provider: .chat, appName: "Safari", automaticActionsEnabled: false)
        for step in [Action(action: .click, x: 0.5, y: 0.5), Action(action: .type, text: "hi"), Action(action: .key, text: "cmd+t")] {
            guard case .requireReview = ReviewPolicy.evaluate(action: step, context: context) else { return XCTFail(step.label) }
        }
    }

    // MARK: What a step does, apart from what it is for

    private let whatsApp = InputGuard.App(name: "WhatsApp", bundle: "net.whatsapp.WhatsApp")
    private let chrome = InputGuard.App(name: "Google Chrome", bundle: "com.google.Chrome")

    private func decision(_ step: Action, _ keys: KeyTarget = .unknown, click: ClickTarget = .unknown, in app: InputGuard.App,
                          prompt: String = "send Ana a message on WhatsApp saying hello") -> ReviewDecision {
        ReviewPolicy.evaluate(action: step,
                              context: ReviewContext(prompt: prompt, provider: .chat, appName: app.name, bundleIdentifier: app.bundle,
                                                     automaticActionsEnabled: true, hasAccessibility: true, allowActionsSetting: true),
                              asks: InputGuard.mustAsk(step, click: click, keys: keys, app: app, now: InputGuard.Moment(request: prompt)),
                              effect: InputGuard.effect(of: step, click: click, keys: keys, app: app, now: InputGuard.Moment(request: prompt)))
    }

    private func asks(_ decision: ReviewDecision) -> Bool {
        if case .requireReview = decision { return true }
        return false
    }

    func testOnlyTheSendAsksInARequestToSendAMessage() {
        let search = KeyTarget(role: "AXStaticText", names: ["Search"], search: true, searchField: true, edits: true)
        let field = KeyTarget(role: "AXStaticText", names: ["Type a message"], edits: true)
        XCTAssertFalse(asks(decision(Action(action: .key, text: "cmd+f", message: "Find Ana to send the message"), in: whatsApp)))
        XCTAssertFalse(asks(decision(Action(action: .type, text: "Ana", message: "Search for Ana to send her this"), search, in: whatsApp)))
        XCTAssertFalse(asks(decision(Action(action: .key, text: "return", message: "Open the chat to send"), search, in: whatsApp)))
        let chat = ClickTarget.control(names: ["Ana Lopez, Can you send the invoice today please?"], role: "AXButton")
        XCTAssertFalse(asks(decision(Action(action: .click, x: 0.2, y: 0.2, message: "Open Ana’s chat to send the message"), click: chat, in: whatsApp)))
        XCTAssertFalse(asks(decision(Action(action: .type, text: "hello", message: "Type the message to send"), field, in: whatsApp)))
        XCTAssertTrue(asks(decision(Action(action: .key, text: "return", message: "Done"), field, in: whatsApp)))
        XCTAssertTrue(asks(decision(Action(action: .click, x: 0.9, y: 0.9), click: .control(names: ["Send"], role: "AXButton"), in: whatsApp)))
    }

    func testReturnInAnAddressBarRunsWhateverTheModelCallsIt() {
        let bar = KeyTarget(role: "AXTextField", names: ["Address and search bar"], search: true)
        let step = Action(action: .key, text: "return", message: "Submit the search")
        XCTAssertFalse(asks(decision(step, bar, in: chrome, prompt: "send me to example.com")))
        // A field in the page may send, and so may an unknown place.
        XCTAssertTrue(asks(decision(step, KeyTarget(role: "AXTextField", inPage: true), in: chrome)))
        XCTAssertTrue(asks(decision(step, in: chrome)))
        XCTAssertTrue(asks(decision(Action(action: .key, text: "return"), KeyTarget(role: "AXTextArea", names: ["Message #search-team"], inPage: true), in: chrome)))
    }

    func testAPlaceToWriteToPeopleIsNoSearch() {
        XCTAssertTrue(KeyTarget.namesSearch(["Search"]))
        XCTAssertTrue(KeyTarget.namesSearch(["Search or start a new chat"]))
        XCTAssertTrue(KeyTarget.namesSearch(["Search messages"]))
        XCTAssertFalse(KeyTarget.namesSearch(["Message #search-team"]))
        XCTAssertFalse(KeyTarget.namesSearch(["Reply to Search Party"]))
    }

    func testTheClaimIsWhatTheStepDoesNotWhatItIsFor() {
        XCTAssertEqual(InputGuard.claim("Open Ana's chat to send the message"), "Open Ana's chat")
        XCTAssertEqual(InputGuard.claim("Click the button to send the message"), "Click the button to send the message")
        XCTAssertEqual(InputGuard.claim("Press Return to send"), "Press Return to send")
        XCTAssertEqual(InputGuard.claim("Send the message to Ana"), "Send the message")
        XCTAssertTrue(click(.control(names: ["Arrow"], role: "AXButton"), "Tap the arrow to send it"))
        XCTAssertTrue(click(.control(names: ["OK"], role: "AXButton"), "Delete the file so that it is gone"))
    }

    func testOnlyALongNameInAMessagingAppIsCutToItsStart() {
        XCTAssertEqual(InputGuard.purpose(of: "Ana Lopez, can you send me the invoice today", app: whatsApp), "Ana Lopez,")
        XCTAssertEqual(InputGuard.purpose(of: "Delete for everyone", app: whatsApp), "Delete for everyone")
        XCTAssertEqual(InputGuard.purpose(of: "Continue and pay ₹500 now with your saved card", app: whatsApp),
                       "Continue and pay ₹500 now with your saved card")
        XCTAssertTrue(click(.control(names: ["Yes, permanently delete all of these files from disk"], role: "AXButton"), in: notes))
        XCTAssertTrue(click(.control(names: ["Send message to everyone in this group right now"], role: "AXButton"), in: whatsApp))
    }

    @MainActor func testTheQuestionShowsTheWordsToBeSent() {
        let typed = [Action(action: .key, text: "cmd+f"), Action(action: .type, text: "Ana"), Action(action: .type, text: "Hello there")]
        let step = Action(action: .key, text: "return")
        XCTAssertEqual(Session.sendQuestion(step, effect: "send", control: nil, history: typed, app: "WhatsApp"), "Send “Hello there” in WhatsApp?")
        XCTAssertNil(Session.sendQuestion(step, effect: "", control: nil, history: typed, app: "WhatsApp"))
        XCTAssertNil(Session.sendQuestion(step, effect: "send", control: nil, history: [], app: "WhatsApp"))
    }
}
