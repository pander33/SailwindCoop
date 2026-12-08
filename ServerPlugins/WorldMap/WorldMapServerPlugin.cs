using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindWorldMap.ServerPlugin;

public sealed class WorldMapServerPlugin : ISailwindServerPlugin, ISailwindServerEconomyObserver, IServerModEndpoint
{
    public const string MapModGuid = "com.sailwind.worldmap";
    private const ushort AtlasStateKeyId = 1;
    private const ushort AtlasPacketMessageId = 1;
    private const double LeaseActiveWindowSeconds = 25.0;
    private const double LeaseCheckIntervalSeconds = 1.0;
    private const double PositionsWriteIntervalSeconds = 2.0;
    private const double EconomyWriteIntervalSeconds = 5.0;
    private const int MaxTradeFeedEntries = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private ISailwindServerContext? _ctx;
    private uint _modId;
    private string _dataDir = "";
    private string _leasePath = "";
    private string _atlasPath = "";
    private string _positionsPath = "";
    private string _economyPath = "";

    private readonly object _tradeLock = new();
    private readonly List<TradeFeedEntryDto> _recentTrades = new(MaxTradeFeedEntries);
    private ulong _tradeSeq;
    private ulong _lastWrittenTradeSeq = ulong.MaxValue;
    private ulong _lastWrittenEconomyRevision = ulong.MaxValue;

    private double _leaseCheckAccum;
    private double _posWriteAccum;
    private double _ecoWriteAccum;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private bool _viewerActive;
    private bool _forceWriteAll;

    public int TargetServerPluginApiVersion => 2;
    public string PluginGuid => MapModGuid;
    public string DisplayName => "Sailwind World Map & Economy";
    public string Version => "1.0.0";

    public void Initialize(ISailwindServerContext context)
    {
        _ctx = context ?? throw new ArgumentNullException(nameof(context));
        _modId = ModIdHasher.ComputeModId(MapModGuid);
        _dataDir = context.World.GetPluginDataDirectory();
        _leasePath = Path.Combine(_dataDir, "viewer.lease");
        _atlasPath = Path.Combine(_dataDir, "atlas.json");
        _positionsPath = Path.Combine(_dataDir, "positions.json");
        _economyPath = Path.Combine(_dataDir, "economy.json");
        _lastTickUtc = DateTime.UtcNow;

        context.RegisterModEndpoint(MapModGuid, 1, this);

        byte[] atlasBytes = ResolveInitialAtlasBytes();
        WriteFileAtomic(_atlasPath, atlasBytes);

        // Seed baseline snapshots once on startup so the panel renders immediately even before a viewer lease tick.
        FlushSnapshots(forceEconomy: true);
        context.LogInfo("Initialized World Map telemetry dir=" + _dataDir);
    }

    public void Shutdown()
    {
        if (_ctx == null) return;
        FlushSnapshots(forceEconomy: true);
    }

    public void OnServerTick(long serverTick, double deltaSeconds)
    {
        if (_ctx == null) return;

        DateTime nowUtc = DateTime.UtcNow;
        double wallDt = Math.Max(0.0, Math.Min(1.0, (nowUtc - _lastTickUtc).TotalSeconds));
        _lastTickUtc = nowUtc;
        double effectiveDt = Math.Max(Math.Max(0.0, deltaSeconds), wallDt);

        _leaseCheckAccum += effectiveDt;
        if (_leaseCheckAccum >= LeaseCheckIntervalSeconds)
        {
            _leaseCheckAccum = 0.0;
            bool nextActive = CheckLeaseActive(nowUtc);
            if (nextActive && !_viewerActive)
            {
                _forceWriteAll = true;
            }
            _viewerActive = nextActive;
        }

        if (!_viewerActive && !_forceWriteAll)
        {
            return;
        }

        _posWriteAccum += effectiveDt;
        _ecoWriteAccum += effectiveDt;

        bool needPos = _forceWriteAll || _posWriteAccum >= PositionsWriteIntervalSeconds;
        bool needEco = _forceWriteAll || _ecoWriteAccum >= EconomyWriteIntervalSeconds;

        if (!needPos && !needEco)
        {
            return;
        }

        _forceWriteAll = false;
        if (needPos)
        {
            _posWriteAccum = 0.0;
            WritePositionsSnapshot();
        }
        if (needEco)
        {
            _ecoWriteAccum = 0.0;
            WriteEconomySnapshotIfChanged(force: false);
        }
    }

