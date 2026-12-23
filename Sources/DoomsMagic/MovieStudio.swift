import AVFoundation
import SwiftUI

struct ExportReport: Equatable {
    let url: URL
    let title: String
    let fileSizeBytes: Int64
    let duration: Double
    let expectedDuration: Double?
    let hasVideo: Bool
    let videoWidth: Int
    let videoHeight: Int
    let hasAudio: Bool
    let isPlayable: Bool
    let canceledPriorTitle: String?
    let missingRenderInterval: Double?

    var summary: String {
        var parts = [
            "Verified \(url.lastPathComponent)",
            String(format: "%.2fs", duration),
            hasVideo ? "\(videoWidth)x\(videoHeight)" : "no video",
            hasAudio ? "audio ok" : "no audio track"
        ]
        if let gap = missingRenderInterval, abs(gap) > 0.25 {
            parts.append(String(format: "render delta %.2fs", gap))
        }
        if let prior = canceledPriorTitle {
            parts.append("replaced canceled \"\(prior)\"")
        }
        return parts.joined(separator: " · ")
    }
}

enum ExportJobStatus: Equatable {
    case idle
    case exporting(title: String)
    case canceled(title: String)
    case completed(ExportReport)
    case failed(title: String, reason: String)
}

@MainActor
final class MovieStudio: ObservableObject {
    @Published private(set) var state = MovieState()
    @Published private(set) var preview: NSImage?
    @Published private(set) var strip: NSImage?
    @Published private(set) var duration = 0.0
    @Published private(set) var player: AVPlayer?
    @Published private(set) var exported: URL?
    @Published private(set) var exportStatus: ExportJobStatus = .idle
    @Published private(set) var lastExportReport: ExportReport?
    var outputDirectory: URL?
    private var history = [MovieState]()
    private var window: NSWindow?
    private var source: URL?
    private var headless = false
    private var activeExportTask: Task<ExportReport, Error>?
    private var activeExportTitle: String?
    private var lastCanceledExportTitle: String?

    var title: String { source?.deletingPathExtension().lastPathComponent ?? "" }
    var isOpen: Bool { source != nil && (headless || (window?.isVisible ?? false)) }
    /// The editor is open, even in the Dock, a clip it exported is still playing, or an export is running.
    /// Closing the editor ends each of these.
    var isLive: Bool {
        isOpen || window?.isMiniaturized == true || (player?.rate ?? 0) > 0 || activeExportTask != nil
    }
    var canUndo: Bool { !history.isEmpty }
    var historyCount: Int { history.count }
    var currentSource: URL? { source }

    func close() {
        cancelExport()
        player?.pause()
        player = nil
        window?.close()
        window = nil
        headless = false
    }

    @discardableResult
    func cancelExport() -> String? {
        guard let task = activeExportTask else { return nil }
        let canceledTitle = activeExportTitle ?? "Sequence"
        task.cancel()
        activeExportTask = nil
        activeExportTitle = nil
        lastCanceledExportTitle = canceledTitle
        exportStatus = .canceled(title: canceledTitle)
        return canceledTitle
    }

    func open(url: URL, display: Desktop, headless: Bool = false) async throws -> String {
        guard FileManager.default.isReadableFile(atPath: url.path) else {
            throw UserIssue("Could not read clip at \(url.lastPathComponent).")
        }
        let asset = AVURLAsset(url: url)
        let length = try await asset.load(.duration).seconds
        guard length.isFinite, length > 0 else { throw UserIssue("Select a playable movie.") }
        async let timeline = LocalProcess.ffmpeg.run(["-v", "error", "-skip_frame", "nokey", "-i", url.path, "-vf",
            "fps=12/\(length),scale=128:72,tile=12x1", "-frames:v", "1", "-f", "image2pipe", "-strict", "unofficial", "-vcodec", "mjpeg", "-"])
        let first = try await frame(url, MovieState())
        let thumbnails = try await timeline
        try Task.checkCancellation()
        load(url, duration: length, preview: first, strip: NSImage(data: thumbnails), headless: headless)
        if !headless {
            presentWindow(on: display)
        }
        return "Opened \(title)"
    }

    /// Makes a clip that has been read the editor's source. A headless editor counts as open without a window,
    /// so tests load one this way where ffmpeg is not there to read frames.
    func load(_ url: URL, duration length: Double, preview first: NSImage? = nil, strip: NSImage? = nil,
              headless: Bool) {
        cancelExport()
        player?.pause()
        player = nil
        source = url
        self.headless = headless
        duration = length
        state = MovieState()
        exported = nil
        lastExportReport = nil
        exportStatus = .idle
        lastCanceledExportTitle = nil
        history.removeAll()
        preview = first
        self.strip = strip
    }

