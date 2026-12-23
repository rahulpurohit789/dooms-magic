import AppKit
import XCTest
@testable import DoomsMagic

final class Workers: XCTestCase {
    func testSpokenAssignments() {
        for text in ["While you're doing that, can u open Safari too?",
                     "While you are doing that, can you open Safari too?",
                     "Meanwhile, open Safari.", "Also, open Safari", "/parallel open Safari"] {
            let task = Assignment(text)
            XCTAssertTrue(task.parallel)
            XCTAssertEqual(task.prompt.trimmingCharacters(in: .punctuationCharacters), "open Safari")
        }
        XCTAssertFalse(Assignment("Tell me what you're doing").parallel)
        XCTAssertFalse(Assignment("Also").parallel)
    }

    func testOtherDisplay() throws {
        let request = DisplayRequest("Open that on the other screen.")
        XCTAssertTrue(request.secondary)
        XCTAssertEqual(request.prompt, "Open that")
        XCTAssertFalse(DisplayRequest("Open screen settings").secondary)
        let note = DisplayRequest("On my second monitor, write a note saying Launch at noon")
        let command = try DisplayRequest.note(note.prompt, previous: nil)
        XCTAssertEqual(command?.text, "Launch at noon")
        XCTAssertEqual(try DisplayRequest.note("append Bring lunch", previous: command)?.text,
                       "Launch at noon\nBring lunch")
        XCTAssertThrowsError(try DisplayRequest.note("append hello", previous: nil))
    }

    @MainActor
    func testLogoIsDefaultAndFoldingKeepsDraft() throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings()
        var focused = false
        session.focusBar = { focused = true }
        session.releaseBar = { focused = false }
        XCTAssertTrue(session.compact)
        XCTAssertFalse(session.active)
        session.expand()
        XCTAssertTrue(focused)
        session.draft = "Can you hear me?"
        session.fold()
        XCTAssertFalse(focused)
        XCTAssertEqual(session.draft, "Can you hear me?")
        session.expand()
        session.submit(session.draft)
        XCTAssertTrue(session.compact)
        XCTAssertFalse(focused)
        XCTAssertEqual(session.reply?.text, "I can read your message")
        XCTAssertTrue(session.draft.isEmpty)
    }

    @MainActor
    func testTypedAndSpokenWorkers() async throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings()
        session.submit("Can you hear me?", spoken: true)
        let first = try XCTUnwrap(session.selected)
        XCTAssertEqual(first.result?.text, "Yes, I can hear you")
        session.submit("While you're doing that, can you hear me too?")
        let second = try XCTUnwrap(session.selected)
        XCTAssertFalse(first === second)
        XCTAssertEqual(session.workers.count, 2)
        session.select(first)
        session.submit("make it red")
        XCTAssertEqual(session.reply?.style.ink, 0xff334f)
        XCTAssertEqual(second.result?.style.ink, 0xffffff)
        session.remove(first)
        XCTAssertTrue(session.selected === second)
        session.stop()
        XCTAssertTrue(session.workers.isEmpty)
    }

    @MainActor
    func testAssistantOwnership() async throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings()
        let first = session.current
        session.submit("Can you hear me?")
        session.submit("/parallel can you hear me?")
        let second = session.current
        XCTAssertTrue(session.assistants.first === first)
        XCTAssertFalse(first === second)
        first.draft = "Left"
        second.draft = "Right"
        let size = CGSize(width: 1000, height: 900)
        first.fly(Action(action: .point, x: 0.2, y: 0.3), in: size, duration: 0.01)
        second.fly(Action(action: .point, x: 0.8, y: 0.7), in: size)
        XCTAssertEqual(first.flight?.target.x, 200)
        XCTAssertEqual(second.flight?.target.x, 800)
        let expired = ContinuousClock.now + .seconds(2)
        while first.flight != nil && ContinuousClock.now < expired {
            try await Task.sleep(for: .milliseconds(5))
        }
        XCTAssertNil(first.flight)
        XCTAssertNotNil(second.flight)
        session.dismissReply(first)
        XCTAssertNotNil(second.result)
        XCTAssertNil(first.result)
        session.select(first)
        XCTAssertEqual(session.draft, "Left")
        session.remove(first)
        XCTAssertEqual(session.draft, "Right")
        XCTAssertNotNil(second.flight)
        session.stop()
        XCTAssertNil(second.flight)
    }

    @MainActor
    func testCustomModelBypassedForExactCommands() async throws {
        let session = Session(desktop: Desktop(screen: try XCTUnwrap(NSScreen.main)))
        session.launchSettings = Settings(provider: .custom, endpoint: "invalid", allowActions: true, screenContext: true)
        session.submit("84*36")
        await session.current.task?.value
        XCTAssertEqual(session.reply?.text, "84*36 = 3024")
        session.submit("Click OK in DoomsMagicMissingApp")
        await session.current.task?.value
        let error = try XCTUnwrap(session.current.error)
        XCTAssertTrue(error.contains("Bring DoomsMagicMissingApp") || error.contains("Accessibility"))
    }

    @MainActor
    func testCancelledWaiterReleasesNextWorker() async throws {
        let lane = WorkLane()
        var order = [Int]()
        let owner = Task {
            try await lane.run {
                order.append(1)
                try await Task.sleep(for: .milliseconds(80))
                order.append(2)
            }
        }
        while order.isEmpty { await Task.yield() }
        let waiter = Task { try await lane.run { order.append(3) } }
        let next = Task { try await lane.run { order.append(4) } }
        await Task.yield()
        waiter.cancel()
        do {
            try await waiter.value
            XCTFail("Cancelled worker entered the lane")
        } catch is CancellationError {}
        try await owner.value
        try await next.value
        XCTAssertEqual(order, [1, 2, 4])
    }

    @MainActor
    func testExactAppRequests() async throws {
        XCTAssertEqual(AppTarget.resolve("Could you open Text Edit?")?.bundle, "com.apple.TextEdit")
        XCTAssertEqual(AppTarget.resolve("switch to calculator")?.bundle, "com.apple.calculator")
        XCTAssertNil(AppTarget.resolve("Don't open Safari"))
        XCTAssertNil(AppTarget.resolve("Open Safari and search"))
        let prompt = try Client.instruction(prompt: "Where am I?", previous: [], history: [],
                                            control: true, workspace: "Front app: Notes")
        XCTAssertTrue(prompt.contains("Front app: Notes"))
    }

    func testRepeatedActionAcrossSmallScreenChanges() {
        let step = Action(action: .click, x: 0.25, y: 0.6)
        let first = Attempt(step: step, pixels: Array(repeating: 12, count: 1024), pid: 7)
        var frame = first.pixels
        frame[3] = 250
        let near = Action(action: .click, x: 0.251, y: 0.6, message: "Try again")
        XCTAssertTrue(Attempt(step: near, pixels: frame, pid: 7).repeats(first))
        XCTAssertFalse(Attempt(step: near, pixels: frame, pid: 8).repeats(first))
        XCTAssertFalse(Attempt(step: near, pixels: Array(repeating: 45, count: 1024), pid: 7).repeats(first))
    }
}
