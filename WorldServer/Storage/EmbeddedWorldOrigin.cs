using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // Server-private provenance. Authentication and operator grants are separate.
    internal sealed class EmbeddedWorldOrigin
    {
        internal const string SidecarKey = "embedded:origin:v1";
        internal static bool IsReserved(string key) =>
            key != null && (key.StartsWith("embedded:", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, HostCrewRecord.Key, StringComparison.OrdinalIgnoreCase));

        internal static void RecordNew(WorldDatabase database, Guid playerId, string publicKey)
        {
            if (database == null || database.Sidecars.ContainsKey(SidecarKey) ||
                !TryCreate(database.WorldId, database.WorldEpoch, playerId, publicKey, out var origin))
                throw new InvalidDataException("Cannot record the Embedded world's original owner.");
            database.Sidecars.Add(SidecarKey, origin.Encode());
            HostCrewRecord.Record(database, playerId, Guid.Empty);
        }

        internal static EmbeddedWorldOrigin RequireExisting(WorldDatabase database, Guid playerId, string publicKey)
        {
            if (database == null || !database.Sidecars.TryGetValue(SidecarKey, out var bytes) ||
                !TryDecode(bytes, out var origin) ||
                !origin.Matches(database.WorldId, database.WorldEpoch, playerId, publicKey))
                throw new InvalidDataException("The selected world does not have a matching Embedded origin.");
            return origin;
        }
        private const uint Magic = 0x4749524f; // ORIG
        private const byte Version = 1;
        private const byte FreshEmbeddedWorld = 1;
        private const int PublicKeySize = 64;
        internal const int EncodedSize = 4 + 1 + 1 + 16 + 8 + 16 + PublicKeySize;

        internal Guid WorldId { get; }
        internal ulong Epoch { get; }
        internal Guid OwnerPlayerId { get; }
        internal string OwnerPublicKey { get; }

        private EmbeddedWorldOrigin(Guid worldId, ulong epoch, Guid playerId, string publicKey)
        {
            WorldId = worldId;
            Epoch = epoch;
            OwnerPlayerId = playerId;
            OwnerPublicKey = publicKey;
        }

        internal static bool TryCreate(string worldId, ulong epoch, Guid playerId, string publicKey,
            out EmbeddedWorldOrigin origin)
        {
            origin = null;
            if (worldId == null || worldId.Length != 32 || !Guid.TryParseExact(worldId, "N", out Guid id) ||
                id == Guid.Empty || !string.Equals(id.ToString("N"), worldId, StringComparison.Ordinal) ||
                epoch == 0 || !IsCanonicalOwner(playerId, publicKey)) return false;
            origin = new EmbeddedWorldOrigin(id, epoch, playerId, publicKey);
            return true;
        }

        private static bool IsCanonicalOwner(Guid playerId, string publicKey) =>
            playerId != Guid.Empty && publicKey != null && publicKey.Length == PublicKeySize &&
            IdentityStore.TryNormalizePersistentIdentifier(publicKey, out string canonical) &&
            string.Equals(canonical, publicKey, StringComparison.Ordinal) &&
            IdentityStore.TryDerivePlayerIdFromHexKey(publicKey, out Guid derived) && derived == playerId;

        internal bool Matches(string currentWorldId, ulong currentEpoch, Guid selectedPlayerId,
            string selectedPublicKey) =>
            Epoch == currentEpoch && OwnerPlayerId == selectedPlayerId &&
            string.Equals(WorldId.ToString("N"), currentWorldId, StringComparison.Ordinal) &&
            string.Equals(OwnerPublicKey, selectedPublicKey, StringComparison.Ordinal);

        internal byte[] Encode()
        {
            using var storage = new MemoryStream(EncodedSize);
            using var writer = new BinaryWriter(storage);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(FreshEmbeddedWorld);
            writer.Write(WorldId.ToByteArray());
            writer.Write(Epoch);
            writer.Write(OwnerPlayerId.ToByteArray());
            writer.Write(Encoding.ASCII.GetBytes(OwnerPublicKey));
            return storage.ToArray();
        }

        internal static bool TryDecode(byte[] payload, out EmbeddedWorldOrigin origin)
        {
            origin = null;
            if (payload == null || payload.Length != EncodedSize) return false;
            using var storage = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(storage);
            if (reader.ReadUInt32() != Magic || reader.ReadByte() != Version ||
                reader.ReadByte() != FreshEmbeddedWorld) return false;
            Guid worldId = new Guid(reader.ReadBytes(16));
            ulong epoch = reader.ReadUInt64();
            Guid playerId = new Guid(reader.ReadBytes(16));
            string publicKey = Encoding.ASCII.GetString(reader.ReadBytes(PublicKeySize));
            return TryCreate(worldId.ToString("N"), epoch, playerId, publicKey, out origin);
        }
    }
}
