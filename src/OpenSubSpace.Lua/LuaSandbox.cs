using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Debugging;

namespace OpenSubSpace.Lua;

/// <summary>
/// One script in the Lua sandbox (spec page <c>lua-sandbox</c>) on MoonSharp: its own global
/// table, library copies, budget, memory cap, timers, <c>require</c>, overrun count and reload.
/// A profile (such as <see cref="ServerModule"/>) adds its API through <see cref="Profile"/>.
/// </summary>
/// <remarks>
/// <para>
/// Not thread-safe: the host makes one call at a time. Host time (milliseconds) only moves
/// when the host says so (<see cref="SetTime"/>, <see cref="AdvanceTo"/>).
/// </para>
/// <para>
/// Budget and memory: MoonSharp calls an attached debugger before every VM instruction,
/// including those run inside library callbacks (sort comparators, metamethods, gsub
/// functions). The sandbox counts there. When the budget or the memory cap runs out, the
/// call is marked and an error is raised; while the call is marked, every instruction and
/// every <c>pcall</c> / <c>xpcall</c> raises it again, so the script can't catch it.
/// </para>
/// </remarks>
public sealed class LuaSandbox
{
    private static readonly Regex ModuleName = new(@"^[a-z0-9_]+(\.[a-z0-9_]+)*$", RegexOptions.CultureInvariant);

    private static readonly CoreModules Modules =
        CoreModules.Basic | CoreModules.GlobalConsts | CoreModules.TableIterators | CoreModules.Metatables
        | CoreModules.String | CoreModules.Table | CoreModules.Math | CoreModules.ErrorHandling;

    private readonly Script _script;
    private readonly Table _templates;
    private readonly Table _stringMethods;
    private readonly Func<string, byte[]?> _readFile;
    private readonly ConditionalWeakTable<ScriptRuntimeException, ErrorValue> _errorValues = new();
    private readonly Dictionary<Table, ScriptVersion> _versionsByEnv = new(ReferenceEqualityComparer.Instance);
    private readonly List<Timer> _timers = [];
    private readonly List<long> _overruns = [];
    private readonly Random _random;

    private ScriptVersion? _current;
    private long _now;
    private long _timerSeq;
    private int _nextTimerId = 1;

    // The call in progress.
    private bool _inCall;
    private Abort _abort;
    private long _instructions;
    private long _allocatedAtStart;
    private long _retainedAtStart;

    // CPU per host-second.
    private long _cpuSecond = -1;
    private TimeSpan _cpuThisSecond;
    private bool _cpuOverrunThisSecond;

    /// <param name="readFile">
    /// Reads a file of the script's pack (or module folder) by its path, such as
    /// <c>scripts/util.lua</c>, or returns <c>null</c>. Only <c>require</c> uses it.
    /// </param>
    public LuaSandbox(SandboxLimits? limits = null, Func<string, byte[]?>? readFile = null, int? randomSeed = null)
    {
        Limits = limits ?? SandboxLimits.Default;
        _readFile = readFile ?? (_ => null);
        _script = new Script(Modules);
        _script.Options.DebugPrint = _ => { };
        _templates = _script.Globals;
        _random = randomSeed is int seed ? new Random(seed) : new Random();

        // String methods ("x"):rep(3) resolve through this table, which no script can reach.
        _stringMethods = GuardedStringTable();
        var stringMeta = new Table(_script);
        stringMeta.Set("__index", DynValue.NewTable(_stringMethods));
        _script.SetTypeMetatable(DataType.String, stringMeta);

        _script.AttachDebugger(new InstructionHook(this));
    }

    /// <summary>The limits in force.</summary>
    public SandboxLimits Limits { get; }

    /// <summary>Adds a profile's API to each new global table, before its main chunk runs.</summary>
    public Action<Table, ScriptVersion>? Profile { get; set; }

    /// <summary>Called with the version being replaced after a successful reload, before its timers go.</summary>
    public Action<ScriptVersion>? Replacing { get; set; }

    /// <summary>Receives every effect (<c>print</c> lines here; the profile adds its own).</summary>
    public Action<ScriptEffect>? Effect { get; set; }

    /// <summary>The MoonSharp script all versions run in. For profiles building their API.</summary>
    public Script Script => _script;

    /// <summary>The running version, or <c>null</c> before a successful load.</summary>
    public ScriptVersion? Current => _current;

    /// <summary>The main chunk ran and the script is not disabled.</summary>
    public bool Running => _current is not null && !Disabled;

    /// <summary>Disabled by overruns (see <see cref="DisabledReason"/>).</summary>
    public bool Disabled { get; private set; }

    /// <summary>Why the script was disabled, for the host's log.</summary>
    public string? DisabledReason { get; private set; }

    /// <summary>Host time, ms.</summary>
    public long Now => _now;

    /// <summary>Timers active now.</summary>
    public int ActiveTimers => _timers.Count;

    /// <summary>Moves host time forward without firing timers.</summary>
    public void SetTime(long ms) => _now = Math.Max(_now, ms);

    /// <summary>Raises a <c>limit</c> error: ordinary, catchable by <c>pcall</c>.</summary>
    public static ScriptRuntimeException LimitError(string message) => new LimitException(message);

