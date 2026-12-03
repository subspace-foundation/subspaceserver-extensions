namespace OpenSubSpace.Lua;

/// <summary>Something a script asked its host to do, in the order it asked.</summary>
public abstract record ScriptEffect;

/// <summary><c>print</c>: a line for the script log.</summary>
public sealed record PrintEffect(string Line) : ScriptEffect;

/// <summary><c>server.send</c>: DATA on the module's pack, to a player id or <c>"arena"</c>.</summary>
public sealed record SendEffect(SendTarget To, byte[] Payload) : ScriptEffect;

/// <summary><c>server.message</c>: a private message.</summary>
public sealed record MessageEffect(int To, string Text) : ScriptEffect;

/// <summary><c>server.arena_message</c>: an arena message.</summary>
public sealed record ArenaMessageEffect(string Text) : ScriptEffect;

/// <summary>An event handler failed; the event went on to the next handler.</summary>
public sealed record HandlerErrorEffect(OutcomeKind Kind, string? Message) : ScriptEffect;

/// <summary>A player id, or everyone in the module's arena who holds the pack.</summary>
public readonly record struct SendTarget(int? Pid)
{
    public static SendTarget Arena { get; } = new((int?)null);

    public bool IsArena => Pid is null;

    public override string ToString() => Pid is int p ? p.ToString() : "arena";
}
