using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Security;

/// <summary>Protects secrets at rest. Windows uses DPAPI (CurrentUser); tests/dev host use a pass-through.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed class PassThroughProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => data;
    public byte[] Unprotect(byte[] data) => data;
}

public static class Fingerprint
{
    /// <summary>SHA-256 of the DER certificate as 16 groups of 4 uppercase hex digits. Same format on the Mac.</summary>
    public static string Format(byte[] sha256)
    {
        var hex = Convert.ToHexString(sha256);
        return string.Join(" ", Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4)));
    }

    public static string Of(X509Certificate2 cert) => Format(SHA256.HashData(cert.RawData));
}

public sealed class CertificateManager(AgentPaths paths, ISecretProtector protector)
{
    public X509Certificate2 LoadOrCreate(string hostname)
    {
        if (File.Exists(paths.CertificateFile))
        {
            try
            {
                var pfx = protector.Unprotect(File.ReadAllBytes(paths.CertificateFile));
                var cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
                if (cert.HasPrivateKey && cert.NotAfter > DateTime.UtcNow.AddDays(30)) return cert;
                AgentLog.Warn("Agent certificate is expiring or unusable; generating a new one (Macs must re-pair).");
            }
            catch (Exception ex)
            {
                AgentLog.Error($"Could not load agent certificate ({ex.GetType().Name}); generating a new one (Macs must re-pair).");
            }
        }
        return Regenerate(hostname);
    }

    public X509Certificate2 Regenerate(string hostname)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=PrinterShare Agent ({hostname})", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(hostname);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        // Identity is pinned by fingerprint, not by a CA or hostname, so a long validity is fine.
        using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = created.Export(X509ContentType.Pfx);
        AtomicFile.WriteAllBytes(paths.CertificateFile, protector.Protect(pfx));
        // Re-import from PFX: SChannel on Windows cannot use the ephemeral key of an in-memory certificate.
        var cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        AgentLog.Info($"Generated agent certificate {Fingerprint.Of(cert)}");
        return cert;
    }
}

public sealed record PairedClient(string ClientId, string Name, string TokenHash, DateTimeOffset CreatedAt)
{
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? LastAddress { get; set; }
    /// <summary>SHA-256 of the key embedded in this Mac's macOS print-queue URLs (see /v1/print-queue-access).</summary>
    public string? PrintQueueKeyHash { get; set; }
}

/// <summary>Per-Mac credentials. Only a SHA-256 hash of each bearer token is stored.</summary>
public sealed class ClientRegistry
{
    private readonly AgentPaths _paths;
    private readonly Lock _gate = new();
    private readonly List<PairedClient> _clients;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public event Action? Changed;

    public ClientRegistry(AgentPaths paths)
    {
        _paths = paths;
        _clients = AtomicFile.ReadJson<List<PairedClient>>(paths.ClientsFile, ApiJson.Options) ?? [];
    }

    public IReadOnlyList<PairedClient> All { get { lock (_gate) return _clients.ToArray(); } }

    public (PairedClient Client, string Token) Add(string name)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var client = new PairedClient("mac_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            Sanitize(name), Hash(token), DateTimeOffset.UtcNow);
        lock (_gate) { _clients.Add(client); Save(); }
        Changed?.Invoke();
        AgentLog.Info($"Paired new Mac {client.ClientId} ({client.Name})");
        return (client, token);
    }

    public bool Revoke(string clientId)
    {
        bool removed;
        lock (_gate) { removed = _clients.RemoveAll(c => c.ClientId == clientId) > 0; if (removed) Save(); }
        if (removed) { Changed?.Invoke(); AgentLog.Info($"Revoked Mac {clientId}"); }
        return removed;
    }

