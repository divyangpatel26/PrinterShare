import PrinterShareCore
import SwiftUI

/// Add a PC, re-pair after a certificate change/revocation, or edit a PC's address.
/// Pairing is a two-step check: (1) connect and show the TLS certificate fingerprint for the user to compare with the
/// PC's tray app; (2) only after the user confirms, send the one-time code over a connection pinned to that fingerprint.
struct PairingSheet: View {
    let mode: PairingSheetMode
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss

    @State private var host = ""
    @State private var port = API.defaultPort
    @State private var info: AgentInfo?
    @State private var observedFingerprint: String?
    @State private var fingerprintConfirmed = false
    @State private var code = ""
    @State private var busy = false
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(title).font(.title2)
            Form {
                TextField("PC hostname or IP address", text: $host, prompt: Text("e.g. 192.168.1.23 or DESKTOP-ABC.local"))
                    .disabled(info != nil)
                TextField("Port", value: $port, format: .number.grouping(.never)).frame(maxWidth: 160)
                    .disabled(info != nil)
            }
            .formStyle(.grouped)

            if case .editAddress = mode {
                Text("The PC is still verified by its certificate, so changing the address keeps it secure.")
                    .font(.callout).foregroundStyle(.secondary)
            } else if let info, let fp = observedFingerprint {
                VStack(alignment: .leading, spacing: 8) {
                    Text("Found **\(info.agentName)** (\(info.hostname)). Compare this fingerprint with the one shown on the PC in PrinterShare > Status or Macs:")
                    Text(fp)
                        .font(.system(.body, design: .monospaced))
                        .textSelection(.enabled)
                        .padding(8)
                        .background(.quaternary, in: RoundedRectangle(cornerRadius: 6))
                    if case .repair(let pc) = mode, let old = try? KeychainStore().load(account: pc.id)?.pinnedFingerprint,
                       Fingerprint.normalize(old) != Fingerprint.normalize(fp) {
                        Label("This differs from the certificate you verified before. Continue only if you regenerated it or reinstalled the agent on the PC.",
                              systemImage: "exclamationmark.triangle").foregroundStyle(.orange).font(.callout)
                    }
                    Toggle("The fingerprint matches what the PC shows", isOn: $fingerprintConfirmed)
                    if fingerprintConfirmed {
                        TextField("6-digit pairing code from the PC", text: $code)
                            .font(.system(.title3, design: .monospaced))
                            .frame(maxWidth: 260)
                        if !info.pairingOpen {
                            Text("Pairing isn't open on the PC yet: click **Pair a Mac…** in its PrinterShare window.")
                                .font(.callout).foregroundStyle(.secondary)
                        }
                    }
                }
            } else {
                Text("Find the address on the PC: PrinterShare Agent > Status. The PC must be awake with the agent running. After pairing, the PC's printer is added to your Mac automatically.")
                    .font(.callout).foregroundStyle(.secondary)
            }

            if let error {
                Text(error).foregroundStyle(.red).font(.callout).fixedSize(horizontal: false, vertical: true)
            }

            HStack {
                if busy { ProgressView().controlSize(.small) }
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                primaryButton
            }
        }
        .padding(20)
        .frame(width: 560)
        .onAppear {
            switch mode {
            case .add: break
            case .repair(let pc), .editAddress(let pc): host = pc.host; port = pc.port
            }
        }
    }

    private var title: String {
        switch mode {
        case .add: "Add a Windows PC"
        case .repair(let pc): "Re-pair \(pc.name)"
        case .editAddress(let pc): "Edit address of \(pc.name)"
        }
    }

    @ViewBuilder private var primaryButton: some View {
        if case .editAddress(let pc) = mode {
            if error != nil {
                Button("Save Anyway") { model.updateAddress(pcId: pc.id, host: host, port: port); dismiss() }
            }
            Button("Save") { Task { await saveAddress(pc) } }
                .keyboardShortcut(.defaultAction).disabled(host.isEmpty || busy)
        } else if info == nil {
            Button("Connect") { Task { await connect() } }
                .keyboardShortcut(.defaultAction).disabled(host.trimmingCharacters(in: .whitespaces).isEmpty || busy)
        } else {
            Button("Pair") { Task { await pair() } }
                .keyboardShortcut(.defaultAction)
                .disabled(!fingerprintConfirmed || code.filter(\.isNumber).count != 6 || busy)
        }
    }

    private func connect() async {
        busy = true; error = nil
        defer { busy = false }
        do {
            // Unpinned ONLY to learn the fingerprint; no credentials are sent on this connection.
            let c = try AgentClient(host: host, port: port, pinnedFingerprint: nil)
            defer { c.invalidate() }
            let i = try await c.info()
            guard i.apiVersion == API.version else {
                error = "The PC runs API version \(i.apiVersion); this app needs version \(API.version). Update both apps."
                return
            }
            guard let fp = c.observedFingerprint, Fingerprint.normalize(fp) == Fingerprint.normalize(i.certSha256) else {
                error = "The certificate presented doesn't match what the agent reports. Something between this Mac and the PC is interfering; don't pair."
                return
            }
            info = i
            observedFingerprint = fp
        } catch {
            self.error = ErrorExplainer.message(for: error, host: host, port: port)
        }
    }

    private func pair() async {
        guard info != nil, let fp = observedFingerprint else { return }
        busy = true; error = nil
        defer { busy = false }
        do {
            let c = try AgentClient(host: host, port: port, pinnedFingerprint: fp)
            defer { c.invalidate() }
            let name = Host.current().localizedName ?? "Mac"
            let r = try await c.pair(code: code.filter(\.isNumber), clientName: name)
            let pc = PairedPC(id: r.agentId, name: r.agentName, host: host.trimmingCharacters(in: .whitespacesAndNewlines), port: port)
            if case .repair(let old) = mode, old.id != pc.id { await model.removePC(old) }
            // Saves credentials and adds the PC's printers to macOS right away.
            try await model.addOrReplacePC(pc, credentials: PairingCredentials(clientId: r.clientId, token: r.token, pinnedFingerprint: fp))
            dismiss()
        } catch {
            self.error = ErrorExplainer.message(for: error, host: host, port: port)
        }
    }

    private func saveAddress(_ pc: PairedPC) async {
        busy = true; error = nil
        defer { busy = false }
        // Verify the new address reaches the SAME agent (pinned certificate) before saving.
        do {
            guard let creds = try KeychainStore().load(account: pc.id) else { error = "No saved credentials; re-pair instead."; return }
            let c = try AgentClient(host: host, port: port, pinnedFingerprint: creds.pinnedFingerprint, token: creds.token)
            defer { c.invalidate() }
            let i = try await c.info()
            guard i.agentId == pc.id else { error = "That address belongs to a different PC (\(i.agentName))."; return }
            model.updateAddress(pcId: pc.id, host: host, port: port)
            dismiss()
        } catch {
            self.error = ErrorExplainer.message(for: error, host: host, port: port)
                + "\n\nIf the PC is off right now, you can Save Anyway; the certificate is still checked on every connection."
        }
    }
}
