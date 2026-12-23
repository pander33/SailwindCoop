using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class Routed143WireGoldens
    {
        private static readonly HashSet<string> Excluded = new HashSet<string>(StringComparer.Ordinal)
        {
            // Classic handshake, save import and roster; the Dedicated replacements
            // are HelloExt, Template/JoinBootstrap, CrewRoster and WorldAdmin pause.
            "Hello", "HelloAck", "SaveSnapshotBegin", "SaveSnapshotChunk", "SaveSnapshotEnd",
            "ClientWorldLoaded", "SessionRoster", "PauseRequest",
            // Reserved slot and retired/unrouted standalone frames (MissionJournal
            // still appears inside PostalBoard, which has a fixture).
            "InteractRequest", "CargoResult", "MissionJournal", "RodState",
        };

        internal static void Run(List<string> failures)
        {
            var routes = new Dictionary<string, KeyValuePair<byte, string>>(StringComparer.Ordinal);
            using (var matrix = Open("RoutingMatrix.csv"))
            {
                matrix.ReadLine();
                for (string line; (line = matrix.ReadLine()) != null;)
                {
                    string[] fields = line.Split(',');
                    if (!Excluded.Contains(fields[1]))
                        routes.Add(fields[1], new KeyValuePair<byte, string>(byte.Parse(fields[0]), fields[2]));
                }
            }

            // Captured at 21181f6c from ProtocolSmoke's synthetic messages; use a filled
            // fixture where available, otherwise pin the minimal encoding. This corpus
            // complements the hand-written handshake/admin bytes and typed round-trips.
            using var goldens = Open("Routed143WireGoldens.csv");
            goldens.ReadLine();
            for (string line; (line = goldens.ReadLine()) != null;)
            {
                string[] fields = line.Split(',');
                string name = fields[0];
                if (!routes.TryGetValue(name, out var route))
                {
                    failures.Add("Dedicated 143 golden has duplicate or non-routed row: " + name);
                    continue;
                }

                routes.Remove(name);
                byte[] original = Convert.FromBase64String(fields[2]);
                if (original.Length == 0 || original[0] != route.Key)
                {
                    failures.Add("Dedicated 143 golden routing ID drift: " + name);
                    continue;
                }

                INetMessage Decode(byte[] packet, int length) =>
                    Protocol.ReadBody((MsgType)route.Key, new NetDataReader(packet, 1, length));
                var decoded = Decode(original, original.Length);
                if (decoded == null || decoded.GetType().Name != route.Value ||
                    !original.SequenceEqual(Protocol.Write(decoded).CopyData()))
                    failures.Add("Dedicated 143 routed golden drift: " + name);

                // Every current included codec has a mandatory payload byte.
                if (original.Length > 1)
                {
                    int length = original.Length - 1;
                    if (Decode(original, length) != null || Decode(original.Take(length).ToArray(), length) != null)
                        failures.Add("Dedicated 143 routed golden accepted truncation: " + name);
                }
            }

            foreach (string missing in routes.Keys)
                failures.Add("Dedicated 143 routed golden missing: " + missing);
        }

        private static StreamReader Open(string name)
            => new StreamReader(typeof(Routed143WireGoldens).Assembly.GetManifestResourceStream(name));
    }
}