    public PairedClient? Authenticate(string? token, IPAddress? remote)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        var hash = Convert.FromBase64String(Hash(token));
        lock (_gate)
        {
            foreach (var c in _clients)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(c.TokenHash)))
                {
                    c.LastSeenAt = DateTimeOffset.UtcNow;
                    c.LastAddress = remote?.ToString();
                    // Throttle lastSeen writes.
                    if (DateTimeOffset.UtcNow - _lastSave > TimeSpan.FromMinutes(1)) Save();
                    return c;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Issues (or replaces) the key macOS's print system uses for this Mac. It is separate from the API token because
    /// CUPS keeps it in the printer's device URL. Revoking the Mac invalidates it too.
    /// </summary>
    public string IssuePrintQueueKey(string clientId)
    {
        var key = Base64Url(RandomNumberGenerator.GetBytes(24));
        lock (_gate)
        {
            var c = _clients.FirstOrDefault(x => x.ClientId == clientId) ?? throw new InvalidOperationException("Unknown client");
            c.PrintQueueKeyHash = Hash(key);
            Save();
        }
        AgentLog.Info($"Issued macOS print-queue key for {clientId}");
        return key;
    }

    /// <summary>The existing key can't be recovered (only its hash is stored), so callers reuse one they already hold.</summary>
    public bool HasPrintQueueKey(string clientId)
    {
        lock (_gate) return _clients.Any(c => c.ClientId == clientId && c.PrintQueueKeyHash is not null);
    }

    public PairedClient? AuthenticatePrintQueueKey(string? key, IPAddress? remote)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 128) return null;
        var hash = Convert.FromBase64String(Hash(key));
        lock (_gate)
        {
            foreach (var c in _clients)
            {
                if (c.PrintQueueKeyHash is null) continue;
                if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(c.PrintQueueKeyHash))) continue;
                c.LastSeenAt = DateTimeOffset.UtcNow;
                c.LastAddress = remote?.ToString();
                return c;
            }
        }
        return null;
    }

    private void Save()
    {
        _lastSave = DateTimeOffset.UtcNow;
        AtomicFile.WriteJson(_paths.ClientsFile, _clients, ApiJson.Options);
    }

    private static string Hash(string token) => Convert.ToBase64String(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    private static string Sanitize(string name)
    {
        var n = new string((name ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (n.Length == 0) n = "Mac";
        return n.Length > 64 ? n[..64] : n;
    }

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public enum PairAttemptResult { Success, NoActiveCode, WrongCode, RateLimited }

/// <summary>
/// Short-lived, single-use 6-digit pairing codes. A code is only issued when the user clicks "Pair a Mac" on the PC.
/// Limits: code expires after 5 minutes; 5 wrong guesses burn the code; 10 attempts per source IP per 5 minutes.
/// </summary>
public sealed class PairingManager(ClientRegistry clients, TimeProvider? time = null)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    public const int MaxWrongGuessesPerCode = 5;
    public const int MaxAttemptsPerIpWindow = 10;
    public static readonly TimeSpan IpWindow = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private string? _code;
    private DateTimeOffset _expires;
    private int _wrong;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _attempts = new();

    public event Action? Changed;

    public (string Code, DateTimeOffset ExpiresAt) StartPairing()
    {
        lock (_gate)
        {
            _code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _expires = _time.GetUtcNow() + CodeLifetime;
            _wrong = 0;
        }
        Changed?.Invoke();
        AgentLog.Info("Pairing window opened (5 minutes).");
        return (_code, _expires);
    }

    public void StopPairing()
    {
        lock (_gate) _code = null;
        Changed?.Invoke();
    }

    public (string Code, DateTimeOffset ExpiresAt)? Active
    {
        get
        {
            lock (_gate)
            {
                if (_code is null || _time.GetUtcNow() >= _expires) return null;
                return (_code, _expires);
            }
        }
    }

    public PairAttemptResult TryPair(string? code, string clientName, IPAddress? remote, out (PairedClient Client, string Token)? paired)
    {
        paired = null;
        var ip = remote?.ToString() ?? "unknown";
        var now = _time.GetUtcNow();
        var q = _attempts.GetOrAdd(ip, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() > IpWindow) q.Dequeue();
            if (q.Count >= MaxAttemptsPerIpWindow)
            {
                AgentLog.Warn($"Pairing rate-limited for {ip}");
                return PairAttemptResult.RateLimited;
            }
            q.Enqueue(now);
        }

        bool changed = false;
        try
        {
            lock (_gate)
            {
                if (_code is null || now >= _expires) return PairAttemptResult.NoActiveCode;
                var ok = code is { Length: 6 } &&
                         CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(code),
                             System.Text.Encoding.ASCII.GetBytes(_code));
                if (!ok)
                {
                    _wrong++;
                    AgentLog.Warn($"Wrong pairing code from {ip} ({_wrong}/{MaxWrongGuessesPerCode})");
                    if (_wrong >= MaxWrongGuessesPerCode) { _code = null; changed = true; AgentLog.Warn("Pairing code burned after too many wrong guesses."); }
                    return PairAttemptResult.WrongCode;
                }
                _code = null; // single use
                changed = true;
            }
            paired = clients.Add(clientName);
            return PairAttemptResult.Success;
        }
        finally
        {
            if (changed) Changed?.Invoke();
        }
    }
}
