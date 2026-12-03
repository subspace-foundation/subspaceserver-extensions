using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.Positions;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>
/// <see cref="PositionsExtModule"/> in a zone, driven through the position advisor the
/// server's game module consults for every update and every recipient.
/// </summary>
public class PositionsExtModuleTests : ZoneTestBase
{
    private PositionsExtModule _module = null!;
    private IPlayerPositionAdvisor _advisor = null!;

    private async Task LoadBothAsync()
    {
        await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<PositionsExtModule>());
        _advisor = Assert.Single(_manager.GetAdvisors<IPlayerPositionAdvisor>());
        _module = Assert.IsType<PositionsExtModule>(_advisor);
    }

    /// <summary>A player whose <c>CAPS</c> offered <paramref name="caps"/>; returns the grant.</summary>
    private Capabilities HandshakeOffering(Player player, Capabilities caps)
    {
        int before = _network.Sent.Count;
        Receive(player, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, caps, [])));
        Assert.Equal(before + 1, _network.Sent.Count);
        return Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps;
    }

    private static C2S_PositionPacket Position(short x, short y, ServerTick time)
    {
        var pos = new C2S_PositionPacket
        {
            X = x,
            Y = y,
            XSpeed = 2000,
            YSpeed = -150,
            Rotation = 10,
            Bounty = 300,
            Energy = 1200,
            Time = time,
        };
        return pos;
    }

    /// <summary>Asks the advisor about one update for one recipient; returns whether the server would still send it.</summary>
    private bool Relay(Player from, Player to, ref C2S_PositionPacket pos, int extraLength = 0)
    {
        ExtraPositionData extra = new();
        _advisor.EditIndividualPositionPacket(from, to, ref pos, ref extra, ref extraLength);
        return pos.X >= 0 && pos.Y >= 0;
    }

    private List<PosExt> SentPosExt(Player to) =>
        [.. _network.Sent
            .Where(s => s.Player == to && Decode(s.Data).Body is PosExtBody)
            .Select(s =>
            {
                Assert.Equal(NetSendFlags.Unreliable | NetSendFlags.Droppable, s.Flags);
                Assert.True(s.Data.Length <= ExtCodec.DefaultMaxFrame);
                ExtFrame f = Decode(s.Data);
                Assert.Equal(ExtCodec.ControlIdx, f.PackIdx);
                return PosExt.Decode(((PosExtBody)f.Body).Body);
            })];

    [Fact]
    public async Task Loads_as_a_position_advisor_and_unloads_cleanly()
    {
        await LoadBothAsync();
        Assert.True(_manager.TryGetModuleInfo(typeof(PositionsExtModule), out ModuleInfo info));
        Assert.Contains("POS_EXT", info.Description);

        Assert.True(await _manager.UnloadModuleAsync(typeof(PositionsExtModule)));
        Assert.Empty(_manager.GetAdvisors<IPlayerPositionAdvisor>());
    }

    [Fact]
    public async Task Positions_ext_is_granted_when_offered()
    {
        await LoadBothAsync();
        Player offers = _players.NewPlayer(ClientType.Continuum);
        Player doesNot = _players.NewPlayer(ClientType.Continuum);

        Assert.True(HandshakeOffering(offers, new Capabilities { PositionsExt = true }).PositionsExt);
        Assert.False(HandshakeOffering(doesNot, Capabilities.None).PositionsExt);
    }

    /// <summary>
    /// The heart of it: a granted peer gets the update as a POS_EXT record and never the
    /// original packet; anyone else gets the original exactly as before.
    /// </summary>
    [Fact]
    public async Task A_granted_peer_gets_POS_EXT_and_never_the_original_packet()
    {
        await LoadBothAsync();
        Player source = _players.NewPlayer(ClientType.Continuum);
        Player granted = _players.NewPlayer(ClientType.Continuum);
        Player classic = _players.NewPlayer(ClientType.Continuum); // never sent CAPS
        Player notGranted = _players.NewPlayer(ClientType.Continuum);
        HandshakeOffering(granted, new Capabilities { PositionsExt = true });
        HandshakeOffering(notGranted, Capabilities.None);

        ServerTick t = ServerTick.Now;
        C2S_PositionPacket forGranted = Position(512, 1024, t);
        C2S_PositionPacket forClassic = Position(512, 1024, t);
        C2S_PositionPacket forNotGranted = Position(512, 1024, t);

        Assert.False(Relay(source, granted, ref forGranted, extraLength: 2), "the original is dropped");
        Assert.True(Relay(source, classic, ref forClassic, extraLength: 2));
        Assert.True(Relay(source, notGranted, ref forNotGranted, extraLength: 2));
        Assert.Equal(Position(512, 1024, t), forClassic);
        Assert.Equal(Position(512, 1024, t), forNotGranted);

        _module.Flush();

        PosExt body = Assert.Single(SentPosExt(granted));
        PosExtRecord r = Assert.Single(body.Records);
        Assert.Equal((ushort)source.Id, r.Pid);
        Assert.Equal(512 * 256, r.X);
        Assert.Equal(1024 * 256, r.Y);
        Assert.Equal(2000, r.Vx);
        Assert.Equal(-150, r.Vy);
        Assert.Equal(10, r.Rotation);
        Assert.Equal(300, r.Bounty);
        Assert.Equal((ushort)1200, r.Energy);
        Assert.Null(r.Extra);
        Assert.Null(r.Weapon);
        Assert.Empty(SentPosExt(classic));
        Assert.Empty(SentPosExt(notGranted));
    }

    [Fact]
    public async Task Nothing_queued_sends_nothing()
    {
        await LoadBothAsync();
        Player granted = _players.NewPlayer(ClientType.Continuum);
        HandshakeOffering(granted, new Capabilities { PositionsExt = true });
        int before = _network.Sent.Count;

        _module.Flush();

        Assert.Equal(before, _network.Sent.Count);
    }

    /// <summary>A tick's records go out in as few frames as fit the frame limit, in order.</summary>
    [Fact]
    public async Task Records_are_split_across_frames_at_the_frame_limit()
    {
        await LoadBothAsync();
        Player granted = _players.NewPlayer(ClientType.Continuum);
        HandshakeOffering(granted, new Capabilities { PositionsExt = true });
        var sources = Enumerable.Range(0, 30).Select(_ => _players.NewPlayer(ClientType.Continuum)).ToList();

        ServerTick t = ServerTick.Now;
        foreach (Player s in sources)
        {
            C2S_PositionPacket pos = Position(100, 200, t);
            Assert.False(Relay(s, granted, ref pos));
        }

        _module.Flush();

        List<PosExt> bodies = SentPosExt(granted);
        // 19-byte records with latency (20 bytes): (480 - 8 - 5) / 20 = 23 to a frame.
        Assert.Equal(2, bodies.Count);
        Assert.Equal(sources.Select(s => (ushort)s.Id), bodies.SelectMany(b => b.Records).Select(r => r.Pid));
    }

    [Fact]
    public async Task A_weapon_update_carries_the_weapon_word()
    {
        await LoadBothAsync();
        Player source = _players.NewPlayer(ClientType.Continuum);
        Player granted = _players.NewPlayer(ClientType.Continuum);
        HandshakeOffering(granted, new Capabilities { PositionsExt = true });

        C2S_PositionPacket pos = Position(10, 10, ServerTick.Now);
        pos.Weapon.Type = WeaponCodes.Bullet;
        pos.Weapon.Level = 2;
        Assert.False(Relay(source, granted, ref pos));
        _module.Flush();

        PosExtRecord r = Assert.Single(Assert.Single(SentPosExt(granted)).Records);
        Assert.NotNull(r.Weapon);
        Assert.Equal((ushort)WeaponCodes.Bullet | 2 << 5, r.Weapon!.Value);
    }

    // ---- the record ----

    [Fact]
    public void The_extra_data_tail_carries_the_main_packets_energy()
    {
        C2S_PositionPacket pos = Position(1, 1, ServerTick.Now);
        ExtraPositionData extra = new() { Energy = 7, S2CPing = 0x0201, Timer = 0x0403 };

        PosExtRecord r = PositionsExtModule.Record(5, pos, extra, ExtraPositionData.Length, pos.Time);

        Assert.Null(r.Energy);
        Assert.Equal(new byte[] { 0xb0, 0x04, 0x01, 0x02, 0x03, 0x04, 0, 0, 0, 0 }, r.Extra);
    }

    [Fact]
    public void No_tail_when_the_recipient_may_not_see_energy()
    {
        C2S_PositionPacket pos = Position(1, 1, ServerTick.Now);
        PosExtRecord r = PositionsExtModule.Record(5, pos, new ExtraPositionData(), 0, pos.Time);
        Assert.Null(r.Energy);
        Assert.Null(r.Extra);
    }

    [Theory]
    [InlineData(39, 39)]
    [InlineData(40, 0)]
    [InlineData(-1, 39)]
    [InlineData(127, 7)]
    public void Rotation_is_carried_modulo_40(sbyte sent, byte carried)
    {
        C2S_PositionPacket pos = Position(1, 1, ServerTick.Now);
        pos.Rotation = sent;
        Assert.Equal(carried, PositionsExtModule.Record(1, pos, new ExtraPositionData(), 0, pos.Time).Rotation);
    }

    [Fact]
    public void Latency_is_the_age_of_the_position_clamped_to_a_byte()
    {
        ServerTick now = ServerTick.Now;
        C2S_PositionPacket fresh = Position(1, 1, now - 12u);
        C2S_PositionPacket stale = Position(1, 1, now - 5000u);
        C2S_PositionPacket future = Position(1, 1, now + 3u);

        Assert.Equal((byte)12, PositionsExtModule.Record(1, fresh, new ExtraPositionData(), 0, now).Latency);
        Assert.Equal((byte)255, PositionsExtModule.Record(1, stale, new ExtraPositionData(), 0, now).Latency);
        Assert.Equal((byte)0, PositionsExtModule.Record(1, future, new ExtraPositionData(), 0, now).Latency);
    }

    [Fact]
    public void Dt_is_the_records_time_less_now_clamped_to_the_field()
    {
        ServerTick now = ServerTick.Now;
        var rec = new PosExtRecord { Pid = 1 };
        (ServerTick, PosExtRecord)[] items = [(now - 3u, rec), (now - 100000u, rec), (now, rec)];

        PosExt body = Assert.Single(PositionsExtModule.Pack(items, now, 4242, ExtCodec.DefaultMaxFrame));

        Assert.Equal(4242u, body.BaseTime);
        Assert.Equal(new short[] { -3, short.MinValue, 0 }, body.Records.Select(r => r.Dt));
    }

    [Fact]
    public void A_frame_never_holds_more_than_255_records()
    {
        ServerTick now = ServerTick.Now;
        var items = Enumerable.Range(0, 300).Select(i => (now, new PosExtRecord { Pid = (ushort)i })).ToList();

        // A frame limit large enough that the count, not the size, is what splits.
        List<PosExt> bodies = [.. PositionsExtModule.Pack(items, now, 0, 64 * 1024)];

        Assert.Equal(new[] { 255, 45 }, bodies.Select(b => b.Records.Count));
    }
}

/// <summary>With <c>Extensions:PositionsExt = 0</c> the zone grants nothing, so nobody gets POS_EXT.</summary>
public class PositionsExtDisabledTests : ZoneTestBase
{
    protected override IEnumerable<KeyValuePair<string, string>> Settings => [new("Extensions:PositionsExt", "0")];

    [Fact]
    public async Task Positions_ext_is_not_granted()
    {
        await LoadAsync();
        Player player = _players.NewPlayer(ClientType.Continuum);

        Receive(player, Frame(ExtCodec.ControlIdx, new CapsBody(1, 1, new Capabilities { PositionsExt = true }, [])));

        Assert.False(Assert.IsType<CapsAckBody>(Decode(_network.Sent[^1].Data).Body).Caps.PositionsExt);
    }
}
