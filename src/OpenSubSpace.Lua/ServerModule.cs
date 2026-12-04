using MoonSharp.Interpreter;

namespace OpenSubSpace.Lua;

/// <summary>A player as a server module sees it: the table <c>{ pid, name, ship, freq }</c>.</summary>
public sealed record ModulePlayer(int Pid, string Name, int Ship, int Freq);

/// <summary>What a server module may ask of its zone (spec page <c>lua-server-api</c>, "Actions").</summary>
public interface IServerModuleHost
{
    /// <summary>Send <paramref name="payload"/> as DATA on the module's pack.</summary>
    void Send(SendTarget to, byte[] payload);

    /// <summary>A private chat message.</summary>
    void Message(int pid, string text);

    /// <summary>An arena message.</summary>
    void ArenaMessage(string text);

    /// <summary>The players in the module's arena, now.</summary>
    IReadOnlyList<ModulePlayer> Players();
}

/// <summary>A module's saved data. Where it is kept is up to the server.</summary>
public interface IModuleStore
{
    string? Get(string key);

    /// <summary>Stores <paramref name="value"/>, or deletes the key when it is <c>null</c>.</summary>
    void Set(string key, string? value);

    /// <summary>Every key and value, for the size check.</summary>
    IEnumerable<KeyValuePair<string, string>> Entries { get; }
}

/// <summary>An in-memory <see cref="IModuleStore"/>.</summary>
public sealed class MemoryModuleStore(IEnumerable<KeyValuePair<string, string>>? initial = null) : IModuleStore
{
    private readonly Dictionary<string, string> _data = initial is null ? new(StringComparer.Ordinal) : new(initial, StringComparer.Ordinal);

    public string? Get(string key) => _data.GetValueOrDefault(key);

    public void Set(string key, string? value)
    {
        if (value is null)
            _data.Remove(key);
        else
            _data[key] = value;
    }

    public IEnumerable<KeyValuePair<string, string>> Entries => _data;
}

