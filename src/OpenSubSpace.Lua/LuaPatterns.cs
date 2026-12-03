using System.Text;
using MoonSharp.Interpreter;

namespace OpenSubSpace.Lua;

/// <summary>
/// Lua 5.2 pattern matching (<c>string.find</c>, <c>match</c>, <c>gmatch</c>, <c>gsub</c>) on
/// byte strings (one character per byte, see <see cref="LuaBytes"/>), with C-locale character
/// classes.
/// </summary>
/// <remarks>
/// A port of the algorithm in Lua's <c>lstrlib.c</c> (MIT licence). MoonSharp's own matcher
/// never gives back the recursion depth it uses, so any match over 200 steps fails with
/// "pattern too complex"; the spec's own trim example (<c>^%s*(.-)%s*$</c> on 200 bytes) hits it.
/// </remarks>
internal static class LuaPatterns
{
    private const int MaxCaptures = 32;
    private const int MaxDepth = 200;
    private const int CapUnfinished = -1;
    private const int CapPosition = -2;
    private const string Specials = "^$*+?.([%-";

    /// <summary>Calls a Lua function with arguments, returning its results.</summary>
    public delegate DynValue Caller(DynValue fn, DynValue[] args);

    private sealed class State(string src, string pat)
    {
        public readonly string Src = src;
        public readonly string Pat = pat;
        public int Level;
        public int Depth = MaxDepth;
        public readonly int[] CapStart = new int[MaxCaptures];
        public readonly int[] CapLen = new int[MaxCaptures];

        public void Reset()
        {
            Level = 0;
            Depth = MaxDepth;
        }
    }

    private static ScriptRuntimeException Error(string message) => new(message);

    // ---- character classes (C locale) ----

    private static bool MatchClass(char c, char cl)
    {
        bool res;
        switch (char.ToLowerInvariant(cl))
        {
            case 'a': res = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'; break;
            case 'c': res = c < 32 || c == 127; break;
            case 'd': res = c is >= '0' and <= '9'; break;
            case 'g': res = c is > ' ' and < (char)127; break;
            case 'l': res = c is >= 'a' and <= 'z'; break;
            case 'p': res = c is >= (char)33 and <= (char)47 or >= (char)58 and <= (char)64 or >= (char)91 and <= (char)96 or >= (char)123 and <= (char)126; break;
            case 's': res = c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r'; break;
            case 'u': res = c is >= 'A' and <= 'Z'; break;
            case 'w': res = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'; break;
            case 'x': res = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'; break;
            default: return cl == c;
        }
        return cl is >= 'A' and <= 'Z' ? !res : res;
    }

    private static int ClassEnd(State ms, int p)
    {
        string pat = ms.Pat;
        char c = pat[p++];
        if (c == '%')
        {
            if (p >= pat.Length)
                throw Error("malformed pattern (ends with '%')");
            return p + 1;
        }
        if (c == '[')
        {
            if (p < pat.Length && pat[p] == '^')
                p++;
            do
            {
                if (p >= pat.Length)
                    throw Error("malformed pattern (missing ']')");
                char cc = pat[p++];
                if (cc == '%' && p < pat.Length)
                    p++;
            }
            while (p >= pat.Length || pat[p] != ']');
            return p + 1;
        }
        return p;
    }

    private static bool MatchBracketClass(State ms, char c, int p, int ec)
    {
        string pat = ms.Pat;
        bool sig = true;
        if (pat[p + 1] == '^')
        {
            sig = false;
            p++;
        }
        while (++p < ec)
        {
            if (pat[p] == '%')
            {
                p++;
                if (MatchClass(c, pat[p]))
                    return sig;
            }
            else if (p + 2 < ec && pat[p + 1] == '-')
            {
                p += 2;
                if (pat[p - 2] <= c && c <= pat[p])
                    return sig;
            }
            else if (pat[p] == c)
            {
                return sig;
            }
        }
        return !sig;
    }

    private static bool SingleMatch(State ms, int s, int p, int ep)
    {
        if (s >= ms.Src.Length)
            return false;
        char c = ms.Src[s];
        return ms.Pat[p] switch
        {
            '.' => true,
            '%' => MatchClass(c, ms.Pat[p + 1]),
            '[' => MatchBracketClass(ms, c, p, ep - 1),
            _ => ms.Pat[p] == c,
        };
    }

