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
    private const int MaxTradeFeedEntries = 64;
    private const int MaxCustomAtlasWireBytes = 16384;
    private const int MaxCustomAtlasDecompressedBytes = 65536;
    private const double MaxTelemetryWindMps = 250.0;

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
    private string _customAtlasPath = "";
    private string _positionsPath = "";
    private string _economyPath = "";

    private readonly object _tradeLock = new();
    private readonly object _ioLock = new();
    private readonly object _statusLock = new();
    private readonly List<TradeFeedEntryDto> _recentTrades = new(MaxTradeFeedEntries);
    private ulong _tradeSeq;
    private ulong _lastWrittenTradeSeq = ulong.MaxValue;
    private ulong _lastWrittenEconomyRevision = ulong.MaxValue;

    private double _leaseCheckAccum;
    private double _posWriteAccum;
    private double _ecoWriteAccum;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private volatile bool _viewerActive;
    private volatile bool _hostSupportsBubbleWind = true;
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
        _customAtlasPath = Path.Combine(_dataDir, "custom_atlas.json");
        _positionsPath = Path.Combine(_dataDir, "positions.json");
        _economyPath = Path.Combine(_dataDir, "economy.json");
        _lastTickUtc = DateTime.UtcNow;

        context.RegisterModEndpoint(MapModGuid, 1, this);

        byte[] atlasBytes = ResolveInitialAtlasBytes();
        TryWriteFileAtomic(_atlasPath, atlasBytes);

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
            string displayName = !string.IsNullOrWhiteSpace(v.CustomName) ? v.CustomName : v.HullName;
            vesselDtos.Add(new MapVesselDto
            {
                VesselId = v.VesselId.ToString("N"),
                BoatIndex = v.BoatIndex,
                HullName = v.HullName,
                CustomName = v.CustomName ?? "",
                DisplayName = displayName ?? "",
                OwnerCrewId = v.OwnerCrewId != Guid.Empty ? v.OwnerCrewId.ToString("N") : "",
                OwnerCrewName = v.OwnerCrewName ?? "",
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
                CrewName = p.CrewName ?? "",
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

        return TryWriteFileAtomic(_positionsPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions));
    }

    private bool WriteEconomySnapshotIfChanged(bool force)
    {
        if (_ctx == null) return false;
        ulong curEcoRev = _ctx.World.EconomyRevision;
        ulong curTradeSeq;
        lock (_tradeLock) curTradeSeq = _tradeSeq;

        if (!force && curEcoRev == _lastWrittenEconomyRevision && curTradeSeq == _lastWrittenTradeSeq)
            return true;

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

        if (TryWriteFileAtomic(_economyPath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions)))
        {
            lock (_statusLock)
            {
                _lastWrittenEconomyRevision = curEcoRev;
            }
            _lastWrittenTradeSeq = curTradeSeq;
            return true;
        }
        return false;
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
