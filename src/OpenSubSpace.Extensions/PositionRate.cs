namespace OpenSubSpace.Extensions;

/// <summary>
/// The thinning rule of the position-rate page (subspace-extensions <c>position-rate</c> 0.1.0):
/// which of a fast sender's position packets go to recipients that get the classic rate.
/// </summary>
/// <remarks>
/// Time is cut into slots of the arena's classic interval (<c>Misc:SendPositionDelay</c>).
/// A packet is due when it is the first in its slot, or when it must always be sent (a
/// weapon, or an update sent to everyone); a due packet takes its slot. So a classic
/// recipient gets about one plain update per interval, on the same grid as a classic sender.
/// One <see cref="PositionThinner"/> is kept per sender.
/// </remarks>
public struct PositionThinner
{
    private uint? _lastSlot;

    /// <summary>
    /// Whether the packet sent at <paramref name="time"/> (in ticks) is due, and if so,
    /// marks its slot as taken. An interval of 0 counts as 1.
    /// </summary>
    public bool Due(uint time, ushort classicInterval, bool always)
    {
        uint slot = time / Math.Max(classicInterval, (ushort)1);
        bool due = always || _lastSlot != slot;
        if (due)
            _lastSlot = slot;
        return due;
    }

    /// <summary>Forgets the last slot, so the next packet is due (the sender re-entered).</summary>
    public void Reset() => _lastSlot = null;
}
