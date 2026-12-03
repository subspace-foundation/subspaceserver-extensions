using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.TileLayers;
using OpenSubSpace.Extensions.Tests.Plugin;
using SS.Core;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.TileLayers;

/// <summary>
/// <see cref="TileLayerModule"/> and an arena's <see cref="ArenaTiles{TPeer}"/> in a zone: the
/// grant in <c>CAPS_ACK</c>, and the <c>TILE_LAYER</c> frames players are sent, as they leave
/// the server through the extension module.
/// </summary>
public class TileLayerModuleTests : ZoneTestBase
{
    private IExtensions _ext = null!;

    private async Task<ArenaTiles<Player>> LoadBothAsync()
    {
        _ext = await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<TileLayerModule>());
        return TileLayerModule.NewArenaTiles(_ext);
    }

    /// <summary>A player whose <c>CAPS</c> offered <paramref name="caps"/>; returns the grant.</summary>
    private Capabilities HandshakeOffering(Player player, Capabilities caps)
    {
        int before = _network.Sent.Count;
        Receive(player, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, caps, [])));
        Assert.Equal(before + 1, _network.Sent.Count);
        return Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps;
    }

    private Player Granted()
    {
        Player p = _players.NewPlayer(ClientType.Continuum);
        Assert.True(HandshakeOffering(p, new Capabilities { TileLayer = true }).TileLayer);
        return p;
    }

    private void Enter(Player p, ArenaTiles<Player> tiles) => TileLayerModule.OnPlayerAction(_ext, p, PlayerAction.EnterArena, tiles);

    private void Leave(Player p, ArenaTiles<Player> tiles) => TileLayerModule.OnPlayerAction(_ext, p, PlayerAction.LeaveArena, tiles);

    /// <summary>The TILE_LAYER messages sent to <paramref name="to"/>, checking each frame on the way.</summary>
    private List<TileLayer> SentTiles(Player to) =>
        [.. _network.Sent
            .Where(s => s.Player == to && Decode(s.Data).Body is TileLayerBody)
            .Select(s =>
            {
                Assert.Equal(NetSendFlags.Reliable, s.Flags);
                Assert.True(s.Data.Length <= ExtCodec.DefaultMaxFrame);
                ExtFrame f = Decode(s.Data);
                Assert.Equal(ExtCodec.ControlIdx, f.PackIdx);
                Assert.Equal((byte)0x11, (byte)f.Msg);
                return TileLayer.Decode(((TileLayerBody)f.Body).Body);
            })];

    private static TileOverlay Replay(IEnumerable<TileLayer> messages)
    {
        var o = new TileOverlay();
        foreach (TileLayer m in messages)
            o.Apply(m);
        return o;
    }

    [Fact]
    public async Task Loads_registers_ITileLayer_and_unloads_cleanly()
    {
        await LoadBothAsync();
        Assert.True(_manager.TryGetModuleInfo(typeof(TileLayerModule), out ModuleInfo info));
        Assert.Contains("TILE_LAYER", info.Description);
        ITileLayer? tl = _manager.GetInterface<ITileLayer>();
        Assert.NotNull(tl);
        _manager.ReleaseInterface(ref tl);

        Assert.True(await _manager.UnloadModuleAsync(typeof(TileLayerModule)));
        Assert.Null(_manager.GetInterface<ITileLayer>());
    }

    [Fact]
    public async Task Tile_layer_is_granted_only_when_offered()
    {
        await LoadBothAsync();
        Assert.True(HandshakeOffering(_players.NewPlayer(ClientType.Continuum), new Capabilities { TileLayer = true }).TileLayer);
        Assert.False(HandshakeOffering(_players.NewPlayer(ClientType.Continuum), Capabilities.None).TileLayer);
    }

    /// <summary>
    /// A granted player entering is sent the whole overlay made before it came, and then each
    /// change in order; its copy ends equal to the arena's.
    /// </summary>
    [Fact]
    public async Task A_granted_player_gets_the_whole_overlay_then_every_change_in_order()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player p = Granted();

        Assert.True(tiles.Fill(100, 200, 1, 4, 1));
        Assert.True(tiles.Fill(10, 10, 50, 3, 7));
        Assert.True(tiles.Set([new(512, 300, 5), new(513, 300, 171), new(600, 600, 2)]));
        Assert.Empty(SentTiles(p)); // not in the arena yet

        Enter(p, tiles);
        List<TileLayer> snapshot = SentTiles(p);
        Assert.NotEmpty(snapshot);
        Assert.Equal(tiles.Count, Replay(snapshot).Count);

        Assert.True(tiles.Set([new(512, 300, 0)]));
        Assert.True(tiles.Fill(0, 0, 2, 2, 160));
        tiles.Reset();
        Assert.True(tiles.Set([new(1, 1, 9)]));

        List<TileLayer> all = SentTiles(p);
        Assert.Equal(
            [new TileSet([new TileChange(512, 300, 0)]), new TileFill(0, 0, 2, 2, 160), TileReset.Instance, new TileSet([new TileChange(1, 1, 9)])],
            all[snapshot.Count..]);
        TileOverlay copy = Replay(all);
        Assert.Equal(1, copy.Count);
        Assert.Equal(9, copy.Get(1, 1));
    }

    [Fact]
    public async Task An_empty_overlay_sends_nothing_on_entry()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player p = Granted();
        Enter(p, tiles);
        Assert.Empty(SentTiles(p));
        Assert.Single(tiles.Peers);
    }

    /// <summary>Classic clients and clients not granted tile_layer are never sent the message.</summary>
    [Fact]
    public async Task Classic_and_ungranted_players_are_never_sent_TILE_LAYER()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player classic = _players.NewPlayer(ClientType.Continuum); // never sent CAPS
        Player notGranted = _players.NewPlayer(ClientType.Continuum);
        HandshakeOffering(notGranted, Capabilities.None);
        Player granted = Granted();

        Assert.True(tiles.Fill(0, 0, 10, 10, 1));
        foreach (Player p in new[] { classic, notGranted, granted })
            Enter(p, tiles);
        Assert.True(tiles.Set([new(3, 3, 0)]));
        tiles.Reset();

        Assert.DoesNotContain(_network.Sent, s => s.Player == classic);
        Assert.Empty(SentTiles(notGranted));
        Assert.Equal([granted], tiles.Peers);
        Assert.NotEmpty(SentTiles(granted));
    }

    [Fact]
    public async Task A_player_that_left_is_sent_no_more_and_gets_it_all_again_on_return()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player p = Granted();
        Enter(p, tiles);
        Assert.True(tiles.Set([new(5, 5, 5)]));
        Leave(p, tiles);
        Assert.True(tiles.Set([new(6, 6, 6)]));
        Assert.Single(SentTiles(p));

        int before = SentTiles(p).Count;
        Enter(p, tiles);
        TileOverlay copy = Replay(SentTiles(p)[before..]);
        Assert.Equal(2, copy.Count);
        Assert.Equal(6, copy.Get(6, 6));
    }

    /// <summary>A SET larger than one frame goes out as several, in order, each within the frame limit.</summary>
    [Fact]
    public async Task A_large_set_is_cut_to_fit_the_frame_limit()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player p = Granted();
        Enter(p, tiles);
        TileChange[] changes = [.. Enumerable.Range(0, 250).Select(i => new TileChange((ushort)(i * 2), 9, 1))];
        Assert.True(tiles.Set(changes));
        List<TileLayer> sent = SentTiles(p);
        Assert.Equal(3, sent.Count);
        Assert.Equal(changes, sent.Cast<TileSet>().SelectMany(s => s.Changes));
    }

    [Fact]
    public async Task Bad_changes_change_and_send_nothing()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Player p = Granted();
        Enter(p, tiles);
        Assert.False(tiles.Set([]));
        Assert.False(tiles.Set([new(1, 1, 1), new(2, 2, 170)]));
        Assert.False(tiles.Set([new(1024, 1, 1)]));
        Assert.False(tiles.Fill(1020, 0, 5, 1, 1));
        Assert.False(tiles.Fill(0, 0, 0, 1, 1));
        Assert.False(tiles.Fill(-1, 0, 1, 1, 1));
        Assert.False(tiles.Fill(0, 0, 1, 1, 200));
        Assert.Equal(0, tiles.Count);
        Assert.Empty(SentTiles(p));
    }

    /// <summary>The whole map filled: the snapshot is one FILL per row, all within the frame limit.</summary>
    [Fact]
    public async Task A_full_overlay_snapshot_fits_and_rebuilds_it()
    {
        ArenaTiles<Player> tiles = await LoadBothAsync();
        Assert.True(tiles.Fill(0, 0, 1024, 1024, 3));
        Assert.True(tiles.Set([new(5, 5, 4)]));
        Player p = Granted();
        Enter(p, tiles);
        List<TileLayer> sent = SentTiles(p);
        TileOverlay copy = Replay(sent);
        Assert.Equal(1024 * 1024, copy.Count);
        Assert.Equal(4, copy.Get(5, 5));
        Assert.Equal(3, copy.Get(6, 5));
        Assert.True(sent.Count < 1100, $"{sent.Count} messages");
    }
}

/// <summary>
/// <c>Extensions:TileLayer = 0</c>: nobody is granted <c>tile_layer</c>, so no player joins an
/// overlay's peers.
/// </summary>
public class TileLayerNotGrantedTests : ZoneTestBase
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings => [new("Extensions:TileLayer", "0")];

    [Fact]
    public async Task The_zone_setting_turns_the_grant_off()
    {
        IExtensions ext = await LoadAsync();
        Player p = _players.NewPlayer(ClientType.Continuum);
        Receive(p, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { TileLayer = true }, [])));
        Assert.False(Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps.TileLayer);

        ArenaTiles<Player> tiles = TileLayerModule.NewArenaTiles(ext);
        Assert.True(tiles.Fill(0, 0, 4, 4, 1));
        TileLayerModule.OnPlayerAction(ext, p, PlayerAction.EnterArena, tiles);
        Assert.Empty(tiles.Peers);
        Assert.DoesNotContain(_network.Sent, s => Decode(s.Data).Body is TileLayerBody);
    }
}
