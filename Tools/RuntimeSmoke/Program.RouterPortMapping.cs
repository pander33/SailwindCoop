using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SailwindCoop.Net;

internal static partial class Program
{
    private static void RunRouterPortTests()
    {
        foreach (string service in LoopbackIgd.Services)
            Test("HostThisGame T14 opens UDP with " + service + " and removes it once", () =>
            {
                using var igd = new LoopbackIgd { Service = service };
                var mapping = igd.Mapper();
                try
                {
                    Assert(igd.Open(mapping) == RouterPortResult.Opened && mapping.ExternalAddress.Equals(IPAddress.Parse(igd.Public)),
                        "open and external address");
                    Assert(igd.Leases.SequenceEqual(new[] { "3600" }) && igd.CorrectMapping && igd.LocalOnly, "SOAP mapping arguments");
                    Assert(SpinWait.SpinUntil(() => LoopbackIgd.Services.All(s => igd.Searches.Contains(s)), 1000), "three IGD searches");
                }
                finally { mapping.Dispose(); mapping.Dispose(); }
                Assert(igd.Deletions == 1 && !igd.Mapped, "disposal removes once");
            });
        Test("HostThisGame T14 725 retries with a permanent mapping; 718 refuses without deleting", () =>
        {
            using (var igd = new LoopbackIgd { Fault = 725 })
            {
                using (var mapping = igd.Mapper()) Assert(igd.Open(mapping) == RouterPortResult.Opened, "725 retry");
                Assert(igd.Leases.SequenceEqual(new[] { "3600", "0" }) && igd.Deletions == 1, "permanent retry/deletion");
            }
            using (var igd = new LoopbackIgd { Fault = 718 })
            {
                using (var mapping = igd.Mapper()) Assert(igd.Open(mapping) == RouterPortResult.Refused, "718 refusal");
                Assert(igd.Leases.Count == 1 && igd.Deletions == 0, "foreign mapping left intact");
            }
        });
        Test("HostThisGame T14 existing external port must not be overwritten on first open", () =>
        {
            foreach (string change in new[] { "other-client", "other-port", "other-description", "disabled", "query-error", "missing-field", "duplicate-field" })
            {
                using var igd = new LoopbackIgd { Mapped = true, Mode = change };
                using (var mapping = igd.Mapper())
                    Assert(igd.Open(mapping) == RouterPortResult.Refused && mapping.ExternalAddress == null, "refuse existing/unknown entry: " + change);
                Assert(igd.Reads > 0 && igd.Leases.Count == 0 && igd.DeleteAttempts == 0 && igd.Mapped,
                    "no Add or Delete on a previously occupied or unproved key: " + change);
            }
        });
        Test("HostThisGame T14 renewal never overwrites a replaced external port", () =>
        {
            foreach (string change in new[] { "other-client", "other-port", "other-description", "disabled", "query-error", "missing-field", "duplicate-field" })
            {
                using var igd = new LoopbackIgd();
                using (var mapping = igd.Mapper(leaseSeconds: 2))
                {
                    Assert(igd.Open(mapping) == RouterPortResult.Opened, "open initial lease");
                    igd.Mode = change;
                    Assert(SpinWait.SpinUntil(() => mapping.ExternalAddress == null || igd.Leases.Count > 1, 2000), "renewal checked ownership");
                    Assert(mapping.ExternalAddress == null && igd.Leases.Count == 1, "stop advertising without touching the replaced mapping: " + change);
                }
                Assert(igd.DeleteAttempts == 0 && igd.Mapped, "do not remove uncertain or foreign replacement: " + change);
            }
        });
        Test("HostThisGame T14 shared or missing external address cleans up", () =>
        {
            foreach (string address in new[] { "10.1.1.2", "172.16.0.1", "192.168.1.1", "100.127.255.255", "" })
            {
                using var igd = new LoopbackIgd { Public = address };
                using (var mapping = igd.Mapper()) Assert(igd.Open(mapping) == RouterPortResult.SharedAddress && mapping.ExternalAddress == null, "shared " + address);
                Assert(igd.Deletions == 1 && !igd.Mapped, "shared mapping removed once");
            }
        });
        Test("HostThisGame T14 shared address survives a failed deletion and retries verified cleanup", () =>
        {
            using var igd = new LoopbackIgd { Mode = "delete-once", Public = "100.64.0.2" };
            using (var mapping = igd.Mapper()) Assert(igd.Open(mapping) == RouterPortResult.SharedAddress && mapping.ExternalAddress == null,
                "failed Delete must not change the address classification");
            Assert(!igd.Mapped && igd.DeleteAttempts == 2 && igd.Deletions == 1, "verified bounded retry removed our entry");
        });
        Test("HostThisGame T14 confirmed mapping is rechecked before closing", () =>
        {
            foreach (string change in new[] { "other-client", "other-port", "other-description", "disabled", "query-error", "missing-field", "duplicate-field" })
            {
                using var igd = new LoopbackIgd();
                using (var mapping = igd.Mapper())
                {
                    Assert(igd.Open(mapping) == RouterPortResult.Opened, "confirmed mapping");
                    igd.Mode = change; // administrator replaces the entry (or the gateway cannot prove ownership)
                }
                Assert(igd.Reads > 0 && igd.DeleteAttempts == 0 && igd.Mapped, "do not remove uncertain or foreign entry: " + change);
            }
        });
        Test("HostThisGame T14 shared address never removes a replaced mapping", () =>
        {
            using var igd = new LoopbackIgd { Mode = "other-port", Public = "100.64.0.2" };
            using (var mapping = igd.Mapper()) Assert(igd.Open(mapping) == RouterPortResult.SharedAddress, "shared classification");
            Assert(igd.Reads > 0 && igd.DeleteAttempts == 0 && igd.Mapped, "leave replaced mapping alone");
        });
        Test("HostThisGame T14 a finite lease renews half-way and stops renewing on disposal", () =>
        {
            using var igd = new LoopbackIgd();
            using (var mapping = igd.Mapper(leaseSeconds: 2))
            {
                Assert(igd.Open(mapping) == RouterPortResult.Opened, "open");
                var watch = Stopwatch.StartNew();
                Assert(SpinWait.SpinUntil(() => igd.Leases.Count >= 2, 1800), "renew before expiry");
                Assert(watch.ElapsedMilliseconds >= 650 && igd.Leases.All(x => x == "2"), "renew at half time");
            }
            Assert(!igd.Mapped && igd.Deletions == 1, "renewal stopped and mapping closed");
        });
        Test("HostThisGame T14 renewal updates the external address and closes a now-shared mapping", () =>
        {
            using var igd = new LoopbackIgd();
            using var mapping = igd.Mapper(leaseSeconds: 2);
            Assert(igd.Open(mapping) == RouterPortResult.Opened, "open initial public lease");
            igd.Public = "93.184.216.35";
            Assert(SpinWait.SpinUntil(() => mapping.ExternalAddress?.Equals(IPAddress.Parse(igd.Public)) == true, 2500),
                "renewal observes the changed public address");
            igd.Public = "100.64.1.1";
            Assert(SpinWait.SpinUntil(() => mapping.ExternalAddress == null && !igd.Mapped, 2500),
                "a shared address invalidates advertising and removes our mapping");
            Assert(igd.Leases.Count == 2 && igd.Deletions == 1, "no more renewal of a now-shared rule");
        });
        Test("HostThisGame T14 silent discovery is bounded and returns NoRouter", () =>
        {
            using var igd = new LoopbackIgd { Mode = "silent" };
            using var mapping = igd.Mapper();
            var timer = Stopwatch.StartNew();
            Assert(igd.Open(mapping) == RouterPortResult.NoRouter && timer.ElapsedMilliseconds <= 5000, "bounded no router");
        });
        Test("HostThisGame T14 accepts discovery and HTTP only from its selected gateway", () =>
        {
            foreach (string mode in new[] { "foreign-sender", "foreign-location", "foreign-control", "redirect", "oversize", "dtd", "broken" })
            {
                using var igd = new LoopbackIgd { Mode = mode };
                using var mapping = igd.Mapper();
                Assert(igd.Open(mapping) == RouterPortResult.Refused && !igd.Mapped && igd.Leases.Count == 0, "reject " + mode);
                Assert(igd.OtherRequests == 0, "no redirected request");
            }
        });
        Test("HostThisGame T14 cancelled add removes only a confirmed local entry", () =>
        {
            foreach (string mode in new[] { "slow-add", "slow-foreign" })
            {
                using var igd = new LoopbackIgd { Mode = mode };
                using var mapping = igd.Mapper();
                var open = mapping.OpenAsync(7777, CancellationToken.None);
                Assert(SpinWait.SpinUntil(() => igd.Mapped, 1500), "gateway applied add");
                var watch = Stopwatch.StartNew();
                mapping.Dispose();
                Assert(watch.ElapsedMilliseconds < 2000 && open.Result == RouterPortResult.Refused, "cancelled without publication");
                Assert((mode == "slow-add" && !igd.Mapped && igd.Deletions == 1) ||
                    (mode == "slow-foreign" && igd.Mapped && igd.Deletions == 0), "only our entry deleted");
            }
        });
        Test("HostThisGame T14 Dispose during discovery cancels an in-flight open", () =>
        {
            using var igd = new LoopbackIgd { Mode = "silent" };
            var mapping = igd.Mapper();
            var open = mapping.OpenAsync(7777, CancellationToken.None);
            Assert(SpinWait.SpinUntil(() => igd.Searches.Count > 0, 1000), "search started");
            var timer = Stopwatch.StartNew();
            mapping.Dispose();
            Assert(timer.ElapsedMilliseconds <= 2000 && open.Wait(1000) && open.Result != RouterPortResult.Opened, "bounded stop");
            Assert(!igd.Mapped && igd.Leases.Count == 0, "stopped before mapping");
        });
    }

