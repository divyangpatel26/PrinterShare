using PrinterShare.Agent.Api;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Config;

public sealed class AgentSettings
{
    public string AgentId { get; set; } = Guid.NewGuid().ToString("N");
    public string AgentName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = ApiJson.DefaultPort;

    /// <summary>Windows queue names the Mac may use. Nothing is shared until the user ticks a printer.</summary>
    public List<string> SharedPrinters { get; set; } = [];

    public int MaxUploadMegabytes { get; set; } = 100;
    public int MaxPages { get; set; } = 500;
    public int MaxQueuedJobs { get; set; } = 20;
    public int MaxCopies { get; set; } = 99;
    public int JobRetentionDays { get; set; } = 7;
    public int RenderDpi { get; set; } = 300;

    public long MaxUploadBytes => (long)MaxUploadMegabytes * 1024 * 1024;
}

public sealed class SettingsStore
{
    private readonly AgentPaths _paths;
    private readonly Lock _gate = new();
    public AgentSettings Current { get; private set; }

    public event Action? Changed;

    public SettingsStore(AgentPaths paths)
    {
        _paths = paths;
        Current = AtomicFile.ReadJson<AgentSettings>(paths.SettingsFile, ApiJson.Options) ?? new AgentSettings();
        Sanitize(Current);
        Save();
    }

    public void Update(Action<AgentSettings> change)
    {
        lock (_gate)
        {
            change(Current);
            Sanitize(Current);
            Save();
        }
        Changed?.Invoke();
    }

    private void Save() => AtomicFile.WriteJson(_paths.SettingsFile, Current, ApiJson.Options);

    private static void Sanitize(AgentSettings s)
    {
        if (s.Port is < 1024 or > 65535) s.Port = ApiJson.DefaultPort;
        s.MaxUploadMegabytes = Math.Clamp(s.MaxUploadMegabytes, 1, 2048);
        s.MaxPages = Math.Clamp(s.MaxPages, 1, 10_000);
        s.MaxQueuedJobs = Math.Clamp(s.MaxQueuedJobs, 1, 500);
        s.MaxCopies = Math.Clamp(s.MaxCopies, 1, 999);
        s.JobRetentionDays = Math.Clamp(s.JobRetentionDays, 1, 90);
        s.RenderDpi = Math.Clamp(s.RenderDpi, 100, 600);
        s.SharedPrinters = s.SharedPrinters.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
        if (string.IsNullOrWhiteSpace(s.AgentId)) s.AgentId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(s.AgentName)) s.AgentName = Environment.MachineName;
    }
}
