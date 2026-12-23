using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyWorldServerDirections()
    {
        WithRuntimeAssembly(assembly =>
        {
            var idType = assembly.GetType("SailwindCoop.Net.MsgType", true);
            var gateType = assembly.GetType("SailwindCoop.Net.MessageDirection", true);
            var receive = gateType.GetMethod("AcceptOnWorldServer");
            var flow = gateType.GetMethod("Of");
            var channel = assembly.GetType("SailwindCoop.Net.PeerExt", true).GetMethod("ChannelFor");
            string edition = (string)assembly.GetType("SailwindCoop.Plugin", true).GetField("Edition").GetRawConstantValue();
            Assert(edition == "Full" || edition == "Thunderstore", "expected a shipping edition");
            var rows = new Dictionary<byte, string[]>();
            using (var csv = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("DedicatedDirectionMatrix.csv")))
            {
                csv.ReadLine();
                string line;
                while ((line = csv.ReadLine()) != null)
                {
                    var fields = line.Split(',');
                    rows.Add(byte.Parse(fields[0]), fields);
                }
            }

            // The existing independent protocol manifest pins IDs, lanes and server-side decisions.
            // A stale local leader flag must not change any decision before the handshake.
            for (int i = 0; i <= byte.MaxValue; i++)
            {
                rows.TryGetValue((byte)i, out var expected);
                if (edition == "Thunderstore" && i >= 109 && i <= 111) expected = null; // reserved mod file IDs
                var id = Enum.ToObject(idType, (byte)i);
                Assert(Enum.GetName(idType, id) == expected?[1], edition + " msg ID " + i);
                Assert(flow.Invoke(null, new[] { id }).ToString() == (expected?[3] ?? "None"), edition + " direction " + i);
                if (expected != null)
                {
                    for (int large = 0; large <= 1; large++)
                        Assert((byte)channel.Invoke(null, new object[] { id, large != 0 }) == byte.Parse(expected[4 + large]),
                            edition + " message channel " + i);
                }
                for (int handshaked = 0; handshaked <= 1; handshaked++)
                    for (int leader = 0; leader <= 1; leader++)
                    {
                        bool wanted = expected != null && bool.Parse(expected[handshaked == 0 ? 6 : 7 + leader]);
                        bool actual = (bool)receive.Invoke(null, new object[] { id, handshaked != 0, leader != 0 });
                        Assert(wanted == actual, edition + " world receive: id=" + i + " joined=" + handshaked + " leader=" + leader);
                    }
            }
        });

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.GetType("SailwindCoop.Net.MessageDirection");
        var ingress = type.Methods.Single(m => m.Name == "AcceptOnWorldServer");
        var hostReceive = plugin.MainModule.GetType("SailwindCoop.WorldServer.WorldServerHost").Methods.Single(m => m.Name == "OnPacketReceived");
        Assert(hostReceive.Body.Instructions.Any(i => i.Operand is MethodReference call && call.FullName == ingress.FullName),
            "real WorldServer packet ingress must use the WorldServer direction gate");

        var todo = new Stack<MethodDefinition>();
        var seen = new HashSet<string>();
        todo.Push(ingress);
        while (todo.Count > 0)
        {
            var m = todo.Pop();
            if (!seen.Add(m.FullName)) continue;
            foreach (var call in m.Body.Instructions.Select(i => i.Operand as MethodReference)
                .Where(call => call != null && call.DeclaringType.FullName == type.FullName))
            {
                Assert(call.Name != "Accept", "WorldServer still enters the Classic receiver-role API from " + m.Name);
                todo.Push(type.Methods.Single(other => other.FullName == call.FullName));
            }
        }
    }
}