    // ---- the matcher ----

    private static int Match(State ms, int s, int p)
    {
        if (ms.Depth-- == 0)
            throw Error("pattern too complex");
        try
        {
            string pat = ms.Pat;
            while (true)
            {
                if (p == pat.Length)
                    return s;

                switch (pat[p])
                {
                    case '(':
                        return p + 1 < pat.Length && pat[p + 1] == ')'
                            ? StartCapture(ms, s, p + 2, CapPosition)
                            : StartCapture(ms, s, p + 1, CapUnfinished);

                    case ')':
                        return EndCapture(ms, s, p + 1);

                    case '$' when p + 1 == pat.Length:
                        return s == ms.Src.Length ? s : -1;

                    case '%' when p + 1 < pat.Length && pat[p + 1] == 'b':
                        s = MatchBalance(ms, s, p + 2);
                        if (s == -1)
                            return -1;
                        p += 4;
                        continue;

                    case '%' when p + 1 < pat.Length && pat[p + 1] == 'f':
                    {
                        p += 2;
                        if (p >= pat.Length || pat[p] != '[')
                            throw Error("missing '[' after '%f' in pattern");
                        int ep = ClassEnd(ms, p);
                        char prev = s == 0 ? '\0' : ms.Src[s - 1];
                        char cur = s < ms.Src.Length ? ms.Src[s] : '\0';
                        if (!MatchBracketClass(ms, prev, p, ep - 1) && MatchBracketClass(ms, cur, p, ep - 1))
                        {
                            p = ep;
                            continue;
                        }
                        return -1;
                    }

                    case '%' when p + 1 < pat.Length && char.IsAsciiDigit(pat[p + 1]):
                        s = MatchCapture(ms, s, pat[p + 1]);
                        if (s == -1)
                            return -1;
                        p += 2;
                        continue;

                    default:
                    {
                        int ep = ClassEnd(ms, p);
                        bool m = SingleMatch(ms, s, p, ep);
                        char next = ep < pat.Length ? pat[ep] : '\0';
                        switch (next)
                        {
                            case '?':
                                if (m)
                                {
                                    int res = Match(ms, s + 1, ep + 1);
                                    if (res != -1)
                                        return res;
                                }
                                p = ep + 1;
                                continue;
                            case '+':
                                return m ? MaxExpand(ms, s + 1, p, ep) : -1;
                            case '*':
                                return MaxExpand(ms, s, p, ep);
                            case '-':
                                return MinExpand(ms, s, p, ep);
                            default:
                                if (!m)
                                    return -1;
                                s++;
                                p = ep;
                                continue;
                        }
                    }
                }
            }
        }
        finally
        {
            ms.Depth++;
        }
    }

    private static int MaxExpand(State ms, int s, int p, int ep)
    {
        int i = 0;
        while (SingleMatch(ms, s + i, p, ep))
            i++;
        while (i >= 0)
        {
            int res = Match(ms, s + i, ep + 1);
            if (res != -1)
                return res;
            i--;
        }
        return -1;
    }

    private static int MinExpand(State ms, int s, int p, int ep)
    {
        while (true)
        {
            int res = Match(ms, s, ep + 1);
            if (res != -1)
                return res;
            if (SingleMatch(ms, s, p, ep))
                s++;
            else
                return -1;
        }
    }

    private static int StartCapture(State ms, int s, int p, int what)
    {
        if (ms.Level >= MaxCaptures)
            throw Error("too many captures");
        ms.CapStart[ms.Level] = s;
        ms.CapLen[ms.Level] = what;
        ms.Level++;
        int res = Match(ms, s, p);
        if (res == -1)
            ms.Level--;
        return res;
    }

    private static int EndCapture(State ms, int s, int p)
    {
        int l = CaptureToClose(ms);
        ms.CapLen[l] = s - ms.CapStart[l];
        int res = Match(ms, s, p);
        if (res == -1)
            ms.CapLen[l] = CapUnfinished;
        return res;
    }

    private static int CaptureToClose(State ms)
    {
        for (int level = ms.Level - 1; level >= 0; level--)
        {
            if (ms.CapLen[level] == CapUnfinished)
                return level;
        }
        throw Error("invalid pattern capture");
    }

