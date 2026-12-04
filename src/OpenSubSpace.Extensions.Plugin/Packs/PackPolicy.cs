namespace OpenSubSpace.Extensions.Plugin.Packs;

/// <summary>A player's extension session, created by their first valid <c>CAPS</c>.</summary>
public sealed class ExtensionSession
{
    private readonly HashSet<string> _held;
    private readonly HashSet<string> _sent = [];

    public ExtensionSession(IReadOnlyList<ZonePack> offered, IEnumerable<byte[]> held, Capabilities? granted = null)
    {
        Offered = offered;
        _held = [.. held.Select(Key)];
        Granted = granted ?? Capabilities.None;
    }

    /// <summary>The capabilities the <c>CAPS_ACK</c> granted.</summary>
    public Capabilities Granted { get; }

    /// <summary>Packs offered in <c>CAPS_ACK</c>; the index is the <c>pack_idx</c>.</summary>
    public IReadOnlyList<ZonePack> Offered { get; }

    /// <summary>
    /// The arena whose entry is held while required packs are still on their way, or
    /// <c>null</c>.
    /// </summary>
    public string? HeldArena { get; set; }

    /// <summary>
    /// Set when an entry is held: the server is about to place the player in another arena,
    /// and that entry must not replace the held one.
    /// </summary>
    public bool HeldPlacing { get; set; }

    /// <summary>The client listed it in <c>CAPS</c>, or it was sent with <c>PACK_BLOB</c>.</summary>
    public bool Has(byte[] sha256) => _held.Contains(Key(sha256)) || _sent.Contains(Key(sha256));

    public bool Offers(byte[] sha256) => Find(sha256) is not null;

    public ZonePack? Find(byte[] sha256) => Offered.FirstOrDefault(p => p.Sha256.AsSpan().SequenceEqual(sha256));

    public void MarkSent(byte[] sha256) => _sent.Add(Key(sha256));

    /// <summary>The <c>pack_idx</c> of <paramref name="packId"/> for this player, or -1.</summary>
    public int IndexOf(string packId)
    {
        for (int i = 0; i < Offered.Count; i++)
        {
            if (Offered[i].PackId == packId)
                return i;
        }
        return -1;
    }

    private static string Key(byte[] sha256) => Convert.ToHexString(sha256);
}

/// <summary>What an arena needs, from its <c>[Packs]</c>.</summary>
public sealed class ArenaPacks
{
    public static ArenaPacks None { get; } = new([], broken: false);

    public ArenaPacks(IReadOnlyList<byte[]> required, bool broken)
    {
        Required = required;
        Broken = broken;
    }

    /// <summary>Hashes of the required packs.</summary>
    public IReadOnlyList<byte[]> Required { get; }

    /// <summary>
    /// <c>[Packs]</c> was invalid or names a required pack the catalog doesn't have:
    /// nobody can satisfy this arena.
    /// </summary>
    public bool Broken { get; }
}

/// <summary>Where a player stands with an arena's required packs.</summary>
public enum Standing
{
    /// <summary>Nothing required, or everything held.</summary>
    Ok,

    /// <summary>Still downloading.</summary>
    Waiting,

    /// <summary>Can't be satisfied this session.</summary>
    Refused,
}

/// <summary>The server side of the handshake and pack rules, free of any server API.</summary>
public static class PackPolicy
{
    /// <summary>The refusal shown to a player who can't get an arena's required packs.</summary>
    public const string WaitingMessage = "Downloading the add-on packs it needs; you will be sent there when they are ready.";

    public static string RefusalMessage(string arenaName) =>
        $"Arena {arenaName} requires add-on packs this client can't load.";

    public static Standing Evaluate(ArenaPacks? needs, ExtensionSession? session)
    {
        if (needs is null)
            return Standing.Ok;
        if (needs.Broken)
            return Standing.Refused;
        if (needs.Required.Count == 0)
            return Standing.Ok;
        if (session is null || needs.Required.Any(sha => !session.Offers(sha)))
            return Standing.Refused;
        return needs.Required.All(session.Has) ? Standing.Ok : Standing.Waiting;
    }

