using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;
using PrinterShare.Agent.Security;

namespace PrinterShare.Agent.Windows;

/// <summary>DPAPI, scoped to the current Windows user. Protects the agent's TLS private key at rest.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "PrinterShare.Agent.v1"u8.ToArray();
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>Launch at sign-in via HKCU\...\Run (per user, no admin needed).</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PrinterShareAgent";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

public static class Firewall
{
    public static string RuleName(int port) => $"PrinterShare Agent (TCP {port})";

    public const string MdnsRuleName = "PrinterShare Agent (Bonjour UDP 5353)";
    public static string AirPrintRuleName(int port) => $"PrinterShare Agent (iPhone AirPrint TCP {port})";

    /// <summary>Inbound allow for this exe only: TCP {port} (printing) and UDP 5353 (Bonjour discovery),
    /// Private profile, local subnet only.</summary>
    public static string PowerShellCommand(int port) => PowerShellCommand(port, port + 1);

    public static string PowerShellCommand(int port, int airPrintPort) =>
        $"Remove-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue; " +
        $"Remove-NetFirewallRule -DisplayName '{MdnsRuleName}' -ErrorAction SilentlyContinue; " +
        $"Remove-NetFirewallRule -DisplayName '{AirPrintRuleName(airPrintPort)}' -ErrorAction SilentlyContinue; " +
        $"New-NetFirewallRule -DisplayName '{AirPrintRuleName(airPrintPort)}' -Direction Inbound -Action Allow -Protocol TCP " +
        $"-LocalPort {airPrintPort} -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'; " +
        $"New-NetFirewallRule -DisplayName '{RuleName(port)}' -Direction Inbound -Action Allow -Protocol TCP " +
        $"-LocalPort {port} -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'; " +
        $"New-NetFirewallRule -DisplayName '{MdnsRuleName}' -Direction Inbound -Action Allow -Protocol UDP " +
        $"-LocalPort 5353 -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'";

    /// <summary>Runs the command elevated (UAC prompt). Returns false if the user declined.</summary>
    public static bool AddRuleElevated(int port) => AddRuleElevated(port, port + 1);

    public static bool AddRuleElevated(int port, int airPrintPort)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"{PowerShellCommand(port, airPrintPort)}\"")
            { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(30_000);
            return p?.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // UAC cancelled
    }

    /// <summary>"Private"/"Public"/"DomainAuthenticated" for connected networks, via PowerShell (no admin needed).</summary>
    public static string NetworkProfiles()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"Get-NetConnectionProfile | ForEach-Object { $_.InterfaceAlias + ': ' + $_.NetworkCategory }\"")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return output.Trim();
        }
        catch (Exception ex) { return "Unknown (" + ex.Message + ")"; }
    }
}
