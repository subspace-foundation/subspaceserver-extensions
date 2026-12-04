using System.Buffers.Binary;

namespace OpenSubSpace.Extensions;

/// <summary>
/// Encodes and decodes extension frames as specified by the extension-packet page of
/// subspace-extensions (proto 1). Decoding follows the page's decoding order, so the
/// error reported for a bad frame is the one the conformance vectors expect.
/// </summary>
public static class ExtCodec
{
    /// <summary>The extension frame's game packet type byte (provisional, see the spec).</summary>
    public const byte PacketType = 0x40;

    /// <summary>The wire version this codec implements.</summary>
    public const byte Proto = 1;

    /// <summary><c>pack_idx</c> of control messages.</summary>
    public const ushort ControlIdx = 0xFFFF;

    public const int HeaderSize = 8;

    /// <summary>The datagram frame limit before <c>max_datagram</c> is granted.</summary>
    public const int DefaultMaxFrame = 480;

    /// <summary>Bytes left for core, reliable and encryption headers around a frame.</summary>
    public const int DatagramOverhead = 32;

    /// <summary>The largest frame in a sized transfer, header included.</summary>
    public const int SizedMax = 16 * 1024 * 1024;

    /// <summary>The <c>max_datagram</c> value assumed when it is not granted.</summary>
    public const ushort DefaultMaxDatagram = 512;

    private const byte FlagLong = 0x01;

    public static ExtFrame Decode(ReadOnlySpan<byte> bytes, FrameVia via, int maxFrame = DefaultMaxFrame)
    {
        if (bytes.Length == 0)
            throw Fail(ExtErrorCode.Truncated);
        if (bytes[0] != PacketType)
            throw Fail(ExtErrorCode.WrongType);
        if (bytes.Length < 2)
            throw Fail(ExtErrorCode.Truncated);
        if (bytes[1] != Proto)
            throw Fail(ExtErrorCode.UnknownProto);
        if (bytes.Length < HeaderSize)
            throw Fail(ExtErrorCode.Truncated);

        byte msgId = bytes[2];
        bool isLong = (bytes[3] & FlagLong) != 0;
        ushort packIdx = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);

        if (via == FrameVia.Datagram)
        {
            if (isLong)
                throw Fail(ExtErrorCode.Malformed);
            if (bytes.Length > maxFrame)
                throw Fail(ExtErrorCode.Oversize);
        }
        else if (bytes.Length > SizedMax)
        {
            throw Fail(ExtErrorCode.Oversize);
        }

        if (isLong)
        {
            if (len != 0)
                throw Fail(ExtErrorCode.Malformed);
        }
        else
        {
            int rest = bytes.Length - HeaderSize;
            if (rest < len)
                throw Fail(ExtErrorCode.Truncated);
            if (rest > len)
                throw Fail(ExtErrorCode.LengthMismatch);
        }

        if (!Enum.IsDefined((ExtMsg)msgId))
            throw Fail(ExtErrorCode.UnknownMsg);
        var msg = (ExtMsg)msgId;
        if ((msg == ExtMsg.Data) == (packIdx == ControlIdx))
            throw Fail(ExtErrorCode.BadPackIdx);

