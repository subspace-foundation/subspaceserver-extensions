using OpenSubSpace.Extensions.Plugin.AntiCheat;
using SS.Packets.Game;
using SS.Utilities;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>
/// The physics-free anti-cheat checks, with the cases of oss-server's <c>tests/anticheat.rs</c>
/// and its module tests: off by default, log-only when enabled, every check found, and nothing
/// found for an honest player at the ship's limits or on a laggy, jittery connection.
/// </summary>
public class AntiCheatRulesTests
{
    /// <summary>A Warbird roughly as in the ASSS sample zone (oss-server's test ship).</summary>
    private static readonly Dictionary<string, int> Warbird = new()
    {
        ["BulletFireDelay"] = 50,
        ["MultiFireDelay"] = 50,
        ["BombFireDelay"] = 100,
        ["LandmineFireDelay"] = 80,
        ["MaxGuns"] = 2,
        ["MaxBombs"] = 1,
        ["InitialBounty"] = 0,
        ["PrizeShareLimit"] = 100,
    };

    private static ShipLimits Ship(Dictionary<string, int>? ship = null, Dictionary<string, int>? arena = null)
    {
        var s = new Dictionary<string, int>(Warbird);
        foreach ((string k, int v) in ship ?? [])
            s[k] = v;
        return ShipLimits.Read(k => s.GetValueOrDefault(k), k => (arena ?? []).GetValueOrDefault(k));
    }

    private static AcConfig Cfg(Dictionary<string, int>? ac = null) =>
        AcConfig.Load((k, d) => ac is not null && ac.TryGetValue(k, out int v) ? v : d);

    private static AcConfig Enabled(params (string Key, int Value)[] more)
    {
        var d = new Dictionary<string, int> { ["Enabled"] = 1 };
        foreach ((string k, int v) in more)
            d[k] = v;
        return Cfg(d);
    }

    private static ServerTick T(uint t) => new(t);

    private static AcPlayer Flying(ShipLimits? lim = null)
    {
        var p = new AcPlayer();
        p.SetLimits(lim ?? Ship());
        return p;
    }

    /// <summary>What a run of findings would have counted, through the cooldown.</summary>
    private static List<Check> Counted(AcPlayer p, AcConfig cfg, IEnumerable<Finding> found, uint now) =>
        [.. found.Where(f => p.Count(cfg, f, T(now))).Select(f => f.Check)];

    private static List<Finding> Shoot(AcPlayer p, AcConfig cfg, WeaponCodes type, int level, uint time, bool alternate = false, bool flagger = false, bool native = false) =>
        p.Weapon(cfg, type, level, alternate, T(time), flagger, native);

    // ---- settings ----

    [Fact]
    public void Defaults_are_safe()
    {
        AcConfig c = Cfg();
        Assert.False(c.Enabled);
        Assert.Equal(0, c.Action);
        Assert.True(c.SpecTrust > c.KickTrust);
        Assert.True(c.ClockWindows >= 2);
        Assert.Equal(500, c.Cooldown);
        Assert.Equal(2000, c.ClockWindow);
        Assert.Equal(0.05, c.ClockDrift);
        Assert.Equal(2, c.FireSlack);
        Assert.Equal(100, c.MaxPositions);
    }

    [Fact]
    public void Weights_line_up_with_their_checks()
    {
        AcConfig c = Cfg();
        Assert.Equal(30, c.Weight(Check.Clock));
        Assert.Equal(10, c.Weight(Check.FireRate));
        Assert.Equal(25, c.Weight(Check.WeaponLevel));
        Assert.Equal(10, c.Weight(Check.Flood));
        Assert.Equal(50, c.Weight(Check.Item));
        // one impossible finding is forgiven, two are not
        Assert.True(AcConfig.FullTrust - 50 >= c.SpecTrust);
        Assert.True(AcConfig.FullTrust - 100 < c.KickTrust);

        AcConfig set = Cfg(new() { ["ClockWeight"] = 1, ["FireRateWeight"] = 2, ["WeaponLevelWeight"] = 3, ["FloodWeight"] = 4, ["ItemWeight"] = 5 });
        Assert.Equal([1, 2, 3, 4, 5], Enum.GetValues<Check>().Select(set.Weight));
    }

