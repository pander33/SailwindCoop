using System;

namespace SailwindCoop.Server.Contracts
{
    public readonly struct WorldVec3
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public WorldVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public readonly struct WorldQuat
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;
        public readonly float W;

        public WorldQuat(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static WorldQuat Identity => new WorldQuat(0f, 0f, 0f, 1f);
    }

    [Flags]
    public enum PluginPermission : uint
    {
        None = 0,
        WorldRead = 1u << 0,
        EconomyMutate = 1u << 1,
        VesselMutate = 1u << 2,
        ItemMutate = 1u << 3,
        WorldControl = 1u << 4,
        Moderation = 1u << 5,
        ModNetwork = 1u << 6,
        ModStateWrite = 1u << 7,
        CustomCommands = 1u << 8,
        PanelRpc = 1u << 9,
        FileStorage = 1u << 10,
        CustomPorts = 1u << 11,
        ServiceExchange = 1u << 12,
        CatalogAuthoring = 1u << 13,
        All = 0xFFFFFFFFu,
    }

    public enum ContractEventPriority : byte
    {
        First = 0,
        Normal = 1,
        Last = 2,
        Monitor = 3,
    }

    public enum PluginHookDecision : byte
    {
        Allow = 0,
        DenySilent = 1,
        DenyWithNotice = 2,
    }

    public readonly struct PluginHookVerdict
    {
        public readonly PluginHookDecision Decision;
        public readonly string Reason;

        public PluginHookVerdict(PluginHookDecision decision, string reason = "")
        {
            Decision = decision;
            Reason = reason ?? "";
        }

        public bool IsDenied => Decision != PluginHookDecision.Allow;
        public static PluginHookVerdict Allow() => default;
        public static PluginHookVerdict Deny(string reason, bool notifyPlayer = true)
            => new PluginHookVerdict(notifyPlayer ? PluginHookDecision.DenyWithNotice : PluginHookDecision.DenySilent, reason ?? "Action denied");
    }

    public enum ContractModStateScope : byte
    {
        Global = 0,
        Vessel = 1,
        Item = 2,
        Player = 3,
        Scene = 4,
    }

    public enum ContractModVisibility : byte
    {
        Public = 0,
        OwnerOnly = 1,
        BubbleOnly = 2,
    }

    public enum ContractModWritePolicy : byte
    {
        BubbleLeaderOnly = 0,
        EntityOwnerOnly = 1,
        AnyAuthenticatedPeer = 2,
        TransactionalCasOnly = 3,
        ServerPluginOnly = 4,
        /// <summary>The player the server made responsible for this world, place, vessel, item or player.</summary>
        ScopeAuthorityOnly = 5,
    }

    public enum ContractVesselSimState : byte
    {
        Parked = 0,
        Prewarming = 1,
        Simulated = 2,
    }

    public enum ContractSupportAnchorKind : byte
    {
        Shore = 0,
        Vessel = 1,
    }

    public enum ContractItemPlacementKind : byte
    {
        WorldShore = 0,
        VesselDeck = 1,
        Container = 2,
        Fixture = 3,
        PlayerBelt = 4,
        PlayerHand = 5,
        Tombstone = 6,
    }

    public enum ContractNoticeKind : byte
    {
        Info = 0,
        Warning = 1,
        Error = 2,
    }

    [Flags]
    public enum ContractEconomySourceFlags : byte
    {
        None = 0,
        DatabaseMarkets = 1,
        VanillaTradeBook = 2,
        EconomyOverhaul = 4,
        EconomicEvents = 8,
    }

    public sealed class PluginDependencySpec
    {
        public string Guid = "";
        public string MinVersion = "";
        public bool Optional;
    }

    public sealed class PluginMetadata
    {
        public const int CurrentApiVersion = 4;

        public string Guid = "";
        public string DisplayName = "";
        public string Version = "1.0.0";
        public int ApiVersion = CurrentApiVersion;
        public PluginDependencySpec[] Dependencies = Array.Empty<PluginDependencySpec>();
        public PluginPermission RequestedPermissions = PluginPermission.All;
    }

