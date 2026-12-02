# First-time setup and everyday use

You need: the Windows PC with the printer connected and its driver installed, the MacBook, both on the same home Wi‑Fi (or the PC on Ethernet on the same router).

## 1. Confirm Windows can print (on the PC)
1. **Settings > Bluetooth & devices > Printers & scanners**, select your printer, **Print test page**.
2. Fix any problem here first (driver, cable, paper). PrinterShare prints through this same driver.
3. Note the printer's exact name.

## 2. Install and start the agent (on the PC)
1. Copy `PrinterShareAgent-Setup.exe` to the Windows PC. If an older agent is running, right-click its tray icon and choose **Quit**.
2. Run setup under the Windows account that uses the printer. On the last screen, leave **Run PrinterShare Agent** selected and click **Finish**. You can reopen it from the Start menu.
3. The PrinterShare window opens and a printer icon appears in the notification area (you may need the **^** overflow arrow; drag it onto the taskbar to keep it visible).
4. On the **Settings** tab: tick **Start PrinterShare Agent when I sign in to Windows**.
5. Important: the Mac can print **only while the PC is awake, you're signed in, and the agent is running**. If the PC sleeps, wake it first, or set **Settings > System > Power > Sleep** to *Never* when plugged in. Closing the window keeps the agent running; use the tray menu **Quit** to stop it.

### The PrinterShare window
The tray icon opens the PrinterShare window: **Home** shows whether the printer is ready and how to connect each kind of device (with a QR code for phones); **Printers** turns sharing on per printer; **Devices** controls network printing and pairs Macs; **Activity** lists what was printed; **Settings** has start‑at‑sign‑in, the firewall button, this PC's details and the log.
The window uses Microsoft Edge WebView2 (built into Windows 11 and current Windows 10). If it's missing, the window offers to open the same page in your browser, or to install WebView2. The page is only reachable from this PC (127.0.0.1) and needs a key that changes every time PrinterShare starts.

## 3. Share one printer (on the PC)
**Printers** page → tick your printer. Nothing is shared until you tick it. The status column shows Ready/Offline/Error.

## 4. Allow it through Windows Firewall (on the PC)
The agent listens on **TCP 47631** (HTTPS printing from Macs), **TCP 47632** (AirPrint for iPhone/iPad, local network only, no API) and **UDP 5353** (Bonjour, so devices can find the printer). Allow only those ports, only for this program, only on **Private** networks, only from your **local subnet**.

- Easiest: **Settings** tab → **Add firewall rule (admin)…** → approve the UAC prompt.
- Or run in an **elevated** PowerShell (replace the path):
  ```powershell
  New-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)" -Direction Inbound -Action Allow `
    -Protocol TCP -LocalPort 47631 -Profile Private -RemoteAddress LocalSubnet `
    -Program "C:\Users\<you>\Apps\PrinterShare\PrinterShareAgent.exe"
  New-NetFirewallRule -DisplayName "PrinterShare Agent (iPhone AirPrint TCP 47632)" -Direction Inbound -Action Allow `
    -Protocol TCP -LocalPort 47632 -Profile Private -RemoteAddress LocalSubnet `
    -Program "C:\Users\<you>\Apps\PrinterShare\PrinterShareAgent.exe"
  New-NetFirewallRule -DisplayName "PrinterShare Agent (Bonjour UDP 5353)" -Direction Inbound -Action Allow `
    -Protocol UDP -LocalPort 5353 -Profile Private -RemoteAddress LocalSubnet `
    -Program "C:\Users\<you>\Apps\PrinterShare\PrinterShareAgent.exe"
  ```
  (If you added the rule with an earlier version, click **Add firewall rule (admin)…** again to get the Bonjour rule.)
- If Windows shows its own "Allow access?" prompt on first start, allow **Private networks** only (untick Public).
- Your Wi‑Fi must be a **Private** network: **Settings > Network & internet > Wi‑Fi > (your network) > Network profile type: Private**. The Settings page shows the current profile in red if it's Public.
- Check / remove later:
  ```powershell
  Get-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)" | Get-NetFirewallAddressFilter
  Remove-NetFirewallRule -DisplayName "PrinterShare Agent (TCP 47631)"
  ```
No router port forwarding, cloud account or internet access is used.

