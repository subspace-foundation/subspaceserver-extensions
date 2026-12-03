using OpenSubSpace.Extensions.Plugin.ViewCap;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.ViewCap;

/// <summary>
/// The relay rule against oss-server's documented behaviour (<c>game::ViewCap</c>,
/// <c>tests/view_cap.rs</c>): a capped client is relayed what a client whose window is the
/// cap's size is, and nothing outside the screen part changes.
/// </summary>
public sealed class ViewCapRulesTests
{
    private static readonly ArenaViewCap Cap1024x768 = new(1024, 768);

    /// <summary>The radar share off, as in oss-server's test, so only range decides.</summary>
    private static readonly RelaySettings NoRadar = RelaySettings.Default with { PositionPixels = 0 };

    /// <summary>Whether SubspaceServer's Game sends the packet at all (its range test, radar share off).</summary>
    private static bool GameSends(in RelayCase c, RelaySettings s)
    {
        int range = c.Weapon == WeaponCodes.Null ? c.Xres + c.Yres : Math.Max(s.WeaponRange(c.Weapon), c.Xres + c.Yres);
        return c.Distance <= range || c.SeeAll || c.Spectating || c.Turret || c.CatchUp
            || c.MineOrProx || c.Flash || c.SafeZoneTransition;
    }

    private static bool Delivered(ArenaViewCap cap, RelaySettings s, RelayCase c) =>
        GameSends(c, s) && !ViewCapRules.ShouldDrop(cap, s, c);

    private static int[] DeliveredFrom(ArenaViewCap cap, int xres, int yres) =>
        [.. new[] { 500, 1700, 2500, 3800 }.Where(d => Delivered(cap, NoRadar, new RelayCase(d, xres, yres)))];

    // ---- oss-server's scenario ----

    [Fact]
    public void Under_a_1024x768_cap_a_small_and_a_wide_window_are_relayed_the_same_near_senders()
    {
        Assert.Equal([500, 1700], DeliveredFrom(Cap1024x768, 1024, 768));
        Assert.Equal([500, 1700], DeliveredFrom(Cap1024x768, 2560, 1440));
    }

    [Fact]
    public void Without_a_cap_the_wide_window_is_relayed_all_four_as_subspaceserver_does()
    {
        Assert.Equal([500, 1700], DeliveredFrom(ArenaViewCap.None, 1024, 768));
        Assert.Equal([500, 1700, 2500, 3800], DeliveredFrom(ArenaViewCap.None, 2560, 1440));
    }

    // ---- the edge of the range ----

    [Theory]
    [InlineData(1792, false)] // exactly min(2560,1024) + min(1440,768): kept, as Game's dist <= range
    [InlineData(1793, true)]
    [InlineData(4000, true)]  // the wide window's own edge
    [InlineData(4001, false)] // beyond it Game never sent it for range, so it isn't the cap's to drop
    public void A_wide_window_is_capped_at_the_capped_range(int distance, bool dropped) =>
        Assert.Equal(dropped, ViewCapRules.ShouldDrop(Cap1024x768, NoRadar, new RelayCase(distance, 2560, 1440)));

    [Theory]
    [InlineData(1792)]
    [InlineData(1793)]
    [InlineData(3999)]
    [InlineData(4000)]
    public void Without_a_cap_nothing_is_dropped(int distance) =>
        Assert.False(ViewCapRules.ShouldDrop(ArenaViewCap.None, NoRadar, new RelayCase(distance, 2560, 1440)));

    [Fact]
    public void A_window_smaller_than_the_cap_is_not_changed()
    {
        Assert.False(ViewCapRules.ShouldDrop(Cap1024x768, NoRadar, new RelayCase(1440, 800, 600)));
        Assert.False(GameSends(new RelayCase(1401, 800, 600), NoRadar)); // beyond 800 + 600 Game never sends it
    }

    [Fact]
    public void Each_axis_is_capped_on_its_own()
    {
        ArenaViewCap widthOnly = new(1024, 0);
        Assert.Equal((1024, 1440), widthOnly.Effective(2560, 1440));
        Assert.False(ViewCapRules.ShouldDrop(widthOnly, NoRadar, new RelayCase(1024 + 1440, 2560, 1440)));
        Assert.True(ViewCapRules.ShouldDrop(widthOnly, NoRadar, new RelayCase(1024 + 1441, 2560, 1440)));

        ArenaViewCap heightOnly = new(0, 768);
        Assert.Equal((2560, 768), heightOnly.Effective(2560, 1440));
        Assert.True(ViewCapRules.ShouldDrop(heightOnly, NoRadar, new RelayCase(2560 + 769, 2560, 1440)));
    }

    // ---- SubspaceServer's other reasons keep their rules ----

