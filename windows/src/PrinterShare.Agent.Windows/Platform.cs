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
    public static string AirPrintRuleName(int port) => $"PrinterShare Agent (phones/tablets/computers IPP TCP {port})";

    /// <summary>airPrintPorts: the plain IPP ports (AirPrint port and standard 631), comma-joined in one rule.</summary>
    public static string PowerShellCommand(int port, int airPrintPort, int standardIppPort) => PowerShellCommand(port,
        standardIppPort > 0 ? $"{airPrintPort},{standardIppPort}" : airPrintPort.ToString(), airPrintPort);

    private static string PowerShellCommand(int port, string ippPorts, int airPrintPort) =>
        $"Remove-NetFirewallRule -DisplayName '{RuleName(port)}' -ErrorAction SilentlyContinue; " +
        $"Remove-NetFirewallRule -DisplayName '{MdnsRuleName}' -ErrorAction SilentlyContinue; " +
        $"Remove-NetFirewallRule -DisplayName '{AirPrintRuleName(airPrintPort)}' -ErrorAction SilentlyContinue; " +
        $"New-NetFirewallRule -DisplayName '{AirPrintRuleName(airPrintPort)}' -Direction Inbound -Action Allow -Protocol TCP " +
        $"-LocalPort {ippPorts} -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'; " +
        $"New-NetFirewallRule -DisplayName '{RuleName(port)}' -Direction Inbound -Action Allow -Protocol TCP " +
        $"-LocalPort {port} -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'; " +
        $"New-NetFirewallRule -DisplayName '{MdnsRuleName}' -Direction Inbound -Action Allow -Protocol UDP " +
        $"-LocalPort 5353 -Profile Private -RemoteAddress LocalSubnet -Program '{Environment.ProcessPath}'";

    public static bool AddRuleElevated(int port, int airPrintPort, int standardIppPort)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"{PowerShellCommand(port, airPrintPort, standardIppPort)}\"")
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
