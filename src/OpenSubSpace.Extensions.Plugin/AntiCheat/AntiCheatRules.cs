using SS.Packets.Game;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.AntiCheat;

/// <summary>A check that can find something. The order is the weight array's.</summary>
public enum Check
{
    /// <summary>The client's clock runs fast (a timer speed hack).</summary>
    Clock,

    /// <summary>Weapons fired faster than the ship allows.</summary>
    FireRate,

    /// <summary>A weapon level above the ship's maximum.</summary>
    WeaponLevel,

    /// <summary>Too many position packets.</summary>
    Flood,

    /// <summary>An item (repel, burst, decoy, thor, brick) used that the ship can't hold.</summary>
    Item,
}

/// <summary>
/// SubspaceServer's <c>Misc:CheckFastBombing</c> flags (its own enum is private to its game
/// module), read the way its config manager reads an enum.
/// </summary>
[Flags]
public enum FastBombing
{
    None = 0,
    Alert = 1,
    Filter = 2,
    Kick = 4,
}

/// <summary>Whether SubspaceServer checks fast bombing in an arena.</summary>
public static class NativeChecks
{
    /// <summary>
    /// Reads <c>Misc:CheckFastBombing</c> as SubspaceServer does: a number or flag names
    /// (comma-separated), ignoring case; unset is <see cref="FastBombing.None"/>. A value it
    /// can't parse is <see cref="FastBombing.None"/> to the server too, and comes back here as
    /// null so the caller can warn. The check is on for any non-zero value.
    /// </summary>
    public static FastBombing? ParseCheckFastBombing(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? FastBombing.None
            : Enum.TryParse(value, ignoreCase: true, out FastBombing parsed) ? parsed : null;
}

/// <summary>Names for logs and <c>?trust</c>, as oss-server prints them.</summary>
public static class CheckNames
{
    public static string Name(this Check check) => check switch
    {
        Check.Clock => "clock",
        Check.FireRate => "fire rate",
        Check.WeaponLevel => "weapon level",
        Check.Flood => "flood",
        Check.Item => "item",
        _ => check.ToString(),
    };

    /// <summary>What the player is told when this check moves them to spectator mode.</summary>
    public static string PlayerReason(this Check check, string detail) => check switch
    {
        Check.Clock => $"Your computer's clock is running fast ({detail}), which looks like a speed hack to the server. Fixing the clock fixes this; staff can help.",
        _ => $"You have been moved to spectator mode by the anti-cheat checks ({check.Name()}).",
    };
}

/// <summary>
/// An arena's <c>[AntiCheat]</c> settings, with oss-server's names and defaults. Times are
/// in ticks (1/100 s).
/// </summary>
public sealed record AcConfig
{
    public const int FullTrust = 100;

    /// <summary>Run the checks at all (<c>Enabled</c>, default 0).</summary>
    public bool Enabled { get; init; }

    /// <summary>0 log only, 1 spec, 2 spec and kick (<c>Action</c>, default 0).</summary>
    public int Action { get; init; }

    public int SpecTrust { get; init; } = 40;
    public int KickTrust { get; init; } = 10;
    public int RecoverPerMinute { get; init; } = 10;

    /// <summary>A check counts at most once per this many ticks (<c>Cooldown</c>, in seconds).</summary>
    public int Cooldown { get; init; } = 500;

    /// <summary>Clock window, ticks (<c>ClockWindow</c>, in seconds, at least 5).</summary>
    public int ClockWindow { get; init; } = 2000;

    /// <summary>Drifting windows in a row before the clock check counts.</summary>
    public int ClockWindows { get; init; } = 2;

    /// <summary>Allowed clock speed-up as a fraction (<c>ClockDrift</c>, percent).</summary>
    public double ClockDrift { get; init; } = 0.05;

    /// <summary>Ticks forgiven on fire delays (<c>FireDelaySlack</c>).</summary>
    public int FireSlack { get; init; } = 2;

    /// <summary>Position packets a second allowed (<c>MaxPositionsPerSecond</c>).</summary>
    public int MaxPositions { get; init; } = 100;

    /// <summary>Trust lost per finding, indexed by <see cref="Check"/>.</summary>
    public IReadOnlyList<int> Weights { get; init; } = [30, 10, 25, 10, 50];

    public int Weight(Check check) => Math.Max(Weights[(int)check], 0);

