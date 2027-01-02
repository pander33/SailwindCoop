using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Authoritative in-memory world state with deterministic binary serialization
    /// and deep snapshotting for pause-free background checkpoints. Zero Unity dependencies.
    /// </summary>
    public sealed partial class WorldDatabase
    {
        // Legacy remains the default. WST8 is restricted to freshly created durable command worlds.
        public const int CurrentSchemaVersion = 7;
        public const int DurableCommandSchemaVersion = 8;
        internal const uint DurableCommandWorldMagic = 0x57535438u;
        public const ushort FirstClonedBoatIndex = BoatSlots.CloneStart;
        public const ushort ClonedBoatIndexStride = BoatSlots.Stride;
        internal const int MaxVesselRecords = ushort.MaxValue + 1;
        internal const int MaxStoredItemRecords = 1000000;
        // V1 with empty arrays. All later versions retain this fixed portion.
        internal const int MinVesselBytes = 170;
        private const string HousesSidecarKey = "world_houses";

        public string WorldId = "";
        public int SchemaVersion = CurrentSchemaVersion;
        public bool IsDurableCommandWorld => SchemaVersion == DurableCommandSchemaVersion;
        public DurableWorldFeatures RequiredDurableFeatures =>
            IsDurableCommandWorld && Sidecars.TryGetValue(DurableWorldLayout.FeatureSidecar, out byte[] marker)
                ? DurableWorldLayout.Decode(marker) : DurableWorldFeatures.None;

        internal bool RequiresNativeConsumption => (RequiredDurableFeatures & DurableWorldFeatures.NativeConsumptionV1) != 0;
        internal bool RequiresCompleteNativeConsumption => (RequiredDurableFeatures & DurableWorldFeatures.CompleteNativeConsumptionV1) != 0;
        internal bool RequiresNativeWater => (RequiredDurableFeatures & DurableWorldFeatures.NativeWaterV1) != 0;
        internal bool RequiresHandTransfers => (RequiredDurableFeatures & DurableWorldFeatures.HandTransfersV1) != 0;
        internal bool RequiresPaidVesselService => (RequiredDurableFeatures & DurableWorldFeatures.PaidVesselServiceV1) != 0;
        internal bool RequiresNativeWalls => (RequiredDurableFeatures & DurableWorldFeatures.NativeWallsV1) != 0;
        internal bool RequiresNativeLampSockets => (RequiredDurableFeatures & DurableWorldFeatures.NativeLampSocketsV1) != 0;
        internal readonly NativeLampSocketOwnership NativeLampSocketOwnership = new NativeLampSocketOwnership();
        internal bool IsNativeLampSocketEndpoint(uint item) =>
            NativeLampSocketOwnership.Any && (NativeLampSocketOwnership.HasMountedChild(item) ||
            Items.TryGetValue(item, out var child) && (child?.NativeSocket == NativeSocketKind.VanillaLamp || child?.NativeWall != null));

        internal void InitializeDurableCommandWorld(DurableWorldFeatures features)
        {
            // Validate before touching an existing marker. Atomic streams are born only with the
            // fresh layout; this initializer cannot silently activate, replace or downgrade one.
            byte[] marker = features == DurableWorldFeatures.None ? null : DurableWorldLayout.Encode(features);
            if ((RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("A verified atomic world cannot change its required layout.");
            if ((features & DurableWorldFeatures.AtomicIntentV1) != 0)
                AtomicIntentWal.InitializeNewLineage(this);
            SchemaVersion = DurableCommandSchemaVersion;
            if (marker != null) Sidecars[DurableWorldLayout.FeatureSidecar] = marker;
        }
        public ulong WorldEpoch = 1UL;
        public long ServerTick;
        public int GameDay = 1;
        public float TimeOfDay = 10.0f;
        public ulong LastOperationId;
        public uint DomainRevision = 1;
        public uint NextItemId = 1000u;
        public ushort NextBoatIndex = 1;
        public bool IsNewWorld;
        public int StartRegion;
        public Vector3 DefaultSpawnPos;
        public Quaternion DefaultSpawnRot = Quaternion.identity;
        public int[] ImportedPlayerCurrency = new int[4];
        public int[] ImportedPlayerReputation = new int[4];
        public bool ImportedCurrencyClaimed;
        private const string SpawnSidecarKey = "world_spawn";

        public readonly Dictionary<Guid, VesselRecord> Vessels = new Dictionary<Guid, VesselRecord>();
        public readonly Dictionary<ushort, Guid> VesselByBoatIndex = new Dictionary<ushort, Guid>();
        public readonly Dictionary<uint, ItemRecord> Items;
        public readonly Dictionary<Guid, PlayerRecord> Players = new Dictionary<Guid, PlayerRecord>();
        public readonly Dictionary<Guid, CrewRecord> Crews = new Dictionary<Guid, CrewRecord>();
        public readonly Dictionary<int, PortMarketRecord> Markets = new Dictionary<int, PortMarketRecord>();
        public readonly Dictionary<Guid, ContractRecord> Contracts = new Dictionary<Guid, ContractRecord>();
        // Legacy inline world-state/WAL bound. Packed checkpoints have a separate, smaller publication limit.
        internal const int MaxInlineSidecarEntries = 65_536;
        public readonly Dictionary<string, byte[]> Sidecars = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        public readonly Dictionary<ushort, Guid> OwnedHouses = new Dictionary<ushort, Guid>();
        public readonly Dictionary<ushort, Guid> OwnedHouseOriginalBuyers = new Dictionary<ushort, Guid>();
        // Keep this projection in step with SerializeWorldState. A slot in
        // live state can be absent from the sidecar dictionary until serialization.
        private static readonly KeyValuePair<string, Func<WorldDatabase, bool>>[] CheckpointMaterializations =
        {
            new KeyValuePair<string, Func<WorldDatabase, bool>>(SpawnSidecarKey, _ => true),
            new KeyValuePair<string, Func<WorldDatabase, bool>>(HousesSidecarKey, _ => true),
            new KeyValuePair<string, Func<WorldDatabase, bool>>(NativeMushroomKey, db => db.HasMushroomRowsForCheckpoint()),
            new KeyValuePair<string, Func<WorldDatabase, bool>>(CargoStorageCalendar.SidecarKey, CargoStorageCalendar.HasRowsForCheckpoint),
            new KeyValuePair<string, Func<WorldDatabase, bool>>(CargoCarrierOwnership.SidecarKey, CargoCarrierOwnership.HasRowsForCheckpoint),
            new KeyValuePair<string, Func<WorldDatabase, bool>>(EoCargoConditions.SidecarKey, EoCargoConditions.HasRowsForCheckpoint),
        };

        internal static int MaxCheckpointMaterializations => CheckpointMaterializations.Length;

        internal static IEnumerable<string> PossibleCheckpointMaterializationKeys()
        {
            foreach (var projection in CheckpointMaterializations) yield return projection.Key;
        }

        internal int MissingCheckpointMaterializations()
        {
            int missing = 0;
            foreach (var projection in CheckpointMaterializations)
                if (!Sidecars.ContainsKey(projection.Key) && projection.Value(this)) missing++;
            return missing;
        }

        public CurrencyRatesDto CurrencyRates = new CurrencyRatesDto
        {
            Rates = new[] { 1.0, 0.25, 0.5, 2.0 },
            FxDay = 1,
        };
        public readonly List<ActiveEventsDto> ActiveEvents = new List<ActiveEventsDto>();

        public static WorldDatabase CreateDefault(string worldId)
        {
            var db = new WorldDatabase
            {
                WorldId = string.IsNullOrEmpty(worldId) ? Guid.NewGuid().ToString("N") : worldId,
            };

            // Seed 3 canonical regions separated by >100 km real-space coordinates.
            SeedPort(db, 1, new Vector3(0f, 0f, 0f), 101);
            SeedPort(db, 2, new Vector3(120000f, 0f, 80000f), 201);
            SeedPort(db, 3, new Vector3(-115000f, 0f, 95000f), 301);

            // Seed starter vessels at Al'Ankh and Aestrin docks.
            db.AddStarterVessel(101, new Vector3(20f, 0f, 15f));
            db.AddStarterVessel(202, new Vector3(120025f, 0f, 80015f));
            return db;
        }

        /// <summary>
        /// Creates a brand-new playable Sailwind world using real engine boat sceneIndices and starter dock poses
        /// (0 = Al'Ankh Neverdin Dhow #10, 1 = Emerald Archipelago Crab Beach Kakham #90, 2 = Aestrin Siren Song Cog #40).
        /// </summary>
        public static WorldDatabase CreateStarterWorld(string worldId, int startRegion = 0)
        {
            int region = Math.Max(0, Math.Min(2, startRegion));
            var db = new WorldDatabase
            {
                WorldId = string.IsNullOrEmpty(worldId) ? Guid.NewGuid().ToString("N") : worldId,
                GameDay = 1,
                TimeOfDay = 10.0f,
                IsNewWorld = true,
                StartRegion = region,
            };

            SeedPort(db, 1, new Vector3(-48890.03f, 2.63f, -45939.40f), 10);
            SeedPort(db, 2, new Vector3(43997.30f, 2.05f, -38766.08f), 90);
            SeedPort(db, 3, new Vector3(5213.73f, 2.49f, 42784.30f), 40);

            GetRegionStarterSpec(
                region,
                out ushort boatSceneIdx,
                out _,
                out _,
                out Vector3 dockPos,
                out Quaternion dockRot,
                out _,
                out _,
                out _,
                out _,
                out _);
            db.DefaultSpawnPos = dockPos;
            db.DefaultSpawnRot = dockRot;

            VesselSpawnPlan starterPlan = VesselSpawnService.PlanStarterSpawn(db, region, boatSceneIdx);
            VesselRecord starterBoat = VesselSpawnService.CreateVesselRecord(
                Guid.NewGuid(),
                boatSceneIdx,
                1u,
                boatSceneIdx,
                Guid.Empty,
                Guid.Empty,
                VesselCatalogService.Default.GetShipGoldPrice(boatSceneIdx),
                starterPlan,
                isStarterVessel: true,
                starterRegion: (byte)region,
                starterSetPending: true);
            db.Vessels[starterBoat.VesselId] = starterBoat;
            db.VesselByBoatIndex[boatSceneIdx] = starterBoat.VesselId;
            db.NextBoatIndex = (ushort)(boatSceneIdx + 1);
            db.PersistSpawnSidecar();
            return db;
        }

        public const float StarterPierBerthOccupancyRadius = VesselSpawnService.PierBerthOccupancyRadius;

        public readonly struct StarterPierBerth
        {
            public readonly Vector3 BoatPos;
            public readonly Quaternion BoatRot;
            public readonly Vector3 PlayerDockPos;
            public readonly Quaternion PlayerDockRot;
            public readonly string FirstBollard;
            public readonly string SecondBollard;

            internal StarterPierBerth(Vector3 boatPos, Quaternion boatRot, Vector3 playerDockPos, Quaternion playerDockRot,
                string firstBollard, string secondBollard)
            {
                BoatPos = boatPos;
                BoatRot = boatRot;
                PlayerDockPos = playerDockPos;
                PlayerDockRot = playerDockRot;
                FirstBollard = firstBollard;
                SecondBollard = secondBollard;
            }

            public bool MatchesBollard(string name) =>
                string.Equals(name, FirstBollard, StringComparison.Ordinal) ||
                string.Equals(name, SecondBollard, StringComparison.Ordinal);
        }

        public static StarterPierBerth[] GetRegionStarterBerths(int region)
            => VesselSpawnService.GetRegionStarterBerths(region);

        public static bool TryIdentifyStarterPierBerth(Vector3 realPos, out StarterPierBerth berth)
            => VesselSpawnService.TryIdentifyPierBerth(realPos, out berth);

        public bool TryFindFreeStarterPierBerth(int region, out StarterPierBerth berth)
            => VesselSpawnService.TryFindFreeStarterPierBerth(this, region, out berth);

        private static int[] GetStarterCurrencyForRegion(int region)
        {
            if (region == 1) return new[] { 0, 500, 0, 0 };
            if (region == 2) return new[] { 0, 0, 150, 0 };
            return new[] { 60, 0, 0, 0 };
        }

        public static void GetRegionStarterSpec(
            int region,
            out ushort primaryBoatIndex,
            out Vector3 boatPos,
            out Quaternion boatRot,
            out Vector3 dockPos,
            out Quaternion dockRot,
            out int[] starterCurrency,
            out string sceneKey,
            out string regionTitle,
            out string portName,
            out string hullName)
        {
            StarterPierBerth primaryBerth = GetRegionStarterBerths(region)[0];
            boatPos = primaryBerth.BoatPos;
            boatRot = primaryBerth.BoatRot;
            dockPos = primaryBerth.PlayerDockPos;
            dockRot = primaryBerth.PlayerDockRot;
            starterCurrency = GetStarterCurrencyForRegion(region);

            if (region == 1)
            {
                primaryBoatIndex = 90;
                sceneKey = "Emerald";
                regionTitle = "Emerald Archipelago";
                portName = "Crab Beach";
                hullName = "Kakham";
            }
            else if (region == 2)
            {
                primaryBoatIndex = 40;
                sceneKey = "Aestrin";
                regionTitle = "Aestrin";
                portName = "Siren Song";
                hullName = "Cog";
            }
            else
            {
                primaryBoatIndex = 10;
                sceneKey = "AlAnkh";
                regionTitle = "Al'Ankh";
                portName = "Neverdin";
                hullName = "Dhow";
            }
        }

        public void PersistSpawnSidecar()
        {
            using (var ms = new MemoryStream(72))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((byte)2);
                bw.Write(IsNewWorld);
                bw.Write(StartRegion);
                WriteVec3(bw, DefaultSpawnPos);
                WriteQuat(bw, DefaultSpawnRot);
                for (int i = 0; i < 4; i++)
                    bw.Write(ImportedPlayerCurrency != null && i < ImportedPlayerCurrency.Length ? ImportedPlayerCurrency[i] : 0);
                for (int i = 0; i < 4; i++)
                    bw.Write(ImportedPlayerReputation != null && i < ImportedPlayerReputation.Length ? ImportedPlayerReputation[i] : 0);
                bw.Write(ImportedCurrencyClaimed);
                Sidecars[SpawnSidecarKey] = ms.ToArray();
            }
        }

        public void RestoreSpawnSidecar()
        {
            if (!Sidecars.TryGetValue(SpawnSidecarKey, out byte[] raw) || raw == null || raw.Length < 34)
                return;
            try
            {
                using (var ms = new MemoryStream(raw, false))
                using (var br = new BinaryReader(ms))
                {
                    byte ver = br.ReadByte();
                    if (ver != 1 && ver != 2) return;
                    IsNewWorld = br.ReadBoolean();
                    StartRegion = Math.Max(0, Math.Min(2, br.ReadInt32()));
                    DefaultSpawnPos = ReadVec3(br);
                    DefaultSpawnRot = ReadQuat(br);
                    if (ver >= 2 && ms.Position + 33 <= ms.Length)
                    {
                        var cur = new int[4];
                        var rep = new int[4];
                        for (int i = 0; i < 4; i++) cur[i] = br.ReadInt32();
                        for (int i = 0; i < 4; i++) rep[i] = br.ReadInt32();
                        ImportedPlayerCurrency = cur;
                        ImportedPlayerReputation = rep;
                        ImportedCurrencyClaimed = br.ReadBoolean();
                    }
                }
            }
            catch { }
        }

        public void PersistHousesSidecar()
        {
            using (var ms = new MemoryStream(64))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((byte)2);
                // A row without an owner claims nothing. It must never stop the world from saving.
                var keys = new List<ushort>(OwnedHouses.Count);
                foreach (var pair in OwnedHouses)
                    if (pair.Key != 0 && pair.Value != Guid.Empty) keys.Add(pair.Key);
                keys.Sort();
                bw.Write(keys.Count);
                for (int i = 0; i < keys.Count; i++)
                {
                    ushort k = keys[i];
                    bw.Write(k);
                    WriteGuid(bw, OwnedHouses[k]);
                    OwnedHouseOriginalBuyers.TryGetValue(k, out Guid origBuyer);
                    WriteGuid(bw, origBuyer);
                }
                Sidecars[HousesSidecarKey] = ms.ToArray();
            }
        }

        /// <summary>Set when the saved house list was damaged; the readable rows are kept.</summary>
        internal string HousesSidecarProblem { get; private set; } = "";

        // Never throws: a checkpoint loader that fails here would fall back to an older generation of the world.
        public void RestoreHousesSidecar()
        {
            OwnedHouses.Clear();
            OwnedHouseOriginalBuyers.Clear();
            HousesSidecarProblem = "";
            if (!Sidecars.TryGetValue(HousesSidecarKey, out byte[] raw)) return;
            if (raw == null || raw.Length < 5 || (raw[0] != 1 && raw[0] != 2))
            {
                HousesSidecarProblem = "unreadable list";
                return;
            }
            using (var ms = new MemoryStream(raw, false))
            using (var br = new BinaryReader(ms))
            {
                byte ver = br.ReadByte();
                int count = br.ReadInt32();
                long stored = (ms.Length - ms.Position) / (ver == 1 ? 18 : 34);
                if (count < 0 || count != stored)
                    HousesSidecarProblem = "expected " + count + " rows, found " + stored;
                // Whole rows are read even when the count is wrong.
                for (long i = 0; i < stored; i++)
                {
                    ushort scene = br.ReadUInt16();
                    Guid owner = ReadGuid(br);
                    Guid buyer = ver == 2 ? ReadGuid(br) : Guid.Empty;
                    if (scene == 0 || owner == Guid.Empty) continue;
                    OwnedHouses[scene] = owner;
                    if (buyer != Guid.Empty) OwnedHouseOriginalBuyers[scene] = buyer;
                    else OwnedHouseOriginalBuyers.Remove(scene);
                }
            }
        }

        private static void SeedPort(WorldDatabase db, int portId, Vector3 worldPos, int boatPrefab)
        {
            var port = new PortMarketRecord
            {
                PortId = portId,
                PortRevision = 1,
                OfferSeedDay = db.GameDay,
                WorldPos = worldPos,
                Goods = new List<MarketGoodsDto>
                {
                    new MarketGoodsDto { GoodId = 10, Supply = 40f, BasePrice = 20f, CurrentPrice = 20f },
                    new MarketGoodsDto { GoodId = 11, Supply = 25f, BasePrice = 45f, CurrentPrice = 45f },
                    new MarketGoodsDto { GoodId = 12, Supply = 15f, BasePrice = 80f, CurrentPrice = 80f },
                },
                Shelves = new List<ShopShelfState>
                {
                    new ShopShelfState { PortId = portId, MerchantKey = "chandlery", SlotKey = 0, PrefabIndex = 80, Price = 50, CurrencyIndex = 0, SpawnPos = worldPos + new Vector3(5f, 1f, 2f) },
                    new ShopShelfState { PortId = portId, MerchantKey = "chandlery", SlotKey = 1, PrefabIndex = 90, Price = 120, CurrencyIndex = 0, SpawnPos = worldPos + new Vector3(6f, 1f, 2f) },
                    new ShopShelfState { PortId = portId, MerchantKey = "tavern", SlotKey = 0, PrefabIndex = 95, Price = 25, CurrencyIndex = 0, SpawnPos = worldPos + new Vector3(-4f, 1f, 3f) },
                },
                BoatListings = new List<BoatListingRecord>
                {
                    new BoatListingRecord { PortId = portId, BerthKey = 0, VesselId = Guid.NewGuid(), PrefabIndex = boatPrefab, Price = 1200, CurrencyIndex = 0, DockPos = worldPos + new Vector3(30f, 0f, 10f) },
                    new BoatListingRecord { PortId = portId, BerthKey = 1, VesselId = Guid.NewGuid(), PrefabIndex = boatPrefab + 1, Price = 3500, CurrencyIndex = 0, DockPos = worldPos + new Vector3(45f, 0f, 10f) },
                },
            };
            db.Markets[portId] = port;
        }

        public VesselRecord AddStarterVessel(int prefabIndex, Vector3 pos)
        {
            ushort idx = AllocateBoatIndex();
            if (idx == 0)
                throw new InvalidOperationException("No free BoatIndex available for starter vessel.");
            var vessel = new VesselRecord
            {
                VesselId = Guid.NewGuid(),
                BoatIndex = idx,
                Generation = 1,
                PrefabIndex = prefabIndex,
                RealPos = pos,
                Rot = Quaternion.identity,
                SimState = VesselSimState.Parked,
            };
            Vessels[vessel.VesselId] = vessel;
            VesselByBoatIndex[vessel.BoatIndex] = vessel.VesselId;
            return vessel;
        }

        public uint AllocateItemId()
        {
            while (Items.ContainsKey(NextItemId) || NextItemId == 0) NextItemId++;
            return NextItemId++;
        }

        // Anonymous IDs must never look like an old clone. Only real scene objects
        // take 1000..9999 directly. Extra instances can always use a fresh clone block.
        internal ushort PeekNextBoatIndex(ISet<ushort> reserved = null)
        {
            int candidate = NextBoatIndex;
            for (int tries = 1; tries < BoatSlots.LegacyStart; tries++, candidate++)
            {
                if (candidate == 0 || candidate >= BoatSlots.LegacyStart) candidate = 1;
                ushort slot = (ushort)candidate;
                if (VesselByBoatIndex.ContainsKey(slot) || reserved?.Contains(slot) == true ||
                    WorldPortCatalog.IsHouseSceneIndex(slot) || WorldPortCatalog.IsPurchasableShipSceneIndex(slot))
                    continue;
                return slot;
            }
            return AllocateClonedBoatIndex(reserved);
        }

        public ushort AllocateBoatIndex() => AllocateBoatIndex(null);

        internal ushort AllocateBoatIndex(ISet<ushort> reserved)
        {
            ushort slot = PeekNextBoatIndex(reserved);
            if (slot != 0 && slot < BoatSlots.LegacyStart) NextBoatIndex = (ushort)(slot + 1);
            return slot;
        }

        public ushort AllocateClonedBoatIndex() => AllocateClonedBoatIndex(null);

        private ushort AllocateClonedBoatIndex(ISet<ushort> reserved)
        {
            for (int cand = FirstClonedBoatIndex; cand <= 65400; cand += ClonedBoatIndexStride)
            {
                int offset = 0;
                for (; offset < ClonedBoatIndexStride; offset++)
                {
                    ushort slot = (ushort)(cand + offset);
                    if (VesselByBoatIndex.ContainsKey(slot) || reserved?.Contains(slot) == true) break;
                }
                if (offset != ClonedBoatIndexStride) continue;
                // The old last-resort allocator could start a clone off the stride.
                // Its trailing slots may extend into this otherwise empty block.
                for (offset = 1; offset < ClonedBoatIndexStride; offset++)
                    if (TryGetVesselByBoatIndex((ushort)(cand - offset), out var prior) && prior.IsDynamicClone)
                        break;
                if (offset == ClonedBoatIndexStride) return (ushort)cand;
            }
            return 0;
        }

        public Vector3 FindHarbourAnchoragePose(int region)
            => VesselSpawnService.FindHarbourAnchoragePose(this, region);

        public Vector3 FindClearBerthNear(Vector3 anchorPos)
            => VesselSpawnService.FindClearBerthNear(this, anchorPos);

        public CrewRecord GetOrCreateGlobalSingleCrew(string defaultName = "Server Crew")
            => GetOrCreateGlobalSingleCrewWithId(defaultName, Guid.Empty);

        public CrewRecord GetOrCreateGlobalSingleCrewWithId(string defaultName = "Server Crew", Guid explicitCrewId = default(Guid))
        {
            foreach (var c in Crews.Values)
            {
                if (c.IsGlobalSingleCrew)
                    return c;
            }
            var globalCrew = new CrewRecord
            {
                CrewId = explicitCrewId != Guid.Empty ? explicitCrewId : Guid.NewGuid(),
                Name = string.IsNullOrWhiteSpace(defaultName) ? "Server Crew" : defaultName.Trim(),
                UseSharedTreasury = true,
                IsExplicitTeam = true,
                IsGlobalSingleCrew = true,
            };
            Crews[globalCrew.CrewId] = globalCrew;
            return globalCrew;
        }

        public PlayerRecord GetOrCreatePlayer(
            Guid playerId,
            string name,
            string avatar,
            bool sharedTreasuryDefault = false)
            => GetOrCreatePlayerWithOptions(playerId, name, avatar, sharedTreasuryDefault, deferStarterGrant: false);

        public PlayerRecord GetOrCreatePlayerWithOptions(
            Guid playerId,
            string name,
            string avatar,
            bool sharedTreasuryDefault,
            bool deferStarterGrant,
            Guid explicitCrewId = default(Guid))
        {
            if (Players.TryGetValue(playerId, out PlayerRecord existing))
            {
                if (!string.IsNullOrEmpty(name)) existing.Name = name;
                if (!string.IsNullOrEmpty(avatar)) existing.Avatar = avatar;
                return existing;
            }

            // A reset or deletion must not transfer the old character's temporary dose.
            MushroomDoses.Remove(playerId);
            Vector3 spawnPos = DefaultSpawnPos;
            Quaternion spawnRot = DefaultSpawnRot;
            if (spawnPos == Vector3.zero)
            {
                foreach (var v in Vessels.Values)
                {
                    spawnPos = v.RealPos + new Vector3(0f, 2f, 0f);
                    spawnRot = v.Rot;
                    break;
                }
                if (spawnPos == Vector3.zero && Markets.TryGetValue(1, out PortMarketRecord port))
                    spawnPos = port.WorldPos;
            }

            CrewRecord crew;
            if (sharedTreasuryDefault)
            {
                crew = GetOrCreateGlobalSingleCrewWithId("Server Crew", explicitCrewId);
                if (crew.LeaderPlayerId == Guid.Empty)
                    crew.LeaderPlayerId = playerId;
                if (!crew.MemberPlayerIds.Contains(playerId))
                    crew.MemberPlayerIds.Add(playerId);
                if (!deferStarterGrant)
                {
                    foreach (var v in Vessels.Values)
                    {
                        if (v.OwnerCrewId == Guid.Empty)
                        {
                            v.OwnerCrewId = crew.CrewId;
                            if (!crew.OwnedVesselIds.Contains(v.VesselId))
                                crew.OwnedVesselIds.Add(v.VesselId);
                        }
                    }
                }
            }
            else
            {
                crew = new CrewRecord
                {
                    CrewId = explicitCrewId != Guid.Empty ? explicitCrewId : Guid.NewGuid(),
                    Name = (name ?? "Sailor") + "'s Crew",
                    LeaderPlayerId = playerId,
                    UseSharedTreasury = false,
                    IsExplicitTeam = false,
                };
                crew.MemberPlayerIds.Add(playerId);
                Crews[crew.CrewId] = crew;
            }

            int[] starterCurrency = GetStarterCurrencyForRegion(StartRegion);
            if (sharedTreasuryDefault && !deferStarterGrant && !crew.StarterGrantClaimed)
            {
                for (int i = 0; i < 4; i++)
                    crew.Treasury[i] = starterCurrency[i];
                crew.StarterGrantClaimed = true;
            }
            string sceneKey = StartRegion == 1 ? "Emerald" : StartRegion == 2 ? "Aestrin" : "AlAnkh";

            var player = new PlayerRecord
            {
                PlayerId = playerId,
                Name = string.IsNullOrEmpty(name) ? "Sailor" : name,
                Avatar = avatar ?? "",
                Currencies = (sharedTreasuryDefault || deferStarterGrant) ? new int[4] : starterCurrency,
                PersonalReserve = new int[4],
                CurrentCurrency = Math.Max(0, Math.Min(2, StartRegion)),
                CrewId = crew.CrewId,
                HasCompletedInitialSpawn = false,
                StarterBoatGranted = !deferStarterGrant,
                LastSeenUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                SupportKind = SupportAnchorKind.Shore,
                SupportSceneKey = sceneKey,
                SupportPos = spawnPos,
                SupportRot = spawnRot,
            };
            Players[playerId] = player;
            return player;
        }

        public bool TryGetVesselByBoatIndex(ushort boatIndex, out VesselRecord vessel)
        {
            vessel = null;
            return VesselByBoatIndex.TryGetValue(boatIndex, out Guid id) && Vessels.TryGetValue(id, out vessel);
        }

        public List<ItemRecord> ReleaseDisconnectedPlayerHands(Guid playerId) => ReleaseHands(playerId);

        internal int ReleaseAllOfflineHands() => ReleaseHands(null).Count;

        private List<ItemRecord> ReleaseHands(Guid? playerId)
        {
            var released = new List<ItemRecord>();
            foreach (var item in Items.Values)
            {
                if (item.Placement != ItemPlacementKind.PlayerHand || (playerId.HasValue && item.HolderPlayerId != playerId.Value))
                    continue;

                RestoreHandPlacement(item);
                item.ItemRevision++;
                released.Add(item);
            }
            return released;
        }

        // A stored hull is absent from the exported world. Its canonical body-local pose
        // is still useful for restoring the item, but must never become a shore position as-is.
        // A belt occupant displaced by a replayed custody change also returns to its last support.
        internal void RestoreHandPlacement(ItemRecord item)
        {
            Guid vesselId = Guid.Empty;
            Vector3 pos = item.LastConfirmedPos;
            Quaternion rot = WorldPortCatalog.NormalizeOrIdentity(item.LastConfirmedRot);
            string scene = item.LastConfirmedSceneKey ?? "";
            bool valid = WorldServerHost.IsReasonablePos(pos);
            if (item.LastConfirmedKind == SupportAnchorKind.Vessel)
            {
                if (item.LastConfirmedVesselId == Guid.Empty ||
                    !Vessels.TryGetValue(item.LastConfirmedVesselId, out var vessel) || vessel == null)
                    valid = false;
                else if (vessel.IsStored)
                {
                    Quaternion bodyRot = WorldPortCatalog.NormalizeOrIdentity(vessel.Rot);
                    pos = vessel.RealPos + bodyRot * pos;
                    rot = WorldPortCatalog.NormalizeOrIdentity(bodyRot * rot);
                    scene = "";
                    valid = valid && WorldServerHost.IsFinite(vessel.Rot) && WorldServerHost.IsReasonablePos(pos);
                }
                else if (valid)
                    vesselId = vessel.VesselId;
            }

            if (!valid)
            {
                // A zero coordinate is a valid location; use the support kind, never a zero sentinel.
                pos = DefaultSpawnPos;
                rot = WorldPortCatalog.NormalizeOrIdentity(DefaultSpawnRot);
                scene = "";
                if (Players.TryGetValue(item.HolderPlayerId, out var player) && player != null &&
                    player.SupportKind == SupportAnchorKind.Shore && WorldServerHost.IsReasonablePos(player.SupportPos))
                {
                    pos = player.SupportPos;
                    rot = WorldPortCatalog.NormalizeOrIdentity(player.SupportRot);
                }
            }

            item.HolderPlayerId = Guid.Empty;
            item.SlotKey = 0;
            item.ParentItemId = 0u;
            item.Placement = vesselId == Guid.Empty ? ItemPlacementKind.WorldShore : ItemPlacementKind.VesselDeck;
            item.VesselId = item.LastConfirmedVesselId = vesselId;
            item.LastConfirmedKind = vesselId == Guid.Empty ? SupportAnchorKind.Shore : SupportAnchorKind.Vessel;
            item.SceneKey = item.LastConfirmedSceneKey = scene;
            item.LocalPos = item.LastConfirmedPos = pos;
            item.LocalRot = item.LastConfirmedRot = rot;
        }

        /// <summary>Call before a container becomes a tombstone: what is inside takes its place in the
        /// world. A child of a tombstone has no reachable place, so every later state of it would be refused.</summary>
        internal void ReleaseContents(ItemRecord container)
        {
            foreach (var child in Items.Values)
            {
                if (child == null || child.ParentItemId != container.ItemId || child.Placement != ItemPlacementKind.Container) continue;
                if (container.Placement == ItemPlacementKind.Container && container.ParentItemId != 0u)
                {
                    child.ParentItemId = container.ParentItemId;
                    child.VesselId = container.VesselId;
                    continue;
                }
                bool carried = container.Placement == ItemPlacementKind.PlayerHand || container.Placement == ItemPlacementKind.PlayerBelt;
                child.HolderPlayerId = container.HolderPlayerId;
                child.LastConfirmedKind = carried ? container.LastConfirmedKind :
                    container.VesselId != Guid.Empty ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore;
                child.LastConfirmedVesselId = carried ? container.LastConfirmedVesselId : container.VesselId;
                child.LastConfirmedPos = carried ? container.LastConfirmedPos : container.LocalPos;
                child.LastConfirmedRot = carried ? container.LastConfirmedRot : container.LocalRot;
                // A cart or house slot belongs to the container alone.
                string scene = carried ? container.LastConfirmedSceneKey : container.SceneKey;
                child.LastConfirmedSceneKey = WorldServerHost.HasNonWorldSceneMetadata(scene) ? "" : scene ?? "";
                RestoreHandPlacement(child);
            }
        }

        public bool IsItemAttachedToVessel(ItemRecord item, Guid vesselId) =>
            vesselId != Guid.Empty && AttachedVessel(item) == vesselId;

        /// <summary>The ship that carries the item directly or inside its containers; empty for hands, belts and the shore.</summary>
        internal Guid AttachedVessel(ItemRecord item)
        {
            ItemRecord cur = item;
            HashSet<uint> visited = null;
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (cur.Placement == ItemPlacementKind.Tombstone ||
                    cur.Placement == ItemPlacementKind.PlayerHand ||
                    cur.Placement == ItemPlacementKind.PlayerBelt)
                    return Guid.Empty;
                if (cur.ParentItemId != 0u &&
                    (visited ??= new HashSet<uint>()).Add(cur.ItemId) &&
                    Items.TryGetValue(cur.ParentItemId, out ItemRecord parent) &&
                    parent != null)
                {
                    cur = parent;
                    continue;
                }
                break;
            }
            return cur != null &&
                   (cur.Placement == ItemPlacementKind.VesselDeck ||
                    cur.Placement == ItemPlacementKind.Container ||
                    cur.Placement == ItemPlacementKind.Fixture) ? cur.VesselId : Guid.Empty;
        }

        public WorldDatabase() : this(0) { }

        private WorldDatabase(int itemCapacity)
        {
            Items = new Dictionary<uint, ItemRecord>(itemCapacity);
        }

        public WorldDatabase CloneSnapshot() => CloneSnapshotCore(committedOnly: false);

        /// <summary>
        /// Clones the durable committed projection for checkpoints and singleplayer export:
        /// omits unpaid optimistic purchases (cascading belt and parent references) and restores
        /// pre-sale snapshots for unpaid sales (releasing offline hands cleanly).
        /// </summary>
        internal WorldDatabase CloneCommittedSnapshot() => CloneSnapshotCore(committedOnly: true);

        private WorldDatabase CloneSnapshotCore(bool committedOnly)
        {
            var copy = new WorldDatabase(Items.Count)
            {
                WorldId = WorldId,
                SchemaVersion = SchemaVersion,
                WorldEpoch = WorldEpoch,
                ServerTick = ServerTick,
                GameDay = GameDay,
                TimeOfDay = TimeOfDay,
                LastOperationId = LastOperationId,
                DomainRevision = DomainRevision,
                NextItemId = NextItemId,
                NextBoatIndex = NextBoatIndex,
                IsNewWorld = IsNewWorld,
                StartRegion = StartRegion,
                DefaultSpawnPos = DefaultSpawnPos,
                DefaultSpawnRot = DefaultSpawnRot,
                ImportedPlayerCurrency = (int[])(ImportedPlayerCurrency ?? new int[4]).Clone(),
                ImportedPlayerReputation = (int[])(ImportedPlayerReputation ?? new int[4]).Clone(),
                ImportedCurrencyClaimed = ImportedCurrencyClaimed,
                CurrencyRates = new CurrencyRatesDto
                {
                    Rates = (double[])(CurrencyRates.Rates ?? Array.Empty<double>()).Clone(),
                    FxDay = CurrencyRates.FxDay,
                },
            };

            foreach (var kv in Vessels)
            {
                var v = kv.Value.Clone();
                copy.Vessels[kv.Key] = v;
                copy.VesselByBoatIndex[v.BoatIndex] = kv.Key;
            }
            foreach (var kv in Players) copy.Players[kv.Key] = kv.Value.Clone();

            HashSet<uint> omittedUnpaid = null;
            List<ItemRecord> restoredSales = null;
            foreach (var kv in Items)
            {
                var live = kv.Value;
                if (committedOnly && live.UnpaidPurchase)
                {
                    (omittedUnpaid ?? (omittedUnpaid = new HashSet<uint>())).Add(kv.Key);
                    continue;
                }
                if (committedOnly && live.BeforeSale != null)
                {
                    var restored = live.BeforeSale.Clone();
                    restored.UnpaidPurchase = false;
                    restored.BeforeSale = null;
                    copy.Items[kv.Key] = restored;
                    (restoredSales ?? (restoredSales = new List<ItemRecord>())).Add(restored);
                    continue;
                }
                copy.Items[kv.Key] = live.Clone();
            }

            if (committedOnly && omittedUnpaid != null)
            {
                foreach (var player in copy.Players.Values)
                    for (int i = 0; i < player.BeltItemIds.Length; i++)
                        if (omittedUnpaid.Contains(player.BeltItemIds[i]))
                            player.BeltItemIds[i] = 0u;
                foreach (var item in copy.Items.Values)
                {
                    if (item.ParentItemId != 0 && omittedUnpaid.Contains(item.ParentItemId))
                    {
                        item.ParentItemId = 0;
                        item.NativeSocket = NativeSocketKind.None;
                        item.NativeWall = default;
                        if (item.Placement == ItemPlacementKind.Container || item.Placement == ItemPlacementKind.Fixture)
                            copy.RestoreHandPlacement(item);
                    }
                }
            }
            if (committedOnly && restoredSales != null)
            {
                foreach (var restored in restoredSales)
                {
                    if (restored.SaleReturnCart != null) continue;
                    if (restored.ParentItemId != 0 &&
                        (!copy.Items.TryGetValue(restored.ParentItemId, out var parent) ||
                         parent == null || parent.Placement == ItemPlacementKind.Tombstone))
                    {
                        restored.ParentItemId = 0;
                        restored.NativeSocket = NativeSocketKind.None;
                        restored.NativeWall = default;
                        if (restored.Placement == ItemPlacementKind.Container || restored.Placement == ItemPlacementKind.Fixture)
                            copy.RestoreHandPlacement(restored);
                    }
                    if (restored.VesselId != Guid.Empty && !copy.Vessels.ContainsKey(restored.VesselId) &&
                        (restored.Placement == ItemPlacementKind.VesselDeck ||
                         restored.Placement == ItemPlacementKind.Container ||
                         restored.Placement == ItemPlacementKind.Fixture))
                        copy.RestoreHandPlacement(restored);
                    if (restored.Placement == ItemPlacementKind.PlayerHand &&
                        (restored.HolderPlayerId == Guid.Empty ||
                         !copy.Players.TryGetValue(restored.HolderPlayerId, out var holder) ||
                         holder.CurrentNetId == 0u))
                        copy.RestoreHandPlacement(restored);
                }
            }

            if (committedOnly && restoredSales != null)
                CargoCarrierOwnership.RestorePrivateSaleCuts(copy, restoredSales);

            if (RequiresNativeLampSockets) copy.NativeLampSocketOwnership.Restore(copy.Items.Values);
            foreach (var kv in MushroomDoses) copy.MushroomDoses[kv.Key] = kv.Value;
            foreach (var kv in Crews) copy.Crews[kv.Key] = kv.Value.Clone();
            foreach (var kv in Markets) copy.Markets[kv.Key] = kv.Value.Clone();
            foreach (var kv in Contracts) copy.Contracts[kv.Key] = kv.Value.Clone();
            foreach (var kv in Sidecars) copy.Sidecars[kv.Key] = (byte[])kv.Value.Clone();
            foreach (var kv in OwnedHouses) copy.OwnedHouses[kv.Key] = kv.Value;
            foreach (var kv in OwnedHouseOriginalBuyers) copy.OwnedHouseOriginalBuyers[kv.Key] = kv.Value;
            for (int i = 0; i < ActiveEvents.Count; i++)
            {
                var ev = ActiveEvents[i];
                copy.ActiveEvents.Add(new ActiveEventsDto
                {
                    EventId = ev.EventId,
                    PortId = ev.PortId,
                    GoodId = ev.GoodId,
                    StartDay = ev.StartDay,
                    EndDay = ev.EndDay,
                    Amount = ev.Amount,
                });
            }
            return copy;
        }

        public byte[] BuildJoinBootstrapRaw(Guid playerId, long baselineTick, bool fullWorldExport = false) =>
            BuildJoinBootstrapRaw(playerId, baselineTick, fullWorldExport, false);

        internal byte[] BuildJoinBootstrapRaw(Guid playerId, long baselineTick, bool fullWorldExport, bool includeEoConditions,
            HashSet<uint> visibleItems = null, PlayerRecord joinPlayer = null, bool adminProjection = false, bool largeWorld = true)
        {
            var data = SelectBootstrapRows(playerId, baselineTick, fullWorldExport, includeEoConditions, visibleItems,
                joinPlayer, adminProjection, JoinBootstrapCodec.ItemLimit(largeWorld));
            return JoinBootstrapCodec.EncodeForPeer(data, largeWorld);
        }

        // All selection (visibility, held items, mission attribution and order) is shared by wire and Solo export.
        private JoinBootstrapData SelectBootstrapRows(Guid playerId, long baselineTick, bool fullWorldExport, bool includeEoConditions,
            HashSet<uint> visibleItems, PlayerRecord joinPlayer, bool adminProjection, int itemLimit)
        {
            if (joinPlayer != null && joinPlayer.PlayerId != playerId)
                throw new ArgumentException("Join player identity mismatch.", nameof(joinPlayer));
            if (joinPlayer == null) Players.TryGetValue(playerId, out joinPlayer);
            var pr = joinPlayer;
            PlayerRecord player = pr ?? new PlayerRecord
                {
                    PlayerId = playerId,
                    SupportPos = fullWorldExport ? DefaultSpawnPos : Vector3.zero,
                    SupportRot = fullWorldExport ? DefaultSpawnRot : Quaternion.identity,
                };
            if (playerId != Guid.Empty &&
                pr != null &&
                Crews.TryGetValue(pr.CrewId, out CrewRecord crew) &&
                crew != null &&
                crew.UseSharedTreasury &&
                (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1))
            {
                player = pr.Clone();
                player.Currencies = (int[])(crew.Treasury ?? new int[4]).Clone();
            }
            bool Unavailable(uint id) => id != 0 && (PrefabAuthority.Hidden.Contains(id) ||
                (Items.TryGetValue(id, out var item) && item != null && !AllowsPrefab(item.PrefabIndex)));
            if (!fullWorldExport && PrefabAuthority != null && player.BeltItemIds != null &&
                Array.Exists(player.BeltItemIds, Unavailable))
            {
                player = player.Clone();
                for (int i = 0; i < player.BeltItemIds.Length; i++)
                    if (Unavailable(player.BeltItemIds[i])) player.BeltItemIds[i] = 0;
            }
            Vector3 spawnPos = player.SupportPos;
            if (player.SupportKind == SupportAnchorKind.Vessel &&
                Vessels.TryGetValue(player.SupportVesselId, out var sv) &&
                sv != null && !sv.IsStored)
                spawnPos = sv.RealPos;

            var vesselsSorted = new List<VesselRecord>(Vessels.Count);
            foreach (var v in Vessels.Values)
            {
                if (v != null && !v.IsStored)
                    vesselsSorted.Add(v);
            }
            vesselsSorted.Sort((a, b) =>
            {
                int cmp = a.BoatIndex.CompareTo(b.BoatIndex);
                return cmp != 0 ? cmp : a.VesselId.CompareTo(b.VesselId);
            });

            var localItems = new List<ItemRecord>();
            void Include(ItemRecord item)
            {
                JoinBootstrapCodec.RequireItemCount(localItems.Count + 1, itemLimit);
                localItems.Add(item);
            }
            foreach (var item in Items.Values)
            {
                if (item.Placement == ItemPlacementKind.Tombstone)
                {
                    if (adminProjection && !fullWorldExport && item.TombstoneReason==AdminQuarantineVault.Hidden && AdminQuarantineVault.Contains(this,item.ItemId))
                        Include(new ItemRecord {ItemId=item.ItemId,ItemRevision=item.ItemRevision,LifecycleRevision=item.LifecycleRevision,
                            Placement=ItemPlacementKind.Tombstone,TombstoneReason=AdminQuarantineVault.Hidden});
                    continue;
                }
                if (!fullWorldExport && PrefabAuthority != null &&
                    (PrefabAuthority.Hidden.Contains(item.ItemId) || !PrefabAuthority.IsAllowed(item.PrefabIndex))) continue;
                if (IsItemAnchoredToStoredVessel(item)) continue;
                if (item.Placement == ItemPlacementKind.PlayerHand)
                {
                    // Export names an owner for player metadata, but never resumes a live hand.
                    if (fullWorldExport)
                    {
                        ItemRecord restored = item.Clone();
                        RestoreHandPlacement(restored);
                        Include(restored);
                    }
                    else if (playerId != Guid.Empty && item.HolderPlayerId == playerId)
                    {
                        Include(item);
                    }
                    continue;
                }
                if (item.Placement == ItemPlacementKind.PlayerBelt)
                {
                    if ((playerId != Guid.Empty && item.HolderPlayerId == playerId) ||
                        (fullWorldExport && item.HolderPlayerId == Guid.Empty && !VanillaOwnerImport.HasPending(this)))
                        Include(item);
                    continue;
                }
                ItemRecord cartRoot = CargoCarrierOwnership.ResolveCartRoot(this, item);
                if (cartRoot != null)
                {
                    if ((playerId != Guid.Empty && CargoCarrierOwnership.IsVisibleTo(cartRoot, playerId)) ||
                        (fullWorldExport && cartRoot.CargoCarrierOwnerPlayerId == Guid.Empty))
                        Include(item);
                    continue;
                }
                if (fullWorldExport || TryResolveItemRelevance(item, playerId, spawnPos))
                    Include(item);
            }
            // A wider export changes visibility, not attribution. A closed legacy
            // crate must not attach to a replacement journal in the owner's vanilla save.
            for (int i = 0; i < localItems.Count; i++)
            {
                var item = localItems[i];
                if(item.Placement!=ItemPlacementKind.Tombstone) visibleItems?.Add(item.ItemId);
                int projectedSlot = LegacyMissionCargoFence.ProjectSlot(this, item);
                if (projectedSlot == item.MissionIndex) continue;
                item = item.Clone();
                item.MissionIndex = projectedSlot;
                localItems[i] = item;
            }
            localItems.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));

            var allHouses = new List<ushort>(OwnedHouses.Keys);
            allHouses.Sort();
            var allHouseCrews = new Guid[allHouses.Count];
            var crewHouses = new List<ushort>();
            Guid viewerCrewId = pr != null ? pr.CrewId : Guid.Empty;
            for (int i = 0; i < allHouses.Count; i++)
            {
                ushort hk = allHouses[i];
                Guid hCrew = OwnedHouses.TryGetValue(hk, out Guid foundCrew) ? foundCrew : Guid.Empty;
                allHouseCrews[i] = hCrew;
                if (viewerCrewId != Guid.Empty && hCrew == viewerCrewId)
                    crewHouses.Add(hk);
            }

            return new JoinBootstrapData
            {
                WorldId = WorldId,
                SchemaVersion = CurrentSchemaVersion,
                WorldEpoch = WorldEpoch,
                BaselineTick = baselineTick,
                GameDay = GameDay,
                TimeOfDay = TimeOfDay,
                DomainRevision = DomainRevision,
                Player = player,
                MushroomDose = fullWorldExport ? default : GetRecoverableMushroom(playerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                Vessels = vesselsSorted,
                Items = localItems,
                IncludeEoConditions = includeEoConditions,
                AllPurchasedHouses = allHouses.ToArray(),
                PlayerCrewHouses = crewHouses.ToArray(),
                AllPurchasedHouseCrewIds = allHouseCrews,
            };
        }

        public bool IsActiveWorldVessel(Guid vesselId)
            => vesselId != Guid.Empty && Vessels.TryGetValue(vesselId, out VesselRecord vr) && vr != null && !vr.IsStored;

        public bool IsItemAnchoredToStoredVessel(ItemRecord item)
        {
            ItemRecord cur = item;
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                    return false;
                // A nested item's cached vessel can predate the last move of its container.
                if (cur.ParentItemId != 0 && Items.TryGetValue(cur.ParentItemId, out ItemRecord parent))
                {
                    cur = parent;
                    continue;
                }
                return cur.Placement != ItemPlacementKind.WorldShore &&
                    cur.VesselId != Guid.Empty && Vessels.TryGetValue(cur.VesselId, out VesselRecord vr) && vr != null && vr.IsStored;
            }
            return false;
        }

        private bool TryResolveItemRelevance(ItemRecord item, Guid playerId, Vector3 spawnPos)
        {
            ItemRecord cur = item;
            for (int depth = 0; depth < 8 && cur != null; depth++)
            {
                if (cur.Placement == ItemPlacementKind.Tombstone)
                    return false;
                if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                    return cur.HolderPlayerId == playerId;
                if (cur.Placement == ItemPlacementKind.VesselDeck)
                    return IsActiveWorldVessel(cur.VesselId);
                if ((cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture) && cur.ParentItemId != 0)
                {
                    if (Items.TryGetValue(cur.ParentItemId, out ItemRecord parent))
                    {
                        cur = parent;
                        continue;
                    }
                    if (IsActiveWorldVessel(cur.VesselId))
                        return true;
                    return false;
                }
                if (IsActiveWorldVessel(cur.VesselId))
                    return true;
                if (WorldServerHost.CargoCarrierIndex(cur) >= 0)
                    return CargoCarrierOwnership.IsVisibleTo(cur, playerId);
                if (!string.IsNullOrEmpty(cur.SceneKey) &&
                    (cur.SceneKey.IndexOf("parent:", StringComparison.Ordinal) >= 0 ||
                     cur.SceneKey.IndexOf("inv:", StringComparison.Ordinal) >= 0))
                    return true;
                return (cur.LocalPos - spawnPos).sqrMagnitude <= 3000f * 3000f;
            }
            return false;
        }

        public byte[] BuildJoinBootstrapCompressed(Guid playerId, long baselineTick, out int rawBytes, out uint rawCrc32) =>
            BuildJoinBootstrapCompressed(playerId, baselineTick, out rawBytes, out rawCrc32, false);

        internal byte[] BuildJoinBootstrapCompressed(Guid playerId, long baselineTick, out int rawBytes, out uint rawCrc32,
            bool includeEoConditions, HashSet<uint> visibleItems = null, PlayerRecord joinPlayer = null, bool adminProjection = false, bool largeWorld = true)
        {
            byte[] raw = BuildJoinBootstrapRaw(playerId, baselineTick, false, includeEoConditions, visibleItems, joinPlayer, adminProjection, largeWorld);
            rawBytes = raw.Length;
            rawCrc32 = Crc32.Compute(raw);
            return JoinBootstrapCodec.PackForTransfer(raw);
        }

        public byte[] SerializeWorldState()
        {
            if (WorldEpoch == 0) throw new InvalidDataException("World epoch must be nonzero.");
            RentalWal.RequireMarkedCheckpoint(this);
            PersistSpawnSidecar();
            PersistHousesSidecar();
            SaveMushroomDoses();
            CargoStorageCalendar.Save(this);
            CargoCarrierOwnership.Save(this);
            using (var ms = new MemoryStream(8192))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                bw.Write(IsDurableCommandWorld ? DurableCommandWorldMagic : 0x57535437u);
                bw.Write(IsDurableCommandWorld ? DurableCommandSchemaVersion : CurrentSchemaVersion);
                bw.Write(WorldId ?? "");
                bw.Write(ServerTick);
                bw.Write(GameDay);
                bw.Write(TimeOfDay);
                bw.Write(LastOperationId);
                bw.Write(DomainRevision);
                bw.Write(NextItemId);
                bw.Write(NextBoatIndex);

                var vessels = new List<VesselRecord>(Vessels.Values);
                if (vessels.Count > MaxVesselRecords)
                    throw new InvalidDataException("Too many vessels in world state.");
                vessels.Sort((a, b) =>
                {
                    int cmp = a.BoatIndex.CompareTo(b.BoatIndex);
                    return cmp != 0 ? cmp : a.VesselId.CompareTo(b.VesselId);
                });
                bw.Write(vessels.Count);
                bool paidVesselLayout = RequiresPaidVesselService;
                foreach (var vessel in vessels)
                {
                    if (!paidVesselLayout && (vessel.LastPaidServiceOp != 0 || vessel.LastPaidServiceGeneration != 0))
                        throw new InvalidDataException("A world without the required paid vessel layout cannot discard service evidence.");
                    WriteVessel(bw, vessel, CurrentSchemaVersion);
                    // Storage metadata stays out of the Protocol 142 join manifest.
                    bw.Write(vessel.StorageKind);
                    bw.Write(vessel.StorageNote ?? "");
                    bw.Write(vessel.AdminOperation ?? "");
                }

                var items = new List<ItemRecord>(Items.Values);
                items.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
                bw.Write(items.Count);
                bool wallLayout = RequiresNativeWalls;
                bool lampLayout = RequiresNativeLampSockets;
                for (int i = 0; i < items.Count; i++)
                {
                    if (!wallLayout && items[i].NativeWall.HasValue ||
                        !lampLayout && items[i].NativeSocket != NativeSocketKind.None)
                        throw new InvalidDataException("A legacy layout cannot discard native fitting identities.");
                    WriteItem(bw, items[i]);
                }

                EoCargoConditions.Save(this, items);
                var sidecarKeys = new List<string>(Sidecars.Keys);
                sidecarKeys.Sort(StringComparer.Ordinal);
                bw.Write(sidecarKeys.Count);
                for (int i = 0; i < sidecarKeys.Count; i++)
                {
                    string key = sidecarKeys[i];
                    byte[] val = Sidecars[key] ?? Array.Empty<byte>();
                    bw.Write(key);
                    bw.Write(val.Length);
                    if (val.Length > 0) bw.Write(val);
                }
                // WST6 optionally ended with manual restores. WST7 always frames
                // this section before appending later world-level metadata.
                int restoredCount = 0;
                foreach (var vessel in vessels)
                    if (vessel.LastManualRestoreUtcMs > 0) restoredCount++;
                bw.Write(restoredCount);
                foreach (var vessel in vessels)
                {
                    if (vessel.LastManualRestoreUtcMs <= 0) continue;
                    WriteGuid(bw, vessel.VesselId);
                    bw.Write(vessel.LastManualRestoreUtcMs);
                }
                bw.Write(WorldEpoch);
                if (paidVesselLayout) PaidVesselServiceSnapshot.Write(bw, this);
                if (RequiresNativeWalls) NativeWallSnapshot.Write(bw, this);
                if (RequiresNativeLampSockets) NativeLampSocketSnapshot.Write(bw, this);
                return ms.ToArray();
            }
        }

        public void LoadWorldState(byte[] data) => LoadWorldState(data, out _);

        internal void LoadWorldState(byte[] data, out int formatVersion)
        {
            using (var ms = new MemoryStream(data, false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, true))
            {
                uint magic = br.ReadUInt32();
                if (magic == 0x57535431u) formatVersion = 1;
                else if (magic == 0x57535432u) formatVersion = 2;
                else if (magic == 0x57535433u) formatVersion = 3;
                else if (magic == 0x57535434u) formatVersion = 4;
                else if (magic == 0x57535435u) formatVersion = 5;
                else if (magic == 0x57535436u) formatVersion = 6;
                else if (magic == 0x57535437u) formatVersion = 7;
                else if (magic == DurableCommandWorldMagic) formatVersion = DurableCommandSchemaVersion;
                else throw new InvalidDataException("Invalid world-state.bin magic.");
                SchemaVersion = br.ReadInt32();
                if (formatVersion >= 7 && SchemaVersion != formatVersion)
                    throw new InvalidDataException("Unexpected world-state schema version.");
                WorldId = br.ReadString();
                ServerTick = br.ReadInt64();
                GameDay = br.ReadInt32();
                float rawTod = br.ReadSingle();
                TimeOfDay = NormalizeTimeOfDay(rawTod);
                LastOperationId = br.ReadUInt64();
                DomainRevision = br.ReadUInt32();
                NextItemId = br.ReadUInt32();
                NextBoatIndex = br.ReadUInt16();

                Vessels.Clear();
                VesselByBoatIndex.Clear();
                int vCount = ReadCheckedCount(br, MaxVesselRecords, MinVesselBytes);
                for (int i = 0; i < vCount; i++)
                {
                    var v = ReadVessel(br, formatVersion);
                    if (formatVersion >= 6)
                    {
                        byte kind = br.ReadByte();
                        if (kind > 3 || v.IsStored != (kind != 0)) throw new InvalidDataException("Invalid vessel storage state");
                        v.StorageKind = kind;
                        v.StorageNote = br.ReadString();
                        v.AdminOperation = br.ReadString();
                    }
                    Vessels[v.VesselId] = v;
                    VesselByBoatIndex[v.BoatIndex] = v.VesselId;
                }

                Items.Clear();
                int iCount = ReadCheckedCount(br, MaxStoredItemRecords, 32);
                for (int i = 0; i < iCount; i++)
                {
                    var item = ReadItem(br, formatVersion);
                    Items[item.ItemId] = item;
                }

                Sidecars.Clear();
                int sCount = ReadCheckedCount(br, MaxInlineSidecarEntries, 6);
                for (int i = 0; i < sCount; i++)
                {
                    string key = br.ReadString();
                    byte[] blob = ReadCheckedBytes(br, 16 * 1024 * 1024);
                    Sidecars[key] = blob;
                }
                if (formatVersion >= 7 || (formatVersion == 6 && ms.Position < ms.Length))
                {
                    int restoredCount = ReadCheckedCount(br, vCount, 24);
                    for (int i = 0; i < restoredCount; i++)
                    {
                        Guid id = ReadGuid(br);
                        long restoredAt = br.ReadInt64();
                        if (!Vessels.TryGetValue(id, out var vessel) || restoredAt <= 0 || vessel.LastManualRestoreUtcMs != 0)
                            throw new InvalidDataException("Invalid manual vessel restore timestamp.");
                        vessel.LastManualRestoreUtcMs = restoredAt;
                    }
                }
                WorldEpoch = formatVersion >= 7 ? br.ReadUInt64() : 1UL;
                if (WorldEpoch == 0) throw new InvalidDataException("World epoch must be nonzero.");
                if (RequiresPaidVesselService) PaidVesselServiceSnapshot.Read(br, this);
                if (RequiresNativeWalls) NativeWallSnapshot.Read(br, this);
                if (RequiresNativeLampSockets) NativeLampSocketSnapshot.Read(br, this);
                if (RequiresNativeWalls) NativeWallSnapshot.ValidateChildren(this);
                NativeLampSocketOwnership.Restore(RequiresNativeLampSockets ? Items.Values : (IEnumerable<ItemRecord>)Array.Empty<ItemRecord>());
                if (formatVersion >= 6 && ms.Position != ms.Length)
                    throw new InvalidDataException("Unexpected trailing bytes after the world-state trailer.");
                RentalWal.RequireMarkedCheckpoint(this);
                RestoreSpawnSidecar();
                RestoreHousesSidecar();
                LoadMushroomDoses();
                EoCargoConditions.Load(this);
                CargoStorageCalendar.Load(this);
                CargoCarrierOwnership.Load(this);
                if (SchemaVersion < CurrentSchemaVersion) SchemaVersion = CurrentSchemaVersion;
            }
        }

        public byte[] SerializeProfiles(IReadOnlyList<OperationReceiptRecord> receipts)
        {
            using (var ms = new MemoryStream(4096))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                var players = new List<PlayerRecord>(Players.Values);
                bool missionProfiles = players.Exists(p => p.HasPrivateMissionState);
                bw.Write(missionProfiles ? 0x50524F36u : 0x50524F35u); // PRO6 only when required
                players.Sort((a, b) => a.PlayerId.CompareTo(b.PlayerId));
                bw.Write(players.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    WritePlayer(bw, players[i], version: 5);
                    if (missionProfiles) WritePrivateMissionState(bw, players[i]);
                }

                var crews = new List<CrewRecord>(Crews.Values);
                crews.Sort((a, b) => a.CrewId.CompareTo(b.CrewId));
                bw.Write(crews.Count);
                for (int i = 0; i < crews.Count; i++)
                {
                    var c = crews[i];
                    WriteGuid(bw, c.CrewId);
                    bw.Write(c.Name ?? "");
                    bw.Write(c.UseSharedTreasury);
                    for (int n = 0; n < 4; n++) bw.Write(c.Treasury[n]);
                    bw.Write(c.MemberPlayerIds.Count);
                    for (int n = 0; n < c.MemberPlayerIds.Count; n++) WriteGuid(bw, c.MemberPlayerIds[n]);
                    bw.Write(c.OwnedVesselIds.Count);
                    for (int n = 0; n < c.OwnedVesselIds.Count; n++) WriteGuid(bw, c.OwnedVesselIds[n]);
                    bw.Write(c.ActiveContracts.Count);
                    for (int n = 0; n < c.ActiveContracts.Count; n++) WriteGuid(bw, c.ActiveContracts[n]);
                    // PRO2 crew extensions
                    WriteGuid(bw, c.LeaderPlayerId);
                    bw.Write(c.IsExplicitTeam);
                    bw.Write(c.IsGlobalSingleCrew);
                    bw.Write(c.StarterGrantClaimed);
                    List<MissionEntry> savedMissions = c.SavedMissions ?? new List<MissionEntry>();
                    bw.Write(savedMissions.Count);
                    for (int n = 0; n < savedMissions.Count; n++)
                        WriteSavedMission(bw, savedMissions[n]);
                    bw.Write((byte)c.JoinPolicy);
                    bw.Write(c.PendingJoinRequests.Count);
                    foreach (Guid applicant in c.PendingJoinRequests) WriteGuid(bw, applicant);
                }

                var contracts = new List<ContractRecord>(Contracts.Values);
                contracts.Sort((a, b) => a.ContractId.CompareTo(b.ContractId));
                bw.Write(contracts.Count);
                for (int i = 0; i < contracts.Count; i++)
                {
                    var ct = contracts[i];
                    WriteGuid(bw, ct.ContractId);
                    bw.Write(ct.OriginPortId);
                    bw.Write(ct.DestinationPortId);
                    bw.Write(ct.GoodPrefabIndex);
                    bw.Write(ct.GoodCount);
                    bw.Write(ct.DeliveredCount);
                    bw.Write(ct.TotalPrice);
                    bw.Write(ct.CurrencyIndex);
                    bw.Write(ct.DueDay);
                    WriteGuid(bw, ct.OwnerPlayerId);
                    WriteGuid(bw, ct.CrewId);
                    bw.Write(ct.IsCrewContract);
                    bw.Write(ct.Completed);
                    bw.Write(ct.Abandoned);
                    bw.Write(ct.CargoItemIds.Count);
                    for (int n = 0; n < ct.CargoItemIds.Count; n++) bw.Write(ct.CargoItemIds[n]);
                }

                int rCount = receipts != null ? receipts.Count : 0;
                bw.Write(rCount);
                for (int i = 0; i < rCount; i++)
                {
                    var rec = receipts[i];
                    bw.Write(rec.OperationId);
                    WriteGuid(bw, rec.PlayerId);
                    WriteGuid(bw, rec.ClientRequestGuid);
                    bw.Write(rec.OpKind);
                    bw.Write(rec.Status);
                    bw.Write(rec.DomainRevision);
                    bw.Write(rec.UtcMs);
                    byte[] payload = rec.ResultPayload ?? Array.Empty<byte>();
                    bw.Write(payload.Length);
                    if (payload.Length > 0) bw.Write(payload);
                }

                return ms.ToArray();
            }
        }

        public List<OperationReceiptRecord> LoadProfiles(byte[] data)
        {
            var receipts = new List<OperationReceiptRecord>();
            using (var ms = new MemoryStream(data, false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, true))
            {
                uint magic = br.ReadUInt32();
                int formatVersion;
                if (magic == 0x50524F31u) formatVersion = 1;
                else if (magic == 0x50524F32u) formatVersion = 2;
                else if (magic == 0x50524F33u) formatVersion = 3;
                else if (magic == 0x50524F34u) formatVersion = 4;
                else if (magic == 0x50524F35u) formatVersion = 5;
                else if (magic == 0x50524F36u) formatVersion = 6;
                else throw new InvalidDataException("Invalid profiles.bin magic.");

                Players.Clear();
                int pCount = ReadCheckedCount(br, 100000, 64);
                for (int i = 0; i < pCount; i++)
                {
                    // PRO6 extends the private profile, not the shared PRO5 player row.
                    var p = ReadPlayer(br, Math.Min(formatVersion, 5));
                    if (formatVersion >= 6) ReadPrivateMissionState(br, p);
                    if (formatVersion == 1)
                        p.HasCompletedInitialSpawn = true;
                    p.IsOnline = false;
                    p.CurrentNetId = 0;
                    p.CurrentBubbleId = 0;
                    Players[p.PlayerId] = p;
                }

                Crews.Clear();
                int cCount = ReadCheckedCount(br, 100000, 32);
                for (int i = 0; i < cCount; i++)
                {
                    var c = new CrewRecord
                    {
                        CrewId = ReadGuid(br),
                        Name = br.ReadString(),
                        UseSharedTreasury = br.ReadBoolean(),
                    };
                    for (int n = 0; n < 4; n++) c.Treasury[n] = br.ReadInt32();
                    int mLen = ReadCheckedCount(br, 10000, 16);
                    for (int n = 0; n < mLen; n++) c.MemberPlayerIds.Add(ReadGuid(br));
                    int vLen = ReadCheckedCount(br, MaxVesselRecords, 16);
                    for (int n = 0; n < vLen; n++) c.OwnedVesselIds.Add(ReadGuid(br));
                    int kLen = ReadCheckedCount(br, 10000, 16);
                    for (int n = 0; n < kLen; n++) c.ActiveContracts.Add(ReadGuid(br));
                    if (formatVersion >= 2)
                    {
                        c.LeaderPlayerId = ReadGuid(br);
                        c.IsExplicitTeam = br.ReadBoolean();
                        c.IsGlobalSingleCrew = br.ReadBoolean();
                        c.StarterGrantClaimed = br.ReadBoolean();
                        int smLen = ReadCheckedCount(br, 32, 32);
                        for (int n = 0; n < smLen; n++) c.SavedMissions.Add(ReadSavedMission(br));
                    }
                    else
                    {
                        c.LeaderPlayerId = c.MemberPlayerIds.Count > 0 ? c.MemberPlayerIds[0] : Guid.Empty;
                        c.IsExplicitTeam = c.MemberPlayerIds.Count > 1 || c.UseSharedTreasury;
                    }
                    if (formatVersion >= 5)
                    {
                        byte rawPolicy = br.ReadByte();
                        if (rawPolicy > (byte)CrewJoinPolicy.ByRequest)
                            throw new InvalidDataException("Invalid crew join policy: " + rawPolicy);
                        c.JoinPolicy = (CrewJoinPolicy)rawPolicy;
                        int requests = ReadCheckedCount(br, 16, 16);
                        for (int n = 0; n < requests; n++) c.PendingJoinRequests.Add(ReadGuid(br));
                    }
                    Crews[c.CrewId] = c;
                }

                Contracts.Clear();
                int ctCount = ReadCheckedCount(br, 100000, 32);
                for (int i = 0; i < ctCount; i++)
                {
                    var ct = new ContractRecord
                    {
                        ContractId = ReadGuid(br),
                        OriginPortId = br.ReadInt32(),
                        DestinationPortId = br.ReadInt32(),
                        GoodPrefabIndex = br.ReadInt32(),
                        GoodCount = br.ReadInt32(),
                        DeliveredCount = br.ReadInt32(),
                        TotalPrice = br.ReadInt32(),
                        CurrencyIndex = br.ReadInt32(),
                        DueDay = br.ReadInt32(),
                        OwnerPlayerId = ReadGuid(br),
                        CrewId = ReadGuid(br),
                        IsCrewContract = br.ReadBoolean(),
                        Completed = br.ReadBoolean(),
                        Abandoned = br.ReadBoolean(),
                    };
                    int itemLen = ReadCheckedCount(br, 10000, 4);
                    for (int n = 0; n < itemLen; n++) ct.CargoItemIds.Add(br.ReadUInt32());
                    Contracts[ct.ContractId] = ct;
                }

                int rCount = ReadCheckedCount(br, 500000, 40);
                for (int i = 0; i < rCount; i++)
                {
                    var rec = new OperationReceiptRecord
                    {
                        OperationId = br.ReadUInt64(),
                        PlayerId = ReadGuid(br),
                        ClientRequestGuid = ReadGuid(br),
                        OpKind = br.ReadUInt16(),
                        Status = br.ReadByte(),
                        DomainRevision = br.ReadUInt32(),
                        UtcMs = br.ReadInt64(),
                    };
                    rec.ResultPayload = ReadCheckedBytes(br, 1024 * 1024);
                    receipts.Add(rec);
                }
            }
            foreach (Guid owner in MushroomDoses.Keys)
                if (!Players.ContainsKey(owner)) throw new InvalidDataException("A pending mushroom dose has no saved owner.");
            return receipts;
        }

        public byte[] SerializeMarkets()
        {
            using (var ms = new MemoryStream(4096))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                bw.Write(0x4D4B5431u); // "MKT1"
                bw.Write(CurrencyRates.FxDay);
                double[] rates = CurrencyRates.Rates ?? Array.Empty<double>();
                bw.Write(rates.Length);
                for (int i = 0; i < rates.Length; i++) bw.Write(rates[i]);

                bw.Write(ActiveEvents.Count);
                for (int i = 0; i < ActiveEvents.Count; i++)
                {
                    var ev = ActiveEvents[i];
                    bw.Write(ev.EventId);
                    bw.Write(ev.PortId);
                    bw.Write(ev.GoodId);
                    bw.Write(ev.StartDay);
                    bw.Write(ev.EndDay);
                    bw.Write(ev.Amount);
                }

                var markets = new List<PortMarketRecord>(Markets.Values);
                markets.Sort((a, b) => a.PortId.CompareTo(b.PortId));
                bw.Write(markets.Count);
                for (int m = 0; m < markets.Count; m++)
                {
                    var p = markets[m];
                    bw.Write(p.PortId);
                    bw.Write(p.PortRevision);
                    bw.Write(p.OfferSeedDay);
                    WriteVec3(bw, p.WorldPos);

                    bw.Write(p.Goods.Count);
                    for (int i = 0; i < p.Goods.Count; i++)
                    {
                        var g = p.Goods[i];
                        bw.Write(g.GoodId);
                        bw.Write(g.Supply);
                        bw.Write(g.BasePrice);
                        bw.Write(g.CurrentPrice);
                    }

                    bw.Write(p.Shelves.Count);
                    for (int i = 0; i < p.Shelves.Count; i++)
                    {
                        var s = p.Shelves[i];
                        bw.Write(s.MerchantKey ?? "");
                        bw.Write(s.SlotKey);
                        bw.Write(s.PrefabIndex);
                        bw.Write(s.Price);
                        bw.Write(s.CurrencyIndex);
                        WriteVec3(bw, s.SpawnPos);
                        bw.Write(s.Sold);
                    }

                    bw.Write(p.BoatListings.Count);
                    for (int i = 0; i < p.BoatListings.Count; i++)
                    {
                        var b = p.BoatListings[i];
                        bw.Write(b.BerthKey);
                        WriteGuid(bw, b.VesselId);
                        bw.Write(b.PrefabIndex);
                        bw.Write(b.Price);
                        bw.Write(b.CurrencyIndex);
                        WriteVec3(bw, b.DockPos);
                        bw.Write(b.Purchased);
                    }
                }
                return ms.ToArray();
            }
        }

        public void LoadMarkets(byte[] data)
        {
            using (var ms = new MemoryStream(data, false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, true))
            {
                if (br.ReadUInt32() != 0x4D4B5431u)
                    throw new InvalidDataException("Invalid markets.bin magic.");

                int fxDay = br.ReadInt32();
                int rCount = ReadCheckedCount(br, 64, 8);
                double[] rates = new double[rCount];
                for (int i = 0; i < rCount; i++) rates[i] = br.ReadDouble();
                CurrencyRates = new CurrencyRatesDto { FxDay = fxDay, Rates = rates };

                ActiveEvents.Clear();
                int eCount = ReadCheckedCount(br, 10000, 24);
                for (int i = 0; i < eCount; i++)
                {
                    ActiveEvents.Add(new ActiveEventsDto
                    {
                        EventId = br.ReadInt32(),
                        PortId = br.ReadInt32(),
                        GoodId = br.ReadInt32(),
                        StartDay = br.ReadInt32(),
                        EndDay = br.ReadInt32(),
                        Amount = br.ReadSingle(),
                    });
                }

                Markets.Clear();
                int mCount = ReadCheckedCount(br, 4096, 16);
                for (int i = 0; i < mCount; i++)
                {
                    var p = new PortMarketRecord
                    {
                        PortId = br.ReadInt32(),
                        PortRevision = br.ReadUInt32(),
                        OfferSeedDay = br.ReadInt32(),
                        WorldPos = ReadVec3(br),
                    };

                    int gCount = ReadCheckedCount(br, 4096, 16);
                    for (int n = 0; n < gCount; n++)
                    {
                        p.Goods.Add(new MarketGoodsDto
                        {
                            GoodId = br.ReadInt32(),
                            Supply = br.ReadSingle(),
                            BasePrice = br.ReadSingle(),
                            CurrentPrice = br.ReadSingle(),
                        });
                    }

                    int sCount = ReadCheckedCount(br, 4096, 16);
                    for (int n = 0; n < sCount; n++)
                    {
                        p.Shelves.Add(new ShopShelfState
                        {
                            PortId = p.PortId,
                            MerchantKey = br.ReadString(),
                            SlotKey = br.ReadInt32(),
                            PrefabIndex = br.ReadInt32(),
                            Price = br.ReadInt32(),
                            CurrencyIndex = br.ReadInt32(),
                            SpawnPos = ReadVec3(br),
                            Sold = br.ReadBoolean(),
                        });
                    }

                    int bCount = ReadCheckedCount(br, 1024, 24);
                    for (int n = 0; n < bCount; n++)
                    {
                        p.BoatListings.Add(new BoatListingRecord
                        {
                            PortId = p.PortId,
                            BerthKey = br.ReadInt32(),
                            VesselId = ReadGuid(br),
                            PrefabIndex = br.ReadInt32(),
                            Price = br.ReadInt32(),
                            CurrencyIndex = br.ReadInt32(),
                            DockPos = ReadVec3(br),
                            Purchased = br.ReadBoolean(),
                        });
                    }

                    Markets[p.PortId] = p;
                }
            }
        }

        // One representability contract for trusted/native import, detached import and checkpoint writing.
        // Readers may inspect a bounded diagnostic projection; publication must never silently use that projection.
        internal static string VesselRigProblem(int scene, int parts, int colors, int sails, string modRig)
        {
            string reason = parts > VesselManifestDto.MaxParts ? parts + " part selections (limit " + VesselManifestDto.MaxParts + ")" :
                colors > VesselManifestDto.MaxColors ? colors + " colors (limit " + VesselManifestDto.MaxColors + ")" :
                sails > VesselManifestDto.MaxSails ? sails + " sails (limit " + VesselManifestDto.MaxSails + ")" :
                modRig != null && modRig.Length > RefitBody.MaxModRigChars ? modRig.Length + " mod rig characters (limit " + RefitBody.MaxModRigChars + ")" : null;
            return reason == null ? null : "Ship #" + scene + " has " + reason + "; the complete rig cannot be represented.";
        }

        internal static void WriteVessel(BinaryWriter bw, VesselRecord v, int version = CurrentSchemaVersion)
        {
            string problem = VesselRigProblem(v.BoatIndex, v.PartLayout?.Length ?? 0, v.HullColors?.Length ?? 0,
                v.Sails?.Length ?? 0, v.ModRig);
            if (problem != null) throw new InvalidDataException(problem);
            if (version >= 3 && v.Sails != null && Array.Exists(v.Sails, s => s == null))
                throw new InvalidDataException("Ship #" + v.BoatIndex + " has an unreadable sail.");
            WriteGuid(bw, v.VesselId);
            bw.Write(v.BoatIndex);
            bw.Write(v.Generation);
            bw.Write(v.PrefabIndex);
            WriteGuid(bw, v.OwnerCrewId);
            bw.Write((byte)v.SimState);
            bw.Write(v.AssignedBubbleId);
            WriteVec3(bw, v.RealPos);
            WriteQuat(bw, v.Rot);
            WriteVec3(bw, v.LinearVel);
            WriteVec3(bw, v.AngularVel);

            float[] ropes = v.RopeLengths ?? Array.Empty<float>();
            bw.Write(ropes.Length);
            for (int i = 0; i < ropes.Length; i++) bw.Write(ropes[i]);

            bw.Write(v.RudderInput);
            bw.Write(v.WheelLocked);
            bw.Write(v.AnchorSet);
            bw.Write(v.AnchorHeld);
            bw.Write(v.AnchorLength);

            bw.Write(v.Moorings.Count);
            for (int i = 0; i < v.Moorings.Count; i++)
            {
                var m = v.Moorings[i];
                bw.Write(m.MooringIndex);
                bw.Write(m.IsVesselTarget);
                bw.Write(m.TargetDockId);
                bw.Write(m.TargetBoatIndex);
                bw.Write(m.TargetCleatIndex);
                bw.Write(m.SpringLength);
                bw.Write(m.IsActive);
                if (version >= 2)
                    WriteVec3(bw, m.TargetRealPos);
            }

            bw.Write(v.HullDamage);
            bw.Write(v.WaterLevel);
            bw.Write(v.Oakum);

            int[] parts = v.PartLayout ?? Array.Empty<int>();
            int partCount = parts.Length;
            bw.Write(partCount);
            for (int i = 0; i < partCount; i++) bw.Write(parts[i]);

            int[] colors = v.HullColors ?? Array.Empty<int>();
            int colorCount = colors.Length;
            bw.Write(colorCount);
            for (int i = 0; i < colorCount; i++) bw.Write(colors[i]);

            WriteGuid(bw, v.ActiveYardVisitId);
            bw.Write(v.LastCheckpointTick);
            bw.Write(v.ParkedAtUtcMs);
            if (version >= 2)
            {
                bw.Write(v.NeedsInitialDockMooring);
                WriteGuid(bw, v.OriginalOwnerPlayerId);
            }
            if (version >= 3)
            {
                bw.Write(v.CustomName ?? "");
                bw.Write(v.PurchasePriceGold);
                bw.Write(v.StarterSetPending);
                bw.Write(v.HasCustomRig);
                NetSailConfiguration[] sails = v.Sails ?? Array.Empty<NetSailConfiguration>();
                int sailCount = sails.Length;
                bw.Write(sailCount);
                for (int i = 0; i < sailCount; i++)
                {
                    NetSailConfiguration sc = sails[i];
                    bw.Write(sc.Prefab);
                    bw.Write(sc.Mast);
                    bw.Write(sc.Color);
                    bw.Write(sc.Height);
                    bw.Write(sc.MinAngle);
                    bw.Write(sc.MaxAngle);
                    bw.Write(sc.Health);
                    bw.Write(sc.ScaleY);
                    bw.Write(sc.ScaleZ);
                }
                bw.Write(v.ModRig ?? "");
            }
            if (version >= 4)
            {
                bw.Write(v.IsStored);
                bw.Write(v.IsStarterVessel);
                bw.Write(v.StarterRegion);
                bw.Write(v.HasLeftStarterHarbour);
                bw.Write(v.StoredAtUtcMs);
                if (version >= 5) bw.Write(v.PrivateControls);
            }
        }

        // Distinguish an intact, authored rig that this format cannot represent from corrupt/truncated storage.
        // The checkpoint chooser must not quietly select earlier progress in the former case.
        internal sealed class UnsupportedVesselRigException : IOException
        {
            internal UnsupportedVesselRigException(string reason) : base(reason) { }
        }

        private static int ReadRigCount(BinaryReader reader, int max, int minWidth, int scene, string dimension)
        {
            int count = ReadCheckedCount(reader, int.MaxValue, minWidth);
            if (count > max) throw new UnsupportedVesselRigException("Ship #" + scene + " has " + count + " " + dimension +
                " (limit " + max + "). The selected checkpoint requires a reader that supports its full rig.");
            return count;
        }

        internal static VesselRecord ReadVessel(BinaryReader br, int version = CurrentSchemaVersion)
        {
            var v = new VesselRecord
            {
                VesselId = ReadGuid(br),
                BoatIndex = br.ReadUInt16(),
                Generation = br.ReadUInt32(),
                PrefabIndex = br.ReadInt32(),
                OwnerCrewId = ReadGuid(br),
                SimState = (VesselSimState)br.ReadByte(),
                AssignedBubbleId = br.ReadUInt32(),
                RealPos = ReadVec3(br),
                Rot = ReadQuat(br),
                LinearVel = ReadVec3(br),
                AngularVel = ReadVec3(br),
            };
            int rCount = ReadCheckedCount(br, 1024, 4);
            v.RopeLengths = rCount == 0 ? Array.Empty<float>() : new float[rCount];
            for (int i = 0; i < rCount; i++) v.RopeLengths[i] = br.ReadSingle();

            v.RudderInput = br.ReadSingle();
            v.WheelLocked = br.ReadBoolean();
            v.AnchorSet = br.ReadBoolean();
            v.AnchorHeld = br.ReadBoolean();
            v.AnchorLength = br.ReadSingle();

            int mCount = ReadCheckedCount(br, 256, version >= 2 ? 24 : 12);
            for (int i = 0; i < mCount; i++)
            {
                var m = new MooringLinkDto
                {
                    MooringIndex = br.ReadByte(),
                    IsVesselTarget = br.ReadBoolean(),
                    TargetDockId = br.ReadInt32(),
                    TargetBoatIndex = br.ReadUInt16(),
                    TargetCleatIndex = br.ReadInt32(),
                    SpringLength = br.ReadSingle(),
                    IsActive = br.ReadBoolean(),
                };
                if (version >= 2)
                    m.TargetRealPos = ReadVec3(br);
                v.Moorings.Add(m);
            }

            v.HullDamage = br.ReadSingle();
            v.WaterLevel = br.ReadSingle();
            v.Oakum = br.ReadSingle();

            int pCount = ReadRigCount(br, VesselManifestDto.MaxParts, 4, v.BoatIndex, "parts");
            v.PartLayout = pCount == 0 ? Array.Empty<int>() : new int[pCount];
            for (int i = 0; i < pCount; i++) v.PartLayout[i] = br.ReadInt32();

            int cCount = ReadRigCount(br, VesselManifestDto.MaxColors, 4, v.BoatIndex, "colors");
            v.HullColors = cCount == 0 ? Array.Empty<int>() : new int[cCount];
            for (int i = 0; i < cCount; i++) v.HullColors[i] = br.ReadInt32();

            v.ActiveYardVisitId = ReadGuid(br);
            v.LastCheckpointTick = br.ReadInt64();
            v.ParkedAtUtcMs = br.ReadInt64();
            if (version >= 2)
            {
                v.NeedsInitialDockMooring = br.ReadBoolean();
                v.OriginalOwnerPlayerId = ReadGuid(br);
            }
            if (version >= 3)
            {
                v.CustomName = br.ReadString();
                if (v.CustomName.Length > VesselManifestDto.MaxCustomNameChars)
                    v.CustomName = v.CustomName.Substring(0, VesselManifestDto.MaxCustomNameChars);
                v.PurchasePriceGold = br.ReadInt32();
                v.StarterSetPending = br.ReadBoolean();
                v.HasCustomRig = br.ReadBoolean();
                int sCount = ReadRigCount(br, VesselManifestDto.MaxSails, 36, v.BoatIndex, "sails");
                v.Sails = sCount == 0 ? Array.Empty<NetSailConfiguration>() : new NetSailConfiguration[sCount];
                for (int i = 0; i < sCount; i++)
                {
                    v.Sails[i] = new NetSailConfiguration
                    {
                        Prefab = br.ReadInt32(),
                        Mast = br.ReadInt32(),
                        Color = br.ReadInt32(),
                        Height = br.ReadSingle(),
                        MinAngle = br.ReadSingle(),
                        MaxAngle = br.ReadSingle(),
                        Health = br.ReadSingle(),
                        ScaleY = br.ReadSingle(),
                        ScaleZ = br.ReadSingle(),
                    };
                }
                v.ModRig = br.ReadString();
                if (v.ModRig.Length > RefitBody.MaxModRigChars)
                    throw new UnsupportedVesselRigException("Ship #" + v.BoatIndex + " has oversized mod rig metadata.");
            }
            if (version >= 4)
            {
                v.IsStored = br.ReadBoolean();
                v.IsStarterVessel = br.ReadBoolean();
                v.StarterRegion = br.ReadByte();
                v.HasLeftStarterHarbour = br.ReadBoolean();
                v.StoredAtUtcMs = br.ReadInt64();
                if (version >= 5) v.PrivateControls = br.ReadBoolean();
            }
            else
            {
                v.IsStarterVessel = v.PurchasePriceGold <= 2500 &&
                    (v.PrefabIndex == 10 || v.PrefabIndex == 40 || v.PrefabIndex == 80 || v.PrefabIndex == 90);
                v.StarterRegion = (v.PrefabIndex == 90 || v.PrefabIndex == 80) ? (byte)1
                    : (v.PrefabIndex == 40 ? (byte)2 : (byte)0);
                if (v.IsStarterVessel)
                {
                    GetRegionStarterSpec(v.StarterRegion, out _, out Vector3 pierPos, out _, out _, out _, out _, out _, out _, out _, out _);
                    v.HasLeftStarterHarbour = (v.RealPos - pierPos).sqrMagnitude > 250f * 250f;
                }
            }
            return v;
        }

        internal static void WriteItem(BinaryWriter bw, ItemRecord item, int version = CurrentSchemaVersion)
        {
            bw.Write(item.ItemId);
            bw.Write(item.PrefabIndex);
            bw.Write(item.LifecycleRevision);
            bw.Write(item.ItemRevision);
            bw.Write((byte)item.Placement);
            WriteGuid(bw, item.VesselId);
            bw.Write(item.ParentItemId);
            WriteGuid(bw, item.HolderPlayerId);
            bw.Write(item.SlotKey);
            bw.Write(item.SceneKey ?? "");
            WriteVec3(bw, item.LocalPos);
            WriteQuat(bw, item.LocalRot);
            bw.Write(item.Nailed);
            bw.Write((byte)item.LastConfirmedKind);
            WriteGuid(bw, item.LastConfirmedVesselId);
            bw.Write(item.LastConfirmedSceneKey ?? "");
            WriteVec3(bw, item.LastConfirmedPos);
            WriteQuat(bw, item.LastConfirmedRot);
            bw.Write(item.Health);
            bw.Write(item.Amount);
            for (int i = 0; i < 5; i++) bw.Write(item.ExtraValues[i]);
            bw.Write(item.LastTickUtcMs);
            bw.Write(item.TombstoneReason ?? "");
            if (version < 5) return;
            bw.Write((byte)item.AccessMode);
            if (item.AccessMode == ItemAccessMode.Personal) WriteGuid(bw, item.OwnerPlayerId);
            if (item.AccessMode == ItemAccessMode.Crew) WriteGuid(bw, item.OwnerCrewId);
            bw.Write(item.MissionIndex);
            if (version >= 7)
            {
                bw.Write(item.IsSold);
                bw.Write(item.DaysInStorage);
            }
        }

        internal static ItemRecord ReadItem(BinaryReader br, int version = CurrentSchemaVersion)
        {
            var item = new ItemRecord
            {
                ItemId = br.ReadUInt32(),
                PrefabIndex = br.ReadInt32(),
                LifecycleRevision = br.ReadUInt32(),
                ItemRevision = br.ReadUInt32(),
                Placement = (ItemPlacementKind)br.ReadByte(),
                VesselId = ReadGuid(br),
                ParentItemId = br.ReadUInt32(),
                HolderPlayerId = ReadGuid(br),
                SlotKey = br.ReadByte(),
                SceneKey = br.ReadString(),
                LocalPos = ReadVec3(br),
                LocalRot = ReadQuat(br),
                Nailed = br.ReadBoolean(),
                LastConfirmedKind = (SupportAnchorKind)br.ReadByte(),
                LastConfirmedVesselId = ReadGuid(br),
                LastConfirmedSceneKey = br.ReadString(),
                LastConfirmedPos = ReadVec3(br),
                LastConfirmedRot = ReadQuat(br),
                Health = br.ReadSingle(),
                Amount = br.ReadSingle(),
            };
            for (int i = 0; i < 5; i++) item.ExtraValues[i] = br.ReadSingle();
            item.LastTickUtcMs = br.ReadInt64();
            item.TombstoneReason = br.ReadString();
            if (version >= 5)
            {
                item.AccessMode = (ItemAccessMode)br.ReadByte();
                if (item.AccessMode == ItemAccessMode.Personal) item.OwnerPlayerId = ReadGuid(br);
                else if (item.AccessMode == ItemAccessMode.Crew) item.OwnerCrewId = ReadGuid(br);
                else if (item.AccessMode != ItemAccessMode.Public) throw new InvalidDataException("Invalid item access");
                item.MissionIndex = br.ReadInt32();
            }
            if (version >= 7)
            {
                item.IsSold = br.ReadBoolean();
                item.DaysInStorage = br.ReadInt32();
            }
            return item;
        }

        internal static void WritePlayer(BinaryWriter bw, PlayerRecord p, int version = CurrentSchemaVersion)
        {
            WriteGuid(bw, p.PlayerId);
            bw.Write(p.Name ?? "");
            bw.Write(p.Avatar ?? "");
            for (int i = 0; i < 4; i++) bw.Write(p.Currencies[i]);
            bw.Write(p.CurrentCurrency);
            for (int i = 0; i < 8; i++) bw.Write(p.Reputation[i]);
            bw.Write(p.Food);
            bw.Write(p.Water);
            bw.Write(p.Sleep);
            bw.Write(p.Vitamins);
            bw.Write(p.Protein);
            bw.Write(p.Alcohol);
            bw.Write(p.Tobacco);
            for (int i = 0; i < 5; i++) bw.Write(p.BeltItemIds[i]);
            WriteGuid(bw, p.CrewId);
            bw.Write((byte)p.SupportKind);
            WriteGuid(bw, p.SupportVesselId);
            bw.Write(p.SupportBoatIndex);
            bw.Write(p.SupportSceneKey ?? "");
            WriteVec3(bw, p.SupportPos);
            WriteQuat(bw, p.SupportRot);
            if (version >= 2)
            {
                bw.Write(p.HasCompletedInitialSpawn);
                int[] res = p.PersonalReserve ?? new int[4];
                for (int i = 0; i < 4; i++)
                    bw.Write(i < res.Length ? res[i] : 0);
            }
            if (version >= 3)
            {
                bw.Write(p.FoodDebt);
                bw.Write(p.SleepDebt);
                bw.Write(p.TobaccoGreen);
                bw.Write(p.TobaccoBlack);
                bw.Write(p.TobaccoBrown);
                bw.Write(p.LastVisitedPort);
            }
            if (version >= 4)
            {
                bw.Write(p.StarterBoatGranted);
                bw.Write(p.LastSeenUtcMs);
            }
        }

        internal static PlayerRecord ReadPlayer(BinaryReader br, int version = CurrentSchemaVersion)
        {
            var p = new PlayerRecord
            {
                PlayerId = ReadGuid(br),
                Name = br.ReadString(),
                Avatar = br.ReadString(),
            };
            for (int i = 0; i < 4; i++) p.Currencies[i] = br.ReadInt32();
            p.CurrentCurrency = br.ReadInt32();
            for (int i = 0; i < 8; i++) p.Reputation[i] = br.ReadInt32();
            p.Food = br.ReadSingle();
            p.Water = br.ReadSingle();
            p.Sleep = br.ReadSingle();
            p.Vitamins = br.ReadSingle();
            p.Protein = br.ReadSingle();
            p.Alcohol = br.ReadSingle();
            p.Tobacco = br.ReadSingle();
            for (int i = 0; i < 5; i++) p.BeltItemIds[i] = br.ReadUInt32();
            p.CrewId = ReadGuid(br);
            p.SupportKind = (SupportAnchorKind)br.ReadByte();
            p.SupportVesselId = ReadGuid(br);
            p.SupportBoatIndex = br.ReadUInt16();
            p.SupportSceneKey = br.ReadString();
            p.SupportPos = ReadVec3(br);
            p.SupportRot = ReadQuat(br);
            if (version >= 2)
            {
                p.HasCompletedInitialSpawn = br.ReadBoolean();
                for (int i = 0; i < 4; i++) p.PersonalReserve[i] = br.ReadInt32();
            }
            if (version >= 3)
            {
                p.FoodDebt = br.ReadSingle();
                p.SleepDebt = br.ReadSingle();
                p.TobaccoGreen = br.ReadSingle();
                p.TobaccoBlack = br.ReadSingle();
                p.TobaccoBrown = br.ReadSingle();
                p.LastVisitedPort = br.ReadInt16();
            }
            if (version >= 4)
            {
                p.StarterBoatGranted = br.ReadBoolean();
                p.LastSeenUtcMs = br.ReadInt64();
            }
            else
            {
                p.StarterBoatGranted = p.HasCompletedInitialSpawn;
            }
            return p;
        }

        internal static void WriteSavedMission(BinaryWriter bw, MissionEntry m)
        {
            bw.Write(m.MissionIndex);
            bw.Write(m.OriginPort);
            bw.Write(m.DestinationPort);
            bw.Write(m.GoodPrefabIndex);
            bw.Write(m.GoodCount);
            bw.Write(m.TotalPrice);
            bw.Write(m.InsuranceLevel);
            bw.Write(m.Distance);
            bw.Write(m.DeliveredGoods);
            bw.Write(m.DueDay);
            bw.Write(m.ModModifiers);
            bw.Write(m.ModFlags);
            bw.Write(m.ModOffered);
            bw.Write(m.PostalKind);
            bw.Write(m.PostalTab);
            bw.Write(m.PostalLetterId ?? "");
        }

        internal static MissionEntry ReadSavedMission(BinaryReader br)
        {
            var entry = new MissionEntry
            {
                MissionIndex = br.ReadByte(),
                OriginPort = br.ReadInt32(),
                DestinationPort = br.ReadInt32(),
                GoodPrefabIndex = br.ReadInt32(),
                GoodCount = br.ReadInt32(),
                TotalPrice = br.ReadInt32(),
                InsuranceLevel = br.ReadSingle(),
                Distance = br.ReadSingle(),
                DeliveredGoods = br.ReadInt32(),
                DueDay = br.ReadInt32(),
                ModModifiers = br.ReadInt32(),
                ModFlags = br.ReadByte(),
                ModOffered = br.ReadInt32(),
                PostalKind = br.ReadByte(),
                PostalTab = br.ReadByte(),
            };
            string postalId = br.ReadString();
            entry.PostalLetterId = string.IsNullOrEmpty(postalId) ? null : postalId;
            return entry;
        }

        private static int ReadCheckedCount(BinaryReader br, int maxCount, int minBytesPerItem)
        {
            int count = br.ReadInt32();
            long remaining = br.BaseStream.CanSeek ? (br.BaseStream.Length - br.BaseStream.Position) : int.MaxValue;
            if (count < 0 || count > maxCount || (minBytesPerItem > 0 && (long)count * minBytesPerItem > remaining))
                throw new InvalidDataException("Binary count exceeds bounds: " + count);
            return count;
        }

        private static byte[] ReadCheckedBytes(BinaryReader br, int maxBytes)
        {
            int len = br.ReadInt32();
            long remaining = br.BaseStream.CanSeek ? (br.BaseStream.Length - br.BaseStream.Position) : int.MaxValue;
            if (len < 0 || len > maxBytes || len > remaining)
                throw new InvalidDataException("Binary byte length exceeds bounds: " + len);
            return len == 0 ? Array.Empty<byte>() : br.ReadBytes(len);
        }

        private static void WriteGuid(BinaryWriter bw, Guid g) => bw.Write(g.ToByteArray());
        private static Guid ReadGuid(BinaryReader br)
        {
            byte[] b = br.ReadBytes(16);
            if (b.Length != 16) throw new EndOfStreamException("Truncated Guid.");
            return new Guid(b);
        }
        private static void WriteVec3(BinaryWriter bw, Vector3 v) { bw.Write(v.x); bw.Write(v.y); bw.Write(v.z); }
        private static Vector3 ReadVec3(BinaryReader br) => new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        private static void WriteQuat(BinaryWriter bw, Quaternion q) { bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); bw.Write(q.w); }
        private static Quaternion ReadQuat(BinaryReader br) => new Quaternion(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
        private static float NormalizeTimeOfDay(float tod)
        {
            if (float.IsNaN(tod) || float.IsInfinity(tod)) return 0f;
            float r = tod % 24f;
            if (r < 0f) r += 24f;
            return r >= 24f ? 0f : r;
        }
    }
}
