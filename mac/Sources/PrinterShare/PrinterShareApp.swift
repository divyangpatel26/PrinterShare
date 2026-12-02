import AppKit
import PrinterShareCore
import SwiftUI

@main
struct PrinterShareApp: App {
    @State private var model = AppModel()

    var body: some Scene {
        Window("PrinterShare", id: "main") {
            MainView()
                .environment(model)
                .frame(minWidth: 820, minHeight: 560)
        }
        .defaultSize(width: 960, height: 680)

        MenuBarExtra {
            MenuBarView().environment(model)
        } label: {
            Image(systemName: model.jobs.contains { !$0.isFinal && $0.phase != .notReceived } ? "printer.dotmatrix.fill" : "printer")
        }
        .menuBarExtraStyle(.window)
    }
}

struct MenuBarView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("PrinterShare").font(.headline)
                Spacer()
                if let pc = model.selectedPC { ReachabilityBadge(state: model.selectedReachability, name: pc.name) }
            }
            Button {
                open()
                model.openPanel()
            } label: { Label("Print a PDF…", systemImage: "doc.richtext") }
            .disabled(model.selectedPC == nil)

            let recent = Array(model.jobs.sorted { $0.createdAt > $1.createdAt }.prefix(4))
            if !recent.isEmpty {
                Divider()
                Text("Recent jobs").font(.caption).foregroundStyle(.secondary)
                ForEach(recent) { job in
                    HStack {
                        Text(job.fileName).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text(job.stateLabel).font(.caption).foregroundStyle(job.isFinal ? .secondary : .primary)
                    }
                }
            }
            Divider()
            HStack {
                Button("Open PrinterShare") { open() }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
        }
        .padding(12)
        .frame(width: 320)
    }

    private func open() {
        openWindow(id: "main")
        NSApp.activate()
    }
}

struct ReachabilityBadge: View {
    let state: Reachability
    let name: String

    var body: some View {
        HStack(spacing: 4) {
            Circle().fill(color).frame(width: 8, height: 8)
            Text(label).font(.caption).foregroundStyle(.secondary).lineLimit(1)
        }
        .help(help)
    }

    private var color: Color {
        switch state {
        case .online: .green
        case .checking, .unknown: .gray
        case .offline: .orange
        case .certificateChanged, .unauthorized: .red
        }
    }

    private var label: String {
        switch state {
        case .online: name
        case .checking: "Checking…"
        case .unknown: name
        case .offline: "Not reachable"
        case .certificateChanged: "Certificate changed"
        case .unauthorized: "Not paired"
        }
    }

    private var help: String {
        if case .offline(let m) = state { return m }
        return label
    }
}
