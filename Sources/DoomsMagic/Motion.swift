import SwiftUI

// Rounded arrow with a short tail.
struct Pointer: Shape {
    func path(in rect: CGRect) -> Path {
        var path = Path()
        path.move(to: CGPoint(x: 0.05, y: 0.21))
        path.addQuadCurve(to: CGPoint(x: 0.22, y: 0.05), control: .zero)
        path.addLine(to: CGPoint(x: 0.9, y: 0.32))
        path.addCurve(to: CGPoint(x: 0.86, y: 0.6), control1: CGPoint(x: 1.04, y: 0.39), control2: CGPoint(x: 1, y: 0.54))
        path.addLine(to: CGPoint(x: 0.68, y: 0.65))
        path.addQuadCurve(to: CGPoint(x: 0.6, y: 0.86), control: CGPoint(x: 0.62, y: 0.67))
        path.addCurve(to: CGPoint(x: 0.32, y: 0.9), control1: CGPoint(x: 0.54, y: 1), control2: CGPoint(x: 0.39, y: 1.04))
        path.closeSubpath()
        return path.applying(CGAffineTransform(a: rect.width, b: 0, c: 0, d: rect.height, tx: rect.minX, ty: rect.minY))
    }
}

/// The app's symbol: a hexagon with a spine and two crossed arms, and an arrow or a hook at every corner. The corners
/// move out and in with the time and the sound level, and the arms open. scripts/make-icon.swift draws the same lines.
struct RuneMark: View, Animatable {
    var time: Double
    var level: Double
    var activity: Double
    var outlined = true
    var state: MarkState = .idle

    var animatableData: AnimatablePair<Double, Double> {
        get { AnimatablePair(level, activity) }
        set {
            level = newValue.first
            activity = newValue.second
        }
    }

    /// The lines in a unit square, the hexagon first. Small pictures leave out what is inside it.
    static func lines(time: Double, level: Double, activity: Double, state: MarkState, small: Bool = false) -> [[CGPoint]] {
        let rawWave = sin(time)
        let wave: Double
        switch state {
        case .review:
            // Calm, poised breathing while awaiting user confirmation.
            wave = rawWave * 0.45
        case .retrying:
            // Distinct rhythmic hesitation when reconnecting or retrying.
            wave = rawWave * (0.65 + 0.35 * sin(time * 0.5))
        case .error:
            wave = 0
        case .idle, .listening, .working, .speaking:
            wave = rawWave
        }
        let push = wave * (0.014 + 0.012 * activity) + level * 0.03
        // The hooks follow the arrows a little later.
        let lag = (state == .error ? 0 : sin(time + 0.9) * wave.magnitude) * (0.012 + 0.012 * activity) + level * 0.03
        let open = 0.13 + wave * (0.018 + 0.03 * activity) + level * 0.07
        func at(_ x: Double, _ y: Double) -> CGPoint { CGPoint(x: 0.5 + x, y: 0.5 + y) }
        let w = 0.2425, h = 0.14
        var all = [[at(0, -0.28), at(w, -h), at(w, h), at(0, 0.28), at(-w, h), at(-w, -h), at(0, -0.28)]]
        if !small {
            all.append([at(0, -0.42 - push), at(0, 0.42 + push)])
            for s in [1.0, -1.0] {
                all.append([at(0, -open), at(s * w, h)])
                all.append([at(0, open), at(s * w, -h)])
            }
        }
        for v in [1.0, -1.0] {
            if small { all.append([at(0, v * 0.28), at(0, v * 0.42)]) }
            all.append([at(-0.15, v * (0.335 + push)), at(0, v * (0.44 + push)), at(0.15, v * (0.335 + push))])
            for s in [1.0, -1.0] {
                all.append([at(s * w, v * h), at(s * (0.37 + lag), v * (0.214 + lag / 2)), at(s * (0.455 + lag), v * 0.075)])
            }
        }
        return all
    }

    private static func path(_ lines: [[CGPoint]], side: Double) -> Path {
        var path = Path()
        for line in lines {
            path.addLines(line.map { CGPoint(x: $0.x * side, y: $0.y * side) })
            if line.first == line.last { path.closeSubpath() }
        }
        return path
    }

    var small = false

