using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;
using SailwindCoop.WorldServer;

// The client half of the encrypted join, shared by every UDP test client.
internal sealed class SecureTestHandshake
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    internal readonly SecurePacketLayer Layer = new SecurePacketLayer(false, () => Clock.ElapsedMilliseconds);
    internal SecureOfferMsg Offer;
    internal byte[] Transcript;

    // True when the message belongs to the key exchange. The challenge of a mode 0 answer is replaced with
    // the transcript, which is what a client signs, so existing test clients keep their signing code.
    internal bool TryHandle(NetPeer peer, INetMessage message)
    {
        if (message is SecureOfferMsg offer)
        {
            if (!SecureHandshake.TryAcceptOffer(offer, out var start, out var session, out Transcript))
                throw new Exception("the server sent an invalid SecureOffer");
            Offer = offer;
            Layer.Install(peer, session);
            peer.Send(Protocol.Write(start), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            return true;
        }
        if (message is HelloExtAckMsg ack && ack.Mode == 0 && Transcript != null)
        {
            if (!ack.ChallengeOrAck.SequenceEqual(Offer.Challenge)) throw new Exception("the challenge changed after the offer");
            ack.ChallengeOrAck = Transcript;
        }
        return false;
    }
}

// One client's UDP path to the server, for reading, losing, reordering and injecting datagrams.
internal sealed class SecureUdpPath : IDisposable
{
    private readonly Socket _clientSide = Open(), _serverSide = Open();
    private readonly EndPoint _server;
    private readonly Random _random;
    private readonly double _loss;
    private readonly List<(long Due, bool ToServer, byte[] Data)> _delayed = new List<(long, bool, byte[])>();
    private EndPoint _client;
    internal readonly List<(bool ToServer, byte[] Data)> Captured = new List<(bool, byte[])>();
    internal bool Blocked;

    internal SecureUdpPath(int serverPort, double loss = 0, int seed = 0)
    {
        _server = new IPEndPoint(IPAddress.Loopback, serverPort);
        _loss = loss;
        _random = new Random(seed);
    }

    internal int Port => ((IPEndPoint)_clientSide.LocalEndPoint).Port;

    private static Socket Open()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false, ReceiveBufferSize = 1 << 20 };
        if (OperatingSystem.IsWindows()) socket.IOControl(-1744830452, new byte[4], null); // no ICMP resets
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    // Called from the test loop, so a fixed seed gives a fixed choice for every datagram.
    internal void Pump()
    {
        Read(_clientSide, true);
        Read(_serverSide, false);
        long now = Environment.TickCount64;
        for (int i = 0; i < _delayed.Count; i++)
        {
            if (_delayed[i].Due > now) continue;
            Deliver(_delayed[i].ToServer, _delayed[i].Data);
            _delayed.RemoveAt(i--);
        }
    }

    internal void InjectToServer(byte[] datagram) => _serverSide.SendTo(datagram, _server);

    private void Read(Socket socket, bool toServer)
    {
        var buffer = new byte[2048];
        while (socket.Available > 0)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int count;
            try { count = socket.ReceiveFrom(buffer, ref from); }
            catch (SocketException) { continue; }
            if (toServer) _client = from;
            if (Blocked) continue;
            byte[] data = buffer.Take(count).ToArray();
            Captured.Add((toServer, data));
            if (_loss > 0 && _random.NextDouble() < _loss) continue;
            if (_loss > 0) _delayed.Add((Environment.TickCount64 + _random.Next(40), toServer, data));
            else Deliver(toServer, data);
        }
    }

    private void Deliver(bool toServer, byte[] data)
    {
        if (toServer) _serverSide.SendTo(data, _server);
        else if (_client != null) _clientSide.SendTo(data, _client);
    }

    public void Dispose()
    {
        _clientSide.Dispose();
        _serverSide.Dispose();
    }
}
