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

        /// <summary>True when <paramref name="version"/> is a strict 3-part <c>Major.Minor.Patch</c> release version.</summary>
        public static bool IsPlainReleaseVersion(string version)
        {
            if (string.IsNullOrEmpty(version) || version.Length > MaxLength || ContainsControlOrFormat(version))
                return false;
            int i = 0;
            if (!TryReadNonNegativeInt(version, ref i, out _)) return false;
            if (i >= version.Length || version[i] != '.') return false;
            i++;
            if (!TryReadNonNegativeInt(version, ref i, out _)) return false;
            if (i >= version.Length || version[i] != '.') return false;
            i++;
            if (!TryReadNonNegativeInt(version, ref i, out _)) return false;
            return i == version.Length;
        }

        internal static string SuggestedRelease(string server, string local)
        {
            if (!IsPlainReleaseVersion(server) || string.Equals(server, local, StringComparison.Ordinal)) return "";
            // Release tags use canonical SemVer components (see Tools/ReleaseVersion.ps1).
            // A padded copy of the running version must not offer a switch to a nonexistent tag.
            for (int i = 0; i + 1 < server.Length; i++)
                if ((i == 0 || server[i - 1] == '.') && server[i] == '0' && IsAsciiDigit(server[i + 1])) return "";
            return server;
        }

        internal static string SuggestedAdvertisedRelease(string advertised, string local)
        {
            string clean = Clean(advertised);
            if (clean.Length > 1 && (clean[0] == 'v' || clean[0] == 'V'))
                clean = clean.Substring(1);
            return SuggestedRelease(clean, local);
        }

        /// <summary>Formats the Dedicated / Embedded protocol mismatch detail, including the server's
        /// SailwindCoop version when known so clients can switch to the exact matching release.</summary>
        public static string DedicatedProtocolMismatch(int serverProtocol, int clientProtocol, string serverModVersion)
        {
            string clean = Clean(serverModVersion);
            if (clean.Length > 1 && (clean[0] == 'v' || clean[0] == 'V'))
                clean = clean.Substring(1);
            if (IsPlainReleaseVersion(clean))
            {
                return "Dedicated protocol mismatch: server v" + clean +
                       " (protocol " + serverProtocol + "), client protocol " + clientProtocol + ".";
            }
            return "Dedicated protocol mismatch: server " + serverProtocol + ", client " + clientProtocol + ".";
        }

        /// <summary>Extracts a validated 3-part <c>Major.Minor.Patch</c> server version from a
        /// <see cref="RejectReason.ProtocolMismatch"/> detail string.</summary>
        public static bool TryParseServerVersionFromMismatch(
            string detail, out string serverVersion, out int serverProtocol, out int clientProtocol)
        {
            serverVersion = "";
            serverProtocol = 0;
            clientProtocol = 0;
            if (string.IsNullOrWhiteSpace(detail)) return false;

            // Format 1: "Dedicated protocol mismatch: server v0.20.1 (protocol 153), client protocol 152."
            const string dedicatedMarker = "server v";
            int idx = detail.IndexOf(dedicatedMarker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int start = idx + dedicatedMarker.Length;
                int end = start;
                while (end < detail.Length && (IsAsciiDigit(detail[end]) || detail[end] == '.'))
                    end++;
                string candidate = detail.Substring(start, end - start);
                if (IsPlainReleaseVersion(candidate) && IsVersionTokenBoundary(detail, end))
                {
                    serverVersion = candidate;
                    TryExtractTaggedInt(detail, "(protocol ", out serverProtocol);
                    TryExtractTaggedInt(detail, "client protocol ", out clientProtocol);
                    return true;
                }
            }

            // Format 2 (legacy host): "... host's 0.20.1 (protocol 151, host 152) ..." or "the host's mod 0.20.1 is older..."
            string[] legacyMarkers = { "the host's mod ", "the host's " };
            for (int m = 0; m < legacyMarkers.Length; m++)
            {
                int lidx = detail.IndexOf(legacyMarkers[m], StringComparison.OrdinalIgnoreCase);
                if (lidx < 0) continue;
                int start = lidx + legacyMarkers[m].Length;
                if (start < detail.Length && (detail[start] == 'v' || detail[start] == 'V'))
                    start++;
                int end = start;
                while (end < detail.Length && (IsAsciiDigit(detail[end]) || detail[end] == '.'))
                    end++;
                string candidate = detail.Substring(start, end - start);
                if (IsPlainReleaseVersion(candidate) && IsVersionTokenBoundary(detail, end))
                {
                    serverVersion = candidate;
                    TryExtractTaggedInt(detail, "host ", out serverProtocol);
                    TryExtractTaggedInt(detail, "(protocol ", out clientProtocol);
                    return true;
                }
            }

            return false;
        }

        private static bool IsVersionTokenBoundary(string text, int end)
        {
            if (end >= text.Length) return true;
            char c = text[end];
            return c == ' ' || c == ')' || c == ',' || c == ';';
        }

        private static bool TryExtractTaggedInt(string text, string tag, out int value)
        {
            value = 0;
            int idx = text.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            int pos = idx + tag.Length;
            return TryReadNonNegativeInt(text, ref pos, out value);
        }

        public static string Notice(string holder, string theirs, string mine)
        {
            return (string.IsNullOrEmpty(holder) ? "A crewmate" : holder) + " plays with a later mod version, " +
                   theirs + " (you have " + mine + "). You can still play together.";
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
