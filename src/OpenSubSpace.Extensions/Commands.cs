using System.Buffers.Binary;
using System.Text;

namespace OpenSubSpace.Extensions;

/// <summary>
/// How a command may be sent (spec <c>commands</c>, "Command entry"). The values are those of
/// SubspaceServer's <c>CommandTarget</c>.
/// </summary>
[Flags]
public enum CommandTargets : byte
{
    /// <summary>Typed in public chat, with no target.</summary>
    None = 1,

    /// <summary>Sent privately to a player, who is its target.</summary>
    Player = 2,

    /// <summary>Sent to a team.</summary>
    Team = 4,

    /// <summary>Applies to the whole arena.</summary>
    Arena = 8,
}

/// <summary>One command in a <c>CMD_LIST</c>.</summary>
public sealed record CommandEntry(string Name, CommandTargets Targets, string Category, string Args, string Summary, string Help);

/// <summary><c>CMD_LIST_REQ</c> (C2S 0x14): the revision of the list the client holds, or 0.</summary>
public sealed record CmdListReqBody(uint Revision) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.CmdListReq;
}

/// <summary><c>CMD_LIST</c> (S2C 0x15): the commands this player may use now.</summary>
public sealed record CmdListBody(uint Revision, bool Unchanged, IReadOnlyList<CommandEntry> Commands) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.CmdList;
}

/// <summary><c>CMD_LIST_CHANGED</c> (S2C 0x16): the list has a new revision.</summary>
public sealed record CmdListChangedBody(uint Revision) : ExtBody
{
    public override ExtMsg Msg => ExtMsg.CmdListChanged;
}

/// <summary>
/// The bodies of the <c>commands</c> page (command discovery, 0.1.0): decoding in the page's
/// order, encoding, the answer to a request, and turning a server's command help into
/// entries that pass the page's rules.
/// </summary>
public static class CommandList
{
    /// <summary>The largest <c>CMD_LIST</c> body, in bytes.</summary>
    public const int MaxBody = 262_144;

    /// <summary>The most entries in one list.</summary>
    public const int MaxCount = 1024;

    public const int MaxName = 32;
    public const int MaxCategory = 32;
    public const int MaxArgs = 128;
    public const int MaxSummary = 160;
    public const int MaxHelp = 2048;

    private const byte FlagUnchanged = 0x01;
    private const byte KnownTargets = 0x0F;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // ---- decode ----

    /// <summary>Decodes one of the three bodies, in the page's decoding order.</summary>
    public static ExtBody Decode(ExtMsg msg, ReadOnlySpan<byte> body)
    {
        switch (msg)
        {
            case ExtMsg.CmdListReq:
                return new CmdListReqBody(Revision(body, allowZero: true));
            case ExtMsg.CmdListChanged:
                return new CmdListChangedBody(Revision(body, allowZero: false));
            case ExtMsg.CmdList:
                return DecodeList(body);
            default:
                throw new ArgumentOutOfRangeException(nameof(msg), msg, "not a commands message");
        }
    }

    private static uint Revision(ReadOnlySpan<byte> body, bool allowZero)
    {
        if (body.Length < 4)
            throw Fail(ExtErrorCode.Truncated);
        uint revision = BinaryPrimitives.ReadUInt32LittleEndian(body);
        if (revision == 0 && !allowZero)
            throw Fail(ExtErrorCode.Malformed);
        return revision;
    }

    private static CmdListBody DecodeList(ReadOnlySpan<byte> body)
    {
        if (body.Length > MaxBody)
            throw Fail(ExtErrorCode.Oversize);
        if (body.Length < 7)
            throw Fail(ExtErrorCode.Truncated);

        uint revision = BinaryPrimitives.ReadUInt32LittleEndian(body);
        bool unchanged = (body[4] & FlagUnchanged) != 0;
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(body[5..]);
        if (revision == 0 || count > MaxCount || (unchanged && count != 0))
            throw Fail(ExtErrorCode.Malformed);

        int pos = 7;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var commands = new List<CommandEntry>(count);
        for (int i = 0; i < count; i++)
        {
            string name = ReadName(body, ref pos);
            if (!seen.Add(name))
                throw Fail(ExtErrorCode.Malformed);
            byte targets = Take(body, ref pos, 1)[0];
            if ((targets & KnownTargets) == 0)
                throw Fail(ExtErrorCode.Malformed);
            string category = ReadText(body, ref pos, Take(body, ref pos, 1)[0], MaxCategory, newlines: false);
            string args = ReadText(body, ref pos, Take(body, ref pos, 1)[0], MaxArgs, newlines: false);
            string summary = ReadText(body, ref pos, Take(body, ref pos, 1)[0], MaxSummary, newlines: false);
            string help = ReadText(body, ref pos, BinaryPrimitives.ReadUInt16LittleEndian(Take(body, ref pos, 2)), MaxHelp, newlines: true);
            commands.Add(new CommandEntry(name, (CommandTargets)(targets & KnownTargets), category, args, summary, help));
        }
        return new CmdListBody(revision, unchanged, commands);
    }

