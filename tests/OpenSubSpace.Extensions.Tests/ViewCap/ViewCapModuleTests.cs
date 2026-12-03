using System.Reflection;
using System.Runtime.InteropServices;
using OpenSubSpace.Extensions.Plugin.ViewCap;
using OpenSubSpace.Extensions.Tests.Plugin;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentInterfaces;
using SS.Core.Modules;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.ViewCap;

/// <summary>
/// <see cref="ViewCapModule"/> loaded through SubspaceServer's module manager beside the
/// server's own <see cref="ClientSettings"/>, and the way it writes the settings slots.
/// </summary>
public sealed class ViewCapModuleTests : IAsyncLifetime
{
    private readonly ModuleManager _manager = new();
    private readonly FakeArenas _arenas = new();

    public async Task InitializeAsync()
    {
        Assert.True(await _manager.LoadModuleAsync<ObjectPoolManager>());
        Assert.True(await _manager.LoadModuleAsync<LogManager>());
        Assert.True(await _manager.LoadModuleAsync<Mainloop>());
        Assert.True(await _manager.LoadModuleAsync<PlayerData>());
        Assert.True(await _manager.LoadModuleAsync<Prng>());
        _manager.RegisterInterface<INetwork>(new RecordingNetwork());
        _manager.RegisterInterface<IArenaManager>(_arenas);
        _manager.RegisterInterface<IConfigManager>(new FakeConfig([]));
        Assert.True(await _manager.LoadModuleAsync<ClientSettings>());
    }

    public async Task DisposeAsync() => await _manager.UnloadAllModulesAsync();

    // ---- loading ----

    [Fact]
    public async Task Loads_as_a_position_advisor_and_unloads_cleanly()
    {
        int before = _arenas.ArenaDataAllocated;
        Assert.True(await _manager.LoadModuleAsync<ViewCapModule>());

        Assert.True(_manager.TryGetModuleInfo(typeof(ViewCapModule), out ModuleInfo info));
        Assert.Contains("MaxViewWidth", info.Description);
        Assert.Contains(_manager.GetAdvisors<IPlayerPositionAdvisor>(), a => a is ViewCapModule);
        Assert.Equal(before + 1, _arenas.ArenaDataAllocated);

        Assert.True(await _manager.UnloadModuleAsync(typeof(ViewCapModule)));
        Assert.DoesNotContain(_manager.GetAdvisors<IPlayerPositionAdvisor>(), a => a is ViewCapModule);
        Assert.Equal(before, _arenas.ArenaDataAllocated);
    }

    [Fact]
    public async Task A_packet_to_a_player_outside_any_arena_is_left_alone()
    {
        Assert.True(await _manager.LoadModuleAsync<ViewCapModule>());
        IPlayerPositionAdvisor advisor = Assert.Single(_manager.GetAdvisors<IPlayerPositionAdvisor>());
        IPlayerData players = _manager.GetInterface<IPlayerData>()!;
        try
        {
            Player from = players.NewPlayer(ClientType.Continuum);
            Player to = players.NewPlayer(ClientType.Continuum);
            C2S_PositionPacket pos = new() { X = 5000, Y = 5000 };
            ExtraPositionData extra = new();
            int extraLength = 0;

            advisor.EditPositionPacket(from, ref pos);
            Assert.False(advisor.EditIndividualPositionPacket(from, to, ref pos, ref extra, ref extraLength));
            Assert.Equal(5000, pos.X);
        }
        finally
        {
            _manager.ReleaseInterface(ref players!);
        }
    }

    [Fact]
    public void A_dropped_packet_is_marked_as_subspaceserver_reads_it_and_reported_modified()
    {
        C2S_PositionPacket pos = new() { X = 100, Y = 200 };
        Assert.True(ViewCapModule.Drop(ref pos));
        Assert.True(pos.X < 0); // Game drops on a negative coordinate
    }

    // ---- the settings slots ----