    func perform(_ edit: MovieEdit, display: Desktop, point: (Action) -> Void) async throws -> String {
        if edit == .open {
            if let window, window.isVisible {
                window.makeKeyAndOrderFront(nil)
                return "Editor open"
            }
            if headless, source != nil {
                return "Editor open"
            }
            return try await open(display)
        }
        if edit == .cancelExport {
            if let canceled = cancelExport() {
                return "Canceled export \"\(canceled)\""
            }
            throw UserIssue("No export in progress.")
        }
        guard let source, isOpen else { throw UserIssue("Open the editor first.") }
        player?.pause()
        player = nil
        switch edit {
        case .export(let name):
            let report = try await exportAndVerify(source, name: name)
            exported = report.url
            lastExportReport = report
            exportStatus = .completed(report)
            let folderLabel = outputDirectory == nil ? "~/DoomsMagic/" : "\(report.url.deletingLastPathComponent().lastPathComponent)/"
            return "Saved \(folderLabel)\(report.url.lastPathComponent) · \(report.summary)"
        case .verifyExport:
            guard let exported else { throw UserIssue("Export the sequence first.") }
            let report = try await verifyExport(exported, expectedDuration: max(0, duration - state.start), canceledPriorTitle: lastExportReport?.canceledPriorTitle)
            lastExportReport = report
            return report.summary
        case .play:
            guard let exported else { throw UserIssue("Export the sequence first.") }
            guard FileManager.default.isReadableFile(atPath: exported.path) else {
                throw UserIssue("Exported clip is missing.")
            }
            player = AVPlayer(url: exported)
            player?.play()
            return "Playing \(exported.lastPathComponent)"
        default: break
        }
        var updated = state
        let message: String
        if edit == .undo {
            guard let prior = history.last else { throw UserIssue("Nothing to undo.") }
            updated = prior
            message = "Undid last edit"
        } else {
            message = try updated.apply(edit, duration: duration)
        }
        let image = try await frame(source, updated)
        try Task.checkCancellation()
        if edit == .undo { history.removeLast() } else { history.append(state) }
        state = updated
        preview = image
        exported = nil
        if let window {
            let frame = window.frame
            let location: CGPoint
            if case .adjust(let key, _, _) = edit, let i = Adjustment.allCases.firstIndex(of: key) {
                location = CGPoint(x: frame.maxX - 72, y: frame.maxY - 144 - CGFloat(i) * 68)
            } else {
                location = CGPoint(x: frame.minX + 24 + (frame.width - 48) * state.position / duration, y: frame.minY + 86)
            }
            let screen = display.frame
            if screen.contains(location) {
                point(Action(action: .point, x: (location.x - screen.minX) / screen.width,
                             y: (screen.maxY - location.y) / screen.height))
            }
        }
        return message
    }

    func verifyExport(_ url: URL, expectedDuration: Double? = nil, canceledPriorTitle: String? = nil) async throws -> ExportReport {
        try Task.checkCancellation()
        let files = FileManager.default
        guard files.isReadableFile(atPath: url.path) else {
            throw UserIssue("Exported file not found at \(url.lastPathComponent).")
        }
        let attrs = try files.attributesOfItem(atPath: url.path)
        let size = (attrs[.size] as? NSNumber)?.int64Value ?? 0
        guard size > 0 else {
            throw UserIssue("Exported file \(url.lastPathComponent) is empty.")
        }
        let asset = AVURLAsset(url: url)
        let playable = try await asset.load(.isPlayable)
        let actualDuration = try await asset.load(.duration).seconds
        let videoTracks = try await asset.loadTracks(withMediaType: .video)
        let audioTracks = try await asset.loadTracks(withMediaType: .audio)
        var width = 0
        var height = 0
        if let track = videoTracks.first {
            let natural = try await track.load(.naturalSize)
            width = Int(abs(natural.width).rounded())
            height = Int(abs(natural.height).rounded())
        }
        guard playable, actualDuration.isFinite, actualDuration > 0 else {
            throw UserIssue("Exported file \(url.lastPathComponent) is not playable.")
        }
        let delta = expectedDuration.map { $0 - actualDuration }
        return ExportReport(
            url: url,
            title: url.deletingPathExtension().lastPathComponent,
            fileSizeBytes: size,
            duration: actualDuration,
            expectedDuration: expectedDuration,
            hasVideo: !videoTracks.isEmpty,
            videoWidth: width,
            videoHeight: height,
            hasAudio: !audioTracks.isEmpty,
            isPlayable: playable,
            canceledPriorTitle: canceledPriorTitle,
            missingRenderInterval: delta
        )
    }

