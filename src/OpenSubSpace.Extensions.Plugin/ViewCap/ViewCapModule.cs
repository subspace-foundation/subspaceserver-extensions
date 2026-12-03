using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.ViewCap;

/// <summary>
/// The arena view cap, as in oss-server: <c>Misc:MaxViewWidth</c> and <c>Misc:MaxViewHeight</c>
/// (game pixels, 0 = no cap, the default) bound how much of the map a client is relayed,
/// however large its window.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Relay.</b> A position advisor drops, per recipient, a packet SubspaceServer's
/// <c>Game</c> would send only because the sender is within the recipient's
/// <c>Xres + Yres</c>, when it is beyond <c>min(Xres, MaxViewWidth) + min(Yres,
/// MaxViewHeight)</c>. A large window is relayed what a window the cap's size is. Weapon range,
/// spectators and turrets of the sender, the radar share, mines, flashes, safe-zone
/// transitions, the antiwarp share and see-all bots keep <c>Game</c>'s rules
/// (<see cref="ViewCapRules"/>). Nobody is refused a ship: that is SubspaceServer's
/// <c>Misc:MaxXres</c>/<c>MaxYres</c>, a different setting.</item>
/// <item><b>To clients.</b> The cap is sent in the settings packet, in the zone-wide 16-bit
/// slots <c>Unused:Unused2</c> (width) and <c>Unused:Unused1</c> (height), as arena overrides
/// written only for an axis that is capped. With no cap the packet is byte for byte what
/// SubspaceServer sends.</item>
/// </list>
/// The cap is read when the arena is created and when its config changes; players already in
/// the arena are sent their settings again when the slots change.
/// Load it before <c>PositionsExtModule</c>: advisors run in load order, and that module takes
/// the updates for its clients in its own advisor, so a cap loaded after it would miss them.
/// <code>
/// [ Misc ]
/// MaxViewWidth = 1024
/// MaxViewHeight = 768
/// </code>
/// </remarks>
[ModuleInfo("""
    Open SubSpace view cap: Misc:MaxViewWidth/MaxViewHeight bound the position relay range
    and are sent in the settings packet (Unused:Unused2/Unused1).
    """)]
