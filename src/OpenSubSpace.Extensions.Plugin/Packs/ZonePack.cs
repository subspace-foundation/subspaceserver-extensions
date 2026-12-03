using System.Security.Cryptography;

namespace OpenSubSpace.Extensions.Plugin.Packs;

/// <summary>A pack archive the zone serves, with its complete <c>PACK_BLOB</c> frame.</summary>
public sealed class ZonePack
{
    private ZonePack(PackEntry entry, bool required, byte[] blob)
    {
        Entry = entry;
        Required = required;
        Blob = blob;
    }

    /// <summary>Id, version and archive hash, as listed in <c>CAPS_ACK</c>.</summary>
    public PackEntry Entry { get; }

    public string PackId => Entry.Id;

    public byte[] Sha256 => Entry.Sha256;

    /// <summary>Whether the zone's catalog lists it as required.</summary>
    public bool Required { get; }

    /// <summary>The <c>PACK_BLOB</c> frame (long flag), sent as one sized transfer.</summary>
    public byte[] Blob { get; }

    /// <summary>Hashes <paramref name="zip"/> and builds the frame that carries it.</summary>
    /// <exception cref="ExtFrameException">The archive is too large for a sized transfer.</exception>
    public static ZonePack FromArchive(PackRef pack, bool required, byte[] zip)
    {
        if (!PacksSetting.TryParseVersion(pack.Version, out ushort major, out ushort minor, out ushort patch))
            throw new ArgumentException($"invalid version {pack.Version}", nameof(pack));

        byte[] sha = SHA256.HashData(zip);
        var entry = new PackEntry(pack.PackId, major, minor, patch, sha);
        byte[] blob = ExtCodec.Encode(
            new ExtFrame(ExtCodec.ControlIdx, Long: true, new PackBlobBody(sha, zip)),
            FrameVia.Sized);
        return new ZonePack(entry, required, blob);
    }

    public bool Matches(PackRef r) =>
        PackId == r.PackId
        && PacksSetting.TryParseVersion(r.Version, out ushort major, out ushort minor, out ushort patch)
        && (Entry.Major, Entry.Minor, Entry.Patch) == (major, minor, patch);
}
