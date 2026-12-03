using System.Text;

namespace OpenSubSpace.Lua;

/// <summary>
/// Lua strings are bytes. MoonSharp strings are .NET strings, so every Lua string here holds
/// one byte per character (0–255): source text is handed to MoonSharp as its UTF-8 bytes, read
/// one character per byte, so <c>#"é"</c> is 2 as in every other Lua.
/// </summary>
public static class LuaBytes
{
    private static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>Bytes as a MoonSharp string, one character per byte.</summary>
    public static string FromBytes(ReadOnlySpan<byte> bytes) => Latin1.GetString(bytes);

    /// <summary>Text as a MoonSharp string of its UTF-8 bytes.</summary>
    public static string FromText(string text) => FromBytes(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// A MoonSharp string's bytes. Characters above 255 can't come from source or the host;
    /// if one does (string.char refuses them), it is encoded as UTF-8.
    /// </summary>
    public static byte[] ToBytes(string s)
    {
        foreach (char c in s)
        {
            if (c > 0xff)
                return Encoding.UTF8.GetBytes(s);
        }
        return Latin1.GetBytes(s);
    }

    /// <summary>A MoonSharp string read as UTF-8 text (invalid sequences become U+FFFD).</summary>
    public static string ToText(string s) => Encoding.UTF8.GetString(ToBytes(s));

    /// <summary>The string's length in bytes.</summary>
    public static int ByteLength(string s)
    {
        foreach (char c in s)
        {
            if (c > 0xff)
                return Encoding.UTF8.GetByteCount(s);
        }
        return s.Length;
    }
}
