using System.Diagnostics;
using MoonSharp.Interpreter;
using OpenSubSpace.Lua;

namespace OpenSubSpace.Extensions.Plugin.Lua;

/// <summary>What a module host needs from its arena. <see cref="LuaModule"/> implements it on SubspaceServer.</summary>
public interface IModuleZone
{
    /// <summary>The players in the arena, now.</summary>
    IReadOnlyList<ModulePlayer> Players();

    /// <summary>Sends DATA on <paramref name="packId"/> to a player; <c>false</c> if they don't hold the pack.</summary>
    bool Send(int pid, string packId, byte[] payload);

    void Message(int pid, string text);

    void ArenaMessage(string text);

    void Log(bool warning, string message);
}

/// <summary>
/// One server module script in one arena: loads <c>main.lua</c> from the module's directory,
/// turns zone events into module events, and carries out its actions. Every entry point
/// takes the host's lock, so the sandbox sees one call at a time whichever thread the zone
/// calls from, and none of them throws: a module can fail, the zone keeps running.
/// </summary>
public sealed class LuaModuleHost : IServerModuleHost
{
    /// <summary>The module's main chunk, in its directory.</summary>
    public const string MainFile = "main.lua";

    private readonly object _gate = new();
    private readonly IModuleZone _zone;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _wasDisabled;

    public LuaModuleHost(string name, string? packId, string directory, IModuleZone zone, IModuleStore store, SandboxLimits? limits = null)
    {
        Name = name;
        PackId = packId;
        Directory = Path.GetFullPath(directory);
        _zone = zone;
        Sandbox = new LuaSandbox(limits ?? SandboxLimits.Default, ReadModuleFile);
        Sandbox.Effect = OnEffect;
        Module = new ServerModule(Sandbox, this, store);
    }

    public string Name { get; }

    /// <summary>The pack whose DATA the module sends and receives, if any.</summary>
    public string? PackId { get; }

    public string Directory { get; }

    public LuaSandbox Sandbox { get; }

    public ServerModule Module { get; }

    /// <summary>Loads the main chunk. Returns whether the module is running.</summary>
    public bool Start() => Guard("load", () =>
    {
        byte[]? source = ReadModuleFile(MainFile);
        if (source is null)
        {
            _zone.Log(true, $"{Name}: no {MainFile} in {Directory}");
            return false;
        }
        return Report("load", Module.Load(source));
    }, false);

    /// <summary>
    /// Runs the main chunk again from disk. If it fails, the old handlers stay and this
    /// returns <c>false</c>.
    /// </summary>
    public bool Reload() => Guard("reload", () =>
    {
        if (Sandbox.Current is null)
            return Start();
        byte[]? source = ReadModuleFile(MainFile);
        if (source is null)
        {
            _zone.Log(true, $"{Name}: reload: no {MainFile}; keeping the running version");
            return false;
        }
        bool ok = Report("reload", Module.Reload(source));
        if (!ok)
            _zone.Log(true, $"{Name}: reload failed; keeping the running version");
        return ok;
    }, false);

    /// <summary>Runs <c>module.unload</c>.</summary>
    public void Stop() => Guard("unload", () =>
    {
        Module.Unload();
        return true;
    }, true);

    public void PlayerEnter(ModulePlayer p) => Notify("player.enter", p);

    public void PlayerLeave(ModulePlayer p) => Notify("player.leave", p);

    /// <summary>A DATA payload from a player on the module's pack.</summary>
    public void Data(ModulePlayer p, byte[] payload) => Guard("ext.data", () =>
    {
        Module.Notify("ext.data", Module.PlayerValue(p), DynValue.NewString(LuaBytes.FromBytes(payload)));
        return true;
    }, true);

    /// <summary><c>player.kill</c>, after the server recorded a kill in the module's arena.</summary>
    public void Kill(ModulePlayer killer, ModulePlayer killed, int bounty, int flags) => Guard("player.kill", () =>
    {
        Module.Kill(killer, killed, bounty, flags);
        return true;
    }, true);

