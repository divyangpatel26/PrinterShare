import PrinterShareCore
import SwiftUI
import UniformTypeIdentifiers

struct MainView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        NavigationSplitView {
            PCListView()
                .navigationSplitViewColumnWidth(min: 200, ideal: 230)
        } detail: {
            if model.selectedPC == nil {
                WelcomeView()
            } else {
                VSplitView {
                    PrintPanel().frame(minHeight: 330)
                    JobsView().frame(minHeight: 160)
                }
            }
        }
        .sheet(item: $model.pairingSheet) { mode in
            PairingSheet(mode: mode).environment(model)
        }
    }
}

struct WelcomeView: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        VStack(spacing: 14) {
            Image(systemName: "printer.dotmatrix").font(.system(size: 48)).foregroundStyle(.secondary)
            Text("Print from this Mac to the printer on your Windows PC").font(.title2)
            VStack(alignment: .leading, spacing: 6) {
                Text("1. On the PC, start PrinterShare Agent and tick your printer under Printers.")
                Text("2. Add the Windows Firewall rule from the agent's Status tab.")
                Text("3. Click Pair a Mac… on the PC, then Add PC here.")
            }.foregroundStyle(.secondary)
            Button("Add PC…") { model.pairingSheet = .add }.buttonStyle(.borderedProminent)
        }.padding(40)
    }
}

struct PCListView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        List(selection: $model.selectedPCId) {
            Section("Windows PCs") {
                ForEach(model.pcs) { pc in
                    VStack(alignment: .leading, spacing: 2) {
                        Text(pc.name).fontWeight(.medium)
                        Text("\(pc.host):\(String(pc.port))").font(.caption).foregroundStyle(.secondary)
                        ReachabilityBadge(state: model.reachability[pc.id] ?? .unknown, name: "Online")
                    }
                    .tag(pc.id)
                    .contextMenu {
                        Button("Refresh") { Task { await model.refreshSelectedPC() } }
                        Button("Edit Address…") { model.pairingSheet = .editAddress(pc) }
                        Button("Re-pair…") { model.pairingSheet = .repair(pc) }
                        Divider()
                        Button("Remove", role: .destructive) { model.removePC(pc) }
                    }
                }
            }
        }
        .safeAreaInset(edge: .bottom) {
            HStack {
                Button { model.pairingSheet = .add } label: { Label("Add PC", systemImage: "plus") }
                Spacer()
                Button { Task { await model.refreshSelectedPC() } } label: { Image(systemName: "arrow.clockwise") }
                    .help("Check the PC again")
            }
            .buttonStyle(.borderless)
            .padding(8)
        }
    }
}

struct PrintPanel: View {
    @Environment(AppModel.self) private var model
    @State private var dropTargeted = false

