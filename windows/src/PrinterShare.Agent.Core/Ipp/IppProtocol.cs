using System.Buffers.Binary;
using System.Text;

namespace PrinterShare.Agent.Ipp;

/// <summary>IPP/1.1–2.0 binary encoding (RFC 8010) — just what a driverless printer needs.</summary>
public static class IppTag
{
    // Delimiters
    public const byte OperationGroup = 0x01, JobGroup = 0x02, EndOfAttributes = 0x03, PrinterGroup = 0x04, UnsupportedGroup = 0x05;
    // Out-of-band
    public const byte Unsupported = 0x10, Unknown = 0x12, NoValue = 0x13;
    // Values
    public const byte Integer = 0x21, Boolean = 0x22, Enum = 0x23;
    public const byte OctetString = 0x30, DateTime = 0x31, Resolution = 0x32, RangeOfInteger = 0x33,
        BegCollection = 0x34, TextWithLanguage = 0x35, NameWithLanguage = 0x36, EndCollection = 0x37;
    public const byte Text = 0x41, Name = 0x42, Keyword = 0x44, Uri = 0x45, UriScheme = 0x46, Charset = 0x47,
        NaturalLanguage = 0x48, MimeMediaType = 0x49, MemberAttrName = 0x4A;
}

public static class IppOp
{
    public const short PrintJob = 0x0002, ValidateJob = 0x0004, CreateJob = 0x0005, SendDocument = 0x0006,
        CancelJob = 0x0008, GetJobAttributes = 0x0009, GetJobs = 0x000A, GetPrinterAttributes = 0x000B,
        CloseJob = 0x003B, IdentifyPrinter = 0x003C;
}

public static class IppStatus
{
    public const short Ok = 0x0000, OkIgnoredOrSubstituted = 0x0001;
    public const short BadRequest = 0x0400, Forbidden = 0x0401, NotAuthenticated = 0x0402, NotAuthorized = 0x0403,
        NotPossible = 0x0404, NotFound = 0x0406, RequestEntityTooLarge = 0x0408,
        DocumentFormatNotSupported = 0x040A, AttributesOrValuesNotSupported = 0x040B, DocumentFormatError = 0x0411;
    public const short InternalError = 0x0500, OperationNotSupported = 0x0501, VersionNotSupported = 0x0503,
        NotAcceptingJobs = 0x0506, Busy = 0x0507;
}

public readonly record struct IppRange(int Lower, int Upper);
public readonly record struct IppResolution(int X, int Y, byte Units); // Units: 3 = dots per inch

public sealed record IppValue(byte Tag, object? Value)
{
    public static IppValue Int(int v) => new(IppTag.Integer, v);
    public static IppValue EnumV(int v) => new(IppTag.Enum, v);
    public static IppValue Bool(bool v) => new(IppTag.Boolean, v);
    public static IppValue Keyword(string v) => new(IppTag.Keyword, v);
    public static IppValue TextV(string v) => new(IppTag.Text, v);
    public static IppValue NameV(string v) => new(IppTag.Name, v);
    public static IppValue UriV(string v) => new(IppTag.Uri, v);
    public static IppValue Mime(string v) => new(IppTag.MimeMediaType, v);
    public static IppValue Range(int lo, int hi) => new(IppTag.RangeOfInteger, new IppRange(lo, hi));
    public static IppValue Collection(params IppAttribute[] members) => new(IppTag.BegCollection, members.ToList());

    public string? AsString => Value as string;
    public int? AsInt => Value as int?;
}

public sealed record IppAttribute(string Name, List<IppValue> Values)
{
    public IppAttribute(string name, params IppValue[] values) : this(name, values.ToList()) { }
    public IppValue? First => Values.Count > 0 ? Values[0] : null;
}

public sealed class IppGroup(byte tag)
{
    public byte Tag { get; } = tag;
    public List<IppAttribute> Attributes { get; } = [];

    public IppAttribute? Get(string name) => Attributes.FirstOrDefault(a => a.Name == name);

    public IppGroup Add(string name, params IppValue[] values)
    {
        Attributes.Add(new IppAttribute(name, values));
        return this;
    }

    public IppGroup Add(string name, IEnumerable<IppValue> values)
    {
        var list = values.ToList();
        if (list.Count > 0) Attributes.Add(new IppAttribute(name, list));
        return this;
    }
}

public sealed class IppMessage
{
    public byte VersionMajor { get; set; } = 2;
    public byte VersionMinor { get; set; } = 0;
    /// <summary>Operation id in requests, status code in responses.</summary>
    public short Code { get; set; }
    public int RequestId { get; set; }
    public List<IppGroup> Groups { get; } = [];

    public IppGroup? Group(byte tag) => Groups.FirstOrDefault(g => g.Tag == tag);
    public IppAttribute? Find(byte groupTag, string name) => Group(groupTag)?.Get(name);

    /// <summary>Finds an attribute in any group (clients put job template attributes in the job group, some in operation).</summary>
    public IppAttribute? FindAny(string name) => Groups.Select(g => g.Get(name)).FirstOrDefault(a => a is not null);