    [Fact]
    public void Settings_are_clamped_as_oss_server_does()
    {
        AcConfig c = Cfg(new() { ["Action"] = 7, ["ClockWindow"] = 1, ["ClockWindows"] = 0, ["ClockDrift"] = 0, ["RecoverPerMinute"] = -3 });
        Assert.Equal(2, c.Action);
        Assert.Equal(500, c.ClockWindow);
        Assert.Equal(1, c.ClockWindows);
        Assert.Equal(0.01, c.ClockDrift);
        Assert.Equal(0, c.RecoverPerMinute);
    }

    [Fact]
    public void Recovery_time()
    {
        Assert.Equal(90, Cfg().SecondsUntil(25, 40));
        Assert.Equal(180, Cfg().SecondsUntil(10, 40));
        Assert.Null(Cfg(new() { ["RecoverPerMinute"] = 0 }).SecondsUntil(10, 40));
    }

    [Fact]
    public void Ship_limits_come_from_the_ship_and_arena()
    {
        ShipLimits lim = Ship(new() { ["MultiFireDelay"] = 30, ["InitialRepel"] = 2, ["RepelMax"] = 3 }, new() { ["Soccer:UseFlagger"] = 1 });
        Assert.Equal(30, lim.BulletDelay);
        Assert.Equal(100, lim.BombDelay);
        Assert.Equal(80, lim.MineDelay);
        Assert.True(lim.UseFlagger);
        Assert.False(lim.RandomSpawn);
        Assert.Equal([2, 0, 0, 0, 0], lim.SpawnBound());
    }

    // ---- fire rate and weapon level ----

