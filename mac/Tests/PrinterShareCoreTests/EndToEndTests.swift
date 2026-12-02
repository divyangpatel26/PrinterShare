import Foundation
import Testing
@testable import PrinterShareCore

/// Cross-language end-to-end test: the real Swift client against the real .NET agent (dev host with the mock printer).
/// Run via scripts/e2e-mock.sh, which starts the dev host and sets these variables. Skipped otherwise.
/// This proves pairing, pinning, upload, idempotency and status over HTTPS — NOT a physical print.
private let e2eDir = ProcessInfo.processInfo.environment["PRINTERSHARE_E2E_DIR"]
private let e2ePort = Int(ProcessInfo.processInfo.environment["PRINTERSHARE_E2E_PORT"] ?? "") ?? API.defaultPort

@Suite(.enabled(if: e2eDir != nil, "Set PRINTERSHARE_E2E_DIR (scripts/e2e-mock.sh)"), .serialized)
struct EndToEndTests {
    let dir = URL(fileURLWithPath: e2eDir ?? "/nonexistent")
    let host = ProcessInfo.processInfo.environment["PRINTERSHARE_E2E_HOST"] ?? "127.0.0.1"

    func read(_ name: String) throws -> String {
        try String(contentsOf: dir.appendingPathComponent(name), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func sample() -> URL {
        URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("samples/printer-share-test.pdf")
    }

    @Test func fullFlow() async throws {
        let expectedFP = try read("fingerprint.txt")

        // 1. Discover fingerprint over an unpinned connection (what the pairing sheet does).
        let probe = try AgentClient(host: host, port: e2ePort, pinnedFingerprint: nil)
        let info = try await probe.info()
        #expect(probe.observedFingerprint == expectedFP)
        #expect(info.certSha256 == expectedFP)
        #expect(info.pairingOpen)
        probe.invalidate()

        // 2. A wrong pin is refused with a certificate-changed error.
        let wrong = try AgentClient(host: host, port: e2ePort, pinnedFingerprint: String(repeating: "0", count: 64))
        await #expect(throws: AgentError.self) { _ = try await wrong.info() }
        do { _ = try await wrong.info() } catch { #expect(ErrorExplainer.isCertificateChange(error)) }
        wrong.invalidate()

        // 3. Pair over the pinned connection.
        let code = try read("pairing-code.txt")
        let pinned = try AgentClient(host: host, port: e2ePort, pinnedFingerprint: expectedFP)
        let pair = try await pinned.pair(code: code, clientName: "E2E Mac")
        pinned.invalidate()
        // Code is single-use.
        let again = try AgentClient(host: host, port: e2ePort, pinnedFingerprint: expectedFP)
        do { _ = try await again.pair(code: code, clientName: "x"); Issue.record("code reused") }
        catch AgentError.server(_, let errCode, _) { #expect(errCode == "pairing_closed" || errCode == "pairing_code_invalid") }
        again.invalidate()

        let c = try AgentClient(host: host, port: e2ePort, pinnedFingerprint: expectedFP, token: pair.token)
        defer { c.invalidate() }

        // 4. Printers and capabilities.
        let printers = try await c.printers()
        #expect(printers.count == 3)
        let laser = try #require(printers.first { $0.name.hasPrefix("Mock Laser") })
        let caps = try await c.capabilities(printerId: laser.id)
        #expect(caps.supportsDuplex)

        // 5. Submit pages 2-5 of the mixed-orientation sample.
        let file = sample()
        let sha = try FileHasher.sha256Hex(of: file)
        let jobId = UUID().uuidString.lowercased()
        let opts = PrintOptions(printerId: laser.id, copies: 1, pageRange: "2-5", fileName: file.lastPathComponent)
        let progress = ProgressBox()
        let (first, created) = try await c.submit(jobId: jobId, file: file, sha256: sha, options: opts) { progress.set($0) }
        #expect(created)
        #expect(first.pagesToPrint == 4)
        #expect(progress.value > 0.99)

        var status = first
        for _ in 0..<100 where !status.isFinal {
            try await Task.sleep(for: .milliseconds(100))
            status = try await c.status(jobId: jobId)
        }
        #expect(status.state == .printed)

        // 6. Same id, same file+options → existing job, not a second print.
        let (dup, createdAgain) = try await c.submit(jobId: jobId, file: file, sha256: sha, options: opts) { _ in }
        #expect(!createdAgain)
        #expect(dup.duplicate)

        // Same id, different options → conflict.
        var other = opts; other.copies = 2
        do { _ = try await c.submit(jobId: jobId, file: file, sha256: sha, options: other) { _ in }; Issue.record("expected conflict") }
        catch AgentError.server(409, let code, _) { #expect(code == "job_id_conflict") }

        // 7. Unknown job id → jobNotFound (safe to resend).
        await #expect(throws: AgentError.jobNotFound) { _ = try await c.status(jobId: UUID().uuidString.lowercased()) }

        // 8. Server-side page range validation.
        do {
            _ = try await c.submit(jobId: UUID().uuidString.lowercased(), file: file, sha256: sha,
                                   options: PrintOptions(printerId: laser.id, pageRange: "5-9")) { _ in }
            Issue.record("expected invalid_page_range")
        } catch AgentError.server(422, let code, let msg) {
            #expect(code == "invalid_page_range")
            #expect(msg.contains("6 pages"))
        }

        // 9. Offline printer: job waits with a clear message, then best-effort cancel.
        let offline = try #require(printers.first { $0.status == .offline })
        let offId = UUID().uuidString.lowercased()
        _ = try await c.submit(jobId: offId, file: file, sha256: sha, options: PrintOptions(printerId: offline.id, pageRange: "1")) { _ in }
        var off = try await c.status(jobId: offId)
        for _ in 0..<50 where !off.message.contains("offline") {
            try await Task.sleep(for: .milliseconds(100))
            off = try await c.status(jobId: offId)
        }
        #expect(off.message.contains("offline"))
        let cancel = try await c.cancel(jobId: offId)
        #expect(cancel.result == .cancelRequestedBestEffort)

        // The mock printer wrote page images; check order and rotation from its manifest.
        let out = dir.appendingPathComponent("mock-printouts")
        let manifests = FileManager.default.enumerator(at: out, includingPropertiesForKeys: nil)!
            .compactMap { $0 as? URL }.filter { $0.lastPathComponent == "manifest.json" && $0.path.contains(String(jobId.replacingOccurrences(of: "-", with: "").prefix(12))) }
        let manifest = try #require(manifests.first)
        let obj = try JSONSerialization.jsonObject(with: Data(contentsOf: manifest)) as! [String: Any]
        let sides = obj["sides"] as! [[String: Any]]
        #expect(sides.map { $0["page"] as! Int } == [2, 3, 4, 5])
        #expect(sides.map { $0["rotated"] as! Bool } == [false, true, false, true])
    }
}

/// Adds a REAL macOS printer queue (via the app's SystemPrinters code), prints with `lp`, checks the agent printed it,
/// then removes the queue. Changes this Mac's printer list temporarily, so it only runs when explicitly enabled.
@Suite(.enabled(if: e2eDir != nil && ProcessInfo.processInfo.environment["PRINTERSHARE_E2E_SYSTEM_PRINTERS"] == "1",
                "Set PRINTERSHARE_E2E_SYSTEM_PRINTERS=1 (scripts/e2e-mock.sh --system-printers)"), .serialized)
struct SystemPrintDialogEndToEndTests {
    let dir = URL(fileURLWithPath: e2eDir ?? "/nonexistent")

    @Test func macOSPrintSystemPrintsThroughAgent() async throws {
        let fp = try String(contentsOf: dir.appendingPathComponent("fingerprint.txt"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)
        // The dev host opens a new single-use code whenever one is used (--auto-pair); retry until we get one.
        var paired: PairResponse?
        for _ in 0..<40 where paired == nil {
            let code = try String(contentsOf: dir.appendingPathComponent("pairing-code.txt"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)
            let pairing = try AgentClient(host: "127.0.0.1", port: e2ePort, pinnedFingerprint: fp)
            paired = try? await pairing.pair(code: code, clientName: "E2E system printers")
            pairing.invalidate()
            if paired == nil { try await Task.sleep(for: .milliseconds(250)) }
        }
        let pair = try #require(paired)
        let c = try AgentClient(host: "127.0.0.1", port: e2ePort, pinnedFingerprint: fp, token: pair.token)
        defer { c.invalidate() }

        let access = try await c.printQueueAccess()
        let laser = try #require(access.printers.first { $0.name.hasPrefix("Mock Laser") })
        let queue = "PrinterShare_TEST_E2E"
        try await SystemPrinters.install(name: queue, description: "PrinterShare E2E (mock)", location: "test",
                                         uri: SystemPrinters.deviceURI(host: "127.0.0.1", port: e2ePort, path: laser.path))
        do {
            try await printAndCheck(queue: queue, client: c)
        } catch {
            try? await SystemPrinters.remove(name: queue) // never leave the test printer behind
            throw error
        }
        try await SystemPrinters.remove(name: queue)
        #expect(await SystemPrinters.installed()[queue] == nil)
    }

    private func printAndCheck(queue: String, client c: AgentClient) async throws {
        #expect(await SystemPrinters.installed()[queue] != nil)

        let sample = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("samples/printer-share-test.pdf")
        _ = try await SystemPrinters.run("/usr/bin/lp", ["-d", queue, "-t", "e2e-system-print", "-o", "sides=two-sided-long-edge", sample.path])

        var job: JobStatus?
        for _ in 0..<150 {
            try await Task.sleep(for: .milliseconds(200))
            // macOS sends the title as "<CUPS job id> - <title>".
            job = try await c.recentJobs().first { $0.fileName?.hasSuffix("e2e-system-print") == true }
            if job?.isFinal == true { break }
        }
        let done = try #require(job)
        #expect(done.state == .printed)
        #expect(done.pagesToPrint == 6)
        #expect(done.fileName == "e2e-system-print")
        // Ask the local CUPS server for the queue's error policy.
        let testFile = FileManager.default.temporaryDirectory.appendingPathComponent("ps-policy-\(UUID()).test")
        try """
        { OPERATION Get-Printer-Attributes
          GROUP operation-attributes-tag
          ATTR charset attributes-charset utf-8
          ATTR naturalLanguage attributes-natural-language en
          ATTR uri printer-uri $uri
          ATTR keyword requested-attributes printer-error-policy
          STATUS successful-ok
          DISPLAY printer-error-policy }
        """.write(to: testFile, atomically: true, encoding: .utf8)
        let attrs = try await SystemPrinters.run("/usr/bin/ipptool", ["-t", "ipp://localhost/printers/\(queue)", testFile.path])
        #expect(attrs.contains("retry-current-job"))
    }
}

final class ProgressBox: @unchecked Sendable {
    private let lock = NSLock()
    private var _v = 0.0
    var value: Double { lock.withLock { _v } }
    func set(_ v: Double) { lock.withLock { _v = max(_v, v) } }
}
