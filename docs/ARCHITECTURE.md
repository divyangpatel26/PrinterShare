# Architecture

```
 MacBook (SwiftUI menu-bar app)                       Windows PC (tray app, runs as the signed-in user)
 ┌──────────────────────────────┐   HTTPS, LAN only   ┌──────────────────────────────────────────────┐
 │ PDF picker / drop, PDFKit    │  TLS, cert pinned   │ Kestrel API v1  ── pairing, bearer tokens     │
 │ page-range + option checks   │ ──────────────────▶ │ JobManager: idempotency, persisted state,    │
 │ AgentClient (URLSession)     │  PUT /v1/jobs/{id}  │   one worker, queue monitor, recovery        │
 │ Keychain: token + pin        │ ◀────────────────── │ PDFium (PDFtoImage) → page bitmaps           │
 │ local job history (JSON)     │   status polling    │ System.Drawing.Printing → printer driver     │
 └──────────────────────────────┘                     │ System.Printing → queue/job status           │
                                                      └───────────────┬──────────────────────────────┘
                                                                      │ USB
                                                                   printer
```

### Two ways in, one pipeline
1. **Any app's Print dialog** (the normal way) → macOS CUPS queue created by the Mac app (`lpadmin … -m everywhere`) → `POST /ipp/print/{printer}/{key}` (IPP). The agent behaves as a driverless PDF printer; macOS sends the app's PDF unchanged.

2. `PUT /v1/jobs/{id}` (REST, idempotent client job ids) — kept in the API and the Swift client library, but the Mac app no longer has its own print window; it is a setup/status bridge.

Both end in the same `JobManager` (validation, persisted state, PDFium rendering, Windows driver).

## Technology choices (verified December 2026)

| Piece | Choice | Why / notes |
|---|---|---|
| Windows runtime | **.NET 10 (LTS, supported to Nov 2028)** | .NET 8 support ended Nov 2026. Built with SDK 10.0.404. |
| Tray UI | WinForms `NotifyIcon` | Lightweight; UI thread only does UI. |
| HTTP server | ASP.NET Core Kestrel (shared framework) | HTTPS with an in-memory `X509Certificate2`, request-size limits, async streaming. |
| PDF rendering | **PDFtoImage 5.4.0 (MIT)** → PDFium via bblanchon.PDFium (BSD-3-Clause/Apache-2.0 PDFium) + SkiaSharp (MIT) | Maintained, cross-platform (lets tests run on macOS), detects encrypted PDFs. PDFium isn't thread-safe; all calls go through one lock. |
| Printing | `System.Drawing.Printing.PrintDocument` (GDI+) | Supported on Windows for desktop apps, **not** in services → the agent runs as the logged-in user. Enumerates the user's queues (`PrinterSettings.InstalledPrinters`), exposes `PaperSizes`, `CanDuplex`, `SupportsColor`, `MaximumCopies`. Pages are drawn as bitmaps so any GDI driver works and the printer never receives raw PDF. |
| Queue status | `System.Printing` (`PrintQueue`, `PrintSystemJobInfo`) | Offline/paper/error flags and per-job printed/deleted flags; best-effort cancel. |
| Mac app | Swift 6, SwiftUI `MenuBarExtra` + `Window`, macOS 14+ | Built with SwiftPM (Xcode 27.2 toolchain), universal arm64/x86_64. |
| macOS printing | CUPS driverless IPP (`ipps://`, model `everywhere`) | Verified on macOS 27.2: CUPS accepts the agent's self-signed certificate, builds the printer's options from its attributes, and an admin user can add the queue without sudo. |
| Mac crypto/storage | CryptoKit SHA-256, Keychain generic password, PDFKit | |

