using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin;

/// <summary>A pack's <c>DATA</c> payload from a client.</summary>
/// <param name="player">The sender.</param>
/// <param name="payload">The payload, whose layout the pack defines.</param>
public delegate void ExtensionDataHandler(Player player, ReadOnlySpan<byte> payload);

/// <summary>A control message (<c>pack_idx</c> <c>0xFFFF</c>) from a client that completed the handshake.</summary>
/// <param name="player">The sender.</param>
/// <param name="body">The decoded body.</param>
public delegate void ExtensionControlHandler(Player player, ExtBody body);

/// <summary>
/// For modules that implement a pack's server side: receive the pack's <c>DATA</c> and
/// send it, without knowing about <c>pack_idx</c>.
/// </summary>
public interface IExtensions : IComponentInterface
{
    /// <summary>Calls <paramref name="handler"/> for each <c>DATA</c> frame on <paramref name="packId"/>.</summary>
    void AddDataHandler(string packId, ExtensionDataHandler handler);

    void RemoveDataHandler(string packId, ExtensionDataHandler handler);

    /// <summary>
    /// Sends <paramref name="payload"/> as <c>DATA</c> on the player's <c>pack_idx</c> for
    /// <paramref name="packId"/>. Returns <c>false</c>, sending nothing, if the player has no
    /// extension session, wasn't offered the pack, or the payload doesn't fit a frame.
    /// </summary>
    bool SendData(Player player, string packId, ReadOnlySpan<byte> payload);

    /// <summary>Whether the player completed the handshake and holds (or was sent) the pack.</summary>
    bool HasPack(Player player, string packId);

    /// <summary>
    /// The capabilities the player's <c>CAPS_ACK</c> granted; <see cref="Capabilities.None"/>
    /// for a player with no extension session (any client that never sent <c>CAPS</c>).
    /// </summary>
    Capabilities Granted(Player player);

    /// <summary>
    /// Sends <paramref name="body"/> as a control frame (<c>pack_idx</c> <c>0xFFFF</c>) in one
    /// datagram. Returns <c>false</c>, sending nothing, if the player has no extension session,
    /// the body is <c>DATA</c>, or the frame doesn't fit the datagram frame limit.
    /// </summary>
    bool SendControl(Player player, ExtBody body, NetSendFlags flags);

    /// <summary>
    /// Calls <paramref name="handler"/> for each control message of type <paramref name="msg"/>
    /// from a client that completed the handshake. Messages the extension module handles
    /// itself (<c>CAPS</c>, <c>PACK_WANT</c>) never reach it. A module that handles a message a
    /// capability needs registers before clients connect: the capability is granted only while
    /// a handler is registered (<c>commands</c> needs <see cref="ExtMsg.CmdListReq"/>).
    /// </summary>
    void AddControlHandler(ExtMsg msg, ExtensionControlHandler handler);

    void RemoveControlHandler(ExtMsg msg, ExtensionControlHandler handler);

    /// <summary>
    /// Sends <paramref name="body"/> as a control frame, reliably: in one datagram when it fits
    /// the datagram frame limit, otherwise in a sized transfer. Returns <c>false</c>, sending
    /// nothing, if the player has no extension session, the body is <c>DATA</c> or can't be
    /// encoded, or the transfer can't be queued.
    /// </summary>
    bool SendControlLarge(Player player, ExtBody body);
}
