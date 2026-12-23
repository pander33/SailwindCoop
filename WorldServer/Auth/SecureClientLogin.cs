using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;

namespace SailwindCoop.WorldServer
{
    // The client half of the encrypted login, one per connection. It has no Unity calls, so the server tests run it too.
    internal sealed class SecureClientLogin
    {
        internal const string ChannelMissing = "secure-channel-missing";
        internal const string OfferInvalid = "secure-offer-invalid";
        internal const string ServerKeyRefused = "server-key-refused";

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private SecureOfferMsg _offer;

        internal readonly SecurePacketLayer Layer;
        internal byte[] ServerPublicKey { get; private set; }

        // What the player signs. Null until the key exchange is done.
        internal byte[] Transcript { get; private set; }

        internal SecureClientLogin() => Layer = new SecurePacketLayer(false, () => _clock.ElapsedMilliseconds);

        // The only open message of the client. Name, key and mods follow encrypted.
        internal static HelloExtMsg FirstHello() => new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 0 };

        // Returns the reason to stop the login, or null. A reply must be sent as it is, right away.
        internal string Receive(IPEndPoint server, INetMessage message, Func<byte[], bool> keyGate, out SecureStartMsg reply)
        {
            reply = null;
            if (message is SecureOfferMsg offer)
            {
                if (_offer != null) return null;
                if (!SecureHandshake.TryAcceptOffer(offer, out var start, out var session, out byte[] transcript)) return OfferInvalid;
                _offer = offer;
                ServerPublicKey = offer.ServerPublicKey;
                if (keyGate != null && !keyGate(offer.ServerPublicKey)) return ServerKeyRefused;
                // Before the reply: the answer to it is already encrypted.
                Layer.Install(server, session);
                Transcript = transcript;
                reply = start;
                return null;
            }
            if (Transcript == null) return message is RejectMsg || message is DisconnectMsg ? null : ChannelMissing;
            if (message is HelloExtAckMsg ack && ack.Mode == 0 &&
                (ack.WorldId != _offer.WorldId || ack.ChallengeOrAck == null || !ack.ChallengeOrAck.SequenceEqual(_offer.Challenge)))
                return OfferInvalid;
            return null;
        }
    }
}