    private static string ReadName(ReadOnlySpan<byte> body, ref int pos)
    {
        int len = Take(body, ref pos, 1)[0];
        if (len is < 1 or > MaxName)
            throw Fail(ExtErrorCode.Malformed);
        ReadOnlySpan<byte> name = Take(body, ref pos, len);
        foreach (byte b in name)
        {
            if (!IsNameByte(b))
                throw Fail(ExtErrorCode.Malformed);
        }
        return Encoding.ASCII.GetString(name);
    }

    private static string ReadText(ReadOnlySpan<byte> body, ref int pos, int len, int max, bool newlines)
    {
        // The length is checked against the limit before the bytes are read: a length over
        // the limit is malformed even when the body ends early.
        if (len > max)
            throw Fail(ExtErrorCode.Malformed);
        ReadOnlySpan<byte> bytes = Take(body, ref pos, len);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw Fail(ExtErrorCode.Malformed);
        }
        foreach (char c in text)
        {
            if (IsControl(c) && !(newlines && c == '\n'))
                throw Fail(ExtErrorCode.Malformed);
        }
        return text;
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> body, ref int pos, int n)
    {
        if (n > body.Length - pos)
            throw Fail(ExtErrorCode.Truncated);
        ReadOnlySpan<byte> s = body.Slice(pos, n);
        pos += n;
        return s;
    }

    // ---- encode ----

    /// <summary>Encodes one of the three bodies. A list that breaks the page's rules is refused.</summary>
    public static byte[] Encode(ExtBody body)
    {
        var w = new List<byte>();
        switch (body)
        {
            case CmdListReqBody b:
                U32(w, b.Revision);
                break;
            case CmdListChangedBody b:
                if (b.Revision == 0)
                    throw Fail(ExtErrorCode.Malformed);
                U32(w, b.Revision);
                break;
            case CmdListBody b:
                if (b.Revision == 0 || b.Commands.Count > MaxCount || (b.Unchanged && b.Commands.Count != 0))
                    throw Fail(ExtErrorCode.Malformed);
                U32(w, b.Revision);
                w.Add(b.Unchanged ? FlagUnchanged : (byte)0);
                U16(w, (ushort)b.Commands.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (CommandEntry e in b.Commands)
                {
                    if (!IsValidName(e.Name) || !seen.Add(e.Name) || ((byte)e.Targets & KnownTargets) == 0)
                        throw Fail(ExtErrorCode.Malformed);
                    w.Add((byte)e.Name.Length);
                    w.AddRange(Encoding.ASCII.GetBytes(e.Name));
                    w.Add((byte)((byte)e.Targets & KnownTargets));
                    Text(w, e.Category, MaxCategory, newlines: false, wide: false);
                    Text(w, e.Args, MaxArgs, newlines: false, wide: false);
                    Text(w, e.Summary, MaxSummary, newlines: false, wide: false);
                    Text(w, e.Help, MaxHelp, newlines: true, wide: true);
                }
                if (w.Count > MaxBody)
                    throw Fail(ExtErrorCode.Oversize);
                break;
            default:
                throw new ArgumentException($"not a commands body: {body.GetType().Name}", nameof(body));
        }
        return [.. w];
    }

    private static void Text(List<byte> w, string text, int max, bool newlines, bool wide)
    {
        foreach (char c in text)
        {
            if (IsControl(c) && !(newlines && c == '\n'))
                throw Fail(ExtErrorCode.Malformed);
        }
        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw Fail(ExtErrorCode.Malformed);
        }
        if (bytes.Length > max)
            throw Fail(ExtErrorCode.Malformed);
        if (wide)
            U16(w, (ushort)bytes.Length);
        else
            w.Add((byte)bytes.Length);
        w.AddRange(bytes);
    }

    private static void U16(List<byte> w, ushort v)
    {
        w.Add((byte)v);
        w.Add((byte)(v >> 8));
    }

    private static void U32(List<byte> w, uint v)
    {
        U16(w, (ushort)v);
        U16(w, (ushort)(v >> 16));
    }

    // ---- answer ----

    /// <summary>
    /// The <c>CMD_LIST</c> answering a request that holds <paramref name="held"/>, when the
    /// player's list is <paramref name="commands"/> at revision <paramref name="current"/>.
    /// </summary>
    public static CmdListBody Answer(uint held, uint current, IReadOnlyList<CommandEntry> commands)
    {
        if (current == 0)
            throw new ArgumentOutOfRangeException(nameof(current), "a revision is never 0");
        return held == current
            ? new CmdListBody(current, true, [])
            : new CmdListBody(current, false, commands);
    }

    // ---- building entries from a server's help ----

    /// <summary>Whether <paramref name="name"/> can be listed as it is: 1–32 of a–z, 0–9, _, - and . .</summary>
    public static bool IsValidName(string name)
    {
        if (name.Length is < 1 or > MaxName)
            return false;
        foreach (char c in name)
        {
            if (c > 0x7F || !IsNameByte((byte)c))
                return false;
        }
        return true;
    }

    /// <summary>
    /// A command's listed name: lower case, or <c>null</c> when it can't be written in the
    /// page's characters (it is then left out of the list, and can still be run).
    /// </summary>
    public static string? ListedName(string name)
    {
        string lower = name.ToLowerInvariant();
        return IsValidName(lower) ? lower : null;
    }

    /// <summary>
    /// Makes help text sendable: CR LF and CR become LF (dropped where a field takes one line),
    /// tabs become spaces, other control characters are dropped, and the text is cut, on a
    /// character boundary, to <paramref name="maxBytes"/> bytes of UTF-8.
    /// </summary>
    public static string Clean(string? text, int maxBytes, bool newlines)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    continue;
                c = '\n';
            }
            if (c == '\n')
            {
                sb.Append(newlines ? '\n' : ' ');
                continue;
            }
            if (c == '\t')
            {
                sb.Append(' ');
                continue;
            }
            if (IsControl(c))
                continue;
            if (char.IsSurrogate(c))
            {
                // Keep a whole pair, drop a lone half (it has no UTF-8 form).
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[++i]);
                }
                continue;
            }
            sb.Append(c);
        }
        string clean = sb.ToString().Trim();
        return Cut(clean, maxBytes);
    }

    private static string Cut(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        int bytes = 0, i = 0;
        while (i < text.Length)
        {
            int step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            int n = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
            if (bytes + n > maxBytes)
                break;
            bytes += n;
            i += step;
        }
        return text[..i].TrimEnd();
    }

    /// <summary>
    /// An entry from a command's name, the ways the player may send it, and its help: the
    /// summary is the description's first line and the help is the whole description, unless
    /// that says no more than the summary. <c>null</c> when the name can't be listed or no
    /// way is left.
    /// </summary>
    public static CommandEntry? Entry(string name, CommandTargets targets, string? category, string? args, string? description)
    {
        string? listed = ListedName(name);
        if (listed is null || ((byte)targets & KnownTargets) == 0)
            return null;

        string help = Clean(description, MaxHelp, newlines: true);
        int nl = help.IndexOf('\n');
        string summary = Clean(nl < 0 ? help : help[..nl], MaxSummary, newlines: false);
        if (help == summary)
            help = "";
        return new CommandEntry(
            listed,
            targets & (CommandTargets)KnownTargets,
            Clean(category, MaxCategory, newlines: false),
            Clean(args, MaxArgs, newlines: false),
            summary,
            help);
    }

    /// <summary>
    /// Fits a list into one body: if it is over <see cref="MaxBody"/>, help is dropped,
    /// longest first, as the page suggests (the summary stays, and <c>?help</c> still has it).
    /// Entries past <see cref="MaxCount"/> are left out, and so are the last entries of a list
    /// still too big once every help is gone.
    /// </summary>
    public static List<CommandEntry> Fit(IReadOnlyList<CommandEntry> commands)
    {
        List<CommandEntry> list = [.. commands.Take(MaxCount)];
        long size = 7 + list.Sum(EntrySize);
        if (size <= MaxBody)
            return list;

        foreach (int i in Enumerable.Range(0, list.Count).OrderByDescending(i => list[i].Help.Length).ToList())
        {
            if (size <= MaxBody)
                break;
            size -= Encoding.UTF8.GetByteCount(list[i].Help);
            list[i] = list[i] with { Help = "" };
        }
        while (size > MaxBody)
        {
            size -= EntrySize(list[^1]);
            list.RemoveAt(list.Count - 1);
        }
        return list;
    }

    private static long EntrySize(CommandEntry e) =>
        1 + e.Name.Length + 1
        + 1 + Encoding.UTF8.GetByteCount(e.Category)
        + 1 + Encoding.UTF8.GetByteCount(e.Args)
        + 1 + Encoding.UTF8.GetByteCount(e.Summary)
        + 2 + Encoding.UTF8.GetByteCount(e.Help);

    private static bool IsNameByte(byte b) =>
        b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'_' or (byte)'-' or (byte)'.';

    private static bool IsControl(char c) => c <= '\u001F' || c == '\u007F';

    private static ExtFrameException Fail(ExtErrorCode code) => new(code);
}