    var body: some View {
        @Bindable var model = model
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                connectionBanner
                documentBox
                Form {
                    Picker("Printer", selection: $model.selectedPrinterId) {
                        if model.printers.isEmpty { Text("No shared printers").tag(String?.none) }
                        ForEach(model.printers) { p in
                            Text(p.name + (p.status == .ready ? "" : " — \(p.status.rawValue)")).tag(Optional(p.id))
                        }
                    }
                    if let p = model.selectedPrinter, p.status != .ready, p.status != .busy {
                        Label(p.statusDetail ?? "Printer status: \(p.status.rawValue)", systemImage: "exclamationmark.triangle")
                            .foregroundStyle(.orange).font(.callout)
                    }
                    if let msg = model.printersMessage { Text(msg).foregroundStyle(.secondary).font(.callout) }

                    Stepper(value: $model.copies, in: 1...(model.capabilities?.maxCopies ?? 99)) {
                        HStack { Text("Copies"); TextField("", value: $model.copies, format: .number).frame(width: 50) }
                    }
                    TextField("Pages", text: $model.pageRange, prompt: Text("All pages — or e.g. 1-3, 5"))
                    if let caps = model.capabilities {
                        if !caps.paperSizes.isEmpty {
                            Picker("Paper size", selection: $model.paperSizeId) {
                                ForEach(caps.paperSizes) { Text($0.name).tag(Optional($0.id)) }
                            }
                        }
                        Picker("Orientation", selection: $model.orientation) {
                            ForEach(caps.orientations) { Text($0.label).tag($0) }
                        }
                        if caps.supportsDuplex {
                            Picker("Two-sided", selection: $model.duplex) {
                                ForEach(DuplexMode.allCases) { Text($0.label).tag($0) }
                            }
                        }
                        if caps.supportsColor {
                            Toggle("Print in grayscale", isOn: $model.grayscale)
                        }
                    }
                }
                .formStyle(.grouped)
                .disabled(model.selectedPrinter == nil)

                footer
            }
            .padding()
        }
    }

    @ViewBuilder private var connectionBanner: some View {
        switch model.selectedReachability {
        case .offline(let message):
            Banner(icon: "wifi.exclamationmark", color: .orange, text: message) {
                Button("Retry") { Task { await model.refreshSelectedPC() } }
                if let pc = model.selectedPC { Button("Edit Address…") { model.pairingSheet = .editAddress(pc) } }
            }
        case .certificateChanged:
            Banner(icon: "lock.trianglebadge.exclamationmark", color: .red,
                   text: ErrorExplainer.message(for: AgentError.certificateChanged(expected: "", actual: ""), host: "", port: 0)) {
                if let pc = model.selectedPC { Button("Re-pair…") { model.pairingSheet = .repair(pc) } }
            }
        case .unauthorized:
            Banner(icon: "person.crop.circle.badge.xmark", color: .red,
                   text: "The PC no longer accepts this Mac (it was removed there). Pair again with a new code.") {
                if let pc = model.selectedPC { Button("Re-pair…") { model.pairingSheet = .repair(pc) } }
            }
        default: EmptyView()
        }
    }

    private var documentBox: some View {
        HStack(spacing: 14) {
            Image(systemName: "doc.richtext").font(.system(size: 34)).foregroundStyle(.secondary)
            if let doc = model.document {
                VStack(alignment: .leading, spacing: 3) {
                    Text(doc.fileName).font(.headline).lineLimit(1).truncationMode(.middle)
                    if doc.problem == nil {
                        let selected = PrintValidation.selectedPageCount(document: doc, range: model.pageRange)
                        Text("\(doc.pageCount) page\(doc.pageCount == 1 ? "" : "s") · \(ByteCountFormatter.string(fromByteCount: doc.byteSize, countStyle: .file))"
                             + (selected.map { $0 != doc.pageCount ? " · printing \($0)" : "" } ?? ""))
                            .foregroundStyle(.secondary)
                    }
                }
                Spacer()
                Button("Choose Another…") { model.openPanel() }
                Button { model.clearDocument() } label: { Image(systemName: "xmark.circle.fill") }.buttonStyle(.borderless)
            } else {
                Text("Drop a PDF here or").foregroundStyle(.secondary)
                Button("Choose PDF…") { model.openPanel() }
                Spacer()
            }
        }
        .padding(14)
        .background(RoundedRectangle(cornerRadius: 10).strokeBorder(dropTargeted ? Color.accentColor : .secondary.opacity(0.4),
                                                                    style: StrokeStyle(lineWidth: dropTargeted ? 2 : 1, dash: [5])))
        .dropDestination(for: URL.self) { urls, _ in
            guard let url = urls.first(where: { $0.pathExtension.lowercased() == "pdf" }) ?? urls.first else { return false }
            model.choose(url: url)
            return true
        } isTargeted: { dropTargeted = $0 }
    }

    private var footer: some View {
        let errors = model.validationErrors
        return VStack(alignment: .leading, spacing: 8) {
            ForEach(errors, id: \.self) { e in
                Label(e, systemImage: "exclamationmark.circle").foregroundStyle(.red).font(.callout)
            }
            HStack {
                if let msg = model.lastSendMessage { Text(msg).font(.callout).foregroundStyle(.secondary) }
                Spacer()
                if model.isSending { ProgressView().controlSize(.small) }
                Button("Print") { Task { await model.send() } }
                    .keyboardShortcut("p", modifiers: .command)
                    .buttonStyle(.borderedProminent)
                    .disabled(!errors.isEmpty || model.isSending)
            }
        }
    }
}

