import CoreGraphics
import Foundation
import Testing
@testable import PrinterShareCore

@Suite struct PageRangeTests {
    @Test(arguments: [
        (nil as String?, 3, [1, 2, 3]),
        ("", 3, [1, 2, 3]),
        ("2", 3, [2]),
        ("1-3", 5, [1, 2, 3]),
        (" 1 - 2 , 5 ", 5, [1, 2, 5]),
        ("5,1-2", 5, [5, 1, 2]),
    ])
    func valid(text: String?, count: Int, expected: [Int]) throws {
        #expect(try PageRange.parse(text, pageCount: count) == expected)
    }

    @Test(arguments: [
        ("0", "start at 1"), ("4", "doesn't exist"), ("2-9", "doesn't exist"), ("3-1", "backwards"),
        ("1,,2", "empty item"), ("1-", "not a valid range"), ("-2", "not a valid range"), ("1-2-3", "not a valid range"),
        ("a", "not a valid page"), ("1.5", "not a valid page"), ("1,2,1", "more than once"), ("99999999", "too large"),
        ("٣", "not a valid page"), // non-ASCII digit
    ])
    func invalid(text: String, fragment: String) {
        #expect {
            try PageRange.parse(text, pageCount: 3)
        } throws: { error in
            (error as? PageRange.ParseError)?.message.contains(fragment) == true
        }
    }
}

@Suite struct ModelTests {
    @Test func optionsHeaderIsBase64URLSnakeCaseJSON() throws {
        let o = PrintOptions(printerId: "p_1", copies: 2, pageRange: "1-2", duplex: .longEdge, fileName: "a+b?.pdf")
        let h = try o.headerValue()
        #expect(!h.contains("+") && !h.contains("/") && !h.contains("="))
        var b64 = h.replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        while b64.count % 4 != 0 { b64 += "=" }
        let json = String(decoding: Data(base64Encoded: b64)!, as: UTF8.self)
        #expect(json.contains("\"printer_id\":\"p_1\""))
        #expect(json.contains("\"duplex\":\"long_edge\""))
        #expect(json.contains("\"page_range\":\"1-2\""))
    }

    @Test func decodesDotNetJobStatus() throws {
        let json = """
        {"job_id":"x","state":"sent_to_windows","message":"m","printer_id":"p","pages_to_print":3,"pages_spooled":3,
         "created_at":"2026-12-02T10:39:00.1234567+00:00","updated_at":"2026-12-02T10:39:01+00:00","is_final":false,"duplicate":false}
        """
        let s = try API.decoder.decode(JobStatus.self, from: Data(json.utf8))
        #expect(s.state == .sentToWindows)
        #expect(!s.state.isFinal)
        #expect(abs(s.createdAt.timeIntervalSince1970 - 1796207940.123) < 0.01)
    }

    @Test func fingerprintFormat() {
        let f = Fingerprint.format([UInt8](repeating: 0xAB, count: 32))
        #expect(f.split(separator: " ").count == 16)
        #expect(f.hasPrefix("ABAB ABAB"))
        #expect(Fingerprint.normalize("ab:cd ef") == "ABCDEF")
    }

    @Test func errorMessagesAreActionable() {
        let timeout = ErrorExplainer.message(for: AgentError.network(.timedOut, description: "", localNetworkDenied: false), host: "10.0.0.5", port: 47631)
        #expect(timeout.contains("awake") && timeout.contains("Firewall") && timeout.contains("guest network"))
        let denied = ErrorExplainer.message(for: AgentError.network(.notConnectedToInternet, description: "", localNetworkDenied: true), host: "h", port: 1)
        #expect(denied.contains("Local Network"))
        let refused = ErrorExplainer.message(for: AgentError.network(.cannotConnectToHost, description: "", localNetworkDenied: false), host: "h", port: 1)
        #expect(refused.contains("agent is running"))
        #expect(ErrorExplainer.isCertificateChange(AgentError.certificateChanged(expected: "a", actual: "b")))
    }
}

