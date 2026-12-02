import CryptoKit
import Foundation
import os
import Security

public enum Fingerprint {
    /// SHA-256 of the DER certificate as 16 groups of 4 uppercase hex digits (same format as the Windows agent).
    public static func format(_ digest: some Sequence<UInt8>) -> String {
        let hex = digest.map { String(format: "%02X", $0) }.joined()
        return stride(from: 0, to: hex.count, by: 4).map { i in
            let s = hex.index(hex.startIndex, offsetBy: i)
            return String(hex[s..<hex.index(s, offsetBy: 4)])
        }.joined(separator: " ")
    }

    public static func of(certificateDER: Data) -> String { format(SHA256.hash(data: certificateDER)) }

    public static func normalize(_ s: String) -> String { s.uppercased().filter { $0.isHexDigit } }
}

public enum AgentError: Error, Sendable, Equatable {
    /// TLS identity differs from the one verified during pairing.
    case certificateChanged(expected: String, actual: String)
    case server(status: Int, code: String, message: String)
    case jobNotFound
    case network(URLError.Code, description: String, localNetworkDenied: Bool)
    case invalidResponse(String)
}

/// HTTPS client for one Windows agent. Trust is decided only by the pinned SHA-256 certificate fingerprint;
/// the system CA store and hostname are deliberately not used (the agent's certificate is self-signed).
public final class AgentClient: NSObject, URLSessionDelegate, Sendable {
    public let baseURL: URL
    private let pinnedFingerprint: String?
    private let token: String?
    private let observed = OSAllocatedUnfairLock<String?>(initialState: nil)

    /// - Parameter pinnedFingerprint: nil only for the first `info()` call during pairing, to learn the fingerprint
    ///   so the user can compare it with the PC. Never send credentials over an unpinned client.
    public init(host: String, port: Int = API.defaultPort, pinnedFingerprint: String?, token: String? = nil) throws {
        let trimmed = host.trimmingCharacters(in: .whitespacesAndNewlines)
        let hostPart = trimmed.contains(":") && !trimmed.hasPrefix("[") ? "[\(trimmed)]" : trimmed // IPv6 literal
        guard !trimmed.isEmpty, let url = URL(string: "https://\(hostPart):\(port)/") else {
            throw AgentError.invalidResponse("\"\(host)\" is not a valid hostname or IP address.")
        }
        baseURL = url
        self.pinnedFingerprint = pinnedFingerprint.map(Fingerprint.normalize)
        self.token = token
        super.init()
    }

    // Created on first use; the session retains its delegate (self) until invalidate().
    private let sessionLock = OSAllocatedUnfairLock<URLSession?>(initialState: nil)
    private var urlSession: URLSession {
        sessionLock.withLock { s in
            if let s { return s }
            let config = URLSessionConfiguration.ephemeral
            config.timeoutIntervalForRequest = 15
            config.timeoutIntervalForResource = 60 * 30
            config.waitsForConnectivity = false
            config.httpAdditionalHeaders = ["User-Agent": "PrinterShare-Mac/1"]
            let created = URLSession(configuration: config, delegate: self, delegateQueue: nil)
            s = created
            return created
        }
    }

    /// Fingerprint of the certificate presented in the most recent TLS handshake.
    public var observedFingerprint: String? { observed.withLock { $0 } }

    public func invalidate() { sessionLock.withLock { $0?.invalidateAndCancel(); $0 = nil } }

    // MARK: - TLS pinning

