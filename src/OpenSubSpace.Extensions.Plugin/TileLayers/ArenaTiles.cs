namespace OpenSubSpace.Extensions.Plugin.TileLayers;

/// <summary>
/// One arena's tile overlay and the peers kept in step with it: the ordering rules of the spec
/// page <c>tile-layer</c>, without SubspaceServer types so they can be tested on their own.
/// </summary>
/// <remarks>
/// A peer is added by <see cref="Enter"/>, which sends it the whole overlay, and from then on
/// is sent every change in the order the changes were made. Both happen under one lock, so a
/// change made while a peer is entering is either in its snapshot or sent after it, never
/// both and never lost. Every message fits a datagram frame of <see cref="MaxFrame"/> bytes.
/// </remarks>
/// <typeparam name="TPeer">A recipient (a player).</typeparam>
/// <param name="send">Sends one message to one peer, reliably. Called under the lock.</param>
/// <param name="maxFrame">The datagram frame limit messages are cut to.</param>
public sealed class ArenaTiles<TPeer>(Action<TPeer, TileLayer> send, int maxFrame = ExtCodec.DefaultMaxFrame)
    where TPeer : class
{
    private readonly Lock _lock = new();
    private readonly TileOverlay _overlay = new();
    private readonly List<TPeer> _peers = [];
    private readonly Action<TPeer, TileLayer> _send = send ?? throw new ArgumentNullException(nameof(send));

    /// <summary>The datagram frame limit messages are cut to.</summary>
    public int MaxFrame { get; } = maxFrame;

    /// <summary>Number of non-zero overlay cells.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _overlay.Count;
        }
    }

    /// <summary>The peers in step with the overlay, in the order they entered.</summary>
    public IReadOnlyList<TPeer> Peers
    {
        get
        {
            lock (_lock)
                return [.. _peers];
        }
    }

    /// <summary>The overlay value at a position; 0 for none or outside the map.</summary>
    public byte Get(int x, int y)
    {
        lock (_lock)
            return _overlay.Get(x, y);
    }

    /// <summary>The effective tile at a position whose map tile is <paramref name="mapTile"/>.</summary>
    public byte Effective(int x, int y, byte mapTile)
    {
        lock (_lock)
            return _overlay.Effective(x, y, mapTile);
    }

    /// <summary>
    /// Applies <paramref name="changes"/> in order and sends them to every peer, as many
    /// <c>SET</c>s as the frame limit needs. Returns <c>false</c>, changing and sending
    /// nothing, if there are none or any is out of range.
    /// </summary>
    public bool Set(IReadOnlyList<TileChange> changes)
    {
        if (changes.Count == 0)
            return false;
        // Checked whole before any part applies; then cut to fit, in order.
        foreach (TileChange c in changes)
        {
            if (c.X >= TileLayer.MapSize || c.Y >= TileLayer.MapSize || !TileLayer.IsTile(c.Tile))
                return false;
        }
        List<TileSet> sets = [.. TileLayer.Sets(changes, MaxFrame)];
        if (sets.Count == 0)
            return false;
        lock (_lock)
        {
            foreach (TileSet s in sets)
                ApplyAndSend(s);
        }
        return true;
    }

    /// <summary>
    /// Sets every cell of the rectangle to <paramref name="tile"/> and sends it to every peer as
    /// one <c>FILL</c>. Returns <c>false</c>, changing nothing, if a field is out of range or the
    /// rectangle leaves the map.
    /// </summary>
    public bool Fill(int x, int y, int w, int h, byte tile)
    {
        if (x is < 0 or >= TileLayer.MapSize || y is < 0 or >= TileLayer.MapSize
            || w is < 1 or > TileLayer.MapSize || h is < 1 or > TileLayer.MapSize)
        {
            return false;
        }
        var fill = new TileFill((ushort)x, (ushort)y, (ushort)w, (ushort)h, tile);
        try
        {
            fill.Check();
        }
        catch (TileLayerException)
        {
            return false;
        }
        lock (_lock)
            ApplyAndSend(fill);
        return true;
    }

    /// <summary>Clears the overlay and sends <c>RESET</c> to every peer.</summary>
    public void Reset()
    {
        lock (_lock)
            ApplyAndSend(TileReset.Instance);
    }

    /// <summary>
    /// Sends <paramref name="peer"/> the whole non-empty overlay and adds it to the peers sent
    /// every later change. A peer already added is first removed, so it is sent the whole
    /// overlay again (its copy starts empty on entering).
    /// </summary>
    public void Enter(TPeer peer)
    {
        lock (_lock)
        {
            _peers.Remove(peer);
            foreach (TileLayer m in _overlay.Snapshot(MaxFrame))
                _send(peer, m);
            _peers.Add(peer);
        }
    }

    /// <summary>Stops sending changes to <paramref name="peer"/>. Returns whether it was a peer.</summary>
    public bool Leave(TPeer peer)
    {
        lock (_lock)
            return _peers.Remove(peer);
    }

    private void ApplyAndSend(TileLayer message)
    {
        _overlay.Apply(message);
        foreach (TPeer peer in _peers)
            _send(peer, message);
    }
}
