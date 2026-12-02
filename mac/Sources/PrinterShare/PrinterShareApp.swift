import AppKit
import PrinterShareCore
import SwiftUI

/// PrinterShare for Mac is only a bridge: it pairs with the Windows PC and keeps that PC's printer in macOS.
/// Printing itself happens from any app's normal Print dialog.
@main
struct PrinterShareApp: App {
    @State private var model = AppModel()

    var body: some Scene {
        Window("PrinterShare", id: "main") {
            BridgeView()
                .environment(model)
                .frame(minWidth: 520, minHeight: 360)
        }
        .defaultSize(width: 600, height: 460)
        .windowResizability(.contentMinSize)

        MenuBarExtra {
            MenuBarView().environment(model)
        } label: {
            Image(systemName: model.anyProblem ? "printer.fill.and.paper.fill" : "printer")
        }
        .menuBarExtraStyle(.window)
    }
}

struct MenuBarView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("PrinterShare").font(.headline)
            Text(model.overallSummary).font(.callout).foregroundStyle(.secondary)
            ForEach(model.pcs) { pc in
                HStack {
                    StatusDot(state: model.state(of: pc))
                    Text(pc.name).lineLimit(1)
                    Spacer()
                    Text("\((model.printers[pc.id] ?? []).count) printer(s)").font(.caption).foregroundStyle(.secondary)
                }
            }
            Divider()
            HStack {
                Button(model.pcs.isEmpty ? "Set Up…" : "Open PrinterShare") {
                    openWindow(id: "main")
                    NSApp.activate()
                    if model.pcs.isEmpty { model.pairingSheet = .add }
                }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
            if !model.pcs.isEmpty {
                Text("Quitting is fine: the printer stays on your Mac. The app only re-checks the connection while it runs.")
                    .font(.caption2).foregroundStyle(.tertiary).fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(12)
        .frame(width: 300)
    }
}

struct StatusDot: View {
    let state: Reachability
    var body: some View {
        Circle().fill(color).frame(width: 9, height: 9)
    }
    private var color: Color {
        switch state {
        case .online: .green
        case .checking, .unknown: .gray
        case .offline: .orange
        case .certificateChanged, .unauthorized: .red
        }
    }
}
