using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin;

/// <summary>A pack's <c>DATA</c> payload from a client.</summary>
/// <param name="player">The sender.</param>
/// <param name="payload">The payload, whose layout the pack defines.</param>
public delegate void ExtensionDataHandler(Player player, ReadOnlySpan<byte> payload);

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
}
