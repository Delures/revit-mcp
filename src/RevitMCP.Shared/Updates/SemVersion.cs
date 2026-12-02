using System;
using System.Globalization;

namespace RevitMCP.Shared.Updates
{
    /// <summary>
    /// Semantic version (SemVer 2.0) parser and comparator.
    /// Compatible with both netstandard2.0 and net48.
    /// </summary>
    public sealed class SemVersion : IComparable<SemVersion>, IEquatable<SemVersion>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string? PreRelease { get; }

        public SemVersion(int major, int minor, int patch, string? preRelease = null)
        {
            if (major < 0) throw new ArgumentOutOfRangeException(nameof(major));
            if (minor < 0) throw new ArgumentOutOfRangeException(nameof(minor));
            if (patch < 0) throw new ArgumentOutOfRangeException(nameof(patch));

            Major = major;
            Minor = minor;
            Patch = patch;
            PreRelease = string.IsNullOrWhiteSpace(preRelease) ? null : preRelease!.Trim();
        }

        public static bool TryParse(string? input, out SemVersion? version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string s = input!.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(1);
            }

            if (s.Length == 0)
                return false;

            // Strip build metadata (+...)
            int plusIndex = s.IndexOf('+');
            if (plusIndex >= 0)
            {
                s = s.Substring(0, plusIndex);
            }

            string? preRelease = null;
            int dashIndex = s.IndexOf('-');
            if (dashIndex >= 0)
            {
                preRelease = s.Substring(dashIndex + 1);
                s = s.Substring(0, dashIndex);
                if (string.IsNullOrWhiteSpace(preRelease))
                    return false;

                var preParts = preRelease.Split('.');
                foreach (var part in preParts)
                {
                    if (string.IsNullOrEmpty(part))
                        return false;
                    for (int i = 0; i < part.Length; i++)
                    {
                        char c = part[i];
                        bool valid = (c >= '0' && c <= '9') ||
                                     (c >= 'a' && c <= 'z') ||
                                     (c >= 'A' && c <= 'Z') ||
                                     c == '-';
                        if (!valid)
                            return false;
                    }
                }
            }

            var coreParts = s.Split('.');
            if (coreParts.Length < 2 || coreParts.Length > 3)
                return false;

            if (!TryParseNonNegativeInt(coreParts[0], out int major) ||
                !TryParseNonNegativeInt(coreParts[1], out int minor))
            {
                return false;
            }

            int patch = 0;
            if (coreParts.Length == 3 && !TryParseNonNegativeInt(coreParts[2], out patch))
            {
                return false;
            }

            version = new SemVersion(major, minor, patch, preRelease);
            return true;
        }

        private static bool TryParseNonNegativeInt(string part, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(part))
                return false;
            for (int i = 0; i < part.Length; i++)
            {
                if (part[i] < '0' || part[i] > '9')
                    return false;
            }
            return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 0;
        }

        public int CompareTo(SemVersion? other)
        {
            if (other is null) return 1;

            int cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;

            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;

            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;

            bool thisHasPre = PreRelease != null;
            bool otherHasPre = other.PreRelease != null;

            if (!thisHasPre && !otherHasPre) return 0;
            if (!thisHasPre) return 1;  // stable > prerelease
            if (!otherHasPre) return -1;

            var aParts = PreRelease!.Split('.');
            var bParts = other.PreRelease!.Split('.');
            int count = Math.Min(aParts.Length, bParts.Length);

            for (int i = 0; i < count; i++)
            {
                string a = aParts[i];
                string b = bParts[i];

                bool aNum = TryParseNonNegativeInt(a, out int aVal);
                bool bNum = TryParseNonNegativeInt(b, out int bVal);

                if (aNum && bNum)
                {
                    cmp = aVal.CompareTo(bVal);
                    if (cmp != 0) return cmp;
                }
                else if (aNum != bNum)
                {
                    // Numeric identifiers always have lower precedence than non-numeric
                    return aNum ? -1 : 1;
                }
                else
                {
                    cmp = string.CompareOrdinal(a, b);
                    if (cmp != 0) return cmp;
                }
            }

            return aParts.Length.CompareTo(bParts.Length);
        }

        public bool Equals(SemVersion? other)
        {
            if (other is null) return false;
            return CompareTo(other) == 0;
        }

        public override bool Equals(object? obj) => Equals(obj as SemVersion);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Major;
                hash = (hash * 397) ^ Minor;
                hash = (hash * 397) ^ Patch;
                hash = (hash * 397) ^ (PreRelease != null ? StringComparer.Ordinal.GetHashCode(PreRelease) : 0);
                return hash;
            }
        }

        public override string ToString() =>
            PreRelease != null
                ? $"{Major}.{Minor}.{Patch}-{PreRelease}"
                : $"{Major}.{Minor}.{Patch}";

        public static bool operator <(SemVersion? left, SemVersion? right)
        {
            if (left is null) return right is not null;
            return left.CompareTo(right) < 0;
        }

        public static bool operator >(SemVersion? left, SemVersion? right)
        {
            if (left is null) return false;
            return left.CompareTo(right) > 0;
        }

        public static bool operator <=(SemVersion? left, SemVersion? right) =>
            left is null || left.CompareTo(right) <= 0;

        public static bool operator >=(SemVersion? left, SemVersion? right) =>
            left is null ? right is null : left.CompareTo(right) >= 0;

        public static bool operator ==(SemVersion? left, SemVersion? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null) return false;
            return left.Equals(right);
        }

        public static bool operator !=(SemVersion? left, SemVersion? right) => !(left == right);
    }
}