public sealed class ViewCapModule(
    IArenaManager arenaManager,
    IClientSettings clientSettings,
    IConfigManager configManager,
    ILogManager logManager,
    IPlayerData playerData,
    IPrng prng) : IModule, IPlayerPositionAdvisor
{
    /// <summary>The settings-packet slot the width rides in.</summary>
    public static readonly (string Section, string Key) WidthSlot = ("Unused", "Unused2");

    /// <summary>The settings-packet slot the height rides in.</summary>
    public static readonly (string Section, string Key) HeightSlot = ("Unused", "Unused1");

    private const string Name = nameof(ViewCapModule);

    private readonly IArenaManager _arenas = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));
    private readonly IClientSettings _clientSettings = clientSettings ?? throw new ArgumentNullException(nameof(clientSettings));
    private readonly IConfigManager _config = configManager ?? throw new ArgumentNullException(nameof(configManager));
    private readonly ILogManager _log = logManager ?? throw new ArgumentNullException(nameof(logManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
    private readonly IPrng _prng = prng ?? throw new ArgumentNullException(nameof(prng));

    private ArenaDataKey<ArenaCap> _adKey;
    private PlayerDataKey<PlayerView> _pdKey;
    private AdvisorRegistrationToken<IPlayerPositionAdvisor>? _advisorToken;
    private ClientSettingIdentifier? _widthId;
    private ClientSettingIdentifier? _heightId;

    bool IModule.Load(IComponentBroker broker)
    {
        _widthId = Resolve(WidthSlot);
        _heightId = Resolve(HeightSlot);

        _adKey = _arenas.AllocateArenaData<ArenaCap>();
        _pdKey = _playerData.AllocatePlayerData<PlayerView>();
        ArenaActionCallback.Register(broker, Callback_ArenaAction);
        PlayerActionCallback.Register(broker, Callback_PlayerAction);
        SpectateChangedCallback.Register(broker, Callback_SpectateChanged);
        _advisorToken = broker.RegisterAdvisor<IPlayerPositionAdvisor>(this);
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        broker.UnregisterAdvisor(ref _advisorToken);
        SpectateChangedCallback.Unregister(broker, Callback_SpectateChanged);
        PlayerActionCallback.Unregister(broker, Callback_PlayerAction);
        ArenaActionCallback.Unregister(broker, Callback_ArenaAction);
        _playerData.FreePlayerData(ref _pdKey);
        _arenas.FreeArenaData(ref _adKey);
        return true;
    }

    private ClientSettingIdentifier? Resolve((string Section, string Key) slot)
    {
        if (_clientSettings.TryGetSettingsIdentifier(slot.Section, slot.Key, out ClientSettingIdentifier id))
            return id;

        _log.LogM(LogLevel.Warn, Name, $"No client setting {slot.Section}:{slot.Key}; the view cap won't be sent to clients.");
        return null;
    }

    #region Arena settings

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        if (action is ArenaAction.Create or ArenaAction.ConfChanged)
            Refresh(arena, resend: action == ArenaAction.ConfChanged);
    }

    /// <summary>The arena's cap and relay settings, read on first use if the arena predates the module.</summary>
    private ArenaCap? CapOf(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaCap? ac))
            return null;
        if (!ac.Loaded)
            Refresh(arena, resend: false);
        return ac;
    }

    private void Refresh(Arena arena, bool resend)
    {
        if (arena.Cfg is not ConfigHandle cfg || !arena.TryGetExtraData(_adKey, out ArenaCap? ac))
            return;

        ArenaViewCap cap = ArenaViewCap.From(
            _config.GetInt(cfg, "Misc", "MaxViewWidth", 0),
            _config.GetInt(cfg, "Misc", "MaxViewHeight", 0));
        RelaySettings relay = new(
            _config.GetInt(cfg, "Net", "BulletPixels", RelaySettings.Default.BulletPixels),
            _config.GetInt(cfg, "Net", "WeaponPixels", RelaySettings.Default.WeaponPixels),
            _config.GetInt(cfg, "Net", "PositionExtraPixels", RelaySettings.Default.PositionPixels),
            _config.GetInt(cfg, "Net", "AntiwarpSendPercent", RelaySettings.Default.AntiwarpSendPercent));

        bool changed;
        lock (ac)
        {
            ac.Cap = cap;
            ac.Relay = relay;
            ac.Loaded = true;
            changed = ViewCapSlots.Apply(
                cap,
                ac.Written,
                (isWidth, value) => { if (SlotId(isWidth) is ClientSettingIdentifier id) _clientSettings.OverrideSetting(arena, id, value); },
                isWidth => { if (SlotId(isWidth) is ClientSettingIdentifier id) _clientSettings.UnoverrideSetting(arena, id); });
        }

        if (cap.IsSet)
            _log.LogA(LogLevel.Info, Name, arena, $"View cap {cap.Width}x{cap.Height} (0 = no cap on that axis).");

        if (changed && resend)
            ResendSettings(arena);
    }

    private ClientSettingIdentifier? SlotId(bool isWidth) => isWidth ? _widthId : _heightId;

    private void ResendSettings(Arena arena)
    {
        List<Player> playing = [];
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p.Arena == arena && p.Status == PlayerState.Playing)
                    playing.Add(p);
            }
        }
        finally
        {
            _playerData.Unlock();
        }

        foreach (Player p in playing)
            _clientSettings.SendClientSettings(p);
    }

    #endregion

    #region Player state

    private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerView? pv))
            return;

        lock (pv)
        {
            switch (action)
            {
                case PlayerAction.EnterArena:
                case PlayerAction.LeaveArena:
                    pv.EnteredGame = false;
                    pv.Speccing = null;
                    break;

                // Game's own EnterGame callback, registered before this module's, has just sent
                // the player the safe-zone positions it missed; from here on its relay is capped.
                case PlayerAction.EnterGame:
                    pv.EnteredGame = true;
                    break;
            }
        }
    }

    private void Callback_SpectateChanged(Player player, Player? target)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerView? pv))
            return;

        lock (pv)
        {
            pv.Speccing = target;
        }
    }

    #endregion

    #region IPlayerPositionAdvisor

    /// <summary>
    /// Once per packet before it is relayed: rolls the packet's radar and antiwarp shares and
    /// notes a safe-zone transition the way <c>Game</c> does (a newer packet, or any packet
    /// from a fake player, whose safe-zone bit differs from the last one kept).
    /// </summary>
    void IPlayerPositionAdvisor.EditPositionPacket(Player player, ref C2S_PositionPacket positionPacket)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerView? pv))
            return;

        int radarRoll = _prng.Rand();
        int antiRoll = _prng.Rand();

        lock (pv)
        {
            pv.Sent.Observe(positionPacket.Time, positionPacket.Status, player.Type == ClientType.Fake, radarRoll, antiRoll);
        }
    }

    bool IPlayerPositionAdvisor.EditIndividualPositionPacket(
        Player player,
        Player toPlayer,
        ref C2S_PositionPacket positionPacket,
        ref ExtraPositionData extra,
        ref int extraLength)
    {
        if (toPlayer.Arena is not Arena arena || CapOf(arena) is not ArenaCap ac)
            return false;

        ArenaViewCap cap;
        RelaySettings relay;
        lock (ac)
        {
            cap = ac.Cap;
            relay = ac.Relay;
        }

        if (!cap.IsSet
            || !player.TryGetExtraData(_pdKey, out PlayerView? from)
            || !toPlayer.TryGetExtraData(_pdKey, out PlayerView? to))
        {
            return false;
        }

        RelayCase relayCase;
        lock (from)
        {
            relayCase = new(
                Distance: ViewCapRules.Hypot(positionPacket.X - toPlayer.Position.X, positionPacket.Y - toPlayer.Position.Y),
                Xres: toPlayer.Xres,
                Yres: toPlayer.Yres,
                Weapon: positionPacket.Weapon.Type,
                MineOrProx: positionPacket.Weapon.Type is WeaponCodes.Bomb or WeaponCodes.ProxBomb && positionPacket.Weapon.Alternate,
                Antiwarp: (positionPacket.Status & PlayerPositionStatus.Antiwarp) != 0,
                Flash: (positionPacket.Status & PlayerPositionStatus.Flash) != 0,
                SafeZoneTransition: from.Sent.SafeZoneTransition,
                SeeAll: toPlayer.Flags.SeeAllPositionPackets,
                Turret: toPlayer.Attached == player.Id,
                RadarRoll: from.Sent.RadarRoll,
                AntiRoll: from.Sent.AntiRoll);
        }

        lock (to)
        {
            relayCase = relayCase with
            {
                Spectating = to.Speccing == player,
                CatchUp = toPlayer.Flags.SentPositionPacket && !to.EnteredGame,
            };
        }

        return ViewCapRules.ShouldDrop(cap, relay, relayCase) && Drop(ref positionPacket);
    }

    /// <summary>
    /// Marks the packet dropped for this recipient the way SubspaceServer reads it (a negative
    /// coordinate), and reports it modified so <c>Game</c> copies a fresh one for the next.
    /// </summary>
    public static bool Drop(ref C2S_PositionPacket positionPacket)
    {
        positionPacket.X = -1;
        return true;
    }

    #endregion

    private sealed class ArenaCap
    {
        public bool Loaded;
        public ArenaViewCap Cap;
        public RelaySettings Relay = RelaySettings.Default;
        public readonly ViewCapSlots.Written Written = new();
    }

    private sealed class PlayerView
    {
        // As a recipient.
        public Player? Speccing;
        public bool EnteredGame;

        // As a sender.
        public readonly SenderState Sent = new();
    }
}

