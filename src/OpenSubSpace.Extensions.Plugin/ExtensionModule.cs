using System.Collections.Concurrent;
using System.Text;
using OpenSubSpace.Extensions.Plugin.Packs;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin;

/// <summary>
/// The server side of the Open SubSpace extension frame (game packet type 0x40): the
/// <c>CAPS</c> / <c>CAPS_ACK</c> handshake, pack downloads (<c>PACK_WANT</c> answered with
/// <c>PACK_BLOB</c> in a sized transfer, or <c>PACK_UNAVAILABLE</c>), arena entry for
/// arenas that require packs, and <c>DATA</c> routed to other modules by pack id
/// (<see cref="IExtensions"/>).
/// </summary>
/// <remarks>
/// <para>
/// Packs are listed in <c>[Packs]</c>. In <c>global.conf</c> that is the zone's catalog: every
/// <c>CAPS_ACK</c> offers it, required packs first. In an arena's config it is what the
/// arena needs, chosen from the catalog by id and version. Archives are read from
/// <c>Packs:Directory</c> (default <c>packs</c>), named <c>&lt;pack_id&gt;-&lt;version&gt;.zip</c>.
/// </para>
/// <para>
/// An arena with an empty <c>Required</c> admits everyone, and a client that never sent
/// <c>CAPS</c> is never sent an extension frame. Entering an arena that requires packs waits
/// until the client holds or has been sent each one. SubspaceServer can refuse an arena
/// entry but not pause one, so a client still downloading is refused for the moment
/// (placed elsewhere as for any refusal) and sent to the arena when its packs have been
/// sent. A client that can't get them is refused the way the server refuses an arena the
/// player may not enter.
/// </para>
/// <para>
/// SubspaceServer only dispatches game packet types below its handler table size, which
/// is 64 in releases so far: the server must cover type 0x40 for any frame to arrive.
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace extensions: the extension frame (type 0x40), CAPS handshake, pack
    downloads and pack DATA. See https://github.com/subspace-foundation/subspaceserver-extensions
    """)]
public sealed class ExtensionModule(
    INetwork network,
    ILogManager logManager,
    IConfigManager configManager,
    IPlayerData playerData,
    IArenaManager arenaManager) : IModule, IExtensions, IArenaAuthorizationAdvisor
{
    /// <summary>The extension frame's packet type, as SubspaceServer's packet type enum.</summary>
    public const C2SPacketType ExtensionPacketType = (C2SPacketType)ExtCodec.PacketType;

    /// <summary>Default folder for pack archives, relative to the zone directory.</summary>
    public const string DefaultPackDirectory = "packs";

    private const string Name = nameof(ExtensionModule);

    private readonly INetwork _network = network ?? throw new ArgumentNullException(nameof(network));
    private readonly ILogManager _log = logManager ?? throw new ArgumentNullException(nameof(logManager));
    private readonly IConfigManager _config = configManager ?? throw new ArgumentNullException(nameof(configManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
    private readonly IArenaManager _arenaManager = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));

    // Read on the network thread, changed by other modules on theirs.
    private readonly ConcurrentDictionary<string, ExtensionDataHandler?> _dataHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ExtMsg, ExtensionControlHandler?> _controlHandlers = new();
    private List<ZonePack> _catalog = [];
    private bool _grantPositionsExt;
    private int _positionDelay;
    private bool _grantTileLayer;
    private bool _grantCommands;

    private PlayerDataKey<PlayerExt> _pdKey;
    private ArenaDataKey<ArenaExt> _adKey;
    private InterfaceRegistrationToken<IExtensions>? _iExtensionsToken;
    private AdvisorRegistrationToken<IArenaAuthorizationAdvisor>? _advisorToken;

    /// <summary>The packs this zone serves, in catalog order.</summary>
    public IReadOnlyList<ZonePack> Catalog => _catalog;

    bool IModule.Load(IComponentBroker broker)
    {
        _pdKey = _playerData.AllocatePlayerData<PlayerExt>();
        _adKey = _arenaManager.AllocateArenaData<ArenaExt>();
        _catalog = LoadCatalog();
        _grantPositionsExt = _config.GetInt(_config.Global, "Extensions", "PositionsExt", 1) != 0;
        _positionDelay = _config.GetInt(_config.Global, "Extensions", "PositionDelay", PackPolicy.DefaultPositionDelay);
        _grantTileLayer = _config.GetInt(_config.Global, "Extensions", "TileLayer", 1) != 0;
        _grantCommands = _config.GetInt(_config.Global, "Extensions", "Commands", 1) != 0;

        ArenaActionCallback.Register(broker, Callback_ArenaAction);
        _network.AddPacket(ExtensionPacketType, Packet_Extension);
        _advisorToken = broker.RegisterAdvisor<IArenaAuthorizationAdvisor>(this);
        _iExtensionsToken = broker.RegisterInterface<IExtensions>(this);

        _log.LogM(LogLevel.Info, Name, $"Open SubSpace extensions loaded (frame type 0x{ExtCodec.PacketType:X2}, proto {ExtCodec.Proto}, {_catalog.Count} pack(s)).");
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        if (broker.UnregisterInterface(ref _iExtensionsToken) != 0)
            return false;

        broker.UnregisterAdvisor(ref _advisorToken);
        _network.RemovePacket(ExtensionPacketType, Packet_Extension);
        ArenaActionCallback.Unregister(broker, Callback_ArenaAction);
        _arenaManager.FreeArenaData(ref _adKey);
        _playerData.FreePlayerData(ref _pdKey);
        _catalog = [];
        _dataHandlers.Clear();
        _controlHandlers.Clear();
        return true;
    }

    // ---- catalog and arenas ----

    private List<ZonePack> LoadCatalog()
    {
        ConfigHandle global = _config.Global;
        PacksSetting? setting = PacksSetting.Parse(
            _config.GetStr(global, "Packs", "Required"),
            _config.GetStr(global, "Packs", "Optional"),
            out PacksError? error);
        if (setting is null)
        {
            _log.LogM(LogLevel.Error, Name, $"global.conf [Packs] {error!.Code}: {error.Message}");
            return [];
        }

        string dir = _config.GetStr(global, "Packs", "Directory") is { Length: > 0 } d ? d : DefaultPackDirectory;
        var catalog = new List<ZonePack>();
        foreach ((PackRef r, bool required) in setting.Required.Select(r => (r, true)).Concat(setting.Optional.Select(r => (r, false))))
        {
            string path = Path.Combine(dir, $"{r.PackId}-{r.Version}.zip");
            try
            {
                ZonePack pack = ZonePack.FromArchive(r, required, File.ReadAllBytes(path));
                catalog.Add(pack);
                _log.LogM(LogLevel.Info, Name, $"Pack {r.PackId} {r.Version} loaded ({(required ? "required" : "optional")}, {pack.Blob.Length} bytes).");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExtFrameException)
            {
                _log.LogM(LogLevel.Error, Name, $"Pack archive {path} can't be served: {ex.Message}");
            }
        }
        return catalog;
    }

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaExt? ad))
            return;

        if (action is ArenaAction.Create or ArenaAction.ConfChanged)
            ad.Packs = ReadArenaPacks(arena);
        else if (action == ArenaAction.Destroy)
            ad.Packs = null;
    }

    private ArenaPacks ReadArenaPacks(Arena arena)
    {
        if (arena.Cfg is not ConfigHandle cfg)
            return ArenaPacks.None;

        return PackPolicy.ForArena(
            _config.GetStr(cfg, "Packs", "Required"),
            _config.GetStr(cfg, "Packs", "Optional"),
            _catalog,
            (isError, message) => _log.LogA(isError ? LogLevel.Error : LogLevel.Warn, Name, arena, message));
    }

    private ArenaPacks PacksOf(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaExt? ad))
            return ArenaPacks.None;

        // Arenas that were running before the module loaded.
        return ad.Packs ??= ReadArenaPacks(arena);
    }

    private ExtensionSession? SessionOf(Player player) =>
        player.TryGetExtraData(_pdKey, out PlayerExt? pd) ? pd.Session : null;

    // ---- arena entry ----

    bool IArenaAuthorizationAdvisor.IsAuthorizedToEnter(Player player, Arena arena, StringBuilder? errorMessage)
    {
        ExtensionSession? session = SessionOf(player);
        bool isHeld = session?.HeldArena is string held && IsArena(held, arena);

        // Entering another arena replaces an entry still held, except the entry Core makes
        // right after holding one, into the arena it places the player in meanwhile. (Core
        // checks that arena once without a message buffer, then enters it with one.)
        if (session is not null && errorMessage is not null && !isHeld)
        {
            if (session.HeldPlacing)
                session.HeldPlacing = false;
            else
                session.HeldArena = null;
        }

        switch (PackPolicy.Evaluate(PacksOf(arena), session))
        {
            case Standing.Ok:
                if (isHeld)
                    session!.HeldArena = null;
                return true;

            case Standing.Waiting:
                // SubspaceServer can refuse an entry but not pause it. So the player is refused
                // for now (and placed in another arena as usual), and sent here as soon as the
                // packs have been sent (ResumeHeldEntry).
                if (errorMessage is not null)
                {
                    session!.HeldArena = arena.Name;
                    session.HeldPlacing = true;
                }
                errorMessage?.Append(PackPolicy.WaitingMessage);
                _log.LogP(LogLevel.Info, Name, player, $"Entry to {arena.Name} held: required packs downloading.");
                return false;

            default:
                if (isHeld)
                    session!.HeldArena = null;
                errorMessage?.Append(PackPolicy.RefusalMessage(arena.Name));
                _log.LogP(LogLevel.Info, Name, player, $"Refused {arena.Name}: required packs.");
                return false;
        }
    }

    private static bool IsArena(string name, Arena arena) => string.Equals(name, arena.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends a player whose entry was held to that arena, once nothing is left to wait for.</summary>
    private void ResumeHeldEntry(Player player, ExtensionSession session)
    {
        if (session.HeldArena is not string name)
            return;
        if (player.Status is not (PlayerState.LoggedIn or PlayerState.Playing))
            return;
        if (player.Arena is Arena current && IsArena(name, current))
        {
            session.HeldArena = null;
            session.HeldPlacing = false;
            return;
        }

        Arena? arena = _arenaManager.FindArena(name);
        if (arena is not null && PackPolicy.Evaluate(PacksOf(arena), session) == Standing.Waiting)
            return;

        // Ok or refused: the server's arena entry decides again, without the hold.
        session.HeldArena = null;
        session.HeldPlacing = false;
        _log.LogP(LogLevel.Info, Name, player, $"Required packs sent; sending to {name}.");
        _arenaManager.SendToArena(player, name, 0, 0);
    }

    // ---- packets ----

    private void Packet_Extension(Player player, ReadOnlySpan<byte> data, NetReceiveFlags flags)
    {
        if (player is null || !player.TryGetExtraData(_pdKey, out PlayerExt? pd))
            return;

        ExtFrame frame;
        try
        {
            frame = ExtCodec.Decode(data, FrameVia.Datagram);
        }
        catch (ExtFrameException ex)
        {
            // Every error means the frame is dropped; never disconnect for it.
            _log.LogP(LogLevel.Drivel, Name, player, $"Extension frame dropped: {ex.Code}.");
            return;
        }

        switch (frame.Body)
        {
            case CapsBody caps:
                OnCaps(player, pd, data, caps);
                break;
            case var _ when pd.Session is null:
                // Nothing but CAPS before the handshake.
                _log.LogP(LogLevel.Drivel, Name, player, $"Extension frame {frame.Msg} before CAPS dropped.");
                break;
            case PackWantBody want:
                OnPackWant(player, pd.Session, want.Sha256);
                break;
            case DataBody d:
                OnData(player, pd.Session, frame.PackIdx, d.Data);
                break;
            case CmdListReqBody when !pd.Session.Granted.Commands:
                // Ignored from a client that wasn't granted commands.
                break;
            default:
                // Control messages another module handles; anything else (server-to-client
                // messages sent the wrong way) is ignored.
                if (frame.PackIdx == ExtCodec.ControlIdx
                    && _controlHandlers.TryGetValue(frame.Msg, out ExtensionControlHandler? handler)
                    && handler is not null)
                {
                    handler(player, frame.Body);
                }
                break;
        }
    }

    private void OnCaps(Player player, PlayerExt pd, ReadOnlySpan<byte> capsFrame, CapsBody caps)
    {
        if (pd.Session is not null)
            return; // a later CAPS in the same session is ignored

        byte[]? ack;
        ExtensionSession? session;
        try
        {
            ack = PackPolicy.AnswerCaps(capsFrame, caps, _catalog, w => _log.LogM(LogLevel.Warn, Name, w), out session, _grantPositionsExt, _positionDelay, _grantTileLayer,
                commands: _grantCommands && HasControlHandler(ExtMsg.CmdListReq));
        }
        catch (ExtFrameException ex)
        {
            _log.LogP(LogLevel.Error, Name, player, $"CAPS_ACK would grant what wasn't offered ({ex.Code}); not sent.");
            return;
        }

        if (ack is null || session is null)
        {
            _log.LogP(LogLevel.Warn, Name, player, "Can't build a CAPS_ACK.");
            return;
        }

        // The session is set before the CAPS_ACK is sent, so a POS_EXT can be queued as soon
        // as the grant is on its way. If the reliable CAPS_ACK is delayed past one, the client
        // drops that POS_EXT (it is not granted yet), and the next update replaces it.
        pd.Session = session;
        _network.SendToOne(player, ack, NetSendFlags.Reliable);
        _log.LogP(LogLevel.Info, Name, player,
            $"CAPS answered: {session.Offered.Count} pack(s) offered"
            + (session.Granted.PositionsExt ? ", positions_ext granted" : "")
            + (session.Granted.PositionRate is byte delay ? $", position_rate {delay} granted" : "")
            + (session.Granted.TileLayer ? ", tile_layer granted" : "")
            + (session.Granted.Commands ? ", commands granted" : "")
            + ".");
    }

    private void OnPackWant(Player player, ExtensionSession session, byte[] sha256)
    {
        ZonePack? pack = session.Find(sha256);
        if (pack is null)
        {
            // Only hashes offered to this client are served.
            byte[] unavailable = ExtCodec.Encode(
                new ExtFrame(ExtCodec.ControlIdx, Long: false, new PackUnavailableBody(sha256, 1)),
                FrameVia.Datagram);
            _network.SendToOne(player, unavailable, NetSendFlags.Reliable);
            _log.LogP(LogLevel.Drivel, Name, player, "PACK_WANT for a hash not offered: PACK_UNAVAILABLE.");
            return;
        }

        if (!_network.SendSized(player, pack.Blob.Length, CopyBlob, pack.Blob))
        {
            _log.LogP(LogLevel.Warn, Name, player, $"Pack {pack.PackId} couldn't be queued for sending.");
            return;
        }

        session.MarkSent(sha256);
        _log.LogP(LogLevel.Info, Name, player, $"Pack {pack.PackId} sent ({pack.Blob.Length} bytes).");
        ResumeHeldEntry(player, session);
    }

    private static void CopyBlob(byte[] blob, int offset, Span<byte> dest)
    {
        if (dest.Length > 0)
            blob.AsSpan(offset, dest.Length).CopyTo(dest);
    }

    private void OnData(Player player, ExtensionSession session, ushort packIdx, byte[] payload)
    {
        if (packIdx >= session.Offered.Count)
        {
            _log.LogP(LogLevel.Drivel, Name, player, $"DATA on an unassigned pack_idx {packIdx} dropped.");
            return;
        }

        string packId = session.Offered[packIdx].PackId;
        if (_dataHandlers.TryGetValue(packId, out ExtensionDataHandler? handler) && handler is not null)
            handler(player, payload);
    }

    // ---- IExtensions ----

    void IExtensions.AddDataHandler(string packId, ExtensionDataHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _dataHandlers.AddOrUpdate(packId, handler, (_, d) => d + handler);
    }

    void IExtensions.RemoveDataHandler(string packId, ExtensionDataHandler handler)
    {
        _dataHandlers.AddOrUpdate(packId, (ExtensionDataHandler?)null, (_, d) => d - handler);
    }

    bool IExtensions.SendData(Player player, string packId, ReadOnlySpan<byte> payload)
    {
        if (SessionOf(player) is not ExtensionSession session)
            return false;

        int idx = session.IndexOf(packId);
        if (idx < 0)
            return false;

        byte[] frame;
        try
        {
            frame = ExtCodec.Encode(new ExtFrame((ushort)idx, Long: false, new DataBody(payload.ToArray())), FrameVia.Datagram);
        }
        catch (ExtFrameException ex)
        {
            _log.LogP(LogLevel.Warn, Name, player, $"Pack {packId} DATA can't be sent: {ex.Code}.");
            return false;
        }

        _network.SendToOne(player, frame, NetSendFlags.Reliable);
        return true;
    }

    Capabilities IExtensions.Granted(Player player) => SessionOf(player)?.Granted ?? Capabilities.None;

    bool IExtensions.SendControl(Player player, ExtBody body, NetSendFlags flags)
    {
        if (SessionOf(player) is null || body.Msg == ExtMsg.Data)
            return false;

        byte[] frame;
        try
        {
            frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, Long: false, body), FrameVia.Datagram);
        }
        catch (ExtFrameException ex)
        {
            _log.LogP(LogLevel.Warn, Name, player, $"{body.Msg} can't be sent: {ex.Code}.");
            return false;
        }

        _network.SendToOne(player, frame, flags);
        return true;
    }

    void IExtensions.AddControlHandler(ExtMsg msg, ExtensionControlHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _controlHandlers.AddOrUpdate(msg, handler, (_, d) => d + handler);
    }

    void IExtensions.RemoveControlHandler(ExtMsg msg, ExtensionControlHandler handler)
    {
        _controlHandlers.AddOrUpdate(msg, (ExtensionControlHandler?)null, (_, d) => d - handler);
    }

    private bool HasControlHandler(ExtMsg msg) => _controlHandlers.TryGetValue(msg, out ExtensionControlHandler? h) && h is not null;

    bool IExtensions.SendControlLarge(Player player, ExtBody body)
    {
        if (SessionOf(player) is null || body.Msg == ExtMsg.Data)
            return false;

        byte[] frame;
        try
        {
            frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, Long: false, body), FrameVia.Datagram);
        }
        catch (ExtFrameException ex) when (ex.Code == ExtErrorCode.Oversize)
        {
            try
            {
                // Too big for a datagram: the same frame in a sized transfer, long if the body
                // needs more than a u16 length.
                frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, Long: false, body), FrameVia.Sized);
            }
            catch (ExtFrameException ex2) when (ex2.Code == ExtErrorCode.Oversize)
            {
                try
                {
                    frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, Long: true, body), FrameVia.Sized);
                }
                catch (ExtFrameException ex3)
                {
                    _log.LogP(LogLevel.Warn, Name, player, $"{body.Msg} can't be sent: {ex3.Code}.");
                    return false;
                }
            }
            catch (ExtFrameException ex2)
            {
                _log.LogP(LogLevel.Warn, Name, player, $"{body.Msg} can't be sent: {ex2.Code}.");
                return false;
            }

            if (!_network.SendSized(player, frame.Length, CopyBlob, frame))
            {
                _log.LogP(LogLevel.Warn, Name, player, $"{body.Msg} ({frame.Length} bytes) couldn't be queued for sending.");
                return false;
            }
            return true;
        }
        catch (ExtFrameException ex)
        {
            _log.LogP(LogLevel.Warn, Name, player, $"{body.Msg} can't be sent: {ex.Code}.");
            return false;
        }

        _network.SendToOne(player, frame, NetSendFlags.Reliable);
        return true;
    }

    bool IExtensions.HasPack(Player player, string packId) =>
        SessionOf(player) is ExtensionSession s && s.Offered.Any(p => p.PackId == packId && s.Has(p.Sha256));

    // ---- per-player and per-arena data ----

    private sealed class PlayerExt
    {
        public ExtensionSession? Session;
    }

    private sealed class ArenaExt
    {
        public ArenaPacks? Packs;
    }
}
