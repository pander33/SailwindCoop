using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed class JoinBootstrapData
    {
        public string WorldId = "";
        public int SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        public ulong WorldEpoch = 1UL;
        public long BaselineTick;
        public int GameDay = 1;
        public float TimeOfDay = 10.0f;
        public uint DomainRevision = 1;
        public PlayerRecord Player = new PlayerRecord();
        internal NativeMushroomDose MushroomDose;
        public List<VesselRecord> Vessels = new List<VesselRecord>();
        public List<ItemRecord> Items = new List<ItemRecord>();
        internal bool IncludeEoConditions;
        public ushort[] AllPurchasedHouses = Array.Empty<ushort>();
        public ushort[] PlayerCrewHouses = Array.Empty<ushort>();
        public Guid[] AllPurchasedHouseCrewIds = Array.Empty<Guid>();
    }

    /// <summary>
    /// Shared binary codec ("JBOT" 0x4A424F54) for JoinBootstrap payloads.
    /// Compiled into both headless net10.0 WorldServer and Unity net46 client.
    /// </summary>
    public static class JoinBootstrapCodec
    {
        public const uint Magic = 0x4A424F54u;
        public const int MaxVessels = WorldDatabase.MaxVesselRecords;
        // JBOT already has Int32 counts. Never send more than LegacyMaxItems without an explicit peer offer.
        public const int LegacyMaxItems = 65536;
        public const int MaxItems = 262144;
        public const int MaxPackedBytes = 128 * 1024 * 1024;
        public const int MaxRawBytes = 256 * 1024 * 1024;
        private const int MinItemBytes = 167; // schema 1 with all strings empty; subsequent layouts only append fields.
        internal static int ItemLimit(bool largeWorld) => largeWorld ? MaxItems : LegacyMaxItems;
        internal static void RequireItemCount(int count, int limit)
        {
            if (count > limit) throw new BootstrapLimitException("World snapshot exceeds the " + limit +
                (limit == LegacyMaxItems ? "-item limit of this client. Update SailwindCoop to join this world." :
                                           "-item limit. No partial snapshot was sent."));
        }
        public const int MaxHouses = VesselLifecycleStateMsg.MaxHouses;
        private const uint MushroomDoseTag = 0x31304d4eu; // NM01; precedes the optional EO item trailer.

        public static byte[] Encode(JoinBootstrapData data) => EncodeForPeer(data, true);

        internal static byte[] EncodeForPeer(JoinBootstrapData data, bool largeWorld)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            RequireItemCount(data.Items?.Count ?? 0, ItemLimit(largeWorld));
            using (var ms = new BoundedBootstrapWriter(MaxRawBytes))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                bw.Write(Magic);
                bw.Write(data.SchemaVersion);
                bw.Write(data.WorldId ?? "");
                bw.Write(data.BaselineTick);
                bw.Write(data.GameDay);
                bw.Write(data.TimeOfDay);
                bw.Write(data.DomainRevision);

                int version = Math.Max(1, Math.Min(WorldDatabase.CurrentSchemaVersion, data.SchemaVersion));
                WorldDatabase.WritePlayer(bw, data.Player ?? new PlayerRecord(), version);

                List<VesselRecord> vessels = data.Vessels ?? new List<VesselRecord>();
                if (vessels.Count > MaxVessels)
                    throw new InvalidDataException("Invalid vessel count in JoinBootstrap: " + vessels.Count);
                bw.Write(vessels.Count);
                for (int i = 0; i < vessels.Count; i++)
                    WorldDatabase.WriteVessel(bw, vessels[i], version);

                List<ItemRecord> items = data.Items ?? new List<ItemRecord>();
                bw.Write(items.Count);
                for (int i = 0; i < items.Count; i++)
                    WorldDatabase.WriteItem(bw, items[i], version);

                if (version >= 3)
                {
                    ushort[] allHouses = data.AllPurchasedHouses ?? Array.Empty<ushort>();
                    ushort[] crewHouses = data.PlayerCrewHouses ?? Array.Empty<ushort>();
                    Guid[] allHouseCrews = data.AllPurchasedHouseCrewIds ?? Array.Empty<Guid>();
                    ValidateHouses(allHouses, crewHouses, allHouseCrews, data.Player?.CrewId ?? Guid.Empty, version);
                    bw.Write(allHouses.Length);
                    foreach (ushort house in allHouses) bw.Write(house);
                    bw.Write(crewHouses.Length);
                    foreach (ushort house in crewHouses) bw.Write(house);
                    bw.Write(allHouseCrews.Length);
                    foreach (Guid owner in allHouseCrews) bw.Write(owner.ToByteArray());
                }

                if (version >= 7)
                {
                    if (data.WorldEpoch == 0) throw new InvalidDataException("World epoch must be nonzero.");
                    bw.Write(data.WorldEpoch);
                    if (data.MushroomDose.IsActive)
                    {
                        bw.Write(MushroomDoseTag);
                        data.MushroomDose.Write(bw);
                    }
                    if (data.IncludeEoConditions) EoCargoConditions.Write(bw, items);
                }
                return ms.ToArray();
            }
        }

        internal static bool FitsTransfer(long packed, long raw) =>
            packed > 0 && packed <= MaxPackedBytes && raw >= packed && raw <= MaxRawBytes;

        internal static byte[] PackForTransfer(byte[] raw, int packedLimit = MaxPackedBytes, Action<byte[], Stream> compress = null)
        {
            if (raw == null || raw.Length == 0) throw new InvalidDataException("Empty world snapshot.");
            if (raw.Length > MaxRawBytes || packedLimit <= 0 || packedLimit > MaxPackedBytes)
                throw new BootstrapLimitException("World snapshot exceeds the supported transfer bounds.");
            // Incompressible worlds must not transiently allocate a compressed buffer larger than the
            // peer can accept. If raw fits, fall back exactly as the original transfer did.
            using (var packed = new BoundedBootstrapWriter(packedLimit, "transfer"))
            {
                if (compress == null) compress = SaveCompression.WriteCompressed;
                try { compress(raw, packed); }
                catch (BootstrapLimitException) { if (raw.Length <= packedLimit) return raw; throw; }
                catch (Exception e) when (e is IOException || e is NotSupportedException || e is InvalidOperationException ||
                    e is DllNotFoundException || e is EntryPointNotFoundException)
                {
                    if (raw.Length <= packedLimit) return raw;
                    throw new BootstrapLimitException("World snapshot could not be compressed to the " + packedLimit +
                        "-byte transfer limit. No partial snapshot was sent.", e);
                }
                return packed.Length < raw.Length ? packed.ToArray() : raw;
            }
        }

        internal static void ValidateHouses(ushort[] all, ushort[] local, Guid[] owners, Guid crew, int version)
        {
            // Legacy snapshots could omit the owner map, but never part of it.
            VesselLifecycleStateMsg.ValidateHouseOwners(all, owners, legacyWithoutOwners: version < 7);
            if (local.Length > all.Length)
                throw new InvalidDataException("Too many crew houses in JoinBootstrap.");
            if (all.Length == 0) return;
            var remaining = new HashSet<ushort>(local);
            if (remaining.Count != local.Length)
                throw new InvalidDataException("Duplicate crew house in JoinBootstrap.");
            for (int i = 0; i < all.Length; i++)
            {
                bool ours = remaining.Remove(all[i]);
                if (owners.Length != 0 && ours != (owners[i] == crew))
                    throw new InvalidDataException("Conflicting house ownership in JoinBootstrap.");
            }
            if (remaining.Count != 0)
                throw new InvalidDataException("Unknown crew house in JoinBootstrap.");
        }

        public static JoinBootstrapData Decode(byte[] raw) => DecodeForPeer(raw, true);

        internal static JoinBootstrapData DecodeForPeer(byte[] raw, bool largeWorld)
        {
            if (raw != null && raw.Length > MaxRawBytes)
                throw new InvalidDataException("World snapshot exceeds its raw byte limit.");
            if (raw == null || raw.Length < 20)
                throw new InvalidDataException("Empty or truncated JoinBootstrap payload.");

            using (var ms = new MemoryStream(raw, false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, true))
            {
                uint magic = br.ReadUInt32();
                if (magic != Magic)
                    throw new InvalidDataException("Invalid JoinBootstrap magic.");

                int schema = br.ReadInt32();
                string worldId = br.ReadString();
                long baselineTick = br.ReadInt64();
                int gameDay = br.ReadInt32();
                float timeOfDay = br.ReadSingle();
                uint domainRev = br.ReadUInt32();

                int version = Math.Max(1, Math.Min(WorldDatabase.CurrentSchemaVersion, schema));
                PlayerRecord player = WorldDatabase.ReadPlayer(br, version);

                int vCount = br.ReadInt32();
                if (vCount < 0 || vCount > MaxVessels || (long)vCount * WorldDatabase.MinVesselBytes > ms.Length - ms.Position)
                    throw new InvalidDataException("Invalid vessel count in JoinBootstrap: " + vCount);
                var vessels = new List<VesselRecord>(vCount);
                for (int i = 0; i < vCount; i++)
                    vessels.Add(WorldDatabase.ReadVessel(br, version));

                int iCount = br.ReadInt32();
                if (iCount < 0 || iCount > ItemLimit(largeWorld) || (long)iCount * MinItemBytes > ms.Length - ms.Position)
                    throw new InvalidDataException("Invalid item count in JoinBootstrap: " + iCount);
                var items = new List<ItemRecord>(iCount);
                for (int i = 0; i < iCount; i++)
                    items.Add(WorldDatabase.ReadItem(br, version));

                ushort[] allHouses = Array.Empty<ushort>();
                ushort[] crewHouses = Array.Empty<ushort>();
                Guid[] allHouseCrews = Array.Empty<Guid>();
                if (version >= 3)
                {
                    int ahCount = br.ReadInt32();
                    if (ahCount < 0 || ahCount > MaxHouses || (long)ahCount * sizeof(ushort) > ms.Length - ms.Position)
                        throw new InvalidDataException("Invalid AllPurchasedHouses count in JoinBootstrap: " + ahCount);
                    allHouses = ahCount == 0 ? Array.Empty<ushort>() : new ushort[ahCount];
                    for (int i = 0; i < ahCount; i++) allHouses[i] = br.ReadUInt16();

                    int chCount = br.ReadInt32();
                    if (chCount < 0 || chCount > ahCount || (long)chCount * sizeof(ushort) > ms.Length - ms.Position)
                        throw new InvalidDataException("Invalid PlayerCrewHouses count in JoinBootstrap: " + chCount);
                    crewHouses = chCount == 0 ? Array.Empty<ushort>() : new ushort[chCount];
                    for (int i = 0; i < chCount; i++) crewHouses[i] = br.ReadUInt16();

                    if (ms.Position + sizeof(int) <= ms.Length)
                    {
                        int hcCount = br.ReadInt32();
                        if ((hcCount != ahCount && !(version < 7 && hcCount == 0)) || (long)hcCount * 16 > ms.Length - ms.Position)
                            throw new InvalidDataException("Invalid AllPurchasedHouseCrewIds count in JoinBootstrap: " + hcCount);
                        allHouseCrews = hcCount == 0 ? Array.Empty<Guid>() : new Guid[hcCount];
                        for (int i = 0; i < hcCount; i++)
                        {
                            byte[] gBytes = br.ReadBytes(16);
                            if (gBytes.Length != 16)
                                throw new EndOfStreamException("Truncated house owner Guid in JoinBootstrap.");
                            allHouseCrews[i] = new Guid(gBytes);
                        }
                    }
                    ValidateHouses(allHouses, crewHouses, allHouseCrews, player.CrewId, version);
                }

                ulong worldEpoch = version >= 7 ? br.ReadUInt64() : 1UL;
                NativeMushroomDose mushroom = default;
                if (version >= 7 && ms.Length - ms.Position >= sizeof(uint))
                {
                    if (br.ReadUInt32() == MushroomDoseTag) mushroom = NativeMushroomDose.Read(br);
                    else ms.Position -= sizeof(uint);
                }
                bool conditions = version >= 7 && ms.Position != ms.Length;
                if (conditions) EoCargoConditions.ReadJoin(br, items);
                if (worldEpoch == 0 || (version >= 7 && ms.Position != ms.Length))
                    throw new InvalidDataException("Invalid world epoch or trailing bytes in JoinBootstrap.");

                return new JoinBootstrapData
                {
                    WorldId = worldId,
                    SchemaVersion = schema,
                    WorldEpoch = worldEpoch,
                    BaselineTick = baselineTick,
                    GameDay = gameDay,
                    TimeOfDay = timeOfDay,
                    DomainRevision = domainRev,
                    Player = player,
                    MushroomDose = mushroom,
                    Vessels = vessels,
                    Items = items,
                    IncludeEoConditions = conditions,
                    AllPurchasedHouses = allHouses,
                    PlayerCrewHouses = crewHouses,
                    AllPurchasedHouseCrewIds = allHouseCrews,
                };
            }
        }
    }
}
