using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Core.Configuration;
using Microsoft.Extensions.ObjectPool;
using SS.Utilities.Collections;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>An <see cref="IConfigManager"/> serving <c>global.conf</c> settings from a dictionary.</summary>
public sealed class FakeConfig(Dictionary<string, string> global) : IConfigManager
{
    public ConfigHandle Global => null!; // only ever passed back to GetStr

    public string? GetStr(ConfigHandle handle, ReadOnlySpan<char> section, ReadOnlySpan<char> key) =>
        global.GetValueOrDefault($"{section}:{key}");

    private static NotSupportedException Unused() => new("not used by these tests");

    public Task<ConfigHandle?> OpenConfigFileAsync(string? arena, string? name) => throw Unused();
    public Task<ConfigHandle?> OpenConfigFileAsync(string? arena, string? name, ConfigChangedDelegate changedCallback) => throw Unused();
    public Task<ConfigHandle?> OpenConfigFileAsync<TState>(string? arena, string? name, ConfigChangedDelegate<TState> changedCallback, TState state) => throw Unused();
    public void CloseConfigFile(ConfigHandle handle) => throw Unused();
    public int GetInt(ConfigHandle handle, ReadOnlySpan<char> section, ReadOnlySpan<char> key, int defaultValue) =>
        int.TryParse(GetStr(handle, section, key), out int v) ? v : defaultValue;
    public bool GetBool(ConfigHandle handle, ReadOnlySpan<char> section, ReadOnlySpan<char> key, bool defaultValue) => throw Unused();
    public T GetEnum<T>(ConfigHandle handle, ReadOnlySpan<char> section, ReadOnlySpan<char> key, T defaultValue) where T : struct, Enum => throw Unused();
    public void SetStr(ConfigHandle handle, string section, string key, string value, string? comment, bool permanent, ModifyOptions options = ModifyOptions.None) => throw Unused();
    public void SetInt(ConfigHandle handle, string section, string key, int value, string? comment, bool permanent, ModifyOptions options = ModifyOptions.None) => throw Unused();
    public void SetEnum<T>(ConfigHandle handle, string section, string key, T value, string comment, bool permanent, ModifyOptions options = ModifyOptions.None) where T : struct, Enum => throw Unused();
    public Task<bool> SaveStandaloneCopyAsync(ConfigHandle handle, string filePath) => throw Unused();
}

/// <summary>An <see cref="IArenaManager"/> with no arenas; arena data slots are handed out and freed.</summary>
public sealed class FakeArenas : IArenaManager
{
    public int ArenaDataAllocated { get; private set; }

    public ArenaDataKey<T> AllocateArenaData<T>() where T : class, new()
    {
        ArenaDataAllocated++;
        return default;
    }

    public bool FreeArenaData<T>(ref ArenaDataKey<T> key)
    {
        ArenaDataAllocated--;
        return true;
    }

    public Arena? FindArena(ReadOnlySpan<char> name) => null;

    private static NotSupportedException Unused() => new("not used by these tests");

    public void Lock() => throw Unused();
    public void Unlock() => throw Unused();
    public Dictionary<string, Arena>.ValueCollection Arenas => throw Unused();
    public bool RecycleArena(Arena arena) => throw Unused();
    public void SendToArena(Player player, ReadOnlySpan<char> arenaName, int spawnX, int spawnY) => throw Unused();
    public void GetPopulationSummary(out int total, out int playing) => throw Unused();
    public ArenaDataKey<T> AllocateArenaData<T>(IPooledObjectPolicy<T> policy) where T : class => throw Unused();
    public ArenaDataKey<T> AllocateArenaData<T>(ObjectPool<T> pool) where T : class => throw Unused();
    public void AddHold(Arena arena) => throw Unused();
    public void RemoveHold(Arena arena) => throw Unused();
    public ReadOnlyTrie KnownArenaNames => throw Unused();
    public void SendArenaResponse(Player player) => throw Unused();
    public void LeaveArena(Player player) => throw Unused();
}
