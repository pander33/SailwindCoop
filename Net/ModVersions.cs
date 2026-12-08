using System;
using System.Collections.Generic;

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

        /// <summary>A version as it goes on the wire: trimmed, and empty when it is too long to be one.</summary>
        public static string Clean(string version)
        {
            version = (version ?? "").Trim();
            return version.Length > MaxLength ? "" : version;
        }

        /// <summary>True when <paramref name="theirs"/> is a later version than <paramref name="mine"/>.
        /// A text that is not a plain dotted number is never newer and never older.</summary>
        public static bool IsNewer(string theirs, string mine)
        {
            return TryParse(theirs, out Version a) && TryParse(mine, out Version b) && a > b;
        }

        /// <summary>System.Version orders a missing part below zero: "0.4" would be older than "0.4.0".</summary>
        private static bool TryParse(string text, out Version version)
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
            if (string.IsNullOrWhiteSpace(text)) return false;

            string s = text.Trim();
            int i = 0;
            if (s.Length >= 2 && (s[0] == 'v' || s[0] == 'V') && IsAsciiDigit(s[1]))
                i = 1;

            if (!TryReadNonNegativeInt(s, ref i, out major)) return false;
            if (i >= s.Length || s[i] != '.') return false;
            i++;
            if (!TryReadNonNegativeInt(s, ref i, out minor)) return false;

            while (i < s.Length && s[i] == '.')
            {
                i++;
                if (i >= s.Length) return false;
                if (IsAsciiDigit(s[i]))
                {
                    if (!TryReadNonNegativeInt(s, ref i, out _)) return false;
                    continue;
                }
                if (IsAsciiLetter(s[i])) return true;
                return false;
            }

            if (i == s.Length) return true;
            char next = s[i];
            return next == '-' || next == '_' || next == '+' || next == ' ' || IsAsciiLetter(next);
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

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    }
}