    /// <summary>Reads <c>[AntiCheat]</c> through <paramref name="get"/> (key, default → value).</summary>
    public static AcConfig Load(Func<string, int, int> get) => new()
    {
        Enabled = get("Enabled", 0) != 0,
        Action = Math.Clamp(get("Action", 0), 0, 2),
        SpecTrust = get("SpecTrust", 40),
        KickTrust = get("KickTrust", 10),
        RecoverPerMinute = Math.Max(get("RecoverPerMinute", 10), 0),
        Cooldown = Math.Max(get("Cooldown", 5), 0) * 100,
        ClockWindow = Math.Max(get("ClockWindow", 20), 5) * 100,
        ClockWindows = Math.Max(get("ClockWindows", 2), 1),
        ClockDrift = Math.Max(get("ClockDrift", 5), 1) / 100.0,
        FireSlack = Math.Max(get("FireDelaySlack", 2), 0),
        MaxPositions = Math.Max(get("MaxPositionsPerSecond", 100), 0),
        Weights =
        [
            // indexed by Check: the order is the enum's
            get("ClockWeight", 30),
            get("FireRateWeight", 10),
            get("WeaponLevelWeight", 25),
            get("FloodWeight", 10),
            get("ItemWeight", 50),
        ],
    };

    /// <summary>Seconds until trust climbs back to <paramref name="target"/>; null if it never does.</summary>
    public int? SecondsUntil(int trust, int target) =>
        RecoverPerMinute > 0 ? Math.Max(target - trust, 0) * 60 / RecoverPerMinute : null;
}

/// <summary>The counted items the item check follows.</summary>
public enum Item
{
    Repel,
    Burst,
    Decoy,
    Thor,
    Brick,
}

/// <summary>What the server knows about a ship from its (effective) client settings.</summary>
public sealed record ShipLimits
{
    /// <summary>The lower of <c>BulletFireDelay</c> and <c>MultiFireDelay</c>.</summary>
    public int BulletDelay { get; init; }
    public int BombDelay { get; init; }
    public int MineDelay { get; init; }
    public int MaxGuns { get; init; }
    public int MaxBombs { get; init; }

    /// <summary><c>Soccer:UseFlagger</c>: ball carriers get the flagger upgrades too.</summary>
    public bool UseFlagger { get; init; }

    /// <summary>Spawning hands out random prizes the server can't replay.</summary>
    public bool RandomSpawn { get; init; }

    /// <summary><c>PrizeShareLimit</c>: teammates under this bounty share a green.</summary>
    public int PrizeShareLimit { get; init; }

    /// <summary>Initial count per <see cref="Item"/>.</summary>
    public IReadOnlyList<int> Initial { get; init; } = [0, 0, 0, 0, 0];

    /// <summary>Maximum count per <see cref="Item"/>.</summary>
    public IReadOnlyList<int> Max { get; init; } = [0, 0, 0, 0, 0];

    private static readonly string[] ItemKeys = ["Repel", "Burst", "Decoy", "Thor", "Brick"];

    /// <summary>
    /// Reads a ship through <paramref name="ship"/> (key in the ship's section, e.g.
    /// <c>BulletFireDelay</c>) and <paramref name="arena"/> (<c>Section:Key</c>).
    /// </summary>
    public static ShipLimits Read(Func<string, int> ship, Func<string, int> arena)
    {
        int prizeWeights = 0;
        foreach (string w in PrizeWeightKeys)
            prizeWeights += Math.Max(arena($"PrizeWeight:{w}"), 0);
        return new ShipLimits
        {
            BulletDelay = Math.Min(ship("BulletFireDelay"), ship("MultiFireDelay")),
            BombDelay = ship("BombFireDelay"),
            MineDelay = ship("LandmineFireDelay"),
            MaxGuns = ship("MaxGuns"),
            MaxBombs = ship("MaxBombs"),
            UseFlagger = arena("Soccer:UseFlagger") != 0,
            RandomSpawn = ship("InitialBounty") > 0 && prizeWeights > 0,
            PrizeShareLimit = ship("PrizeShareLimit"),
            Initial = [.. ItemKeys.Select(k => Math.Max(ship($"Initial{k}"), 0))],
            Max = [.. ItemKeys.Select(k => Math.Max(ship($"{k}Max"), 0))],
        };
    }

    /// <summary>The <c>[PrizeWeight]</c> keys.</summary>
    public static readonly string[] PrizeWeightKeys =
    [
        "QuickCharge", "Energy", "Rotation", "Stealth", "Cloak", "XRadar", "Warp", "Gun", "Bomb",
        "BouncingBullets", "Thruster", "TopSpeed", "Recharge", "Glue", "MultiFire", "Proximity",
        "AllWeapons", "Shields", "Shrapnel", "AntiWarp", "Repel", "Burst", "Decoy", "Thor",
        "MultiPrize", "Brick", "Rocket", "Portal",
    ];

