using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Net;

namespace SailwindCoop.Tools
{
    /// <summary>
    /// Stands between local clients and a local server. Every client socket gets its own
    /// <see cref="LagRelay"/>, so a client that reconnects reaches the server from a new address,
    /// as it would without the proxy. Works on encrypted datagrams and needs nothing in the game.
    /// Single-threaded: call <see cref="Step"/> in a loop.
    /// </summary>
    internal sealed class BadLinkProxy : IDisposable
    {
        internal const string Help = "clear | delay <ms> [jitter ms] | loss <percent> | " +
            "lose-replies <s> | lose-requests <s> | cut <s> | status";
        private const long IdleRouteMs = 120000;

        private sealed class Route
        {
            internal LagRelay Relay;
            internal long LastSeen;
        }

        private readonly Socket _clients = NewSocket();
        private readonly Dictionary<EndPoint, Route> _routes = new Dictionary<EndPoint, Route>();
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly byte[] _buffer = new byte[2048];
        private readonly int _serverPort;

        internal int Port => ((IPEndPoint)_clients.LocalEndPoint).Port;
        internal int Routes => _routes.Count;

        internal BadLinkProxy(int listenPort, int serverPort)
        {
            _serverPort = serverPort;
            _clients.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
        }

        internal static Socket NewSocket()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // An ICMP "port unreachable" must not look like a reset of the whole socket.
            try { socket.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }
            return socket;
        }

        internal void Step()
        {
            _clients.Poll(1000, SelectMode.SelectRead);
            while (_clients.Available > 0)
            {
                EndPoint from = new IPEndPoint(IPAddress.Loopback, 0);
                int length;
                try { length = _clients.ReceiveFrom(_buffer, ref from); }
                catch (SocketException) { continue; }
                if (!_routes.TryGetValue(from, out var route))
                {
                    var relay = LagRelay.Open("127.0.0.1", _serverPort, out string error);
                    if (relay == null) throw new InvalidOperationException(error);
                    _routes.Add(from, route = new Route { Relay = relay });
                }
                route.LastSeen = _clock.ElapsedMilliseconds;
                route.Relay.Send(LagRelay.HostPeer, _buffer, length);
            }

            List<EndPoint> idle = null;
            foreach (var pair in _routes)
            {
                while (pair.Value.Relay.TryReceive(_buffer, out _, out int length))
                {
                    try { _clients.SendTo(_buffer, 0, length, SocketFlags.None, pair.Key); }
                    catch (SocketException) { }   // the client has gone
                }
                if (_clock.ElapsedMilliseconds - pair.Value.LastSeen > IdleRouteMs) (idle ??= new List<EndPoint>()).Add(pair.Key);
            }
            if (idle == null) return;
            foreach (var gone in idle)
            {
                _routes[gone].Relay.Dispose();
                _routes.Remove(gone);
            }
        }

        /// <summary>Runs one text command and returns the state after it.</summary>
        internal string Command(string line)
        {
            string[] parts = (line ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int Number(int index, int max) => parts.Length > index &&
                int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value <= max ? value : -1;
            string name = parts.Length == 0 ? "" : parts[0];
            int first = Number(1, name == "loss" ? 100 : name == "delay" ? 10000 : 3600);
            int second = parts.Length == 3 && name == "delay" ? Number(2, 10000) : 0;
            bool plain = name == "clear" || name == "status";
            if (parts.Length > (name == "delay" ? 3 : 2) || plain != (parts.Length == 1) || !plain && first < 0 || second < 0)
                return "error: " + Help;
            switch (name)
            {
                case "clear":
                    LinkSimulation.DelayMs = LinkSimulation.JitterMs = LinkSimulation.LossPercent = 0;
                    LinkSimulation.Cut(0, 0);
                    break;
                case "delay": LinkSimulation.DelayMs = first; LinkSimulation.JitterMs = second; break;
                case "loss": LinkSimulation.LossPercent = first; break;
                case "lose-replies": LinkSimulation.Cut(0, first * 1000L); break;
                case "lose-requests": LinkSimulation.Cut(first * 1000L, 0); break;
                case "cut": LinkSimulation.Cut(first * 1000L, first * 1000L); break;
                case "status": break;
                default: return "error: " + Help;
            }
            return "delay " + LinkSimulation.DelayMs + "+" + LinkSimulation.JitterMs + " ms, loss " + LinkSimulation.LossPercent +
                "%, requests " + (LinkSimulation.IsCut(true) ? "lost" : "pass") +
                ", replies " + (LinkSimulation.IsCut(false) ? "lost" : "pass") + ", clients " + _routes.Count;
        }

        public void Dispose()
        {
            foreach (var route in _routes.Values) route.Relay.Dispose();
            _routes.Clear();
            _clients.Close();
        }
    }
}
