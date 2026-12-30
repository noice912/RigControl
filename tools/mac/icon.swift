// Draws RigControl's icon (the gauge of rigcontrol.ico) in every size a Mac needs: swift icon.swift <folder.iconset>
import AppKit
let out = CommandLine.arguments[1]
func color(_ v: Int) -> CGColor { CGColor(red: CGFloat(v >> 16 & 255) / 255, green: CGFloat(v >> 8 & 255) / 255, blue: CGFloat(v & 255) / 255, alpha: 1) }
for (name, px) in [("16x16", 16), ("16x16@2x", 32), ("32x32", 32), ("32x32@2x", 64), ("128x128", 128), ("128x128@2x", 256), ("256x256", 256), ("256x256@2x", 512), ("512x512", 512), ("512x512@2x", 1024)] {
    let c = CGContext(data: nil, width: px, height: px, bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    c.scaleBy(x: CGFloat(px) / 1024, y: CGFloat(px) / 1024)
    c.addPath(CGPath(roundedRect: CGRect(x: 100, y: 100, width: 824, height: 824), cornerWidth: 185, cornerHeight: 185, transform: nil))
    c.setFillColor(color(0x1C242D)); c.fillPath()
    c.setLineWidth(92); c.setLineCap(.round)
    func arc(_ from: CGFloat, _ to: CGFloat, _ v: Int) {
        c.setStrokeColor(color(v))
        c.addArc(center: CGPoint(x: 512, y: 512), radius: 246, startAngle: from * .pi / 180, endAngle: to * .pi / 180, clockwise: true); c.strokePath()
    }
    arc(0, -45, 0x2E3A47); arc(225, 45, 0x5CC6E8); arc(43, 0, 0xF0B44C)
    c.setFillColor(color(0xE4E9EE)); c.fillEllipse(in: CGRect(x: 462, y: 462, width: 100, height: 100))
    try! NSBitmapImageRep(cgImage: c.makeImage()!).representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: "\(out)/icon_\(name).png"))
}
