using Xunit;

namespace OpenSubSpace.Extensions.Tests.TileLayers;

/// <summary><see cref="TileOverlay"/> and the <see cref="TileLayer"/> helpers beyond the vectors.</summary>
public class TileOverlayTests
{
    [Fact]
    public void Tile_values()
    {
        byte[] ok = [.. Enumerable.Range(0, 256).Select(v => (byte)v).Where(TileLayer.IsTile)];
        Assert.Equal(162, ok.Length);
        Assert.Equal(160, ok[160]);
        Assert.Equal(171, ok[161]);
    }

    [Fact]
    public void Sets_fit_the_frame_limit()
    {
        Assert.Equal(93, TileLayer.ChangesPerFrame(ExtCodec.DefaultMaxFrame));
        Assert.Equal(0, TileLayer.ChangesPerFrame(ExtCodec.HeaderSize + TileLayer.SetHeaderLength));
        Assert.Equal(TileLayer.MaxChanges, TileLayer.ChangesPerFrame(int.MaxValue));
        TileChange[] changes = [.. Enumerable.Range(0, 200).Select(i => new TileChange((ushort)i, 7, 1))];
        List<TileSet> sets = [.. TileLayer.Sets(changes, ExtCodec.DefaultMaxFrame)];
        Assert.Equal(3, sets.Count);
        foreach (TileSet s in sets)
        {
            byte[] frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, false, new TileLayerBody(s.Encode())), FrameVia.Datagram);
            Assert.True(frame.Length <= ExtCodec.DefaultMaxFrame);
        }
        Assert.Equal(changes, sets.SelectMany(s => s.Changes));
        Assert.Empty(TileLayer.Sets([], ExtCodec.DefaultMaxFrame));
    }

    [Fact]
    public void Every_truncation_is_refused()
    {
        foreach (byte[] body in new[] { new TileSet([new(1, 2, 3), new(4, 5, 6)]).Encode(), new TileFill(1, 2, 3, 4, 5).Encode() })
        {
            for (int n = 0; n < body.Length; n++)
                Assert.Equal(ExtErrorCode.Truncated, Assert.Throws<TileLayerException>(() => TileLayer.Decode(body.AsSpan(0, n))).Code);
        }
    }

    [Fact]
    public void A_bad_message_changes_nothing()
    {
        var o = new TileOverlay();
        o.Apply(new TileSet([new(1, 1, 1)]));
        Assert.Throws<TileLayerException>(() => o.Apply(new TileSet([new(2, 2, 2), new(3, 3, 200)])));
        Assert.Throws<TileLayerException>(() => o.ApplyBody([1, 2, 0, 2, 0, 2, 0, 2, 3, 0, 3, 0]));
        Assert.Equal(1, o.Count);
        Assert.Equal(0, o.Get(2, 2));
    }

    [Fact]
    public void Clearing_an_empty_overlay_and_reset()
    {
        var o = new TileOverlay();
        o.Apply(new TileFill(0, 0, 1024, 1024, 0));
        Assert.True(o.IsEmpty);
        Assert.Empty(o.Snapshot(ExtCodec.DefaultMaxFrame));
        o.Apply(new TileFill(10, 10, 10, 10, 1));
        o.Apply(new TileSet([new(10, 10, 2), new(10, 11, 0), new(0, 0, 3)]));
        Assert.Equal(100, o.Count);
        Assert.Equal(0, o.Get(2000, 0));
        Assert.Equal(0, o.Get(-1, 0));
        o.Apply(TileReset.Instance);
        Assert.True(o.IsEmpty);
    }

    /// <summary>A snapshot replayed on an empty overlay gives the same cells, using FILLs for runs.</summary>
    [Fact]
    public void A_snapshot_rebuilds_the_overlay()
    {
        var rng = new Random(7);
        var o = new TileOverlay();
        o.Apply(new TileFill(0, 0, 30, 5, 2));
        for (int i = 0; i < 500; i++)
            o.Apply(new TileSet([new((ushort)rng.Next(1024), (ushort)rng.Next(1024), (byte)rng.Next(1, 161))]));
        o.Apply(new TileSet([new(1023, 1023, 171), new(1022, 1023, 171)]));

        List<TileLayer> snap = o.Snapshot(ExtCodec.DefaultMaxFrame);
        Assert.Contains(snap, m => m is TileFill);
        var copy = new TileOverlay();
        foreach (TileLayer m in snap)
            copy.ApplyBody(m.Encode());
        Assert.Equal(o.Count, copy.Count);
        for (int y = 0; y < 1024; y++)
        {
            for (int x = 0; x < 1024; x++)
                Assert.Equal(o.Get(x, y), copy.Get(x, y));
        }
    }
}
