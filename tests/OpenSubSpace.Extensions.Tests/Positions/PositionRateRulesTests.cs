using OpenSubSpace.Extensions.Plugin.Packs;
using OpenSubSpace.Extensions.Plugin.Positions;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Positions;

/// <summary>The grant and the relay rule of <c>position_rate</c>, free of the server.</summary>
public class PositionRateRulesTests
{
    // ---- the grant ----

    [Theory]
    [InlineData(2, 5, 5)]     // the zone's delay when the client offers a shorter one
    [InlineData(8, 5, 8)]     // the client's own when it is longer: a grant is never shorter than the offer
    [InlineData(5, 5, 5)]
    [InlineData(1, 1, 1)]
    [InlineData(2, 250, 100)] // at most 100 ticks
    [InlineData(100, 5, 100)]
    public void The_grant_is_the_longer_of_offer_and_zone_delay(int offered, int zone, int granted) =>
        Assert.Equal((byte)granted, PackPolicy.GrantPositionDelay((byte)offered, zone));

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A_zone_delay_of_zero_or_less_grants_nothing(int zone) =>
        Assert.Null(PackPolicy.GrantPositionDelay(2, zone));

    [Fact]
    public void Nothing_is_granted_without_an_offer() =>
        Assert.Null(PackPolicy.GrantPositionDelay(null, 5));

    [Fact]
    public void The_answer_to_CAPS_grants_the_rate_and_passes_the_offer_check()
    {
        var caps = new CapsBody(1, 1, new Capabilities { PositionRate = 2 }, []);
        byte[] capsFrame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, false, caps), FrameVia.Datagram);

        byte[]? ack = PackPolicy.AnswerCaps(capsFrame, caps, [], _ => { }, out ExtensionSession? session, positionDelay: PackPolicy.DefaultPositionDelay);

        Assert.NotNull(ack);
        Assert.Equal((byte)5, session!.Granted.PositionRate);
        Assert.Equal((byte)5, ExtCodec.CheckAck(capsFrame, ack).Caps.PositionRate);
    }

    [Fact]
    public void The_answer_to_CAPS_grants_no_rate_when_the_zone_turns_it_off()
    {
        var caps = new CapsBody(1, 1, new Capabilities { PositionRate = 2 }, []);
        byte[] capsFrame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, false, caps), FrameVia.Datagram);

        PackPolicy.AnswerCaps(capsFrame, caps, [], _ => { }, out ExtensionSession? session, positionDelay: 0);

        Assert.Null(session!.Granted.PositionRate);
    }

    // ---- the classic interval and what is always due ----

    [Theory]
    [InlineData(20, 20)]
    [InlineData(1, 1)]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(70000, 65535)]
    public void The_classic_interval_is_SendPositionDelay_with_0_as_10(int setting, int interval) =>
        Assert.Equal((ushort)interval, PositionRateRules.ClassicInterval(setting));

    [Theory]
    [InlineData(WeaponCodes.Null, false, false, false)]
    [InlineData(WeaponCodes.Bullet, false, false, true)]
    [InlineData(WeaponCodes.Bomb, false, false, true)]
    [InlineData(WeaponCodes.Null, true, false, true)]
    [InlineData(WeaponCodes.Null, false, true, true)]
    public void Weapons_flashes_and_safe_zone_transitions_are_always_due(WeaponCodes weapon, bool flash, bool safe, bool always) =>
        Assert.Equal(always, PositionRateRules.Always(weapon, flash, safe));

    // ---- who gets a packet that is not due ----

    private const int Near = 1000; // within 1024 + 768
    private const int Far = 3000;  // beyond it: radar only

    [Theory]
    [InlineData(true, Near, false, false, true)]   // granted and on screen: every update
    [InlineData(true, Far, false, false, false)]   // granted but radar only: thinned
    [InlineData(false, Near, false, false, false)] // classic on screen: thinned to the classic rate
    [InlineData(false, Far, false, false, false)]  // classic radar: thinned
    [InlineData(true, Far, true, false, true)]     // granted spectator of the sender
    [InlineData(false, Far, true, false, false)]   // classic spectator: the classic rate
    [InlineData(true, Far, false, true, true)]     // granted turret of the sender
    [InlineData(false, Near, false, true, false)]  // classic turret: the classic rate
    public void A_not_due_packet_goes_only_to_granted_recipients_up_close(bool granted, int distance, bool spectating, bool turret, bool keep) =>
        Assert.Equal(keep, PositionRateRules.KeepNotDue(new RateRecipient(granted, distance, 1024, 768, spectating, turret)));

    [Fact]
    public void The_screen_edge_counts_as_up_close()
    {
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(true, 1024 + 768, 1024, 768)));
        Assert.False(PositionRateRules.KeepNotDue(new RateRecipient(true, 1024 + 768 + 1, 1024, 768)));
    }

    [Fact]
    public void Catch_up_positions_and_see_all_bots_are_never_thinned()
    {
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(false, Far, 1024, 768, CatchUp: true)));
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(false, Far, 1024, 768, SeeAll: true)));
    }

    // ---- the cap on fast recipients ----

    [Theory]
    [InlineData(32, 32)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(70000, 65535)]
    public void The_cap_setting_is_clamped(int setting, int cap) =>
        Assert.Equal(cap, PositionRateRules.Recipients(setting));

    [Fact]
    public void The_cap_counts_only_granted_recipients_up_close_that_nothing_else_exempts()
    {
        Assert.True(PositionRateRules.Capped(new RateRecipient(true, 100, 1024, 768)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(false, 100, 1024, 768)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(true, Far, 1024, 768)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(true, 100, 1024, 768, Spectating: true)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(true, 100, 1024, 768, Turret: true)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(true, 100, 1024, 768, SeeAll: true)));
        Assert.False(PositionRateRules.Capped(new RateRecipient(true, 100, 1024, 768, CatchUp: true)));
    }

    [Fact]
    public void The_cutoff_keeps_the_nearest_with_ties_to_the_lower_id()
    {
        List<(int, int)> near = [(300, 1), (100, 9), (200, 4), (100, 3), (500, 2)];

        (int, int)? cutoff = PositionRateRules.Cutoff(near, 3);

        Assert.Equal((200, 4), cutoff);
        Assert.False(PositionRateRules.OverCap(100, 3, cutoff));
        Assert.False(PositionRateRules.OverCap(100, 9, cutoff));
        Assert.False(PositionRateRules.OverCap(200, 4, cutoff));
        Assert.True(PositionRateRules.OverCap(200, 5, cutoff));
        Assert.True(PositionRateRules.OverCap(300, 1, cutoff));
        Assert.True(PositionRateRules.OverCap(500, 2, cutoff));
    }

    [Fact]
    public void There_is_no_cutoff_with_room_under_the_cap_or_no_cap()
    {
        Assert.Null(PositionRateRules.Cutoff([(1, 1), (2, 2)], 2));
        Assert.Null(PositionRateRules.Cutoff([(1, 1), (2, 2), (3, 3)], 0));
        Assert.False(PositionRateRules.OverCap(Far, 99, null));
    }

    [Fact]
    public void A_recipient_over_the_cap_gets_only_due_updates_unless_something_else_keeps_it()
    {
        Assert.False(PositionRateRules.KeepNotDue(new RateRecipient(true, 100, 1024, 768, OverCap: true)));
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(true, 100, 1024, 768, Spectating: true, OverCap: true)));
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(true, 100, 1024, 768, Turret: true, OverCap: true)));
        Assert.True(PositionRateRules.KeepNotDue(new RateRecipient(true, 100, 1024, 768, SeeAll: true, OverCap: true)));
    }
}