/// <summary>
/// What the cap needs to know about the packet a player is sending, noted once per packet
/// before <c>Game</c> relays it.
/// </summary>
public sealed class SenderState
{
    private ServerTick _lastTime;
    private PlayerPositionStatus _lastStatus;

    /// <summary>The packet being relayed enters or leaves a safe zone.</summary>
    public bool SafeZoneTransition { get; private set; }

    /// <summary>The packet's radar-share roll.</summary>
    public int RadarRoll { get; private set; }

    /// <summary>The packet's antiwarp-share roll.</summary>
    public int AntiRoll { get; private set; } = RelaySettings.RandMax;

    /// <summary>
    /// Notes a packet. A safe-zone transition is judged as <c>Game</c> judges it: against the
    /// last packet it kept, and only for a newer packet or one from a fake player. An older
    /// packet (one that carries a weapon, or Game would not relay it) keeps the last verdict.
    /// </summary>
    public void Observe(ServerTick time, PlayerPositionStatus status, bool fake, int radarRoll, int antiRoll)
    {
        RadarRoll = radarRoll;
        AntiRoll = antiRoll;

        if (time > _lastTime || fake)
        {
            SafeZoneTransition = ((status ^ _lastStatus) & PlayerPositionStatus.Safezone) != 0;
            _lastTime = time;
            _lastStatus = status;
        }
    }
}

/// <summary>How the cap is written to an arena's settings-packet overrides.</summary>
public static class ViewCapSlots
{
    /// <summary>What has been written to the two slots; 0 = nothing.</summary>
    public sealed class Written
    {
        public ushort Width;
        public ushort Height;
    }

    /// <summary>
    /// Brings the slots in line with <paramref name="cap"/>: an axis that is capped is written,
    /// one that isn't is left alone, or unwritten if this module wrote it before. Never
    /// touches a slot it didn't write.
    /// </summary>
    /// <param name="set">Writes a slot (true = width) with a value.</param>
    /// <param name="unset">Removes this module's value from a slot.</param>
    /// <returns>Whether either slot changed.</returns>
    public static bool Apply(ArenaViewCap cap, Written written, Action<bool, int> set, Action<bool> unset)
    {
        bool changed = Axis(true, cap.Width, ref written.Width);
        changed |= Axis(false, cap.Height, ref written.Height);
        return changed;

        bool Axis(bool isWidth, ushort value, ref ushort was)
        {
            if (value == was)
                return false;
            if (value > 0)
                set(isWidth, value);
            else
                unset(isWidth);
            was = value;
            return true;
        }
    }
}
