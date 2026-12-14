using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Compares the mod versions of the session's members, so a player with an older build learns
    /// that a newer one exists. Nothing is asked from the internet: the versions come from the
    /// handshake and travel in the roster.
    /// </summary>
    public static class ModVersions
    {
        /// <summary>Longest version text carried in the roster.</summary>
        public const int MaxLength = 32;

        /// <summary>A version as it goes on the wire: trimmed, and empty when it is too long or contains control/format chars.</summary>
        public static string Clean(string version)
        {
            if (ContainsControlOrFormat(version)) return "";
            version = (version ?? "").Trim();
            return version.Length > MaxLength ? "" : version;
        }

        /// <summary>Strips control and Unicode format characters from an untrusted wire token and caps its length.</summary>
        public static string SanitizeWireToken(string value, int maxLength = MaxLength)
        {
            if (string.IsNullOrWhiteSpace(value) || maxLength <= 0) return "";
            var sb = new StringBuilder(Math.Min(value.Length, maxLength));
            bool prevSpace = false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && !prevSpace)
                    {
                        if (sb.Length >= maxLength) break;
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                    continue;
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                    if (sb.Length + 2 > maxLength) break;
                    sb.Append(c);
                    sb.Append(value[++i]);
                    prevSpace = false;
                    continue;
                }
                if (char.IsLowSurrogate(c)) continue;
                if (sb.Length >= maxLength) break;
                sb.Append(c);
                prevSpace = false;
            }
            while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
            return sb.ToString();
        }

        /// <summary>True when <paramref name="theirs"/> is a later version than <paramref name="mine"/>.
        /// A text that is not a plain dotted number is never newer and never older.</summary>
        public static bool IsNewer(string theirs, string mine)
        {
            return TryParse(theirs, out Version a) && TryParse(mine, out Version b) && a > b;
        }

        /// <summary>System.Version orders a missing part below zero: "0.4" would be older than "0.4.0".</summary>
        internal static bool TryParse(string text, out Version version)
        {
            if (!Version.TryParse((text ?? "").Trim(), out version)) return false;
            version = new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
            return true;
        }

        /// <summary>Index of the latest version in <paramref name="others"/> that is later than
        /// <paramref name="mine"/> (the first one among equals), or -1.</summary>
        public static int NewestAbove(string mine, IList<string> others)
        {
            int best = -1;
            if (others == null) return best;
            for (int i = 0; i < others.Count; i++)
                if (IsNewer(others[i], best < 0 ? mine : others[best])) best = i;
            return best;
        }

        /// <summary>Why builds with different protocol numbers cannot play together, addressed to the
        /// joining player: which side has to update. Sent by the host as the reject detail.</summary>
        public static string ProtocolMismatch(int hostProtocol, int clientProtocol, string hostModVersion)
        {
            string host = string.IsNullOrEmpty(hostModVersion) ? "" : " " + hostModVersion;
            string numbers = " (protocol " + clientProtocol + ", host " + hostProtocol + ")";
            return clientProtocol < hostProtocol
                ? "your mod is older than the host's" + host + numbers + ". Update the mod to join"
                : "the host's mod" + host + " is older than yours" + numbers + ". The host has to update the mod";
        }

        public static string Notice(string holder, string theirs, string mine)
        {
            return (string.IsNullOrEmpty(holder) ? "A crewmate" : holder) + " plays with a later mod version, " +
                   theirs + " (you have " + mine + "). You can still play together.";
        }

        /// <summary>
        /// True when <paramref name="hostBuild"/> and <paramref name="guestBuild"/> belong to the same
        /// Sailwind <c>Major.Minor</c> release line (for example <c>1.0</c>, <c>1.0.1</c>, <c>1.0-beta</c>),
        /// or when <paramref name="hostBuild"/> is unset. Hotfix patches share one release line while
        /// save format (<c>SaveLoadManager.gameVersion</c>), mod lists and <c>JoinWorldManifest</c>
        /// verify actual world and item compatibility before loading.
        /// </summary>
        public static bool SameGameFamily(string hostBuild, string guestBuild)
        {
            if (ContainsControlOrFormat(hostBuild) || ContainsControlOrFormat(guestBuild)) return false;
            if (string.IsNullOrWhiteSpace(hostBuild)) return true;
            if (string.IsNullOrWhiteSpace(guestBuild)) return false;

            string hostTrimmed = hostBuild.Trim();
            string guestTrimmed = guestBuild.Trim();
            if (string.Equals(hostTrimmed, guestTrimmed, StringComparison.Ordinal)) return true;

            return TryParseGameFamily(hostTrimmed, out int hostMajor, out int hostMinor) &&
                   TryParseGameFamily(guestTrimmed, out int guestMajor, out int guestMinor) &&
                   hostMajor == guestMajor &&
                   hostMinor == guestMinor;
        }

        public static bool TryParseGameFamily(string text, out int major, out int minor)
        {
            major = 0;
            minor = 0;
            if (string.IsNullOrWhiteSpace(text) || ContainsControlOrFormat(text)) return false;

            string s = text.Trim();
            int i = 0;
            if (s.Length >= 2 && (s[0] == 'v' || s[0] == 'V') && IsAsciiDigit(s[1]))
                i = 1;

            if (!TryReadNonNegativeInt(s, ref i, out major)) return false;
            if (i >= s.Length || s[i] != '.') return false;
            i++;
            if (!TryReadNonNegativeInt(s, ref i, out minor)) return false;

            int extraNumericSegments = 0;
            while (i < s.Length && s[i] == '.')
            {
                i++;
                if (i >= s.Length) return false;
                if (IsAsciiDigit(s[i]))
                {
                    if (++extraNumericSegments > 2 || !TrySkipAsciiDigits(s, ref i, 18)) return false;
                    continue;
                }
                if (IsAsciiLetter(s[i])) return IsValidVersionSuffix(s, i);
                return false;
            }

            if (i == s.Length) return true;
            char next = s[i];
            if (IsAsciiLetter(next)) return IsValidVersionSuffix(s, i);
            if (next == '-' || next == '_' || next == '+' || next == ' ')
            {
                i++;
                if (i >= s.Length || (!IsAsciiLetter(s[i]) && !IsAsciiDigit(s[i]))) return false;
                return IsValidVersionSuffix(s, i);
            }
            return false;
        }

        private static bool TryReadNonNegativeInt(string s, ref int index, out int value)
        {
            value = 0;
            int start = index;
            long acc = 0;
            while (index < s.Length && IsAsciiDigit(s[index]))
            {
                acc = acc * 10 + (s[index] - '0');
                if (acc > int.MaxValue) return false;
                index++;
            }
            if (index == start) return false;
            value = (int)acc;
            return true;
        }

        private static bool TrySkipAsciiDigits(string s, ref int index, int maxDigits)
        {
            int count = 0;
            while (index < s.Length && IsAsciiDigit(s[index]))
            {
                count++;
                if (count > maxDigits) return false;
                index++;
            }
            return count > 0;
        }

        private static bool IsValidVersionSuffix(string s, int start)
        {
            if (start >= s.Length) return false;
            bool prevSep = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '.' || IsSuffixSeparator(c))
                {
                    if (prevSep) return false;
                    prevSep = true;
                    continue;
                }
                if (IsAsciiLetter(c) || IsAsciiDigit(c))
                {
                    prevSep = false;
                    continue;
                }
                return false;
            }
            return !prevSep;
        }

        private static bool IsSuffixSeparator(char c) => c == '-' || c == '_' || c == '+' || c == ' ';

        private static bool ContainsControlOrFormat(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
                if (char.IsControl(c) ||
                    cat == UnicodeCategory.Format ||
                    cat == UnicodeCategory.LineSeparator ||
                    cat == UnicodeCategory.ParagraphSeparator)
                    return true;
            }
            return false;
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    }
}
