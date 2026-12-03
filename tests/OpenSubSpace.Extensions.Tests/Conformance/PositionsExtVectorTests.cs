using System.Text.Json.Nodes;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>Runs the vendored positions-ext vectors against <see cref="PosExt"/>.</summary>
public class PositionsExtVectorTests
{
    private static string FileOf(string name) => Path.Combine(AppContext.BaseDirectory, "vectors", "positions-ext", $"{name}.json");

    private static JsonArray CasesArray(string file) => JsonNode.Parse(File.ReadAllText(FileOf(file)))!["cases"]!.AsArray();

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (string file in new[] { "decode", "encode" })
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
        Assert.Equal(34, CasesArray("decode").Count);
        Assert.Equal(19, CasesArray("encode").Count);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case(string file, string id)
    {
        JsonNode c = CasesArray(file).Single(x => (string?)x!["id"] == id)!;
        JsonNode input = c["input"]!;
        JsonNode expect = c["expect"]!;

        JsonObject actual = null!;
        string? error = null;
        try
        {
            actual = (string?)c["op"] switch
            {
                "decode" => ToJson(PosExt.Decode(VectorJson.Hex(input["bytes_hex"]))),
                "encode" => new JsonObject { ["bytes_hex"] = Convert.ToHexStringLower(FromJson(input).Encode()) },
                var op => throw new InvalidDataException($"unknown op {op}"),
            };
        }
        catch (PosExtException ex)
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
        foreach (JsonNode? c in CasesArray("decode"))
        {
            if (c!["expect"]!["ok"] is null)
                continue;
            byte[] bytes = VectorJson.Hex(c["input"]!["bytes_hex"]);
            PosExt body = PosExt.Decode(bytes);
            byte[] again = body.Encode();
            Assert.Equal(body.EncodedLength, again.Length);
            Assert.Equal(bytes.AsSpan(0, again.Length).ToArray(), again);
        }
    }

    private static JsonObject ToJson(PosExt body) => new()
    {
        ["base_time"] = body.BaseTime,
        ["records"] = new JsonArray([.. body.Records.Select(r => (JsonNode)RecordToJson(r))]),
    };

    private static JsonObject RecordToJson(PosExtRecord r)
    {
        var o = new JsonObject
        {
            ["pid"] = r.Pid,
            ["dt"] = r.Dt,
            ["x"] = r.X,
            ["y"] = r.Y,
            ["vx"] = r.Vx,
            ["vy"] = r.Vy,
            ["rotation"] = r.Rotation,
            ["status"] = r.Status,
            ["bounty"] = r.Bounty,
        };
        if (r.Energy is ushort energy) o["energy"] = energy;
        if (r.Extra is byte[] extra) o["extra_hex"] = Convert.ToHexStringLower(extra);
        if (r.Weapon is ushort weapon) o["weapon"] = weapon;
        if (r.Latency is byte latency) o["latency"] = latency;
        if (r.Ext is byte[] ext) o["ext_hex"] = Convert.ToHexStringLower(ext);
        return o;
    }

    private static PosExt FromJson(JsonNode n) => new(
        (uint)n["base_time"]!,
        [.. n["records"]!.AsArray().Select(r => RecordFromJson(r!))]);

    private static PosExtRecord RecordFromJson(JsonNode r) => new()
    {
        Pid = (ushort)r["pid"]!,
        Dt = (short)r["dt"]!,
        X = (int)r["x"]!,
        Y = (int)r["y"]!,
        Vx = (short)r["vx"]!,
        Vy = (short)r["vy"]!,
        Rotation = (byte)r["rotation"]!,
        Status = (byte)r["status"]!,
        Bounty = (ushort)r["bounty"]!,
        Energy = (ushort?)r["energy"],
        Extra = r["extra_hex"] is JsonNode x ? VectorJson.Hex(x) : null,
        Weapon = (ushort?)r["weapon"],
        Latency = (byte?)r["latency"],
        Ext = r["ext_hex"] is JsonNode e ? VectorJson.Hex(e) : null,
    };
}
