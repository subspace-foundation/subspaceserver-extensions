using System.Text.Json.Nodes;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>Runs every case of the vendored position-rate vectors against <see cref="PositionThinner"/>.</summary>
public class PositionRateVectorTests
{
    private const string Spec = "position-rate";

    private static readonly string VectorDir = Path.Combine(AppContext.BaseDirectory, "vectors", Spec);

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (JsonNode? c in Load()["cases"]!.AsArray())
            data.Add((string)c!["id"]!);
        return data;
    }

    [Fact]
    public void Vectors_are_present_and_for_this_page()
    {
        Assert.Equal(["thin.json"], Directory.GetFiles(VectorDir, "*.json").Select(Path.GetFileName));
        JsonNode doc = Load();
        Assert.Equal(Spec, (string?)doc["spec"]);
        Assert.Equal("0.1.0", (string?)doc["spec_version"]);
        Assert.NotEmpty(doc["cases"]!.AsArray());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string id)
    {
        JsonNode c = Load()["cases"]!.AsArray().Single(x => (string?)x!["id"] == id)!;
        Assert.Equal("thin", (string?)c["op"]);
        JsonNode input = c["input"]!;
        ushort interval = (ushort)input["classic_interval"]!;

        var thinner = new PositionThinner();
        bool[] due = [.. input["packets"]!.AsArray().Select(p =>
            thinner.Due((uint)p!["t"]!, interval, (bool?)p["always"] ?? false))];

        bool[] expected = [.. c["expect"]!["ok"]!["due"]!.AsArray().Select(x => (bool)x!)];
        Assert.Equal(expected, due);
    }

    [Fact]
    public void Reset_makes_the_next_packet_due()
    {
        var thinner = new PositionThinner();
        Assert.True(thinner.Due(0, 10, false));
        Assert.False(thinner.Due(5, 10, false));
        thinner.Reset();
        Assert.True(thinner.Due(6, 10, false));
    }

    private static JsonNode Load() => JsonNode.Parse(File.ReadAllText(Path.Combine(VectorDir, "thin.json")))!;
}
