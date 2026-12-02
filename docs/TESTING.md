# Testing

## What actually ran (on a MacBook, macOS 27.2, Apple Silicon, 2 Dec 2026)

| Check | How | Result |
|---|---|---|
| Agent core + HTTPS API + IPP + Bonjour + AirPrint + PWG/JPEG: 80 xUnit tests | `dotnet test --project windows/tests/PrinterShare.Agent.Tests` | **80/80 passed** |
| **iPhone (AirPrint)** | iOS 27.2 Simulator on this Mac, dev host with mock printers: Safari → Share → Print → Printer list showed all 3 printers with the PC name; options (colour, double‑sided, US Letter) read from the agent; **Print** delivered a PDF job that the agent rendered correctly | **passed** (simulator, not a physical iPhone) |
| **iPhone across two networks** (iPhone on 192.168.0.x, real PC on 192.168.1.x) | announcing the PC's printer on the phone's network made iOS (Simulator) list *HP Smart Tank 500 series* and read its options from the real PC — proves the phone can talk to the PC directly across the networks | **passed**; no page printed on the real HP |
| iPhone setup page / AirPrint profile from the agent | Simulator Safari opened `http://<agent>:47632/iphone`, page rendered, profile download prompt appeared; unit tests check the profile (address, port, printer paths, stable UUIDs, XML escaping, off‑switch) | page + download **passed**; **installing the profile on a real iPhone not verified** (the Simulator doesn't support AirPrint profiles) |
| **Android / Windows / ChromeOS formats & address** | `ipp://<agent>:<port>/ipp/print` with Apple's `ipptool`: Get-Printer-Attributes; Print-Job with **real PWG Raster** made by macOS's raster filter (sRGB and sGray, 6 pages) and a JPEG; generic IPP Everywhere client (`lpadmin -m everywhere` on that address) + print; 80 xUnit tests incl. PWG/JPEG conversion | **passed** |
| Android phone / Windows laptop themselves | — | **not tested** (no Android device/emulator or Windows machine here); they use the same IPP Everywhere path verified above |
| **Agent window (new UI)** | served by the dev host on this Mac and checked in a browser at 1100×760 and 760×620: Home (ready / needs attention states), device guides with QR, Printers sharing switches, Devices with Mac pairing code and countdown, Activity, Settings; access checks (no key → 401, foreign Host → 403, not served on network ports) also in xUnit | **passed**; the WebView2 host itself (`MainForm`) compiles but hasn't run on Windows |
| Bonjour discovery on macOS | dev host on this Mac; `dns-sd -B/-L/-G`, `lpinfo --include-schemes dnssd`, temporary `lpadmin -v dnssd://… -m everywhere` printer, `lp` print, printer removed | listed, resolved, added and printed (PDF arrived unchanged) without pairing |
| Windows tray app compiles | `dotnet build windows/src/PrinterShare.Agent.Windows` (cross-targeted from macOS) | builds, 0 warnings |
| Windows single-file publish | `dotnet publish … -r win-x64 --self-contained` | produced `PrinterShareAgent.exe` (~245 MB) |
| Swift unit tests (14 tests incl. parameterized cases) | `cd mac && swift test` | **passed** (end-to-end tests skipped unless run via the script) |
| **Real macOS print system** → agent | `scripts/e2e-mock.sh --system-printers`: adds a temporary CUPS printer with the app's own code, prints the sample with `lp` (two-sided), checks the agent printed all 6 pages and the retry policy, removes the printer | **passed**; also checked by hand: Apple's `ipptool`, `lpadmin -m everywhere` (no sudo), 2 copies + page range + A4, grayscale |
| Swift client ↔ .NET agent end‑to‑end | `scripts/e2e-mock.sh` | **passed** (several runs) |
| Mac app bundle | `mac/scripts/build-app.sh` → universal arm64+x86_64, ad‑hoc signed, `codesign --verify --strict` | valid; launched and stayed running |

### Covered by those automated tests
- **PDF rendering** (real PDFium): page count/sizes, render size, 90° rotation direction (top‑left marker ends bottom‑left), grayscale output, plus the mock printer writing every spooled side as PNG.
- **Page ranges**: valid forms, order preservation, out‑of‑range, backwards, empty items, duplicates, non‑digits (C# and Swift implementations, same cases).
- **Layout**: centring, fit to printable area, auto‑rotation of landscape pages, explicit orientation, scale‑up; mixed portrait/landscape job printed in the right order with the right rotation flags.
- **Successful printing path** through the mock queue: `received → … → printed`, temp file deleted.
- **Unsupported settings**: duplex on a simplex printer, unknown paper, copies 0, non‑shared or missing printer → specific 4xx errors, nothing spooled.
- **Invalid / encrypted / truncated / oversized / too many pages** PDFs (encrypted fixture made with PDFKit).
- **Pairing**: single‑use codes, expiry, 5 wrong guesses burn the code, per‑IP rate limit, separate tokens per Mac, token stored only as a hash, **revocation** (401 immediately; pending jobs cancelled).
- **Certificate pinning**: wrong pin refused (C# client and Swift client), fingerprint in `/v1/info` equals the TLS certificate.
- **Duplicate submissions**: same id + same doc/options → existing job, spool count stays 1; same id + different doc/options → 409.
- **Interrupted upload**: connection dropped mid‑body and checksum mismatch → no job stored, temp dir empty, status 404, retry with the same id prints once.
- **Agent restart**: `received` job re‑queued and printed once; job left in `spooling` → `outcome_unknown`; `spooling` job already complete in the Windows queue → `sent_to_windows` → `printed`; orphan temp files deleted.
- **Cancellation**: queued job cancelled reliably (never spooled); job mid‑spool stopped with "pages may still print"; offline‑queue job cancelled best‑effort.
- **Offline printer** (mock): job waits with "Printer is offline" and is not final.
- **macOS printing (IPP)**: message encoding incl. nested collections, PWG paper names, printer attributes per driver capability, Print-Job through the normal pipeline (copies, duplex, grayscale, A4), unsupported format/duplex, wrong/old/revoked keys, Get-Jobs, Cancel-Job.
- Driver failure after some pages → `outcome_unknown` (no automatic retry). Agent‑side collated copies when the driver can't do copies. Queue limit.

**None of this is a physical print.** The mock queue renders pages to PNG; an accepted upload or a mock "printed" state proves the protocol, not paper output.

## Installer checks
Done on macOS (no Windows/Wine available): `makensis` builds `PrinterShareAgent-Setup.exe` with no warnings; reading the built files shows the setup carries the logo icon (16–256 px) and requests administrator rights, and the app exe carries the same icon and runs `asInvoker` (no elevation).

Still to run on Windows:
1. **Clean install** (no previous version): UAC prompt appears; welcome page shows the logo; folder defaults to `C:\Program Files\PrinterShare Agent`; *Create a desktop shortcut* is checked; Finish › *Start PrinterShare Agent* starts it un‑elevated (Task Manager › Details › *Elevated* = No).
2. **Desktop shortcut**: on the Public desktop with the logo; opens the app. Repeat with a folder containing spaces (e.g. `C:\Program Files\My Apps\PrinterShare Agent`).
3. **Unchecked**: fresh install with the box unchecked creates no desktop shortcut.
4. **Upgrade from the old per‑user installer**: install the previous `PrinterShareAgent-Setup.exe`, turn on *Start when I sign in*, then run the new one: only one entry in Apps & features, the old folder in `%LOCALAPPDATA%\Programs` is gone, sign‑in start points to Program Files, shared printers and paired devices are still there.
5. **Upgrade over the new installer** with the box unchecked the second time: the desktop shortcut is removed and the choice is remembered on the next upgrade.
6. **Firewall**: `Get-NetFirewallRule -DisplayName "PrinterShare Agent*"` shows three rules pointing at the Program Files exe; a phone can print without clicking *Allow through firewall*.
7. **Uninstall** (Apps & features): shortcuts, firewall rules and the Program Files folder are removed; `%LOCALAPPDATA%\PrinterShare` remains.
8. **Logo**: setup file icon in Explorer, welcome and finish pages, header on inner pages, shortcuts, taskbar, Apps & features.

## Not run here — needs your PC, Mac and printer
The Windows tray app and `WindowsPrintBackend` (GDI printing, System.Printing status, DPAPI, firewall helper, sign‑in registration) were compiled but **never executed** — there is no Windows machine in this environment. I also couldn't drive the Mac app's UI with automation (only confirmed it launches), so the setup window and pairing sheet need a manual pass. The Mac app is now a bridge only (setup + status); its printer-sync code calls the same `SystemPrinters` functions that the system-print end‑to‑end test exercises.

### Manual test plan (≈20 minutes)
1. **Agent starts** — run `PrinterShareAgent.exe`. The header shows *Running*. The Devices page shows the PC address and port. Settings shows the certificate fingerprint. Settings › Log shows `API listening on 0.0.0.0:47631`.
2. **Printers** — your printer is listed with a sensible status; tick it.
3. **Firewall** — click *Add firewall rule (admin)…*; verify with `Get-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)"`. Network profile shows *Private*.
3b. **Add Printer (Bonjour)** — on the Mac: System Settings > Printers & Scanners > Add Printer. Your printer should be listed by its Windows printer name; *Use* should say Secure AirPrint/AirPrint. Add it and print the sample from Preview. Then untick *Show ticked printers on this network* on the PC: printing from that Mac printer now fails with “not authorized”, and the printer disappears from the Add list.
4. **Connect** — follow SETUP.md §6. Check the PC's Devices page lists the Mac and the Mac window shows your printer as *In Print dialog*. Try a wrong code once → "That code is wrong or expired".
5. **Physical test print (page order + layout)** — open `samples/printer-share-test.pdf` in Preview, ⌘P, choose your PrinterShare printer, all pages, one‑sided. Expect 6 sheets:
   - Sheets come out as pages **1, 2, 3, 4, 5, 6** (big grey number bottom‑right of each page).
   - Pages 3 and 5 (LANDSCAPE) are rotated to fit portrait paper and nothing is cut off; red square = page's top‑left corner.
   - Every page's black border is fully visible on all four sides and the page is centred.
6. **Page range + copies** — Preview: pages 2–3, copies 2 → 4 sheets: 2,3,2,3.
7. **Options** — if your printer supports them: Two‑Sided on pages 1‑4 (2 sheets, backs not upside‑down); Black & White on a color printer; a different paper size (e.g. A4) — confirm the driver honours it.
8. **Other apps** — print a web page from Safari and a document from Word.
9. **Offline printer** — switch the printer off (or unplug USB), print 1 page. The Mac's queue hands it to the PC; the PC's Activity page shows "Printer is offline". Switch the printer on: it prints once.
10. **PC asleep** — sleep the PC, print 1 page from Preview. The Mac's print queue shows it waiting/retrying (not paused). Wake the PC: it prints once.
11. **Agent restart** — quit the agent from the tray while a job waits (printer off makes this easy), restart it → the job prints once. Kill `PrinterShareAgent.exe` in Task Manager *during* "Sending to Windows" of a long job → the PC's Activity page shows *OutcomeUnknown*; nothing is reprinted automatically.
12. **Sync** — untick the printer on the PC, open PrinterShare on the Mac → it disappears from Printers & Scanners; tick it again → it comes back.
13. **Revocation** — remove the Mac on the PC → printing fails with "not authorized" and the Mac window shows *Not paired*; Re‑pair works with a new code and printing works again.
14. **Certificate change** — Settings → *Regenerate certificate…* → Mac shows the certificate‑changed notice; Re‑pair shows the new fingerprint and a warning that it differs.
15. **IP change** — change the PC's IP → Mac shows *Not reachable* → ⋯ > Edit Address… → printing works again without re‑adding the printer.
16. **Launch at sign‑in** — sign out/in on the PC; the tray icon returns and the Mac can print without touching the PC.
17. **Logs** — open `%LOCALAPPDATA%\PrinterShare\logs` and confirm no file contents, tokens or pairing codes appear.

Report anything in steps 5–10 together with the driver name/version: GDI drivers vary most in duplex, paper selection and status reporting.
