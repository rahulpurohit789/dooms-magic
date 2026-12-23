import AppKit
import XCTest
@testable import DoomsMagic

/// Opt-in: whole requests through the real input path and against real windows, with a stand-in model that plays fixed
/// steps. Started by scripts/bench/requests/run.sh, which makes the throwaway browser profile and the practice messenger.
final class LiveRequests: XCTestCase {
    private struct Case {
        let kind: String
        /// Questions expected on the bar, and how they are answered.
        var questions = 0
        var answer = Answer.click
        /// What the practice messenger must have sent, or nil for a browser request.
        var sends: String?
        /// What the last answer must hold, for the requests about watching the screen.
        var says: String?
    }

    private enum Answer { case click, saySend, sayNo }

    private static let cases = [
        Case(kind: "search"), Case(kind: "together"), Case(kind: "submitting"),
        Case(kind: "messaging", questions: 1, sends: "Ana Lopez: Running ten minutes late\n"),
        Case(kind: "chaining", questions: 1, sends: "Ana Lopez: Running ten minutes late\n"),
        Case(kind: "clicking", questions: 1, sends: "Ben Ode: Running ten minutes late\n"),
        Case(kind: "missing", questions: 1, sends: "Cleo Park: Running ten minutes late\n"),
        Case(kind: "refusing", questions: 1, answer: .sayNo, sends: ""),
        Case(kind: "yielding", questions: 1, sends: "Ana Lopez: Running ten minutes late\n"),
        Case(kind: "speaking", questions: 1, answer: .saySend, sends: "Ana Lopez: Running ten minutes late\n"),
        // A page that changes three seconds after it opened, one that never does, one that changes while the model thinks,
        // and a message that comes and goes while the model thinks.
        Case(kind: "waiting", says: "The screen changed after"), // Nothing of the app the person went to may reach the model.
        Case(kind: "away", says: "pictures 1, ['Waiting for the page · The screen changed after"),
        Case(kind: "quiet", says: "Nothing changed in 2 s"),
        Case(kind: "overtaken", says: "asked 3,"), Case(kind: "passing", sends: "", says: "pictures 2")
    ]

