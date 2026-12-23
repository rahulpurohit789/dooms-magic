import XCTest
@testable import DoomsMagic

final class Actions: XCTestCase {
    func testNativeButtonLabels() {
        let attributed = NSAttributedString(string: "  Continue ")
        XCTAssertEqual(NativeControl.controlName(title: nil, description: nil, attributed: attributed,
                                                 calculatorID: nil), "Continue")
        XCTAssertEqual(NativeControl.controlName(title: nil, description: nil, attributed: nil,
                                                 calculatorID: "Seven"), "7")
        XCTAssertNil(NativeControl.controlName(title: nil, description: nil, attributed: nil,
                                               calculatorID: "SevenPercent"))
        XCTAssertEqual(NativeControl.digit("seven"), NativeControl.digit("7"))
        XCTAssertNil(NativeControl.digit("17"))
    }

    func testNativeControlReferences() throws {
        let click = try XCTUnwrap(NamedClick("Click the Save button in TextEdit."))
        XCTAssertEqual(click.label, "Save")
        XCTAssertEqual(click.app, "TextEdit")
        XCTAssertEqual(NamedClick("click on 7")?.label, "7")
        XCTAssertNil(NamedClick("Please explain how to click Save"))
        let step = try Action(action: .click, control: 1).validated()
        XCTAssertThrowsError(try NativeControl.target(for: step, in: [], display: .zero))
        XCTAssertThrowsError(try Action(action: .click, control: 0).validated())
        XCTAssertThrowsError(try Action(action: .click, x: 0.2, y: 0.1, control: 2).validated())
        XCTAssertThrowsError(try Action(action: .type, text: "hello", control: 1).validated())
    }

    func testAndBeforeAnAppIsReadAsIn() throws {
        let apps: Set<String> = ["calculator", "notepad", "the calculator app"]
        let isApp: (String) -> Bool = { apps.contains($0.lowercased()) }

        let click = SpokenControlRequest.reading("Click 7 and Calculator", isApp: isApp)
        XCTAssertEqual(click, "Click 7 in Calculator")
        XCTAssertEqual(NamedClick(click)?.label, "7")
        XCTAssertEqual(NamedClick(click)?.app, "Calculator")
        XCTAssertEqual(NamedClick(SpokenControlRequest.reading("click on 7 and the Calculator app.", isApp: isApp))?.app,
                       "the Calculator app")

        let point = SpokenControlRequest.reading("Point to File and Notepad", isApp: isApp)
        XCTAssertEqual(point, "Point to File in Notepad")
        let query = try XCTUnwrap(TargetQuery(point))
        XCTAssertEqual(query.intent, .locate)
        XCTAssertEqual(query.label, "File")
        XCTAssertEqual(query.contextHint, "Notepad")

        // Words after the last "and" that name no app stay as they were said.
        for request in ["click Save and close", "Point to Save and close", "Click Copy and Paste", "Click 7 in Calculator",
                        "Show me File and Notepad"] {
            XCTAssertEqual(SpokenControlRequest.reading(request, isApp: isApp), request)
        }
        XCTAssertNil(NamedClick("click Save and close"))
        XCTAssertEqual(TargetQuery("Point to Save and close")?.label, "Save and close")
        // Only a click or a point request is read this way: other questions about where something is keep their "and".
        for request in ["Find File and Notepad", "Where is File and Notepad?", "Highlight File and Notepad"] {
            XCTAssertEqual(SpokenControlRequest.reading(request, isApp: isApp), request)
        }
    }

    @MainActor
    func testAndBeforeAnAppUsesTheKnownAndRunningApps() {
        XCTAssertTrue(AppTarget.isKnownOrRunning("Calculator"))
        XCTAssertTrue(AppTarget.isKnownOrRunning("calc"))
        XCTAssertTrue(AppTarget.isKnownOrRunning("Finder"))
        // System agents, and words that only begin an app's name, are no app here.
        for words in ["close", "window", "Dock", "Siri", "Spotlight", "Notification Center"] {
            XCTAssertFalse(AppTarget.isKnownOrRunning(words), words)
        }
        XCTAssertEqual(SpokenControlRequest.reading("Click 7 and Calculator."), "Click 7 in Calculator.")
        XCTAssertEqual(SpokenControlRequest.reading("Point to File and Notes"), "Point to File in Notes")
        // System Settings panes whose names end in a system agent stay as said.
        for request in ["click Save and close", "Click Desktop and Dock", "Click Apple Intelligence and Siri",
                        "Click Siri and Spotlight", "Find Pages and Numbers"] {
            XCTAssertEqual(SpokenControlRequest.reading(request), request)
        }
    }

    func testTypedTextLeadInTakesTheCommaSpeechWrites() {
        XCTAssertEqual(FocusedEdit("could you type the following: x = 1")?.text, "x = 1")
        XCTAssertEqual(FocusedEdit("Type the following, x = 1")?.text, "x = 1")
        XCTAssertEqual(FocusedEdit("type the following , “Hello 世界”")?.text, "Hello 世界")
        // Without a colon or comma the words are part of the text.
        XCTAssertEqual(FocusedEdit("type the following day works")?.text, "the following day works")
        XCTAssertEqual(FocusedEdit("type the following,")?.text, "the following,")
    }

    func testBoundaries() throws {
        let size = CGSize(width: 1400, height: 900)
        let click = try Action(action: .click, x: 1, y: 0.5).validated()
        XCTAssertEqual(click.position(in: size), CGPoint(x: 1399, y: 450))
        XCTAssertThrowsError(try Action(action: .click, x: 0.1).validated())
        XCTAssertThrowsError(try Action(action: .point, x: -0.1, y: 0.2).validated())
        XCTAssertThrowsError(try Action(action: .highlight, x: 0.5, y: 0, width: 0.7, height: 0.1).validated())
        XCTAssertThrowsError(try Action(action: .scroll, x: 0.2, y: 0.2, pixels: Int.min).validated())
        XCTAssertThrowsError(try Action(action: .type, text: "hi\n").validated())
        XCTAssertThrowsError(try Action(action: .key, text: "command").validated())
        XCTAssertTrue(try Action(action: .type, text: "苹果").validated().needsInput)
        XCTAssertFalse(try Action(action: .point, x: 0.2, y: 0.1).validated().needsInput)
    }
}
