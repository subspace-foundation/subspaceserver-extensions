using System.Buffers.Binary;

namespace OpenSubSpace.Extensions;

/// <summary>A <c>POS_EXT</c> body was refused (spec page <c>positions-ext</c>). The whole frame is dropped.</summary>
public sealed class PosExtException(ExtErrorCode code)
    : Exception($"POS_EXT body refused: {code}")
{
    /// <summary><see cref="ExtErrorCode.Truncated"/> or <see cref="ExtErrorCode.Malformed"/>.</summary>
    public ExtErrorCode Code { get; } = code;
}

/// <summary>
/// One position in a <c>POS_EXT</c> body: player <see cref="Pid"/> at
/// (<see cref="X"/>, <see cref="Y"/>) in pixels × 256, valid at <c>base_time + </c><see cref="Dt"/>.
/// The optional members are the record's tail; each one present sets its flag bit.
/// </summary>
public sealed record PosExtRecord
{
    public ushort Pid { get; init; }
    public short Dt { get; init; }

    /// <summary>Pixels × 256, an i24 on the wire.</summary>
    public int X { get; init; }

    /// <summary>Pixels × 256, an i24 on the wire.</summary>
    public int Y { get; init; }

    /// <summary>Pixels per 10 seconds.</summary>
    public short Vx { get; init; }

    /// <summary>Pixels per 10 seconds.</summary>
    public short Vy { get; init; }

    /// <summary>0–39.</summary>
    public byte Rotation { get; init; }

    /// <summary>The status bits of the original position packets.</summary>
    public byte Status { get; init; }

    public ushort Bounty { get; init; }

    /// <summary>Flag bit 0.</summary>
    public ushort? Energy { get; init; }

    /// <summary>Flag bit 1: the 10-byte extra position data, energy first. Not with <see cref="Energy"/>.</summary>
    public byte[]? Extra { get; init; }

    /// <summary>Flag bit 2: the weapon word of S2C <c>0x05</c>.</summary>
    public ushort? Weapon { get; init; }

    /// <summary>Flag bit 3: latency in ticks.</summary>
    public byte? Latency { get; init; }

    /// <summary>Flag bit 7: extension bytes, at most 255.</summary>
    public byte[]? Ext { get; init; }

    /// <summary>The record's size on the wire.</summary>
    public int EncodedLength =>
        PosExt.RecordLength
        + (Energy is null ? 0 : 2)
        + (Extra is null ? 0 : PosExt.ExtraLength)
        + (Weapon is null ? 0 : 2)
        + (Latency is null ? 0 : 1)
        + (Ext is null ? 0 : 1 + Ext.Length);
}

/// <summary>
/// The body of the <c>POS_EXT</c> extension message (<c>msg</c> <c>0x13</c>, spec page
/// <c>positions-ext</c>, 0.1.0): a base time and 1–255 position records.
/// </summary>
public sealed record PosExt(uint BaseTime, IReadOnlyList<PosExtRecord> Records)
{
    /// <summary><c>base_time</c> and <c>count</c>.</summary>
    public const int HeaderLength = 5;

    /// <summary>A record without a tail.</summary>
    public const int RecordLength = 19;

    /// <summary>The extra position data of the original packets.</summary>
    public const int ExtraLength = 10;

    public const int MaxRecords = 255;
    public const byte MaxRotation = 39;
    public const int MinCoordinate = -(1 << 23);
    public const int MaxCoordinate = (1 << 23) - 1;

    private const byte FlagEnergy = 1 << 0;
    private const byte FlagExtra = 1 << 1;
    private const byte FlagWeapon = 1 << 2;
    private const byte FlagLatency = 1 << 3;
    private const byte FlagsReserved = 0b0111_0000;
    private const byte FlagExt = 1 << 7;

