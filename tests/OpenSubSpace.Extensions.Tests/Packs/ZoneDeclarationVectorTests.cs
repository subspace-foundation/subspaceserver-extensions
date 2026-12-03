using System.Text.Json.Nodes;
using OpenSubSpace.Extensions.Plugin.Packs;
using OpenSubSpace.Extensions.Tests.Conformance;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Packs;

/// <summary>Runs the vendored pack-format <c>parse_packs_setting</c> vectors against <see cref="PacksSetting"/>.</summary>
public class ZoneDeclarationVectorTests
{
    private static readonly string File_ = Path.Combine(AppContext.BaseDirectory, "vectors", "pack-format", "zone-declaration.json");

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
        Assert.Equal("parse_packs_setting", (string?)c["op"]);
        JsonNode input = c["input"]!;

        PacksSetting? setting = PacksSetting.Parse((string?)input["required"], (string?)input["optional"], out PacksError? error);

        JsonObject actual = setting is not null
            ? new JsonObject
            {
                ["valid"] = true,
                ["required"] = Entries(setting.Required),
                ["optional"] = Entries(setting.Optional),
            }
            : new JsonObject
            {
                ["valid"] = false,
                ["code"] = error!.Code,
                ["where"] = error.Where,
                ["message"] = error.Message,
            };

        JsonNode expected = c["expect"]!["ok"]!;
        Assert.True(VectorJson.Same(expected, actual), $"{id}:\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }

    private static JsonArray Entries(IEnumerable<PackRef> refs) =>
        new([.. refs.Select(r => (JsonNode)new JsonObject { ["pack_id"] = r.PackId, ["version"] = r.Version })]);
}
