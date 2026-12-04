using System.Collections;
using System.Reflection;
using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin.Commands;

/// <summary>A command as the server registered it: one handler, for all arenas or one.</summary>
/// <param name="Name">The name it was registered under.</param>
/// <param name="Arena">The arena it was registered for; <c>null</c> for all.</param>
/// <param name="Handler">The handler, whose method carries any <c>[CommandHelp]</c>.</param>
/// <param name="HelpText">The help text the server keeps for it, if any.</param>
public sealed record RegisteredCommand(string Name, Arena? Arena, Delegate Handler, string? HelpText);

/// <summary>
/// Reads the commands SubspaceServer's command manager has registered.
/// </summary>
/// <remarks>
/// <c>ICommandManager</c> runs and describes a command by name but has no way to list them,
/// so this reads the manager's own table, under the manager's own lock, by reflection. It
/// checks the table's shape once, when created: if the server's command manager is not one
/// it knows (another implementation, or a release that changed it), <see cref="TryCreate"/>
/// says why and the plugin does not offer command discovery. The tests run it against the
/// pinned SubspaceServer.
/// </remarks>
public sealed class CommandRegistry
{
    private readonly object _manager;
    private readonly IDictionary _table;
    private readonly ReaderWriterLockSlim _lock;
    private readonly Dictionary<Type, (FieldInfo Arena, FieldInfo HelpText, FieldInfo Handler)> _fields = [];

    private CommandRegistry(object manager, IDictionary table, ReaderWriterLockSlim rwLock)
    {
        _manager = manager;
        _table = table;
        _lock = rwLock;
    }

    /// <summary>A reader for <paramref name="commandManager"/>, or <c>null</c> (with the reason) if its table can't be read.</summary>
    public static CommandRegistry? TryCreate(ICommandManager commandManager, out string? why)
    {
        ArgumentNullException.ThrowIfNull(commandManager);
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = commandManager.GetType();
        if (type.GetField("_commands", Instance)?.GetValue(commandManager) is not IDictionary table
            || type.GetField("_rwLock", Instance)?.GetValue(commandManager) is not ReaderWriterLockSlim rwLock)
        {
            why = $"{type.FullName} has no command table this plugin can read";
            return null;
        }

        var registry = new CommandRegistry(commandManager, table, rwLock);
        try
        {
            // Every entry must read; an empty table proves nothing, so check the type too.
            Type? valueType = table.GetType().GetGenericArguments().ElementAtOrDefault(1);
            Type? dataType = valueType?.GetGenericArguments().FirstOrDefault();
            if (dataType is null || dataType.GetField("Arena") is null || dataType.GetField("HelpText") is null)
            {
                why = $"{type.FullName}'s command table has an unknown shape";
                return null;
            }
            registry.Snapshot();
        }
        catch (Exception ex) when (ex is InvalidCastException or MissingFieldException or InvalidOperationException)
        {
            why = $"{type.FullName}'s command table can't be read: {ex.Message}";
            return null;
        }

        why = null;
        return registry;
    }

    /// <summary>Whether this reads <paramref name="commandManager"/>.</summary>
    public bool Reads(ICommandManager commandManager) => ReferenceEquals(_manager, commandManager);

    /// <summary>Every registered handler, for every arena.</summary>
    public List<RegisteredCommand> Snapshot()
    {
        var list = new List<RegisteredCommand>();
        _lock.EnterReadLock();
        try
        {
            foreach (DictionaryEntry entry in _table)
            {
                string name = (string)entry.Key;
                foreach (object data in (IEnumerable)entry.Value!)
                {
                    (FieldInfo arena, FieldInfo helpText, FieldInfo handler) = FieldsOf(data.GetType());
                    list.Add(new RegisteredCommand(
                        name,
                        (Arena?)arena.GetValue(data),
                        (Delegate)handler.GetValue(data)!,
                        (string?)helpText.GetValue(data)));
                }
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }
        return list;
    }

    /// <summary>
    /// A value that changes when commands are added or removed (cheap: names and handlers only).
    /// </summary>
    public long Stamp()
    {
        long stamp = 17;
        _lock.EnterReadLock();
        try
        {
            foreach (DictionaryEntry entry in _table)
            {
                long h = StringComparer.OrdinalIgnoreCase.GetHashCode((string)entry.Key);
                foreach (object data in (IEnumerable)entry.Value!)
                    h = h * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(data);
                // Order-free: the table is a hash table.
                stamp += unchecked(h * -7046029254386353131L);
            }
            stamp ^= _table.Count;
        }
        finally
        {
            _lock.ExitReadLock();
        }
        return stamp;
    }

    private (FieldInfo, FieldInfo, FieldInfo) FieldsOf(Type t)
    {
        lock (_fields)
        {
            if (_fields.TryGetValue(t, out var f))
                return f;
            f = (
                t.GetField("Arena") ?? throw new MissingFieldException(t.Name, "Arena"),
                t.GetField("HelpText") ?? throw new MissingFieldException(t.Name, "HelpText"),
                t.GetField("Handler") ?? throw new MissingFieldException(t.Name, "Handler"));
            _fields[t] = f;
            return f;
        }
    }
}