@Suite struct DocumentAndValidationTests {
    static func pdf(pages: Int) -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("ps-\(UUID()).pdf")
        var box = CGRect(x: 0, y: 0, width: 612, height: 792)
        let ctx = CGContext(url as CFURL, mediaBox: &box, nil)!
        for _ in 0..<pages { ctx.beginPDFPage(nil); ctx.endPDFPage() }
        ctx.closePDF()
        return url
    }

    @Test func inspectsPageCount() {
        let d = DocumentInfo.inspect(Self.pdf(pages: 3))
        #expect(d.problem == nil)
        #expect(d.pageCount == 3)
    }

    @Test func detectsNonPDFAndTruncated() throws {
        let txt = FileManager.default.temporaryDirectory.appendingPathComponent("ps-\(UUID()).pdf")
        try Data("hello".utf8).write(to: txt)
        #expect(DocumentInfo.inspect(txt).problem?.contains("not a PDF") == true)

        let good = try Data(contentsOf: Self.pdf(pages: 2))
        let cut = FileManager.default.temporaryDirectory.appendingPathComponent("ps-\(UUID()).pdf")
        try good.prefix(good.count / 2).write(to: cut)
        #expect(DocumentInfo.inspect(cut).problem?.contains("truncated") == true)
    }

    @Test func detectsEncrypted() {
        let fixture = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("windows/tests/fixtures/encrypted.pdf")
        #expect(DocumentInfo.inspect(fixture).problem?.contains("password") == true)
    }

    @Test func validationCatchesRangeCopiesDuplexAndLimits() {
        let doc = DocumentInfo.inspect(Self.pdf(pages: 3))
        let printer = PrinterSummary(id: "p", name: "P", isDefault: true, status: .ready, statusDetail: nil)
        let caps = PrinterCapabilities(printerId: "p", paperSizes: [PaperSize(id: "1:Letter", name: "Letter", widthPt: 612, heightPt: 792)],
                                       defaultPaperSizeId: "1:Letter", supportsDuplex: false, supportsColor: true, maxCopies: 5,
                                       orientations: [.auto])
        var o = PrintOptions(printerId: "p", copies: 1, pageRange: "1-2")
        #expect(PrintValidation.errors(document: doc, printer: printer, caps: caps, options: o, agentInfo: nil).isEmpty)

        o.pageRange = "2-7"
        #expect(PrintValidation.errors(document: doc, printer: printer, caps: caps, options: o, agentInfo: nil).first?.contains("doesn't exist") == true)
        o.pageRange = nil; o.copies = 9; o.duplex = .longEdge; o.paperSizeId = "nope"
        let errs = PrintValidation.errors(document: doc, printer: printer, caps: caps, options: o, agentInfo: nil)
        #expect(errs.count == 3)

        let info = AgentInfo(apiVersion: 1, agentId: "a", agentName: "PC", hostname: "PC", port: 1, certSha256: "", pairingOpen: false,
                             agentVersion: "0", maxUploadBytes: 10, maxPages: 2, airprintPort: nil, networkPrinting: nil)
        let limitErrs = PrintValidation.errors(document: doc, printer: printer, caps: caps, options: PrintOptions(printerId: "p"), agentInfo: info)
        #expect(limitErrs.count == 2)
        #expect(PrintValidation.errors(document: nil, printer: nil, caps: nil, options: o, agentInfo: nil) == ["Choose a PDF to print."])
    }

    @Test func keychainRoundTrip() throws {
        let store = KeychainStore(service: "local.printershare.tests.\(UUID())")
        let creds = PairingCredentials(clientId: "mac_1", token: "secret-token", pinnedFingerprint: "AAAA")
        try store.save(creds, account: "pc1")
        #expect(try store.load(account: "pc1") == creds)
        var updated = creds; updated.token = "new"
        try store.save(updated, account: "pc1")
        #expect(try store.load(account: "pc1")?.token == "new")
        try store.delete(account: "pc1")
        #expect(try store.load(account: "pc1") == nil)
    }
}

@Suite struct SystemPrinterNamingTests {
    @Test func queueNamesAreCupsSafe() {
        let n = SystemPrinters.queueName(pcName: "DESKTOP-ABC", printerName: "HP LaserJet Pro M404 (PCL-6) — Büro")
        #expect(n.hasPrefix("PrinterShare_DESKTOP_ABC_HP_LaserJet"))
        #expect(n.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "_") })
        #expect(SystemPrinters.queueName(pcName: String(repeating: "x", count: 300), printerName: "p").utf8.count <= 127)
    }

    @Test func deviceURIs() {
        #expect(SystemPrinters.deviceURI(host: "192.168.1.5", port: 47631, path: "/ipp/print/p_1/k") == "ipps://192.168.1.5:47631/ipp/print/p_1/k")
        #expect(SystemPrinters.deviceURI(host: "fe80::1", port: 1, path: "/x") == "ipps://[fe80::1]:1/x")
    }

    @Test func credentialsWithoutQueueKeyStillDecode() throws {
        let old = #"{"clientId":"c","token":"t","pinnedFingerprint":"f"}"#
        let creds = try JSONDecoder().decode(PairingCredentials.self, from: Data(old.utf8))
        #expect(creds.printQueueKey == nil)
    }
}

@Suite struct IPhoneRelayTests {
    @Test func subnetDetection() {
        #expect(IPhoneRelay.isOnLocalSubnet("127.0.0.1") == false) // loopback is excluded
        #expect(IPhoneRelay.isOnLocalSubnet("203.0.113.9") == false) // TEST-NET-3, never local
        #expect(IPhoneRelay.isOnLocalSubnet("not an ip") == false)
    }

    @Test func resolvesLiteralsAndNames() {
        #expect(IPhoneRelay.resolveIPv4("192.168.1.5") == "192.168.1.5")
        #expect(IPhoneRelay.resolveIPv4("localhost") == "127.0.0.1")
    }

    @Test func txtAndLabels() {
        let t = IPhoneRelay.txt(printerId: "p_1", printerName: "HP", pcName: "PC", color: true, duplex: false)
        #expect(t.contains("rp=ipp/print/p_1"))
        #expect(t.contains { $0.hasPrefix("URF=") && $0.contains("SRGB24") && !$0.contains("DM1") })
        #expect(t.contains("pdl=application/pdf,image/urf"))
        #expect(IPhoneRelay.hostLabel(pcName: "DESKTOP-QBVDVSP") == "PrinterShare-DESKTOP-QBVDVSP-relay")
        #expect(IPhoneRelay.hostLabel(pcName: "Büro PC") == "PrinterShare-B-ro-PC-relay")
    }
}
