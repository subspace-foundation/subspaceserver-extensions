using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin.Positions;

/// <summary>
/// One recipient of a fast sender's position packet that is not due: everything the
/// position-rate relay rule looks at to decide whether it still gets the packet.
/// </summary>
/// <param name="Granted">The recipient holds a <c>position_rate</c> grant itself.</param>
/// <param name="Distance">From the sender to the recipient, as <c>Game</c> measures it.</param>
/// <param name="Xres">The recipient's screen width.</param>
/// <param name="Yres">The recipient's screen height.</param>
/// <param name="Spectating">The recipient is spectating the sender.</param>
/// <param name="Turret">The recipient is attached to the sender.</param>
/// <param name="SeeAll">The recipient sees every position packet (bots).</param>
/// <param name="CatchUp">The safe-zone positions a player is sent as it enters the game.</param>
/// <param name="OverCap">
/// The recipient is up close but not among the nearest <c>Extensions:PositionRateRecipients</c>
/// the sender's packet goes to (<see cref="PositionRateRules.Cutoff"/>).
/// </param>
public readonly record struct RateRecipient(
    bool Granted,
    int Distance,
    int Xres,
    int Yres,
    bool Spectating = false,
    bool Turret = false,
    bool SeeAll = false,
    bool CatchUp = false,
    bool OverCap = false);

/// <summary>
/// The relay rule of the position-rate page (subspace-extensions <c>position-rate</c> 0.2.0),
/// as oss-server applies it, free of any server API.
/// </summary>
/// <remarks>
/// <para>
/// A client granted <c>position_rate</c> sends positions more often than the arena's
/// <c>Misc:SendPositionDelay</c>. Its every update goes only to recipients that hold the grant
/// and see it up close (within <c>Xres + Yres</c>), spectate it, or ride it as a turret. Every
/// other recipient <c>Game</c> chose (classic clients, and radar-only ones) gets only the
/// updates that are due on the <see cref="PositionThinner"/>'s slot grid: about one per
/// classic interval, as if the sender were classic. Weapons and updates <c>Game</c> sends to
/// everyone are always due, so they are never thinned.
/// </para>
/// <para>
/// A zone may cap how many up-close recipients get a packet that is not due
/// (<c>Extensions:PositionRateRecipients</c>, default <see cref="DefaultRecipients"/>, 0 for no
/// cap): it keeps the nearest, ties going to the lower player id, and the rest get only the
/// due updates. Spectators of the sender and its turrets are never capped and don't count.
/// </para>
/// </remarks>
public static class PositionRateRules
{
    /// <summary>The classic interval used when an arena's <c>Misc:SendPositionDelay</c> is 0 or less.</summary>
    public const ushort DefaultClassicInterval = 10;

    /// <summary>An arena's classic interval from its <c>Misc:SendPositionDelay</c>, in ticks.</summary>
    public static ushort ClassicInterval(int sendPositionDelay) =>
        sendPositionDelay <= 0 ? DefaultClassicInterval : (ushort)Math.Min(sendPositionDelay, ushort.MaxValue);

    /// <summary>
    /// Whether a packet is always due: it carries a weapon (mines and proximity bombs
    /// included), a flash, or a safe-zone transition. <c>Game</c>'s random antiwarp share is
    /// not seen by advisors, so it is not counted.
    /// </summary>
    public static bool Always(WeaponCodes weapon, bool flash, bool safeZoneTransition) =>
        weapon != WeaponCodes.Null || flash || safeZoneTransition;

    /// <summary>How many up-close recipients get a fast sender's packet that is not due, by default.</summary>
    public const int DefaultRecipients = 32;

    /// <summary>A zone's cap from its <c>Extensions:PositionRateRecipients</c>: 0 (no cap) up to 65535.</summary>
    public static int Recipients(int setting) => Math.Clamp(setting, 0, ushort.MaxValue);

    /// <summary>Whether a recipient still gets a fast sender's packet that is not due.</summary>
    public static bool KeepNotDue(in RateRecipient r) =>
        r.CatchUp
        || r.SeeAll
        || (r.Granted && ((r.Distance <= r.Xres + r.Yres && !r.OverCap) || r.Spectating || r.Turret));

    /// <summary>
    /// Whether the cap counts a recipient: it would get the packet only for being granted and up
    /// close. Spectators, turrets, bots and a player catching up are exempt.
    /// </summary>
    public static bool Capped(in RateRecipient r) =>
        r.Granted && r.Distance <= r.Xres + r.Yres && !r.Spectating && !r.Turret && !r.SeeAll && !r.CatchUp;

    /// <summary>
    /// The last recipient kept, as (distance, player id), when <paramref name="near"/> (the
    /// <see cref="Capped"/> recipients, in any order) holds more than <paramref name="cap"/>;
    /// null when every one is kept. Sorts <paramref name="near"/>.
    /// </summary>
    public static (int Distance, int Id)? Cutoff(List<(int Distance, int Id)> near, int cap)
    {
        if (cap <= 0 || near.Count <= cap)
            return null;
        near.Sort();
        return near[cap - 1];
    }

    /// <summary>Whether a recipient at (distance, player id) is past the <see cref="Cutoff"/>.</summary>
    public static bool OverCap(int distance, int id, (int Distance, int Id)? cutoff) =>
        cutoff is { } c && (distance, id).CompareTo(c) > 0;
}
