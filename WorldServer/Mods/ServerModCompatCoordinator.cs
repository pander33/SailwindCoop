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
        public bool IsBubbleLeader;
        public bool IsPlaying;
        public ModFeatures ModFeatures = ~ModFeatures.None;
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
    /// message handling across P2P/Dedicated/Bubble boundaries.
    /// </summary>
    public sealed class ServerModCompatCoordinator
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

        private const uint SidecarMagic = 0x534D4331u; // "SMC1"
        private const uint SidecarPinnedCapsMagicV2 = 0x534D4332u; // "SMC2"
        private const uint SidecarPinnedCapsMagicV3 = 0x534D4333u; // "SMC3"
        private const int MaxEntriesPerMap = 4096;
        private const int MaxActiveEntities = 256;
        private const int MaxStringChars = 512;
        private const int MaxStoredPaintingImages = 64;
        private const int MaxStoredPaintingTotalBytes = 16 * 1024 * 1024;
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

        private static readonly HashSet<string> NonRequirableClientExcludedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com.sailwind.coop",
            "com.sailwind.coop.devconsole",
            "com.sailwind.helmvr",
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

        private WorldDatabase _db;
        private ServerConfig _config;

        // Capability pinning
        private bool _hasPinnedCaps;
        private ModCapabilityEntry[] _pinnedCaps = Array.Empty<ModCapabilityEntry>();
        private bool _hasPinnedModApis;
        private ModRegistrationRecord[] _pinnedModApis = Array.Empty<ModRegistrationRecord>();
        private readonly object _modApiLock = new object();
        private readonly Dictionary<uint, ModRegistrationRecord> _activeSessionSymmetricApis = new Dictionary<uint, ModRegistrationRecord>();
        private readonly Dictionary<uint, string> _activeSessionSymmetricGuidById = new Dictionary<uint, string>();
        private readonly HashSet<Guid> _activeSessionPeers = new HashSet<Guid>();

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
        private readonly HashSet<string> _playerHomes = new HashSet<string>(StringComparer.Ordinal);
        private bool _hasPlayerHomeBaseline;
        private string _tarpPayload;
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
        private uint _latestEncounterBubbleId;
        private readonly List<EncounterStoredEntry> _encounterSpawns = new List<EncounterStoredEntry>();
        private FishingBoatStateMsg _fishingBoats;
        private uint _fishingBoatsBubbleId;
        private readonly Dictionary<uint, byte[]> _petWorldByBubble = new Dictionary<uint, byte[]>();
        private uint _latestPetBubbleId;
        private byte[] _petDogPurchaseWorldData;
        private readonly Dictionary<uint, RadioStateMsg> _radioByBubble = new Dictionary<uint, RadioStateMsg>();
        private uint _latestRadioBubbleId;
        private readonly Dictionary<int, PaintingStateMsg> _paintings = new Dictionary<int, PaintingStateMsg>();
        private readonly Dictionary<string, StoredPaintingImage> _paintingImages = new Dictionary<string, StoredPaintingImage>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _paintingImageLru = new List<string>();
        private long _paintingImageTotalBytes;
        private readonly Dictionary<string, Dictionary<int, PendingPaintingEntry>> _pendingPaintingsByHash = new Dictionary<string, Dictionary<int, PendingPaintingEntry>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, InboundPaintingTransfer> _inboundPaintingTransfers = new Dictionary<string, InboundPaintingTransfer>(StringComparer.OrdinalIgnoreCase);
        private uint _primaryEconomyNetId;

        private sealed class StoredPaintingImage
        {
            public string Hex = "";
            public byte[] Hash = Array.Empty<byte>();
            public PaintingImageFormat Format;
            public byte[] Bytes = Array.Empty<byte>();
        }

        private sealed class PendingPaintingEntry
        {
            public PaintingStateMsg State;
            public uint SourceNetId;
        }

        private sealed class InboundPaintingTransfer
        {
            public string Hex = "";
            public PaintingImageFormat Format;
            public int TotalBytes;
            public ushort ChunkCount;
            public byte[] Buffer = Array.Empty<byte>();
            public bool[] Received = Array.Empty<bool>();
            public int ReceivedCount;
            public long Sequence;
        }

        private long _paintingTransferSeq;

        private sealed class LeopardBubbleState
        {
            public LeopardStateMsg Snapshot;
            public readonly Dictionary<byte, bool> Gunports = new Dictionary<byte, bool>();
            public LeopardStateMsg Cutter;
        }

        private sealed class EncounterBubbleState
        {
            public EncounterStateMsg Fog;
            public EncounterStateMsg Bonanza;
            public EncounterStateMsg Storm;
        }

        private sealed class PendingRequester
        {
            public uint BubbleId;
            public uint SessionId;
            public uint NetId;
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
        private readonly Dictionary<string, Queue<PendingRequester>> _mjolnirTargets = new Dictionary<string, Queue<PendingRequester>>(StringComparer.Ordinal);
        private readonly Dictionary<string, uint> _mjolnirLastSummoner = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly Dictionary<long, Queue<PendingRequester>> _postalTargets = new Dictionary<long, Queue<PendingRequester>>();
        private readonly Dictionary<string, PendingRequester> _petPurchaseTargets = new Dictionary<string, PendingRequester>(StringComparer.Ordinal);

        public uint PrimaryEconomyNetId => _primaryEconomyNetId;
        public void SetPrimaryEconomyLeader(uint netId)
        {
            if (_primaryEconomyNetId == netId) return;
            _primaryEconomyNetId = netId;
            InvalidateQuotes(_marketRevision);
            _compatEconomyRevision++;
        }
        private bool IsEconomyAuthoritySender(ModCompatSenderContext sender) =>
            sender != null && sender.IsBubbleLeader && (_primaryEconomyNetId == 0u || sender.NetId == _primaryEconomyNetId);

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
        {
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

        public bool TryGetPinnedCapabilities(out ModCapabilityEntry[] pinnedMods)
        {
            if (!_hasPinnedCaps)
            {
                pinnedMods = Array.Empty<ModCapabilityEntry>();
                return false;
            }
            pinnedMods = CloneCapabilities(_pinnedCaps);
            return true;
        }

        public ModCapabilityEntry[] GetPinnedCapabilities() => _hasPinnedCaps ? CloneCapabilities(_pinnedCaps) : Array.Empty<ModCapabilityEntry>();
        public ModCapabilityEntry[] GetPinnedCapabilitiesSnapshot() => GetPinnedCapabilities();

        public ModFeatures GetEffectiveModFeatures()
        {
            if (!_hasPinnedCaps) return ModFeatures.None;
            ModFeatures mask = ModFeatures.None;
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                ModCapabilityEntry entry = _pinnedCaps[i];
                if (entry != null)
                    mask |= ModCapabilityMap.ClampClientFlags(entry.Guid, entry.FeatureFlags);
            }
            return mask;
        }

        /// <summary>
        /// Evaluates a joining client's <see cref="HelloExtMsg.Capabilities"/> against
        /// <see cref="ServerConfig.RequiredModGuids"/> and <see cref="ServerConfig.PinFirstClientMods"/>.
        /// </summary>
        public ModRegistrationRecord[] GetPinnedModApisSnapshot()
        {
            lock (_modApiLock)
            {
                var copy = new ModRegistrationRecord[_pinnedModApis.Length];
                for (int i = 0; i < _pinnedModApis.Length; i++)
                    copy[i] = _pinnedModApis[i].Clone();
                return copy;
            }
        }

        public bool EvaluateClientModApis(
            Guid playerId,
            ModRegistrationRecord[] clientModApis,
            ServerConfig config,
            ServerPluginHost plugins,
            bool commitSessionPins,
            out RejectReason reason,
            out string detail,
            out NegotiatedModApiEntry[] effectiveModApis)
        {
            reason = RejectReason.None;
            detail = "";
            effectiveModApis = Array.Empty<NegotiatedModApiEntry>();

            ServerConfig cfg = config ?? _config;
            ModRegistrationRecord[] incoming = clientModApis ?? Array.Empty<ModRegistrationRecord>();
            if (incoming.Length > HelloExtMsg.MaxClientModApis)
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Too many registered mod APIs.";
                return false;
            }

            var incomingByGuid = new Dictionary<string, ModRegistrationRecord>(StringComparer.OrdinalIgnoreCase);
            var incomingById = new Dictionary<uint, ModRegistrationRecord>();
            var validatedList = new List<ModRegistrationRecord>(incoming.Length);

            for (int i = 0; i < incoming.Length; i++)
            {
                ModRegistrationRecord raw = incoming[i];
                if (raw == null)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Null mod API registration entry.";
                    return false;
                }
                string guid = ModIdHasher.NormalizeGuid(raw.ModGuid);
                if (!ModIdHasher.IsValidModGuid(guid, allowReservedCoopPrefix: false))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Invalid ModApi GUID: " + guid;
                    return false;
                }
                if (raw.SchemaVersion == 0)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Invalid schema version 0 for mod API: " + guid;
                    return false;
                }
                uint expectedId = ModIdHasher.ComputeModId(guid);
                if (raw.ModId != expectedId)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Mismatched ModId hash for mod API: " + guid;
                    return false;
                }
                if (expectedId == ModStateStore.SystemPeerDirectoryModId)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Reserved ModId hash collision for mod API: " + guid;
                    return false;
                }
                if (incomingByGuid.ContainsKey(guid))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Duplicate ModApi GUID in handshake: " + guid;
                    return false;
                }
                if (incomingById.TryGetValue(expectedId, out ModRegistrationRecord existingSameId))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = $"ModId CRC-32 collision between '{guid}' and '{existingSameId.ModGuid}'.";
                    return false;
                }

                var clean = new ModRegistrationRecord
                {
                    ModGuid = guid,
                    DisplayName = ModIdHasher.SanitizeToken(raw.DisplayName, ModIdHasher.MaxDisplayNameChars),
                    ModVersion = ModIdHasher.SanitizeToken(raw.ModVersion, ModIdHasher.MaxModVersionChars),
                    ModId = expectedId,
                    SchemaVersion = raw.SchemaVersion,
                    Requirement = raw.Requirement,
                    ConfigFingerprint = raw.ConfigFingerprint,
                    PrefabFingerprint = raw.PrefabFingerprint,
                    Flags = raw.Flags,
                };
                incomingByGuid[guid] = clean;
                incomingById[expectedId] = clean;
                validatedList.Add(clean);
            }

            lock (_modApiLock)
            {
                // 1. Check world-pinned ModApi entries first (WorldCritical, or SessionSymmetric when PinFirstClientMods is set)
                if (_hasPinnedModApis)
                {
                    var pinnedByGuid = new Dictionary<string, ModRegistrationRecord>(_pinnedModApis.Length, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _pinnedModApis.Length; i++)
                    {
                        ModRegistrationRecord p = _pinnedModApis[i];
                        if (p == null || string.IsNullOrEmpty(p.ModGuid)) continue;
                        pinnedByGuid[p.ModGuid] = p;
                        if (incomingById.TryGetValue(p.ModId, out ModRegistrationRecord collide) &&
                            !string.Equals(collide.ModGuid, p.ModGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = $"ModId hash collision with world mod '{p.ModGuid}' from '{collide.ModGuid}'.";
                            return false;
                        }

                        if (!incomingByGuid.TryGetValue(p.ModGuid, out ModRegistrationRecord c))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Missing required world mod", p);
                            return false;
                        }
                        if (!ModRecordMatches(p, c, out string diffReason))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = diffReason;
                            return false;
                        }
                    }

                    // Reject extra WorldCritical or SessionSymmetric mods once world pins have been established (including 0-mod vanilla baseline)
                    for (int i = 0; i < validatedList.Count; i++)
                    {
                        ModRegistrationRecord c = validatedList[i];
                        if (pinnedByGuid.ContainsKey(c.ModGuid)) continue;
                        if (c.Requirement == ModRequirementPolicy.WorldCritical ||
                            (cfg != null && cfg.PinFirstClientMods && c.Requirement == ModRequirementPolicy.SessionSymmetric))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Extra incompatible mod not enabled on server", c);
                            return false;
                        }
                    }
                }

                // 2. Check live active-session symmetric cohort when at least one other peer is already in session
                bool hasOtherOnlinePeers = _activeSessionPeers.Count > (_activeSessionPeers.Contains(playerId) ? 1 : 0);
                if (hasOtherOnlinePeers)
                {
                    foreach (var kv in _activeSessionSymmetricApis)
                    {
                        ModRegistrationRecord expected = kv.Value;
                        if (!incomingByGuid.TryGetValue(expected.ModGuid, out ModRegistrationRecord c))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Missing required session mod", expected);
                            return false;
                        }
                        if (!ModRecordMatches(expected, c, out string diffReason))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = diffReason;
                            return false;
                        }
                    }
                    for (int i = 0; i < validatedList.Count; i++)
                    {
                        ModRegistrationRecord c = validatedList[i];
                        if (_activeSessionSymmetricGuidById.TryGetValue(c.ModId, out string g) &&
                            !string.Equals(g, c.ModGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = $"ModId hash collision with active session mod '{g}'.";
                            return false;
                        }
                        if (c.Requirement == ModRequirementPolicy.SessionSymmetric &&
                            !_activeSessionSymmetricApis.ContainsKey(c.ModId))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Extra session-symmetric mod not active in session", c);
                            return false;
                        }
                    }
                }

                if (commitSessionPins)
                {
                    if (playerId != Guid.Empty)
                        _activeSessionPeers.Add(playerId);

                    if (!_hasPinnedModApis)
                    {
                        var toPin = new List<ModRegistrationRecord>();
                        for (int i = 0; i < validatedList.Count; i++)
                        {
                            ModRegistrationRecord c = validatedList[i];
                            if (c.Requirement == ModRequirementPolicy.WorldCritical ||
                                (cfg != null && cfg.PinFirstClientMods && c.Requirement == ModRequirementPolicy.SessionSymmetric))
                                toPin.Add(c.Clone());
                        }
                        _pinnedModApis = toPin.ToArray();
                        _hasPinnedModApis = true;
                        SavePinnedCapabilities();
                    }

                    if (!hasOtherOnlinePeers)
                    {
                        _activeSessionSymmetricApis.Clear();
                        _activeSessionSymmetricGuidById.Clear();
                        for (int i = 0; i < validatedList.Count; i++)
                        {
                            ModRegistrationRecord c = validatedList[i];
                            if (c.Requirement == ModRequirementPolicy.SessionSymmetric ||
                                c.Requirement == ModRequirementPolicy.WorldCritical)
                            {
                                _activeSessionSymmetricApis[c.ModId] = c.Clone();
                                _activeSessionSymmetricGuidById[c.ModId] = c.ModGuid;
                            }
                        }
                    }
                }
            }

            var negotiated = new NegotiatedModApiEntry[validatedList.Count];
            for (int i = 0; i < validatedList.Count; i++)
            {
                ModRegistrationRecord c = validatedList[i];
                uint nFlags = 0u;
                if (plugins != null && plugins.HasEndpoint(c.ModId, out ushort epSchema) && epSchema == c.SchemaVersion)
                    nFlags |= 1u;
                negotiated[i] = new NegotiatedModApiEntry
                {
                    ModId = c.ModId,
                    SchemaVersion = c.SchemaVersion,
                    Requirement = c.Requirement,
                    NegotiatedFlags = nFlags,
                };
            }
            effectiveModApis = negotiated;
            return true;
        }

        public void OnSessionPeerDisconnected(Guid playerId)
        {
            lock (_modApiLock)
            {
                if (playerId != Guid.Empty)
                    _activeSessionPeers.Remove(playerId);
                if (_activeSessionPeers.Count == 0)
                {
                    _activeSessionSymmetricApis.Clear();
                    _activeSessionSymmetricGuidById.Clear();
                }
            }
        }

        private static bool ModRecordMatches(ModRegistrationRecord expected, ModRegistrationRecord actual, out string reason)
        {
            if (expected.Requirement != actual.Requirement)
            {
                reason = $"Requirement policy mismatch for {FormatModName(expected)}: server expects {expected.Requirement}, client uses {actual.Requirement}.";
                return false;
            }
            if (expected.SchemaVersion != actual.SchemaVersion)
            {
                reason = $"Schema mismatch for {FormatModName(expected)}: server uses schema v{expected.SchemaVersion}, client uses schema v{actual.SchemaVersion}.";
                return false;
            }
            if (expected.ConfigFingerprint != actual.ConfigFingerprint)
            {
                reason = $"Simulation config mismatch for {FormatModName(expected)}. Match the host/server config and rejoin.";
                return false;
            }
            if (expected.PrefabFingerprint != actual.PrefabFingerprint)
            {
                reason = $"Prefab catalog mismatch for {FormatModName(expected)}. Verify matching mod versions.";
                return false;
            }
            reason = "";
            return true;
        }

        private static string FormatRequiredModProblem(string prefix, ModRegistrationRecord rec)
            => prefix + ": " + FormatModName(rec) + ".";

        private static string FormatModName(ModRegistrationRecord rec)
        {
            string label = !string.IsNullOrEmpty(rec.DisplayName) ? rec.DisplayName : rec.ModGuid;
            string ver = !string.IsNullOrEmpty(rec.ModVersion) ? (" v" + rec.ModVersion) : "";
            return $"{label} ({rec.ModGuid}{ver}, schema {rec.SchemaVersion})";
        }

        public bool EvaluateCapabilities(
            HelloExtMsg hello,
            ServerConfig config,
            out RejectReason reason,
            out string detail,
            out ModCapabilityEntry[] pinnedMods,
            bool commitPins = true)
        {
            ServerConfig cfg = config ?? _config;
            if (hello == null)
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Missing handshake capabilities.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (!NormalizeCapabilities(hello.Capabilities, out var clientMap, out var normalizedList, out string malformed))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = malformed;
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (cfg.RequiredModGuids != null && cfg.RequiredModGuids.Count > 0)
            {
                List<string> missingSpecs = null;
                List<string> mismatchSpecs = null;
                for (int i = 0; i < cfg.RequiredModGuids.Count; i++)
                {
                    string rawReq = cfg.RequiredModGuids[i];
                    if (string.IsNullOrWhiteSpace(rawReq)) continue;
                    ParseRequiredSpec(rawReq, out string reqGuid, out string reqVersion);
                    if (string.IsNullOrEmpty(reqGuid) || IsNonRequirableClientExcludedGuid(reqGuid)) continue;

                    if (!clientMap.TryGetValue(reqGuid, out ModCapabilityEntry clientEntry))
                    {
                        (missingSpecs ?? (missingSpecs = new List<string>())).Add(
                            reqVersion != null ? $"{reqGuid} ({reqVersion})" : reqGuid);
                        continue;
                    }

                    if (reqVersion != null &&
                        !string.Equals(clientEntry.Version ?? "", reqVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        (mismatchSpecs ?? (mismatchSpecs = new List<string>())).Add(
                            $"{reqGuid} (expected {reqVersion}, client has {clientEntry.Version})");
                    }
                }

                if ((missingSpecs != null && missingSpecs.Count > 0) || (mismatchSpecs != null && mismatchSpecs.Count > 0))
                {
                    var sb = new StringBuilder();
                    if (missingSpecs != null && missingSpecs.Count > 0)
                    {
                        sb.Append(missingSpecs.Count == 1 ? "Missing required mod: " : "Missing required mods: ")
                          .Append(string.Join(", ", missingSpecs))
                          .Append('.');
                    }
                    if (mismatchSpecs != null && mismatchSpecs.Count > 0)
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(mismatchSpecs.Count == 1 ? "Mod version mismatch for " : "Mod version mismatches: ")
                          .Append(string.Join(", ", mismatchSpecs))
                          .Append('.');
                    }
                    reason = RejectReason.ModVersionMismatch;
                    detail = sb.ToString();
                    pinnedMods = GetPinnedCapabilities();
                    return false;
                }
            }

            if (cfg.PinFirstClientMods)
            {
                if (!_hasPinnedCaps)
                {
                    if (commitPins)
                    {
                        _pinnedCaps = CloneCapabilities(normalizedList);
                        _hasPinnedCaps = true;
                        SavePinnedCapabilities();
                    }
                }
                else
                {
                    if (!MatchesPinnedCapabilities(clientMap, normalizedList, out string mismatchDetail))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = mismatchDetail;
                        pinnedMods = GetPinnedCapabilities();
                        return false;
                    }
                }
            }

            reason = RejectReason.None;
            detail = "";
            pinnedMods = GetPinnedCapabilities();
            return true;
        }

        private bool MatchesPinnedCapabilities(
            Dictionary<string, ModCapabilityEntry> clientMap,
            List<ModCapabilityEntry> clientList,
            out string detail)
        {
            var pinnedMap = new Dictionary<string, ModCapabilityEntry>(_pinnedCaps.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                ModCapabilityEntry p = _pinnedCaps[i];
                if (p == null || string.IsNullOrEmpty(p.Guid)) continue;
                pinnedMap[p.Guid] = p;

                if (!clientMap.TryGetValue(p.Guid, out ModCapabilityEntry c))
                {
                    detail = $"Missing pinned mod: {p.Guid} ({p.Version}).";
                    return false;
                }
                if (!string.Equals(p.Version ?? "", c.Version ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Pinned mod version mismatch for {p.Guid}: server requires {p.Version}, client has {c.Version}.";
                    return false;
                }
                if (p.FeatureFlags != c.FeatureFlags)
                {
                    detail = $"Pinned mod feature flags mismatch for {p.Guid}: expected 0x{p.FeatureFlags:X16}, client has 0x{c.FeatureFlags:X16}.";
                    return false;
                }
            }

            for (int i = 0; i < clientList.Count; i++)
            {
                ModCapabilityEntry c = clientList[i];
                if (pinnedMap.ContainsKey(c.Guid)) continue;
                if (c.FeatureFlags != 0UL || WorldCriticalGuids.Contains(c.Guid))
                {
                    detail = $"Extra incompatible mod not enabled on server: {c.Guid} ({c.Version}).";
                    return false;
                }
            }

            detail = "";
            return true;
        }

        /// <summary>
        /// Builds all persisted sidecar baseline messages for a joining or bubble-entering client,
        /// guaranteed to be emitted before SpawnGrant / BaselineEnd boundaries.
        /// </summary>
        public IReadOnlyList<ModCompatBaselineItem> BuildBaselineMessages(ModFeatures peerFeatures = ~ModFeatures.None, uint bubbleId = 0u)
        {
            var list = new List<ModCompatBaselineItem>();
            AppendGlobalBaselineMessages(list, peerFeatures);
            AppendBubbleScopedBaselineMessages(list, peerFeatures, bubbleId);
            return list;
        }

        public IReadOnlyList<ModCompatBaselineItem> BuildBubbleScopedMessages(ModFeatures peerFeatures = ~ModFeatures.None, uint bubbleId = 0u)
        {
            var list = new List<ModCompatBaselineItem>();
            AppendBubbleScopedBaselineMessages(list, peerFeatures, bubbleId);
            return list;
        }

        private void AppendGlobalBaselineMessages(List<ModCompatBaselineItem> list, ModFeatures peerFeatures)
        {
            if ((peerFeatures & ModFeatures.BoatColors) != 0 && _boatColors.Count > 0)
            {
                foreach (var kv in _boatColors)
                {
                    AddBaseline(list, new BoatColorStateMsg
                    {
                        Key = kv.Key,
                        R = kv.Value[0],
                        G = kv.Value[1],
                        B = kv.Value[2],
                        A = kv.Value[3],
                    });
                }
            }

            if ((peerFeatures & ModFeatures.SailCustomization) != 0)
            {
                foreach (var kv in _sailPaint)
                {
                    AddBaseline(list, new SailPaintMsg
                    {
                        BaselineEnd = false,
                        Key = kv.Key,
                        Paint = kv.Value,
                    });
                }
                AddBaseline(list, new SailPaintMsg { BaselineEnd = true });
            }

            if ((peerFeatures & ModFeatures.SailorsKeepsakes) != 0)
            {
                foreach (var rack in _keepsakeRacks.Values)
                {
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.RackAttach,
                        HolderInstanceId = rack.HolderId,
                        ItemInstanceId = rack.ItemId,
                        Slot = rack.Slot,
                        Flag = rack.Flag,
                    });
                }
                foreach (var kv in _keepsakeIncense)
                {
                    if (!kv.Value) continue;
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.IncenseToggle,
                        HolderInstanceId = kv.Key,
                        Flag = true,
                    });
                }
                for (int i = 0; i < _keepsakeTreasures.Count; i++)
                {
                    var tr = _keepsakeTreasures[i];
                    AddBaseline(list, new KeepsakeStateMsg
                    {
                        Kind = KeepsakeKind.TreasureTaken,
                        ItemInstanceId = tr.Prefab,
                        X = tr.X,
                        Y = tr.Y,
                        Z = tr.Z,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.HooksHangMore) != 0)
            {
                AddBaseline(list, new HookAttachmentMsg { Kind = HookAttachmentKind.ClearAll });
                foreach (var hook in _hooks.Values)
                {
                    AddBaseline(list, new HookAttachmentMsg
                    {
                        Kind = hook.Kind,
                        Attached = hook.Attached,
                        BoatIndex = hook.BoatIndex,
                        HookId = hook.HookId,
                        HookPrefab = hook.HookPrefab,
                        ItemId = hook.ItemId,
                        ItemPrefab = hook.ItemPrefab,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.SailDamage) != 0)
            {
                var entries = new SailDamageEntry[_sailDamage.Count];
                int idx = 0;
                foreach (var kv in _sailDamage)
                {
                    entries[idx++] = new SailDamageEntry
                    {
                        Key = kv.Key,
                        Values = (float[])kv.Value.Clone(),
                    };
                }
                AddBaseline(list, new SailDamageMsg { ReplaceAll = true, Entries = entries });
            }

            if ((peerFeatures & ModFeatures.PlayerHome) != 0 && (_hasPlayerHomeBaseline || _playerHomes.Count > 0))
            {
                var ids = new string[Math.Min(_playerHomes.Count, PlayerHomeStateMsg.MaxIds)];
                int idx = 0;
                foreach (string id in _playerHomes)
                {
                    if (idx >= ids.Length) break;
                    ids[idx++] = id;
                }
                AddBaseline(list, new PlayerHomeStateMsg { ReplaceAll = true, OwnedIds = ids });
            }

            if ((peerFeatures & ModFeatures.TentandPlank) != 0 && !string.IsNullOrEmpty(_tarpPayload))
                AddBaseline(list, new TarpStateMsg { Payload = _tarpPayload });

            if ((peerFeatures & ModFeatures.BetterPorts) != 0)
                AddBaseline(list, new BetterPortsDockMsg { Closed = _betterPortsClosed });

            if ((peerFeatures & ModFeatures.AlarmClock) != 0)
            {
                foreach (var clock in _alarmClocks.Values)
                {
                    AddBaseline(list, new AlarmClockStateMsg
                    {
                        Action = AlarmClockAction.Setting,
                        InstanceId = clock.InstanceId,
                        PrefabIndex = clock.PrefabIndex,
                        Minute = clock.Minute,
                        Enabled = clock.Enabled,
                        NextDue = clock.NextDue,
                        Cycle = clock.Cycle,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.Climate) != 0 && _climateState != null)
                AddBaseline(list, CloneClimate(_climateState));

            if ((peerFeatures & ModFeatures.EconomicEvents) != 0 && _economicEventsRevision > 0)
            {
                var evArr = new EconomicEventEntry[_economicEvents.Count];
                int idx = 0;
                foreach (var e in _economicEvents.Values) evArr[idx++] = e;
                AddBaseline(list, new EconomicEventsStateMsg
                {
                    Revision = _economicEventsRevision,
                    BaseRevision = 0u,
                    Full = true,
                    Entries = evArr,
                });
            }

            if ((peerFeatures & ModFeatures.EconomyOverhaul) != 0)
            {
                if (_hasFinancedCargo)
                {
                    AddBaseline(list, new FinancedCargoMsg
                    {
                        Enabled = _financedEnabled,
                        InstanceIds = (int[])_financedInstanceIds.Clone(),
                    });
                }
                if (_officeData != null && _officeData.Length > 0)
                    AddBaseline(list, new OfficeStateMsg { Data = (byte[])_officeData.Clone() });
            }

            if ((peerFeatures & ModFeatures.FurstMate) != 0 &&
                _petDogPurchaseWorldData != null && _petDogPurchaseWorldData.Length > 0)
            {
                AddBaseline(list, new PetStateMsg { Data = (byte[])_petDogPurchaseWorldData.Clone() });
            }

            ModFeatures marketFeatures = ModFeatures.SharedMarkets | ModFeatures.BetterTradeBook | ModFeatures.VirtualCrewTrade;
            if (_hasMarket && (_marketVanillaStock || (peerFeatures & marketFeatures) != 0))
                AddBaseline(list, BuildMarketSnapshotMsg(0u));

            if ((peerFeatures & ModFeatures.CustomPaintings) != 0 && _paintings.Count > 0)
            {
                foreach (var p in _paintings.Values)
                    AddBaseline(list, ClonePaintingState(p));
            }
        }

        private static bool TryGetBubbleOrFallback<T>(Dictionary<uint, T> map, uint bubbleId, out T value)
        {
            if (bubbleId != 0u && map.TryGetValue(bubbleId, out value))
                return true;
            return map.TryGetValue(0u, out value);
        }

        private void AppendBubbleScopedBaselineMessages(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, uint bubbleId)
        {
            if ((peerFeatures & ModFeatures.Clothesline) != 0 &&
                TryGetBubbleOrFallback(_clotheslineByBubble, bubbleId, out ClotheslineStateMsg clothesline) &&
                clothesline != null && clothesline.Lines != null && clothesline.Lines.Length > 0)
            {
                AddBaseline(list, CloneClothesline(clothesline));
            }

            if ((peerFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) != 0)
            {
                foreach (var mug in _soupMugs.Values)
                {
                    AddBaseline(list, new SoupMugStateMsg
                    {
                        InstanceId = mug.InstanceId,
                        FoodPerUnit = mug.FoodPerUnit,
                        VitPerUnit = mug.VitPerUnit,
                        ProtPerUnit = mug.ProtPerUnit,
                        Heat = mug.Heat,
                        Spoil = mug.Spoil,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.Leopard) != 0 &&
                TryGetBubbleOrFallback(_leopardByBubble, bubbleId, out LeopardBubbleState leopard) &&
                HasLeopardState(leopard))
            {
                AddBaseline(list, BuildLeopardSnapshot(leopard));
            }

            if ((peerFeatures & ModFeatures.RandomEncounters) != 0)
            {
                AddBaseline(list, new EncounterStateMsg { Kind = EncounterSyncKind.ClearAll });
                if (HasEncountersForBubble(bubbleId))
                {
                    if (TryGetBubbleOrFallback(_encountersByBubble, bubbleId, out EncounterBubbleState enc))
                    {
                        if (enc.Fog != null) AddBaseline(list, CloneEncounter(enc.Fog));
                        if (enc.Bonanza != null) AddBaseline(list, CloneEncounter(enc.Bonanza));
                        if (enc.Storm != null) AddBaseline(list, CloneEncounter(enc.Storm));
                    }
                    for (int i = 0; i < _encounterSpawns.Count; i++)
                    {
                        var s = _encounterSpawns[i];
                        if (bubbleId == 0u || s.BubbleId == 0u || s.BubbleId == bubbleId)
                            AddBaseline(list, CloneEncounter(s.Msg));
                    }
                }
            }

            if ((peerFeatures & ModFeatures.SeaLife) != 0 && _seaLife.Count > 0)
            {
                foreach (var entry in _seaLife.Values)
                {
                    if (entry.OwnerNetId == 0u || entry.BubbleId == 0u)
                        continue;
                    if (bubbleId != 0u && entry.BubbleId != bubbleId)
                        continue;
                    AddBaseline(list, new SeaLifeMsg
                    {
                        Action = SeaLifeAction.Spawn,
                        Tick = entry.Tick,
                        Prefab = entry.Prefab,
                        Scale = entry.Scale,
                        Male = entry.Male,
                        Spawn = entry.Pose,
                    });
                }
            }

            if ((peerFeatures & ModFeatures.BetterNpcBoats) != 0 && _fishingBoats != null && _fishingBoats.Boats.Length > 0 &&
                (bubbleId == 0u || _fishingBoatsBubbleId == 0u || _fishingBoatsBubbleId == bubbleId))
                AddBaseline(list, CloneFishingBoats(_fishingBoats));

            if ((peerFeatures & ModFeatures.FurstMate) != 0 &&
                TryGetBubbleOrFallback(_petWorldByBubble, bubbleId, out byte[] petWorldData) &&
                petWorldData != null && petWorldData.Length > 0)
            {
                AddBaseline(list, new PetStateMsg { Data = (byte[])petWorldData.Clone() });
            }

            if ((peerFeatures & ModFeatures.SailwindRadio) != 0 &&
                TryGetBubbleOrFallback(_radioByBubble, bubbleId, out RadioStateMsg radioState) &&
                radioState != null)
            {
                AddBaseline(list, CloneRadioState(radioState));
            }
        }

        /// <summary>
        /// Sends all relevant persisted mod sidecars to the specified session before SpawnGrant / CatchUpBarrier.
        /// </summary>
        public int SendBaselineSidecars(
            IWorldServerTransport transport,
            uint sessionId,
            ModFeatures peerFeatures = ~ModFeatures.None,
            uint bubbleId = 0u)
        {
            if (transport == null || sessionId == 0u) return 0;
            return SendItems(transport, sessionId, BuildBaselineMessages(peerFeatures, bubbleId));
        }

        /// <summary>
        /// Sends only bubble-scoped sidecars on bubble transitions without re-sending global state.
        /// </summary>
        public int SendBubbleScopedSidecars(
            IWorldServerTransport transport,
            uint sessionId,
            ModFeatures peerFeatures = ~ModFeatures.None,
            uint bubbleId = 0u)
        {
            if (transport == null || sessionId == 0u) return 0;
            return SendItems(transport, sessionId, BuildBubbleScopedMessages(peerFeatures, bubbleId));
        }

        private static int SendItems(IWorldServerTransport transport, uint sessionId, IReadOnlyList<ModCompatBaselineItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                ModCompatBaselineItem item = items[i];
                if (item?.Message == null) continue;
                transport.SendToPeer(sessionId, item.Channel, item.Delivery, item.Message);
            }
            return items.Count;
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
        {
            if (!IsHandledMsgType(type) || rawPayload.Array == null || sender == null || !sender.IsPlaying)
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
            if (msg == null) return false;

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
                case PlayerHomeStateMsg home:
                    return HandlePlayerHome(home, sender, transport, activePeers);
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
                case OfficeStateMsg office:
                    return HandleOfficeState(office, sender, transport, activePeers);
                case MarketQuotesMsg quotes:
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
                    return false;
            }
        }

        public void RecordPostalBoardRequester(uint bubbleId, uint requestId, uint sessionId, uint netId)
        {
            if (bubbleId == 0u || sessionId == 0u || netId == 0u) return;
            if (_postalTargets.Count >= 128) _postalTargets.Clear();
            long key = ((long)bubbleId << 32) | requestId;
            if (!_postalTargets.TryGetValue(key, out Queue<PendingRequester> q))
            {
                q = new Queue<PendingRequester>();
                _postalTargets[key] = q;
            }
            if (q.Count < 8)
                q.Enqueue(new PendingRequester { BubbleId = bubbleId, SessionId = sessionId, NetId = netId });
        }

        public void RecordPetPurchaseRequester(uint bubbleId, Guid purchase, uint sessionId, uint netId)
        {
            if (bubbleId == 0u || purchase == Guid.Empty || sessionId == 0u || netId == 0u) return;
            if (_petPurchaseTargets.Count >= 128) _petPurchaseTargets.Clear();
            _petPurchaseTargets[$"{bubbleId}:{purchase:N}"] = new PendingRequester
            {
                BubbleId = bubbleId,
                SessionId = sessionId,
                NetId = netId,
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
                if (_leopardByBubble.TryGetValue(oldBubbleId, out LeopardBubbleState l) &&
                    !_leopardByBubble.ContainsKey(newBubbleId))
                {
                    _leopardByBubble[newBubbleId] = CloneLeopardState(l);
                }
                if (_petWorldByBubble.TryGetValue(oldBubbleId, out byte[] pet) &&
                    !_petWorldByBubble.ContainsKey(newBubbleId))
                {
                    _petWorldByBubble[newBubbleId] = (byte[])pet.Clone();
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
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId = null)
        {
            PruneBubbleScopedMap(_clotheslineByBubble, _latestClotheslineBubbleId, activeBubbleIds);
            PruneBubbleScopedMap(_leopardByBubble, _latestLeopardBubbleId, activeBubbleIds);
            PruneBubbleScopedMap(_petWorldByBubble, _latestPetBubbleId, activeBubbleIds);
            PruneBubbleScopedMap(_radioByBubble, _latestRadioBubbleId, activeBubbleIds);
            if (activeBubbleIds != null)
            {
                PruneSimpleBubbleMap(_encountersByBubble, activeBubbleIds);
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
                foreach (var kv in _seaLife)
                {
                    SeaLifeStoredEntry entry = kv.Value;
                    if (activeBubbleByLeader != null)
                    {
                        if (entry.OwnerNetId != 0u && activeBubbleByLeader.TryGetValue(entry.OwnerNetId, out uint newBubbleId))
                        {
                            if (entry.BubbleId != newBubbleId)
                            {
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
                if (_fishingBoatsBubbleId != 0u && !activeBubbleIds.Contains(_fishingBoatsBubbleId))
                {
                    _fishingBoats = null;
                    _fishingBoatsBubbleId = 0u;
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
            if (string.IsNullOrEmpty(sidecarKey) || _db == null)
            {
                payload = null;
                return false;
            }
            return _db.Sidecars.TryGetValue(sidecarKey, out payload);
        }

        public bool SetCustomSidecar(string sidecarKey, byte[] payload)
        {
            if (string.IsNullOrEmpty(sidecarKey) || _db == null) return false;
            if (payload == null)
            {
                _db.Sidecars.Remove(sidecarKey);
                return true;
            }
            _db.Sidecars[sidecarKey] = (byte[])payload.Clone();
            return true;
        }

        // Individual message handlers & validation

        private bool HandleBoatColor(BoatColorStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.BoatColors) == 0 ||
                string.IsNullOrEmpty(msg.Key) || msg.Key.Length > MaxStringChars ||
                !IsFinite(msg.R) || !IsFinite(msg.G) || !IsFinite(msg.B) || !IsFinite(msg.A))
                return false;
            if (!_boatColors.ContainsKey(msg.Key) && _boatColors.Count >= MaxEntriesPerMap)
                return false;

            _boatColors[msg.Key] = new[] { msg.R, msg.G, msg.B, msg.A };
            SaveBoatColors();
            Broadcast(transport, peers, sender.NetId, ModFeatures.BoatColors, msg);
            return true;
        }

        private bool HandleSailPaint(SailPaintMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailCustomization) == 0 || msg.BaselineEnd)
                return false;
            if (string.IsNullOrEmpty(msg.Key) || msg.Key.Length > SailPaintMsg.MaxKeyLength ||
                msg.Paint == null || msg.Paint.Length > SailPaintMsg.MaxPaintLength)
                return false;
            if (!_sailPaint.ContainsKey(msg.Key) && _sailPaint.Count >= MaxEntriesPerMap)
                return false;

            _sailPaint[msg.Key] = msg.Paint;
            SaveSailPaint();
            Broadcast(transport, peers, sender.NetId, ModFeatures.SailCustomization, msg);
            return true;
        }

        private bool HandleKeepsake(KeepsakeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailorsKeepsakes) == 0) return false;
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z)) return false;

            switch (msg.Kind)
            {
                case KeepsakeKind.MjolnirStorm:
                {
                    string key = MjolnirKey(sender.BubbleId, msg.X, msg.Y, msg.Z);
                    if (!sender.IsBubbleLeader)
                    {
                        if (msg.Flag || msg.HolderInstanceId != 0)
                            return false;
                        if (!_mjolnirTargets.TryGetValue(key, out Queue<PendingRequester> q))
                        {
                            if (_mjolnirTargets.Count >= 64) _mjolnirTargets.Clear();
                            q = new Queue<PendingRequester>();
                            _mjolnirTargets[key] = q;
                        }
                        if (q.Count < 8)
                            q.Enqueue(new PendingRequester { BubbleId = sender.BubbleId, SessionId = sender.SessionId, NetId = sender.NetId });
                        ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                        return true;
                    }

                    if (msg.HolderInstanceId == 1)
                    {
                        PendingRequester target = DequeueMjolnirTarget(key, sender.BubbleId);
                        if (target != null)
                        {
                            ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, target.NetId, ModFeatures.SailorsKeepsakes);
                            if (targetPeer != null)
                            {
                                if (msg.Flag) _mjolnirLastSummoner[key] = targetPeer.NetId;
                                transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                            }
                        }
                        return true;
                    }

                    if (msg.HolderInstanceId == 0 && msg.Flag)
                    {
                        uint excludeSummoner = 0u;
                        if (_mjolnirLastSummoner.TryGetValue(key, out uint lastId))
                        {
                            excludeSummoner = lastId;
                            _mjolnirLastSummoner.Remove(key);
                        }
                        BroadcastInBubbleExcluding(transport, peers, sender, excludeSummoner, ModFeatures.SailorsKeepsakes, msg);
                        return true;
                    }
                    return false;
                }

                case KeepsakeKind.RackAttach:
                {
                    if (msg.HolderInstanceId == 0 || msg.ItemInstanceId == 0) return false;
                    long key = RackKey(msg.HolderInstanceId, msg.Slot);
                    if (!_keepsakeRacks.ContainsKey(key) && _keepsakeRacks.Count >= MaxEntriesPerMap) return false;
                    _keepsakeRacks[key] = new KeepsakeRackEntry
                    {
                        HolderId = msg.HolderInstanceId,
                        Slot = msg.Slot,
                        ItemId = msg.ItemInstanceId,
                        Flag = msg.Flag,
                    };
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.RackDetach:
                {
                    if (msg.HolderInstanceId == 0) return false;
                    long key = RackKey(msg.HolderInstanceId, msg.Slot);
                    _keepsakeRacks.Remove(key);
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.IncenseToggle:
                {
                    if (msg.HolderInstanceId == 0) return false;
                    if (!msg.Flag) _keepsakeIncense.Remove(msg.HolderInstanceId);
                    else
                    {
                        if (!_keepsakeIncense.ContainsKey(msg.HolderInstanceId) && _keepsakeIncense.Count >= MaxEntriesPerMap) return false;
                        _keepsakeIncense[msg.HolderInstanceId] = true;
                    }
                    SaveKeepsakes();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                case KeepsakeKind.TreasureTaken:
                {
                    string tKey = $"{msg.ItemInstanceId}:{Math.Round(msg.X, 1)}:{Math.Round(msg.Y, 1)}:{Math.Round(msg.Z, 1)}";
                    if (_keepsakeTreasureKeys.Add(tKey) && _keepsakeTreasures.Count < MaxEntriesPerMap)
                    {
                        _keepsakeTreasures.Add(new KeepsakeTreasureEntry { Prefab = msg.ItemInstanceId, X = msg.X, Y = msg.Y, Z = msg.Z });
                        SaveKeepsakes();
                    }
                    Broadcast(transport, peers, sender.NetId, ModFeatures.SailorsKeepsakes, msg);
                    return true;
                }

                default:
                    return false;
            }
        }

        private uint AllocateSeaLifeServerId()
        {
            while (_nextSeaLifeServerId == 0u || _seaLife.ContainsKey(_nextSeaLifeServerId))
            {
                _nextSeaLifeServerId++;
                if (_nextSeaLifeServerId == 0u) _nextSeaLifeServerId = 1u;
            }
            uint id = _nextSeaLifeServerId++;
            if (_nextSeaLifeServerId == 0u) _nextSeaLifeServerId = 1u;
            return id;
        }

        private void DropSeaLifeSourceMappingsForOwner(uint ownerNetId)
        {
            if (_seaLifeIdBySource.Count == 0) return;
            var stale = new List<SeaLifeSourceKey>();
            foreach (var key in _seaLifeIdBySource.Keys)
                if (key.OwnerNetId == ownerNetId)
                    stale.Add(key);
            for (int i = 0; i < stale.Count; i++)
                _seaLifeIdBySource.Remove(stale[i]);
        }

        private static void EmitSeaLifeDespawnForBubble(
            uint serverId,
            uint bubbleId,
            uint excludeOwnerNetId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers,
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId)
        {
            if (serverId == 0u || bubbleId == 0u || transport == null || activePeers == null)
                return;
            var despawn = new SeaLifeMsg { Action = SeaLifeAction.Despawn, DespawnId = serverId };
            byte channel = PeerExt.ChannelFor(despawn.Type);
            for (int i = 0; i < activePeers.Count; i++)
            {
                ModCompatSenderContext p = activePeers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == excludeOwnerNetId)
                    continue;
                if ((p.ModFeatures & ModFeatures.SeaLife) == 0)
                    continue;
                bool inBubble = p.BubbleId == bubbleId;
                bool departedBubble = !inBubble && prevBubbleByNetId != null &&
                    prevBubbleByNetId.TryGetValue(p.NetId, out uint prevB) && prevB == bubbleId;
                if (inBubble || departedBubble)
                    transport.SendToPeer(p.SessionId, channel, DeliveryMethod.ReliableOrdered, despawn);
            }
        }

        private static void EmitSeaLifeSpawnForMigratedEntry(
            SeaLifeStoredEntry entry,
            uint oldBubbleId,
            uint newBubbleId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers,
            IReadOnlyDictionary<uint, uint> prevBubbleByNetId)
        {
            if (entry == null || newBubbleId == 0u || transport == null || activePeers == null)
                return;
            var spawn = new SeaLifeMsg
            {
                Action = SeaLifeAction.Spawn,
                Tick = entry.Tick,
                Prefab = entry.Prefab,
                Scale = entry.Scale,
                Male = entry.Male,
                Spawn = entry.Pose,
            };
            byte channel = PeerExt.ChannelFor(spawn.Type);
            for (int i = 0; i < activePeers.Count; i++)
            {
                ModCompatSenderContext p = activePeers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u || p.NetId == entry.OwnerNetId)
                    continue;
                if (p.BubbleId != newBubbleId || (p.ModFeatures & ModFeatures.SeaLife) == 0)
                    continue;
                bool wasInOldBubble = oldBubbleId != 0u && prevBubbleByNetId != null &&
                    prevBubbleByNetId.TryGetValue(p.NetId, out uint prevB) && prevB == oldBubbleId;
                if (!wasInOldBubble)
                    transport.SendToPeer(p.SessionId, channel, DeliveryMethod.ReliableOrdered, spawn);
            }
        }

        private bool RemoveSeaLifeEntry(uint serverId)
        {
            if (!_seaLife.TryGetValue(serverId, out SeaLifeStoredEntry entry))
                return false;
            _seaLife.Remove(serverId);
            var key = new SeaLifeSourceKey(entry.OwnerNetId, entry.RawId);
            if (entry != null && entry.OwnerNetId != 0u && entry.RawId != 0u &&
                _seaLifeIdBySource.TryGetValue(key, out uint mapped) &&
                mapped == serverId)
            {
                _seaLifeIdBySource.Remove(key);
            }
            return true;
        }

        private bool HandleSeaLife(SeaLifeMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.SeaLife) == 0)
                return false;

            switch (msg.Action)
            {
                case SeaLifeAction.Spawn:
                {
                    if (msg.Spawn.Id == 0u || string.IsNullOrEmpty(msg.Prefab) || msg.Prefab.Length > 64 ||
                        !IsFinite(msg.Scale) || !IsSeaLifePoseValid(msg.Spawn))
                        return false;
                    var sourceKey = new SeaLifeSourceKey(sender.NetId, msg.Spawn.Id);
                    if (!_seaLifeIdBySource.TryGetValue(sourceKey, out uint serverId) || serverId == 0u)
                    {
                        if (_seaLife.Count >= MaxActiveEntities)
                            return false;
                        serverId = AllocateSeaLifeServerId();
                        _seaLifeIdBySource[sourceKey] = serverId;
                    }

                    SeaLifePose remappedPose = msg.Spawn;
                    remappedPose.Id = serverId;
                    _seaLife[serverId] = new SeaLifeStoredEntry
                    {
                        OwnerNetId = sender.NetId,
                        RawId = msg.Spawn.Id,
                        BubbleId = sender.BubbleId,
                        Tick = msg.Tick,
                        Prefab = msg.Prefab,
                        Scale = msg.Scale,
                        Male = msg.Male,
                        Pose = remappedPose,
                    };
                    SaveSeaLife();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                    {
                        Action = SeaLifeAction.Spawn,
                        Tick = msg.Tick,
                        Prefab = msg.Prefab,
                        Scale = msg.Scale,
                        Male = msg.Male,
                        Spawn = remappedPose,
                    });
                    return true;
                }

                case SeaLifeAction.Poses:
                {
                    if (msg.Poses == null || msg.Poses.Length > SeaLifeMsg.PosesPerPacket) return false;
                    var remappedPoses = new List<SeaLifePose>(msg.Poses.Length);
                    for (int i = 0; i < msg.Poses.Length; i++)
                    {
                        SeaLifePose p = msg.Poses[i];
                        if (!IsSeaLifePoseValid(p)) return false;
                        if (_seaLifeIdBySource.TryGetValue(new SeaLifeSourceKey(sender.NetId, p.Id), out uint serverId) &&
                            _seaLife.TryGetValue(serverId, out SeaLifeStoredEntry existing))
                        {
                            p.Id = serverId;
                            existing.Tick = msg.Tick;
                            existing.BubbleId = sender.BubbleId;
                            existing.Pose = p;
                            remappedPoses.Add(p);
                        }
                    }
                    if (remappedPoses.Count > 0)
                    {
                        BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                        {
                            Action = SeaLifeAction.Poses,
                            Tick = msg.Tick,
                            Poses = remappedPoses.ToArray(),
                        }, DeliveryMethod.Unreliable);
                    }
                    return true;
                }

                case SeaLifeAction.Despawn:
                {
                    if (msg.DespawnId == 0u) return false;
                    var sourceKey = new SeaLifeSourceKey(sender.NetId, msg.DespawnId);
                    if (_seaLifeIdBySource.TryGetValue(sourceKey, out uint serverId))
                    {
                        _seaLifeIdBySource.Remove(sourceKey);
                        if (RemoveSeaLifeEntry(serverId))
                            SaveSeaLife();
                        BroadcastInBubble(transport, peers, sender, ModFeatures.SeaLife, new SeaLifeMsg
                        {
                            Action = SeaLifeAction.Despawn,
                            DespawnId = serverId,
                        });
                    }
                    return true;
                }

                default:
                    return false;
            }
        }

        private bool HandleHookAttachment(HookAttachmentMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.HooksHangMore) == 0) return false;

            if (msg.Kind == HookAttachmentKind.ClearAll)
            {
                if (!sender.IsBubbleLeader) return false;
                _hooks.Clear();
                SaveHooks();
                Broadcast(transport, peers, sender.NetId, ModFeatures.HooksHangMore, msg);
                return true;
            }

            if (msg.Kind != HookAttachmentKind.Item && msg.Kind != HookAttachmentKind.Anchor) return false;
            if (msg.HookId == 0) return false;
            if (msg.Kind == HookAttachmentKind.Item && msg.ItemId == 0) return false;

            string key = $"{(byte)msg.Kind}:{msg.BoatIndex}:{msg.HookId}:{msg.ItemId}";
            if (!msg.Attached)
            {
                _hooks.Remove(key);
            }
            else
            {
                if (!_hooks.ContainsKey(key) && _hooks.Count >= MaxEntriesPerMap) return false;
                _hooks[key] = new HookAttachmentMsg
                {
                    Kind = msg.Kind,
                    Attached = true,
                    BoatIndex = msg.BoatIndex,
                    HookId = msg.HookId,
                    HookPrefab = msg.HookPrefab,
                    ItemId = msg.ItemId,
                    ItemPrefab = msg.ItemPrefab,
                };
            }
            SaveHooks();
            Broadcast(transport, peers, sender.NetId, ModFeatures.HooksHangMore, msg);
            return true;
        }

        private bool HandleBetterPortsDock(BetterPortsDockMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.BetterPorts) == 0) return false;

            bool changedSet = msg.Closed ? _betterPortsActors.Add(sender.NetId) : _betterPortsActors.Remove(sender.NetId);
            bool closed = _betterPortsActors.Count > 0;
            if (changedSet || closed != _betterPortsClosed)
            {
                _betterPortsClosed = closed;
                SaveBetterPorts();
            }
            Broadcast(transport, peers, 0u, ModFeatures.BetterPorts, new BetterPortsDockMsg { Closed = closed });
            return true;
        }

        private bool HandleSailDamage(SailDamageMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.SailDamage) == 0 || msg.Entries == null)
                return false;
            if (msg.Entries.Length > MaxEntriesPerMap)
                return false;

            var entryKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < msg.Entries.Length; i++)
            {
                SailDamageEntry e = msg.Entries[i];
                if (e == null || string.IsNullOrEmpty(e.Key) || e.Key.Length > MaxStringChars ||
                    e.Values == null || e.Values.Length != SailDamageEntry.ValueCount)
                    return false;
                for (int j = 0; j < SailDamageEntry.ValueCount; j++)
                    if (!IsFinite(e.Values[j]) || e.Values[j] < 0f || e.Values[j] > 1f)
                        return false;
                entryKeys.Add(e.Key);
            }

            if (!sender.IsBubbleLeader)
            {
                if (msg.ReplaceAll || msg.RepairAck) return false;
                if (_sailRepairTargets.Count >= 128) _sailRepairTargets.Dequeue();
                _sailRepairTargets.Enqueue(new SailRepairTarget
                {
                    BubbleId = sender.BubbleId,
                    SessionId = sender.SessionId,
                    NetId = sender.NetId,
                    Keys = entryKeys,
                });
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            if (msg.RepairAck)
            {
                SailRepairTarget target = DequeueSailRepairTarget(sender.BubbleId, entryKeys);
                if (target != null)
                {
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, target.NetId, ModFeatures.SailDamage);
                    if (targetPeer != null)
                    {
                        _lastSailRepairAckNetByBubble[sender.BubbleId] = targetPeer.NetId;
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                    }
                }
                return true;
            }

            if (msg.ReplaceAll)
                _sailDamage.Clear();

            for (int i = 0; i < msg.Entries.Length; i++)
            {
                SailDamageEntry e = msg.Entries[i];
                if (!_sailDamage.ContainsKey(e.Key) && _sailDamage.Count >= MaxEntriesPerMap) break;
                _sailDamage[e.Key] = (float[])e.Values.Clone();
            }
            SaveSailDamage();
            uint extraExcept = 0u;
            if (!msg.ReplaceAll && _lastSailRepairAckNetByBubble.TryGetValue(sender.BubbleId, out uint ackNet))
            {
                extraExcept = ackNet;
                _lastSailRepairAckNetByBubble.Remove(sender.BubbleId);
            }
            BroadcastExcluding(transport, peers, sender.NetId, extraExcept, ModFeatures.SailDamage, msg);
            return true;
        }

        private bool HandlePlayerHome(PlayerHomeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.PlayerHome) == 0 || msg.OwnedIds == null || msg.OwnedIds.Length > PlayerHomeStateMsg.MaxIds)
                return false;
            if (msg.ReplaceAll && !sender.IsBubbleLeader)
                return false;

            if (msg.ReplaceAll)
            {
                if (_hasPlayerHomeBaseline && _playerHomes.Count > 0) return false;
                _playerHomes.Clear();
                _hasPlayerHomeBaseline = true;
            }

            var added = new List<string>(msg.OwnedIds.Length);
            for (int i = 0; i < msg.OwnedIds.Length; i++)
            {
                string id = msg.OwnedIds[i];
                if (string.IsNullOrWhiteSpace(id) || id.Length > 128) continue;
                if (_playerHomes.Count < PlayerHomeStateMsg.MaxIds && _playerHomes.Add(id))
                    added.Add(id);
            }

            if (msg.ReplaceAll || added.Count > 0)
            {
                _hasPlayerHomeBaseline = true;
                SavePlayerHomes();
            }

            if (msg.ReplaceAll)
                Broadcast(transport, peers, sender.NetId, ModFeatures.PlayerHome, msg);
            else if (added.Count > 0)
                Broadcast(transport, peers, sender.NetId, ModFeatures.PlayerHome, new PlayerHomeStateMsg
                {
                    ReplaceAll = false,
                    OwnedIds = added.ToArray(),
                });
            return true;
        }

        private bool HandleTarp(TarpStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.TentandPlank) == 0 || msg.Payload == null)
                return false;
            if (!TarpStateMsg.Fits(msg.Payload))
                return false;

            _tarpPayload = msg.Payload;
            SaveTarps();
            Broadcast(transport, peers, sender.NetId, ModFeatures.TentandPlank, msg);
            return true;
        }

        private bool HandleAlarmClock(AlarmClockStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.AlarmClock) == 0 || msg.InstanceId <= 0 ||
                msg.Minute < 0 || msg.Minute >= 1440 || !IsFinite(msg.NextDue))
                return false;

            if (!sender.IsBubbleLeader)
            {
                if (msg.Action != AlarmClockAction.Setting &&
                    msg.Action != AlarmClockAction.Dismiss &&
                    msg.Action != AlarmClockAction.Wake)
                    return false;
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            switch (msg.Action)
            {
                case AlarmClockAction.Setting:
                    if (!_alarmClocks.ContainsKey(msg.InstanceId) && _alarmClocks.Count >= MaxEntriesPerMap) return false;
                    _alarmClocks[msg.InstanceId] = new AlarmClockStateMsg
                    {
                        Action = AlarmClockAction.Setting,
                        InstanceId = msg.InstanceId,
                        PrefabIndex = msg.PrefabIndex,
                        Minute = msg.Minute,
                        Enabled = msg.Enabled,
                        NextDue = msg.NextDue,
                        Cycle = msg.Cycle,
                    };
                    SaveAlarmClocks();
                    Broadcast(transport, peers, sender.NetId, ModFeatures.AlarmClock, msg);
                    return true;

                case AlarmClockAction.Dismiss:
                    if (_alarmClocks.TryGetValue(msg.InstanceId, out AlarmClockStateMsg existing))
                    {
                        existing.Enabled = false;
                        SaveAlarmClocks();
                    }
                    Broadcast(transport, peers, sender.NetId, ModFeatures.AlarmClock, msg);
                    return true;

                case AlarmClockAction.Wake:
                    BroadcastInBubble(transport, peers, sender, ModFeatures.AlarmClock, msg);
                    return true;

                default:
                    return false;
            }
        }

        private bool HandleClothesline(ClotheslineStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.Clothesline) == 0 || msg.Lines == null)
                return false;
            if (msg.Lines.Length > 2048) return false;
            int totalItems = 0;
            for (int i = 0; i < msg.Lines.Length; i++)
            {
                var line = msg.Lines[i];
                if (line?.Items == null) return false;
                totalItems += line.Items.Length;
                if (totalItems > 4096) return false;
                for (int j = 0; j < line.Items.Length; j++)
                    if (!IsFinite(line.Items[j].Along)) return false;
            }

            uint bubbleKey = sender.BubbleId;
            _clotheslineByBubble.Remove(0u);
            _clotheslineByBubble[bubbleKey] = CloneClothesline(msg);
            _latestClotheslineBubbleId = bubbleKey;
            SaveClothesline();
            BroadcastInBubble(transport, peers, sender, ModFeatures.Clothesline, msg);
            return true;
        }

        private bool HandleSoupMug(SoupMugStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) == 0 || msg.InstanceId == 0)
                return false;
            if (!IsFinite(msg.FoodPerUnit) || !IsFinite(msg.VitPerUnit) || !IsFinite(msg.ProtPerUnit) ||
                !IsFinite(msg.Heat) || !IsFinite(msg.Spoil))
                return false;
            if (!_soupMugs.ContainsKey(msg.InstanceId) && _soupMugs.Count >= MaxEntriesPerMap)
                return false;

            _soupMugs[msg.InstanceId] = new SoupMugStateMsg
            {
                InstanceId = msg.InstanceId,
                FoodPerUnit = msg.FoodPerUnit,
                VitPerUnit = msg.VitPerUnit,
                ProtPerUnit = msg.ProtPerUnit,
                Heat = msg.Heat,
                Spoil = msg.Spoil,
            };
            SaveSoupMugs();
            BroadcastInBubble(transport, peers, sender, ModFeatures.BetterStoves | ModFeatures.VittlesSoup, msg);
            return true;
        }

        private bool HandleLeopard(LeopardStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.Leopard) == 0) return false;
            if (!IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) ||
                !IsFinite(msg.Rx) || !IsFinite(msg.Ry) || !IsFinite(msg.Rz) || !IsFinite(msg.Rw))
                return false;

            switch (msg.Kind)
            {
                case LeopardEventKind.Bell:
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;

                case LeopardEventKind.GunportToggle:
                case LeopardEventKind.CarriageReq:
                case LeopardEventKind.CannonFireReq:
                case LeopardEventKind.CannonFireAllReq:
                case LeopardEventKind.CutterLaunchReq:
                case LeopardEventKind.CutterHoistReq:
                case LeopardEventKind.OarInput:
                    if (sender.IsBubbleLeader) return true;
                    ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                    return true;

                case LeopardEventKind.GunportState:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardBubbleState state = GetOrCreateLeopardState(sender.BubbleId);
                    state.Gunports[msg.Index] = msg.Flag;
                    _latestLeopardBubbleId = sender.BubbleId;
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.CutterState:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardBubbleState state = GetOrCreateLeopardState(sender.BubbleId);
                    state.Cutter = CloneLeopard(msg);
                    _latestLeopardBubbleId = sender.BubbleId;
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.Snapshot:
                {
                    if (!sender.IsBubbleLeader) return false;
                    LeopardBubbleState state = GetOrCreateLeopardState(sender.BubbleId);
                    state.Snapshot = CloneLeopard(msg);
                    state.Gunports[0] = (msg.Index & 1) != 0;
                    state.Gunports[1] = (msg.Index & 2) != 0;
                    state.Gunports[2] = (msg.Index & 4) != 0;
                    state.Cutter = new LeopardStateMsg
                    {
                        Kind = LeopardEventKind.CutterState,
                        Flag = msg.Flag,
                        X = msg.X,
                        Y = msg.Y,
                        Z = msg.Z,
                        Rx = msg.Rx,
                        Ry = msg.Ry,
                        Rz = msg.Rz,
                        Rw = msg.Rw,
                    };
                    _latestLeopardBubbleId = sender.BubbleId;
                    SaveLeopard();
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;
                }

                case LeopardEventKind.CarriageMove:
                case LeopardEventKind.CannonFired:
                case LeopardEventKind.OarState:
                    if (!sender.IsBubbleLeader) return false;
                    BroadcastInBubble(transport, peers, sender, ModFeatures.Leopard, msg);
                    return true;

                default:
                    return false;
            }
        }

        private bool HandleClimate(ClimateStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.Climate) == 0)
                return false;
            if (msg.Day < 0 || msg.Cells == null || msg.PressureSystems == null ||
                msg.Cells.Length > byte.MaxValue || msg.PressureSystems.Length > byte.MaxValue)
                return false;

            for (int i = 0; i < msg.Cells.Length; i++)
            {
                ClimateCellState c = msg.Cells[i];
                if (!IsFinite(c.Origin.x) || !IsFinite(c.Origin.y) ||
                    !IsFinite(c.Velocity.x) || !IsFinite(c.Velocity.y) ||
                    !IsFinite(c.Radius) || !IsFinite(c.Intensity) || !IsFinite(c.MoistureDelta))
                    return false;
            }
            for (int i = 0; i < msg.PressureSystems.Length; i++)
                if (!IsFinite(msg.PressureSystems[i])) return false;

            if (_climateState != null && msg.Tick < _climateState.Tick && msg.Day <= _climateState.Day)
                return false;

            _climateState = CloneClimate(msg);
            SaveClimate();
            Broadcast(transport, peers, sender.NetId, ModFeatures.Climate, msg);
            return true;
        }

        private bool HandleEconomicEvents(EconomicEventsStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomicEvents) == 0 || msg.Entries == null)
                return false;
            if (msg.Entries.Length > 512) return false;

            if (msg.Full)
            {
                if (_economicEventsRevision > 0 && msg.Revision <= _economicEventsRevision) return false;
                _economicEvents.Clear();
            }
            else
            {
                if (msg.BaseRevision != _economicEventsRevision || msg.Revision <= _economicEventsRevision) return false;
            }

            for (int i = 0; i < msg.Entries.Length; i++)
            {
                EconomicEventEntry e = msg.Entries[i];
                if (e.Event < 0) _economicEvents.Remove(e.Port);
                else if (_economicEvents.Count < 512 || _economicEvents.ContainsKey(e.Port))
                    _economicEvents[e.Port] = e;
            }
            _economicEventsRevision = Math.Max(msg.Revision, _economicEventsRevision + 1u);
            _compatEconomyRevision++;
            SaveEconomicEvents();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomicEvents, msg);
            return true;
        }

        private bool HandleEncounter(EncounterStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.RandomEncounters) == 0)
                return false;
            if (!IsFinite(msg.FloatArg) || !IsFinite(msg.X) || !IsFinite(msg.Y) || !IsFinite(msg.Z) ||
                !IsFinite(msg.Rx) || !IsFinite(msg.Ry) || !IsFinite(msg.Rz) || !IsFinite(msg.Rw))
                return false;

            switch (msg.Kind)
            {
                case EncounterSyncKind.ClearAll:
                {
                    if (sender.BubbleId == 0u) _encountersByBubble.Clear();
                    else { _encountersByBubble.Remove(sender.BubbleId); _encountersByBubble.Remove(0u); }
                    _encounterSpawns.RemoveAll(e => sender.BubbleId == 0u || e.BubbleId == 0u || e.BubbleId == sender.BubbleId);
                    break;
                }
                case EncounterSyncKind.DenseFog:
                {
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Fog = msg.Flag ? CloneEncounter(msg) : null;
                    _latestEncounterBubbleId = sender.BubbleId;
                    break;
                }
                case EncounterSyncKind.FishingBonanza:
                {
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Bonanza = msg.Flag ? CloneEncounter(msg) : null;
                    _latestEncounterBubbleId = sender.BubbleId;
                    break;
                }
                case EncounterSyncKind.IntenseStorm:
                {
                    if (msg.Index > 2) return false;
                    EncounterBubbleState enc = GetOrCreateEncounterState(sender.BubbleId);
                    enc.Storm = msg.Index > 0 ? CloneEncounter(msg) : null;
                    _latestEncounterBubbleId = sender.BubbleId;
                    break;
                }
                case EncounterSyncKind.WreckageSpawn:
                case EncounterSyncKind.WhaleSpawn:
                    if (_encounterSpawns.Count >= MaxActiveEntities) _encounterSpawns.RemoveAt(0);
                    _encounterSpawns.Add(new EncounterStoredEntry { BubbleId = sender.BubbleId, Msg = CloneEncounter(msg) });
                    break;
                default:
                    return false;
            }

            SaveEncounters();
            BroadcastInBubble(transport, peers, sender, ModFeatures.RandomEncounters, msg);
            return true;
        }

        private bool HandleFishingBoats(FishingBoatStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.BetterNpcBoats) == 0 ||
                msg.Boats == null || msg.Boats.Length > FishingBoatStateMsg.MaxBoats)
                return false;

            for (int i = 0; i < msg.Boats.Length; i++)
            {
                FishingBoatEntry b = msg.Boats[i];
                if (b == null || !IsFinite(b.RealPos) || !IsFinite(b.RealVel) || !IsFinite(b.Rot))
                    return false;
            }

            _fishingBoats = CloneFishingBoats(msg);
            _fishingBoatsBubbleId = sender.BubbleId;
            SaveFishingBoats();
            BroadcastInBubble(transport, peers, sender, ModFeatures.BetterNpcBoats, msg, DeliveryMethod.Unreliable);
            return true;
        }

        private bool HandlePetState(PetStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.FurstMate) == 0 ||
                msg.Data == null || msg.Data.Length == 0 || msg.Data.Length > PetMessage.MaxBytes)
                return false;

            // Byte 0 is PetMessage kind:
            //   1 = MsgWorld (bubble-scoped), 5 = Dog/Bird Reliable event, 6 = MsgDogPurchase (unicast), 7 = MsgDogPurchaseWorld (global)
            byte kind = msg.Data[0];
            if (kind == 6)
            {
                if (msg.Data.Length < 41) return false;
                var purchaseBytes = new byte[16];
                Buffer.BlockCopy(msg.Data, 25, purchaseBytes, 0, 16);
                var purchaseId = new Guid(purchaseBytes);
                string tKey = $"{sender.BubbleId}:{purchaseId:N}";
                if (_petPurchaseTargets.TryGetValue(tKey, out PendingRequester req))
                {
                    _petPurchaseTargets.Remove(tKey);
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, req.NetId, ModFeatures.FurstMate);
                    if (targetPeer != null)
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                }
                return true;
            }
            if (kind == 7)
            {
                _petDogPurchaseWorldData = (byte[])msg.Data.Clone();
                SavePet();
                Broadcast(transport, peers, sender.NetId, ModFeatures.FurstMate, msg);
                return true;
            }
            bool persist = kind == 1;
            if (kind == 1)
            {
                _petWorldByBubble.Remove(0u);
                _petWorldByBubble[sender.BubbleId] = (byte[])msg.Data.Clone();
                _latestPetBubbleId = sender.BubbleId;
                SavePet();
            }
            BroadcastInBubble(transport, peers, sender, ModFeatures.FurstMate, msg,
                (persist || kind == 5) ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            return true;
        }

        private bool HandleFinancedCargo(FinancedCargoMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomyOverhaul) == 0 ||
                msg.InstanceIds == null || msg.InstanceIds.Length > MaxEntriesPerMap)
                return false;

            _hasFinancedCargo = true;
            _financedEnabled = msg.Enabled;
            _financedInstanceIds = (int[])msg.InstanceIds.Clone();
            SaveFinancedCargo();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomyOverhaul, msg);
            return true;
        }

        private bool HandleOfficeState(OfficeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomyOverhaul) == 0 ||
                msg.Data == null || msg.Data.Length > OfficeStateMsg.MaxBytes)
                return false;

            _officeData = (byte[])msg.Data.Clone();
            SaveOfficeState();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomyOverhaul, msg);
            return true;
        }

        private bool HandleEconomyState(EconomyStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            ModFeatures feature = msg.VanillaStock ? ModFeatures.None : ModFeatures.SharedMarkets;
            if (!sender.IsBubbleLeader || (feature != ModFeatures.None && (sender.ModFeatures & feature) == 0))
                return false;

            bool transitionEoToVanilla = false;
            if (msg.VanillaStock)
            {
                if (msg.HasDemand) return false;
                if (!IsEconomyAuthoritySender(sender)) return false;
                if (_hasMarket && !_marketVanillaStock)
                {
                    bool anyEoPeer = false;
                    if (peers != null)
                    {
                        for (int i = 0; i < peers.Count; i++)
                            if (peers[i] != null && peers[i].IsPlaying && (peers[i].ModFeatures & ModFeatures.SharedMarkets) != 0)
                            {
                                anyEoPeer = true;
                                break;
                            }
                    }
                    if (anyEoPeer) return false;
                    transitionEoToVanilla = true;
                }
            }
            else if (!IsEconomyAuthoritySender(sender))
            {
                return false;
            }

            if (!ValidateEconomyStateMsg(msg)) return false;
            if (msg.HasFx && !IsValidPositiveRates(msg.Rates)) return false;
            if (msg.MarketRevision != _marketRevision)
            {
                transport?.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, BuildMarketSnapshotMsg(0u));
                return false;
            }

            if (transitionEoToVanilla)
            {
                _marketVanillaStock = true;
                _marketHasDemand = false;
                _marketEvents = Array.Empty<MarketEvent>();
                _marketBasis = Array.Empty<double>();
                _marketSmooth = Array.Empty<double>();
                _marketCloses = Array.Empty<double>();
            }

            _hasMarket = true;
            if (!msg.VanillaStock || _marketPorts.Count == 0)
                _marketVanillaStock = msg.VanillaStock;

            if (msg.HasFx)
            {
                _marketHasFx = true;
                _marketFxDay = msg.FxDay;
                UpdateMarketRates((double[])msg.Rates.Clone());
                _marketBasis = (double[])(msg.Basis ?? Array.Empty<double>()).Clone();
                _marketSmooth = (double[])(msg.Smooth ?? Array.Empty<double>()).Clone();
                _marketCloses = (double[])(msg.Closes ?? Array.Empty<double>()).Clone();
            }

            if (msg.HasDemand)
            {
                _marketHasDemand = true;
                _marketEvents = (MarketEvent[])(msg.Events ?? Array.Empty<MarketEvent>()).Clone();
            }

            if (msg.Ports != null)
            {
                for (int i = 0; i < msg.Ports.Length; i++)
                {
                    MarketPort p = msg.Ports[i];
                    if (_marketPorts.Count >= EconomyStateMsg.MaxPorts && !_marketPorts.ContainsKey(p.Port))
                        continue;
                    _quotes[p.Port] = new PortQuotes { MinimumRevision = _marketRevision + 1 };
                    _marketPorts[p.Port] = new MarketPort
                    {
                        Port = p.Port,
                        Bonus = p.Bonus,
                        Supply = (float[])(p.Supply ?? Array.Empty<float>()).Clone(),
                    };
                }
            }

            msg.MarketRevision = ++_marketRevision;
            _compatEconomyRevision++;
            SaveMarket();
            Broadcast(transport, peers, 0u, feature, msg);
            return true;
        }

        private bool HandleEconomyDelta(EconomyDeltaMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            bool isVanilla = _hasMarket ? _marketVanillaStock : (sender.ModFeatures & ModFeatures.SharedMarkets) == 0;
            if (!isVanilla && (sender.ModFeatures & ModFeatures.SharedMarkets) == 0) return false;
            if (isVanilla && !_hasMarket) return false;
            if (isVanilla && ((msg.Cargo != null && msg.Cargo.Length > 0) || (msg.Shops != null && msg.Shops.Length > 0)))
                return false;
            if (msg.Changes == null || msg.Changes.Length > EconomyStateMsg.MaxPorts * 4) return false;
            if (!AreDoublesFinite(msg.Cargo) || !AreDoublesFinite(msg.Shops) || !AreDoublesFinite(msg.Rates))
                return false;
            if ((msg.Cargo != null && msg.Cargo.Length > 4) || (msg.Shops != null && msg.Shops.Length > 4))
                return false;
            for (int i = 0; i < msg.Changes.Length; i++)
                if (!IsFinite(msg.Changes[i].Delta)) return false;

            // Validate post-addition FX rates before mutating state so Usable(rates) never breaks.
            double[] candidateRates = null;
            bool applyRates = _marketHasFx && msg.Rates != null && msg.Rates.Length > 0;
            if (applyRates)
            {
                if (_marketRates.Length != msg.Rates.Length) return false;
                candidateRates = new double[_marketRates.Length];
                for (int i = 0; i < _marketRates.Length; i++)
                {
                    double nextRate = _marketRates[i] + msg.Rates[i];
                    if (!IsFinite(nextRate) || nextRate <= 0.0001) return false;
                    candidateRates[i] = nextRate;
                }
            }

            // Validate cumulative supply sums atomically before committing.
            var stagedSupply = new Dictionary<short, float[]>();
            var touched = new HashSet<short>();
            for (int i = 0; i < msg.Changes.Length; i++)
            {
                MarketChange ch = msg.Changes[i];
                if (ch.Good < 0 || ch.Good >= EconomyStateMsg.MaxGoods) continue;
                if (!stagedSupply.TryGetValue(ch.Port, out float[] supply))
                {
                    if (!_marketPorts.TryGetValue(ch.Port, out MarketPort existingPort) || existingPort.Supply == null)
                        continue;
                    supply = (float[])existingPort.Supply.Clone();
                    stagedSupply[ch.Port] = supply;
                }
                if (ch.Good < supply.Length)
                {
                    float nextSupply = supply[ch.Good] + ch.Delta;
                    if (!IsFinite(nextSupply)) return false;
                    supply[ch.Good] = nextSupply;
                    touched.Add(ch.Port);
                }
            }

            if (msg.Cargo != null)
            {
                for (int i = 0; i < msg.Cargo.Length && i < 4; i++)
                {
                    double v = _marketFxCargo[i] + msg.Cargo[i];
                    if (!IsFinite(v)) return false;
                }
            }
            if (msg.Shops != null)
            {
                for (int i = 0; i < msg.Shops.Length && i < 4; i++)
                {
                    double v = _marketFxShops[i] + msg.Shops[i];
                    if (!IsFinite(v)) return false;
                }
            }

            foreach (short p in touched)
            {
                MarketPort port = _marketPorts[p];
                _quotes[p] = new PortQuotes { MinimumRevision = _marketRevision + 1 };
                port.Supply = stagedSupply[p];
                _marketPorts[p] = port;
            }
            if (candidateRates != null)
                UpdateMarketRates(candidateRates);
            if (msg.Cargo != null)
                for (int i = 0; i < msg.Cargo.Length && i < 4; i++)
                    _marketFxCargo[i] += msg.Cargo[i];
            if (msg.Shops != null)
                for (int i = 0; i < msg.Shops.Length && i < 4; i++)
                    _marketFxShops[i] += msg.Shops[i];

            if (touched.Count > 0 || candidateRates != null ||
                (msg.Cargo != null && msg.Cargo.Length > 0) ||
                (msg.Shops != null && msg.Shops.Length > 0))
            {
                _hasMarket = true;
                _compatEconomyRevision++;
                SaveMarket();
            }

            var updatedPorts = new List<MarketPort>(touched.Count);
            foreach (short p in touched)
                if (_marketPorts.TryGetValue(p, out MarketPort port))
                    updatedPorts.Add(CloneMarketPort(port));
            if (updatedPorts.Count > 0 || candidateRates != null)
                _marketRevision++;

            if (transport != null && sender.SessionId != 0u)
            {
                var ack = new EconomyStateMsg
                {
                    AckSeq = msg.Seq,
                    MarketRevision = _marketRevision,
                    VanillaStock = isVanilla,
                    HasFx = _marketHasFx && candidateRates != null,
                    FxDay = _marketFxDay,
                    Rates = _marketHasFx ? (double[])_marketRates.Clone() : Array.Empty<double>(),
                    Basis = _marketHasFx ? (double[])_marketBasis.Clone() : Array.Empty<double>(),
                    Smooth = _marketHasFx ? (double[])_marketSmooth.Clone() : Array.Empty<double>(),
                    Closes = _marketHasFx ? (double[])_marketCloses.Clone() : Array.Empty<double>(),
                    Ports = updatedPorts.ToArray(),
                };
                transport.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, ack);
            }

            if (updatedPorts.Count > 0 || candidateRates != null)
            {
                var relay = new EconomyStateMsg
                {
                    AckSeq = 0u,
                    MarketRevision = _marketRevision,
                    VanillaStock = isVanilla,
                    HasFx = _marketHasFx && candidateRates != null,
                    FxDay = _marketFxDay,
                    Rates = _marketHasFx ? (double[])_marketRates.Clone() : Array.Empty<double>(),
                    Basis = _marketHasFx ? (double[])_marketBasis.Clone() : Array.Empty<double>(),
                    Smooth = _marketHasFx ? (double[])_marketSmooth.Clone() : Array.Empty<double>(),
                    Closes = _marketHasFx ? (double[])_marketCloses.Clone() : Array.Empty<double>(),
                    Ports = updatedPorts.ToArray(),
                };
                Broadcast(transport, peers, sender.NetId, isVanilla ? ModFeatures.None : ModFeatures.SharedMarkets, relay);
            }

            if (!isVanilla &&
                ((msg.Cargo != null && msg.Cargo.Length > 0) ||
                 (msg.Shops != null && msg.Shops.Length > 0)))
            {
                ForwardFxPressureToEconomyAuthority(transport, peers, sender, msg.Cargo, msg.Shops);
            }
            return true;
        }

        private bool HandleThrowingHookPull(ThrowingHookPullMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.ThrowingHooks) == 0 || sender.BubbleId == 0u)
                return false;
            if (msg.Kind == ThrowingHookPullKind.Update && (!IsFinite(msg.HandReal) || !IsFinite(msg.RopeLength) || msg.RopeLength < 0f))
                return false;

            if (!sender.IsBubbleLeader)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (msg.Kind == ThrowingHookPullKind.Update)
                {
                    if (TryHasForeignHookLease(sender.BubbleId, sender.NetId, msg.InstanceId, msg.PrefabIndex, nowTicks))
                    {
                        transport?.SendToPeer(
                            sender.SessionId,
                            PeerExt.ChannelFor(msg.Type),
                            DeliveryMethod.ReliableOrdered,
                            new ThrowingHookPullMsg
                            {
                                Kind = ThrowingHookPullKind.Release,
                                InstanceId = msg.InstanceId,
                                PrefabIndex = msg.PrefabIndex,
                            });
                        return true;
                    }
                    _throwingHookLeases[sender.NetId] = new HookLease
                    {
                        BubbleId = sender.BubbleId,
                        SessionId = sender.SessionId,
                        NetId = sender.NetId,
                        InstanceId = msg.InstanceId,
                        PrefabIndex = msg.PrefabIndex,
                        LastUpdateUtcTicks = nowTicks,
                    };
                }
                else
                {
                    if (_throwingHookLeases.TryGetValue(sender.NetId, out HookLease existing) &&
                        existing.InstanceId == msg.InstanceId && existing.PrefabIndex == msg.PrefabIndex)
                    {
                        _throwingHookLeases.Remove(sender.NetId);
                    }
                }
                ForwardToBubbleLeaderEnvelope(transport, peers, sender, msg);
                return true;
            }

            if (msg.Kind != ThrowingHookPullKind.Release)
                return false;

            List<uint> releasedActors = null;
            foreach (var kv in _throwingHookLeases)
            {
                HookLease lease = kv.Value;
                if (lease.BubbleId == sender.BubbleId &&
                    lease.InstanceId == msg.InstanceId &&
                    lease.PrefabIndex == msg.PrefabIndex)
                {
                    (releasedActors ?? (releasedActors = new List<uint>())).Add(kv.Key);
                    ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, lease.NetId, ModFeatures.ThrowingHooks);
                    if (targetPeer != null)
                        transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
                }
            }
            if (releasedActors != null)
                for (int i = 0; i < releasedActors.Count; i++)
                    _throwingHookLeases.Remove(releasedActors[i]);
            return true;
        }

        private bool TryHasForeignHookLease(uint bubbleId, uint senderNetId, int instanceId, int prefabIndex, long nowTicks)
        {
            const long leaseStaleTicks = 1500L * TimeSpan.TicksPerMillisecond;
            List<uint> staleActors = null;
            bool heldByOther = false;
            foreach (var kv in _throwingHookLeases)
            {
                HookLease lease = kv.Value;
                if (lease.BubbleId == bubbleId &&
                    lease.InstanceId == instanceId &&
                    lease.PrefabIndex == prefabIndex &&
                    lease.NetId != senderNetId)
                {
                    if (nowTicks - lease.LastUpdateUtcTicks <= leaseStaleTicks)
                    {
                        heldByOther = true;
                        break;
                    }
                    (staleActors ?? (staleActors = new List<uint>())).Add(kv.Key);
                }
            }
            if (staleActors != null)
            {
                for (int i = 0; i < staleActors.Count; i++)
                    _throwingHookLeases.Remove(staleActors[i]);
            }
            return heldByOther;
        }

        private bool HandlePostalBoard(PostalBoardMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.PostalExpansion) == 0 ||
                msg.Address == null || msg.Offers?.Missions == null || msg.Total < 0)
                return false;

            long key = ((long)sender.BubbleId << 32) | msg.Address.Request;
            if (_postalTargets.TryGetValue(key, out Queue<PendingRequester> q) && q.Count > 0)
            {
                PendingRequester req = q.Dequeue();
                if (q.Count == 0) _postalTargets.Remove(key);
                ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, req.NetId, ModFeatures.PostalExpansion);
                if (targetPeer != null)
                    transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
            }
            return true;
        }

        private bool HandleRadioState(RadioStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.SailwindRadio) == 0 || sender.BubbleId == 0u)
                return false;

            _radioByBubble[sender.BubbleId] = CloneRadioState(msg);
            _latestRadioBubbleId = sender.BubbleId;
            BroadcastInBubble(transport, peers, sender, ModFeatures.SailwindRadio, msg);
            return true;
        }

        private bool HandlePaintingState(PaintingStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.InstanceId <= 0)
                return false;

            if (!msg.HasPicture)
            {
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(msg.InstanceId))
                    return false;
                _paintings[msg.InstanceId] = ClonePaintingState(msg);
                SavePaintings();
                Broadcast(transport, peers, sender.NetId, ModFeatures.CustomPaintings, msg);
                return true;
            }

            if (msg.ImageHash == null || msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes)
                return false;

            string hex = HashToHex(msg.ImageHash);
            if (_paintingImages.TryGetValue(hex, out StoredPaintingImage existing))
            {
                TouchPaintingImageLru(hex);
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(msg.InstanceId))
                    return false;
                _paintings[msg.InstanceId] = ClonePaintingState(msg);
                SavePaintings();
                Broadcast(transport, peers, sender.NetId, ModFeatures.CustomPaintings, msg);
                return true;
            }

            if (!_pendingPaintingsByHash.TryGetValue(hex, out Dictionary<int, PendingPaintingEntry> pendingMap))
            {
                if (_pendingPaintingsByHash.Count >= MaxEntriesPerMap)
                    return false;
                pendingMap = new Dictionary<int, PendingPaintingEntry>();
                _pendingPaintingsByHash[hex] = pendingMap;
            }
            pendingMap[msg.InstanceId] = new PendingPaintingEntry
            {
                State = ClonePaintingState(msg),
                SourceNetId = sender.NetId,
            };

            if (!_inboundPaintingTransfers.ContainsKey(hex) && transport != null && sender.SessionId != 0u)
            {
                transport.SendToPeer(sender.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered,
                    new PaintingImageRequestMsg { ImageHash = (byte[])msg.ImageHash.Clone() });
            }
            return true;
        }

        private bool HandlePaintingImageRequest(PaintingImageRequestMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.ImageHash == null ||
                msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes || transport == null || sender.SessionId == 0u)
                return false;

            string hex = HashToHex(msg.ImageHash);
            if (!_paintingImages.TryGetValue(hex, out StoredPaintingImage img) || img.Bytes == null || img.Bytes.Length == 0)
                return true;

            TouchPaintingImageLru(hex);
            int chunkCount = (img.Bytes.Length + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * PaintingImageChunkMsg.ChunkSize;
                int len = Math.Min(PaintingImageChunkMsg.ChunkSize, img.Bytes.Length - offset);
                var data = new byte[len];
                Buffer.BlockCopy(img.Bytes, offset, data, 0, len);
                transport.SendToPeer(sender.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new PaintingImageChunkMsg
                {
                    ImageHash = (byte[])img.Hash.Clone(),
                    Format = img.Format,
                    TotalBytes = img.Bytes.Length,
                    ChunkIndex = (ushort)c,
                    ChunkCount = (ushort)chunkCount,
                    Data = data,
                });
            }
            return true;
        }

        private bool HandlePaintingImageChunk(PaintingImageChunkMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if ((sender.ModFeatures & ModFeatures.CustomPaintings) == 0 || msg.ImageHash == null ||
                msg.ImageHash.Length != PaintingImageChunkMsg.HashBytes || msg.TotalBytes < 1 ||
                msg.TotalBytes > PaintingImageChunkMsg.MaxImageBytes || msg.ChunkCount < 1 ||
                msg.ChunkCount > PaintingImageChunkMsg.MaxChunks || msg.ChunkIndex >= msg.ChunkCount)
                return false;

            int expectedChunks = (msg.TotalBytes + PaintingImageChunkMsg.ChunkSize - 1) / PaintingImageChunkMsg.ChunkSize;
            if (expectedChunks != msg.ChunkCount) return false;
            int offset = msg.ChunkIndex * PaintingImageChunkMsg.ChunkSize;
            int expectedLen = Math.Min(PaintingImageChunkMsg.ChunkSize, msg.TotalBytes - offset);
            if (expectedLen <= 0 || msg.Data == null || msg.Data.Length != expectedLen) return false;

            string hex = HashToHex(msg.ImageHash);
            if (_paintingImages.ContainsKey(hex))
            {
                TouchPaintingImageLru(hex);
                PromotePendingPaintings(hex, transport, peers);
                return true;
            }

            if (!_inboundPaintingTransfers.TryGetValue(hex, out InboundPaintingTransfer transfer))
            {
                if (_inboundPaintingTransfers.Count >= MaxConcurrentInboundPaintings)
                    EvictOldestInboundPaintingTransfer();
                transfer = new InboundPaintingTransfer
                {
                    Hex = hex,
                    Format = msg.Format,
                    TotalBytes = msg.TotalBytes,
                    ChunkCount = msg.ChunkCount,
                    Buffer = new byte[msg.TotalBytes],
                    Received = new bool[msg.ChunkCount],
                    Sequence = ++_paintingTransferSeq,
                };
                _inboundPaintingTransfers[hex] = transfer;
            }
            else if (transfer.TotalBytes != msg.TotalBytes || transfer.ChunkCount != msg.ChunkCount || transfer.Format != msg.Format)
            {
                _inboundPaintingTransfers.Remove(hex);
                return false;
            }

            transfer.Sequence = ++_paintingTransferSeq;
            if (!transfer.Received[msg.ChunkIndex])
            {
                transfer.Received[msg.ChunkIndex] = true;
                Buffer.BlockCopy(msg.Data, 0, transfer.Buffer, offset, expectedLen);
                transfer.ReceivedCount++;
            }

            if (transfer.ReceivedCount < transfer.ChunkCount)
                return true;

            _inboundPaintingTransfers.Remove(hex);
            byte[] actualHash = ComputeSha256(transfer.Buffer);
            if (!HashesEqual(actualHash, msg.ImageHash))
                return false;

            StorePaintingImage(new StoredPaintingImage
            {
                Hex = hex,
                Hash = actualHash,
                Format = transfer.Format,
                Bytes = transfer.Buffer,
            });
            PromotePendingPaintings(hex, transport, peers);
            return true;
        }

        private void PromotePendingPaintings(string hex, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!_pendingPaintingsByHash.TryGetValue(hex, out Dictionary<int, PendingPaintingEntry> pendingMap))
                return;
            _pendingPaintingsByHash.Remove(hex);
            bool any = false;
            foreach (var kv in pendingMap)
            {
                if (_paintings.Count >= MaxEntriesPerMap && !_paintings.ContainsKey(kv.Key))
                    continue;
                _paintings[kv.Key] = kv.Value.State;
                any = true;
                Broadcast(transport, peers, kv.Value.SourceNetId, ModFeatures.CustomPaintings, kv.Value.State);
            }
            if (any) SavePaintings();
        }

        private void StorePaintingImage(StoredPaintingImage image)
        {
            if (_paintingImages.TryGetValue(image.Hex, out StoredPaintingImage existing))
            {
                _paintingImageTotalBytes -= existing.Bytes.Length;
                _paintingImageLru.Remove(image.Hex);
            }
            _paintingImages[image.Hex] = image;
            _paintingImageTotalBytes += image.Bytes.Length;
            _paintingImageLru.Add(image.Hex);
            EnforcePaintingImageBudget(protectedHex: image.Hex);
            SavePaintings();
        }

        private void TouchPaintingImageLru(string hex)
        {
            if (_paintingImageLru.Remove(hex))
                _paintingImageLru.Add(hex);
        }

        private void EnforcePaintingImageBudget(string protectedHex)
        {
            while ((_paintingImages.Count > MaxStoredPaintingImages || _paintingImageTotalBytes > MaxStoredPaintingTotalBytes) &&
                   _paintingImageLru.Count > 0)
            {
                int evictIdx = -1;
                for (int i = 0; i < _paintingImageLru.Count; i++)
                {
                    if (!string.Equals(_paintingImageLru[i], protectedHex, StringComparison.OrdinalIgnoreCase))
                    {
                        evictIdx = i;
                        break;
                    }
                }
                if (evictIdx < 0) break;
                string victim = _paintingImageLru[evictIdx];
                _paintingImageLru.RemoveAt(evictIdx);
                if (_paintingImages.TryGetValue(victim, out StoredPaintingImage removed))
                {
                    _paintingImages.Remove(victim);
                    _paintingImageTotalBytes = Math.Max(0L, _paintingImageTotalBytes - removed.Bytes.Length);
                }
            }
        }

        private void EvictOldestInboundPaintingTransfer()
        {
            string oldestKey = null;
            long oldestSeq = long.MaxValue;
            foreach (var kv in _inboundPaintingTransfers)
            {
                if (kv.Value.Sequence < oldestSeq)
                {
                    oldestSeq = kv.Value.Sequence;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey != null) _inboundPaintingTransfers.Remove(oldestKey);
        }

        private static byte[] ComputeSha256(byte[] data)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(data);
        }

        private static string HashToHex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        private static bool HashesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        // Relay helpers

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
            DeliveryMethod delivery = DeliveryMethod.ReliableOrdered)
        {
            if (transport == null || peers == null || sender == null || msg == null || sender.BubbleId == 0u) return;
            byte channel = PeerExt.ChannelFor(msg.Type);
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p == null || !p.IsPlaying || p.SessionId == 0u ||
                    p.NetId == sender.NetId || (extraExceptNetId != 0u && p.NetId == extraExceptNetId))
                    continue;
                if (p.BubbleId != sender.BubbleId) continue;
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

        private static void ForwardToBubbleLeaderEnvelope(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            INetMessage msg)
        {
            if (transport == null || peers == null || sender == null || sender.BubbleId == 0u || sender.BubbleEpoch == 0u)
                return;
            ModCompatSenderContext leader = FindBubbleLeader(peers, sender.BubbleId);
            if (leader == null) return;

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

        private void ForwardFxPressureToEconomyAuthority(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            double[] cargo,
            double[] shops)
        {
            if (transport == null || peers == null || sender == null ||
                _primaryEconomyNetId == 0u || _primaryEconomyNetId == sender.NetId)
                return;

            ModCompatSenderContext ecoLeader = null;
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p != null && p.IsPlaying && p.NetId == _primaryEconomyNetId &&
                    p.SessionId != 0u && p.BubbleId != 0u && p.BubbleEpoch != 0u &&
                    (p.ModFeatures & ModFeatures.SharedMarkets) != 0)
                {
                    ecoLeader = p;
                    break;
                }
            }
            if (ecoLeader == null) return;

            var fwd = new EconomyDeltaMsg
            {
                Seq = 0u,
                Changes = Array.Empty<MarketChange>(),
                Cargo = cargo != null && cargo.Length > 0 ? (double[])cargo.Clone() : Array.Empty<double>(),
                Shops = shops != null && shops.Length > 0 ? (double[])shops.Clone() : Array.Empty<double>(),
                Rates = Array.Empty<double>(),
            };
            var writer = new NetDataWriter();
            fwd.Serialize(writer);
            transport.SendRawEnvelope(
                ecoLeader.SessionId,
                PeerExt.MarketChannel,
                DeliveryMethod.ReliableOrdered,
                ecoLeader.BubbleId,
                ecoLeader.BubbleEpoch,
                sender.NetId,
                MsgType.EconomyDelta,
                new ArraySegment<byte>(writer.Data, 0, writer.Length));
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

        private static string MjolnirKey(uint bubbleId, float x, float y, float z) =>
            $"{bubbleId}:{BitConverter.ToInt32(BitConverter.GetBytes(x), 0)}:{BitConverter.ToInt32(BitConverter.GetBytes(y), 0)}:{BitConverter.ToInt32(BitConverter.GetBytes(z), 0)}";

        private PendingRequester DequeueMjolnirTarget(string key, uint bubbleId)
        {
            if (!_mjolnirTargets.TryGetValue(key, out Queue<PendingRequester> q) || q.Count == 0)
                return null;
            PendingRequester target = q.Dequeue();
            if (q.Count == 0) _mjolnirTargets.Remove(key);
            return target.BubbleId == bubbleId ? target : null;
        }

        private LeopardBubbleState GetOrCreateLeopardState(uint bubbleId)
        {
            _leopardByBubble.Remove(0u);
            if (!_leopardByBubble.TryGetValue(bubbleId, out LeopardBubbleState state))
            {
                state = new LeopardBubbleState();
                _leopardByBubble[bubbleId] = state;
            }
            return state;
        }

        private static LeopardBubbleState CloneLeopardState(LeopardBubbleState src)
        {
            var clone = new LeopardBubbleState
            {
                Snapshot = src.Snapshot != null ? CloneLeopard(src.Snapshot) : null,
                Cutter = src.Cutter != null ? CloneLeopard(src.Cutter) : null,
            };
            foreach (var kv in src.Gunports) clone.Gunports[kv.Key] = kv.Value;
            return clone;
        }

        private EncounterBubbleState GetOrCreateEncounterState(uint bubbleId)
        {
            _encountersByBubble.Remove(0u);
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
            LoadOfficeState();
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
            LoadEncounters();
            LoadFishingBoats();
            LoadPet();
            LoadPaintings();
        }

        private void ClearInMemoryState()
        {
            _hasPinnedCaps = false;
            _pinnedCaps = Array.Empty<ModCapabilityEntry>();
            lock (_modApiLock)
            {
                _hasPinnedModApis = false;
                _pinnedModApis = Array.Empty<ModRegistrationRecord>();
                _activeSessionSymmetricApis.Clear();
                _activeSessionSymmetricGuidById.Clear();
                _activeSessionPeers.Clear();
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
            _tarpPayload = null;
            _alarmClocks.Clear();
            _clotheslineByBubble.Clear();
            _latestClotheslineBubbleId = 0u;
            _soupMugs.Clear();
            _leopardByBubble.Clear();
            _latestLeopardBubbleId = 0u;
            _climateState = null;
            _economicEventsRevision = 0u;
            _economicEvents.Clear();
            _compatEconomyRevision++;
            _encountersByBubble.Clear();
            _latestEncounterBubbleId = 0u;
            _encounterSpawns.Clear();
            _fishingBoats = null;
            _fishingBoatsBubbleId = 0u;
            _petWorldByBubble.Clear();
            _latestPetBubbleId = 0u;
            _petDogPurchaseWorldData = null;
            _radioByBubble.Clear();
            _latestRadioBubbleId = 0u;
            _paintings.Clear();
            _paintingImages.Clear();
            _paintingImageLru.Clear();
            _paintingImageTotalBytes = 0L;
            _pendingPaintingsByHash.Clear();
            _inboundPaintingTransfers.Clear();
            _paintingTransferSeq = 0L;
            _throwingHookLeases.Clear();
            _sailRepairTargets.Clear();
            _lastSailRepairAckNetByBubble.Clear();
            _mjolnirTargets.Clear();
            _mjolnirLastSummoner.Clear();
            _postalTargets.Clear();
            _petPurchaseTargets.Clear();
            _primaryEconomyNetId = 0u;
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

        private void ReadSidecar(string key, Action<BinaryReader> readBody)
        {
            if (!_db.Sidecars.TryGetValue(key, out byte[] blob) || blob == null || blob.Length < 4)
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

        private void SavePinnedCapabilities()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(SidecarPinnedCapsMagicV3);
            w.Write(_hasPinnedCaps);
            w.Write(_pinnedCaps.Length);
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                w.Write(_pinnedCaps[i].Guid ?? "");
                w.Write(_pinnedCaps[i].Version ?? "");
                w.Write(_pinnedCaps[i].FeatureFlags);
            }
            lock (_modApiLock)
            {
                w.Write(_hasPinnedModApis);
                w.Write(_pinnedModApis.Length);
                for (int i = 0; i < _pinnedModApis.Length; i++)
                {
                    ModRegistrationRecord m = _pinnedModApis[i];
                    w.Write(m.ModGuid ?? "");
                    w.Write(m.DisplayName ?? "");
                    w.Write(m.ModVersion ?? "");
                    w.Write(m.ModId);
                    w.Write(m.SchemaVersion);
                    w.Write((byte)m.Requirement);
                    w.Write(m.ConfigFingerprint);
                    w.Write(m.PrefabFingerprint);
                    w.Write(m.Flags);
                }
            }
            w.Flush();
            _db.Sidecars[SidecarPinnedCaps] = ms.ToArray();
        }

        private void LoadPinnedCapabilities()
        {
            if (!_db.Sidecars.TryGetValue(SidecarPinnedCaps, out byte[] blob) || blob == null || blob.Length < 4)
                return;
            try
            {
                using var ms = new MemoryStream(blob, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                uint magic = r.ReadUInt32();
                if (magic != SidecarMagic && magic != SidecarPinnedCapsMagicV2 && magic != SidecarPinnedCapsMagicV3) return;
                bool isV2OrV3 = magic == SidecarPinnedCapsMagicV2 || magic == SidecarPinnedCapsMagicV3;
                bool isV3 = magic == SidecarPinnedCapsMagicV3;
                bool hasCaps = !isV3 || r.ReadBoolean();
                int count = ReadBoundedCount(r, HelloExtMsg.MaxCapabilities);
                var arr = new ModCapabilityEntry[count];
                for (int i = 0; i < count; i++)
                {
                    string guid = r.ReadString();
                    string version = r.ReadString();
                    ulong rawFlags = isV2OrV3 ? r.ReadUInt64() : r.ReadUInt32();
                    arr[i] = new ModCapabilityEntry
                    {
                        Guid = guid,
                        Version = version,
                        FeatureFlags = (ulong)ModCapabilityMap.ClampClientFlags(guid, rawFlags),
                    };
                }
                _pinnedCaps = arr;
                _hasPinnedCaps = hasCaps;

                if (isV3 && ms.Position < ms.Length)
                {
                    bool hasModApis = r.ReadBoolean();
                    int modApiCount = ReadBoundedCount(r, HelloExtMsg.MaxClientModApis);
                    var modArr = new ModRegistrationRecord[modApiCount];
                    for (int i = 0; i < modApiCount; i++)
                    {
                        string modGuid = r.ReadString();
                        string displayName = r.ReadString();
                        string modVersion = r.ReadString();
                        uint modId = r.ReadUInt32();
                        ushort schema = r.ReadUInt16();
                        byte reqRaw = r.ReadByte();
                        uint cfgFp = r.ReadUInt32();
                        uint prefabFp = r.ReadUInt32();
                        uint flags = r.ReadUInt32();
                        modArr[i] = new ModRegistrationRecord
                        {
                            ModGuid = modGuid,
                            DisplayName = displayName,
                            ModVersion = modVersion,
                            ModId = modId != 0u ? modId : (string.IsNullOrEmpty(modGuid) ? 1u : ModIdHasher.ComputeModId(modGuid)),
                            SchemaVersion = Math.Max((ushort)1, schema),
                            Requirement = reqRaw <= (byte)ModRequirementPolicy.WorldCritical ? (ModRequirementPolicy)reqRaw : ModRequirementPolicy.WorldCritical,
                            ConfigFingerprint = cfgFp,
                            PrefabFingerprint = prefabFp,
                            Flags = flags,
                        };
                    }
                    lock (_modApiLock)
                    {
                        _hasPinnedModApis = hasModApis;
                        _pinnedModApis = modArr;
                    }
                }
            }
            catch
            {
            }
        }

        private void SaveBoatColors() => WriteSidecar(SidecarBoatColors, w =>
        {
            w.Write(_boatColors.Count);
            foreach (var kv in _boatColors)
            {
                w.Write(kv.Key);
                w.Write(kv.Value[0]);
                w.Write(kv.Value[1]);
                w.Write(kv.Value[2]);
                w.Write(kv.Value[3]);
            }
        });

        private void LoadBoatColors() => ReadSidecar(SidecarBoatColors, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                float cr = r.ReadSingle(), cg = r.ReadSingle(), cb = r.ReadSingle(), ca = r.ReadSingle();
                if (!string.IsNullOrEmpty(key) && IsFinite(cr) && IsFinite(cg) && IsFinite(cb) && IsFinite(ca))
                    _boatColors[key] = new[] { cr, cg, cb, ca };
            }
        });

        private void SaveSailPaint() => WriteSidecar(SidecarSailPaint, w =>
        {
            w.Write(_sailPaint.Count);
            foreach (var kv in _sailPaint)
            {
                w.Write(kv.Key);
                w.Write(kv.Value ?? "");
            }
        });

        private void LoadSailPaint() => ReadSidecar(SidecarSailPaint, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                string val = r.ReadString();
                if (!string.IsNullOrEmpty(key)) _sailPaint[key] = val;
            }
        });

        private void SaveKeepsakes() => WriteSidecar(SidecarKeepsakes, w =>
        {
            w.Write(_keepsakeRacks.Count);
            foreach (var rack in _keepsakeRacks.Values)
            {
                w.Write(rack.HolderId);
                w.Write(rack.Slot);
                w.Write(rack.ItemId);
                w.Write(rack.Flag);
            }
            w.Write(_keepsakeIncense.Count);
            foreach (var kv in _keepsakeIncense)
            {
                w.Write(kv.Key);
                w.Write(kv.Value);
            }
            w.Write(_keepsakeTreasures.Count);
            for (int i = 0; i < _keepsakeTreasures.Count; i++)
            {
                var tr = _keepsakeTreasures[i];
                w.Write(tr.Prefab);
                w.Write(tr.X); w.Write(tr.Y); w.Write(tr.Z);
            }
        });

        private void LoadKeepsakes() => ReadSidecar(SidecarKeepsakes, r =>
        {
            int racks = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < racks; i++)
            {
                var entry = new KeepsakeRackEntry
                {
                    HolderId = r.ReadInt32(),
                    Slot = r.ReadSByte(),
                    ItemId = r.ReadInt32(),
                    Flag = r.ReadBoolean(),
                };
                _keepsakeRacks[RackKey(entry.HolderId, entry.Slot)] = entry;
            }
            int incense = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < incense; i++)
                _keepsakeIncense[r.ReadInt32()] = r.ReadBoolean();
            int treasures = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < treasures; i++)
            {
                var tr = new KeepsakeTreasureEntry
                {
                    Prefab = r.ReadInt32(),
                    X = r.ReadSingle(),
                    Y = r.ReadSingle(),
                    Z = r.ReadSingle(),
                };
                string tKey = $"{tr.Prefab}:{Math.Round(tr.X, 1)}:{Math.Round(tr.Y, 1)}:{Math.Round(tr.Z, 1)}";
                if (_keepsakeTreasureKeys.Add(tKey))
                    _keepsakeTreasures.Add(tr);
            }
        });

        private void SaveSeaLife()
        {
            // SeaLife entities are ephemeral per-bubble leader spawns; do not persist runtime phantoms across restarts.
            _db?.Sidecars.Remove(SidecarSeaLife);
        }

        private void LoadSeaLife()
        {
            // Clear any legacy/ephemeral SeaLife sidecar entries (BubbleId=0, OwnerNetId=0) on load so stale
            // phantom wildlife is never broadcast globally after server restart.
            _seaLife.Clear();
            _seaLifeIdBySource.Clear();
            _nextSeaLifeServerId = 1u;
            _db?.Sidecars.Remove(SidecarSeaLife);
        }

        private void SaveHooks() => WriteSidecar(SidecarHooksHangMore, w =>
        {
            w.Write(_hooks.Count);
            foreach (var h in _hooks.Values)
            {
                w.Write((byte)h.Kind);
                w.Write(h.Attached);
                w.Write(h.BoatIndex);
                w.Write(h.HookId);
                w.Write(h.HookPrefab);
                w.Write(h.ItemId);
                w.Write(h.ItemPrefab);
            }
        });

        private void LoadHooks() => ReadSidecar(SidecarHooksHangMore, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var h = new HookAttachmentMsg
                {
                    Kind = (HookAttachmentKind)r.ReadByte(),
                    Attached = r.ReadBoolean(),
                    BoatIndex = r.ReadUInt16(),
                    HookId = r.ReadInt32(),
                    HookPrefab = r.ReadInt32(),
                    ItemId = r.ReadInt32(),
                    ItemPrefab = r.ReadInt32(),
                };
                string key = $"{(byte)h.Kind}:{h.BoatIndex}:{h.HookId}:{h.ItemId}";
                _hooks[key] = h;
            }
        });

        private void SaveBetterPorts() => WriteSidecar(SidecarBetterPorts, w =>
        {
            w.Write(_betterPortsClosed);
        });

        private void LoadBetterPorts() => ReadSidecar(SidecarBetterPorts, r =>
        {
            // Actor occupancy does not survive server restart; persisted dock closed resets safely to false.
            _ = r.ReadBoolean();
            _betterPortsClosed = false;
        });

        private void SaveFinancedCargo() => WriteSidecar(SidecarFinancedCargo, w =>
        {
            w.Write(_hasFinancedCargo);
            w.Write(_financedEnabled);
            w.Write(_financedInstanceIds.Length);
            for (int i = 0; i < _financedInstanceIds.Length; i++)
                w.Write(_financedInstanceIds[i]);
        });

        private void LoadFinancedCargo() => ReadSidecar(SidecarFinancedCargo, r =>
        {
            _hasFinancedCargo = r.ReadBoolean();
            _financedEnabled = r.ReadBoolean();
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            _financedInstanceIds = new int[count];
            for (int i = 0; i < count; i++)
                _financedInstanceIds[i] = r.ReadInt32();
        });

        private void SaveOfficeState() => WriteSidecar(SidecarOfficeState, w =>
        {
            byte[] data = _officeData ?? Array.Empty<byte>();
            w.Write(data.Length);
            if (data.Length > 0) w.Write(data);
        });

        private void LoadOfficeState() => ReadSidecar(SidecarOfficeState, r =>
        {
            int len = ReadBoundedCount(r, OfficeStateMsg.MaxBytes);
            _officeData = len > 0 ? r.ReadBytes(len) : null;
        });

        private void SaveMarket() => WriteSidecar(SidecarMarket, w =>
        {
            var msg = BuildMarketSnapshotMsg(0u);
            var writer = new NetDataWriter();
            msg.WriteState(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
            for (int i = 0; i < 4; i++) w.Write(_marketFxCargo[i]);
            for (int i = 0; i < 4; i++) w.Write(_marketFxShops[i]);
        });

        private void LoadMarket() => ReadSidecar(SidecarMarket, r =>
        {
            int len = ReadBoundedCount(r, 2 * 1024 * 1024);
            byte[] bytes = r.ReadBytes(len);
            var msg = new EconomyStateMsg();
            msg.ReadState(new NetDataReader(bytes));
            _hasMarket = true;
            _marketVanillaStock = msg.VanillaStock;
            _marketHasFx = msg.HasFx;
            _marketFxDay = msg.FxDay;
            _marketRates = msg.Rates ?? Array.Empty<double>();
            _marketBasis = msg.Basis ?? Array.Empty<double>();
            _marketSmooth = msg.Smooth ?? Array.Empty<double>();
            _marketCloses = msg.Closes ?? Array.Empty<double>();
            _marketHasDemand = msg.HasDemand;
            _marketEvents = msg.Events ?? Array.Empty<MarketEvent>();
            InvalidateQuotes(_marketRevision);
            _marketPorts.Clear();
            if (msg.Ports != null)
            {
                for (int i = 0; i < msg.Ports.Length; i++)
                    _marketPorts[msg.Ports[i].Port] = CloneMarketPort(msg.Ports[i]);
            }
            if (r.BaseStream.Position + 8 * sizeof(double) <= r.BaseStream.Length)
            {
                for (int i = 0; i < 4; i++)
                {
                    double v = r.ReadDouble();
                    _marketFxCargo[i] = IsFinite(v) ? v : 0.0;
                }
                for (int i = 0; i < 4; i++)
                {
                    double v = r.ReadDouble();
                    _marketFxShops[i] = IsFinite(v) ? v : 0.0;
                }
            }
            _compatEconomyRevision++;
        });

        private void SaveSailDamage() => WriteSidecar(SidecarSailDamage, w =>
        {
            w.Write(_sailDamage.Count);
            foreach (var kv in _sailDamage)
            {
                w.Write(kv.Key);
                for (int i = 0; i < SailDamageEntry.ValueCount; i++) w.Write(kv.Value[i]);
            }
        });

        private void LoadSailDamage() => ReadSidecar(SidecarSailDamage, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                string key = r.ReadString();
                var vals = new float[SailDamageEntry.ValueCount];
                bool valid = !string.IsNullOrEmpty(key);
                for (int j = 0; j < SailDamageEntry.ValueCount; j++)
                {
                    vals[j] = r.ReadSingle();
                    if (!IsFinite(vals[j]) || vals[j] < 0f || vals[j] > 1f) valid = false;
                }
                if (valid) _sailDamage[key] = vals;
            }
        });

        private void SavePlayerHomes() => WriteSidecar(SidecarPlayerHome, w =>
        {
            w.Write(_hasPlayerHomeBaseline);
            w.Write(_playerHomes.Count);
            foreach (string id in _playerHomes) w.Write(id);
        });

        private void LoadPlayerHomes() => ReadSidecar(SidecarPlayerHome, r =>
        {
            _hasPlayerHomeBaseline = r.ReadBoolean();
            int count = ReadBoundedCount(r, PlayerHomeStateMsg.MaxIds);
            for (int i = 0; i < count; i++)
            {
                string id = r.ReadString();
                if (!string.IsNullOrEmpty(id)) _playerHomes.Add(id);
            }
        });

        private void SaveTarps() => WriteSidecar(SidecarTarps, w =>
        {
            w.Write(_tarpPayload ?? "");
        });

        private void LoadTarps() => ReadSidecar(SidecarTarps, r =>
        {
            string s = r.ReadString();
            if (!string.IsNullOrEmpty(s) && TarpStateMsg.Fits(s)) _tarpPayload = s;
        });

        private void SaveAlarmClocks() => WriteSidecar(SidecarAlarmClock, w =>
        {
            w.Write(_alarmClocks.Count);
            foreach (var c in _alarmClocks.Values)
            {
                w.Write(c.InstanceId);
                w.Write(c.PrefabIndex);
                w.Write(c.Minute);
                w.Write(c.Enabled);
                w.Write(c.NextDue);
                w.Write(c.Cycle);
            }
        });

        private void LoadAlarmClocks() => ReadSidecar(SidecarAlarmClock, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var c = new AlarmClockStateMsg
                {
                    Action = AlarmClockAction.Setting,
                    InstanceId = r.ReadInt32(),
                    PrefabIndex = r.ReadInt32(),
                    Minute = r.ReadInt32(),
                    Enabled = r.ReadBoolean(),
                    NextDue = r.ReadDouble(),
                    Cycle = r.ReadUInt32(),
                };
                if (c.InstanceId > 0 && IsFinite(c.NextDue))
                    _alarmClocks[c.InstanceId] = c;
            }
        });

        private void SaveClothesline() => WriteSidecar(SidecarClothesline, w =>
        {
            ClotheslineStateMsg msg = null;
            if (!TryGetBubbleOrFallback(_clotheslineByBubble, _latestClotheslineBubbleId, out msg))
            {
                foreach (var v in _clotheslineByBubble.Values) { msg = v; break; }
            }
            msg = msg ?? new ClotheslineStateMsg();
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void LoadClothesline() => ReadSidecar(SidecarClothesline, r =>
        {
            int len = ReadBoundedCount(r, 1024 * 1024);
            byte[] bytes = r.ReadBytes(len);
            var msg = new ClotheslineStateMsg();
            msg.Deserialize(new NetDataReader(bytes));
            _clotheslineByBubble[0u] = msg;
        });

        private void SaveSoupMugs() => WriteSidecar(SidecarSoupMug, w =>
        {
            w.Write(_soupMugs.Count);
            foreach (var m in _soupMugs.Values)
            {
                w.Write(m.InstanceId);
                w.Write(m.FoodPerUnit);
                w.Write(m.VitPerUnit);
                w.Write(m.ProtPerUnit);
                w.Write(m.Heat);
                w.Write(m.Spoil);
            }
        });

        private void LoadSoupMugs() => ReadSidecar(SidecarSoupMug, r =>
        {
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < count; i++)
            {
                var m = new SoupMugStateMsg
                {
                    InstanceId = r.ReadInt32(),
                    FoodPerUnit = r.ReadSingle(),
                    VitPerUnit = r.ReadSingle(),
                    ProtPerUnit = r.ReadSingle(),
                    Heat = r.ReadSingle(),
                    Spoil = r.ReadSingle(),
                };
                if (m.InstanceId != 0 && IsFinite(m.FoodPerUnit) && IsFinite(m.VitPerUnit) &&
                    IsFinite(m.ProtPerUnit) && IsFinite(m.Heat) && IsFinite(m.Spoil))
                    _soupMugs[m.InstanceId] = m;
            }
        });

        private void SaveLeopard() => WriteSidecar(SidecarLeopard, w =>
        {
            LeopardBubbleState state = null;
            if (!TryGetBubbleOrFallback(_leopardByBubble, _latestLeopardBubbleId, out state))
            {
                foreach (var v in _leopardByBubble.Values) { state = v; break; }
            }
            var snap = state != null ? BuildLeopardSnapshot(state) : new LeopardStateMsg { Kind = LeopardEventKind.Snapshot };
            var writer = new NetDataWriter();
            snap.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void LoadLeopard() => ReadSidecar(SidecarLeopard, r =>
        {
            int len = ReadBoundedCount(r, 65536);
            byte[] bytes = r.ReadBytes(len);
            var snap = new LeopardStateMsg();
            snap.Deserialize(new NetDataReader(bytes));
            var state = new LeopardBubbleState { Snapshot = snap };
            state.Gunports[0] = (snap.Index & 1) != 0;
            state.Gunports[1] = (snap.Index & 2) != 0;
            state.Gunports[2] = (snap.Index & 4) != 0;
            state.Cutter = new LeopardStateMsg
            {
                Kind = LeopardEventKind.CutterState,
                Flag = snap.Flag,
                X = snap.X, Y = snap.Y, Z = snap.Z,
                Rx = snap.Rx, Ry = snap.Ry, Rz = snap.Rz, Rw = snap.Rw,
            };
            _leopardByBubble[0u] = state;
        });

        private void SaveClimate() => WriteSidecar(SidecarClimate, w =>
        {
            var msg = _climateState ?? new ClimateStateMsg();
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void LoadClimate() => ReadSidecar(SidecarClimate, r =>
        {
            int len = ReadBoundedCount(r, 128 * 1024);
            byte[] bytes = r.ReadBytes(len);
            var msg = new ClimateStateMsg();
            msg.Deserialize(new NetDataReader(bytes));
            _climateState = msg;
        });

        private void SaveEconomicEvents() => WriteSidecar(SidecarEconomicEvents, w =>
        {
            w.Write(_economicEventsRevision);
            w.Write(_economicEvents.Count);
            foreach (var e in _economicEvents.Values)
            {
                w.Write(e.Port);
                w.Write(e.Event);
                w.Write(e.StartDay);
                w.Write(e.EndDay);
            }
        });

        private void LoadEconomicEvents() => ReadSidecar(SidecarEconomicEvents, r =>
        {
            _economicEventsRevision = r.ReadUInt32();
            int count = ReadBoundedCount(r, 512);
            for (int i = 0; i < count; i++)
            {
                var e = new EconomicEventEntry
                {
                    Port = r.ReadInt32(),
                    Event = r.ReadInt32(),
                    StartDay = r.ReadInt32(),
                    EndDay = r.ReadInt32(),
                };
                _economicEvents[e.Port] = e;
            }
            _compatEconomyRevision++;
        });

        internal ulong CompatEconomyRevision => _compatEconomyRevision;

        internal void PopulateEconomySnapshot(
            out EconomySourceFlags flags,
            out int fxDay,
            out double[] rates,
            out double[] closes,
            out List<PortMarketWorldSnapshot> livePorts,
            out DemandEventWorldSnapshot[] demandEvents,
            out RegionalEventWorldSnapshot[] regionalEvents)
        {
            flags = EconomySourceFlags.None;
            fxDay = 0;
            rates = Array.Empty<double>();
            closes = Array.Empty<double>();
            livePorts = new List<PortMarketWorldSnapshot>(_marketPorts.Count);
            demandEvents = Array.Empty<DemandEventWorldSnapshot>();
            regionalEvents = Array.Empty<RegionalEventWorldSnapshot>();

            if (_hasMarket)
            {
                flags |= _marketVanillaStock ? EconomySourceFlags.VanillaTradeBook : EconomySourceFlags.EconomyOverhaul;
                if (_marketHasFx)
                {
                    fxDay = _marketFxDay;
                    rates = _marketRates != null ? (double[])_marketRates.Clone() : Array.Empty<double>();
                    closes = _marketCloses != null ? (double[])_marketCloses.Clone() : Array.Empty<double>();
                }
                foreach (var kv in _marketPorts)
                {
                    MarketPort mp = kv.Value;
                    _quotes.TryGetValue(mp.Port, out var entry);
                    var buys = new int[4][];
                    var sells = new int[4][];
                    var times = new long[4];
                    for (int c = 0; c < 4; c++)
                    {
                        var price = entry.Prices?[c];
                        if (price == null || price.MarketRevision < _currencyQuoteFloors[c])
                        {
                            buys[c] = sells[c] = Array.Empty<int>();
                            continue;
                        }
                        buys[c] = (int[])price.Buy.Clone();
                        sells[c] = (int[])price.Sell.Clone();
                        times[c] = entry.ReceivedUtcMs[c];
                    }
                    int local = entry.LocalCurrency;
                    var book = entry.Prices?[local] as TradeBookQuotesMsg;
                    livePorts.Add(new PortMarketWorldSnapshot
                    {
                        PortIndex = mp.Port,
                        QuoteUtcMs = times[local],
                        QuoteCurrencyIndex = entry.Prices == null ? -1 : local,
                        BuyPrices = (int[])buys[local].Clone(),
                        SellPrices = (int[])sells[local].Clone(),
                        AvailableToBuy = book == null ? Array.Empty<int>() : (int[])book.Available.Clone(),
                        AllowsConversion = entry.AllowsConversion,
                        CurrencyBuys = buys,
                        CurrencySells = sells,
                        CurrencyQuoteTimes = times,
                        Bonus = mp.Bonus,
                        Supply = mp.Supply != null ? (float[])mp.Supply.Clone() : Array.Empty<float>(),
                        PortRevision = 0u,
                        DatabaseGoods = Array.Empty<MarketGoodsDto>(),
                    });
                }
                if (_marketHasDemand && _marketEvents != null && _marketEvents.Length > 0)
                {
                    demandEvents = new DemandEventWorldSnapshot[_marketEvents.Length];
                    for (int i = 0; i < _marketEvents.Length; i++)
                    {
                        MarketEvent ev = _marketEvents[i];
                        demandEvents[i] = new DemandEventWorldSnapshot
                        {
                            EventId = ev.Id,
                            DemandPort = ev.Demand,
                            ProducerPort = ev.Producer,
                            GoodIndex = ev.Good,
                            StartDay = ev.StartDay,
                            Amount = ev.Amount,
                            Added = ev.Added,
                        };
                    }
                }
            }

            if (_economicEvents.Count > 0)
            {
                flags |= EconomySourceFlags.EconomicEvents;
                regionalEvents = new RegionalEventWorldSnapshot[_economicEvents.Count];
                int idx = 0;
                foreach (var kv in _economicEvents)
                {
                    EconomicEventEntry ev = kv.Value;
                    regionalEvents[idx++] = new RegionalEventWorldSnapshot
                    {
                        PortIndex = ev.Port,
                        EventCode = ev.Event,
                        StartDay = ev.StartDay,
                        EndDay = ev.EndDay,
                    };
                }
            }
        }

        private void SaveEncounters() => WriteSidecar(SidecarEncounters, w =>
        {
            var list = new List<EncounterStateMsg>(3 + _encounterSpawns.Count);
            if (TryGetBubbleOrFallback(_encountersByBubble, _latestEncounterBubbleId, out EncounterBubbleState enc))
            {
                if (enc.Fog != null) list.Add(enc.Fog);
                if (enc.Bonanza != null) list.Add(enc.Bonanza);
                if (enc.Storm != null) list.Add(enc.Storm);
            }
            for (int i = 0; i < _encounterSpawns.Count; i++) list.Add(_encounterSpawns[i].Msg);

            w.Write(list.Count);
            var writer = new NetDataWriter();
            for (int i = 0; i < list.Count; i++)
            {
                writer.Reset();
                list[i].Serialize(writer);
                w.Write(writer.Length);
                w.Write(writer.Data, 0, writer.Length);
            }
        });

        private void LoadEncounters() => ReadSidecar(SidecarEncounters, r =>
        {
            int count = ReadBoundedCount(r, MaxActiveEntities + 8);
            EncounterBubbleState fallback = null;
            for (int i = 0; i < count; i++)
            {
                int len = ReadBoundedCount(r, 4096);
                byte[] bytes = r.ReadBytes(len);
                var msg = new EncounterStateMsg();
                msg.Deserialize(new NetDataReader(bytes));
                switch (msg.Kind)
                {
                    case EncounterSyncKind.DenseFog:
                        (fallback ?? (fallback = new EncounterBubbleState())).Fog = msg;
                        break;
                    case EncounterSyncKind.FishingBonanza:
                        (fallback ?? (fallback = new EncounterBubbleState())).Bonanza = msg;
                        break;
                    case EncounterSyncKind.IntenseStorm:
                        if (msg.Index > 0 && msg.Index <= 2)
                            (fallback ?? (fallback = new EncounterBubbleState())).Storm = msg;
                        break;
                    case EncounterSyncKind.WreckageSpawn:
                    case EncounterSyncKind.WhaleSpawn:
                        _encounterSpawns.Add(new EncounterStoredEntry { BubbleId = 0u, Msg = msg });
                        break;
                }
            }
            if (fallback != null) _encountersByBubble[0u] = fallback;
        });

        private void SaveFishingBoats() => WriteSidecar(SidecarFishingBoats, w =>
        {
            var msg = _fishingBoats ?? new FishingBoatStateMsg();
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
        });

        private void LoadFishingBoats() => ReadSidecar(SidecarFishingBoats, r =>
        {
            int len = ReadBoundedCount(r, 128 * 1024);
            byte[] bytes = r.ReadBytes(len);
            var msg = new FishingBoatStateMsg();
            msg.Deserialize(new NetDataReader(bytes));
            _fishingBoats = msg;
        });

        private void SavePet() => WriteSidecar(SidecarPet, w =>
        {
            byte[] data = null;
            if (!TryGetBubbleOrFallback(_petWorldByBubble, _latestPetBubbleId, out data))
            {
                foreach (var v in _petWorldByBubble.Values) { data = v; break; }
            }
            data = data ?? Array.Empty<byte>();
            w.Write(data.Length);
            if (data.Length > 0) w.Write(data);
            byte[] dogWorld = _petDogPurchaseWorldData ?? Array.Empty<byte>();
            w.Write(dogWorld.Length);
            if (dogWorld.Length > 0) w.Write(dogWorld);
        });

        private void LoadPet() => ReadSidecar(SidecarPet, r =>
        {
            int len = ReadBoundedCount(r, PetMessage.MaxBytes);
            if (len > 0) _petWorldByBubble[0u] = r.ReadBytes(len);
            if (r.BaseStream.Position + 4 <= r.BaseStream.Length)
            {
                int dogLen = ReadBoundedCount(r, PetMessage.MaxBytes);
                _petDogPurchaseWorldData = dogLen > 0 ? r.ReadBytes(dogLen) : null;
            }
        });

        private void SavePaintings() => WriteSidecar(SidecarPaintings, w =>
        {
            w.Write(_paintings.Count);
            var writer = new NetDataWriter();
            foreach (var p in _paintings.Values)
            {
                writer.Reset();
                p.Serialize(writer);
                w.Write(writer.Length);
                w.Write(writer.Data, 0, writer.Length);
            }

            var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _paintings.Values)
            {
                if (p.HasPicture && p.ImageHash != null && p.ImageHash.Length == PaintingImageChunkMsg.HashBytes)
                    referencedHashes.Add(HashToHex(p.ImageHash));
            }
            var toSave = new List<StoredPaintingImage>();
            foreach (string hex in _paintingImageLru)
            {
                if (referencedHashes.Contains(hex) && _paintingImages.TryGetValue(hex, out StoredPaintingImage img))
                    toSave.Add(img);
            }
            w.Write(toSave.Count);
            for (int i = 0; i < toSave.Count; i++)
            {
                StoredPaintingImage img = toSave[i];
                w.Write(img.Hash.Length);
                w.Write(img.Hash, 0, img.Hash.Length);
                w.Write((byte)img.Format);
                w.Write(img.Bytes.Length);
                w.Write(img.Bytes, 0, img.Bytes.Length);
            }
        });

        private void LoadPaintings() => ReadSidecar(SidecarPaintings, r =>
        {
            int stateCount = ReadBoundedCount(r, MaxEntriesPerMap);
            for (int i = 0; i < stateCount; i++)
            {
                int len = ReadBoundedCount(r, 1024);
                byte[] bytes = r.ReadBytes(len);
                var msg = new PaintingStateMsg();
                msg.Deserialize(new NetDataReader(bytes));
                if (msg.InstanceId > 0)
                    _paintings[msg.InstanceId] = msg;
            }
            int imageCount = ReadBoundedCount(r, MaxStoredPaintingImages);
            for (int i = 0; i < imageCount; i++)
            {
                int hashLen = ReadBoundedCount(r, PaintingImageChunkMsg.HashBytes);
                if (hashLen != PaintingImageChunkMsg.HashBytes)
                    throw new InvalidDataException("Invalid painting hash length.");
                byte[] hash = r.ReadBytes(hashLen);
                PaintingImageFormat fmt = (PaintingImageFormat)r.ReadByte();
                int dataLen = ReadBoundedCount(r, PaintingImageChunkMsg.MaxImageBytes);
                if (dataLen < 1)
                    throw new InvalidDataException("Empty painting image payload.");
                byte[] data = r.ReadBytes(dataLen);
                byte[] actualHash = ComputeSha256(data);
                if (!HashesEqual(actualHash, hash))
                    continue;
                string hex = HashToHex(hash);
                if (!_paintingImages.ContainsKey(hex))
                {
                    _paintingImages[hex] = new StoredPaintingImage
                    {
                        Hex = hex,
                        Hash = hash,
                        Format = fmt,
                        Bytes = data,
                    };
                    _paintingImageTotalBytes += data.Length;
                    _paintingImageLru.Add(hex);
                }
            }
        });

        private static RadioStateMsg CloneRadioState(RadioStateMsg src)
        {
            var devices = new RadioDeviceEntry[src.Devices != null ? src.Devices.Length : 0];
            for (int i = 0; i < devices.Length; i++)
            {
                RadioDeviceEntry d = src.Devices[i];
                devices[i] = new RadioDeviceEntry
                {
                    InstanceId = d.InstanceId,
                    Flags = d.Flags,
                    Volume = d.Volume,
                    LocalVolume = d.LocalVolume,
                    Bass = d.Bass,
                    StackedKinds = d.StackedKinds != null ? (byte[])d.StackedKinds.Clone() : Array.Empty<byte>(),
                };
            }
            return new RadioStateMsg
            {
                ActiveRadioId = src.ActiveRadioId,
                Title = src.Title ?? "",
                Artist = src.Artist ?? "",
                Album = src.Album ?? "",
                Devices = devices,
            };
        }

        private static PaintingStateMsg ClonePaintingState(PaintingStateMsg src) => new PaintingStateMsg
        {
            InstanceId = src.InstanceId,
            PrefabIndex = src.PrefabIndex,
            HasPicture = src.HasPicture,
            ImageHash = src.ImageHash != null ? (byte[])src.ImageHash.Clone() : Array.Empty<byte>(),
            Format = src.Format,
            FitMode = src.FitMode,
            Background = src.Background ?? "",
            Rotation = src.Rotation,
            Filter = src.Filter,
        };

        // Small pure helpers

        private static void AddBaseline(List<ModCompatBaselineItem> list, INetMessage msg)
        {
            list.Add(new ModCompatBaselineItem
            {
                Channel = PeerExt.ChannelFor(msg.Type),
                Delivery = DeliveryMethod.ReliableOrdered,
                Message = msg,
            });
        }

        private EconomyStateMsg BuildMarketSnapshotMsg(uint ackSeq)
        {
            var ports = new MarketPort[_marketPorts.Count];
            int idx = 0;
            foreach (var p in _marketPorts.Values) ports[idx++] = CloneMarketPort(p);
            return new EconomyStateMsg
            {
                AckSeq = ackSeq,
                MarketRevision = _marketRevision,
                VanillaStock = _marketVanillaStock,
                HasFx = _marketHasFx,
                FxDay = _marketFxDay,
                Rates = (double[])_marketRates.Clone(),
                Basis = (double[])_marketBasis.Clone(),
                Smooth = (double[])_marketSmooth.Clone(),
                Closes = (double[])_marketCloses.Clone(),
                HasDemand = _marketHasDemand,
                Events = (MarketEvent[])_marketEvents.Clone(),
                Ports = ports,
            };
        }

        private static bool HasLeopardState(LeopardBubbleState state) =>
            state != null && (state.Snapshot != null || state.Cutter != null || state.Gunports.Count > 0);

        private static LeopardStateMsg BuildLeopardSnapshot(LeopardBubbleState state)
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
            };
        }

        private bool HasEncountersForBubble(uint bubbleId)
        {
            if (TryGetBubbleOrFallback(_encountersByBubble, bubbleId, out EncounterBubbleState enc) &&
                (enc.Fog != null || enc.Bonanza != null || enc.Storm != null))
            {
                return true;
            }
            for (int i = 0; i < _encounterSpawns.Count; i++)
            {
                uint b = _encounterSpawns[i].BubbleId;
                if (bubbleId == 0u || b == 0u || b == bubbleId) return true;
            }
            return false;
        }

        private static bool NormalizeCapabilities(
            ModCapabilityEntry[] raw,
            out Dictionary<string, ModCapabilityEntry> byGuid,
            out List<ModCapabilityEntry> list,
            out string error)
        {
            byGuid = new Dictionary<string, ModCapabilityEntry>(StringComparer.OrdinalIgnoreCase);
            list = new List<ModCapabilityEntry>();
            error = "";
            if (raw == null || raw.Length == 0) return true;
            if (raw.Length > HelloExtMsg.MaxCapabilities)
            {
                error = "Too many capabilities reported.";
                return false;
            }

            for (int i = 0; i < raw.Length; i++)
            {
                ModCapabilityEntry entry = raw[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.Guid)) continue;
                string guid = entry.Guid.Trim();
                if (guid.Length > 256)
                {
                    error = "Reported mod GUID exceeds length limit.";
                    return false;
                }
                string version = (entry.Version ?? "").Trim();
                ulong clampedFlags = (ulong)ModCapabilityMap.ClampClientFlags(guid, entry.FeatureFlags);
                var copy = new ModCapabilityEntry
                {
                    Guid = guid,
                    Version = version,
                    FeatureFlags = clampedFlags,
                };
                if (byGuid.TryGetValue(guid, out ModCapabilityEntry prev))
                {
                    if (!string.Equals(prev.Version, copy.Version, StringComparison.OrdinalIgnoreCase) ||
                        prev.FeatureFlags != copy.FeatureFlags)
                    {
                        error = $"Conflicting duplicate mod capability entry for {guid}.";
                        return false;
                    }
                    continue;
                }
                byGuid[guid] = copy;
                list.Add(copy);
            }

            list.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
            return true;
        }

        private static void ParseRequiredSpec(string spec, out string guid, out string version)
        {
            string trimmed = spec.Trim();
            int split = trimmed.IndexOf('@');
            if (split < 0) split = trimmed.IndexOf('=');
            if (split > 0 && split + 1 < trimmed.Length)
            {
                guid = trimmed.Substring(0, split).Trim();
                version = trimmed.Substring(split + 1).Trim();
                if (string.IsNullOrEmpty(version)) version = null;
                return;
            }
            guid = trimmed;
            version = null;
        }

        private static ModCapabilityEntry[] CloneCapabilities(IReadOnlyList<ModCapabilityEntry> src)
        {
            if (src == null || src.Count == 0) return Array.Empty<ModCapabilityEntry>();
            var copy = new ModCapabilityEntry[src.Count];
            for (int i = 0; i < src.Count; i++)
            {
                ModCapabilityEntry e = src[i];
                copy[i] = new ModCapabilityEntry
                {
                    Guid = e?.Guid ?? "",
                    Version = e?.Version ?? "",
                    FeatureFlags = e != null ? e.FeatureFlags : 0UL,
                };
            }
            return copy;
        }

        private static bool ValidateEconomyStateMsg(EconomyStateMsg msg)
        {
            if (msg.HasFx &&
                (!AreDoublesFinite(msg.Rates) || !AreDoublesFinite(msg.Basis) ||
                 !AreDoublesFinite(msg.Smooth) || !AreDoublesFinite(msg.Closes)))
                return false;

            if (msg.HasDemand && msg.Events != null)
            {
                if (msg.Events.Length > EconomyStateMsg.MaxEvents) return false;
                for (int i = 0; i < msg.Events.Length; i++)
                    if (!IsFinite(msg.Events[i].Amount) || !IsFinite(msg.Events[i].Added)) return false;
            }

            if (msg.Ports != null)
            {
                if (msg.Ports.Length > EconomyStateMsg.MaxPorts) return false;
                for (int i = 0; i < msg.Ports.Length; i++)
                {
                    MarketPort p = msg.Ports[i];
                    if (float.IsInfinity(p.Bonus)) return false;
                    if (p.Supply != null)
                    {
                        if (p.Supply.Length > EconomyStateMsg.MaxGoods) return false;
                        for (int g = 0; g < p.Supply.Length; g++)
                            if (!IsFinite(p.Supply[g])) return false;
                    }
                }
            }
            return true;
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
