namespace OpenSubSpace.Lua;

/// <summary>The sandbox's limits (spec page <c>lua-sandbox</c>).</summary>
public sealed record SandboxLimits
{
    /// <summary>VM instructions per call. The spec's budget is about 100 000.</summary>
    public long Instructions { get; init; } = 100_000;

    /// <summary>
    /// Bytes a call may allocate on top of what the script already holds. MoonSharp can't
    /// measure its heap, so this counts the .NET allocations made while the call runs plus an
    /// estimate of the data kept in the script's globals. That over-counts garbage, so it is
    /// set between the spec's MUST-allow (1 MiB) and MUST-stop (16 MiB) margins.
    /// </summary>
    public long MemoryBytes { get; init; } = 12L * 1024 * 1024;

    /// <summary>Longest string a guarded function builds: 1 MiB.</summary>
    public int StringBytes { get; init; } = 1024 * 1024;

    /// <summary>Longest pattern: 32 bytes.</summary>
    public int PatternBytes { get; init; } = 32;

    /// <summary>Longest subject for a pattern: 2 048 bytes.</summary>
    public int SubjectBytes { get; init; } = 2048;

    /// <summary>Highest pattern cost.</summary>
    public double PatternCost { get; init; } = 10_000_000;

    /// <summary>Largest chunk: 256 KiB.</summary>
    public int SourceBytes { get; init; } = 262_144;

    /// <summary>Timers active at once.</summary>
    public int Timers { get; init; } = 8;

    /// <summary>Shortest timer interval, ms.</summary>
    public int MinTimerMs { get; init; } = 10;

    /// <summary>CPU per script per second of host time, or <c>null</c> not to measure it.</summary>
    public TimeSpan? CpuPerSecond { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Overruns within <see cref="OverrunWindowMs"/> that disable the script.</summary>
    public int OverrunsToDisable { get; init; } = 3;

    /// <summary>Host time over which overruns are counted.</summary>
    public long OverrunWindowMs { get; init; } = 60_000;

    public static SandboxLimits Default { get; } = new();
}
