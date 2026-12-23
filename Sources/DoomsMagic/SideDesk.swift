import SwiftUI

struct DisplayRequest {
    let prompt: String
    let secondary: Bool
    let preference: DisplayTargetPreference
    let handoffToPrimary: Bool

    init(_ words: String) {
        let trim = CharacterSet(charactersIn: " ,.!?:")

        let primaryPattern = #"(?i)\b(?:back )?(?:on|onto|to|over on|over to) (?:the |my |this )?(?:primary|main) (?:screen|monitor|display)\b|\bback (?:on|to) this (?:screen|monitor|display)\b"#
        if let range = words.range(of: primaryPattern, options: .regularExpression) {
            secondary = false
            preference = .primary
            handoffToPrimary = true
            prompt = [words[..<range.lowerBound], words[range.upperBound...]]
                .map { $0.trimmingCharacters(in: trim) }.filter { !$0.isEmpty }.joined(separator: " ")
            return
        }

        let directionalPattern = #"(?i)\b(?:on|onto|to|over on|over to) (?:the |my )?(left|right|top|upper|above|bottom|lower|below) (?:screen|monitor|display)\b"#
        if let match = words.range(of: directionalPattern, options: .regularExpression) {
            let matchedText = words[match].lowercased()
            let direction: DisplayDirection
            if matchedText.contains("left") { direction = .left }
            else if matchedText.contains("right") { direction = .right }
            else if matchedText.contains("top") || matchedText.contains("upper") || matchedText.contains("above") { direction = .above }
            else { direction = .below }
            secondary = true
            preference = .direction(direction)
            handoffToPrimary = false
            prompt = [words[..<match.lowerBound], words[match.upperBound...]]
                .map { $0.trimmingCharacters(in: trim) }.filter { !$0.isEmpty }.joined(separator: " ")
            return
        }

        let secondaryPattern = #"(?i)\b(?:on|onto|to|over on|over to) (?:the |my |your |a )?(other|second|secondary|external|side|spare|extra|adjacent) (?:screen|monitor|display)\b"#
        guard let range = words.range(of: secondaryPattern, options: .regularExpression) else {
            prompt = words
            secondary = false
            preference = .anySecondary
            handoffToPrimary = false
            return
        }
        let matched = words[range].lowercased()
        secondary = true
        preference = matched.contains("external") ? .external : .anySecondary
        handoffToPrimary = false
        prompt = [words[..<range.lowerBound], words[range.upperBound...]]
            .map { $0.trimmingCharacters(in: trim) }.filter { !$0.isEmpty }.joined(separator: " ")
    }

    @MainActor
    static func other(than host: Desktop) throws -> Desktop {
        try resolveSecondary(than: host, topology: nil, preference: .anySecondary, allowSingleDisplayFallback: false).display
    }

    @MainActor
    static func resolveSecondary(
        than host: Desktop,
        topology: DisplayTopology? = nil,
        preference: DisplayTargetPreference = .anySecondary,
        allowSingleDisplayFallback: Bool = false
    ) throws -> DisplayResolution {
        let activeTopology = topology ?? DisplayTopology.current()
        return try activeTopology.resolveSecondary(
            than: host,
            preference: preference,
            allowSingleDisplayFallback: allowSingleDisplayFallback
        )
    }

    static func isTransferCommand(_ prompt: String) -> Bool {
        let normalized = prompt.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: " .!?,"))
        let transferCommands: Set<String> = [
            "open that", "open it", "open this",
            "show that", "show it", "show this",
            "move that", "move it", "move this",
            "put that", "put it", "put this",
            "send that", "send it", "send this",
            "bring that", "bring it", "bring this"
        ]
        return transferCommands.contains(normalized)
    }

    static func note(_ prompt: String, previous: MacCommand?) throws -> MacCommand? {
        let pattern = #"(?i)^(?:please )?(write|type|append|add)(?: a note(?: saying| that says)?)?[: ]+(.+)$"#
        guard let result = prompt.wholeMatch(of: try Regex(pattern)),
              let verb = result[1].substring?.lowercased(), let body = result[2].substring else { return nil }
        var text = String(body)
        if verb == "append" || verb == "add" {
            guard previous?.action == .document, let before = previous?.text else {
                throw UserIssue("Write a note on the other screen first.")
            }
            text = before + "\n" + text
        }
        return MacCommand(action: .document, title: "Notes", text: text)
    }
}

private final class NonActivatingSidePanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

// A worker draws into its own surface. No HID events, activation, clipboard or key window.
@MainActor
final class SideDesk {
    let id = UUID()
    private(set) var display: Desktop
    private(set) var isOpen = false
    private(set) var displayDisconnected = false
    private(set) var lastContent: MacCommand?
    private(set) var lastImage: NSImage?
    private(set) var lastValidation: DisplayTopologyValidation?
    private(set) var lastFocusCheck: PrimaryFocusCheck?

