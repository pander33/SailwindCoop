using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net.Secure;

internal static partial class Program
{
    private static void RunSecureLayerTests()
    {
        Test("Secure layer replay", TestSecureLayerReplay);
        Test("Secure layer states", TestSecureLayerStates);
        Test("Secure layer plaintext gate", TestSecureLayerPlaintextGate);
        Test("Secure layer unknown sealed frame", TestSecureLayerUnknownFrame);
        Test("Secure layer loopback traffic and endpoint key", TestSecureLayerLoopback);
    }

    private static readonly IPEndPoint SecureRemote = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 4000);

    private static (SecureSession Client, SecureSession Server) SecurePair()
    {
        byte[] up = X25519.GeneratePrivateKey(), down = X25519.GeneratePrivateKey();
        return (new SecureSession(up, down), new SecureSession(down, up));
    }

    private static byte[] SealFrame(SecureSession from, params byte[] plain)
    {
        var buffer = new byte[plain.Length + SecureSession.Overhead];
        plain.CopyTo(buffer, 0);
        int length = plain.Length;
        from.Seal(buffer, ref length);
        Assert(length == buffer.Length && buffer[0] == 0x1F, "unexpected frame layout");
        return buffer;
    }

    private static byte[] OpenFrame(SecureSession to, byte[] frame)
    {
        byte[] work = (byte[])frame.Clone();
        int length = work.Length;
        return to.TryOpen(work, ref length) ? work.Take(length).ToArray() : null;
    }

    private static byte[] LayerIn(SecurePacketLayer layer, params byte[] datagram)
    {
        var remote = new IPEndPoint(SecureRemote.Address, SecureRemote.Port);
        byte[] work = (byte[])datagram.Clone();
        int length = work.Length;
        layer.ProcessInboundPacket(ref remote, ref work, ref length);
        return work.Take(length).ToArray();
    }

    private static byte[] LayerOut(SecurePacketLayer layer, params byte[] datagram)
    {
        var remote = new IPEndPoint(SecureRemote.Address, SecureRemote.Port);
        var work = new byte[datagram.Length + SecureSession.Overhead];
        datagram.CopyTo(work, 0);
        int offset = 0, length = datagram.Length;
        layer.ProcessOutBoundPacket(ref remote, ref work, ref offset, ref length);
        return work.Skip(offset).Take(length).ToArray();
    }

    private static void TestSecureLayerReplay()
    {
        var (client, server) = SecurePair();
        var frames = new List<byte[]>();
        for (int i = 0; i < 3000; i++) frames.Add(SealFrame(client, 3, (byte)i, (byte)(i >> 8)));

        Assert(BitConverter.ToUInt64(frames[0], 1) == 1, "the first counter must be 1");
        Assert(OpenFrame(server, frames[0]).SequenceEqual(new byte[] { 3, 0, 0 }), "first frame did not open");
        Assert(OpenFrame(server, frames[0]) == null, "replay accepted");
        Assert(OpenFrame(server, frames[1500]) != null, "jump forward refused");
        Assert(OpenFrame(server, frames[1500 - 1023]) != null, "1023 behind must be accepted once");
        Assert(OpenFrame(server, frames[1500 - 1023]) == null, "late frame accepted twice");
        Assert(OpenFrame(server, frames[1500 - 1024]) == null, "1024 behind must be refused");
        Assert(OpenFrame(server, frames[1499]) != null && OpenFrame(server, frames[1499]) == null, "neighbour of the newest");
        Assert(OpenFrame(server, frames[2999]) != null, "jump over a whole window refused");
        for (int i = 2999 - 1023; i < 2999; i++) Assert(OpenFrame(server, frames[i]) != null, "stale mark left at " + i);

        // A forged counter must not move the window.
        byte[] forged = SealFrame(client, 3, 9, 9);
        byte[] good = (byte[])forged.Clone();
        forged[7] = 0x7F;
        Assert(OpenFrame(server, forged) == null && OpenFrame(server, good) != null, "forged counter moved the window");
        Assert(OpenFrame(client, SealFrame(client, 3)) == null, "directions must use different keys");
        for (int n = 0; n < SecureSession.Overhead; n++)
            Assert(OpenFrame(server, new byte[n]) == null, "short frame accepted: " + n);
    }

    private static void TestSecureLayerStates()
    {
        byte[] ping = { 3, 1, 0 }, connect = { 5, 0, 0 };
        long now = 1000;
        Func<long> clock = () => now;
        var (clientKeys, serverKeys) = SecurePair();
        var client = new SecurePacketLayer(false, clock);
        var server = new SecurePacketLayer(true, clock);

        Assert(LayerOut(client, ping).SequenceEqual(ping) && LayerIn(client, ping).SequenceEqual(ping), "no keys: must stay open");
        Assert(LayerIn(client, SealFrame(serverKeys, ping)).Length == 0, "client without keys must drop sealed frames");

        client.Install(SecureRemote, clientKeys);
        server.Install(SecureRemote, serverKeys);
        Assert(!client.IsConfirmed(SecureRemote) && !server.IsConfirmed(SecureRemote), "confirmed before any sealed frame");
        Assert(LayerOut(client, ping).SequenceEqual(ping), "client must stay open until the server is heard");
        byte[] first = LayerOut(server, ping);
        Assert(first.Length == ping.Length + 25 && first[0] == 0x1F, "server must seal at once");
        Assert(LayerIn(server, ping).SequenceEqual(ping) && LayerIn(client, ping).SequenceEqual(ping), "open frames are still allowed");

        Assert(LayerIn(client, first).SequenceEqual(ping) && client.IsConfirmed(SecureRemote), "client did not confirm");
        byte[] reply = LayerOut(client, ping);
        Assert(reply.Length == ping.Length + 25, "confirmed client must seal");
        Assert(LayerIn(server, reply).SequenceEqual(ping) && server.IsConfirmed(SecureRemote), "server did not confirm");
        foreach (byte property in Enumerable.Range(0, 18).Select(i => (byte)i))
            Assert(LayerIn(server, property, 0, 0, 2).Length == 0 && LayerIn(client, property, 0, 0, 2).Length == 0,
                "open frame accepted after confirmation: " + property);

        // The only open answer a confirmed client believes, and only after silence.
        byte[] gone = { 0x0E, 0x01 };
        now += 2999;
        Assert(LayerIn(client, gone).Length == 0, "PeerNotFound believed too early");
        now += 1;
        Assert(LayerIn(client, 0x0E).Length == 0 && LayerIn(client, 0x0E, 0x00).Length == 0 &&
            LayerIn(client, 0x0E, 0x01, 0x00).Length == 0 && LayerIn(client, 0x4E, 0x01).Length == 0, "inexact PeerNotFound accepted");
        Assert(LayerIn(server, gone).Length == 0, "the server must never believe it");
        Assert(LayerIn(client, gone).SequenceEqual(gone), "PeerNotFound refused after silence");
        Assert(LayerIn(client, LayerOut(server, ping)).Length != 0 && LayerIn(client, gone).Length == 0, "a sealed frame must restart the silence");

        // A closed connection keeps its keys for resends, then an honest reconnect from the same port works.
        server.Retire(SecureRemote);
        Assert(LayerOut(server, ping).Length == ping.Length + 25 && LayerIn(server, LayerOut(client, ping)).SequenceEqual(ping), "retired keys must still work");
        Assert(LayerIn(server, ping).Length == 0, "retired: other open frames stay refused");
        Assert(LayerIn(server, connect).SequenceEqual(connect) && LayerOut(server, ping).SequenceEqual(ping), "retired: a connect request must start afresh");

        var (_, second) = SecurePair();
        server.Install(SecureRemote, second);
        Assert(!server.IsConfirmed(SecureRemote), "new keys inherited the old confirmation");
        server.Retire(SecureRemote);
        now += 9999;
        Assert(LayerOut(server, ping).Length == ping.Length + 25, "retired keys dropped early");
        now += 1;
        Assert(LayerOut(server, ping).SequenceEqual(ping), "retired keys must expire after 10 s");
    }

    private static void TestSecureLayerPlaintextGate()
    {
        // LiteNetLib keeps an early reliable packet and releases it once the gap closes. An open packet
        // planted with a future number would then be read after login, as if the player had sent it.
        var server = new SecurePacketLayer(true, () => 0);
        var client = new SecurePacketLayer(false, () => 0);
        byte[] Reliable(ushort sequence, byte channel = 2, byte flags = 0) =>
            new byte[] { (byte)(1 | flags), (byte)sequence, (byte)(sequence >> 8), channel, 77 };
        byte[] Merge(params byte[][] parts)
        {
            var bytes = new List<byte> { 12 };
            foreach (var part in parts) { bytes.Add((byte)part.Length); bytes.Add(0); bytes.AddRange(part); }
            return bytes.ToArray();
        }
        bool Passes(SecurePacketLayer layer, byte[] datagram) => LayerIn(layer, datagram).SequenceEqual(datagram);

        for (int round = 0; round < 2; round++)
        {
            Assert(Passes(server, Reliable(0)) && Passes(server, Reliable(1)), "HelloExt and SecureStart must pass");
            Assert(!Passes(server, Reliable(2)) && !Passes(server, Reliable(500)), "server took a future packet");
            Assert(Passes(client, Reliable(0)) && !Passes(client, Reliable(1)), "client must take only the offer");
            Assert(!Passes(server, Reliable(0, 6)) && !Passes(server, Reliable(0, 0)), "another channel or delivery passed");
            Assert(!Passes(server, Reliable(0, 2, 0x80)), "a fragment passed");
            Assert(Passes(server, Reliable(1, 2, 0x20)), "the connection number is not a flag to refuse");
            Assert(!Passes(server, new byte[] { 0, 77 }), "an unreliable packet passed");
            Assert(!Passes(server, new byte[] { 9, 0, 0, 0, 0 }) && !Passes(server, new byte[] { 10, 0, 0, 0, 0 }),
                "MTU probes without the frame overhead would overstate the path");
            byte[] ack = { 2, 0, 0, 2 }, ping = { 3, 1, 0 };
            Assert(Passes(server, Merge(ack, ping, Reliable(1))), "an honest merged packet was refused");
            Assert(!Passes(server, Merge(ack, Reliable(2))), "a future packet hid inside a merged one");
            Assert(!Passes(server, Merge(ack, Merge(Reliable(2)))), "nested merging passed");
            Assert(!Passes(server, new byte[] { 12, 200, 0, 1 }) && !Passes(server, new byte[] { 12, 5 }) &&
                !Passes(server, new byte[] { 1, 0 }), "a truncated packet passed");
            // The same rule holds between installing the keys and the first sealed frame.
            server.Install(SecureRemote, SecurePair().Server);
            client.Install(SecureRemote, SecurePair().Client);
        }
    }

    private static void TestSecureLayerUnknownFrame()
    {
        var (client, _) = SecurePair();
        Assert(LayerIn(new SecurePacketLayer(true, () => 0), SealFrame(client, 3, 1, 0)).SequenceEqual(new byte[] { 0x0E, 0x00 }),
            "the server must turn an unknown sealed frame into a question LiteNetLib answers");
        Assert(LayerIn(new SecurePacketLayer(true, () => 0), 0x1F).Length == 0, "a one-byte frame leaves no room for the answer");
        var other = new SecurePacketLayer(true, () => 0);
        other.Install(SecureRemote, SecurePair().Server);
        Assert(LayerIn(other, SealFrame(client, 3, 1, 0)).Length == 0 && !other.IsConfirmed(SecureRemote), "a frame under foreign keys was accepted");
        IPEndPoint everyone = null;
        byte[] data = new byte[30];
        int offset = 0, length = 5;
        other.ProcessOutBoundPacket(ref everyone, ref data, ref offset, ref length);
        Assert(offset == 0 && length == 5, "broadcast must stay open");
    }

    private static void TestSecureLayerLoopback()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var serverLayer = new SecurePacketLayer(true, () => clock.ElapsedMilliseconds);
        var clientLayer = new SecurePacketLayer(false, () => clock.ElapsedMilliseconds);
        var serverEvents = new EventBasedNetListener();
        var clientEvents = new EventBasedNetListener();
        int next = 0, unreliable = 0, wrong = 0;
        NetPeer serverPeer = null;
        serverEvents.ConnectionRequestEvent += r => r.Accept();
        serverEvents.PeerConnectedEvent += p => serverPeer = p;
        serverEvents.NetworkReceiveEvent += (p, r, c, m) =>
        {
            if (m == DeliveryMethod.Unreliable) unreliable++;
            else
            {
                int index = r.GetInt(), size = r.AvailableBytes;
                bool intact = index == next++ && size == SecureLoopSize(index);
                for (int i = 0; intact && i < size; i += 97) intact = r.RawData[r.Position + i] == (byte)(index + i);
                if (!intact) wrong++;
            }
            r.Recycle();
        };
        var server = new NetManager(serverEvents, serverLayer) { IPv6Enabled = false, DisconnectTimeout = 20000 };
        var client = new NetManager(clientEvents, clientLayer) { IPv6Enabled = false, DisconnectTimeout = 20000 };
        var open = new NetManager(new EventBasedNetListener()) { IPv6Enabled = false };
        try
        {
            Assert(server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0) && client.Start() && open.Start(), "socket start");
            var peer = client.Connect("127.0.0.1", server.LocalPort, "k");
            var plainPeer = open.Connect("127.0.0.1", server.LocalPort, "k");
            Assert(plainPeer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable) - peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable) == 25,
                "the frame overhead is not reserved");
            void Pump(Func<bool> done, string what)
            {
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (!done())
                {
                    Assert(wait.ElapsedMilliseconds < 20000, "timed out: " + what + " next=" + next + " unreliable=" + unreliable);
                    server.PollEvents();
                    client.PollEvents();
                    Thread.Sleep(1);
                }
            }
            Pump(() => serverPeer != null && peer.ConnectionState == ConnectionState.Connected, "connect");
            open.Stop();

            var (clientKeys, serverKeys) = SecurePair();
            clientLayer.Install(peer, clientKeys);
            // LiteNetLib passes its NetPeer as the endpoint on send, a plain IPEndPoint on receive.
            serverPeer = server.ConnectedPeerList.First(p => p.Port == client.LocalPort);
            serverLayer.Install(new IPEndPoint(serverPeer.Address, serverPeer.Port), serverKeys);
            Pump(() => clientLayer.IsConfirmed(peer) && serverLayer.IsConfirmed(serverPeer), "confirmation");

            var writer = new NetDataWriter();
            for (int i = 0; i < 2000; i++)
            {
                writer.Reset();
                writer.Put(i);
                int size = SecureLoopSize(i);
                var body = new byte[size];
                for (int k = 0; k < size; k++) body[k] = (byte)(i + k);
                writer.Put(body);
                peer.Send(writer, DeliveryMethod.ReliableOrdered);
                if (i % 4 == 0) peer.Send(new byte[peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable)], DeliveryMethod.Unreliable);
                if (i % 50 == 0) { server.PollEvents(); client.PollEvents(); }
            }
            Pump(() => next == 2000, "reliable traffic");
            Assert(wrong == 0, wrong + " reliable messages were damaged or out of order");
            Assert(unreliable > 0, "no unreliable packet arrived");
            Assert(server.Statistics != null && peer.Mtu > 0, "peer state");
        }
        finally
        {
            client.Stop();
            server.Stop();
            open.Stop();
        }
    }

    private static int SecureLoopSize(int index) => index % 100 == 0 ? 65536 : index % 700;
}
