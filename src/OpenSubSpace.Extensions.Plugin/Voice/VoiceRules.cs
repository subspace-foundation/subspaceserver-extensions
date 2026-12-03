namespace OpenSubSpace.Extensions.Plugin.Voice;

/// <summary>What happens to a <c>PLAY_REQ</c>.</summary>
public enum VoiceVerdict
{
    /// <summary>Broadcast <c>PLAY</c> to the arena's pack holders.</summary>
    Play,

    /// <summary>Answer the requester alone with <c>NACK</c> 1 (invalid clip).</summary>
    NackInvalidClip,

    /// <summary>Inside the rate interval: drop it without an answer.</summary>
    TooFast,
}

/// <summary>An arena's <c>[VoiceMenu]</c> settings.</summary>
/// <param name="Clips">Clip ids served, 1 to this (at most 255).</param>
/// <param name="Interval">Ticks (1/100 s) between counted requests from one player.</param>
public readonly record struct VoiceSettings(byte Clips, uint Interval)
{
    /// <summary>Clips when the arena doesn't set <c>VoiceMenu:Clips</c>.</summary>
    public const int DefaultClips = 3;

    /// <summary>The spec's one request per 2 seconds.</summary>
    public const int DefaultInterval = 200;

    public static VoiceSettings Default { get; } = new(DefaultClips, DefaultInterval);

    /// <summary>From the arena's config values, clamped as oss-server does.</summary>
    public static VoiceSettings From(int clips, int interval) =>
        new((byte)Math.Clamp(clips, 0, 255), (uint)Math.Max(interval, 0));
}

/// <summary>The voice module's rules, free of any server API (spec page <c>voice-menu</c>).</summary>
public static class VoiceRules
{
    /// <summary>
    /// Judges a request for <paramref name="clipId"/> at <paramref name="now"/> (server ticks),
    /// given when the player's last request was counted. Invalid clip ids count against the
    /// rate too, so <c>NACK</c>s can't be drawn faster than plays.
    /// </summary>
    /// <param name="lastCounted">When the player's last request was counted; updated unless too fast.</param>
    public static VoiceVerdict Judge(byte clipId, VoiceSettings settings, uint now, ref uint? lastCounted)
    {
        if (lastCounted is uint last && Since(now, last) < settings.Interval)
            return VoiceVerdict.TooFast;

        lastCounted = now;
        return clipId >= 1 && clipId <= settings.Clips ? VoiceVerdict.Play : VoiceVerdict.NackInvalidClip;
    }

    /// <summary>Ticks from <paramref name="then"/> to <paramref name="now"/> on the server's 31-bit tick clock.</summary>
    private static long Since(uint now, uint then) => (int)((now << 1) - (then << 1)) >> 1;
}
