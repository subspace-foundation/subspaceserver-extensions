using System.Text;
using OpenSubSpace.Lua;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin.Lua;

/// <summary>
/// Server module scripts (spec page <c>lua-server-api</c>, 0.2.0 draft) in SubspaceServer:
/// each arena runs the modules its configuration lists, each in its own Lua sandbox.
/// </summary>
/// <remarks>
/// <code>
/// ; arena.conf
/// [ Lua ]
/// Modules = greeting:example.greeting other
/// ; global.conf (optional)
/// [ Lua ]
/// Directory = lua
/// StoreDirectory = data/lua
/// </code>
/// <c>name:pack</c> ties a module to a pack (its <c>server.send</c> and <c>ext.data</c>);
/// a bare <c>name</c> has none. A module's files are <c>&lt;Directory&gt;/&lt;name&gt;/main.lua</c>
/// and, for <c>require</c>, <c>&lt;Directory&gt;/&lt;name&gt;/scripts/…</c>. Its saved data is
/// <c>&lt;StoreDirectory&gt;/&lt;arena&gt;/&lt;name&gt;.json</c>.
/// <para>
/// Modules start with their arena and stop with it. When the arena's configuration changes,
/// every module reloads from disk (a failed reload keeps the running version), new names
/// start and removed ones stop. Players entering and leaving the arena are
/// <c>player.enter</c>/<c>player.leave</c>; a pack's DATA is <c>ext.data</c>; kills are
/// <c>player.kill</c> and public, team and freq chat is <c>chat.message</c>; ship and freq
/// changes are asked through <see cref="IFreqManagerEnforcerAdvisor"/>. Load it after
/// <see cref="ExtensionModule"/>.
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace Lua server modules: sandboxed scripts per arena (lua-server-api).
    Needs the extension module.
    """)]
public sealed class LuaModule(
    IExtensions extensions,
    ILogManager logManager,
    IConfigManager configManager,
    IArenaManager arenaManager,
    IPlayerData playerData,
    IChat chat,
    IMainloopTimer mainloopTimer) : IModule
{
    private const string Name = nameof(LuaModule);
    private const int TickMs = 10;

    private readonly IExtensions _ext = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly ILogManager _log = logManager ?? throw new ArgumentNullException(nameof(logManager));
    private readonly IConfigManager _config = configManager ?? throw new ArgumentNullException(nameof(configManager));
    private readonly IArenaManager _arenaManager = arenaManager ?? throw new ArgumentNullException(nameof(arenaManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
    private readonly IChat _chat = chat ?? throw new ArgumentNullException(nameof(chat));
    private readonly IMainloopTimer _timer = mainloopTimer ?? throw new ArgumentNullException(nameof(mainloopTimer));

    // pack id -> (handler, number of modules using it); changed on the main loop only.
    private readonly Dictionary<string, (ExtensionDataHandler Handler, int Users)> _packHandlers = new(StringComparer.Ordinal);
    private ArenaDataKey<ArenaLua> _adKey;

    bool IModule.Load(IComponentBroker broker)
    {
        _adKey = _arenaManager.AllocateArenaData<ArenaLua>();
        ArenaActionCallback.Register(broker, Callback_ArenaAction);
        PlayerActionCallback.Register(broker, Callback_PlayerAction);
        KillCallback.Register(broker, Callback_Kill);
        ChatMessageCallback.Register(broker, Callback_ChatMessage);
        _log.LogM(LogLevel.Info, Name, "Lua server modules loaded.");
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        ChatMessageCallback.Unregister(broker, Callback_ChatMessage);
        KillCallback.Unregister(broker, Callback_Kill);
        PlayerActionCallback.Unregister(broker, Callback_PlayerAction);
        ArenaActionCallback.Unregister(broker, Callback_ArenaAction);

        _arenaManager.Lock();
        try
        {
            foreach (Arena arena in _arenaManager.Arenas)
                StopArena(arena);
        }
        finally
        {
            _arenaManager.Unlock();
        }
        _arenaManager.FreeArenaData(ref _adKey);
        return true;
    }

    // ---- arenas ----

    private void Callback_ArenaAction(Arena arena, ArenaAction action)
    {
        switch (action)
        {
            case ArenaAction.Create:
            case ArenaAction.ConfChanged:
                Reconcile(arena);
                break;
            case ArenaAction.Destroy:
                StopArena(arena);
                break;
        }
    }

    /// <summary>Brings the arena's running modules in line with its configuration.</summary>
    private void Reconcile(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaLua? al) || arena.Cfg is not ConfigHandle cfg)
            return;

        Dictionary<string, string?> wanted = ParseModules(_config.GetStr(cfg, "Lua", "Modules"));
        string dir = _config.GetStr(_config.Global, "Lua", "Directory") is { Length: > 0 } d ? d : "lua";
        string storeDir = _config.GetStr(_config.Global, "Lua", "StoreDirectory") is { Length: > 0 } s ? s : Path.Combine("data", "lua");

        bool startTimer = false, stopTimer = false;
        lock (al)
        {
            // Stop modules no longer listed, or whose pack changed.
            foreach (LuaModuleHost host in al.Hosts.ToList())
            {
                if (!wanted.TryGetValue(host.Name, out string? pack) || pack != host.PackId)
                {
                    StopHost(arena, al, host);
                    _log.LogA(LogLevel.Info, Name, arena, $"{host.Name}: stopped");
                }
                else
                {
                    host.Reload();
                }
            }

            foreach ((string name, string? pack) in wanted)
            {
                if (al.Hosts.Any(h => h.Name == name))
                    continue;
                var zone = new ArenaZone(this, arena, al);
                var store = new FileModuleStore(Path.Combine(storeDir, arena.Name, $"{name}.json"), m => zone.Log(true, $"{name}: {m}"));
                var host = new LuaModuleHost(name, pack, Path.Combine(dir, name), zone, store);
                al.Hosts.Add(host);
                if (pack is not null)
                    AddPackUser(pack);
                if (host.Start())
                    _log.LogA(LogLevel.Info, Name, arena, $"{name}: started{(pack is null ? "" : $" (pack {pack})")}");
                foreach (ModulePlayer p in al.PlayerSnapshot())
                    host.PlayerEnter(p);
            }

            if (al.Hosts.Count > 0 && al.AdvisorToken is null)
            {
                al.AdvisorToken = arena.RegisterAdvisor<IFreqManagerEnforcerAdvisor>(new RequestAdvisor(al));
                startTimer = true;
            }
            else if (al.Hosts.Count == 0 && al.AdvisorToken is not null)
            {
                arena.UnregisterAdvisor(ref al.AdvisorToken);
                stopTimer = true;
            }
        }

        // Outside the arena lock: ClearTimer waits for a tick in progress, which takes it.
        if (startTimer)
            _timer.SetTimer(Timer_Tick, TickMs, TickMs, al, arena);
        if (stopTimer)
            _timer.ClearTimer<ArenaLua>(Timer_Tick, arena);
    }

    private void StopArena(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaLua? al))
            return;
        // Outside the arena lock: ClearTimer waits for a tick in progress, which takes it.
        _timer.ClearTimer<ArenaLua>(Timer_Tick, arena);
        lock (al)
        {
            foreach (LuaModuleHost host in al.Hosts.ToList())
                StopHost(arena, al, host);
            if (al.AdvisorToken is not null)
                arena.UnregisterAdvisor(ref al.AdvisorToken);
            lock (al.PlayersLock)
                al.Players.Clear();
        }
    }

    private void StopHost(Arena arena, ArenaLua al, LuaModuleHost host)
    {
        host.Stop();
        al.Hosts.Remove(host);
        if (host.PackId is string pack)
            RemovePackUser(pack);
    }

    /// <summary><c>name[:pack]</c> entries, separated by spaces or commas. Bad names are skipped.</summary>
    public static Dictionary<string, string?> ParseModules(string? setting)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string entry in (setting ?? "").Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = entry.IndexOf(':');
            string name = colon < 0 ? entry : entry[..colon];
            string? pack = colon < 0 ? null : entry[(colon + 1)..];
            if (IsSafeName(name) && (pack is null || pack.Length > 0))
                result.TryAdd(name, pack);
        }
        return result;
    }

    private static bool IsSafeName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private bool Timer_Tick(ArenaLua al)
    {
        LuaModuleHost[] hosts;
        lock (al)
            hosts = [.. al.Hosts];
        foreach (LuaModuleHost host in hosts)
            host.Tick();
        return true;
    }

    // ---- players ----

    private void Callback_PlayerAction(Player player, PlayerAction action, Arena? arena)
    {
        if (arena is null || !arena.TryGetExtraData(_adKey, out ArenaLua? al))
            return;

        if (action is not (PlayerAction.EnterArena or PlayerAction.LeaveArena))
            return;
        lock (al.PlayersLock)
        {
            if (action == PlayerAction.EnterArena)
                al.Players.Add(player);
            else
                al.Players.Remove(player);
        }
        LuaModuleHost[] hosts;
        lock (al)
            hosts = [.. al.Hosts];

        ModulePlayer mp = ModulePlayerOf(player);
        foreach (LuaModuleHost host in hosts)
        {
            if (action == PlayerAction.EnterArena)
                host.PlayerEnter(mp);
            else
                host.PlayerLeave(mp);
        }
    }

    // ---- game events ----

    private void Callback_Kill(Arena arena, Player killer, Player killed, short bounty, short flagCount, short points, Prize green)
    {
        LuaModuleHost[] hosts = HostsOf(arena);
        if (hosts.Length == 0)
            return;
        ModulePlayer k = ModulePlayerOf(killer), d = ModulePlayerOf(killed);
        foreach (LuaModuleHost host in hosts)
            host.Kill(k, d, bounty, flagCount);
    }

    // SubspaceServer fires this after it has accepted and sent a message; commands and
    // messages it drops (a muted player) never reach it.
    private void Callback_ChatMessage(Arena? arena, Player? player, ChatMessageType type, ChatSound sound, Player? toPlayer, short freq, ReadOnlySpan<char> message)
    {
        if (arena is null || player is null || player.Arena != arena || ChatKind(type) is not string kind)
            return;
        LuaModuleHost[] hosts = HostsOf(arena);
        if (hosts.Length == 0)
            return;
        ModulePlayer from = ModulePlayerOf(player);
        string text = message.ToString();
        int? f = kind == "public" ? null : freq;
        foreach (LuaModuleHost host in hosts)
            host.Chat(kind, from, text, f);
    }

    /// <summary>
    /// The <c>chat.message</c> kind of a SubspaceServer message type, or <c>null</c> for one a
    /// module never sees: private, remote, arena (the zone's own), channel, moderator,
    /// command and sysop messages.
    /// </summary>
    public static string? ChatKind(ChatMessageType type) => type switch
    {
        ChatMessageType.Pub or ChatMessageType.PubMacro => "public",
        ChatMessageType.Freq => "team",
        ChatMessageType.EnemyFreq => "freq",
        _ => null,
    };

    private LuaModuleHost[] HostsOf(Arena arena)
    {
        if (!arena.TryGetExtraData(_adKey, out ArenaLua? al))
            return [];
        lock (al)
            return [.. al.Hosts];
    }

    private static ModulePlayer ModulePlayerOf(Player p) => new(p.Id, p.Name ?? "", (int)p.Ship, p.Freq);

    // ---- pack DATA ----

    private void AddPackUser(string pack)
    {
        lock (_packHandlers)
        {
            if (_packHandlers.TryGetValue(pack, out var entry))
            {
                _packHandlers[pack] = (entry.Handler, entry.Users + 1);
                return;
            }
            ExtensionDataHandler handler = (player, payload) => Data(pack, player, payload);
            _packHandlers[pack] = (handler, 1);
            _ext.AddDataHandler(pack, handler);
        }
    }

    private void RemovePackUser(string pack)
    {
        lock (_packHandlers)
        {
            if (!_packHandlers.TryGetValue(pack, out var entry))
                return;
            if (entry.Users > 1)
            {
                _packHandlers[pack] = (entry.Handler, entry.Users - 1);
                return;
            }
            _packHandlers.Remove(pack);
            _ext.RemoveDataHandler(pack, entry.Handler);
        }
    }

    private void Data(string pack, Player player, ReadOnlySpan<byte> payload)
    {
        if (player.Arena is not Arena arena || !arena.TryGetExtraData(_adKey, out ArenaLua? al))
            return;
        LuaModuleHost[] hosts;
        lock (al)
            hosts = [.. al.Hosts.Where(h => h.PackId == pack)];
        if (hosts.Length == 0)
            return;
        byte[] bytes = payload.ToArray();
        ModulePlayer mp = ModulePlayerOf(player);
        foreach (LuaModuleHost host in hosts)
            host.Data(mp, bytes);
    }

    // ---- types ----

    /// <remarks>
    /// Lock order: <c>ArenaLua</c> (the host list), then a host's own lock, then
    /// <see cref="PlayersLock"/>. The main-loop timer is set and cleared with none held,
    /// since clearing it waits for a tick in progress. Scripts reach only <see cref="PlayersLock"/> (through
    /// <c>server.players()</c>), which is a leaf: nothing is called while it is held.
    /// </remarks>
    private sealed class ArenaLua
    {
        public readonly List<LuaModuleHost> Hosts = [];
        public readonly object PlayersLock = new();
        public readonly HashSet<Player> Players = [];

        public ModulePlayer[] PlayerSnapshot()
        {
            lock (PlayersLock)
                return [.. Players.Select(ModulePlayerOf)];
        }
        public AdvisorRegistrationToken<IFreqManagerEnforcerAdvisor>? AdvisorToken;
    }

    /// <summary>The module API's view of one arena.</summary>
    private sealed class ArenaZone(LuaModule owner, Arena arena, ArenaLua al) : IModuleZone
    {
        public IReadOnlyList<ModulePlayer> Players()
        {
            return al.PlayerSnapshot();
        }

        public bool Send(int pid, string packId, byte[] payload)
        {
            Player? p = owner._playerData.PidToPlayer(pid);
            return p is not null && p.Arena == arena && owner._ext.SendData(p, packId, payload);
        }

        public void Message(int pid, string text)
        {
            if (owner._playerData.PidToPlayer(pid) is Player p && p.Arena == arena)
                owner._chat.SendMessage(p, text);
        }

        public void ArenaMessage(string text) => owner._chat.SendArenaMessage(arena, text);

        public void Log(bool warning, string message) =>
            owner._log.LogA(warning ? LogLevel.Warn : LogLevel.Info, Name, arena, message);
    }

    /// <summary>Asks the arena's modules about ship and freq changes. Requests fail open.</summary>
    private sealed class RequestAdvisor(ArenaLua al) : IFreqManagerEnforcerAdvisor
    {
        public ShipMask GetAllowableShips(Player player, ShipType ship, short freq, StringBuilder? errorMessage)
        {
            if (ship == ShipType.Spec || ship == player.Ship)
                return ShipMask.All;
            foreach (LuaModuleHost host in Hosts())
            {
                if (!host.AskShip(ModulePlayerOf(player), (int)ship))
                {
                    errorMessage?.Append("That ship is not allowed here.");
                    return ShipMask.All & ~ship.GetShipMask();
                }
            }
            return ShipMask.All;
        }

        public bool CanChangeToFreq(Player player, short newFreq, StringBuilder? errorMessage)
        {
            if (newFreq == player.Freq)
                return true;
            foreach (LuaModuleHost host in Hosts())
            {
                if (!host.AskFreq(ModulePlayerOf(player), newFreq))
                {
                    errorMessage?.Append("That team is not allowed here.");
                    return false;
                }
            }
            return true;
        }

        private LuaModuleHost[] Hosts()
        {
            lock (al)
                return [.. al.Hosts];
        }
    }
}
