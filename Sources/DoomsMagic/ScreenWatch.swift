import Accelerate
import AppKit
import ScreenCaptureKit
import VideoToolbox

/// Watches the display while a request runs. A picture for the model is then ready at once, a change is known as soon as
/// it shows, and what came and went between two looks is not lost. Frames stay in memory, and only the newest and a few
/// small older ones are kept. Nothing is recorded, and the stream ends with the request.
final class ScreenWatch: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    static let shared = ScreenWatch()

    struct Key: Equatable {
        let displayID: CGDirectDisplayID
        let bounds: CGRect
    }

    /// A screen that held still for a while and then changed again.
    struct Rest {
        let pixels: [UInt8]
        let picture: CGImage
        let at: ContinuousClock.Instant
        /// The app in front for as long as the screen held still, or nil when that changed.
        let front: pid_t?
    }

    static let framesPerSecond: Int32 = 20
    /// How long a screen holds still before it counts as one the person could have read.
    static let restTime: Duration = .milliseconds(400)
    /// A stream that has said nothing for this long is not trusted to still show the screen.
    static let silence: Duration = .milliseconds(700)
    private static let restsKept = 6

    private let lock = NSLock()
    private let queue = DispatchQueue(label: "doomsmagic.screen-watch", qos: .userInitiated)
    private var users = 0
    private var key: Key?
    private var stream: SCStream?
    /// Counts starts and stops, so one that finishes late does nothing.
    private var turn = 0
    private var frame: CVPixelBuffer?
    private var pixels: [UInt8] = []
    private var heardAt = ContinuousClock.now
    private var movedAt = ContinuousClock.now
    private var front: pid_t?
    private var rests: [Rest] = []

    /// Starts the stream, or shares the one that runs. Every call needs an `end`. A stream that cannot start changes
    /// nothing: pictures are then taken one at a time.
    func begin(_ key: Key, filter: @escaping @Sendable () async throws -> SCContentFilter, configuration: SCStreamConfiguration) {
        let mine: Int? = lock.withLock {
            users += 1
            guard self.key != key || stream == nil && users == 1 else { return nil }
            clear()
            self.key = key
            turn += 1
            return turn
        }
        guard let mine else { return }
        configuration.minimumFrameInterval = CMTime(value: 1, timescale: Self.framesPerSecond)
        configuration.queueDepth = 5
        configuration.pixelFormat = kCVPixelFormatType_32BGRA
        Task { [self] in
            guard let filter = try? await filter() else { return }
            let new = SCStream(filter: filter, configuration: configuration, delegate: self)
            guard (try? new.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)) != nil else { return }
            // Known before it starts, so its first frame is taken.
            guard lock.withLock({ turn == mine ? { stream = new; return true }() : false }) else { return }
            do { try await new.startCapture() } catch {
                lock.withLock { if stream === new { clear() } }
                return
            }
            // The request ended while the stream was starting.
            if lock.withLock({ stream !== new }) { try? await new.stopCapture() }
        }
    }

    func end() {
        lock.withLock {
            users = max(0, users - 1)
            guard users == 0 else { return }
            turn += 1
            key = nil
            clear()
        }
    }

    /// Lets go of the stream and everything it showed. Called with the lock held.
    private func clear() {
        if let old = stream { Task { try? await old.stopCapture() } }
        stream = nil
        frame = nil
        pixels = []
        rests = []
    }

    // MARK: Frames

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        let now = ContinuousClock.now
        guard type == .screen,
              let info = (CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]])?.first,
              let raw = info[.status] as? Int, let status = SCFrameStatus(rawValue: raw) else { return }
        guard status == .complete, let buffer = CMSampleBufferGetImageBuffer(sample) else {
            if status == .idle { lock.withLock { if self.stream === stream { heardAt = now } } }
            return
        }
        guard let small = Thumbnail.of(buffer) else { return }
        let nowFront = Self.frontApp()
        let (previous, old, rested, wasFront): (CVPixelBuffer?, [UInt8], Bool, pid_t?) = lock.withLock {
            guard self.stream === stream else { return (nil, [], false, nil) }
            let moved = !ReadyContext.sameScreen(pixels, small)
            let result = (frame, pixels, moved && frame != nil && now - movedAt >= Self.restTime, front)
            frame = buffer
            pixels = small
            heardAt = now
            if moved { movedAt = now }
            front = nowFront
            return result
        }
        // The screen before this change had held still, so it is kept in case it is gone by the next look.
        if rested, let previous, let picture = Self.image(of: previous).flatMap(Self.smaller) {
            lock.withLock {
                guard self.stream === stream else { return }
                // Another app that was in front meanwhile is the person's own business.
                rests.append(Rest(pixels: old, picture: picture, at: now, front: wasFront == nowFront ? wasFront : nil))
                if rests.count > Self.restsKept { rests.removeFirst() }
            }
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        lock.withLock {
            guard self.stream === stream else { return }
            self.stream = nil
            clear()
        }
    }

    // MARK: Looking

    /// The newest frame, or nil when no stream shows this display right now.
    private func newest(_ key: Key) -> (frame: CVPixelBuffer, pixels: [UInt8])? {
        lock.withLock {
            guard self.key == key, let frame, ContinuousClock.now - heardAt < Self.silence else { return nil }
            return (frame, pixels)
        }
    }

    func picture(_ key: Key) -> (image: CGImage, pixels: [UInt8])? {
        guard let newest = newest(key), let image = Self.image(of: newest.frame) else { return nil }
        return (image, newest.pixels)
    }

    func thumbnail(_ key: Key) -> [UInt8]? { newest(key)?.pixels }

    /// How long the screen has held still, or nil without a stream.
    func stillFor(_ key: Key) -> Duration? {
        guard newest(key) != nil else { return nil }
        return lock.withLock { ContinuousClock.now - movedAt }
    }

    private static func frontApp() -> pid_t? { NSWorkspace.shared.frontmostApplication?.processIdentifier }

    /// The last thing that showed between two looks and is on neither, such as a message that faded. Only what showed while
    /// the app that is in front now was in front counts.
    func passing(_ key: Key, from before: [UInt8], since: ContinuousClock.Instant, to after: [UInt8], in view: ScreenView) -> CGImage? {
        let kept = lock.withLock { self.key == key ? rests : [] }
        guard let front = Self.frontApp() else { return nil }
        return kept.last { $0.at >= since && $0.front == front && Passing.shows($0.pixels, before: before, after: after, in: view.region) }?.picture
    }

    private static func image(of buffer: CVPixelBuffer) -> CGImage? {
        var image: CGImage?
        VTCreateCGImageFromCVPixelBuffer(buffer, options: nil, imageOut: &image)
        return image
    }

    /// A copy at most 800 across. It also lets go of the stream's own memory, of which there is little.
    private static func smaller(_ image: CGImage) -> CGImage? {
        let scale = min(1, 800 / CGFloat(max(image.width, image.height)))
        guard let context = CGContext(data: nil, width: Int(CGFloat(image.width) * scale), height: Int(CGFloat(image.height) * scale),
                                      bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(),
                                      bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return nil }
        context.interpolationQuality = .medium
        context.draw(image, in: CGRect(x: 0, y: 0, width: context.width, height: context.height))
        return context.makeImage()
    }
}

