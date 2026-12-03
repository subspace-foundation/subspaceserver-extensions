namespace OpenSubSpace.Lua;

/// <summary>
/// The pattern guards (spec page <c>lua-sandbox</c>, "Pattern guards"): a bound on the
/// matcher's worst case, computed from the pattern without running it.
/// </summary>
public static class PatternGuard
{
    /// <summary>
    /// <c>n ^ (u + a) × 2 ^ o</c>: <c>n</c> the subject length (at least 1), <c>u</c> the
    /// unbounded quantifiers (<c>*</c>, <c>+</c>, <c>-</c>), <c>o</c> the optional items
    /// (<c>?</c>), <c>a</c> 0 for an anchored pattern and 1 otherwise.
    /// </summary>
    /// <param name="canAnchor">False for <c>string.gmatch</c>, where <c>^</c> never anchors.</param>
    public static double Cost(string pattern, int subjectLength, bool canAnchor)
    {
        int i = 0;
        int a = 1;
        if (canAnchor && pattern.Length > 0 && pattern[0] == '^')
        {
            a = 0;
            i = 1;
        }

        int u = 0, o = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];
            int end;
            if (c == '%')
            {
                if (i + 1 >= pattern.Length)
                    break;
                char k = pattern[i + 1];
                if (k == 'b')
                {
                    i = Math.Min(pattern.Length, i + 4); // %bxy: not quantifiable
                    continue;
                }
                if (k == 'f')
                {
                    i = i + 2 < pattern.Length && pattern[i + 2] == '[' ? SetEnd(pattern, i + 2) : i + 2;
                    continue;
                }
                end = i + 2;
            }
            else if (c == '[')
            {
                end = SetEnd(pattern, i);
            }
            else if (c == '$' && i == pattern.Length - 1)
            {
                break;
            }
            else
            {
                end = i + 1;
            }

            if (end < pattern.Length && pattern[end] is '*' or '+' or '-')
            {
                u++;
                i = end + 1;
            }
            else if (end < pattern.Length && pattern[end] == '?')
            {
                o++;
                i = end + 1;
            }
            else
            {
                i = end;
            }
        }

        double n = Math.Max(1, subjectLength);
        return Math.Pow(n, u + a) * Math.Pow(2, o);
    }

    /// <summary>The index just past the <c>[...]</c> set starting at <paramref name="start"/>.</summary>
    private static int SetEnd(string p, int start)
    {
        int i = start + 1;
        if (i < p.Length && p[i] == '^')
            i++;
        if (i < p.Length && p[i] == ']')
            i++; // a leading ] is a literal
        while (i < p.Length && p[i] != ']')
        {
            if (p[i] == '%')
                i++;
            i++;
        }
        return Math.Min(p.Length, i + 1);
    }

    /// <summary>The guard's verdict, or <c>null</c> when the pattern may run.</summary>
    public static string? Check(string pattern, string subject, bool canAnchor, SandboxLimits limits)
    {
        if (pattern.Length > limits.PatternBytes)
            return $"pattern too long ({pattern.Length} bytes, at most {limits.PatternBytes})";
        if (subject.Length > limits.SubjectBytes)
            return $"subject too long for a pattern ({subject.Length} bytes, at most {limits.SubjectBytes})";
        if (Cost(pattern, subject.Length, canAnchor) > limits.PatternCost)
            return "pattern too costly for this subject";
        return null;
    }
}