    private func presentWindow(on display: Desktop) {
        let screen = display.frame
        let size = CGSize(width: min(screen.width - 48, 1320), height: min(screen.height - 195, 900))
        let rect = CGRect(x: screen.midX - size.width / 2, y: screen.midY - size.height / 2 - 24,
                          width: size.width, height: size.height)
        let panel = NSWindow(contentRect: rect, styleMask: [.titled, .closable, .fullSizeContentView],
                             backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.titlebarAppearsTransparent = true
        panel.titleVisibility = .hidden
        panel.isMovableByWindowBackground = true
        panel.appearance = NSAppearance(named: .darkAqua)
        let view = NSHostingView(rootView: MovieDesk(studio: self))
        view.sizingOptions = []
        panel.contentView = view
        self.window = panel
        panel.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func open(_ display: Desktop) async throws -> String {
        let url: URL
        if let path = CommandLine.value("--movie") {
            url = URL(fileURLWithPath: path)
        } else {
            let picker = NSOpenPanel()
            picker.allowedContentTypes = [.movie]
            NSApp.activate(ignoringOtherApps: true)
            guard await picker.begin() == .OK, let selected = picker.url else { throw UserIssue("No clip selected.") }
            url = selected
        }
        return try await open(url: url, display: display, headless: false)
    }

    private func frame(_ source: URL, _ edit: MovieState) async throws -> NSImage {
        let bytes = try await LocalProcess.ffmpeg.run(["-v", "error", "-ss", String(edit.position),
            "-i", source.path, "-frames:v", "1", "-vf", edit.filter + ",scale=1280:-2",
            "-q:v", "2", "-f", "image2pipe", "-strict", "unofficial", "-vcodec", "mjpeg", "-"])
        guard let image = NSImage(data: bytes) else { throw UserIssue("Could not read this frame.") }
        return image
    }

    private func exportAndVerify(_ source: URL, name: String) async throws -> ExportReport {
        if activeExportTask != nil {
            _ = cancelExport()
        }
        let base = name.isEmpty ? "Sequence" : name
        let priorCanceled = lastCanceledExportTitle
        let snapshotState = state
        let expected = max(0, duration - snapshotState.start)
        let destinationFolder = try resolveOutputFolder()
        activeExportTitle = base
        exportStatus = .exporting(title: base)

        let task = Task<ExportReport, Error> { @MainActor in
            let url = try await self.runFFmpegExport(source, base: base, state: snapshotState, directory: destinationFolder)
            try Task.checkCancellation()
            return try await self.verifyExport(url, expectedDuration: expected, canceledPriorTitle: priorCanceled)
        }
        activeExportTask = task

        do {
            let report = try await withTaskCancellationHandler {
                try await task.value
            } onCancel: {
                task.cancel()
            }
            activeExportTask = nil
            activeExportTitle = nil
            lastCanceledExportTitle = nil
            return report
        } catch is CancellationError {
            activeExportTask = nil
            activeExportTitle = nil
            lastCanceledExportTitle = base
            exportStatus = .canceled(title: base)
            throw CancellationError()
        } catch {
            activeExportTask = nil
            activeExportTitle = nil
            exportStatus = .failed(title: base, reason: error.localizedDescription)
            throw error
        }
    }

    private func resolveOutputFolder() throws -> URL {
        if let outputDirectory {
            try FileManager.default.createDirectory(at: outputDirectory, withIntermediateDirectories: true)
            return outputDirectory
        }
        return try FileManager.default.doomsMagicOutputFolder()
    }

    private func runFFmpegExport(_ source: URL, base: String, state: MovieState, directory: URL) async throws -> URL {
        let files = FileManager.default
        let temporary = directory.appendingPathComponent(".\(UUID().uuidString).mp4")
        defer { try? files.removeItem(at: temporary) }
        let hasAudio = !(try await AVURLAsset(url: source).loadTracks(withMediaType: .audio)).isEmpty
        var arguments = ["-v", "error", "-n", "-ss", String(state.start), "-i", source.path,
                         "-vf", state.filter]
        if hasAudio {
            arguments += ["-af", "volume=\(state.volume)dB", "-c:a", "aac"]
        } else {
            arguments += ["-an"]
        }
        arguments += ["-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-crf", "18",
                      "-movflags", "+faststart", temporary.path]
        _ = try await LocalProcess.ffmpeg.run(arguments)
        try Task.checkCancellation()
        var url = directory.appendingPathComponent(base + ".mp4")
        if files.fileExists(atPath: url.path) {
            url = directory.appendingPathComponent(base + " " + UUID().uuidString.prefix(4) + ".mp4")
        }
        try files.moveItem(at: temporary, to: url)
        return url
    }
}

private struct Playback: NSViewRepresentable {
    let player: AVPlayer

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        view.layer = AVPlayerLayer(player: player)
        view.wantsLayer = true
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        (view.layer as? AVPlayerLayer)?.player = player
    }
}

private struct MovieDesk: View {
    @ObservedObject var studio: MovieStudio
    private let accent = Color(red: 0.36, green: 0.84, blue: 1)

