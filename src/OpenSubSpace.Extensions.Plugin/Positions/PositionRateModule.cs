using OpenSubSpace.Extensions.Plugin.ViewCap;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.Positions;

/// <summary>
/// Relays the positions of clients granted <c>position_rate</c> (spec page
/// <c>position-rate</c> 0.2.0) as oss-server does: their every update to the nearest recipients
/// that hold the grant and see them up close, and about one per <c>Misc:SendPositionDelay</c>
/// to everyone else.
/// </summary>
/// <remarks>
/// <para>
/// The extension module grants the rate in <c>CAPS_ACK</c> (<c>Extensions:PositionDelay</c>);
/// the settings packet is unchanged, so Continuum and classic clients keep the arena's delay.
/// A granted client then sends positions faster, and <c>Game</c> relays each one as usual.
/// As a position advisor, this module marks each of a granted sender's packets due or not on
/// the spec's slot grid (<see cref="PositionThinner"/>), once per packet, and drops a packet
/// that isn't due for each recipient <see cref="PositionRateRules.KeepNotDue"/> refuses.
/// For a packet that isn't due it also finds the sender's up-close granted recipients in the
/// arena and, past <c>Extensions:PositionRateRecipients</c> of them, keeps only the nearest
/// (<see cref="PositionRateRules.Cutoff"/>). Classic senders are never touched.
/// </para>
/// <para>
/// Load it after <see cref="ExtensionModule"/>, whose <see cref="IExtensions"/> it uses, and
/// <b>before</b> <see cref="PositionsExtModule"/>: advisors run in load order, and that module
/// takes its clients' updates in its own advisor. One known difference from oss-server:
/// <c>Game</c>'s random antiwarp share (sent to everyone) is not visible to advisors, so such
/// a packet can be thinned for a far recipient; the next due one follows within an interval.
/// </para>
/// <code>
/// [ Extensions ]
/// PositionDelay = 5             ; the default; 0 grants position_rate to nobody
/// PositionRateRecipients = 32   ; the default; 0 for no cap
/// </code>
/// </remarks>
[ModuleInfo("""
    Open SubSpace position rate: relays clients granted position_rate at their rate up close,
    and at Misc:SendPositionDelay to everyone else. Needs the extension module.
    """)]
