using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.Commands;
using OpenSubSpace.Extensions.Tests.Plugin;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Core.Modules;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Commands;

/// <summary>
/// <see cref="CommandsModule"/> beside the extension module and SubspaceServer's own command
/// manager, with groups and capabilities from <see cref="FakeGroups"/>: an ordinary player
/// may type <c>?find</c>, <c>?next</c> and <c>?spec</c> publicly and send <c>?find</c>
/// privately; staff may also send <c>?kick</c>.
/// </summary>
public class CommandsModuleTests : ZoneTestBase
{
    private readonly FakeGroups _groups = new();
    private ICommandManager _commandManager = null!;
    private CommandsModule _module = null!;

    private async Task LoadAllAsync(bool commandsModule = true)
    {
        _manager.RegisterInterface<ICapabilityManager>(_groups);
        _manager.RegisterInterface<IGroupManager>(_groups);
        Assert.True(await _manager.LoadModuleAsync<CommandManager>());
        _commandManager = _manager.GetInterface<ICommandManager>()!;
        _commandManager.AddCommand("find", Command_find);
        _commandManager.AddCommand("next", Command_next);
        _commandManager.AddCommand("spec", Command_spec);
        _commandManager.AddCommand("kick", Command_kick);
        _commandManager.AddCommand("Bad Name", Command_next);

        await LoadAsync();
        if (commandsModule)
        {
            _module = new CommandsModule(
                _manager.GetInterface<IExtensions>()!,
                _commandManager,
                _groups,
                _players,
                _manager.GetInterface<ILogManager>()!,
                _manager.GetInterface<IMainloopTimer>()!);
            Assert.True(await _manager.LoadModuleAsync(_module));
        }
    }