    public func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge) async
        -> (URLSession.AuthChallengeDisposition, URLCredential?) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust,
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first else {
            return (.performDefaultHandling, nil)
        }
        let fp = Fingerprint.of(certificateDER: SecCertificateCopyData(leaf) as Data)
        observed.withLock { $0 = fp }
        if let pinned = pinnedFingerprint, Fingerprint.normalize(fp) != pinned {
            return (.cancelAuthenticationChallenge, nil)
        }
        return (.useCredential, URLCredential(trust: trust))
    }

    // MARK: - Endpoints

    public func info() async throws -> AgentInfo { try await send("v1/info", auth: false) }

    public func pair(code: String, clientName: String) async throws -> PairResponse {
        precondition(pinnedFingerprint != nil, "Pair only over a pinned connection")
        return try await send("v1/pair", method: "POST", body: try API.encoder.encode(PairRequest(code: code, clientName: clientName)), auth: false)
    }

    public func printers() async throws -> [PrinterSummary] {
        let r: PrintersResponse = try await send("v1/printers")
        return r.printers
    }

    public func capabilities(printerId: String) async throws -> PrinterCapabilities {
        try await send("v1/printers/\(printerId)/capabilities")
    }

    /// Issues a new key for the macOS print system (invalidates the previous one for this Mac).
    public func printQueueAccess() async throws -> PrintQueueAccess { try await send("v1/print-queue-access", method: "POST") }

    public func status(jobId: String) async throws -> JobStatus { try await send("v1/jobs/\(jobId)") }

    public func recentJobs() async throws -> [JobStatus] {
        let r: JobsResponse = try await send("v1/jobs")
        return r.jobs
    }

    public func cancel(jobId: String) async throws -> CancelResponse {
        try await send("v1/jobs/\(jobId)/cancel", method: "POST")
    }

    /// Uploads the PDF. Idempotent for the same jobId + file + options: the agent returns the existing job.
    public func submit(jobId: String, file: URL, sha256: String, options: PrintOptions,
                       progress: @escaping @Sendable (Double) -> Void) async throws -> (JobStatus, created: Bool) {
        var req = request("v1/jobs/\(jobId)", method: "PUT", auth: true)
        req.setValue("application/pdf", forHTTPHeaderField: "Content-Type")
        req.setValue(sha256, forHTTPHeaderField: API.shaHeader)
        req.setValue(try options.headerValue(), forHTTPHeaderField: API.optionsHeader)
        let delegate = UploadProgressDelegate(progress)
        let (data, response) = try await perform { try await self.urlSession.upload(for: req, fromFile: file, delegate: delegate) }
        let status = try Self.check(data, response)
        return (try decode(data), status == 202)
    }

    // MARK: - Plumbing

    private func request(_ path: String, method: String = "GET", auth: Bool) -> URLRequest {
        var req = URLRequest(url: baseURL.appendingPathComponent(path))
        req.httpMethod = method
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        if auth, let token { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        return req
    }

    private func send<T: Decodable>(_ path: String, method: String = "GET", body: Data? = nil, auth: Bool = true) async throws -> T {
        var req = request(path, method: method, auth: auth)
        if let body {
            req.httpBody = body
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        let (data, response) = try await perform { try await self.urlSession.data(for: req) }
        _ = try Self.check(data, response)
        return try decode(data)
    }

    private func perform(_ op: () async throws -> (Data, URLResponse)) async throws -> (Data, URLResponse) {
        do {
            return try await op()
        } catch let e as URLError {
            if let pinned = pinnedFingerprint, let seen = observedFingerprint, Fingerprint.normalize(seen) != pinned,
               [.cancelled, .secureConnectionFailed, .serverCertificateUntrusted, .userCancelledAuthentication].contains(e.code) {
                throw AgentError.certificateChanged(expected: pinned, actual: seen)
            }
            throw AgentError.network(e.code, description: e.localizedDescription, localNetworkDenied: Self.isLocalNetworkDenial(e))
        }
    }

    static func isLocalNetworkDenial(_ e: URLError) -> Bool {
        // macOS reports a Local Network privacy denial as an unsatisfied path ("Local network prohibited").
        let text = "\(e.userInfo)" + ((e.userInfo[NSUnderlyingErrorKey] as? NSError).map { "\($0.userInfo)" } ?? "")
        return text.localizedCaseInsensitiveContains("local network prohibited")
            || text.localizedCaseInsensitiveContains("kNWErrorDomainPOSIX Code=65") && e.code == .notConnectedToInternet
    }

    @discardableResult
    static func check(_ data: Data, _ response: URLResponse) throws -> Int {
        guard let http = response as? HTTPURLResponse else { throw AgentError.invalidResponse("Not an HTTP response.") }
        if (200..<300).contains(http.statusCode) { return http.statusCode }
        if let err = try? API.decoder.decode(ErrorResponse.self, from: data) {
            if err.error == "job_not_found" { throw AgentError.jobNotFound }
            throw AgentError.server(status: http.statusCode, code: err.error, message: err.message)
        }
        throw AgentError.server(status: http.statusCode, code: "http_\(http.statusCode)",
                                message: "The PC answered with HTTP \(http.statusCode). Is this a PrinterShare agent?")
    }

    private func decode<T: Decodable>(_ data: Data) throws -> T {
        do { return try API.decoder.decode(T.self, from: data) }
        catch { throw AgentError.invalidResponse("Unexpected reply from the PC (\(error)). Update the Mac app or the agent.") }
    }
}

final class UploadProgressDelegate: NSObject, URLSessionTaskDelegate, Sendable {
    private let onProgress: @Sendable (Double) -> Void
    init(_ onProgress: @escaping @Sendable (Double) -> Void) { self.onProgress = onProgress }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                    totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        guard totalBytesExpectedToSend > 0 else { return }
        onProgress(Double(totalBytesSent) / Double(totalBytesExpectedToSend))
    }
}

public enum FileHasher {
    public static func sha256Hex(of url: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var hasher = SHA256()
        while let chunk = try handle.read(upToCount: 1 << 20), !chunk.isEmpty { hasher.update(data: chunk) }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }
}
