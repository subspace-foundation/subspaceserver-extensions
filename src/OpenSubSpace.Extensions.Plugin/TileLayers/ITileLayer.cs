using SS.Core;
using SS.Core.ComponentInterfaces;

namespace OpenSubSpace.Extensions.Plugin.TileLayers;

/// <summary>
/// An arena's server-owned tile overlay (spec page <c>tile-layer</c>): other modules set, fill
/// and reset cells, and every player in the arena granted <c>tile_layer</c> is sent each change
/// as <c>TILE_LAYER</c>. The map file and its checksum never change. Players not granted
/// <c>tile_layer</c> see no overlay.
/// </summary>
public interface ITileLayer : IComponentInterface
{
    /// <summary>
    /// Sets cells, applied in order (a later change to the same cell wins). Returns
    /// <c>false</c>, changing nothing, if the arena has no overlay, <paramref name="changes"/>
    /// is empty, or any coordinate (0–1023) or tile value (0, 1–160, 171) is out of range.
    /// </summary>
    bool Set(Arena arena, IReadOnlyList<TileChange> changes);

    /// <summary>
    /// Sets every cell of the rectangle at (<paramref name="x"/>, <paramref name="y"/>),
    /// <paramref name="w"/> × <paramref name="h"/> tiles, to <paramref name="tile"/> (0 clears).
    /// Returns <c>false</c>, changing nothing, if the arena has no overlay, a value is out of
    /// range, or the rectangle leaves the map.
    /// </summary>
    bool Fill(Arena arena, int x, int y, int w, int h, byte tile);

    /// <summary>Clears every cell of the arena's overlay. Returns <c>false</c> if the arena has none.</summary>
    bool Reset(Arena arena);

    /// <summary>The overlay value at a position: 0 for none, outside the map, or an arena with no overlay.</summary>
    byte Get(Arena arena, int x, int y);

    /// <summary>
    /// The effective tile at a position whose map tile is <paramref name="mapTile"/>: the
    /// overlay value when it is not 0, and otherwise the map tile. A module simulating
    /// movement or weapons for a player granted <c>tile_layer</c> uses this.
    /// </summary>
    byte Effective(Arena arena, int x, int y, byte mapTile);

    /// <summary>Number of non-zero cells in the arena's overlay.</summary>
    int Count(Arena arena);
}