    private Player Granted()
    {
        Player p = _players.NewPlayer(ClientType.Continuum);
        Receive(p, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { Commands = true }, [])));
        Assert.True(Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps.Commands);
        return p;
    }

    /// <summary>Sends <c>CMD_LIST_REQ</c> and returns the <c>CMD_LIST</c>, from a datagram or a sized transfer.</summary>
    private CmdListBody Request(Player p, uint held)
    {
        int datagrams = _network.Sent.Count, sized = _network.SentSized.Count;
        Receive(p, Frame(ExtCodec.ControlIdx, new CmdListReqBody(held)));
        ExtFrame frame = _network.SentSized.Count > sized
            ? ExtCodec.Decode(_network.SentSized[^1].Data, FrameVia.Sized)
            : Decode(Assert.Single(_network.Sent.Skip(datagrams)).Data);
        return Assert.IsType<CmdListBody>(frame.Body);
    }

    [Fact]
    public async Task A_granted_client_gets_the_commands_its_player_may_use()
    {
        await LoadAllAsync();
        Player p = Granted();

        CmdListBody list = Request(p, 0);

        Assert.False(list.Unchanged);
        Assert.NotEqual(0u, list.Revision);
        Assert.Equal(["find", "next", "spec"], list.Commands.Select(c => c.Name));
        CommandEntry find = list.Commands[0];
        Assert.Equal(CommandTargets.None | CommandTargets.Player, find.Targets);
        Assert.Equal("<name>", find.Args);
        Assert.Equal("Where a player is.", find.Summary);
        Assert.Equal("", find.Help);
        Assert.Equal(nameof(CommandsModuleTests), find.Category);

        CommandEntry next = list.Commands[1];
        Assert.Equal("Join the next match.", next.Summary);
        Assert.Equal("Join the next match.\nWith no queue, the arena's own.", next.Help);

        // ?spec may be sent privately by its help, but this player may only type it publicly.
        Assert.Equal(CommandTargets.None, list.Commands[2].Targets);
    }

    [Fact]
    public async Task Staff_commands_are_listed_only_to_staff()
    {
        await LoadAllAsync();
        Player player = Granted(), staff = Granted();
        _groups.Group[staff] = "mod";

        Assert.DoesNotContain(Request(player, 0).Commands, c => c.Name == "kick");
        CommandEntry kick = Assert.Single(Request(staff, 0).Commands, c => c.Name == "kick");
        Assert.Equal(CommandTargets.Player, kick.Targets);
        // The command manager's own ?commands, and staff may use them.
        Assert.Contains(Request(staff, 0).Commands, c => c.Name == "commands");
    }

    [Fact]
    public void An_arena_command_is_listed_in_its_arena_only()
    {
        // The lister compares arenas by identity; a bare instance is enough.
        var duel = (Arena)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Arena));
        var other = (Arena)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Arena));
        RegisteredCommand[] registered =
        [
            new("next", null, (CommandDelegate)Command_next, null),
            new("next", duel, (CommandDelegate)Command_spec, null),
            new("duel", duel, (CommandDelegate)Command_find, null),
        ];

        List<CommandEntry> inDuel = CommandLister.Build(registered, duel, _ => true);
        List<CommandEntry> elsewhere = CommandLister.Build(registered, other, _ => true);

        Assert.Equal(["duel", "next"], inDuel.Select(c => c.Name));
        // The arena's own handler describes the command there.
        Assert.Equal("Spectate.", inDuel[1].Summary);
        Assert.Equal("next", Assert.Single(elsewhere).Name);
        Assert.Equal("Join the next match.", elsewhere[0].Summary);
    }

    [Fact]
    public async Task A_list_too_big_for_a_datagram_goes_in_a_sized_transfer()
    {
        await LoadAllAsync();
        Player p = Granted();
        for (int i = 0; i < 40; i++)
            _commandManager.AddCommand($"big{i:00}", Command_next);
        try
        {
            int sized = _network.SentSized.Count;
            CmdListBody list = Request(p, 0);
            Assert.Equal(sized + 1, _network.SentSized.Count);
            Assert.Equal(43, list.Commands.Count);
        }
        finally
        {
            for (int i = 0; i < 40; i++)
                _commandManager.RemoveCommand($"big{i:00}", Command_next);
        }
    }

    [Fact]
    public async Task The_held_revision_gets_unchanged()
    {
        await LoadAllAsync();
        Player p = Granted();
        CmdListBody first = Request(p, 0);

        CmdListBody again = Request(p, first.Revision);

        Assert.True(again.Unchanged);
        Assert.Equal(first.Revision, again.Revision);
        Assert.Empty(again.Commands);
        Assert.False(Request(p, first.Revision + 5).Unchanged);
    }

    [Fact]
    public async Task A_group_change_or_a_new_command_sends_one_list_changed()
    {
        await LoadAllAsync();
        Player p = Granted();
        uint revision = Request(p, 0).Revision;

        int before = _network.Sent.Count;
        _module.CheckChanges();
        Assert.Equal(before, _network.Sent.Count); // nothing changed

        _groups.Group[p] = "mod";
        _module.CheckChanges();
        CmdListChangedBody changed = Assert.IsType<CmdListChangedBody>(Decode(_network.Sent[^1].Data).Body);
        Assert.True(changed.Revision > revision);
        _module.CheckChanges();
        Assert.Equal(before + 1, _network.Sent.Count); // once

        CmdListBody staffList = Request(p, revision);
        Assert.Equal(changed.Revision, staffList.Revision);
        Assert.Contains(staffList.Commands, c => c.Name == "kick");

        _commandManager.AddCommand("ready", Command_next);
        _module.CheckChanges();
        Assert.True(Assert.IsType<CmdListChangedBody>(Decode(_network.Sent[^1].Data).Body).Revision > changed.Revision);
        _commandManager.RemoveCommand("ready", Command_next);
    }

    [Fact]
    public async Task A_player_who_never_asked_is_not_told_of_changes()
    {
        await LoadAllAsync();
        Player p = Granted();
        int before = _network.Sent.Count;

        _groups.Group[p] = "mod";
        _module.CheckChanges();

        Assert.Equal(before, _network.Sent.Count);
    }

    [Fact]
    public async Task Commands_is_not_granted_without_the_module_and_requests_are_then_ignored()
    {
        await LoadAllAsync(commandsModule: false);
        Player p = _players.NewPlayer(ClientType.Continuum);
        Receive(p, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { Commands = true }, [])));
        Assert.False(Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps.Commands);

        int before = _network.Sent.Count;
        Receive(p, Frame(ExtCodec.ControlIdx, new CmdListReqBody(0)));
        Assert.Equal(before, _network.Sent.Count);
        Assert.Empty(_network.SentSized);
    }

    [Fact]
    public async Task A_client_that_did_not_offer_commands_is_not_answered()
    {
        await LoadAllAsync();
        Player p = _players.NewPlayer(ClientType.Continuum);
        Handshake(p);

        int before = _network.Sent.Count;
        Receive(p, Frame(ExtCodec.ControlIdx, new CmdListReqBody(0)));

        Assert.Equal(before, _network.Sent.Count);
        Assert.Empty(_network.SentSized);
    }

    [Fact]
    public async Task The_registry_reads_the_pinned_command_manager()
    {
        await LoadAllAsync();
        CommandRegistry? registry = CommandRegistry.TryCreate(_commandManager, out string? why);
        Assert.Null(why);
        List<RegisteredCommand> all = registry!.Snapshot();
        Assert.Contains(all, c => c.Name == "kick" && c.Arena is null && c.HelpText is not null);
        long stamp = registry.Stamp();
        Assert.Equal(stamp, registry.Stamp());
        _commandManager.AddCommand("ready", Command_next);
        Assert.NotEqual(stamp, registry.Stamp());
        _commandManager.RemoveCommand("ready", Command_next);
    }

    // ---- commands ----

    [CommandHelp(Targets = CommandTarget.None | CommandTarget.Player, Args = "<name>", Description = "Where a player is.")]
    private static void Command_find(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target) { }

    [CommandHelp(Targets = CommandTarget.None, Args = "[queue]", Description = """
        Join the next match.
        With no queue, the arena's own.
        """)]
    private static void Command_next(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target) { }

    [CommandHelp(Targets = CommandTarget.None | CommandTarget.Player, Description = "Spectate.")]
    private static void Command_spec(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target) { }

    [CommandHelp(Targets = CommandTarget.Player, Description = "Kicks a player.")]
    private static void Command_kick(ReadOnlySpan<char> commandName, ReadOnlySpan<char> parameters, Player player, ITarget target) { }
}

