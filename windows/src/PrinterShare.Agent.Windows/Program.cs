namespace PrinterShare.Agent.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\PrinterShareAgent.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("PrinterShare Agent is already running. Look for its icon in the notification area (system tray).",
                "PrinterShare Agent", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        ApplicationConfiguration.Initialize();
        LegacyInstall.CleanUp();          // old per-user copy, if this user still has one
        StartupRegistration.RepairPath(); // sign-in start points at this copy
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Util.AgentLog.Error("UI exception: " + e.Exception);
        Application.Run(new TrayContext(startMinimized: args.Contains("--minimized")));
        return 0;
    }
}
