using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    internal enum KnownServerResult { New, Match, Changed, NotTracked }

    // Server keys this player has already joined, one "target<TAB>64 hex" line each. Every call reads the
    // file again, so a second game copy or a slot change cannot work with an outdated list.
    internal sealed class KnownServerStore
    {
        internal const string FileName = "known_servers.txt";
        private readonly string _path;

        internal KnownServerStore(string path) => _path = path;

        // Null for this computer: there is nobody in between, and local worlds change keys freely.
        internal static string TargetFor(JoinTarget target)
        {
            if (target == null) return null;
            string address = target.Address.ToLowerInvariant();
            if (target.Transport == JoinTransport.Steam) return "relay:" + address + ":" + target.Port;
            return LanHostList.IsLoopback(address) ? null : "udp:" + address + ":" + target.Port;
        }

        internal KnownServerResult Check(string target, byte[] key)
        {
            if (target == null) return KnownServerResult.NotTracked;
            if (!Read().TryGetValue(target, out string known)) return KnownServerResult.New;
            return known == Hex(key) ? KnownServerResult.Match : KnownServerResult.Changed;
        }

        internal void Trust(string target, byte[] key)
        {
            if (target == null) return;
            var known = Read();
            known[target] = Hex(key);
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            byte[] text = Encoding.UTF8.GetBytes(string.Concat(known.Select(k => k.Key + "\t" + k.Value + "\n")));
            AtomicSaveFile.Write(_path, stream => stream.Write(text, 0, text.Length));
        }

        private Dictionary<string, string> Read()
        {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!File.Exists(_path)) return known;
            foreach (string line in File.ReadAllLines(_path))
            {
                string[] parts = line.Split('\t');
                if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length == 64 && parts[1].All(Uri.IsHexDigit))
                    known[parts[0]] = parts[1].ToLowerInvariant();
            }
            return known;
        }

        private static string Hex(byte[] key) => string.Concat(key.Select(b => b.ToString("x2")));
    }
}