    public IppGroup AddGroup(byte tag)
    {
        var g = new IppGroup(tag);
        Groups.Add(g);
        return g;
    }

    /// <summary>Response skeleton with the mandatory attributes-charset / attributes-natural-language.</summary>
    public static IppMessage ResponseTo(IppMessage request, short status, string? statusMessage = null)
    {
        var r = new IppMessage
        {
            VersionMajor = request.VersionMajor == 1 ? (byte)1 : (byte)2,
            VersionMinor = request.VersionMajor == 1 ? (byte)1 : (byte)0,
            Code = status, RequestId = request.RequestId,
        };
        var op = r.AddGroup(IppTag.OperationGroup)
            .Add("attributes-charset", new IppValue(IppTag.Charset, "utf-8"))
            .Add("attributes-natural-language", new IppValue(IppTag.NaturalLanguage, "en"));
        if (statusMessage is not null) op.Add("status-message", IppValue.TextV(Truncate(statusMessage, 255)));
        return r;
    }

    private static string Truncate(string s, int max) => Encoding.UTF8.GetByteCount(s) <= max ? s : s[..Math.Min(s.Length, max / 2)];

    // ------------------------------------------------------------------ encoding

    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(VersionMajor);
        ms.WriteByte(VersionMinor);
        WriteInt16(ms, Code);
        WriteInt32(ms, RequestId);
        foreach (var g in Groups)
        {
            ms.WriteByte(g.Tag);
            foreach (var a in g.Attributes) WriteAttribute(ms, a.Name, a.Values);
        }
        ms.WriteByte(IppTag.EndOfAttributes);
        return ms.ToArray();
    }

    private static void WriteAttribute(Stream s, string name, List<IppValue> values)
    {
        for (var i = 0; i < values.Count; i++) WriteValue(s, i == 0 ? name : "", values[i]);
    }

    private static void WriteValue(Stream s, string name, IppValue v)
    {
        s.WriteByte(v.Tag);
        WriteString16(s, name);
        switch (v.Tag)
        {
            case IppTag.Integer or IppTag.Enum:
                WriteInt16(s, 4); WriteInt32(s, (int)v.Value!); break;
            case IppTag.Boolean:
                WriteInt16(s, 1); s.WriteByte((bool)v.Value! ? (byte)1 : (byte)0); break;
            case IppTag.RangeOfInteger:
                var r = (IppRange)v.Value!;
                WriteInt16(s, 8); WriteInt32(s, r.Lower); WriteInt32(s, r.Upper); break;
            case IppTag.Resolution:
                var res = (IppResolution)v.Value!;
                WriteInt16(s, 9); WriteInt32(s, res.X); WriteInt32(s, res.Y); s.WriteByte(res.Units); break;
            case IppTag.BegCollection:
                WriteInt16(s, 0);
                foreach (var m in (List<IppAttribute>)v.Value!)
                {
                    s.WriteByte(IppTag.MemberAttrName);
                    WriteInt16(s, 0);
                    WriteString16(s, m.Name);
                    foreach (var mv in m.Values) WriteValue(s, "", mv);
                }
                s.WriteByte(IppTag.EndCollection);
                WriteInt16(s, 0); WriteInt16(s, 0);
                break;
            case IppTag.Unsupported or IppTag.Unknown or IppTag.NoValue:
                WriteInt16(s, 0); break;
            case IppTag.OctetString or IppTag.DateTime when v.Value is byte[] bytes:
                WriteInt16(s, (short)bytes.Length); s.Write(bytes); break;
            default:
                WriteString16(s, v.Value as string ?? ""); break;
        }
    }

    private static void WriteString16(Stream s, string str)
    {
        var b = Encoding.UTF8.GetBytes(str);
        WriteInt16(s, (short)b.Length);
        s.Write(b);
    }

    private static void WriteInt16(Stream s, short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); s.Write(b); }
    private static void WriteInt32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }

    // ------------------------------------------------------------------ decoding

    public sealed class FormatException(string m) : Exception(m);

    /// <summary>Reads the IPP header and attributes from <paramref name="s"/>, leaving it positioned at the document data.</summary>
    public static async Task<IppMessage> ReadAsync(Stream s, CancellationToken ct, int maxAttributeBytes = 1 << 20)
    {
        var r = new Reader(s, maxAttributeBytes);
        var m = new IppMessage
        {
            VersionMajor = await r.ByteAsync(ct),
            VersionMinor = await r.ByteAsync(ct),
            Code = await r.Int16Async(ct),
            RequestId = await r.Int32Async(ct),
        };
        IppGroup? group = null;
        IppAttribute? last = null;
        // Collection parsing state: stack of (member list, current member)
        var stack = new Stack<(List<IppAttribute> Members, IppAttribute? Current, IppAttribute Owner)>();

        while (true)
        {
            var tag = await r.ByteAsync(ct);
            if (tag == IppTag.EndOfAttributes) return m;
            if (tag < 0x10)
            {
                if (stack.Count > 0) throw new FormatException("Group delimiter inside a collection.");
                group = m.AddGroup(tag);
                last = null;
                continue;
            }
            if (tag == 0x7F) throw new FormatException("Extended tags are not supported.");
            if (group is null) throw new FormatException("Attribute before any group.");

            var name = await r.StringAsync(await r.Int16Async(ct), ct);
            var valueLength = await r.Int16Async(ct);
            var raw = await r.BytesAsync(valueLength, ct);

            if (stack.Count > 0)
            {
                var (members, current, owner) = stack.Pop();
                if (tag == IppTag.EndCollection)
                {
                    // Collection finished: attach to its owner (top-level attr or enclosing member).
                    continue;
                }
                if (tag == IppTag.MemberAttrName)
                {
                    var member = new IppAttribute(Encoding.UTF8.GetString(raw), new List<IppValue>());
                    members.Add(member);
                    stack.Push((members, member, owner));
                    continue;
                }
                if (current is null) throw new FormatException("Collection value without member name.");
                if (tag == IppTag.BegCollection)
                {
                    var nested = new List<IppAttribute>();
                    current.Values.Add(new IppValue(tag, nested));
                    stack.Push((members, current, owner));
                    stack.Push((nested, null, current));
                    continue;
                }
                current.Values.Add(Decode(tag, raw));
                stack.Push((members, current, owner));
                continue;
            }

            IppAttribute target;
            if (name.Length == 0)
            {
                target = last ?? throw new FormatException("Additional value without an attribute.");
            }
            else
            {
                target = new IppAttribute(name, new List<IppValue>());
                group.Attributes.Add(target);
                last = target;
            }
            if (tag == IppTag.BegCollection)
            {
                var members = new List<IppAttribute>();
                target.Values.Add(new IppValue(tag, members));
                stack.Push((members, null, target));
            }
            else target.Values.Add(Decode(tag, raw));
        }
    }

    private static IppValue Decode(byte tag, byte[] raw) => tag switch
    {
        IppTag.Integer or IppTag.Enum when raw.Length == 4 => new IppValue(tag, BinaryPrimitives.ReadInt32BigEndian(raw)),
        IppTag.Boolean when raw.Length == 1 => new IppValue(tag, raw[0] != 0),
        IppTag.RangeOfInteger when raw.Length == 8 => new IppValue(tag,
            new IppRange(BinaryPrimitives.ReadInt32BigEndian(raw), BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(4)))),
        IppTag.Resolution when raw.Length == 9 => new IppValue(tag,
            new IppResolution(BinaryPrimitives.ReadInt32BigEndian(raw), BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(4)), raw[8])),
        IppTag.Unsupported or IppTag.Unknown or IppTag.NoValue => new IppValue(tag, null),
        IppTag.OctetString or IppTag.DateTime => new IppValue(tag, raw),
        IppTag.TextWithLanguage or IppTag.NameWithLanguage => new IppValue(tag, DecodeWithLanguage(raw)),
        >= 0x40 and <= 0x5F => new IppValue(tag, Encoding.UTF8.GetString(raw)),
        _ => new IppValue(tag, raw),
    };

    private static string DecodeWithLanguage(byte[] raw)
    {
        if (raw.Length < 4) return "";
        var langLen = BinaryPrimitives.ReadInt16BigEndian(raw);
        var off = 2 + langLen;
        if (off + 2 > raw.Length) return "";
        var textLen = BinaryPrimitives.ReadInt16BigEndian(raw.AsSpan(off));
        return Encoding.UTF8.GetString(raw, off + 2, Math.Min(textLen, raw.Length - off - 2));
    }

    private sealed class Reader(Stream s, int max)
    {
        private int _read;
        private readonly byte[] _small = new byte[4];

        public async Task<byte> ByteAsync(CancellationToken ct) { await FillAsync(_small, 1, ct); return _small[0]; }
        public async Task<short> Int16Async(CancellationToken ct) { await FillAsync(_small, 2, ct); return BinaryPrimitives.ReadInt16BigEndian(_small); }
        public async Task<int> Int32Async(CancellationToken ct) { await FillAsync(_small, 4, ct); return BinaryPrimitives.ReadInt32BigEndian(_small); }

        public async Task<byte[]> BytesAsync(short len, CancellationToken ct)
        {
            if (len < 0) throw new FormatException("Negative length.");
            var b = new byte[len];
            await FillAsync(b, len, ct);
            return b;
        }

        public async Task<string> StringAsync(short len, CancellationToken ct) => Encoding.UTF8.GetString(await BytesAsync(len, ct));

        private async Task FillAsync(byte[] buf, int count, CancellationToken ct)
        {
            _read += count;
            if (_read > max) throw new FormatException("IPP attributes too large.");
            var off = 0;
            while (off < count)
            {
                var n = await s.ReadAsync(buf.AsMemory(off, count - off), ct);
                if (n == 0) throw new FormatException("Truncated IPP request.");
                off += n;
            }
        }
    }
}
