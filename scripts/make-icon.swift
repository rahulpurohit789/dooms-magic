// Draws the app's symbol into every image the project needs: swift scripts/make-icon.swift
// It writes DoomsMagic.icns, Windows/DoomsMagic.ico, docs/logo.png and docs/symbol.svg. The lines match RuneMark in Motion.swift.
import AppKit

/// The symbol's lines in a unit square, y down: a hexagon, a spine, two crossed arms, and an arrow or a hook at every corner.
/// Small pictures leave out what is inside the hexagon, which would run together.
func lines(small: Bool) -> [[CGPoint]] {
    func at(_ x: Double, _ y: Double) -> CGPoint { CGPoint(x: 0.5 + x, y: 0.5 + y) }
    let w = 0.2425, h = 0.14
    var all = [[at(0, -0.28), at(w, -h), at(w, h), at(0, 0.28), at(-w, h), at(-w, -h), at(0, -0.28)]]
    if !small {
        all.append([at(0, -0.42), at(0, 0.42)])
        for s in [1.0, -1.0] {
            all.append([at(0, -0.13), at(s * w, h)])
            all.append([at(0, 0.13), at(s * w, -h)])
        }
    }
    for v in [1.0, -1.0] {
        if small { all.append([at(0, v * 0.28), at(0, v * 0.42)]) }
        all.append([at(-0.15, v * 0.335), at(0, v * 0.44), at(0.15, v * 0.335)])
        for s in [1.0, -1.0] { all.append([at(s * w, v * h), at(s * 0.37, v * 0.214), at(s * 0.455, v * 0.075)]) }
    }
    return all
}

func path(small: Bool, in r: CGRect) -> CGPath {
    let path = CGMutablePath()
    for line in lines(small: small) {
        path.addLines(between: line.map { CGPoint(x: r.minX + $0.x * r.width, y: r.maxY - $0.y * r.height) })
        if line.first == line.last { path.closeSubpath() }
    }
    return path
}

func color(_ hex: UInt32, _ alpha: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat(hex >> 16 & 255) / 255, green: CGFloat(hex >> 8 & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: alpha)
}

func gradient(_ stops: [(UInt32, CGFloat)]) -> CGGradient {
    CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: stops.map { color($0.0) } as CFArray, locations: stops.map(\.1))!
}

/// `margin` leaves the room a Mac icon keeps around its plate. Windows icons fill their square.
func icon(_ pixels: Int, margin: CGFloat) -> CGImage {
    let c = CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0,
                      space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    let s = CGFloat(pixels), small = pixels <= 40
    let plate = CGRect(x: 0, y: 0, width: s, height: s).insetBy(dx: s * margin, dy: s * margin)
    let shape = CGPath(roundedRect: plate, cornerWidth: plate.width * 0.225, cornerHeight: plate.width * 0.225, transform: nil)
    if margin > 0 {
        c.saveGState()
        c.setShadow(offset: CGSize(width: 0, height: -s * 0.012), blur: s * 0.025, color: color(0x000000, 0.45))
        c.addPath(shape); c.setFillColor(color(0x0A0F18)); c.fillPath()
        c.restoreGState()
    }
    c.saveGState()
    c.addPath(shape); c.clip()
    // Night-blue steel, lit from above, with a copper glow low on the right.
    c.drawLinearGradient(gradient([(0x2B4468, 0), (0x13213A, 0.55), (0x080D17, 1)]),
                         start: CGPoint(x: plate.midX, y: plate.maxY), end: CGPoint(x: plate.midX, y: plate.minY), options: [])
    let glow = CGGradient(colorsSpace: nil, colors: [color(0xC9764A, 0.55), color(0xC9764A, 0)] as CFArray, locations: [0, 1])!
    let low = CGPoint(x: plate.maxX - plate.width * 0.08, y: plate.minY + plate.height * 0.06)
    c.drawRadialGradient(glow, startCenter: low, startRadius: 0, endCenter: low, endRadius: plate.width * 0.75, options: [])
    c.restoreGState()

    let box = plate.insetBy(dx: plate.width * (small ? 0.05 : 0.085), dy: plate.width * (small ? 0.05 : 0.085))
    let width = box.width * (small ? 0.08 : 0.042)
    let stroke = path(small: small, in: box).copy(strokingWithWidth: width, lineCap: .butt, lineJoin: .miter, miterLimit: 8)
    // Raised metal: a shadow below, the steel itself, then a bright upper edge.
    c.saveGState()
    c.setShadow(offset: CGSize(width: 0, height: -box.width * 0.014), blur: box.width * 0.03, color: color(0x000000, 0.9))
    c.addPath(stroke); c.setFillColor(color(0xB9C4D2)); c.fillPath()
    c.restoreGState()
    c.saveGState()
    c.addPath(stroke); c.clip()
    c.drawLinearGradient(gradient([(0xF7FAFF, 0), (0xAEBBCB, 0.45), (0xD7DEE8, 0.62), (0xE0A07A, 1)]),
                         start: CGPoint(x: box.minX + box.width * 0.25, y: box.maxY), end: CGPoint(x: box.maxX - box.width * 0.1, y: box.minY), options: [])
    c.restoreGState()
    if !small {
        c.saveGState()
        c.addPath(shape); c.addPath(CGPath(roundedRect: plate.insetBy(dx: s * 0.004, dy: s * 0.004), cornerWidth: plate.width * 0.221, cornerHeight: plate.width * 0.221, transform: nil))
        c.setFillColor(color(0xFFFFFF, 0.18)); c.fillPath(using: .evenOdd)
        c.restoreGState()
    }
    return c.makeImage()!
}