    [Fact]
    public void Fire_rate_and_weapon_level_with_the_cooldown()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1000));
        Assert.Equal([Check.FireRate], Counted(p, cfg, Shoot(p, cfg, WeaponCodes.Bullet, 0, 1010), 1010));
        Assert.Equal(90, p.Trust);
        // a check counts once per cooldown
        Assert.Empty(Counted(p, cfg, Shoot(p, cfg, WeaponCodes.Bullet, 0, 1020), 1020));
        Assert.Equal(90, p.Trust);
        // over-level guns: MaxGuns 2 is level index 1
        Assert.Equal([Check.WeaponLevel], Counted(p, cfg, Shoot(p, cfg, WeaponCodes.Bullet, 2, 1200), 1200));
        Assert.Equal(65, p.Trust);
        // after the cooldown fire rate counts again
        Assert.Equal([Check.FireRate], Counted(p, cfg, Shoot(p, cfg, WeaponCodes.Bullet, 0, 1210), 1600));
    }

    [Fact]
    public void Duplicate_packets_are_not_shots()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1000));
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1000));
    }

    [Fact]
    public void Honest_play_at_the_limits()
    {
        // a minute of shots exactly BulletFireDelay apart at the highest gun level, bombs at
        // BombFireDelay and mines at LandmineFireDelay
        AcConfig cfg = Enabled(("Action", 2));
        AcPlayer p = Flying();
        var found = new List<Finding>();
        for (uint i = 0; i < 120; i++)
            found.AddRange(Shoot(p, cfg, WeaponCodes.Bullet, 1, 1000 + i * 50));
        for (uint i = 0; i < 60; i++)
            found.AddRange(Shoot(p, cfg, WeaponCodes.ProxBomb, 0, 1000 + i * 100));
        for (uint i = 0; i < 60; i++)
            found.AddRange(Shoot(p, cfg, WeaponCodes.Bomb, 0, 1000 + i * 80, alternate: true));
        Assert.Empty(found);
    }

    [Fact]
    public void Fire_delay_slack_forgives_a_couple_of_ticks()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Shoot(p, cfg, WeaponCodes.Bullet, 0, 1000);
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1048)); // 50 - 2
        Assert.Single(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1095)); // 47
    }

    [Fact]
    public void Reordered_and_late_packets_are_not_findings()
    {
        // the fire rate check uses the client's own timestamps, so delivery jitter, a packet
        // overtaken by a later one, and a backlog after a lag spike all leave honest gaps
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        uint[] arrival = [1000, 1100, 1050, 1150, 1200, 1250, 1300, 1450, 1350, 1400, 1500];
        Assert.Empty(arrival.SelectMany(t => Shoot(p, cfg, WeaponCodes.Bullet, 0, t)));
    }

    [Fact]
    public void Bombs_and_mines_have_their_own_delays()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Shoot(p, cfg, WeaponCodes.Bomb, 0, 1000);
        // a bullet between does not reset the bomb clock
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1010));
        Assert.Equal([Check.FireRate], Shoot(p, cfg, WeaponCodes.Bomb, 0, 1050).Select(f => f.Check));
        // mines: LandmineFireDelay 80
        Shoot(p, cfg, WeaponCodes.Bomb, 0, 2000, alternate: true);
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bomb, 0, 2080, alternate: true));
        Assert.Single(Shoot(p, cfg, WeaponCodes.Bomb, 0, 2140, alternate: true));
        // bomb level over MaxBombs 1
        Assert.Equal([Check.WeaponLevel], Shoot(p, cfg, WeaponCodes.Bomb, 1, 3000).Select(f => f.Check));
    }

    [Fact]
    public void Bombs_are_left_to_the_server_when_its_fast_bombing_check_is_on()
    {
        // Misc:CheckFastBombing: SubspaceServer already judges bomb, mine and thor delays
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Shoot(p, cfg, WeaponCodes.Bomb, 0, 1000, native: true);
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bomb, 0, 1010, native: true));
        // the server has no gun check, nor a bomb level check
        Shoot(p, cfg, WeaponCodes.Bullet, 0, 2000, native: true);
        Assert.Single(Shoot(p, cfg, WeaponCodes.Bullet, 0, 2010, native: true));
        Assert.Equal([Check.WeaponLevel], Shoot(p, cfg, WeaponCodes.Bomb, 2, 3000, native: true).Select(f => f.Check));
    }

    [Fact]
    public void A_flag_or_ball_carrier_gets_one_more_level()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        // level 3 guns on a MaxGuns = 2 ship: legitimate while carrying
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 2, 1000, flagger: true));
        Assert.Equal([Check.WeaponLevel], Shoot(p, cfg, WeaponCodes.Bullet, 2, 2000).Select(f => f.Check));
        Assert.Single(Shoot(p, cfg, WeaponCodes.Bullet, 3, 3000, flagger: true));
    }

    [Fact]
    public void A_ship_change_starts_the_shots_again()
    {
        AcConfig cfg = Enabled();
        AcPlayer p = Flying();
        Shoot(p, cfg, WeaponCodes.Bullet, 0, 1000);
        p.ShipChanged();
        // no limits until the module reads the new ship: nothing is judged
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 3, 1005));
        p.SetLimits(Ship());
        Assert.Empty(Shoot(p, cfg, WeaponCodes.Bullet, 0, 1010));
    }

    // ---- flood ----

    [Fact]
    public void Flood_counts_once_a_second()
    {
        AcConfig cfg = Enabled();
        var p = new AcPlayer();
        var found = new List<Finding>();
        for (int i = 0; i < 100; i++)
        {
            if (p.Position(cfg, T(1000)) is Finding f)
                found.Add(f);
        }
        Assert.Empty(found);
        Assert.Equal(Check.Flood, p.Position(cfg, T(1050))?.Check);
        Assert.Null(p.Position(cfg, T(1060)));
        // a new second
        Assert.Null(p.Position(cfg, T(1100)));
    }

    [Fact]
    public void Ten_packets_a_second_for_a_minute_is_no_flood()
    {
        AcConfig cfg = Enabled();
        var p = new AcPlayer();
        for (uint t = 0; t < 6000; t += 10)
            Assert.Null(p.Position(cfg, T(t)));
    }

    // ---- clock ----

    [Fact]
    public void Clock_needs_a_streak_and_catches_blatant_hacks()
    {
        AcConfig c = Cfg() with { ClockWindow = 1000, ClockWindows = 2 };
        var a = new AcPlayer();
        Assert.Null(a.Clock(c, T(0), T(0)));
        // one fast window doesn't count; two in a row do
        Assert.Null(a.Clock(c, T(1000), T(1200)));
        Assert.NotNull(a.Clock(c, T(2000), T(2400)));
        // ten times faster is a hack too
        var b = new AcPlayer();
        b.Clock(c, T(0), T(0));
        b.Clock(c, T(1000), T(10_000));
        Assert.True(b.Clock(c, T(2000), T(20_000)) > 9.0);
        // a clock that jumped backwards just restarts
        var d = new AcPlayer();
        d.Clock(c, T(0), T(5000));
        Assert.Null(d.Clock(c, T(1000), T(100)));
        Assert.Null(d.Clock(c, T(2000), T(1300)));
        // a forward wrap of the 31-bit counter is ordinary time
        var e = new AcPlayer();
        e.Clock(c, T(0), T(0x7FFF_FFFF - 500));
        Assert.Null(e.Clock(c, T(1000), T(499)));
        Assert.Null(e.Clock(c, T(2000), T(1499)));
    }

    [Fact]
    public void A_fast_client_clock_is_found_and_the_player_told_it_is_their_clock()
    {
        AcConfig c = Enabled(("ClockWindow", 10), ("ClockDrift", 5));
        var honest = new AcPlayer();
        var fast = new AcPlayer();
        var found = new List<Finding>();
        // 25 s of positions; the fast clock runs 20% ahead: two windows in a row
        for (uint i = 0; i < 251; i++)
        {
            Assert.Null(honest.ClockFinding(c, T(i * 10), T(i * 10)));
            if (fast.ClockFinding(c, T(i * 10), T(i * 12)) is Finding f)
                found.Add(f);
        }
        Finding hit = Assert.Single(found);
        Assert.Equal(Check.Clock, hit.Check);
        Assert.Equal("20.0% ahead of the server's clock", hit.Detail);
        Assert.StartsWith("Your computer's clock is running fast (20.0% ahead", hit.Check.PlayerReason(hit.Detail));
    }

    [Fact]
    public void A_laggy_jittery_honest_player_stays_at_full_trust()
    {
        // two minutes at 10 packets a second over a bad connection: every packet 0–100 ticks
        // late, and three times the connection stalls for 3 s and the backlog arrives in one
        // tick. Nothing counts at the default settings.
        AcConfig cfg = Enabled(("Action", 2));
        var p = Flying();
        var rng = new Random(15);
        var arrivals = new List<(uint Arrive, uint Sent)>();
        for (uint sent = 1000; sent < 13_000; sent += 10)
        {
            uint arrive = sent + (uint)rng.Next(0, 101);
            foreach (uint stall in new uint[] { 3000, 6500, 10_000 })
            {
                if (sent >= stall && sent < stall + 300)
                    arrive = stall + 300 + 100;
            }
            arrivals.Add((arrive, sent));
        }
        foreach ((uint arrive, uint sent) in arrivals.OrderBy(a => a.Arrive))
        {
            var found = new List<Finding>();
            if (p.Position(cfg, T(arrive)) is Finding flood)
                found.Add(flood);
            if (p.ClockFinding(cfg, T(arrive), T(sent)) is Finding clock)
                found.Add(clock);
            // a bullet every half second, at the ship's limit
            if (sent % 50 == 0)
                found.AddRange(Shoot(p, cfg, WeaponCodes.Bullet, 1, sent));
            foreach (Finding f in found)
                p.Count(cfg, f, T(arrive));
        }
        Assert.Equal(100, p.Trust);
        Assert.Empty(p.Recent);
    }

    // ---- items ----

    [Fact]
    public void Item_counts()
    {
        AcPlayer p = Flying(Ship(new() { ["InitialRepel"] = 2, ["RepelMax"] = 3, ["ThorMax"] = 0 }));
        // a thor on a ship that can never hold one
        Assert.Equal(Check.Item, p.UseItem(Item.Thor)?.Check);
        Assert.Equal("used a thor the ship can't hold", p.UseItem(Item.Thor)?.Detail);
        // two repels to start with: the third has nothing behind it
        Assert.Null(p.UseItem(Item.Repel));
        Assert.Null(p.UseItem(Item.Repel));
        Assert.NotNull(p.UseItem(Item.Repel));
        // a repel prize (21) gives one more
        p.PrizeTaken((int)Prize.Repel);
        Assert.Null(p.UseItem(Item.Repel));
        Assert.NotNull(p.UseItem(Item.Repel));
    }

    [Fact]
    public void Prizes_stop_at_the_maximum_and_bad_ones_take_away()
    {
        AcPlayer p = Flying(Ship(new() { ["InitialBurst"] = 1, ["BurstMax"] = 2 }));
        for (int i = 0; i < 5; i++)
            p.PrizeTaken((int)Prize.Burst);
        Assert.Equal(2, p.Bound![(int)Item.Burst]);
        p.PrizeTaken(-(int)Prize.Burst);
        Assert.Equal(1, p.Bound![(int)Item.Burst]);
        // prizes that aren't items leave the bound alone
        p.PrizeTaken((int)Prize.Gun);
        Assert.Equal([0, 1, 0, 0, 0], p.Bound);
    }

    [Fact]
    public void Random_spawn_prizes_make_items_unknown()
    {
        // InitialBounty hands out random prizes the server can't replay, so any item up to
        // its maximum may be held
        AcPlayer p = Flying(Ship(
            new() { ["InitialRepel"] = 0, ["RepelMax"] = 3, ["InitialBounty"] = 10 },
            new() { ["PrizeWeight:Repel"] = 1 }));
        for (int i = 0; i < 3; i++)
            Assert.Null(p.UseItem(Item.Repel));
        Assert.NotNull(p.UseItem(Item.Repel));
        // without prize weights, InitialBounty hands out nothing
        Assert.False(Ship(new() { ["InitialBounty"] = 10 }).RandomSpawn);
    }

    [Fact]
    public void A_multiprize_makes_every_item_unknown_again()
    {
        AcPlayer p = Flying(Ship(new() { ["RepelMax"] = 2, ["ThorMax"] = 1 }));
        Assert.NotNull(p.UseItem(Item.Repel));
        p.PrizeTaken((int)Prize.Multiprize);
        Assert.Null(p.UseItem(Item.Repel));
        Assert.Null(p.UseItem(Item.Repel));
        Assert.Null(p.UseItem(Item.Thor));
        Assert.NotNull(p.UseItem(Item.Repel));
    }

    [Fact]
    public void A_respawn_gives_back_what_the_ship_spawns_with()
    {
        AcPlayer p = Flying(Ship(new() { ["InitialDecoy"] = 1, ["DecoyMax"] = 5 }));
        Assert.Null(p.UseItem(Item.Decoy));
        Assert.NotNull(p.UseItem(Item.Decoy));
        p.Respawned();
        Assert.Null(p.UseItem(Item.Decoy));
    }

    [Fact]
    public void Nothing_is_judged_before_the_ship_is_known()
    {
        var p = new AcPlayer();
        Assert.Null(p.UseItem(Item.Brick));
        p.PrizeTaken((int)Prize.Brick);
        Assert.Empty(p.Weapon(Enabled(), WeaponCodes.Bullet, 3, false, T(0), false, false));
    }

    // ---- trust ----

    [Fact]
    public void One_impossible_finding_is_forgiven_and_two_are_not()
    {
        AcConfig cfg = Enabled(("Action", 2), ("Cooldown", 0));
        AcPlayer p = Flying();
        Assert.True(p.Count(cfg, p.UseItem(Item.Thor)!.Value, T(1000)));
        Assert.Equal(50, p.Trust);
        Assert.True(p.Trust >= cfg.SpecTrust);
        Assert.True(p.Count(cfg, p.UseItem(Item.Thor)!.Value, T(1001)));
        Assert.Equal(0, p.Trust);
        Assert.True(p.Trust < cfg.KickTrust);
        // trust never goes below zero
        p.Count(cfg, p.UseItem(Item.Thor)!.Value, T(1002));
        Assert.Equal(0, p.Trust);
    }

    [Fact]
    public void Trust_recovers_and_a_benched_player_may_play_again()
    {
        AcConfig cfg = Enabled(("Action", 1), ("SpecTrust", 80), ("WeaponLevelWeight", 30), ("RecoverPerMinute", 60));
        AcPlayer p = Flying();
        p.Count(cfg, Shoot(p, cfg, WeaponCodes.Bullet, 3, 1000).Single(), T(1000));
        Assert.Equal(70, p.Trust);
        p.Benched = true;
        // 1 point a second: back to 80 after 10 s
        int seconds = 0;
        while (!p.Recover(cfg))
            seconds++;
        Assert.Equal(9, seconds);
        Assert.Equal(80, p.Trust);
        Assert.False(p.Benched);
        for (int i = 0; i < 100; i++)
            p.Recover(cfg);
        Assert.Equal(100, p.Trust);
    }

    [Fact]
    public void Recent_findings_are_kept_and_reset_clears_everything()
    {
        AcConfig cfg = Enabled(("Cooldown", 0), ("ItemWeight", 1));
        AcPlayer p = Flying();
        for (uint i = 0; i < 12; i++)
            p.Count(cfg, p.UseItem(Item.Thor)!.Value, T(i));
        Assert.Equal(10, p.Recent.Count);
        Assert.Equal(T(11), p.Recent[^1].At);
        p.Benched = true;
        p.Reset();
        Assert.Equal(100, p.Trust);
        Assert.False(p.Benched);
        Assert.Empty(p.Recent);
        Assert.Null(p.Limits);
    }

    // ---- SubspaceServer's own fast-bombing check ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("0")]
    [InlineData("None")]
    [InlineData("NONE")]
    [InlineData("none")]
    public void CheckFastBombing_off(string? value) =>
        Assert.Equal(FastBombing.None, NativeChecks.ParseCheckFastBombing(value));

    [Theory]
    [InlineData("1", FastBombing.Alert)]
    [InlineData("Alert", FastBombing.Alert)]
    [InlineData("FILTER", FastBombing.Filter)]
    [InlineData("kick", FastBombing.Kick)]
    [InlineData("7", FastBombing.Alert | FastBombing.Filter | FastBombing.Kick)]
    [InlineData("Alert, Kick", FastBombing.Alert | FastBombing.Kick)]
    public void CheckFastBombing_on(string value, FastBombing expected) =>
        Assert.Equal(expected, NativeChecks.ParseCheckFastBombing(value));

    [Theory]
    [InlineData("yes")]
    [InlineData("on")]
    [InlineData("Alert+Kick")]
    public void CheckFastBombing_unrecognised_is_null_for_a_warning(string value) =>
        Assert.Null(NativeChecks.ParseCheckFastBombing(value));
}
