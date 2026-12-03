using OpenSubSpace.Extensions.Plugin.Positions;
using OpenSubSpace.Extensions.Tests.Plugin;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentCallbacks;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Positions;

/// <summary>
/// <see cref="PositionRateModule"/> beside the extension module, driven through the position
/// advisor the server's game module consults once per update and once per recipient. The
/// players are in no arena, so the classic interval is the default 10 ticks, and their
/// screens are 0 by 0: a recipient is up close only at the sender's own spot (0, 0).
/// </summary>
public class PositionRateModuleTests : ZoneTestBase
{
    private IPlayerPositionAdvisor _advisor = null!;

    private async Task LoadBothAsync()
    {
        await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<PositionRateModule>());
        _advisor = Assert.Single(_manager.GetAdvisors<IPlayerPositionAdvisor>());
    }

    /// <summary>A player whose <c>CAPS</c> offered <paramref name="caps"/>; returns the grant.</summary>
    private Capabilities HandshakeOffering(Player player, Capabilities caps)
    {
        Receive(player, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, caps, [])));
        return Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps;
    }

    private Player Fast()
    {
        Player p = _players.NewPlayer(ClientType.Continuum);
        Assert.Equal((byte)5, HandshakeOffering(p, new Capabilities { PositionRate = 2 }).PositionRate);
        return p;
    }

    private Player Classic() => _players.NewPlayer(ClientType.Continuum);

    /// <summary>
    /// One update from <paramref name="from"/> at <paramref name="time"/>, relayed to each
    /// recipient; returns which of them the server would still send it to.
    /// </summary>
    private bool[] Send(Player from, uint time, Player[] to, short x = 5000, WeaponCodes weapon = WeaponCodes.Null, PlayerPositionStatus status = 0)
    {
        var pos = new C2S_PositionPacket { X = x, Y = x, Time = (ServerTick)time, Status = status };
        pos.Weapon.Type = weapon;
        _advisor.EditPositionPacket(from, ref pos);
        return [.. to.Select(t =>
        {
            C2S_PositionPacket copy = pos;
            ExtraPositionData extra = new();
            int extraLength = 0;
            _advisor.EditIndividualPositionPacket(from, t, ref copy, ref extra, ref extraLength);
            return copy.X >= 0;
        })];
    }

    [Fact]
    public async Task Loads_as_a_position_advisor_and_unloads_cleanly()
    {
        await LoadBothAsync();
        Assert.True(_manager.TryGetModuleInfo(typeof(PositionRateModule), out ModuleInfo info));
        Assert.Contains("position_rate", info.Description);

        Assert.True(await _manager.UnloadModuleAsync(typeof(PositionRateModule)));
        Assert.Empty(_manager.GetAdvisors<IPlayerPositionAdvisor>());
    }

    [Fact]
    public async Task A_fast_senders_updates_are_thinned_to_one_per_classic_interval_for_far_and_classic_recipients()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player fastFar = Fast();
        Player classic = Classic();

        // Every 5 ticks, against a classic interval of 10: every other one is due.
        bool[][] got = [.. new uint[] { 1000, 1005, 1010, 1015, 1020 }.Select(t => Send(sender, t, [fastFar, classic]))];

        Assert.Equal([true, false, true, false, true], got.Select(g => g[0]));
        Assert.Equal([true, false, true, false, true], got.Select(g => g[1]));
    }

    [Fact]
    public async Task A_granted_recipient_up_close_gets_every_update()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player fastNear = Fast();
        Player classicNear = Classic();

        bool[][] got = [.. new uint[] { 1000, 1005, 1010, 1015 }.Select(t => Send(sender, t, [fastNear, classicNear], x: 0))];

        Assert.All(got, g => Assert.True(g[0]));
        Assert.Equal([true, false, true, false], got.Select(g => g[1]));
    }

    [Fact]
    public async Task A_granted_spectator_of_the_sender_gets_every_update()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player watcher = Fast();
        Player classicWatcher = Classic();
        SpectateChangedCallback.Fire(_manager, watcher, sender);
        SpectateChangedCallback.Fire(_manager, classicWatcher, sender);

        bool[][] got = [.. new uint[] { 1000, 1005, 1010, 1015 }.Select(t => Send(sender, t, [watcher, classicWatcher]))];

        Assert.All(got, g => Assert.True(g[0]));
        Assert.Equal([true, false, true, false], got.Select(g => g[1]));
    }

    [Fact]
    public async Task Weapons_and_flashes_are_never_thinned()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player classic = Classic();

        Assert.True(Send(sender, 1000, [classic])[0]);
        Assert.True(Send(sender, 1003, [classic], weapon: WeaponCodes.Bullet)[0]);
        Assert.True(Send(sender, 1006, [classic], status: PlayerPositionStatus.Flash)[0]);
        Assert.False(Send(sender, 1008, [classic])[0]);
    }

    [Fact]
    public async Task A_safe_zone_transition_is_never_thinned()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player classic = Classic();

        Assert.True(Send(sender, 1000, [classic])[0]);
        Assert.True(Send(sender, 1005, [classic], status: PlayerPositionStatus.Safezone)[0]);
        Assert.False(Send(sender, 1007, [classic], status: PlayerPositionStatus.Safezone)[0]);
    }

    [Fact]
    public async Task A_classic_senders_updates_are_untouched()
    {
        await LoadBothAsync();
        Player sender = Classic();
        Player notGranted = _players.NewPlayer(ClientType.Continuum);
        Assert.Null(HandshakeOffering(notGranted, Capabilities.None).PositionRate);
        Player classic = Classic();

        foreach (uint t in new uint[] { 1000, 1002, 1004, 1006 })
        {
            Assert.Equal([true, true], Send(sender, t, [classic, notGranted]));
            Assert.Equal([true], Send(notGranted, t, [classic]));
        }
    }

    [Fact]
    public async Task An_older_packet_does_not_move_the_slot_grid()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player classic = Classic();

        Assert.True(Send(sender, 1000, [classic])[0]);
        // The stored packet Game sends a player entering the game: older, never thinned, no slot taken.
        Assert.True(Send(sender, 1000, [classic])[0]);
        Assert.False(Send(sender, 1005, [classic])[0]);
        Assert.True(Send(sender, 1010, [classic])[0]);
    }
}

