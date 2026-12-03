using System.Text;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.AntiCheat;

/// <summary>
/// Per-packet plausibility checks with a per-player trust score: the physics-free checks of
/// oss-server's <c>anticheat</c> module, with its setting names, defaults and weights. An open
/// client makes the exe checksum worthless, so the server has to notice what a modified client
/// does.
/// </summary>
/// <remarks>
/// <para>
/// <b>Off by default, and cautious when on.</b> <c>[AntiCheat] Enabled = 1</c> runs the checks
/// and logs what they find; nothing happens to players unless <c>Action</c> is raised. Each
/// check counts at most once per <c>Cooldown</c> seconds, and trust recovers by
/// <c>RecoverPerMinute</c>.
/// </para>
/// <list type="bullet">
/// <item><b>clock</b>: position timestamps may run at most <c>ClockDrift</c> percent faster
/// than the server's clock over each <c>ClockWindow</c> seconds; it counts once
/// <c>ClockWindows</c> windows in a row drift. A timestamp that went backwards starts a new
/// window.</item>
/// <item><b>fire rate</b>: consecutive bullets, bombs or mines, on the client's own timestamps,
/// may not come faster than <c>BulletFireDelay</c>/<c>MultiFireDelay</c>,
/// <c>BombFireDelay</c> or <c>LandmineFireDelay</c>, less <c>FireDelaySlack</c>. A duplicated
/// packet is ignored. Bombs and mines are left to SubspaceServer when its own fast-bombing
/// check (<c>Misc:CheckFastBombing</c>) is on in the arena.</item>
/// <item><b>weapon level</b>: guns or bombs above <c>MaxGuns</c>/<c>MaxBombs</c>, with one more
/// for flag carriers and, with <c>Soccer:UseFlagger</c>, ball carriers.</item>
/// <item><b>flood</b>: more than <c>MaxPositionsPerSecond</c> position packets a second.</item>
/// <item><b>items</b>: repels, bursts, decoys, thors and bricks used when the ship can't hold
/// one. The bound is what the ship spawns with (each item's maximum when
/// <c>InitialBounty</c> hands out random prizes), plus greens and kill greens, plus a
/// teammate's shared green under <c>PrizeShareLimit</c>, less the uses seen. A multiprize makes
/// every item unknown again. Prizes given with <see cref="IGame.GivePrize"/> (<c>?prize</c>,
/// other modules) are not visible to the plugin: call <see cref="IAntiCheat.PrizeGiven"/>.</item>
/// </list>
/// <para>
/// SubspaceServer raises its position callback only for players in a ship, after it checked the
/// packet's checksum, so the clock and flood checks see ships, not spectators. Bots (fake
/// players) and players with <c>bypasssecurity</c> are exempt.
/// </para>
/// <para>
/// <b>Actions.</b> With <c>Action = 1</c> a player whose trust falls below <c>SpecTrust</c>
/// is moved to spectator mode and can't take a ship until trust is back above it; with
/// <c>Action = 2</c> a player below <c>KickTrust</c> is also kicked. The player is told why,
/// and staff get a moderator message. <c>?trust</c> shows a player's trust and recent findings;
/// <c>?trust -r</c> resets them.
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace anticheat: per-packet plausibility checks (clock, fire rate, weapon level,
    flood, items) with a trust score. Off by default; log-only unless [AntiCheat] Action is set.
    """)]
public sealed class AntiCheatModule(
    IComponentBroker broker,
    ILogManager logManager,
    IConfigManager configManager,
    IPlayerData playerData,
    IArenaManager arenaManager,
    IMainloopTimer mainloopTimer,
    IClientSettings clientSettings,
    INetwork network,
    IGame game,
    IChat chat,
    ICommandManager commandManager,
    ICapabilityManager capabilityManager) : IModule, IAntiCheat, IFreqManagerEnforcerAdvisor
{
    /// <summary>What lets a player off every check.</summary>
    public const string CapExempt = "bypasssecurity";

    private const string Name = nameof(AntiCheatModule);
    private const string CommandName = "trust";

    private static readonly string[] ShipNames =
        ["Warbird", "Javelin", "Spider", "Leviathan", "Terrier", "Weasel", "Lancaster", "Shark"];

    private readonly IComponentBroker _broker = broker;
    private readonly ILogManager _log = logManager;
    private readonly IConfigManager _config = configManager;
    private readonly IPlayerData _playerData = playerData;
    private readonly IArenaManager _arenas = arenaManager;
    private readonly IMainloopTimer _timer = mainloopTimer;
    private readonly IClientSettings _clientSettings = clientSettings;
    private readonly INetwork _network = network;
    private readonly IGame _game = game;
    private readonly IChat _chat = chat;
    private readonly ICommandManager _commands = commandManager;
    private readonly ICapabilityManager _caps = capabilityManager;

    private PlayerDataKey<AcPlayer> _pdKey;
    private ArenaDataKey<ArenaAc> _adKey;
    private InterfaceRegistrationToken<IAntiCheat>? _ifaceToken;
    private AdvisorRegistrationToken<IFreqManagerEnforcerAdvisor>? _advisorToken;

    bool IModule.Load(IComponentBroker broker)
    {
        _pdKey = _playerData.AllocatePlayerData<AcPlayer>();
        _adKey = _arenas.AllocateArenaData<ArenaAc>();
        ArenaActionCallback.Register(broker, Callback_ArenaAction);
        PlayerActionCallback.Register(broker, Callback_PlayerAction);
        PlayerPositionPacketCallback.Register(broker, Callback_Position);
        ShipFreqChangeCallback.Register(broker, Callback_ShipFreqChange);
        SpawnCallback.Register(broker, Callback_Spawn);
        KillCallback.Register(broker, Callback_Kill);
        GreenCallback.Register(broker, Callback_Green);
        _network.AddPacket(C2SPacketType.Brick, Packet_Brick);
        _commands.AddCommand(CommandName, Command_Trust, null, """
            Targets: player or none
            Args: [-r]
            Shows a player's anti-cheat trust and recent findings; -r resets them.
            """);
        _timer.SetTimer(Timer_Recover, 1000, 1000, this);
        _advisorToken = broker.RegisterAdvisor<IFreqManagerEnforcerAdvisor>(this);
        _ifaceToken = broker.RegisterInterface<IAntiCheat>(this);
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        if (broker.UnregisterInterface(ref _ifaceToken) != 0)
            return false;
        broker.UnregisterAdvisor(ref _advisorToken);
        _timer.ClearTimer(Timer_Recover, this);
        _commands.RemoveCommand(CommandName, Command_Trust, null);
        _network.RemovePacket(C2SPacketType.Brick, Packet_Brick);
        GreenCallback.Unregister(broker, Callback_Green);
        KillCallback.Unregister(broker, Callback_Kill);
        SpawnCallback.Unregister(broker, Callback_Spawn);
        ShipFreqChangeCallback.Unregister(broker, Callback_ShipFreqChange);
        PlayerPositionPacketCallback.Unregister(broker, Callback_Position);
        PlayerActionCallback.Unregister(broker, Callback_PlayerAction);
        ArenaActionCallback.Unregister(broker, Callback_ArenaAction);
        _arenas.FreeArenaData(ref _adKey);
        _playerData.FreePlayerData(ref _pdKey);
        return true;
    }

    // ---- IAntiCheat ----

    int IAntiCheat.Trust(Player player)
    {
        if (!player.TryGetExtraData(_pdKey, out AcPlayer? st))
            return AcConfig.FullTrust;
        lock (st)
            return st.Trust;
    }

    void IAntiCheat.PrizeGiven(Player player, Prize prize, short count)
    {
        if (!player.TryGetExtraData(_pdKey, out AcPlayer? st))
            return;
        lock (st)
        {
            EnsureLimits(player, st);
            for (int i = 0; i < Math.Abs((int)count); i++)
                st.PrizeTaken(count < 0 ? -(int)prize : (int)prize);
        }
    }

    // ---- keeping a benched player out of ships ----

    ShipMask IFreqManagerEnforcerAdvisor.GetAllowableShips(Player player, ShipType ship, short freq, StringBuilder? errorMessage)
    {
        if (!player.TryGetExtraData(_pdKey, out AcPlayer? st))
            return ShipMask.All;
        lock (st)
        {
            if (!st.Benched)
                return ShipMask.All;
        }
        errorMessage?.Append("The anti-cheat checks keep you in spectator mode until your trust recovers.");
        return ShipMask.None;
    }

    // ---- callbacks ----

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        if (action is ArenaAction.Create or ArenaAction.ConfChanged
            && arena.Cfg is ConfigHandle ch
            && arena.TryGetExtraData(_adKey, out ArenaAc? ad))
        {
            ad.Config = AcConfig.Load((key, def) => _config.GetInt(ch, "AntiCheat", key, def));
            string? fast = _config.GetStr(ch, "Misc", "CheckFastBombing");
            FastBombing? native = NativeChecks.ParseCheckFastBombing(fast);
            if (native is null)
                _log.LogA(LogLevel.Warn, Name, arena, $"Misc:CheckFastBombing = '{fast}' is not a value the server understands; it treats it as off, so this module checks bombs and mines.");
            ad.NativeBombCheck = (native ?? FastBombing.None) != FastBombing.None;
            ad.PrivateGreens = [.. new[] { (Prize.Thor, "Thor"), (Prize.Burst, "Burst"), (Prize.Brick, "Brick") }
                .Where(p => _config.GetInt(ch, "Prize", $"DontShare{p.Item2}", 0) != 0)
                .Select(p => p.Item1)];
            if (ad.Config.Enabled)
                _log.LogA(LogLevel.Info, Name, arena, $"Anti-cheat on (Action {ad.Config.Action}).");
        }
    }

    private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
    {
        if (action == PlayerAction.EnterArena && player.TryGetExtraData(_pdKey, out AcPlayer? st))
        {
            lock (st)
                st.EnteredArena();
        }
    }

    private void Callback_ShipFreqChange(Player player, ShipType newShip, ShipType oldShip, short newFreq, short oldFreq)
    {
        if (newShip != oldShip && player.TryGetExtraData(_pdKey, out AcPlayer? st))
        {
            lock (st)
                st.ShipChanged();
        }
    }

    private void Callback_Spawn(Player player, SpawnCallback.SpawnReason reason)
    {
        if ((reason & (SpawnCallback.SpawnReason.AfterDeath | SpawnCallback.SpawnReason.ShipReset)) != 0
            && player.TryGetExtraData(_pdKey, out AcPlayer? st))
        {
            lock (st)
                st.Respawned();
        }
    }

    private void Callback_Kill(Arena arena, Player killer, Player killed, short bounty, short flagCount, short points, Prize green)
    {
        // the killer's client applies the kill green to its own ship
        if (green != 0 && killer.TryGetExtraData(_pdKey, out AcPlayer? st))
        {
            lock (st)
            {
                EnsureLimits(killer, st);
                st.PrizeTaken((int)green);
            }
        }
    }

    private void Callback_Green(Player player, int x, int y, Prize prize)
    {
        if (player.TryGetExtraData(_pdKey, out AcPlayer? st))
        {
            lock (st)
            {
                EnsureLimits(player, st);
                st.PrizeTaken((int)prize);
            }
        }
        ShareGreen(player, prize);
    }

    /// <summary>
    /// <c>PrizeShareLimit</c>: every prize but Warp a player takes is handed by their teammates'
    /// own clients to each teammate's ship whose bounty is under its limit, so their bounds move
    /// too. A green the server kept private (<c>Prize:DontShareThor</c> and friends) reaches no
    /// other client. As in oss-server, the bounty used is the last one reported, and a dead
    /// teammate's bound still rises: both can only hide a cheat, never invent one.
    /// </summary>
    private void ShareGreen(Player taker, Prize prize)
    {
        if (taker.Arena is not Arena arena || Math.Abs((int)prize) == (int)Prize.Warp)
            return;
        if (arena.TryGetExtraData(_adKey, out ArenaAc? ad) && ad.PrivateGreens.Contains((Prize)Math.Abs((int)prize)))
            return;

        var mates = new List<Player>();
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p != taker && p.Arena == arena && p.Freq == taker.Freq && p.Ship != ShipType.Spec)
                    mates.Add(p);
            }
        }
        finally
        {
            _playerData.Unlock();
        }

        foreach (Player m in mates)
        {
            if (!m.TryGetExtraData(_pdKey, out AcPlayer? st))
                continue;
            lock (st)
            {
                if (EnsureLimits(m, st) is ShipLimits lim && m.Position.Bounty < lim.PrizeShareLimit)
                    st.PrizeTaken((int)prize);
            }
        }
    }

    private void Callback_Position(Player player, ref readonly C2S_PositionPacket pos, ref readonly ExtraPositionData extra, bool hasExtra)
    {
        if (player.Arena is not Arena arena || !arena.TryGetExtraData(_adKey, out ArenaAc? ad) || !ad.Config.Enabled)
            return;
        if (Exempt(player) || !player.TryGetExtraData(_pdKey, out AcPlayer? st))
            return;

        AcConfig cfg = ad.Config;
        ServerTick now = ServerTick.Now;
        var found = new List<Finding>();
        lock (st)
        {
            if (st.Position(cfg, now) is Finding flood)
                found.Add(flood);
            if (st.ClockFinding(cfg, now, pos.Time) is Finding clock)
                found.Add(clock);

            if (player.Ship != ShipType.Spec && EnsureLimits(player, st) is ShipLimits lim)
            {
                WeaponData w = pos.Weapon;
                Item? item = w.Type switch
                {
                    WeaponCodes.Repel => Item.Repel,
                    WeaponCodes.Burst => Item.Burst,
                    WeaponCodes.Decoy => Item.Decoy,
                    WeaponCodes.Thor => Item.Thor,
                    _ => null,
                };
                if (item is Item it && st.UseItem(it) is Finding used)
                    found.Add(used);

                bool flagger = player.Packet.FlagsCarried > 0 || (lim.UseFlagger && CarriesBall(player, arena));
                found.AddRange(st.Weapon(cfg, w.Type, w.Level, w.Alternate, pos.Time, flagger, ad.NativeBombCheck));
            }
        }

        foreach (Finding f in found)
            Found(player, arena, cfg, st, f);
    }

    private void Packet_Brick(Player player, ReadOnlySpan<byte> data, NetReceiveFlags flags)
    {
        if (player.Status != PlayerState.Playing || player.Ship == ShipType.Spec)
            return;
        if (player.Arena is not Arena arena || !arena.TryGetExtraData(_adKey, out ArenaAc? ad) || !ad.Config.Enabled)
            return;
        if (Exempt(player) || !player.TryGetExtraData(_pdKey, out AcPlayer? st))
            return;

        Finding? f;
        lock (st)
        {
            if (EnsureLimits(player, st) is null)
                return;
            f = st.UseItem(Item.Brick);
        }
        if (f is Finding finding)
            Found(player, arena, ad.Config, st, finding);
    }

    private bool Timer_Recover()
    {
        var back = new List<Player>();
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p.Arena is not Arena arena || !arena.TryGetExtraData(_adKey, out ArenaAc? ad))
                    continue;
                if (!p.TryGetExtraData(_pdKey, out AcPlayer? st))
                    continue;
                lock (st)
                {
                    if (st.Recover(ad.Config))
                        back.Add(p);
                }
            }
        }
        finally
        {
            _playerData.Unlock();
        }
        foreach (Player p in back)
            _log.LogP(LogLevel.Info, Name, p, "Trust recovered; may play again.");
        return true;
    }

    private void Command_Trust(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target)
    {
        Player t = target.TryGetPlayerTarget(out Player? tp) ? tp : player;
        if (!t.TryGetExtraData(_pdKey, out AcPlayer? st))
            return;

        if (parameters.Trim().SequenceEqual("-r"))
        {
            lock (st)
                st.Reset();
            _log.LogP(LogLevel.Info, Name, t, $"Trust reset by {player.Name}.");
            _chat.SendMessage(player, $"{t.Name}: trust reset to {AcConfig.FullTrust}");
            return;
        }

        ServerTick now = ServerTick.Now;
        int trust;
        bool benched;
        List<(ServerTick At, Check Check, string Detail)> recent;
        lock (st)
        {
            trust = st.Trust;
            benched = st.Benched;
            recent = [.. st.Recent];
        }
        _chat.SendMessage(player, $"{t.Name}: trust {trust}{(benched ? " (kept in spec)" : "")}");
        for (int i = recent.Count - 1; i >= Math.Max(recent.Count - 5, 0); i--)
            _chat.SendMessage(player, $"  {(now - recent[i].At) / 100}s ago: {recent[i].Check.Name()}: {recent[i].Detail}");
    }

    // ---- findings and actions ----

    /// <summary>Counts a finding (cooldown, trust), logs it and acts on it as the arena says.</summary>
    private void Found(Player player, Arena arena, AcConfig cfg, AcPlayer st, Finding f)
    {
        ServerTick now = ServerTick.Now;
        int trust;
        bool spec;
        lock (st)
        {
            if (!st.Count(cfg, f, now))
                return;
            trust = st.Trust;
            spec = cfg.Action >= 1 && trust < cfg.SpecTrust;
            if (spec)
                st.Benched = true;
        }

        _log.LogP(LogLevel.Warn, Name, player, $"{f.Check.Name()} (trust {trust}): {f.Detail}");

        if (spec && player.Ship != ShipType.Spec)
        {
            _game.SetShipAndFreq(player, ShipType.Spec, arena.SpecFreq);
            _chat.SendMessage(player, f.Check.PlayerReason(f.Detail));
            string outFor = cfg.SecondsUntil(trust, cfg.SpecTrust) is int s ? $"for about {s}s" : "until staff clear it";
            _log.LogP(LogLevel.Warn, Name, player, $"Specced (trust {trust}).");
            _chat.SendModMessage($"[anticheat] {player.Name} specced, out {outFor} (trust {trust}; {f.Check.Name()}: {f.Detail}). ?trust -r on them clears it.");
        }

        if (cfg.Action >= 2 && trust < cfg.KickTrust)
        {
            _log.LogP(LogLevel.Warn, Name, player, $"Kicked (trust {trust}).");
            _chat.SendModMessage($"[anticheat] {player.Name} kicked (trust {trust}; {f.Check.Name()}: {f.Detail})");
            _playerData.KickPlayer(player);
        }
    }

    // ---- helpers ----

    private bool Exempt(Player player) =>
        player.Type is not (ClientType.VIE or ClientType.Continuum)
        || _caps.HasCapability(player, CapExempt);

    /// <summary>The player's ship limits, read when the ship changed. Call with the state locked.</summary>
    private ShipLimits? EnsureLimits(Player player, AcPlayer st)
    {
        if (st.Limits is ShipLimits cached)
            return cached;
        if (player.Ship == ShipType.Spec || (int)player.Ship >= ShipNames.Length)
            return null;
        string section = ShipNames[(int)player.Ship];
        try
        {
            ShipLimits lim = ShipLimits.Read(
                key => Setting(player, section, key),
                sk => Setting(player, sk[..sk.IndexOf(':')], sk[(sk.IndexOf(':') + 1)..]));
            st.SetLimits(lim);
            return lim;
        }
        catch (KeyNotFoundException ex)
        {
            // without the ship's settings no check can judge it fairly
            _log.LogP(LogLevel.Warn, Name, player, $"No client setting {ex.Message}; ship not checked.");
            return null;
        }
    }

    private int Setting(Player player, string section, string key) =>
        _clientSettings.TryGetSettingsIdentifier(section, key, out ClientSettingIdentifier id)
            ? _clientSettings.GetSetting(player, id)
            : throw new KeyNotFoundException($"{section}:{key}");

    private bool CarriesBall(Player player, Arena arena)
    {
        IBalls? balls = _broker.GetInterface<IBalls>();
        if (balls is null)
            return false;
        try
        {
            if (!balls.TryGetBallSettings(arena, out BallSettings settings))
                return false;
            for (int id = 0; id < settings.BallCount; id++)
            {
                if (balls.TryGetBallData(arena, id, out BallData b) && b.State == BallState.Carried && b.Carrier == player)
                    return true;
            }
            return false;
        }
        finally
        {
            _broker.ReleaseInterface(ref balls);
        }
    }

    private sealed class ArenaAc
    {
        public AcConfig Config = new();
        public bool NativeBombCheck;
        public Prize[] PrivateGreens = [];
    }
}