    private let topologyProvider: any DisplayTopologyProviding
    private let focusProbe: any PrimaryFocusProbing
    private let renderPanel: Bool
    private var panel: NSPanel?
    private var destination: CGPoint?
    private var screenObserver: NSObjectProtocol?

    init(
        _ display: Desktop,
        topologyProvider: any DisplayTopologyProviding = SystemDisplayTopologyProvider(),
        focusProbe: any PrimaryFocusProbing = SystemPrimaryFocusProbe(),
        renderPanel: Bool = true
    ) {
        self.display = display
        self.topologyProvider = topologyProvider
        self.focusProbe = focusProbe
        self.renderPanel = renderPanel
    }

    deinit {
        if let screenObserver {
            NotificationCenter.default.removeObserver(screenObserver)
        }
    }

    func close() {
        stopObservingDisplayChanges()
        panel?.orderOut(nil)
        panel = nil
        isOpen = false
    }

    func validateTopology(against host: Desktop? = nil) -> DisplayTopologyValidation {
        let validation = topologyProvider.currentTopology().validateSecondary(display, against: host)
        lastValidation = validation
        if case .disconnected = validation {
            displayDisconnected = true
        } else if validation.isValid {
            displayDisconnected = false
        }
        return validation
    }

    func show(
        _ content: MacCommand,
        image: NSImage? = nil,
        host: Desktop? = nil,
        control: HumanControlCoordinator? = nil,
        workerID: UUID? = nil
    ) throws {
        try Task.checkCancellation()

        if let control {
            let decision = control.canAssistantAct(
                workerID: workerID ?? id,
                displayID: display.id,
                usesSharedInput: false
            )
            if let issue = decision.issue {
                throw issue
            }
        }

        let validation = validateTopology(against: host)
        guard case .valid(let descriptor) = validation else {
            throw validation.issue ?? UserIssue("The second display changed. Try again.")
        }

        let beforeFocus = focusProbe.frontmostApp()

        if renderPanel {
            guard let screen = NSScreen.screens.first(where: { Desktop(screen: $0).id == display.id }),
                  screen.frame == display.frame, CGDisplayBounds(display.id) == display.bounds
            else { throw UserIssue("The second display changed. Try again.") }
            present(content, image: image, visibleArea: screen.visibleFrame)
        } else {
            let size = Self.panelFrame(in: descriptor.visibleFrame).size
            destination = CGPoint(x: size.width - 65, y: size.height - 65)
        }

        lastContent = content
        lastImage = image
        isOpen = true
        displayDisconnected = false

        let afterFocus = focusProbe.frontmostApp()
        lastFocusCheck = PrimaryFocusCheck(before: beforeFocus, after: afterFocus, selfPID: getpid())
        control?.registerSideDeskWorker(workerID ?? id, on: display.id)
    }

    func handleTopologyChange(_ topology: DisplayTopology, host: Desktop) -> SideDeskTopologyEvent {
        let validation = topology.validateSecondary(display, against: host)
        lastValidation = validation

        switch validation {
        case .valid(let descriptor):
            displayDisconnected = false
            return .unchanged(descriptor)

        case .geometryChanged:
            if let updated = topology.descriptor(for: display.id),
               !updated.isMirrored,
               let primary = topology.descriptor(for: host.id),
               !updated.frame.intersects(primary.frame) {
                display = updated.desktop
                displayDisconnected = false
                if isOpen, let content = lastContent, renderPanel,
                   let screen = NSScreen.screens.first(where: { Desktop(screen: $0).id == display.id }) {
                    present(content, image: lastImage, visibleArea: screen.visibleFrame)
                }
                return .repositioned(updated)
            }
            closePanelPreservingContent()
            return .invalid(validation, preservedContent: lastContent != nil)

        case .disconnected(let expectedID):
            displayDisconnected = true
            closePanelPreservingContent()
            let fallback: Desktop?
            if case .extended(_, let secondaries) = topology.classify(host: host) {
                fallback = secondaries.first?.desktop
            } else {
                fallback = nil
            }
            return .disconnected(expectedID: expectedID, fallbackDisplay: fallback, preservedContent: lastContent != nil)

        case .mirrored(let displayID, _):
            closePanelPreservingContent()
            return .becameMirrored(displayID: displayID, preservedContent: lastContent != nil)

        default:
            closePanelPreservingContent()
            return .invalid(validation, preservedContent: lastContent != nil)
        }
    }