    var body: some View {
        Canvas { context, size in
            let side = min(size.width, size.height)
            if outlined {
                context.translateBy(x: side * 0.09, y: side * 0.09)
                context.scaleBy(x: 0.82, y: 0.82)
            }
            let lines = Self.lines(time: time, level: level, activity: activity, state: state, small: small)
            let path = Self.path(lines, side: side)
            func stroke(_ width: Double) -> StrokeStyle { StrokeStyle(lineWidth: side * width, miterLimit: 8) }
            if outlined {
                // A light ground inside the hexagon and around every line, so the symbol reads on any wallpaper.
                context.opacity = 0.9
                context.drawLayer { ground in
                    ground.fill(Self.path([lines[0]], side: side), with: .color(.white))
                    ground.stroke(path, with: .color(.white), style: stroke(0.125))
                }
                context.opacity = 1
            }
            context.stroke(path, with: .color(.black), style: stroke(small ? 0.078 : 0.052))
        }
    }

    @MainActor static func menuImage() -> NSImage? {
        let mark = RuneMark(time: 0, level: 0, activity: 0, outlined: false, small: true)
        let renderer = ImageRenderer(content: mark.frame(width: 18, height: 18))
        renderer.scale = 3
        let image = renderer.nsImage
        image?.isTemplate = true
        image?.accessibilityDescription = "Doom's Magic"
        return image
    }
}

struct Flight {
    var origin: CGPoint
    var target: CGPoint
    var start = Date()
    var duration = 0.23
    var highlight: CGRect?
    var click = false
    var callout: String?
    var workerLabel: String?
    var halo = true

    var safeDuration: Double { max(0.001, duration) }
    var settledElapsed: Double { safeDuration + 0.70 }

    func point(_ t: Double) -> CGPoint {
        let clamped = min(1, max(0, t))
        let progress = clamped * clamped * (3 - 2 * clamped)
        let arc = min(46, abs(target.x - origin.x) * 0.12)
        return CGPoint(x: origin.x + (target.x - origin.x) * progress,
                       y: origin.y + (target.y - origin.y) * progress - arc * 4 * progress * (1 - progress))
    }

    func progress(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, elapsed / safeDuration))
    }

    func pulse(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration) / 0.45))
    }

    func reveal(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration - 0.08) / 0.25))
    }

    func fade(at elapsed: Double, reduceMotion: Bool) -> Double {
        reduceMotion ? 1 : min(1, max(0, (elapsed - safeDuration - 0.54) / 0.14))
    }
}

struct AnimatedFlight: View {
    let flight: Flight
    @State private var finished = false
    @Environment(\.accessibilityReduceMotion) private var reduce

    var body: some View {
        TimelineView(.animation(paused: finished || reduce)) { context in
            let elapsed = finished ? flight.settledElapsed : context.date.timeIntervalSince(flight.start)
            FlightView(flight: flight, elapsed: elapsed)
        }
        .allowsHitTesting(false)
        .task(id: flight.start) {
            finished = false
            guard !reduce else {
                finished = true
                return
            }
            do { try await Task.sleep(for: .seconds(flight.settledElapsed)) } catch { return }
            finished = true
        }
    }
}

private struct Note: View {
    let text: String
    let progress: Double
    let fading: Double

    var body: some View {
        Text(text).font(.system(size: 16)).foregroundStyle(.black)
            .lineLimit(5).frame(maxWidth: 244, alignment: .leading)
            .fixedSize(horizontal: false, vertical: true)
            .padding(12).background(.white.opacity(0.95), in: RoundedRectangle(cornerRadius: 10))
            .mask {
                GeometryReader { proxy in
                    Rectangle().frame(width: progress * proxy.size.width)
                }
            }
            .overlay {
                GeometryReader { proxy in
                    Circle().fill(.black).frame(width: 11, height: 11)
                        .position(x: progress * proxy.size.width, y: proxy.size.height / 2)
                        .opacity(1 - fading)
                }
            }
            .shadow(color: .black.opacity(0.15), radius: 7, y: 3)
    }
}

struct FlightView: View {
    let flight: Flight
    let elapsed: Double
    @Environment(\.accessibilityReduceMotion) private var reduce