    /// <summary>
    /// The item bound a ship spawns with: exact when spawning is deterministic, otherwise every
    /// item at its maximum (the initial count when that is higher).
    /// </summary>
    public int[] SpawnBound() =>
        [.. Initial.Select((n, i) => RandomSpawn ? Math.Max(Max[i], n) : n)];
}

/// <summary>A finding a check made, before cooldown and trust.</summary>
public readonly record struct Finding(Check Check, string Detail);

/// <summary>
/// One player's anti-cheat state and the physics-free checks of oss-server's
/// <c>anticheat</c> module. Not thread-safe: the module locks it.
/// </summary>
public sealed class AcPlayer
{
    /// <summary>Trust lost, in thousandths of a point.</summary>
    public long LostMilli { get; private set; }

    /// <summary>Kept out of ships until trust is back above <c>SpecTrust</c>.</summary>
    public bool Benched { get; set; }

    /// <summary>The last findings that counted, newest last (at most 10).</summary>
    public List<(ServerTick At, Check Check, string Detail)> Recent { get; } = [];

    public int Trust => AcConfig.FullTrust - (int)((LostMilli + 999) / 1000);

    /// <summary>The ship's limits, while it has some (null in spec, or until first seen).</summary>
    public ShipLimits? Limits { get; set; }

    /// <summary>Upper bound per <see cref="Item"/> on what the ship holds; null until it has limits.</summary>
    public int[]? Bound { get; set; }

    private (ServerTick Server, ServerTick Client)? _clockStart;
    private int _clockStreak;
    private readonly ServerTick?[] _lastShot = new ServerTick?[3];
    private ServerTick _secondStart;
    private int _secondCount;
    private readonly ServerTick?[] _lastHit = new ServerTick?[Enum.GetValues<Check>().Length];

    /// <summary>Forgets everything: <c>?trust -r</c>.</summary>
    public void Reset()
    {
        LostMilli = 0;
        Benched = false;
        Recent.Clear();
        Limits = null;
        Bound = null;
        _clockStart = null;
        _clockStreak = 0;
        Array.Clear(_lastShot);
        _secondCount = 0;
        Array.Clear(_lastHit);
    }

    /// <summary>A new ship (or spectator mode): its limits, shots and items start again.</summary>
    public void ShipChanged()
    {
        Limits = null;
        Bound = null;
        Array.Clear(_lastShot);
    }

    /// <summary>Entering an arena: as a ship change, and the clock window starts again.</summary>
    public void EnteredArena()
    {
        ShipChanged();
        _clockStart = null;
        _clockStreak = 0;
    }

    /// <summary>Sets the ship's limits, and its item bound if it has none yet.</summary>
    public void SetLimits(ShipLimits limits)
    {
        Limits = limits;
        Bound ??= limits.SpawnBound();
    }

    /// <summary>A respawn or ship reset: the ship holds what it spawns with again.</summary>
    public void Respawned() => Bound = Limits?.SpawnBound();

    /// <summary>
    /// A prize the server saw (a green, a kill green, a teammate's shared green). A negative
    /// <paramref name="prize"/> is the bad version. A multiprize makes every item unknown again.
    /// </summary>
    public void PrizeTaken(int prize)
    {
        if (Limits is not ShipLimits lim || Bound is not int[] b)
            return;
        if (Math.Abs(prize) == (int)Prize.Multiprize)
        {
            for (int i = 0; i < b.Length; i++)
                b[i] = Math.Max(b[i], lim.Max[i]);
            return;
        }
        Item? item = (Prize)Math.Abs(prize) switch
        {
            Prize.Repel => Item.Repel,
            Prize.Burst => Item.Burst,
            Prize.Decoy => Item.Decoy,
            Prize.Thor => Item.Thor,
            Prize.Brick => Item.Brick,
            _ => null,
        };
        if (item is Item it)
        {
            int i = (int)it;
            b[i] = prize < 0 ? Math.Max(b[i] - 1, 0) : Math.Min(b[i] + 1, Math.Max(lim.Max[i], b[i]));
        }
    }

    /// <summary>Flood: counts one position packet; a finding on the first one over the limit.</summary>
    public Finding? Position(AcConfig cfg, ServerTick now)
    {
        if (now - _secondStart >= 100 || now - _secondStart < 0)
        {
            _secondStart = now;
            _secondCount = 0;
        }
        _secondCount++;
        return _secondCount == cfg.MaxPositions + 1
            ? new Finding(Check.Flood, $"more than {cfg.MaxPositions} position packets in a second")
            : null;
    }