func png(_ image: CGImage) -> Data { NSBitmapImageRep(cgImage: image).representation(using: .png, properties: [:])! }

let root = URL(fileURLWithPath: CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : FileManager.default.currentDirectoryPath)
let docs = root.appendingPathComponent("docs")
try FileManager.default.createDirectory(at: docs, withIntermediateDirectories: true)

let set = FileManager.default.temporaryDirectory.appendingPathComponent("DoomsMagic-\(UUID().uuidString).iconset")
try FileManager.default.createDirectory(at: set, withIntermediateDirectories: true)
for size in [16, 32, 128, 256, 512] {
    try png(icon(size, margin: 0.098)).write(to: set.appendingPathComponent("icon_\(size)x\(size).png"))
    try png(icon(size * 2, margin: 0.098)).write(to: set.appendingPathComponent("icon_\(size)x\(size)@2x.png"))
}
let tool = Process()
tool.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
tool.arguments = ["-c", "icns", set.path, "-o", root.appendingPathComponent("DoomsMagic.icns").path]
try tool.run(); tool.waitUntilExit()
try FileManager.default.removeItem(at: set)
guard tool.terminationStatus == 0 else { fatalError("iconutil failed") }

// An .ico is a small directory followed by one PNG for each size.
let sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256], pictures = sizes.map { png(icon($0, margin: 0)) }
var ico = Data()
func add<T: FixedWidthInteger>(_ value: T) { withUnsafeBytes(of: value.littleEndian) { ico.append(contentsOf: $0) } }
add(UInt16(0)); add(UInt16(1)); add(UInt16(sizes.count))
var offset = 6 + 16 * sizes.count
for (size, picture) in zip(sizes, pictures) {
    ico.append(UInt8(size % 256)); ico.append(UInt8(size % 256)); ico.append(0); ico.append(0)
    add(UInt16(1)); add(UInt16(32)); add(UInt32(picture.count)); add(UInt32(offset))
    offset += picture.count
}
pictures.forEach { ico.append($0) }
try ico.write(to: root.appendingPathComponent("Windows/DoomsMagic.ico"))

try png(icon(512, margin: 0.098)).write(to: docs.appendingPathComponent("logo.png"))
let d = lines(small: false).map { line in
    let closed = line.first == line.last
    return "M" + (closed ? line.dropLast() : line[...]).map { String(format: "%.1f %.1f", $0.x * 512, $0.y * 512) }.joined(separator: "L") + (closed ? "Z" : "")
}.joined()
try """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" role="img" aria-label="Doom's Magic">
  <path d="\(d)" fill="none" stroke="currentColor" stroke-width="24" stroke-miterlimit="8"/>
</svg>

""".write(to: docs.appendingPathComponent("symbol.svg"), atomically: true, encoding: .utf8)
