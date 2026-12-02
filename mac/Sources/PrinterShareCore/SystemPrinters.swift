import Foundation

public struct PrintQueueInfo: Codable, Sendable, Equatable {
    public var printerId: String
    public var name: String
    public var path: String
}

public struct PrintQueueAccess: Codable, Sendable {
    public var key: String
    public var pathPrefix: String
    public var printers: [PrintQueueInfo]
}

/// Adds the PC's shared printers to macOS (CUPS) as driverless IPP printers, so they appear in System Settings >
/// Printers & Scanners and in every app's Print dialog. Uses /usr/sbin/lpadmin, which an admin user can run
/// without sudo; the "everywhere" model makes CUPS build the printer's options from the agent's IPP attributes.
public enum SystemPrinters {
    public struct CommandError: Error, LocalizedError {
        public let message: String
        public var status: Int32 = 1
        /// The tool crashed (e.g. lpadmin segfault, exit 139 / uncaught signal).
        public var crashed: Bool = false
        public var errorDescription: String? { message }
    }

    /// Device URI without "?query" (queues installed with the media fallback carry "?media=basic").
    public static func baseURI(_ uri: String) -> String { uri.split(separator: "?", maxSplits: 1).first.map(String.init) ?? uri }

    public static let basicMediaQuery = "?media=basic"

    /// Installs with the full paper list; if macOS's lpadmin crashes on it (a macOS bug with some driver paper
    /// lists), retries with the agent's list of common sizes. Returns true if the fallback was used.
    @discardableResult
    public static func installWithFallback(name: String, description: String, location: String, uri: String) async throws -> Bool {
        do {
            try await install(name: name, description: description, location: location, uri: uri)
            return false
        } catch let e as CommandError where e.crashed {
            try? await remove(name: name)
            try await install(name: name, description: description, location: location, uri: uri + basicMediaQuery)
            return true
        }
    }

    public static let queuePrefix = "PrinterShare_"

    /// CUPS queue names: letters, digits, underscore; max 127 bytes.
    public static func queueName(pcName: String, printerName: String) -> String {
        func slug(_ s: String) -> String {
            let mapped = s.unicodeScalars.map { CharacterSet.alphanumerics.contains($0) && $0.isASCII ? Character($0) : "_" }
            return String(mapped).split(separator: "_", omittingEmptySubsequences: true).joined(separator: "_")
        }
        return String((queuePrefix + slug(pcName) + "_" + slug(printerName)).prefix(127))
    }

    public static func deviceURI(host: String, port: Int, path: String) -> String {
        let h = host.contains(":") && !host.hasPrefix("[") ? "[\(host)]" : host
        return "ipps://\(h):\(port)\(path)"
    }

    /// Our queues currently installed: queue name → device URI.
    public static func installed() async -> [String: String] {
        guard let out = try? await run("/usr/bin/lpstat", ["-v"]) else { return [:] }
        var result: [String: String] = [:]
        for line in out.split(separator: "\n") {
            // "device for NAME: URI"
            guard line.hasPrefix("device for "), let colon = line.range(of: ": ") else { continue }
            let name = String(line[line.index(line.startIndex, offsetBy: 11)..<colon.lowerBound])
            guard name.hasPrefix(queuePrefix) else { continue }
            result[name] = String(line[colon.upperBound...])
        }
        return result
    }

    public static func install(name: String, description: String, location: String, uri: String) async throws {
        _ = try await run("/usr/sbin/lpadmin", [
            "-p", name, "-D", description, "-L", location, "-E", "-v", uri, "-m", "everywhere",
            "-o", "printer-is-shared=false",
            // If the PC is asleep or the agent isn't running, keep retrying instead of pausing the Mac's queue.
            "-o", "printer-error-policy=retry-current-job",
        ])
    }

    /// Points an existing queue at a new address (e.g. after the PC's IP changed). Keeps its options.
    public static func updateURI(name: String, uri: String) async throws {
        _ = try await run("/usr/sbin/lpadmin", ["-p", name, "-v", uri])
    }

    public static func remove(name: String) async throws {
        _ = try await run("/usr/sbin/lpadmin", ["-x", name])
    }

    /// Runs a command without a shell (arguments are passed verbatim) and returns stdout.
    static func run(_ path: String, _ args: [String]) async throws -> String {
        try await Task.detached {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: path)
            p.arguments = args
            var env = ProcessInfo.processInfo.environment
            env["LANG"] = "C"; env["LC_ALL"] = "C"
            p.environment = env
            let out = Pipe(), err = Pipe()
            p.standardOutput = out
            p.standardError = err
            try p.run()
            let stdout = out.fileHandleForReading.readDataToEndOfFile()
            let stderr = err.fileHandleForReading.readDataToEndOfFile()
            p.waitUntilExit()
            guard p.terminationStatus == 0 else {
                let msg = String(decoding: stderr, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                let tool = (path as NSString).lastPathComponent
                let crashed = p.terminationReason == .uncaughtSignal || p.terminationStatus >= 128
                throw CommandError(
                    message: crashed ? "macOS's \(tool) crashed while reading the printer's options (exit \(p.terminationStatus))."
                                     : friendly(msg, tool: tool) + " (exit \(p.terminationStatus))",
                    status: p.terminationStatus, crashed: crashed)
            }
            return String(decoding: stdout, as: UTF8.self)
        }.value
    }

    static func friendly(_ msg: String, tool: String) -> String {
        if msg.localizedCaseInsensitiveContains("forbidden") || msg.localizedCaseInsensitiveContains("not authorized") {
            return "macOS didn't allow adding printers for this user. Sign in with an administrator account, or add it in System Settings > Printers & Scanners."
        }
        if msg.localizedCaseInsensitiveContains("unable to connect") || msg.localizedCaseInsensitiveContains("timed out") {
            return "macOS couldn't reach the PC to read the printer's options. Make sure the PC is awake and the agent is running."
        }
        return msg.isEmpty ? "\(tool) failed." : msg
    }
}
