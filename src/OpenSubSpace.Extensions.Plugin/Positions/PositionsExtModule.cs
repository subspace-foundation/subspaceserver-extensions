using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SS.Core;
using SS.Core.ComponentAdvisors;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.Positions;

/// <summary>
/// Relays positions as <c>POS_EXT</c> (spec page <c>positions-ext</c>, 0.1.0) to players whose
/// <c>CAPS_ACK</c> granted <c>positions_ext</c>.
/// </summary>
/// <remarks>
/// <para>
/// SubspaceServer decides who is sent which update, exactly as for any other client; this
/// module only changes the encoding. As a position advisor it sees every update the server is
/// about to send to each recipient, with the energy or extra data that recipient may see.
/// For a recipient granted <c>positions_ext</c> it queues the update as a record and drops the
/// original packet, so that recipient is never sent S2C <c>0x28</c>, <c>0x05</c>, <c>0x39</c>
/// or <c>0x3A</c> for it. Every <see cref="FlushIntervalMs"/> ms (one tick) each recipient's
/// records go out in as few <c>POS_EXT</c> frames as fit the datagram frame limit,
/// unreliably.
/// </para>
/// <para>
/// A record carries what the original packet would have: the energy or extra-data tail the
/// recipient is allowed, the weapon word when a weapon was fired, and the latency. Its time is
/// the position's own timestamp, and coordinates are pixels × 256, so a record is exact where
/// the original was. Players who never sent <c>CAPS</c>, and those not granted
/// <c>positions_ext</c>, are relayed exactly as before.
/// </para>
/// <para>
/// Load it after <see cref="ExtensionModule"/>, whose <see cref="IExtensions"/> it uses. As an
/// advisor it sees what earlier advisors did to an update; advisors loaded after it never see
/// the updates it takes for <c>POS_EXT</c> recipients, because it drops them.
/// </para>
/// </remarks>
[ModuleInfo("""
    Open SubSpace extended positions: relays positions as POS_EXT to clients granted
    positions_ext. Needs the extension module.
    """)]
