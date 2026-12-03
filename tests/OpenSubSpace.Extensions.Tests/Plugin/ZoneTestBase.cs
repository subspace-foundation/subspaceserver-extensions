using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.Packs;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Core.Modules;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>
/// A zone for module tests: loads <see cref="ExtensionModule"/> through SubspaceServer's own module manager, with the
/// server's real log manager, main loop and player data, a recording network and a zone
/// whose catalog holds one pack. Frames go in through the registered 0x40 handler.
/// (tests/smoke/zone-smoke.sh runs it in a full zone with real clients.)
/// </summary>
public abstract class ZoneTestBase : IAsyncLifetime
{
    protected const string PackId = "example.voice-menu";

    protected static readonly byte[] VoiceZip = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "pack-format", "voice-menu.zip"));

    private readonly string _packDir = Path.Combine(Path.GetTempPath(), $"ext-module-tests-{Guid.NewGuid():N}");
    protected readonly RecordingNetwork _network = new();
    protected readonly FakeArenas _arenas = new();
    protected readonly ModuleManager _manager = new();
    protected IPlayerData _players = null!;

    protected ZonePack Voice { get; } = ZonePack.FromArchive(new PackRef(PackId, "1.0.0"), required: false, VoiceZip);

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
        var settings = new Dictionary<string, string>
        {
            ["Packs:Optional"] = $"{PackId} 1.0.0",
            ["Packs:Directory"] = _packDir,
        };
        foreach ((string key, string value) in Settings)
            settings[key] = value;
        _manager.RegisterInterface<IConfigManager>(new FakeConfig(settings));
        _players = _manager.GetInterface<IPlayerData>()!;
    }

    /// <summary>More <c>global.conf</c> settings, as <c>Section:Key</c>, for a test class that needs them.</summary>
    protected virtual IEnumerable<KeyValuePair<string, string>> Settings => [];

    public async Task DisposeAsync()
    {
        _manager.ReleaseInterface(ref _players!);
        await _manager.UnloadAllModulesAsync();
        Directory.Delete(_packDir, recursive: true);
    }

    protected async Task<IExtensions> LoadAsync()
    {
        Assert.True(await _manager.LoadModuleAsync<ExtensionModule>());
        IExtensions? ext = _manager.GetInterface<IExtensions>();
        Assert.NotNull(ext);
        IExtensions module = ext;
        _manager.ReleaseInterface(ref ext); // the module stays loaded for the test
        return module;
    }

    protected void Receive(Player player, byte[] frame) =>
        _network.Handlers[ExtensionModule.ExtensionPacketType]!(player, frame, NetReceiveFlags.None);

    protected static byte[] Frame(ushort packIdx, ExtBody body) =>
        ExtCodec.Encode(new ExtFrame(packIdx, Long: false, body), FrameVia.Datagram);

    protected static byte[] CapsFrame(params PackEntry[] held) =>
        Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, Capabilities.None, held));

    protected static ExtFrame Decode(byte[] datagram) => ExtCodec.Decode(datagram, FrameVia.Datagram);

    /// <summary>A player that completed the handshake; returns the <c>CAPS_ACK</c>.</summary>
    protected CapsAckBody Handshake(Player player, params PackEntry[] held)
    {
        int before = _network.Sent.Count;
        Receive(player, CapsFrame(held));
        Assert.Equal(before + 1, _network.Sent.Count);
        (Player to, byte[] data, NetSendFlags flags) = _network.Sent[^1];
        Assert.Same(player, to);
        Assert.Equal(NetSendFlags.Reliable, flags);
        return Assert.IsType<CapsAckBody>(Decode(data).Body);
    }
}
