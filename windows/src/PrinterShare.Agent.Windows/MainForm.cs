using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using PrinterShare.Agent.Admin;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Windows;

/// <summary>
/// The agent window. Shows the agent's own page (served on 127.0.0.1 with a per-launch key) in WebView2, the Edge
/// engine built into Windows 11 and current Windows 10. If WebView2 isn't installed, it offers to open the same page
/// in the default browser instead.
/// </summary>
internal sealed class MainForm : Form
{
    private readonly AgentHost _host;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0xFB, 0xFC, 0xFE) };
    private readonly Panel _fallback = new() { Dock = DockStyle.Fill, Visible = false, BackColor = Color.FromArgb(0xFB, 0xFC, 0xFE), Padding = new Padding(40) };
    private bool _webReady;
    private string? _pendingView;

    public MainForm(AgentHost host)
    {
        _host = host;
        Text = "PrinterShare";
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(1100, 760);
        MinimumSize = new Size(760, 520);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0xFB, 0xFC, 0xFE);
        Controls.Add(_web);
        Controls.Add(_fallback);
        BuildFallback();
    }

    /// <summary>Called once the agent window server is up.</summary>
    public async void LoadUi()
    {
        var url = _host.AdminUrl;
        if (url is null) return;
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString(); // throws if the WebView2 runtime is missing
            var dataDir = Path.Combine(_host.Paths.Root, "webview");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = true;
            // Links to other sites (e.g. help pages) open in the normal browser, never inside the agent window.
            core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith($"http://127.0.0.1:{new Uri(url).Port}/", StringComparison.Ordinal)) { e.Cancel = true; OpenExternal(e.Uri); }
            };
            core.NavigationCompleted += (_, _) =>
            {
                _webReady = true;
                if (_pendingView is not null) { ShowView(_pendingView); _pendingView = null; }
            };
            _web.Source = new Uri(url);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException)
        {
            AgentLog.Warn($"WebView2 unavailable ({ex.GetType().Name}); offering the browser instead.");
            _web.Visible = false;
            _fallback.Visible = true;
        }
    }

    /// <summary>Switches the page to a section (home, printers, devices, activity, settings).</summary>
    public void ShowView(string view)
    {
        if (!_webReady) { _pendingView = view; return; }
        _ = _web.CoreWebView2?.ExecuteScriptAsync($"typeof go === 'function' && go('{view}')");
    }

    /// <summary>Tray menu "Pair a Mac…": open a pairing window and show its code.</summary>
    public void StartPairing()
    {
        if (_host.State == AgentRunState.Running) _host.Pairing.StartPairing();
        ShowView("devices");
    }

    private void BuildFallback()
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        flow.Controls.Add(new Label { Text = "PrinterShare is running", AutoSize = true, Font = new Font("Segoe UI Semibold", 20), ForeColor = Color.FromArgb(0x1B, 0x24, 0x30) });
        flow.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 10, 0, 18), ForeColor = Color.FromArgb(0x4F, 0x5B, 0x6C),
            Text = "This window needs Microsoft Edge WebView2, which isn't installed on this PC. You can open PrinterShare in your web browser instead, or install WebView2 from Microsoft and reopen this window.",
        });
        var open = new Button { Text = "Open in browser", AutoSize = true, Padding = new Padding(10, 4, 10, 4), BackColor = Color.FromArgb(0x1B, 0x24, 0x30), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        open.Click += (_, _) => { if (_host.AdminUrl is { } u) OpenExternal(u); };
        var get = new LinkLabel { Text = "Get WebView2 from Microsoft", AutoSize = true, Margin = new Padding(0, 14, 0, 0) };
        get.LinkClicked += (_, _) => OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
        flow.Controls.AddRange([open, get]);
        _fallback.Controls.Add(flow);
    }

    private static void OpenExternal(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AgentLog.Warn($"Couldn't open {new Uri(url).Host}: {ex.Message}"); }
    }
}

/// <summary>Windows-only things the agent window can ask for.</summary>
internal sealed class WindowsDesktop(AgentHost host) : IDesktopIntegration
{
    private string? _profiles;
    private DateTime _profilesAt;

    public bool LaunchAtSignIn
    {
        get => StartupRegistration.IsEnabled;
        set => StartupRegistration.Set(value);
    }

    public bool CanManageFirewall => true;

    public Task<bool> AddFirewallRulesAsync()
    {
        var s = host.Settings.Current;
        return Task.Run(() => Firewall.AddRuleElevated(s.Port, s.AirPrintPort, s.StandardIppPort));
    }

    /// <summary>Asked every few seconds by the page, so cache the (slow, PowerShell-based) lookup for a minute.</summary>
    public string? NetworkProfiles()
    {
        if (_profiles is null || DateTime.UtcNow - _profilesAt > TimeSpan.FromMinutes(1))
        {
            _profilesAt = DateTime.UtcNow;
            _ = Task.Run(() => { _profiles = Firewall.NetworkProfiles().Replace(Environment.NewLine, ", "); });
        }
        return _profiles;
    }

    public void OpenDataFolder() =>
        Process.Start(new ProcessStartInfo("explorer.exe", host.Paths.Root) { UseShellExecute = true });
}
