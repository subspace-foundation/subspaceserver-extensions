using OpenSubSpace.Extensions.Plugin.Voice;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Voice;

public class VoiceRulesTests
{
    private static readonly VoiceSettings Three = VoiceSettings.Default;

    [Fact]
    public void The_defaults_are_three_clips_and_one_request_per_two_seconds()
    {
        Assert.Equal(3, Three.Clips);
        Assert.Equal(200u, Three.Interval);
    }

    [Fact]
    public void A_first_request_for_a_served_clip_plays()
    {
        uint? last = null;
        Assert.Equal(VoiceVerdict.Play, VoiceRules.Judge(1, Three, 1000, ref last));
        Assert.Equal(1000u, last);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(255)]
    public void A_clip_past_the_arenas_count_is_nacked_and_counts_against_the_rate(byte clip)
    {
        uint? last = null;
        Assert.Equal(VoiceVerdict.NackInvalidClip, VoiceRules.Judge(clip, Three, 1000, ref last));
        Assert.Equal(1000u, last);
        Assert.Equal(VoiceVerdict.TooFast, VoiceRules.Judge(1, Three, 1050, ref last));
    }

    [Fact]
    public void Requests_inside_the_interval_are_dropped_and_not_counted()
    {
        uint? last = null;
        VoiceRules.Judge(1, Three, 1000, ref last);

        Assert.Equal(VoiceVerdict.TooFast, VoiceRules.Judge(2, Three, 1001, ref last));
        Assert.Equal(VoiceVerdict.TooFast, VoiceRules.Judge(4, Three, 1199, ref last));
        Assert.Equal(1000u, last); // spam doesn't push the window out
        Assert.Equal(VoiceVerdict.Play, VoiceRules.Judge(2, Three, 1200, ref last));
        Assert.Equal(1200u, last);
    }

    [Fact]
    public void The_rate_survives_the_tick_clock_wrapping()
    {
        uint? last = 0x7fff_fff0; // ticks are 31 bits
        Assert.Equal(VoiceVerdict.TooFast, VoiceRules.Judge(1, Three, 0x0000_0010, ref last));
        Assert.Equal(VoiceVerdict.Play, VoiceRules.Judge(1, Three, 0x0000_00c0, ref last));
    }

    [Fact]
    public void Settings_are_clamped_like_oss_server()
    {
        Assert.Equal(new VoiceSettings(255, 200), VoiceSettings.From(1000, 200));
        Assert.Equal(new VoiceSettings(0, 0), VoiceSettings.From(-5, -1));

        uint? last = null;
        var none = VoiceSettings.From(0, 200);
        Assert.Equal(VoiceVerdict.NackInvalidClip, VoiceRules.Judge(1, none, 5, ref last));
    }

    [Fact]
    public void An_interval_of_zero_turns_the_limit_off()
    {
        uint? last = null;
        var unlimited = VoiceSettings.From(3, 0);
        Assert.Equal(VoiceVerdict.Play, VoiceRules.Judge(1, unlimited, 5, ref last));
        Assert.Equal(VoiceVerdict.Play, VoiceRules.Judge(1, unlimited, 5, ref last));
    }
}