    /// <summary>Raises a <c>runtime</c> error.</summary>
    public static ScriptRuntimeException RuntimeError(string message) => new(message);

    // ---- loading and reloading ----

    /// <summary>Loads the script: compiles the main chunk and runs it. A failure means it never runs.</summary>
    public LuaOutcome Load(string source) => LoadByteString(LuaBytes.FromText(source));

    /// <summary>Loads the script from its bytes as a MoonSharp string (see <see cref="LuaBytes"/>).</summary>
    public LuaOutcome Load(byte[] source) => LoadByteString(LuaBytes.FromBytes(source));

    private LuaOutcome LoadByteString(string byteSource)
    {
        if (_current is not null)
            throw new InvalidOperationException("Already loaded; use Reload.");

        (LuaOutcome outcome, ScriptVersion? version) = RunMainChunk(byteSource);
        if (version is not null)
            _current = version;
        return outcome;
    }

    /// <summary>
    /// Reloads (spec "Reload"): the new main chunk runs in a fresh global table. If it fails,
    /// the old version keeps running unchanged. If it succeeds, the old version's unload hook
    /// runs, its timers are cancelled, and the new version takes over with a clean overrun count.
    /// </summary>
    public LuaOutcome Reload(string source) => Reload(System.Text.Encoding.UTF8.GetBytes(source));

    /// <summary>Reloads from the source's bytes.</summary>
    public LuaOutcome Reload(byte[] source)
    {
        (LuaOutcome outcome, ScriptVersion? version) = RunMainChunk(LuaBytes.FromBytes(source));
        if (version is null)
            return outcome;

        ScriptVersion? old = _current;
        _current = version;
        if (old is not null)
        {
            Replacing?.Invoke(old);
            _timers.RemoveAll(t => t.Version == old);
            _versionsByEnv.Remove(old.Env);
        }
        _overruns.Clear();
        Disabled = false;
        DisabledReason = null;
        return outcome;
    }

    private (LuaOutcome, ScriptVersion?) RunMainChunk(string byteSource)
    {
        if (byteSource.Length > Limits.SourceBytes)
            return (LuaOutcome.Error(OutcomeKind.SourceTooLarge, $"source is {byteSource.Length} bytes, at most {Limits.SourceBytes}"), null);
        if (byteSource.Length > 0 && byteSource[0] == '\x1b')
            return (LuaOutcome.Error(OutcomeKind.Syntax, "precompiled chunks are not accepted"), null);

        var version = new ScriptVersion(NewEnvironment());
        _versionsByEnv[version.Env] = version;
        Profile?.Invoke(version.Env, version);

        DynValue chunk;
        try
        {
            chunk = _script.LoadString(byteSource, version.Env, "main");
        }
        catch (SyntaxErrorException ex)
        {
            Forget(version);
            return (LuaOutcome.Error(OutcomeKind.Syntax, ex.DecoratedMessage ?? ex.Message), null);
        }

        LuaOutcome outcome = RunCall(() => _script.Call(chunk), countOverrun: false);
        if (outcome.IsError)
        {
            Forget(version);
            return (outcome, null);
        }
        return (outcome, version);
    }

    private void Forget(ScriptVersion version)
    {
        _versionsByEnv.Remove(version.Env);
        _timers.RemoveAll(t => t.Version == version);
    }

    // ---- calling ----

    /// <summary>
    /// Calls the global function <paramref name="name"/>. A missing function whose name starts
    /// with <c>on_</c> is skipped (empty values); any other missing function is a runtime error.
    /// </summary>
    public LuaOutcome Call(string name, params DynValue[] args)
    {
        if (!Running)
            return LuaOutcome.Error(OutcomeKind.Disabled);

        DynValue fn = _current!.Env.Get(name);
        if (fn.Type is not (DataType.Function or DataType.ClrFunction))
        {
            return name.StartsWith("on_", StringComparison.Ordinal)
                ? LuaOutcome.Empty
                : LuaOutcome.Error(OutcomeKind.Runtime, $"no function '{name}'");
        }
        return CallFunction(fn, args);
    }

    /// <summary>Calls a function of the running script, as one call with its own budget.</summary>
    public LuaOutcome CallFunction(DynValue fn, params DynValue[] args)
    {
        if (!Running)
            return LuaOutcome.Error(OutcomeKind.Disabled);
        return RunCall(() => _script.Call(fn, args), countOverrun: true);
    }

    /// <summary>
    /// Calls a function of any loaded version, even one being replaced (a profile's unload
    /// hook for the old version runs this way during a reload).
    /// </summary>
    public LuaOutcome CallFunctionOf(DynValue fn, params DynValue[] args) =>
        RunCall(() => _script.Call(fn, args), countOverrun: false);