    public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
    public void OnPeerJoined(PeerSessionSnapshot peer) { }
    public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }

    public bool OnConsoleOrAdminCommand(AdminCommandContext cmd)
    {
        if (cmd == null || !string.Equals(cmd.Command, "worldmap", StringComparison.OrdinalIgnoreCase))
            return false;

        string sub = (cmd.Arguments ?? "").Trim().ToLowerInvariant();
        if (sub == "flush")
        {
            WriteFileAtomic(_atlasPath, ResolveInitialAtlasBytes());
            FlushSnapshots(forceEconomy: true);
            cmd.Reply = "World map snapshots flushed to " + _dataDir;
            return true;
        }

        cmd.Reply = string.Format(
            CultureInfo.InvariantCulture,
            "worldmap: dir=\"{0}\" viewerActive={1} ecoRev={2} tradesBuffered={3}",
            _dataDir,
            _viewerActive,
            _lastWrittenEconomyRevision,
            _tradeSeq);
        return true;
    }

    public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();

    public void OnAfterEconomyOpCommitted(EconomyOpCommittedContext op)
    {
        if (op == null || _ctx == null) return;

        string actorName = "";
        foreach (PlayerWorldSnapshot p in _ctx.World.GetPlayers(includeOffline: true))
        {
            if (p.PlayerId == op.PlayerId)
            {
                actorName = p.Name;
                break;
            }
        }

        lock (_tradeLock)
        {
            _tradeSeq++;
            if (_recentTrades.Count >= MaxTradeFeedEntries)
                _recentTrades.RemoveAt(0);
            _recentTrades.Add(new TradeFeedEntryDto
            {
                Seq = _tradeSeq,
                OperationId = op.OperationId,
                UtcMs = op.UtcMs,
                OpKind = op.OpKind.ToString(),
                PlayerName = actorName,
                PortId = op.PortId,
                Amount = op.AmountOrDelta,
                CurrencyIndex = op.CurrencyIndex,
                ItemCount = op.ItemCount,
                BoatIndex = op.TargetBoatIndex,
            });
        }
    }

    public void OnModPacket(PeerSessionSnapshot sender, ushort messageId, byte[] payload, bool reliable)
    {
        if (_ctx == null || messageId != AtlasPacketMessageId || payload == null || payload.Length < 4 || payload.Length > 16384)
            return;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("ports", out JsonElement portsEl) ||
                portsEl.ValueKind != JsonValueKind.Array ||
                portsEl.GetArrayLength() == 0)
            {
                return;
            }

            if (_ctx.State.TryWriteState(
                    _modId,
                    ModStateScope.Global,
                    AtlasStateKeyId,
                    Guid.Empty,
                    0u,
                    "",
                    payload,
                    ModVisibility.Public,
                    ModWritePolicy.ServerPluginOnly,
                    persistent: true,
                    delete: false,
                    out _))
            {
                WriteFileAtomic(_atlasPath, payload);
                _ctx.LogInfo($"Updated custom world atlas ({portsEl.GetArrayLength()} ports) from {sender.PlayerName}.");
            }
        }
        catch (Exception ex)
        {
            _ctx.LogWarning("Rejected invalid atlas packet from " + sender.PlayerName + ": " + ex.Message);
        }
    }

    private byte[] ResolveInitialAtlasBytes()
    {
        if (_ctx != null &&
            _ctx.State.TryGetGlobal(_modId, AtlasStateKeyId, out byte[] stored, out _) &&
            stored is { Length: > 2 and <= 65536 })
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(stored);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("ports", out JsonElement ports) &&
                    ports.ValueKind == JsonValueKind.Array &&
                    ports.GetArrayLength() > 0)
                {
                    return stored;
                }
            }
            catch
            {
                // Fallback to vanilla atlas
            }
        }
        return VanillaSailwindAtlas.BuildDefaultAtlasJsonBytes();
    }

    private bool CheckLeaseActive(DateTime nowUtc)
    {
        try
        {
            if (!File.Exists(_leasePath))
                return false;
            DateTime leaseUtc = File.GetLastWriteTimeUtc(_leasePath);
            double age = (nowUtc - leaseUtc).TotalSeconds;
            return age <= LeaseActiveWindowSeconds;
        }
        catch
        {
            return false;
        }
    }

    private void FlushSnapshots(bool forceEconomy)
    {
        WritePositionsSnapshot();
        WriteEconomySnapshotIfChanged(forceEconomy);
    }

    private void WritePositionsSnapshot()
    {
        if (_ctx == null) return;
        IReadOnlyList<VesselWorldSnapshot> vessels = _ctx.World.GetVessels();
        IReadOnlyList<PlayerWorldSnapshot> players = _ctx.World.GetPlayers(includeOffline: true);
        IReadOnlyList<BubbleWorldSnapshot> bubbles = _ctx.World.GetActiveBubbles();

        var vesselDtos = new List<MapVesselDto>(vessels.Count);
        for (int i = 0; i < vessels.Count; i++)
        {
            VesselWorldSnapshot v = vessels[i];
            vesselDtos.Add(new MapVesselDto
            {
                VesselId = v.VesselId.ToString("N"),
                BoatIndex = v.BoatIndex,
                HullName = v.HullName,
                SimState = v.SimState.ToString(),
                BubbleId = v.BubbleId,
                X = SanitizeCoord(v.X),
                Y = SanitizeCoord(v.Y),
                Z = SanitizeCoord(v.Z),
                HeadingDeg = SanitizeFinite(v.HeadingDeg),
                SpeedMps = SanitizeFinite(v.SpeedMps),
                SpeedKnots = SanitizeFinite(v.SpeedMps * 1.943844f),
                AnchorSet = v.AnchorSet,
                MooredCount = v.MooredCount,
                HullDamage = SanitizeFinite(v.HullDamage),
                WaterLevel = SanitizeFinite(v.WaterLevel),
                Oakum = SanitizeFinite(v.Oakum),
            });
        }

        var playerDtos = new List<MapPlayerDto>(players.Count);
        for (int i = 0; i < players.Count; i++)
        {
            PlayerWorldSnapshot p = players[i];
            playerDtos.Add(new MapPlayerDto
            {
                PlayerId = p.PlayerId.ToString("N"),
                Name = p.Name,
                IsOnline = p.IsOnline,
                NetId = p.NetId,
                BubbleId = p.BubbleId,
                IsBubbleLeader = p.IsBubbleLeader,
                AboardBoatIndex = p.AboardBoatIndex,
                SupportKind = p.SupportKind.ToString(),
                SupportSceneKey = p.SupportSceneKey,
                X = SanitizeCoord(p.X),
                Y = SanitizeCoord(p.Y),
                Z = SanitizeCoord(p.Z),
                Currencies = p.Currencies,
                IsSleeping = p.IsSleeping,
                LastSeenUtcMs = p.LastSeenUtcMs,
            });
        }

        var bubbleDtos = new List<MapBubbleDto>(bubbles.Count);
        for (int i = 0; i < bubbles.Count; i++)
        {
            BubbleWorldSnapshot b = bubbles[i];
            bubbleDtos.Add(new MapBubbleDto
            {
                BubbleId = b.BubbleId,
                LeaderNetId = b.LeaderNetId,
                CentroidX = SanitizeCoord(b.CentroidX),
                CentroidZ = SanitizeCoord(b.CentroidZ),
                MemberNetIds = b.MemberNetIds,
                SimulatedBoatIndices = b.SimulatedBoatIndices,
            });
        }

        var doc = new PositionsSnapshotDto
        {
            SchemaVersion = 1,
            UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            WorldId = _ctx.WorldId,
            ServerTick = _ctx.CurrentServerTick,
            GameDay = _ctx.GameDay,
            TimeOfDay = SanitizeFinite(_ctx.TimeOfDay),
            IsPaused = _ctx.World.IsPaused,
            StartRegion = _ctx.World.StartRegion,
            Vessels = vesselDtos,
            Players = playerDtos,
            Bubbles = bubbleDtos,
        };

        WriteFileAtomic(_positionsPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions));
    }

    private void WriteEconomySnapshotIfChanged(bool force)
    {
        if (_ctx == null) return;
        ulong curEcoRev = _ctx.World.EconomyRevision;
        ulong curTradeSeq;
        lock (_tradeLock) curTradeSeq = _tradeSeq;

        if (!force && curEcoRev == _lastWrittenEconomyRevision && curTradeSeq == _lastWrittenTradeSeq)
            return;

        EconomyWorldSnapshot snap = _ctx.World.GetEconomySnapshot();
        List<TradeFeedEntryDto> tradesCopy;
        lock (_tradeLock)
        {
            tradesCopy = new List<TradeFeedEntryDto>(_recentTrades);
            curTradeSeq = _tradeSeq;
        }

        var portDtos = new List<MapPortEconomyDto>(snap.Ports.Length);
        for (int i = 0; i < snap.Ports.Length; i++)
        {
            PortMarketWorldSnapshot p = snap.Ports[i];
            float[] supply = p.Supply ?? Array.Empty<float>();
            var safeSupply = new double[supply.Length];
            for (int j = 0; j < supply.Length; j++)
                safeSupply[j] = double.IsFinite(supply[j]) ? Math.Round(supply[j], 2) : 0.0;

            var dbGoods = new List<MapDbGoodDto>(p.DatabaseGoods?.Length ?? 0);
            if (p.DatabaseGoods != null)
            {
                for (int g = 0; g < p.DatabaseGoods.Length; g++)
                {
                    MarketGoodsDto dg = p.DatabaseGoods[g];
                    dbGoods.Add(new MapDbGoodDto
                    {
                        GoodId = dg.GoodId,
                        Supply = double.IsFinite(dg.Supply) ? Math.Round(dg.Supply, 2) : 0.0,
                        BasePrice = double.IsFinite(dg.BasePrice) ? Math.Round(dg.BasePrice, 2) : 0.0,
                        CurrentPrice = double.IsFinite(dg.CurrentPrice) ? Math.Round(dg.CurrentPrice, 2) : 0.0,
                    });
                }
            }

            portDtos.Add(new MapPortEconomyDto
            {
                PortIndex = p.PortIndex,
                Bonus = float.IsFinite(p.Bonus) ? Math.Round(p.Bonus, 3) : null,
                PortRevision = p.PortRevision,
                Supply = safeSupply,
                DatabaseGoods = dbGoods,
            });
        }

        var safeRates = new double[snap.CurrencyRates.Length];
        for (int i = 0; i < snap.CurrencyRates.Length; i++)
            safeRates[i] = double.IsFinite(snap.CurrencyRates[i]) ? Math.Round(snap.CurrencyRates[i], 4) : 1.0;

        var safeCloses = new double[snap.CurrencyCloses.Length];
        for (int i = 0; i < snap.CurrencyCloses.Length; i++)
            safeCloses[i] = double.IsFinite(snap.CurrencyCloses[i]) ? Math.Round(snap.CurrencyCloses[i], 4) : 1.0;

        var demandDtos = new List<MapDemandEventDto>(snap.DemandEvents.Length);
        for (int i = 0; i < snap.DemandEvents.Length; i++)
        {
            DemandEventWorldSnapshot ev = snap.DemandEvents[i];
            demandDtos.Add(new MapDemandEventDto
            {
                EventId = ev.EventId,
                DemandPort = ev.DemandPort,
                ProducerPort = ev.ProducerPort,
                GoodIndex = ev.GoodIndex,
                StartDay = ev.StartDay,
                Amount = SanitizeFinite(ev.Amount),
                Added = SanitizeFinite(ev.Added),
            });
        }

        var regionalDtos = new List<MapRegionalEventDto>(snap.RegionalEvents.Length);
        for (int i = 0; i < snap.RegionalEvents.Length; i++)
        {
            RegionalEventWorldSnapshot re = snap.RegionalEvents[i];
            regionalDtos.Add(new MapRegionalEventDto
            {
                PortIndex = re.PortIndex,
                EventCode = re.EventCode,
                StartDay = re.StartDay,
                EndDay = re.EndDay,
            });
        }

        var contractDtos = new List<MapContractDto>(snap.ActiveContracts.Length);
        for (int i = 0; i < snap.ActiveContracts.Length; i++)
        {
            ContractWorldSnapshot c = snap.ActiveContracts[i];
            contractDtos.Add(new MapContractDto
            {
                ContractId = c.ContractId.ToString("N"),
                OriginPortId = c.OriginPortId,
                DestinationPortId = c.DestinationPortId,
                GoodPrefabIndex = c.GoodPrefabIndex,
                GoodCount = c.GoodCount,
                DeliveredCount = c.DeliveredCount,
                TotalPrice = c.TotalPrice,
                CurrencyIndex = c.CurrencyIndex,
                DueDay = c.DueDay,
            });
        }

        var crewDtos = new List<MapCrewDto>(snap.Crews.Length);
        for (int i = 0; i < snap.Crews.Length; i++)
        {
            CrewWorldSnapshot cr = snap.Crews[i];
            crewDtos.Add(new MapCrewDto
            {
                CrewId = cr.CrewId.ToString("N"),
                Name = cr.Name,
                UseSharedTreasury = cr.UseSharedTreasury,
                Treasury = cr.Treasury,
                MemberCount = cr.MemberCount,
                OwnedVessels = cr.OwnedVesselIds.Length,
            });
        }

        var doc = new EconomySnapshotDto
        {
            SchemaVersion = 1,
            UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            EconomyRevision = snap.EconomyRevision,
            Sources = snap.Sources.ToString(),
            FxDay = snap.FxDay,
            CurrencyRates = safeRates,
            CurrencyCloses = safeCloses,
            Ports = portDtos,
            DemandEvents = demandDtos,
            RegionalEvents = regionalDtos,
            ActiveContracts = contractDtos,
            Crews = crewDtos,
            RecentTrades = tradesCopy,
        };

        WriteFileAtomic(_economyPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions));
        _lastWrittenEconomyRevision = curEcoRev;
        _lastWrittenTradeSeq = curTradeSeq;
    }

    private static double SanitizeCoord(float v) => float.IsFinite(v) ? Math.Round(v, 2) : 0.0;
    private static double SanitizeFinite(float v) => float.IsFinite(v) ? Math.Round(v, 3) : 0.0;

    private static void WriteFileAtomic(string path, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(dir);
        string tmp = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private sealed class PositionsSnapshotDto
    {
        public int SchemaVersion { get; init; }
        public long UtcMs { get; init; }
        public string WorldId { get; init; } = "";
        public long ServerTick { get; init; }
        public int GameDay { get; init; }
        public double TimeOfDay { get; init; }
        public bool IsPaused { get; init; }
        public int StartRegion { get; init; }
        public List<MapVesselDto> Vessels { get; init; } = [];
        public List<MapPlayerDto> Players { get; init; } = [];
        public List<MapBubbleDto> Bubbles { get; init; } = [];
    }

    private sealed class MapVesselDto
    {
        public string VesselId { get; init; } = "";
        public ushort BoatIndex { get; init; }
        public string HullName { get; init; } = "";
        public string SimState { get; init; } = "";
        public uint BubbleId { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
        public double HeadingDeg { get; init; }
        public double SpeedMps { get; init; }
        public double SpeedKnots { get; init; }
        public bool AnchorSet { get; init; }
        public int MooredCount { get; init; }
        public double HullDamage { get; init; }
        public double WaterLevel { get; init; }
        public double Oakum { get; init; }
    }

    private sealed class MapPlayerDto
    {
        public string PlayerId { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsOnline { get; init; }
        public uint NetId { get; init; }
        public uint BubbleId { get; init; }
        public bool IsBubbleLeader { get; init; }
        public ushort AboardBoatIndex { get; init; }
        public string SupportKind { get; init; } = "";
        public string SupportSceneKey { get; init; } = "";
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
        public int[] Currencies { get; init; } = new int[4];
        public bool IsSleeping { get; init; }
        public long LastSeenUtcMs { get; init; }
    }

    private sealed class MapBubbleDto
    {
        public uint BubbleId { get; init; }
        public uint LeaderNetId { get; init; }
        public double CentroidX { get; init; }
        public double CentroidZ { get; init; }
        public uint[] MemberNetIds { get; init; } = [];
        public ushort[] SimulatedBoatIndices { get; init; } = [];
    }

    private sealed class EconomySnapshotDto
    {
        public int SchemaVersion { get; init; }
        public long UtcMs { get; init; }
        public ulong EconomyRevision { get; init; }
        public string Sources { get; init; } = "";
        public int FxDay { get; init; }
        public double[] CurrencyRates { get; init; } = [];
        public double[] CurrencyCloses { get; init; } = [];
        public List<MapPortEconomyDto> Ports { get; init; } = [];
        public List<MapDemandEventDto> DemandEvents { get; init; } = [];
        public List<MapRegionalEventDto> RegionalEvents { get; init; } = [];
        public List<MapContractDto> ActiveContracts { get; init; } = [];
        public List<MapCrewDto> Crews { get; init; } = [];
        public List<TradeFeedEntryDto> RecentTrades { get; init; } = [];
    }

    private sealed class MapPortEconomyDto
    {
        public int PortIndex { get; init; }
        public double? Bonus { get; init; }
        public uint PortRevision { get; init; }
        public double[] Supply { get; init; } = [];
        public List<MapDbGoodDto> DatabaseGoods { get; init; } = [];
    }

    private sealed class MapDbGoodDto
    {
        public int GoodId { get; init; }
        public double Supply { get; init; }
        public double BasePrice { get; init; }
        public double CurrentPrice { get; init; }
    }

    private sealed class MapDemandEventDto
    {
        public int EventId { get; init; }
        public short DemandPort { get; init; }
        public short ProducerPort { get; init; }
        public short GoodIndex { get; init; }
        public int StartDay { get; init; }
        public double Amount { get; init; }
        public double Added { get; init; }
    }

    private sealed class MapRegionalEventDto
    {
        public int PortIndex { get; init; }
        public int EventCode { get; init; }
        public int StartDay { get; init; }
        public int EndDay { get; init; }
    }

    private sealed class MapContractDto
    {
        public string ContractId { get; init; } = "";
        public int OriginPortId { get; init; }
        public int DestinationPortId { get; init; }
        public int GoodPrefabIndex { get; init; }
        public int GoodCount { get; init; }
        public int DeliveredCount { get; init; }
        public int TotalPrice { get; init; }
        public int CurrencyIndex { get; init; }
        public int DueDay { get; init; }
    }

    private sealed class MapCrewDto
    {
        public string CrewId { get; init; } = "";
        public string Name { get; init; } = "";
        public bool UseSharedTreasury { get; init; }
        public int[] Treasury { get; init; } = new int[4];
        public int MemberCount { get; init; }
        public int OwnedVessels { get; init; }
    }

    private sealed class TradeFeedEntryDto
    {
        public ulong Seq { get; init; }
        public ulong OperationId { get; init; }
        public long UtcMs { get; init; }
        public string OpKind { get; init; } = "";
        public string PlayerName { get; init; } = "";
        public int PortId { get; init; }
        public long Amount { get; init; }
        public int CurrencyIndex { get; init; }
        public int ItemCount { get; init; }
        public ushort BoatIndex { get; init; }
    }
}
