namespace OpenSubSpace.Extensions.Plugin.Packs;

/// <summary>A pack named in <c>[Packs]</c>: id and version text.</summary>
public sealed record PackRef(string PackId, string Version);

/// <summary>Why a <c>[Packs]</c> section is invalid, with the spec's code and message.</summary>
/// <param name="Code"><c>bad_setting_entry</c>, <c>invalid_pack_id</c>, <c>invalid_version</c> or <c>duplicate_pack</c>.</param>
/// <param name="Where"><c>Required</c> or <c>Optional</c>.</param>
/// <param name="Message">The message to log.</param>
public sealed record PacksError(string Code, string Where, string Message);

/// <summary>
/// The <c>[Packs]</c> setting of the pack-format page ("Zone declaration"):
/// <c>Required</c> and <c>Optional</c>, comma-separated <c>pack_id version</c> entries.
/// </summary>
public sealed record PacksSetting(IReadOnlyList<PackRef> Required, IReadOnlyList<PackRef> Optional)
{
    public static PacksSetting Empty { get; } = new([], []);

    /// <summary>Whether <paramref name="id"/> is a pack id: 1–64 of a–z, 0–9, '.', '_', '-', not starting with '.'.</summary>
    public static bool IsValidPackId(string id) =>
        id.Length is >= 1 and <= 64
        && id[0] != '.'
        && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-');

    /// <summary>Parses <c>major.minor.patch</c>: decimal, no leading zeros, each part at most 65535.</summary>
    public static bool TryParseVersion(string text, out ushort major, out ushort minor, out ushort patch)
    {
        major = minor = patch = 0;
        string[] parts = text.Split('.');
        if (parts.Length != 3)
            return false;

        Span<ushort> values = stackalloc ushort[3];
        for (int i = 0; i < 3; i++)
        {
            string p = parts[i];
            if (p.Length is 0 or > 5 || !p.All(char.IsAsciiDigit) || (p.Length > 1 && p[0] == '0'))
                return false;
            int v = int.Parse(p, System.Globalization.CultureInfo.InvariantCulture);
            if (v > ushort.MaxValue)
                return false;
            values[i] = (ushort)v;
        }

        (major, minor, patch) = (values[0], values[1], values[2]);
        return true;
    }

    /// <summary>
    /// Parses the two settings (the spec's <c>parse_packs_setting</c>). An empty or missing
    /// setting means no packs. Returns <c>null</c> and sets <paramref name="error"/> when invalid.
    /// </summary>
    public static PacksSetting? Parse(string? required, string? optional, out PacksError? error)
    {
        var req = new List<PackRef>();
        var opt = new List<PackRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        error = null;

        foreach ((string field, string? text, List<PackRef> list) in new[] { ("Required", required, req), ("Optional", optional, opt) })
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;

            foreach (string raw in text.Split(','))
            {
                string entry = raw.Trim();
                string[] words = entry.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length != 2)
                {
                    error = new("bad_setting_entry", field,
                        $"{field} entry \"{entry}\" must be a pack id and a version, like \"example.voice-menu 1.0.0\".");
                    return null;
                }

                (string id, string version) = (words[0], words[1]);
                if (!IsValidPackId(id))
                {
                    error = new("invalid_pack_id", field,
                        $"{field} pack id \"{id}\" is not a valid pack id: use lowercase letters, digits, \".\", \"_\" or \"-\" (at most 64). The id must not start with \".\".");
                    return null;
                }

                if (!TryParseVersion(version, out _, out _, out _))
                {
                    error = new("invalid_version", field,
                        $"{field} version \"{version}\" is not a version like \"1.0.0\" (each part at most 65535).");
                    return null;
                }

                if (!seen.Add(id))
                {
                    error = new("duplicate_pack", field, $"\"{id}\" is listed more than once in [Packs].");
                    return null;
                }

                list.Add(new PackRef(id, version));
            }
        }

        return new PacksSetting(req, opt);
    }
}
