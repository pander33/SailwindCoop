using System;
using System.IO;

namespace SailwindCoop.Net
{
    // Exact selected player and vessel, never an inferred first owned ship.
    internal sealed class AdminPlayerMoveTarget
    {
        public Guid PlayerId, VesselId, NearPlayerId;
        public uint Generation;
        public int Port = -1;
    }

    internal static class AdminPlayerMoveWire
    {
        internal const string Action = "players.move.with.vessel";
        internal const string VesselsAction = "players.move.vessels";

        internal static byte[] Encode(AdminPlayerMoveTarget t)
        {
            Validate(t);
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            w.Write((byte)1); w.Write(t.PlayerId.ToByteArray()); w.Write(t.VesselId.ToByteArray());
            w.Write(t.Generation); w.Write(t.Port); w.Write(t.NearPlayerId.ToByteArray());
            return stream.ToArray();
        }

        internal static AdminPlayerMoveTarget Decode(byte[] payload)
        {
            if (payload == null || payload.Length != 57) throw new InvalidDataException("Invalid move target.");
            using var r = new BinaryReader(new MemoryStream(payload, false));
            if (r.ReadByte() != 1) throw new InvalidDataException("Unsupported move target.");
            var t = new AdminPlayerMoveTarget { PlayerId = new Guid(r.ReadBytes(16)), VesselId = new Guid(r.ReadBytes(16)),
                Generation = r.ReadUInt32(), Port = r.ReadInt32(), NearPlayerId = new Guid(r.ReadBytes(16)) };
            Validate(t);
            return t;
        }

        private static void Validate(AdminPlayerMoveTarget t)
        {
            if (t == null || t.PlayerId == Guid.Empty || t.VesselId == Guid.Empty || t.Generation == 0 ||
                t.Port < -1 || ((t.Port >= 0) == (t.NearPlayerId != Guid.Empty)) || t.NearPlayerId == t.PlayerId)
                throw new InvalidDataException("Invalid exact player, vessel or destination.");
        }

        // Reuse existing bounded query. Query is exact selected player GUID, not a text search.
        internal static byte[] EncodeVessels(Guid playerId, int offset = 0, int limit = AdminRosterWire.MaxRows)
        {
            if (playerId == Guid.Empty) throw new InvalidDataException("Invalid selected player.");
            return AdminRosterWire.EncodeQuery(offset, limit, playerId.ToString("N"));
        }
    }
}
