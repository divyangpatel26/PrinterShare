import Foundation

/// Wire contract for API v1 — keep in sync with docs/API.md and windows/src/PrinterShare.Agent.Core/Api/ApiModels.cs.
public enum API {
    public static let version = 1
    public static let defaultPort = 47631
    public static let optionsHeader = "X-PrinterShare-Options"
    public static let shaHeader = "X-Content-SHA256"

    public static let encoder: JSONEncoder = {
        let e = JSONEncoder()
        e.keyEncodingStrategy = .convertToSnakeCase
        return e
    }()

    public static let decoder: JSONDecoder = {
        let d = JSONDecoder()
        d.keyDecodingStrategy = .convertFromSnakeCase
        d.dateDecodingStrategy = .custom { decoder in
            let s = try decoder.singleValueContainer().decode(String.self)
            if let date = parseISO8601(s) { return date }
            throw DecodingError.dataCorrupted(.init(codingPath: decoder.codingPath, debugDescription: "Bad date \(s)"))
        }
        return d
    }()

    /// .NET writes up to 7 fractional digits; trim to milliseconds before parsing.
    static func parseISO8601(_ s: String) -> Date? {
        var str = s
        if let dot = str.firstIndex(of: ".") {
            var end = str.index(after: dot)
            while end < str.endIndex, str[end].isNumber { end = str.index(after: end) }
            let digits = str[str.index(after: dot)..<end]
            str.replaceSubrange(str.index(after: dot)..<end, with: String(digits.prefix(3)).padding(toLength: 3, withPad: "0", startingAt: 0))
        }
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = f.date(from: str) { return d }
        f.formatOptions = [.withInternetDateTime]
        return f.date(from: str)
    }
}

public struct AgentInfo: Codable, Sendable, Equatable {
    public var apiVersion: Int
    public var agentId: String
    public var agentName: String
    public var hostname: String
    public var port: Int
    public var certSha256: String
    public var pairingOpen: Bool
    public var agentVersion: String
    public var maxUploadBytes: Int64?
    public var maxPages: Int?
    /// Plain IPP port the agent serves to iPhones/iPads (nil on older agents).
    public var airprintPort: Int?
    /// Whether the PC lets devices on the local network print without pairing (needed for iPhones).
    public var networkPrinting: Bool?
}

public struct PairRequest: Codable, Sendable {
    public var code: String
    public var clientName: String
}

public struct PairResponse: Codable, Sendable {
    public var clientId: String
    public var token: String
    public var agentId: String
    public var agentName: String
}

public struct ErrorResponse: Codable, Sendable {
    public var error: String
    public var message: String
    public var field: String?
}

public enum PrinterStatus: String, Codable, Sendable {
    case ready, busy, offline, error, paused, unknown
}

public struct PrinterSummary: Codable, Sendable, Identifiable, Hashable {
    public var id: String
    public var name: String
    public var isDefault: Bool
    public var status: PrinterStatus
    public var statusDetail: String?
}

public struct PrintersResponse: Codable, Sendable { public var printers: [PrinterSummary] }

public struct PaperSize: Codable, Sendable, Identifiable, Hashable {
    public var id: String
    public var name: String
    public var widthPt: Double
    public var heightPt: Double
}

public enum Orientation: String, Codable, Sendable, CaseIterable, Identifiable {
    case auto, portrait, landscape
    public var id: String { rawValue }
    public var label: String {
        switch self {
        case .auto: "Automatic (rotate each page to fit)"
        case .portrait: "Portrait"
        case .landscape: "Landscape"
        }
    }
}

public enum DuplexMode: String, Codable, Sendable, CaseIterable, Identifiable {
    case none, longEdge = "long_edge", shortEdge = "short_edge"
    public var id: String { rawValue }
    public var label: String {
        switch self {
        case .none: "One-sided"
        case .longEdge: "Two-sided (long edge)"
        case .shortEdge: "Two-sided (short edge)"
        }
    }
}

public struct PrinterCapabilities: Codable, Sendable, Equatable {
    public var printerId: String
    public var paperSizes: [PaperSize]
    public var defaultPaperSizeId: String?
    public var supportsDuplex: Bool
    public var supportsColor: Bool
    public var maxCopies: Int
    public var orientations: [Orientation]
}

public struct PrintOptions: Codable, Sendable, Equatable, Hashable {
    public var printerId: String
    public var copies: Int = 1
    public var pageRange: String?
    public var paperSizeId: String?
    public var orientation: Orientation = .auto
    public var duplex: DuplexMode = .none
    public var grayscale: Bool = false
    public var fileName: String?

    public init(printerId: String, copies: Int = 1, pageRange: String? = nil, paperSizeId: String? = nil,
                orientation: Orientation = .auto, duplex: DuplexMode = .none, grayscale: Bool = false, fileName: String? = nil) {
        self.printerId = printerId; self.copies = copies; self.pageRange = pageRange; self.paperSizeId = paperSizeId
        self.orientation = orientation; self.duplex = duplex; self.grayscale = grayscale; self.fileName = fileName
    }

    /// base64url(JSON) for the X-PrinterShare-Options header.
    public func headerValue() throws -> String {
        let json = try API.encoder.encode(self)
        return json.base64EncodedString()
            .replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }
}

public enum JobState: String, Codable, Sendable {
    case received, preparing, spooling
    case sentToWindows = "sent_to_windows"
    case printing, printed
    case leftQueue = "left_queue"
    case failed
    case cancelRequested = "cancel_requested"
    case cancelled
    case outcomeUnknown = "outcome_unknown"

    public var isFinal: Bool {
        switch self {
        case .printed, .leftQueue, .failed, .cancelled, .outcomeUnknown: true
        default: false
        }
    }

    public var label: String {
        switch self {
        case .received: "Received by PC"
        case .preparing: "Preparing"
        case .spooling: "Sending to Windows"
        case .sentToWindows: "Sent to Windows"
        case .printing: "Printing"
        case .printed: "Printed (reported by Windows)"
        case .leftQueue: "Finished in Windows (not confirmed)"
        case .failed: "Failed"
        case .cancelRequested: "Cancelling…"
        case .cancelled: "Cancelled"
        case .outcomeUnknown: "Unknown — check printer"
        }
    }
}

public struct JobStatus: Codable, Sendable, Equatable {
    public var jobId: String
    public var state: JobState
    public var message: String
    public var errorCode: String?
    public var printerId: String
    public var printerName: String?
    public var fileName: String?
    public var pagesToPrint: Int
    public var pagesSpooled: Int
    public var createdAt: Date
    public var updatedAt: Date
    public var isFinal: Bool
    public var duplicate: Bool
}

public struct JobsResponse: Codable, Sendable { public var jobs: [JobStatus] }

public enum CancelResult: String, Codable, Sendable {
    case cancelled
    case cancelRequestedBestEffort = "cancel_requested_best_effort"
    case tooLate = "too_late"
    case alreadyFinal = "already_final"
}

public struct CancelResponse: Codable, Sendable {
    public var result: CancelResult
    public var message: String
    public var job: JobStatus
}
