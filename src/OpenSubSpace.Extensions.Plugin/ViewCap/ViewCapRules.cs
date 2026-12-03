using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin.ViewCap;

/// <summary>
/// An arena's view cap: <c>Misc:MaxViewWidth</c> and <c>Misc:MaxViewHeight</c>, in game
/// pixels. 0 on an axis means no cap on that axis, and is the default.
/// </summary>
/// <param name="Width">The widest view relayed, or 0 for no cap.</param>
/// <param name="Height">The tallest view relayed, or 0 for no cap.</param>
public readonly record struct ArenaViewCap(ushort Width, ushort Height)
{
    /// <summary>No cap: SubspaceServer's relay, untouched.</summary>
    public static ArenaViewCap None { get; } = default;

    /// <summary>Whether either axis is capped.</summary>
    public bool IsSet => Width > 0 || Height > 0;

    /// <summary>
    /// From the arena's config values, as oss-server reads them (<c>clientset::view_cap</c>):
    /// negative values mean no cap and values above 65535 are clamped to it.
    /// </summary>
    public static ArenaViewCap From(int width, int height) =>
        new((ushort)Math.Clamp(width, 0, ushort.MaxValue), (ushort)Math.Clamp(height, 0, ushort.MaxValue));

    /// <summary>
    /// The part of a <paramref name="xres"/> by <paramref name="yres"/> screen the arena lets a
    /// client see: what the position relay treats as its screen (oss-server <c>game::ViewCap</c>).
    /// </summary>
    public (int Width, int Height) Effective(int xres, int yres) =>
        (Width > 0 ? Math.Min(xres, (int)Width) : xres, Height > 0 ? Math.Min(yres, (int)Height) : yres);
}

/// <summary>
/// The arena settings the relay range depends on, as SubspaceServer's <c>Game</c> module
/// reads them (<c>Net:BulletPixels</c>, <c>Net:WeaponPixels</c>, <c>Net:PositionExtraPixels</c>,
/// <c>Net:AntiwarpSendPercent</c>).
/// </summary>
public sealed record RelaySettings(int BulletPixels, int WeaponPixels, int PositionPixels, int AntiwarpSendPercent)
{
    /// <summary>SubspaceServer's defaults for the four settings.</summary>
    public static RelaySettings Default { get; } = new(1500, 2000, 8000, 5);

    /// <summary>SubspaceServer's <c>Constants.RandMax</c>: rolls are 0 to this.</summary>
    public const int RandMax = 0x7fff;

    /// <summary>The roll below which an antiwarp position goes to everyone (Game's <c>SendAnti</c>).</summary>
    public int SendAnti => RandMax / 100 * AntiwarpSendPercent;

    /// <summary>
    /// How far a <paramref name="weapon"/> is relayed whatever the recipient's screen, as in
    /// <c>Game</c>: bullets <c>BulletPixels</c>, thors 30000, the rest <c>WeaponPixels</c>.
    /// </summary>
    public int WeaponRange(WeaponCodes weapon) => weapon switch
    {
        WeaponCodes.Bullet or WeaponCodes.BounceBullet => BulletPixels,
        WeaponCodes.Thor => 30000,
        _ => WeaponPixels,
    };
}

