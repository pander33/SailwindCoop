using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Private optional payload of a normal LiteNetLib disconnect datagram.
    // Classic ignores it; it has no new protocol message and no client identity fields.
    internal static class CharacterDepartureWire
    {
        private const uint MagicV1 = 0x31524453;
        private const int Bytes = sizeof(uint) + PlayerCharacterStateMsg.WireBytes;

        internal static byte[] Write(PlayerCharacterStateMsg state)
        {
            var writer = new NetDataWriter();
            writer.Put(MagicV1);
            state.SerializeCore(writer); // The fixed terminal profile never reports reputation acknowledgements.
            return writer.CopyData();
        }

        internal static bool TryRead(NetDataReader reader, out PlayerCharacterStateMsg state)
        {
            state = null;
            if (reader == null || reader.AvailableBytes != Bytes || reader.GetUInt() != MagicV1)
                return false;
            try
            {
                var parsed = new PlayerCharacterStateMsg();
                parsed.Deserialize(reader);
                state = parsed;
                return true;
            }
            catch (InvalidDataException) { return false; }
        }
    }
}
