using System.Buffers.Binary;

namespace OpenSubSpace.Extensions;

/// <summary>A <c>TILE_LAYER</c> body was refused (spec page <c>tile-layer</c>). The whole message is ignored.</summary>
public sealed class TileLayerException(ExtErrorCode code)
    : Exception($"TILE_LAYER body refused: {code}")
{
    /// <summary><see cref="ExtErrorCode.Truncated"/>, <see cref="ExtErrorCode.UnknownKind"/> or <see cref="ExtErrorCode.Malformed"/>.</summary>
    public ExtErrorCode Code { get; } = code;
}

/// <summary>One cell change of a <c>SET</c>: column <see cref="X"/>, row <see cref="Y"/>, new value <see cref="Tile"/> (0 clears).</summary>
public readonly record struct TileChange(ushort X, ushort Y, byte Tile);

/// <summary>
/// A <c>TILE_LAYER</c> message body (spec page <c>tile-layer</c>, 0.1.1): <see cref="TileSet"/>,
/// <see cref="TileFill"/> or <see cref="TileReset"/>. The same bytes as oss-core's
/// <c>oss_proto::ext::tile</c>.
/// </summary>
public abstract record TileLayer
{
    /// <summary>Map width and height in tiles; coordinates run from 0 to <c>MapSize - 1</c>.</summary>
    public const int MapSize = 1024;

    /// <summary>Highest wall tile value.</summary>
    public const byte MaxWall = 160;

    /// <summary>The safe-zone tile.</summary>
    public const byte SafeTile = 171;

    /// <summary>Size of a <c>SET</c> body before its changes: <c>kind</c> and <c>count</c>.</summary>
    public const int SetHeaderLength = 3;

    /// <summary>Size of one <c>SET</c> change.</summary>
    public const int ChangeLength = 5;

    /// <summary>Size of a <c>FILL</c> body.</summary>
    public const int FillLength = 10;

    /// <summary>Most changes in one <c>SET</c>.</summary>
    public const int MaxChanges = ushort.MaxValue;

    public const byte KindSet = 1;
    public const byte KindFill = 2;
    public const byte KindReset = 3;

    private protected TileLayer()
    {
    }

    /// <summary>True for a value an overlay cell may hold: 0, a wall 1–160, or the safe-zone tile 171.</summary>
    public static bool IsTile(byte value) => value <= MaxWall || value == SafeTile;

