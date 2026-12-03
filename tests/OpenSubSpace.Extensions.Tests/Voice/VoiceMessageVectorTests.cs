using System.Text.Json.Nodes;
using OpenSubSpace.Extensions.Tests.Conformance;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Voice;

/// <summary>Runs the vendored voice-menu vectors against <see cref="VoiceMessage"/>.</summary>
public class VoiceMessageVectorTests
{
    private static readonly string File_ = Path.Combine(AppContext.BaseDirectory, "vectors", "voice-menu", "messages.json");

    private static JsonArray CasesArray() => JsonNode.Parse(File.ReadAllText(File_))!["cases"]!.AsArray();

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (JsonNode? c in CasesArray())
            data.Add((string)c!["id"]!);
        return data;
    }

    [Fact]
    public void Vectors_are_present() => Assert.NotEmpty(CasesArray());

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string id)
    {
        JsonNode c = CasesArray().Single(x => (string?)x!["id"] == id)!;
        JsonNode input = c["input"]!;
        JsonNode expect = c["expect"]!;

        JsonObject actual;
        string? error = null;
        try
        {
            actual = (string?)c["op"] switch
            {
                "decode" => ToJson(VoiceMessage.Decode(VectorJson.Hex(input["payload_hex"]))),
                "encode" => new JsonObject { ["payload_hex"] = Convert.ToHexStringLower(FromJson(input["message"]!).Encode()) },
                var op => throw new InvalidDataException($"unknown op {op}"),
            };
        }
        catch (VoiceMessageException ex)
        {
            actual = null!;
            error = VectorJson.ErrorName(ex.Code);
        }

        if (expect["error"] is JsonNode e)
        {
            Assert.Equal((string?)e, error);
        }
        else
        {
            Assert.Null(error);
            JsonNode expected = expect["ok"]!;
            Assert.True(VectorJson.Same(expected, actual), $"{id}:\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
        }
    }

    private static JsonObject ToJson(VoiceMessage m) => m switch
    {
        VoiceMessage.PlayReq r => new() { ["msg"] = "play_req", ["clip_id"] = r.ClipId },
        VoiceMessage.Play p => new() { ["msg"] = "play", ["clip_id"] = p.ClipId, ["pid"] = p.Pid },
        VoiceMessage.Nack n => new() { ["msg"] = "nack", ["reason"] = n.Reason },
        _ => throw new ArgumentOutOfRangeException(nameof(m)),
    };

    private static VoiceMessage FromJson(JsonNode m) => (string?)m["msg"] switch
    {
        "play_req" => new VoiceMessage.PlayReq((byte)m["clip_id"]!),
        "play" => new VoiceMessage.Play((byte)m["clip_id"]!, (ushort)m["pid"]!),
        "nack" => new VoiceMessage.Nack((byte)m["reason"]!),
        var msg => throw new InvalidDataException($"unknown msg {msg}"),
    };
}