    /// <summary>
    /// Resolves an arena's <c>[Packs]</c> against the zone's catalog. Problems are reported
    /// through <paramref name="log"/> as (isError, message).
    /// </summary>
    public static ArenaPacks ForArena(string? required, string? optional, IReadOnlyList<ZonePack> catalog, Action<bool, string> log)
    {
        PacksSetting? setting = PacksSetting.Parse(required, optional, out PacksError? error);
        if (setting is null)
        {
            log(true, $"[Packs] {error!.Code}: {error.Message}");
            log(true, "The arena's required packs can't be served; nobody can enter it.");
            return new ArenaPacks([], broken: true);
        }

        var hashes = new List<byte[]>();
        bool broken = false;
        foreach (PackRef r in setting.Required)
        {
            ZonePack? pack = catalog.FirstOrDefault(p => p.Matches(r));
            if (pack is null)
            {
                log(true, $"Required pack {r.PackId} {r.Version} is not in the zone's [Packs] in global.conf.");
                broken = true;
            }
            else
            {
                hashes.Add(pack.Sha256);
            }
        }

        foreach (PackRef r in setting.Optional)
        {
            if (!catalog.Any(p => p.Matches(r)))
                log(false, $"Optional pack {r.PackId} {r.Version} is not in the zone's [Packs] in global.conf; skipped.");
        }

        if (broken)
            log(true, "The arena's required packs can't be served; nobody can enter it.");
        return new ArenaPacks(hashes, broken);
    }

    /// <summary>The <c>Extensions:PositionDelay</c> default, in ticks: 20 position packets a second.</summary>
    public const int DefaultPositionDelay = 5;

    /// <summary>
    /// The <c>position_rate</c> delay to grant: the longer of the client's offer and the zone's
    /// <paramref name="zoneDelay"/>, at most 100 ticks. <c>null</c> (not granted) when the client
    /// didn't offer it or <paramref name="zoneDelay"/> is 0 or less. A grant is never shorter
    /// than the offer, as the extension-packet page requires.
    /// </summary>
    public static byte? GrantPositionDelay(byte? offered, int zoneDelay)
    {
        if (offered is not byte offer || zoneDelay <= 0)
            return null;
        return (byte)Math.Min(Math.Max(offer, zoneDelay), CapId.PositionRateMax);
    }

    /// <summary>
    /// Builds the answer to a client's first valid <c>CAPS</c>: the catalog, required packs
    /// first, indexed in order, cut to fit one datagram. Of the capabilities, <c>positions_ext</c>
    /// and <c>tile_layer</c> are each granted when the client offers it and
    /// <paramref name="positionsExt"/> or <paramref name="tileLayer"/> is set, and
    /// <c>position_rate</c> as <see cref="GrantPositionDelay"/> decides. The answer is checked
    /// against the offer before it is returned.
    /// </summary>
    /// <param name="capsFrame">The <c>CAPS</c> frame as received.</param>
    /// <param name="caps">Its decoded body.</param>
    /// <param name="catalog">The zone's packs, in catalog order.</param>
    /// <param name="warn">Called for each pack left out to fit.</param>
    /// <param name="session">The new session, listing what was offered and granted.</param>
    /// <param name="positionsExt">Whether this zone grants <c>positions_ext</c> (<c>Extensions:PositionsExt</c>).</param>
    /// <param name="positionDelay">The zone's shortest position delay in ticks (<c>Extensions:PositionDelay</c>); 0 grants <c>position_rate</c> to nobody.</param>
    /// <param name="tileLayer">Whether this zone grants <c>tile_layer</c> (<c>Extensions:TileLayer</c>).</param>
    /// <returns>The <c>CAPS_ACK</c> frame, or <c>null</c> if none can be built.</returns>
    public static byte[]? AnswerCaps(ReadOnlySpan<byte> capsFrame, CapsBody caps, IReadOnlyList<ZonePack> catalog, Action<string> warn, out ExtensionSession? session, bool positionsExt = false, int positionDelay = 0, bool tileLayer = false, bool commands = false)
    {
        var granted = new Capabilities
        {
            PositionsExt = positionsExt && caps.Caps.PositionsExt,
            PositionRate = GrantPositionDelay(caps.Caps.PositionRate, positionDelay),
            TileLayer = tileLayer && caps.Caps.TileLayer,
            Commands = commands && caps.Caps.Commands,
        };
        session = null;
        // Required first (stable), so they survive if the list has to be cut.
        List<ZonePack> packs = [.. catalog.Where(p => p.Required), .. catalog.Where(p => !p.Required)];
        byte protocol = Math.Min(caps.ExtProtocol, ExtCodec.Proto);

        while (true)
        {
            var body = new CapsAckBody(
                protocol,
                granted,
                [.. packs.Select((p, i) => new AckPackEntry(p.Entry, p.Required, (ushort)i))]);
            byte[] frame;
            try
            {
                frame = ExtCodec.Encode(new ExtFrame(ExtCodec.ControlIdx, Long: false, body), FrameVia.Datagram);
            }
            catch (ExtFrameException) when (packs.Count > 0)
            {
                warn($"Pack list too long for CAPS_ACK; {packs[^1].PackId} left out.");
                packs.RemoveAt(packs.Count - 1);
                continue;
            }
            catch (ExtFrameException)
            {
                return null;
            }

            // Never grant what wasn't offered.
            ExtCodec.CheckAck(capsFrame, frame);
            session = new ExtensionSession(packs, caps.Packs.Select(p => p.Sha256), granted);
            return frame;
        }
    }
}
