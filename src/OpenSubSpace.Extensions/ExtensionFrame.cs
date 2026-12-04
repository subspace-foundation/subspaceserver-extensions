namespace OpenSubSpace.Extensions;

/// <summary>Message types of the extension frame (spec extension-packet, "Messages").</summary>
public enum ExtMsg : byte
{
    Caps = 0x01,
    CapsAck = 0x02,
    PackWant = 0x03,
    PackBlob = 0x04,
    PackUnavailable = 0x05,
    Data = 0x10,
    TileLayer = 0x11,
    ShipVisual = 0x12,

    /// <summary>Extended positions (spec page <c>positions-ext</c>); the body is <see cref="PosExt"/>.</summary>
    PosExt = 0x13,

    /// <summary>Command discovery (spec page <c>commands</c>): the client asks for the list.</summary>
    CmdListReq = 0x14,

    /// <summary>Command discovery: the server's list (<see cref="CmdListBody"/>).</summary>
    CmdList = 0x15,

    /// <summary>Command discovery: the list has a new revision.</summary>
    CmdListChanged = 0x16,
}

/// <summary>How a frame travels: as one game datagram, or inside a sized transfer.</summary>
public enum FrameVia
{
    Datagram,
    Sized,
}

/// <summary>The error codes of the extension-packet page.</summary>
public enum ExtErrorCode
{
    Truncated,
    WrongType,
    UnknownProto,
    UnknownMsg,
    LengthMismatch,
    Oversize,
    BadPackIdx,
    Malformed,
    NotOffered,

    /// <summary>A message body's <c>kind</c> is not one its spec page defines (<c>TILE_LAYER</c>).</summary>
    UnknownKind,
}

/// <summary>A frame was refused. Every error means the frame is dropped.</summary>
public sealed class ExtFrameException(ExtErrorCode code)
    : Exception($"extension frame refused: {code}")
{
    public ExtErrorCode Code { get; } = code;
}

/// <summary>
/// Negotiated capabilities. Only known capabilities are kept. List capabilities hold
/// only the ids this implementation knows, in the order received; <c>null</c> means
/// not present (or present with no known id left).
/// </summary>
public sealed record Capabilities
{
    public bool PositionsExt { get; init; }
    public bool TileLayer { get; init; }
    public bool ShipVisual { get; init; }
    public IReadOnlyList<byte>? Compress { get; init; }
    public ushort? MaxDatagram { get; init; }
    public IReadOnlyList<byte>? Transport { get; init; }
    public bool LoginToken { get; init; }

    /// <summary>
    /// <c>position_rate</c>: in a <c>CAPS</c>, the shortest delay between position packets the
    /// client offers to send, in ticks; in a <c>CAPS_ACK</c>, the delay it is to use. 1 to 100.
    /// </summary>
    public byte? PositionRate { get; init; }

    /// <summary><c>commands</c>: command discovery (spec page <c>commands</c>).</summary>
    public bool Commands { get; init; }

    public static Capabilities None { get; } = new();
}

/// <summary>Capability ids (spec extension-packet, "Capabilities").</summary>
public static class CapId
{
    public const byte PositionsExt = 0x01;
    public const byte TileLayer = 0x02;
    public const byte ShipVisual = 0x03;
    public const byte Compress = 0x04;
    public const byte MaxDatagram = 0x05;
    public const byte Transport = 0x06;
    public const byte LoginToken = 0x07;
    public const byte PositionRate = 0x08;
    public const byte Commands = 0x09;

    /// <summary>The smallest <c>position_rate</c> delay, in ticks.</summary>
    public const byte PositionRateMin = 1;

    /// <summary>The largest <c>position_rate</c> delay, in ticks.</summary>
    public const byte PositionRateMax = 100;
}

/// <summary>Known algorithm ids inside the <c>compress</c> and <c>transport</c> lists.</summary>
public static class AlgorithmId
{
    public const byte Zstd = 0x01;
    public const byte Quic = 0x01;
}

/// <summary>A pack entry: id, version and the SHA-256 of the pack archive.</summary>
public sealed record PackEntry(string Id, ushort Major, ushort Minor, ushort Patch, byte[] Sha256)
{
    public string Version => $"{Major}.{Minor}.{Patch}";
}

/// <summary>A pack entry in <c>CAPS_ACK</c>, with its flags and assigned index.</summary>
public sealed record AckPackEntry(PackEntry Pack, bool Required, ushort PackIdx);

/// <summary>The body of a frame. The concrete type decides the message type.</summary>
public abstract record ExtBody
{
    public abstract ExtMsg Msg { get; }
}

public sealed record CapsBody(byte ExtProtocol, byte ApiVersion, Capabilities Caps, IReadOnlyList<PackEntry> Packs) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.Caps;
}

public sealed record CapsAckBody(byte ExtProtocol, Capabilities Caps, IReadOnlyList<AckPackEntry> Packs) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.CapsAck;
}

public sealed record PackWantBody(byte[] Sha256) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.PackWant;
}

public sealed record PackBlobBody(byte[] Sha256, byte[] Zip) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.PackBlob;
}

public sealed record PackUnavailableBody(byte[] Sha256, byte Reason) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.PackUnavailable;
}

public sealed record DataBody(byte[] Data) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.Data;
}

public sealed record TileLayerBody(byte[] Body) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.TileLayer;
}

/// <summary>
/// <c>SHIP_VISUAL</c>. <see cref="SpriteId"/> (a ship sheet id, 1–65535) and
/// <see cref="SheetPackIdx"/> (the receiver's <c>pack_idx</c> of the pack holding it) are both
/// present or both absent.
/// </summary>
public sealed record ShipVisualBody(ushort Pid, ushort RadiusPx, byte ShipKind, ushort? SpriteId, ushort? SheetPackIdx = null) : ExtBody
{
    /// <summary>The largest collision radius, in pixels.</summary>
    public const ushort MaxRadiusPx = 1024;

    public override ExtMsg Msg => ExtMsg.ShipVisual;
}

/// <summary>
/// A <c>POS_EXT</c> frame. The frame level keeps the body opaque, as for
/// <see cref="TileLayerBody"/>; <see cref="PosExt.Decode"/> reads it.
/// </summary>
public sealed record PosExtBody(byte[] Body) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.PosExt;
}

/// <summary>A decoded extension frame.</summary>
public sealed record ExtFrame(ushort PackIdx, bool Long, ExtBody Body)
{
    public ExtMsg Msg => Body.Msg;
}

/// <summary>The outcome of checking a <c>CAPS_ACK</c> against its <c>CAPS</c>.</summary>
public sealed record AckCheck(byte ExtProtocol, Capabilities Caps, int MaxFrame);