    @MainActor
    func testWholeRequests() async throws {
        let environment = ProcessInfo.processInfo.environment
        guard let folder = environment["DOOMSMAGIC_LIVE_DIR"], let port = environment["DOOMSMAGIC_LIVE_PORT"] else { throw XCTSkip("Opt-in") }
        guard AXIsProcessTrusted(), CGPreflightScreenCaptureAccess() else { throw XCTSkip("Needs Accessibility and Screen Recording") }
        UserDefaults.standard.register(defaults: [AccessSetup.automaticKey: true])
        let wanted = Set((environment["DOOMSMAGIC_LIVE_KINDS"] ?? "").split(separator: " ").map(String.init))
        let back = NSWorkspace.shared.frontmostApplication
        defer { back?.activate() }
        // Doom's Magic leaves itself out of its pictures, for which it needs a window of its own.
        _ = NSApplication.shared
        let own = NSPanel(contentRect: CGRect(x: 4, y: 4, width: 4, height: 4), styleMask: [.borderless, .nonactivatingPanel],
                          backing: .buffered, defer: false)
        own.level = .statusBar
        own.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary]
        own.orderFrontRegardless()
        defer { own.close() }
        for item in Self.cases where wanted.isEmpty || wanted.contains(item.kind) {
            try await run(item, folder: folder, port: port)
        }
    }

    /// Opens one site in this Mac's own browser, so it leaves a tab behind. Runs only when DOOMSMAGIC_LIVE_SITE names the site.
    @MainActor
    func testASiteOpensWithNoModel() async throws {
        guard let site = ProcessInfo.processInfo.environment["DOOMSMAGIC_LIVE_SITE"] else { throw XCTSkip("Opt-in") }
        let screen = try XCTUnwrap(NSScreen.main)
        let session = Session(desktop: Desktop(screen: screen))
        session.launchSettings = Settings(provider: .chat, endpoint: "http://127.0.0.1:9/v1/chat/completions", model: "none",
                                          allowActions: true, screenContext: true, keyScope: UUID())
        let started = ContinuousClock.now
        session.submit("open the browser and search for \(site)")
        await session.current.task?.value
        let took = Int((ContinuousClock.now - started) / .milliseconds(1))
        let state = Workspace(session.desktop)
        print("RUN site | \(took) ms | error \(session.current.error ?? "none") | reply \(session.reply?.text ?? "none") | "
              + "browser in front \(ShortcutRequest.isBrowser(state.frontBundle))")
        XCTAssertNil(session.current.error)
        XCTAssertTrue(ShortcutRequest.isBrowser(state.frontBundle))
        session.stop()
    }

    @MainActor
    private func run(_ item: Case, folder: String, port: String) async throws {
        let outbox = URL(fileURLWithPath: folder).appendingPathComponent("outbox-\(item.kind).txt")
        let app = Process()
        if item.sends == nil {
            app.executableURL = URL(fileURLWithPath: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
            app.arguments = ["--user-data-dir=\(folder)/profile", "--no-first-run", "--no-default-browser-check",
                             "--use-mock-keychain", "about:blank"]
        } else {
            app.executableURL = URL(fileURLWithPath: "\(folder)/Practice Messenger.app/Contents/MacOS/PracticeMessenger")
            app.arguments = [outbox.path] + (item.kind == "passing" ? ["flash"] : [])
        }
        app.standardError = FileHandle.nullDevice
        app.standardOutput = FileHandle.nullDevice
        try app.run()
        let pid = app.processIdentifier
        defer { app.terminate(); app.waitUntilExit() }
        let id = Desktop(screen: try XCTUnwrap(NSScreen.main)).id
        let bounds = CGDisplayBounds(id)
        for _ in 0..<60 where Workspace(bounds: bounds).primaryWindow(for: pid) == nil { try await Task.sleep(for: .milliseconds(100)) }
        // The messenger request starts from another app, as a person would say it. The browser one starts in the browser.
        let first = item.sends == nil ? pid : NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.finder").first?.processIdentifier ?? pid
        for _ in 0..<30 where Workspace(bounds: bounds).front != first {
            NSRunningApplication(processIdentifier: first)?.activate()
            try await Task.sleep(for: .milliseconds(150))
        }
        try await Task.sleep(for: .milliseconds(700))

        let session = Session(desktop: Desktop(id: id, bounds: bounds, driver: LiveDesktopDriver()),
                              takeover: HumanTakeoverMonitor(probe: AwayProbe(interrupts: item.kind == "yielding")))
        session.launchSettings = Settings(provider: .chat, endpoint: "http://127.0.0.1:\(port)/v1/chat/completions",
                                          model: "stand-in", allowActions: true, screenContext: true, keyScope: UUID())
        let started = ContinuousClock.now
        session.submit("press the keys for the practice run called \(item.kind)")
        var questions: [String] = []
        var left = false
        while session.running, ContinuousClock.now - started < .seconds(40) {
            // The person goes to another app while Doom's Magic waits, and comes back after the page has changed.
            if item.kind == "away", !left, session.current.progress.contains("Waiting for the page") {
                left = true
                NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.finder").first?.activate()
                try await Task.sleep(for: .seconds(4))
                XCTAssertTrue(session.running, "it went on without its app: \(session.reply?.text ?? "")")
                XCTAssertNotEqual(Workspace(bounds: bounds).front, pid, "it took the front back")
                NSRunningApplication(processIdentifier: pid)?.activate()
            }
            if let pending = session.pending {
                questions.append(pending.message ?? "")
                // What has been sent before anyone answered.
                XCTAssertEqual((try? String(contentsOf: outbox, encoding: .utf8)) ?? "", "", "\(item.kind) sent before asking")
                try await Task.sleep(for: .milliseconds(800))
                switch item.answer {
                case .click: session.approve()
                case .saySend: session.submit("send it", spoken: true)
                case .sayNo: session.submit("no", spoken: true)
                }
                for _ in 0..<40 where session.pending != nil { try await Task.sleep(for: .milliseconds(25)) }
            }
            try await Task.sleep(for: .milliseconds(20))
        }
        let took = Int((ContinuousClock.now - started) / .milliseconds(1))
        // The page's title comes with the page.
        for _ in 0..<(item.sends == nil ? 25 : 3) where !Workspace(bounds: bounds).windows.contains(where: { $0.pid == pid && $0.title.contains("Practice page") }) {
            try await Task.sleep(for: .milliseconds(200))
        }
        if let shots = ProcessInfo.processInfo.environment["DOOMSMAGIC_LIVE_SHOTS"] {
            let shot = Process()
            shot.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
            shot.arguments = ["-x", "-t", "jpg", "\(shots)/\(item.kind).jpg"]
            try shot.run()
            shot.waitUntilExit()
        }
        let error = session.current.error
        let sent = try? String(contentsOf: outbox, encoding: .utf8)
        let titles = Workspace(bounds: bounds).windows.filter { $0.pid == pid }.map(\.title)
        print("RUN \(item.kind) | \(took) ms | asked \(questions) | error \(error ?? "none") | sent \(sent ?? "nothing") | titles \(titles) | says \(session.reply?.text ?? "nothing")"
            .replacingOccurrences(of: "\n", with: " "))
        let says = session.reply?.text ?? ""
        session.stop()
        if let wanted = item.says { XCTAssertTrue(says.contains(wanted), "\(item.kind) says \(says)") }
        XCTAssertEqual(questions.count, item.questions, "\(item.kind) asked \(questions)")
        if let wanted = item.sends {
            XCTAssertEqual(sent ?? "", wanted, item.kind)
            if !wanted.isEmpty {
                XCTAssertNil(error, item.kind)
                XCTAssertTrue(questions.first?.hasPrefix("Send “Running ten minutes late” in") == true, "\(questions)")
            }
        } else {
            XCTAssertNil(error, item.kind)
            XCTAssertTrue(titles.contains { $0.contains("Practice page") }, "\(item.kind) \(titles)")
        }
    }
}

@MainActor
private final class AwayProbe: HumanInputProbe {
    /// Whether a person types for a moment while the first step runs.
    private let interrupts: Bool
    private var began: ContinuousClock.Instant?
    init(interrupts: Bool) { self.interrupts = interrupts }
    func currentPointerLocation() -> CGPoint? { nil }
    func secondsSinceLastHardwareInput() -> Double? {
        guard interrupts else { return 60 }
        let start = began ?? ContinuousClock.now
        began = start
        return ContinuousClock.now - start < .milliseconds(600) ? 0.01 : 60
    }
}