    [Fact]
    public void The_cap_rides_in_the_last_two_zone_wide_16_bit_slots()
    {
        IClientSettings cs = _manager.GetInterface<IClientSettings>()!;
        try
        {
            int int16Base = (int)Marshal.OffsetOf<S2C_ClientSettings>(nameof(S2C_ClientSettings.Int16Settings));
            int last = S2C_ClientSettings.Int16InlineArray.Length - 1;

            Assert.True(cs.TryGetSettingsIdentifier(ViewCapModule.WidthSlot.Section, ViewCapModule.WidthSlot.Key, out ClientSettingIdentifier width));
            Assert.True(cs.TryGetSettingsIdentifier(ViewCapModule.HeightSlot.Section, ViewCapModule.HeightSlot.Key, out ClientSettingIdentifier height));

            // Unused:Unused1 also names a byte slot; the lookup finds the 16-bit one first.
            Assert.Equal(16, width.BitLength);
            Assert.Equal(16, height.BitLength);
            Assert.Equal(int16Base + 2 * (last - 1), ByteOffset(width));
            Assert.Equal(int16Base + 2 * last, ByteOffset(height));
        }
        finally
        {
            _manager.ReleaseInterface(ref cs!);
        }
    }

    private static int ByteOffset(ClientSettingIdentifier id) =>
        (int)typeof(ClientSettingIdentifier)
            .GetProperty("ByteOffset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(id)!;

    private sealed class Recorder
    {
        public List<string> Calls { get; } = [];
        public void Set(bool isWidth, int value) => Calls.Add($"set {(isWidth ? "width" : "height")} {value}");
        public void Unset(bool isWidth) => Calls.Add($"unset {(isWidth ? "width" : "height")}");
    }

    [Fact]
    public void With_no_cap_the_slots_are_never_touched()
    {
        Recorder r = new();
        ViewCapSlots.Written written = new();
        Assert.False(ViewCapSlots.Apply(ArenaViewCap.None, written, r.Set, r.Unset));
        Assert.False(ViewCapSlots.Apply(ArenaViewCap.From(-1, -1), written, r.Set, r.Unset));
        Assert.Empty(r.Calls); // so the packet is byte for byte SubspaceServer's
    }

    [Fact]
    public void A_cap_writes_only_its_axes_and_is_taken_back_when_removed()
    {
        Recorder r = new();
        ViewCapSlots.Written written = new();

        Assert.True(ViewCapSlots.Apply(new ArenaViewCap(1024, 768), written, r.Set, r.Unset));
        Assert.Equal(["set width 1024", "set height 768"], r.Calls);

        r.Calls.Clear();
        Assert.False(ViewCapSlots.Apply(new ArenaViewCap(1024, 768), written, r.Set, r.Unset));
        Assert.Empty(r.Calls);

        Assert.True(ViewCapSlots.Apply(new ArenaViewCap(1280, 0), written, r.Set, r.Unset));
        Assert.Equal(["set width 1280", "unset height"], r.Calls);

        r.Calls.Clear();
        Assert.True(ViewCapSlots.Apply(ArenaViewCap.None, written, r.Set, r.Unset));
        Assert.Equal(["unset width"], r.Calls); // the height was already taken back

        r.Calls.Clear();
        Assert.True(ViewCapSlots.Apply(new ArenaViewCap(0, 65535), new(), r.Set, r.Unset));
        Assert.Equal(["set height 65535"], r.Calls);
    }

    // ---- what the sender's packets say ----

    [Fact]
    public void A_safe_zone_transition_is_judged_against_the_last_newer_packet()
    {
        SenderState s = new();

        s.Observe(10u, 0, fake: false, 1, 2);
        Assert.False(s.SafeZoneTransition);
        Assert.Equal((1, 2), (s.RadarRoll, s.AntiRoll));

        s.Observe(20u, PlayerPositionStatus.Safezone, fake: false, 3, 4);
        Assert.True(s.SafeZoneTransition);

        // An older packet (a weapon packet arriving late) changes nothing, as in Game.
        s.Observe(15u, 0, fake: false, 5, 6);
        Assert.True(s.SafeZoneTransition);
        Assert.Equal((5, 6), (s.RadarRoll, s.AntiRoll));

        s.Observe(30u, PlayerPositionStatus.Safezone | PlayerPositionStatus.Stealth, fake: false, 0, 0);
        Assert.False(s.SafeZoneTransition);

        s.Observe(40u, 0, fake: false, 0, 0);
        Assert.True(s.SafeZoneTransition);
    }

    [Fact]
    public void A_fake_players_packets_are_all_judged()
    {
        SenderState s = new();
        s.Observe(10u, PlayerPositionStatus.Safezone, fake: true, 0, 0);
        Assert.True(s.SafeZoneTransition);
        s.Observe(5u, 0, fake: true, 0, 0);
        Assert.True(s.SafeZoneTransition);
        s.Observe(5u, 0, fake: true, 0, 0);
        Assert.False(s.SafeZoneTransition);
    }
}
