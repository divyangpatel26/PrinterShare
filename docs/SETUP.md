# First-time setup and everyday use

You need: the Windows PC with the printer connected and its driver installed, the MacBook, both on the same home Wi‑Fi (or the PC on Ethernet on the same router).

## 1. Confirm Windows can print (on the PC)
1. **Settings > Bluetooth & devices > Printers & scanners**, select your printer, **Print test page**.
2. Fix any problem here first (driver, cable, paper). PrinterShare prints through this same driver.
3. Note the printer's exact name.

## 2. Install and start the agent (on the PC)
1. Copy `PrinterShareAgent.exe` (see README "Packaging") to e.g. `C:\Users\<you>\Apps\PrinterShare\` (a folder you own, so updates don't need admin).
2. Double‑click it. Windows SmartScreen may warn about an unsigned app: **More info > Run anyway** (sign the exe to avoid this, see README).
3. The PrinterShare window opens and a printer icon appears in the notification area (you may need the **^** overflow arrow; drag it onto the taskbar to keep it visible).
4. On the **Status** tab: tick **Start PrinterShare Agent when I sign in to Windows**.
5. Important: the Mac can print **only while the PC is awake, you're signed in, and the agent is running**. If the PC sleeps, wake it first, or set **Settings > System > Power > Sleep** to *Never* when plugged in. Closing the window keeps the agent running; use the tray menu **Quit** to stop it.

## 3. Share one printer (on the PC)
**Printers** tab → tick your printer. Nothing is shared until you tick it. The status column shows Ready/Offline/Error.

## 4. Allow it through Windows Firewall (on the PC)
The agent listens on **TCP 47631** (HTTPS). Allow only that port, only for this program, only on **Private** networks, only from your **local subnet**.

- Easiest: **Status** tab → **Add firewall rule (admin)…** → approve the UAC prompt.
- Or run in an **elevated** PowerShell (replace the path):
  ```powershell
  New-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)" -Direction Inbound -Action Allow `
    -Protocol TCP -LocalPort 47631 -Profile Private -RemoteAddress LocalSubnet `
    -Program "C:\Users\<you>\Apps\PrinterShare\PrinterShareAgent.exe"
  ```
- If Windows shows its own "Allow access?" prompt on first start, allow **Private networks** only (untick Public).
- Your Wi‑Fi must be a **Private** network: **Settings > Network & internet > Wi‑Fi > (your network) > Network profile type: Private**. The Status tab shows the current profile in red if it's Public.
- Check / remove later:
  ```powershell
  Get-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)" | Get-NetFirewallAddressFilter
  Remove-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)"
  ```
No router port forwarding, cloud account or internet access is used.

## 5. Install the Mac app
Build it (README) or copy `PrinterShare.app` to `/Applications`, then open it. It lives in the **menu bar** (printer icon); choose **Open PrinterShare** for the window.
- If macOS says the app can't be checked for malware (unsigned/ad‑hoc build from another Mac): right‑click > **Open**, or **System Settings > Privacy & Security > Open Anyway**.
- The first time it connects to the PC, macOS asks to allow **Local Network** access: click **Allow**. (Change later in System Settings > Privacy & Security > Local Network.)

## 6. Pair the Mac (once)
1. On the PC: tray menu or **Macs** tab → **Pair a Mac…**. A 6‑digit code (valid 5 minutes, single use) and the certificate fingerprint appear.
2. On the Mac: **Add PC…** → enter the IP address shown on the PC's Status tab (e.g. `192.168.1.23`) or its name (`DESKTOP-ABC.local`) → **Connect**.
3. The Mac shows the fingerprint it received. **Compare it with the PC screen, character by character.** If they match, tick *The fingerprint matches*; if not, stop — something else answered.
4. Type the code → **Pair**. The PC now lists your Mac under **Macs**; the token and pinned fingerprint are in the Mac's Keychain.

## 7. Print a test PDF
1. Mac: drag `samples/printer-share-test.pdf` into the window (or **Choose PDF…**). It shows *6 pages*.
2. Pick your printer, leave Orientation **Automatic**, Pages empty (= all), Copies 1 → **Print** (⌘P).
3. Watch the job go *Uploading → Received by PC → Sending to Windows → Sent to Windows → Printing → Printed*. Some USB printers never report "printed"; then it ends at *Finished in Windows (not confirmed)* — check the paper.
4. Check the paper (see the physical test in TESTING.md).

## Everyday use
Open PrinterShare from the menu bar → drop a PDF → choose pages/options → Print. The last printer is remembered per PC.

## When something goes wrong
| You see | What to do |
|---|---|
| *No response from … (timed out)* | PC asleep/off or agent not running; IP changed (compare Status tab, then right‑click the PC → **Edit Address…**); firewall rule missing or network set to Public; guest Wi‑Fi / "AP/client isolation" on the router blocks device‑to‑device traffic — use the main network or turn isolation off. |
| *Reached … but nothing answered on port 47631* | The PC is up but the agent isn't running (start it) or the port is blocked/used by another app (Status tab shows "Port … already in use"). |
| *Can't find "DESKTOP-ABC.local"* | Use the IP address instead. |
| *macOS is blocking local network access* | System Settings > Privacy & Security > Local Network → enable PrinterShare. |
| *The PC's security certificate has changed* | Expected only if you regenerated the certificate or reinstalled the agent with a fresh data folder. Then right‑click the PC → **Re‑pair…**. Otherwise don't continue. |
| *This Mac isn't paired anymore* | It was removed on the PC. Re‑pair with a new code. |
| *Connection lost — status unknown* | Don't resend blindly. When the PC is reachable click **Check Status**. If the PC never got it you'll see **Send Again** (reuses the same job id, can't print twice). |
| *Unknown — check printer* | The agent stopped or the driver failed while handing pages to Windows. Look at the printer and the PC's print queue before printing again. |
| Job stuck *Waiting in the Windows queue: Printer is offline* | Turn the printer on / reconnect USB. In Windows, open the printer queue and untick **Use Printer Offline** if set. Cancel from the Mac if you no longer want it. |
| IP address keeps changing | Give the PC a DHCP reservation in your router, then Edit Address once. |
| Remove a Mac | PC → Macs → select → **Remove selected Mac…** (takes effect immediately). |
