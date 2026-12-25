using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SailwindCoop.Net
{
    internal enum RouterPortResult { Opened, NoRouter, Refused, SharedAddress }

    // One instance owns one UDP mapping. No discovery, network access or side effects until OpenAsync.
    internal sealed class RouterPortMapping : IDisposable
    {
        private const int MaxReply = 64 * 1024;
        private const string ServicePrefix = "urn:schemas-upnp-org:service:";
        private const string Description = "Sailwind co-op";
        private static readonly string[] Services = { ServicePrefix + "WANIPConnection:2", ServicePrefix + "WANIPConnection:1",
            ServicePrefix + "WANPPPConnection:1" };
        private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
        private readonly object _gate = new object();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly IPEndPoint _search;
        private readonly IPAddress _gateway, _local;
        private readonly int _leaseSeconds;
        private Task<RouterPortResult> _opening;
        private Task _worker = Task.CompletedTask;
        private Task _closing;
        private Task _renew = Task.CompletedTask;
        private bool _disposed, _sharedAddress, _renewalUnavailable;
        private int _port;
        private IPAddress _external;
        private Lease _lease;

        internal RouterPortMapping() { _leaseSeconds = 3600; }
        internal RouterPortMapping(IPEndPoint search, IPAddress gateway, IPAddress local)
            : this(search, gateway, local, 3600) { }
        internal RouterPortMapping(IPEndPoint search, IPAddress gateway, IPAddress local, int leaseSeconds)
        {
            _search = search;
            _gateway = gateway;
            _local = local;
            _leaseSeconds = leaseSeconds;
        }
        internal IPAddress ExternalAddress { get { lock (_gate) return _external; } }

        // Address and its reason for disappearing must refer to the same renewal.
        internal RouterPortResult ReadLease(out IPAddress address)
        {
            lock (_gate)
            {
                address = _external;
                if (address != null) return RouterPortResult.Opened;
                return _sharedAddress ? RouterPortResult.SharedAddress : _renewalUnavailable ? RouterPortResult.NoRouter : RouterPortResult.Refused;
            }
        }

        internal Task<RouterPortResult> OpenAsync(int udpPort, CancellationToken stop)
        {
            lock (_gate)
            {
                if (_disposed || udpPort < 1 || udpPort > 65535 || _leaseSeconds < 1 || stop.IsCancellationRequested)
                    return Task.FromResult(Fail(RouterPortResult.Refused, "Invalid or cancelled opening."));
                if (_opening != null)
                {
                    if (_port != udpPort || (_opening.IsCompleted && _opening.Result == RouterPortResult.Opened && _external == null))
                        return Task.FromResult(Fail(RouterPortResult.Refused, "Another port or an expired lease."));
                    return _opening;
                }
                _port = udpPort;
                // Start the absolute deadline here, before enqueuing the worker, not inside socket I/O.
                var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, stop);
                var result = new TaskCompletionSource<RouterPortResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var registration = deadline.Token.Register(() =>
                {
                    lock (_gate)
                        if (result.TrySetResult(_sharedAddress ? RouterPortResult.SharedAddress : RouterPortResult.Refused))
                            Log("Opening cancelled or timed out.");
                });
                deadline.CancelAfter(4900);
                _opening = result.Task;
                _worker = Task.Run(() =>
                {
                    try { result.TrySetResult(Open(udpPort, deadline.Token, result)); }
                    finally { registration.Dispose(); deadline.Dispose(); }
                });
                return _opening;
            }
        }

        private RouterPortResult Open(int port, CancellationToken token, TaskCompletionSource<RouterPortResult> result)
        {
            Lease candidate = null;
            try
            {
                var gateway = _gateway;
                var local = _local;
                var search = _search;
                if (search == null)
                {
                    if (!DefaultRoute(out gateway, out local)) return Fail(RouterPortResult.NoRouter, "No IPv4 gateway.");
                    search = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                }
                var location = Discover(search, gateway, local, token);
                if (location == null) return Fail(RouterPortResult.NoRouter, "No IGD discovery reply.");
                candidate = DescriptionAt(location, gateway, local, port, token);
                var external = ReadExternalAddress(candidate, token);
                // AddPortMapping may replace a same-client rule. A successful response is not proof
                // that the external key was free, so require a genuine NoSuchEntry first.
                RequireUnmapped(candidate, token);
                candidate.Duration = _leaseSeconds;
                try { Add(candidate, token); }
                catch (Fault f) when (f.Code == 725) { RequireUnmapped(candidate, token); candidate.Duration = 0; Add(candidate, token); }
                if (!IsPublic(external))
                {
                    // Removal is required, but a failed or lost Delete reply cannot change the IP classification.
                    lock (_gate) _sharedAddress = true;
                    try { DeleteIfStillOurs(candidate, token); candidate = null; }
                    catch (Exception ex)
                    {
                        candidate.State = Ownership.Uncertain;
                        Log("Could not confirm removal of the shared-address mapping; will verify and retry: " + ex.Message);
                    }
                    return Fail(RouterPortResult.SharedAddress, "Gateway has no public IPv4 address.");
                }
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_disposed) throw new OperationCanceledException();
                    _external = external;
                    var published = candidate;
                    _lease = published;
                    if (published.Duration > 0) _renew = Renew(published);
                    candidate = null;
                    result.TrySetResult(RouterPortResult.Opened);
                }
                return RouterPortResult.Opened;
            }
            catch (Exception ex) { return Fail(RouterPortResult.Refused, ex.Message); }
            finally
            {
                // A cancelled or timed-out HTTP call can already have changed the gateway. Retain the
                // exact candidate for a bounded verification/cleanup; never delete a 718 conflict.
                if (candidate != null && candidate.State != Ownership.None)
                {
                    var abandoned = candidate;
                    lock (_gate) _renew = Task.Run(() => Cleanup(abandoned));
                }
            }
        }

        private async Task Renew(Lease lease)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(lease.Duration / 2.0), _stop.Token).ConfigureAwait(false);
                    // Check the whole lease again after a missed reply, including ownership before
                    // each Add. A timeout does not prove that the previous mapping has disappeared.
                    for (int attempt = 0; ; ++attempt)
                    {
                        try
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                            timeout.CancelAfter(4900);
                            if (!RenewOnce(lease, timeout.Token)) return;
                            break;
                        }
                        catch (Exception) when (!_stop.IsCancellationRequested)
                        {
                            if (lease.State == Ownership.None) return; // Definitive 718 conflict.
                            if (attempt != 0)
                            {
                                lock (_gate) { _external = null; _renewalUnavailable = true; }
                                Log("Gateway renewal could not be verified after retry; use manual forwarding.");
                                return;
                            }
                            Log("Gateway renewal could not be verified; retrying.");
                        }
                        // Five seconds in production; keep the retry inside the half-lease margin
                        // for short leases. Closing cancels the wait as well as an in-flight call.
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(5.0, lease.Duration / 10.0)), _stop.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_stop.IsCancellationRequested) Log("Lease renewal stopped: " + ex.Message);
            }
            finally { lock (_gate) _external = null; }
        }

        private bool RenewOnce(Lease lease, CancellationToken token)
        {
            if (!CheckOwnership(lease, token)) return false;
            var external = ReadExternalAddress(lease, token, requireConfirmedV4: true);
            if (!IsPublic(external))
            {
                lock (_gate) { _external = null; _sharedAddress = true; }
                try { DeleteIfStillOurs(lease, token); }
                catch (Exception ex)
                {
                    Log("External address is now shared; cleanup will retry: " + ex.Message);
                    Cleanup(lease);
                }
                Log("Gateway no longer has a public IPv4 address.");
                return false;
            }
            if (!CheckOwnership(lease, token)) return false;
            Add(lease, token);
            lock (_gate)
            {
                if (_disposed) return false;
                _external = external;
            }
            return true;
        }
        // The bounded Dispose wait may expire before the physical deletion. Return the actual
        // close task so another session cannot race a late deletion using the same IGD key.
        internal Task CloseAsync()
        {
            lock (_gate)
            {
                if (_closing != null) return _closing;
                _disposed = true;
                _external = null;
                var opening = _worker;
                return _closing = Task.Run(() => FinishClose(opening));
            }
        }

        private async Task FinishClose(Task opening)
        {
            try
            {
                _stop.Cancel();
                await opening.ConfigureAwait(false);
                Task renewal;
                Lease owned;
                lock (_gate) { renewal = _renew; owned = _lease; _lease = null; }
                await renewal.ConfigureAwait(false);
                if (owned != null) Cleanup(owned);
            }
            catch (Exception ex) { Log("Closing: " + ex.Message); }
            finally { _stop.Dispose(); }
        }

        public void Dispose()
        {
            try { if (!CloseAsync().Wait(1900)) Log("Gateway did not finish closing before the deadline."); }
            catch (Exception ex) { Log("Closing: " + ex.Message); }
        }

        private enum Ownership { None, Uncertain, Confirmed }
        private sealed class Lease
        {
            internal Uri Control;
            internal string Service;
            internal IPAddress Gateway, Local;
            internal int Port, Duration;
            internal Ownership State;
        }

        private static bool DefaultRoute(out IPAddress gateway, out IPAddress local)
        {
            gateway = null; local = null;
            // UDP Connect only selects an outbound route. No datagram is sent and no external address service is used.
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                probe.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));
                local = ((IPEndPoint)probe.LocalEndPoint).Address;
            }
            catch (SocketException) { return false; }
            var selected = local;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var p = nic.GetIPProperties();
                if (!p.UnicastAddresses.Any(a => a.Address.Equals(selected))) continue;
                gateway = p.GatewayAddresses.Select(x => x.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork &&
                    !a.Equals(IPAddress.Any));
                if (gateway != null) return true;
            }
            return false;
        }

        private static Uri Discover(IPEndPoint search, IPAddress gateway, IPAddress local, CancellationToken stop)
        {
            using var udp = new UdpClient(new IPEndPoint(local, 0));
            if (search.Address.GetAddressBytes()[0] >= 224)
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            foreach (string service in Services)
            {
                stop.ThrowIfCancellationRequested();
                byte[] bytes = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: " + search +
                    "\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: " + service + "\r\n\r\n");
                udp.Send(bytes, bytes.Length, search);
            }
            var watch = Stopwatch.StartNew();
            bool rejected = false;
            while (watch.ElapsedMilliseconds < 1500)
            {
                stop.ThrowIfCancellationRequested();
                if (!udp.Client.Poll(30000, SelectMode.SelectRead)) continue;
                IPEndPoint sender = null;
                var data = udp.Receive(ref sender);
                if (!gateway.Equals(sender.Address) || data.Length > MaxReply) { rejected = true; continue; }
                string[] lines = Encoding.ASCII.GetString(data).Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (!lines[0].StartsWith("HTTP/1.1 200 ", StringComparison.OrdinalIgnoreCase)) { rejected = true; continue; }
                string location = Header(lines, "LOCATION"), service = Header(lines, "ST");
                if (!Services.Contains(service) || !Uri.TryCreate(location, UriKind.Absolute, out var uri) || !Safe(uri, gateway))
                { rejected = true; continue; }
                return uri;
            }
            if (rejected) throw new InvalidDataException("Discovery reply did not identify this gateway.");
            return null;
        }
        private static string Header(string[] lines, string key)
        {
            foreach (string line in lines.Skip(1))
                if (line.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)) return line.Substring(key.Length + 1).Trim();
            return null;
        }
        private static bool Safe(Uri u, IPAddress gateway) => u != null && u.IsAbsoluteUri && u.Scheme == "http" &&
            u.UserInfo.Length == 0 && u.Fragment.Length == 0 && u.HostNameType == UriHostNameType.IPv4 &&
            IPAddress.TryParse(u.Host, out var host) && gateway.Equals(host);

        private static Lease DescriptionAt(Uri location, IPAddress gateway, IPAddress local, int port, CancellationToken token)
        {
            var xml = Exchange(location, gateway, null, null, token);
            XNamespace d = "urn:schemas-upnp-org:device-1-0";
            if (xml.Root?.Name != d + "root") throw new InvalidDataException("Invalid device description.");
            Uri basis = location;
            var urlBase = (string)xml.Root.Element(d + "URLBase");
            if (!string.IsNullOrEmpty(urlBase) && (!Uri.TryCreate(urlBase.Trim(), UriKind.Absolute, out basis) || !Safe(basis, gateway)))
                throw new InvalidDataException("Unsafe device base address.");
            foreach (string type in Services)
            {
                var service = xml.Descendants(d + "service").FirstOrDefault(s => ((string)s.Element(d + "serviceType"))?.Trim() == type);
                if (service == null) continue;
                var control = ((string)service.Element(d + "controlURL"))?.Trim();
                if (string.IsNullOrEmpty(control) || !Uri.TryCreate(basis, control, out var uri) || !Safe(uri, gateway))
                    throw new InvalidDataException("Unsafe control address.");
                return new Lease { Control = uri, Service = type, Gateway = gateway, Local = local, Port = port };
            }
            throw new InvalidDataException("No supported WAN service in the description.");
        }

        private static void Add(Lease lease, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var previous = lease.State;
            lease.State = Ownership.Uncertain;
            try
            {
                SoapCall(lease, "AddPortMapping", token, Key(lease),
                    new XElement("NewInternalPort", lease.Port), new XElement("NewInternalClient", lease.Local),
                    new XElement("NewEnabled", 1), new XElement("NewPortMappingDescription", Description),
                    new XElement("NewLeaseDuration", lease.Duration));
                lease.State = Ownership.Confirmed;
            }
            catch (Fault f) { lease.State = f.Code == 718 ? Ownership.None : previous; throw; }
        }
        private static XElement[] Key(Lease lease) => new[] { new XElement("NewRemoteHost", ""),
            new XElement("NewExternalPort", lease.Port), new XElement("NewProtocol", "UDP") };

        private static void Cleanup(Lease lease)
        {
            if (lease.State == Ownership.None) return;
            try
            {
                using var deadline = new CancellationTokenSource(1400);
                DeleteIfStillOurs(lease, deadline.Token);
            }
            catch (Fault f) when (f.Code == 714) { lease.State = Ownership.None; } // Entry is already absent.
            catch (Exception ex) { Log("Mapping removal could not be confirmed; the mapping may remain: " + ex.Message); }
        }
        private static void RequireUnmapped(Lease lease, CancellationToken token)
        {
            try { SoapCall(lease, "GetSpecificPortMappingEntry", token, Key(lease)); }
            catch (Fault f) when (f.Code == 714) { return; }
            throw new InvalidOperationException("The requested external port is already mapped.");
        }

        private static bool CheckOwnership(Lease lease, CancellationToken token)
        {
            // IGD has no conditional update or delete. A fresh exact check avoids overwriting
            // or removing a known replacement, including a different rule on this same PC.
            XElement known;
            try { known = SoapCall(lease, "GetSpecificPortMappingEntry", token, Key(lease)); }
            catch (Fault f) when (f.Code == 714) { lease.State = Ownership.None; return false; }
            string Value(string key) => known.Elements().Single(e => e.Name.LocalName == key).Value;
            string enabled = Value("NewEnabled");
            if (!(enabled == "1" || string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(enabled, "yes", StringComparison.OrdinalIgnoreCase)) ||
                Value("NewInternalPort") != lease.Port.ToString(CultureInfo.InvariantCulture) ||
                Value("NewInternalClient") != lease.Local.ToString() || Value("NewPortMappingDescription") != Description)
            {
                lease.State = Ownership.None;
                Log("Gateway mapping no longer matches this lease; left untouched.");
                return false;
            }
            return true;
        }

        private static void DeleteIfStillOurs(Lease lease, CancellationToken token)
        {
            if (!CheckOwnership(lease, token)) return;
            SoapCall(lease, "DeletePortMapping", token, Key(lease));
            lease.State = Ownership.None;
        }

        private sealed class Fault : Exception
        {
            internal readonly int Code;
            internal Fault(int code) : base("IGD returned " + code.ToString(CultureInfo.InvariantCulture)) { Code = code; }
        }
        private static XElement SoapCall(Lease lease, string action, CancellationToken token, params object[] args)
        {
            XNamespace service = lease.Service;
            var request = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap),
                new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
                new XElement(Soap + "Body", new XElement(service + action, new XAttribute(XNamespace.Xmlns + "u", service), args)));
            var xml = Exchange(lease.Control, lease.Gateway, lease.Service + "#" + action, request, token);
            var body = xml.Root?.Name == Soap + "Envelope" ? xml.Root.Element(Soap + "Body") : null;
            var fault = body?.Element(Soap + "Fault");
            if (fault != null)
            {
                var code = fault.Descendants().FirstOrDefault(e => e.Name == XName.Get("errorCode", "urn:schemas-upnp-org:control-1-0"));
                throw new Fault(int.TryParse((string)code, out var value) ? value : -1);
            }
            return body?.Element(service + (action + "Response")) ?? throw new InvalidDataException("Unexpected SOAP response.");
        }

        private static XDocument Exchange(Uri uri, IPAddress gateway, string action, XElement payload, CancellationToken token)
        {
            if (!Safe(uri, gateway)) throw new InvalidDataException("Non-gateway request.");
            token.ThrowIfCancellationRequested();
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Proxy = null;
            req.AllowAutoRedirect = false;
            req.AutomaticDecompression = DecompressionMethods.None;
            req.KeepAlive = false;
            req.Timeout = req.ReadWriteTimeout = 4500;
            req.MaximumResponseHeadersLength = 64;
            using var cancel = token.Register(req.Abort);
            if (payload != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(SaveOptions.DisableFormatting));
                req.Method = "POST";
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers["SOAPAction"] = "\"" + action + "\"";
                req.ContentLength = bytes.Length;
                using var output = req.GetRequestStream();
                output.Write(bytes, 0, bytes.Length);
            }
            HttpWebResponse response;
            try { response = (HttpWebResponse)req.GetResponse(); }
            catch (WebException e) when (e.Response is HttpWebResponse error) { response = error; }
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.OK && !(action != null && response.StatusCode == HttpStatusCode.InternalServerError))
                    throw new IOException("Unexpected gateway HTTP status " + (int)response.StatusCode + ".");
                if (response.ContentLength > MaxReply) throw new InvalidDataException("Gateway response exceeds 64 KiB.");
                using var input = response.GetResponseStream();
                using var data = new MemoryStream();
                var buffer = new byte[4096];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (data.Length + n > MaxReply) throw new InvalidDataException("Gateway response exceeds 64 KiB.");
                    data.Write(buffer, 0, n);
                }
                data.Position = 0;
                using var reader = XmlReader.Create(data, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null, MaxCharactersInDocument = MaxReply });
                var xml = XDocument.Load(reader);
                if (response.StatusCode != HttpStatusCode.OK && xml.Root?.Element(Soap + "Body")?.Element(Soap + "Fault") == null)
                    throw new InvalidDataException("Gateway failed without a SOAP fault.");
                return xml;
            }
        }
        private static IPAddress ReadExternalAddress(Lease lease, CancellationToken token, bool requireConfirmedV4 = false)
        {
            var value = (string)SoapCall(lease, "GetExternalIPAddress", token).Elements()
                .SingleOrDefault(e => e.Name.LocalName == "NewExternalIPAddress");
            string literal = (value ?? "").Trim();
            IPAddress.TryParse(literal, out var external);
            // A successful initial Open keeps T14's conservative treatment of an empty reply.
            // During renewal, only a real WAN IPv4 may revoke an existing permission as shared.
            if (requireConfirmedV4 && (external == null || external.Equals(IPAddress.Any) || external.AddressFamily != AddressFamily.InterNetwork ||
                !string.Equals(external.ToString(), literal, StringComparison.Ordinal)))
                throw new InvalidDataException("Gateway did not provide a valid WAN IPv4 address.");
            return external;
        }

        private static bool IsPublic(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
            var b = address.GetAddressBytes();
            return b[0] != 0 && b[0] != 10 && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                !(b[0] == 192 && b[1] == 168) && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
                !(b[0] == 169 && b[1] == 254) && b[0] < 224;
        }
        private static RouterPortResult Fail(RouterPortResult result, string reason) { Log(reason); return result; }
        private static void Log(string reason) { try { Plugin.Logger?.LogWarning("[Router port] " + reason); } catch { } }
    }
}