public sealed class PositionsExtModule(
    IExtensions extensions,
    IPlayerData playerData,
    IMainloopTimer mainloopTimer) : IModule, IPlayerPositionAdvisor
{
    /// <summary>How often queued records are sent: one simulation tick.</summary>
    public const int FlushIntervalMs = 10;

    /// <summary>
    /// The datagram frame limit records are packed to. <c>max_datagram</c> is never granted
    /// here, so every session has the default.
    /// </summary>
    public const int MaxFrame = ExtCodec.DefaultMaxFrame;

    private const NetSendFlags SendFlags = NetSendFlags.Unreliable | NetSendFlags.Droppable;

    private readonly IExtensions _extensions = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));
    private readonly IMainloopTimer _timer = mainloopTimer ?? throw new ArgumentNullException(nameof(mainloopTimer));

    private PlayerDataKey<PosQueue> _pdKey;
    private AdvisorRegistrationToken<IPlayerPositionAdvisor>? _advisorToken;

    // base_time on the wire: the server's ticks, carried in a u32 that wraps at 2^32 as the
    // spec compares times. SubspaceServer's own ticks wrap at 2^31, so they are not sent as
    // they are: this advances by the ticks between flushes instead. Timer thread only.
    private ServerTick _lastFlush;
    private uint _wireTime;

    bool IModule.Load(IComponentBroker broker)
    {
        _pdKey = _playerData.AllocatePlayerData<PosQueue>();
        _lastFlush = ServerTick.Now;
        _wireTime = _lastFlush;
        _advisorToken = broker.RegisterAdvisor<IPlayerPositionAdvisor>(this);
        _timer.SetTimer(Timer_Flush, FlushIntervalMs, FlushIntervalMs, this);
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        _timer.ClearTimer(Timer_Flush, this);
        broker.UnregisterAdvisor(ref _advisorToken);
        _playerData.FreePlayerData(ref _pdKey);
        return true;
    }

    bool IPlayerPositionAdvisor.EditIndividualPositionPacket(
        Player player,
        Player toPlayer,
        ref C2S_PositionPacket positionPacket,
        ref ExtraPositionData extra,
        ref int extraLength)
    {
        if (!_extensions.Granted(toPlayer).PositionsExt || !toPlayer.TryGetExtraData(_pdKey, out PosQueue? queue))
            return false;

        PosExtRecord record = Record(player.Id, positionPacket, extra, extraLength, ServerTick.Now);
        lock (queue.Items)
            queue.Items.Add((positionPacket.Time, record));

        // The original packet is dropped (a negative coordinate is the server's drop signal):
        // a peer granted positions_ext is sent positions as POS_EXT only.
        positionPacket.X = -1;
        return true;
    }

    /// <summary>
    /// The update as a <c>POS_EXT</c> record, with <c>dt</c> 0 (set when it is sent).
    /// <paramref name="extraLength"/> is what the recipient may see: 0 nothing, 2 energy, 10
    /// all the extra position data.
    /// </summary>
    public static PosExtRecord Record(int pid, in C2S_PositionPacket pos, in ExtraPositionData extra, int extraLength, ServerTick now)
    {
        ushort energy = (ushort)pos.Energy;
        byte[]? extraBytes = null;
        if (extraLength >= ExtraPositionData.Length)
        {
            // As the server does for S2C 0x28: the energy of the main packet, in case they differ.
            ExtraPositionData e = extra;
            e.Energy = energy;
            extraBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref e, 1)).ToArray();
        }

        ushort? weapon = null;
        if (pos.Weapon.Type != WeaponCodes.Null)
        {
            WeaponData w = pos.Weapon;
            weapon = BinaryPrimitives.ReadUInt16LittleEndian(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref w, 1)));
        }

        return new PosExtRecord
        {
            Pid = (ushort)pid,
            X = pos.X * 256,
            Y = pos.Y * 256,
            Vx = pos.XSpeed,
            Vy = pos.YSpeed,
            // A client may send any byte; POS_EXT carries only 0–39.
            Rotation = (byte)(((pos.Rotation % 40) + 40) % 40),
            Status = (byte)pos.Status,
            Bounty = pos.Bounty,
            Energy = extraLength is > 0 and < ExtraPositionData.Length ? energy : null,
            Extra = extraBytes,
            Weapon = weapon,
            Latency = (byte)Math.Clamp(now - pos.Time, 0, byte.MaxValue),
        };
    }

    /// <summary>
    /// Packs records into <c>POS_EXT</c> bodies of at most <see cref="PosExt.MaxRecords"/>
    /// records, each fitting a frame of <paramref name="maxFrame"/> bytes, in order.
    /// <paramref name="now"/> is sent as <paramref name="baseTime"/>, and <c>dt</c> is each
    /// record's time less <paramref name="now"/>, clamped to the field.
    /// </summary>
    public static IEnumerable<PosExt> Pack(IEnumerable<(ServerTick Time, PosExtRecord Record)> items, ServerTick now, uint baseTime, int maxFrame)
    {
        int room = maxFrame - ExtCodec.HeaderSize - PosExt.HeaderLength;
        var batch = new List<PosExtRecord>();
        int used = 0;
        foreach ((ServerTick time, PosExtRecord r) in items)
        {
            PosExtRecord record = r with { Dt = (short)Math.Clamp(time - now, short.MinValue, short.MaxValue) };
            int length = record.EncodedLength;
            if (batch.Count > 0 && (used + length > room || batch.Count == PosExt.MaxRecords))
            {
                yield return new PosExt(baseTime, batch);
                batch = [];
                used = 0;
            }
            batch.Add(record);
            used += length;
        }
        if (batch.Count > 0)
            yield return new PosExt(baseTime, batch);
    }

    private bool Timer_Flush()
    {
        Flush();
        return true;
    }

    /// <summary>
    /// Sends every queued record now, each recipient's in as few frames as fit. The module's
    /// timer calls this every <see cref="FlushIntervalMs"/> ms; call it only from that thread.
    /// </summary>
    public void Flush()
    {
        ServerTick now = ServerTick.Now;
        _wireTime += (uint)Math.Max(now - _lastFlush, 0);
        _lastFlush = now;
        _playerData.Lock();
        try
        {
            foreach (Player player in _playerData.Players)
            {
                if (player.TryGetExtraData(_pdKey, out PosQueue? queue))
                    Flush(player, queue, now, _wireTime);
            }
        }
        finally
        {
            _playerData.Unlock();
        }
    }

    /// <summary>
    /// Sends <paramref name="player"/>'s queued records now. The server queues them only for
    /// players in an arena, and a player whose session has ended is sent nothing
    /// (<see cref="IExtensions.SendControl"/>).
    /// </summary>
    private void Flush(Player player, PosQueue queue, ServerTick now, uint baseTime)
    {
        (ServerTick, PosExtRecord)[] items;
        lock (queue.Items)
        {
            if (queue.Items.Count == 0)
                return;
            items = [.. queue.Items];
            queue.Items.Clear();
        }

        foreach (PosExt body in Pack(items, now, baseTime, MaxFrame))
            _extensions.SendControl(player, new PosExtBody(body.Encode()), SendFlags);
    }

    /// <summary>One recipient's records waiting for the next flush.</summary>
    internal sealed class PosQueue
    {
        public readonly List<(ServerTick Time, PosExtRecord Record)> Items = [];
    }
}
