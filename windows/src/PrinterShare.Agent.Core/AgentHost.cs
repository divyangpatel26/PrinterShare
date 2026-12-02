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
    private bool _discoveryHooked;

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
            Ipp = new Ipp.IppPrinterService(Clients, Printers, Jobs, Settings, Backend),
            StandardIppActive = () => StandardIppActive,
        };
        _server = new ApiServer(ctx);
        StandardIppActive = Settings.Current.StandardIppPort > 0 && PortIsFree(Settings.Current.StandardIppPort, bindAddress);
        if (Settings.Current.StandardIppPort > 0 && !StandardIppActive)
            AgentLog.Warn($"Port {Settings.Current.StandardIppPort} is used by another program; devices can still use port {Settings.Current.AirPrintPort}.");
        await _server.StartAsync(_cert!, Settings.Current.Port, bindAddress, Settings.Current.AirPrintPort,
            StandardIppActive ? Settings.Current.StandardIppPort : null);
        SetState(AgentRunState.Running, null);
        if (!_discoveryHooked)
        {
            _discoveryHooked = true;
            Settings.Changed += () => Task.Run(UpdateNetworkDiscovery);
        }
        UpdateNetworkDiscovery();
    }

    /// <summary>New TLS identity. Every Mac will see a certificate-changed warning and must re-pair.</summary>
    public async Task RegenerateCertificateAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _cert = _certs.Regenerate(Dns.GetHostName());
        await StartServerAsync(null);
    }

    /// <summary>True when the standard IPP port (631) is being served.</summary>
    public bool StandardIppActive { get; private set; }

    /// <summary>Port devices should use for plain IPP: 631 when available, else the AirPrint port.</summary>
    public int PublicIppPort => StandardIppActive ? Settings.Current.StandardIppPort : Settings.Current.AirPrintPort;

    private static bool PortIsFree(int port, IPAddress? bind)
    {
        try
        {
            var l = new TcpListener(bind ?? IPAddress.Any, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    // ------------------------------------------------------------------ agent window

    private Admin.AdminServer? _admin;

    /// <summary>Address of the agent's own window (127.0.0.1 + per-launch key); null until started.</summary>
    public string? AdminUrl => _admin is { Port: > 0 } a ? a.Url : null;

    /// <summary>Starts the local-only agent window. Uses the configured port, or any free one if it's taken.</summary>
    public async Task StartAdminAsync(Admin.IDesktopIntegration desktop)
    {
        if (_admin is not null) return;
        var admin = new Admin.AdminServer(this, desktop);
        var port = Settings.Current.AdminPort > 0 && PortIsFree(Settings.Current.AdminPort, IPAddress.Loopback)
            ? Settings.Current.AdminPort : FreeLoopbackPort();
        await admin.StartAsync(port);
        _admin = admin;
    }

    private static int FreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public void RevokeClient(string clientId)
    {
        Clients.Revoke(clientId);
        Jobs.CancelPendingForClient(clientId);
    }

    // ------------------------------------------------------------------ Bonjour

    private Network.MdnsAdvertiser? _mdns;
    private readonly Lock _mdnsGate = new();

    /// <summary>Starts/stops/refreshes the Bonjour announcement to match settings and shared printers.</summary>
    public void UpdateNetworkDiscovery()
    {
        lock (_mdnsGate)
        {
            if (!Settings.Current.NetworkDiscovery || State != AgentRunState.Running)
            {
                _mdns?.Dispose();
                _mdns = null;
                return;
            }
            if (_mdns is null)
            {
                try
                {
                    _mdns = new Network.MdnsAdvertiser(Dns.GetHostName(),
                    [
                        new Network.ServiceDef("_ipps._tcp.local", Settings.Current.Port, Tls: true),
                        // iPhone/iPad, Android, Windows, ChromeOS: plain IPP on 631 when we have it.
                        new Network.ServiceDef("_ipp._tcp.local", PublicIppPort, Tls: false),
                    ]);
                    _mdns.Start();
                }
                catch (Exception ex)
                {
                    AgentLog.Error($"Could not start network announcement (mDNS, UDP 5353): {ex.Message}");
                    _mdns?.Dispose();
                    _mdns = null;
                    return;
                }
            }
            _mdns.Update(BuildAdvertisedPrinters());
        }
    }

    public string? NetworkHostName => _mdns?.HostName;

    private List<Network.AdvertisedPrinter> BuildAdvertisedPrinters()
    {
        var pcName = Settings.Current.AgentName;
        var list = new List<Network.AdvertisedPrinter>();
        foreach (var p in Printers.ListShared())
        {
            PrinterCapabilities? caps = null;
            try { caps = Printers.GetCapabilities(p.Id); } catch { /* still advertise */ }
            var txt = new Dictionary<string, string>
            {
                ["txtvers"] = "1",
                ["qtotal"] = "1",
                ["rp"] = $"{Ipp.IppPrinterService.PathPrefix.TrimStart('/')}/{p.Id}",
                ["ty"] = p.Name,
                ["product"] = $"({p.Name})",
                ["note"] = pcName,
                ["pdl"] = "application/pdf,image/pwg-raster,image/urf,image/jpeg,image/png",
                ["URF"] = caps is null ? "V1.4,CP1,IS1,MT1-2,OB10,PQ4,RS300,W8" : Ipp.IppPrinterService.UrfSupported(caps),
                ["Color"] = caps?.SupportsColor == true ? "T" : "F",
                ["Duplex"] = caps?.SupportsDuplex == true ? "T" : "F",
                ["UUID"] = Ipp.IppPrinterService.PrinterUuid(Settings.Current.AgentId, p.Id).ToString(),
                ["TLS"] = "1.2",
                ["kind"] = "document",
                ["priority"] = "50",
                ["air"] = "none",
                ["Transparent"] = "T",
                ["Binary"] = "T",
                ["TBCP"] = "F",
                ["adminurl"] = $"https://{Dns.GetHostName()}:{Settings.Current.Port}/",
            };
            list.Add(new Network.AdvertisedPrinter(p.Name, txt["rp"], txt));
        }
        return list;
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
        if (_admin is not null) { await _admin.DisposeAsync(); _admin = null; }
        lock (_mdnsGate) { _mdns?.Dispose(); _mdns = null; }
        if (_server is not null) await _server.DisposeAsync();
        Jobs.Dispose();
        SetState(AgentRunState.Stopped, null);
    }
}
