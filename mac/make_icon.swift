// Renders the app icon (dark rounded tile with a usage ring) into an .iconset folder. Usage: swift make_icon.swift <out.iconset>
import AppKit

let out = CommandLine.arguments[1]
try? FileManager.default.createDirectory(atPath: out, withIntermediateDirectories: true)

func render(_ px: Int) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let s = CGFloat(px) / 256
    let tile = NSBezierPath(roundedRect: NSRect(x: 8 * s, y: 8 * s, width: 240 * s, height: 240 * s), xRadius: 56 * s, yRadius: 56 * s)
    NSColor(srgbRed: 20 / 255, green: 20 / 255, blue: 22 / 255, alpha: 1).setFill()
    tile.fill()
    let ring = NSBezierPath(ovalIn: NSRect(x: 58 * s, y: 58 * s, width: 140 * s, height: 140 * s))
    ring.lineWidth = 28 * s
    NSColor(srgbRed: 60 / 255, green: 60 / 255, blue: 66 / 255, alpha: 1).setStroke()
    ring.stroke()
    let arc = NSBezierPath()
    arc.appendArc(withCenter: NSPoint(x: 128 * s, y: 128 * s), radius: 70 * s, startAngle: 90, endAngle: -150, clockwise: true)
    arc.lineWidth = 28 * s
    arc.lineCapStyle = .round
    NSColor(srgbRed: 217 / 255, green: 119 / 255, blue: 87 / 255, alpha: 1).setStroke()
    arc.stroke()
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}

for size in [16, 32, 128, 256, 512] {
    try! render(size).write(to: URL(fileURLWithPath: "\(out)/icon_\(size)x\(size).png"))
    try! render(size * 2).write(to: URL(fileURLWithPath: "\(out)/icon_\(size)x\(size)@2x.png"))
}