/// <summary>
/// Groups and capabilities: a player is in <c>default</c> unless <see cref="Group"/> says
/// otherwise; <c>mod</c> has every capability.
/// </summary>
public sealed class FakeGroups : ICapabilityManager, IGroupManager
{
    private static readonly HashSet<string> Default = ["cmd_find", "privcmd_find", "cmd_next", "cmd_spec", "cmd_bad name"];

    public Dictionary<Player, string> Group { get; } = [];

    public string GetGroup(Player player) => Group.GetValueOrDefault(player, "default");

    public bool HasCapability(Player player, ReadOnlySpan<char> capability) =>
        GetGroup(player) == "mod" || Default.Contains(capability.ToString().ToLowerInvariant())
        || capability.StartsWith("cmd_big", StringComparison.OrdinalIgnoreCase);

    public bool HasCapability(Player player, Arena arena, ReadOnlySpan<char> capability) => HasCapability(player, capability);

    private static NotSupportedException Unused() => new("not used by these tests");

    public bool HasCapability(ReadOnlySpan<char> playerName, ReadOnlySpan<char> capability) => throw Unused();
    public bool HigherThan(Player a, Player b) => throw Unused();
    public void SetPermGroup(Player player, ReadOnlySpan<char> group, bool global, string comment) => throw Unused();
    public void SetTempGroup(Player player, ReadOnlySpan<char> group) => throw Unused();
    public void RemoveGroup(Player player, string comment) => throw Unused();
    public bool CheckGroupPassword(ReadOnlySpan<char> group, ReadOnlySpan<char> pwd) => throw Unused();
}
