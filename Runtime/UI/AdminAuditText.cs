using System;
using System.Collections.Generic;
using System.Text;

namespace SailwindCoop.Runtime
{
    // Keep every character of the server's bounded redacted summary accessible in the
    // native parchment. The page caption reserves one line for LIVE/LAB and role.
    internal static class AdminAuditText
    {
        internal const int Width = 48, LinesPerPage = 6;

        internal static string Clean(string text) => Plain(text).Replace("<", "").Replace(">", "");

        internal static string Plain(string text)
        {
            var clean = new StringBuilder();
            foreach (char c in text ?? "")
            {
                if (c == '\n') clean.Append(c);
                else if (c == '\t') clean.Append(' ');
                else if (!char.IsControl(c)) clean.Append(c);
            }
            return clean.ToString();
        }

        internal static string[] Pages(string cleaned)
        {
            var lines = new List<string>();
            foreach (string line in (cleaned ?? "").Split('\n'))
            {
                int start = 0;
                while (start + Width < line.Length)
                {
                    int count = Width;
                    if (char.IsHighSurrogate(line[start + count - 1]) && char.IsLowSurrogate(line[start + count])) count--;
                    lines.Add(line.Substring(start, count));
                    start += count;
                }
                lines.Add(line.Substring(start));
            }
            var pages = new List<string>();
            for (int i = 0; i < lines.Count; i += LinesPerPage)
                pages.Add(string.Join("\n", lines.GetRange(i, Math.Min(LinesPerPage, lines.Count - i))));
            return pages.ToArray();
        }
    }
}