    public sealed class PeerSnapshot
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public string PlayerName = "";
        public uint BubbleId;
        public bool IsBubbleLeader;
        public ushort AboardBoatIndex;
        public int PingMs;
        public float RealX;
        public float RealY;
        public float RealZ;
    }

    public sealed class VesselSnapshot
    {
        public Guid VesselId;
        public ushort BoatIndex;
        public int PrefabIndex;
        public string HullName = "";
        public string CustomName = "";
        public Guid OwnerCrewId;
        public string OwnerCrewName = "";
        public ContractVesselSimState SimState;
        public uint BubbleId;
        public float X;
        public float Y;
        public float Z;
        public float HeadingDeg;
        public float SpeedMps;
        public bool AnchorSet;
        public int MooredCount;
        public float HullDamage;
        public float WaterLevel;
        public float Oakum;
    }

    public sealed class PlayerSnapshot
    {
        public Guid PlayerId;
        public string Name = "";
        public bool IsOnline;
        public uint NetId;
        public uint BubbleId;
        public bool IsBubbleLeader;
        public Guid CrewId;
        public string CrewName = "";
        public ushort AboardBoatIndex;
        public ContractSupportAnchorKind SupportKind;
        public string SupportSceneKey = "";
        public float X;
        public float Y;
        public float Z;
        public int[] Currencies = new int[4];
        public bool IsSleeping;
        public long LastSeenUtcMs;
    }

    public sealed class BubbleSnapshot
    {
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public float CentroidX;
        public float CentroidZ;
        public uint[] MemberNetIds = Array.Empty<uint>();
        public ushort[] SimulatedBoatIndices = Array.Empty<ushort>();
        public bool HasWind;
        public float WindX;
        public float WindZ;
    }

    public sealed class ModStateKeySnapshot
    {
        public ContractModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string SceneKey = "";
        public uint Revision;
        public int ValueBytes;
        public ContractModVisibility Visibility;
        public ContractModWritePolicy WritePolicy;
        public bool Persistent;
    }

    public sealed class ModStateWriteOpSpec
    {
        public ContractModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string SceneKey = "";
        public byte[] Value = Array.Empty<byte>();
        public ContractModVisibility Visibility = ContractModVisibility.Public;
        public ContractModWritePolicy WritePolicy = ContractModWritePolicy.ServerPluginOnly;
        public bool Persistent = true;
        public bool Delete;
        public uint? ExpectedRevision;
    }

    public sealed class MarketGoodSnapshot
    {
        public int GoodId;
        public float Supply;
        public float BasePrice;
        public float CurrentPrice;
    }

    public sealed class PortMarketSnapshot
    {
        public int PortIndex;
        public float Bonus;
        public float[] Supply = Array.Empty<float>();
        public uint PortRevision;
        public int[] AvailableToBuy = Array.Empty<int>();
        public bool AllowsConversion;
        public int[][] CurrencyBuys = Array.Empty<int[]>();
        public int[][] CurrencySells = Array.Empty<int[]>();
        public long[] CurrencyQuoteTimes = Array.Empty<long>();
        public long QuoteUtcMs;
        public int QuoteCurrencyIndex = -1;
        public int[] BuyPrices = Array.Empty<int>();
        public int[] SellPrices = Array.Empty<int>();
        public MarketGoodSnapshot[] DatabaseGoods = Array.Empty<MarketGoodSnapshot>();
    }

    public sealed class DemandEventSnapshot
    {
        public int EventId;
        public short DemandPort;
        public short ProducerPort;
        public short GoodIndex;
        public int StartDay;
        public float Amount;
        public float Added;
    }

    public sealed class RegionalEventSnapshot
    {
        public int PortIndex;
        public int EventCode;
        public int StartDay;
        public int EndDay;
    }

    public sealed class ContractSnapshot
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
        public Guid CrewId;
        public bool Completed;
        public uint[] CargoItemIds = Array.Empty<uint>();
    }

    public sealed class CrewSnapshot
    {
        public Guid CrewId;
        public string Name = "";
        public bool UseSharedTreasury;
        public bool IsGlobalSingleCrew;
        public bool IsExplicitTeam;
        public int[] Treasury = new int[4];
        public int MemberCount;
        public Guid[] OwnedVesselIds = Array.Empty<Guid>();
    }

    public sealed class EconomySnapshot
    {
        public ulong EconomyRevision;
        public ContractEconomySourceFlags Sources;
        public int FxDay;
        public double[] CurrencyRates = Array.Empty<double>();
        public double[] CurrencyCloses = Array.Empty<double>();
        public PortMarketSnapshot[] Ports = Array.Empty<PortMarketSnapshot>();
        public DemandEventSnapshot[] DemandEvents = Array.Empty<DemandEventSnapshot>();
        public RegionalEventSnapshot[] RegionalEvents = Array.Empty<RegionalEventSnapshot>();
        public ContractSnapshot[] ActiveContracts = Array.Empty<ContractSnapshot>();
        public CrewSnapshot[] Crews = Array.Empty<CrewSnapshot>();
    }

    public sealed class ItemSnapshot
    {
        public uint ItemId;
        public int PrefabIndex;
        public ContractItemPlacementKind Placement;
        public Guid VesselId;
        public ushort BoatIndex;
        public uint ParentItemId;
        public Guid HolderPlayerId;
        public int SlotKey;
        public float Health;
        public float Amount;
        public bool HasRealPos;
        public float RealX;
        public float RealY;
        public float RealZ;
    }

    public sealed class PortInfoSnapshot
    {
        public int PortIndex;
        public string Name = "";
        public int Region;
        public bool IsShipyardHub;
        public float X;
        public float Z;
    }

    public sealed class PierBerthInfo
    {
        public WorldVec3 Position;
        public WorldQuat Rotation = WorldQuat.Identity;
        public string FirstBollard = "";
        public string SecondBollard = "";
    }

    public sealed class AnchorageInfo
    {
        public WorldVec3 Origin;
        public WorldVec3 Waterward;
        public WorldVec3 Lateral;
        public float WaterlineY = -0.25f;
        public WorldQuat Rotation = WorldQuat.Identity;
        public int Columns = 4;
        public float ColSpacing = 28f;
        public float RowSpacing = 30f;
    }
}
