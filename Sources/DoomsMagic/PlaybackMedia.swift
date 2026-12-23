import AppKit
import AVFoundation
import CoreGraphics
import Foundation
import ImageIO

@MainActor
final class LocalMediaVault {
    private(set) var authorizedRoots: [URL] = []
    private(set) var authorizedFiles: Set<URL> = []

    static let supportedVideoExtensions: Set<String> = ["mp4", "mov", "m4v", "mkv", "webm"]
    static let supportedAudioExtensions: Set<String> = ["mp3", "m4a", "wav", "aac", "aiff", "flac"]
    static let supportedImageExtensions: Set<String> = ["png", "jpg", "jpeg", "heic", "webp", "tiff"]

    @discardableResult
    func authorize(url: URL) throws -> URL {
        let canonical = canonicalize(url)
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: canonical.path, isDirectory: &isDirectory) else {
            throw UserIssue("Selected local media path does not exist: \(canonical.lastPathComponent)")
        }
        guard FileManager.default.isReadableFile(atPath: canonical.path) else {
            throw UserIssue("Access denied reading \(canonical.lastPathComponent). Grant read permission and retry.")
        }
        if isDirectory.boolValue {
            if !authorizedRoots.contains(canonical) {
                authorizedRoots.append(canonical)
            }
        } else {
            authorizedFiles.insert(canonical)
        }
        return canonical
    }

    func revoke(url: URL) {
        let canonical = canonicalize(url)
        authorizedRoots.removeAll { $0 == canonical }
        authorizedFiles.remove(canonical)
    }

    func clearAuthorizations() {
        authorizedRoots.removeAll()
        authorizedFiles.removeAll()
    }

    func isAuthorized(_ url: URL) -> Bool {
        let canonical = canonicalize(url)
        if authorizedFiles.contains(canonical) { return true }
        for root in authorizedRoots {
            if canonical == root { return true }
            let rootPrefix = root.path.hasSuffix("/") ? root.path : root.path + "/"
            if canonical.path.hasPrefix(rootPrefix) { return true }
        }
        return false
    }

    func resolveAuthorized(_ pathOrURL: String) throws -> URL {
        let trimmed = pathOrURL.trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "\"'“”"))
        guard !trimmed.isEmpty else {
            throw UserIssue("Specify an explicit local media file or folder path.")
        }
        let expanded = (trimmed as NSString).expandingTildeInPath
        let url = URL(fileURLWithPath: expanded)
        let canonical = canonicalize(url)
        guard isAuthorized(canonical) else {
            throw UserIssue("Access denied: '\(canonical.lastPathComponent)' is outside explicitly selected local media.")
        }
        guard FileManager.default.fileExists(atPath: canonical.path) else {
            throw UserIssue("Local media file not found: \(canonical.lastPathComponent)")
        }
        guard FileManager.default.isReadableFile(atPath: canonical.path) else {
            throw UserIssue("Access denied reading \(canonical.lastPathComponent). Check macOS file permissions.")
        }
        return canonical
    }

    func discover(matching query: String? = nil, in explicitRoot: URL? = nil) async throws -> [LocalMediaItem] {
        try Task.checkCancellation()
        let searchRoots: [URL]
        if let explicitRoot {
            let resolved = try resolveAuthorized(explicitRoot.path)
            searchRoots = [resolved]
        } else {
            guard !authorizedRoots.isEmpty || !authorizedFiles.isEmpty else {
                throw UserIssue("No local media folder or file is selected. Select a local folder or file first.")
            }
            searchRoots = authorizedRoots
        }

        let needle = query?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var candidateURLs: [URL] = []

        for root in searchRoots {
            try Task.checkCancellation()
            var isDir: ObjCBool = false
            guard FileManager.default.fileExists(atPath: root.path, isDirectory: &isDir) else { continue }
            if !isDir.boolValue {
                candidateURLs.append(root)
                continue
            }
            guard FileManager.default.isReadableFile(atPath: root.path) else {
                throw UserIssue("Access denied reading folder '\(root.lastPathComponent)'.")
            }
            guard let enumerator = FileManager.default.enumerator(
                at: root,
                includingPropertiesForKeys: [.isRegularFileKey, .isSymbolicLinkKey],
                options: [.skipsHiddenFiles]
            ) else {
                throw UserIssue("Could not enumerate folder '\(root.lastPathComponent)'.")
            }
            let discovered = enumerator.allObjects.compactMap { $0 as? URL }
            for fileURL in discovered {
                try Task.checkCancellation()
                let canonical = canonicalize(fileURL)
                guard isAuthorized(canonical) else { continue }
                var childDir: ObjCBool = false
                if FileManager.default.fileExists(atPath: canonical.path, isDirectory: &childDir), !childDir.boolValue {
                    candidateURLs.append(canonical)
                }
            }
        }

        if explicitRoot == nil {
            for file in authorizedFiles where !candidateURLs.contains(file) {
                candidateURLs.append(file)
            }
        }

        var items: [LocalMediaItem] = []
        let uniqueURLs = Array(Set(candidateURLs)).sorted { $0.path < $1.path }
        for fileURL in uniqueURLs {
            try Task.checkCancellation()
            guard Self.mediaKind(for: fileURL) != nil else { continue }
            if let needle, !needle.isEmpty,
               !fileURL.lastPathComponent.lowercased().contains(needle) {
                continue
            }
            if let item = try? await inspect(url: fileURL) {
                items.append(item)
            }
        }
        return items
    }

    func inspect(url: URL) async throws -> LocalMediaItem {
        try Task.checkCancellation()
        let canonical = try resolveAuthorized(url.path)
        guard let kind = Self.mediaKind(for: canonical) else {
            throw UserIssue("Unsupported media format: \(canonical.lastPathComponent)")
        }
        let attributes = try FileManager.default.attributesOfItem(atPath: canonical.path)
        let size = (attributes[.size] as? NSNumber)?.int64Value ?? 0

        switch kind {
        case .image:
            let resolution = imageResolution(for: canonical)
            return LocalMediaItem(
                url: canonical,
                fileName: canonical.lastPathComponent,
                kind: .image,
                fileSizeBytes: size,
                durationSeconds: 0,
                hasVideoTrack: false,
                hasAudioTrack: false,
                resolution: resolution
            )
        case .video, .audio:
            let asset = AVURLAsset(url: canonical)
            let durationTime = try await asset.load(.duration)
            let duration = durationTime.seconds.isFinite ? max(0, durationTime.seconds) : 0
            let videoTracks = try await asset.loadTracks(withMediaType: .video)
            let audioTracks = try await asset.loadTracks(withMediaType: .audio)
            var resolution: MediaResolution?
            if let track = videoTracks.first {
                let natural = try await track.load(.naturalSize)
                let transform = try await track.load(.preferredTransform)
                let transformed = natural.applying(transform)
                resolution = MediaResolution(
                    width: Int(abs(transformed.width).rounded()),
                    height: Int(abs(transformed.height).rounded())
                )
            }
            return LocalMediaItem(
                url: canonical,
                fileName: canonical.lastPathComponent,
                kind: videoTracks.isEmpty ? .audio : .video,
                fileSizeBytes: size,
                durationSeconds: duration,
                hasVideoTrack: !videoTracks.isEmpty,
                hasAudioTrack: !audioTracks.isEmpty,
                resolution: resolution
            )
        }
    }

    func extractFrames(
        from url: URL,
        interval: ClosedRange<Double>? = nil,
        sampleCount: Int = 6,
        includePNG: Bool = false
    ) async throws -> [ExtractedFrame] {
        try Task.checkCancellation()
        let item = try await inspect(url: url)
        guard item.hasVideoTrack, item.durationSeconds > 0 else {
            throw UserIssue("Selected file '\(item.fileName)' has no playable video track.")
        }
        let clampedCount = min(max(sampleCount, 1), 60)
        let start = max(0, interval?.lowerBound ?? 0)
        let end = min(item.durationSeconds, interval?.upperBound ?? item.durationSeconds)
        guard end >= start else {
            throw UserIssue("Invalid video interval: end time must be at or after start time.")
        }

        let timestamps: [Double]
        if clampedCount == 1 || end == start {
            timestamps = [min(start, max(0, item.durationSeconds - 0.05))]
        } else {
            let safeEnd = min(end, max(start, item.durationSeconds - 0.05))
            let step = (safeEnd - start) / Double(clampedCount - 1)
            timestamps = (0..<clampedCount).map { start + Double($0) * step }
        }

        let asset = AVURLAsset(url: item.url)
        let generator = AVAssetImageGenerator(asset: asset)
        generator.appliesPreferredTrackTransform = true
        generator.maximumSize = CGSize(width: 640, height: 360)
        generator.requestedTimeToleranceBefore = CMTime(seconds: 0.15, preferredTimescale: 600)
        generator.requestedTimeToleranceAfter = CMTime(seconds: 0.15, preferredTimescale: 600)

        var frames: [ExtractedFrame] = []
        for seconds in timestamps {
            try Task.checkCancellation()
            let cmTime = CMTime(seconds: seconds, preferredTimescale: 600)
            let cgImage: CGImage
            do {
                let result = try await generator.image(at: cmTime)
                cgImage = result.image
            } catch {
                if Task.isCancelled { throw CancellationError() }
                throw UserIssue("Could not decode frame at \(String(format: "%.2f", seconds))s in \(item.fileName).")
            }
            let stats = Self.fingerprint(cgImage)
            let png = includePNG ? Self.encodePNG(cgImage) : nil
            frames.append(ExtractedFrame(
                timestampSeconds: seconds,
                width: cgImage.width,
                height: cgImage.height,
                averageLuminance: stats.averageLuminance,
                fingerprint: stats.hash,
                pngData: png
            ))
        }
        return frames
    }

    nonisolated static func renderAnnotatedFrame(
        basePNG: Data?,
        width: Int = 640,
        height: Int = 360,
        markings: [FieldMarking]
    ) -> Data? {
        let targetWidth = max(width, 160)
        let targetHeight = max(height, 90)
        guard let context = CGContext(
            data: nil,
            width: targetWidth,
            height: targetHeight,
            bitsPerComponent: 8,
            bytesPerRow: 0,
            space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
        ) else { return nil }

        let rect = CGRect(x: 0, y: 0, width: targetWidth, height: targetHeight)
        if let basePNG,
           let source = CGImageSourceCreateWithData(basePNG as CFData, nil),
           let image = CGImageSourceCreateImageAtIndex(source, 0, nil) {
            context.draw(image, in: rect)
        } else {
            context.setFillColor(CGColor(red: 0.08, green: 0.14, blue: 0.10, alpha: 1))
            context.fill(rect)
        }

        let w = CGFloat(targetWidth)
        let h = CGFloat(targetHeight)

        for marking in markings {
            switch marking.kind {
            case .circle(let center, let radius):
                let cx = CGFloat(center.x) * w
                let cy = (1.0 - CGFloat(center.y)) * h
                let r = max(8, CGFloat(radius) * min(w, h))
                context.setStrokeColor(CGColor(red: 1.0, green: 0.85, blue: 0.15, alpha: 0.95))
                context.setLineWidth(3)
                context.strokeEllipse(in: CGRect(x: cx - r, y: cy - r, width: r * 2, height: r * 2))

            case .arrow(let from, let to):
                let p1 = CGPoint(x: CGFloat(from.x) * w, y: (1.0 - CGFloat(from.y)) * h)
                let p2 = CGPoint(x: CGFloat(to.x) * w, y: (1.0 - CGFloat(to.y)) * h)
                context.setStrokeColor(CGColor(red: 0.25, green: 0.85, blue: 1.0, alpha: 0.95))
                context.setLineWidth(3)
                context.move(to: p1)
                context.addLine(to: p2)
                context.strokePath()

            case .text(let content, _, let position, let fontSize):
                let px = CGFloat(position.x) * w
                let py = (1.0 - CGFloat(position.y)) * h
                let boxWidth = min(w * 0.85, max(120, CGFloat(content.count) * CGFloat(fontSize) * 0.55))
                let boxHeight = max(24, CGFloat(fontSize) * 1.6)
                let box = CGRect(
                    x: min(max(8, px - boxWidth / 2), w - boxWidth - 8),
                    y: min(max(8, py - boxHeight / 2), h - boxHeight - 8),
                    width: boxWidth,
                    height: boxHeight
                )
                context.setFillColor(CGColor(red: 0, green: 0, blue: 0, alpha: 0.72))
                context.fill(box)
                context.setStrokeColor(CGColor(red: 1, green: 1, blue: 1, alpha: 0.85))
                context.setLineWidth(1.5)
                context.stroke(box)
            }
        }

        guard let output = context.makeImage() else { return nil }
        return encodePNG(output)
    }

    static func mediaKind(for url: URL) -> LocalMediaKind? {
        let ext = url.pathExtension.lowercased()
        if supportedVideoExtensions.contains(ext) { return .video }
        if supportedAudioExtensions.contains(ext) { return .audio }
        if supportedImageExtensions.contains(ext) { return .image }
        return nil
    }

    private func canonicalize(_ url: URL) -> URL {
        url.standardizedFileURL.resolvingSymlinksInPath()
    }

    private func imageResolution(for url: URL) -> MediaResolution? {
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = props[kCGImagePropertyPixelWidth] as? Int,
              let height = props[kCGImagePropertyPixelHeight] as? Int else {
            return nil
        }
        return MediaResolution(width: width, height: height)
    }

    private static func fingerprint(_ image: CGImage) -> (hash: UInt64, averageLuminance: Double) {
        var pixels = [UInt8](repeating: 0, count: 64)
        pixels.withUnsafeMutableBytes { buffer in
            if let ctx = CGContext(
                data: buffer.baseAddress,
                width: 8,
                height: 8,
                bitsPerComponent: 8,
                bytesPerRow: 8,
                space: CGColorSpaceCreateDeviceGray(),
                bitmapInfo: 0
            ) {
                ctx.interpolationQuality = .medium
                ctx.draw(image, in: CGRect(x: 0, y: 0, width: 8, height: 8))
            }
        }
        let sum = pixels.reduce(0) { $0 + Int($1) }
        let avg = Double(sum) / 64.0
        var hash: UInt64 = 0
        for (idx, value) in pixels.enumerated() where Double(value) >= avg {
            hash |= (1 << UInt64(idx))
        }
        return (hash, avg / 255.0)
    }

    nonisolated private static func encodePNG(_ image: CGImage) -> Data? {
        NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:])
    }
}

