# After the MVP

## Phase 2 — small additions on the same API
1. **Image printing (JPEG/PNG/HEIC).** Simplest robust path: convert on the Mac to a one‑page‑per‑image PDF with PDFKit/Core Graphics (keeps EXIF orientation, colour profile, and the agent unchanged). Add "fit / fill / actual size" as a new optional `scaling` option (API v1 stays compatible: unknown values rejected with `unsupported_setting`).
2. **Finder / Share integration.** The MVP already accepts drag‑and‑drop onto the window. Add:
   - `CFBundleDocumentTypes` for `com.adobe.pdf` (role *Viewer*, rank *Alternate*) + `.onOpenURL` so **Open With > PrinterShare** works;
   - a **Share extension** (new Xcode target, App Group shared with the app for the job store and a Keychain access group for credentials — this requires a signed Team ID, so move the Mac build from SwiftPM to an Xcode project at that point);
   - a **Services** menu item ("Print on Windows PC") as a lighter alternative to the extension.
3. **Automatic PC discovery.** Agent advertises `_printershare._tcp` (port, `agent_id`, API version in TXT) via Windows' built‑in DNS‑SD API (`DnsServiceRegister`, Windows 10 1809+); Mac browses with `NWBrowser` (needs `NSBonjourServices = ["_printershare._tcp"]` in Info.plist). Discovery only fills the address field; identity is still the pinned fingerprint, and manual entry stays. Also use discovery to auto‑update a PC's changed IP (matched by `agent_id` + fingerprint).
4. Nice to have: notifications when a job finishes or needs attention; Windows "keep awake while jobs pending" (`SetThreadExecutionState`); signed MSIX installer with auto‑update; per‑printer default options on the PC.

## Phase 3 — the regular Mac Print dialog (Preview, Safari, Word)
**Status: implemented** (agent IPP endpoint + "Add to Mac Printers" in the Mac app; see SETUP.md §8). Verified on this Mac with the real macOS print system against the mock printer. Still to do / verify:
- Bonjour advertisement: **implemented** (built‑in mDNS responder in the agent, `_ipps._tcp` + `_universal._sub`, AirPrint TXT incl. `URF`; Apple Raster accepted and converted to PDF). Verified on macOS 27.2 against the dev host: `dns-sd` browse/resolve, CUPS `lpinfo` discovery, `-m everywhere` add + print. **Not yet verified on Windows** (sharing UDP 5353 with the Windows DNS Client service) or in the System Settings dialog itself.
- Real Windows drivers: paper names/sizes, duplex and color reaching the driver from the Mac dialog; long jobs from Word; behaviour while the printer is offline.
- Other macOS versions (14 Sonoma, 15 Sequoia): self‑signed certificate acceptance and `-m everywhere` support.

The original design notes follow.

### Recommended: make the agent an IPP Everywhere (driverless) printer
macOS (CUPS) prints natively to **IPP Everywhere / AirPrint** printers without drivers. The agent would add an **IPPS** endpoint (e.g. `ipps://pc:8631/ipp/print/<printer>`) per shared queue:
- Implement the IPP/2.0 operations macOS uses: `Get-Printer-Attributes`, `Validate-Job`, `Print-Job` and/or `Create-Job` + `Send-Document`, `Get-Job-Attributes`, `Get-Jobs`, `Cancel-Job`, `Identify-Printer` (optional). Accept `application/pdf` (advertise it in `document-format-supported`) so macOS sends PDF and the existing render/print pipeline is reused; optionally `image/urf`/`image/pwg-raster` if some apps require raster.
- Map IPP attributes ↔ driver capabilities: `media-supported`/`media-col-database` from `PaperSizes`, `sides-supported` from `CanDuplex`, `print-color-mode-supported`, `copies-supported`, `page-ranges-supported`, `orientation-requested`, `print-scaling`.
- Map our job states to IPP `job-state` (pending, processing, completed, aborted, canceled) — keep "completed" honest the same way.
- Advertise with DNS‑SD `_ipps._tcp` + `_universal._sub` and the AirPrint TXT keys (`rp`, `pdl`, `URF`, `Color`, `Duplex`, `UUID`, `TLS`, `kind`, `air`), or let the user add it via **Add Printer > IP > Internet Printing Protocol – IPP** / `lpadmin -p WinPrinter -E -v ipps://… -m everywhere`.
- Authentication: IPP over TLS with `requesting-user-name` + HTTP Basic (`air=username,password`) — macOS prompts once and stores it in the Keychain — or restrict by source subnet. Pairing-code tokens don't map to CUPS directly.

Why not the alternatives:
- **Custom CUPS backend/filter on the Mac** (`/usr/libexec/cups/backend/…`): needs admin install, runs sandboxed as `_lp` (can't read the user's Keychain), and must survive macOS updates. Possible, but more fragile than driverless IPP.
- **Sharing the printer from Windows with SMB/LPD**: Windows "Internet Printing"/LPD give the Mac raw‑driver bytes, so the Mac would need a matching macOS driver — usually unavailable for USB‑only printers.

### Must be verified on real systems
- macOS versions you use (14, 15, 26/27): does CUPS accept the agent's **self‑signed certificate** for IPPS (macOS generally trusts on first use for AirPrint, but behaviour has changed between releases); is Local Network permission involved for `cupsd`; does `-m everywhere` succeed with our `Get-Printer-Attributes` response (`ipptool -tv ipps://… ipp-everywhere.test` from the PWG IPP sample tools is the conformance check).
- What PDFs Preview, Safari and Word actually submit (page size, rotation already applied, `print-scaling`, `orientation-requested`), and that duplex/paper/copies requested in the Mac dialog reach the Windows driver correctly.
- Each Windows driver: paper names/sizes reported by GDI vs. IPP `media` names, duplex support, behaviour when offline.
- Sleep/wake: CUPS will retry or pause the queue when the PC is unreachable; decide on the queue's `printer-error-policy`.

The MVP app keeps working alongside this; the IPP endpoint would be a second listener in the same agent, sharing the job manager and printing pipeline.