    private sealed class LoopbackIgd : IDisposable
    {
        internal static readonly string[] Services = { "WANIPConnection:2", "WANIPConnection:1", "WANPPPConnection:1" };
        private const string Prefix = "urn:schemas-upnp-org:service:";
        internal string Service = Services[0], Mode = "", Public = "93.184.216.34";
        internal int Fault, Deletions, DeleteAttempts, OtherRequests, Reads, AddressReads, DroppedAddressReplies, DropAddressCount;
        internal volatile bool CorrectMapping, Mapped, LocalOnly = true;
        internal readonly ConcurrentQueue<string> Searches = new ConcurrentQueue<string>(), Leases = new ConcurrentQueue<string>();
        private readonly UdpClient _search = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly TcpListener _http = new TcpListener(IPAddress.Loopback, 0);
        private readonly Task _udpWorker, _httpWorker;
        private volatile bool _stopped;
        private int Port => ((IPEndPoint)_http.LocalEndpoint).Port;
        internal LoopbackIgd()
        {
            _http.Start();
            _udpWorker = Task.Run((Action)Discover);
            _httpWorker = Task.Run((Action)Serve);
        }
        internal RouterPortMapping Mapper(int leaseSeconds = 3600) => leaseSeconds == 3600
            ? new RouterPortMapping((IPEndPoint)_search.Client.LocalEndPoint, IPAddress.Loopback, IPAddress.Loopback)
            : new RouterPortMapping((IPEndPoint)_search.Client.LocalEndPoint, IPAddress.Loopback, IPAddress.Loopback, leaseSeconds);
        internal RouterPortResult Open(RouterPortMapping m) => m.OpenAsync(7777, CancellationToken.None).GetAwaiter().GetResult();

