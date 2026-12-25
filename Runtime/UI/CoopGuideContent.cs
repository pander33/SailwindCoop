using System;
using System.Collections.Generic;
using System.Text;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Single source of truth for the built-in Co-op Guide text (both the 3D scroll and Escape -> Co-op -> Help).
    /// Pure C# with no Unity references so RuntimeSmoke can verify every page and notice directly.
    /// </summary>
    internal static class CoopGuideContent
    {
        internal const string Title = "Co-op Guide";
        internal const string SiteUrl = "https://sailwind-mp.online/";
        internal const string GuideUrl = "https://sailwind-mp.online/guide";
        internal const string Footer = "RMB: roll up  |  Middle-click: full guide";

        // Kept compact (<= 2 short lines) for the responsive Co-op notification boxes.
        internal const string BeltNoticeText = "Co-op Guide is on your belt.\nTake it in your hand to read it.";
        internal const string FullBeltNoticeText = "Belt full: free a slot and rejoin\nfor the Guide, or Escape -> Co-op -> Help.";

        internal const float BeltNoticeSeconds = 30f;
        internal const float FullBeltNoticeSeconds = 12f;

        internal readonly struct GuideKeys
        {
            public readonly string Voice;
            public readonly string Emote;
            public readonly string Give;

            public GuideKeys(string voice, string emote, string give)
            {
                Voice = FormatOrUnset(voice);
                Emote = FormatOrUnset(emote);
                Give = FormatOrUnset(give);
            }
        }

        internal sealed class GuidePage
        {
            public int Number { get; }
            public int Total { get; }
            public string Heading { get; }
            public string[] Lines { get; }
            public string Footer { get; }

            public GuidePage(int number, int total, string heading, string[] lines, string footer)
            {
                Number = number;
                Total = total;
                Heading = heading ?? "";
                Lines = lines ?? Array.Empty<string>();
                Footer = footer ?? "";
            }

            public string FormatForMenu()
            {
                var sb = new StringBuilder(256);
                sb.Append(Heading);
                for (int i = 0; i < Lines.Length; i++)
                {
                    if (Lines[i] == null) continue;
                    sb.Append('\n');
                    sb.Append(Lines[i]);
                }
                return sb.ToString();
            }
        }

        internal static string FormatOrUnset(string formattedKey)
        {
            if (string.IsNullOrWhiteSpace(formattedKey) ||
                string.Equals(formattedKey.Trim(), "None", StringComparison.OrdinalIgnoreCase))
                return "not set (Escape -> Co-op -> Settings)";
            return formattedKey.Trim();
        }

        internal static GuidePage[] BuildPages(GuideKeys keys)
        {
            const int total = 5;
            return new[]
            {
                new GuidePage(1, total, "Start here", new[]
                {
                    "Escape -> Co-op: teams, settings, help",
                    "",
                    "Voice talk: " + keys.Voice,
                    "Gestures: " + keys.Emote,
                    "Offer / take money: " + keys.Give,
                    "",
                    "Your character and progress are saved on the server.",
                }, Footer),
                new GuidePage(2, total, "Crew and money", new[]
                {
                    "Open Escape -> Co-op -> Teams to create or join a team.",
                    "",
                    "Joining another team cancels your solo missions and removes their cargo.",
                    "",
                    "Personal wallets: each sailor pays and hands coins over in person (" + keys.Give + ").",
                    "Shared treasury: team funds are shared.",
                }, Footer),
                new GuidePage(3, total, "Missions and cargo", new[]
                {
                    "A team shares one mission journal.",
                    "",
                    "Bought items and cargo are shared in the world so crewmates can carry and use them.",
                    "",
                    "Shared treasury: mission payouts go to the team treasury.",
                    "Personal wallets: online teammates share the mission payout.",
                }, Footer),
                new GuidePage(4, total, "Sleep and time", new[]
                {
                    "World time skips only when every eligible online player lies down to sleep.",
                    "",
                    "If you sleep alone while others are awake, you still rest normally, but world time keeps moving at regular speed.",
                }, Footer),
                new GuidePage(5, total, "If something goes wrong", new[]
                {
                    "Fell overboard or separated from your boat? Use Escape -> Co-op -> Teleport to boat.",
                    "",
                    "Lost connection? Reconnect from the Co-op menu. Your progress stays saved on the server.",
                    "",
                    "Site: " + SiteUrl,
                    "Full guide: " + GuideUrl,
                }, Footer),
            };
        }

        internal static string WrapLines(string[] lines, int maxCharsPerLine)
        {
            if (lines == null || lines.Length == 0) return "";
            if (maxCharsPerLine < 10) maxCharsPerLine = 10;
            var result = new List<string>(lines.Length * 2);
            for (int i = 0; i < lines.Length; i++)
            {
                string paragraph = lines[i] ?? "";
                if (paragraph.Length == 0)
                {
                    result.Add("");
                    continue;
                }
                WrapParagraph(paragraph, maxCharsPerLine, result);
            }
            return string.Join("\n", result.ToArray());
        }

        private static void WrapParagraph(string text, int width, List<string> output)
        {
            string[] words = text.Split(' ');
            var line = new StringBuilder(width);
            for (int i = 0; i < words.Length; i++)
            {
                string word = words[i];
                if (word.Length == 0) continue;
                if (line.Length == 0)
                {
                    AppendWordOrSplit(word, width, line, output);
                }
                else if (line.Length + 1 + word.Length <= width)
                {
                    line.Append(' ').Append(word);
                }
                else
                {
                    output.Add(line.ToString());
                    line.Length = 0;
                    AppendWordOrSplit(word, width, line, output);
                }
            }
            if (line.Length > 0) output.Add(line.ToString());
        }

        private static void AppendWordOrSplit(string word, int width, StringBuilder line, List<string> output)
        {
            int pos = 0;
            while (word.Length - pos > width)
            {
                output.Add(word.Substring(pos, width));
                pos += width;
            }
            line.Append(word, pos, word.Length - pos);
        }
    }
}
