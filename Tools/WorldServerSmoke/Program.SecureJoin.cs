using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunSecureJoinTests(string root)
    {
        Test("Secure join relay attack", () => TestSecureJoinRelayAttack(root));
        Test("Secure join offer tampering", TestSecureJoinOfferTampering);
        Test("Secure join replayed start", TestSecureJoinReplayedStart);
        Test("Secure join offer rotation", TestSecureJoinOfferRotation);
        Test("Secure join message framing", TestSecureJoinMessageFraming);
        Test("Secure join world switch keeps key, damaged key stops startup", () => TestSecureJoinKeyFile(root));
        Test("Secure join key stays out of backups", () => TestSecureJoinKeyNotInBackup(root));
        Test("Secure join no plaintext auth", () => TestSecureJoinNoPlaintextAuth(root));
        Test("Secure join old protocol", () => TestSecureJoinOldProtocol(root));
        Test("Secure join secrets on the wire", () => TestSecureJoinSecretsOnWire(root));
        Test("Secure join planted packets", () => TestSecureJoinPlantedPackets(root));
        Test("Secure join largest mod packet", () => TestSecureJoinLargestModPacket(root));
        Test("Secure join packet loss", () => TestSecureJoinPacketLoss(root));
        Test("Secure join server restart", () => TestSecureJoinServerRestart(root));
    }

    private sealed class SecureJoinWorld : IDisposable
    {
        internal readonly LiteNetLibWorldTransport Transport = new LiteNetLibWorldTransport(2, 45000);
        internal readonly WorldServerHost Host;
        internal readonly List<SecureUdpPath> Paths = new List<SecureUdpPath>();
        internal readonly List<TestUdpClient> Clients = new List<TestUdpClient>();

        internal SecureJoinWorld(string root, string name, Action<ServerConfig> configure = null, int port = 0)
        {
            var config = new ServerConfig { WorldId = name, Port = 0, MaxClients = 32 };
            configure?.Invoke(config);
            Assert(Transport.Start("127.0.0.1", port, 32), "bind " + name);
            Host = new WorldServerHost(Path.Combine(root, "secure-" + name), Transport, config);
        }

        internal TestUdpClient Client(int port, ClientIdentity id = null)
        {
            var client = new TestUdpClient(id);
            client.Net.DisconnectTimeout = 45000;
            Clients.Add(client);
            client.Connect(port, Host.Config.WorldId, "client");
            return client;
        }

        internal void Pump(Func<bool> done, int timeoutMs, string what)
        {
            var wait = Stopwatch.StartNew();
            while (!done())
            {
                Assert(wait.ElapsedMilliseconds < timeoutMs, "timed out: " + what);
                Host.Tick(Host.ClockMs);
                foreach (var client in Clients) client.Net.PollEvents();
                foreach (var path in Paths) path.Pump();
                Thread.Sleep(2);
            }
        }

        internal void Join(TestUdpClient client, string name = "Sailor")
        {
            Pump(() => client.Peer?.ConnectionState == ConnectionState.Connected, 10000, "connect");
            client.SendHello(Host.Config.WorldId, name, Host.Checkpoints.TemplateSha256);
            Pump(() => client.AssignedNetId != 0 || client.WasDisconnected, 10000, "login");
            Assert(client.AssignedNetId != 0, "login refused: " + client.LastRejectReason + " " + client.LastRejectDetail);
        }

        public void Dispose()
        {
            foreach (var client in Clients) client.Dispose();
            Host.Dispose();
            Transport.Dispose();
            foreach (var path in Paths) path.Dispose();
        }
    }

    private static void TestSecureJoinRelayAttack(string root)
    {
        var victim = IdentityCrypto.GenerateIdentity();
        using var world = new SecureJoinWorld(root, "relay-attack", c => c.AdminIds.Add(IdentityCrypto.ToHex(victim.PublicKey)));

        // The attacker talks to the real server, and shows the victim an offer built around that server's challenge.
        void Attack(uint round, Func<SecureOfferMsg, SecureOfferMsg> shownToVictim)
        {
            var attacker = world.Client(world.Transport.BoundPort);
            attacker.AutoCompleteChallenge = false;
            world.Pump(() => attacker.Peer?.ConnectionState == ConnectionState.Connected, 5000, "attacker connect");
            attacker.SendHello("relay-attack", "attacker", "");
            world.Pump(() => attacker.ReceivedAll.OfType<HelloExtAckMsg>().Any(), 5000, "attacker challenge");

            Assert(SecureHandshake.TryAcceptOffer(shownToVictim(attacker.Secure.Offer), out _, out _, out byte[] signedByVictim),
                "the victim must find the shown offer valid");
            attacker.Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = "relay-attack", PlayerName = "Victim",
                IdentityPubKey = victim.PublicKey,
                AuthSignature = IdentityCrypto.Sign(victim.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                    Protocol.Version, "relay-attack", victim.PublicKey, signedByVictim)),
            });
            world.Pump(() => attacker.WasDisconnected, 5000, "refusal " + round);
            Assert(attacker.AssignedNetId == 0 && attacker.LastRejectReason == RejectReason.SessionLocked &&
                attacker.LastRejectDetail == "Invalid Schnorr identity signature.", "stolen signature: " + attacker.LastRejectDetail);
        }

        var impostor = ServerIdentity.CreateTemporary();
        Attack(1, real => impostor.CreateOffer("relay-attack", real.Challenge, 0, out _));
        Attack(2, real => real);

        var honest = world.Client(world.Transport.BoundPort, victim);
        world.Join(honest);
    }

    private static SecureOfferMsg CopyOffer(SecureOfferMsg o) => new SecureOfferMsg
    {
        ServerPublicKey = (byte[])o.ServerPublicKey.Clone(), EphemeralPublicKey = (byte[])o.EphemeralPublicKey.Clone(),
        WorldId = o.WorldId, Signature = (byte[])o.Signature.Clone(), Challenge = (byte[])o.Challenge.Clone(),
    };

    private static void TestSecureJoinOfferTampering()
    {
        var server = ServerIdentity.CreateTemporary();
        var offer = server.CreateOffer("w", X25519.GeneratePrivateKey(), 0, out byte[] ephemeral);
        SecureSession accepted = null;
        byte[] serverTranscript = null;
        Assert(SecureHandshake.TryAcceptOffer(offer, out var start, out var client, out var clientTranscript) &&
            SecureHandshake.TryAcceptStart(offer, ephemeral, start, out accepted, out serverTranscript) &&
            clientTranscript.SequenceEqual(serverTranscript), "an honest exchange failed");
        Assert(OpenFrame(accepted, SealFrame(client, 3, 1)) != null && OpenFrame(client, SealFrame(accepted, 3, 1)) != null, "keys disagree");

        foreach (Action<SecureOfferMsg> change in new Action<SecureOfferMsg>[]
        {
            o => o.ServerPublicKey[5] ^= 1, o => o.EphemeralPublicKey[5] ^= 1, o => o.Signature[5] ^= 1, o => o.Signature[60] ^= 1,
            o => o.WorldId = "x", o => o.EphemeralPublicKey = new byte[32], o => o.ServerPublicKey = null, o => o.Challenge = new byte[31],
        })
        {
            var bad = CopyOffer(offer);
            change(bad);
            Assert(!SecureHandshake.TryAcceptOffer(bad, out var noStart, out var noSession, out var noTranscript) &&
                noStart == null && noSession == null && noTranscript == null, "a changed offer was accepted");
        }
        Assert(!SecureHandshake.TryAcceptOffer(null, out _, out _, out _), "null offer");
        Assert(!SecureHandshake.TryAcceptStart(offer, ephemeral, new SecureStartMsg { EphemeralPublicKey = new byte[32] }, out _, out _),
            "a start that forces a zero secret was accepted");

        // The challenge is not signed by the server; changing it must break the session instead.
        var moved = CopyOffer(offer);
        moved.Challenge[0] ^= 1;
        Assert(SecureHandshake.TryAcceptOffer(moved, out start, out client, out clientTranscript) &&
            SecureHandshake.TryAcceptStart(offer, ephemeral, start, out accepted, out serverTranscript) &&
            !clientTranscript.SequenceEqual(serverTranscript) && OpenFrame(client, SealFrame(accepted, 3, 1)) == null,
            "a changed challenge still produced a working session");
    }

    private static void TestSecureJoinReplayedStart()
    {
        var server = ServerIdentity.CreateTemporary();
        var first = server.CreateOffer("w", X25519.GeneratePrivateKey(), 0, out byte[] ephemeral);
        SecureSession session = null;
        Assert(SecureHandshake.TryAcceptOffer(first, out var recorded, out var client, out _) &&
            SecureHandshake.TryAcceptStart(first, ephemeral, recorded, out session, out _), "first login");
        byte[] frame = SealFrame(client, 3, 1, 2, 3);

        var second = server.CreateOffer("w", X25519.GeneratePrivateKey(), 60000, out byte[] sameEphemeral);
        Assert(ephemeral.SequenceEqual(sameEphemeral), "this test needs the shared ephemeral key");
        Assert(SecureHandshake.TryAcceptStart(second, sameEphemeral, recorded, out var replayed, out _), "replayed start");
        Assert(OpenFrame(replayed, frame) == null, "a recorded datagram opened in another connection");
        Assert(!SealFrame(session, 9, 9, 9, 9).SequenceEqual(SealFrame(replayed, 9, 9, 9, 9)),
            "the same counter under the same keys would leak the traffic");
    }

    private static void TestSecureJoinOfferRotation()
    {
        var server = ServerIdentity.CreateTemporary();
        byte[] challenge = X25519.GeneratePrivateKey();
        var first = server.CreateOffer("w", challenge, 0, out byte[] oldKey);
        var same = server.CreateOffer("w", challenge, 599999, out _);
        var next = server.CreateOffer("w", challenge, 600000, out _);
        Assert(first.Signature.SequenceEqual(same.Signature) && first.EphemeralPublicKey.SequenceEqual(same.EphemeralPublicKey),
            "the offer changed early: a signature per connection is too slow");
        Assert(!next.EphemeralPublicKey.SequenceEqual(first.EphemeralPublicKey) && next.ServerPublicKey.SequenceEqual(first.ServerPublicKey),
            "the temporary key was not replaced");
        Assert(SecureHandshake.TryAcceptOffer(first, out var start, out var client, out _) &&
            SecureHandshake.TryAcceptStart(first, oldKey, start, out var session, out _) &&
            OpenFrame(session, SealFrame(client, 3, 1)) != null, "a login started before the change must finish");
        Assert(SecureHandshake.TryAcceptOffer(server.CreateOffer("other", challenge, 600001, out _), out _, out _, out _),
            "another world name needs its own signature");
    }

    private static void TestSecureJoinMessageFraming()
    {
        var offer = ServerIdentity.CreateTemporary().CreateOffer("world-1", X25519.GeneratePrivateKey(), 0, out _);
        foreach (INetMessage message in new INetMessage[] { offer, new SecureStartMsg { EphemeralPublicKey = X25519.GeneratePrivateKey() } })
        {
            byte[] body = Protocol.Write(message).CopyData().Skip(1).ToArray();
            INetMessage Read(byte[] bytes) => Protocol.ReadBody(message.Type, new NetDataReader(bytes));
            var again = Read(body);
            Assert(Protocol.Write(again).CopyData().Skip(1).SequenceEqual(body), message.Type + " did not survive a round trip");
            foreach (byte[] bad in Enumerable.Range(0, body.Length).Select(n => body.Take(n).ToArray()).Append(body.Append((byte)0).ToArray()))
            {
                bool refused = false;
                try { refused = Read(bad) == null; } catch (Exception) { refused = true; }
                Assert(refused, message.Type + " accepted " + bad.Length + " of " + body.Length + " bytes");
            }
        }
    }

    private static (int Code, string Log) RunSecureSmokeBoot(string directory)
    {
        var options = new ServerCliOptions { BaseDir = directory, SmokeBoot = true, NoPause = true, BindOverride = "127.0.0.1" };
        TextWriter output = Console.Out, error = Console.Error;
        var log = new StringWriter();
        Console.SetOut(log);
        Console.SetError(log);
        try { return (DedicatedServerApp.Run(options, "0.20.0"), log.ToString()); }
        finally { Console.SetOut(output); Console.SetError(error); }
    }

    private static void TestSecureJoinKeyFile(string root)
    {
        string directory = Path.Combine(root, "secure-key-file");
        Directory.CreateDirectory(directory);
        string config = Path.Combine(directory, "server.config.json"), key = Path.Combine(directory, "server_identity.key");
        void Select(string world) => File.WriteAllText(config,
            "{\"WorldId\":\"" + Guid.NewGuid() + "\",\"WorldDirectory\":\"worlds/" + world + "\",\"BindAddress\":\"127.0.0.1\",\"Port\":0}");

        Select("one");
        var boot = RunSecureSmokeBoot(directory);
        Assert(boot.Code == 0 && File.Exists(key), "first start did not create the key: " + boot.Log);
        Assert(boot.Log.Contains("Server key: " + IdentityCrypto.ToHex(ServerIdentity.LoadOrCreate(key).PublicKey)), "the log does not show the key");
        byte[] created = File.ReadAllBytes(key);
        Select("two");
        Assert(RunSecureSmokeBoot(directory).Code == 0 && File.ReadAllBytes(key).SequenceEqual(created), "changing worlds changed the server key");
        Assert(ServerIdentity.LoadOrCreate(key).PublicKey.SequenceEqual(ServerIdentity.LoadOrCreate(key).PublicKey), "reload changed the key");
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert(File.GetUnixFileMode(key) == ownerOnly, "the key is readable by others");
            // Another local user may open the file the moment it appears.
            for (int i = 0; i < 300; i++)
            {
                string fresh = Path.Combine(directory, "fresh-" + i + ".key");
                using var watching = new System.Threading.ManualResetEventSlim();
                var firstSeen = System.Threading.Tasks.Task.Run(() =>
                {
                    watching.Set();
                    while (!File.Exists(fresh)) { }
                    return OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(fresh);
                });
                watching.Wait();
                ServerIdentity.LoadOrCreate(fresh);
                Assert(firstSeen.GetAwaiter().GetResult() == ownerOnly, "a new key was readable by others for a moment");
            }
            Assert(Directory.GetDirectories(directory, "fresh-*").Length == 0, "creating a key left a folder behind");
        }

        byte[] damaged = (byte[])created.Clone();
        damaged[damaged.Length / 2] ^= 1;
        foreach (byte[] content in new[] { damaged, new byte[0], created.Take(10).ToArray() })
        {
            File.WriteAllBytes(key, content);
            File.Delete(key + ".bak");
            string text = "";
            try { ServerIdentity.LoadOrCreate(key); } catch (InvalidDataException failure) { text = failure.Message; }
            Assert(text.Contains(key), "a damaged key must be refused with its path: " + text);
            boot = RunSecureSmokeBoot(directory);
            Assert(boot.Code != 0 && boot.Log.Contains(key), "the server must stop and name the damaged key: " + boot.Log);
            Assert(File.ReadAllBytes(key).SequenceEqual(content), "the damaged key was replaced");
        }
    }

    private static void TestSecureJoinKeyNotInBackup(string root)
    {
        // "--world <dir>" puts the config, and so the key, next to the checkpoints.
        using var world = new SecureJoinWorld(root, "key-backup");
        string directory = Path.Combine(root, "secure-key-backup");
        ServerIdentity.LoadOrCreate(Path.Combine(directory, "server_identity.key"));
        var errors = new List<string>();
        using (var backups = new WorldBackupService(world.Host, _ => { }, errors.Add)) backups.Request();
        Assert(errors.Count == 0, string.Join("; ", errors));
        string[] archives = Directory.GetFiles(directory, "*.zip", SearchOption.AllDirectories);
        Assert(archives.Length == 1, "expected one backup, found " + archives.Length);
        using var zip = ZipFile.OpenRead(archives[0]);
        Assert(zip.Entries.Count > 0 && !zip.Entries.Any(e => e.Name.Contains(".key")), "the server key reached a backup");
    }

    // A client without the packet layer, as before protocol 144.
    private static (RejectReason Reason, string Detail) PlainLogin(SecureJoinWorld world, params HelloExtMsg[] hellos)
    {
        var reason = RejectReason.None;
        string detail = null;
        var events = new EventBasedNetListener();
        events.PeerConnectedEvent += p =>
        {
            foreach (var hello in hellos) p.Send(Protocol.Write(hello), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
        };
        events.PeerDisconnectedEvent += (p, info) =>
        {
            detail = info.Reason.ToString();
            if (info.AdditionalData == null || info.AdditionalData.EndOfData) return;
            if (Protocol.ReadBody(Protocol.PeekType(info.AdditionalData), info.AdditionalData) is RejectMsg reject)
                (reason, detail) = (reject.Reason, reject.Detail);
        };
        var net = new NetManager(events) { ChannelsCount = PeerExt.ChannelCount, IPv6Enabled = false };
        Assert(net.Start(), "plain client start");
        try
        {
            net.Connect("127.0.0.1", world.Transport.BoundPort, LiteNetLibWorldTransport.ConnectionKey);
            world.Pump(() => { net.PollEvents(); return detail != null; }, 5000, "plain client refusal");
        }
        finally { net.Stop(); }
        return (reason, detail);
    }

    private static void TestSecureJoinNoPlaintextAuth(string root)
    {
        using var world = new SecureJoinWorld(root, "no-plaintext");
        var id = IdentityCrypto.GenerateIdentity();
        HelloExtMsg Hello(byte mode) => new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = mode, WorldId = "no-plaintext", IdentityPubKey = id.PublicKey,
            AuthSignature = mode == 0 ? null : IdentityCrypto.Sign(id.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, "no-plaintext", id.PublicKey, new byte[32])),
        };
        Assert(PlainLogin(world, Hello(1)).Reason == RejectReason.SessionLocked, "open login without a challenge");
        Assert(PlainLogin(world, Hello(0), Hello(1)).Reason == RejectReason.SessionLocked, "open login after the offer");
    }

    private static void TestSecureJoinOldProtocol(string root)
    {
        using var world = new SecureJoinWorld(root, "old-protocol");
        var (reason, detail) = PlainLogin(world, new HelloExtMsg { ProtocolVersion = 143, WorldId = "old-protocol", PlayerName = "Old" });
        Assert(reason == RejectReason.ProtocolMismatch && detail.Contains(Protocol.Version.ToString()) && detail.Contains("143"), "unclear version text: " + detail);
    }

    private static bool ContainsBytes(byte[] data, byte[] part) => data.AsSpan().IndexOf(part) >= 0;

    private static void TestSecureJoinSecretsOnWire(string root)
    {
        using var world = new SecureJoinWorld(root, "wire-secrets", c => { c.Passcode = "open-sesame-77"; c.AdminToken = "token-very-secret"; });
        var path = new SecureUdpPath(world.Transport.BoundPort);
        world.Paths.Add(path);
        var client = world.Client(path.Port);
        client.PendingPasscode = "open-sesame-77";
        world.Join(client, "Wilhelmina");
        client.Send(new ClientBootstrapReadyMsg { SceneLoadOk = true });
        world.Pump(() => client.CatchUpBarriers > 0, 5000, "world transfer");
        client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
        client.Send(new WorldAdminEnvelopeMsg
        {
            SubType = (ushort)WorldAdminSubType.StatusQuery, Payload = Encoding.UTF8.GetBytes("token:token-very-secret\n"),
        });
        world.Pump(() => client.ReceivedAdminReplies.Count > 0, 5000, "admin reply");
        Assert(!client.ReceivedAdminReplies[0].StartsWith("Unauthorized"), "the token did not arrive");

        var all = path.Captured.Select(d => d.Data).ToArray();
        Assert(all.Any(d => ContainsBytes(d, Encoding.UTF8.GetBytes("sailwind_coop"))), "the capture saw nothing");
        foreach (var (name, bytes) in new[]
        {
            ("passcode", Encoding.UTF8.GetBytes("open-sesame-77")), ("admin token", Encoding.UTF8.GetBytes("token-very-secret")),
            ("player name", Encoding.UTF8.GetBytes("Wilhelmina")), ("player key", client.Identity.PublicKey),
        })
            Assert(!all.Any(d => ContainsBytes(d, bytes)), name + " is visible on the wire");
        int lastOpen = path.Captured.FindLastIndex(d => d.Data[0] != 0x1F);
        int firstSealed = path.Captured.FindIndex(d => d.ToServer && d.Data[0] == 0x1F);
        Assert(firstSealed > 0 && path.Captured.Skip(firstSealed).Where(d => d.ToServer).All(d => d.Data[0] == 0x1F) &&
            path.Captured.Count - lastOpen > 10, "open datagrams continued after the exchange");
    }

    private static void TestSecureJoinPlantedPackets(string root)
    {
        var operatorId = IdentityCrypto.GenerateIdentity();
        using var world = new SecureJoinWorld(root, "planted", c => c.AdminIds.Add(IdentityCrypto.ToHex(operatorId.PublicKey)));
        var path = new SecureUdpPath(world.Transport.BoundPort);
        world.Paths.Add(path);
        var client = world.Client(path.Port, operatorId);
        world.Pump(() => client.Peer?.ConnectionState == ConnectionState.Connected && world.Host.ConnectedPeerCount == 1, 5000, "connect");
        byte[] command = Protocol.Write(new WorldAdminEnvelopeMsg
            { SubType = (ushort)WorldAdminSubType.PauseToggle, Payload = Encoding.UTF8.GetBytes("on") }).CopyData();
        // Numbers the real client will not use up during login, waiting for the gap to close.
        for (int round = 0; round < 2; round++)
            for (int sequence = 2; sequence < 30; sequence++)
                path.InjectToServer(new byte[] { 1, (byte)sequence, 0, 2 }.Concat(command).ToArray());
        world.Join(client);
        client.Send(new ClientBootstrapReadyMsg { SceneLoadOk = true });
        world.Pump(() => client.CatchUpBarriers > 0, 5000, "world transfer");
        client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
        for (int i = 0; i < 30; i++)
            client.Send(new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.StatusQuery, Payload = Encoding.UTF8.GetBytes("") });
        world.Pump(() => client.ReceivedAdminReplies.Count >= 30, 5000, "operator commands");
        Assert(!world.Host.IsPaused, "a packet planted before login ran as the operator");
    }

    private static void TestSecureJoinLargestModPacket(string root)
    {
        using var world = new SecureJoinWorld(root, "mod-packet");
        var client = world.Client(world.Transport.BoundPort);
        world.Join(client);
        var packet = new ModPacketUnreliableMsg
        {
            Flags = ModPacketUnreliableMsg.FlagHasProximityRange | ModPacketUnreliableMsg.FlagIncludeSelf | ModPacketUnreliableMsg.FlagRequireSchemaMatch,
            ModId = 1, MessageId = 1, ProximityMeters = 100, Payload = new byte[ModPacketUnreliableMsg.MaxPayloadBytes],
        };
        int size = Protocol.Write(packet).Length;
        Assert(client.Peer.Mtu <= 1024, "the path was already probed: " + client.Peer.Mtu);
        Assert(size <= client.Peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable), size + " bytes do not fit one datagram");
        long before = world.Transport.GetTraffic(MsgType.ModPacketUnreliable).ReceivedPackets;
        client.Send(packet, DeliveryMethod.Unreliable);
        world.Pump(() => world.Transport.GetTraffic(MsgType.ModPacketUnreliable).ReceivedPackets > before, 5000, "the largest mod packet");
    }

    private static void TestSecureJoinPacketLoss(string root)
    {
        using var world = new SecureJoinWorld(root, "loss");
        for (int i = 0; i < 20; i++)
        {
            var path = new SecureUdpPath(world.Transport.BoundPort, 0.2, 100 + i);
            world.Paths.Add(path);
            world.Client(path.Port);
        }
        var greeted = new HashSet<TestUdpClient>();
        world.Pump(() =>
        {
            foreach (var client in world.Clients)
                if (client.Peer?.ConnectionState == ConnectionState.Connected && greeted.Add(client))
                    client.SendHello("loss", "Lossy", world.Host.Checkpoints.TemplateSha256);
            Assert(!world.Clients.Any(c => c.WasDisconnected), "a login was dropped: " +
                string.Join(",", world.Clients.Select((c, i) => i + "=" + c.LastDisconnectReason + "/" + c.LastRejectDetail)));
            return world.Clients.All(c => c.AssignedNetId != 0);
        }, 40000, "logins over a lossy path");
    }

    private static void TestSecureJoinServerRestart(string root)
    {
        int port;
        SecureUdpPath path;
        TestUdpClient client;
        using (var first = new SecureJoinWorld(root, "restart-a"))
        {
            port = first.Transport.BoundPort;
            path = new SecureUdpPath(port);
            first.Paths.Add(path);
            client = first.Client(path.Port);
            first.Join(client);
            path.Blocked = true; // the farewell of an orderly stop must not reach the client
            first.Clients.Clear();
            first.Paths.Clear();
        }
        path.Pump(); // discards the farewell
        using var second = new SecureJoinWorld(root, "restart-b", port: port);
        second.Clients.Add(client);
        second.Paths.Add(path);
        path.Blocked = false;
        Assert(!client.WasDisconnected, "the client noticed before the new server started");
        second.Pump(() => client.WasDisconnected, 10000, "the client did not notice the restart");
        Assert(client.LastDisconnectReason == DisconnectReason.PeerNotFound, "unexpected reason " + client.LastDisconnectReason);
    }
}
