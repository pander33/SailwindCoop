using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void CheckRoutingMatrix(IEnumerable<Type> codecs, List<string> failures)
        {
            using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("RoutingMatrix.csv"));
            foreach (string actual in RoutingMatrix(codecs))
            {
                string expected = reader.ReadLine();
                if (expected == actual) continue;
                failures.Add("Routing contract changed. Review --routing-matrix before updating RoutingMatrix.csv. " +
                    "Expected " + expected + ", got " + actual);
                return;
            }
            if (reader.ReadLine() != null) failures.Add("RoutingMatrix.csv contains a removed message");
        }

        // Direction gates only. Individual dispatchers still enforce stage, negotiated
        // features and vessel leases. Some command envelopes override the default lane.
        private static IEnumerable<string> RoutingMatrix(IEnumerable<Type> codecs)
        {
            var byId = codecs.ToDictionary(t => ((INetMessage)Activator.CreateInstance(t)).Type);
            yield return "Id,Message,Codec,Flow,Channel,Oversize,ServerBefore,ServerMember,ServerLeader,ClientBefore,ClientAfter,LeaderRequest,BroadcastState";
            foreach (MsgType id in Enum.GetValues(typeof(MsgType)))
            {
                byId.TryGetValue(id, out var type);
                yield return string.Join(",", (byte)id, id, type?.Name ?? "reserved", MessageDirection.Of(id),
                    PeerExt.ChannelFor(id), PeerExt.ChannelFor(id, true),
                    MessageDirection.AcceptOnWorldServer(id, false, false),
                    MessageDirection.AcceptOnWorldServer(id, true, false),
                    MessageDirection.AcceptOnWorldServer(id, true, true),
                    MessageDirection.Accept(id, false, false), MessageDirection.Accept(id, false, true),
                    MessageDirection.IsBubbleLeaderRequest(id), MessageDirection.IsBubbleBroadcastState(id));
            }
        }
    }
}