/// <summary>
/// One position packet on its way from a sender to a recipient: everything SubspaceServer's
/// <c>Game</c> relay looks at to decide whether to send it.
/// </summary>
/// <param name="Distance">From the sender to the recipient, as <c>Game</c> measures it (<see cref="ViewCapRules.Hypot"/>).</param>
/// <param name="Xres">The recipient's screen width.</param>
/// <param name="Yres">The recipient's screen height.</param>
/// <param name="Weapon">The weapon in the packet, if any.</param>
/// <param name="MineOrProx">A bomb or proximity bomb fired as a mine: sent to everyone.</param>
/// <param name="Antiwarp">The sender's antiwarp is on (after <c>Game</c>'s safe-zone rule).</param>
/// <param name="Flash">The packet carries a flash (warp, portal): sent to everyone.</param>
/// <param name="SafeZoneTransition">The sender entered or left a safe zone with this packet: sent to everyone.</param>
/// <param name="SeeAll">The recipient sees every position packet (bots).</param>
/// <param name="Spectating">The recipient is spectating the sender.</param>
/// <param name="Turret">The recipient is attached to the sender.</param>
/// <param name="CatchUp">Not range-gated by <c>Game</c>: the safe-zone positions a player is sent as it enters the game.</param>
/// <param name="RadarRoll">This packet's radar-share roll, 0 to <see cref="RelaySettings.RandMax"/>.</param>
/// <param name="AntiRoll">This packet's antiwarp-share roll, 0 to <see cref="RelaySettings.RandMax"/>.</param>
public readonly record struct RelayCase(
    int Distance,
    int Xres,
    int Yres,
    WeaponCodes Weapon = WeaponCodes.Null,
    bool MineOrProx = false,
    bool Antiwarp = false,
    bool Flash = false,
    bool SafeZoneTransition = false,
    bool SeeAll = false,
    bool Spectating = false,
    bool Turret = false,
    bool CatchUp = false,
    int RadarRoll = 0,
    int AntiRoll = RelaySettings.RandMax);

/// <summary>The view cap's relay rule, free of any server API.</summary>
/// <remarks>
/// SubspaceServer's <c>Game</c> sends a position packet to a recipient when the sender is
/// within <c>Xres + Yres</c> of it (or a weapon's range), or for a reason that has nothing to
/// do with the recipient's screen: mines, flashes, safe-zone transitions and a share of
/// antiwarp positions go to everyone; spectators and turrets of the sender always get it;
/// bots that see all positions get it; a share of the rest goes out as radar positions.
/// The cap only narrows the screen part. A packet <c>Game</c> already chose to send is
/// dropped when the recipient is beyond the capped range but within its real one, and none
/// of the other reasons holds. The radar and antiwarp shares are random in <c>Game</c>; the
/// cap rolls its own at the same odds, so a far packet still reaches a capped client as
/// often as it reaches a client whose window is the cap's size.
/// </remarks>
public static class ViewCapRules
{
    /// <summary>Whether to drop a packet <c>Game</c> decided to send.</summary>
    public static bool ShouldDrop(ArenaViewCap cap, RelaySettings settings, in RelayCase c)
    {
        if (!cap.IsSet)
            return false;

        (int w, int h) = cap.Effective(c.Xres, c.Yres);
        int capped = w + h;
        int uncapped = c.Xres + c.Yres;
        if (c.Weapon != WeaponCodes.Null)
        {
            int weaponRange = settings.WeaponRange(c.Weapon);
            capped = Math.Max(weaponRange, capped);
            uncapped = Math.Max(weaponRange, uncapped);
        }

        // In range of the capped screen, or sent by Game for a reason other than range.
        if (c.Distance <= capped || c.Distance > uncapped)
            return false;

        if (c.SeeAll || c.Spectating || c.Turret || c.CatchUp)
            return false;
        if (c.MineOrProx || c.Flash || c.SafeZoneTransition)
            return false;
        if (c.Weapon == WeaponCodes.Null && c.Antiwarp && c.AntiRoll < settings.SendAnti)
            return false;
        if (c.Weapon == WeaponCodes.Null && RadarShare(c.Distance, settings.PositionPixels, c.RadarRoll))
            return false;

        return true;
    }

    /// <summary><c>Game</c>'s radar share: whether a packet <paramref name="distance"/> away goes out as a radar position.</summary>
    public static bool RadarShare(int distance, int positionPixels, int roll) =>
        distance < positionPixels
        && roll > ((double)distance / positionPixels * RelaySettings.RandMax + 1d);

    /// <summary><c>Game</c>'s distance: an integer hypotenuse, three Newton steps from a first guess.</summary>
    public static int Hypot(int dx, int dy)
    {
        uint dd = (uint)((dx * dx) + (dy * dy));

        if (dx < 0) dx = -dx;
        if (dy < 0) dy = -dy;

        uint r = (uint)((dx > dy) ? (dx + (dy >> 1)) : (dy + (dx >> 1)));
        if (r == 0)
            return 0;

        r = (dd / r + r) >> 1;
        r = (dd / r + r) >> 1;
        r = (dd / r + r) >> 1;
        return (int)r;
    }
}
