using MoonSharp.Interpreter;
using OpenSubSpace.Lua;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Lua;

/// <summary>Host-side cases beyond the shared vectors: escapes, recovery and overrun handling.</summary>
public class LuaSandboxTests
{
    private static LuaSandbox NewSandbox(SandboxLimits? limits = null) =>
        new(limits ?? SandboxLimits.Default with { CpuPerSecond = null }, randomSeed: 1);

    [Fact]
    public void BudgetInsideGsubCallbackCannotBeCaught()
    {
        var sb = NewSandbox();
        Assert.Equal(OutcomeKind.Values, sb.Load("""
            function f()
              return pcall(string.gsub, 'abc', '.', function() while true do end end)
            end
            """).Kind);
        Assert.Equal(OutcomeKind.Budget, sb.Call("f").Kind);
    }

    [Fact]
    public void BudgetInsideToStringMetamethodCannotBeCaught()
    {
        var sb = NewSandbox();
        sb.Load("""
            local t = setmetatable({}, { __tostring = function() while true do end end })
            function f() return pcall(tostring, t) end
            """);
        Assert.Equal(OutcomeKind.Budget, sb.Call("f").Kind);
    }

    [Fact]
    public void XpcallHandlerDoesNotSeeBudgetError()
    {
        var sb = NewSandbox();
        sb.Load("""
            seen = false
            function f() return xpcall(function() while true do end end, function() seen = true end) end
            function g() return seen end
            """);
        Assert.Equal(OutcomeKind.Budget, sb.Call("f").Kind);
        LuaOutcome g = sb.Call("g");
        Assert.Equal(OutcomeKind.Values, g.Kind);
        Assert.False(g.Values[0].Boolean);
    }

    [Fact]
    public void RunawayCallIsStoppedAndNextCallRuns()
    {
        var sb = NewSandbox();
        sb.Load("""
            function spin() while true do end end
            function ok() return 7 end
            """);
        Assert.Equal(OutcomeKind.Budget, sb.Call("spin").Kind);
        LuaOutcome ok = sb.Call("ok");
        Assert.Equal(OutcomeKind.Values, ok.Kind);
        Assert.Equal(7, ok.Values[0].Number);
    }

    [Fact]
    public void MemoryErrorDoesNotPoisonLaterCalls()
    {
        var sb = NewSandbox();
        sb.Load("""
            function hog() local t = {} for i = 1, 1e9 do t[i] = {i} end end
            function ok() return 'fine' end
            """);
        LuaOutcome hog = sb.Call("hog");
        Assert.True(hog.Kind is OutcomeKind.Memory or OutcomeKind.Budget, hog.Kind.ToString());
        Assert.Equal("fine", sb.Call("ok").Values[0].String);
    }

    [Fact]
    public void StringMetatableIsNotReachable()
    {
        var sb = NewSandbox();
        LuaOutcome o = sb.Load("""
            return getmetatable, debug, rawset, load, loadstring, dofile, io, os, collectgarbage
            """);
        Assert.Equal(OutcomeKind.Values, o.Kind);
        Assert.All(o.Values, v => Assert.True(v.IsNil()));

        // The string methods are the sandbox's own table: changing a script's string
        // library does not change what ("x"):upper() calls in another version.
        sb.Reload("string.upper = function() return 'hacked' end; function f() return ('x'):upper() end");
        Assert.Equal("X", sb.Call("f").Values[0].String);
    }

    [Fact]
    public void ThreeOverrunsDisableTheScript()
    {
        var sb = NewSandbox();
        sb.Load("function spin() while true do end end");
        for (int i = 0; i < 3; i++)
            Assert.Equal(OutcomeKind.Budget, sb.Call("spin").Kind);
        Assert.True(sb.Disabled);
        Assert.Equal(OutcomeKind.Disabled, sb.Call("spin").Kind);

        // A good reload enables it again.
        Assert.Equal(OutcomeKind.Values, sb.Reload("function spin() return 1 end").Kind);
        Assert.False(sb.Disabled);
        Assert.Equal(1, sb.Call("spin").Values[0].Number);
    }

    [Fact]
    public void FailedReloadKeepsTheOldScript()
    {
        var sb = NewSandbox();
        sb.Load("function v() return 1 end");
        Assert.Equal(OutcomeKind.Syntax, sb.Reload("function v( return 2").Kind);
        Assert.Equal(OutcomeKind.Runtime, sb.Reload("function v() return 3 end error('no')").Kind);
        Assert.Equal(OutcomeKind.Budget, sb.Reload("while true do end").Kind);
        Assert.Equal(1, sb.Call("v").Values[0].Number);
    }

    [Fact]
    public void LongPatternMatchesWork()
    {
        var sb = NewSandbox();
        LuaOutcome o = sb.Load("""
            local s = string.rep('ab', 1000)
            local n = select(2, s:gsub('a', 'x'))
            return n, s:match('^(.-)b*$'):len(), ('key = value'):match('^(%w+)%s*=%s*(%w+)$')
            """);
        Assert.Equal(OutcomeKind.Values, o.Kind);
        Assert.Equal(1000, o.Values[0].Number);
        Assert.Equal(1999, o.Values[1].Number);
        Assert.Equal("key", o.Values[2].String);
        Assert.Equal("value", o.Values[3].String);
    }

    [Fact]
    public void MetamethodsWorkThroughHostFunctions()
    {
        var sb = NewSandbox();
        LuaOutcome o = sb.Load("""
            local named = setmetatable({}, { __tostring = function() return 'T' end })
            local proxy = setmetatable({}, { __pairs = function() return next, { 5, 6 }, nil end })
            local upper = setmetatable({}, { __index = function(_, k) return k:upper() end })
            local sum = 0
            for _, v in pairs(proxy) do sum = sum + v end
            return select(2, pcall(tostring, named)), select(2, pcall(pairs, proxy)) ~= nil, sum,
              (string.gsub('ab', '%w', upper))
            """);
        Assert.Equal(OutcomeKind.Values, o.Kind);
        Assert.Equal("T", o.Values[0].String);
        Assert.True(o.Values[1].Boolean);
        Assert.Equal(11, o.Values[2].Number);
        Assert.Equal("AB", o.Values[3].String);
    }

    [Fact]
    public void PrintIsBoundedPerLineAndPerSecond()
    {
        var sb = NewSandbox();
        var lines = new List<string>();
        sb.Effect = e => lines.Add(((PrintEffect)e).Line);
        sb.Load("function f() for i = 1, 150 do print(string.rep('x', 2000)) end end");
        sb.Call("f");
        Assert.Equal(LuaSandbox.PrintLinesPerSecond, lines.Count);
        Assert.All(lines, l => Assert.Equal(LuaSandbox.PrintLineBytes, l.Length));
        sb.SetTime(1000);
        sb.Call("f");
        Assert.Equal(2 * LuaSandbox.PrintLinesPerSecond, lines.Count);
    }
}