struct DefaultLocalFrameAnalyzer: FrameAnalyzer {
    let sidecarObservations: [FrameObservation]

    init(sidecarObservations: [FrameObservation] = []) {
        self.sidecarObservations = sidecarObservations
    }

    func describe(frame: ExtractedFrame, media: LocalMediaItem) async throws -> FrameObservation {
        try Task.checkCancellation()
        if let nearest = sidecarObservations.min(by: {
            abs($0.timestampSeconds - frame.timestampSeconds) < abs($1.timestampSeconds - frame.timestampSeconds)
        }), abs(nearest.timestampSeconds - frame.timestampSeconds) <= 1.5 {
            return FrameObservation(
                timestampSeconds: frame.timestampSeconds,
                subjects: nearest.subjects,
                setting: nearest.setting,
                tags: nearest.tags,
                summary: nearest.summary
            )
        }
        let lighting = frame.averageLuminance > 0.55 ? "bright" : (frame.averageLuminance < 0.25 ? "dark" : "midtone")
        return FrameObservation(
            timestampSeconds: frame.timestampSeconds,
            subjects: [],
            setting: lighting,
            tags: [lighting, media.kind.rawValue],
            summary: "Sampled frame at \(String(format: "%.2f", frame.timestampSeconds))s (\(lighting), \(frame.width)x\(frame.height))"
        )
    }
}