        private void Discover()
        {
            try
            {
                while (!_stopped)
                {
                    IPEndPoint from = null;
                    string request = Encoding.ASCII.GetString(_search.Receive(ref from));
                    string st = Services.FirstOrDefault(x => request.Contains(Prefix + x));
                    if (st == null) continue;
                    Searches.Enqueue(st);
                    if (Mode == "silent" || Service != st) continue;
                    string host = Mode == "foreign-location" ? "127.0.0.2" : "127.0.0.1";
                    var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nST: " + Prefix + st + "\r\nLOCATION: http://" +
                        host + ":" + Port + "/root.xml\r\n\r\n");
                    if (Mode == "foreign-sender")
                    {
                        using var other = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
                        other.Send(bytes, bytes.Length, from);
                    }
                    else _search.Send(bytes, bytes.Length, from);
                }
            }
            catch (Exception) when (_stopped) { }
        }
        private void Serve()
        {
            try
            {
                while (!_stopped)
                {
                    using var client = _http.AcceptTcpClient();
                    try { Respond(client); }
                    catch (IOException) { /* A cancelled or oversized response may be closed early. */ }
                }
            }
            catch (Exception) when (_stopped) { }
        }
        private void Respond(TcpClient client)
        {
            if (!IPAddress.IsLoopback(((IPEndPoint)client.Client.RemoteEndPoint).Address)) LocalOnly = false;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
            string start = reader.ReadLine();
            if (string.IsNullOrEmpty(start)) return;
            int length = 0;
            string line;
            while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
                else if (line.StartsWith("Expect: 100-continue", StringComparison.OrdinalIgnoreCase)) Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
            string status = "200 OK", body = "", extra = "";
            if (start.StartsWith("GET /root.xml "))
            {
                string control = Mode == "foreign-control" ? "http://127.0.0.2:" + Port + "/wan" : "/wan";
                body = "<root xmlns='urn:schemas-upnp-org:device-1-0'><device><serviceList><service><serviceType>" + Prefix + Service +
                    "</serviceType><controlURL>" + control + "</controlURL></service></serviceList></device></root>";
                if (Mode == "redirect") { status = "302 Found"; extra = "Location: /other\r\n"; }
                if (Mode == "oversize") body += new string(' ', 65536);
                if (Mode == "dtd") body = "<!DOCTYPE root>" + body;
                if (Mode == "broken") body = "<root>";
            }
            else if (start.StartsWith("POST /wan "))
            {
                var chars = new char[length];
                if (reader.ReadBlock(chars, 0, length) != length) return;
                var xml = XDocument.Parse(new string(chars));
                var call = xml.Descendants().Single(x => x.Name.NamespaceName == Prefix + Service);
                string name = call.Name.LocalName, values = "";
                string Arg(string key) => call.Elements().Single(x => x.Name.LocalName == key).Value;
                int error = 0;
                if (name == "GetExternalIPAddress")
                {
                    Interlocked.Increment(ref AddressReads);
                    if (Mapped && Volatile.Read(ref DroppedAddressReplies) < Volatile.Read(ref DropAddressCount))
                    {
                        Interlocked.Increment(ref DroppedAddressReplies);
                        // A broken/incomplete SOAP reply, not evidence that the lease or public address is gone.
                        Send(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n<");
                        return;
                    }
                    values = Public == null ? "" : "<NewExternalIPAddress>" + Public + "</NewExternalIPAddress>";
                }
                else if (name == "AddPortMapping")
                {
                    string lease = Arg("NewLeaseDuration");
                    Leases.Enqueue(lease);
                    CorrectMapping = Arg("NewInternalClient") == "127.0.0.1" && Arg("NewInternalPort") == "7777" &&
                        Arg("NewExternalPort") == "7777" && Arg("NewProtocol") == "UDP" && Arg("NewEnabled") == "1" &&
                        Arg("NewPortMappingDescription") == "Sailwind co-op" && Arg("NewRemoteHost") == "";
                    error = Fault == 725 && lease == "0" ? 0 : Fault;
                    if (error == 0) Mapped = true;
                    if (Mode.StartsWith("slow-")) Thread.Sleep(400);
                }
                else if (name == "DeletePortMapping")
                {
                    Assert(Arg("NewExternalPort") == "7777" && Arg("NewProtocol") == "UDP", "correct delete");
                    if (Interlocked.Increment(ref DeleteAttempts) == 1 && Mode == "delete-once") error = 501;
                    else { Mapped = false; Interlocked.Increment(ref Deletions); }
                }
                else if (name == "GetSpecificPortMappingEntry")
                {
                    Interlocked.Increment(ref Reads);
                    if (!Mapped) error = 714;
                    else if (Mode == "query-error") error = 501;
                    else values = "<NewInternalClient>" + (Mode == "other-client" ? "127.0.0.2" : "127.0.0.1") + "</NewInternalClient>" +
                        "<NewInternalPort>" + (Mode == "other-port" ? "7778" : "7777") + "</NewInternalPort>" +
                        "<NewEnabled>" + (Mode == "disabled" ? "0" : "1") + "</NewEnabled>" +
                        (Mode == "missing-field" ? "" : "<NewPortMappingDescription>" +
                        (Mode == "other-description" || Mode == "slow-foreign" ? "other" : "Sailwind co-op") + "</NewPortMappingDescription>") +
                        (Mode == "duplicate-field" ? "<NewInternalClient>127.0.0.2</NewInternalClient>" : "");
                }
                else error = 401;
                string result = "<u:" + name + "Response xmlns:u='" + Prefix + Service + "'>" + values + "</u:" + name + "Response>";
                if (error != 0)
                {
                    status = "500 Internal Server Error";
                    result = "<s:Fault><detail><UPnPError xmlns='urn:schemas-upnp-org:control-1-0'><errorCode>" +
                        error + "</errorCode></UPnPError></detail></s:Fault>";
                }
                body = "<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body>" + result + "</s:Body></s:Envelope>";
            }
            else { Interlocked.Increment(ref OtherRequests); status = "404 Not Found"; }
            Send(stream, "HTTP/1.1 " + status + "\r\n" + extra + "Content-Type: text/xml\r\nContent-Length: " +
                Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body);
        }
        private static void Send(Stream stream, string bytes)
        {
            byte[] data = Encoding.UTF8.GetBytes(bytes);
            stream.Write(data, 0, data.Length);
        }
        public void Dispose()
        {
            _stopped = true; _search.Close(); _http.Stop();
            Task.WaitAll(new[] { _udpWorker, _httpWorker }, 2000);
        }
    }
}
