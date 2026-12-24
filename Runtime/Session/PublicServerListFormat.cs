using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    /// <summary>The text of <c>servers.txt</c>: one address per line, # starts a comment.</summary>
    internal static class PublicServerListFormat
    {
        public const int MaxServers = 16;

        internal static JoinTarget[] Parse(string text)
        {
            var found = new List<JoinTarget>();
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim().TrimStart('\uFEFF');
                if (line.Length == 0 || line[0] == '#' || line.IndexOf(' ') >= 0) continue;
                if (!JoinPreferences.TryParseUniversal(line, "7777", "", out JoinTarget target)) continue;
                found.Add(target);
                if (found.Count == MaxServers) break;
            }
            return found.ToArray();
        }
    }
}
