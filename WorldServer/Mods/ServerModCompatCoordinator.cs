using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Routing & authority metadata for a connected client session passed into
    /// <see cref="ServerModCompatCoordinator"/>.
    /// </summary>
    public sealed class ModCompatSenderContext
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public uint BubbleId;
        public uint BubbleEpoch;
        /// <summary>Changes when a boat enters or leaves the bubble. The epoch does not cover that.</summary>
        internal uint BoatSetRevision;
        public Vector3 RealPos;
        public bool IsBubbleLeader;
        public bool IsPlaying;
        public ModFeatures ModFeatures = ~ModFeatures.None;
        public string EoMarketSettings = "";
    }

    /// <summary>
    /// One baseline wire message emitted to a joining or bubble-entering client.
    /// </summary>
    public sealed class ModCompatBaselineItem
    {
        public byte Channel;
        public DeliveryMethod Delivery = DeliveryMethod.ReliableOrdered;
        public INetMessage Message;
    }

    /// <summary>
    /// Pure .NET coordinator for server-side mod capability validation, first-client mod pinning,
    /// persistent compat sidecars inside <see cref="WorldDatabase.Sidecars"/>, and baseline/live
    /// message handling across bubble boundaries.
    /// </summary>
    public sealed partial class ServerModCompatCoordinator
    {
        public const string SidecarPinnedCaps = "compat:pinned_caps";
        public const string SidecarBoatColors = "compat:boatcolors";
        public const string SidecarSailPaint = "compat:sailpaint";
        public const string SidecarKeepsakes = "compat:keepsakes";
        public const string SidecarSeaLife = "compat:sealife";
        public const string SidecarHooksHangMore = "compat:hookshangmore";
        public const string SidecarBetterPorts = "compat:betterports";
        public const string SidecarVittles = "compat:vittles";
        public const string SidecarFinancedCargo = "compat:financedcargo";
        public const string SidecarOfficeState = "compat:officestate";
        public const string SidecarMarket = "compat:market";
        public const string SidecarSailDamage = "compat:saildamage";
        public const string SidecarPlayerHome = "compat:playerhome";
        public const string SidecarTarps = "compat:tarps";
        public const string SidecarAlarmClock = "compat:alarmclock";
        public const string SidecarClothesline = "compat:clothesline";
        public const string SidecarSoupMug = "compat:soupmug";
        public const string SidecarLeopard = "compat:leopard";
        public const string SidecarClimate = "compat:climate";
        public const string SidecarEconomicEvents = "compat:economicevents";
        public const string SidecarEncounters = "compat:encounters";
        public const string SidecarFishingBoats = "compat:fishingboats";
        public const string SidecarPet = "compat:pet";
        public const string SidecarPaintings = "compat:paintings";
        public const string SidecarItemDetails = "compat:itemdetails";

        private const uint SidecarMagic = 0x534D4331u; // "SMC1"
        private const uint SidecarPinnedCapsMagicV2 = 0x534D4332u; // "SMC2"
        private const uint SidecarPinnedCapsMagicV3 = 0x534D4333u; // "SMC3"
        private const int MaxEntriesPerMap = 4096;
        private const int MaxActiveEntities = 256;
        private const int MaxSeaLifePerBubble = SeaLifeMsg.MaxAnimalsPerBubble;
        private const int MaxSeaLifeGlobal = 2048;
        private const int MaxWhalesPerBubble = 32;
        private const int MaxWhalesGlobal = 512;
        private const int MaxStringChars = 512;
        internal const int MaxStoredPaintingImages = 64;
        internal const int MaxStoredPaintingTotalBytes = 16 * 1024 * 1024;
        private const int MaxConcurrentInboundPaintings = 8;

        private static readonly HashSet<string> WorldCriticalGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com.nandbrew.scrambledseas",
            "com.skeptic043.sailwind.shipshuffle",
            "com.TheOriginOfAllEvil.ShatteredSeas",
            "com.TheOriginOfAllEvil.riverSloop",
            "com.winter.betterports",
            "com.TheOriginOfAllEvil.S_Topsail1",
            "com.raddude.climate",
            "com.dixiecapt.sailwind.vittles",
            "com.dizzy.sailwind.clothesline",
        };

        private static readonly Dictionary<string, string> UnsupportedDedicatedMods =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "com.terraincognita", "Terra Incognita" },
                { "com.nandbrew.scrambledseas", "Scrambled Seas" },
                { "com.skeptic043.sailwind.shipshuffle", "Ship Shuffle" },
            };

        public static bool TryGetUnsupportedDedicatedModName(string guid, out string displayName)
        {
            displayName = null;
            if (string.IsNullOrWhiteSpace(guid)) return false;
            return UnsupportedDedicatedMods.TryGetValue(guid.Trim(), out displayName);
        }

        private static readonly HashSet<string> NonRequirableClientExcludedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com.sailwind.coop",
            "com.sailwind.coop.devconsole",
            ModCapabilityMap.LegacyHelmVrGuid,
            "raicuparta.uuvr-legacy",
            "com.skeptic043.sailwind.dropsafety",
            "com.skeptic043.sailwind.easysweeper",
            "skeptic043.sailwind.receiptalert",
            "com.skeptic043.sailwind.voyagerecorder",
            "com.skeptic043.sailwind.newbeginnings",
        };

        public static bool IsNonRequirableClientExcludedGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string trimmed = guid.Trim();
            return trimmed.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase) ||
                NonRequirableClientExcludedGuids.Contains(trimmed);
        }

        public static bool IsWorldCriticalOrFeatureMod(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return false;
            string trimmed = guid.Trim();
            return WorldCriticalGuids.Contains(trimmed) || ModCapabilityMap.FeatureFlagsForGuid(trimmed) != ModFeatures.None;
        }

        public bool HasPinnedCapabilities => _hasPinnedCaps;

        /// <summary>True when every player must have this mod because it was recorded for the world.</summary>
        internal bool RequiresPinnedMod(ServerConfig config, string guid) =>
            config?.PinFirstClientMods == true && _hasPinnedCaps && Array.Exists(_pinnedCaps,
                pin => string.Equals(pin?.Guid, guid?.Trim(), StringComparison.OrdinalIgnoreCase));

        private WorldDatabase _db;
        private ServerConfig _config;

        // Capability pinning
        private bool _hasPinnedCaps;
        private ModCapabilityEntry[] _pinnedCaps = Array.Empty<ModCapabilityEntry>();
        private bool _hasPinnedModApis;
        private ModRegistrationRecord[] _pinnedModApis = Array.Empty<ModRegistrationRecord>();
        private readonly object _modApiLock;

        // Persisted compat states
        private readonly Dictionary<string, float[]> _boatColors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sailPaint = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<long, KeepsakeRackEntry> _keepsakeRacks = new Dictionary<long, KeepsakeRackEntry>();
        private readonly Dictionary<int, bool> _keepsakeIncense = new Dictionary<int, bool>();
        private readonly List<KeepsakeTreasureEntry> _keepsakeTreasures = new List<KeepsakeTreasureEntry>();
        private readonly HashSet<string> _keepsakeTreasureKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly struct SeaLifeSourceKey : IEquatable<SeaLifeSourceKey>
        {
            public readonly uint OwnerNetId;
            public readonly uint RawId;

            public SeaLifeSourceKey(uint ownerNetId, uint rawId)
            {
                OwnerNetId = ownerNetId;
                RawId = rawId;
            }

            public bool Equals(SeaLifeSourceKey other) => OwnerNetId == other.OwnerNetId && RawId == other.RawId;
            public override bool Equals(object obj) => obj is SeaLifeSourceKey other && Equals(other);
            public override int GetHashCode()
            {
                unchecked { return ((int)OwnerNetId * 397) ^ (int)RawId; }
            }
        }

        private readonly Dictionary<uint, SeaLifeStoredEntry> _seaLife = new Dictionary<uint, SeaLifeStoredEntry>();
        private readonly Dictionary<SeaLifeSourceKey, uint> _seaLifeIdBySource =
            new Dictionary<SeaLifeSourceKey, uint>();
        private uint _nextSeaLifeServerId = 1u;
        private readonly Dictionary<string, HookAttachmentMsg> _hooks = new Dictionary<string, HookAttachmentMsg>(StringComparer.Ordinal);
        private readonly HashSet<uint> _betterPortsActors = new HashSet<uint>();
        private bool _betterPortsClosed;
        private bool _hasFinancedCargo;
        private bool _financedEnabled;
        private int[] _financedInstanceIds = Array.Empty<int>();
        private byte[] _officeData;
        private bool _hasMarket;
        private bool _marketVanillaStock;
        private bool _marketHasFx;
        private int _marketFxDay;
        private double[] _marketRates = Array.Empty<double>();
        private double[] _marketBasis = Array.Empty<double>();
        private double[] _marketSmooth = Array.Empty<double>();
        private double[] _marketCloses = Array.Empty<double>();
        private double[] _marketFxCargo = new double[4];
        private double[] _marketFxShops = new double[4];
        private bool _marketHasDemand;
        private MarketEvent[] _marketEvents = Array.Empty<MarketEvent>();
        private struct PortQuotes
        {
            public ulong MinimumRevision;
            public MarketQuotesMsg[] Prices;
            public long[] ReceivedUtcMs;
            public byte LocalCurrency;
            public bool AllowsConversion;
        }
        private readonly Dictionary<short, PortQuotes> _quotes = new Dictionary<short, PortQuotes>();
        private ulong _quoteFloor;
        private readonly ulong[] _currencyQuoteFloors = new ulong[4];

        private void InvalidateQuotes(ulong revision)
        {
            _quotes.Clear();
            _quoteFloor = revision;
            Array.Clear(_currencyQuoteFloors, 0, _currencyQuoteFloors.Length);
        }

        // Keep a floor even for ports whose first quote is still in flight.
        private void UpdateMarketRates(double[] rates)
        {
            for (int i = 0; i < _currencyQuoteFloors.Length; i++)
                if (i >= _marketRates.Length || i >= rates.Length || _marketRates[i] != rates[i])
                    _currencyQuoteFloors[i] = _marketRevision + 1;
            _marketRates = rates;
        }
        private readonly Dictionary<short, MarketPort> _marketPorts = new Dictionary<short, MarketPort>();
        private readonly Dictionary<string, float[]> _sailDamage = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private bool _hasSailPaintBaseline;
        private bool _hasSailDamageBaseline;
        private readonly HashSet<string> _playerHomes = new HashSet<string>(StringComparer.Ordinal);
        private bool _hasPlayerHomeBaseline;
        private readonly Dictionary<int, AlarmClockStateMsg> _alarmClocks = new Dictionary<int, AlarmClockStateMsg>();
        private readonly Dictionary<uint, ClotheslineStateMsg> _clotheslineByBubble = new Dictionary<uint, ClotheslineStateMsg>();
        private uint _latestClotheslineBubbleId;
        private readonly Dictionary<int, SoupMugStateMsg> _soupMugs = new Dictionary<int, SoupMugStateMsg>();
        private readonly Dictionary<uint, LeopardBubbleState> _leopardByBubble = new Dictionary<uint, LeopardBubbleState>();
        private uint _latestLeopardBubbleId;
        private ClimateStateMsg _climateState;
        private uint _economicEventsRevision;
        private readonly Dictionary<int, EconomicEventEntry> _economicEvents = new Dictionary<int, EconomicEventEntry>();
        private ulong _compatEconomyRevision = 1UL;
        private ulong _marketRevision;
        private readonly Dictionary<uint, EncounterBubbleState> _encountersByBubble = new Dictionary<uint, EncounterBubbleState>();
        private readonly List<EncounterStoredEntry> _encounterSpawns = new List<EncounterStoredEntry>();
        private readonly Dictionary<uint, FishingBoatStateMsg> _fishingBoatsByBubble = new Dictionary<uint, FishingBoatStateMsg>();
        private readonly Dictionary<uint, PersistedCompatItemDetails> _compatItemDetails = new Dictionary<uint, PersistedCompatItemDetails>();
        private Dictionary<uint,HammockSaveLedger.Row> _hammockSave = new Dictionary<uint,HammockSaveLedger.Row>();
        private byte[] _petDogPurchaseWorldData;
        private readonly Dictionary<uint, RadioStateMsg> _radioByBubble = new Dictionary<uint, RadioStateMsg>();
        private uint _latestRadioBubbleId;
        private readonly Dictionary<int, PaintingStateMsg> _paintings = new Dictionary<int, PaintingStateMsg>();
        private readonly Dictionary<string, StoredPaintingImage> _paintingImages = new Dictionary<string, StoredPaintingImage>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _paintingImageLru = new List<string>();
        private long _paintingImageTotalBytes;
        private const int MaxPendingPaintingsPerHash = 128;
        private const int PaintingRequestTimeoutSeconds = 15;
        private const int MaxPaintingRequestsPerSource = 3;
        private const int MaxPaintingRequestsPerGroup = 6;
        private const int PendingPaintingLifetimeSeconds = 90;
        private readonly Dictionary<string, PendingPaintingGroup> _pendingPaintingsByHash = new Dictionary<string, PendingPaintingGroup>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> _pendingPaintingHashById = new Dictionary<int, string>();
        private long _nextPaintingSweep;
        private int _activePaintingRequests;
        private readonly Func<long> _paintingClockSeconds;
        private readonly Dictionary<string, InboundPaintingTransfer> _inboundPaintingTransfers = new Dictionary<string, InboundPaintingTransfer>(StringComparer.OrdinalIgnoreCase);
        private uint _primaryEconomyNetId;

        private sealed class StoredPaintingImage
        {
            public string Hex = "";
            public byte[] Hash = Array.Empty<byte>();
            public PaintingImageFormat Format;
            public byte[] Bytes = Array.Empty<byte>();
        }

        private sealed class PendingPaintingGroup
        {
            public readonly Dictionary<int, PendingPaintingEntry> Entries = new Dictionary<int, PendingPaintingEntry>();
            public readonly Dictionary<uint, int> AttemptsBySession = new Dictionary<uint, int>();
            public long RetryAfter;
            public uint RequestedFromNetId;
            public uint RequestedFromSessionId;
            public int Requests;
        }

        private sealed class PendingPaintingEntry
        {
            public PaintingStateMsg State;
            public uint SourceNetId;
            public uint SourceSessionId;
            public long ExpiresAt;
        }

        private sealed class InboundPaintingTransfer
        {
            public PaintingImageFormat Format;
            public int TotalBytes;
            public ushort ChunkCount;
            public byte[] Buffer = Array.Empty<byte>();
            public bool[] Received = Array.Empty<bool>();
            public int ReceivedCount;
        }

        private sealed class LeopardShipState
        {
            public LeopardStateMsg Snapshot;
            public readonly Dictionary<byte, bool> Gunports = new Dictionary<byte, bool>();
            public LeopardStateMsg Cutter;
        }

        private sealed class LeopardBubbleState
        {
            public readonly Dictionary<ushort, LeopardShipState> Ships = new Dictionary<ushort, LeopardShipState>();
        }

        private sealed class EncounterBubbleState
        {
            public readonly EncounterWreckageSet<byte> Wreckage = new EncounterWreckageSet<byte>();
            public EncounterStateMsg Fog;
            public EncounterStateMsg Bonanza;
            public EncounterStateMsg Storm;
        }

        private sealed class PendingRequester
        {
            public uint BubbleId;
            public uint SessionId;
            public uint NetId;
            public long Order;
        }

        private sealed class HookLease
        {
            public uint BubbleId;
            public uint SessionId;
            public uint NetId;
            public int InstanceId;
            public int PrefabIndex;
            public long LastUpdateUtcTicks;
        }

        private sealed class SailRepairTarget
        {
            public uint BubbleId;
            public uint SessionId;
            public uint NetId;
            public HashSet<string> Keys;
        }

        private readonly Dictionary<uint, HookLease> _throwingHookLeases = new Dictionary<uint, HookLease>();
        private readonly Queue<SailRepairTarget> _sailRepairTargets = new Queue<SailRepairTarget>();
        private readonly Dictionary<uint, uint> _lastSailRepairAckNetByBubble = new Dictionary<uint, uint>();
        private readonly Dictionary<long, Queue<PendingRequester>> _postalTargets = new Dictionary<long, Queue<PendingRequester>>();
        private readonly Dictionary<string, PendingRequester> _petPurchaseTargets = new Dictionary<string, PendingRequester>(StringComparer.Ordinal);
        private const int MaxPendingRequesters = 128;
        private long _requesterOrder;

        public uint PrimaryEconomyNetId => _primaryEconomyNetId;
        public void SetPrimaryEconomyLeader(uint netId) => SetPrimaryEconomyLeader(netId, null, null);

        internal void SetPrimaryEconomyLeader(uint netId, IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> observers)
        {
            if (_primaryEconomyNetId == netId) return;
            RetireEoTraders(transport, observers);
            _primaryEconomyNetId = netId;
            RenewClimateWriter();
            RenewEoFleetWriter();
            InvalidateQuotes(_marketRevision);
            _compatEconomyRevision++;
        }
        private bool IsEconomyAuthoritySender(ModCompatSenderContext sender) =>
            sender != null && sender.IsBubbleLeader && (_primaryEconomyNetId == 0u
                ? !RequiresEconomyOverhaulAdapter(_config)
                : sender.NetId == _primaryEconomyNetId);

        internal sealed class PersistedCompatItemDetails
        {
            public string Hammock;
            internal int LegacyHammockPrefab;
            public byte OvenDoor;
        }

        internal void RecordCompatItemDetails(uint itemId, ItemDetails details)
        {
            if (itemId == 0u) return;
            // A re-authored spawn can reuse an instance with a different prefab and
            // no item details. Do not bind the previous SMC1 geometry to its successor.
            if (_compatItemDetails.Count != 0 && _compatItemDetails.TryGetValue(itemId, out var old) && old.Hammock != null &&
                (!_db.Items.TryGetValue(itemId, out var current) || current?.ItemId != itemId ||
                 old.LegacyHammockPrefab != current.PrefabIndex))
            {
                old.Hammock = null;
                if (old.OvenDoor == 0) _compatItemDetails.Remove(itemId);
                SaveCompatItemDetails();
            }
            if (details == null) return;
            bool hasHammock = details.Hammock != null;
            bool hasOvenDoor = details.OvenDoor == 1 || details.OvenDoor == 2;
            if (!hasHammock && !hasOvenDoor) return;
            if (hasHammock) RecordHammockSave(itemId, details.Hammock);

            bool changed = false;
            if (!_compatItemDetails.TryGetValue(itemId, out PersistedCompatItemDetails entry))
            {
                // New hammock state is exclusively durable in the reserved projection.
                // Do not allocate a second legacy sidecar for this adapter alone.
                if (!hasOvenDoor) return;
                if (_compatItemDetails.Count >= MaxEntriesPerMap) return;
                entry = new PersistedCompatItemDetails();
                _compatItemDetails[itemId] = entry;
                changed = true;
            }
            if (hasHammock)
            {
                // The exact projection supersedes any historical legacy value.
                // Retain legacy oven-door state but no duplicate hammock state.
                string nextHammock = null;
                if (!string.Equals(entry.Hammock, nextHammock, StringComparison.Ordinal))
                {
                    entry.Hammock = nextHammock;
                    changed = true;
                }
            }
            if (hasOvenDoor && entry.OvenDoor != details.OvenDoor)
            {
                entry.OvenDoor = details.OvenDoor;
                changed = true;
            }
            if (string.IsNullOrEmpty(entry.Hammock) && entry.OvenDoor == 0)
            {
                if (_compatItemDetails.Remove(itemId))
                    changed = true;
            }
            if (changed)
                SaveCompatItemDetails();
        }

        internal void RemoveCompatItemDetails(uint itemId)
        {
            // This is a new, observed despawn; unlike absence in an old SMC1
            // checkpoint it can retire a known hammock of the exact prefab.
            if (_db.Items.TryGetValue(itemId, out var item) && item?.ItemId == itemId &&
                (_hammockSave.TryGetValue(itemId, out var saved) ? saved.Prefab == item.PrefabIndex :
                 _compatItemDetails.TryGetValue(itemId, out var old) && old.Hammock != null && old.LegacyHammockPrefab == item.PrefabIndex))
                RecordHammockSave(itemId, "");
            if (itemId != 0u && _compatItemDetails.Remove(itemId))
                SaveCompatItemDetails();
        }

        internal bool TryGetCompatItemDetails(uint itemId, out string hammock, out byte ovenDoor)
        {
            hammock = null; ovenDoor = 0;
            if (_compatItemDetails.TryGetValue(itemId, out PersistedCompatItemDetails entry))
            {
                if (entry.Hammock != null && _db.Items.TryGetValue(itemId, out var legacyItem) &&
                    legacyItem?.ItemId == itemId && legacyItem.PrefabIndex == entry.LegacyHammockPrefab &&
                    HammockSaveLedger.LegacyHammockPlacement(legacyItem.Placement))
                    hammock = entry.Hammock;
                ovenDoor = entry.OvenDoor;
            }
            if (_hammockSave.TryGetValue(itemId,out var row))
                hammock = _db.Items.TryGetValue(itemId,out var item) && item != null &&
                    item.PrefabIndex == row.Prefab && item.Placement != ItemPlacementKind.Tombstone ? row.State : null;
            return hammock != null || ovenDoor != 0;
        }

        private void RecordHammockSave(uint itemId, string state)
        {
            if (_db == null || itemId > int.MaxValue || !_db.Items.TryGetValue(itemId,out var item) || item == null ||
                item.PrefabIndex <= 0 || state.Length > ItemDetails.MaxHammockLength)
                return;
            if(_hammockSave.TryGetValue(itemId,out var old) && old.Prefab == item.PrefabIndex && old.State == state) return;
            _hammockSave[itemId]=new HammockSaveLedger.Row{Prefab=item.PrefabIndex,State=state};
            HammockSaveLedger.Write(_db,_hammockSave);
        }

        private sealed class KeepsakeRackEntry
        {
            public int HolderId;
            public sbyte Slot;
            public int ItemId;
            public bool Flag;
        }

        private sealed class KeepsakeTreasureEntry
        {
            public int Prefab;
            public float X, Y, Z;
        }

        private sealed class SeaLifeStoredEntry
        {
            public uint OwnerNetId;
            public uint RawId;
            public uint BubbleId;
            public long Tick;
            public string Prefab = "";
            public Vector3 Scale;
            public bool Male;
            public SeaLifePose Pose;
        }

        private sealed class EncounterStoredEntry
        {
            public uint BubbleId;
            public EncounterStateMsg Msg;
        }

        public ServerModCompatCoordinator(WorldDatabase database, ServerConfig config)
            : this(database, config, null) { }

        internal ServerModCompatCoordinator(WorldDatabase database, ServerConfig config, Func<long> paintingClockSeconds, object modApiLock = null)
        {
            // Hosted SDK admissions use the state-store transaction monitor. The schema check and
            // publication of the active cohort must be indivisible with respect to server writes.
            _modApiLock = modApiLock ?? new object();
            _paintingClockSeconds = paintingClockSeconds ?? MonotonicPaintingClockSeconds;
            BindDatabase(database, config);
        }

        /// <summary>Rebinds database and config (e.g. after checkpoint reload) and hydrates caches from Sidecars.</summary>
        public void BindDatabase(WorldDatabase database, ServerConfig config)
        {
            _db = database ?? throw new ArgumentNullException(nameof(database));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            ReloadFromDatabase();
        }

        public static bool IsHandledMsgType(MsgType type)
        {
            switch (type)
            {
                case MsgType.BoatColorState:
                case MsgType.SailPaint:
                case MsgType.KeepsakeState:
                case MsgType.SeaLife:
                case MsgType.HookAttachment:
                case MsgType.BetterPortsDock:
                case MsgType.SailDamage:
                case MsgType.PlayerHomeState:
                case MsgType.TarpState:
                case MsgType.AlarmClockState:
                case MsgType.ClotheslineState:
                case MsgType.SoupMugState:
                case MsgType.LeopardState:
                case MsgType.ClimateState:
                case MsgType.EconomicEventsState:
                case MsgType.EncounterState:
                case MsgType.FishingBoatState:
                case MsgType.PetState:
                case MsgType.FinancedCargo:
                case MsgType.EoTraderVisual:
                case MsgType.EoTraderFleet:
                case MsgType.OfficeState:
                case MsgType.TradeBookQuotes:
                case MsgType.MarketQuotes:
                case MsgType.EconomyState:
                case MsgType.EconomyDelta:
                case MsgType.ThrowingHookPull:
                case MsgType.PostalBoard:
                case MsgType.RadioState:
                case MsgType.PaintingState:
                case MsgType.PaintingImageRequest:
                case MsgType.PaintingImageChunk:
                    return true;
                default:
                    return false;
            }
        }

        public bool HandleModMessage(
            MsgType type,
            byte[] rawPayload,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            if (rawPayload == null) return false;
            return HandleModMessage(type, new ArraySegment<byte>(rawPayload), sender, transport, activePeers);
        }

        public bool HandleModMessage(
            MsgType type,
            ArraySegment<byte> rawPayload,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
            => HandleDeliveredModMessage(type, rawPayload, sender, transport, activePeers, PeerExt.ChannelFor(type), DeliveryMethod.ReliableOrdered);

        internal bool HandleDeliveredModMessage(MsgType type, ArraySegment<byte> rawPayload, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> activePeers, byte channel, DeliveryMethod delivery)
        {
            if (!(IsHandledMsgType(type) || HandlesCustomMsgType(type)) || rawPayload.Array == null || sender == null || !sender.IsPlaying)
                return false;

            INetMessage msg;
            try
            {
                var reader = new NetDataReader(rawPayload.Array, rawPayload.Offset, rawPayload.Offset + rawPayload.Count);
                msg = Protocol.ReadBody(type, reader);
            }
            catch
            {
                return false;
            }
            if (msg is ClimateStateMsg && (delivery!=DeliveryMethod.ReliableOrdered || channel!=PeerExt.ChannelFor(MsgType.ClimateState))) return false;
            if (msg == null || msg is KeepsakeStateMsg keepsake && keepsake.Kind == KeepsakeKind.MjolnirStorm &&
                (delivery != DeliveryMethod.ReliableOrdered || channel != PeerExt.ChannelFor(type))) return false;

            return HandleModMessage(msg, sender, transport, activePeers);
        }

        public bool HandleModMessage(
            INetMessage message,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            if (message == null || sender == null || !sender.IsPlaying || sender.NetId == 0u)
                return false;

            switch (message)
            {
                case BoatColorStateMsg color:
                    return HandleBoatColor(color, sender, transport, activePeers);
                case SailPaintMsg paint:
                    return HandleSailPaint(paint, sender, transport, activePeers);
                case KeepsakeStateMsg keepsake:
                    return HandleKeepsake(keepsake, sender, transport, activePeers);
                case SeaLifeMsg seaLife:
                    return HandleSeaLife(seaLife, sender, transport, activePeers);
                case HookAttachmentMsg hook:
                    return HandleHookAttachment(hook, sender, transport, activePeers);
                case BetterPortsDockMsg dock:
                    return HandleBetterPortsDock(dock, sender, transport, activePeers);
                case SailDamageMsg sailDmg:
                    return HandleSailDamage(sailDmg, sender, transport, activePeers);
                case PlayerHomeStateMsg _:
                    return false; // Old post-purchase client lists carry no buyer or payment proof.
                case TarpStateMsg tarp:
                    return HandleTarp(tarp, sender, transport, activePeers);
                case AlarmClockStateMsg alarm:
                    return HandleAlarmClock(alarm, sender, transport, activePeers);
                case ClotheslineStateMsg clothesline:
                    return HandleClothesline(clothesline, sender, transport, activePeers);
                case SoupMugStateMsg mug:
                    return HandleSoupMug(mug, sender, transport, activePeers);
                case LeopardStateMsg leopard:
                    return HandleLeopard(leopard, sender, transport, activePeers);
                case ClimateStateMsg climate:
                    return HandleClimate(climate, sender, transport, activePeers);
                case EconomicEventsStateMsg eventsMsg:
                    return HandleEconomicEvents(eventsMsg, sender, transport, activePeers);
                case EncounterStateMsg encounter:
                    return HandleEncounter(encounter, sender, transport, activePeers);
                case FishingBoatStateMsg fishingBoats:
                    return HandleFishingBoats(fishingBoats, sender, transport, activePeers);
                case PetStateMsg pet:
                    return HandlePetState(pet, sender, transport, activePeers);
                case FinancedCargoMsg financed:
                    return HandleFinancedCargo(financed, sender, transport, activePeers);
                case EoTraderVisualMsg traders:
                    return HandleEoTraders(traders, sender, transport, activePeers);
                case EoTraderFleetMsg fleet:
                    return HandleEoFleet(fleet, sender, transport, activePeers);
                case OfficeStateMsg office:
                    return HandleOfficeState(office, sender, transport, activePeers);
                case MarketQuotesMsg quotes:
                    if (CargoPriceGridActive) return false;
                    // A concurrent trade elsewhere does not invalidate this port's prices.
                    _quotes.TryGetValue(quotes.Port, out var current);
                    if (_primaryEconomyNetId == 0 || !IsEconomyAuthoritySender(sender) ||
                        quotes.MarketRevision > _marketRevision || quotes.MarketRevision < _quoteFloor ||
                        quotes.CurrencyIndex >= _currencyQuoteFloors.Length ||
                        quotes.MarketRevision < _currencyQuoteFloors[quotes.CurrencyIndex] ||
                        quotes.MarketRevision < current.MinimumRevision ||
                        !_marketPorts.TryGetValue(quotes.Port, out var quotedPort) ||
                        quotes.Buy.Length != quotedPort.Supply.Length) return false;
                    var book = quotes as TradeBookQuotesMsg;
                    byte local = book?.LocalCurrency ?? quotes.CurrencyIndex;
                    if (local >= 4) return false;
                    if (current.Prices == null || current.LocalCurrency != local || book == null)
                    {
                        current.Prices = new MarketQuotesMsg[4];
                        current.ReceivedUtcMs = new long[4];
                        current.LocalCurrency = local;
                    }
                    int target = quotes.CurrencyIndex;
                    if (current.Prices[target] != null && current.Prices[target].MarketRevision > quotes.MarketRevision)
                        return false;
                    current.AllowsConversion = book?.AllowsConversion ?? false;
                    current.Prices[target] = quotes;
                    current.ReceivedUtcMs[target] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _quotes[quotes.Port] = current;
                    _compatEconomyRevision++;
                    return true;
                case EconomyStateMsg marketState:
                    return HandleEconomyState(marketState, sender, transport, activePeers);
                case EconomyDeltaMsg marketDelta:
                    if (CargoPriceGridActive) return false;
                    bool applied = HandleEconomyDelta(marketDelta, sender, transport, activePeers);
                    if (!applied && marketDelta.Seq != 0u)
                    {
                        bool isVanilla = _hasMarket ? _marketVanillaStock : (sender.ModFeatures & ModFeatures.SharedMarkets) == 0;
                        if (isVanilla || (sender.ModFeatures & ModFeatures.SharedMarkets) != 0)
                        {
                            EconomyStateMsg reply = _hasMarket
                                ? BuildMarketSnapshotMsg(marketDelta.Seq)
                                : new EconomyStateMsg
                                {
                                    AckSeq = marketDelta.Seq,
                                    MarketRevision = _marketRevision,
                                    VanillaStock = isVanilla,
                                };
                            transport?.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, reply);
                        }
                    }
                    return applied;
                case ThrowingHookPullMsg throwingHook:
                    return HandleThrowingHookPull(throwingHook, sender, transport, activePeers);
                case PostalBoardMsg postalBoard:
                    return HandlePostalBoard(postalBoard, sender, transport, activePeers);
                case RadioStateMsg radioState:
                    return HandleRadioState(radioState, sender, transport, activePeers);
                case PaintingStateMsg paintingState:
                    return HandlePaintingState(paintingState, sender, transport, activePeers);
                case PaintingImageRequestMsg paintingReq:
                    return HandlePaintingImageRequest(paintingReq, sender, transport);
                case PaintingImageChunkMsg paintingChunk:
                    return HandlePaintingImageChunk(paintingChunk, sender, transport, activePeers);
                default:
                    return DispatchRegisteredModules(message, sender, transport, activePeers);
            }
        }

        public void RecordPostalBoardRequester(uint bubbleId, uint requestId, uint sessionId, uint netId)
        {
            if (bubbleId == 0u || sessionId == 0u || netId == 0u) return;
            long key = ((long)bubbleId << 32) | requestId;
            if (!_postalTargets.TryGetValue(key, out Queue<PendingRequester> q))
            {
                if (_postalTargets.Count >= MaxPendingRequesters) EvictOldest(_postalTargets, waiting => waiting.Peek().Order);
                q = new Queue<PendingRequester>();
                _postalTargets[key] = q;
            }
            if (q.Count < 8)
                q.Enqueue(new PendingRequester { BubbleId = bubbleId, SessionId = sessionId, NetId = netId, Order = ++_requesterOrder });
        }

        // Answered requests leave the map at once, so the order lives in the entries: a separate queue
        // would keep their keys for as long as one older request stays unanswered.
        private static void EvictOldest<TKey, TValue>(Dictionary<TKey, TValue> map, Func<TValue, long> orderOf)
        {
            TKey oldest = default;
            long min = long.MaxValue;
            foreach (var entry in map)
            {
                long order = orderOf(entry.Value);
                if (order >= min) continue;
                min = order;
                oldest = entry.Key;
            }
            if (min != long.MaxValue) map.Remove(oldest);
        }

        public void RecordPetPurchaseRequester(uint bubbleId, Guid purchase, uint sessionId, uint netId)
        {
            if (bubbleId == 0u || purchase == Guid.Empty || sessionId == 0u || netId == 0u) return;
            string key = $"{bubbleId}:{purchase:N}";
            if (_petPurchaseTargets.Count >= MaxPendingRequesters && !_petPurchaseTargets.ContainsKey(key))
                EvictOldest(_petPurchaseTargets, target => target.Order);
            _petPurchaseTargets[key] = new PendingRequester
            {
                BubbleId = bubbleId,
                SessionId = sessionId,
                NetId = netId,
                Order = ++_requesterOrder,
            };
        }

        public void OnPeerMovedBubble(uint oldBubbleId, uint newBubbleId)
        {
            if (newBubbleId == 0u || oldBubbleId == newBubbleId) return;
            if (oldBubbleId != 0u)
            {
                if (_clotheslineByBubble.TryGetValue(oldBubbleId, out ClotheslineStateMsg c) &&
                    !_clotheslineByBubble.ContainsKey(newBubbleId))
                {
                    _clotheslineByBubble[newBubbleId] = CloneClothesline(c);
                }
                if (_leopardByBubble.TryGetValue(oldBubbleId, out LeopardBubbleState l))
                {
                    if (!_leopardByBubble.TryGetValue(newBubbleId, out LeopardBubbleState dst))
                        _leopardByBubble[newBubbleId] = CloneLeopardState(l);
                    else
                    {
                        foreach (var kv in l.Ships)
                            if (!dst.Ships.ContainsKey(kv.Key))
                                dst.Ships[kv.Key] = CloneLeopardShipState(kv.Value);
                    }
                }
                if (_radioByBubble.TryGetValue(oldBubbleId, out RadioStateMsg radio) &&
                    !_radioByBubble.ContainsKey(newBubbleId))
                {
                    _radioByBubble[newBubbleId] = CloneRadioState(radio);
                }
            }
        }

        public void OnActiveBubblesChanged(ICollection<uint> activeBubbleIds)
            => OnActiveBubblesChanged(activeBubbleIds, null, null, null, null);

        public void OnActiveBubblesChanged(
            ICollection<uint> activeBubbleIds,
            IReadOnlyDictionary<uint, uint> leaderByBubbleId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers,
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId = null,
            IReadOnlyDictionary<ushort, uint> boatRoutes = null)
        {
            RefreshStableRoutes(activePeers, boatRoutes, transport);
            SweepPendingPaintings(transport);
            PruneMjolnirRoutes(activeBubbleIds, activePeers);
            PruneBubbleScopedMap(_clotheslineByBubble, _latestClotheslineBubbleId, activeBubbleIds);
            PruneBubbleScopedMap(_leopardByBubble, _latestLeopardBubbleId, activeBubbleIds);
            PruneBubbleScopedMap(_radioByBubble, _latestRadioBubbleId, activeBubbleIds);
            if (activeBubbleIds != null)
            {
                PruneSimpleBubbleMap(_encountersByBubble, activeBubbleIds);
                PruneSimpleBubbleMap(_fishingBoatsByBubble, activeBubbleIds);
                _encounterSpawns.RemoveAll(e => e.BubbleId != 0u && !activeBubbleIds.Contains(e.BubbleId));
                Dictionary<uint, uint> activeBubbleByLeader = null;
                if (leaderByBubbleId != null)
                {
                    activeBubbleByLeader = new Dictionary<uint, uint>(leaderByBubbleId.Count);
                    foreach (var kv in leaderByBubbleId)
                    {
                        if (kv.Key != 0u && kv.Value != 0u && activeBubbleIds.Contains(kv.Key))
                            activeBubbleByLeader[kv.Value] = kv.Key;
                    }
                }

                var staleSeaLife = new List<KeyValuePair<uint, SeaLifeStoredEntry>>();
                var migratedSeaLife = new List<KeyValuePair<uint, SeaLifeStoredEntry>>();
                // Reserve residents first. A leader can already have entries in the new bubble
                // when its old stream migrates. Losing leaders' entries will be retired below.
                var residents = new Dictionary<uint, int>();
                if (activeBubbleByLeader != null)
                    foreach (var row in _seaLife.Values)
                        if (activeBubbleByLeader.TryGetValue(row.OwnerNetId, out uint target) && row.BubbleId == target)
                        {
                            residents.TryGetValue(target, out int count);
                            residents[target] = count + 1;
                        }
                foreach (var kv in _seaLife)
                {
                    SeaLifeStoredEntry entry = kv.Value;
                    if (activeBubbleByLeader != null)
                    {
                        if (entry.OwnerNetId != 0u && activeBubbleByLeader.TryGetValue(entry.OwnerNetId, out uint newBubbleId))
                        {
                            if (entry.BubbleId != newBubbleId)
                            {
                                residents.TryGetValue(newBubbleId, out int count);
                                if (count >= MaxSeaLifePerBubble)
                                {
                                    staleSeaLife.Add(kv);
                                    continue;
                                }
                                residents[newBubbleId] = count + 1;
                                uint oldBubbleId = entry.BubbleId;
                                entry.BubbleId = newBubbleId;
                                migratedSeaLife.Add(new KeyValuePair<uint, SeaLifeStoredEntry>(oldBubbleId, entry));
                            }
                            continue;
                        }
                        staleSeaLife.Add(kv);
                    }
                    else
                    {
                        bool bubbleGone = entry.BubbleId != 0u && !activeBubbleIds.Contains(entry.BubbleId);
                        if (bubbleGone)
                            staleSeaLife.Add(kv);
                    }
                }
                if (staleSeaLife.Count > 0)
                {
                    for (int i = 0; i < staleSeaLife.Count; i++)
                    {
                        uint serverId = staleSeaLife[i].Key;
                        SeaLifeStoredEntry entry = staleSeaLife[i].Value;
                        if (RemoveSeaLifeEntry(serverId))
                        {
                            EmitSeaLifeDespawnForBubble(
                                serverId,
                                entry.BubbleId,
                                entry.OwnerNetId,
                                transport,
                                activePeers,
                                prevBubbleByNetId);
                        }
                    }
                    SaveSeaLife();
                }
                for (int i = 0; i < migratedSeaLife.Count; i++)
                {
                    EmitSeaLifeSpawnForMigratedEntry(
                        migratedSeaLife[i].Value,
                        migratedSeaLife[i].Key,
                        migratedSeaLife[i].Value.BubbleId,
                        transport,
                        activePeers,
                        prevBubbleByNetId);
                }
            }
        }

        private static void PruneSimpleBubbleMap<T>(Dictionary<uint, T> map, ICollection<uint> activeBubbleIds)
        {
            var dead = new List<uint>();
            foreach (uint k in map.Keys)
                if (k != 0u && !activeBubbleIds.Contains(k))
                    dead.Add(k);
            for (int i = 0; i < dead.Count; i++) map.Remove(dead[i]);
        }

        private static void PruneBubbleScopedMap<T>(Dictionary<uint, T> map, uint latestKey, ICollection<uint> activeBubbleIds)
        {
            if (activeBubbleIds == null || map.Count == 0) return;
            if (activeBubbleIds.Count == 0)
            {
                if (map.TryGetValue(latestKey, out T preserved))
                {
                    map.Clear();
                    map[0u] = preserved;
                }
                else
                {
                    PruneSimpleBubbleMap(map, activeBubbleIds);
                }
                return;
            }
            PruneSimpleBubbleMap(map, activeBubbleIds);
        }

        public void OnPeerDisconnected(uint netId, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            if (netId == 0u) return;
            _fleetQueries.Remove(netId);
            _legacyClimateTicks.Remove(netId);
            if (netId == _primaryEconomyNetId)
            {
                RenewClimateWriter();
                RetireEoTraders(transport, activePeers);
                RenewEoFleetWriter();
            }
            SweepPendingPaintings(transport, netId);
            NotifyRegisteredModulesPeerDisconnected(netId, transport, activePeers);
            var ownedSeaLife = new List<KeyValuePair<uint, SeaLifeStoredEntry>>();
            foreach (var kv in _seaLife)
            {
                if (kv.Value.OwnerNetId == netId)
                    ownedSeaLife.Add(kv);
            }
            if (ownedSeaLife.Count > 0)
            {
                for (int i = 0; i < ownedSeaLife.Count; i++)
                {
                    uint serverId = ownedSeaLife[i].Key;
                    SeaLifeStoredEntry entry = ownedSeaLife[i].Value;
                    if (RemoveSeaLifeEntry(serverId))
                        EmitSeaLifeDespawnForBubble(serverId, entry.BubbleId, netId, transport, activePeers, null);
                }
                SaveSeaLife();
            }
            DropSeaLifeSourceMappingsForOwner(netId);
            if (_throwingHookLeases.TryGetValue(netId, out HookLease hookLease))
            {
                _throwingHookLeases.Remove(netId);
                if (hookLease.BubbleId != 0u && transport != null && activePeers != null)
                {
                    ModCompatSenderContext leader = FindBubbleLeader(activePeers, hookLease.BubbleId);
                    if (leader != null)
                    {
                        var syntheticSender = new ModCompatSenderContext
                        {
                            SessionId = hookLease.SessionId,
                            NetId = hookLease.NetId,
                            BubbleId = hookLease.BubbleId,
                            BubbleEpoch = leader.BubbleEpoch,
                            IsBubbleLeader = false,
                            IsPlaying = true,
                            ModFeatures = ModFeatures.ThrowingHooks,
                        };
                        ForwardToBubbleLeaderEnvelope(transport, activePeers, syntheticSender, new ThrowingHookPullMsg
                        {
                            Kind = ThrowingHookPullKind.Release,
                            InstanceId = hookLease.InstanceId,
                            PrefabIndex = hookLease.PrefabIndex,
                        });
                    }
                }
            }

            if (_betterPortsActors.Remove(netId))
            {
                bool closed = _betterPortsActors.Count > 0;
                if (closed != _betterPortsClosed)
                {
                    _betterPortsClosed = closed;
                    SaveBetterPorts();
                    Broadcast(transport, activePeers, 0u, ModFeatures.BetterPorts, new BetterPortsDockMsg { Closed = closed });
                }
            }
        }

        public bool TryGetSidecarBlob(string sidecarKey, out byte[] payload)
        {
            if (string.IsNullOrEmpty(sidecarKey) || EmbeddedWorldOrigin.IsReserved(sidecarKey) || ModWorldOperationHistory.IsReserved(sidecarKey) || RentalWal.IsReserved(sidecarKey) || VirtualCrewPayrollWal.IsReserved(sidecarKey) || SwapLureWal.IsReserved(sidecarKey) || SealCrateWal.IsReserved(sidecarKey) || WorldContentStarterBeltLedger.IsReserved(sidecarKey) || CoopGuideScrollPolicy.IsReservedSidecar(sidecarKey) || LegacyCharacterImport.IsReservedSidecar(sidecarKey) || DiceMatchStore.IsReserved(sidecarKey) || AdminSpawnLedger.IsReserved(sidecarKey) || AdminItemTrash.IsReserved(sidecarKey) || sidecarKey == AdminQuarantineVault.Key || _db == null)
            {
                payload = null;
                return false;
            }
            return _db.Sidecars.TryGetValue(sidecarKey, out payload);
        }

        public bool SetCustomSidecar(string sidecarKey, byte[] payload)
        {
            if (string.IsNullOrEmpty(sidecarKey) || EmbeddedWorldOrigin.IsReserved(sidecarKey) || ModWorldOperationHistory.IsReserved(sidecarKey) || RentalWal.IsReserved(sidecarKey) || VirtualCrewPayrollWal.IsReserved(sidecarKey) || SwapLureWal.IsReserved(sidecarKey) || SealCrateWal.IsReserved(sidecarKey) || WorldContentStarterBeltLedger.IsReserved(sidecarKey) || CoopGuideScrollPolicy.IsReservedSidecar(sidecarKey) || LegacyCharacterImport.IsReservedSidecar(sidecarKey) || DiceMatchStore.IsReserved(sidecarKey) || AdminSpawnLedger.IsReserved(sidecarKey) || AdminItemTrash.IsReserved(sidecarKey) || sidecarKey == AdminQuarantineVault.Key || _db == null) return false;
            if (payload == null)
            {
                _db.Sidecars.Remove(sidecarKey);
                return true;
            }
            _db.Sidecars[sidecarKey] = (byte[])payload.Clone();
            return true;
        }

        // Individual message handlers & validation

        private static void Broadcast(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            uint exceptNetId,
            ModFeatures feature,
            INetMessage msg,
            DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
        {
            if (transport == null || peers == null || msg == null) return;
            byte channel = PeerExt.ChannelFor(msg.Type);
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == exceptNetId) continue;
                if (feature != ModFeatures.None && (p.ModFeatures & feature) == 0) continue;
                transport.SendToPeer(p.SessionId, channel, delivery, msg);
            }
        }

        private static void BroadcastInBubble(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            ModFeatures feature,
            INetMessage msg,
            DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
        {
            if (transport == null || peers == null || sender == null || msg == null || sender.BubbleId == 0u) return;
            byte channel = PeerExt.ChannelFor(msg.Type);
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == sender.NetId) continue;
                if (p.BubbleId != sender.BubbleId) continue;
                if ((p.ModFeatures & feature) == 0) continue;
                transport.SendToPeer(p.SessionId, channel, delivery, msg);
            }
        }

        private static void BroadcastExcluding(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            uint exceptNetA,
            uint exceptNetB,
            ModFeatures feature,
            INetMessage msg,
            DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
        {
            if (transport == null || peers == null || msg == null) return;
            byte channel = PeerExt.ChannelFor(msg.Type);
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u ||
                    p.NetId == exceptNetA || (exceptNetB != 0u && p.NetId == exceptNetB))
                    continue;
                if ((p.ModFeatures & feature) == 0) continue;
                transport.SendToPeer(p.SessionId, channel, delivery, msg);
            }
        }

        private static void BroadcastInBubbleExcluding(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            uint extraExceptNetId,
            ModFeatures feature,
            INetMessage msg,
            DeliveryMethod delivery = DeliveryMethod.ReliableOrdered,
            uint onlyEpoch = 0)
        {
            if (transport == null || peers == null || sender == null || msg == null || sender.BubbleId == 0u) return;
            byte channel = PeerExt.ChannelFor(msg.Type);
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u ||
                    p.NetId == sender.NetId || (extraExceptNetId != 0u && p.NetId == extraExceptNetId))
                    continue;
                if (p.BubbleId != sender.BubbleId || onlyEpoch != 0 && p.BubbleEpoch != onlyEpoch) continue;
                if ((p.ModFeatures & feature) == 0) continue;
                transport.SendToPeer(p.SessionId, channel, delivery, msg);
            }
        }

        private static ModCompatSenderContext FindBubbleLeader(IReadOnlyList<ModCompatSenderContext> peers, uint bubbleId)
        {
            if (peers == null || bubbleId == 0u) return null;
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p != null && p.IsPlaying && p.BubbleId == bubbleId && p.IsBubbleLeader && p.SessionId != 0u)
                    return p;
            }
            return null;
        }

        private static ModCompatSenderContext FindPeerInBubble(
            IReadOnlyList<ModCompatSenderContext> peers,
            uint bubbleId,
            uint targetNetId,
            ModFeatures requiredFeature)
        {
            if (peers == null || targetNetId == 0u) return null;
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p != null && p.IsPlaying && p.SessionId != 0u && p.NetId == targetNetId &&
                    (bubbleId == 0u || p.BubbleId == bubbleId) && (p.ModFeatures & requiredFeature) != 0)
                    return p;
            }
            return null;
        }

        // These optional guest actions are consumed by the actual simulator. Another member
        // advertising the mod cannot stand in for that elected, current-epoch connection.
        private static ModCompatSenderContext CurrentOptionalModLeader(IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender, ModFeatures feature)
        {
            if (sender == null || sender.SessionId == 0 || sender.BubbleId == 0 || sender.BubbleEpoch == 0) return null;
            var origin = FindPeerInBubble(peers, sender.BubbleId, sender.NetId, feature);
            if (origin == null || origin.SessionId != sender.SessionId || origin.BubbleEpoch != sender.BubbleEpoch ||
                origin.IsBubbleLeader != sender.IsBubbleLeader) return null;
            var leader = FindBubbleLeader(peers, sender.BubbleId);
            return leader != null && leader.NetId != 0 && leader.BubbleEpoch == sender.BubbleEpoch &&
                (leader.ModFeatures & feature) == feature && (!sender.IsBubbleLeader ||
                    leader.NetId == sender.NetId && leader.SessionId == sender.SessionId) ? leader : null;
        }

        private static void ForwardToBubbleLeaderEnvelope(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            INetMessage msg)
        {
            if (transport == null || peers == null || sender == null || sender.BubbleId == 0u || sender.BubbleEpoch == 0u)
                return;
            ModCompatSenderContext leader = FindBubbleLeader(peers, sender.BubbleId);
            if (leader != null) SendToResolvedLeader(transport, leader, sender, msg);
        }

        private static void SendToResolvedLeader(IWorldServerTransport transport, ModCompatSenderContext leader,
            ModCompatSenderContext sender, INetMessage msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            var payload = new ArraySegment<byte>(writer.Data, 0, writer.Length);
            transport.SendRawEnvelope(
                leader.SessionId,
                PeerExt.ChannelFor(msg.Type),
                DeliveryMethod.ReliableOrdered,
                sender.BubbleId,
                sender.BubbleEpoch,
                sender.NetId,
                msg.Type,
                payload);
        }

        private SailRepairTarget DequeueSailRepairTarget(uint bubbleId, HashSet<string> entryKeys)
        {
            int count = _sailRepairTargets.Count;
            if (count == 0) return null;
            SailRepairTarget matched = null;
            for (int i = 0; i < count; i++)
            {
                SailRepairTarget item = _sailRepairTargets.Dequeue();
                if (matched == null && item.BubbleId == bubbleId)
                {
                    if (entryKeys == null || entryKeys.Count == 0 || item.Keys == null || item.Keys.Overlaps(entryKeys))
                    {
                        matched = item;
                        continue;
                    }
                }
                _sailRepairTargets.Enqueue(item);
            }
            if (matched != null) return matched;

            count = _sailRepairTargets.Count;
            for (int i = 0; i < count; i++)
            {
                SailRepairTarget item = _sailRepairTargets.Dequeue();
                if (matched == null && item.BubbleId == bubbleId)
                {
                    matched = item;
                    continue;
                }
                _sailRepairTargets.Enqueue(item);
            }
            return matched;
        }

        private static string MjolnirKey(float x, float y, float z) =>
            $"{BitConverter.ToInt32(BitConverter.GetBytes(x), 0)}:{BitConverter.ToInt32(BitConverter.GetBytes(y), 0)}:{BitConverter.ToInt32(BitConverter.GetBytes(z), 0)}";

        private static ushort NormalizeLeopardBoat(ushort boatIndex) => boatIndex == 0 ? (ushort)207 : boatIndex;
        private static ushort WireLeopardBoat(ushort boatKey) => boatKey == 207 ? (ushort)0 : boatKey;

        private LeopardShipState GetOrCreateLeopardShipState(uint bubbleId, ushort boatIndex)
        {
            LeopardBubbleState bubble = GetOrCreateLeopardState(bubbleId);
            ushort key = NormalizeLeopardBoat(boatIndex);
            if (!bubble.Ships.TryGetValue(key, out LeopardShipState ship))
            {
                ship = new LeopardShipState();
                bubble.Ships[key] = ship;
            }
            return ship;
        }

        private LeopardBubbleState GetOrCreateLeopardState(uint bubbleId)
        {
            if (_leopardByBubble.TryGetValue(0u, out LeopardBubbleState loaded) && bubbleId != 0u)
            {
                _leopardByBubble.Remove(0u);
                if (!_leopardByBubble.TryGetValue(bubbleId, out LeopardBubbleState existing))
                    _leopardByBubble[bubbleId] = loaded;
                else
                {
                    foreach (var kv in loaded.Ships)
                        if (!existing.Ships.ContainsKey(kv.Key))
                            existing.Ships[kv.Key] = kv.Value;
                }
            }
            if (!_leopardByBubble.TryGetValue(bubbleId, out LeopardBubbleState state))
            {
                state = new LeopardBubbleState();
                _leopardByBubble[bubbleId] = state;
            }
            return state;
        }

        private static LeopardShipState CloneLeopardShipState(LeopardShipState src)
        {
            var clone = new LeopardShipState
            {
                Snapshot = src.Snapshot != null ? CloneLeopard(src.Snapshot) : null,
                Cutter = src.Cutter != null ? CloneLeopard(src.Cutter) : null,
            };
            foreach (var kv in src.Gunports) clone.Gunports[kv.Key] = kv.Value;
            return clone;
        }

        private static LeopardBubbleState CloneLeopardState(LeopardBubbleState src)
        {
            var clone = new LeopardBubbleState();
            foreach (var kv in src.Ships) clone.Ships[kv.Key] = CloneLeopardShipState(kv.Value);
            return clone;
        }

        private EncounterBubbleState GetOrCreateEncounterState(uint bubbleId)
        {
            if (!_encountersByBubble.TryGetValue(bubbleId, out EncounterBubbleState state))
            {
                state = new EncounterBubbleState();
                _encountersByBubble[bubbleId] = state;
            }
            return state;
        }

        private static bool IsValidPositiveRates(double[] rates)
        {
            if (rates == null || rates.Length != 4) return false;
            for (int i = 0; i < rates.Length; i++)
                if (!IsFinite(rates[i]) || rates[i] <= 0.0001) return false;
            return true;
        }

        // Persistence: Sidecars save/load

        private void ReloadFromDatabase()
        {
            ClearInMemoryState();
            if (_db == null) return;

            LoadPinnedCapabilities();
            LoadBoatColors();
            LoadSailPaint();
            LoadKeepsakes();
            LoadSeaLife();
            LoadHooks();
            LoadBetterPorts();
            LoadFinancedCargo();
            LoadLoanBook();
            LoadOfficeState();
            LoadEoFleet();
            LoadMarket();
            LoadSailDamage();
            LoadPlayerHomes();
            LoadTarps();
            LoadAlarmClocks();
            LoadClothesline();
            LoadSoupMugs();
            LoadLeopard();
            LoadClimate();
            LoadEconomicEvents();
            // Legacy encounter snapshots lost their bubble and elapsed lifetime. These transient
            // visuals must not respawn in every crew's waters after a restart.
            _db.Sidecars.Remove(SidecarEncounters);
            LoadFishingBoats();
            LoadPet();
            LoadPaintings();
            LoadCompatItemDetails();
            _hammockSave = HammockSaveLedger.Read(_db);
            LoadRegisteredModules();
        }

        private void ClearInMemoryState()
        {
            _hasPinnedCaps = false;
            _pinnedCaps = Array.Empty<ModCapabilityEntry>();
            lock (_modApiLock)
            {
                _hasPinnedModApis = false;
                _pinnedModApis = Array.Empty<ModRegistrationRecord>();
                _activeSessionApis.Clear();
            }
            _boatColors.Clear();
            _sailPaint.Clear();
            _keepsakeRacks.Clear();
            _keepsakeIncense.Clear();
            _keepsakeTreasures.Clear();
            _keepsakeTreasureKeys.Clear();
            _seaLife.Clear();
            _seaLifeIdBySource.Clear();
            _nextSeaLifeServerId = 1u;
            _hooks.Clear();
            _betterPortsActors.Clear();
            _betterPortsClosed = false;
            _hasFinancedCargo = false;
            _financedEnabled = false;
            _financedInstanceIds = Array.Empty<int>();
            _officeData = null;
            _hasMarket = false;
            _marketVanillaStock = false;
            _marketHasFx = false;
            _marketFxDay = 0;
            _marketRates = Array.Empty<double>();
            _marketBasis = Array.Empty<double>();
            _marketSmooth = Array.Empty<double>();
            _marketCloses = Array.Empty<double>();
            Array.Clear(_marketFxCargo, 0, _marketFxCargo.Length);
            Array.Clear(_marketFxShops, 0, _marketFxShops.Length);
            _marketHasDemand = false;
            _marketEvents = Array.Empty<MarketEvent>();
            InvalidateQuotes(_marketRevision);
            _marketPorts.Clear();
            _sailDamage.Clear();
            _playerHomes.Clear();
            _hasPlayerHomeBaseline = false;
            _alarmClocks.Clear();
            _clotheslineByBubble.Clear();
            _latestClotheslineBubbleId = 0u;
            _soupMugs.Clear();
            _leopardByBubble.Clear();
            _latestLeopardBubbleId = 0u;
            _climateState = null;
            _climateRevision = 0;
            RenewClimateWriter();
            _legacyClimateTicks.Clear();
            _economicEventsRevision = 0u;
            _economicEvents.Clear();
            _compatEconomyRevision++;
            _encountersByBubble.Clear();
            _encounterSpawns.Clear();
            _fishingBoatsByBubble.Clear();
            ResetStableScopes();
            _compatItemDetails.Clear();
            _hammockSave.Clear();
            _hasSailPaintBaseline = false;
            _hasSailDamageBaseline = false;
            _petDogPurchaseWorldData = null;
            _radioByBubble.Clear();
            _latestRadioBubbleId = 0u;
            _paintings.Clear();
            _paintingImages.Clear();
            _paintingImageLru.Clear();
            _paintingImageTotalBytes = 0L;
            _pendingPaintingsByHash.Clear();
            _pendingPaintingHashById.Clear();
            _nextPaintingSweep = 0;
            _inboundPaintingTransfers.Clear();
            _activePaintingRequests = 0;
            _throwingHookLeases.Clear();
            _sailRepairTargets.Clear();
            _lastSailRepairAckNetByBubble.Clear();
            RetireMjolnirRoutes();
            _postalTargets.Clear();
            _petPurchaseTargets.Clear();
            _primaryEconomyNetId = 0u;
            _marketContinuation = null;
            ResetEoTraders();
            ClearRegisteredModules();
        }

        private void WriteSidecar(string key, Action<BinaryWriter> writeBody)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(SidecarMagic);
            writeBody(w);
            w.Flush();
            _db.Sidecars[key] = ms.ToArray();
        }

        private void ReadSidecar(string key, Action<BinaryReader> readBody) => ReadSidecar(_db, key, readBody);

        private static void ReadSidecar(WorldDatabase db, string key, Action<BinaryReader> readBody)
        {
            if (!db.Sidecars.TryGetValue(key, out byte[] blob) || blob == null || blob.Length < 4)
                return;
            try
            {
                using var ms = new MemoryStream(blob, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                if (r.ReadUInt32() != SidecarMagic) return;
                readBody(r);
            }
            catch
            {
                // Corrupt or obsolete compat blob: skip cleanly rather than aborting world load.
            }
        }

        private static bool HasLeopardShipState(LeopardShipState ship) =>
            ship != null && (ship.Snapshot != null || ship.Cutter != null || ship.Gunports.Count > 0);

        private static bool HasLeopardState(LeopardBubbleState state)
        {
            if (state == null || state.Ships.Count == 0) return false;
            foreach (var ship in state.Ships.Values)
                if (HasLeopardShipState(ship)) return true;
            return false;
        }

        private static LeopardStateMsg BuildLeopardSnapshot(ushort boatKey, LeopardShipState state)
        {
            byte gunMask = state.Snapshot != null ? state.Snapshot.Index : (byte)0;
            if (state.Gunports.TryGetValue(0, out bool g0)) gunMask = g0 ? (byte)(gunMask | 1) : (byte)(gunMask & ~1);
            if (state.Gunports.TryGetValue(1, out bool g1)) gunMask = g1 ? (byte)(gunMask | 2) : (byte)(gunMask & ~2);
            if (state.Gunports.TryGetValue(2, out bool g2)) gunMask = g2 ? (byte)(gunMask | 4) : (byte)(gunMask & ~4);

            LeopardStateMsg cutter = state.Cutter ?? state.Snapshot;
            return new LeopardStateMsg
            {
                Kind = LeopardEventKind.Snapshot,
                Index = gunMask,
                Flag = cutter != null && cutter.Flag,
                Extra = state.Snapshot != null ? state.Snapshot.Extra : (byte)0,
                ReadyMask = state.Snapshot != null ? state.Snapshot.ReadyMask : 0UL,
                X = cutter != null ? cutter.X : 0f,
                Y = cutter != null ? cutter.Y : 0f,
                Z = cutter != null ? cutter.Z : 0f,
                Rx = cutter != null ? cutter.Rx : 0f,
                Ry = cutter != null ? cutter.Ry : 0f,
                Rz = cutter != null ? cutter.Rz : 0f,
                Rw = cutter != null ? cutter.Rw : 1f,
                BoatIndex = WireLeopardBoat(boatKey),
            };
        }

        private static int ReadBoundedCount(BinaryReader r, int maxCount)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > maxCount)
                throw new InvalidDataException("Sidecar entry count out of range.");
            return count;
        }

        private static long RackKey(int holderId, sbyte slot) => ((long)holderId << 8) | (byte)slot;

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
        private static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
        private static bool IsFinite(Quaternion q) => IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w);

        private static bool AreDoublesFinite(double[] arr)
        {
            if (arr == null) return true;
            if (arr.Length > EconomyStateMsg.MaxDoubles) return false;
            for (int i = 0; i < arr.Length; i++)
                if (!IsFinite(arr[i])) return false;
            return true;
        }

        private static bool IsSeaLifePoseValid(SeaLifePose p) =>
            p.Id != 0u && IsFinite(p.Position) && IsFinite(p.Velocity) && IsFinite(p.Rotation) &&
            IsFinite(p.Phase) && IsFinite(p.Swim) && IsFinite(p.Bend);

        private static void WriteV3(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static Vector3 ReadV3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        private static void WriteQ(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        private static Quaternion ReadQ(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

        private static MarketPort CloneMarketPort(MarketPort p) => new MarketPort
        {
            Port = p.Port,
            Bonus = p.Bonus,
            Supply = (float[])(p.Supply ?? Array.Empty<float>()).Clone(),
        };

        private static ClotheslineStateMsg CloneClothesline(ClotheslineStateMsg src)
        {
            var lines = new ClotheslineStateMsg.Line[src.Lines.Length];
            for (int i = 0; i < src.Lines.Length; i++)
            {
                var l = src.Lines[i];
                lines[i] = new ClotheslineStateMsg.Line
                {
                    HookA = l.HookA,
                    HookB = l.HookB,
                    Items = (ClotheslineStateMsg.Hung[])(l.Items ?? Array.Empty<ClotheslineStateMsg.Hung>()).Clone(),
                };
            }
            return new ClotheslineStateMsg { Lines = lines };
        }

        private static ClimateStateMsg CloneClimate(ClimateStateMsg src) => new ClimateStateMsg
        {
            Tick = src.Tick,
            Day = src.Day,
            Cells = (ClimateCellState[])(src.Cells ?? Array.Empty<ClimateCellState>()).Clone(),
            PressureSystems = (Vector3[])(src.PressureSystems ?? Array.Empty<Vector3>()).Clone(),
        };

        private static LeopardStateMsg CloneLeopard(LeopardStateMsg src) => new LeopardStateMsg
        {
            Kind = src.Kind,
            Index = src.Index,
            Flag = src.Flag,
            Extra = src.Extra,
            ReadyMask = src.ReadyMask,
            X = src.X, Y = src.Y, Z = src.Z,
            Rx = src.Rx, Ry = src.Ry, Rz = src.Rz, Rw = src.Rw,
            BoatIndex = src.BoatIndex,
        };

        private static EncounterStateMsg CloneEncounter(EncounterStateMsg src) => new EncounterStateMsg
        {
            Kind = src.Kind,
            Flag = src.Flag,
            Flag2 = src.Flag2,
            Index = src.Index,
            IntArg = src.IntArg,
            FloatArg = src.FloatArg,
            X = src.X, Y = src.Y, Z = src.Z,
            Rx = src.Rx, Ry = src.Ry, Rz = src.Rz, Rw = src.Rw,
        };

        private static FishingBoatStateMsg CloneFishingBoats(FishingBoatStateMsg src)
        {
            var boats = new FishingBoatEntry[src.Boats.Length];
            for (int i = 0; i < src.Boats.Length; i++)
            {
                var b = src.Boats[i];
                boats[i] = new FishingBoatEntry
                {
                    SceneIndex = b.SceneIndex,
                    SlotIndex = b.SlotIndex,
                    RealPos = b.RealPos,
                    Rot = b.Rot,
                    RealVel = b.RealVel,
                    Flags = b.Flags,
                };
            }
            return new FishingBoatStateMsg { Tick = src.Tick, Boats = boats };
        }
    }
}
