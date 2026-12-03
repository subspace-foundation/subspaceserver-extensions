using System.Text;
using System.Text.Json;
using OpenSubSpace.Lua;

namespace OpenSubSpace.Extensions.Plugin.Lua;

/// <summary>
/// A module's saved data in a JSON file, so it survives reloads and restarts. Keys and values
/// are Lua byte strings, kept as base64. Each <c>set</c> rewrites the file (at most 64 KiB) by
/// writing a temporary file and moving it over the old one.
/// </summary>
public sealed class FileModuleStore : IModuleStore
{
    private readonly string _path;
    private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);
    private readonly Action<string>? _onError;

    public FileModuleStore(string path, Action<string>? onError = null)
    {
        _path = path;
        _onError = onError;
        try
        {
            if (File.Exists(path))
            {
                var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
                foreach ((string k, string v) in saved)
                    _data[Decode(k)] = Decode(v);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or FormatException or UnauthorizedAccessException)
        {
            _onError?.Invoke($"store {path} not read ({ex.GetType().Name}); starting empty");
            _data.Clear();
        }
    }

    public string? Get(string key) => _data.GetValueOrDefault(key);

    public void Set(string key, string? value)
    {
        if (value is null)
            _data.Remove(key);
        else
            _data[key] = value;
        Save();
    }

    public IEnumerable<KeyValuePair<string, string>> Entries => _data;

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data.ToDictionary(kv => Encode(kv.Key), kv => Encode(kv.Value))));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The value is kept in memory; the next set tries again.
            _onError?.Invoke($"store {_path} not saved ({ex.GetType().Name})");
        }
    }

    private static string Encode(string luaBytes) => Convert.ToBase64String(LuaBytes.ToBytes(luaBytes));

    private static string Decode(string base64) => LuaBytes.FromBytes(Convert.FromBase64String(base64));
}