    /// <summary>
    /// <c>chat.message</c>, after the server accepted a message. <paramref name="kind"/> is a
    /// spec kind; only public, team and freq messages reach the module.
    /// </summary>
    public void Chat(string kind, ModulePlayer from, string text, int? freq) => Guard("chat.message", () =>
        Module.Chat(kind, from, text, freq), false);

    /// <summary><c>ship_change.request</c>. Allowed unless a handler denies it.</summary>
    public bool AskShip(ModulePlayer p, int ship) => Guard("ship_change.request", () =>
        Module.Ask("ship_change.request", Module.PlayerValue(p), DynValue.NewNumber(ship)), true);

    /// <summary><c>freq_change.request</c>. Allowed unless a handler denies it.</summary>
    public bool AskFreq(ModulePlayer p, int freq) => Guard("freq_change.request", () =>
        Module.Ask("freq_change.request", Module.PlayerValue(p), DynValue.NewNumber(freq)), true);

    /// <summary>Fires the module's due timers.</summary>
    public void Tick() => Guard("timer", () =>
    {
        if (Sandbox.ActiveTimers > 0)
            Report("timer", Sandbox.AdvanceTo(_clock.ElapsedMilliseconds));
        return true;
    }, true);

    // ---- IServerModuleHost ----

    void IServerModuleHost.Send(SendTarget to, byte[] payload)
    {
        if (PackId is null)
            return;
        if (to.IsArena)
        {
            foreach (ModulePlayer p in _zone.Players())
                _zone.Send(p.Pid, PackId, payload);
        }
        else
        {
            _zone.Send(to.Pid!.Value, PackId, payload);
        }
    }

    void IServerModuleHost.Message(int pid, string text) => _zone.Message(pid, text);

    void IServerModuleHost.ArenaMessage(string text) => _zone.ArenaMessage(text);

    IReadOnlyList<ModulePlayer> IServerModuleHost.Players() => _zone.Players();

    // ---- helpers ----

    private void Notify(string eventName, ModulePlayer p) => Guard(eventName, () =>
    {
        Module.Notify(eventName, Module.PlayerValue(p));
        return true;
    }, true);

    private T Guard<T>(string what, Func<T> body, T onFault)
    {
        lock (_gate)
        {
            try
            {
                Sandbox.SetTime(_clock.ElapsedMilliseconds);
                return body();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _zone.Log(true, $"{Name}: {what}: host fault {ex.GetType().Name}: {ex.Message}");
                return onFault;
            }
            finally
            {
                if (Sandbox.Disabled && !_wasDisabled)
                    _zone.Log(true, $"{Name}: disabled ({Sandbox.DisabledReason}); its requests are allowed until it is reloaded");
                _wasDisabled = Sandbox.Disabled;
            }
        }
    }

    private bool Report(string what, LuaOutcome outcome)
    {
        if (outcome.IsError)
            _zone.Log(true, $"{Name}: {what}: {outcome.ClassName}{(outcome.Message is { } m ? $": {m}" : "")}");
        return !outcome.IsError;
    }

    private void OnEffect(ScriptEffect effect)
    {
        switch (effect)
        {
            case PrintEffect p:
                _zone.Log(false, $"{Name}: {p.Line}");
                break;
            case HandlerErrorEffect e:
                _zone.Log(true, $"{Name}: handler error: {e.Kind}{(e.Message is { } m ? $": {m}" : "")}");
                break;
        }
    }

    /// <summary>Reads a file of the module (the main chunk, or <c>scripts/…</c> for require).</summary>
    private byte[]? ReadModuleFile(string relative)
    {
        string full = Path.GetFullPath(Path.Combine(Directory, relative));
        if (!full.StartsWith(Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        return File.Exists(full) ? File.ReadAllBytes(full) : null;
    }
}
