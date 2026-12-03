using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.Packs;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Core.Modules;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>
/// Loads <see cref="ExtensionModule"/> through SubspaceServer's own module manager, with the
/// server's real log manager, main loop and player data, a recording network and a zone
/// whose catalog holds one pack. Frames go in through the registered 0x40 handler.
/// (tests/smoke/zone-smoke.sh runs it in a full zone with real clients.)
/// </summary>
public sealed class ExtensionModuleTests : IAsyncLifetime
{
    private const string PackId = "example.voice-menu";

    private static readonly byte[] VoiceZip = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "pack-format", "voice-menu.zip"));

    private readonly string _packDir = Path.Combine(Path.GetTempPath(), $"ext-module-tests-{Guid.NewGuid():N}");
    private readonly RecordingNetwork _network = new();
    private readonly FakeArenas _arenas = new();
    private readonly ModuleManager _manager = new();
    private IPlayerData _players = null!;

    private ZonePack Voice { get; } = ZonePack.FromArchive(new PackRef(PackId, "1.0.0"), required: false, VoiceZip);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_packDir);
        File.WriteAllBytes(Path.Combine(_packDir, $"{PackId}-1.0.0.zip"), VoiceZip);

        Assert.True(await _manager.LoadModuleAsync<ObjectPoolManager>());
        Assert.True(await _manager.LoadModuleAsync<LogManager>());
        Assert.True(await _manager.LoadModuleAsync<Mainloop>());
        Assert.True(await _manager.LoadModuleAsync<PlayerData>());
        _manager.RegisterInterface<INetwork>(_network);
        _manager.RegisterInterface<IArenaManager>(_arenas);
        _manager.RegisterInterface<IConfigManager>(new FakeConfig(new()
        {
            ["Packs:Optional"] = $"{PackId} 1.0.0",
            ["Packs:Directory"] = _packDir,
        }));
        _players = _manager.GetInterface<IPlayerData>()!;
    }

    public async Task DisposeAsync()
    {
        _manager.ReleaseInterface(ref _players!);
        await _manager.UnloadAllModulesAsync();
        Directory.Delete(_packDir, recursive: true);
    }

    private async Task<IExtensions> LoadAsync()
    {
        Assert.True(await _manager.LoadModuleAsync<ExtensionModule>());
        IExtensions? ext = _manager.GetInterface<IExtensions>();
        Assert.NotNull(ext);
        IExtensions module = ext;
        _manager.ReleaseInterface(ref ext); // the module stays loaded for the test
        return module;
    }

    private void Receive(Player player, byte[] frame) =>
        _network.Handlers[ExtensionModule.ExtensionPacketType]!(player, frame, NetReceiveFlags.None);

    private static byte[] Frame(ushort packIdx, ExtBody body) =>
        ExtCodec.Encode(new ExtFrame(packIdx, Long: false, body), FrameVia.Datagram);

    private static byte[] CapsFrame(params PackEntry[] held) =>
        Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, Capabilities.None, held));

    private static ExtFrame Decode(byte[] datagram) => ExtCodec.Decode(datagram, FrameVia.Datagram);

    /// <summary>A player that completed the handshake; returns the <c>CAPS_ACK</c>.</summary>
    private CapsAckBody Handshake(Player player, params PackEntry[] held)
    {
        int before = _network.Sent.Count;
        Receive(player, CapsFrame(held));
        Assert.Equal(before + 1, _network.Sent.Count);
        (Player to, byte[] data, NetSendFlags flags) = _network.Sent[^1];
        Assert.Same(player, to);
        Assert.Equal(NetSendFlags.Reliable, flags);
        return Assert.IsType<CapsAckBody>(Decode(data).Body);
    }

    // ---- loading ----

    [Fact]
    public async Task Loads_registers_the_extension_frame_and_unloads_cleanly()
    {
        await LoadAsync();

        Assert.True(_manager.TryGetModuleInfo(typeof(ExtensionModule), out ModuleInfo info));
        Assert.Contains("extension frame", info.Description);
        Assert.Equal((C2SPacketType)0x40, ExtensionModule.ExtensionPacketType);
        Assert.NotNull(_network.Handlers[ExtensionModule.ExtensionPacketType]);
        Assert.Equal(1, _arenas.ArenaDataAllocated);

        Assert.True(await _manager.UnloadModuleAsync(typeof(ExtensionModule)));
        Assert.Null(_network.Handlers[ExtensionModule.ExtensionPacketType]);
        Assert.Null(_manager.GetInterface<IExtensions>());
        Assert.Equal(0, _arenas.ArenaDataAllocated);
    }

    [Fact]
    public async Task Does_not_load_without_a_network()
    {
        var manager = new ModuleManager();
        try
        {
            Assert.True(await manager.LoadModuleAsync<ObjectPoolManager>());
            Assert.True(await manager.LoadModuleAsync<LogManager>());

            Assert.False(await manager.LoadModuleAsync<ExtensionModule>());
        }
        finally
        {
            await manager.UnloadAllModulesAsync();
        }
    }

    // ---- handshake and packs ----

    [Fact]
    public async Task Caps_is_answered_with_the_zones_catalog()
    {
        await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);

        CapsAckBody ack = Handshake(player);

        AckPackEntry entry = Assert.Single(ack.Packs);
        Assert.Equal(PackId, entry.Pack.Id);
        Assert.Equal(Voice.Sha256, entry.Pack.Sha256);
        Assert.False(entry.Required);
        Assert.Equal(0, entry.PackIdx);

        // A second CAPS in the same session is ignored.
        Receive(player, CapsFrame());
        Assert.Single(_network.Sent);
    }

    [Fact]
    public async Task An_offered_pack_is_sent_as_a_pack_blob_in_a_sized_transfer()
    {
        IExtensions ext = await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);
        Handshake(player);
        Assert.False(ext.HasPack(player, PackId));

        Receive(player, Frame(ExtCodec.ControlIdx, new PackWantBody(Voice.Sha256)));

        (Player to, byte[] blob) = Assert.Single(_network.SentSized);
        Assert.Same(player, to);
        Assert.Equal(Voice.Blob, blob);
        var body = Assert.IsType<PackBlobBody>(ExtCodec.Decode(blob, FrameVia.Sized).Body);
        Assert.Equal(VoiceZip, body.Zip);
        Assert.True(ext.HasPack(player, PackId));
    }

    [Fact]
    public async Task A_hash_that_was_not_offered_gets_pack_unavailable()
    {
        await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);
        Handshake(player);
        byte[] other = Enumerable.Repeat((byte)0xab, 32).ToArray();

        Receive(player, Frame(ExtCodec.ControlIdx, new PackWantBody(other)));

        Assert.Empty(_network.SentSized);
        ExtFrame reply = Decode(_network.Sent[^1].Data);
        Assert.Equal(ExtCodec.ControlIdx, reply.PackIdx);
        var unavailable = Assert.IsType<PackUnavailableBody>(reply.Body);
        Assert.Equal(other, unavailable.Sha256);
        Assert.Equal(1, unavailable.Reason);
    }

    [Fact]
    public async Task A_pack_the_client_listed_in_caps_counts_as_held()
    {
        IExtensions ext = await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);

        Handshake(player, Voice.Entry);

        Assert.True(ext.HasPack(player, PackId));
    }

    [Fact]
    public async Task Frames_before_caps_and_malformed_frames_are_dropped()
    {
        IExtensions ext = await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);
        var received = new List<byte[]>();
        ext.AddDataHandler(PackId, (_, payload) => received.Add(payload.ToArray()));

        Receive(player, Frame(ExtCodec.ControlIdx, new PackWantBody(Voice.Sha256)));
        Receive(player, Frame(0, new DataBody([1, 2, 3])));
        Receive(player, [0x40]);
        Receive(player, [0x40, 0x01, 0x7f, 0x00, 0xff, 0xff]);
        Receive(player, [0x40, 0x09, 0x02, 0x00, 0xff, 0xff, 0x03, 0x00]);

        Assert.Empty(_network.Sent);
        Assert.Empty(_network.SentSized);
        Assert.Empty(received);
        Assert.False(ext.SendData(player, PackId, [1]));
    }

    // ---- DATA ----

    [Fact]
    public async Task Data_is_routed_to_the_packs_handlers_by_pack_idx()
    {
        IExtensions ext = await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);
        Handshake(player);
        var received = new List<(Player, byte[])>();
        ExtensionDataHandler handler = (p, payload) => received.Add((p, payload.ToArray()));
        ext.AddDataHandler(PackId, handler);
        ext.AddDataHandler("example.other", (_, _) => Assert.Fail("wrong pack"));

        Receive(player, Frame(0, new DataBody([1, 2, 3])));
        Receive(player, Frame(1, new DataBody([4]))); // no pack at index 1: dropped

        (Player from, byte[] payload) = Assert.Single(received);
        Assert.Same(player, from);
        Assert.Equal([1, 2, 3], payload);

        ext.RemoveDataHandler(PackId, handler);
        Receive(player, Frame(0, new DataBody([5])));
        Assert.Single(received);
    }

    [Fact]
    public async Task Data_is_sent_on_the_players_pack_idx_and_only_after_caps()
    {
        IExtensions ext = await LoadAsync();
        Player classic = _players.NewPlayer(ClientType.Continuum);
        Player player = _players.NewPlayer(ClientType.Continuum);
        Handshake(player);

        Assert.False(ext.SendData(classic, PackId, [9]));
        Assert.False(ext.SendData(player, "example.other", [9]));
        Assert.True(ext.SendData(player, PackId, [9, 8]));

        (Player to, byte[] data, NetSendFlags flags) = _network.Sent[^1];
        Assert.Same(player, to);
        Assert.Equal(NetSendFlags.Reliable, flags);
        ExtFrame frame = Decode(data);
        Assert.Equal(0, frame.PackIdx);
        Assert.Equal([9, 8], Assert.IsType<DataBody>(frame.Body).Data);
        Assert.DoesNotContain(_network.Sent, s => s.Player == classic);
    }
}
