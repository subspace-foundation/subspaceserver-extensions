using System.Text;
using System.Text.Json.Nodes;
using MoonSharp.Interpreter;
using OpenSubSpace.Lua;

namespace OpenSubSpace.Extensions.Tests.Lua;

/// <summary>
/// The <c>run</c> operation (spec page <c>lua-sandbox</c>, "Operations") for the
/// <c>common</c> and <c>server</c> profiles: loads a script, performs the steps and returns
/// <c>{ "load": outcome, "steps": [outcome, ...] }</c>.
/// </summary>
public static class ScriptRunner
{
    public static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");

    public static JsonObject Run(JsonNode input)
    {
        string profile = (string)input["profile"]!;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (input["files"] is JsonObject fileNodes)
        {
            foreach ((string path, JsonNode? text) in fileNodes)
                files[path] = Encoding.UTF8.GetBytes((string)text!);
        }

        // Host time drives the vectors, so CPU time is not measured.
        var sandbox = new LuaSandbox(
            SandboxLimits.Default with { CpuPerSecond = null },
            path => files.GetValueOrDefault(path),
            randomSeed: 1);
        var effects = new List<JsonNode>();
        sandbox.Effect = e => effects.Add(EffectJson(e));

        ServerModule? module = null;
        switch (profile)
        {
            case "common":
                break;
            case "server":
                JsonNode? host = input["host"];
                var store = new MemoryModuleStore(
                    (host?["store"] as JsonObject)?.Select(kv => KeyValuePair.Create(LuaBytes.FromText(kv.Key), LuaBytes.FromText((string)kv.Value!))));
                var players = ((host?["players"] as JsonArray) ?? []).Select(p => Player(p!)).ToList();
                module = new ServerModule(sandbox, new RecordingHost(sandbox, players), store);
                break;
            default:
                throw new InvalidDataException($"profile {profile} is not run by a server");
        }

        byte[] source = input["source_file"] is JsonNode file
            ? File.ReadAllBytes(Path.Combine(Fixtures, (string)file!))
            : Encoding.UTF8.GetBytes((string)input["source"]!);

        JsonObject load = OutcomeJson(sandbox.Load(source), effects);
        var steps = new JsonArray();
        foreach (JsonNode? step in (input["steps"] as JsonArray) ?? [])
        {
            effects.Clear();
            if (step!["at_ms"] is JsonNode at)
                sandbox.SetTime((long)at);

            LuaOutcome outcome;
            if (step["call"] is JsonNode call)
            {
                outcome = sandbox.Call((string)call!, Args(sandbox, step["args"]));
            }
            else if (step["advance_to_ms"] is JsonNode to)
            {
                outcome = sandbox.AdvanceTo((long)to);
            }
            else if (step["reload"] is JsonNode reload)
            {
                outcome = sandbox.Reload(Encoding.UTF8.GetBytes((string)reload!));
            }
            else if (step["event"] is JsonNode ev)
            {
                string name = (string)ev!;
                DynValue[] args = Args(sandbox, step["args"]);
                if (module is null)
                    throw new InvalidDataException("event steps need the server profile");
                outcome = ServerModule.Events.TryGetValue(name, out bool isRequest) && isRequest
                    ? LuaOutcome.Ok([DynValue.NewBoolean(module.Ask(name, args))])
                    : Notify(module, name, args);
            }
            else if (step["game"] is JsonNode game)
            {
                if (module is null)
                    throw new InvalidDataException("game steps need the server profile");
                Game(module, (string)game!, step["data"]!);
                outcome = LuaOutcome.Empty;
            }
            else
            {
                throw new InvalidDataException($"unknown step {step.ToJsonString()}");
            }
            steps.Add(OutcomeJson(outcome, effects));
        }

        return new JsonObject { ["load"] = load, ["steps"] = steps };
    }

    /// <summary>A game event as the server's game code sees it; the module applies the delivery rules.</summary>
    private static void Game(ServerModule module, string kind, JsonNode data)
    {
        switch (kind)
        {
            case "kill":
                module.Kill(Player(data["killer"]!), Player(data["killed"]!), (int)data["bounty"]!, (int)data["flags"]!);
                break;
            case "chat":
                module.Chat((string)data["kind"]!, Player(data["from"]!), (string)data["text"]!, (int?)data["freq"]);
                break;
            default:
                throw new InvalidDataException($"unknown game event {kind}");
        }
    }

    private static ModulePlayer Player(JsonNode p) => new((int)p["pid"]!, (string)p["name"]!, (int)p["ship"]!, (int)p["freq"]!);

