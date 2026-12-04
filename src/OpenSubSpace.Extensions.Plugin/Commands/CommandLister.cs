using System.Reflection;
using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin.Commands;

/// <summary>
/// Builds a player's <c>CMD_LIST</c> from the registered commands: only those the player may
/// run now in their arena, by the same capability check SubspaceServer's command manager
/// makes when one is typed.
/// </summary>
public static class CommandLister
{
    /// <summary>The targets of a command typed in public chat (capability <c>cmd_&lt;name&gt;</c>).</summary>
    public const CommandTargets PublicWays = CommandTargets.None | CommandTargets.Arena;

    /// <summary>The targets of a command sent to a player or a team (<c>privcmd_&lt;name&gt;</c>).</summary>
    public const CommandTargets PrivateWays = CommandTargets.Player | CommandTargets.Team;

    /// <summary>
    /// The list for a player in <paramref name="arena"/>, sorted by name.
    /// <paramref name="may"/> answers the capability check for a capability name
    /// (<c>cmd_&lt;name&gt;</c> or <c>privcmd_&lt;name&gt;</c>, with the name as registered).
    /// </summary>
    public static List<CommandEntry> Build(IEnumerable<RegisteredCommand> registered, Arena? arena, Func<string, bool> may)
    {
        ArgumentNullException.ThrowIfNull(registered);
        ArgumentNullException.ThrowIfNull(may);

        // The command manager runs every handler registered under a name for all arenas or
        // for the player's arena, so they are one command.
        var byName = new Dictionary<string, List<RegisteredCommand>>(StringComparer.OrdinalIgnoreCase);
        foreach (RegisteredCommand c in registered)
        {
            if (c.Arena is not null && c.Arena != arena)
                continue;
            if (!byName.TryGetValue(c.Name, out List<RegisteredCommand>? handlers))
                byName[c.Name] = handlers = [];
            handlers.Add(c);
        }

        var list = new List<CommandEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string name, List<RegisteredCommand> handlers) in byName)
        {
            if (CommandList.ListedName(name) is not string listed || !seen.Add(listed))
                continue;

            CommandTargets allowed = (may($"cmd_{name}") ? PublicWays : 0) | (may($"privcmd_{name}") ? PrivateWays : 0);
            if (allowed == 0)
                continue;

            // The arena's own handler describes the command first, then the zone's.
            List<RegisteredCommand> ordered = [.. handlers.OrderBy(h => h.Arena is null)];
            RegisteredCommand first = ordered[0];
            CommandHelpAttribute? help = ordered.Select(h => HelpOf(h.Name, h.Handler)).FirstOrDefault(a => a is not null);
            CommandTargets declared = 0;
            foreach (RegisteredCommand h in handlers)
                declared |= (CommandTargets)(byte)((int)(HelpOf(h.Name, h.Handler)?.Targets ?? 0) & 0x0F);

            // No target information: public chat, if the player may type it there.
            CommandTargets targets = declared == 0 ? allowed & CommandTargets.None : declared & allowed;
            string? description = help is not null ? help.Description : first.HelpText;
            CommandEntry? entry = CommandList.Entry(name, targets, CategoryOf(first.Handler), help?.Args, description);
            if (entry is not null)
                list.Add(entry);
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return CommandList.Fit(list);
    }

    /// <summary>
    /// The <c>[CommandHelp]</c> for <paramref name="name"/> on <paramref name="handler"/>'s method,
    /// chosen as the command manager chooses it.
    /// </summary>
    public static CommandHelpAttribute? HelpOf(string name, Delegate handler)
    {
        try
        {
            foreach (CommandHelpAttribute a in handler.GetMethodInfo().GetCustomAttributes<CommandHelpAttribute>())
            {
                if (a.Command is null || string.Equals(a.Command, name, StringComparison.OrdinalIgnoreCase))
                    return a;
            }
        }
        catch (Exception ex) when (ex is TypeLoadException or CustomAttributeFormatException or NotSupportedException)
        {
            // Help is optional: a handler whose attributes can't be read has none.
        }
        return null;
    }

    /// <summary>
    /// The module a handler belongs to (the type declaring it, past any compiler-generated
    /// closure class), as the category.
    /// </summary>
    public static string CategoryOf(Delegate handler)
    {
        Type? t = handler.Method.DeclaringType;
        while (t is not null && (t.Name.StartsWith('<') || t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)))
            t = t.DeclaringType;
        return t?.Name ?? "";
    }
}
