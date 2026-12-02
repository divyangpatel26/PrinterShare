import Foundation
import Security

/// Secrets for one paired PC, stored as a single Keychain item (kSecClassGenericPassword).
public struct PairingCredentials: Codable, Sendable, Equatable {
    public var clientId: String
    public var token: String
    /// The certificate fingerprint the user verified during pairing. Every connection is pinned to it.
    public var pinnedFingerprint: String
    /// Key embedded in this PC's macOS printer URLs (nil until "Add to Mac Printers" is used).
    public var printQueueKey: String?

    public init(clientId: String, token: String, pinnedFingerprint: String, printQueueKey: String? = nil) {
        self.clientId = clientId; self.token = token; self.pinnedFingerprint = pinnedFingerprint; self.printQueueKey = printQueueKey
    }
}

public struct KeychainStore: Sendable {
    public let service: String
    public init(service: String = "local.printershare.mac.pairing") { self.service = service }

    public enum KeychainError: Error, LocalizedError {
        case status(OSStatus)
        public var errorDescription: String? {
            if case .status(let s) = self {
                return "Keychain error \(s): \(SecCopyErrorMessageString(s, nil) as String? ?? "unknown")"
            }
            return nil
        }
    }

    public func save(_ creds: PairingCredentials, account: String) throws {
        let data = try JSONEncoder().encode(creds)
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let attrs: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
            kSecAttrLabel as String: "PrinterShare pairing (\(account))",
        ]
        var status = SecItemUpdate(query as CFDictionary, attrs as CFDictionary)
        if status == errSecItemNotFound {
            status = SecItemAdd(query.merging(attrs) { $1 } as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw KeychainError.status(status) }
    }

    public func load(account: String) throws -> PairingCredentials? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var out: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &out)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = out as? Data else { throw KeychainError.status(status) }
        return try JSONDecoder().decode(PairingCredentials.self, from: data)
    }

    public func delete(account: String) throws {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        let status = SecItemDelete(query as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw KeychainError.status(status) }
    }
}

/// Non-secret info about a paired PC (credentials live in the Keychain under `id`).
public struct PairedPC: Codable, Sendable, Identifiable, Equatable, Hashable {
    public var id: String            // agent id
    public var name: String
    public var host: String          // as the user typed it: hostname or IP
    public var port: Int
    public var lastPrinterId: String?
    public var pairedAt: Date

    public init(id: String, name: String, host: String, port: Int, lastPrinterId: String? = nil, pairedAt: Date = .now) {
        self.id = id; self.name = name; self.host = host; self.port = port; self.lastPrinterId = lastPrinterId; self.pairedAt = pairedAt
    }
}

/// Local view of a submitted job, kept so status can be checked after reconnecting or relaunching.
public struct LocalJob: Codable, Sendable, Identifiable, Equatable {
    public enum Phase: String, Codable, Sendable {
        case uploading
        /// Connection failed after the upload started; the PC may or may not have it. Check status.
        case uploadInterrupted
        /// PC confirmed it never received this job id. Safe to resend.
        case notReceived
        /// PC rejected the job (validation). Nothing printed.
        case rejected
        /// Remote state is authoritative.
        case remote
    }

    public var id: String            // client-generated job id (UUID)
    public var pcId: String
    public var fileName: String
    public var filePath: String
    public var sha256: String
    public var options: PrintOptions
    public var printerName: String
    public var pagesToPrint: Int
    public var phase: Phase
    public var remote: JobStatus?
    public var message: String
    public var createdAt: Date
    public var updatedAt: Date

    public var isFinal: Bool {
        switch phase {
        case .rejected: true
        case .remote: remote?.state.isFinal ?? false
        default: false
        }
    }

    public var stateLabel: String {
        switch phase {
        case .uploading: "Uploading"
        case .uploadInterrupted: "Connection lost — status unknown"
        case .notReceived: "Not received by PC"
        case .rejected: "Rejected"
        case .remote: remote?.state.label ?? "Unknown"
        }
    }

    public init(id: String, pcId: String, fileName: String, filePath: String, sha256: String, options: PrintOptions,
                printerName: String, pagesToPrint: Int) {
        self.id = id; self.pcId = pcId; self.fileName = fileName; self.filePath = filePath; self.sha256 = sha256
        self.options = options; self.printerName = printerName; self.pagesToPrint = pagesToPrint
        phase = .uploading; message = "Uploading…"; createdAt = .now; updatedAt = .now
    }
}

/// JSON files in ~/Library/Application Support/PrinterShare.
public struct JSONFileStore<T: Codable & Sendable>: Sendable {
    public let url: URL
    public init(fileName: String, directory: URL? = nil) {
        let dir = directory ?? FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("PrinterShare", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        url = dir.appendingPathComponent(fileName)
    }

    public func load() -> T? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder.iso.decode(T.self, from: data)
    }

    public func save(_ value: T) {
        guard let data = try? JSONEncoder.iso.encode(value) else { return }
        try? data.write(to: url, options: [.atomic])
    }
}

extension JSONEncoder {
    static let iso: JSONEncoder = { let e = JSONEncoder(); e.dateEncodingStrategy = .iso8601; e.outputFormatting = .prettyPrinted; return e }()
}
extension JSONDecoder {
    static let iso: JSONDecoder = { let d = JSONDecoder(); d.dateDecodingStrategy = .iso8601; return d }()
}
