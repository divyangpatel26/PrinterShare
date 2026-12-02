import AppKit
import Foundation
import Observation
import PrinterShareCore

enum Reachability: Equatable {
    case unknown, checking
    case online(AgentInfo)
    case offline(String)
    case certificateChanged
    case unauthorized

    var isOnline: Bool { if case .online = self { true } else { false } }
}

/// The Mac side of the bridge: pairs with the Windows PC and keeps the PC's shared printers installed in macOS,
/// so printing happens from the normal Print dialog of any app. The app itself never prints documents.
@MainActor @Observable
final class AppModel {
    private(set) var pcs: [PairedPC] = []
    private(set) var reachability: [String: Reachability] = [:]
    /// Printers each PC currently shares.
    private(set) var printers: [String: [PrinterSummary]] = [:]
    /// Our macOS printer queues: queue name -> device URI.
    private(set) var systemQueues: [String: String] = [:]
    private(set) var busy: Set<String> = []
    var messages: [String: String] = [:]

    var pairingSheet: PairingSheetMode?

    // iPhone/iPad relay (announces the PC's printers on this Mac's network when the PC is on another one)
    private let relay = IPhoneRelay()
    private var sigtermSource: DispatchSourceSignal?
    private var capsCache: [String: PrinterCapabilities] = [:]
    private(set) var relayStatus: [String: String] = [:]
    // Off by default: iPhones should talk to the PC agent directly (same network, or the agent's iPhone setup page).
    var relayEnabled: Bool = UserDefaults.standard.object(forKey: "relayForIPhone") as? Bool ?? false {
        didSet {
            UserDefaults.standard.set(relayEnabled, forKey: "relayForIPhone")
            Task { await refreshAll() }
        }
    }

    private let keychain = KeychainStore()
    private let pcStore = JSONFileStore<[PairedPC]>(fileName: "pcs.json")
    private var pollTask: Task<Void, Never>?

