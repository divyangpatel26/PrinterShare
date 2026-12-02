using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using PrinterShare.Agent.Api;
using PrinterShare.Agent.Config;
using PrinterShare.Agent.Jobs;
using PrinterShare.Agent.Printing;
using PrinterShare.Agent.Security;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent;

public enum AgentRunState { Stopped, Starting, Running, Error }

/// <summary>Composition root used by the Windows tray app, the dev host and integration tests.</summary>
public sealed class AgentHost : IAsyncDisposable
{
    public AgentPaths Paths { get; }
    public SettingsStore Settings { get; }
    public ClientRegistry Clients { get; }
    public PairingManager Pairing { get; }
    public PrinterRegistry Printers { get; }
    public JobManager Jobs { get; }
    public IPrintBackend Backend { get; }

    private readonly CertificateManager _certs;
    private X509Certificate2? _cert;
    private ApiServer? _server;

    public AgentRunState State { get; private set; } = AgentRunState.Stopped;
    public string? StateDetail { get; private set; }
    public string CertificateFingerprint => _cert is null ? "" : Fingerprint.Of(_cert);

    public event Action? StateChanged;

    public AgentHost(IPrintBackend backend, ISecretProtector protector, AgentPaths? paths = null)
    {
        Paths = paths ?? new AgentPaths();
        Paths.EnsureCreated();
        AgentLog.Initialize(Paths.Logs);
        Backend = backend;
        Settings = new SettingsStore(Paths);
        Clients = new ClientRegistry(Paths);
        Pairing = new PairingManager(Clients);
        Printers = new PrinterRegistry(backend, Settings);
        Jobs = new JobManager(new JobStore(Paths.JobsFile), Printers, backend, Settings, Paths);
        _certs = new CertificateManager(Paths, protector);
    }

    public async Task StartAsync(IPAddress? bindAddress = null)
    {
        SetState(AgentRunState.Starting, null);
        try
        {
            _cert ??= _certs.LoadOrCreate(Dns.GetHostName());
            Jobs.Start();
            await StartServerAsync(bindAddress);
        }
        catch (Exception ex)
        {
            var detail = ex is IOException && ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? $"Port {Settings.Current.Port} is already in use. Is another copy of the agent running?"
                : ex.Message;
            AgentLog.Error("Agent failed to start: " + ex);
            SetState(AgentRunState.Error, detail);
        }
    }

    private async Task StartServerAsync(IPAddress? bindAddress)
    {
        var ctx = new AgentContext
        {
            Settings = Settings, Clients = Clients, Pairing = Pairing, Printers = Printers, Jobs = Jobs,
            CertificateFingerprint = () => CertificateFingerprint,
        };
        _server = new ApiServer(ctx);
        await _server.StartAsync(_cert!, Settings.Current.Port, bindAddress);
        SetState(AgentRunState.Running, null);
    }

    /// <summary>New TLS identity. Every Mac will see a certificate-changed warning and must re-pair.</summary>
    public async Task RegenerateCertificateAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _cert = _certs.Regenerate(Dns.GetHostName());
        await StartServerAsync(null);
    }

    public void RevokeClient(string clientId)
    {
        Clients.Revoke(clientId);
        Jobs.CancelPendingForClient(clientId);
    }

    private void SetState(AgentRunState s, string? detail)
    {
        State = s; StateDetail = detail;
        StateChanged?.Invoke();
    }

    /// <summary>IPv4 LAN addresses to show the user (Wi-Fi/Ethernet, up, not loopback/virtual if possible).</summary>
    public static IReadOnlyList<(string Interface, string Address)> LanAddresses()
    {
        var list = new List<(string, string)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") || desc.Contains("wsl")) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)
                    && !ua.Address.ToString().StartsWith("169.254."))
                    list.Add((ni.Name, ua.Address.ToString()));
        }
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        Jobs.Dispose();
        SetState(AgentRunState.Stopped, null);
    }
}
