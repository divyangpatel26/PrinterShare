# Testing

## What actually ran (on a MacBook, macOS 27.2, Apple Silicon, 2 Dec 2026)

| Check | How | Result |
|---|---|---|
| Agent core + HTTPS API: 49 xUnit tests | `dotnet test --project windows/tests/PrinterShare.Agent.Tests` (3 consecutive runs) | **49/49 passed** each run |
| Windows tray app compiles | `dotnet build windows/src/PrinterShare.Agent.Windows` (cross-targeted from macOS) | builds, 0 warnings |
| Windows single-file publish | `dotnet publish … -r win-x64 --self-contained` | produced `PrinterShareAgent.exe` (~245 MB) |
| Swift unit tests (11 tests, incl. 19 parameterized page-range cases) | `cd mac && swift test` | **passed** (the end-to-end test is skipped unless run via the script) |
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
- Driver failure after some pages → `outcome_unknown` (no automatic retry). Agent‑side collated copies when the driver can't do copies. Queue limit.

**None of this is a physical print.** The mock queue renders pages to PNG; an accepted upload or a mock "printed" state proves the protocol, not paper output.

## Not run here — needs your PC, Mac and printer
The Windows tray app and `WindowsPrintBackend` (GDI printing, System.Printing status, DPAPI, firewall helper, sign‑in registration) were compiled but **never executed** — there is no Windows machine in this environment. I also couldn't drive the Mac app's UI with automation (only confirmed it launches), so the pairing sheet and print window need a manual pass.

### Manual test plan (≈20 minutes)
1. **Agent starts** — run `PrinterShareAgent.exe`. Status tab shows *Running*, your IP, port 47631, a fingerprint. Log tab shows `API listening on 0.0.0.0:47631`.
2. **Printers** — your printer is listed with a sensible status; tick it.
3. **Firewall** — click *Add firewall rule (admin)…*; verify with `Get-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)"`. Network profile shows *Private*.
4. **Pair** — follow SETUP.md §6. Check the PC's Macs tab lists the Mac. Try a wrong code once → "That code is wrong or expired".
5. **Physical test print (page order + layout)** — print `samples/printer-share-test.pdf`, all pages, Automatic orientation, one‑sided. Expect 6 sheets:
   - Sheets come out as pages **1, 2, 3, 4, 5, 6** (big grey number bottom‑right of each page).
   - Pages 3 and 5 (LANDSCAPE) are rotated on portrait paper with their **top edge on the left side of the sheet**; red square = page's top‑left corner.
   - Every page's black border is fully visible on all four sides (fit to printable area, nothing clipped) and the page is centred.
   - Page 6 (A4) on Letter paper is fully visible, slightly reduced.
6. **Page range + copies** — pages `2-3,5`, copies 2 → 6 sheets: 2,3,5,2,3,5 (collated).
7. **Options** — if your printer supports them: two‑sided long edge on pages 1‑4 (2 sheets, backs not upside‑down); grayscale on a color printer; paper size switch (e.g. A4) — confirm the driver honours it or reports an error.
8. **Validation on the Mac** — type `0`, `7`, `3-1`, `1,,2` in Pages; each shows an error and Print is disabled. Drop the encrypted fixture `windows/tests/fixtures/encrypted.pdf` (password `secret`) → "password‑protected".
9. **Offline printer** — switch the printer off (or unplug USB), print 1 page. Expect *Sent to Windows* with "Waiting in the Windows queue: Printer is offline" (exact flag depends on the driver; some USB drivers only show it after a timeout). Cancel from the Mac → *Cancelled*. Switch the printer on: nothing prints. Repeat without cancelling: it prints when the printer comes back.
10. **Lost connection** — start a large PDF (50+ MB) and turn the Mac's Wi‑Fi off mid‑upload → *Connection lost — status unknown*. Turn Wi‑Fi on → *Check Status* → *Not received by PC* → *Send Again* → prints once.
11. **Agent restart** — quit the agent from the tray while a job is *Received* (printer off makes this easy), restart it → the job prints once. Kill `PrinterShareAgent.exe` in Task Manager *during* "Sending to Windows" of a long job → after restart the Mac shows *Unknown — check printer* (or *Sent to Windows* if Windows had the full job); nothing is reprinted automatically.
12. **Duplicate** — after a successful job, click *Check Status*; it doesn't print again. (Automated tests cover same‑id resubmission.)
13. **Revocation** — remove the Mac on the PC → Mac shows *Not paired*; Re‑pair works with a new code.
14. **Certificate change** — Status tab → *Regenerate certificate…* → Mac shows the certificate‑changed banner; Re‑pair shows the new fingerprint and a warning that it differs.
15. **IP change / sleep** — sleep the PC → Mac shows the "No response" guidance; wake it → it recovers within ~15 s. Change the PC's IP (or use the hostname) → *Edit Address…* keeps the pairing.
16. **Launch at sign‑in** — sign out/in; the tray icon returns and the Mac can print without opening the window.
17. **Logs** — open `%LOCALAPPDATA%\PrinterShare\logs` and confirm no file contents, tokens or pairing codes appear.

Report anything in steps 5–9 together with the driver name/version: GDI drivers vary most in duplex, paper selection and status reporting.
