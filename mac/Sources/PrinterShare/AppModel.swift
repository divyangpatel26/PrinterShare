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

@MainActor @Observable
final class AppModel {
    // Paired PCs
    private(set) var pcs: [PairedPC] = []
    var selectedPCId: String? {
        didSet { if oldValue != selectedPCId { UserDefaults.standard.set(selectedPCId, forKey: "selectedPC"); Task { await refreshSelectedPC() } } }
    }
    private(set) var reachability: [String: Reachability] = [:]

    // Printers for the selected PC
    private(set) var printers: [PrinterSummary] = []
    var selectedPrinterId: String? {
        didSet {
            guard oldValue != selectedPrinterId else { return }
            rememberPrinter()
            Task { await loadCapabilities() }
        }
    }
    private(set) var capabilities: PrinterCapabilities?
    private(set) var printersMessage: String?

    // Document + options
    private(set) var document: DocumentInfo?
    var copies = 1
    var pageRange = ""
    var paperSizeId: String?
    var orientation: Orientation = .auto
    var duplex: DuplexMode = .none
    var grayscale = false

    // Jobs
    private(set) var jobs: [LocalJob] = []
    private(set) var uploadProgress: [String: Double] = [:]
    private(set) var isSending = false
    var lastSendMessage: String?

    var pairingSheet: PairingSheetMode?

    private let keychain = KeychainStore()
    private let pcStore = JSONFileStore<[PairedPC]>(fileName: "pcs.json")
    private let jobStore = JSONFileStore<[LocalJob]>(fileName: "jobs.json")
    private var pollTask: Task<Void, Never>?

    init() {
        pcs = pcStore.load() ?? []
        jobs = jobStore.load() ?? []
        // Anything that was mid-upload when the app quit has unknown status.
        for i in jobs.indices where jobs[i].phase == .uploading {
            jobs[i].phase = .uploadInterrupted
            jobs[i].message = "The app quit during upload. Check status when the PC is reachable."
        }
        selectedPCId = UserDefaults.standard.string(forKey: "selectedPC").flatMap { id in pcs.contains { $0.id == id } ? id : nil }
            ?? pcs.first?.id
        startPolling()
    }

    var selectedPC: PairedPC? { pcs.first { $0.id == selectedPCId } }
    var selectedPrinter: PrinterSummary? { printers.first { $0.id == selectedPrinterId } }
    var selectedReachability: Reachability { selectedPCId.flatMap { reachability[$0] } ?? .unknown }

    var options: PrintOptions? {
        guard let selectedPrinterId else { return nil }
        let range = pageRange.trimmingCharacters(in: .whitespaces)
        return PrintOptions(printerId: selectedPrinterId, copies: copies, pageRange: range.isEmpty ? nil : range,
                            paperSizeId: paperSizeId, orientation: orientation, duplex: duplex, grayscale: grayscale,
                            fileName: document?.fileName)
    }

    var validationErrors: [String] {
        var opts = options ?? PrintOptions(printerId: "")
        opts.pageRange = pageRange.isEmpty ? nil : pageRange
        opts.copies = copies
        var errors = PrintValidation.errors(document: document, printer: selectedPrinter, caps: capabilities, options: opts,
                                            agentInfo: { if case .online(let i) = selectedReachability { i } else { nil } }())
        if selectedPC == nil { errors.insert("Add your Windows PC first.", at: 0) }
        else if !selectedReachability.isOnline, selectedPrinter == nil { errors.insert("The PC isn't reachable right now.", at: 0) }
        return errors
    }

    var jobsForSelectedPC: [LocalJob] { jobs.filter { $0.pcId == selectedPCId }.sorted { $0.createdAt > $1.createdAt } }

    // MARK: - Clients

    func client(for pc: PairedPC) throws -> AgentClient {
        guard let creds = try keychain.load(account: pc.id) else {
            throw AgentError.server(status: 401, code: "unauthorized", message: "No saved credentials for this PC.")
        }
        return try AgentClient(host: pc.host, port: pc.port, pinnedFingerprint: creds.pinnedFingerprint, token: creds.token)
    }

    // MARK: - PCs

    func addOrReplacePC(_ pc: PairedPC, credentials: PairingCredentials) throws {
        try keychain.save(credentials, account: pc.id)
        if let i = pcs.firstIndex(where: { $0.id == pc.id }) {
            var updated = pc
            updated.lastPrinterId = pcs[i].lastPrinterId
            pcs[i] = updated
        } else {
            pcs.append(pc)
        }
        pcStore.save(pcs)
        selectedPCId = pc.id
        Task { await refreshSelectedPC() }
    }

    func updateAddress(pcId: String, host: String, port: Int) {
        guard let i = pcs.firstIndex(where: { $0.id == pcId }) else { return }
        pcs[i].host = host.trimmingCharacters(in: .whitespacesAndNewlines)
        pcs[i].port = port
        pcStore.save(pcs)
        Task { await refreshSelectedPC() }
    }

