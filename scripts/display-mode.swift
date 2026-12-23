import CoreGraphics
import Foundation

// Lists the main display's modes and switches to a Retina (2x) mode when one exists.
// Exits 0 after switching, 1 when no 2x mode is offered.
setvbuf(stdout, nil, _IOLBF, 0)
let display = CGMainDisplayID()
let options = [kCGDisplayShowDuplicateLowResolutionModes: kCFBooleanTrue] as CFDictionary
let modes = (CGDisplayCopyAllDisplayModes(display, options) as? [CGDisplayMode]) ?? []
for mode in modes {
    print("display-mode: \(mode.width)x\(mode.height) points, \(mode.pixelWidth)x\(mode.pixelHeight) pixels")
}
let retina = modes.filter { $0.pixelWidth == $0.width * 2 && $0.width >= 800 }
    .max { $0.width * $0.height < $1.width * $1.height }
guard let retina else {
    print("display-mode: no 2x mode on this display")
    exit(1)
}
var config: CGDisplayConfigRef?
CGBeginDisplayConfiguration(&config)
CGConfigureDisplayWithDisplayMode(config, display, retina, nil)
let result = CGCompleteDisplayConfiguration(config, .forSession)
print("display-mode: switched to \(retina.width)x\(retina.height) at 2x: \(result == .success)")
exit(result == .success ? 0 : 1)
