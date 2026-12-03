using System.Diagnostics.CodeAnalysis;
using System.Net;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>An <see cref="INetwork"/> that records packet handler registrations and what is sent.</summary>
internal sealed class RecordingNetwork : INetwork
{
    public Dictionary<C2SPacketType, PacketHandler?> Handlers { get; } = [];

    /// <summary>Datagrams sent with <see cref="SendToOne(Player, ReadOnlySpan{byte}, NetSendFlags)"/>.</summary>
    public List<(Player Player, byte[] Data, NetSendFlags Flags)> Sent { get; } = [];

    /// <summary>Sized transfers, read whole from the data callback.</summary>
    public List<(Player Player, byte[] Data)> SentSized { get; } = [];

    public void AddPacket(C2SPacketType packetType, PacketHandler handler) =>
        Handlers[packetType] = Handlers.TryGetValue(packetType, out PacketHandler? d) ? d + handler : handler;

    public void RemovePacket(C2SPacketType packetType, PacketHandler handler)
    {
        if (Handlers.TryGetValue(packetType, out PacketHandler? d))
            Handlers[packetType] = d - handler;
    }

    private static NotSupportedException Unused() => new("not used by these tests");

    public void SendToOne(Player player, ReadOnlySpan<byte> data, NetSendFlags flags) => Sent.Add((player, data.ToArray(), flags));
    public void SendToOne<TData>(Player player, ref readonly TData data, NetSendFlags flags) where TData : struct => throw Unused();
    public void SendToArena(Arena? arena, Player? except, ReadOnlySpan<byte> data, NetSendFlags flags) => throw Unused();
    public void SendToArena<TData>(Arena? arena, Player? except, ref readonly TData data, NetSendFlags flags) where TData : struct => throw Unused();
    public void SendToSet(HashSet<Player> set, ReadOnlySpan<byte> data, NetSendFlags flags) => throw Unused();
    public void SendToSet<TData>(HashSet<Player> set, ref readonly TData data, NetSendFlags flags) where TData : struct => throw Unused();
    public void SendToTarget(ITarget target, ReadOnlySpan<byte> data, NetSendFlags flags) => throw Unused();
    public void SendToTarget<TData>(ITarget target, ref readonly TData data, NetSendFlags flags) where TData : struct => throw Unused();
    public void SendWithCallback(Player player, ReadOnlySpan<byte> data, ReliableDelegate callback) => throw Unused();
    public void SendWithCallback<TData>(Player player, ref readonly TData data, ReliableDelegate callback) where TData : struct => throw Unused();
    public void SendWithCallback<TState>(Player player, ReadOnlySpan<byte> data, ReliableDelegate<TState> callback, TState state) => throw Unused();
    public void SendWithCallback<TData, TState>(Player player, ref readonly TData data, ReliableDelegate<TState> callback, TState state) where TData : struct => throw Unused();
    public bool SendSized<T>(Player player, int len, GetSizedSendDataDelegate<T> requestData, T state)
    {
        // Read in pieces, as the network module does, then the final empty request.
        var data = new byte[len];
        for (int offset = 0; offset < len; offset += 480)
            requestData(state, offset, data.AsSpan(offset, Math.Min(480, len - offset)));
        requestData(state, len, Span<byte>.Empty);
        SentSized.Add((player, data));
        return true;
    }
    public void AddSizedPacket(C2SPacketType packetType, SizedPacketHandler handler) => throw Unused();
    public void RemoveSizedPacket(C2SPacketType packetType, SizedPacketHandler handler) => throw Unused();
    public IReadOnlyNetStats GetStats() => throw Unused();
    public void GetConnectionStats(Player player, ref NetConnectionStats stats) => throw Unused();
    public ProxyUsage GetProxyUsage(Player player) => throw Unused();
    public TimeSpan GetLastReceiveTimeSpan(Player player) => throw Unused();
    public bool TryGetListenData(int index, [MaybeNullWhen(false)] out IPEndPoint endPoint, out string? connectAs) => throw Unused();
    public bool TryGetPopulationStats(string connectAs, out uint total, out uint playing) => throw Unused();
    public IReadOnlyList<ListenData> Listening => throw Unused();
}
