using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Private optional payload of a normal LiteNetLib disconnect datagram.
    // Classic ignores it; it has no new protocol message and no client identity fields.
    internal static class CharacterDepartureWire
    {
        private const uint MagicV1 = 0x31524453;
        private const uint MagicV2 = 0x32524453; // SDR2: only after native recovery negotiation.
        private const uint MagicV3 = 0x33524453; // SDR3: only after native consumption negotiation.
        private const uint MagicV4 = 0x34524453; // SDR4: includes a private native mushroom progress sample.
        private const int Bytes = sizeof(uint) + PlayerCharacterStateMsg.WireBytes;
        private const int StampedBytes = Bytes + 3 * sizeof(ulong) + sizeof(uint);

        internal static byte[] Write(PlayerCharacterStateMsg state)
        {
            var writer = new NetDataWriter();
            if (state.RecoveryEpoch != 0)
            {
                if (state.RecoverySession == 0 || state.RecoverySequence == 0)
                    throw new InvalidDataException("Missing terminal recovery stamp.");
                writer.Put(MagicV2);
                writer.Put(state.RecoveryEpoch);
                writer.Put(state.RecoverySession);
                writer.Put(state.RecoveryOperation);
                writer.Put(state.RecoverySequence);
            }
            else if (state.ConsumeEpoch != 0)
            {
                if (state.ConsumeSession == 0 || state.ConsumeSequence == 0)
                    throw new InvalidDataException("Missing terminal consumption stamp.");
                writer.Put(state.MushroomOperation == 0 ? MagicV3 : MagicV4);
                writer.Put(state.ConsumeEpoch); writer.Put(state.ConsumeSession);
                writer.Put(state.ConsumeOperation); writer.Put(state.ConsumeSequence);
                if (state.MushroomOperation != 0)
                {
                    writer.Put(state.MushroomOperation);
                    writer.Put(state.MushroomRemaining);
                }
            }
            else writer.Put(MagicV1);
            state.SerializeCore(writer); // The fixed terminal profile never reports reputation acknowledgements.
            return writer.CopyData();
        }

        internal static bool TryRead(NetDataReader reader, out PlayerCharacterStateMsg state)
        {
            state = null;
            if (reader == null) return false;
            bool progress = reader.AvailableBytes == StampedBytes + NativeMushroomDose.ProgressBytes;
            bool stamped = progress || reader.AvailableBytes == StampedBytes;
            if (!stamped && reader.AvailableBytes != Bytes) return false;
            uint magic = reader.GetUInt();
            if (progress ? magic != MagicV4 : stamped ? magic != MagicV2 && magic != MagicV3 : magic != MagicV1) return false;
            try
            {
                ulong epoch = 0, session = 0, operation = 0;
                uint sequence = 0;
                if (stamped)
                {
                    epoch = reader.GetULong();
                    session = reader.GetULong();
                    operation = reader.GetULong();
                    sequence = reader.GetUInt();
                    if (epoch == 0 || session == 0 || sequence == 0) return false;
                }
                ulong mushroom = progress ? reader.GetULong() : 0;
                float remaining = progress ? reader.GetFloat() : 0;
                if (progress && (mushroom == 0 || !NativeMushroomDose.ValidProgress(mushroom, remaining))) return false;
                var parsed = new PlayerCharacterStateMsg();
                parsed.Deserialize(reader);
                parsed.MushroomOperation = mushroom; parsed.MushroomRemaining = remaining;
                if (magic == MagicV3 || magic == MagicV4)
                {
                    parsed.ConsumeEpoch = epoch; parsed.ConsumeSession = session;
                    parsed.ConsumeOperation = operation; parsed.ConsumeSequence = sequence;
                }
                else
                {
                    parsed.RecoveryEpoch = epoch; parsed.RecoverySession = session;
                    parsed.RecoveryOperation = operation; parsed.RecoverySequence = sequence;
                }
                state = parsed;
                return true;
            }
            catch (InvalidDataException) { return false; }
        }
    }
}