        return new ExtFrame(packIdx, isLong, DecodeBody(msg, bytes[HeaderSize..]));
    }

    public static byte[] Encode(ExtFrame frame, FrameVia via, int maxFrame = DefaultMaxFrame)
    {
        if ((frame.Msg == ExtMsg.Data) == (frame.PackIdx == ControlIdx))
            throw Fail(ExtErrorCode.BadPackIdx);
        if (frame.Long && via == FrameVia.Datagram)
            throw Fail(ExtErrorCode.Malformed);

        var body = new Writer();
        EncodeBody(frame.Body, body);
        if (!frame.Long && body.Length > ushort.MaxValue)
            throw Fail(ExtErrorCode.Oversize);

        int total = HeaderSize + body.Length;
        if (via == FrameVia.Datagram ? total > maxFrame : total > SizedMax)
            throw Fail(ExtErrorCode.Oversize);

        var output = new byte[total];
        output[0] = PacketType;
        output[1] = Proto;
        output[2] = (byte)frame.Msg;
        output[3] = frame.Long ? FlagLong : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(4), frame.PackIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6), frame.Long ? (ushort)0 : (ushort)body.Length);
        body.CopyTo(output.AsSpan(HeaderSize));
        return output;
    }

    /// <summary>
    /// Decodes a <c>CAPS</c> and the <c>CAPS_ACK</c> answering it (both datagrams) and checks
    /// that the answer grants nothing that was not offered.
    /// </summary>
    public static AckCheck CheckAck(ReadOnlySpan<byte> capsFrame, ReadOnlySpan<byte> ackFrame)
    {
        ExtFrame c = Decode(capsFrame, FrameVia.Datagram);
        ExtFrame a = Decode(ackFrame, FrameVia.Datagram);
        if (c.Body is not CapsBody offer || a.Body is not CapsAckBody grant)
            throw Fail(ExtErrorCode.Malformed);

        if (grant.ExtProtocol > offer.ExtProtocol)
            throw Fail(ExtErrorCode.NotOffered);

        Capabilities o = offer.Caps, g = grant.Caps;
        if ((g.PositionsExt && !o.PositionsExt)
            || (g.TileLayer && !o.TileLayer)
            || (g.ShipVisual && !o.ShipVisual)
            || (g.LoginToken && !o.LoginToken)
            || (g.Commands && !o.Commands)
            || !ListGranted(o.Compress, g.Compress)
            || !ListGranted(o.Transport, g.Transport)
            || (g.MaxDatagram is ushort granted && (o.MaxDatagram is not ushort offered || granted > offered))
            || (g.PositionRate is byte grantedDelay && (o.PositionRate is not byte offeredDelay || grantedDelay < offeredDelay)))
        {
            throw Fail(ExtErrorCode.NotOffered);
        }

        int maxFrame = (g.MaxDatagram ?? DefaultMaxDatagram) - DatagramOverhead;
        return new AckCheck(grant.ExtProtocol, g, maxFrame);
    }

    private static bool ListGranted(IReadOnlyList<byte>? offered, IReadOnlyList<byte>? granted) =>
        granted is null || (offered is not null && offered.Contains(granted[0]));

    private static ExtFrameException Fail(ExtErrorCode code) => new(code);

    // ---- bodies ----

    private static ExtBody DecodeBody(ExtMsg msg, ReadOnlySpan<byte> payload)
    {
        var r = new Reader(payload);
        switch (msg)
        {
            case ExtMsg.Caps:
            {
                byte ep = r.U8(), api = r.U8();
                if (ep == 0 || api == 0)
                    throw Fail(ExtErrorCode.Malformed);
                Capabilities caps = DecodeCaps(ref r, ack: false);
                int n = r.U8();
                var packs = new List<PackEntry>();
                for (int i = 0; i < n; i++)
                    packs.Add(DecodePack(ref r));
                return new CapsBody(ep, api, caps, packs);
            }
            case ExtMsg.CapsAck:
            {
                byte ep = r.U8();
                if (ep == 0)
                    throw Fail(ExtErrorCode.Malformed);
                Capabilities caps = DecodeCaps(ref r, ack: true);
                int n = r.U8();
                var packs = new List<AckPackEntry>();
                var seen = new HashSet<ushort>();
                for (int i = 0; i < n; i++)
                {
                    PackEntry e = DecodePack(ref r);
                    byte flags = r.U8();
                    ushort idx = r.U16();
                    int kind = flags & 0x03;
                    if ((kind != 1 && kind != 2) || idx == ControlIdx || !seen.Add(idx))
                        throw Fail(ExtErrorCode.Malformed);
                    packs.Add(new AckPackEntry(e, kind == 1, idx));
                }
                return new CapsAckBody(ep, caps, packs);
            }
            case ExtMsg.PackWant:
                return new PackWantBody(r.Take(32).ToArray());
            case ExtMsg.PackBlob:
            {
                byte[] sha = r.Take(32).ToArray();
                uint zipLen = r.U32();
                if (zipLen > (uint)r.Remaining)
                    throw Fail(ExtErrorCode.Truncated);
                return new PackBlobBody(sha, r.Take((int)zipLen).ToArray());
            }
            case ExtMsg.PackUnavailable:
            {
                byte[] sha = r.Take(32).ToArray();
                return new PackUnavailableBody(sha, r.U8());
            }
            case ExtMsg.Data:
                return new DataBody(payload.ToArray());
            case ExtMsg.TileLayer:
                return new TileLayerBody(payload.ToArray());
            case ExtMsg.PosExt:
                return new PosExtBody(payload.ToArray());
            case ExtMsg.ShipVisual:
            {
                ushort pid = r.U16(), radius = r.U16();
                byte kind = r.U8(), flags = r.U8();
                if (kind > 7 || radius > ShipVisualBody.MaxRadiusPx)
                    throw Fail(ExtErrorCode.Malformed);
                if ((flags & 0x01) == 0)
                    return new ShipVisualBody(pid, radius, kind, null);
                ushort sprite = r.U16(), sheetPack = r.U16();
                if (sprite == 0 || sheetPack == ControlIdx)
                    throw Fail(ExtErrorCode.Malformed);
                return new ShipVisualBody(pid, radius, kind, sprite, sheetPack);
            }
            case ExtMsg.CmdListReq or ExtMsg.CmdList or ExtMsg.CmdListChanged:
                return CommandList.Decode(msg, payload);
            default:
                throw Fail(ExtErrorCode.UnknownMsg);
        }
    }

    private static Capabilities DecodeCaps(ref Reader r, bool ack)
    {
        int count = r.U8();
        var seen = new HashSet<byte>();
        var caps = new Capabilities();
        for (int i = 0; i < count; i++)
        {
            byte id = r.U8();
            byte valueLen = r.U8();
            ReadOnlySpan<byte> value = r.Take(valueLen);
            if (id == 0 || !seen.Add(id))
                throw Fail(ExtErrorCode.Malformed);

            switch (id)
            {
                case CapId.PositionsExt or CapId.TileLayer or CapId.ShipVisual or CapId.LoginToken or CapId.Commands:
                    if (valueLen != 0)
                        throw Fail(ExtErrorCode.Malformed);
                    caps = id switch
                    {
                        CapId.PositionsExt => caps with { PositionsExt = true },
                        CapId.TileLayer => caps with { TileLayer = true },
                        CapId.ShipVisual => caps with { ShipVisual = true },
                        CapId.Commands => caps with { Commands = true },
                        _ => caps with { LoginToken = true },
                    };
                    break;
                case CapId.Compress or CapId.Transport:
                {
                    byte known = id == CapId.Compress ? AlgorithmId.Zstd : AlgorithmId.Quic;
                    if (valueLen == 0 || value.Contains((byte)0) || HasDuplicates(value))
                        throw Fail(ExtErrorCode.Malformed);
                    var list = new List<byte>();
                    foreach (byte b in value)
                    {
                        if (b == known)
                            list.Add(b);
                    }
                    if (ack && (valueLen != 1 || list.Count == 0))
                        throw Fail(ExtErrorCode.Malformed);
                    if (list.Count > 0)
                        caps = id == CapId.Compress ? caps with { Compress = list } : caps with { Transport = list };
                    break;
                }
                case CapId.MaxDatagram:
                {
                    if (valueLen != 2)
                        throw Fail(ExtErrorCode.Malformed);
                    ushort n = BinaryPrimitives.ReadUInt16LittleEndian(value);
                    if (n is < 512 or > 1400)
                        throw Fail(ExtErrorCode.Malformed);
                    caps = caps with { MaxDatagram = n };
                    break;
                }
                case CapId.PositionRate:
                    if (valueLen != 1 || !IsPositionDelay(value[0]))
                        throw Fail(ExtErrorCode.Malformed);
                    caps = caps with { PositionRate = value[0] };
                    break;
                default:
                    // Unknown capability: skipped in CAPS, but a CAPS_ACK can only grant what was offered.
                    if (ack)
                        throw Fail(ExtErrorCode.Malformed);
                    break;
            }
        }
        return caps;
    }

    private static bool IsPositionDelay(byte delay) => delay is >= CapId.PositionRateMin and <= CapId.PositionRateMax;

    private static bool HasDuplicates(ReadOnlySpan<byte> values)
    {
        Span<bool> seen = stackalloc bool[256];
        foreach (byte b in values)
        {
            if (seen[b])
                return true;
            seen[b] = true;
        }
        return false;
    }

    private static PackEntry DecodePack(ref Reader r)
    {
        int idLen = r.U8();
        if (idLen is < 1 or > 64)
            throw Fail(ExtErrorCode.Malformed);
        ReadOnlySpan<byte> id = r.Take(idLen);
        foreach (byte b in id)
        {
            bool ok = b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9')
                or (byte)'.' or (byte)'-' or (byte)'_';
            if (!ok)
                throw Fail(ExtErrorCode.Malformed);
        }
        ushort major = r.U16(), minor = r.U16(), patch = r.U16();
        byte[] sha = r.Take(32).ToArray();
        return new PackEntry(System.Text.Encoding.ASCII.GetString(id), major, minor, patch, sha);
    }

    private static void EncodeBody(ExtBody body, Writer w)
    {
        switch (body)
        {
            case CapsBody b:
                w.U8(b.ExtProtocol);
                w.U8(b.ApiVersion);
                EncodeCaps(b.Caps, w);
                w.U8(checked((byte)b.Packs.Count));
                foreach (PackEntry e in b.Packs)
                    EncodePack(e, w);
                break;
            case CapsAckBody b:
                w.U8(b.ExtProtocol);
                EncodeCaps(b.Caps, w);
                w.U8(checked((byte)b.Packs.Count));
                foreach (AckPackEntry e in b.Packs)
                {
                    EncodePack(e.Pack, w);
                    w.U8(e.Required ? (byte)1 : (byte)2);
                    w.U16(e.PackIdx);
                }
                break;
            case PackWantBody b:
                w.Bytes(Sha(b.Sha256));
                break;
            case PackBlobBody b:
                w.Bytes(Sha(b.Sha256));
                w.U32((uint)b.Zip.Length);
                w.Bytes(b.Zip);
                break;
            case PackUnavailableBody b:
                w.Bytes(Sha(b.Sha256));
                w.U8(b.Reason);
                break;
            case DataBody b:
                w.Bytes(b.Data);
                break;
            case TileLayerBody b:
                w.Bytes(b.Body);
                break;
            case PosExtBody b:
                w.Bytes(b.Body);
                break;
            case ShipVisualBody b:
                if (b.ShipKind > 7 || b.RadiusPx > ShipVisualBody.MaxRadiusPx
                    || b.SpriteId.HasValue != b.SheetPackIdx.HasValue || b.SpriteId == 0 || b.SheetPackIdx == ControlIdx)
                {
                    throw Fail(ExtErrorCode.Malformed);
                }
                w.U16(b.Pid);
                w.U16(b.RadiusPx);
                w.U8(b.ShipKind);
                w.U8(b.SpriteId.HasValue ? (byte)1 : (byte)0);
                if (b.SpriteId is ushort sprite && b.SheetPackIdx is ushort sheetPack)
                {
                    w.U16(sprite);
                    w.U16(sheetPack);
                }
                break;
            case CmdListReqBody or CmdListBody or CmdListChangedBody:
                w.Bytes(CommandList.Encode(body));
                break;
            default:
                throw new ArgumentException($"unknown body type {body.GetType().Name}", nameof(body));
        }
    }

    private static void EncodeCaps(Capabilities caps, Writer w)
    {
        // Ascending cap_id order, as the page asks of encoders.
        var entries = new List<(byte Id, byte[] Value)>();
        if (caps.PositionsExt) entries.Add((CapId.PositionsExt, []));
        if (caps.TileLayer) entries.Add((CapId.TileLayer, []));
        if (caps.ShipVisual) entries.Add((CapId.ShipVisual, []));
        if (caps.Compress is { } compress) entries.Add((CapId.Compress, [.. compress]));
        if (caps.MaxDatagram is ushort md)
        {
            var v = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(v, md);
            entries.Add((CapId.MaxDatagram, v));
        }
        if (caps.Transport is { } transport) entries.Add((CapId.Transport, [.. transport]));
        if (caps.LoginToken) entries.Add((CapId.LoginToken, []));
        if (caps.PositionRate is byte delay)
        {
            if (!IsPositionDelay(delay))
                throw Fail(ExtErrorCode.Malformed);
            entries.Add((CapId.PositionRate, [delay]));
        }
        if (caps.Commands) entries.Add((CapId.Commands, []));

        w.U8((byte)entries.Count);
        foreach ((byte id, byte[] value) in entries)
        {
            w.U8(id);
            w.U8(checked((byte)value.Length));
            w.Bytes(value);
        }
    }

    private static void EncodePack(PackEntry e, Writer w)
    {
        byte[] id = System.Text.Encoding.ASCII.GetBytes(e.Id);
        w.U8(checked((byte)id.Length));
        w.Bytes(id);
        w.U16(e.Major);
        w.U16(e.Minor);
        w.U16(e.Patch);
        w.Bytes(Sha(e.Sha256));
    }

    private static byte[] Sha(byte[] sha) =>
        sha.Length == 32 ? sha : throw new ArgumentException("a SHA-256 is 32 bytes", nameof(sha));

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public readonly int Remaining => _data.Length - _pos;

        public ReadOnlySpan<byte> Take(int n)
        {
            if (n > Remaining)
                throw Fail(ExtErrorCode.Truncated);
            ReadOnlySpan<byte> s = _data.Slice(_pos, n);
            _pos += n;
            return s;
        }

        public byte U8() => Take(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    }

    private sealed class Writer
    {
        private readonly List<byte> _buf = [];

        public int Length => _buf.Count;

        public void U8(byte v) => _buf.Add(v);

        public void U16(ushort v)
        {
            _buf.Add((byte)v);
            _buf.Add((byte)(v >> 8));
        }

        public void U32(uint v)
        {
            U16((ushort)v);
            U16((ushort)(v >> 16));
        }

        public void Bytes(ReadOnlySpan<byte> v)
        {
            foreach (byte b in v)
                _buf.Add(b);
        }

        public void CopyTo(Span<byte> dest) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buf).CopyTo(dest);
    }
}