/// <summary>
/// The cap on fast recipients (<c>Extensions:PositionRateRecipients</c>). Every recipient is
/// up close at (0, 0) and in the game, so all are tied on distance and the cap keeps the
/// lowest ids: the players made first.
/// </summary>
public abstract class PositionRateCapTestBase : ZoneTestBase
{
    /// <summary>The setting, or null to leave it at the default.</summary>
    protected abstract string? Cap { get; }

    protected override IEnumerable<KeyValuePair<string, string>> Settings =>
        Cap is null ? [] : [new("Extensions:PositionRateRecipients", Cap)];

    private IPlayerPositionAdvisor _advisor = null!;

    protected async Task LoadBothAsync()
    {
        await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<PositionRateModule>());
        _advisor = Assert.Single(_manager.GetAdvisors<IPlayerPositionAdvisor>());
    }

    private Player InGame(Player p)
    {
        PlayerActionCallback.Fire(_manager, p, PlayerAction.EnterGame, null);
        return p;
    }

    protected Player Fast()
    {
        Player p = _players.NewPlayer(ClientType.Continuum);
        Receive(p, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { PositionRate = 2 }, [])));
        return InGame(p);
    }

    protected Player Classic() => InGame(_players.NewPlayer(ClientType.Continuum));

    /// <summary>Updates every 5 ticks from (0, 0); for each recipient, which of them it got.</summary>
    protected bool[][] Run(Player from, Player[] to)
    {
        bool[][] got = [.. to.Select(_ => new bool[4])];
        uint[] times = [1000, 1005, 1010, 1015];
        for (int k = 0; k < times.Length; k++)
        {
            var pos = new C2S_PositionPacket { X = 0, Y = 0, Time = (ServerTick)times[k] };
            _advisor.EditPositionPacket(from, ref pos);
            for (int j = 0; j < to.Length; j++)
            {
                C2S_PositionPacket copy = pos;
                ExtraPositionData extra = new();
                int extraLength = 0;
                _advisor.EditIndividualPositionPacket(from, to[j], ref copy, ref extra, ref extraLength);
                got[j][k] = copy.X >= 0;
            }
        }
        return got;
    }

    protected static readonly bool[] Every = [true, true, true, true];
    protected static readonly bool[] DueOnly = [true, false, true, false];
}

