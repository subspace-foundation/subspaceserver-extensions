using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenSubSpace.Extensions.Tests.Conformance;

/// <summary>
/// Maps codec types to and from the JSON shapes of the extension-packet page's
/// "Operations" section.
/// </summary>
internal static class VectorJson
{
    private static readonly Dictionary<ExtMsg, string> MsgNames = new()
    {
        [ExtMsg.Caps] = "caps",
        [ExtMsg.CapsAck] = "caps_ack",
        [ExtMsg.PackWant] = "pack_want",
        [ExtMsg.PackBlob] = "pack_blob",
        [ExtMsg.PackUnavailable] = "pack_unavailable",
        [ExtMsg.Data] = "data",
        [ExtMsg.TileLayer] = "tile_layer",
        [ExtMsg.ShipVisual] = "ship_visual",
        [ExtMsg.PosExt] = "pos_ext",
    };

    public static string ErrorName(ExtErrorCode code) => code switch
    {
        ExtErrorCode.Truncated => "truncated",
        ExtErrorCode.WrongType => "wrong_type",
        ExtErrorCode.UnknownProto => "unknown_proto",
        ExtErrorCode.UnknownMsg => "unknown_msg",
        ExtErrorCode.LengthMismatch => "length_mismatch",
        ExtErrorCode.Oversize => "oversize",
        ExtErrorCode.BadPackIdx => "bad_pack_idx",
        ExtErrorCode.Malformed => "malformed",
        ExtErrorCode.NotOffered => "not_offered",
        ExtErrorCode.UnknownKind => "unknown_kind",
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    public static FrameVia Via(JsonNode? node) => (string?)node switch
    {
        "datagram" => FrameVia.Datagram,
        "sized" => FrameVia.Sized,
        var v => throw new InvalidDataException($"unknown via '{v}'"),
    };

    public static byte[] Hex(JsonNode? node) => Convert.FromHexString((string?)node ?? "");

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    // ---- codec -> JSON ----

    public static JsonObject FrameToJson(ExtFrame f) => new()
    {
        ["msg"] = MsgNames[f.Msg],
        ["pack_idx"] = f.PackIdx,
        ["long"] = f.Long,
        ["body"] = BodyToJson(f.Body),
    };

    private static JsonObject BodyToJson(ExtBody body) => body switch
    {
        CapsBody b => new JsonObject
        {
            ["ext_protocol"] = b.ExtProtocol,
            ["api_version"] = b.ApiVersion,
            ["caps"] = CapsToJson(b.Caps),
            ["packs"] = new JsonArray([.. b.Packs.Select(p => (JsonNode)PackToJson(p))]),
        },
        CapsAckBody b => new JsonObject
        {
            ["ext_protocol"] = b.ExtProtocol,
            ["caps"] = CapsToJson(b.Caps),
            ["packs"] = new JsonArray([.. b.Packs.Select(p =>
            {
                JsonObject o = PackToJson(p.Pack);
                o["required"] = p.Required;
                o["pack_idx"] = p.PackIdx;
                return (JsonNode)o;
            })]),
        },
        PackWantBody b => new JsonObject { ["sha256_hex"] = Hex(b.Sha256) },
        PackBlobBody b => new JsonObject { ["sha256_hex"] = Hex(b.Sha256), ["zip_hex"] = Hex(b.Zip) },
        PackUnavailableBody b => new JsonObject { ["sha256_hex"] = Hex(b.Sha256), ["reason"] = b.Reason },
        DataBody b => new JsonObject { ["data_hex"] = Hex(b.Data) },
        TileLayerBody b => new JsonObject { ["body_hex"] = Hex(b.Body) },
        PosExtBody b => new JsonObject { ["body_hex"] = Hex(b.Body) },
        ShipVisualBody b => new JsonObject
        {
            ["pid"] = b.Pid,
            ["radius_px"] = b.RadiusPx,
            ["ship_kind"] = b.ShipKind,
            ["sprite_id"] = b.SpriteId is ushort s ? JsonValue.Create(s) : null,
            ["sheet_pack_idx"] = b.SheetPackIdx is ushort sp ? JsonValue.Create(sp) : null,
        },
        _ => throw new ArgumentException(body.GetType().Name),
    };

    public static JsonObject CapsToJson(Capabilities c)
    {
        var o = new JsonObject();
        if (c.PositionsExt) o["positions_ext"] = true;
        if (c.TileLayer) o["tile_layer"] = true;
        if (c.ShipVisual) o["ship_visual"] = true;
        if (c.Compress is { } compress) o["compress"] = new JsonArray([.. compress.Select(_ => (JsonNode)"zstd")]);
        if (c.MaxDatagram is ushort md) o["max_datagram"] = md;
        if (c.Transport is { } transport) o["transport"] = new JsonArray([.. transport.Select(_ => (JsonNode)"quic")]);
        if (c.LoginToken) o["login_token"] = true;
        if (c.PositionRate is byte delay) o["position_rate"] = delay;
        return o;
    }

    private static JsonObject PackToJson(PackEntry p) => new()
    {
        ["id"] = p.Id,
        ["version"] = p.Version,
        ["sha256_hex"] = Hex(p.Sha256),
    };

    // ---- JSON -> codec ----

    public static ExtFrame FrameFromJson(JsonNode node)
    {
        string msg = (string)node["msg"]!;
        JsonNode body = node["body"]!;
        ExtBody b = msg switch
        {
            "caps" => new CapsBody(
                (byte)body["ext_protocol"]!, (byte)body["api_version"]!,
                CapsFromJson(body["caps"]!), [.. body["packs"]!.AsArray().Select(p => PackFromJson(p!))]),
            "caps_ack" => new CapsAckBody(
                (byte)body["ext_protocol"]!, CapsFromJson(body["caps"]!),
                [.. body["packs"]!.AsArray().Select(p => new AckPackEntry(PackFromJson(p!), (bool)p!["required"]!, (ushort)p["pack_idx"]!))]),
            "pack_want" => new PackWantBody(Hex(body["sha256_hex"])),
            "pack_blob" => new PackBlobBody(Hex(body["sha256_hex"]), Hex(body["zip_hex"])),
            "pack_unavailable" => new PackUnavailableBody(Hex(body["sha256_hex"]), (byte)body["reason"]!),
            "data" => new DataBody(Hex(body["data_hex"])),
            "tile_layer" => new TileLayerBody(Hex(body["body_hex"])),
            "pos_ext" => new PosExtBody(Hex(body["body_hex"])),
            "ship_visual" => new ShipVisualBody(
                (ushort)body["pid"]!, (ushort)body["radius_px"]!, (byte)body["ship_kind"]!, (ushort?)body["sprite_id"], (ushort?)body["sheet_pack_idx"]),
            _ => throw new InvalidDataException($"unknown msg '{msg}'"),
        };
        return new ExtFrame((ushort)node["pack_idx"]!, (bool)node["long"]!, b);
    }

    private static Capabilities CapsFromJson(JsonNode node)
    {
        var o = node.AsObject();
        return new Capabilities
        {
            PositionsExt = o.ContainsKey("positions_ext"),
            TileLayer = o.ContainsKey("tile_layer"),
            ShipVisual = o.ContainsKey("ship_visual"),
            Compress = o["compress"] is JsonArray c ? [.. c.Select(x => AlgorithmFromName((string)x!))] : null,
            MaxDatagram = (ushort?)o["max_datagram"],
            Transport = o["transport"] is JsonArray t ? [.. t.Select(x => AlgorithmFromName((string)x!))] : null,
            LoginToken = o.ContainsKey("login_token"),
            PositionRate = (byte?)o["position_rate"],
        };
    }

    private static byte AlgorithmFromName(string name) => name switch
    {
        "zstd" => AlgorithmId.Zstd,
        "quic" => AlgorithmId.Quic,
        _ => throw new InvalidDataException($"unknown algorithm '{name}'"),
    };

    private static PackEntry PackFromJson(JsonNode node)
    {
        ushort[] v = [.. ((string)node["version"]!).Split('.').Select(ushort.Parse)];
        return new PackEntry((string)node["id"]!, v[0], v[1], v[2], Hex(node["sha256_hex"]));
    }

    // ---- comparison ----

    /// <summary>Structural equality: object member order ignored, numbers compared by value.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
            return a is null && b is null;

        switch (a)
        {
            case JsonObject oa when b is JsonObject ob:
                return oa.Count == ob.Count && oa.All(kv => ob.TryGetPropertyValue(kv.Key, out JsonNode? v) && Same(kv.Value, v));
            case JsonArray aa when b is JsonArray ab:
                return aa.Count == ab.Count && aa.Zip(ab).All(p => Same(p.First, p.Second));
            case JsonValue va when b is JsonValue vb:
            {
                JsonElement ea = JsonSerializer.SerializeToElement(va), eb = JsonSerializer.SerializeToElement(vb);
                if (ea.ValueKind != eb.ValueKind)
                    return false;
                return ea.ValueKind switch
                {
                    JsonValueKind.Number => ea.GetDecimal() == eb.GetDecimal(),
                    JsonValueKind.String => ea.GetString() == eb.GetString(),
                    _ => true, // true, false
                };
            }
            default:
                return false;
        }
    }
}
