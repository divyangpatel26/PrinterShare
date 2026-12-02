using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace PrinterShare.Agent.Util;

/// <summary>Where the agent keeps its state. Default: %LOCALAPPDATA%\PrinterShare (per-user, not roaming).</summary>
public sealed class AgentPaths
{
    public string Root { get; }
    public string Spool => Path.Combine(Root, "spool");
    public string Logs => Path.Combine(Root, "logs");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string ClientsFile => Path.Combine(Root, "clients.json");
    public string JobsFile => Path.Combine(Root, "jobs.json");
    public string CertificateFile => Path.Combine(Root, "agent-cert.bin");

    public AgentPaths(string? root = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrinterShare");
    }

    public void EnsureCreated()
    {
        foreach (var d in new[] { Root, Spool, Logs })
        {
            Directory.CreateDirectory(d);
            SecureDirectory.RestrictToCurrentUser(d);
        }
    }
}

public static class SecureDirectory
{
    /// <summary>Owner-only access: chmod 700 on Unix; on Windows an explicit ACL for the current user, SYSTEM and
    /// Administrators with inheritance from %LOCALAPPDATA% removed.</summary>
    public static void RestrictToCurrentUser(string dir)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var di = new DirectoryInfo(dir);
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                var user = WindowsIdentity.GetCurrent().User!;
                sec.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(sec);
            }
            else
            {
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"Could not restrict permissions on {dir}: {ex.GetType().Name}");
        }
    }
}

public static class AtomicFile
{
    public static void WriteAllBytes(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions options) =>
        WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, options));

    public static T? ReadJson<T>(string path, JsonSerializerOptions options)
    {
        if (!File.Exists(path)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), options); }
        catch (JsonException ex)
        {
            // Keep the bad file for diagnosis and start fresh rather than crash at sign-in.
            var bad = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            File.Move(path, bad, overwrite: true);
            AgentLog.Error($"{Path.GetFileName(path)} was unreadable ({ex.Message}); moved to {Path.GetFileName(bad)}");
            return default;
        }
    }
}

/// <summary>Small file logger. Never log document contents, tokens, pairing codes, or file paths of user documents.</summary>
public static class AgentLog
{
    private static readonly Lock Gate = new();
    private static string? _dir;
    private static readonly ConcurrentQueue<string> Recent = new();

    public static event Action<string>? LineWritten;

    public static void Initialize(string logDir)
    {
        _dir = logDir;
        // Keep 14 days of logs.
        try
        {
            foreach (var f in Directory.EnumerateFiles(logDir, "agent-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch { /* best effort */ }
    }

    public static IReadOnlyList<string> RecentLines => Recent.ToArray();

    /// <summary>Deletes the log files and the lines kept in memory, then notes when that happened.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            while (Recent.TryDequeue(out _)) { }
            if (_dir is not null)
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "agent-*.log"))
                {
                    try { File.Delete(f); } catch { /* a file in use is cleared next time */ }
                }
            }
        }
        Info("Log cleared");
    }

    public static void Info(string m) => Write("INFO", m);
    public static void Warn(string m) => Write("WARN", m);
    public static void Error(string m) => Write("ERROR", m);

    private static void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {message}";
        Recent.Enqueue(line);
        while (Recent.Count > 300 && Recent.TryDequeue(out _)) { }
        if (_dir is not null)
        {
            lock (Gate)
            {
                try { File.AppendAllText(Path.Combine(_dir, $"agent-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine); }
                catch { /* logging must never crash the agent */ }
            }
        }
        LineWritten?.Invoke(line);
    }
}