    public static TheoryData<string, RelayCase> OtherReasons() => new()
    {
        { "see-all bot", new RelayCase(3000, 2560, 1440, SeeAll: true) },
        { "spectator of the sender", new RelayCase(3000, 2560, 1440, Spectating: true) },
        { "turret on the sender", new RelayCase(3000, 2560, 1440, Turret: true) },
        { "safe-zone positions on entering the game", new RelayCase(3000, 2560, 1440, CatchUp: true) },
        { "mine", new RelayCase(3000, 2560, 1440, Weapon: WeaponCodes.Bomb, MineOrProx: true) },
        { "flash", new RelayCase(3000, 2560, 1440, Flash: true) },
        { "safe-zone transition", new RelayCase(3000, 2560, 1440, SafeZoneTransition: true) },
        { "antiwarp share", new RelayCase(3000, 2560, 1440, Antiwarp: true, AntiRoll: 0) },
    };

    [Theory]
    [MemberData(nameof(OtherReasons))]
    public void A_packet_sent_for_another_reason_is_kept(string reason, RelayCase c)
    {
        Assert.False(ViewCapRules.ShouldDrop(Cap1024x768, NoRadar, c), reason);
        Assert.True(ViewCapRules.ShouldDrop(Cap1024x768, NoRadar, new RelayCase(c.Distance, c.Xres, c.Yres)), reason);
    }

    [Fact]
    public void The_antiwarp_share_keeps_its_odds()
    {
        RelaySettings s = NoRadar; // 5%: rolls below 32767 / 100 * 5 = 1635 go to everyone
        Assert.Equal(1635, s.SendAnti);
        Assert.False(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, Antiwarp: true, AntiRoll: 1634)));
        Assert.True(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, Antiwarp: true, AntiRoll: 1635)));
        // With a weapon in the packet the share doesn't apply, as in Game.
        Assert.True(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, Weapon: WeaponCodes.Repel, Antiwarp: true, AntiRoll: 0)));
    }

    [Fact]
    public void The_radar_share_keeps_its_odds()
    {
        RelaySettings s = RelaySettings.Default; // PositionExtraPixels 8000
        // 3000 px away: Game sends it as radar when the roll is above 3000/8000 * 32767 + 1 = 12288.6.
        Assert.True(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, RadarRoll: 12288)));
        Assert.False(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, RadarRoll: 12289)));
        // Never for weapons.
        Assert.True(ViewCapRules.ShouldDrop(Cap1024x768, s, new RelayCase(3000, 2560, 1440, Weapon: WeaponCodes.Repel, RadarRoll: RelaySettings.RandMax)));
    }

    [Fact]
    public void Weapon_range_is_not_capped()
    {
        ArenaViewCap small = new(640, 480); // 1120
        RelaySettings s = NoRadar;          // bullets 1500, other weapons 2000, thors 30000

        Assert.False(ViewCapRules.ShouldDrop(small, s, new RelayCase(1500, 2560, 1440, Weapon: WeaponCodes.Bullet)));
        Assert.True(ViewCapRules.ShouldDrop(small, s, new RelayCase(1501, 2560, 1440, Weapon: WeaponCodes.Bullet)));
        Assert.False(ViewCapRules.ShouldDrop(small, s, new RelayCase(2000, 2560, 1440, Weapon: WeaponCodes.Burst)));
        Assert.True(ViewCapRules.ShouldDrop(small, s, new RelayCase(2001, 2560, 1440, Weapon: WeaponCodes.Burst)));
        Assert.False(ViewCapRules.ShouldDrop(small, s, new RelayCase(20000, 2560, 1440, Weapon: WeaponCodes.Thor)));
        Assert.Equal(30000, s.WeaponRange(WeaponCodes.Thor));
        Assert.Equal(1500, s.WeaponRange(WeaponCodes.BounceBullet));
    }

    // ---- the settings values ----

    [Fact]
    public void Negative_values_mean_no_cap_and_oversized_ones_are_clamped()
    {
        Assert.Equal(ArenaViewCap.None, ArenaViewCap.From(0, 0));
        Assert.False(ArenaViewCap.From(-5, -1).IsSet);
        Assert.Equal(new ArenaViewCap(0, 65535), ArenaViewCap.From(-5, 99999));
        Assert.Equal(new ArenaViewCap(1280, 1024), ArenaViewCap.From(1280, 1024));
    }

    [Theory]
    [InlineData(300, 400, 500)]
    [InlineData(-1700, 0, 1700)]
    [InlineData(0, 0, 0)]
    [InlineData(1000, 1000, 1414)]
    public void Distance_is_measured_as_game_measures_it(int dx, int dy, int expected) =>
        Assert.Equal(expected, ViewCapRules.Hypot(dx, dy));
}