/// <summary>A cap of 2.</summary>
public class PositionRateCapTests : PositionRateCapTestBase
{
    protected override string? Cap => "2";

    [Fact]
    public async Task Not_due_updates_go_to_the_nearest_fast_recipients_only()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player a = Fast(), b = Fast(), c = Fast();
        Player classic = Classic();

        bool[][] got = Run(sender, [a, b, c, classic]);

        Assert.Equal(Every, got[0]);
        Assert.Equal(Every, got[1]);
        Assert.Equal(DueOnly, got[2]);
        Assert.Equal(DueOnly, got[3]);
    }

    [Fact]
    public async Task A_spectator_of_the_sender_is_not_capped_and_takes_no_place()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player watcher = Fast();
        SpectateChangedCallback.Fire(_manager, watcher, sender);
        Player a = Fast(), b = Fast(), c = Fast();

        bool[][] got = Run(sender, [watcher, a, b, c]);

        Assert.Equal(Every, got[0]);
        Assert.Equal(Every, got[1]);
        Assert.Equal(Every, got[2]);
        Assert.Equal(DueOnly, got[3]);
    }

    [Fact]
    public async Task A_player_not_yet_in_the_game_takes_no_place()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player entering = _players.NewPlayer(ClientType.Continuum);
        Receive(entering, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { PositionRate = 2 }, [])));
        Player a = Fast(), b = Fast();

        bool[][] got = Run(sender, [a, b]);

        Assert.Equal(Every, got[0]);
        Assert.Equal(Every, got[1]);
    }
}

/// <summary>With <c>Extensions:PositionRateRecipients = 0</c> there is no cap.</summary>
public class PositionRateNoCapTests : PositionRateCapTestBase
{
    protected override string? Cap => "0";

    [Fact]
    public async Task Every_fast_recipient_up_close_gets_every_update()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player[] to = [Fast(), Fast(), Fast(), Fast()];

        Assert.All(Run(sender, to), g => Assert.Equal(Every, g));
    }
}

/// <summary>Without the setting the cap is 32: the 33rd recipient up close gets only due updates.</summary>
public class PositionRateDefaultCapTests : PositionRateCapTestBase
{
    protected override string? Cap => null;

    [Fact]
    public async Task The_default_cap_is_32()
    {
        await LoadBothAsync();
        Player sender = Fast();
        Player[] to = [.. Enumerable.Range(0, PositionRateRules.DefaultRecipients + 1).Select(_ => Fast())];

        bool[][] got = Run(sender, to);

        Assert.All(got[..^1], g => Assert.Equal(Every, g));
        Assert.Equal(DueOnly, got[^1]);
    }
}

/// <summary>With <c>Extensions:PositionDelay = 0</c> nobody is granted the rate, so nothing is thinned.</summary>
public class PositionRateOffTests : ZoneTestBase
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings => [new("Extensions:PositionDelay", "0")];

    [Fact]
    public async Task Position_rate_is_not_granted_when_the_zone_turns_it_off()
    {
        await LoadAsync();
        Player p = _players.NewPlayer(ClientType.Continuum);
        Receive(p, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { PositionRate = 2 }, [])));
        Assert.Null(Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps.PositionRate);
    }
}