    private static int MatchBalance(State ms, int s, int p)
    {
        if (p + 1 >= ms.Pat.Length)
            throw Error("malformed pattern (missing arguments to '%b')");
        if (s >= ms.Src.Length || ms.Src[s] != ms.Pat[p])
            return -1;
        char b = ms.Pat[p], e = ms.Pat[p + 1];
        int cont = 1;
        while (++s < ms.Src.Length)
        {
            char c = ms.Src[s];
            if (c == e)
            {
                if (--cont == 0)
                    return s + 1;
            }
            else if (c == b)
            {
                cont++;
            }
        }
        return -1;
    }

    private static int MatchCapture(State ms, int s, char l)
    {
        int i = CheckCapture(ms, l);
        int len = ms.CapLen[i];
        if (ms.Src.Length - s >= len && string.CompareOrdinal(ms.Src, ms.CapStart[i], ms.Src, s, len) == 0)
            return s + len;
        return -1;
    }

    private static int CheckCapture(State ms, char l)
    {
        int i = l - '1';
        if (i < 0 || i >= ms.Level || ms.CapLen[i] == CapUnfinished)
            throw Error($"invalid capture index %{i + 1}");
        return i;
    }

    private static DynValue Capture(State ms, int i, int s, int e)
    {
        if (i >= ms.Level)
        {
            if (i == 0)
                return DynValue.NewString(ms.Src[s..e]);
            throw Error($"invalid capture index %{i + 1}");
        }
        int l = ms.CapLen[i];
        if (l == CapUnfinished)
            throw Error("unfinished capture");
        if (l == CapPosition)
            return DynValue.NewNumber(ms.CapStart[i] + 1);
        return DynValue.NewString(ms.Src.Substring(ms.CapStart[i], l));
    }

    private static List<DynValue> Captures(State ms, int s, int e, bool wholeIfNone)
    {
        int n = ms.Level == 0 && wholeIfNone ? 1 : ms.Level;
        var list = new List<DynValue>(n);
        for (int i = 0; i < n; i++)
            list.Add(Capture(ms, i, s, e));
        return list;
    }

    // ---- the library functions ----

    private static int Init(int init, int len)
    {
        if (init < 0)
            init = len + init + 1;
        return init < 1 ? 1 : init;
    }

    /// <summary><c>string.find</c> (<paramref name="find"/>) or <c>string.match</c>.</summary>
    public static DynValue FindOrMatch(string s, string p, int init, bool plain, bool find)
    {
        init = Init(init, s.Length);
        if (init > s.Length + 1)
            return DynValue.Nil;

        if (find && (plain || p.IndexOfAny(Specials.ToCharArray()) < 0))
        {
            int at = s.IndexOf(p, init - 1, StringComparison.Ordinal);
            return at < 0 ? DynValue.Nil : DynValue.NewTuple(DynValue.NewNumber(at + 1), DynValue.NewNumber(at + p.Length));
        }

        bool anchor = p.Length > 0 && p[0] == '^';
        var ms = new State(s, p);
        int s1 = init - 1;
        do
        {
            ms.Reset();
            int e = Match(ms, s1, anchor ? 1 : 0);
            if (e != -1)
            {
                if (find)
                    return DynValue.NewTuple([DynValue.NewNumber(s1 + 1), DynValue.NewNumber(e), .. Captures(ms, -1, -1, wholeIfNone: false)]);
                return DynValue.NewTuple([.. Captures(ms, s1, e, wholeIfNone: true)]);
            }
        }
        while (s1++ < s.Length && !anchor);
        return DynValue.Nil;
    }

    /// <summary><c>string.gmatch</c>: an iterator. <c>^</c> is not special here.</summary>
    public static DynValue GMatch(string s, string p)
    {
        int pos = 0;
        var ms = new State(s, p);
        return DynValue.NewCallback((_, _) =>
        {
            for (int src = pos; src <= s.Length; src++)
            {
                ms.Reset();
                int e = Match(ms, src, 0);
                if (e != -1)
                {
                    pos = e == src ? e + 1 : e;
                    return DynValue.NewTuple([.. Captures(ms, src, e, wholeIfNone: true)]);
                }
            }
            pos = s.Length + 1;
            return DynValue.Nil;
        }, "gmatch_iterator");
    }

