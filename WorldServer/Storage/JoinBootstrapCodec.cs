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
        public const int MaxVessels = 4096;
        public const int MaxItems = 65536;
        public const int MaxHouses = 64;
        private const uint MushroomDoseTag = 0x31304d4eu; // NM01; precedes the optional EO item trailer.

        public static byte[] Encode(JoinBootstrapData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            using (var ms = new MemoryStream(4096))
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
                    int allLen = Math.Min(MaxHouses, allHouses.Length);
                    bw.Write(allLen);
                    for (int i = 0; i < allLen; i++) bw.Write(allHouses[i]);

                    ushort[] crewHouses = data.PlayerCrewHouses ?? Array.Empty<ushort>();
                    int crewLen = Math.Min(MaxHouses, crewHouses.Length);
                    bw.Write(crewLen);
                    for (int i = 0; i < crewLen; i++) bw.Write(crewHouses[i]);

                    Guid[] allHouseCrews = data.AllPurchasedHouseCrewIds ?? Array.Empty<Guid>();
                    int crewIdLen = Math.Min(allLen, allHouseCrews.Length);
                    bw.Write(crewIdLen);
                    for (int i = 0; i < crewIdLen; i++) bw.Write(allHouseCrews[i].ToByteArray());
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

        public static JoinBootstrapData Decode(byte[] raw)
        {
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
                if (vCount < 0 || vCount > MaxVessels || vCount > ms.Length - ms.Position)
                    throw new InvalidDataException("Invalid vessel count in JoinBootstrap: " + vCount);
                var vessels = new List<VesselRecord>(vCount);
                for (int i = 0; i < vCount; i++)
                    vessels.Add(WorldDatabase.ReadVessel(br, version));

                int iCount = br.ReadInt32();
                if (iCount < 0 || iCount > MaxItems || iCount > ms.Length - ms.Position)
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
                    if (chCount < 0 || chCount > MaxHouses || (long)chCount * sizeof(ushort) > ms.Length - ms.Position)
                        throw new InvalidDataException("Invalid PlayerCrewHouses count in JoinBootstrap: " + chCount);
                    crewHouses = chCount == 0 ? Array.Empty<ushort>() : new ushort[chCount];
                    for (int i = 0; i < chCount; i++) crewHouses[i] = br.ReadUInt16();

                    if (ms.Position + sizeof(int) <= ms.Length)
                    {
                        int hcCount = br.ReadInt32();
                        if (hcCount < 0 || hcCount > MaxHouses || (long)hcCount * 16 > ms.Length - ms.Position)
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
