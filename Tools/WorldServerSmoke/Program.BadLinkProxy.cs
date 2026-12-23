using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Tools;

internal static partial class Program
{
    private static void TestBadLinkProxy()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var proxy = new BadLinkProxy(0, ((IPEndPoint)server.Client.LocalEndPoint).Port);
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var again = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var sources = new List<IPEndPoint>();
        int answers = 0;

        // The server answers every request; both counts are taken after the link is quiet.
        void Exchange(UdpClient client)
        {
            client.Send(new byte[] { 7 }, 1, new IPEndPoint(IPAddress.Loopback, proxy.Port));
            for (var watch = Stopwatch.StartNew(); watch.ElapsedMilliseconds < 150;)
            {
                proxy.Step();
                while (server.Available > 0)
                {
                    IPEndPoint from = null;
                    byte[] data = server.Receive(ref from);
                    sources.Add(from);
                    server.Send(data, data.Length, from);
                }
                while (client.Available > 0)
                {
                    IPEndPoint from = null;
                    Assert(client.Receive(ref from).Length == 1 && from.Port == proxy.Port, "a reply comes from the proxy itself");
                    answers++;
                }
            }
        }

        try
        {
            Exchange(first);
            Assert(sources.Count == 1 && answers == 1, "an untouched link passes both directions");
            Assert(proxy.Command("lose-replies 30").Contains("requests pass, replies lost"), "reply loss is reported");
            Exchange(first);
            Assert(sources.Count == 2 && answers == 1, "a lost acknowledgement: the server got the request, the client no answer");
            proxy.Command("lose-requests 30");
            Exchange(first);
            Assert(sources.Count == 2 && answers == 1, "a lost request never reaches the server");
            proxy.Command("clear");
            Exchange(first);
            Assert(sources.Count == 3 && answers == 2 && sources[2].Equals(sources[0]), "the same client keeps its route");
            Exchange(again);
            Assert(sources.Count == 4 && answers == 3 && !sources[3].Equals(sources[0]) && proxy.Routes == 2, "a new socket gets a new route");
            foreach (string bad in new[] { "", "cut", "cut -1", "cut 1 2", "loss 101", "status 1", "delay 1 x", "reboot 1" })
                Assert(proxy.Command(bad).StartsWith("error", StringComparison.Ordinal), "refused command: '" + bad + "'");
        }
        finally { proxy.Command("clear"); }
    }
}
