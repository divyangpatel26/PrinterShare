using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PrinterShare.Agent.Util;

namespace PrinterShare.Agent.Network;

/// <summary>A DNS-SD service type to announce each printer under, e.g. "_ipp._tcp.local" on the plain IPP port.</summary>
public sealed record ServiceDef(string Type, int Port, bool Tls)
{
    public string Universal => "_universal._sub." + Type;
}

/// <summary>One printer announced on the local network.</summary>
public sealed record AdvertisedPrinter(string InstanceName, string ResourcePath, IReadOnlyDictionary<string, string> Txt);

/// <summary>
/// Minimal multicast DNS responder (RFC 6762) + DNS-SD (RFC 6763) so Macs list the PC's printers under
/// System Settings › Printers &amp; Scanners › Add Printer and iPhones/iPads show them in the AirPrint sheet.
/// Advertises <c>_ipps._tcp</c> (HTTPS port) and <c>_ipp._tcp</c> (plain local-only port), each with the
/// <c>_universal._sub</c> subtype AirPrint clients browse for, under its own host name
/// (<c>PrinterShare-&lt;PC&gt;.local</c>) so it never conflicts with Windows' own mDNS name.
/// Shares UDP 5353 with other responders (Windows DNS Client, Apple mDNSResponder) via address reuse.
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public const int MdnsPort = 5353;
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33, TypeAny = 255;
    private const uint Ttl = 120;

    private readonly string _hostName;   // e.g. PrinterShare-DESKTOP-ABC.local
    private readonly IReadOnlyList<ServiceDef> _services;
    private readonly Lock _gate = new();
    private IReadOnlyList<AdvertisedPrinter> _printers = [];
    private IReadOnlyList<IPAddress> _addresses = [];
    private Socket? _socket;
    private CancellationTokenSource? _cts;

    private const string ServicesMeta = "_services._dns-sd._udp.local";

    public MdnsAdvertiser(string machineName, int port) : this(machineName, [new ServiceDef("_ipps._tcp.local", port, true)]) { }

    public MdnsAdvertiser(string machineName, IReadOnlyList<ServiceDef> services)
    {
        // Host label: first part of the machine name, letters/digits/hyphens only (e.g. "DESKTOP-ABC").
        var shortName = machineName.Split('.')[0];
        var safe = new string(shortName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (safe.Length > 40) safe = safe[..40];
        _hostName = $"PrinterShare-{(safe.Length == 0 ? "PC" : safe)}.local";
        _services = services;
    }

    public string HostName => _hostName;

    public void Start()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        // SO_REUSEPORT so we can share 5353 with the OS responder (macOS/Linux; Windows only needs SO_REUSEADDR).
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
            s.SetRawSocketOption(0xFFFF, 0x0200, BitConverter.GetBytes(1));
        else if (OperatingSystem.IsLinux())
            s.SetRawSocketOption(1, 15, BitConverter.GetBytes(1));
        s.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        _socket = s;
        _cts = new CancellationTokenSource();
        RefreshInterfaces();
        _ = Task.Run(() => ReceiveLoop(_cts.Token));
        _ = Task.Run(() => MaintenanceLoop(_cts.Token));
        AgentLog.Info($"Announcing printers on the local network as {_hostName}");
    }

    /// <summary>Replaces the announced printers (e.g. after sharing changes) and announces the new set.</summary>
    public void Update(IReadOnlyList<AdvertisedPrinter> printers)
    {
        IReadOnlyList<AdvertisedPrinter> removed;
        lock (_gate)
        {
            removed = _printers.Where(old => printers.All(p => p.InstanceName != old.InstanceName)).ToList();
            _printers = printers;
        }
        if (removed.Count > 0) Send(BuildResponse(0, Records(removed, null, ttl: 0).ToList(), [], null));
        _ = Task.Run(AnnounceAsync);
    }

    private async Task AnnounceAsync()
    {
        // RFC 6762 §8.3: announce at least twice, one second apart.
        for (var i = 0; i < 2; i++)
        {
            List<Rr> all;
            lock (_gate) all = Records(_printers, _addresses, Ttl).ToList();
            if (all.Count > 0) Send(BuildResponse(0, all, [], null));
            await Task.Delay(1000);
        }
    }

    private async Task MaintenanceLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { return; }
            if (RefreshInterfaces()) _ = Task.Run(AnnounceAsync);
        }
    }

    /// <summary>Joins the mDNS group on each LAN interface. Returns true if addresses changed.</summary>
    private bool RefreshInterfaces()
    {
        var addrs = AgentHost.LanAddresses().Select(a => IPAddress.Parse(a.Address)).ToList();
        bool changed;
        lock (_gate)
        {
            changed = !addrs.SequenceEqual(_addresses);
            _addresses = addrs;
        }
        foreach (var a in addrs)
        {
            try { _socket?.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, a)); }
            catch (SocketException) { /* already joined */ }
        }
        return changed;
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[9000];
        while (!ct.IsCancellationRequested && _socket is { } s)
        {
            SocketReceiveFromResult r;
            try { r = await s.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            try { HandleQuery(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), (IPEndPoint)r.RemoteEndPoint); }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException) { /* malformed packet */ }
        }
    }

    // ------------------------------------------------------------------ query handling

    private sealed record Rr(string Name, ushort Type, bool Unique, uint Ttl, byte[] Data);

    internal void HandleQuery(byte[] p, IPEndPoint from)
    {
        if (p.Length < 12) return;
        var id = BinaryPrimitives.ReadUInt16BigEndian(p);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2));
        if ((flags & 0x8000) != 0) return; // a response, not a query
        int qd = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4));
        var off = 12;
        var questions = new List<(string Name, ushort Type, byte[] Raw)>();
        for (var i = 0; i < qd; i++)
        {
            var start = off;
            var name = ReadName(p, ref off);
            var type = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(off));
            off += 4; // type + class
            questions.Add((name, type, EncodeName(name).Concat(p.AsSpan(off - 4, 4).ToArray()).ToArray()));
        }

        List<AdvertisedPrinter> printers;
        List<IPAddress> addrs;
        lock (_gate) { printers = _printers.ToList(); addrs = _addresses.ToList(); }
        if (printers.Count == 0) return;

        var answers = new List<Rr>();
        var additional = new List<Rr>();
        foreach (var (name, type, _) in questions)
        {
            var n = name.TrimEnd('.');
            var svc = _services.FirstOrDefault(d => Eq(n, d.Type) || Eq(n, d.Universal));
            if (svc is not null)
            {
                if (type is TypePtr or TypeAny)
                {
                    foreach (var pr in printers) answers.Add(Ptr(n, Instance(pr, svc), Ttl));
                    foreach (var pr in printers) { additional.Add(Srv(pr, svc, Ttl)); additional.Add(Txt(pr, svc, Ttl)); }
                    additional.AddRange(addrs.Select(a => A(a, Ttl)));
                }
            }
            else if (Eq(n, ServicesMeta) && type is TypePtr or TypeAny)
            {
                answers.AddRange(_services.Select(d => Ptr(ServicesMeta, d.Type, Ttl)));
            }
            else if (Eq(n, _hostName) && type is TypeA or TypeAny)
            {
                answers.AddRange(addrs.Select(a => A(a, Ttl)));
            }
            else if (_services.SelectMany(d => printers.Select(pr => (d, pr))).FirstOrDefault(x => Eq(n, Instance(x.pr, x.d))) is { pr: not null } m)
            {
                if (type is TypeSrv or TypeAny) answers.Add(Srv(m.pr, m.d, Ttl));
                if (type is TypeTxt or TypeAny) answers.Add(Txt(m.pr, m.d, Ttl));
                additional.AddRange(addrs.Select(a => A(a, Ttl)));
            }
        }
        if (answers.Count == 0) return;

        var legacyUnicast = from.Port != MdnsPort; // one-shot resolver: reply directly, echo id + questions
        var packet = BuildResponse(legacyUnicast ? id : (ushort)0, answers, additional,
            legacyUnicast ? questions.Select(q => q.Raw).ToList() : null);
        if (legacyUnicast) _socket?.SendTo(packet, from);
        else Send(packet);
    }

    private void Send(byte[] packet)
    {
        List<IPAddress> addrs;
        lock (_gate) addrs = _addresses.ToList();
        lock (_sendGate)
        {
            // Send out of every LAN interface (PCs with Wi-Fi + Ethernet).
            foreach (var a in addrs.DefaultIfEmpty(IPAddress.Any))
            {
                try
                {
                    if (!a.Equals(IPAddress.Any))
                        _socket?.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, a.GetAddressBytes());
                    _socket?.SendTo(packet, new IPEndPoint(Group, MdnsPort));
                }
                catch (SocketException ex) { AgentLog.Warn($"mDNS send on {a} failed: {ex.SocketErrorCode}"); }
                catch (ObjectDisposedException) { return; }
            }
        }
    }

    private readonly Lock _sendGate = new();

    // ------------------------------------------------------------------ records

    private static string Instance(AdvertisedPrinter p, ServiceDef d) => $"{Label(p.InstanceName, 63)}.{d.Type}";

    private IEnumerable<Rr> Records(IEnumerable<AdvertisedPrinter> printers, IEnumerable<IPAddress>? addrs, uint ttl)
    {
        foreach (var p in printers)
            foreach (var d in _services)
            {
                yield return Ptr(d.Type, Instance(p, d), ttl);
                yield return Ptr(d.Universal, Instance(p, d), ttl);
                yield return Srv(p, d, ttl);
                yield return Txt(p, d, ttl);
            }
        if (addrs is not null) foreach (var a in addrs) yield return A(a, ttl);
    }

    private static Rr Ptr(string name, string target, uint ttl) => new(name, TypePtr, false, ttl, EncodeName(target));

    private Rr Srv(AdvertisedPrinter p, ServiceDef d, uint ttl)
    {
        var target = EncodeName(_hostName);
        var data = new byte[6 + target.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), (ushort)d.Port); // priority 0, weight 0
        target.CopyTo(data, 6);
        return new Rr(Instance(p, d), TypeSrv, true, ttl, data);
    }

    private static Rr Txt(AdvertisedPrinter p, ServiceDef d, uint ttl)
    {
        using var ms = new MemoryStream();
        foreach (var (k, v) in p.Txt)
        {
            if (k == "TLS" && !d.Tls) continue; // plain port can't upgrade to TLS
            var b = Encoding.UTF8.GetBytes($"{k}={v}");
            if (b.Length > 255) b = b[..255];
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        return new Rr(Instance(p, d), TypeTxt, true, ttl, ms.ToArray());
    }

    private Rr A(IPAddress a, uint ttl) => new(_hostName, TypeA, true, ttl, a.GetAddressBytes());

    private static byte[] BuildResponse(ushort id, IReadOnlyCollection<Rr> answers, IReadOnlyCollection<Rr> additional, IReadOnlyList<byte[]>? questions)
    {
        // De-duplicate additional records already in the answer section.
        var extra = additional.Where(x => !answers.Any(a => a.Name == x.Name && a.Type == x.Type && a.Data.SequenceEqual(x.Data)))
            .DistinctBy(x => (x.Name.ToLowerInvariant(), x.Type, Convert.ToBase64String(x.Data))).ToList();
        using var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, id);
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], 0x8400); // response, authoritative
        BinaryPrimitives.WriteUInt16BigEndian(h[4..], (ushort)(questions?.Count ?? 0));
        BinaryPrimitives.WriteUInt16BigEndian(h[6..], (ushort)answers.Count);
        BinaryPrimitives.WriteUInt16BigEndian(h[10..], (ushort)extra.Count);
        ms.Write(h);
        if (questions is not null) foreach (var q in questions) ms.Write(q);
        foreach (var r in answers.Concat(extra)) WriteRr(ms, r);
        return ms.ToArray();
    }

    private static void WriteRr(Stream s, Rr r)
    {
        s.Write(EncodeName(r.Name));
        Span<byte> b = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(b, r.Type);
        BinaryPrimitives.WriteUInt16BigEndian(b[2..], (ushort)(r.Unique ? 0x8001 : 0x0001)); // cache-flush for unique records
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], r.Ttl);
        BinaryPrimitives.WriteUInt16BigEndian(b[8..], (ushort)r.Data.Length);
        s.Write(b);
        s.Write(r.Data);
    }

    // ------------------------------------------------------------------ names

    /// <summary>Encodes a dotted name; the first label of a service instance may itself contain dots-free spaces etc.</summary>
    internal static byte[] EncodeName(string name)
    {
        using var ms = new MemoryStream();
        foreach (var label in SplitLabels(name))
        {
            var b = Encoding.UTF8.GetBytes(label);
            if (b.Length > 63) b = b[..63];
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static IEnumerable<string> SplitLabels(string name) =>
        name.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);

    internal static string ReadName(byte[] p, ref int off)
    {
        var labels = new List<string>();
        var pos = off;
        var jumped = false;
        for (var guard = 0; guard < 128; guard++)
        {
            var len = p[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                var ptr = ((len & 0x3F) << 8) | p[pos + 1];
                if (!jumped) off = pos + 2;
                jumped = true;
                pos = ptr;
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(p, pos + 1, len));
            pos += 1 + len;
        }
        if (!jumped) off = pos;
        return string.Join('.', labels);
    }

    private static bool Eq(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>A DNS label without dots (dots would split it), trimmed to a UTF-8 byte budget.</summary>
    public static string Label(string s, int maxBytes)
    {
        var clean = new string(s.Select(c => c == '.' ? ' ' : char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        while (Encoding.UTF8.GetByteCount(clean) > maxBytes) clean = clean[..^1];
        return clean.Length == 0 ? "Printer" : clean;
    }

    public void Dispose()
    {
        // Goodbye packets (TTL 0) so Macs drop the printers immediately.
        try
        {
            List<Rr> bye;
            lock (_gate) bye = Records(_printers, null, 0).ToList();
            if (bye.Count > 0) Send(BuildResponse(0, bye, [], null));
        }
        catch { /* best effort */ }
        _cts?.Cancel();
        _socket?.Dispose();
        _socket = null;
    }
}
