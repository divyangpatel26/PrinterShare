import PrinterShareCore
import ServiceManagement
import SwiftUI

/// Setup + status only: which PC, is it reachable, which of its printers are available in the Mac's Print dialog.
struct BridgeView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        Group {
            if model.pcs.isEmpty {
                WelcomeView()
            } else {
                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        ForEach(model.pcs) { pc in PCCard(pc: pc) }
                        HowToPrint()
                    }
                    .padding(20)
                }
            }
        }
        .toolbar {
            ToolbarItem {
                Button { Task { await model.refreshAll() } } label: { Label("Refresh", systemImage: "arrow.clockwise") }
                    .help("Check the connection again")
            }
            ToolbarItem {
                Button { model.pairingSheet = .add } label: { Label("Add PC", systemImage: "plus") }
                    .help("Connect another Windows PC")
            }
        }
        .sheet(item: $model.pairingSheet) { mode in PairingSheet(mode: mode).environment(model) }
    }
}

struct WelcomeView: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        VStack(spacing: 16) {
            Image(systemName: "printer.dotmatrix").font(.system(size: 52)).foregroundStyle(.secondary)
            Text("Use your PC's printer from this Mac").font(.title2)
            VStack(alignment: .leading, spacing: 6) {
                Label("On the PC, start PrinterShare Agent and tick your printer under Printers.", systemImage: "1.circle")
                Label("On the PC, click Pair a Mac… to show a code.", systemImage: "2.circle")
                Label("Here, click Connect to PC and enter the PC's address and code.", systemImage: "3.circle")
            }
            .foregroundStyle(.secondary)
            Button("Connect to PC…") { model.pairingSheet = .add }
                .buttonStyle(.borderedProminent).controlSize(.large)
            Text("Afterwards the printer appears in the Print dialog of every app.")
                .font(.callout).foregroundStyle(.secondary)
        }
        .padding(40)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct PCCard: View {
    @Environment(AppModel.self) private var model
    let pc: PairedPC

    var body: some View {
        let state = model.state(of: pc)
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .firstTextBaseline) {
                StatusDot(state: state)
                VStack(alignment: .leading, spacing: 2) {
                    Text(pc.name).font(.title3.weight(.semibold))
                    Text("\(pc.host):\(String(pc.port)) · \(statusText(state))").font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                if model.busy.contains(pc.id) { ProgressView().controlSize(.small) }
                Menu {
                    Button("Check Now") { Task { await model.refresh(pc) } }
                    Button("Edit Address…") { model.pairingSheet = .editAddress(pc) }
                    Button("Re-pair…") { model.pairingSheet = .repair(pc) }
                    Divider()
                    Button("Disconnect and Remove Printers", role: .destructive) { Task { await model.removePC(pc) } }
                } label: { Image(systemName: "ellipsis.circle") }
                .menuStyle(.borderlessButton).fixedSize()
            }

            switch state {
            case .offline(let message):
                Notice(icon: "wifi.exclamationmark", color: .orange, text: message + "\n\nThe Mac keeps print jobs and sends them when the PC is back.")
            case .certificateChanged:
                Notice(icon: "lock.trianglebadge.exclamationmark", color: .red,
                       text: ErrorExplainer.message(for: AgentError.certificateChanged(expected: "", actual: ""), host: "", port: 0)) {
                    Button("Re-pair…") { model.pairingSheet = .repair(pc) }
                }
            case .unauthorized:
                Notice(icon: "person.crop.circle.badge.xmark", color: .red,
                       text: "The PC no longer accepts this Mac (it was removed there). Pair again with a new code.") {
                    Button("Re-pair…") { model.pairingSheet = .repair(pc) }
                }
            default: EmptyView()
            }

            let list = model.printers[pc.id] ?? []
            if !list.isEmpty {
                VStack(alignment: .leading, spacing: 8) {
                    ForEach(list) { p in
                        HStack(spacing: 10) {
                            Image(systemName: "printer").foregroundStyle(.secondary)
                            VStack(alignment: .leading, spacing: 1) {
                                Text(p.name)
                                Text(printerStatus(p)).font(.caption).foregroundStyle(p.status == .ready || p.status == .busy ? Color.secondary : Color.orange)
                            }
                            Spacer()
                            if model.systemQueue(for: p, on: pc) != nil {
                                Label("In Print dialog", systemImage: "checkmark.circle.fill").foregroundStyle(.green).font(.callout)
                            } else {
                                Text("Adding…").font(.callout).foregroundStyle(.secondary)
                            }
                        }
                    }
                }
                .padding(12)
                .background(.quaternary.opacity(0.4), in: RoundedRectangle(cornerRadius: 8))
            }
            if let msg = model.messages[pc.id] {
                Text(msg).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            if let relay = model.relayStatus[pc.id] {
                Label(relay, systemImage: "iphone.gen3").font(.callout).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(16)
        .background(.background, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(.quaternary))
    }

    private func statusText(_ s: Reachability) -> String {
        switch s {
        case .online: "Connected"
        case .checking, .unknown: "Checking…"
        case .offline: "Not reachable"
        case .certificateChanged: "Certificate changed"
        case .unauthorized: "Not paired"
        }
    }

    private func printerStatus(_ p: PrinterSummary) -> String {
        switch p.status {
        case .ready: "Ready"
        case .busy: p.statusDetail ?? "Busy"
        default: p.statusDetail ?? p.status.rawValue.capitalized
        }
    }
}

struct HowToPrint: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        @Bindable var model = model
        VStack(alignment: .leading, spacing: 12) {
        Toggle("Show the PC's printers to iPhones and iPads on this Mac's Wi‑Fi (when the PC is on another network)", isOn: $model.relayEnabled)
            .font(.callout)
        LoginItemToggle()
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: "info.circle").foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 4) {
                Text("To print, open any document (Preview, Safari, Word…), press ⌘P and choose the printer marked “on \(model.pcs.first?.name ?? "your PC")”.")
                Text("The PC must be awake with PrinterShare Agent running.").foregroundStyle(.secondary)
                Button("Open Printers & Scanners") { model.openPrintersSettings() }.buttonStyle(.link)
            }
            .font(.callout)
        }
        }
    }
}

/// "Open at Login" via SMAppService (macOS 13+), so the iPhone relay and printer sync run without remembering to start the app.
struct LoginItemToggle: View {
    @State private var enabled = SMAppService.mainApp.status == .enabled
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Toggle("Open PrinterShare at login", isOn: Binding(get: { enabled }, set: { on in
                do {
                    if on { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
                    error = nil
                } catch {
                    self.error = "Couldn't change: \(error.localizedDescription). Add it in System Settings > General > Login Items."
                }
                enabled = SMAppService.mainApp.status == .enabled
            }))
            .font(.callout)
            if let error { Text(error).font(.caption).foregroundStyle(.red) }
        }
    }
}

struct Notice<Actions: View>: View {
    let icon: String
    let color: Color
    let text: String
    @ViewBuilder var actions: () -> Actions

    init(icon: String, color: Color, text: String, @ViewBuilder actions: @escaping () -> Actions = { EmptyView() }) {
        self.icon = icon; self.color = color; self.text = text; self.actions = actions
    }

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: icon).foregroundStyle(color)
            Text(text).font(.callout).fixedSize(horizontal: false, vertical: true)
            Spacer()
            actions()
        }
        .padding(10)
        .background(color.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
    }
}