    /// <summary>
    /// Moves host time to <paramref name="ms"/>, firing due timers in order of due time, then
    /// of scheduling. Each firing is its own call. The outcome is the first error, or empty.
    /// </summary>
    public LuaOutcome AdvanceTo(long ms)
    {
        LuaOutcome first = LuaOutcome.Empty;
        while (Running)
        {
            Timer? next = null;
            foreach (Timer t in _timers)
            {
                if (t.Due <= ms && (next is null || t.Due < next.Due || (t.Due == next.Due && t.Seq < next.Seq)))
                    next = t;
            }
            if (next is null)
                break;

            _now = Math.Max(_now, next.Due);
            if (next.Interval > 0)
                next.Due += next.Interval;
            else
                _timers.Remove(next);

            LuaOutcome outcome = RunCall(() => _script.Call(next.Fn), countOverrun: true);
            if (outcome.IsError && !first.IsError)
                first = outcome;
        }
        _now = Math.Max(_now, ms);
        return first;
    }

    private LuaOutcome RunCall(Func<DynValue> run, bool countOverrun)
    {
        if (_inCall)
            throw new InvalidOperationException("A script call is already running.");

        _inCall = true;
        _abort = Abort.None;
        _instructions = 0;
        _retainedAtStart = _current is null ? 0 : RetainedEstimate(_current.Env);
        _allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();

        LuaOutcome outcome;
        try
        {
            DynValue result = run();
            outcome = _abort switch
            {
                Abort.Budget => LuaOutcome.Error(OutcomeKind.Budget),
                Abort.Memory => LuaOutcome.Error(OutcomeKind.Memory),
                _ => LuaOutcome.Ok(Flatten(result)),
            };
        }
        catch (ScriptRuntimeException ex)
        {
            outcome = _abort switch
            {
                Abort.Budget => LuaOutcome.Error(OutcomeKind.Budget, "instruction budget exhausted"),
                Abort.Memory => LuaOutcome.Error(OutcomeKind.Memory, "memory cap reached"),
                _ when ex is LimitException => LuaOutcome.Error(OutcomeKind.Limit, ex.Message),
                _ => LuaOutcome.Error(OutcomeKind.Runtime, ex.DecoratedMessage ?? ex.Message),
            };
        }
        catch (InterpreterException ex)
        {
            outcome = LuaOutcome.Error(OutcomeKind.Runtime, ex.DecoratedMessage ?? ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A fault inside the interpreter itself: the call fails, the host keeps running.
            outcome = LuaOutcome.Error(OutcomeKind.Runtime, $"internal error: {ex.GetType().Name}");
        }
        finally
        {
            _inCall = false;
            _abort = Abort.None;
        }

        TimeSpan cpu = Stopwatch.GetElapsedTime(started);
        if (countOverrun && outcome.IsOverrun)
            Overrun(outcome.Kind == OutcomeKind.Budget ? "instruction budget" : "memory cap");
        if (countOverrun && Limits.CpuPerSecond is TimeSpan perSecond)
            CountCpu(cpu, perSecond);
        return outcome;
    }

    private static List<DynValue> Flatten(DynValue v)
    {
        if (v.Type == DataType.Tuple)
            return [.. v.Tuple.SelectMany(Flatten)];
        if (v.Type == DataType.Void)
            return [];
        return [v];
    }

    // ---- overruns ----

    private void Overrun(string what)
    {
        _overruns.Add(_now);
        _overruns.RemoveAll(t => _now - t >= Limits.OverrunWindowMs);
        if (_overruns.Count >= Limits.OverrunsToDisable && !Disabled)
        {
            Disabled = true;
            DisabledReason = $"{_overruns.Count} overruns within {Limits.OverrunWindowMs / 1000} s (last: {what})";
            _timers.Clear();
        }
    }

    private void CountCpu(TimeSpan cpu, TimeSpan perSecond)
    {
        long second = _now / 1000;
        if (second != _cpuSecond)
        {
            _cpuSecond = second;
            _cpuThisSecond = TimeSpan.Zero;
            _cpuOverrunThisSecond = false;
        }
        _cpuThisSecond += cpu;
        if (_cpuThisSecond > perSecond && !_cpuOverrunThisSecond)
        {
            _cpuOverrunThisSecond = true;
            Overrun("CPU time");
        }
    }

    // ---- budget and memory ----

    private void OnInstruction()
    {
        if (!_inCall)
            return;
        if (_abort != Abort.None)
            throw new ScriptRuntimeException(_abort == Abort.Budget ? "instruction budget exhausted" : "memory cap reached");

        if (++_instructions > Limits.Instructions)
        {
            _abort = Abort.Budget;
            throw new ScriptRuntimeException("instruction budget exhausted");
        }
        if ((_instructions & 0xff) == 0)
            CheckMemory();
    }

    /// <summary>Raises the memory error if the call is over the cap. Guarded functions call it too.</summary>
    internal void CheckMemory()
    {
        if (!_inCall)
            return;
        long used = GC.GetAllocatedBytesForCurrentThread() - _allocatedAtStart + _retainedAtStart;
        if (used > Limits.MemoryBytes)
        {
            _abort = Abort.Memory;
            throw new ScriptRuntimeException("memory cap reached");
        }
    }

    /// <summary>Re-raises a budget or memory error at a protected-call boundary.</summary>
    internal void ReraiseIfAborted()
    {
        if (_abort != Abort.None)
            throw new ScriptRuntimeException(_abort == Abort.Budget ? "instruction budget exhausted" : "memory cap reached");
    }

    /// <summary>
    /// What the script keeps between calls, estimated from its global table: strings at two
    /// bytes a character (.NET strings) and tables at 64 bytes an entry.
    /// </summary>
    private static long RetainedEstimate(Table env)
    {
        long bytes = 0;
        var seen = new HashSet<Table>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Table>();
        stack.Push(env);
        int visited = 0;
        while (stack.Count > 0 && visited < 200_000)
        {
            Table t = stack.Pop();
            if (!seen.Add(t))
                continue;
            foreach (TablePair pair in t.Pairs)
            {
                visited++;
                bytes += 64 + Size(pair.Key) + Size(pair.Value);
                if (pair.Value.Type == DataType.Table)
                    stack.Push(pair.Value.Table);
                if (pair.Key.Type == DataType.Table)
                    stack.Push(pair.Key.Table);
            }
        }
        return bytes;

        static long Size(DynValue v) => v.Type == DataType.String ? 2L * v.String.Length : 0;
    }

    // ---- the environment ----

    private Table NewEnvironment()
    {
        var env = new Table(_script);

        foreach (string name in (string[])["assert", "ipairs", "next", "select", "type"])
            env.Set(name, _templates.Get(name));
        env.Set("pairs", Fn("pairs", Pairs));
        env.Set("tostring", Fn("tostring", (ctx, a) => ToStringValue(ctx, a.Count > 0 ? a[0] : DynValue.Nil)));
        env.Set("tonumber", Fn("tonumber", ToNumber));
        env.Set("error", Fn("error", Error));
        env.Set("pcall", Fn("pcall", PCall));
        env.Set("xpcall", Fn("xpcall", XPCall));
        env.Set("print", Fn("print", Print));
        env.Set("require", Fn("require", Require));
        env.Set("setmetatable", Fn("setmetatable", SetMetatable));
        env.Set("_G", DynValue.NewTable(env));

        env.Set("string", DynValue.NewTable(GuardedStringTable()));
        env.Set("table", DynValue.NewTable(TableLibrary()));
        env.Set("math", DynValue.NewTable(MathLibrary()));
        env.Set("timer", DynValue.NewTable(TimerLibrary()));
        return env;
    }

    /// <summary>Wraps a host function so that only Lua errors leave it.</summary>
    public DynValue Fn(string name, Func<ScriptExecutionContext, CallbackArguments, DynValue> body) =>
        DynValue.NewCallback((ctx, args) =>
        {
            try
            {
                return body(ctx, args);
            }
            catch (InterpreterException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException or OverflowException or IndexOutOfRangeException or InvalidOperationException)
            {
                throw new ScriptRuntimeException($"bad argument to '{name}': {ex.Message}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Never let a host fault leave as a foreign exception (it would leave the
                // processor's stacks dirty): it becomes an ordinary Lua error.
                throw new ScriptRuntimeException($"error in '{name}': {ex.GetType().Name}");
            }
        }, name);

    private DynValue Template(string library, string name) => _templates.Get(library).Table.Get(name);

    private Table GuardedStringTable()
    {
        var t = new Table(_script);
        foreach (string name in (string[])["len", "reverse", "sub"])
            t.Set(name, Template("string", name));
        t.Set("byte", Fn("byte", Byte));
        t.Set("char", Fn("char", Char));
        t.Set("lower", Fn("lower", (_, a) => DynValue.NewString(AsciiCase(CheckString(a, 0, "lower"), upper: false))));
        t.Set("upper", Fn("upper", (_, a) => DynValue.NewString(AsciiCase(CheckString(a, 0, "upper"), upper: true))));
        t.Set("rep", Fn("rep", Rep));
        t.Set("format", Fn("format", Format));
        t.Set("find", Fn("find", (ctx, a) => Find(ctx, a, find: true)));
        t.Set("match", Fn("match", (ctx, a) => Find(ctx, a, find: false)));
        t.Set("gmatch", Fn("gmatch", GMatch));
        t.Set("gsub", Fn("gsub", Gsub));
        return t;
    }

    private Table TableLibrary()
    {
        var t = new Table(_script);
        foreach (string name in (string[])["insert", "remove", "sort", "unpack"])
            t.Set(name, Template("table", name));
        t.Set("concat", Fn("concat", Concat));
        return t;
    }

    private Table MathLibrary()
    {
        var t = new Table(_script);
        foreach (string name in (string[])["abs", "acos", "asin", "atan", "ceil", "cos", "exp", "floor", "fmod", "huge", "log", "max", "min", "pi", "sin", "sqrt", "tan"])
            t.Set(name, Template("math", name));
        t.Set("random", Fn("random", Random));
        return t;
    }

    // ---- base functions ----

    private DynValue Error(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue value = args.Count > 0 ? args[0] : DynValue.Nil;
        var ex = new ScriptRuntimeException(value.Type == DataType.String ? value.String : value.ToPrintString());
        _errorValues.Add(ex, new ErrorValue(value));
        throw ex;
    }

    private DynValue ErrorValueOf(ScriptRuntimeException ex) =>
        _errorValues.TryGetValue(ex, out ErrorValue? v) ? v.Value : DynValue.NewString(ex.DecoratedMessage ?? ex.Message);

    private DynValue PCall(ScriptExecutionContext ctx, CallbackArguments args)
    {
        if (args.Count == 0)
            throw new ScriptRuntimeException("bad argument #1 to 'pcall' (value expected)");
        DynValue fn = args[0];
        DynValue[] rest = [.. args.GetArray(1)];
        try
        {
            DynValue result = ctx.Call(fn, rest);
            ReraiseIfAborted();
            return DynValue.NewTuple([DynValue.True, .. Flatten(result)]);
        }
        catch (ScriptRuntimeException ex)
        {
            ReraiseIfAborted();
            return DynValue.NewTuple(DynValue.False, ErrorValueOf(ex));
        }
    }

    private DynValue XPCall(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue fn = args.Count > 0 ? args[0] : DynValue.Nil;
        DynValue handler = args.Count > 1 ? args[1] : DynValue.Nil;
        DynValue[] rest = [.. args.GetArray(2)];
        try
        {
            DynValue result = ctx.Call(fn, rest);
            ReraiseIfAborted();
            return DynValue.NewTuple([DynValue.True, .. Flatten(result)]);
        }
        catch (ScriptRuntimeException ex)
        {
            ReraiseIfAborted();
            DynValue handled;
            try
            {
                handled = ctx.Call(handler, ErrorValueOf(ex));
            }
            catch (ScriptRuntimeException inner)
            {
                ReraiseIfAborted();
                handled = ErrorValueOf(inner);
            }
            ReraiseIfAborted();
            List<DynValue> values = Flatten(handled);
            return DynValue.NewTuple(DynValue.False, values.Count > 0 ? values[0] : DynValue.Nil);
        }
    }

    /// <summary>Lines <c>print</c> passes on per host-second; more are dropped.</summary>
    public const int PrintLinesPerSecond = 100;

    /// <summary>Bytes of one <c>print</c> line passed on; the rest is cut.</summary>
    public const int PrintLineBytes = 1024;

    private long _printSecond = -1;
    private int _printLines;

    private DynValue Print(ScriptExecutionContext ctx, CallbackArguments args)
    {
        var parts = new string[args.Count];
        for (int i = 0; i < args.Count; i++)
        {
            DynValue s = ToStringValue(ctx, args[i]);
            parts[i] = s.Type == DataType.String ? s.String : LuaBytes.FromText(s.ToPrintString());
        }

        // The host keeps print lines outside the script's memory cap, so it bounds them.
        long second = _now / 1000;
        if (second != _printSecond)
        {
            _printSecond = second;
            _printLines = 0;
        }
        if (++_printLines > PrintLinesPerSecond)
            return DynValue.Void;
        string line = string.Join('\t', parts);
        if (line.Length > PrintLineBytes)
            line = line[..PrintLineBytes];
        Effect?.Invoke(new PrintEffect(LuaBytes.ToText(line)));
        return DynValue.Void;
    }

    /// <summary><c>pairs</c>, honouring <c>__pairs</c> (MoonSharp's own fails under pcall).</summary>
    private DynValue Pairs(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue t = args.Count > 0 ? args[0] : DynValue.Nil;
        if (t.Type == DataType.Table && t.Table.MetaTable?.Get("__pairs") is { } meta && !meta.IsNil())
        {
            List<DynValue> r = Flatten(ctx.Call(meta, t));
            while (r.Count < 3)
                r.Add(DynValue.Nil);
            return DynValue.NewTuple(r[0], r[1], r[2]);
        }
        if (t.Type != DataType.Table)
            throw new ScriptRuntimeException($"bad argument #1 to 'pairs' (table expected, got {t.Type.ToLuaTypeString()})");
        return DynValue.NewTuple(_templates.Get("next"), t, DynValue.Nil);
    }

    /// <summary>
    /// <c>tostring</c>. MoonSharp's own asks its processor to run <c>__tostring</c> as a tail
    /// call, which fails when another host function (pcall, print) is the caller.
    /// </summary>
    private DynValue ToStringValue(ScriptExecutionContext ctx, DynValue v)
    {
        if (v.Type == DataType.Table && v.Table.MetaTable?.Get("__tostring") is { } meta && !meta.IsNil())
        {
            DynValue r = ctx.Call(meta, v);
            if (r.Type == DataType.Tuple)
                r = r.Tuple.Length > 0 ? r.Tuple[0] : DynValue.Nil;
            if (r.Type is not (DataType.String or DataType.Number))
                throw new ScriptRuntimeException("'__tostring' must return a string");
            return r.Type == DataType.String ? r : DynValue.NewString(r.ToPrintString());
        }
        return ctx.Call(_templates.Get("tostring"), v);
    }

    private DynValue SetMetatable(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue target = args.Count > 0 ? args[0] : DynValue.Nil;
        DynValue meta = args.Count > 1 ? args[1] : DynValue.Nil;
        if (target.Type != DataType.Table)
            throw new ScriptRuntimeException("bad argument #1 to 'setmetatable' (table expected)");
        if (meta.Type is not (DataType.Table or DataType.Nil))
            throw new ScriptRuntimeException("bad argument #2 to 'setmetatable' (nil or table expected)");
        if (target.Table.MetaTable is Table old && old.RawGet("__metatable") is DynValue locked && !locked.IsNil())
            throw new ScriptRuntimeException("cannot change a protected metatable");
        if (meta.Type == DataType.Table)
        {
            // Finalizers and weak tables run during garbage collection, outside any call and its budget.
            foreach (string refused in (string[])["__gc", "__mode"])
            {
                if (meta.Table.RawGet(refused) is DynValue v && !v.IsNil())
                    throw new ScriptRuntimeException($"setmetatable: a metatable with {refused} is not allowed");
            }
        }
        target.Table.MetaTable = meta.Type == DataType.Table ? meta.Table : null;
        return target;
    }

    private DynValue Random(ScriptExecutionContext ctx, CallbackArguments args)
    {
        if (args.Count == 0)
            return DynValue.NewNumber(_random.NextDouble());
        double m = CheckNumber(args, 0, "random");
        double lo = 1, hi = m;
        if (args.Count > 1)
        {
            lo = m;
            hi = CheckNumber(args, 1, "random");
        }
        lo = Math.Floor(lo);
        hi = Math.Floor(hi);
        if (lo > hi)
            throw new ScriptRuntimeException("bad argument to 'random' (interval is empty)");
        return DynValue.NewNumber(lo + Math.Floor(_random.NextDouble() * (hi - lo + 1)));
    }

    // ---- require ----

    private DynValue Require(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue arg = args.Count > 0 ? args[0] : DynValue.Nil;
        if (arg.Type != DataType.String || !ModuleName.IsMatch(arg.String))
            throw new ScriptRuntimeException("require: a module name is lower-case letters, digits, '_' and '.'");
        string name = arg.String;
        ScriptVersion version = VersionOf(ctx);

        if (version.Modules.TryGetValue(name, out DynValue? cached))
            return cached;
        if (version.Loading.Contains(name))
            throw new ScriptRuntimeException($"require: module '{name}' requires itself before it has loaded");

        string path = "scripts/" + name.Replace('.', '/') + ".lua";
        byte[]? bytes = _readFile(path);
        if (bytes is null)
            throw new ScriptRuntimeException($"require: no module '{name}'");
        if (bytes.Length > Limits.SourceBytes)
            throw LimitError($"require: module '{name}' is over {Limits.SourceBytes} bytes");
        if (bytes.Length > 0 && bytes[0] == 0x1b)
            throw new ScriptRuntimeException($"require: module '{name}' is not source text");

        DynValue chunk;
        try
        {
            chunk = _script.LoadString(LuaBytes.FromBytes(bytes), version.Env, path);
        }
        catch (SyntaxErrorException ex)
        {
            throw new ScriptRuntimeException($"require: module '{name}' does not compile: {ex.DecoratedMessage ?? ex.Message}");
        }

        version.Loading.Add(name);
        try
        {
            List<DynValue> values = Flatten(ctx.Call(chunk));
            DynValue result = values.Count > 0 && !values[0].IsNil() ? values[0] : DynValue.True;
            version.Modules[name] = result;
            return result;
        }
        finally
        {
            version.Loading.Remove(name);
        }
    }

    private ScriptVersion VersionOf(ScriptExecutionContext ctx)
    {
        if (ctx.CurrentGlobalEnv is Table env && _versionsByEnv.TryGetValue(env, out ScriptVersion? v))
            return v;
        return _current ?? throw new ScriptRuntimeException("no running script");
    }

    /// <summary>The version whose code is calling (for profiles: <c>on</c> registers there).</summary>
    public ScriptVersion CallingVersion(ScriptExecutionContext ctx) => VersionOf(ctx);

    // ---- timers ----

    private Table TimerLibrary()
    {
        var t = new Table(_script);
        t.Set("after", Fn("after", (ctx, a) => AddTimer(ctx, a, repeat: false)));
        t.Set("every", Fn("every", (ctx, a) => AddTimer(ctx, a, repeat: true)));
        t.Set("cancel", Fn("cancel", (_, a) =>
        {
            DynValue id = a.Count > 0 ? a[0] : DynValue.Nil;
            int removed = id.Type == DataType.Number ? _timers.RemoveAll(x => x.Id == id.Number) : 0;
            return DynValue.NewBoolean(removed > 0);
        }));
        return t;
    }

    private DynValue AddTimer(ScriptExecutionContext ctx, CallbackArguments args, bool repeat)
    {
        string name = repeat ? "every" : "after";
        double ms = CheckNumber(args, 0, name);
        DynValue fn = args.Count > 1 ? args[1] : DynValue.Nil;
        if (fn.Type is not (DataType.Function or DataType.ClrFunction))
            throw new ScriptRuntimeException($"bad argument #2 to '{name}' (function expected)");
        if (double.IsNaN(ms) || ms < Limits.MinTimerMs)
            throw LimitError($"timer.{name}: at least {Limits.MinTimerMs} ms");
        if (_timers.Count >= Limits.Timers)
            throw LimitError($"timer.{name}: at most {Limits.Timers} timers at once");

        long interval = (long)Math.Min(ms, long.MaxValue / 4);
        var timer = new Timer(_nextTimerId++, _now + interval, repeat ? interval : 0, fn, ++_timerSeq, VersionOf(ctx));
        _timers.Add(timer);
        return DynValue.NewNumber(timer.Id);
    }

    // ---- guarded string functions ----

    private static string CheckString(CallbackArguments args, int i, string fn)
    {
        DynValue v = i < args.Count ? args[i] : DynValue.Nil;
        return v.Type switch
        {
            DataType.String => v.String,
            DataType.Number => v.ToPrintString(),
            _ => throw new ScriptRuntimeException($"bad argument #{i + 1} to '{fn}' (string expected, got {v.Type.ToLuaTypeString()})"),
        };
    }

    private static double CheckNumber(CallbackArguments args, int i, string fn)
    {
        DynValue v = i < args.Count ? args[i] : DynValue.Nil;
        if (v.Type == DataType.Number)
            return v.Number;
        if (v.Type == DataType.String && double.TryParse(v.String, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
            return d;
        throw new ScriptRuntimeException($"bad argument #{i + 1} to '{fn}' (number expected, got {v.Type.ToLuaTypeString()})");
    }

    private static string AsciiCase(string s, bool upper)
    {
        return string.Create(s.Length, (s, upper), static (span, st) =>
        {
            for (int i = 0; i < st.s.Length; i++)
            {
                char c = st.s[i];
                span[i] = st.upper
                    ? (c is >= 'a' and <= 'z' ? (char)(c - 32) : c)
                    : (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
            }
        });
    }

    // MoonSharp's string.byte and string.char encode characters as UTF-8 / '?';
    // here a string is one character per byte (Latin-1 codes 0..255).
    private DynValue Byte(ScriptExecutionContext ctx, CallbackArguments args)
    {
        string s = CheckString(args, 0, "byte");
        double i = args.Count > 1 && !args[1].IsNil() ? CheckNumber(args, 1, "byte") : 1;
        double j = args.Count > 2 && !args[2].IsNil() ? CheckNumber(args, 2, "byte") : i;
        int len = s.Length;
        long from = (long)(i < 0 ? len + i + 1 : i), to = (long)(j < 0 ? len + j + 1 : j);
        if (from < 1) from = 1;
        if (to > len) to = len;
        if (from > to)
            return DynValue.Void;
        var values = new DynValue[to - from + 1];
        for (long k = from; k <= to; k++)
            values[k - from] = DynValue.NewNumber(s[(int)k - 1]);
        return DynValue.NewTuple(values);
    }

    private DynValue Char(ScriptExecutionContext ctx, CallbackArguments args)
    {
        var chars = new char[args.Count];
        for (int k = 0; k < args.Count; k++)
        {
            double c = CheckNumber(args, k, "char");
            if (c < 0 || c > 255 || c != Math.Floor(c))
                throw new ScriptRuntimeException($"bad argument #{k + 1} to 'char' (value out of range)");
            chars[k] = (char)c;
        }
        return DynValue.NewString(new string(chars));
    }

    // MoonSharp's tonumber does not read hexadecimal ("0x10") without a base.
    private DynValue ToNumber(ScriptExecutionContext ctx, CallbackArguments args)
    {
        if (args.Count > 0 && args[0].Type == DataType.String && (args.Count < 2 || args[1].IsNil()))
        {
            string t = args[0].String.Trim(' ', '\t', '\n', '\v', '\f', '\r');
            bool neg = t.StartsWith('-');
            string body = neg || t.StartsWith('+') ? t[1..] : t;
            if (body.Length > 2 && body[0] == '0' && (body[1] is 'x' or 'X'))
            {
                double v = 0;
                foreach (char c in body[2..])
                {
                    int d = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : -1;
                    if (d < 0)
                        return DynValue.Nil;
                    v = v * 16 + d;
                }
                return DynValue.NewNumber(neg ? -v : v);
            }
        }
        return ctx.Call(_templates.Get("tonumber"), args.GetArray());
    }

    private DynValue Rep(ScriptExecutionContext ctx, CallbackArguments args)
    {
        string s = CheckString(args, 0, "rep");
        double n = Math.Floor(CheckNumber(args, 1, "rep")); // a third argument is ignored
        if (n <= 0 || s.Length == 0)
            return DynValue.NewString("");
        if (s.Length * n > Limits.StringBytes)
            throw LimitError($"string.rep: result over {Limits.StringBytes} bytes");
        var sb = new System.Text.StringBuilder(s.Length * (int)n);
        for (int i = 0; i < (int)n; i++)
            sb.Append(s);
        return DynValue.NewString(sb.ToString());
    }

    private DynValue Concat(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue tv = args.Count > 0 ? args[0] : DynValue.Nil;
        if (tv.Type != DataType.Table)
            throw new ScriptRuntimeException("bad argument #1 to 'concat' (table expected)");
        Table t = tv.Table;
        string sep = args.Count > 1 && !args[1].IsNil() ? CheckString(args, 1, "concat") : "";
        double first = args.Count > 2 && !args[2].IsNil() ? CheckNumber(args, 2, "concat") : 1;
        double last = args.Count > 3 && !args[3].IsNil() ? CheckNumber(args, 3, "concat") : t.Length;

        var parts = new List<string>();
        long total = 0;
        for (double i = first; i <= last; i++)
        {
            DynValue v = t.Get(DynValue.NewNumber(i));
            string part = v.Type switch
            {
                DataType.String => v.String,
                DataType.Number => v.ToPrintString(),
                _ => throw new ScriptRuntimeException($"invalid value (at index {i}) in table for 'concat'"),
            };
            total += part.Length + (parts.Count > 0 ? sep.Length : 0);
            if (total > Limits.StringBytes)
                throw LimitError($"table.concat: result over {Limits.StringBytes} bytes");
            parts.Add(part);
        }
        return DynValue.NewString(string.Join(sep, parts));
    }

    private DynValue Format(ScriptExecutionContext ctx, CallbackArguments args)
    {
        DynValue result = ctx.Call(Template("string", "format"), args.GetArray());
        string s = Flatten(result) is [DynValue first, ..] && first.Type == DataType.String ? first.String : "";
        if (s.Length > Limits.StringBytes)
            throw LimitError($"string.format: result over {Limits.StringBytes} bytes");
        return result;
    }

    private DynValue Find(ScriptExecutionContext ctx, CallbackArguments args, bool find)
    {
        string name = find ? "find" : "match";
        string subject = CheckString(args, 0, name);
        string pattern = CheckString(args, 1, name);
        int init = args.Count > 2 && !args[2].IsNil() ? (int)Math.Clamp(CheckNumber(args, 2, name), int.MinValue, int.MaxValue) : 1;
        bool plain = find && args.Count > 3 && args[3].CastToBool();
        if (!plain)
            CheckPattern(args, name, canAnchor: true);
        return LuaPatterns.FindOrMatch(subject, pattern, init, plain, find);
    }

    private DynValue GMatch(ScriptExecutionContext ctx, CallbackArguments args)
    {
        CheckPattern(args, "gmatch", canAnchor: false);
        return LuaPatterns.GMatch(CheckString(args, 0, "gmatch"), CheckString(args, 1, "gmatch"));
    }

    private void CheckPattern(CallbackArguments args, string name, bool canAnchor)
    {
        string subject = CheckString(args, 0, name);
        string pattern = CheckString(args, 1, name);
        if (PatternGuard.Check(pattern, subject, canAnchor, Limits) is string why)
            throw LimitError($"string.{name}: {why}");
    }

    private DynValue Gsub(ScriptExecutionContext ctx, CallbackArguments args)
    {
        CheckPattern(args, "gsub", canAnchor: true);
        string subject = CheckString(args, 0, "gsub");
        string pattern = CheckString(args, 1, "gsub");
        DynValue repl = args.Count > 2 ? args[2] : DynValue.Nil;
        double maxN = args.Count > 3 && !args[3].IsNil() ? CheckNumber(args, 3, "gsub") : double.PositiveInfinity;
        return LuaPatterns.Gsub(subject, pattern, repl, maxN, Limits.StringBytes,
            (fn, a) => ctx.Call(fn, a),
            () => LimitError($"string.gsub: result over {Limits.StringBytes} bytes"));
    }

    // ---- types ----

    private enum Abort
    {
        None,
        Budget,
        Memory,
    }

    private sealed class LimitException(string message) : ScriptRuntimeException(message);

    private sealed record ErrorValue(DynValue Value);

    private sealed class Timer(int id, long due, long interval, DynValue fn, long seq, ScriptVersion version)
    {
        public int Id { get; } = id;
        public long Due { get; set; } = due;
        public long Interval { get; } = interval;
        public DynValue Fn { get; } = fn;
        public long Seq { get; } = seq;
        public ScriptVersion Version { get; } = version;
    }

    /// <summary>Counts instructions: MoonSharp asks the debugger before each one.</summary>
    private sealed class InstructionHook(LuaSandbox owner) : IDebugger
    {
        private static readonly DebuggerAction Run = new() { Action = DebuggerAction.ActionType.Run };

        public bool IsPauseRequested()
        {
            owner.OnInstruction();
            return false;
        }

        public DebuggerAction GetAction(int ip, SourceRef sourceref) => Run;

        public DebuggerCaps GetDebuggerCaps() => 0;

        public void SetDebugService(DebugService debugService) { }

        public void SetSourceCode(SourceCode sourceCode) { }

        public void SetByteCode(string[] byteCode) { }

        public bool SignalRuntimeException(ScriptRuntimeException ex) => false;

        public void SignalExecutionEnded() { }

        public void Update(WatchType watchType, IEnumerable<WatchItem> items) { }

        public List<DynamicExpression> GetWatchItems() => [];

        public void RefreshBreakpoints(IEnumerable<SourceRef> refs) { }
    }
}

/// <summary>One loaded version of a script: its global table and <c>require</c> cache.</summary>
public sealed class ScriptVersion(Table env)
{
    public Table Env { get; } = env;

    internal Dictionary<string, DynValue> Modules { get; } = new(StringComparer.Ordinal);

    internal HashSet<string> Loading { get; } = new(StringComparer.Ordinal);

    /// <summary>A profile's state for this version (a server module's handlers).</summary>
    public object? ProfileState { get; set; }
}
