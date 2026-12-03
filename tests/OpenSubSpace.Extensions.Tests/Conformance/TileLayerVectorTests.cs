using System.Text.Json.Nodes;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>Runs the vendored tile-layer vectors against <see cref="TileLayer"/> and <see cref="TileOverlay"/>.</summary>
public class TileLayerVectorTests
{
    private static string FileOf(string name) => Path.Combine(AppContext.BaseDirectory, "vectors", "tile-layer", $"{name}.json");

    private static JsonArray CasesArray(string file) => JsonNode.Parse(File.ReadAllText(FileOf(file)))!["cases"]!.AsArray();

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (string file in new[] { "messages", "apply" })
        {
            foreach (JsonNode? c in CasesArray(file))
                data.Add(file, (string)c!["id"]!);
        }
        return data;
    }

    /// <summary>Every case is run: a file that lost cases would otherwise pass quietly.</summary>
    [Fact]
    public void Every_case_is_present()
    {
        Assert.Equal(38, CasesArray("messages").Count);
        Assert.Equal(13, CasesArray("apply").Count);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string file, string id)
    {
        JsonNode c = CasesArray(file).Single(x => (string?)x!["id"] == id)!;
        JsonNode input = c["input"]!;
        JsonNode expect = c["expect"]!;

        JsonNode actual = null!;
        string? error = null;
        try
        {
            actual = (string?)c["op"] switch
            {
                "decode" => ToJson(TileLayer.Decode(VectorJson.Hex(input["body_hex"]))),
                "encode" => new JsonObject { ["body_hex"] = Convert.ToHexStringLower(FromJson(input["message"]!).Encode()) },
                "apply" => Apply(input),
                var op => throw new InvalidDataException($"unknown op {op}"),
            };
        }
        catch (TileLayerException ex)
        {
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

    /// <summary>Every body that decodes encodes back to the same bytes, up to ignored trailing bytes.</summary>
    [Fact]
    public void Decoded_bodies_re_encode()
    {
        foreach (JsonNode? c in CasesArray("messages"))
        {
            if ((string?)c!["op"] != "decode" || c["expect"]!["ok"] is null)
                continue;
            byte[] bytes = VectorJson.Hex(c["input"]!["body_hex"]);
            byte[] again = TileLayer.Decode(bytes).Encode();
            Assert.Equal(bytes.AsSpan(0, again.Length).ToArray(), again);
        }
    }

    private static JsonObject Apply(JsonNode input)
    {
        var map = new Dictionary<(int, int), byte>();
        foreach (JsonNode? t in input["map"]!.AsArray())
            map[((int)t!["x"]!, (int)t["y"]!)] = (byte)t["tile"]!;

        var overlay = new TileOverlay();
        var skipped = new JsonArray();
        int i = 0;
        foreach (JsonNode? b in input["bodies"]!.AsArray())
        {
            try
            {
                overlay.ApplyBody(VectorJson.Hex(b!["body_hex"]));
            }
            catch (TileLayerException)
            {
                skipped.Add(i);
            }
            i++;
        }

        var tiles = new JsonArray();
        foreach (JsonNode? p in input["probe"]!.AsArray())
        {
            int x = (int)p!["x"]!, y = (int)p["y"]!;
            tiles.Add(overlay.Effective(x, y, map.GetValueOrDefault((x, y))));
        }
        return new JsonObject { ["tiles"] = tiles, ["overlay_cells"] = overlay.Count, ["skipped"] = skipped };
    }

    private static JsonObject ToJson(TileLayer m) => m switch
    {
        TileSet s => new JsonObject
        {
            ["kind"] = "set",
            ["changes"] = new JsonArray([.. s.Changes.Select(c => (JsonNode)new JsonObject { ["x"] = c.X, ["y"] = c.Y, ["tile"] = c.Tile })]),
        },
        TileFill f => new JsonObject { ["kind"] = "fill", ["x"] = f.X, ["y"] = f.Y, ["w"] = f.W, ["h"] = f.H, ["tile"] = f.Tile },
        TileReset => new JsonObject { ["kind"] = "reset" },
        _ => throw new ArgumentException(m.GetType().Name),
    };

    private static TileLayer FromJson(JsonNode m) => (string?)m["kind"] switch
    {
        "set" => new TileSet([.. m["changes"]!.AsArray().Select(c => new TileChange((ushort)c!["x"]!, (ushort)c["y"]!, (byte)c["tile"]!))]),
        "fill" => new TileFill((ushort)m["x"]!, (ushort)m["y"]!, (ushort)m["w"]!, (ushort)m["h"]!, (byte)m["tile"]!),
        "reset" => TileReset.Instance,
        var k => throw new InvalidDataException($"unknown kind {k}"),
    };
}
