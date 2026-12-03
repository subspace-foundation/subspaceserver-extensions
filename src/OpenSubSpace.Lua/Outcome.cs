using MoonSharp.Interpreter;

namespace OpenSubSpace.Lua;

/// <summary>How a call ended (spec page <c>lua-sandbox</c>, "Outcomes").</summary>
public enum OutcomeKind
{
    /// <summary>The call returned values.</summary>
    Values,

    /// <summary>The source did not compile.</summary>
    Syntax,

    /// <summary>The main chunk is over the source size limit.</summary>
    SourceTooLarge,

    /// <summary>An error the script raised or caused and did not catch.</summary>
    Runtime,

    /// <summary>A string, pattern, timer or API limit was hit and not caught.</summary>
    Limit,

    /// <summary>The instruction budget ran out.</summary>
    Budget,

    /// <summary>The memory cap was hit.</summary>
    Memory,

    /// <summary>The script is not running, so nothing was called.</summary>
    Disabled,
}

/// <summary>The outcome of one call into a script.</summary>
public sealed record LuaOutcome(OutcomeKind Kind, IReadOnlyList<DynValue> Values, string? Message = null)
{
    public static LuaOutcome Empty { get; } = new(OutcomeKind.Values, []);

    public static LuaOutcome Ok(IReadOnlyList<DynValue> values) => new(OutcomeKind.Values, values);

    public static LuaOutcome Error(OutcomeKind kind, string? message = null) => new(kind, [], message);

    public bool IsError => Kind != OutcomeKind.Values;

    /// <summary>The spec's name for the outcome class (<c>runtime</c>, <c>budget</c>, ...).</summary>
    public string ClassName => Kind switch
    {
        OutcomeKind.Values => "values",
        OutcomeKind.Syntax => "syntax",
        OutcomeKind.SourceTooLarge => "source_too_large",
        OutcomeKind.Runtime => "runtime",
        OutcomeKind.Limit => "limit",
        OutcomeKind.Budget => "budget",
        OutcomeKind.Memory => "memory",
        OutcomeKind.Disabled => "disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };

    /// <summary>A call that ends this way counts as an overrun.</summary>
    public bool IsOverrun => Kind is OutcomeKind.Budget or OutcomeKind.Memory;
}