struct Banner<Actions: View>: View {
    let icon: String
    let color: Color
    let text: String
    @ViewBuilder let actions: () -> Actions

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: icon).foregroundStyle(color).font(.title3)
            Text(text).font(.callout).fixedSize(horizontal: false, vertical: true)
            Spacer()
            VStack(alignment: .trailing) { actions() }
        }
        .padding(10)
        .background(color.opacity(0.1), in: RoundedRectangle(cornerRadius: 8))
    }
}

struct JobsView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text("Jobs").font(.headline)
                Spacer()
                Button("Clear Finished") { model.clearFinishedJobs() }.buttonStyle(.borderless)
            }.padding(.horizontal).padding(.vertical, 8)
            List(model.jobsForSelectedPC) { job in
                JobRow(job: job, progress: model.uploadProgress[job.id])
            }
        }
    }
}

struct JobRow: View {
    @Environment(AppModel.self) private var model
    let job: LocalJob
    let progress: Double?

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Image(systemName: icon).foregroundStyle(color)
                Text(job.fileName).fontWeight(.medium).lineLimit(1).truncationMode(.middle)
                Text("→ \(job.printerName)").foregroundStyle(.secondary).lineLimit(1)
                Spacer()
                Text(job.stateLabel).font(.callout).foregroundStyle(color)
            }
            if let progress {
                ProgressView(value: progress) { Text("Uploading \(Int(progress * 100))%").font(.caption) }
            } else if let r = job.remote, r.state == .spooling {
                ProgressView(value: Double(r.pagesSpooled), total: Double(max(1, r.pagesToPrint))) {
                    Text("Sending pages to Windows: \(r.pagesSpooled)/\(r.pagesToPrint)").font(.caption)
                }
            }
            Text(job.message).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 12) {
                Text(job.createdAt.formatted(date: .abbreviated, time: .shortened)).font(.caption2).foregroundStyle(.tertiary)
                Text("\(job.pagesToPrint) page\(job.pagesToPrint == 1 ? "" : "s") × \(job.options.copies)").font(.caption2).foregroundStyle(.tertiary)
                Spacer()
                if job.phase == .uploadInterrupted || (job.phase == .remote && !job.isFinal) {
                    Button("Check Status") { Task { await model.checkStatus(job) } }
                }
                if job.phase == .notReceived {
                    Button("Send Again") { Task { await model.resend(job) } }
                }
                if job.phase == .remote, let s = job.remote?.state, !s.isFinal, s != .cancelRequested {
                    Button("Cancel") { Task { await model.cancel(job) } }
                }
            }
            .buttonStyle(.link)
            .font(.caption)
        }
        .padding(.vertical, 4)
    }

    private var icon: String {
        switch job.phase {
        case .uploading: "arrow.up.circle"
        case .uploadInterrupted: "questionmark.circle"
        case .notReceived: "arrow.uturn.backward.circle"
        case .rejected: "xmark.octagon"
        case .remote:
            switch job.remote?.state {
            case .printed: "checkmark.circle.fill"
            case .leftQueue: "checkmark.circle"
            case .failed: "xmark.octagon"
            case .outcomeUnknown: "questionmark.diamond"
            case .cancelled: "slash.circle"
            default: "printer"
            }
        }
    }

    private var color: Color {
        switch job.phase {
        case .rejected: .red
        case .uploadInterrupted, .notReceived: .orange
        case .uploading: .accentColor
        case .remote:
            switch job.remote?.state {
            case .printed: .green
            case .failed: .red
            case .outcomeUnknown: .orange
            case .cancelled, .leftQueue: .secondary
            default: .accentColor
            }
        }
    }
}