/// The 128 by 80 grayscale picture that comparisons read. Frames of the stream and single captures are shrunk the same
/// way, so one can be compared with the other.
enum Thumbnail {
    static let width = 128
    static let height = 80

    static func of(_ buffer: CVPixelBuffer) -> [UInt8]? {
        guard CVPixelBufferGetPixelFormatType(buffer) == kCVPixelFormatType_32BGRA,
              CVPixelBufferLockBaseAddress(buffer, .readOnly) == kCVReturnSuccess else { return nil }
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        guard let base = CVPixelBufferGetBaseAddress(buffer) else { return nil }
        return shrink(vImage_Buffer(data: base, height: vImagePixelCount(CVPixelBufferGetHeight(buffer)),
                                    width: vImagePixelCount(CVPixelBufferGetWidth(buffer)), rowBytes: CVPixelBufferGetBytesPerRow(buffer)))
    }

    static func of(_ image: CGImage) -> [UInt8]? {
        let row = image.width * 4
        var bytes = [UInt8](repeating: 0, count: row * image.height)
        return bytes.withUnsafeMutableBytes { raw in
            // The picture's own colour space, so its values are copied and not converted.
            guard let context = CGContext(data: raw.baseAddress, width: image.width, height: image.height, bitsPerComponent: 8, bytesPerRow: row,
                                          space: image.colorSpace.flatMap { $0.model == .rgb ? $0 : nil } ?? CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)
            else { return nil }
            context.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
            return shrink(vImage_Buffer(data: raw.baseAddress!, height: vImagePixelCount(image.height), width: vImagePixelCount(image.width), rowBytes: row))
        }
    }