    var body: some View {
        VStack(spacing: 16) {
            HStack {
                Label(studio.title, systemImage: "film").font(.headline)
                Spacer()
                if case .exporting(let name) = studio.exportStatus {
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text("Exporting \(name)…").font(.caption).foregroundStyle(.secondary)
                        Button("Cancel") { studio.cancelExport() }
                    }
                } else if let url = studio.exported {
                    Button("Show \(url.lastPathComponent) in Finder") {
                        NSWorkspace.shared.activateFileViewerSelecting([url])
                    }
                }
            }.padding(.leading, 72).frame(height: 26)
            HStack(spacing: 18) {
                ZStack {
                    Color.black
                    if let player = studio.player {
                        Playback(player: player)
                    } else if let image = studio.preview {
                        Image(nsImage: image).resizable().scaledToFit()
                    }
                }.clipShape(RoundedRectangle(cornerRadius: 9))
                VStack(alignment: .leading, spacing: 0) {
                    Text("Inspector").font(.title3.bold()).padding(.bottom, 22)
                    ForEach(Adjustment.allCases, id: \.rawValue) { key in
                        let value = studio.state[key]
                        VStack(spacing: 11) {
                            HStack {
                                Text(key.rawValue.capitalized)
                                Spacer()
                                Text(value.formatted() + key.unit).foregroundStyle(accent).monospacedDigit()
                            }
                            GeometryReader { proxy in
                                let fraction = (value - key.range.lowerBound) / (key.range.upperBound - key.range.lowerBound)
                                Capsule().fill(.white.opacity(0.15))
                                Capsule().fill(accent).frame(width: proxy.size.width * fraction)
                                Circle().fill(.white).frame(width: 11, height: 11).offset(x: proxy.size.width * fraction - 5, y: -4)
                            }.frame(height: 3)
                        }.frame(height: 68)
                    }
                    Spacer(minLength: 0)
                }.padding(20).frame(width: 254)
                    .background(.white.opacity(0.045), in: RoundedRectangle(cornerRadius: 10))
            }
            TimelineView(.animation(minimumInterval: 1.0 / 24, paused: studio.player == nil)) { _ in
                let seconds = studio.player?.currentTime().seconds ?? 0
                let position = studio.player == nil ? studio.state.position : studio.state.start + (seconds.isFinite ? seconds : 0)
                timeline(position: position)
            }
        }.padding(24).foregroundStyle(.white)
            .background(Color(red: 0.075, green: 0.081, blue: 0.095)).ignoresSafeArea()
    }

    private func timeline(position: Double) -> some View {
        VStack(spacing: 16) {
            HStack {
                Label("Sequence", systemImage: "timeline.selection").fontWeight(.semibold)
                Spacer()
                Text(String(format: "%.2f s  /  %.2f s", position, studio.duration))
                    .font(.system(.body, design: .monospaced)).foregroundStyle(accent)
            }
            GeometryReader { proxy in
                let cut = proxy.size.width * studio.state.start / studio.duration
                let head = proxy.size.width * position / studio.duration
                ZStack(alignment: .topLeading) {
                    if let strip = studio.strip {
                        Image(nsImage: strip).resizable().frame(width: proxy.size.width, height: 66)
                    }
                    Rectangle().strokeBorder(accent, lineWidth: 2).frame(height: 66)
                    HStack {
                        Image(systemName: "waveform")
                        Text(studio.title)
                        Spacer()
                        Text(studio.state.volume.formatted() + " dB")
                    }.padding(.horizontal, 10).frame(height: 29)
                        .background(.teal.opacity(0.48)).offset(y: 70)
                    Rectangle().fill(.black.opacity(0.84)).frame(width: cut)
                    Rectangle().fill(.white).frame(width: 2).offset(x: head)
                    Image(systemName: "arrowtriangle.down.fill").offset(x: head - 6, y: -8)
                }
            }.frame(height: 100)
        }
    }
}