    private static LuaOutcome Notify(ServerModule module, string name, DynValue[] args)
    {
        module.Notify(name, args);
        return LuaOutcome.Empty;
    }

    private static DynValue[] Args(LuaSandbox sandbox, JsonNode? args) =>
        [.. ((args as JsonArray) ?? []).Select(a => ToLua(sandbox.Script, a))];

    public static JsonObject OutcomeJson(LuaOutcome outcome, List<JsonNode> effects) =>
        outcome.IsError
            ? new JsonObject { ["error"] = outcome.ClassName }
            : new JsonObject
            {
                ["values"] = new JsonArray([.. outcome.Values.Select(ToJson)]),
                ["effects"] = new JsonArray([.. effects.Select(e => e.DeepClone())]),
            };

    private static JsonNode EffectJson(ScriptEffect e) => e switch
    {
        PrintEffect p => new JsonObject { ["print"] = p.Line },
        SendEffect s => new JsonObject
        {
            ["send"] = new JsonObject
            {
                ["to"] = s.To.Pid is int pid ? JsonValue.Create(pid) : JsonValue.Create("arena"),
                ["payload_hex"] = Convert.ToHexStringLower(s.Payload),
            },
        },
        MessageEffect m => new JsonObject { ["message"] = new JsonObject { ["to"] = m.To, ["text"] = m.Text } },
        ArenaMessageEffect a => new JsonObject { ["arena_message"] = a.Text },
        HandlerErrorEffect h => new JsonObject { ["handler_error"] = LuaOutcome.Error(h.Kind).ClassName },
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };

    // ---- values ----

    public static DynValue ToLua(Script script, JsonNode? node)
    {
        switch (node)
        {
            case null:
                return DynValue.Nil;
            case JsonArray array:
            {
                var t = new Table(script);
                foreach (JsonNode? item in array)
                    t.Append(ToLua(script, item));
                return DynValue.NewTable(t);
            }
            case JsonObject obj when obj["bytes_hex"] is JsonNode hex && obj.Count == 1:
                return DynValue.NewString(LuaBytes.FromBytes(Convert.FromHexString((string)hex!)));
            case JsonObject obj:
            {
                var t = new Table(script);
                foreach ((string k, JsonNode? v) in obj)
                    t.Set(LuaBytes.FromText(k), ToLua(script, v));
                return DynValue.NewTable(t);
            }
            case JsonValue v when v.TryGetValue(out bool b):
                return DynValue.NewBoolean(b);
            case JsonValue v when v.TryGetValue(out string? s):
                return DynValue.NewString(LuaBytes.FromText(s!));
            default:
                return DynValue.NewNumber(node.GetValue<double>());
        }
    }

    public static JsonNode? ToJson(DynValue v)
    {
        switch (v.Type)
        {
            case DataType.Nil:
            case DataType.Void:
                return null;
            case DataType.Boolean:
                return JsonValue.Create(v.Boolean);
            case DataType.Number:
                return JsonValue.Create(v.Number);
            case DataType.String:
                return JsonValue.Create(LuaBytes.ToText(v.String));
            case DataType.Table:
            {
                Table t = v.Table;
                List<TablePair> pairs = [.. t.Pairs];
                bool isArray = pairs.All(p => p.Key.Type == DataType.Number)
                    && pairs.Select(p => p.Key.Number).OrderBy(n => n).SequenceEqual(Enumerable.Range(1, pairs.Count).Select(i => (double)i));
                if (isArray)
                    return new JsonArray([.. Enumerable.Range(1, pairs.Count).Select(i => ToJson(t.Get(i)))]);
                var obj = new JsonObject();
                foreach (TablePair p in pairs)
                    obj[p.Key.Type == DataType.String ? LuaBytes.ToText(p.Key.String) : p.Key.ToPrintString()] = ToJson(p.Value);
                return obj;
            }
            default:
                return JsonValue.Create(v.ToPrintString());
        }
    }

    /// <summary>Records the module's actions as effects, in order with its prints.</summary>
    private sealed class RecordingHost(LuaSandbox sandbox, IReadOnlyList<ModulePlayer> players) : IServerModuleHost
    {
        public void Send(SendTarget to, byte[] payload) => sandbox.Effect?.Invoke(new SendEffect(to, payload));

        public void Message(int pid, string text) => sandbox.Effect?.Invoke(new MessageEffect(pid, text));

        public void ArenaMessage(string text) => sandbox.Effect?.Invoke(new ArenaMessageEffect(text));

        public IReadOnlyList<ModulePlayer> Players() => players;
    }
}