    /// <summary>
    /// The clock check: the client's elapsed time against the server's over each window.
    /// Returns the client's speed ratio once <c>ClockWindows</c> windows in a row drifted.
    /// A timestamp that went backwards starts a new window.
    /// </summary>
    public double? Clock(AcConfig cfg, ServerTick now, ServerTick time)
    {
        if (_clockStart is not (ServerTick s0, ServerTick c0))
        {
            _clockStart = (now, time);
            return null;
        }
        int server = now - s0;
        if (server < cfg.ClockWindow)
            return null;
        _clockStart = (now, time);
        int client = time - c0;
        if (client < 0)
        {
            _clockStreak = 0;
            return null;
        }
        double ratio = (double)client / server;
        if (ratio > 1.0 + cfg.ClockDrift)
        {
            _clockStreak++;
            return _clockStreak >= cfg.ClockWindows ? ratio : null;
        }
        _clockStreak = 0;
        return null;
    }

    /// <summary>The clock finding, if <see cref="Clock"/> found one.</summary>
    public Finding? ClockFinding(AcConfig cfg, ServerTick now, ServerTick time) =>
        Clock(cfg, now, time) is double r
            ? new Finding(Check.Clock, $"{(r - 1.0) * 100.0:F1}% ahead of the server's clock")
            : null;

    /// <summary>
    /// Weapon level and fire rate for one packet's weapon. <paramref name="flagger"/>: carrying a
    /// flag, or a ball with <c>Soccer:UseFlagger</c>. Bombs and mines are left out of the fire
    /// rate check when <paramref name="nativeBombCheck"/> (SubspaceServer's own
    /// <c>Misc:CheckFastBombing</c> is on). Items are judged by <see cref="UseItem"/>.
    /// </summary>
    public List<Finding> Weapon(
        AcConfig cfg, WeaponCodes type, int level, bool alternate, ServerTick time, bool flagger, bool nativeBombCheck)
    {
        var found = new List<Finding>();
        if (Limits is not ShipLimits lim)
            return found;
        (int cls, int max, int delay) = type switch
        {
            WeaponCodes.Bullet or WeaponCodes.BounceBullet => (0, lim.MaxGuns, lim.BulletDelay),
            WeaponCodes.Bomb or WeaponCodes.ProxBomb when alternate => (2, lim.MaxBombs, lim.MineDelay),
            WeaponCodes.Bomb or WeaponCodes.ProxBomb => (1, lim.MaxBombs, lim.BombDelay),
            _ => (-1, 0, 0),
        };
        if (cls < 0)
            return found;

        int shown = level + 1;
        if (shown > max + (flagger ? 1 : 0))
            found.Add(new Finding(Check.WeaponLevel, $"level {shown} weapon (type {(int)type}) on a ship allowing {max}"));

        if (cls != 0 && nativeBombCheck)
            return found;
        // a duplicated packet carries the same timestamp: not a second shot
        if (_lastShot[cls] == time)
            return found;
        ServerTick? last = _lastShot[cls];
        _lastShot[cls] = time;
        if (last is ServerTick t)
        {
            int gap = time - t;
            if (gap >= 0 && gap < Math.Max(delay - cfg.FireSlack, 0))
                found.Add(new Finding(Check.FireRate, $"fired {gap} ticks after the last shot; the ship allows {delay}"));
        }
        return found;
    }

    /// <summary>An item used: a finding if the bound says the ship can't hold one, else one fewer.</summary>
    public Finding? UseItem(Item item)
    {
        if (Bound is not int[] b)
            return null;
        int i = (int)item;
        if (b[i] == 0)
            return new Finding(Check.Item, $"used a {item.ToString().ToLowerInvariant()} the ship can't hold");
        b[i]--;
        return null;
    }

    /// <summary>
    /// Counts a finding unless its check counted within <c>Cooldown</c>: lowers trust by the
    /// check's weight and remembers it. False when the cooldown swallowed it.
    /// </summary>
    public bool Count(AcConfig cfg, Finding finding, ServerTick now)
    {
        int c = (int)finding.Check;
        if (_lastHit[c] is ServerTick t && now - t < cfg.Cooldown && now - t >= 0)
            return false;
        _lastHit[c] = now;
        LostMilli = Math.Min(LostMilli + cfg.Weight(finding.Check) * 1000L, AcConfig.FullTrust * 1000L);
        Recent.Add((now, finding.Check, finding.Detail));
        if (Recent.Count > 10)
            Recent.RemoveAt(0);
        return true;
    }

    /// <summary>
    /// One second of recovery: a sixtieth of <c>RecoverPerMinute</c>. True when this let a
    /// benched player play again.
    /// </summary>
    public bool Recover(AcConfig cfg)
    {
        LostMilli = Math.Max(LostMilli - cfg.RecoverPerMinute * 1000L / 60, 0);
        if (Benched && Trust >= cfg.SpecTrust)
        {
            Benched = false;
            return true;
        }
        return false;
    }
}
