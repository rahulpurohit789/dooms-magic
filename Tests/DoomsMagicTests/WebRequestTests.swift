import XCTest
@testable import DoomsMagic

/// Searches and sites said in one breath open without a model. Anything that goes on after them does not.
final class WebRequestTests: XCTestCase {
    private func address(_ prompt: String) -> String? { WebRequest(prompt)?.url.absoluteString }

    func testTheRequestThatStoppedBeforeReturnNowOpensAtOnce() {
        for said in ["open the browser and search for lanternhouse.in", "Open browser and search lanternhouse.in.", "open my browser, then go to lanternhouse.in",
                     "please open Chrome and search for lanternhouse.in", "open Chrome and type lanternhouse.in", "go to lanternhouse.in", "Can you open lanternhouse.in please?"] {
            XCTAssertEqual(address(said), "https://lanternhouse.in", said)
        }
    }

    func testSearchesGoToASearchPage() {
        XCTAssertEqual(address("open Safari and search for salt and pepper mills"), "https://www.google.com/search?q=salt%20and%20pepper%20mills")
        XCTAssertEqual(address("search for cheap flights in Chrome"), "https://www.google.com/search?q=cheap%20flights")
        XCTAssertEqual(address("google C++ & more"), "https://www.google.com/search?q=C%2B%2B%20%26%20more")
        XCTAssertEqual(address("search the web for mars"), "https://www.google.com/search?q=mars")
    }

    func testTheNamedBrowserIsUsed() {
        XCTAssertEqual(WebRequest("open Safari and search for cats")?.browser, "com.apple.Safari")
        XCTAssertEqual(WebRequest("search for cats in google chrome")?.browser, "com.google.Chrome")
        XCTAssertNil(WebRequest("open the browser and search for cats")?.browser)
        XCTAssertNil(WebRequest("google cats")?.browser)
    }

    func testRequestsThatGoOnAreLeftToTheModel() {
        for said in ["open Chrome and search for cats and open the first result", "search for cats in Chrome then play the first video",
                     "google the weather and tell me if it rains", "open Chrome and open the first bookmark"] {
            XCTAssertNil(WebRequest(said), said)
        }
    }

    func testOtherRequestsAreNoWebRequests() {
        for said in ["open report.pdf", "open notes.txt", "open Notes", "open Chrome", "search for Ana in WhatsApp", "find invoice on this page",
                     "open Calculator and add 2 and 2", "google", "search for", "go to 2048", "open com.apple.Safari", "visit user:secret@example.com",
                     "message Ana on WhatsApp saying go to example.com", "type example.com", "find my keys", "look for a file called cats"] {
            XCTAssertNil(WebRequest(said), said)
        }
    }

    @MainActor
    func testItRunsWithNoModel() async throws {
        let session = Session(desktop: Desktop(id: 1, bounds: CGRect(x: 0, y: 0, width: 1512, height: 982)))
        var opened: [WebRequest] = []
        session.standIn = { step in
            if case .web(let web) = step { opened.append(web) }
            return Action(action: .done, message: "Opened")
        }
        // Nothing listens there, so a call to the model would end in an error.
        session.launchSettings = Settings(provider: .chat, endpoint: "http://127.0.0.1:9/v1/chat/completions", model: "none",
                                          allowActions: true, screenContext: true, keyScope: UUID())
        session.submit("open the browser and search for lanternhouse.in")
        await session.current.task?.value
        XCTAssertNil(session.current.error)
        XCTAssertEqual(opened.map(\.url.absoluteString), ["https://lanternhouse.in"])
        session.stop()
    }
}