    func removePC(_ pc: PairedPC) {
        try? keychain.delete(account: pc.id)
        pcs.removeAll { $0.id == pc.id }
        pcStore.save(pcs)
        if selectedPCId == pc.id { selectedPCId = pcs.first?.id }
        printers = []
    }

    func refreshSelectedPC() async {
        guard let pc = selectedPC else { printers = []; capabilities = nil; return }
        reachability[pc.id] = .checking
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let info = try await c.info()
            guard info.agentId == pc.id else {
                reachability[pc.id] = .offline("A different PrinterShare PC (\(info.agentName)) answered at \(pc.host). Edit the address or re-pair.")
                return
            }
            let list = try await c.printers()
            reachability[pc.id] = .online(info)
            printers = list
            printersMessage = list.isEmpty ? "No printers are shared. On the PC, open PrinterShare > Printers and tick your printer." : nil
            if selectedPrinterId == nil || !list.contains(where: { $0.id == selectedPrinterId }) {
                selectedPrinterId = list.first(where: { $0.id == pc.lastPrinterId })?.id ?? list.first(where: \.isDefault)?.id ?? list.first?.id
            } else {
                await loadCapabilities()
            }
            await refreshJobStatuses(pc: pc, client: nil)
        } catch {
            reachability[pc.id] = ErrorExplainer.isCertificateChange(error) ? .certificateChanged
                : ErrorExplainer.isUnauthorized(error) ? .unauthorized
                : .offline(ErrorExplainer.message(for: error, host: pc.host, port: pc.port))
        }
    }

    private func rememberPrinter() {
        guard let id = selectedPrinterId, let i = pcs.firstIndex(where: { $0.id == selectedPCId }) else { return }
        pcs[i].lastPrinterId = id
        pcStore.save(pcs)
    }

    func loadCapabilities() async {
        guard let pc = selectedPC, let printerId = selectedPrinterId else { capabilities = nil; return }
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let caps = try await c.capabilities(printerId: printerId)
            guard printerId == selectedPrinterId else { return }
            capabilities = caps
            if let id = paperSizeId, !caps.paperSizes.contains(where: { $0.id == id }) { paperSizeId = nil }
            if paperSizeId == nil { paperSizeId = caps.defaultPaperSizeId }
            if !caps.supportsDuplex { duplex = .none }
            if !caps.supportsColor { grayscale = false }
            copies = min(max(1, copies), caps.maxCopies)
        } catch {
            capabilities = nil
            printersMessage = ErrorExplainer.message(for: error, host: pc.host, port: pc.port)
        }
    }

    // MARK: - Document

    func choose(url: URL) {
        let info = DocumentInfo.inspect(url)
        document = info
        pageRange = ""
        lastSendMessage = nil
    }

    func clearDocument() { document = nil; pageRange = "" }

    func openPanel() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.pdf]
        panel.allowsMultipleSelection = false
        panel.message = "Choose a PDF to print on your Windows PC"
        if panel.runModal() == .OK, let url = panel.url { choose(url: url) }
    }

    // MARK: - Sending

    func send() async {
        guard validationErrors.isEmpty, let pc = selectedPC, let doc = document, let opts = options,
              let printer = selectedPrinter else { return }
        isSending = true
        defer { isSending = false }
        let sha: String
        do { sha = try await Task.detached { try FileHasher.sha256Hex(of: doc.url) }.value }
        catch { lastSendMessage = "Couldn't read the file: \(error.localizedDescription)"; return }
        let pages = PrintValidation.selectedPageCount(document: doc, range: opts.pageRange) ?? doc.pageCount
        var job = LocalJob(id: UUID().uuidString.lowercased(), pcId: pc.id, fileName: doc.fileName, filePath: doc.url.path,
                           sha256: sha, options: opts, printerName: printer.name, pagesToPrint: pages)
        upsert(job)
        await submit(&job, pc: pc)
    }

    /// Resend after "not received" or "connection lost": always reuses the SAME job id, so the PC returns the
    /// existing job instead of printing twice if it did receive the first attempt.
    func resend(_ job: LocalJob) async {
        guard let pc = pcs.first(where: { $0.id == job.pcId }) else { return }
        var j = job
        let url = URL(fileURLWithPath: job.filePath)
        guard let sha = try? FileHasher.sha256Hex(of: url), sha == job.sha256 else {
            j.phase = .rejected
            j.message = "The original file was moved or changed, so this exact job can't be resent. Choose the file again and print it as a new job."
            upsert(j)
            return
        }
        j.phase = .uploading; j.message = "Uploading…"
        upsert(j)
        await submit(&j, pc: pc)
    }

    private func submit(_ job: inout LocalJob, pc: PairedPC) async {
        let id = job.id
        uploadProgress[id] = 0
        defer { uploadProgress[id] = nil }
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let (status, created) = try await c.submit(
                jobId: job.id, file: URL(fileURLWithPath: job.filePath), sha256: job.sha256, options: job.options) { [weak self] p in
                    Task { @MainActor in self?.uploadProgress[id] = p }
                }
            job.phase = .remote
            job.remote = status
            job.message = created ? status.message : "The PC already had this job: " + status.message
            lastSendMessage = created ? "Sent \(job.fileName) to \(pc.name)." : "The PC already had this job; nothing was printed twice."
        } catch {
            let message = ErrorExplainer.message(for: error, host: pc.host, port: pc.port)
            if case .network(let code, _, let denied) = error as? AgentError {
                let neverConnected = denied || [.cannotFindHost, .dnsLookupFailed, .cannotConnectToHost, .notConnectedToInternet].contains(code)
                job.phase = neverConnected ? .notReceived : .uploadInterrupted
                job.message = neverConnected
                    ? "Not sent: \(message)"
                    : "The connection dropped, so it's unknown whether the PC received this job. Use Check Status when the PC is reachable; resending reuses the same job id and can't print twice."
            } else if case .server(_, let code, _) = error as? AgentError, code == "upload_in_progress" {
                job.phase = .uploadInterrupted
                job.message = message
            } else {
                job.phase = .rejected
                job.message = message
            }
            lastSendMessage = job.message
            if ErrorExplainer.isCertificateChange(error) { reachability[pc.id] = .certificateChanged }
        }
        job.updatedAt = .now
        upsert(job)
    }

    func checkStatus(_ job: LocalJob) async {
        guard let pc = pcs.first(where: { $0.id == job.pcId }) else { return }
        var j = job
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let status = try await c.status(jobId: job.id)
            j.phase = .remote; j.remote = status; j.message = status.message
        } catch AgentError.jobNotFound {
            j.phase = .notReceived
            j.message = "The PC never fully received this job. It's safe to send it again."
        } catch {
            j.message = "Couldn't check status: " + ErrorExplainer.message(for: error, host: pc.host, port: pc.port)
        }
        j.updatedAt = .now
        upsert(j)
    }

    func cancel(_ job: LocalJob) async {
        guard let pc = pcs.first(where: { $0.id == job.pcId }) else { return }
        var j = job
        do {
            let c = try client(for: pc)
            defer { c.invalidate() }
            let r = try await c.cancel(jobId: job.id)
            j.phase = .remote; j.remote = r.job; j.message = r.message
        } catch {
            j.message = "Couldn't cancel: " + ErrorExplainer.message(for: error, host: pc.host, port: pc.port)
        }
        j.updatedAt = .now
        upsert(j)
    }

    func clearFinishedJobs() {
        jobs.removeAll { $0.isFinal || $0.phase == .notReceived }
        jobStore.save(jobs)
    }

    private func upsert(_ job: LocalJob) {
        if let i = jobs.firstIndex(where: { $0.id == job.id }) { jobs[i] = job } else { jobs.append(job) }
        if jobs.count > 200 { jobs = Array(jobs.sorted { $0.createdAt > $1.createdAt }.prefix(200)) }
        jobStore.save(jobs)
    }

    // MARK: - Polling

    private func startPolling() {
        pollTask = Task { [weak self] in
            var tick = 0
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(3))
                guard let self else { return }
                tick += 1
                if let pc = self.selectedPC {
                    if !self.selectedReachability.isOnline || tick % 10 == 0 {
                        // Re-check reachability periodically (PC may have woken up or IP fixed).
                        if tick % 5 == 0 || self.selectedReachability.isOnline { await self.refreshSelectedPC() }
                    } else {
                        await self.refreshJobStatuses(pc: pc, client: nil)
                    }
                }
            }
        }
    }

    /// Updates jobs the PC is still working on. Interrupted uploads are only checked when the user asks
    /// (or automatically here once the PC is back) — and never resent automatically.
    private func refreshJobStatuses(pc: PairedPC, client: AgentClient?) async {
        let active = jobs.filter { $0.pcId == pc.id && ($0.phase == .remote && !$0.isFinal || $0.phase == .uploadInterrupted) }
        guard !active.isEmpty, let c = try? client ?? self.client(for: pc) else { return }
        defer { if client == nil { c.invalidate() } }
        for job in active where uploadProgress[job.id] == nil {
            var j = job
            do {
                let s = try await c.status(jobId: job.id)
                j.phase = .remote; j.remote = s; j.message = s.message
            } catch AgentError.jobNotFound {
                if job.phase == .uploadInterrupted {
                    j.phase = .notReceived
                    j.message = "The PC never fully received this job. It's safe to send it again."
                }
            } catch { continue }
            if j != job { j.updatedAt = .now; upsert(j) }
        }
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