    func handoff(
        to newDisplay: Desktop,
        topology: DisplayTopology? = nil,
        host: Desktop? = nil,
        control: HumanControlCoordinator? = nil,
        workerID: UUID? = nil
    ) throws -> DisplayHandoffResult {
        try Task.checkCancellation()

        let activeTopology = topology ?? topologyProvider.currentTopology()
        let validation = activeTopology.validateSecondary(newDisplay, against: host)
        lastValidation = validation
        guard validation.isValid else {
            throw validation.issue ?? UserIssue("The destination display is unavailable.")
        }

        let fromID = display.id
        let beforeFocus = focusProbe.frontmostApp()
        let preservedContent = lastContent
        let preservedImage = lastImage

        closePanelPreservingContent()
        display = newDisplay
        destination = nil
        displayDisconnected = false

        if let preservedContent {
            try show(preservedContent, image: preservedImage, host: host, control: control, workerID: workerID)
        }

        let afterFocus = focusProbe.frontmostApp()
        let focusCheck = PrimaryFocusCheck(before: beforeFocus, after: afterFocus, selfPID: getpid())
        lastFocusCheck = focusCheck
        return DisplayHandoffResult(
            fromDisplayID: fromID,
            toDisplayID: newDisplay.id,
            preservedTitle: preservedContent?.title,
            focusPreserved: focusCheck.preserved,
            timestamp: Date()
        )
    }

    func handoffToPrimary() -> (content: MacCommand, image: NSImage?)? {
        let payload = lastContent.map { ($0, lastImage) }
        close()
        return payload
    }

    func observeDisplayChanges(
        host: Desktop,
        onChange: @escaping @MainActor (SideDeskTopologyEvent) -> Void
    ) {
        stopObservingDisplayChanges()
        screenObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                let event = self.handleTopologyChange(self.topologyProvider.currentTopology(), host: host)
                onChange(event)
            }
        }
    }

    func stopObservingDisplayChanges() {
        if let screenObserver {
            NotificationCenter.default.removeObserver(screenObserver)
            self.screenObserver = nil
        }
    }

    private func closePanelPreservingContent() {
        panel?.orderOut(nil)
        panel = nil
        isOpen = false
    }

    /// Shows content on this desk's own screen without the topology checks, for the pointer sweep.
    func showPreview(_ content: MacCommand, on screen: NSScreen) {
        present(content, image: nil, visibleArea: screen.visibleFrame)
        lastContent = content
        isOpen = true
    }

    /// The panel's frame on a display's visible area, in whole points so the window server
    /// never has to round it.
    static func panelFrame(in area: CGRect) -> CGRect {
        let size = CGSize(width: min(960, area.width * 0.82).rounded(.down),
                          height: min(680, area.height * 0.8).rounded(.down))
        return CGRect(x: (area.midX - size.width / 2).rounded(), y: (area.midY - size.height / 2).rounded(),
                      width: size.width, height: size.height)
    }

    private func present(_ content: MacCommand, image: NSImage?, visibleArea area: CGRect) {
        let frame = Self.panelFrame(in: area)
        let size = frame.size
        let window = panel ?? NonActivatingSidePanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel],
                                                     backing: .buffered, defer: false)
        window.hidesOnDeactivate = false
        window.isReleasedWhenClosed = false
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = true
        window.setFrame(frame, display: false)
        let origin = destination ?? CGPoint(x: size.width * 0.55, y: 30)
        let target = CGPoint(x: size.width - 65, y: size.height - 65)
        let surface = SideSurface(content: content, image: image,
                                  flight: Flight(origin: origin, target: target, click: false),
                                  close: { [weak self] in self?.close() })
        // The frame above is the only thing that sizes this borderless panel. If SwiftUI sized the
        // window as well, each resize would change the safe area and ask for another layout pass,
        // which macOS 26 ends by throwing an exception and closing the app.
        window.contentView = BorderlessHosting.view(surface.frame(width: size.width, height: size.height))
        window.orderFrontRegardless()
        panel = window
        destination = target
    }
}

private struct SideSurface: View {
    let content: MacCommand
    let image: NSImage?
    let flight: Flight
    let close: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            HStack {
                RuneMark(time: 0, level: 0, activity: 0, outlined: false).frame(width: 28, height: 28)
                Text(content.title ?? "Doom's Magic").font(.title3.weight(.medium)).lineLimit(1)
                Spacer()
                Button(action: close) { Image(systemName: "xmark") }.buttonStyle(.plain)
                    .accessibilityLabel("Close second display window")
            }
            Divider()
            if let image {
                Image(nsImage: image).resizable().scaledToFit().frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    Text(content.text ?? "").font(.system(size: 24)).lineSpacing(8)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
            }
        }
        .padding(32).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .foregroundStyle(.black).background(.white, in: RoundedRectangle(cornerRadius: 24))
        .overlay { AnimatedFlight(flight: flight).allowsHitTesting(false) }
        .environment(\.colorScheme, .light)
    }
}
