import AppKit

/// Places in a picture as Claude models give them best: whole pixels of the very picture they see. Asked for fractions,
/// they still answer in pixels, written as if every picture were 1000 wide, and the click lands beside its target.
/// The picture has to be small enough that the provider does not shrink it, or its pixels would be others.
struct PicturePixels: Equatable, Sendable {
    let width: Int
    let height: Int

    /// The provider counts a picture in tiles of 28 pixels and shrinks one with more tiles, or a longer side, than these.
    static let tile = 28
    static let longest = 1568
    static let tiles = 1568

    static func fits(_ width: Int, _ height: Int) -> Bool {
        let across = (width + tile - 1) / tile, down = (height + tile - 1) / tile
        return across * tile <= longest && down * tile <= longest && across * down <= tiles
    }

    /// The largest size of the same shape that is not shrunk.
    static func fitted(_ width: Int, _ height: Int) -> PicturePixels {
        guard width > 0, height > 0, !fits(width, height) else { return PicturePixels(width: width, height: height) }
        let long = max(width, height)
        func size(_ side: Int) -> PicturePixels {
            let scale = Double(side) / Double(long)
            return PicturePixels(width: max(1, Int((Double(width) * scale).rounded())), height: max(1, Int((Double(height) * scale).rounded())))
        }
        var (low, high) = (1, long)
        while low < high {
            let middle = (low + high + 1) / 2
            let tried = size(middle)
            if fits(tried.width, tried.height) { low = middle } else { high = middle - 1 }
        }
        return size(low)
    }

    init(width: Int, height: Int) {
        self.width = width
        self.height = height
    }

    /// The size of an encoded picture, read from its header.
    init?(jpeg: Data) {
        guard let source = CGImageSourceCreateWithData(jpeg as CFData, nil),
              let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = info[kCGImagePropertyPixelWidth] as? Int, let height = info[kCGImagePropertyPixelHeight] as? Int,
              width > 0, height > 0 else { return nil }
        self.init(width: width, height: height)
    }

    /// The picture, made smaller when the provider would do so itself.
    static func fitting(_ jpeg: Data) -> Data {
        guard let now = PicturePixels(jpeg: jpeg), !fits(now.width, now.height) else { return jpeg }
        let size = fitted(now.width, now.height)
        guard let source = CGImageSourceCreateWithData(jpeg as CFData, nil), let image = CGImageSourceCreateImageAtIndex(source, 0, nil),
              let canvas = CGContext(data: nil, width: size.width, height: size.height, bitsPerComponent: 8, bytesPerRow: 0,
                                     space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return jpeg }
        canvas.interpolationQuality = .high
        canvas.draw(image, in: CGRect(x: 0, y: 0, width: size.width, height: size.height))
        return canvas.makeImage().flatMap {
            NSBitmapImageRep(cgImage: $0).representation(using: .jpeg, properties: [.compressionFactor: 0.82])
        } ?? jpeg
    }

    /// An action with its place in pixels, as the model is told about it.
    func pixels(_ action: Action) -> Action {
        var told = action
        told.x = action.x.map { ($0 * Double(width)).rounded() }
        told.y = action.y.map { ($0 * Double(height)).rounded() }
        told.width = action.width.map { ($0 * Double(width)).rounded() }
        told.height = action.height.map { ($0 * Double(height)).rounded() }
        return told
    }

    /// An action as the model gave it, with its place in fractions. A reply all in fractions is taken as that. A place
    /// outside the picture stays outside, so the check that follows turns it down.
    func fractions(_ action: Action) -> Action {
        let given = [action.x, action.y, action.width, action.height].compactMap { $0 }
        guard given.contains(where: { $0 > 1 }) else { return action }
        var read = action
        read.x = action.x.map { $0 / Double(width) }
        read.y = action.y.map { $0 / Double(height) }
        read.width = action.width.map { $0 / Double(width) }
        read.height = action.height.map { $0 / Double(height) }
        // A box drawn to the very edge can end a pixel past it.
        if let x = read.x, let wide = read.width, x + wide > 1, x + wide < 1.01 { read.width = 1 - x }
        if let y = read.y, let high = read.height, y + high > 1, y + high < 1.01 { read.height = 1 - y }
        return read
    }

    /// Numbers for the model: pixels of its picture, or fractions where a provider is asked for those.
    static func text(_ values: [Double], in pixels: PicturePixels?) -> String {
        values.enumerated().map { index, value in
            guard let pixels else { return String(format: "%.3f", value) }
            return String(Int((value * Double(index % 2 == 0 ? pixels.width : pixels.height)).rounded()))
        }.joined(separator: ",")
    }
}
