using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private const double TracksWriteIntervalSeconds = 30.0;
    private const int MaxTradeFeedEntries = 64;
    private const int MaxCrewEvents = 64;
    private const int MaxTrackedVessels = 64;
    private const int MaxTrackPointsPerVessel = 256;
    private const int MaxCargoGroupsPerVessel = 32;
    private const int MaxParentItemWalkDepth = 8;
    private const double TrackMoveDistMeters = 120.0;
    private const long TrackSlowMoveSeconds = 600;
    private const double TrackSlowMoveDistMeters = 25.0;
    private const double TrackTeleportSplitMeters = 8000.0;
    private const int MaxCustomAtlasWireBytes = 16384;
    private const int MaxCustomAtlasDecompressedBytes = 65536;
    private const double MaxTelemetryWindMps = 250.0;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private static readonly Dictionary<int, AtlasGoodDef> GoodsByPrefab = BuildGoodsByPrefab();
    private static readonly HashSet<int> ProvisionPrefabs =
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19,
        201, 202, 206, 213, 214, 216, 224, 228,
    ];

    private ISailwindServerContext? _ctx;
    private uint _modId;
    private string _dataDir = "";
    private string _leasePath = "";
    private string _atlasPath = "";
    private string _customAtlasPath = "";
    private string _positionsPath = "";
    private string _economyPath = "";
    private string _tracksPath = "";

    private readonly object _tradeLock = new();
    private readonly object _crewLock = new();
    private readonly object _tracksLock = new();
    private readonly object _ioLock = new();
    private readonly object _statusLock = new();
    private readonly List<TradeFeedEntryDto> _recentTrades = new(MaxTradeFeedEntries);
    private readonly List<CrewEventDto> _recentCrewEvents = new(MaxCrewEvents);
    private readonly Dictionary<string, VesselTrackBuffer> _tracksByVessel = new(StringComparer.OrdinalIgnoreCase);
    private ulong _tradeSeq;
    private ulong _crewSeq;
    private ulong _lastWrittenTradeSeq = ulong.MaxValue;
    private ulong _lastWrittenCrewSeq = ulong.MaxValue;
    private ulong _lastWrittenCargoDigest = ulong.MaxValue;
    private ulong _lastWrittenEconomyRevision = ulong.MaxValue;
    private ulong _cachedContractsEcoRev = ulong.MaxValue;
    private readonly HashSet<uint> _cachedContractItemIds = new();
    private readonly Dictionary<(Guid CrewId, int PrefabIndex), int> _cachedContractFallbackCounts = new();
    private bool _tracksDirty;
    private DateTime _lastTrackWriteUtc = DateTime.MinValue;

    private double _leaseCheckAccum;
    private double _posWriteAccum;
    private double _ecoWriteAccum;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private volatile bool _viewerActive;
    private volatile bool _hostSupportsBubbleWind = true;
    private volatile bool _hostSupportsItemsV3 = true;
    private volatile bool _hostSupportsContractCargoIds = true;
    private volatile bool _hostSupportsExtendedNames = true;
    private bool _forceWriteAll;

    public int TargetServerPluginApiVersion => 2;
    public string PluginGuid => MapModGuid;
    public string DisplayName => "Sailwind World Map & Economy";
    public string Version => "2.2.0";

    public void Initialize(ISailwindServerContext context)
    {
        _ctx = context ?? throw new ArgumentNullException(nameof(context));
        _modId = ModIdHasher.ComputeModId(MapModGuid);
        _dataDir = context.World.GetPluginDataDirectory();
        _leasePath = Path.Combine(_dataDir, "viewer.lease");
        _atlasPath = Path.Combine(_dataDir, "atlas.json");
        _customAtlasPath = Path.Combine(_dataDir, "custom_atlas.json");
        _positionsPath = Path.Combine(_dataDir, "positions.json");
        _economyPath = Path.Combine(_dataDir, "economy.json");
        _tracksPath = Path.Combine(_dataDir, "tracks.json");
        _lastTickUtc = DateTime.UtcNow;

        context.RegisterModEndpoint(MapModGuid, 1, this);

        byte[] atlasBytes = ResolveInitialAtlasBytes();
        TryWriteFileAtomic(_atlasPath, atlasBytes);

        LoadExistingTracksIfSameWorld();
        TryRegisterCrewObserverV3();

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

        bool forceAll = _forceWriteAll;
        bool needPos = forceAll || _posWriteAccum >= PositionsWriteIntervalSeconds;
        bool needEco = forceAll || _ecoWriteAccum >= EconomyWriteIntervalSeconds;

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
            WriteEconomySnapshotIfChanged(force: forceAll);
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
            TryWriteFileAtomic(_atlasPath, ResolveInitialAtlasBytes());
            FlushSnapshots(forceEconomy: true);
            cmd.Reply = "World map snapshots flushed to " + _dataDir;
            return true;
        }

        if (sub == "reset-atlas")
        {
            bool deleteFailed = false;
            lock (_ioLock)
            {
                try
                {
                    if (File.Exists(_customAtlasPath))
                        File.Delete(_customAtlasPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    deleteFailed = true;
                    _ctx?.LogWarning("WorldMap reset-atlas failed to delete custom_atlas.json: " + ex.Message);
                }
            }
            if (_ctx != null)
            {
                _ctx.State.TryWriteState(
                    _modId,
                    ModStateScope.Global,
                    AtlasStateKeyId,
                    Guid.Empty,
                    0u,
                    "",
                    Array.Empty<byte>(),
                    ModVisibility.Public,
                    ModWritePolicy.ServerPluginOnly,
                    persistent: true,
                    delete: true,
                    out _);
            }
            bool atlasWriteOk = TryWriteFileAtomic(_atlasPath, VanillaSailwindAtlas.BuildDefaultAtlasJsonBytes());
            cmd.Reply = (deleteFailed || !atlasWriteOk)
                ? "World map atlas reset completed with warnings (check server log)."
                : "World map atlas reset to vanilla.";
            return true;
        }

        ulong totalTrades;
        int bufferedTrades;
        lock (_tradeLock)
        {
            totalTrades = _tradeSeq;
            bufferedTrades = _recentTrades.Count;
        }
        ulong ecoRev;
        lock (_statusLock)
        {
            ecoRev = _lastWrittenEconomyRevision;
        }

        cmd.Reply = string.Format(
            CultureInfo.InvariantCulture,
            "worldmap: dir=\"{0}\" viewerActive={1} ecoRev={2} tradesTotal={3} tradesBuffered={4}",
            _dataDir,
            _viewerActive,
            ecoRev,
            totalTrades,
            bufferedTrades);
        return true;
    }

    public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();

    private void TryRegisterCrewObserverV3()
    {
        if (_ctx == null) return;
        try
        {
            V3Hooks.TryRegisterCrewObserver(_ctx, this);
        }
        catch (Exception ex) when (ex is MissingMethodException or MissingFieldException or TypeLoadException)
        {
            _ctx.LogWarning("WorldMap skipped optional API v3 crew observer registration: " + ex.Message);
        }
    }

    internal void RecordCrewEvent(
        Guid playerId,
        string? prePlayerName,
        Guid previousCrewId,
        string? preOldCrewName,
        Guid newCrewId,
        string? preNewCrewName,
        string? reason)
    {
        if (_ctx == null) return;

        string playerName = prePlayerName ?? "";
        string oldCrewName = preOldCrewName ?? "";
        string newCrewName = preNewCrewName ?? "";

        try
        {
            if (string.IsNullOrEmpty(playerName))
            {
                foreach (PlayerWorldSnapshot p in _ctx.World.GetPlayers(includeOffline: true))
                {
                    if (p.PlayerId == playerId)
                    {
                        playerName = p.Name ?? "";
                        break;
                    }
                }
            }

            if ((previousCrewId != Guid.Empty && string.IsNullOrEmpty(oldCrewName)) ||
                (newCrewId != Guid.Empty && string.IsNullOrEmpty(newCrewName)))
            {
                EconomyWorldSnapshot eco = _ctx.World.GetEconomySnapshot();
                for (int i = 0; i < eco.Crews.Length; i++)
                {
                    CrewWorldSnapshot cr = eco.Crews[i];
                    if (string.IsNullOrEmpty(oldCrewName) && cr.CrewId == previousCrewId)
                        oldCrewName = cr.Name ?? "";
                    if (string.IsNullOrEmpty(newCrewName) && cr.CrewId == newCrewId)
                        newCrewName = cr.Name ?? "";
                }
            }
        }
        catch
        {
            // Keep pre-captured/raw IDs if live lookup is unavailable during shutdown
        }

        string oldIdStr = previousCrewId == Guid.Empty ? "" : previousCrewId.ToString("N");
        string newIdStr = newCrewId == Guid.Empty ? "" : newCrewId.ToString("N");

        lock (_crewLock)
        {
            _crewSeq++;
            if (_recentCrewEvents.Count >= MaxCrewEvents)
                _recentCrewEvents.RemoveAt(0);
            _recentCrewEvents.Add(new CrewEventDto
            {
                Seq = _crewSeq,
                UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PlayerId = playerId.ToString("N"),
                PlayerName = TruncateClean(playerName, 48),
                OldCrewId = oldIdStr,
                OldCrewName = TruncateClean(oldCrewName, 48),
                NewCrewId = newIdStr,
                NewCrewName = TruncateClean(newCrewName, 48),
                Reason = TruncateClean(reason ?? "", 32),
            });
        }
    }

    public void OnAfterEconomyOpCommitted(EconomyOpCommittedContext op)
    {
        if (op == null || _ctx == null) return;

        string actorName = op.PlayerName ?? "";
        if (string.IsNullOrEmpty(actorName) && op.PlayerId != Guid.Empty)
        {
            foreach (PlayerWorldSnapshot p in _ctx.World.GetPlayers(includeOffline: true))
            {
                if (p.PlayerId == op.PlayerId)
                {
                    actorName = p.Name;
                    break;
                }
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
        if (_ctx == null || sender == null || messageId != AtlasPacketMessageId || payload == null || payload.Length < 4 || payload.Length > MaxCustomAtlasWireBytes)
            return;

        if (!reliable)
        {
            _ctx.LogWarning("Rejected unreliable atlas packet from " + sender.PlayerName + ".");
            return;
        }

        if (!sender.IsBubbleLeader)
        {
            _ctx.LogWarning("Rejected non-leader custom atlas update from " + sender.PlayerName + ".");
            return;
        }

        try
        {
            byte[] jsonPayload = payload;
            if (payload.Length >= 2 && payload[0] == 0x1F && payload[1] == 0x8B)
            {
                byte[]? inflated = TryDecompressGzip(payload, MaxCustomAtlasDecompressedBytes);
                if (inflated == null || inflated.Length < 4)
                {
                    _ctx.LogWarning("Rejected corrupt or oversized compressed atlas packet from " + sender.PlayerName + ".");
                    return;
                }
                jsonPayload = inflated;
            }

            if (!TrySanitizeAtlasDocument(jsonPayload, out byte[] canonicalBytes, out int portCount))
            {
                _ctx.LogWarning("Rejected invalid atlas schema from " + sender.PlayerName + ".");
                return;
            }

            TryWriteFileAtomic(_customAtlasPath, canonicalBytes);
            TryWriteFileAtomic(_atlasPath, canonicalBytes);

            byte[]? storedPayload = CompressAtlasIfFits(canonicalBytes, 7900);
            if (storedPayload != null)
            {
                _ctx.State.TryWriteState(
                    _modId,
                    ModStateScope.Global,
                    AtlasStateKeyId,
                    Guid.Empty,
                    0u,
                    "",
                    storedPayload,
                    ModVisibility.Public,
                    ModWritePolicy.ServerPluginOnly,
                    persistent: true,
                    delete: false,
                    out _);
            }
            else
            {
                _ctx.State.TryWriteState(
                    _modId,
                    ModStateScope.Global,
                    AtlasStateKeyId,
                    Guid.Empty,
                    0u,
                    "",
                    Array.Empty<byte>(),
                    ModVisibility.Public,
                    ModWritePolicy.ServerPluginOnly,
                    persistent: true,
                    delete: true,
                    out _);
            }

            _ctx.LogInfo($"Updated custom world atlas ({portCount} ports) from {sender.PlayerName}.");
        }
        catch (Exception ex)
        {
            _ctx.LogWarning("Rejected invalid atlas packet from " + sender.PlayerName + ": " + ex.Message);
        }
    }

    private byte[] ResolveInitialAtlasBytes()
    {
        try
        {
            byte[]? diskCustom = null;
            lock (_ioLock)
            {
                if (File.Exists(_customAtlasPath))
                    diskCustom = File.ReadAllBytes(_customAtlasPath);
            }
            if (diskCustom != null && TrySanitizeAtlasDocument(diskCustom, out byte[] canonicalDisk, out _))
                return canonicalDisk;
        }
        catch
        {
            // Fall through to ModState / vanilla fallback
        }

        try
        {
            if (_ctx != null &&
                _ctx.State.TryGetGlobal(_modId, AtlasStateKeyId, out byte[] stored, out _) &&
                stored is { Length: > 2 and <= MaxCustomAtlasDecompressedBytes })
            {
                byte[] candidate = stored;
                if (stored.Length >= 2 && stored[0] == 0x1F && stored[1] == 0x8B)
                {
                    candidate = TryDecompressGzip(stored, MaxCustomAtlasDecompressedBytes) ?? Array.Empty<byte>();
                }
                if (candidate.Length > 2 && TrySanitizeAtlasDocument(candidate, out byte[] canonicalStored, out _))
                    return canonicalStored;
            }
        }
        catch
        {
            // Corrupt ModState JSON falls through to vanilla default
        }

        return VanillaSailwindAtlas.BuildDefaultAtlasJsonBytes();
    }

    private static bool TrySanitizeAtlasDocument(byte[] utf8, out byte[] canonicalBytes, out int portCount)
    {
        canonicalBytes = Array.Empty<byte>();
        portCount = 0;

        WorldMapAtlasDocument? parsed = JsonSerializer.Deserialize<WorldMapAtlasDocument>(utf8, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        });
        if (parsed == null || parsed.Ports == null || parsed.Ports.Length == 0 || parsed.Ports.Length > 256)
            return false;

        AtlasCurrencyDef[] currencies;
        var validCurrencyIds = new HashSet<int>();
        if (parsed.Currencies is { Length: > 0 and <= 16 })
        {
            var cleanCurrencies = new List<AtlasCurrencyDef>(parsed.Currencies.Length);
            for (int i = 0; i < parsed.Currencies.Length; i++)
            {
                AtlasCurrencyDef cur = parsed.Currencies[i];
                if (cur == null || cur.Id < 0 || cur.Id > 32 || string.IsNullOrWhiteSpace(cur.Name))
                    return false;
                if (!validCurrencyIds.Add(cur.Id))
                    continue;
                cleanCurrencies.Add(new AtlasCurrencyDef
                {
                    Id = cur.Id,
                    Key = TruncateClean(cur.Key ?? "", 32),
                    Name = TruncateClean(cur.Name, 48),
                    Symbol = TruncateClean(cur.Symbol ?? "", 8),
                    ShortName = TruncateClean(cur.ShortName ?? cur.Name, 24),
                });
            }
            if (cleanCurrencies.Count == 0) return false;
            currencies = cleanCurrencies.ToArray();
        }
        else
        {
            currencies = VanillaSailwindAtlas.Currencies;
            for (int i = 0; i < currencies.Length; i++)
                validCurrencyIds.Add(currencies[i].Id);
        }

        AtlasRegionDef[] regions;
        var validRegionIds = new HashSet<int>();
        if (parsed.Regions is { Length: > 0 and <= 32 })
        {
            var cleanRegions = new List<AtlasRegionDef>(parsed.Regions.Length);
            for (int i = 0; i < parsed.Regions.Length; i++)
            {
                AtlasRegionDef reg = parsed.Regions[i];
                if (reg == null ||
                    reg.Id < 0 ||
                    reg.Id > 64 ||
                    !validCurrencyIds.Contains(reg.CurrencyIndex) ||
                    !double.IsFinite(reg.CenterX) ||
                    !double.IsFinite(reg.CenterZ) ||
                    !double.IsFinite(reg.RadiusMeters) ||
                    reg.RadiusMeters <= 0.0 ||
                    reg.RadiusMeters > 500_000.0 ||
                    string.IsNullOrWhiteSpace(reg.Name))
                {
                    return false;
                }
                if (!validRegionIds.Add(reg.Id))
                    continue;
                cleanRegions.Add(new AtlasRegionDef
                {
                    Id = reg.Id,
                    Key = TruncateClean(reg.Key ?? "", 32),
                    Name = TruncateClean(reg.Name, 64),
                    Currency = TruncateClean(reg.Currency ?? "", 48),
                    CurrencyIndex = reg.CurrencyIndex,
                    Color = SanitizeHexColor(reg.Color),
                    CenterX = Math.Round(reg.CenterX, 2),
                    CenterZ = Math.Round(reg.CenterZ, 2),
                    RadiusMeters = Math.Round(reg.RadiusMeters, 2),
                });
            }
            if (cleanRegions.Count == 0) return false;
            regions = cleanRegions.ToArray();
        }
        else
        {
            regions = VanillaSailwindAtlas.Regions;
            for (int i = 0; i < regions.Length; i++)
                validRegionIds.Add(regions[i].Id);
        }

        var cleanPorts = new List<AtlasPortDef>(parsed.Ports.Length);
        var seenPortIds = new HashSet<int>();
        for (int i = 0; i < parsed.Ports.Length; i++)
        {
            AtlasPortDef p = parsed.Ports[i];
            if (p == null ||
                p.PortIndex < 0 ||
                p.PortIndex > 4096 ||
                !validRegionIds.Contains(p.Region) ||
                !double.IsFinite(p.X) ||
                !double.IsFinite(p.Z) ||
                string.IsNullOrWhiteSpace(p.Name))
                return false;
            if (!seenPortIds.Add(p.PortIndex))
                continue;
            cleanPorts.Add(new AtlasPortDef
            {
                PortIndex = p.PortIndex,
                Name = TruncateClean(p.Name, 64),
                Region = p.Region,
                Hub = p.Hub,
                X = Math.Round(p.X, 2),
                Z = Math.Round(p.Z, 2),
            });
        }
        if (cleanPorts.Count == 0)
            return false;

        AtlasGoodDef[] goods;
        if (parsed.Goods is { Length: > 0 and <= 512 })
        {
            var cleanGoods = new List<AtlasGoodDef>(parsed.Goods.Length);
            var seenGoodIds = new HashSet<int>();
            for (int i = 0; i < parsed.Goods.Length; i++)
            {
                AtlasGoodDef gd = parsed.Goods[i];
                if (gd == null ||
                    gd.GoodIndex < 0 ||
                    gd.GoodIndex > 4096 ||
                    gd.PrefabIndex < 0 ||
                    (gd.NativeRegion != -1 && !validRegionIds.Contains(gd.NativeRegion)) ||
                    string.IsNullOrWhiteSpace(gd.Name))
                    return false;
                if (!seenGoodIds.Add(gd.GoodIndex))
                    continue;
                cleanGoods.Add(new AtlasGoodDef
                {
                    GoodIndex = gd.GoodIndex,
                    PrefabIndex = gd.PrefabIndex,
                    Name = TruncateClean(gd.Name, 64),
                    NativeRegion = gd.NativeRegion,
                    Size = TruncateClean(gd.Size ?? "", 24),
                });
            }
            if (cleanGoods.Count == 0) return false;
            goods = cleanGoods.ToArray();
        }
        else
        {
            goods = VanillaSailwindAtlas.Goods;
        }

        double mpd = parsed.Projection != null && double.IsFinite(parsed.Projection.MetersPerDegree) && parsed.Projection.MetersPerDegree >= 100.0
            ? parsed.Projection.MetersPerDegree
            : 9000.0;
        double latOff = parsed.Projection != null && double.IsFinite(parsed.Projection.LatZeroOffsetDeg)
            ? parsed.Projection.LatZeroOffsetDeg
            : 36.0;

        var sanitized = new WorldMapAtlasDocument
        {
            SchemaVersion = 1,
            Source = string.IsNullOrWhiteSpace(parsed.Source) ? "modded" : TruncateClean(parsed.Source, 32),
            Projection = new AtlasProjectionDef { MetersPerDegree = mpd, LatZeroOffsetDeg = latOff },
            Currencies = currencies,
            Regions = regions,
            Ports = cleanPorts.ToArray(),
            Goods = goods,
        };

        canonicalBytes = VanillaSailwindAtlas.SerializeWithHash(sanitized);
        portCount = cleanPorts.Count;
        return canonicalBytes.Length <= MaxCustomAtlasDecompressedBytes;
    }

    private static string SanitizeHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "#888888";
        string trimmed = raw.Trim();
        if (trimmed.Length is 4 or 7 && trimmed[0] == '#')
        {
            for (int i = 1; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return "#888888";
            }
            return trimmed;
        }
        return "#888888";
    }

    private static byte[]? CompressAtlasIfFits(byte[] raw, int maxCompressedBytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(raw, 0, raw.Length);
        }
        byte[] gzBytes = ms.ToArray();
        if (gzBytes.Length <= maxCompressedBytes)
            return gzBytes;
        return raw.Length <= maxCompressedBytes ? raw : null;
    }

    private static byte[]? TryDecompressGzip(byte[] gzBytes, int maxOutBytes)
    {
        try
        {
            using var src = new MemoryStream(gzBytes, false);
            using var gz = new GZipStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0;
            int n;
            while ((n = gz.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > maxOutBytes)
                    return null;
                dst.Write(buf, 0, n);
            }
            return dst.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static string TruncateClean(string raw, int maxLen)
    {
        if (string.IsNullOrEmpty(raw) || maxLen <= 0)
            return "";
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(c);
        }
        string s = sb.ToString().Trim();
        if (s.Length <= maxLen)
            return s;
        int cut = char.IsHighSurrogate(s[maxLen - 1]) ? maxLen - 1 : maxLen;
        return cut > 0 ? s[..cut] : "";
    }

    private bool CheckLeaseActive(DateTime nowUtc)
    {
        try
        {
            var fi = new FileInfo(_leasePath);
            if (!fi.Exists)
                return false;
            double age = (nowUtc - fi.LastWriteTimeUtc).TotalSeconds;
            return age >= -5.0 && age <= LeaseActiveWindowSeconds;
        }
        catch
        {
            return false;
        }
    }

    private void FlushSnapshots(bool forceEconomy)
    {
        WritePositionsSnapshot();
        WriteTracksSnapshotIfNeeded(force: true);
        WriteEconomySnapshotIfChanged(forceEconomy);
    }

    private bool WritePositionsSnapshot()
    {
        if (_ctx == null) return false;
        IReadOnlyList<VesselWorldSnapshot> vessels = _ctx.World.GetVessels();
        IReadOnlyList<PlayerWorldSnapshot> players = _ctx.World.GetPlayers(includeOffline: true);
        IReadOnlyList<BubbleWorldSnapshot> bubbles = _ctx.World.GetActiveBubbles();

        var windByBubble = new Dictionary<uint, (double X, double Z)>(bubbles.Count);
        var bubbleDtos = new List<MapBubbleDto>(bubbles.Count);
        for (int i = 0; i < bubbles.Count; i++)
        {
            BubbleWorldSnapshot b = bubbles[i];
            bool hasBubbleWind = TryReadBubbleWind(b, out double wx, out double wz);
            if (hasBubbleWind && b.BubbleId != 0)
            {
                windByBubble[b.BubbleId] = (wx, wz);
            }
            bubbleDtos.Add(new MapBubbleDto
            {
                BubbleId = b.BubbleId,
                LeaderNetId = b.LeaderNetId,
                CentroidX = SanitizeCoord(b.CentroidX),
                CentroidZ = SanitizeCoord(b.CentroidZ),
                HasWind = hasBubbleWind,
                WindX = wx,
                WindZ = wz,
                MemberNetIds = b.MemberNetIds,
                SimulatedBoatIndices = b.SimulatedBoatIndices,
            });
        }

        var vesselDtos = new List<MapVesselDto>(vessels.Count);
        for (int i = 0; i < vessels.Count; i++)
        {
            VesselWorldSnapshot v = vessels[i];
            (double X, double Z) bw = default;
            bool hasWind = v.SimState == VesselSimState.Simulated && v.BubbleId != 0 && windByBubble.TryGetValue(v.BubbleId, out bw);
            string customName = TryReadVesselCustomName(v);
            string ownerCrewName = TryReadVesselOwnerCrewName(v);
            string displayName = !string.IsNullOrWhiteSpace(customName) ? customName : v.HullName;
            vesselDtos.Add(new MapVesselDto
            {
                VesselId = v.VesselId.ToString("N"),
                BoatIndex = v.BoatIndex,
                HullName = v.HullName,
                CustomName = customName,
                DisplayName = displayName ?? "",
                OwnerCrewId = v.OwnerCrewId != Guid.Empty ? v.OwnerCrewId.ToString("N") : "",
                OwnerCrewName = ownerCrewName,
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
                HasWind = hasWind,
                WindX = hasWind ? bw.X : 0.0,
                WindZ = hasWind ? bw.Z : 0.0,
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
                CrewId = p.CrewId != Guid.Empty ? p.CrewId.ToString("N") : "",
                CrewName = TryReadPlayerCrewName(p),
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

        RecordTrackSamples(vessels);
        WriteTracksSnapshotIfNeeded(force: false);

        return TryWriteFileAtomic(_positionsPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions));
    }

    // The panel also installs this plugin on older API v2 servers without live quotes.
    private static readonly System.Reflection.FieldInfo? AvailableToBuyField = typeof(PortMarketWorldSnapshot).GetField("AvailableToBuy");
    private static readonly System.Reflection.FieldInfo? AllowsConversionField = typeof(PortMarketWorldSnapshot).GetField("AllowsConversion");
    private static readonly System.Reflection.FieldInfo? CurrencyBuysField = typeof(PortMarketWorldSnapshot).GetField("CurrencyBuys");
    private static readonly System.Reflection.FieldInfo? CurrencySellsField = typeof(PortMarketWorldSnapshot).GetField("CurrencySells");
    private static readonly System.Reflection.FieldInfo? CurrencyQuoteTimesField = typeof(PortMarketWorldSnapshot).GetField("CurrencyQuoteTimes");
    private static readonly System.Reflection.FieldInfo? QuoteTimeField = typeof(PortMarketWorldSnapshot).GetField("QuoteUtcMs");
    private static readonly System.Reflection.FieldInfo? CurrencyField = typeof(PortMarketWorldSnapshot).GetField("QuoteCurrencyIndex");
    private static readonly System.Reflection.FieldInfo? BuyField = typeof(PortMarketWorldSnapshot).GetField("BuyPrices");
    private static readonly System.Reflection.FieldInfo? SellField = typeof(PortMarketWorldSnapshot).GetField("SellPrices");

    private bool WriteEconomySnapshotIfChanged(bool force)
    {
        if (_ctx == null) return false;
        ulong curEcoRev = _ctx.World.EconomyRevision;
        ulong curTradeSeq;
        lock (_tradeLock) curTradeSeq = _tradeSeq;
        ulong curCrewSeq;
        lock (_crewLock) curCrewSeq = _crewSeq;

        ulong prevEcoRev, prevTradeSeq, prevCrewSeq, prevCargoDigest, cachedRev;
        lock (_statusLock)
        {
            prevEcoRev = _lastWrittenEconomyRevision;
            prevTradeSeq = _lastWrittenTradeSeq;
            prevCrewSeq = _lastWrittenCrewSeq;
            prevCargoDigest = _lastWrittenCargoDigest;
            cachedRev = _cachedContractsEcoRev;
        }

        if (!force &&
            curEcoRev == prevEcoRev &&
            curTradeSeq == prevTradeSeq &&
            curCrewSeq == prevCrewSeq &&
            cachedRev == curEcoRev)
        {
            if (!_hostSupportsItemsV3)
                return true;

            BuildVesselCargoSummariesSafe(out ulong quickDigest);
            if (quickDigest == prevCargoDigest)
                return true;
        }

        EconomyWorldSnapshot snap = _ctx.World.GetEconomySnapshot();
        RefreshContractCargoCache(snap, curEcoRev);
        Dictionary<string, VesselCargoSummaryDto> vesselCargo = BuildVesselCargoSummariesSafe(out ulong cargoDigest);

        if (!force &&
            curEcoRev == prevEcoRev &&
            curTradeSeq == prevTradeSeq &&
            curCrewSeq == prevCrewSeq &&
            cargoDigest == prevCargoDigest)
        {
            return true;
        }

        List<TradeFeedEntryDto> tradesCopy;
        lock (_tradeLock)
        {
            tradesCopy = new List<TradeFeedEntryDto>(_recentTrades);
            curTradeSeq = _tradeSeq;
        }
        List<CrewEventDto> crewEventsCopy;
        lock (_crewLock)
        {
            crewEventsCopy = new List<CrewEventDto>(_recentCrewEvents);
            curCrewSeq = _crewSeq;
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
                AvailableToBuy = AvailableToBuyField?.GetValue(p) as int[] ?? [],
                AllowsConversion = AllowsConversionField?.GetValue(p) is true,
                CurrencyBuys = CurrencyBuysField?.GetValue(p) as int[][] ?? [],
                CurrencySells = CurrencySellsField?.GetValue(p) as int[][] ?? [],
                CurrencyQuoteTimes = CurrencyQuoteTimesField?.GetValue(p) as long[] ?? [],
                QuoteUtcMs = QuoteTimeField?.GetValue(p) as long? ?? 0,
                QuoteCurrencyIndex = CurrencyField?.GetValue(p) as int? ?? -1,
                BuyPrices = BuyField?.GetValue(p) as int[] ?? [],
                SellPrices = SellField?.GetValue(p) as int[] ?? [],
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
            SchemaVersion = 2,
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
            VesselCargo = vesselCargo,
            RecentCrewEvents = crewEventsCopy,
        };

        if (TryWriteFileAtomic(_economyPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions)))
        {
            lock (_statusLock)
            {
                _lastWrittenEconomyRevision = curEcoRev;
                _lastWrittenTradeSeq = curTradeSeq;
                _lastWrittenCrewSeq = curCrewSeq;
                _lastWrittenCargoDigest = cargoDigest;
            }
            return true;
        }
        return false;
    }

    private void RefreshContractCargoCache(EconomyWorldSnapshot eco, ulong curEcoRev)
    {
        lock (_statusLock)
        {
            _cachedContractItemIds.Clear();
            _cachedContractFallbackCounts.Clear();
            if (eco.ActiveContracts != null)
            {
                for (int i = 0; i < eco.ActiveContracts.Length; i++)
                {
                    ContractWorldSnapshot c = eco.ActiveContracts[i];
                    if (c == null || c.Completed) continue;
                    uint[] ids = TryReadContractCargoIds(c);
                    if (ids.Length > 0)
                    {
                        for (int k = 0; k < ids.Length; k++)
                        {
                            if (ids[k] != 0)
                                _cachedContractItemIds.Add(ids[k]);
                        }
                    }
                    else if (c.GoodPrefabIndex > 0)
                    {
                        int remaining = Math.Max(0, c.GoodCount - c.DeliveredCount);
                        if (remaining > 0)
                        {
                            var key = (c.CrewId, c.GoodPrefabIndex);
                            _cachedContractFallbackCounts.TryGetValue(key, out int cur);
                            _cachedContractFallbackCounts[key] = cur + remaining;
                        }
                    }
                }
            }
            _cachedContractsEcoRev = curEcoRev;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint[] ReadContractCargoIdsDirect(ContractWorldSnapshot contract)
    {
        return contract.CargoItemIds ?? Array.Empty<uint>();
    }

    private uint[] TryReadContractCargoIds(ContractWorldSnapshot contract)
    {
        if (!_hostSupportsContractCargoIds)
            return Array.Empty<uint>();
        try
        {
            return ReadContractCargoIdsDirect(contract);
        }
        catch (Exception ex) when (ex is MissingFieldException or MissingMethodException or TypeLoadException)
        {
            _hostSupportsContractCargoIds = false;
            return Array.Empty<uint>();
        }
    }

    private Dictionary<string, VesselCargoSummaryDto> BuildVesselCargoSummariesSafe(out ulong digest)
    {
        digest = 14695981039346656037UL;
        if (!_hostSupportsItemsV3 || _ctx == null)
        {
            return new Dictionary<string, VesselCargoSummaryDto>(StringComparer.Ordinal);
        }

        HashSet<uint> contractIdsCopy;
        Dictionary<(Guid CrewId, int PrefabIndex), int> fallbackCopy;
        lock (_statusLock)
        {
            contractIdsCopy = new HashSet<uint>(_cachedContractItemIds);
            fallbackCopy = new Dictionary<(Guid CrewId, int PrefabIndex), int>(_cachedContractFallbackCounts);
        }

        try
        {
            return V3Hooks.BuildVesselCargoSummaries(_ctx, contractIdsCopy, fallbackCopy, out digest);
        }
        catch (Exception ex) when (ex is MissingMethodException or MissingFieldException or TypeLoadException)
        {
            _hostSupportsItemsV3 = false;
            digest = 14695981039346656037UL;
            _ctx.LogWarning("WorldMap disabled vessel cargo manifest because host ServerPlugin API v3 GetItems is unavailable: " + ex.Message);
            return new Dictionary<string, VesselCargoSummaryDto>(StringComparer.Ordinal);
        }
    }

    private static class V3Hooks
    {
        private sealed class CrewObserverProxy : ISailwindServerCrewObserver
        {
            private readonly WorldMapServerPlugin _owner;

            public CrewObserverProxy(WorldMapServerPlugin owner)
            {
                _owner = owner;
            }

            public void OnPlayerCrewChanged(PlayerCrewChangedContext change)
            {
                if (change == null) return;
                _owner.RecordCrewEvent(
                    change.PlayerId,
                    change.PlayerName,
                    change.PreviousCrewId,
                    change.PreviousCrewName,
                    change.NewCrewId,
                    change.NewCrewName,
                    change.Reason);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void TryRegisterCrewObserver(ISailwindServerContext ctx, WorldMapServerPlugin owner)
        {
            if (ctx is ISailwindServerCrewRegistrar registrar)
            {
                registrar.RegisterCrewObserver(new CrewObserverProxy(owner));
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Dictionary<string, VesselCargoSummaryDto> BuildVesselCargoSummaries(
            ISailwindServerContext ctx,
            HashSet<uint> contractItemIds,
            Dictionary<(Guid CrewId, int PrefabIndex), int> contractFallbackCounts,
            out ulong digest)
        {
            digest = 14695981039346656037UL;
            IReadOnlyList<ItemWorldSnapshot>? items = ctx.World.GetItems(includeTombstones: false);
            if (items == null || items.Count == 0)
            {
                return new Dictionary<string, VesselCargoSummaryDto>(StringComparer.Ordinal);
            }

            IReadOnlyList<VesselWorldSnapshot> vessels = ctx.World.GetVessels();
            var vesselByBoat = new Dictionary<ushort, Guid>(vessels.Count);
            var ownerCrewByVessel = new Dictionary<Guid, Guid>(vessels.Count);
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselWorldSnapshot v = vessels[i];
                if (v.VesselId == Guid.Empty) continue;
                if (v.BoatIndex != 0)
                    vesselByBoat[v.BoatIndex] = v.VesselId;
                if (ctx.TryGetVesselOwnerCrew(v.VesselId, out Guid crewId))
                    ownerCrewByVessel[v.VesselId] = crewId;
            }

            var itemById = new Dictionary<uint, ItemWorldSnapshot>(items.Count);
            var sortedItems = new List<ItemWorldSnapshot>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                ItemWorldSnapshot it = items[i];
                if (it != null && it.ItemId != 0)
                {
                    itemById[it.ItemId] = it;
                    sortedItems.Add(it);
                }
            }
            sortedItems.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));

            var perVesselGroups = new Dictionary<string, Dictionary<(int PrefabIndex, bool IsContract), int>>(StringComparer.Ordinal);
            var perVesselTotals = new Dictionary<string, (int Total, int Crates, int Contracts, int Provisions)>(StringComparer.Ordinal);

            for (int i = 0; i < sortedItems.Count; i++)
            {
                ItemWorldSnapshot item = sortedItems[i];
                if (!TryResolveItemVessel(item, itemById, vesselByBoat, out Guid vesselGuid) || vesselGuid == Guid.Empty)
                    continue;

                bool isContract = contractItemIds.Contains(item.ItemId);
                if (!isContract && contractFallbackCounts.Count > 0)
                {
                    ownerCrewByVessel.TryGetValue(vesselGuid, out Guid vesselCrewId);
                    var scopedKey = (vesselCrewId, item.PrefabIndex);
                    if (vesselCrewId != Guid.Empty &&
                        contractFallbackCounts.TryGetValue(scopedKey, out int scopedRem) &&
                        scopedRem > 0)
                    {
                        contractFallbackCounts[scopedKey] = scopedRem - 1;
                        isContract = true;
                    }
                    else if (contractFallbackCounts.TryGetValue((Guid.Empty, item.PrefabIndex), out int wildRem) &&
                             wildRem > 0)
                    {
                        contractFallbackCounts[(Guid.Empty, item.PrefabIndex)] = wildRem - 1;
                        isContract = true;
                    }
                }

                string category = ClassifyCargoCategory(item.PrefabIndex, isContract);
                string vesselKey = vesselGuid.ToString("N");

                if (!perVesselGroups.TryGetValue(vesselKey, out var groups))
                {
                    groups = new Dictionary<(int, bool), int>();
                    perVesselGroups[vesselKey] = groups;
                }
                var gKey = (item.PrefabIndex, isContract);
                groups.TryGetValue(gKey, out int gCount);
                groups[gKey] = gCount + 1;

                perVesselTotals.TryGetValue(vesselKey, out var tot);
                tot.Total++;
                if (category == "contract_cargo")
                {
                    tot.Crates++;
                    tot.Contracts++;
                }
                else if (category == "trade_good")
                {
                    tot.Crates++;
                }
                else if (category == "provision")
                {
                    tot.Provisions++;
                }
                perVesselTotals[vesselKey] = tot;
            }

            var result = new Dictionary<string, VesselCargoSummaryDto>(perVesselGroups.Count, StringComparer.Ordinal);
            var sortedVessels = new List<string>(perVesselGroups.Keys);
            sortedVessels.Sort(StringComparer.Ordinal);

            for (int vi = 0; vi < sortedVessels.Count; vi++)
            {
                string vesselKey = sortedVessels[vi];
                var groupsMap = perVesselGroups[vesselKey];
                var tot = perVesselTotals[vesselKey];

                var list = new List<VesselCargoGroupDto>(groupsMap.Count);
                foreach (var kv in groupsMap)
                {
                    string name = GoodsByPrefab.TryGetValue(kv.Key.PrefabIndex, out AtlasGoodDef? def)
                        ? def.Name
                        : ("Item #" + kv.Key.PrefabIndex);
                    string category = ClassifyCargoCategory(kv.Key.PrefabIndex, kv.Key.IsContract);
                    list.Add(new VesselCargoGroupDto
                    {
                        PrefabIndex = kv.Key.PrefabIndex,
                        Name = name,
                        Category = category,
                        Count = kv.Value,
                        IsContract = kv.Key.IsContract,
                    });
                }

                list.Sort((a, b) =>
                {
                    int cmp = b.Count.CompareTo(a.Count);
                    if (cmp != 0) return cmp;
                    cmp = b.IsContract.CompareTo(a.IsContract);
                    return cmp != 0 ? cmp : a.PrefabIndex.CompareTo(b.PrefabIndex);
                });

                int overflow = 0;
                if (list.Count > MaxCargoGroupsPerVessel)
                {
                    for (int k = MaxCargoGroupsPerVessel; k < list.Count; k++)
                        overflow += list[k].Count;
                    list.RemoveRange(MaxCargoGroupsPerVessel, list.Count - MaxCargoGroupsPerVessel);
                }

                result[vesselKey] = new VesselCargoSummaryDto
                {
                    TotalItems = tot.Total,
                    CrateCount = tot.Crates,
                    ContractCount = tot.Contracts,
                    ProvisionCount = tot.Provisions,
                    OverflowCount = overflow,
                    Groups = list,
                };

                digest = Fnv1aMix(digest, vesselKey);
                digest = Fnv1aMix(digest, tot.Total);
                digest = Fnv1aMix(digest, tot.Crates);
                digest = Fnv1aMix(digest, tot.Contracts);
                digest = Fnv1aMix(digest, tot.Provisions);
                digest = Fnv1aMix(digest, overflow);
                for (int gi = 0; gi < list.Count; gi++)
                {
                    VesselCargoGroupDto grp = list[gi];
                    digest = Fnv1aMix(digest, grp.PrefabIndex);
                    digest = Fnv1aMix(digest, grp.Count);
                    digest = Fnv1aMix(digest, grp.IsContract ? 1 : 0);
                }
            }

            return result;
        }

        private static bool TryResolveItemVessel(
            ItemWorldSnapshot item,
            Dictionary<uint, ItemWorldSnapshot> itemById,
            Dictionary<ushort, Guid> vesselByBoat,
            out Guid vesselGuid)
        {
            vesselGuid = Guid.Empty;
            HashSet<uint>? visited = null;
            ItemWorldSnapshot? cur = item;

            for (int depth = 0; depth <= MaxParentItemWalkDepth && cur != null; depth++)
            {
                if (cur.HolderPlayerId != Guid.Empty ||
                    cur.Placement == ItemPlacementKind.PlayerBelt ||
                    cur.Placement == ItemPlacementKind.PlayerHand ||
                    cur.Placement == ItemPlacementKind.WorldShore ||
                    cur.Placement == ItemPlacementKind.Tombstone)
                {
                    return false;
                }

                // Walk parent container chain to root first before trusting any inherited VesselId/BoatIndex.
                if (cur.ParentItemId == 0)
                {
                    if (cur.VesselId != Guid.Empty)
                    {
                        vesselGuid = cur.VesselId;
                        return true;
                    }
                    if (cur.BoatIndex != 0 && vesselByBoat.TryGetValue(cur.BoatIndex, out Guid mappedVessel) && mappedVessel != Guid.Empty)
                    {
                        vesselGuid = mappedVessel;
                        return true;
                    }
                    return false;
                }

                if (depth == MaxParentItemWalkDepth)
                    return false;

                visited ??= new HashSet<uint> { item.ItemId };
                if (!visited.Add(cur.ParentItemId))
                    return false;

                if (!itemById.TryGetValue(cur.ParentItemId, out ItemWorldSnapshot? parent))
                    return false;
                cur = parent;
            }

            return false;
        }
    }

    private static string ClassifyCargoCategory(int prefabIndex, bool isContract)
    {
        if (isContract) return "contract_cargo";
        if (ProvisionPrefabs.Contains(prefabIndex)) return "provision";
        if (GoodsByPrefab.ContainsKey(prefabIndex)) return "trade_good";
        return "other";
    }

    private static Dictionary<int, AtlasGoodDef> BuildGoodsByPrefab()
    {
        var map = new Dictionary<int, AtlasGoodDef>(VanillaSailwindAtlas.Goods.Length);
        for (int i = 0; i < VanillaSailwindAtlas.Goods.Length; i++)
        {
            AtlasGoodDef g = VanillaSailwindAtlas.Goods[i];
            map[g.PrefabIndex] = g;
        }
        return map;
    }

    private static ulong Fnv1aMix(ulong hash, int value)
    {
        unchecked
        {
            hash ^= (uint)value;
            return hash * 1099511628211UL;
        }
    }

    private static ulong Fnv1aMix(ulong hash, string s)
    {
        unchecked
        {
            for (int i = 0; i < s.Length; i++)
            {
                hash ^= s[i];
                hash *= 1099511628211UL;
            }
            return hash;
        }
    }

    private void LoadExistingTracksIfSameWorld()
    {
        if (_ctx == null) return;
        byte[]? raw = null;
        lock (_ioLock)
        {
            try
            {
                if (File.Exists(_tracksPath))
                    raw = File.ReadAllBytes(_tracksPath);
            }
            catch
            {
                raw = null;
            }
        }
        if (raw == null || raw.Length == 0) return;

        try
        {
            TracksSnapshotDto? parsed = JsonSerializer.Deserialize<TracksSnapshotDto>(raw, JsonOptions);
            if (parsed == null || parsed.Vessels == null ||
                !string.Equals(parsed.WorldId, _ctx.WorldId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            lock (_tracksLock)
            {
                _tracksByVessel.Clear();
                foreach (var kv in parsed.Vessels)
                {
                    if (_tracksByVessel.Count >= MaxTrackedVessels)
                        break;
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value?.Points == null || kv.Value.Points.Count == 0)
                        continue;

                    var buf = new VesselTrackBuffer
                    {
                        BoatIndex = kv.Value.BoatIndex,
                        OwnerCrewId = TruncateClean(kv.Value.OwnerCrewId ?? "", 64),
                    };
                    int startIdx = Math.Max(0, kv.Value.Points.Count - MaxTrackPointsPerVessel);
                    for (int i = startIdx; i < kv.Value.Points.Count; i++)
                    {
                        double[] pt = kv.Value.Points[i];
                        if (pt != null && pt.Length >= 5 &&
                            double.IsFinite(pt[0]) && pt[0] >= 0.0 && pt[0] <= 4102444800.0 &&
                            double.IsFinite(pt[1]) && double.IsFinite(pt[2]) &&
                            double.IsFinite(pt[3]) && double.IsFinite(pt[4]))
                        {
                            buf.Points.Add([Math.Truncate(pt[0]), Math.Round(pt[1], 1), Math.Round(pt[2], 1), Math.Round(pt[3], 2), pt[4] > 0.5 ? 1 : 0]);
                        }
                    }
                    if (buf.Points.Count > 0)
                        _tracksByVessel[kv.Key] = buf;
                }
            }
        }
        catch
        {
            // Ignore corrupt historical tracks file on startup
        }
    }

    private void RecordTrackSamples(IReadOnlyList<VesselWorldSnapshot> vessels)
    {
        if (_ctx == null) return;
        long utcSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        double safeTimeOfDay = SanitizeFinite(_ctx.TimeOfDay);
        double dayDecimal = Math.Round(_ctx.GameDay + (safeTimeOfDay / 24.0), 2);
        var activeKeys = new HashSet<string>(vessels.Count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < vessels.Count; i++)
        {
            VesselWorldSnapshot v = vessels[i];
            if (v.VesselId != Guid.Empty)
                activeKeys.Add(v.VesselId.ToString("N"));
        }

        lock (_tracksLock)
        {
            // Prune missing/deleted vessels unconditionally BEFORE adding new vessels so MaxTrackedVessels can recycle freed slots.
            var toRemove = new List<string>();
            foreach (string existingKey in _tracksByVessel.Keys)
            {
                if (!activeKeys.Contains(existingKey))
                    toRemove.Add(existingKey);
            }
            for (int r = 0; r < toRemove.Count; r++)
            {
                _tracksByVessel.Remove(toRemove[r]);
                _tracksDirty = true;
            }

            for (int i = 0; i < vessels.Count; i++)
            {
                VesselWorldSnapshot v = vessels[i];
                if (v.VesselId == Guid.Empty) continue;
                string key = v.VesselId.ToString("N");

                if (!float.IsFinite(v.X) || !float.IsFinite(v.Z))
                    continue;

                double x = Math.Round(v.X, 1);
                double z = Math.Round(v.Z, 1);
                string ownerCrew = _ctx.TryGetVesselOwnerCrew(v.VesselId, out Guid crewGuid) && crewGuid != Guid.Empty
                    ? crewGuid.ToString("N")
                    : "";

                if (!_tracksByVessel.TryGetValue(key, out VesselTrackBuffer? buf))
                {
                    if (_tracksByVessel.Count >= MaxTrackedVessels)
                        continue;
                    buf = new VesselTrackBuffer { BoatIndex = v.BoatIndex, OwnerCrewId = ownerCrew };
                    _tracksByVessel[key] = buf;
                }
                else
                {
                    if (buf.BoatIndex != v.BoatIndex)
                    {
                        buf.BoatIndex = v.BoatIndex;
                        _tracksDirty = true;
                    }
                    if (!string.Equals(buf.OwnerCrewId, ownerCrew, StringComparison.Ordinal))
                    {
                        buf.OwnerCrewId = ownerCrew;
                        _tracksDirty = true;
                    }
                }

                bool hasPrev = buf.Points.Count > 0;
                bool shouldAppend;
                int segBreak = 0;

                if (!hasPrev)
                {
                    shouldAppend = true;
                }
                else
                {
                    double[] prev = buf.Points[^1];
                    long elapsed = utcSec - (long)prev[0];
                    double dx = x - prev[1];
                    double dz = z - prev[2];
                    double dist = Math.Sqrt((dx * dx) + (dz * dz));

                    if (dist >= TrackMoveDistMeters || (elapsed >= TrackSlowMoveSeconds && dist >= TrackSlowMoveDistMeters))
                    {
                        shouldAppend = true;
                        if (dist > TrackTeleportSplitMeters)
                            segBreak = 1;
                    }
                    else
                    {
                        shouldAppend = false;
                    }
                }

                if (shouldAppend)
                {
                    buf.Points.Add([utcSec, x, z, dayDecimal, segBreak]);
                    if (buf.Points.Count > MaxTrackPointsPerVessel)
                    {
                        buf.Points.RemoveRange(0, buf.Points.Count - MaxTrackPointsPerVessel);
                    }
                    _tracksDirty = true;
                }
            }
        }
    }

    private void WriteTracksSnapshotIfNeeded(bool force)
    {
        if (_ctx == null) return;
        DateTime nowUtc = DateTime.UtcNow;

        TracksSnapshotDto? snapshot = null;
        lock (_tracksLock)
        {
            if (!_tracksDirty)
            {
                if (!force || File.Exists(_tracksPath))
                    return;
            }
            if (!force && (nowUtc - _lastTrackWriteUtc).TotalSeconds < TracksWriteIntervalSeconds)
                return;

            var vesselsDto = new Dictionary<string, VesselTrackDto>(_tracksByVessel.Count, StringComparer.Ordinal);
            foreach (var kv in _tracksByVessel)
            {
                var ptsCopy = new List<double[]>(kv.Value.Points.Count);
                for (int i = 0; i < kv.Value.Points.Count; i++)
                {
                    double[] src = kv.Value.Points[i];
                    ptsCopy.Add([src[0], src[1], src[2], src[3], src[4]]);
                }
                vesselsDto[kv.Key] = new VesselTrackDto
                {
                    BoatIndex = kv.Value.BoatIndex,
                    OwnerCrewId = kv.Value.OwnerCrewId,
                    Points = ptsCopy,
                };
            }

            snapshot = new TracksSnapshotDto
            {
                SchemaVersion = 1,
                WorldId = _ctx.WorldId,
                UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Vessels = vesselsDto,
            };
        }

        byte[]? tracksBytes = null;
        if (snapshot != null)
        {
            try
            {
                tracksBytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            }
            catch (Exception ex)
            {
                _ctx.LogWarning("WorldMap skipped tracks serialization: " + ex.Message);
                tracksBytes = null;
            }
        }

        if (tracksBytes != null && TryWriteFileAtomic(_tracksPath, tracksBytes))
        {
            lock (_tracksLock)
            {
                _tracksDirty = false;
                _lastTrackWriteUtc = nowUtc;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadBubbleWindDirect(BubbleWorldSnapshot b, out float wx, out float wz)
    {
        if (!b.HasWind)
        {
            wx = 0f;
            wz = 0f;
            return false;
        }
        wx = b.WindX;
        wz = b.WindZ;
        return true;
    }

    private bool TryReadBubbleWind(BubbleWorldSnapshot b, out double wx, out double wz)
    {
        wx = 0.0;
        wz = 0.0;
        if (!_hostSupportsBubbleWind)
            return false;

        try
        {
            if (!TryReadBubbleWindDirect(b, out float rawX, out float rawZ))
                return false;

            double cleanX = rawX;
            double cleanZ = rawZ;
            if (!double.IsFinite(cleanX) || !double.IsFinite(cleanZ) ||
                Math.Abs(cleanX) > MaxTelemetryWindMps || Math.Abs(cleanZ) > MaxTelemetryWindMps)
            {
                return false;
            }

            wx = Math.Round(cleanX, 3);
            wz = Math.Round(cleanZ, 3);
            return true;
        }
        catch (Exception ex) when (ex is MissingFieldException or TypeLoadException)
        {
            _hostSupportsBubbleWind = false;
            _ctx?.LogWarning("WorldMap disabled live wind telemetry because host BubbleWorldSnapshot lacks wind fields: " + ex.Message);
            return false;
        }
    }

    private string TryReadVesselCustomName(VesselWorldSnapshot v)
    {
        if (!_hostSupportsExtendedNames)
            return "";
        try
        {
            return ReadVesselCustomNameDirect(v);
        }
        catch (Exception ex) when (ex is MissingFieldException or MissingMemberException or TypeLoadException)
        {
            _hostSupportsExtendedNames = false;
            return "";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadVesselCustomNameDirect(VesselWorldSnapshot v) => v.CustomName ?? "";

    private string TryReadVesselOwnerCrewName(VesselWorldSnapshot v)
    {
        if (!_hostSupportsExtendedNames)
            return "";
        try
        {
            return ReadVesselOwnerCrewNameDirect(v);
        }
        catch (Exception ex) when (ex is MissingFieldException or MissingMemberException or TypeLoadException)
        {
            _hostSupportsExtendedNames = false;
            return "";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadVesselOwnerCrewNameDirect(VesselWorldSnapshot v) => v.OwnerCrewName ?? "";

    private string TryReadPlayerCrewName(PlayerWorldSnapshot p)
    {
        if (!_hostSupportsExtendedNames)
            return "";
        try
        {
            return ReadPlayerCrewNameDirect(p);
        }
        catch (Exception ex) when (ex is MissingFieldException or MissingMemberException or TypeLoadException)
        {
            _hostSupportsExtendedNames = false;
            return "";
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadPlayerCrewNameDirect(PlayerWorldSnapshot p) => p.CrewName ?? "";

    private static double SanitizeCoord(float v) => float.IsFinite(v) ? Math.Round(v, 2) : 0.0;
    private static double SanitizeFinite(float v) => float.IsFinite(v) ? Math.Round(v, 3) : 0.0;

    private bool TryWriteFileAtomic(string path, byte[] bytes)
    {
        lock (_ioLock)
        {
            string dir = Path.GetDirectoryName(path) ?? ".";
            string tmp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(tmp, bytes);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, overwrite: true);
                        return true;
                    }
                    catch (IOException) when (attempt == 0)
                    {
                        Thread.Sleep(5);
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                _ctx?.LogWarning("WorldMap transient telemetry write skip (" + Path.GetFileName(path) + "): " + ex.Message);
                return false;
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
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
        public string CustomName { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string OwnerCrewId { get; init; } = "";
        public string OwnerCrewName { get; init; } = "";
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
        public bool HasWind { get; init; }
        public double WindX { get; init; }
        public double WindZ { get; init; }
    }

    private sealed class MapPlayerDto
    {
        public string PlayerId { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsOnline { get; init; }
        public uint NetId { get; init; }
        public uint BubbleId { get; init; }
        public bool IsBubbleLeader { get; init; }
        public string CrewId { get; init; } = "";
        public string CrewName { get; init; } = "";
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
        public bool HasWind { get; init; }
        public double WindX { get; init; }
        public double WindZ { get; init; }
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
        public Dictionary<string, VesselCargoSummaryDto> VesselCargo { get; init; } = [];
        public List<CrewEventDto> RecentCrewEvents { get; init; } = [];
    }

    private sealed class VesselCargoSummaryDto
    {
        public int TotalItems { get; init; }
        public int CrateCount { get; init; }
        public int ContractCount { get; init; }
        public int ProvisionCount { get; init; }
        public int OverflowCount { get; init; }
        public List<VesselCargoGroupDto> Groups { get; init; } = [];
    }

    private sealed class VesselCargoGroupDto
    {
        public int PrefabIndex { get; init; }
        public string Name { get; init; } = "";
        public string Category { get; init; } = "";
        public int Count { get; init; }
        public bool IsContract { get; init; }
    }

    private sealed class CrewEventDto
    {
        public ulong Seq { get; init; }
        public long UtcMs { get; init; }
        public string PlayerId { get; init; } = "";
        public string PlayerName { get; init; } = "";
        public string OldCrewId { get; init; } = "";
        public string OldCrewName { get; init; } = "";
        public string NewCrewId { get; init; } = "";
        public string NewCrewName { get; init; } = "";
        public string Reason { get; init; } = "";
    }

    private sealed class TracksSnapshotDto
    {
        public int SchemaVersion { get; init; }
        public string WorldId { get; init; } = "";
        public long UtcMs { get; init; }
        public Dictionary<string, VesselTrackDto> Vessels { get; init; } = [];
    }

    private sealed class VesselTrackDto
    {
        public ushort BoatIndex { get; init; }
        public string OwnerCrewId { get; init; } = "";
        public List<double[]> Points { get; init; } = [];
    }

    private sealed class VesselTrackBuffer
    {
        public ushort BoatIndex { get; set; }
        public string OwnerCrewId { get; set; } = "";
        public List<double[]> Points { get; } = [];
    }

    private sealed class MapPortEconomyDto
    {
        public int PortIndex { get; init; }
        public double? Bonus { get; init; }
        public uint PortRevision { get; init; }
        public double[] Supply { get; init; } = [];
        public int[] AvailableToBuy { get; init; } = [];
        public bool AllowsConversion { get; init; }
        public int[][] CurrencyBuys { get; init; } = [];
        public int[][] CurrencySells { get; init; } = [];
        public long[] CurrencyQuoteTimes { get; init; } = [];
        public long QuoteUtcMs { get; init; }
        public int QuoteCurrencyIndex { get; init; } = -1;
        public int[] BuyPrices { get; init; } = [];
        public int[] SellPrices { get; init; } = [];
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
