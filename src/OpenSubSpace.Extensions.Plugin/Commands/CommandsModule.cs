using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin.Commands;

/// <summary>
/// Command discovery (spec page <c>commands</c> 0.1.0): answers <c>CMD_LIST_REQ</c> from a
/// client granted <c>commands</c> with the commands its player may use now, built from the
/// server's registered commands and their <c>[CommandHelp]</c>, and sends
/// <c>CMD_LIST_CHANGED</c> when that list changes.
/// </summary>
/// <remarks>
/// <para>
/// A command is listed when the player has <c>cmd_&lt;name&gt;</c> (typed in public chat) or
/// <c>privcmd_&lt;name&gt;</c> (sent to a player or a team), the capabilities the command
/// manager checks when it is typed, and its <c>targets</c> hold only those ways.
/// <c>summary</c> is the description's first line, <c>help</c> the whole description, and
/// <c>category</c> the module (the handler's class).
/// </para>
/// <para>
/// Each player who has asked for the list is checked once a second: when their arena, their
/// group or the registered commands changed, the list is built again, and if it differs its
/// revision goes up and <c>CMD_LIST_CHANGED</c> is sent. So the client hears of a change
/// within about a second, and at most once a second.
/// </para>
/// <para>
/// The extension module grants <c>commands</c> only while this module is loaded, and only
/// if <c>Extensions:Commands</c> is not 0 and the server's command table can be read
/// (<see cref="CommandRegistry"/>).
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace command discovery: lists the commands a player may use to clients granted
    'commands'. See https://github.com/subspace-foundation/subspaceserver-extensions
    """)]
public sealed class CommandsModule(
    IExtensions extensions,
    ICommandManager commandManager,
    ICapabilityManager capabilityManager,
    IPlayerData playerData,
    ILogManager logManager,
    IMainloopTimer mainloopTimer) : IModule
{
    /// <summary>How often players who hold a list are checked for a change, in ms.</summary>
    public const int CheckIntervalMs = 1000;

    private const string Name = nameof(CommandsModule);

    private readonly IExtensions _ext = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly ICommandManager _commands = commandManager ?? throw new ArgumentNullException(nameof(commandManager));
    private readonly ICapabilityManager _caps = capabilityManager ?? throw new ArgumentNullException(nameof(capabilityManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
    private readonly ILogManager _log = logManager ?? throw new ArgumentNullException(nameof(logManager));
    private readonly IMainloopTimer _timer = mainloopTimer ?? throw new ArgumentNullException(nameof(mainloopTimer));

    private IGroupManager? _groups;
    private CommandRegistry? _registry;
    private PlayerDataKey<PlayerList> _pdKey;

    bool IModule.Load(IComponentBroker broker)
    {
        _registry = CommandRegistry.TryCreate(_commands, out string? why);
        if (_registry is null)
        {
            // Load anyway, so the zone starts; commands is just not granted.
            _log.LogM(LogLevel.Warn, Name, $"Command discovery off: {why}.");
            return true;
        }

        _groups = broker.GetInterface<IGroupManager>();
        _pdKey = _playerData.AllocatePlayerData<PlayerList>();
        _ext.AddControlHandler(ExtMsg.CmdListReq, OnRequest);
        _timer.SetTimer(Timer_Check, CheckIntervalMs, CheckIntervalMs, this);
        _log.LogM(LogLevel.Info, Name, "Command discovery on.");
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        if (_registry is null)
            return true;

        _timer.ClearTimer(Timer_Check, this);
        _ext.RemoveControlHandler(ExtMsg.CmdListReq, OnRequest);
        _playerData.FreePlayerData(ref _pdKey);
        if (_groups is not null)
            broker.ReleaseInterface(ref _groups);
        _registry = null;
        return true;
    }

    /// <summary>The list <paramref name="player"/> would be sent now.</summary>
    public List<CommandEntry> ListFor(Player player)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (_registry is null)
            return [];
        return CommandLister.Build(_registry.Snapshot(), player.Arena, cap => _caps.HasCapability(player, cap));
    }

    private void OnRequest(Player player, ExtBody body)
    {
        if (body is not CmdListReqBody req || !_ext.Granted(player).Commands)
            return;
        if (_registry is null || !player.TryGetExtraData(_pdKey, out PlayerList? pl))
            return;

        List<CommandEntry> list = ListFor(player);
        CmdListBody answer;
        lock (pl)
        {
            Update(pl, list, KeyOf(player, _registry.Stamp()));
            pl.Requested = true;
            answer = CommandList.Answer(req.Revision, pl.Revision, list);
        }

        if (_ext.SendControlLarge(player, answer))
        {
            _log.LogP(LogLevel.Drivel, Name, player,
                answer.Unchanged ? $"CMD_LIST {answer.Revision} unchanged." : $"CMD_LIST {answer.Revision}: {list.Count} command(s).");
        }
    }

    /// <summary>
    /// Checks every player who has asked for the list, sending <c>CMD_LIST_CHANGED</c> to those
    /// whose list changed. Runs once a second; public so the tests can run it.
    /// </summary>
    public void CheckChanges()
    {
        if (_registry is null)
            return;

        long stamp = _registry.Stamp();
        var check = new List<(Player, PlayerList)>();
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p.TryGetExtraData(_pdKey, out PlayerList? pl) && pl.Requested)
                    check.Add((p, pl));
            }
        }
        finally
        {
            _playerData.Unlock();
        }

        foreach ((Player player, PlayerList pl) in check)
        {
            ListKey key = KeyOf(player, stamp);
            lock (pl)
            {
                if (key == pl.Key)
                    continue;
            }

            List<CommandEntry> list = ListFor(player);
            uint revision;
            lock (pl)
            {
                if (!Update(pl, list, key))
                    continue;
                revision = pl.Revision;
            }

            _ext.SendControl(player, new CmdListChangedBody(revision), NetSendFlags.Reliable);
            _log.LogP(LogLevel.Drivel, Name, player, $"CMD_LIST_CHANGED {revision}.");
        }
    }

    private bool Timer_Check()
    {
        CheckChanges();
        return true;
    }

    private ListKey KeyOf(Player player, long stamp) =>
        new(player.Arena, _groups?.GetGroup(player) ?? "", stamp);

    /// <summary>Records the list a player would be sent; true (and a new revision) if it changed.</summary>
    private static bool Update(PlayerList pl, List<CommandEntry> list, ListKey key)
    {
        pl.Key = key;
        if (pl.Revision != 0 && pl.Commands is not null && pl.Commands.SequenceEqual(list))
            return false;

        pl.Commands = list;
        pl.Revision = pl.Revision == uint.MaxValue ? 1 : pl.Revision + 1;
        return true;
    }

    private readonly record struct ListKey(Arena? Arena, string Group, long Stamp);

    private sealed class PlayerList
    {
        /// <summary>Whether the client has asked: only then is it told of changes.</summary>
        public bool Requested;

        /// <summary>The current revision, never 0 once a list has been built.</summary>
        public uint Revision;

        public List<CommandEntry>? Commands;
        public ListKey Key;
    }
}