    /// Blue, green, red, alpha to gray, and then down in size.
    private static func shrink(_ source: vImage_Buffer) -> [UInt8]? {
        var source = source
        let sourceRow = Int(source.width)
        guard source.width > 0, source.height > 0 else { return nil }
        var small = [UInt8](repeating: 0, count: width * height)
        let done = withUnsafeTemporaryAllocation(byteCount: sourceRow * Int(source.height), alignment: 16) { raw -> Bool in
            var gray = vImage_Buffer(data: raw.baseAddress!, height: source.height, width: source.width, rowBytes: sourceRow)
            let weights: [Int16] = [18, 183, 55, 0]
            guard vImageMatrixMultiply_ARGB8888ToPlanar8(&source, &gray, weights, 256, nil, 0, vImage_Flags(kvImageNoFlags)) == kvImageNoError
            else { return false }
            return small.withUnsafeMutableBytes { out in
                var target = vImage_Buffer(data: out.baseAddress!, height: vImagePixelCount(height), width: vImagePixelCount(width), rowBytes: width)
                return vImageScale_Planar8(&gray, &target, nil, vImage_Flags(kvImageNoFlags)) == kvImageNoError
            }
        }
        return done ? small : nil
    }
}

/// Comparisons of thumbnails within one part of the display.
enum Passing {
    /// The thumbnail's cells inside a region given in fractions of the display.
    static func cells(in region: CGRect) -> [Int] {
        let left = max(0, Int((region.minX * Double(Thumbnail.width)).rounded(.down)))
        let right = min(Thumbnail.width, Int((region.maxX * Double(Thumbnail.width)).rounded(.up)))
        let top = max(0, Int((region.minY * Double(Thumbnail.height)).rounded(.down)))
        let bottom = min(Thumbnail.height, Int((region.maxY * Double(Thumbnail.height)).rounded(.up)))
        guard left < right, top < bottom else { return [] }
        return (top..<bottom).flatMap { row in (left..<right).map { row * Thumbnail.width + $0 } }
    }

    private static func differs(_ a: UInt8, _ b: UInt8, by threshold: Int = 12) -> Bool { abs(Int(a) - Int(b)) > threshold }

    /// About the size of a short line in a small message box.
    static let smallest = 20

    /// Whether a screen showed something that is neither on the one before it nor on the one after.
    static func shows(_ middle: [UInt8], before: [UInt8], after: [UInt8], in region: CGRect) -> Bool {
        guard !middle.isEmpty, middle.count == before.count, middle.count == after.count, middle.count == Thumbnail.width * Thumbnail.height
        else { return false }
        return cells(in: region).lazy.filter { differs(middle[$0], before[$0]) && differs(middle[$0], after[$0]) }.prefix(smallest).count == smallest
    }

    /// How much of a region changed, from 0 to 1, and in how many cells.
    static func change(from before: [UInt8], to after: [UInt8], in region: CGRect) -> (share: Double, cells: Int) {
        guard !before.isEmpty, before.count == after.count, before.count == Thumbnail.width * Thumbnail.height else { return (0, 0) }
        let cells = cells(in: region)
        guard !cells.isEmpty else { return (0, 0) }
        let changed = cells.lazy.filter { differs(before[$0], after[$0]) }.count
        return (Double(changed) / Double(cells.count), changed)
    }
}

/// When a change on screen matters to a request in hand.
enum LiveRule {
    /// The model was shown a screen that is gone: a page that loaded, a window that opened.
    static let replacedShare = 0.15
    /// Asking again pays only early in the model's thinking. Later its reply is about to come anyway.
    static let askAgainWithin: Duration = .milliseconds(1500)
    /// Something else is now where a click would land.
    static let targetShare = 0.25
    static let targetRadius = 0.03
    /// The least change that ends a wait. A blinking caret is one or two cells.
    static let wakeCells = 5
    static let calm: Duration = .milliseconds(300)
    /// Long enough for two more frames to have come, had anything moved.
    static let twoFrames: Duration = .milliseconds(110)
    /// How often, and how long in all, one request may wait.
    static let waitsInARow = 40
    static let longestWait = 1800

    static func aroundTarget(_ step: Action) -> CGRect? {
        guard let x = step.x, let y = step.y else { return nil }
        // Wider than high in fractions of a wide display, so near enough a square on it.
        return CGRect(x: x - targetRadius, y: y - targetRadius * 1.5, width: targetRadius * 2, height: targetRadius * 3)
            .intersection(CGRect(x: 0, y: 0, width: 1, height: 1))
    }

    /// A thing that changes all the time, such as a progress bar, is looked at less and less often.
    static func pause(afterWakes wakes: Int) -> Duration {
        .milliseconds(wakes == 0 ? 0 : min(30_000, 500 << min(wakes, 6)))
    }
}
