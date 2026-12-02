# PrinterShare

Print PDFs from a MacBook to a printer attached to a Windows PC (USB is fine; the printer needs no Wi‑Fi or AirPrint), over your home network. No cloud, no account, no port forwarding.

- **Windows agent** — a tray app (C#/.NET 10) with a colourful, simple window (status, printers, device setup with QR codes, activity, settings, shown through Edge WebView2). It runs as you, lists your printer queues, lets you share specific ones, pairs Macs, receives PDFs over HTTPS, renders pages with PDFium and prints through the existing Windows driver.
- **AirPrint / Bonjour** — the agent announces shared printers on the local network, so they appear in macOS **Add Printer** and in the **Print** screen of iPhones and iPads, like any AirPrint printer (switchable on the PC).
- **Mac app (optional)** — a small menu‑bar bridge: connect to the PC once (pairing code + fingerprint check) and it adds the PC's printer to macOS and keeps it in sync. You then print from the normal Print dialog of any app (Preview, Safari, Word…). The app itself doesn't print documents.

**Works with:** Mac (Add Printer / Print dialog), iPhone & iPad (AirPrint), Android (built‑in Default Print Service), Windows 10/11 laptops and Chromebooks/Linux (IPP Everywhere at `ipp://<PC>/ipp/print`). The agent accepts PDF, PWG Raster, Apple Raster, JPEG and PNG and prints everything through the PC's existing Windows driver.

Start here: **[docs/SETUP.md](docs/SETUP.md)** (step‑by‑step first run). Also: [architecture](docs/ARCHITECTURE.md) · [API v1](docs/API.md) · [testing & what was verified](docs/TESTING.md) · [roadmap incl. Mac Print dialog](docs/ROADMAP.md).

## How it works (short)
The Mac pairs once with a 6‑digit code shown on the PC after you compare the agent's certificate fingerprint on both screens; afterwards every connection is pinned to that certificate and authenticated with a per‑Mac token kept in the macOS Keychain. Each job carries a Mac‑generated id: resending the same id never prints twice. The PC stores job state so it can answer "did it print?" after reconnects or restarts, and says *unknown — check the printer* when it truly can't know.

## Requirements
| | Version used here | Notes |
|---|---|---|
| Windows | Windows 10 1809+ / 11, x64 or ARM64 | printer driver installed and test page OK |
| .NET SDK (to build the agent) | **10.0.404** (.NET 10 LTS) | Windows or macOS; self‑contained builds need no runtime on the PC. On a Mac without it: `curl -sSL https://dot.net/v1/dotnet-install.sh \| bash -s -- --channel 10.0` (installs to `~/.dotnet`, no admin), then `export PATH="$HOME/.dotnet:$PATH"` |
| macOS (to run the app) | 14 Sonoma or later | tested on macOS 27.2 |
| Xcode (to build the Mac app) | **Xcode 27.2**, Swift 6.4 | command‑line tools are enough; no Xcode project needed |

## Build, test and package

### Windows agent
```bash
cd windows
dotnet test --project tests/PrinterShare.Agent.Tests
```
```bash
dotnet build src/PrinterShare.Agent.Windows
```
Package (on Windows in PowerShell, or with `pwsh`/`dotnet` on macOS — cross‑publishing works):
```bash
dotnet publish src/PrinterShare.Agent.Windows -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ../artifacts/win-x64
```
- Use `-r win-arm64` for ARM PCs. `windows/publish.ps1 [-Rid win-arm64] [-FrameworkDependent]` wraps this; framework‑dependent output is small but needs the **.NET Desktop Runtime 10** on the PC.
- **Installer** (NSIS 3): after publishing, from `windows/` run `makensis setup.nsi` (on macOS/Linux: `LC_ALL=en_US.UTF-8 makensis setup.nsi`; without a UTF‑8 locale Homebrew's makensis crashes with `std::bad_alloc`). Output: `artifacts/win-x64/PrinterShareAgent-Setup.exe`.
  - Per‑machine install, asks for administrator rights, default folder `C:\Program Files\PrinterShare Agent` (`$PROGRAMFILES64`, so it follows the PC's actual Program Files location).
  - Wizard: Welcome (logo) › folder › **Create a desktop shortcut** (checked on a fresh install; upgrades keep your previous choice) › install › Finish with *Start PrinterShare Agent* (started as the signed‑in user, not elevated).
  - Start‑menu shortcut for all users; desktop shortcut on the shared (Public) desktop; both use the app logo. Apps & features entry with version, publisher and icon.
  - Adds the Windows Firewall rules (TCP 47631, 47632 + 631, UDP 5353; Private networks, local subnet only) for the installed exe, and removes them on uninstall.
  - Upgrades from the old per‑user installer: same uninstall identity; setup removes the old copy in `%LOCALAPPDATA%\Programs\PrinterShare Agent`, its Start‑menu shortcut and Apps entry, and moves *Start at sign‑in* to the new path. For other Windows accounts that had their own copy, the app does the same the first time they start it. Settings, paired devices and history (`%LOCALAPPDATA%\PrinterShare`) are kept.
  - Logo assets live in `windows/assets/` (`PrinterShare.ico`, `installer-welcome.bmp`, `installer-header.bmp`, `logo.svg`, `logo-512.png`); regenerate with `dotnet run --project tools/BrandAssets -- assets` from `windows/`.
- Portable output: `artifacts/win-x64/PrinterShareAgent.exe` (single file, ~245 MB self‑contained). Copy it to the PC.
- Optional signing to avoid SmartScreen warnings: `signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /a PrinterShareAgent.exe` with a code‑signing certificate.
- Run the agent without a printer (any OS) for development: `dotnet run --project src/PrinterShare.Agent.DevHost -- --share-all --pair` (mock printers write PNGs instead of printing).

### Mac app
```bash
cd mac
swift test
```
```bash
./scripts/build-dmg.sh
```
- Produces `mac/dist/PrinterShare-0.1.0.dmg` (drag‑to‑Applications installer) via `scripts/build-app.sh`, which builds `mac/dist/PrinterShare.app`, universal (arm64 + x86_64), Hardened Runtime, **ad‑hoc signed** (runs on the Mac that built it). Copy to `/Applications`.
- To distribute to another Mac: `SIGN_IDENTITY="Developer ID Application: Your Name (TEAMID)" ./scripts/build-app.sh`, then notarize:
  ```bash
  ditto -c -k --keepParent dist/PrinterShare.app dist/PrinterShare.zip
  ```
  ```bash
  xcrun notarytool submit dist/PrinterShare.zip --keychain-profile "notary" --wait
  ```
  ```bash
  xcrun stapler staple dist/PrinterShare.app
  ```
- macOS target choices: **not sandboxed** (Developer ID / local distribution), Hardened Runtime on, `NSLocalNetworkUsageDescription` set (macOS 15+ requires it and shows the Local Network prompt), ATS `NSAllowsLocalNetworking`. No entitlements are needed for outgoing LAN connections when not sandboxed. If you ever sandbox it (App Store), add `com.apple.security.network.client` and `com.apple.security.files.user-selected.read-only` and switch to security‑scoped bookmarks — see `mac/Resources/PrinterShare.entitlements`.

### Cross‑language end‑to‑end test (one Mac, no printer)
```bash
./scripts/e2e-mock.sh
```
Starts the real .NET agent with mock printers and runs the Swift client against it over HTTPS: pairing, pinning, upload, idempotency, status, validation, offline printer, page order and rotation. Add `--system-printers` to also print through the real macOS print system (temporarily adds and then removes a printer named `PrinterShare_TEST_E2E`).

## Licenses of dependencies
- PDFtoImage 5.4.0 — MIT · PDFium (via bblanchon.PDFium binaries) — BSD‑3‑Clause / Apache‑2.0 · SkiaSharp — MIT
- .NET, ASP.NET Core, WinForms — MIT · xUnit v3 — Apache‑2.0 (tests only)
- Mac app uses only Apple system frameworks (SwiftUI, PDFKit, CryptoKit, Security).

## Status
Automated tests pass for the agent core, the Mac core, the cross‑language protocol, and printing through the real macOS print system to the agent. The Windows tray app compiles but has **not yet been run on Windows**, and **no physical print has been made yet**. Follow the manual plan in [docs/TESTING.md](docs/TESTING.md) on your PC and printer to finish verifying the MVP.
