using SS.Core;
using SS.Packets.Game;

namespace OpenSubSpace.Extensions.Plugin.AntiCheat;

/// <summary>The anti-cheat module's interface for other modules.</summary>
public interface IAntiCheat : IComponentInterface
{
    /// <summary>A player's trust, 100 when clean.</summary>
    int Trust(Player player);

    /// <summary>
    /// Tells the item check that the server gave <paramref name="player"/> a prize the plugin
    /// can't see (<see cref="SS.Core.ComponentInterfaces.IGame.GivePrize"/>: <c>?prize</c>, or
    /// another module). Call it alongside <c>GivePrize</c>; a negative
    /// <paramref name="count"/> takes prizes away, as <c>GivePrize</c> does.
    /// </summary>
    void PrizeGiven(Player player, Prize prize, short count);
}