@MainActor
final class LocalAVMediaPlayer: MediaPlayerBridge {
    private let vault: LocalMediaVault
    private var player: AVPlayer?
    private var currentURL: URL?
    private var state: PlaybackTrackState
    private var playlists: [String: [URL]] = [:]

    var currentTargetID: String {
        currentURL?.path ?? state.playerName
    }

    /// The player's own rate, which drops to zero when it pauses or reaches the end.
    var isPlaying: Bool {
        (player?.rate ?? 0) > 0
    }

    init(vault: LocalMediaVault) {
        self.vault = vault
        self.state = PlaybackTrackState(
            playerName: "Local AVPlayer",
            playlistName: nil,
            trackTitle: "None",
            artist: nil,
            transport: .stopped,
            positionSeconds: 0,
            durationSeconds: 0,
            isMuted: false,
            hasAudioTrack: false,
            observedAt: Date()
        )
    }

    func registerPlaylist(name: String, urls: [URL]) throws {
        var authorized: [URL] = []
        for url in urls {
            authorized.append(try vault.resolveAuthorized(url.path))
        }
        guard !authorized.isEmpty else {
            throw UserIssue("Playlist '\(name)' must contain at least one selected media item.")
        }
        playlists[name.lowercased()] = authorized
    }

    func currentState() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        if let player {
            let seconds = player.currentTime().seconds
            if seconds.isFinite {
                state.positionSeconds = max(0, seconds)
            }
            state.isMuted = player.isMuted
            if player.rate > 0 {
                state.transport = .playing
            } else if state.transport == .playing {
                state.transport = .paused
            }
        }
        state.observedAt = Date()
        return state
    }

    func startPlaylist(_ name: String) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        let key = name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard let tracks = playlists[key], let first = tracks.first else {
            throw UserIssue("Playlist '\(name)' was not found in selected local media or connected player.")
        }
        var updated = try await openMedia(first)
        updated.playlistName = name
        player?.play()
        updated.transport = .playing
        updated.observedAt = Date()
        state = updated
        return updated
    }

    func openMedia(_ url: URL) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        let item = try await vault.inspect(url: url)
        let avPlayer = AVPlayer(url: item.url)
        player?.pause()
        player = avPlayer
        currentURL = item.url
        state = PlaybackTrackState(
            playerName: "Local AVPlayer",
            playlistName: state.playlistName,
            trackTitle: item.fileName,
            artist: nil,
            transport: .paused,
            positionSeconds: 0,
            durationSeconds: item.durationSeconds,
            isMuted: avPlayer.isMuted,
            hasAudioTrack: item.hasAudioTrack,
            observedAt: Date()
        )
        return state
    }

    func pause() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        guard let player else { throw UserIssue("No active media player session to pause.") }
        player.pause()
        state.transport = .paused
        let seconds = player.currentTime().seconds
        if seconds.isFinite { state.positionSeconds = max(0, seconds) }
        state.observedAt = Date()
        return state
    }

    func resume() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        guard let player else { throw UserIssue("No active media player session to resume.") }
        player.play()
        state.transport = .playing
        state.observedAt = Date()
        return state
    }

    func stop() async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        player?.pause()
        await player?.seek(to: .zero)
        state.transport = .stopped
        state.positionSeconds = 0
        state.observedAt = Date()
        return state
    }

    func setMuted(_ muted: Bool) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        guard let player else { throw UserIssue("No active media player session to mute or unmute.") }
        player.isMuted = muted
        state.isMuted = muted
        state.observedAt = Date()
        return state
    }

    func seek(to seconds: Double, pause shouldPause: Bool) async throws -> PlaybackTrackState {
        try Task.checkCancellation()
        guard let player else { throw UserIssue("Open a local media file before seeking.") }
        guard seconds >= 0, (state.durationSeconds == 0 || seconds <= state.durationSeconds) else {
            throw UserIssue("Seek target \(String(format: "%.2f", seconds))s is outside media duration.")
        }
        let target = CMTime(seconds: seconds, preferredTimescale: 600)
        await player.seek(to: target, toleranceBefore: .zero, toleranceAfter: .zero)
        try Task.checkCancellation()
        if shouldPause {
            player.pause()
            state.transport = .paused
        }
        state.positionSeconds = seconds
        state.observedAt = Date()
        return state
    }
}
