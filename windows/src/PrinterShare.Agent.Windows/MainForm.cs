using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.IO;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Windows;

/// <summary>Main window, built in code (no designer files). All agent work happens off the UI thread.</summary>
internal sealed class MainForm : Form
{
    private readonly AgentHost _host;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private int _tick;

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(16, 8) };
    private readonly TabPage _macPage;
    private bool _refreshingPrinters;

    // Connection and settings
    private readonly Label _status = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11, FontStyle.Bold) };
    private readonly TextBox _connection = ReadOnlyBox(5);
    private readonly TextBox _fingerprint = ReadOnlyBox(2, mono: true);
    private readonly CheckBox _launchAtSignIn = new() { Text = "Start PrinterShare Agent when I sign in to Windows", AutoSize = true };
    private readonly Label _networkProfile = new() { AutoSize = true, MaximumSize = new Size(640, 0) };
    private readonly PictureBox _qr = new() { Size = new Size(150, 150), SizeMode = PictureBoxSizeMode.Zoom };
    private readonly TextBox _iphoneLink = ReadOnlyBox(2);
    private readonly TextBox _devicesHelp = ReadOnlyBox(2);

    // Printers tab
    private readonly ListView _printers = MakeList(("Share", 50), ("Printer", 300), ("Status", 260));
    private bool _suppressCheck;

    // Macs tab
    private readonly Panel _pairPanel = new() { Dock = DockStyle.Top, Height = 150, Visible = false, BackColor = Color.FromArgb(240, 246, 255), Padding = new Padding(10) };
    private readonly Label _pairCode = new() { AutoSize = true, Font = new Font(FontFamily.GenericMonospace, 28, FontStyle.Bold) };
    private readonly Label _pairInfo = new() { AutoSize = true, MaximumSize = new Size(640, 0) };
    private readonly ListView _macs = MakeList(("Mac", 180), ("Paired", 140), ("Last seen", 140), ("Last address", 160));

    // Jobs tab
    private readonly ListView _jobs = MakeList(("Time", 120), ("File", 180), ("Printer", 140), ("State", 110), ("Pages", 60), ("Details", 380));

    // Log tab
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, WordWrap = false, Font = new Font(FontFamily.GenericMonospace, 8.5f) };

    public MainForm(AgentHost host)
    {
        _host = host;
        Text = "PrinterShare Agent";
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(900, 650);
        MinimumSize = new Size(720, 480);
        StartPosition = FormStartPosition.CenterScreen;

        var header = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown,
            Padding = new Padding(16, 10, 16, 12), BackColor = SystemColors.Window,
        };
        header.Controls.Add(new Label { Text = "PrinterShare", AutoSize = true, Font = new Font(Font.FontFamily, 18, FontStyle.Bold) });
        header.Controls.Add(_status);
        _macPage = BuildMacsTab();
        _tabs.TabPages.AddRange([BuildPrintersTab(), BuildConnectTab(), BuildJobsTab(), _macPage, BuildSettingsTab(), BuildLogTab()]);
        Controls.Add(_tabs);
        Controls.Add(header);

        _host.StateChanged += () => this.BeginInvokeSafe(RefreshStatus);
        _host.Settings.Changed += () => this.BeginInvokeSafe(RefreshStatus);
        _host.Jobs.JobsChanged += () => this.BeginInvokeSafe(RefreshJobs);
        _host.Clients.Changed += () => this.BeginInvokeSafe(RefreshMacs);
        _host.Pairing.Changed += () => this.BeginInvokeSafe(RefreshPairing);
        AgentLog.LineWritten += line => this.BeginInvokeSafe(() => { if (_log.TextLength > 200_000) _log.Clear(); _log.AppendText(line + Environment.NewLine); });

        _timer.Tick += (_, _) => OnTick();
        Load += (_, _) =>
        {
            _log.Text = string.Join(Environment.NewLine, AgentLog.RecentLines) + Environment.NewLine;
            RefreshStatus(); RefreshMacs(); RefreshJobs(); RefreshPairing();
            _ = RefreshPrintersAsync();
            _ = RefreshNetworkProfileAsync();
            _timer.Start();
        };
    }

    // ------------------------------------------------------------------ tabs

    private static FlowLayoutPanel PageContent() => new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, AutoScroll = true, Padding = new Padding(12),
    };

    private TabPage BuildConnectTab()
    {
        var page = new TabPage("Connect");
        var flow = PageContent();
        flow.Controls.Add(Heading("Connect a phone or tablet"));
        flow.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(610, 0),
            Text = "Choose a shared printer in your device’s Print menu. For guided setup, scan this code with your camera.",
        });
        flow.Controls.Add(_qr);
        flow.Controls.Add(_iphoneLink);
        flow.Controls.Add(Heading("Add a printer by address"));
        flow.Controls.Add(_devicesHelp);
        page.Controls.Add(flow);
        return page;
    }

    private TabPage BuildSettingsTab()
    {
        var page = new TabPage("Settings");
        var flow = PageContent();
        flow.Controls.Add(Heading("Startup"));
        flow.Controls.Add(_launchAtSignIn);
        _launchAtSignIn.Checked = StartupRegistration.IsEnabled;
        _launchAtSignIn.CheckedChanged += (_, _) => StartupRegistration.Set(_launchAtSignIn.Checked);

        flow.Controls.Add(Heading("Network access"));
        flow.Controls.Add(new Label { AutoSize = true, Text = "Allow devices on your private local network to reach this PC." });
        flow.Controls.Add(_networkProfile);
        var fwButtons = new FlowLayoutPanel { AutoSize = true };
        var add = new Button { Text = "Add firewall rule (admin)…", AutoSize = true };
        add.Click += async (_, _) =>
        {
            add.Enabled = false;
            var ok = await Task.Run(() => Firewall.AddRuleElevated(_host.Settings.Current.Port, _host.Settings.Current.AirPrintPort, _host.Settings.Current.StandardIppPort));
            add.Enabled = true;
            MessageBox.Show(this, ok ? "Firewall rule added." : "The firewall rule was not added (cancelled or failed). You can copy the command and run it in an elevated PowerShell.",
                "Firewall", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        };
        var copy = new Button { Text = "Copy PowerShell command", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(Firewall.PowerShellCommand(_host.Settings.Current.Port, _host.Settings.Current.AirPrintPort, _host.Settings.Current.StandardIppPort));
        fwButtons.Controls.AddRange([add, copy]);
        flow.Controls.Add(fwButtons);

        flow.Controls.Add(Heading("Certificate"));
        flow.Controls.Add(_fingerprint);
        var adv = new FlowLayoutPanel { AutoSize = true };
        var regen = new Button { Text = "Regenerate certificate…", AutoSize = true };
        regen.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "Every paired Mac will show a \"certificate changed\" warning and must pair again. Continue?",
                    "Regenerate certificate", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            await _host.RegenerateCertificateAsync();
            RefreshStatus();
        };
        var logs = new Button { Text = "Open data folder", AutoSize = true };
        logs.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", _host.Paths.Root) { UseShellExecute = true });
        adv.Controls.AddRange([regen, logs]);
        flow.Controls.Add(adv);
        page.Controls.Add(flow);
        return page;
    }

    private TabPage BuildPrintersTab()
    {
        var page = new TabPage("Printers") { Padding = new Padding(8) };
        _printers.CheckBoxes = true;
        _printers.ItemChecked += (_, e) =>
        {
            if (_suppressCheck) return;
            var name = (string)e.Item.Tag!;
            var share = e.Item.Checked;
            _host.Settings.Update(s =>
            {
                s.SharedPrinters.RemoveAll(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
                if (share) s.SharedPrinters.Add(name);
            });
            AgentLog.Info($"Printer '{name}' {(share ? "shared" : "unshared")}");
        };
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, Padding = new Padding(6) };
        top.Controls.Add(Heading("Shared printers"));
        top.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(620, 0),
            Text = "Select the Windows printers you want to share.",
        });
        var refresh = new Button { Text = "Refresh", AutoSize = true };
        refresh.Click += async (_, _) => await RefreshPrintersAsync();

        var discovery = new CheckBox
        {
            AutoSize = true, MaximumSize = new Size(620, 0), Checked = _host.Settings.Current.NetworkDiscovery,
            Text = "Show ticked printers on this network (AirPrint / IPP). Local devices can print without pairing.",
        };
        discovery.CheckedChanged += (_, _) => _host.Settings.Update(s => s.NetworkDiscovery = discovery.Checked);
        top.Controls.Add(discovery);
        top.Controls.Add(refresh);
        page.Controls.Add(_printers);
        page.Controls.Add(top);
        return page;
    }

    private TabPage BuildMacsTab()
    {
        var page = new TabPage("Macs") { Padding = new Padding(8) };
        var pairFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown };
        pairFlow.Controls.Add(new Label { AutoSize = true, Text = "Enter this code in PrinterShare on your Mac:" });
        pairFlow.Controls.Add(_pairCode);
        pairFlow.Controls.Add(_pairInfo);
        _pairPanel.Controls.Add(pairFlow);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var pair = new Button { Text = "Pair a Mac…", AutoSize = true };
        pair.Click += (_, _) => StartPairing();
        var stop = new Button { Text = "Stop pairing", AutoSize = true };
        stop.Click += (_, _) => _host.Pairing.StopPairing();
        var remove = new Button { Text = "Remove selected Mac…", AutoSize = true };
        remove.Click += (_, _) =>
        {
            if (_macs.SelectedItems.Count == 0) return;
            var id = (string)_macs.SelectedItems[0].Tag!;
            if (MessageBox.Show(this, "Remove this Mac? It will no longer be able to print here, and its waiting jobs are cancelled.",
                    "Remove Mac", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                _host.RevokeClient(id);
        };
        buttons.Controls.AddRange([pair, stop, remove]);
        page.Controls.Add(_macs);
        var address = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.TopDown };
        address.Controls.Add(Heading("PC connection details"));
        address.Controls.Add(_connection);
        page.Controls.Add(address);
        page.Controls.Add(_pairPanel);
        page.Controls.Add(buttons);
        return page;
    }

    private TabPage BuildJobsTab()
    {
        var page = new TabPage("Jobs") { Padding = new Padding(8) };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var cancel = new Button { Text = "Cancel selected job", AutoSize = true };
        cancel.Click += (_, _) =>
        {
            if (_jobs.SelectedItems.Count == 0) return;
            var (client, job) = ((string, string))_jobs.SelectedItems[0].Tag!;
            var r = _host.Jobs.Cancel(client, job);
            MessageBox.Show(this, r.Message, "Cancel job");
        };
        buttons.Controls.Add(cancel);
        page.Controls.Add(_jobs);
        page.Controls.Add(buttons);
        return page;
    }

    private TabPage BuildLogTab()
    {
        var page = new TabPage("Log") { Padding = new Padding(8) };
        page.Controls.Add(_log);
        return page;
    }

    // ------------------------------------------------------------------ refresh

    public void StartPairing()
    {
        if (_host.State != AgentRunState.Running)
        {
            MessageBox.Show(this, "The agent isn't running, so a Mac can't connect. See the Log tab for details.", "Pair a Mac");
            return;
        }
        _host.Pairing.StartPairing();
        _tabs.SelectedTab = _macPage;
    }

    private void RefreshPairing()
    {
        var active = _host.Pairing.Active;
        _pairPanel.Visible = active is not null;
        if (active is null) return;
        _pairCode.Text = active.Value.Code[..3] + " " + active.Value.Code[3..];
        var left = active.Value.ExpiresAt - DateTimeOffset.UtcNow;
        _pairInfo.Text = $"Expires in {Math.Max(0, (int)left.TotalMinutes)}:{Math.Max(0, left.Seconds):D2}. Single use.\n" +
                         $"On the Mac, check that the fingerprint shown matches:\n{_host.CertificateFingerprint}";
    }

    private void RefreshStatus()
    {
        (_status.Text, _status.ForeColor) = _host.State switch
        {
            AgentRunState.Running => (_host.Settings.Current.SharedPrinters.Count == 0 ? "Running · Select a printer to start sharing" : $"Running · {_host.Settings.Current.SharedPrinters.Count} shared", SystemColors.HotTrack),
            AgentRunState.Error => ("● Not running: " + _host.StateDetail, Color.Firebrick),
            _ => ("● " + _host.State, Color.DarkGoldenrod),
        };
        var port = _host.Settings.Current.Port;
        var lines = new List<string> { $"Hostname:  {Dns.GetHostName()}   (on a Mac, try {Dns.GetHostName()}.local)" };
        var addresses = AgentHost.LanAddresses();
        foreach (var (ifn, addr) in addresses) lines.Add($"Address:   {addr}   ({ifn})");
        lines.Add($"Port:      {port}");
        _connection.Text = string.Join(Environment.NewLine, lines);

        // iPhone setup link: the agent serves the page itself on its AirPrint port.
        var ip = addresses.Select(a => a.Address).FirstOrDefault();
        var settings = _host.Settings.Current;
        var unavailable = !settings.NetworkDiscovery ? "Enable network sharing on the Printers tab."
            : ip is null ? "Connect this PC to a network."
            : settings.SharedPrinters.Count == 0 ? "Select a printer on the Printers tab."
            : _host.State != AgentRunState.Running ? "Waiting for the agent to start." : null;
        var portSuffix = _host.PublicIppPort == 631 ? "" : $":{_host.PublicIppPort}";
        _devicesHelp.Text = unavailable ?? $"IPP: ipp://{ip}{portSuffix}/ipp/print{Environment.NewLine}Windows: http://{ip}:{_host.PublicIppPort}/ipp/print";
        var link = unavailable ?? $"http://{ip}:{settings.AirPrintPort}{Ipp.IPhoneSetup.SetupPath}";
        if (_iphoneLink.Text != link)
        {
            _iphoneLink.Text = link;
            var old = _qr.Image;
            _qr.Image = null;
            old?.Dispose();
            _qr.Visible = unavailable is null;
            if (unavailable is null)
            {
                using var generator = new QRCoder.QRCodeGenerator();
                using var data = generator.CreateQrCode(link, QRCoder.QRCodeGenerator.ECCLevel.M);
                using var code = new QRCoder.PngByteQRCode(data);
                using var stream = new MemoryStream(code.GetGraphic(6));
                using var image = Image.FromStream(stream);
                _qr.Image = new Bitmap(image);
            }
        }
        _fingerprint.Text = _host.CertificateFingerprint;
    }

    private async Task RefreshPrintersAsync()
    {
        if (_refreshingPrinters) return;
        _refreshingPrinters = true;
        try { await LoadPrintersAsync(); }
        finally { _refreshingPrinters = false; }
    }

    private async Task LoadPrintersAsync()
    {
        var rows = await Task.Run(() => _host.Printers.SafeList()
            .Select(p => (p.QueueName, p.DisplayName, p.IsDefault, Status: _host.Backend.GetQueueStatus(p.QueueName))).ToList());
        var shared = _host.Settings.Current.SharedPrinters;
        _suppressCheck = true;
        try
        {
            _printers.BeginUpdate();
            _printers.Items.Clear();
            foreach (var (name, displayName, isDefault, st) in rows)
            {
                var item = new ListViewItem("") { Tag = name, Checked = shared.Contains(name, StringComparer.OrdinalIgnoreCase) };
                item.SubItems.Add(displayName + (isDefault ? "  (default)" : ""));
                item.SubItems.Add(st.Status + (st.Detail is null ? "" : " — " + st.Detail));
                _printers.Items.Add(item);
            }
        }
        finally { _printers.EndUpdate(); _suppressCheck = false; }
    }

    private async Task RefreshNetworkProfileAsync()
    {
        var text = await Task.Run(Firewall.NetworkProfiles);
        _networkProfile.Text = "Current network profile(s): " + (string.IsNullOrWhiteSpace(text) ? "none connected" : text.Replace(Environment.NewLine, "; "));
        _networkProfile.ForeColor = text.Contains("Public") ? Color.Firebrick : Color.DimGray;
    }

    private void RefreshMacs()
    {
        _macs.BeginUpdate();
        _macs.Items.Clear();
        foreach (var c in _host.Clients.All)
        {
            var item = new ListViewItem(c.Name) { Tag = c.ClientId };
            item.SubItems.Add(c.CreatedAt.ToLocalTime().ToString("g"));
            item.SubItems.Add(c.LastSeenAt?.ToLocalTime().ToString("g") ?? "never");
            item.SubItems.Add(c.LastAddress ?? "");
            _macs.Items.Add(item);
        }
        _macs.EndUpdate();
    }

    private void RefreshJobs()
    {
        var names = _host.Clients.All.ToDictionary(c => c.ClientId, c => c.Name);
        _jobs.BeginUpdate();
        _jobs.Items.Clear();
        foreach (var j in _host.Jobs.AllJobs.Take(200))
        {
            var item = new ListViewItem(j.CreatedAt.ToLocalTime().ToString("g")) { Tag = (j.ClientId, j.JobId) };
            item.SubItems.Add(j.Options.FileName ?? "");
            item.SubItems.Add(j.QueueName);
            item.SubItems.Add(j.State.ToString());
            item.SubItems.Add(j.State == JobState.Spooling ? $"{j.PagesSpooled}/{j.Pages.Count}" : j.Pages.Count.ToString());
            item.SubItems.Add((names.TryGetValue(j.ClientId, out var n) ? n + ": " : "") + j.Message);
            if (j.State is JobState.Failed or JobState.OutcomeUnknown) item.ForeColor = Color.Firebrick;
            _jobs.Items.Add(item);
        }
        _jobs.EndUpdate();
    }

    private void OnTick()
    {
        _tick++;
        if (_pairPanel.Visible || _host.Pairing.Active is not null) RefreshPairing();
        if (Visible && _tabs.SelectedTab?.Text == "Printers" && _tick % 10 == 0) _ = RefreshPrintersAsync();
        if (Visible && _tabs.SelectedTab?.Text == "Settings" && _tick % 60 == 0) _ = RefreshNetworkProfileAsync();
    }

    // ------------------------------------------------------------------ helpers

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _qr.Image?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Label Heading(string text) => new()
    {
        Text = text, AutoSize = true, Margin = new Padding(0, 14, 0, 4),
        Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 9.5f, FontStyle.Bold),
    };

    private static TextBox ReadOnlyBox(int lines, bool mono = false) => new()
    {
        ReadOnly = true, Multiline = true, Width = 640, Height = 20 * lines + 8, ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle,
        Font = mono ? new Font(FontFamily.GenericMonospace, 10) : SystemFonts.MessageBoxFont,
    };

    private static ListView MakeList(params (string Title, int Width)[] cols)
    {
        var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
        foreach (var (t, w) in cols) lv.Columns.Add(t, w);
        return lv;
    }
}
