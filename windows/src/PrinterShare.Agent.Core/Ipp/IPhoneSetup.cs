using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using PrinterShare.Agent.Api;

namespace PrinterShare.Agent.Ipp;

/// <summary>
/// One-time iPhone/iPad setup served by the agent itself (no Mac involved): a small web page plus an
/// AirPrint configuration profile (PayloadType com.apple.airprint) that tells the phone the PC's address and the
/// printer paths. Needed when the phone and the PC are on different networks (Bonjour can't cross them);
/// on the same network the phone finds the printers by itself.
/// </summary>
public static class IPhoneSetup
{
    public const string PagePath = "/iphone";
    public const string ProfilePath = "/iphone/printershare.mobileconfig";

    /// <summary>Address the phone used to reach this PC (that's the one it can reach later, too).</summary>
    public static string ReachableAddress(IPAddress? local, string fallback)
    {
        if (local is null || IPAddress.IsLoopback(local)) return fallback;
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        return local.ToString();
    }

    public static string ProfileXml(string agentId, string pcName, string address, int port, IReadOnlyList<PrinterSummary> printers)
    {
        var sb = new StringBuilder();
        sb.Append("""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>PayloadType</key><string>Configuration</string>
              <key>PayloadVersion</key><integer>1</integer>

            """);
        sb.Append($"  <key>PayloadIdentifier</key><string>local.printershare.{X(agentId)}</string>\n");
        sb.Append($"  <key>PayloadUUID</key><string>{Uuid(agentId + "/profile")}</string>\n");
        sb.Append($"  <key>PayloadDisplayName</key><string>{X($"Printers on {pcName}")}</string>\n");
        sb.Append($"  <key>PayloadDescription</key><string>{X($"Adds the printers shared by PrinterShare Agent on {pcName} ({address}) to this iPhone/iPad, so they appear when you tap Print.")}</string>\n");
        sb.Append("  <key>PayloadOrganization</key><string>PrinterShare</string>\n");
        sb.Append("  <key>PayloadRemovalDisallowed</key><false/>\n");
        sb.Append("  <key>PayloadContent</key>\n  <array>\n    <dict>\n");
        sb.Append("      <key>PayloadType</key><string>com.apple.airprint</string>\n");
        sb.Append("      <key>PayloadVersion</key><integer>1</integer>\n");
        sb.Append($"      <key>PayloadIdentifier</key><string>local.printershare.{X(agentId)}.airprint</string>\n");
        sb.Append($"      <key>PayloadUUID</key><string>{Uuid(agentId + "/airprint")}</string>\n");
        sb.Append($"      <key>PayloadDisplayName</key><string>{X("AirPrint printers")}</string>\n");
        sb.Append("      <key>AirPrint</key>\n      <array>\n");
        foreach (var p in printers)
        {
            sb.Append("        <dict>\n");
            sb.Append($"          <key>IPAddress</key><string>{X(address)}</string>\n");
            sb.Append($"          <key>ResourcePath</key><string>{X($"ipp/print/{p.Id}")}</string>\n");
            sb.Append($"          <key>Port</key><integer>{port}</integer>\n");
            sb.Append("          <key>ForceTLS</key><false/>\n");
            sb.Append("        </dict>\n");
        }
        sb.Append("      </array>\n    </dict>\n  </array>\n</dict>\n</plist>\n");
        return sb.ToString();
    }

    public static string PageHtml(string pcName, string address, IReadOnlyList<PrinterSummary> printers)
    {
        var list = printers.Count == 0
            ? "<p class=warn>No printers are shared yet. On the PC, open PrinterShare Agent &gt; Printers and tick your printer, then reload this page.</p>"
            : "<ul>" + string.Concat(printers.Select(p => $"<li>{H(p.Name)}</li>")) + "</ul>";
        var button = printers.Count == 0 ? "" : $"<a class=btn href=\"{ProfilePath}\">Install printer on this iPhone</a>";
        return $$"""
            <!doctype html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>PrinterShare – {{H(pcName)}}</title>
            <style>
              body{font:17px -apple-system,system-ui,sans-serif;margin:24px;color:#111;background:#f4f4f7}
              .card{background:#fff;border-radius:14px;padding:20px;max-width:520px;margin:auto}
              h1{font-size:22px;margin:0 0 6px} .muted{color:#666;font-size:15px}
              .btn{display:block;text-align:center;background:#0a7aff;color:#fff;text-decoration:none;padding:14px;border-radius:12px;font-weight:600;margin:18px 0}
              ol{padding-left:20px} li{margin:6px 0} .warn{color:#b35c00}
            </style></head><body><div class="card">
            <h1>Print from this iPhone to {{H(pcName)}}</h1>
            <p class="muted">PrinterShare Agent at {{H(address)}}</p>
            {{list}}
            {{button}}
            <ol>
              <li>Tap the button, then <b>Allow</b>.</li>
              <li>Open <b>Settings</b> › <b>Profile Downloaded</b> › <b>Install</b> (enter your passcode).</li>
              <li>Print from any app: <b>Share</b> › <b>Print</b> › choose the printer.</li>
            </ol>
            <p class="muted">The PC must be on with PrinterShare Agent running. If the PC's IP address changes, open this page again and reinstall.
            To remove: Settings › General › VPN &amp; Device Management.</p>
            </div></body></html>
            """;
    }

    private static string X(string s) => SecurityElement.Escape(s) ?? "";
    private static string H(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Same input → same UUID, so reinstalling replaces the old profile instead of adding another.</summary>
    private static string Uuid(string seed)
    {
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(seed))[..16];
        b[6] = (byte)((b[6] & 0x0F) | 0x50);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        return new Guid(b, bigEndian: true).ToString().ToUpperInvariant();
    }
}