/// <summary>
/// A server module script (spec page <c>lua-server-api</c>): the sandbox with the
/// <c>server</c> profile. Its main chunk registers handlers with <c>on</c>; the zone fires
/// events, asks requests and carries out the module's actions through <see cref="IServerModuleHost"/>.
/// </summary>
/// <remarks>
/// Store keys and values are Lua strings (bytes, one character each; see <see cref="LuaBytes"/>).
/// Not thread-safe: the zone makes one call at a time.
/// </remarks>
public sealed class ServerModule
{
    /// <summary>The events a module can handle, and whether each is a request.</summary>
    public static IReadOnlyDictionary<string, bool> Events { get; } = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["player.enter"] = false,
        ["player.leave"] = false,
        ["ext.data"] = false,
        ["player.kill"] = false,
        ["chat.message"] = false,
        ["ship_change.request"] = true,
        ["freq_change.request"] = true,
        ["module.unload"] = false,
    };

    /// <summary>Largest DATA payload a module may send.</summary>
    public const int MaxPayload = 472;

    /// <summary>Sends per second of host time.</summary>
    public const int SendsPerSecond = 100;

    /// <summary>Longest chat text, bytes.</summary>
    public const int MaxText = 200;

    /// <summary>Longest store key, bytes.</summary>
    public const int MaxKey = 64;

    /// <summary>Keys and values together, per module.</summary>
    public const int MaxStore = 64 * 1024;

    private readonly IServerModuleHost _host;
    private readonly IModuleStore _store;
    private readonly Queue<long> _sends = new();

    public ServerModule(LuaSandbox sandbox, IServerModuleHost host, IModuleStore store)
    {
        Sandbox = sandbox;
        _host = host;
        _store = store;
        sandbox.Profile = Install;
        sandbox.Replacing = old => Notify(old, "module.unload", []);
    }

    /// <summary>The sandbox the module runs in.</summary>
    public LuaSandbox Sandbox { get; }

    /// <summary>Loads the module's main chunk.</summary>
    public LuaOutcome Load(byte[] source) => Sandbox.Load(source);

    /// <summary>
    /// Reloads: the new main chunk runs, then the old version's <c>module.unload</c> handlers,
    /// and the new handlers replace the old. If the new chunk fails, the old handlers stay.
    /// </summary>
    public LuaOutcome Reload(byte[] source) => Sandbox.Reload(source);

    /// <summary>Runs <c>module.unload</c> before the module is stopped.</summary>
    public void Unload()
    {
        if (Sandbox.Running)
            Notify(Sandbox.Current!, "module.unload", []);
    }

    /// <summary>The module registered a handler for <paramref name="eventName"/>.</summary>
    public bool Handles(string eventName) =>
        Sandbox.Running && Handlers(Sandbox.Current!).TryGetValue(eventName, out List<DynValue>? list) && list.Count > 0;

    /// <summary>Fires a notice event. Handler failures are reported as <see cref="HandlerErrorEffect"/>s.</summary>
    public void Notify(string eventName, params DynValue[] args)
    {
        if (Sandbox.Running)
            Notify(Sandbox.Current!, eventName, args);
    }

    /// <summary>
    /// Asks a request event. Every handler is asked; one returning <c>false</c> denies. With no
    /// handlers, or a module that is not running, the request is allowed.
    /// </summary>
    public bool Ask(string eventName, params DynValue[] args)
    {
        if (!Sandbox.Running)
            return true;
        bool allowed = true;
        foreach (DynValue handler in HandlersFor(Sandbox.Current!, eventName))
        {
            if (!Sandbox.Running)
                break; // disabled by an overrun during this event
            LuaOutcome outcome = Sandbox.CallFunction(handler, args);
            if (outcome.IsError)
                Sandbox.Effect?.Invoke(new HandlerErrorEffect(outcome.Kind, outcome.Message));
            else if (outcome.Values.Count > 0 && outcome.Values[0].Type == DataType.Boolean && !outcome.Values[0].Boolean)
                allowed = false;
        }
        return allowed;
    }

    /// <summary>The chat kinds <c>chat.message</c> delivers: messages every player they reach can read.</summary>
    public static IReadOnlySet<string> DeliveredChatKinds { get; } = new HashSet<string>(StringComparer.Ordinal) { "public", "team", "freq" };

    /// <summary><c>player.kill</c>: the server recorded a kill in the module's arena.</summary>
    public void Kill(ModulePlayer killer, ModulePlayer killed, int bounty, int flags) =>
        Notify("player.kill", PlayerValue(killer), PlayerValue(killed), DynValue.NewNumber(bounty), DynValue.NewNumber(flags));

    /// <summary>
    /// <c>chat.message</c> for a message the server accepted. Only <see cref="DeliveredChatKinds"/>
    /// are delivered; any other kind (private, remote, channel, command, ...) is dropped here.
    /// <paramref name="freq"/> is passed for <c>team</c> and <c>freq</c> only. Returns whether it was delivered.
    /// </summary>
    public bool Chat(string kind, ModulePlayer from, string text, int? freq)
    {
        if (!DeliveredChatKinds.Contains(kind))
            return false;
        DynValue f = kind != "public" && freq is int n ? DynValue.NewNumber(n) : DynValue.Nil;
        Notify("chat.message", PlayerValue(from), DynValue.NewString(kind), DynValue.NewString(LuaBytes.FromText(text)), f);
        return true;
    }

    /// <summary>A player as the table <c>{ pid, name, ship, freq }</c>.</summary>
    public DynValue PlayerValue(ModulePlayer p)
    {
        var t = new Table(Sandbox.Script);
        t.Set("pid", DynValue.NewNumber(p.Pid));
        t.Set("name", DynValue.NewString(LuaBytes.FromText(p.Name)));
        t.Set("ship", DynValue.NewNumber(p.Ship));
        t.Set("freq", DynValue.NewNumber(p.Freq));
        return DynValue.NewTable(t);
    }

    private void Notify(ScriptVersion version, string eventName, DynValue[] args)
    {
        foreach (DynValue handler in HandlersFor(version, eventName))
        {
            if (Sandbox.Disabled)
                break;
            LuaOutcome outcome = version == Sandbox.Current
                ? Sandbox.CallFunction(handler, args)
                : Sandbox.CallFunctionOf(handler, args); // the old version, while it is replaced
            if (outcome.IsError)
                Sandbox.Effect?.Invoke(new HandlerErrorEffect(outcome.Kind, outcome.Message));
        }
    }

    private static Dictionary<string, List<DynValue>> Handlers(ScriptVersion version) =>
        (Dictionary<string, List<DynValue>>)(version.ProfileState ??= new Dictionary<string, List<DynValue>>(StringComparer.Ordinal));

    // A copy, so a handler that registers another doesn't change this event's list.
    private static List<DynValue> HandlersFor(ScriptVersion version, string eventName) =>
        Handlers(version).TryGetValue(eventName, out List<DynValue>? list) ? [.. list] : [];

    // ---- the API ----

    private void Install(Table env, ScriptVersion version)
    {
        LuaSandbox sb = Sandbox;
        Handlers(version);

        env.Set("on", sb.Fn("on", (ctx, a) =>
        {
            DynValue name = a.Count > 0 ? a[0] : DynValue.Nil;
            DynValue fn = a.Count > 1 ? a[1] : DynValue.Nil;
            if (name.Type != DataType.String || !Events.ContainsKey(name.String))
                throw LuaSandbox.RuntimeError($"on: unknown event '{name.ToPrintString()}'");
            if (fn.Type is not (DataType.Function or DataType.ClrFunction))
                throw LuaSandbox.RuntimeError("bad argument #2 to 'on' (function expected)");
            Dictionary<string, List<DynValue>> handlers = Handlers(sb.CallingVersion(ctx));
            if (!handlers.TryGetValue(name.String, out List<DynValue>? list))
                handlers[name.String] = list = [];
            list.Add(fn);
            return DynValue.Void;
        }));

        var server = new Table(sb.Script);
        server.Set("send", sb.Fn("send", Send));
        server.Set("message", sb.Fn("message", (_, a) =>
        {
            int pid = Pid(a, 0, "message");
            _host.Message(pid, Text(a, 1, "message"));
            return DynValue.Void;
        }));
        server.Set("arena_message", sb.Fn("arena_message", (_, a) =>
        {
            _host.ArenaMessage(Text(a, 0, "arena_message"));
            return DynValue.Void;
        }));
        server.Set("players", sb.Fn("players", (_, _) =>
        {
            var list = new Table(sb.Script);
            foreach (ModulePlayer p in _host.Players())
                list.Append(PlayerValue(p));
            return DynValue.NewTable(list);
        }));
        env.Set("server", DynValue.NewTable(server));

        var store = new Table(sb.Script);
        store.Set("get", sb.Fn("get", (_, a) =>
        {
            string key = Key(a, "get");
            return _store.Get(key) is string v ? DynValue.NewString(v) : DynValue.Nil;
        }));
        store.Set("set", sb.Fn("set", (_, a) =>
        {
            string key = Key(a, "set");
            DynValue value = a.Count > 1 ? a[1] : DynValue.Nil;
            if (value.Type is not (DataType.String or DataType.Nil))
                throw LuaSandbox.RuntimeError("store.set: values are strings (or nil to delete)");
            string? v = value.IsNil() ? null : value.String;
            long size = 0;
            foreach (KeyValuePair<string, string> e in _store.Entries)
            {
                if (e.Key != key)
                    size += e.Key.Length + e.Value.Length;
            }
            if (v is not null)
                size += key.Length + v.Length;
            if (size > MaxStore)
                throw LuaSandbox.LimitError($"store.set: over {MaxStore} bytes of saved data");
            _store.Set(key, v);
            return DynValue.Void;
        }));
        env.Set("store", DynValue.NewTable(store));
    }

    private DynValue Send(ScriptExecutionContext ctx, CallbackArguments a)
    {
        DynValue to = a.Count > 0 ? a[0] : DynValue.Nil;
        SendTarget target = to.Type switch
        {
            DataType.String when to.String == "arena" => SendTarget.Arena,
            DataType.Number when to.Number == Math.Floor(to.Number) && to.Number is >= 0 and <= int.MaxValue => new SendTarget((int)to.Number),
            _ => throw LuaSandbox.RuntimeError("server.send: send to a player id or \"arena\""),
        };
        DynValue payload = a.Count > 1 ? a[1] : DynValue.Nil;
        if (payload.Type != DataType.String)
            throw LuaSandbox.RuntimeError("bad argument #2 to 'send' (string expected)");
        byte[] bytes = LuaBytes.ToBytes(payload.String);
        if (bytes.Length > MaxPayload)
            throw LuaSandbox.LimitError($"server.send: payload over {MaxPayload} bytes");

        long now = Sandbox.Now;
        while (_sends.Count > 0 && now - _sends.Peek() >= 1000)
            _sends.Dequeue();
        if (_sends.Count >= SendsPerSecond)
            return DynValue.False;
        _sends.Enqueue(now);

        _host.Send(target, bytes);
        return DynValue.True;
    }

    private static int Pid(CallbackArguments a, int i, string fn)
    {
        DynValue v = i < a.Count ? a[i] : DynValue.Nil;
        if (v.Type != DataType.Number || v.Number != Math.Floor(v.Number) || v.Number is < 0 or > int.MaxValue)
            throw LuaSandbox.RuntimeError($"bad argument #{i + 1} to '{fn}' (player id expected)");
        return (int)v.Number;
    }

    private static string Text(CallbackArguments a, int i, string fn)
    {
        DynValue v = i < a.Count ? a[i] : DynValue.Nil;
        if (v.Type is not (DataType.String or DataType.Number))
            throw LuaSandbox.RuntimeError($"bad argument #{i + 1} to '{fn}' (string expected)");
        string s = v.ToPrintString();
        if (LuaBytes.ByteLength(s) > MaxText)
            throw LuaSandbox.LimitError($"server.{fn}: text over {MaxText} bytes");
        return LuaBytes.ToText(s);
    }

    private static string Key(CallbackArguments a, string fn)
    {
        DynValue k = a.Count > 0 ? a[0] : DynValue.Nil;
        if (k.Type != DataType.String || k.String.Length is < 1 or > MaxKey)
            throw LuaSandbox.RuntimeError($"store.{fn}: keys are strings of 1 to {MaxKey} bytes");
        return k.String;
    }
}
