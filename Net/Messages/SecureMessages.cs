using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // The only two messages between the open HelloExt and the encrypted connection (protocol 144).
    public sealed class SecureOfferMsg : INetMessage
    {
        public byte[] ServerPublicKey = new byte[32];
        public byte[] EphemeralPublicKey = new byte[32];
        public string WorldId = "";
        public byte[] Signature = new byte[64];
        public byte[] Challenge = new byte[32];

        public MsgType Type => MsgType.SecureOffer;

        public void Serialize(NetDataWriter w)
        {
            PutFixed(w, ServerPublicKey, 32);
            PutFixed(w, EphemeralPublicKey, 32);
            BubbleWire.PutBoundedString(w, WorldId, BubbleWire.MaxSmallStringChars);
            PutFixed(w, Signature, 64);
            PutFixed(w, Challenge, 32);
        }

        public void Deserialize(NetDataReader r)
        {
            ServerPublicKey = GetFixed(r, 32);
            EphemeralPublicKey = GetFixed(r, 32);
            WorldId = BubbleWire.ReadBoundedString(r, BubbleWire.MaxSmallStringChars);
            Signature = GetFixed(r, 64);
            Challenge = GetFixed(r, 32);
            RequireEnd(r);
        }

        internal static void PutFixed(NetDataWriter w, byte[] value, int length)
        {
            if (value == null || value.Length != length) throw new InvalidDataException("Expected " + length + " bytes.");
            w.Put(value);
        }

        internal static byte[] GetFixed(NetDataReader r, int length)
        {
            if (r.AvailableBytes < length) throw new InvalidDataException("Truncated key exchange message.");
            var value = new byte[length];
            r.GetBytes(value, length);
            return value;
        }

        internal static void RequireEnd(NetDataReader r)
        {
            if (r.AvailableBytes != 0) throw new InvalidDataException("Unexpected data after a key exchange message.");
        }
    }

    public sealed class SecureStartMsg : INetMessage
    {
        public byte[] EphemeralPublicKey = new byte[32];

        public MsgType Type => MsgType.SecureStart;

        public void Serialize(NetDataWriter w) => SecureOfferMsg.PutFixed(w, EphemeralPublicKey, 32);

        public void Deserialize(NetDataReader r)
        {
            EphemeralPublicKey = SecureOfferMsg.GetFixed(r, 32);
            SecureOfferMsg.RequireEnd(r);
        }
    }
}
