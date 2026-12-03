using SS.Core;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin.TileLayers;

/// <summary>
/// The server-owned tile overlay (spec page <c>tile-layer</c>, 0.1.1), as in oss-server:
/// <see cref="ITileLayer"/> for other modules, and <c>TILE_LAYER</c> (<c>msg</c> <c>0x11</c>)
/// to every player granted <c>tile_layer</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each arena's overlay starts empty and is dropped with the arena. When a player granted
/// <c>tile_layer</c> enters an arena (SubspaceServer fires <c>PlayerAction.EnterArena</c> right
/// after it sends S2C <c>0x02</c>) it is sent the whole non-empty overlay as <c>FILL</c>s (runs
/// of three or more equal cells in a row) and <c>SET</c>s, then every later change in the order
/// the changes were made, reliably (<see cref="ArenaTiles{TPeer}"/>). Each message fits one
/// datagram at the default frame limit.
/// </para>
/// <para>
/// Players that never sent <c>CAPS</c>, and those not granted <c>tile_layer</c>, are never sent
/// the message and see no overlay; nothing here treats them as cheating. The map file and the
/// map checksum are untouched. The extension module grants <c>tile_layer</c> to a client that
/// offers it unless <c>Extensions:TileLayer</c> is 0. Load this module after it.
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace tile layer: a server-owned map tile overlay per arena (ITileLayer), sent as
    TILE_LAYER to clients granted tile_layer. Needs the extension module.
    """)]
public sealed class TileLayerModule(
    IExtensions extensions,
    IArenaManager arenaManager) : IModule, ITileLayer
{
    private readonly IExtensions _extensions = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly IArenaManager _arenas = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));

    private ArenaDataKey<ArenaData> _adKey;
    private InterfaceRegistrationToken<ITileLayer>? _token;

    bool IModule.Load(IComponentBroker broker)
    {
        _adKey = _arenas.AllocateArenaData<ArenaData>();
        ArenaActionCallback.Register(broker, Callback_ArenaAction);
        PlayerActionCallback.Register(broker, Callback_PlayerAction);
        _token = broker.RegisterInterface<ITileLayer>(this);
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        if (broker.UnregisterInterface(ref _token) != 0)
            return false;
        PlayerActionCallback.Unregister(broker, Callback_PlayerAction);
        ArenaActionCallback.Unregister(broker, Callback_ArenaAction);
        _arenas.FreeArenaData(ref _adKey);
        return true;
    }

    /// <summary>The arena's overlay, made on first use (the module may load after the arena exists).</summary>
    private ArenaTiles<Player>? TilesOf(Arena? arena)
    {
        if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaData? ad))
            return null;
        lock (ad)
            return ad.Tiles ??= NewArenaTiles(_extensions);
    }

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        if (action == ArenaAction.Destroy && arena.TryGetExtraData(_adKey, out ArenaData? ad))
        {
            lock (ad)
                ad.Tiles = null;
        }
    }

    private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
    {
        if (action is PlayerAction.EnterArena or PlayerAction.LeaveArena)
            OnPlayerAction(_extensions, player, action, TilesOf(arena));
    }

    /// <summary>
    /// What a player entering or leaving an arena does to its overlay's peers: a player granted
    /// <c>tile_layer</c> entering is sent the whole overlay and every later change; any other
    /// player entering is sent nothing; a player leaving is sent no more changes.
    /// </summary>
    public static void OnPlayerAction(IExtensions extensions, Player player, PlayerAction action, ArenaTiles<Player>? tiles)
    {
        if (tiles is null)
            return;
        if (action == PlayerAction.EnterArena)
        {
            if (extensions.Granted(player).TileLayer)
                tiles.Enter(player);
        }
        else if (action == PlayerAction.LeaveArena)
        {
            tiles.Leave(player);
        }
    }

    /// <summary>
    /// A new arena overlay whose messages go to players through <paramref name="extensions"/>
    /// as reliable <c>TILE_LAYER</c> control frames.
    /// </summary>
    public static ArenaTiles<Player> NewArenaTiles(IExtensions extensions) =>
        new((player, message) => extensions.SendControl(player, new TileLayerBody(message.Encode()), NetSendFlags.Reliable));

    bool ITileLayer.Set(Arena arena, IReadOnlyList<TileChange> changes) => TilesOf(arena)?.Set(changes) ?? false;

    bool ITileLayer.Fill(Arena arena, int x, int y, int w, int h, byte tile) => TilesOf(arena)?.Fill(x, y, w, h, tile) ?? false;

    bool ITileLayer.Reset(Arena arena)
    {
        if (TilesOf(arena) is not { } tiles)
            return false;
        tiles.Reset();
        return true;
    }

    byte ITileLayer.Get(Arena arena, int x, int y) => TilesOf(arena)?.Get(x, y) ?? 0;

    byte ITileLayer.Effective(Arena arena, int x, int y, byte mapTile) => TilesOf(arena)?.Effective(x, y, mapTile) ?? mapTile;

    int ITileLayer.Count(Arena arena) => TilesOf(arena)?.Count ?? 0;

    private sealed class ArenaData
    {
        public ArenaTiles<Player>? Tiles;
    }
}
