using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public enum VesselSimState : byte
    {
        Parked = 0,
        Prewarming = 1,
        Simulated = 2,
    }

    public enum ItemPlacementKind : byte
    {
        WorldShore = 0,
        VesselDeck = 1,
        Container = 2,
        Fixture = 3,
        PlayerBelt = 4,
        PlayerHand = 5,
        Tombstone = 6,
    }

    public enum SupportAnchorKind : byte
    {
        Shore = 0,
        Vessel = 1,
    }

    public enum WalOpKind : ushort
    {
        None = 0,
        WalletTransfer = 1,
        ShopBuy = 2,
        TradeSale = 3,
        TradePurchase = 4,
        MissionAccept = 5,
        MissionDeliver = 6,
        CompoundItemOp = 7,
        BoatPurchase = 8,
        ShipyardRefit = 9,
        DiceSettle = 10,
        ItemCreate = 11,
        ItemPick = 12,
        ItemPlace = 13,
        ItemDelete = 14,
        WorldAdmin = 15,
        MissionAbandon = 16,
        PlayerCreate = 17,
        ModStateTransaction = 18,
        WalletDelta = 19,
        CrewMutation = 20,
        CrewMissionMutation = 21,
        DiceEscrow = 22,
        ModConsumable = 23,
        CargoCheckout = 24,
        ManagedCarrier = 25,
        EconomyOfficeWages = 26,
        EconomyRental = 27,
        PairedEconomyMarket = 28,
        VanillaExchange = 29,
        DurableRescueV1 = 30,
        NativeLampSocketV1 = 31,
        NativeWallV1 = 32,
        HandTransferV1 = 33,
        NativeConsumptionV1 = 38,
        NativeWaterV1 = 39,
        DeckChart = 40,
        NativeShelfCheckoutV1 = 41,
        AtomicIntentV1 = 42,
        ModWorldOperationV1 = 43,
        // Dice stakes, results and remainders linked to a MatchId. Requires DurableWorldFeatures.DiceMatchesV1;
        // kinds 10 and 22 keep their released facts and are never written with this content.
        DiceMatchV1 = 44,
        SwapLureV1 = 45,
        SealCrateV1 = 46,
        VirtualCrewPayrollV1 = 48,
    }

    public sealed class VesselRecord
    {
        internal bool IsDynamicClone => BoatSlots.IsClone(BoatIndex, PrefabIndex);
        public Guid VesselId;
        public ushort BoatIndex;
        public uint Generation = 1;
        // Canonical paid outcome; independent of this vessel's later recovery/refit generations.
        internal ulong LastPaidServiceOp;
        internal uint LastPaidServiceGeneration;
        public int PrefabIndex;
        public Guid OwnerCrewId;
        public VesselSimState SimState = VesselSimState.Parked;
        public uint AssignedBubbleId;

        public Vector3 RealPos;
        public Quaternion Rot = Quaternion.identity;
        public Vector3 LinearVel;
        public Vector3 AngularVel;

        public float[] RopeLengths = Array.Empty<float>();
        public float RudderInput;
        public bool WheelLocked;
        public bool AnchorSet;
        public bool AnchorHeld;
        public float AnchorLength;
        public List<MooringLinkDto> Moorings = new List<MooringLinkDto>();

        public float HullDamage;
        public float WaterLevel;
        public float Oakum = 1f;
        public int[] PartLayout = Array.Empty<int>();
        public int[] HullColors = Array.Empty<int>();
        public Guid ActiveYardVisitId;
        public bool NeedsInitialDockMooring;
        public Guid OriginalOwnerPlayerId;
        public string CustomName = "";
        public int PurchasePriceGold;
        public bool StarterSetPending;
        internal long ScopedStarterSetHoldUntilMs; // Run-local; not checkpointed or replicated.
        // Session only. Refits and unclaim (including player reset or crew demotion) keep the
        // physical hull and its doors. Storage clears them, sale or purge removes the vessel.
        internal HashSet<ushort> CabinDoors;
        internal uint CabinDoorMinGeneration;

        internal void StoreCabinDoors()
        {
            CabinDoors = null;
            // Restoration publishes a newer manifest. Ordinary refits leave this floor alone.
            CabinDoorMinGeneration = Generation + 1;
        }
        public bool HasCustomRig;
        public NetSailConfiguration[] Sails = Array.Empty<NetSailConfiguration>();
        public string ModRig = "";
        public bool PrivateControls;
        public bool AllowsControls(Guid actor) => !PrivateControls || OriginalOwnerPlayerId == Guid.Empty || OriginalOwnerPlayerId == actor;
        public byte StorageKind; // 0 active, 1 idle starter, 2 quarantine, 3 trash
        public bool IsStored { get => StorageKind != 0; set => StorageKind = value ? (byte)1 : (byte)0; }
        public bool AdminStored => StorageKind >= 2;
        public string StorageNote = "";
        public string AdminOperation = "";
        public bool IsStarterVessel;
        public byte StarterRegion;
        public bool HasLeftStarterHarbour;
        public long StoredAtUtcMs;
        public long LastManualRestoreUtcMs;

        public long LastCheckpointTick;
        public long ParkedAtUtcMs;
        public long SuppressPoseUpdatesUntilLogicMs;

        public VesselRecord Clone()
        {
            var copy = (VesselRecord)MemberwiseClone();
            if (CabinDoors != null) copy.CabinDoors = new HashSet<ushort>(CabinDoors);
            copy.RopeLengths = (float[])(RopeLengths ?? Array.Empty<float>()).Clone();
            copy.PartLayout = (int[])(PartLayout ?? Array.Empty<int>()).Clone();
            copy.HullColors = (int[])(HullColors ?? Array.Empty<int>()).Clone();
            copy.Sails = CloneSails(Sails);
            copy.Moorings = new List<MooringLinkDto>(Moorings.Count);
            for (int i = 0; i < Moorings.Count; i++)
            {
                var m = Moorings[i];
                copy.Moorings.Add(new MooringLinkDto
                {
                    MooringIndex = m.MooringIndex,
                    IsVesselTarget = m.IsVesselTarget,
                    TargetDockId = m.TargetDockId,
                    TargetBoatIndex = m.TargetBoatIndex,
                    TargetCleatIndex = m.TargetCleatIndex,
                    SpringLength = m.SpringLength,
                    IsActive = m.IsActive,
                    TargetRealPos = m.TargetRealPos,
                });
            }
            return copy;
        }

        public static NetSailConfiguration[] CloneSails(NetSailConfiguration[] src)
        {
            if (src == null || src.Length == 0)
                return Array.Empty<NetSailConfiguration>();
            var copy = new NetSailConfiguration[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                NetSailConfiguration sc = src[i];
                copy[i] = sc == null ? null : new NetSailConfiguration
                {
                    Prefab = sc.Prefab,
                    Mast = sc.Mast,
                    Color = sc.Color,
                    Height = sc.Height,
                    MinAngle = sc.MinAngle,
                    MaxAngle = sc.MaxAngle,
                    Health = sc.Health,
                    ScaleY = sc.ScaleY,
                    ScaleZ = sc.ScaleZ,
                };
            }
            return copy;
        }
    }

    public enum ItemAccessMode : byte { Public, Personal, Crew }
    public enum CrewJoinPolicy : byte { InviteOnly, Open, ByRequest }
    public enum ItemOwnershipPolicy : byte { CoopProtected, StrictPersonal, Open }

    public sealed class ItemRecord
    {
        public uint ItemId;
        public int PrefabIndex;
        public Guid OwnerPlayerId;
        public Guid OwnerCrewId;
        public ItemAccessMode AccessMode;
        public int MissionIndex = -1;
        public bool IsSold = true;
        public int DaysInStorage;
        internal int CargoStorageLastCountedDay; // persisted by the cargo calendar sidecar, not the item codec
        internal uint CargoStorageStayRevision; // runtime carrier-transition identity; not refreshed by poses
        internal Guid CargoCarrierOwnerPlayerId; // persisted by the cargo carrier owner sidecar, not the item codec
        // Volatile staged mission routing; not written by any item codec. On
        // restart only an actual current-lineage durable Open rebuilds this fence.
        internal uint AtomicMissionFenceLifecycle, AtomicMissionFenceRevision;
        internal bool AtomicMissionRecoveryFence;
        public uint LifecycleRevision = 1;
        public uint ItemRevision = 1;

        public ItemPlacementKind Placement = ItemPlacementKind.WorldShore;
        public Guid VesselId;
        public uint ParentItemId;
        public Guid HolderPlayerId;
        public byte SlotKey;
        public string SceneKey = "";
        public Vector3 LocalPos;
        public Quaternion LocalRot = Quaternion.identity;
        public bool Nailed;

        public SupportAnchorKind LastConfirmedKind = SupportAnchorKind.Shore;
        public Guid LastConfirmedVesselId;
        public string LastConfirmedSceneKey = "";
        public Vector3 LastConfirmedPos;
        public Quaternion LastConfirmedRot = Quaternion.identity;

        public float Health = 100f;
        public float Amount = 1f;
        public float[] ExtraValues = new float[5];
        public long LastTickUtcMs;
        public string TombstoneReason = "";

        // The native socket kind is encoded only by the required WST8
        // fixture section, never inferred from generic Attachment flags.
        internal NativeSocketKind NativeSocket;
        internal NativeWallMountMark? NativeWall;
        // A legacy ID-only despawn cannot prove it happened after a typed hand
        // transition. The release guard is session-local; reconnect reads WAL.
        internal uint NativeSocketReleaseRevision;
        internal uint NativeConsumeRevision; // Runtime scalar fence. Initial projections use the checkpoint item revision.

        // Runtime-only high-water mark for loose ItemState samples, not a save
        // or bootstrap timestamp. Every new leader lease starts independently.
        internal LoosePoseClock LastLoosePose;
        internal struct LoosePoseClock
        {
            public uint BubbleId, Epoch, Leader, Revision;
            public long SampleTick;
            public Vector3 Vel;
            public bool Attached;

            public bool Matches(uint bubbleId, uint epoch, uint leader, uint revision) =>
                BubbleId == bubbleId && Epoch == epoch && Leader == leader && Revision == revision;
        }

        // Live projection only. A rapid resale can have both legs pending at once.
        internal bool UnpaidPurchase;
        internal ItemRecord BeforeSale;
        internal CargoCarrierOwnership.PrivateSaleReturn SaleReturnCart; // only set on a transient BeforeSale preimage
        internal bool HasPendingWalletTrade => UnpaidPurchase || BeforeSale != null;

        public ItemRecord Clone()
        {
            var copy = (ItemRecord)MemberwiseClone();
            copy.ExtraValues = (float[])(ExtraValues ?? new float[5]).Clone();
            return copy;
        }

    }

    public sealed class PlayerRecord
    {
        public Guid PlayerId;
        public string Name = "";
        public string Avatar = "";
        public int[] Currencies = new int[4];
        public int CurrentCurrency;
        public int[] Reputation = new int[8];

        public float Food = 100f;
        public float FoodDebt = 100f;
        public float Water = 100f;
        public float Sleep = 100f;
        public float SleepDebt = 100f;
        public float Vitamins = 100f;
        public float Protein = 100f;
        public float Alcohol;
        public float Tobacco;
        public float TobaccoGreen;
        public float TobaccoBlack;
        public float TobaccoBrown;
        public short LastVisitedPort = -1;

        public uint[] BeltItemIds = new uint[5];
        public Guid CrewId;
        public bool HasCompletedInitialSpawn;
        public bool StarterBoatGranted;
        public int[] PersonalReserve = new int[4];

        // Private checkpoint fields, never part of WritePlayer (the join/import codec).
        internal uint? CanonicalAcceptRevision;
        internal byte[] PreparedFreightHistory;
        internal bool HasPrivateMissionState => CanonicalAcceptRevision.HasValue || PreparedFreightHistory != null;

        public SupportAnchorKind SupportKind = SupportAnchorKind.Shore;
        public Guid SupportVesselId;
        public ushort SupportBoatIndex;
        public string SupportSceneKey = "AlAnkh";
        public Vector3 SupportPos;
        public Quaternion SupportRot = Quaternion.identity;

        public bool IsOnline;
        public uint CurrentNetId;
        public uint CurrentBubbleId;
        public int PingMs;
        public long LastSeenUtcMs;
        public bool IsSleeping;
        public float SleepTargetRate = 1f;

        public PlayerRecord Clone()
        {
            var copy = (PlayerRecord)MemberwiseClone();
            copy.Currencies = (int[])(Currencies ?? new int[4]).Clone();
            copy.PersonalReserve = (int[])(PersonalReserve ?? new int[4]).Clone();
            copy.PreparedFreightHistory = (byte[])PreparedFreightHistory?.Clone();
            copy.Reputation = (int[])(Reputation ?? new int[8]).Clone();
            copy.BeltItemIds = (uint[])(BeltItemIds ?? new uint[5]).Clone();
            return copy;
        }

    }

    public sealed class CrewRecord
    {
        public Guid CrewId;
        public string Name = "";
        public Guid LeaderPlayerId;
        public bool IsExplicitTeam;
        public CrewJoinPolicy JoinPolicy;
        public List<Guid> PendingJoinRequests = new List<Guid>();
        public bool IsGlobalSingleCrew;
        public bool StarterGrantClaimed;
        public int[] Treasury = new int[4];
        public bool UseSharedTreasury;
        public List<Guid> MemberPlayerIds = new List<Guid>();
        public List<Guid> OwnedVesselIds = new List<Guid>();
        public List<Guid> ActiveContracts = new List<Guid>();
        public List<MissionEntry> SavedMissions = new List<MissionEntry>();

        public CrewRecord Clone()
        {
            return new CrewRecord
            {
                CrewId = CrewId,
                Name = Name,
                LeaderPlayerId = LeaderPlayerId,
                IsExplicitTeam = IsExplicitTeam,
                JoinPolicy = JoinPolicy,
                PendingJoinRequests = new List<Guid>(PendingJoinRequests),
                IsGlobalSingleCrew = IsGlobalSingleCrew,
                StarterGrantClaimed = StarterGrantClaimed,
                Treasury = (int[])(Treasury ?? new int[4]).Clone(),
                UseSharedTreasury = UseSharedTreasury,
                MemberPlayerIds = new List<Guid>(MemberPlayerIds),
                OwnedVesselIds = new List<Guid>(OwnedVesselIds),
                ActiveContracts = new List<Guid>(ActiveContracts),
                SavedMissions = new List<MissionEntry>(SavedMissions),
            };
        }
    }

    public sealed class ShopShelfState
    {
        public int PortId;
        public string MerchantKey = "";
        public int SlotKey;
        public int PrefabIndex;
        public int Price;
        public int CurrencyIndex;
        public Vector3 SpawnPos;
        public bool Sold;

        public ShopShelfState Clone() => (ShopShelfState)MemberwiseClone();
    }

    public sealed class BoatListingRecord
    {
        public int PortId;
        public int BerthKey;
        public Guid VesselId;
        public int PrefabIndex;
        public int Price;
        public int CurrencyIndex;
        public bool Purchased;
        public Vector3 DockPos;

        public BoatListingRecord Clone() => (BoatListingRecord)MemberwiseClone();
    }

    public sealed class PortMarketRecord
    {
        public int PortId;
        public uint PortRevision = 1;
        public int OfferSeedDay = 1;
        public Vector3 WorldPos;
        public List<MarketGoodsDto> Goods = new List<MarketGoodsDto>();
        public List<ShopShelfState> Shelves = new List<ShopShelfState>();
        public List<BoatListingRecord> BoatListings = new List<BoatListingRecord>();

        public PortMarketRecord Clone()
        {
            var copy = new PortMarketRecord
            {
                PortId = PortId,
                PortRevision = PortRevision,
                OfferSeedDay = OfferSeedDay,
                WorldPos = WorldPos,
                Goods = new List<MarketGoodsDto>(Goods.Count),
                Shelves = new List<ShopShelfState>(Shelves.Count),
                BoatListings = new List<BoatListingRecord>(BoatListings.Count),
            };
            for (int i = 0; i < Goods.Count; i++)
            {
                var g = Goods[i];
                copy.Goods.Add(new MarketGoodsDto
                {
                    GoodId = g.GoodId,
                    Supply = g.Supply,
                    BasePrice = g.BasePrice,
                    CurrentPrice = g.CurrentPrice,
                });
            }
            for (int i = 0; i < Shelves.Count; i++) copy.Shelves.Add(Shelves[i].Clone());
            for (int i = 0; i < BoatListings.Count; i++) copy.BoatListings.Add(BoatListings[i].Clone());
            return copy;
        }

    }

    public sealed class ContractRecord
    {
        public Guid ContractId;
        public int OriginPortId;
        public int DestinationPortId;
        public int GoodPrefabIndex;
        public int GoodCount;
        public int DeliveredCount;
        public int TotalPrice;
        public int CurrencyIndex;
        public int DueDay;
        public Guid OwnerPlayerId;
        public Guid CrewId;
        public bool IsCrewContract;
        public List<uint> CargoItemIds = new List<uint>();
        public bool Completed;
        public bool Abandoned;

        public ContractRecord Clone()
        {
            var copy = (ContractRecord)MemberwiseClone();
            copy.CargoItemIds = new List<uint>(CargoItemIds);
            return copy;
        }

    }

    public sealed class OperationReceiptRecord
    {
        public ulong OperationId;
        public Guid PlayerId;
        public Guid ClientRequestGuid;
        public ushort OpKind;
        public byte Status;
        public uint DomainRevision;
        public long UtcMs;
        public byte[] ResultPayload = Array.Empty<byte>();

        public OperationReceiptRecord Clone()
        {
            return new OperationReceiptRecord
            {
                OperationId = OperationId,
                PlayerId = PlayerId,
                ClientRequestGuid = ClientRequestGuid,
                OpKind = OpKind,
                Status = Status,
                DomainRevision = DomainRevision,
                UtcMs = UtcMs,
                ResultPayload = (byte[])(ResultPayload ?? Array.Empty<byte>()).Clone(),
            };
        }
    }
}
