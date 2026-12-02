import Darwin
import Foundation

/// Makes the PC's printers visible to iPhones/iPads on *this Mac's* network when the PC is on a different one
/// (e.g. a second router or an extender that isn't in bridge mode — Bonjour doesn't cross networks).
/// The Mac's own mDNSResponder announces each printer as an AirPrint service whose address is the PC's IP,
/// so the iPhone connects straight to the PC; nothing is routed through the Mac.
/// Uses Apple's /usr/bin/dns-sd proxy registration (-P), one process per printer, stopped when no longer wanted.
public final class IPhoneRelay: @unchecked Sendable {
    public struct Item: Hashable, Sendable {
        public var key: String          // stable id, e.g. pcId/printerId
        public var instanceName: String // shown on the iPhone
        public var hostLabel: String    // proxy host name label, without .local
        public var ip: String           // PC's IPv4 address
        public var port: Int            // agent's AirPrint (plain IPP) port
        public var txt: [String]        // key=value pairs

        public init(key: String, instanceName: String, hostLabel: String, ip: String, port: Int, txt: [String]) {
            self.key = key; self.instanceName = instanceName; self.hostLabel = hostLabel; self.ip = ip; self.port = port; self.txt = txt
        }

        var arguments: [String] {
            ["-P", instanceName, "_ipp._tcp,_universal", "local", String(port), "\(hostLabel).local", ip] + txt
        }
    }

    private let lock = NSLock()
    private var running: [String: (item: Item, process: Process)] = [:]

    public init() {
        // Announcements left behind by a previous run that was killed (they'd otherwise keep advertising).
        IPhoneRelay.killOrphans()
    }

    static func killOrphans() {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/pkill")
        p.arguments = ["-f", "dns-sd -P .*PrinterShare-.*-relay\\.local"]
        try? p.run()
        p.waitUntilExit()
    }

    public var activeKeys: Set<String> { lock.withLock { Set(running.keys) } }

    /// Announces exactly `items` among the keys with `prefix` (other prefixes are left alone).
    public func update(prefix: String, items: [Item]) {
        lock.withLock {
            let wanted = Dictionary(items.map { ($0.key, $0) }, uniquingKeysWith: { a, _ in a })
            for (key, entry) in running where key.hasPrefix(prefix) && wanted[key] != entry.item {
                entry.process.terminate()
                running[key] = nil
            }
            for (key, item) in wanted where running[key] == nil {
                let p = Process()
                p.executableURL = URL(fileURLWithPath: "/usr/bin/dns-sd")
                p.arguments = item.arguments
                p.standardOutput = FileHandle.nullDevice
                p.standardError = FileHandle.nullDevice
                do { try p.run(); running[key] = (item, p) } catch { /* dns-sd missing: nothing to announce */ }
            }
        }
    }

    public func stopAll() {
        lock.withLock {
            for entry in running.values { entry.process.terminate() }
            running.removeAll()
        }
    }

    deinit { stopAll() }

    // MARK: - Network helpers

    /// IPv4 address for a hostname or literal (nil if it can't be resolved).
    public static func resolveIPv4(_ host: String) -> String? {
        var addr = in_addr()
        if inet_pton(AF_INET, host, &addr) == 1 { return host }
        var hints = addrinfo(ai_flags: 0, ai_family: AF_INET, ai_socktype: SOCK_STREAM, ai_protocol: 0,
                             ai_addrlen: 0, ai_canonname: nil, ai_addr: nil, ai_next: nil)
        var res: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, nil, &hints, &res) == 0, let first = res else { return nil }
        defer { freeaddrinfo(res) }
        guard let sa = first.pointee.ai_addr else { return nil }
        var sin = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee }
        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &sin.sin_addr, &buf, socklen_t(INET_ADDRSTRLEN))
        return String(decoding: buf.prefix { $0 != 0 }.map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }

    /// True if `ip` is on the same IPv4 subnet as one of this Mac's active interfaces
    /// (then the PC's own Bonjour announcement already reaches iPhones here).
    public static func isOnLocalSubnet(_ ip: String) -> Bool {
        var target = in_addr()
        guard inet_pton(AF_INET, ip, &target) == 1 else { return false }
        var ifaddrs: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddrs) == 0 else { return false }
        defer { freeifaddrs(ifaddrs) }
        var cursor = ifaddrs
        while let ifa = cursor?.pointee {
            defer { cursor = ifa.ifa_next }
            guard let a = ifa.ifa_addr, a.pointee.sa_family == UInt8(AF_INET), let m = ifa.ifa_netmask,
                  (ifa.ifa_flags & UInt32(IFF_UP)) != 0, (ifa.ifa_flags & UInt32(IFF_LOOPBACK)) == 0 else { continue }
            let addr = a.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let mask = m.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            if addr & mask == target.s_addr & mask { return true }
        }
        return false
    }

    /// AirPrint TXT record for one printer (same keys the agent announces itself).
    public static func txt(printerId: String, printerName: String, pcName: String, color: Bool, duplex: Bool) -> [String] {
        var urf = "V1.4,CP1,IS1,MT1-2,OB10,PQ4,RS300,W8"
        if color { urf += ",SRGB24" }
        if duplex { urf += ",DM1" }
        return ["txtvers=1", "qtotal=1", "rp=ipp/print/\(printerId)", "ty=\(printerName)", "product=(PrinterShare)",
                "note=\(pcName)", "pdl=application/pdf,image/urf", "URF=\(urf)", "Color=\(color ? "T" : "F")",
                "Duplex=\(duplex ? "T" : "F")", "kind=document", "priority=50", "air=none",
                "Transparent=T", "Binary=T"]
    }

    /// DNS label for the proxy host: letters, digits, hyphens.
    public static func hostLabel(pcName: String) -> String {
        let safe = String(pcName.map { $0.isASCII && ($0.isLetter || $0.isNumber) ? $0 : "-" }).trimmingCharacters(in: CharacterSet(charactersIn: "-"))
        return "PrinterShare-\(safe.isEmpty ? "PC" : String(safe.prefix(40)))-relay"
    }
}
