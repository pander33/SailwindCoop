using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Net.Secure;

namespace SailwindCoop.WorldServer
{
    // X25519 exchange signed by the server's permanent key. The transcript covers everything both sides saw,
    // including the per-connection challenge, and the player signs it instead of the challenge alone.
    internal static class SecureHandshake
    {
        private static readonly byte[] ClientToServer = Encoding.ASCII.GetBytes("SWC1 c2s");
        private static readonly byte[] ServerToClient = Encoding.ASCII.GetBytes("SWC1 s2c");

        internal static byte[] ServerPayload(string worldId, byte[] serverKey, byte[] serverEphemeral) =>
            Hash("SWC-SERVER-v1", worldId, serverKey, serverEphemeral);

        internal static bool TryAcceptOffer(SecureOfferMsg offer, out SecureStartMsg start, out SecureSession session, out byte[] transcript)
        {
            start = null;
            session = null;
            transcript = null;
            if (!IsWellFormed(offer) || !IdentityCrypto.Verify(offer.ServerPublicKey,
                ServerPayload(offer.WorldId, offer.ServerPublicKey, offer.EphemeralPublicKey), offer.Signature)) return false;
            byte[] ephemeral = X25519.GeneratePrivateKey();
            var reply = new SecureStartMsg { EphemeralPublicKey = X25519.PublicKey(ephemeral) };
            bool agreed = TryDerive(offer, ephemeral, offer.EphemeralPublicKey, reply.EphemeralPublicKey, false, out session, out transcript);
            Array.Clear(ephemeral, 0, ephemeral.Length);
            if (agreed) start = reply;
            return agreed;
        }

        internal static bool TryAcceptStart(SecureOfferMsg offer, byte[] ephemeralPrivate, SecureStartMsg start,
            out SecureSession session, out byte[] transcript)
        {
            session = null;
            transcript = null;
            return IsWellFormed(offer) && start?.EphemeralPublicKey?.Length == X25519.KeyLength &&
                TryDerive(offer, ephemeralPrivate, start.EphemeralPublicKey, start.EphemeralPublicKey, true, out session, out transcript);
        }

        private static bool IsWellFormed(SecureOfferMsg offer) =>
            offer?.ServerPublicKey?.Length == 32 && offer.EphemeralPublicKey?.Length == 32 &&
            offer.Signature?.Length == 64 && offer.Challenge?.Length == 32;

        private static bool TryDerive(SecureOfferMsg offer, byte[] ownPrivate, byte[] peerPublic, byte[] clientEphemeral, bool isServer,
            out SecureSession session, out byte[] transcript)
        {
            session = null;
            transcript = null;
            if (!X25519.TryShared(ownPrivate, peerPublic, out byte[] shared)) return false;
            transcript = Hash("SWC-SECURE-v1", offer.WorldId, offer.ServerPublicKey, offer.EphemeralPublicKey, offer.Challenge, clientEphemeral);
            byte[] up = Hkdf.Sha256(shared, transcript, ClientToServer, 32);
            byte[] down = Hkdf.Sha256(shared, transcript, ServerToClient, 32);
            Array.Clear(shared, 0, shared.Length);
            session = isServer ? new SecureSession(down, up) : new SecureSession(up, down);
            return true;
        }

        private static byte[] Hash(string label, string worldId, params byte[][] parts)
        {
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data)) // little-endian on every platform
            using (var sha = SHA256.Create())
            {
                byte[] world = Encoding.UTF8.GetBytes(worldId ?? "");
                writer.Write(Encoding.ASCII.GetBytes(label));
                writer.Write(Protocol.Version);
                writer.Write(world.Length);
                writer.Write(world);
                foreach (byte[] part in parts) writer.Write(part);
                writer.Flush();
                return sha.ComputeHash(data.ToArray());
            }
        }
    }

    // Implemented only by a real network transport. In-memory transports keep the open login.
    internal interface ISecureWorldTransport
    {
        SecureOfferMsg CreateOffer(string worldId, byte[] challenge, out byte[] ephemeralPrivate);
        bool InstallSession(uint sessionId, SecureSession session);
        bool IsConfirmed(uint sessionId);
    }
}