    init() {
        pcs = pcStore.load() ?? []
        let relay = self.relay
        NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: nil) { _ in
            relay.stopAll() // stop announcing printers when the app quits
        }
        // Also on SIGTERM (e.g. killed from Activity Monitor or a reinstall), which skips willTerminate.
        signal(SIGTERM, SIG_IGN)
        let term = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
        term.setEventHandler { relay.stopAll(); exit(0) }
        term.resume()
        sigtermSource = term
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                await self?.refreshAll()
                try? await Task.sleep(for: .seconds(30))
            }
        }
    }

    // MARK: - Status

    func state(of pc: PairedPC) -> Reachability { reachability[pc.id] ?? .unknown }

    /// The macOS printer name for one of the PC's printers, if it's installed.
    func systemQueue(for printer: PrinterSummary, on pc: PairedPC) -> String? {
        guard let key = credentials(pc)?.printQueueKey else { return nil }
        return systemQueues.first { SystemPrinters.baseURI($0.value).hasSuffix("/ipp/print/\(printer.id)/\(key)") }?.key
    }

    var overallSummary: String {
        if pcs.isEmpty { return "Not set up" }
        if !pcs.contains(where: { state(of: $0).isOnline }) { return "PC not reachable" }
        let installed = pcs.flatMap { pc in (printers[pc.id] ?? []).filter { systemQueue(for: $0, on: pc) != nil } }
        return installed.isEmpty ? "Connected" : "Ready — print with ⌘P in any app"
    }

    var anyProblem: Bool { pcs.contains { !state(of: $0).isOnline } }

    // MARK: - Refresh + automatic printer sync

    func refreshAll() async {
        systemQueues = await SystemPrinters.installed()
        for pc in pcs { await refresh(pc) }
    }

    func refresh(_ pc: PairedPC) async {
        if reachability[pc.id] == nil { reachability[pc.id] = .checking }
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let info = try await c.info()
            guard info.agentId == pc.id else {
                reachability[pc.id] = .offline("A different PrinterShare PC (\(info.agentName)) answered at \(pc.host). Use Edit Address or re-pair.")
                return
            }
            let list = try await c.printers()
            reachability[pc.id] = .online(info)
            printers[pc.id] = list
            await syncSystemPrinters(pc, shared: list, client: c)
            await updateRelay(pc, info: info, shared: list, client: c)
        } catch {
            relay.update(prefix: pc.id + "/", items: [])
            relayStatus[pc.id] = nil
            reachability[pc.id] = ErrorExplainer.isCertificateChange(error) ? .certificateChanged
                : ErrorExplainer.isUnauthorized(error) ? .unauthorized
                : .offline(ErrorExplainer.message(for: error, host: pc.host, port: pc.port))
        }
    }

    /// Makes macOS match what the PC shares: adds new printers, re-points moved ones, removes unshared ones.
    /// `forceNewKey` issues a fresh key (after pairing) and reinstalls everything with it.
    func syncSystemPrinters(_ pc: PairedPC, shared: [PrinterSummary], client c: AgentClient, forceNewKey: Bool = false) async {
        guard !busy.contains(pc.id), var creds = credentials(pc) else { return }
        busy.insert(pc.id)
        defer { busy.remove(pc.id) }
        do {
            let oldKey = creds.printQueueKey
            if forceNewKey || creds.printQueueKey == nil {
                creds.printQueueKey = try await c.printQueueAccess().key
                try keychain.save(creds, account: pc.id)
            }
            let key = creds.printQueueKey!
            systemQueues = await SystemPrinters.installed()
            let keys = [key, oldKey].compactMap { $0 }
            let mine = systemQueues.filter { q in keys.contains { SystemPrinters.baseURI(q.value).hasSuffix("/\($0)") } }

            var wanted: [String] = []
            var added: [String] = []
            for p in shared {
                let name = SystemPrinters.queueName(pcName: pc.name, printerName: p.name)
                let uri = SystemPrinters.deviceURI(host: pc.host, port: pc.port, path: "/ipp/print/\(p.id)/\(key)")
                wanted.append(name)
                if let existing = mine[name] {
                    if SystemPrinters.baseURI(existing) == uri { continue }
                    // Keep the media fallback if this queue needed it.
                    let query = existing.contains("?") ? SystemPrinters.basicMediaQuery : ""
                    try await SystemPrinters.updateURI(name: name, uri: uri + query)
                } else {
                    let usedFallback = try await SystemPrinters.installWithFallback(
                        name: name, description: "\(p.name) (on \(pc.name))", location: pc.name, uri: uri)
                    added.append(p.name + (usedFallback ? " (common paper sizes only)" : ""))
                }
            }
            for name in mine.keys where !wanted.contains(name) { try? await SystemPrinters.remove(name: name) }
            systemQueues = await SystemPrinters.installed()
            if !added.isEmpty {
                messages[pc.id] = "Added to your Mac: \(added.joined(separator: ", ")). Choose it in any app's Print dialog (⌘P)."
            } else if shared.isEmpty {
                messages[pc.id] = "The PC isn't sharing a printer yet. On the PC, open PrinterShare Agent > Printers and tick your printer."
            } else if messages[pc.id]?.hasPrefix("Couldn't") == true {
                messages[pc.id] = nil
            }
        } catch {
            messages[pc.id] = "Couldn't add the printer to macOS: " +
                ((error as? SystemPrinters.CommandError)?.message ?? ErrorExplainer.message(for: error, host: pc.host, port: pc.port))
        }
    }

    // MARK: - iPhone / iPad relay

    private func updateRelay(_ pc: PairedPC, info: AgentInfo, shared: [PrinterSummary], client c: AgentClient) async {
        let prefix = pc.id + "/"
        // Agents before 0.1.1 don't report these; their iPhone port is the main port + 1.
        let port = info.airprintPort ?? info.port + 1
        guard relayEnabled, info.networkPrinting != false, let ip = IPhoneRelay.resolveIPv4(pc.host) else {
            relay.update(prefix: prefix, items: [])
            relayStatus[pc.id] = info.networkPrinting == false
                ? "iPhones/iPads: turn on “Show ticked printers on this network” on the PC." : nil
            return
        }
        if IPhoneRelay.isOnLocalSubnet(ip) {
            // Same network: the PC announces its printers itself; a second announcement would duplicate them.
            relay.update(prefix: prefix, items: [])
            relayStatus[pc.id] = "iPhones/iPads on this Wi‑Fi see the printer directly."
            return
        }
        var items: [IPhoneRelay.Item] = []
        for p in shared {
            if capsCache[p.id] == nil { capsCache[p.id] = try? await c.capabilities(printerId: p.id) }
            let caps = capsCache[p.id]
            items.append(IPhoneRelay.Item(
                key: prefix + p.id, instanceName: p.name, hostLabel: IPhoneRelay.hostLabel(pcName: pc.name), ip: ip, port: port,
                txt: IPhoneRelay.txt(printerId: p.id, printerName: p.name, pcName: pc.name,
                                     color: caps?.supportsColor ?? true, duplex: caps?.supportsDuplex ?? false)))
        }
        relay.update(prefix: prefix, items: items)
        relayStatus[pc.id] = items.isEmpty ? nil
            : "The PC is on a different network (\(ip)), so this Mac shows its printer to iPhones/iPads on this Wi‑Fi while PrinterShare is running."
    }

    // MARK: - PCs

    func client(for pc: PairedPC) throws -> AgentClient {
        guard let creds = credentials(pc) else {
            throw AgentError.server(status: 401, code: "unauthorized", message: "No saved credentials for this PC.")
        }
        return try AgentClient(host: pc.host, port: pc.port, pinnedFingerprint: creds.pinnedFingerprint, token: creds.token)
    }

    private func credentials(_ pc: PairedPC) -> PairingCredentials? { try? keychain.load(account: pc.id) }

    /// Called after a successful pairing: saves credentials and puts the PC's printers into macOS right away.
    func addOrReplacePC(_ pc: PairedPC, credentials: PairingCredentials) async throws {
        var credentials = credentials
        if credentials.printQueueKey == nil { credentials.printQueueKey = self.credentials(pc)?.printQueueKey }
        try keychain.save(credentials, account: pc.id)
        if let i = pcs.firstIndex(where: { $0.id == pc.id }) { pcs[i] = pc } else { pcs.append(pc) }
        pcStore.save(pcs)
        reachability[pc.id] = .checking
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let list = try await c.printers()
            printers[pc.id] = list
            reachability[pc.id] = .online(try await c.info())
            await syncSystemPrinters(pc, shared: list, client: c, forceNewKey: true)
        } catch {
            await refresh(pc)
        }
    }

    func updateAddress(pcId: String, host: String, port: Int) {
        guard let i = pcs.firstIndex(where: { $0.id == pcId }) else { return }
        pcs[i].host = host.trimmingCharacters(in: .whitespacesAndNewlines)
        pcs[i].port = port
        pcStore.save(pcs)
        let pc = pcs[i]
        Task { await refresh(pc) } // the sync re-points the macOS printers at the new address
    }

    func removePC(_ pc: PairedPC) async {
        relay.update(prefix: pc.id + "/", items: [])
        relayStatus[pc.id] = nil
        if let key = credentials(pc)?.printQueueKey {
            systemQueues = await SystemPrinters.installed()
            for name in systemQueues.filter({ SystemPrinters.baseURI($0.value).hasSuffix("/\(key)") }).keys { try? await SystemPrinters.remove(name: name) }
        }
        try? keychain.delete(account: pc.id)
        pcs.removeAll { $0.id == pc.id }
        pcStore.save(pcs)
        printers[pc.id] = nil
        reachability[pc.id] = nil
        messages[pc.id] = nil
        systemQueues = await SystemPrinters.installed()
    }

    func openPrintersSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Print-Scan-Settings.extension") { NSWorkspace.shared.open(url) }
    }
}

enum PairingSheetMode: Identifiable {
    case add
    case repair(PairedPC)
    case editAddress(PairedPC)

    var id: String {
        switch self {
        case .add: "add"
        case .repair(let pc): "repair-\(pc.id)"
        case .editAddress(let pc): "edit-\(pc.id)"
        }
    }
}
