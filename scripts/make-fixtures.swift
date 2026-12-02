// Generates test fixtures with CoreGraphics/PDFKit (macOS only):
//   windows/tests/fixtures/encrypted.pdf  – user-password protected PDF ("secret")
//   samples/printer-share-test.pdf        – 6 mixed-orientation pages for the physical test print
// Run: swift scripts/make-fixtures.swift
import Foundation
import CoreGraphics
import CoreText
import PDFKit

let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()

func makePDF(_ url: URL, pages: [(CGSize, String)]) {
    var box = CGRect(origin: .zero, size: pages[0].0)
    guard let ctx = CGContext(url as CFURL, mediaBox: &box, nil) else { fatalError("ctx") }
    for (i, (size, label)) in pages.enumerated() {
        var mb = CGRect(origin: .zero, size: size)
        let info = [kCGPDFContextMediaBox as String: Data(bytes: &mb, count: MemoryLayout<CGRect>.size)] as CFDictionary
        ctx.beginPDFPage(info)
        let w = size.width, h = size.height
        // Border 0.5" in from the page edge
        ctx.setStrokeColor(CGColor(gray: 0, alpha: 1)); ctx.setLineWidth(2)
        ctx.stroke(CGRect(x: 36, y: 36, width: w - 72, height: h - 72))
        // Red square marks the TOP-LEFT corner of the page
        ctx.setFillColor(CGColor(red: 1, green: 0, blue: 0, alpha: 1))
        ctx.fill(CGRect(x: 36, y: h - 36 - 60, width: 60, height: 60))
        // Up arrow
        ctx.setFillColor(CGColor(gray: 0.2, alpha: 1))
        ctx.move(to: CGPoint(x: w/2, y: h - 120)); ctx.addLine(to: CGPoint(x: w/2 - 40, y: h - 190)); ctx.addLine(to: CGPoint(x: w/2 + 40, y: h - 190)); ctx.fillPath()
        let text = "Page \(i + 1) of \(pages.count)\n\(label)\nTOP ↑   red square = top-left\nBorder = 0.5 in from page edge"
        let font = CTFontCreateWithName("Helvetica-Bold" as CFString, 28, nil)
        let attr = NSAttributedString(string: text, attributes: [.font: font, .foregroundColor: CGColor(gray: 0, alpha: 1)])
        let frame = CTFramesetterCreateFrame(CTFramesetterCreateWithAttributedString(attr), CFRange(location: 0, length: 0),
                                             CGPath(rect: CGRect(x: 72, y: 72, width: w - 144, height: h - 300), transform: nil), nil)
        CTFrameDraw(frame, ctx)
        // Big page number
        let big = NSAttributedString(string: "\(i + 1)", attributes: [.font: CTFontCreateWithName("Helvetica-Bold" as CFString, 160, nil), .foregroundColor: CGColor(gray: 0.85, alpha: 1)])
        let line = CTLineCreateWithAttributedString(big)
        ctx.textPosition = CGPoint(x: w - 200, y: 90); CTLineDraw(line, ctx)
        ctx.endPDFPage()
    }
    ctx.closePDF()
}

let letterP = CGSize(width: 612, height: 792), letterL = CGSize(width: 792, height: 612)
let sample = root.appendingPathComponent("samples/printer-share-test.pdf")
makePDF(sample, pages: [(letterP, "Portrait"), (letterP, "Portrait"), (letterL, "LANDSCAPE"),
                        (letterP, "Portrait"), (letterL, "LANDSCAPE"), (CGSize(width: 595, height: 842), "Portrait (A4 size)")])

let plain = FileManager.default.temporaryDirectory.appendingPathComponent("plain-\(UUID()).pdf")
makePDF(plain, pages: [(letterP, "secret")])
let doc = PDFDocument(url: plain)!
let enc = root.appendingPathComponent("windows/tests/fixtures/encrypted.pdf")
precondition(doc.write(to: enc, withOptions: [.userPasswordOption: "secret", .ownerPasswordOption: "owner"]))
precondition(PDFDocument(url: enc)!.isLocked)
print("wrote \(sample.path)\nwrote \(enc.path)")
