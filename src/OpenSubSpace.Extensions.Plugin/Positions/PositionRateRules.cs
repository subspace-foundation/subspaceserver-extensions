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
public readonly record struct RateRecipient(
    bool Granted,
    int Distance,
    int Xres,
    int Yres,
    bool Spectating = false,
    bool Turret = false,
    bool SeeAll = false,
    bool CatchUp = false);

/// <summary>
/// The relay rule of the position-rate page (subspace-extensions <c>position-rate</c> 0.1.0),
/// as oss-server applies it, free of any server API.
/// </summary>
/// <remarks>
/// A client granted <c>position_rate</c> sends positions more often than the arena's
/// <c>Misc:SendPositionDelay</c>. Its every update goes only to recipients that hold the grant
/// and see it up close (within <c>Xres + Yres</c>), spectate it, or ride it as a turret. Every
/// other recipient <c>Game</c> chose (classic clients, and radar-only ones) gets only the
/// updates that are due on the <see cref="PositionThinner"/>'s slot grid: about one per
/// classic interval, as if the sender were classic. Weapons and updates <c>Game</c> sends to
/// everyone are always due, so they are never thinned.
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

    /// <summary>Whether a recipient still gets a fast sender's packet that is not due.</summary>
    public static bool KeepNotDue(in RateRecipient r) =>
        r.CatchUp
        || r.SeeAll
        || (r.Granted && (r.Distance <= r.Xres + r.Yres || r.Spectating || r.Turret));
}