    /// <summary>
    /// <c>string.gsub</c>. The result is built piece by piece and refused (by
    /// <paramref name="tooLong"/>) as soon as it passes <paramref name="maxResult"/>.
    /// </summary>
    public static DynValue Gsub(string s, string p, DynValue repl, double maxN, int maxResult, Caller call, Func<Exception> tooLong)
    {
        if (repl.Type is not (DataType.String or DataType.Number or DataType.Table or DataType.Function or DataType.ClrFunction))
            throw Error("bad argument #3 to 'gsub' (string/function/table expected)");

        bool anchor = p.Length > 0 && p[0] == '^';
        int pStart = anchor ? 1 : 0;
        var ms = new State(s, p);
        var b = new StringBuilder();
        int src = 0;
        int n = 0;

        void Append(string piece)
        {
            if (b.Length + piece.Length > maxResult)
                throw tooLong();
            b.Append(piece);
        }

        while (n < maxN)
        {
            ms.Reset();
            int e = Match(ms, src, pStart);
            if (e != -1)
            {
                n++;
                AddValue(ms, src, e, repl, call, Append);
            }
            if (e != -1 && e > src)
                src = e;
            else if (src < s.Length)
                Append(s[src++].ToString());
            else
                break;
            if (anchor)
                break;
        }
        if (src < s.Length)
            Append(s[src..]);
        return DynValue.NewTuple(DynValue.NewString(b.ToString()), DynValue.NewNumber(n));
    }

    private static void AddValue(State ms, int s, int e, DynValue repl, Caller call, Action<string> append)
    {
        DynValue value;
        switch (repl.Type)
        {
            case DataType.String:
            case DataType.Number:
            {
                string r = repl.Type == DataType.String ? repl.String : repl.ToPrintString();
                var piece = new StringBuilder();
                for (int i = 0; i < r.Length; i++)
                {
                    char c = r[i];
                    if (c != '%')
                    {
                        piece.Append(c);
                        continue;
                    }
                    i++;
                    char d = i < r.Length ? r[i] : '\0';
                    if (d == '%')
                        piece.Append('%');
                    else if (d == '0')
                        piece.Append(ms.Src, s, e - s);
                    else if (char.IsAsciiDigit(d))
                        piece.Append(ToText(Capture(ms, d - '1', s, e)));
                    else
                        throw Error("invalid use of '%' in replacement string");
                    if (piece.Length > 4096)
                    {
                        append(piece.ToString());
                        piece.Clear();
                    }
                }
                append(piece.ToString());
                return;
            }
            case DataType.Table:
                value = Index(repl, Capture(ms, 0, s, e), call);
                break;
            default:
            {
                DynValue result = call(repl, [.. Captures(ms, s, e, wholeIfNone: true)]);
                value = result.Type == DataType.Tuple ? (result.Tuple.Length > 0 ? result.Tuple[0] : DynValue.Nil) : result;
                break;
            }
        }

        if (value.IsNil() || (value.Type == DataType.Boolean && !value.Boolean))
            append(ms.Src[s..e]); // keep the original text
        else if (value.Type is DataType.String or DataType.Number)
            append(ToText(value));
        else
            throw Error($"invalid replacement value (a {value.Type.ToLuaTypeString()})");
    }

    /// <summary><c>t[k]</c> with <c>__index</c>, as Lua's gsub reads a table replacement.</summary>
    private static DynValue Index(DynValue t, DynValue key, Caller call)
    {
        for (int loop = 0; loop < 100; loop++)
        {
            if (t.Type != DataType.Table)
                throw Error($"attempt to index a {t.Type.ToLuaTypeString()} value");
            DynValue v = t.Table.Get(key);
            if (!v.IsNil())
                return v;
            DynValue h = t.Table.MetaTable?.Get("__index") ?? DynValue.Nil;
            if (h.IsNil())
                return DynValue.Nil;
            if (h.Type is DataType.Function or DataType.ClrFunction)
            {
                DynValue r = call(h, [t, key]);
                return r.Type == DataType.Tuple ? (r.Tuple.Length > 0 ? r.Tuple[0] : DynValue.Nil) : r;
            }
            t = h;
        }
        throw Error("'__index' chain too long; possible loop");
    }

    private static string ToText(DynValue v) => v.Type == DataType.String ? v.String : v.ToPrintString();
}
