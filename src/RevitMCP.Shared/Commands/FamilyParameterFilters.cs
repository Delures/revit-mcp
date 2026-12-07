using System;
using System.Collections.Generic;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Include/exclude filters for the 'copy' action. Names are compared case-insensitively and
    /// support the * (any sequence) and ? (any single character) wildcards, so whole groups such
    /// as "ADSK_*" can be excluded in one entry.
    /// </summary>
    public static class FamilyParameterFilters
    {
        public static bool ShouldCopy(string? name, IReadOnlyList<string>? include, IReadOnlyList<string>? exclude)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            if (include != null && include.Count > 0 && !AnyMatch(include, name!))
            {
                return false;
            }

            if (exclude != null && exclude.Count > 0 && AnyMatch(exclude, name!))
            {
                return false;
            }

            return true;
        }

        private static bool AnyMatch(IReadOnlyList<string> patterns, string name)
        {
            for (int i = 0; i < patterns.Count; i++)
            {
                if (IsMatch(patterns[i], name)) return true;
            }

            return false;
        }

        /// <summary>Case-insensitive wildcard match; '*' and '?' behave like globs.</summary>
        public static bool IsMatch(string? pattern, string? text)
        {
            if (pattern == null) return false;
            if (text == null) return false;
            if (pattern.Length == 0) return text.Length == 0;

            int p = 0;
            int t = 0;
            int star = -1;
            int mark = 0;

            while (t < text.Length)
            {
                if (p < pattern.Length &&
                    (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
                {
                    p++;
                    t++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    star = p;
                    mark = t;
                    p++;
                }
                else if (star >= 0)
                {
                    p = star + 1;
                    t = ++mark;
                }
                else
                {
                    return false;
                }
            }

            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }
    }
}
