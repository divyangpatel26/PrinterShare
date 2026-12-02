using System.Drawing;
using System.Drawing.Drawing2D;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Windows;

/// <summary>Owns the tray icon, the agent host, and the (hidden-by-default) main window.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly AgentHost _host;
    private readonly MainForm _form;
    private bool _exiting;

    public TrayContext(bool startMinimized)
    {
        _host = new AgentHost(new WindowsPrintBackend(), new DpapiProtector());
        _form = new MainForm(_host);
        _ = _form.Handle; // Marshal host events to the UI thread even when starting in the tray.
        _form.FormClosing += (_, e) =>
        {
            if (_exiting || e.CloseReason == CloseReason.WindowsShutDown) return;
            e.Cancel = true; // closing the window keeps the agent running in the tray
            _form.Hide();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open PrinterShare", null, (_, _) => ShowForm());
        menu.Items.Add("Pair a Mac…", null, (_, _) => { ShowForm(); _form.StartPairing(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit PrinterShare", null, async (_, _) => await ExitAsync());

        _tray = new NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "PrinterShare Agent — starting",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowForm();
        _host.StateChanged += () => _form.BeginInvokeSafe(UpdateTray);

        // Start Kestrel and the print worker off the UI thread.
        _ = Task.Run(async () =>
        {
            await _host.StartAsync();
            try { await _host.StartAdminAsync(new WindowsDesktop(_host)); }
            catch (Exception ex) { AgentLog.Error("Agent window couldn't start: " + ex.Message); }
            _form.BeginInvokeSafe(_form.LoadUi);
        });

        var firstRun = _host.Settings.Current.SharedPrinters.Count == 0;
        if (!startMinimized || firstRun) ShowForm();
        else _tray.ShowBalloonTip(3000, "PrinterShare Agent", "Running in the background. Shared printers are available while this PC is awake.", ToolTipIcon.Info);
    }

    private void UpdateTray()
    {
        var s = _host.State switch
        {
            AgentRunState.Running => "running",
            AgentRunState.Error => "error: " + _host.StateDetail,
            _ => _host.State.ToString().ToLowerInvariant(),
        };
        var text = "PrinterShare Agent — " + s;
        _tray.Text = text.Length > 63 ? text[..63] : text;
        if (_host.State == AgentRunState.Error)
            _tray.ShowBalloonTip(5000, "PrinterShare Agent can't start", _host.StateDetail ?? "See the log.", ToolTipIcon.Error);
    }

    private void ShowForm()
    {
        _form.Show();
        if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    private async Task ExitAsync()
    {
        var active = _host.Jobs.AllJobs.Count(j => j.State is Api.JobState.Received or Api.JobState.Preparing or Api.JobState.Spooling);
        if (active > 0 && MessageBox.Show($"{active} job(s) are still waiting or printing. Quit anyway? Waiting jobs resume next time the agent starts.",
                "PrinterShare Agent", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _exiting = true;
        _tray.Visible = false;
        AgentLog.Info("Agent quitting by user request.");
        await _host.DisposeAsync();
        _form.Close();
        ExitThread();
    }

    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            // Slate printer with cyan / magenta / yellow ink dots, matching the agent window.
            var key = Color.FromArgb(0x1B, 0x24, 0x30);
            using var body = new SolidBrush(key);
            using var paper = new SolidBrush(Color.White);
            using var pen = new Pen(key, 2);
            g.FillRectangle(paper, 9, 2, 14, 10);
            g.DrawRectangle(pen, 9, 2, 14, 10);
            g.FillRectangle(body, 3, 11, 26, 12);
            g.FillRectangle(paper, 9, 19, 14, 11);
            g.DrawRectangle(pen, 9, 19, 14, 11);
            using var cyan = new SolidBrush(Color.FromArgb(0x00, 0x89, 0xC7));
            using var magenta = new SolidBrush(Color.FromArgb(0xC2, 0x1E, 0x73));
            using var yellow = new SolidBrush(Color.FromArgb(0xE9, 0xA8, 0x00));
            g.FillEllipse(cyan, 11, 23, 3, 3);
            g.FillEllipse(magenta, 15, 23, 3, 3);
            g.FillEllipse(yellow, 19, 23, 3, 3);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tray.Dispose(); _form.Dispose(); }
        base.Dispose(disposing);
    }
}

internal static class ControlExtensions
{
    public static void BeginInvokeSafe(this Control c, Action a)
    {
        if (c.IsDisposed) return;
        if (!c.IsHandleCreated) return;
        try { c.BeginInvoke(a); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
    }
}