## 5a. Simplest: add the printer on the Mac like any network printer (no Mac app)
With **Show ticked printers on this network** turned on (PC → Printers page; on by default):
1. On the Mac: **System Settings > Printers & Scanners > Add Printer, Scanner or Fax…**
2. Your printer appears by its Windows printer name, for example *HP Smart Tank 500 series* (kind: Bonjour / Secure AirPrint). Select it; **Use** should show *Secure AirPrint* (or *AirPrint*). Click **Add**.
3. Print from any app with ⌘P.

Any Mac on your local network can do this without pairing — the same as an ordinary network printer. To restrict printing to paired Macs only, untick that option on the PC and use the Mac app below instead.

## 5b. iPhone / iPad
Same switch as 5a (*Show ticked printers on this network*). On the iPhone: open something (Safari page, photo, PDF) → **Share** → **Print** → **Printer** → choose *“HP … ”* (shown with the PC's name under it) → **Print**. No app needed on the phone. The iPhone must be on the same Wi‑Fi (not a guest network).

### iPhone on a different network than the PC (no Mac needed)
If the phone's Wi‑Fi is a different network from the PC (e.g. PC on 192.168.1.x, Wi‑Fi on 192.168.0.x — a second router, or an extender not in access‑point mode), Bonjour can't reach the phone. The agent handles this itself:
1. On the PC: PrinterShare Agent → **Connect** → *Connect a phone or tablet*: a QR code and a link like `http://192.168.1.5:47632/setup`.
2. On the iPhone: scan the code with the Camera (or type the link in Safari) → **Install printer on this iPhone** → **Allow** → Settings → **Profile Downloaded** → **Install**.
3. Print from any app: Share → Print → choose the printer. The phone talks straight to the PC.

Notes: the profile contains the PC's IP address — reserve it in your router (DHCP reservation) so it doesn't change; if it does, repeat steps 1–2. Remove the profile in Settings → General → VPN & Device Management. Simplest of all: set the second router/extender to access‑point (bridge) mode so everything is one network and no setup is needed.

## 5c. Android, Windows laptops, Chromebooks and other computers
The agent is a standard **IPP Everywhere** printer at `ipp://<PC IP>/ipp/print` (port 631), announced with Bonjour. The PC's **Connect** tab lists the printer address:

| Device | Same Wi‑Fi as the PC | Different network (or not found) |
|---|---|---|
| **Android 8+** | Settings › Connected devices › Connection preferences › Printing › **Default Print Service** = On; then Share › Print in any app | Default Print Service › ⋮ › **Add printer** › *Add printer by IP address* › PC's IP |
| **Windows 10/11 laptop** | Settings › Bluetooth & devices › Printers & scanners › **Add device** | *The printer that I want isn't listed* › *Select a shared printer by name* › `http://<PC IP>:631/ipp/print` |
| **Mac** | System Settings › Printers & Scanners › Add Printer | Add Printer › **IP** tab (globe icon) › Address = PC's IP, Protocol = **Internet Printing Protocol – IPP**, Queue = `ipp/print`; wait until **Use** shows *Secure AirPrint* / *AirPrint* (not *Generic PostScript Printer*), then **Add**. Terminal equivalent: `lpadmin -p HP -E -v ipp://<PC IP>/ipp/print -m everywhere` |
| **Chromebook / Linux** | Settings › Printers › Add (auto‑detected) | Add manually: Protocol IPP, Address = PC's IP, Queue = `ipp/print` |
| **iPhone / iPad** | Share › Print | QR code on the PC (§ above) |

Notes: `/ipp/print` is Windows' default printer if it's shared, otherwise the first shared printer; every shared printer also has its own address `ipp://<PC IP>/ipp/print/<id>` (listed by Bonjour). Click **Add firewall rule (admin)…** again after updating the agent so TCP 631 is allowed. If another program on the PC already uses port 631, the agent shows the fallback port on the Home page (Connect a device).

## 5. Install the Mac app (optional: paired Macs only)
Open `PrinterShare-0.1.0.dmg` and drag **PrinterShare** to **Applications**, then open it. It is a small bridge: it only connects your Mac to the PC and keeps the PC's printer in macOS. It lives in the **menu bar** (printer icon).
- If macOS says the app can't be checked for malware (ad‑hoc build from another Mac): right‑click > **Open**, or **System Settings > Privacy & Security > Open Anyway**.
- The first time it connects to the PC, macOS asks to allow **Local Network** access: click **Allow**. (Change later in System Settings > Privacy & Security > Local Network.)

## 6. Connect the Mac to the PC (once)
1. On the PC: tray menu or **Devices** tab → **Pair a Mac…**. A 6‑digit code (valid 5 minutes, single use) and the certificate fingerprint appear.
2. On the Mac: **Connect to PC…** → enter the IP address shown on the PC's Devices page (e.g. `192.168.1.23`) or its name (`DESKTOP-ABC.local`) → **Connect**.
3. The Mac shows the fingerprint it received. **Compare it with the PC screen, character by character.** If they match, tick *The fingerprint matches*; if not, stop — something else answered.
4. Type the code → **Pair**. The PC's shared printer is added to your Mac automatically; the window shows it as **In Print dialog** ✓. No password prompt is needed for an administrator account.

## 7. Print
1. Open `samples/printer-share-test.pdf` in Preview (or any document in any app) and press **⌘P**.
2. In **Printer**, choose *“your printer (on DESKTOP‑ABC)”*. Paper size, two‑sided, black & white and copies come from the Windows driver.
3. Click **Print**. macOS shows the job in its print queue (Dock icon); it leaves the queue once Windows has it.
4. Check the paper (see the physical test in TESTING.md).

Good to know:
- The PrinterShare app keeps things in sync while it runs: printers you tick or untick on the PC are added/removed on the Mac, and a changed PC address is picked up after **⋯ > Edit Address…**. Quitting the app doesn't remove the printer.
- If the PC is asleep when you print, macOS keeps the job and retries until the PC answers (the queue isn't paused).
- **⋯ > Disconnect and Remove Printers** removes the PC and its printers from the Mac.

How it works: the agent acts as a driverless (IPP) printer on the same HTTPS port 47631, so no extra firewall rule is needed. The printer's address contains a key issued to this Mac; removing the Mac on the PC stops it working.

## Everyday use
Print from any app with ⌘P and choose the printer marked “on <your PC>”. You don't need to open PrinterShare; just keep the PC awake with the agent running.

## When something goes wrong
| You see | What to do |
|---|---|
| *No response from … (timed out)* | PC asleep/off or agent not running; IP changed (compare the Devices page, then right‑click the PC → **Edit Address…**); firewall rule missing or network set to Public; guest Wi‑Fi / "AP/client isolation" on the router blocks device‑to‑device traffic — use the main network or turn isolation off. |
| *Reached … but nothing answered on port 47631* | The PC is up but the agent isn't running (start it) or the port is blocked/used by another app (the window header shows "Port … already in use"). |
| *Can't find "DESKTOP-ABC.local"* | Use the IP address instead. |
| *macOS is blocking local network access* | System Settings > Privacy & Security > Local Network → enable PrinterShare. |
| *The PC's security certificate has changed* | Expected only if you regenerated the certificate or reinstalled the agent with a fresh data folder. Then right‑click the PC → **Re‑pair…**. Otherwise don't continue. |
| *This Mac isn't paired anymore* | It was removed on the PC. Re‑pair with a new code. |
| Job stuck in the Windows queue / printer offline | Turn the printer on / reconnect USB. In Windows, open the printer queue and untick **Use Printer Offline** if set. Cancel it from the Mac's print queue or the PC's Activity page if you no longer want it. |
| IP address keeps changing | Give the PC a DHCP reservation in your router, then Edit Address once. |
| Printer not shown on the iPhone | Same checks as the row below, plus the firewall rule for **TCP 47632** (click *Add firewall rule (admin)…* again on the PC after updating). |
| Printer not listed under **Add Printer** | PC awake, agent running, printer ticked, *Show ticked printers on this network* on; firewall rule for **UDP 5353** added; Mac and PC on the same Wi‑Fi (not a guest network). If it still doesn't show, use the Mac app (§5–6), which adds the printer by IP address without Bonjour. |
| Printer missing from the Print dialog | Open PrinterShare with the PC awake; it re-adds missing printers within a few seconds (or click Refresh). Make sure the printer is ticked on the PC. |
| Print dialog job stays "Waiting"/"Unable to connect" | The PC is asleep, off, or the agent isn't running; macOS retries automatically once it's back. |
| Remove a Mac | PC → Macs → select → **Remove selected Mac…** (takes effect immediately). |
