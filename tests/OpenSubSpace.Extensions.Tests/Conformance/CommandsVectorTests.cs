using System.Text.Json.Nodes;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>Runs every case of the vendored <c>commands</c> vectors through <see cref="CommandList"/>.</summary>
public class CommandsVectorTests
{
    private const string Spec = "commands";

    private static readonly string VectorDir = Path.Combine(AppContext.BaseDirectory, "vectors", Spec);

    private static readonly string[] Files = ["answer.json", "encode.json", "messages.json"];

    private static readonly (CommandTargets Bit, string Name)[] TargetNames =
    [
        (CommandTargets.None, "none"),
        (CommandTargets.Player, "player"),
        (CommandTargets.Team, "team"),
        (CommandTargets.Arena, "arena"),
    ];

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (string file in Files)
        {
            foreach (JsonNode? c in Load(file)["cases"]!.AsArray())
                data.Add(file, (string)c!["id"]!);
        }
        return data;
    }

    [Fact]
    public void Vectors_are_present_and_for_this_page()
    {
        Assert.Equal(Files, Directory.GetFiles(VectorDir, "*.json").Select(Path.GetFileName).Order());
        foreach (string file in Files)
        {
            JsonNode doc = Load(file);
            Assert.Equal(Spec, (string?)doc["spec"]);
            Assert.Equal("0.1.0", (string?)doc["spec_version"]);
            Assert.NotEmpty(doc["cases"]!.AsArray());
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string file, string id)
    {
        JsonNode c = Load(file)["cases"]!.AsArray().Single(x => (string?)x!["id"] == id)!;
        JsonNode input = c["input"]!;
        JsonNode expect = c["expect"]!;

        switch ((string?)c["op"])
        {
            case "decode":
            {
                ExtMsg msg = Msg(input["msg"]);
                byte[] body = VectorJson.Hex(input["body_hex"]);
                if (expect["error"] is JsonNode error)
                {
                    ExtFrameException ex = Assert.Throws<ExtFrameException>(() => CommandList.Decode(msg, body));
                    Assert.Equal((string?)error, VectorJson.ErrorName(ex.Code));
                }
                else
                {
                    AssertJson(expect["ok"]!, ToJson(CommandList.Decode(msg, body)));
                }
                break;
            }
            case "encode":
            {
                ExtBody body = FromJson(Msg(input["msg"]), input["message"]!);
                string hex = Convert.ToHexStringLower(CommandList.Encode(body));
                Assert.Equal((string?)expect["ok"]!["body_hex"], hex);
                break;
            }
            case "answer":
            {
                CmdListBody answer = CommandList.Answer(
                    (uint)input["held"]!,
                    (uint)input["current"]!,
                    [.. input["commands"]!.AsArray().Select(e => Entry(e!))]);
                AssertJson(expect["ok"]!, ToJson(answer));
                break;
            }
            default:
                Assert.Fail($"unknown op {c["op"]}");
                break;
        }
    }

    [Fact]
    public void A_list_too_large_for_one_body_loses_help_first()
    {
        string help = new('h', CommandList.MaxHelp);
        List<CommandEntry> many = [.. Enumerable.Range(0, 200).Select(i =>
            new CommandEntry($"c{i:000}", CommandTargets.None, "", "", "s", help))];

        List<CommandEntry> fitted = CommandList.Fit(many);

        Assert.Equal(200, fitted.Count);
        Assert.True(CommandList.Encode(new CmdListBody(1, false, fitted)).Length <= CommandList.MaxBody);
        Assert.Contains(fitted, e => e.Help.Length > 0);
        Assert.All(fitted, e => Assert.Equal("s", e.Summary));
    }

    [Fact]
    public void A_list_too_large_without_help_loses_its_last_entries()
    {
        string Long(int n) => new('x', n);
        List<CommandEntry> many = [.. Enumerable.Range(0, CommandList.MaxCount).Select(i =>
            new CommandEntry($"{Long(28)}{i:0000}", CommandTargets.None, Long(CommandList.MaxCategory),
                Long(CommandList.MaxArgs), Long(CommandList.MaxSummary), "h"))];

        List<CommandEntry> fitted = CommandList.Fit(many);

        Assert.InRange(fitted.Count, 1, CommandList.MaxCount - 1);
        Assert.All(fitted, e => Assert.Equal("", e.Help));
        Assert.Equal(many.Take(fitted.Count).Select(e => e.Name), fitted.Select(e => e.Name));
        Assert.True(CommandList.Encode(new CmdListBody(1, false, fitted)).Length <= CommandList.MaxBody);
    }

    [Fact]
    public void Entries_from_help_text_pass_the_page()
    {
        CommandEntry e = CommandList.Entry(
            "Spec",
            CommandTargets.None | CommandTargets.Player,
            "PlayerCommand",
            "[<name>]",
            "Spectates a player.\r\nWith no name,\tthe arena's \u001b[1mbest\u001b[0m.")!;

        Assert.Equal("spec", e.Name);
        Assert.Equal("Spectates a player.", e.Summary);
        Assert.Equal("Spectates a player.\nWith no name, the arena's [1mbest[0m.", e.Help);
        CmdListBody body = new(1, false, [e]);
        Assert.Equal(body.Commands, ((CmdListBody)CommandList.Decode(ExtMsg.CmdList, CommandList.Encode(body))).Commands);

        // The help says no more than the summary: no help.
        Assert.Equal("", CommandList.Entry("x", CommandTargets.None, null, null, "Just this.")!.Help);
        // Names the page can't carry are left out.
        Assert.Null(CommandList.Entry("go to", CommandTargets.None, null, null, null));
        Assert.Null(CommandList.Entry(new string('a', 33), CommandTargets.None, null, null, null));
        Assert.Null(CommandList.Entry("ok", 0, null, null, null));
        // Text is cut on a character boundary.
        string summary = CommandList.Entry("x", CommandTargets.None, null, null, new string('é', 100))!.Summary;
        Assert.Equal(80, summary.Length);
    }

    // ---- JSON ----

    private static ExtMsg Msg(JsonNode? node) => (string?)node switch
    {
        "cmd_list_req" => ExtMsg.CmdListReq,
        "cmd_list" => ExtMsg.CmdList,
        "cmd_list_changed" => ExtMsg.CmdListChanged,
        var v => throw new InvalidDataException($"unknown msg '{v}'"),
    };

    private static JsonObject ToJson(ExtBody body) => body switch
    {
        CmdListReqBody b => new JsonObject { ["revision"] = b.Revision },
        CmdListChangedBody b => new JsonObject { ["revision"] = b.Revision },
        CmdListBody b => new JsonObject
        {
            ["revision"] = b.Revision,
            ["unchanged"] = b.Unchanged,
            ["commands"] = new JsonArray([.. b.Commands.Select(e => (JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["targets"] = new JsonArray([.. TargetNames.Where(t => e.Targets.HasFlag(t.Bit)).Select(t => (JsonNode)t.Name)]),
                ["category"] = e.Category,
                ["args"] = e.Args,
                ["summary"] = e.Summary,
                ["help"] = e.Help,
            })]),
        },
        _ => throw new ArgumentException(body.GetType().Name),
    };

    private static ExtBody FromJson(ExtMsg msg, JsonNode m) => msg switch
    {
        ExtMsg.CmdListReq => new CmdListReqBody((uint)m["revision"]!),
        ExtMsg.CmdListChanged => new CmdListChangedBody((uint)m["revision"]!),
        _ => new CmdListBody((uint)m["revision"]!, (bool)m["unchanged"]!, [.. m["commands"]!.AsArray().Select(e => Entry(e!))]),
    };

    private static CommandEntry Entry(JsonNode e)
    {
        CommandTargets targets = 0;
        foreach (JsonNode? t in e["targets"]!.AsArray())
            targets |= TargetNames.Single(n => n.Name == (string?)t).Bit;
        return new CommandEntry(
            (string)e["name"]!, targets, (string)e["category"]!, (string)e["args"]!, (string)e["summary"]!, (string)e["help"]!);
    }

    private static void AssertJson(JsonNode expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");

    private static JsonNode Load(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(VectorDir, file)))!;
}
