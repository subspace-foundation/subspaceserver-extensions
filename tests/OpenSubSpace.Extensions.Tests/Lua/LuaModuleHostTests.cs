using OpenSubSpace.Extensions.Plugin.Lua;
using OpenSubSpace.Lua;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Lua;

/// <summary>The plugin's module host: files, events, actions and recovery, without a zone.</summary>
public sealed class LuaModuleHostTests : IDisposable
{
    private const string Pack = "example.test-pack";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lua-host-tests-{Guid.NewGuid():N}");
    private readonly FakeZone _zone = new();

    private static readonly ModulePlayer Alice = new(1, "Alice", 0, 0);
    private static readonly ModulePlayer Bob = new(2, "Bob", 8, 8025);

    public LuaModuleHostTests() => Directory.CreateDirectory(Path.Combine(_root, "mod", "scripts"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ModuleDir => Path.Combine(_root, "mod");

    private void WriteMain(string source) => File.WriteAllText(Path.Combine(ModuleDir, LuaModuleHost.MainFile), source);

    private LuaModuleHost NewHost(IModuleStore? store = null, string? pack = Pack) =>
        new("mod", pack, ModuleDir, _zone, store ?? new MemoryModuleStore());

    [Fact]
    public void GreetsOnEnter()
    {
        WriteMain("""
            on('player.enter', function(p) server.message(p.pid, 'Welcome, ' .. p.name .. '!') end)
            on('player.leave', function(p) server.arena_message(p.name .. ' left') end)
            """);
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        host.PlayerEnter(Alice);
        host.PlayerLeave(Alice);
        Assert.Equal([(1, "Welcome, Alice!")], _zone.Messages);
        Assert.Equal(["Alice left"], _zone.ArenaMessages);
    }

    [Fact]
    public void DataIsEchoedToPackHoldersInTheArena()
    {
        _zone.Players.AddRange([Alice, Bob]);
        _zone.Holders.Add(1); // Bob has no pack: the zone sends him nothing
        WriteMain("on('ext.data', function(p, payload) server.send('arena', payload .. string.char(p.pid)) end)");
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        host.Data(Bob, [0xff, 0x00]);
        (int pid, string pack, byte[] payload) = Assert.Single(_zone.Sent);
        Assert.Equal((1, Pack), (pid, pack));
        Assert.Equal(new byte[] { 0xff, 0x00, 2 }, payload);
    }

    [Fact]
    public void ModuleWithoutPackSendsNothing()
    {
        _zone.Players.Add(Alice);
        _zone.Holders.Add(1);
        WriteMain("on('player.enter', function(p) server.send(p.pid, 'x') end)");
        LuaModuleHost host = NewHost(pack: null);
        Assert.True(host.Start());
        host.PlayerEnter(Alice);
        Assert.Empty(_zone.Sent);
    }

    [Fact]
    public void RequestsCanBeDeniedAndFailOpen()
    {
        WriteMain("""
            on('ship_change.request', function(p, ship) return ship ~= 7 end)
            on('freq_change.request', function(p, freq) error('broken') end)
            """);
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        Assert.False(host.AskShip(Alice, 7));
        Assert.True(host.AskShip(Alice, 1));
        Assert.True(host.AskFreq(Alice, 3)); // a failing handler is no objection
        Assert.Contains(_zone.Logs, l => l.Warning && l.Message.Contains("handler error"));
    }

    [Fact]
    public void RunawayHandlerIsStoppedAndModuleIsDisabledAfterRepeats()
    {
        WriteMain("""
            on('player.enter', function(p) while true do end end)
            on('ship_change.request', function() return false end)
            """);
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        for (int i = 0; i < 3; i++)
            host.PlayerEnter(Alice); // returns: the budget stops the loop
        Assert.True(host.Sandbox.Disabled);
        Assert.True(host.AskShip(Alice, 1)); // a disabled module's requests are allowed
        Assert.Contains(_zone.Logs, l => l.Warning && l.Message.Contains("disabled"));
    }

    [Fact]
    public void FailedReloadKeepsTheRunningVersion()
    {
        WriteMain("on('player.enter', function(p) server.message(p.pid, 'v1') end)");
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());

        WriteMain("on('player.enter', function(p) server.message(p.pid, 'v2') end"); // syntax error
        Assert.False(host.Reload());
        host.PlayerEnter(Alice);

        WriteMain("""
            on('player.enter', function(p) server.message(p.pid, 'v3') end)
            on('module.unload', function() server.arena_message('bye') end)
            """);
        Assert.True(host.Reload());
        host.PlayerEnter(Alice);
        host.Stop();

        Assert.Equal([(1, "v1"), (1, "v3")], _zone.Messages);
        Assert.Equal(["bye"], _zone.ArenaMessages);
    }

    [Fact]
    public void RequireReadsTheModulesScripts()
    {
        File.WriteAllText(Path.Combine(ModuleDir, "scripts", "greet.lua"), "return function(n) return 'hi ' .. n end");
        WriteMain("local greet = require('greet') on('player.enter', function(p) server.message(p.pid, greet(p.name)) end)");
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        host.PlayerEnter(Bob);
        Assert.Equal([(2, "hi Bob")], _zone.Messages);
    }

    [Fact]
    public void MissingMainChunkIsReported()
    {
        LuaModuleHost host = NewHost();
        Assert.False(host.Start());
        Assert.Contains(_zone.Logs, l => l.Warning && l.Message.Contains("main.lua"));
        host.PlayerEnter(Alice); // nothing runs, nothing throws
        Assert.True(host.AskShip(Alice, 1));
    }

    [Fact]
    public void StoreSurvivesARestart()
    {
        string path = Path.Combine(_root, "store", "arena", "mod.json");
        WriteMain("""
            on('player.enter', function(p)
              local n = tonumber(store.get('visits') or '0') + 1
              store.set('visits', tostring(n))
              store.set('raw', '\0\255')
              server.message(p.pid, 'visit ' .. n)
            end)
            """);
        LuaModuleHost first = NewHost(new FileModuleStore(path));
        Assert.True(first.Start());
        first.PlayerEnter(Alice);
        first.Stop();

        var reopened = new FileModuleStore(path);
        Assert.Equal("\0ÿ", reopened.Get("raw"));
        LuaModuleHost second = NewHost(reopened);
        Assert.True(second.Start());
        second.PlayerEnter(Alice);
        Assert.Equal([(1, "visit 1"), (1, "visit 2")], _zone.Messages);
    }

    [Fact]
    public void TimersFireOnTick()
    {
        WriteMain("timer.after(10, function() server.arena_message('tick') end)");
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        host.Tick();
        Assert.Empty(_zone.ArenaMessages);
        Thread.Sleep(50);
        host.Tick();
        Assert.Equal(["tick"], _zone.ArenaMessages);
    }

    [Fact]
    public async Task ConcurrentCallsFromManyThreadsAreSerialised()
    {
        _zone.Players.AddRange([Alice, Bob]);
        WriteMain("""
            local busy = false
            local function enter()
              assert(not busy, 'two calls at once') busy = true
              local n = #server.players()
              busy = false
              return n
            end
            on('player.enter', function() enter() end)
            on('ext.data', function() enter() end)
            on('ship_change.request', function() enter() return true end)
            timer.every(10, function() enter() end)
            """);
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());

        Task Run(Action a) => Task.Run(() => { for (int i = 0; i < 200; i++) a(); });
        Task all = Task.WhenAll(
            Run(() => host.PlayerEnter(Alice)),
            Run(() => host.Data(Bob, [1])),
            Run(() => Assert.True(host.AskShip(Alice, 3))),
            Run(host.Tick),
            Run(() => host.Reload()));
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30))));
        await all;
        Assert.DoesNotContain(_zone.Logs, l => l.Warning);
    }

    [Theory]
    [InlineData("greeting:example.greeting other", "greeting=example.greeting;other=")]
    [InlineData("a, b:p.q ,a:dup", "a=;b=p.q")]
    [InlineData("../evil ok bad: x/y", "ok=")]
    [InlineData(null, "")]
    public void ParsesModulesSetting(string? setting, string expected)
    {
        string actual = string.Join(';', LuaModule.ParseModules(setting).Select(kv => $"{kv.Key}={kv.Value}"));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void KillAndChatEventsReachHandlers()
    {
        WriteMain("""
            on('player.kill', function(k, d, bounty, flags) server.arena_message(k.name .. '>' .. d.name .. ' ' .. bounty .. ' ' .. flags) end)
            on('chat.message', function(p, kind, text, freq) server.arena_message(kind .. ' ' .. p.name .. ' ' .. tostring(freq) .. ' ' .. text) end)
            """);
        LuaModuleHost host = NewHost();
        Assert.True(host.Start());
        host.Kill(Alice, Bob, 40, 2);
        host.Chat("public", Alice, "hi", 3); // public carries no freq
        host.Chat("team", Alice, "on me", 0);
        host.Chat("freq", Alice, "gg", 1);
        host.Chat("private", Alice, "psst", null);
        host.Chat("command", Alice, "?help", null);
        Assert.Equal(["Alice>Bob 40 2", "public Alice nil hi", "team Alice 0 on me", "freq Alice 1 gg"], _zone.ArenaMessages);
    }

    [Theory]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Pub, "public")]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.PubMacro, "public")]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Freq, "team")]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.EnemyFreq, "freq")]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Private, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.RemotePrivate, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Arena, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Chat, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.ModChat, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.Command, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.BillerCommand, null)]
    [InlineData(SS.Core.ComponentInterfaces.ChatMessageType.SysopWarning, null)]
    public void ChatTypesMapToSpecKinds(SS.Core.ComponentInterfaces.ChatMessageType type, string? kind) =>
        Assert.Equal(kind, LuaModule.ChatKind(type));

    [Fact]
    public void KillAnnouncerExample()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "examples", "lua", "kill-announcer");
        var host = new LuaModuleHost("kill-announcer", null, dir, _zone, new MemoryModuleStore());
        Assert.True(host.Start());
        for (int i = 0; i < 3; i++)
            host.Kill(Alice, Bob, 10 + i, i == 0 ? 1 : 0);
        host.Kill(Bob, Bob, 0, 0);
        host.Chat("public", Alice, "!kills", null);
        host.Chat("private", Alice, "!kills", null); // never delivered
        Assert.Equal(
            [
                "Alice killed Bob (10) and took 1 flag",
                "Alice killed Bob (11)",
                "Alice killed Bob (12)",
                "Alice is on a 3-kill streak!",
                "Bob self-destructed",
            ],
            _zone.ArenaMessages);
        Assert.Equal([(1, "Kills this session: 3")], _zone.Messages);
        Assert.DoesNotContain(_zone.Logs, l => l.Warning);
    }

    private sealed class FakeZone : IModuleZone
    {
        public readonly List<ModulePlayer> Players = [];
        public readonly HashSet<int> Holders = [];
        public readonly List<(int Pid, string Pack, byte[] Payload)> Sent = [];
        public readonly List<(int Pid, string Text)> Messages = [];
        public readonly List<string> ArenaMessages = [];
        public readonly List<(bool Warning, string Message)> Logs = [];

        IReadOnlyList<ModulePlayer> IModuleZone.Players() => Players;

        public bool Send(int pid, string packId, byte[] payload)
        {
            if (!Holders.Contains(pid))
                return false;
            Sent.Add((pid, packId, payload));
            return true;
        }

        public void Message(int pid, string text) => Messages.Add((pid, text));

        public void ArenaMessage(string text) => ArenaMessages.Add(text);

        public void Log(bool warning, string message) => Logs.Add((warning, message));
    }
}
