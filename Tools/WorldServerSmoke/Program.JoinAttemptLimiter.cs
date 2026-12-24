using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunJoinAttemptLimiterTests(string tempRoot)
    {
        Test("Secure limiter counts by address", TestJoinAttemptLimiterAddresses);
        Test("Secure limiter guards join and admin token", () => TestJoinAttemptLimiterGuards(tempRoot));
        Test("Secure pending logins per address", () => TestPendingLoginsPerAddress(tempRoot));
    }

    private static void TestJoinAttemptLimiterAddresses()
    {
        var l = new JoinAttemptLimiter();
        for (int i = 0; i < 5; i++)
        {
            Assert(!l.IsBlocked("203.0.113.7:1000", 0), "blocked early");
            l.RecordFailure("203.0.113.7:" + (1000 + i), 0);
        }
        Assert(l.IsBlocked("203.0.113.7:9999", 599999), "port must not matter");
        Assert(l.IsBlocked("[::ffff:203.0.113.7]:9999", 1), "an IPv4-mapped address is the same address");
        Assert(!l.IsBlocked("203.0.113.7:9999", 600000), "window ends");
        Assert(!l.IsBlocked("203.0.113.8:1000", 1), "other address");

        for (int i = 0; i < 5; i++) l.RecordFailure("[2001:db8:1:2::" + (i + 1) + "]:5", 0);
        Assert(l.IsBlocked("[2001:db8:1:2:ffff::1]:5", 1), "IPv6 counts by /64");
        Assert(!l.IsBlocked("[2001:db8:1:3::1]:5", 1), "another /64");

        // The text a real connection produces: every reconnect has a new port.
        string Remote(string address, int port) => LiteNetLibWorldTransport.FormatEndpoint(new IPEndPoint(IPAddress.Parse(address), port));
        for (int i = 0; i < 5; i++) l.RecordFailure(Remote("2001:db8:1:4::7", 50001 + i), 0);
        Assert(l.IsBlocked(Remote("2001:db8:1:4::7", 50099), 1), "the port of an IPv6 connection must not matter");
        for (int i = 0; i < 5; i++) l.RecordFailure(Remote("::1", 50001 + i), 0);
        Assert(!l.IsBlocked(Remote("::1", 50001), 1), "IPv6 loopback is exempt");
        Assert(Remote("203.0.113.7", 1000) == "203.0.113.7:1000", "IPv4 text changed");

        for (int i = 0; i < 9; i++) l.RecordFailure("127.0.0.1:" + i, 0);
        Assert(!l.IsBlocked("127.0.0.1:1", 1), "loopback is exempt");

        for (int i = 0; i < 4; i++) l.RecordFailure("203.0.113.9:1", 0);
        l.RecordSuccess("203.0.113.9:2");
        l.RecordFailure("203.0.113.9:3", 0);
        Assert(!l.IsBlocked("203.0.113.9:1", 1), "success clears earlier failures");

        // Filling the table with other addresses drops the oldest record, never the newest.
        for (int i = 0; i < 5; i++) l.RecordFailure("198.51.100.1:1", 10);
        for (int i = 0; i < JoinAttemptLimiter.MaxTracked - 1; i++)
            l.RecordFailure("10." + (i >> 16) + "." + ((i >> 8) & 255) + "." + (i & 255) + ":1", 11);
        Assert(l.IsBlocked("198.51.100.1:1", 12), "newer addresses evicted a record that still fits");
        l.RecordFailure("192.0.2.1:1", 12);
        Assert(!l.IsBlocked("198.51.100.1:1", 12), "table must stay bounded");
    }

    private static void TestJoinAttemptLimiterGuards(string tempRoot)
    {
        var operatorId = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig { WorldId = "limiter", Port = 0, Passcode = "right-pass", AdminToken = "right-token" };
        config.AdminIds.Add(IdentityCrypto.ToHex(operatorId.PublicKey));
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "limiter"), transport, config);

        // Returns the rejection text, or null when the login was accepted.
        string Join(uint sid, string endpoint, string passcode, ClientIdentity id = null)
        {
            id = id ?? IdentityCrypto.GenerateIdentity();
            host.OnPeerConnected(sid, endpoint);
            SendModWireMsg(host, sid, new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = "limiter" });
            var ack = (HelloExtAckMsg)transport.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Msg;
            SendModWireMsg(host, sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = "limiter",
                PlayerName = "Sailor" + sid,
                IdentityPubKey = id.PublicKey,
                Passcode = passcode,
                AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                    Protocol.Version, "limiter", id.PublicKey, ack.ChallengeOrAck)),
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            });
            var refused = transport.Disconnects.Where(d => d.SessionId == sid).ToArray();
            if (refused.Length == 0) return null;
            Assert(refused[0].Reason == RejectReason.SessionLocked, "unexpected reject reason " + refused[0].Reason);
            return refused[0].Detail;
        }
        void FinishJoin(uint sid)
        {
            SendModWireMsg(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            SendModWireMsg(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, SceneLoadOk = true });
            var barrier = (CatchUpBarrierMsg)transport.Sent.Last(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg;
            SendModWireMsg(host, sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
        }
        string Status(uint sid, string token)
        {
            int before = transport.Sent.Count;
            SendModWireMsg(host, sid, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.StatusQuery,
                Payload = Encoding.UTF8.GetBytes("token:" + token + "\n"),
            });
            return Encoding.UTF8.GetString(transport.Sent.Skip(before).Where(p => p.SessionId == sid)
                .Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>().Single().Payload);
        }

        const string home = "203.0.113.50:";
        const string limited = "Too many failed attempts from this address. Try again in 10 minutes.";
        Assert(Join(1, home + 1, "right-pass") == null, "valid login refused");
        FinishJoin(1);
        Assert(Join(2, home + 2, "right-pass", operatorId) == null, "operator login refused");
        FinishJoin(2);

        // A client without a stored passcode sends an empty one first; that is a question, not a guess.
        for (uint i = 0; i < 6; i++)
            Assert(Join(10 + i, home + (10 + i), "") == "Invalid server passcode.", "empty passcode must keep prompting");
        for (uint i = 0; i < 5; i++)
            Assert(Join(20 + i, home + (20 + i), "guess" + i) == "Invalid server passcode.", "wrong passcode text changed");
        Assert(Join(30, home + 30, "right-pass") == limited, "sixth attempt must be refused even with the right passcode");
        Assert(limited.IndexOf("passcode", StringComparison.OrdinalIgnoreCase) < 0, "the client reopens its prompt on that word");
        Assert(Join(31, "203.0.113.51:1", "right-pass") == null, "another address was blocked");
        Assert(!transport.Disconnects.Any(d => d.SessionId == 1 || d.SessionId == 2), "a playing neighbour was dropped");

        Assert(!Status(1, "right-token").StartsWith("Unauthorized"), "passcode failures must not block the admin token");
        for (int i = 0; i < 5; i++)
            Assert(Status(1, "wrong" + i).StartsWith("Unauthorized"), "wrong token was accepted");
        Assert(Status(1, "right-token") == limited, "token guessing was not limited");
        string byIdentity = Status(2, "right-token");
        Assert(byIdentity != limited && !byIdentity.StartsWith("Unauthorized"), "an operator from AdminIds was blocked");
    }

    private static void TestPendingLoginsPerAddress(string tempRoot)
    {
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "pending-logins"), transport,
            new ServerConfig { WorldId = "pending", Port = 0, MaxClients = 16 });
        bool Refused(uint sid) => transport.Disconnects.Any(d => d.SessionId == sid);

        for (uint i = 1; i <= 5; i++) host.OnPeerConnected(i, "203.0.113.50:" + (1000 + i));
        Assert(Enumerable.Range(1, 4).All(i => !Refused((uint)i)), "four logins at once from one home must work");
        Assert(Refused(5) && transport.Disconnects.Single(d => d.SessionId == 5).Reason == RejectReason.ServerFull,
            "one address took a fifth place among unfinished logins");
        host.OnPeerConnected(6, "203.0.113.51:1");
        Assert(!Refused(6), "another address must still get in");

        for (uint i = 0; i < 5; i++) host.OnPeerConnected(10 + i, "[2001:db8:1:2::" + (i + 1) + "]:1");
        Assert(!Refused(13) && Refused(14), "IPv6 counts by /64");
        for (uint i = 0; i < 6; i++) host.OnPeerConnected(20 + i, "127.0.0.1:" + (2000 + i));
        Assert(!Refused(25), "guests over Steam Relay share the loopback address");

        host.OnPeerDisconnected(1, "left");
        host.OnPeerConnected(30, "203.0.113.50:2000");
        Assert(!Refused(30), "a finished connection must free its place");
    }
}
