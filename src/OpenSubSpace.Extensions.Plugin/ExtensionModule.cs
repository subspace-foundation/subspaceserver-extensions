using OpenSubSpace.Extensions;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin;

/// <summary>
/// Receives Open SubSpace extension frames (game packet type 0x40) and decodes them.
/// This is the skeleton: it registers the handler and logs what arrives. The CAPS
/// handshake and packs build on it.
/// </summary>
/// <remarks>
/// SubspaceServer's game packet handler table covers types 0x00-0x3F, and the network
/// module ignores <see cref="INetwork.AddPacket"/> for any type above that. Until the
/// server accepts type 0x40, the registration below is in place but receives nothing;
/// the module still loads and the codec is exercised by the conformance tests.
/// </remarks>
[ModuleInfo("""
    Open SubSpace extensions: receives and decodes the extension frame (type 0x40).
    See https://github.com/subspace-foundation/subspaceserver-extensions
    """)]
public sealed class ExtensionModule(INetwork network, ILogManager logManager) : IModule
{
    /// <summary>The extension frame's packet type, as SubspaceServer's packet type enum.</summary>
    public const C2SPacketType ExtensionPacketType = (C2SPacketType)ExtCodec.PacketType;

    private readonly INetwork _network = network ?? throw new ArgumentNullException(nameof(network));
    private readonly ILogManager _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));

    bool IModule.Load(IComponentBroker broker)
    {
        _network.AddPacket(ExtensionPacketType, Packet_Extension);
        _logManager.LogM(LogLevel.Info, nameof(ExtensionModule), $"Open SubSpace extensions loaded (frame type 0x{ExtCodec.PacketType:X2}, proto {ExtCodec.Proto}).");
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        _network.RemovePacket(ExtensionPacketType, Packet_Extension);
        return true;
    }

    private void Packet_Extension(Player player, ReadOnlySpan<byte> data, NetReceiveFlags flags)
    {
        if (player is null)
            return;

        try
        {
            ExtFrame frame = ExtCodec.Decode(data, FrameVia.Datagram);
            _logManager.LogP(LogLevel.Drivel, nameof(ExtensionModule), player, $"Extension frame {frame.Msg} on pack_idx {frame.PackIdx}.");
        }
        catch (ExtFrameException ex)
        {
            // Every error means the frame is dropped; never disconnect for it.
            _logManager.LogP(LogLevel.Drivel, nameof(ExtensionModule), player, $"Dropped extension frame: {ex.Code}.");
        }
    }
}