    var body: some View {
        let t = flight.progress(at: elapsed, reduceMotion: reduce)
        let pulse = flight.pulse(at: elapsed, reduceMotion: reduce)
        let point = flight.point(t)
        let stretch = reduce ? 0 : sin(t * .pi)
        let hasDelta = hypot(flight.target.x - flight.origin.x, flight.target.y - flight.origin.y) > 0.5
        let angle = hasDelta ? atan2(flight.target.y - flight.origin.y, flight.target.x - flight.origin.x) - .pi / 4 : 0

        ZStack(alignment: .topLeading) {
            Color.clear
            if let note = flight.callout, t == 1 {
                GeometryReader { geometry in
                    let layout = FlightGeometry.calloutLayout(for: point, in: geometry.size)
                    let dx: CGFloat = point.x < geometry.size.width / 2 ? 1 : -1
                    let dy: CGFloat = point.y < geometry.size.height / 2 ? 1 : -1
                    Path { line in
                        line.move(to: layout.arrowStart)
                        line.addQuadCurve(to: layout.arrowTip, control: layout.arrowControl)
                        line.addLine(to: CGPoint(x: layout.arrowTip.x + dx * 14, y: layout.arrowTip.y))
                        line.move(to: layout.arrowTip)
                        line.addLine(to: CGPoint(x: layout.arrowTip.x, y: layout.arrowTip.y + dy * 14))
                    }
                    .trim(from: 0, to: pulse)
                    .stroke(.white, style: StrokeStyle(lineWidth: 4, lineCap: .round, lineJoin: .round))
                    .shadow(color: .black.opacity(0.4), radius: 3)
                    let reveal = flight.reveal(at: elapsed, reduceMotion: reduce)
                    let fade = flight.fade(at: elapsed, reduceMotion: reduce)
                    Note(text: note, progress: reveal * reveal * (3 - 2 * reveal), fading: fade)
                        .position(layout.noteCenter)
                }
            }
            if let box = flight.highlight {
                RoundedRectangle(cornerRadius: 10)
                    .fill(.cyan.opacity(0.12))
                    .overlay(RoundedRectangle(cornerRadius: 10).trim(from: 0, to: pulse).stroke(.cyan, lineWidth: 3))
                    .frame(width: box.width, height: box.height)
                    .position(x: box.midX, y: box.midY).opacity(t)
            }
            if flight.click && t == 1 {
                if reduce {
                    Circle().stroke(.black.opacity(0.55), lineWidth: 2)
                        .overlay(Circle().stroke(.white.opacity(0.8), lineWidth: 1))
                        .frame(width: 34, height: 34)
                        .position(point)
                } else {
                    Circle().stroke(.cyan, lineWidth: 3).frame(width: 55, height: 55)
                        .scaleEffect(0.1 + pulse).opacity(1 - pulse).position(point)
                }
            }
            if flight.halo {
                let haloScale: CGFloat = reduce ? 1.0 : (0.92 + 0.16 * stretch + 0.08 * (1 - pulse))
                let haloOpacity: Double = reduce ? 0.24 : (0.18 + 0.20 * stretch + 0.12 * (1 - pulse))
                Circle()
                    .fill(RadialGradient(
                        colors: [.white.opacity(0.85), .black.opacity(0.18), .clear],
                        center: .center,
                        startRadius: 2,
                        endRadius: 22
                    ))
                    .frame(width: 44, height: 44)
                    .scaleEffect(haloScale)
                    .opacity(haloOpacity)
                    .position(x: point.x + 9, y: point.y + 9)
            }
            Pointer().fill(.black).overlay(Pointer().stroke(.white, lineWidth: 1.8))
                .frame(width: 21, height: 21)
                .scaleEffect(x: 1 - 0.15 * stretch, y: 1 + 0.48 * stretch, anchor: .topLeading)
                .rotationEffect(.radians(stretch * angle), anchor: .topLeading)
                .shadow(radius: 2, y: 2).position(x: point.x + 9, y: point.y + 9)
            if let label = flight.workerLabel, !label.isEmpty {
                Text(label)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundStyle(.white)
                    .lineLimit(1)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 3)
                    .background(.black.opacity(0.78), in: Capsule())
                    .overlay(Capsule().stroke(.white.opacity(0.55), lineWidth: 1))
                    .shadow(color: .black.opacity(0.2), radius: 3, y: 1)
                    .position(x: point.x + 34, y: point.y + 28)
            }
        }
        .allowsHitTesting(false)
    }
}
