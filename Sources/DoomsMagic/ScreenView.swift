import CoreGraphics
import Foundation

/// The part of the display a screenshot shows, in fractions of the display. Models give places as fractions of the
/// picture they see, so what they say is read through the view and what they are told is written through it.
struct ScreenView: Equatable, Sendable {
    let region: CGRect

    static let whole = ScreenView(region: CGRect(x: 0, y: 0, width: 1, height: 1))

    var isWhole: Bool { self == .whole }

    /// An action as the model gave it, placed on the display.
    func onDisplay(_ action: Action) -> Action {
        guard !isWhole else { return action }
        var placed = action
        placed.x = action.x.map { region.minX + $0 * region.width }
        placed.y = action.y.map { region.minY + $0 * region.height }
        placed.width = action.width.map { $0 * region.width }
        placed.height = action.height.map { $0 * region.height }
        return placed
    }

    /// An action that ran, as a place in this picture. One outside the picture keeps no place.
    func inPicture(_ action: Action) -> Action {
        guard !isWhole, let x = action.x, let y = action.y else { return action }
        var seen = action
        let local = CGPoint(x: (x - region.minX) / region.width, y: (y - region.minY) / region.height)
        let inside = (0...1).contains(local.x) && (0...1).contains(local.y)
        seen.x = inside ? local.x : nil
        seen.y = inside ? local.y : nil
        seen.width = inside ? action.width.map { $0 / region.width } : nil
        seen.height = inside ? action.height.map { $0 / region.height } : nil
        return seen
    }

    /// The view in global points, for a display at `bounds`.
    func frame(in bounds: CGRect) -> CGRect {
        CGRect(x: bounds.minX + region.minX * bounds.width, y: bounds.minY + region.minY * bounds.height,
               width: region.width * bounds.width, height: region.height * bounds.height)
    }

    // MARK: Choosing

    /// Words that point past the front app's window.
    private static let wider = try! NSRegularExpression(pattern:
        #"\b(screen|desktop|display|monitor|dock|menu|menus|menu bar|notification|notifications|control cent(?:er|re)|"#
        + #"windows|other|another|behind|every|all|both|wifi|wi-fi|battery|clock|spotlight|everything)\b"#, options: .caseInsensitive)

    /// The front app's windows alone, when a request to act there is all the model needs to see. A question gets the
    /// whole display, and so does anything that may lie outside those windows. Near enough the whole display is all of it.
    static func choose(request: String, asksToAct: Bool, askedAgain: Bool, frames: [CGRect], bounds: CGRect) -> ScreenView {
        guard asksToAct, !askedAgain, !bounds.isEmpty,
              wider.firstMatch(in: request, range: NSRange(request.startIndex..., in: request)) == nil,
              let first = frames.first else { return .whole }
        let frame = frames.dropFirst().reduce(first) { $0.union($1) }.insetBy(dx: -8, dy: -8).intersection(bounds)
        guard !frame.isNull, frame.width >= 200, frame.height >= 150,
              frame.width * frame.height < bounds.width * bounds.height * 0.8 else { return .whole }
        return ScreenView(region: CGRect(x: (frame.minX - bounds.minX) / bounds.width, y: (frame.minY - bounds.minY) / bounds.height,
                                         width: frame.width / bounds.width, height: frame.height / bounds.height))
    }

    /// Every window of the app now on screen, its open menus and popovers included.
    static func frames(of pid: pid_t, in bounds: CGRect) -> [CGRect] {
        let list = CGWindowListCopyWindowInfo(.optionOnScreenOnly, kCGNullWindowID) as? [[String: Any]] ?? []
        return list.compactMap { entry in
            guard entry[kCGWindowOwnerPID as String] as? pid_t == pid,
                  let layer = entry[kCGWindowLayer as String] as? Int, layer >= 0,
                  (entry[kCGWindowAlpha as String] as? Double ?? 1) > 0.01,
                  let box = entry[kCGWindowBounds as String] as? NSDictionary,
                  let frame = CGRect(dictionaryRepresentation: box), frame.intersects(bounds) else { return nil }
            return frame
        }
    }
}

/// Whether the first step of a request can be chosen from the control list, with no picture. A picture is most of what a
/// request sends. It is left out only when the request names one of the listed controls and nothing in it needs eyes.
/// If the model then finds no action in the list, it is asked again with the picture.
enum PictureNeed {
    private static let looks = try! NSRegularExpression(pattern:
        #"\b(picture|image|photo|icon|logo|colou?r|red|green|blue|yellow|orange|purple|black|white|grey|gray|left|right|top|"#
        + #"bottom|corner|middle|cent(?:er|re)|above|below|under|next to|beside|first|second|third|last|this|that|these|those|"#
        + #"here|there|see|look|read|scroll|drag|draw|video)\b"#, options: .caseInsensitive)

    static func listIsEnough(request: String, controls: [String]) -> Bool {
        guard looks.firstMatch(in: request, range: NSRange(request.startIndex..., in: request)) == nil else { return false }
        let words = " " + plain(request) + " "
        let named = controls.map(plain).filter { $0.count >= 3 && words.contains(" " + $0 + " ") }
        // The same name twice needs a look at which one is meant.
        return !named.isEmpty && Set(named).count == named.count
    }

    private static func plain(_ text: String) -> String {
        text.lowercased().map { $0.isLetter || $0.isNumber ? String($0) : " " }.joined()
            .split(separator: " ").joined(separator: " ")
    }
}