public sealed class PositionRateModule(
    IExtensions extensions,
    IArenaManager arenaManager,
    IConfigManager configManager,
    IPlayerData playerData) : IModule, IPlayerPositionAdvisor
{
    private readonly IExtensions _extensions = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly IArenaManager _arenas = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));
    private readonly IConfigManager _config = configManager ?? throw new ArgumentNullException(nameof(configManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));

    private ArenaDataKey<ArenaRate> _adKey;
    private PlayerDataKey<PlayerRate> _pdKey;
    private AdvisorRegistrationToken<IPlayerPositionAdvisor>? _advisorToken;
    private int _recipients;

    /// <summary>The up-close recipients of one packet, as (distance, player id); one list per thread.</summary>
    [ThreadStatic]
    private static List<(int Distance, int Id)>? t_near;

    bool IModule.Load(IComponentBroker broker)
    {
        _recipients = PositionRateRules.Recipients(
            _config.GetInt(_config.Global, "Extensions", "PositionRateRecipients", PositionRateRules.DefaultRecipients));
        _adKey = _arenas.AllocateArenaData<ArenaRate>();
        _pdKey = _playerData.AllocatePlayerData<PlayerRate>();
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

    #region Arena and player state

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        if (action is ArenaAction.Create or ArenaAction.ConfChanged)
            Refresh(arena);
    }

    private void Refresh(Arena arena)
    {
        if (arena.Cfg is not ConfigHandle cfg || !arena.TryGetExtraData(_adKey, out ArenaRate? ar))
            return;

        ushort interval = PositionRateRules.ClassicInterval(_config.GetInt(cfg, "Misc", "SendPositionDelay", 0));
        lock (ar)
        {
            ar.ClassicInterval = interval;
            ar.Loaded = true;
        }
    }

    /// <summary>The arena's classic interval, read on first use if the arena predates the module.</summary>
    private ushort ClassicIntervalOf(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaRate? ar))
            return PositionRateRules.DefaultClassicInterval;

        lock (ar)
        {
            if (ar.Loaded)
                return ar.ClassicInterval;
        }
        Refresh(arena);
        lock (ar)
        {
            return ar.ClassicInterval;
        }
    }

    private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerRate? pr))
            return;

        lock (pr)
        {
            switch (action)
            {
                case PlayerAction.EnterArena:
                case PlayerAction.LeaveArena:
                    pr.EnteredGame = false;
                    pr.Speccing = null;
                    pr.ResetSender();
                    break;

                // Game's own EnterGame callback, registered before this one, has just sent the
                // player the safe-zone positions it missed; those are never thinned.
                case PlayerAction.EnterGame:
                    pr.EnteredGame = true;
                    break;
            }
        }
    }

    private void Callback_SpectateChanged(Player player, Player? target)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerRate? pr))
            return;

        lock (pr)
        {
            pr.Speccing = target;
        }
    }

    #endregion

    #region IPlayerPositionAdvisor

    /// <summary>
    /// Once per packet before it is relayed: for a granted sender, decides whether the packet
    /// is due. Only a newer packet (or one from a fake player, or one with a weapon) moves the
    /// slot grid; an older one is the stored packet <c>Game</c> sends a player entering the
    /// game, which is never thinned.
    /// </summary>
    void IPlayerPositionAdvisor.EditPositionPacket(Player player, ref C2S_PositionPacket positionPacket)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerRate? pr))
            return;

        bool fast = _extensions.Granted(player).PositionRate is not null;
        ushort interval = fast && player.Arena is Arena arena ? ClassicIntervalOf(arena) : PositionRateRules.DefaultClassicInterval;

        bool capping;
        lock (pr)
        {
            pr.Fast = fast;
            if (fast)
                pr.Observe(positionPacket.Time, positionPacket.Status, positionPacket.Weapon.Type, player.Type == ClientType.Fake, interval);
            pr.Cutoff = null;
            capping = fast && !pr.Due && _recipients > 0;
        }

        if (capping && CutoffFor(player, positionPacket.X, positionPacket.Y) is { } cutoff)
        {
            lock (pr)
            {
                pr.Cutoff = cutoff;
            }
        }
    }

    /// <summary>
    /// The cap's cutoff for a packet that isn't due: the sender's capped recipients are the
    /// granted players in its arena, in the game and up close, that don't spectate or ride it.
    /// </summary>
    private (int Distance, int Id)? CutoffFor(Player sender, short x, short y)
    {
        List<(int Distance, int Id)> near = t_near ??= [];
        near.Clear();
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p == sender || p.Arena != sender.Arena || !p.TryGetExtraData(_pdKey, out PlayerRate? to))
                    continue;

                RateRecipient r;
                lock (to)
                {
                    if (!to.EnteredGame)
                        continue;
                    r = Recipient(sender, p, to, x, y);
                }

                if (PositionRateRules.Capped(r))
                    near.Add((r.Distance, p.Id));
            }
        }
        finally
        {
            _playerData.Unlock();
        }

        return PositionRateRules.Cutoff(near, _recipients);
    }

    /// <summary>A recipient as the rule sees it; call with the recipient's state locked.</summary>
    private RateRecipient Recipient(Player sender, Player toPlayer, PlayerRate to, short x, short y)
    {
        int distance = ViewCapRules.Hypot(x - toPlayer.Position.X, y - toPlayer.Position.Y);
        return new RateRecipient(
            Granted: _extensions.Granted(toPlayer).PositionRate is not null,
            Distance: distance,
            Xres: toPlayer.Xres,
            Yres: toPlayer.Yres,
            Spectating: to.Speccing == sender,
            Turret: toPlayer.Attached == sender.Id,
            SeeAll: toPlayer.Flags.SeeAllPositionPackets,
            CatchUp: toPlayer.Flags.SentPositionPacket && !to.EnteredGame);
    }

    bool IPlayerPositionAdvisor.EditIndividualPositionPacket(
        Player player,
        Player toPlayer,
        ref C2S_PositionPacket positionPacket,
        ref ExtraPositionData extra,
        ref int extraLength)
    {
        if (!player.TryGetExtraData(_pdKey, out PlayerRate? from)
            || !toPlayer.TryGetExtraData(_pdKey, out PlayerRate? to))
        {
            return false;
        }

        (int Distance, int Id)? cutoff;
        lock (from)
        {
            if (!from.Fast || from.Due)
                return false;
            cutoff = from.Cutoff;
        }

        RateRecipient recipient;
        lock (to)
        {
            recipient = Recipient(player, toPlayer, to, positionPacket.X, positionPacket.Y);
        }

        // Only a recipient the cap counts can be over it; the rule exempts the rest.
        if (cutoff is not null && PositionRateRules.Capped(recipient))
            recipient = recipient with { OverCap = PositionRateRules.OverCap(recipient.Distance, toPlayer.Id, cutoff) };

        return !PositionRateRules.KeepNotDue(recipient) && ViewCapModule.Drop(ref positionPacket);
    }

    #endregion

    private sealed class ArenaRate
    {
        public bool Loaded;
        public ushort ClassicInterval = PositionRateRules.DefaultClassicInterval;
    }

    private sealed class PlayerRate
    {
        // As a recipient.
        public Player? Speccing;
        public bool EnteredGame;

        // As a sender.
        public bool Fast;
        public bool Due = true;

        /// <summary>The cap's cutoff for the current packet, or null when it keeps everyone.</summary>
        public (int Distance, int Id)? Cutoff;
        private PositionThinner _thinner;
        private ServerTick _lastTime;
        private PlayerPositionStatus _lastStatus;
        private bool _seen;

        public void Observe(ServerTick time, PlayerPositionStatus status, WeaponCodes weapon, bool fake, ushort interval)
        {
            bool newer = !_seen || time > _lastTime || fake;
            bool safeZoneTransition = false;
            if (newer)
            {
                safeZoneTransition = _seen && ((status ^ _lastStatus) & PlayerPositionStatus.Safezone) != 0;
                _lastTime = time;
                _lastStatus = status;
                _seen = true;
            }

            bool always = PositionRateRules.Always(weapon, (status & PlayerPositionStatus.Flash) != 0, safeZoneTransition);
            Due = newer || always ? _thinner.Due(time, interval, always) : true;
        }

        public void ResetSender()
        {
            _thinner.Reset();
            _seen = false;
            Due = true;
            Cutoff = null;
        }
    }
}