## Printing pipeline (per job)
1. Upload streamed to `%LOCALAPPDATA%\PrinterShare\spool\<random>.pdf` (directory ACL: current user, SYSTEM, Administrators only) while hashing; SHA-256 and length must match the headers.
2. Validation: `%PDF-` header, `%%EOF` trailer (catches truncated files PDFium would silently "repair"), PDFium open (encrypted → `encrypted_pdf`), page count ≤ limit, page range.
3. Worker: `preparing` → re-validate printer/options → persist **`spooling` before calling the spooler** → `PrintDocument.Print()` with `StandardPrintController` (no dialog).
4. Each `PrintPage`: printable area = `Graphics.VisibleClipBounds` (already in the paper's orientation); `LayoutCalculator` fits the PDF page preserving aspect ratio and centres it. In **Automatic** orientation the paper stays portrait and landscape pages are rotated 90° counter‑clockwise (top of page to the left), so mixed PDFs print correctly without per-page driver orientation switches. PDFium renders at min(printer DPI, 300) in the final pixel size; grayscale is applied in rendering *and* requested from the driver.
5. Copies: driver copies (collated) when `copies ≤ MaximumCopies`; otherwise the agent repeats the page sequence, inserting a blank back side between copies for odd-length duplex jobs.
6. After `Print()` returns: `sent_to_windows`; temp PDF deleted. A monitor polls the queue every 2 s by job document name (`PrinterShare <mac>-<job> <file>`) to move to `printing`/`printed`/`left_queue`.

## What happens if the agent crashes
| Crash point | Persisted state | On restart |
|---|---|---|
| During upload | nothing (temp file only) | temp file deleted; Mac gets `404` on status → safe to resend same id |
| After `received`, before spooling | `received`/`preparing` + PDF on disk | re-queued and printed once |
| **While `spooling`** (Windows may hold a partial or complete job) | `spooling` | If Windows' queue has a complete (non-spooling) job with our document name → `sent_to_windows`. Otherwise **`outcome_unknown`**: "may have printed partly or fully, check the printer". Never re-printed automatically. |
| Just after Windows accepted, before state saved | `spooling` | same as above — the queue lookup usually finds it; if the printer already finished and Windows removed it, `outcome_unknown` |
| After `sent_to_windows` | `sent_to_windows` | monitoring resumes; job not in queue → `left_queue` |

The Mac mirrors this: if the connection drops mid-request it shows **"Connection lost — status unknown"** and only offers *Check Status*. *Send Again* appears only after the PC confirms it never received the job, and it reuses the same job id, so even a wrong guess can't produce a second printout.

## Data on the PC (`%LOCALAPPDATA%\PrinterShare`)
`settings.json` (port, shared printers, limits), `clients.json` (paired Macs, token hashes), `jobs.json` (7-day job history), `agent-cert.bin` (DPAPI-protected PFX), `spool\` (temp PDFs), `logs\agent-YYYYMMDD.log` (14 days; job ids, sizes, page counts, error codes — no document contents, tokens, or pairing codes).

## Data on the Mac
Keychain item `local.printershare.mac.pairing` / account = agent id: `{client_id, token, pinned_fingerprint}`. `~/Library/Application Support/PrinterShare/pcs.json` (names, addresses, last printer) and `jobs.json` (job history incl. file path + SHA-256 for safe resends).

## Repository layout
```
README.md                 overview, build/packaging commands
docs/                     ARCHITECTURE, API, SETUP (step by step), TESTING, ROADMAP
samples/printer-share-test.pdf   6-page mixed-orientation physical test page
scripts/make-fixtures.swift      regenerates the sample + encrypted fixture
scripts/e2e-mock.sh              Swift client ↔ .NET agent end-to-end on one Mac
windows/
  PrinterShare.slnx, global.json, Directory.Build.props, publish.ps1
  src/PrinterShare.Agent.Core/     API, IPP printer endpoint, pairing, jobs, PDF engine, layout, mock printer (net10.0)
  src/PrinterShare.Agent.Windows/  tray app + WindowsPrintBackend (net10.0-windows)
  src/PrinterShare.Agent.DevHost/  console host with mock printer (any OS)
  tests/PrinterShare.Agent.Tests/  xUnit v3 unit + HTTPS integration tests
mac/
  Package.swift
  Sources/PrinterShareCore/  API client + pinning, models, page ranges, validation, Keychain, storage, macOS printer queues
  Sources/PrinterShare/      SwiftUI app (menu bar, main window, pairing sheet)
  Tests/PrinterShareCoreTests/  unit tests + end-to-end test (enabled by scripts/e2e-mock.sh)
  Resources/Info.plist, PrinterShare.entitlements
  scripts/build-app.sh       builds + signs dist/PrinterShare.app
```