    /// <summary>
    /// Decodes a body. Bytes after the last field are ignored. A <c>SET</c> whose <c>count</c>
    /// needs more bytes than are present is <see cref="ExtErrorCode.Truncated"/> before any change
    /// is read, so nothing larger than the body is allocated.
    /// </summary>
    /// <exception cref="TileLayerException">The body is refused; ignore the whole message.</exception>
    public static TileLayer Decode(ReadOnlySpan<byte> body)
    {
        if (body.Length < 1)
            throw Fail(ExtErrorCode.Truncated);
        switch (body[0])
        {
            case KindSet:
            {
                if (body.Length < SetHeaderLength)
                    throw Fail(ExtErrorCode.Truncated);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(body[1..]);
                if (count == 0)
                    throw Fail(ExtErrorCode.Malformed);
                if (body.Length - SetHeaderLength < count * ChangeLength)
                    throw Fail(ExtErrorCode.Truncated);
                var changes = new TileChange[count];
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> c = body.Slice(SetHeaderLength + i * ChangeLength, ChangeLength);
                    changes[i] = new TileChange(
                        CheckCoord(BinaryPrimitives.ReadUInt16LittleEndian(c)),
                        CheckCoord(BinaryPrimitives.ReadUInt16LittleEndian(c[2..])),
                        CheckTile(c[4]));
                }
                return new TileSet(changes);
            }
            case KindFill:
            {
                if (body.Length < FillLength)
                    throw Fail(ExtErrorCode.Truncated);
                var fill = new TileFill(
                    BinaryPrimitives.ReadUInt16LittleEndian(body[1..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(body[3..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(body[5..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(body[7..]),
                    body[9]);
                fill.Check();
                return fill;
            }
            case KindReset:
                return TileReset.Instance;
            default:
                throw Fail(ExtErrorCode.UnknownKind);
        }
    }

    /// <summary>Encodes the body, refusing (<see cref="ExtErrorCode.Malformed"/>) what <see cref="Decode"/> would refuse.</summary>
    /// <exception cref="TileLayerException">The message cannot be sent.</exception>
    public abstract byte[] Encode();

    /// <summary>
    /// Most <c>SET</c> changes whose frame, header included, fits <paramref name="maxFrame"/> bytes:
    /// 93 at the default frame limit. Never more than 65535, and 0 when not even one fits.
    /// </summary>
    public static int ChangesPerFrame(int maxFrame) =>
        Math.Min(Math.Max(maxFrame - ExtCodec.HeaderSize - SetHeaderLength, 0) / ChangeLength, MaxChanges);

    /// <summary>
    /// Splits <paramref name="changes"/> in order into <c>SET</c> messages whose frames each fit
    /// <paramref name="maxFrame"/>. Empty when there are no changes, or when not even one fits.
    /// </summary>
    public static IEnumerable<TileSet> Sets(IReadOnlyList<TileChange> changes, int maxFrame)
    {
        int per = ChangesPerFrame(maxFrame);
        if (per == 0)
            yield break;
        for (int i = 0; i < changes.Count; i += per)
        {
            int n = Math.Min(per, changes.Count - i);
            var part = new TileChange[n];
            for (int j = 0; j < n; j++)
                part[j] = changes[i + j];
            yield return new TileSet(part);
        }
    }

    internal static ushort CheckCoord(ushort v) => v < MapSize ? v : throw Fail(ExtErrorCode.Malformed);

    internal static byte CheckTile(byte v) => IsTile(v) ? v : throw Fail(ExtErrorCode.Malformed);

    internal static TileLayerException Fail(ExtErrorCode code) => new(code);
}

/// <summary><c>SET</c> (kind 1): 1–65535 changes, applied in order, so a later change to the same cell wins.</summary>
public sealed record TileSet(IReadOnlyList<TileChange> Changes) : TileLayer
{
    public override byte[] Encode()
    {
        if (Changes.Count is 0 or > MaxChanges)
            throw Fail(ExtErrorCode.Malformed);
        var out_ = new byte[SetHeaderLength + Changes.Count * ChangeLength];
        out_[0] = KindSet;
        BinaryPrimitives.WriteUInt16LittleEndian(out_.AsSpan(1), (ushort)Changes.Count);
        for (int i = 0; i < Changes.Count; i++)
        {
            TileChange c = Changes[i];
            Span<byte> d = out_.AsSpan(SetHeaderLength + i * ChangeLength, ChangeLength);
            BinaryPrimitives.WriteUInt16LittleEndian(d, CheckCoord(c.X));
            BinaryPrimitives.WriteUInt16LittleEndian(d[2..], CheckCoord(c.Y));
            d[4] = CheckTile(c.Tile);
        }
        return out_;
    }

    public bool Equals(TileSet? other) => other is not null && Changes.SequenceEqual(other.Changes);

    public override int GetHashCode() => Changes.Count;
}

/// <summary><c>FILL</c> (kind 2): every cell of the rectangle gets <see cref="Tile"/>. It must lie inside the map.</summary>
public sealed record TileFill(ushort X, ushort Y, ushort W, ushort H, byte Tile) : TileLayer
{
    /// <summary>Refuses (<see cref="ExtErrorCode.Malformed"/>) a field out of range or a rectangle that leaves the map.</summary>
    public void Check()
    {
        CheckCoord(X);
        CheckCoord(Y);
        if (W is 0 or > MapSize || H is 0 or > MapSize || X + W > MapSize || Y + H > MapSize)
            throw Fail(ExtErrorCode.Malformed);
        CheckTile(Tile);
    }

    public override byte[] Encode()
    {
        Check();
        var out_ = new byte[FillLength];
        out_[0] = KindFill;
        BinaryPrimitives.WriteUInt16LittleEndian(out_.AsSpan(1), X);
        BinaryPrimitives.WriteUInt16LittleEndian(out_.AsSpan(3), Y);
        BinaryPrimitives.WriteUInt16LittleEndian(out_.AsSpan(5), W);
        BinaryPrimitives.WriteUInt16LittleEndian(out_.AsSpan(7), H);
        out_[9] = Tile;
        return out_;
    }
}

/// <summary><c>RESET</c> (kind 3): every cell becomes 0.</summary>
public sealed record TileReset : TileLayer
{
    public static readonly TileReset Instance = new();

    public override byte[] Encode() => [KindReset];
}

/// <summary>
/// An arena's overlay: one cell per map tile position, all 0 at first. Storage is one byte per
/// cell (1 MiB, the size of the map's own tile grid), allocated on the first non-zero value. Not
/// thread-safe.
/// </summary>
public sealed class TileOverlay
{
    private const int Cells = TileLayer.MapSize * TileLayer.MapSize;

    private byte[]? _cells;

    /// <summary>Number of non-zero cells.</summary>
    public int Count { get; private set; }

    public bool IsEmpty => Count == 0;

    /// <summary>The overlay value at a position; 0 outside the map.</summary>
    public byte Get(int x, int y) =>
        _cells is null || (uint)x >= TileLayer.MapSize || (uint)y >= TileLayer.MapSize ? (byte)0 : _cells[y * TileLayer.MapSize + x];

    /// <summary>The effective tile: the overlay value when it is not 0, and otherwise <paramref name="mapTile"/>.</summary>
    public byte Effective(int x, int y, byte mapTile) => Get(x, y) is byte t and not 0 ? t : mapTile;

    /// <summary>Clears every cell, as <c>RESET</c> does, and frees the storage.</summary>
    public void Clear()
    {
        _cells = null;
        Count = 0;
    }

    /// <summary>
    /// Applies a message whole or not at all: values out of range (only possible in a message
    /// built by hand) are refused before any cell changes.
    /// </summary>
    /// <exception cref="TileLayerException">The message is refused and nothing changed.</exception>
    public void Apply(TileLayer message)
    {
        switch (message)
        {
            case TileSet s:
                if (s.Changes.Count is 0 or > TileLayer.MaxChanges)
                    throw TileLayer.Fail(ExtErrorCode.Malformed);
                foreach (TileChange c in s.Changes)
                {
                    TileLayer.CheckCoord(c.X);
                    TileLayer.CheckCoord(c.Y);
                    TileLayer.CheckTile(c.Tile);
                }
                foreach (TileChange c in s.Changes)
                    Put(c.Y * TileLayer.MapSize + c.X, c.Tile);
                break;
            case TileFill f:
                f.Check();
                if (f.Tile == 0 && _cells is null)
                    return;
                for (int row = f.Y; row < f.Y + f.H; row++)
                {
                    int start = row * TileLayer.MapSize + f.X;
                    for (int i = start; i < start + f.W; i++)
                        Put(i, f.Tile);
                }
                break;
            case TileReset:
                Clear();
                break;
            default:
                throw new ArgumentException($"unknown message {message.GetType().Name}", nameof(message));
        }
    }

    /// <summary>Decodes and applies a body; a body <see cref="TileLayer.Decode"/> refuses changes nothing.</summary>
    public void ApplyBody(ReadOnlySpan<byte> body) => Apply(TileLayer.Decode(body));

    /// <summary>
    /// The whole overlay as messages that rebuild it on an empty overlay, each fitting a frame of
    /// <paramref name="maxFrame"/> bytes: each row's runs of three or more equal cells as a
    /// one-row <c>FILL</c>, and the other cells in <c>SET</c>s, in row order. Empty when the
    /// overlay is.
    /// </summary>
    public List<TileLayer> Snapshot(int maxFrame)
    {
        var messages = new List<TileLayer>();
        if (_cells is null || Count == 0)
            return messages;
        var singles = new List<TileChange>();
        for (int y = 0; y < TileLayer.MapSize; y++)
        {
            int rowStart = y * TileLayer.MapSize;
            int x = 0;
            while (x < TileLayer.MapSize)
            {
                byte t = _cells[rowStart + x];
                if (t == 0)
                {
                    x++;
                    continue;
                }
                int end = x + 1;
                while (end < TileLayer.MapSize && _cells[rowStart + end] == t)
                    end++;
                int run = end - x;
                // A FILL is 10 bytes; SET changes are 5 each, so a run of 3 or more is cheaper as a FILL.
                if (run >= 3)
                {
                    messages.Add(new TileFill((ushort)x, (ushort)y, (ushort)run, 1, t));
                }
                else
                {
                    for (int i = x; i < end; i++)
                        singles.Add(new TileChange((ushort)i, (ushort)y, t));
                }
                x = end;
            }
        }
        messages.AddRange(TileLayer.Sets(singles, maxFrame));
        return messages;
    }

    private void Put(int i, byte v)
    {
        if (_cells is null)
        {
            if (v == 0)
                return;
            _cells = new byte[Cells];
        }
        byte old = _cells[i];
        _cells[i] = v;
        if (old == 0 && v != 0)
            Count++;
        else if (old != 0 && v == 0)
            Count--;
    }
}
