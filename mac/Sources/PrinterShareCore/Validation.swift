import Foundation
import PDFKit

/// What the Mac knows about the chosen PDF before sending.
public struct DocumentInfo: Sendable, Equatable {
    public var url: URL
    public var fileName: String
    public var pageCount: Int
    public var byteSize: Int64
    public var problem: String?

    public static func inspect(_ url: URL) -> DocumentInfo {
        let name = url.lastPathComponent
        let size = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? 0
        func bad(_ m: String) -> DocumentInfo { DocumentInfo(url: url, fileName: name, pageCount: 0, byteSize: size, problem: m) }

        guard let handle = try? FileHandle(forReadingFrom: url) else { return bad("The file can't be read.") }
        defer { try? handle.close() }
        let head = (try? handle.read(upToCount: 1024)) ?? Data()
        guard head.range(of: Data("%PDF-".utf8)) != nil else { return bad("This file is not a PDF.") }
        let tailLen = UInt64(min(4096, size))
        _ = try? handle.seek(toOffset: UInt64(size) - tailLen)
        let tail = (try? handle.readToEnd()) ?? Data()
        guard tail.range(of: Data("%%EOF".utf8)) != nil else {
            return bad("The PDF looks truncated (no end-of-file marker). Re-export or re-download it.")
        }
        guard let doc = PDFDocument(url: url) else { return bad("The PDF is damaged and can't be opened.") }
        if doc.isLocked {
            return bad("The PDF is password-protected. Open it in Preview and use File > Export as PDF to save an unprotected copy.")
        }
        guard doc.pageCount > 0 else { return bad("The PDF has no pages.") }
        return DocumentInfo(url: url, fileName: name, pageCount: doc.pageCount, byteSize: size, problem: nil)
    }
}

public struct PrintValidation {
    /// Problems that block sending, in display order. Empty means OK.
    public static func errors(document: DocumentInfo?, printer: PrinterSummary?, caps: PrinterCapabilities?,
                              options: PrintOptions, agentInfo: AgentInfo?) -> [String] {
        var errors: [String] = []
        guard let document else { return ["Choose a PDF to print."] }
        if let p = document.problem { errors.append(p) }
        if printer == nil { errors.append("Choose a printer.") }
        if let max = agentInfo?.maxUploadBytes, document.byteSize > max {
            errors.append("The PDF is \(ByteCountFormatter.string(fromByteCount: document.byteSize, countStyle: .file)); the PC accepts up to \(ByteCountFormatter.string(fromByteCount: max, countStyle: .file)).")
        }
        if let maxPages = agentInfo?.maxPages, document.pageCount > maxPages {
            errors.append("The PDF has \(document.pageCount) pages; the PC accepts up to \(maxPages).")
        }
        if document.problem == nil {
            do { _ = try PageRange.parse(options.pageRange, pageCount: document.pageCount) }
            catch { errors.append(error.message) }
        }
        if let caps {
            if options.copies < 1 || options.copies > caps.maxCopies { errors.append("Copies must be between 1 and \(caps.maxCopies).") }
            if options.duplex != .none && !caps.supportsDuplex { errors.append("This printer doesn't support two-sided printing.") }
            if let id = options.paperSizeId, !caps.paperSizes.contains(where: { $0.id == id }) {
                errors.append("The selected paper size isn't available on this printer.")
            }
        }
        return errors
    }

    public static func selectedPageCount(document: DocumentInfo?, range: String?) -> Int? {
        guard let document, document.problem == nil else { return nil }
        return try? PageRange.parse(range, pageCount: document.pageCount).count
    }
}

/// Turns errors into messages that say what to do next.
public enum ErrorExplainer {
    public static func message(for error: Error, host: String, port: Int) -> String {
        guard let e = error as? AgentError else { return error.localizedDescription }
        switch e {
        case .certificateChanged:
            return "The PC's security certificate has changed since you paired. If you reinstalled the agent or regenerated its certificate, choose Re-pair. If not, don't continue: another device may be impersonating the PC."
        case .server(_, let code, let message):
            switch code {
            case "unauthorized": return "This Mac isn't paired with the PC anymore (it may have been removed there). Choose Re-pair."
            default: return message
            }
        case .jobNotFound:
            return "The PC never fully received this job. It's safe to send it again."
        case .invalidResponse(let m):
            return m
        case .network(let code, _, let localNetworkDenied):
            if localNetworkDenied {
                return "macOS is blocking local network access for PrinterShare. Open System Settings > Privacy & Security > Local Network and turn PrinterShare on, then try again."
            }
            switch code {
            case .cannotFindHost, .dnsLookupFailed:
                return "Can't find \"\(host)\". Use the IP address shown on the PC (PrinterShare > Status). Names ending in .local only work when both computers are on the same network."
            case .cannotConnectToHost:
                return "Reached \(host) but nothing answered on port \(port). Make sure the PrinterShare agent is running on the PC (tray icon), and that the Windows Firewall rule for port \(port) exists. If the PC's IP address changed, edit this PC's address."
            case .timedOut, .networkConnectionLost:
                return """
                No response from \(host):\(port). Check that:
                • the PC is awake and the PrinterShare agent is running;
                • the address is still right (IP addresses can change — compare with PrinterShare > Status on the PC);
                • Windows Firewall allows TCP \(port) on the Private network profile, and Windows treats your Wi-Fi as Private;
                • both computers are on the same Wi-Fi and it isn't a guest network (guest networks often isolate devices).
                """
            case .notConnectedToInternet:
                return "This Mac isn't connected to a network. Join the same Wi-Fi as the PC."
            case .secureConnectionFailed, .serverCertificateUntrusted, .serverCertificateHasUnknownRoot:
                return "Secure connection to \(host) failed. Is something other than the PrinterShare agent using port \(port)?"
            default:
                return "Network error talking to \(host):\(port) (\(code.rawValue))."
            }
        }
    }

    public static func isCertificateChange(_ error: Error) -> Bool {
        if case .certificateChanged = error as? AgentError { return true }
        return false
    }

    public static func isUnauthorized(_ error: Error) -> Bool {
        if case .server(_, "unauthorized", _) = error as? AgentError { return true }
        return false
    }

    /// True when we can't know whether the PC got the request (so status must be checked, never auto-resent).
    public static func isAmbiguousTransportFailure(_ error: Error) -> Bool {
        if case .network = error as? AgentError { return true }
        return false
    }
}
