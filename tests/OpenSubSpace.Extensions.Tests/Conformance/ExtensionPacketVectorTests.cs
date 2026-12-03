using System.Text.Json.Nodes;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>
/// Runs every case of the vendored extension-packet vectors (decode, encode, check_ack)
/// against <see cref="ExtCodec"/>.
/// </summary>
public class ExtensionPacketVectorTests
{
    private const string Spec = "extension-packet";

    private static readonly string VectorDir = Path.Combine(AppContext.BaseDirectory, "vectors", Spec);

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (string file in Directory.GetFiles(VectorDir, "*.json").Order())
        {
            foreach (JsonNode? c in Load(file)["cases"]!.AsArray())
                data.Add(Path.GetFileName(file), (string)c!["id"]!);
        }
        return data;
    }

    [Fact]
    public void Vectors_are_present_and_for_this_page()
    {
        string[] files = Directory.GetFiles(VectorDir, "*.json");
        Assert.Equal(["decode.json", "encode.json", "handshake.json"], files.Select(Path.GetFileName).Order());
        foreach (string file in files)
        {
            JsonNode doc = Load(file);
            Assert.Equal(Spec, (string?)doc["spec"]);
            Assert.NotEmpty(doc["cases"]!.AsArray());
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string file, string id)
    {
        JsonNode c = Load(Path.Combine(VectorDir, file))["cases"]!.AsArray().Single(x => (string?)x!["id"] == id)!;
        string op = (string)c["op"]!;
        JsonNode input = c["input"]!;
        JsonNode expect = c["expect"]!;

        JsonNode? actual;
        try
        {
            actual = Run(op, input);
        }
        catch (ExtFrameException ex)
        {
            string error = VectorJson.ErrorName(ex.Code);
            Assert.True(expect["error"] is not null, $"{id}: expected ok {expect["ok"]?.ToJsonString()}, got error {error}");
            Assert.Equal((string?)expect["error"], error);
            return;
        }

        Assert.True(expect["ok"] is not null, $"{id}: expected error {expect["error"]}, got ok {actual?.ToJsonString()}");
        Assert.True(VectorJson.Same(expect["ok"], actual), $"{id}:\nexpected {expect["ok"]!.ToJsonString()}\nactual   {actual?.ToJsonString()}");
    }

    private static JsonNode Run(string op, JsonNode input)
    {
        int maxFrame = (int?)input["max_frame"] ?? ExtCodec.DefaultMaxFrame;
        switch (op)
        {
            case "decode":
            {
                ExtFrame frame = ExtCodec.Decode(VectorJson.Hex(input["bytes_hex"]), VectorJson.Via(input["via"]), maxFrame);
                return VectorJson.FrameToJson(frame);
            }
            case "encode":
            {
                byte[] bytes = ExtCodec.Encode(VectorJson.FrameFromJson(input["frame"]!), VectorJson.Via(input["via"]), maxFrame);
                return new JsonObject { ["bytes_hex"] = Convert.ToHexStringLower(bytes) };
            }
            case "check_ack":
            {
                AckCheck r = ExtCodec.CheckAck(VectorJson.Hex(input["caps_hex"]), VectorJson.Hex(input["ack_hex"]));
                return new JsonObject
                {
                    ["ext_protocol"] = r.ExtProtocol,
                    ["caps"] = VectorJson.CapsToJson(r.Caps),
                    ["max_frame"] = r.MaxFrame,
                };
            }
            default:
                throw new InvalidDataException($"unknown op '{op}'");
        }
    }

    private static JsonNode Load(string path) => JsonNode.Parse(File.ReadAllText(path))!;
}
