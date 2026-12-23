using System;
using System.Linq;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static readonly IPEndPoint SecureServerAddress = new IPEndPoint(IPAddress.Loopback, 7777);

    private static void RunSecureClientLoginTests()
    {
        Test("Secure client refuses an open login", TestSecureClientOpenLogin);
        Test("Secure client refuses a bad offer", TestSecureClientBadOffer);
        Test("Secure client first message", TestSecureClientFirstMessage);
        Test("Secure client key gate", TestSecureClientKeyGate);
        Test("Secure client checks the challenge", TestSecureClientChallenge);
    }

    private static void TestSecureClientOpenLogin()
    {
        // None of these may be acted on before the key exchange, and only the server's farewell is readable.
        foreach (INetMessage message in new INetMessage[] { new HelloExtAckMsg { WorldId = "w", ChallengeOrAck = new byte[32] }, new ModManifestMsg(), new SpawnGrantMsg() })
        {
            var login = new SecureClientLogin();
            Assert(login.Receive(SecureServerAddress, message, null, out var reply) == SecureClientLogin.ChannelMissing &&
                reply == null && login.Transcript == null, message.Type + " was accepted before the key exchange");
        }
        foreach (INetMessage message in new INetMessage[] { new RejectMsg { Detail = "Protocol mismatch" }, new DisconnectMsg { Reason = "full" } })
            Assert(new SecureClientLogin().Receive(SecureServerAddress, message, null, out _) == null, message.Type + " hides the server's reason");
    }

    private static void TestSecureClientBadOffer()
    {
        var bad = ServerIdentity.CreateTemporary().CreateOffer("w", X25519.GeneratePrivateKey(), 0, out _);
        bad.WorldId = "x";
        var login = new SecureClientLogin();
        bool asked = false;
        Assert(login.Receive(SecureServerAddress, bad, _ => asked = true, out var reply) == SecureClientLogin.OfferInvalid &&
            reply == null && login.ServerPublicKey == null && !asked, "a key without a valid signature must not reach the player");
    }

    private static void TestSecureClientFirstMessage()
    {
        byte[] sent = Protocol.Write(SecureClientLogin.FirstHello()).CopyData();
        byte[] expected = Protocol.Write(new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 0 }).CopyData();
        Assert(sent.SequenceEqual(expected), "the open message must carry the version only");
        Assert(sent.Length < 900, "the open message must fit one datagram");
    }

    private static void TestSecureClientKeyGate()
    {
        var server = ServerIdentity.CreateTemporary();
        var offer = server.CreateOffer("w", X25519.GeneratePrivateKey(), 0, out byte[] ephemeral);
        var refused = new SecureClientLogin();
        byte[] seen = null;
        Assert(refused.Receive(SecureServerAddress, offer, key => { seen = key; return false; }, out var reply) == SecureClientLogin.ServerKeyRefused &&
            reply == null && refused.Transcript == null, "a refused key must send nothing");
        Assert(seen.SequenceEqual(server.PublicKey) && refused.ServerPublicKey.SequenceEqual(server.PublicKey), "the refused key must be known to the menu");

        var accepted = new SecureClientLogin();
        Assert(accepted.Receive(SecureServerAddress, offer, _ => true, out var start) == null && start != null, "an accepted key");
        Assert(SecureHandshake.TryAcceptStart(offer, ephemeral, start, out _, out byte[] transcript) &&
            transcript.SequenceEqual(accepted.Transcript), "the player must sign what the server saw");
        Assert(accepted.Receive(SecureServerAddress, offer, _ => true, out var again) == null && again == null, "one connection exchanges keys once");
    }

    private static void TestSecureClientChallenge()
    {
        var offer = ServerIdentity.CreateTemporary().CreateOffer("w", X25519.GeneratePrivateKey(), 0, out _);
        HelloExtAckMsg Ack(string world, byte[] challenge) => new HelloExtAckMsg { Mode = 0, WorldId = world, ChallengeOrAck = challenge };
        foreach (var (ack, expected) in new[]
        {
            (Ack("w", offer.Challenge), null), (Ack("x", offer.Challenge), SecureClientLogin.OfferInvalid),
            (Ack("w", new byte[32]), SecureClientLogin.OfferInvalid), (Ack("w", null), SecureClientLogin.OfferInvalid),
        })
        {
            var login = new SecureClientLogin();
            login.Receive(SecureServerAddress, offer, null, out _);
            Assert(login.Receive(SecureServerAddress, ack, null, out _) == expected, "the encrypted answer must match the signed offer");
        }
    }
}
