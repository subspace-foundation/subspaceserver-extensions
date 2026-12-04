using System.Text.Json.Nodes;
using OpenSubSpace.Extensions.Tests.Conformance;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Lua;

/// <summary>
/// Runs every vendored <c>lua-sandbox</c> and <c>lua-server-api</c> case. The
/// <c>lua-client-api</c> cases are for client packs, which a server does not run.
/// </summary>
public class LuaVectorTests
{
    private static readonly string[] Pages = ["lua-sandbox", "lua-server-api"];

    private static IEnumerable<(string Name, JsonNode Case)> All()
    {
        foreach (string page in Pages)
        {
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "vectors", page), "*.json").Order())
            {
                foreach (JsonNode? c in JsonNode.Parse(File.ReadAllText(file))!["cases"]!.AsArray())
                    yield return ($"{page}/{Path.GetFileNameWithoutExtension(file)}/{(string)c!["id"]!}", c);
            }
        }
    }

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach ((string name, _) in All())
            data.Add(name);
        return data;
    }

    [Fact]
    public void Every_sandbox_and_server_case_is_here() =>
        Assert.Equal(150 + 27 + 6, All().Count());

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string name)
    {
        JsonNode c = All().Single(x => x.Name == name).Case;
        Assert.Equal("run", (string?)c["op"]);

        JsonObject actual = ScriptRunner.Run(c["input"]!);

        JsonNode expected = c["expect"]!["ok"]!;
        Assert.True(VectorJson.Same(expected, actual), $"{name}:\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }
}
