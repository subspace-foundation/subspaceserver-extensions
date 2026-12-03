using System.Security.Cryptography;
using OpenSubSpace.Extensions.Plugin.Packs;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Packs;

public class PackPolicyTests
{
    private static readonly byte[] VoiceZip = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "pack-format", "voice-menu.zip"));

    private static ZonePack Voice(bool required = true) =>
        ZonePack.FromArchive(new PackRef("example.voice-menu", "1.0.0"), required, VoiceZip);

    private static ZonePack Other(string id, bool required, byte fill = 0x5a) =>
        ZonePack.FromArchive(new PackRef(id, "0.2.1"), required, Enumerable.Repeat(fill, 40).ToArray());

    private static (byte[] Frame, CapsBody Body) Caps(byte protocol = 1, Capabilities? caps = null, params PackEntry[] held)
    {
        var body = new CapsBody(protocol, 1, caps ?? Capabilities.None, held);
        return (ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, false, body), FrameVia.Datagram), body);
    }

    // ---- packs ----

    [Fact]
    public void A_pack_blob_carries_the_archive_and_its_hash()
    {
        ZonePack pack = Voice();

        ExtFrame frame = ExtCodec.Decode(pack.Blob, FrameVia.Sized);

        Assert.True(frame.Long);
        Assert.Equal(ExtCodec.ControlIdx, frame.PackIdx);
        var blob = Assert.IsType<PackBlobBody>(frame.Body);
        Assert.Equal(SHA256.HashData(VoiceZip), blob.Sha256);
        Assert.Equal(VoiceZip, blob.Zip);
        Assert.Equal(blob.Sha256, pack.Sha256);
        Assert.Equal("1.0.0", pack.Entry.Version);
    }

    [Fact]
    public void Catalog_entries_match_by_id_and_version()
    {
        ZonePack pack = Voice();
        Assert.True(pack.Matches(new PackRef("example.voice-menu", "1.0.0")));
        Assert.False(pack.Matches(new PackRef("example.voice-menu", "1.0.1")));
        Assert.False(pack.Matches(new PackRef("example.lights", "1.0.0")));
    }

    // ---- the handshake ----

    [Fact]
    public void Caps_is_answered_with_the_catalog_required_first_and_nothing_granted()
    {
        ZonePack lights = Other("example.lights", required: false);
        ZonePack voice = Voice(required: true);
        var (capsFrame, caps) = Caps(caps: new Capabilities { Compress = [AlgorithmId.Zstd], MaxDatagram = 1200 });

        byte[]? ack = PackPolicy.AnswerCaps(capsFrame, caps, [lights, voice], _ => Assert.Fail("nothing to cut"), out ExtensionSession? session);

        Assert.NotNull(ack);
        var body = Assert.IsType<CapsAckBody>(ExtCodec.Decode(ack, FrameVia.Datagram).Body);
        Assert.Equal(1, body.ExtProtocol);
        Assert.Equal(Capabilities.None, body.Caps);
        Assert.Collection(body.Packs,
            p => { Assert.Equal("example.voice-menu", p.Pack.Id); Assert.True(p.Required); Assert.Equal(0, p.PackIdx); },
            p => { Assert.Equal("example.lights", p.Pack.Id); Assert.False(p.Required); Assert.Equal(1, p.PackIdx); });

        AckCheck check = ExtCodec.CheckAck(capsFrame, ack);
        Assert.Equal(ExtCodec.DefaultMaxDatagram - ExtCodec.DatagramOverhead, check.MaxFrame);

        Assert.NotNull(session);
        Assert.Equal([voice, lights], session.Offered);
        Assert.Equal(0, session.IndexOf("example.voice-menu"));
        Assert.Equal(1, session.IndexOf("example.lights"));
        Assert.Equal(-1, session.IndexOf("example.none"));
    }

    [Fact]
    public void An_empty_catalog_still_completes_the_handshake()
    {
        var (capsFrame, caps) = Caps();

        byte[]? ack = PackPolicy.AnswerCaps(capsFrame, caps, [], _ => { }, out ExtensionSession? session);

        Assert.Equal("40010200ffff0300010000", Convert.ToHexStringLower(ack!));
        Assert.Empty(session!.Offered);
    }

    [Fact]
    public void The_protocol_is_at_most_the_clients()
    {
        var (capsFrame, caps) = Caps(protocol: 7);

        byte[]? ack = PackPolicy.AnswerCaps(capsFrame, caps, [], _ => { }, out _);

        Assert.Equal(ExtCodec.Proto, Assert.IsType<CapsAckBody>(ExtCodec.Decode(ack!, FrameVia.Datagram).Body).ExtProtocol);
    }

    [Fact]
    public void A_pack_list_too_long_for_one_datagram_is_cut_from_the_end()
    {
        // Each entry is 1 + 64 + 6 + 32 + 3 = 106 bytes; four fit in 480 with the header, five don't.
        List<ZonePack> catalog = [.. Enumerable.Range(0, 6).Select(i => Other(new string((char)('a' + i), 64), required: i == 5, fill: (byte)i))];
        var (capsFrame, caps) = Caps();
        var cut = new List<string>();

        byte[]? ack = PackPolicy.AnswerCaps(capsFrame, caps, catalog, cut.Add, out ExtensionSession? session);

        Assert.True(ack!.Length <= ExtCodec.DefaultMaxFrame);
        Assert.Equal(4, session!.Offered.Count);
        Assert.Equal(2, cut.Count);
        Assert.True(session.Offered[0].Required); // the required pack was moved first and kept
    }

    [Fact]
    public void Packs_the_client_lists_count_as_held()
    {
        ZonePack voice = Voice();
        var (capsFrame, caps) = Caps(held: voice.Entry);

        PackPolicy.AnswerCaps(capsFrame, caps, [voice], _ => { }, out ExtensionSession? session);

        Assert.True(session!.Has(voice.Sha256));
    }

    // ---- arena entry ----

    [Fact]
    public void Standing_follows_the_arenas_required_packs()
    {
        ZonePack voice = Voice();
        var needsVoice = new ArenaPacks([voice.Sha256], broken: false);
        var session = new ExtensionSession([voice], []);

        Assert.Equal(Standing.Ok, PackPolicy.Evaluate(null, null));
        Assert.Equal(Standing.Ok, PackPolicy.Evaluate(ArenaPacks.None, null)); // classic client, open arena
        Assert.Equal(Standing.Refused, PackPolicy.Evaluate(needsVoice, null)); // classic client
        Assert.Equal(Standing.Refused, PackPolicy.Evaluate(new ArenaPacks([], broken: true), session));
        Assert.Equal(Standing.Refused, PackPolicy.Evaluate(needsVoice, new ExtensionSession([], []))); // not offered
        Assert.Equal(Standing.Waiting, PackPolicy.Evaluate(needsVoice, session));

        session.MarkSent(voice.Sha256);
        Assert.Equal(Standing.Ok, PackPolicy.Evaluate(needsVoice, session));
        Assert.Equal(Standing.Ok, PackPolicy.Evaluate(needsVoice, new ExtensionSession([voice], [voice.Sha256])));
    }

    [Fact]
    public void Arena_packs_resolve_against_the_catalog()
    {
        ZonePack voice = Voice();
        var log = new List<(bool Error, string Message)>();

        ArenaPacks ok = PackPolicy.ForArena("example.voice-menu 1.0.0", "", [voice], (e, m) => log.Add((e, m)));
        Assert.False(ok.Broken);
        Assert.Equal([voice.Sha256], ok.Required);
        Assert.Empty(log);

        ArenaPacks open = PackPolicy.ForArena(null, null, [voice], (e, m) => log.Add((e, m)));
        Assert.False(open.Broken);
        Assert.Empty(open.Required);
    }

    [Fact]
    public void A_required_pack_outside_the_catalog_or_a_bad_setting_breaks_the_arena()
    {
        ZonePack voice = Voice();
        var log = new List<(bool Error, string Message)>();

        Assert.True(PackPolicy.ForArena("example.voice-menu 2.0.0", "", [voice], (e, m) => log.Add((e, m))).Broken);
        Assert.Contains(log, l => l.Error && l.Message.Contains("not in the zone's [Packs]"));

        log.Clear();
        Assert.True(PackPolicy.ForArena("Voice 1.0.0", "", [voice], (e, m) => log.Add((e, m))).Broken);
        Assert.Contains(log, l => l.Error && l.Message.Contains("invalid_pack_id"));
    }

    [Fact]
    public void An_optional_pack_outside_the_catalog_is_skipped_with_a_warning()
    {
        var log = new List<(bool Error, string Message)>();

        ArenaPacks packs = PackPolicy.ForArena("", "example.lights 1.0.0", [Voice()], (e, m) => log.Add((e, m)));

        Assert.False(packs.Broken);
        Assert.Contains(log, l => !l.Error && l.Message.Contains("skipped"));
    }

    [Fact]
    public void The_refusal_names_the_arena() =>
        Assert.Equal("Arena duel requires add-on packs this client can't load.", PackPolicy.RefusalMessage("duel"));
}