    /// <summary>Decodes a body. Bytes after the last record are ignored.</summary>
    /// <exception cref="PosExtException">The body is truncated or malformed; drop it whole.</exception>
    public static PosExt Decode(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        uint baseTime = BinaryPrimitives.ReadUInt32LittleEndian(Take(body, ref pos, 4));
        byte count = Take(body, ref pos, 1)[0];
        if (count == 0)
            throw Fail(ExtErrorCode.Malformed);

        var records = new PosExtRecord[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = Take(body, ref pos, RecordLength);
            byte rotation = r[14];
            byte flags = r[18];
            if (rotation > MaxRotation
                || (flags & FlagsReserved) != 0
                || (flags & (FlagEnergy | FlagExtra)) == (FlagEnergy | FlagExtra))
            {
                throw Fail(ExtErrorCode.Malformed);
            }

            ushort? energy = (flags & FlagEnergy) != 0 ? BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref pos, 2)) : null;
            byte[]? extra = (flags & FlagExtra) != 0 ? Take(body, ref pos, ExtraLength).ToArray() : null;
            ushort? weapon = (flags & FlagWeapon) != 0 ? BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref pos, 2)) : null;
            byte? latency = (flags & FlagLatency) != 0 ? Take(body, ref pos, 1)[0] : null;
            byte[]? ext = null;
            if ((flags & FlagExt) != 0)
            {
                byte len = Take(body, ref pos, 1)[0];
                ext = Take(body, ref pos, len).ToArray();
            }

            records[i] = new PosExtRecord
            {
                Pid = BinaryPrimitives.ReadUInt16LittleEndian(r),
                Dt = BinaryPrimitives.ReadInt16LittleEndian(r[2..]),
                X = ReadI24(r[4..]),
                Y = ReadI24(r[7..]),
                Vx = BinaryPrimitives.ReadInt16LittleEndian(r[10..]),
                Vy = BinaryPrimitives.ReadInt16LittleEndian(r[12..]),
                Rotation = rotation,
                Status = r[15],
                Bounty = BinaryPrimitives.ReadUInt16LittleEndian(r[16..]),
                Energy = energy,
                Extra = extra,
                Weapon = weapon,
                Latency = latency,
                Ext = ext,
            };
        }

        return new PosExt(baseTime, records);
    }

    /// <summary>The body's size on the wire.</summary>
    public int EncodedLength => HeaderLength + Records.Sum(r => r.EncodedLength);

    /// <summary>Encodes the body.</summary>
    /// <exception cref="PosExtException">
    /// <see cref="ExtErrorCode.Malformed"/>: what <see cref="Decode"/> would refuse, or a value
    /// the layout can't hold.
    /// </exception>
    public byte[] Encode()
    {
        if (Records.Count is 0 or > MaxRecords)
            throw Fail(ExtErrorCode.Malformed);
        foreach (PosExtRecord r in Records)
            Check(r);

        var output = new byte[EncodedLength];
        Span<byte> o = output;
        BinaryPrimitives.WriteUInt32LittleEndian(o, BaseTime);
        o[4] = (byte)Records.Count;
        int pos = HeaderLength;
        foreach (PosExtRecord r in Records)
            pos += Write(r, o[pos..]);
        return output;
    }

    /// <summary>Throws if <paramref name="r"/> can't be encoded.</summary>
    /// <exception cref="PosExtException"><see cref="ExtErrorCode.Malformed"/>.</exception>
    public static void Check(PosExtRecord r)
    {
        if (r.Rotation > MaxRotation
            || r.X is < MinCoordinate or > MaxCoordinate
            || r.Y is < MinCoordinate or > MaxCoordinate
            || (r.Energy is not null && r.Extra is not null)
            || (r.Extra is not null && r.Extra.Length != ExtraLength)
            || r.Ext is { Length: > byte.MaxValue })
        {
            throw Fail(ExtErrorCode.Malformed);
        }
    }

    private static int Write(PosExtRecord r, Span<byte> o)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(o, r.Pid);
        BinaryPrimitives.WriteInt16LittleEndian(o[2..], r.Dt);
        WriteI24(o[4..], r.X);
        WriteI24(o[7..], r.Y);
        BinaryPrimitives.WriteInt16LittleEndian(o[10..], r.Vx);
        BinaryPrimitives.WriteInt16LittleEndian(o[12..], r.Vy);
        o[14] = r.Rotation;
        o[15] = r.Status;
        BinaryPrimitives.WriteUInt16LittleEndian(o[16..], r.Bounty);
        o[18] = (byte)((r.Energy is null ? 0 : FlagEnergy)
            | (r.Extra is null ? 0 : FlagExtra)
            | (r.Weapon is null ? 0 : FlagWeapon)
            | (r.Latency is null ? 0 : FlagLatency)
            | (r.Ext is null ? 0 : FlagExt));

        int pos = RecordLength;
        if (r.Energy is ushort energy)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(o[pos..], energy);
            pos += 2;
        }
        if (r.Extra is byte[] extra)
        {
            extra.CopyTo(o[pos..]);
            pos += ExtraLength;
        }
        if (r.Weapon is ushort weapon)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(o[pos..], weapon);
            pos += 2;
        }
        if (r.Latency is byte latency)
            o[pos++] = latency;
        if (r.Ext is byte[] ext)
        {
            o[pos++] = (byte)ext.Length;
            ext.CopyTo(o[pos..]);
            pos += ext.Length;
        }
        return pos;
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> body, ref int pos, int n)
    {
        if (n > body.Length - pos)
            throw Fail(ExtErrorCode.Truncated);
        ReadOnlySpan<byte> s = body.Slice(pos, n);
        pos += n;
        return s;
    }

    private static int ReadI24(ReadOnlySpan<byte> b) => (b[0] | b[1] << 8 | b[2] << 16) << 8 >> 8;

    private static void WriteI24(Span<byte> b, int v)
    {
        b[0] = (byte)v;
        b[1] = (byte)(v >> 8);
        b[2] = (byte)(v >> 16);
    }

    private static PosExtException Fail(ExtErrorCode code) => new(code);
}
