using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        public static string DescribeBoatSceneIndex(int sceneIndex)
            => WorldPortCatalog.DescribeHull(sceneIndex);

        public Dictionary<string, object> BuildPanelStatusObject(string state, int boundPort, long uptimeSeconds, string serverVersion)
        {
            // Reads ticket files: keep that disk work outside the storage lock.
            int? openSupportTickets = SupportTickets?.CountOpenTickets();
            lock (WalTx.SyncRoot)
            {
                if (RequiresStorageRecovery || Wal.HasOpenFrame)
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "state", RequiresStorageRecovery ? "save_failed" : "transaction_in_progress" },
                        { "storageRecoveryRequired", RequiresStorageRecovery },
                        { "storageFailure", Wal.RecoveryFailure.ToString() },
                    };
                return WalTx.CaptureCommitted(_ => BuildCommittedPanelStatusObject(state, boundPort, uptimeSeconds, serverVersion, openSupportTickets));
            }
        }

        private Dictionary<string, object> BuildCommittedPanelStatusObject(string state, int boundPort, long uptimeSeconds, string serverVersion, int? openSupportTickets)
        {
            int actualPort = boundPort;
            if (actualPort <= 0 && _transport is LiteNetLibWorldTransport liteNet)
                actualPort = liteNet.BoundPort;
            if (actualPort <= 0)
                actualPort = Config.Port;

            string resolvedState = !string.IsNullOrWhiteSpace(state)
                ? state
                : (_draining ? "draining" : "running");

            var onlineSorted = new List<WorldClientSession>(_sessionsById.Values);
            onlineSorted.Sort((a, b) =>
            {
                int cmp = a.NetId.CompareTo(b.NetId);
                return cmp != 0 ? cmp : a.SessionId.CompareTo(b.SessionId);
            });

            ModCapabilityEntry[] pinnedRaw = ModCompat != null ? ModCompat.GetPinnedCapabilitiesSnapshot() : Array.Empty<ModCapabilityEntry>();
            var pinnedMods = new List<object>(pinnedRaw.Length);
            for (int i = 0; i < pinnedRaw.Length; i++)
            {
                ModCapabilityEntry entry = pinnedRaw[i];
                if (entry == null || string.IsNullOrEmpty(entry.Guid)) continue;
                pinnedMods.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "guid", entry.Guid },
                    { "version", entry.Version ?? "" },
                });
            }

            Dictionary<string, object> payload = BuildPanelStatusObjectCore(
                Database,
                Config,
                Identity,
                Economy,
                Checkpoints.CurrentGeneration,
                ReplayedWalRecords,
                onlineSorted,
                Clusterer.CurrentBubbles.Count,
                PlayingCount,
                _paused,
                _draining,
                WorldBootstrapOrigin,
                resolvedState,
                actualPort,
                uptimeSeconds,
                serverVersion,
                pinnedMods,
                BuildLoadedServerPluginsStatus(), Incidents.Recent());
            payload["sleepWarpMode"] = _clockWarpMode.ToString();
            payload["sleepWarpRate"] = _clockWarpMultiplier;
            payload["sleepSleepingCount"] = _clockSleepingCount;
            payload["sleepEligibleCount"] = _clockEligibleCount;
            if (openSupportTickets.HasValue)
                payload["openSupportTickets"] = openSupportTickets.Value;
#if HEADLESS_SERVER
            AddPanelWorkbenchCapabilities(payload);
            var performance = Storage.Performance.ToStatus();
            Storage.Wal.AppendPerformanceStatus(performance);
            AppendNpcCacheStatus(performance, CurrentLogicMs());
            AppendCatchUpQueueStatus(performance, onlineSorted, Stopwatch.GetTimestamp());
            if (_transport is LiteNetLibWorldTransport live)
            {
                // Transport lifetime totals. These are application messages
                // including their type byte, not estimated UDP traffic or rates.
                long sent = 0L, received = 0L, sentBytes = 0L, receivedBytes = 0L;
                for (int id = 0; id <= byte.MaxValue; id++)
                {
                    WorldTrafficCounters traffic = live.GetTraffic((MsgType)id);
                    sent += traffic.SentPackets;
                    received += traffic.ReceivedPackets;
                    sentBytes += traffic.SentBytes;
                    receivedBytes += traffic.ReceivedBytes;
                }
                performance["appSentPackets"] = sent;
                performance["appReceivedPackets"] = received;
                performance["appSentBytes"] = sentBytes;
                performance["appReceivedBytes"] = receivedBytes;
                // Lifetime totals of UDP payload. IP and UDP headers are not included.
                NetStatistics wire = live.WireStatistics;
                performance["netSentBytes"] = wire.BytesSent;
                performance["netReceivedBytes"] = wire.BytesReceived;
                performance["netSentPackets"] = wire.PacketsSent;
                performance["netReceivedPackets"] = wire.PacketsReceived;
                performance["netResentPackets"] = wire.PacketLoss;
            }
            payload["serverPerformance"] = performance;
#endif
            Dictionary<string, object> pluginSections = PanelExtensions?.CollectPluginStatusSections();
            if (pluginSections != null && pluginSections.Count > 0)
                payload["pluginStatus"] = pluginSections;
            return payload;
        }

        internal static void AppendCatchUpQueueStatus(Dictionary<string, object> metrics,
            IReadOnlyList<WorldClientSession> sessions, long nowTimestamp)
        {
            long count = 0, oldestAgeTicks = 0, scopedBytes = 0;
            int maxPeerDepth = 0;
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                int pending = session.CatchUpQueue.Count;
                if (pending == 0) continue;
                count += pending;
                maxPeerDepth = Math.Max(maxPeerDepth, pending);
                scopedBytes += session.ScopedQueueBytes;
                if (session.CatchUpBacklogStartedTimestamp is long head && head >= 0 && head <= nowTimestamp)
                    oldestAgeTicks = Math.Max(oldestAgeTicks, nowTimestamp - head);
            }
            metrics["catchUpQueuedMessages"] = count;
            metrics["catchUpMaxPeerDepth"] = maxPeerDepth;
            metrics["catchUpScopedQueuedBytes"] = scopedBytes;
            metrics["catchUpOldestBacklogAgeMs"] = oldestAgeTicks * (1000.0 / Stopwatch.Frequency);
        }

        public static Dictionary<string, object> InspectWorldOfflineObject(string worldDir, ServerConfig cfg, string serverVersion, Dictionary<string, object> inspection = null)
        {
            if (string.IsNullOrWhiteSpace(worldDir) || !Directory.Exists(worldDir))
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "World directory does not exist." },
                };
            }

            if (!CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out WorldDatabase loadedDb, out List<OperationReceiptRecord> checkpointReceipts, out GenerationManifest loadedManifest))
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "No valid checkpoint generation found in world directory." },
                };
            }

            ServerConfig effectiveCfg = cfg ?? new ServerConfig();
            if (!string.IsNullOrEmpty(loadedDb.WorldId) && ServerConfig.IsPlaceholderOrEmptyWorldId(effectiveCfg.WorldId))
                effectiveCfg.WorldId = loadedDb.WorldId;

            var receipts = new ReceiptCache(effectiveCfg.ReceiptRetentionCount, effectiveCfg.ReceiptRetentionHours);
            for (int i = 0; i < checkpointReceipts.Count; i++)
                receipts.Add(checkpointReceipts[i]);

            var ports = new PortCatalogService(worldDir);
            var economy = new EconomyEngine(loadedDb, receipts, effectiveCfg.IsSingleCrewMode, readOnlyMode: true) { Ports = ports };
            var modApi = new ModStateStore(loadedDb, economy, null, receipts, effectiveCfg, null);
            var walTx = WalTransactionService.CreateStandardReplayRouter(loadedDb, null, receipts, economy, modApi, readOnlyMode: true);
            var identity = new IdentityStore(effectiveCfg);

            List<WalRecord> replayRecords;
            try
            {
                WalJournal.ScanReadOnly(worldDir, loadedManifest.LastOperationId, out replayRecords);
                walTx.ReplayAll(replayRecords);
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", "Failed to scan or replay WAL journal: " + ex.Message },
                };
            }

            if (inspection != null)
            {
                loadedDb.ReadOfflineAdminCatalogs(worldDir);
                return DispatchBuiltInAdminRpc(
                    loadedDb,
                    host: null,
                    cfg: effectiveCfg,
                    req: inspection,
                    portCatalogOverride: ports,
                    vesselCatalogOverride: new VesselCatalogService(worldDir),
                    itemCatalogOverride: new ItemCatalogService(worldDir));
            }
            foreach (PlayerRecord pr in loadedDb.Players.Values)
            {
                if (pr != null)
                {
                    pr.IsOnline = false;
                    pr.CurrentNetId = 0;
                    pr.CurrentBubbleId = 0;
                }
            }

            foreach (VesselRecord vr in loadedDb.Vessels.Values)
            {
                if (vr != null)
                {
                    vr.AssignedBubbleId = 0u;
                    vr.SimState = VesselSimState.Parked;
                }
            }

            Dictionary<string, object> payload = BuildPanelStatusObjectCore(
                loadedDb,
                effectiveCfg,
                identity,
                economy,
                loadedManifest.Generation,
                replayRecords.Count,
                new List<WorldClientSession>(0),
                0,
                0,
                paused: false,
                draining: false,
                bootstrapOrigin: "checkpoint-gen-" + loadedManifest.Generation.ToString(CultureInfo.InvariantCulture),
                resolvedState: "stopped",
                actualPort: effectiveCfg.Port,
                uptimeSeconds: 0L,
                serverVersion: serverVersion,
                pinnedMods: new List<object>(0),
                loadedServerPlugins: new List<object>(0));
            payload["valid"] = true;
            return payload;
        }

        private sealed class OfflineNoOpTransport : IWorldServerTransport
        {
            public void SendToPeer(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, INetMessage msg) { }
            public void SendRawEnvelope(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload) { }
            public void SendRawDirect(uint peerSessionId, byte channel, LiteNetLib.DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload) { }
            public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail) { }
        }

        internal static Dictionary<string, object> BuildPanelStatusObjectCore(
            WorldDatabase database,
            ServerConfig config,
            IdentityStore identity,
            EconomyEngine economy,
            long generation,
            long replayedWalRecords,
            List<WorldClientSession> onlineSorted,
            int activeBubbleCount,
            int playingCount,
            bool paused,
            bool draining,
            string bootstrapOrigin,
            string resolvedState,
            int actualPort,
            long uptimeSeconds,
            string serverVersion,
            List<object> pinnedMods,
            List<object> loadedServerPlugins, List<object> recentVesselAlerts = null)
        {
            string joinLink = "";
            if (actualPort > 0)
                SteamJoinLink.TryFormatServer(config.PublicEndpoint, actualPort, out joinLink, out _);

            if (pinnedMods == null)
                pinnedMods = new List<object>();

            var pubKeyByPlayerId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var onlinePlayers = new List<object>(onlineSorted.Count);
            for (int i = 0; i < onlineSorted.Count; i++)
            {
                WorldClientSession s = onlineSorted[i];
                Guid effPid = s.EffectivePlayerId;
                string effPubKey = s.EffectivePubKeyHex;
                string pidHex = effPid != Guid.Empty ? effPid.ToString("N") : "";
                if (!string.IsNullOrEmpty(pidHex) && !string.IsNullOrEmpty(effPubKey))
                    pubKeyByPlayerId[pidHex] = effPubKey;

                string onlineCrewId = "";
                string onlineCrewName = "";
                bool onlineCrewLeader = false;
                if (effPid != Guid.Empty &&
                    database.Players.TryGetValue(effPid, out PlayerRecord opr) &&
                    database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew))
                {
                    onlineCrewId = oCrew.CrewId.ToString("N");
                    onlineCrewName = SanitizeForLog(oCrew.Name);
                    onlineCrewLeader = oCrew.LeaderPlayerId == effPid;
                }

                onlinePlayers.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "netId", s.NetId },
                    { "playerId", pidHex },
                    { "name", SanitizeForLog(s.EffectivePlayerName) },
                    { "stage", s.Stage.ToString() },
                    { "bubbleId", s.Routing.BubbleId },
                    { "isBubbleLeader", s.Routing.IsBubbleLeader },
                    { "aboardBoatIndex", s.AboardBoatIndex },
                    { "pingMs", s.PingMs },
                    { "endpoint", s.Endpoint ?? "" },
                    { "crewId", onlineCrewId },
                    { "crewName", onlineCrewName },
                    { "isCrewLeader", onlineCrewLeader },
                    { "unknownMods", s.UnknownMods ?? new List<string>() },
                });
            }

            var adminSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var whitelistSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var blacklistSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectNormalizedIds(config.AdminIds, adminSet);
            CollectNormalizedIds(config.WhitelistIds, whitelistSet);
            CollectNormalizedIds(config.BlacklistIds, blacklistSet);

            var knownList = new List<object>(database.Players.Count + 8);
            var seenKnownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sortedPlayers = new List<PlayerRecord>(database.Players.Values);
            sortedPlayers.Sort((a, b) => b.LastSeenUtcMs.CompareTo(a.LastSeenUtcMs));
            for (int i = 0; i < sortedPlayers.Count; i++)
            {
                PlayerRecord pr = sortedPlayers[i];
                string pidHex = pr.PlayerId != Guid.Empty ? pr.PlayerId.ToString("N") : "";
                if (!string.IsNullOrEmpty(pidHex)) seenKnownIds.Add(pidHex);
                pubKeyByPlayerId.TryGetValue(pidHex, out string pubHex);
                bool isAdmin = identity.IsAdmin(pr.PlayerId, pubHex) || adminSet.Contains(pidHex);
                bool isWhitelisted = identity.IsExplicitlyWhitelisted(pr.PlayerId, pubHex) || whitelistSet.Contains(pidHex);
                bool isBanned = identity.IsBanned(pr.PlayerId, pubHex) || blacklistSet.Contains(pidHex);
                if (!string.IsNullOrEmpty(pubHex))
                {
                    if (adminSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                    if (whitelistSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                    if (blacklistSet.Contains(pubHex)) seenKnownIds.Add(pubHex);
                }

                string knownCrewId = "";
                string knownCrewName = "";
                bool knownCrewLeader = false;
                if (pr.CrewId != Guid.Empty && database.Crews.TryGetValue(pr.CrewId, out CrewRecord kCrew))
                {
                    knownCrewId = kCrew.CrewId.ToString("N");
                    knownCrewName = SanitizeForLog(kCrew.Name);
                    knownCrewLeader = kCrew.LeaderPlayerId == pr.PlayerId;
                }

                int[] activeCur = economy != null
                    ? (economy.ResolveActiveWallet(pr, out _) ?? pr.Currencies ?? new int[4])
                    : (pr.Currencies ?? new int[4]);
                int[] curCopy = new int[4];
                Array.Copy(activeCur, curCopy, Math.Min(4, activeCur.Length));
                int[] resCopy = new int[4];
                if (pr.PersonalReserve != null)
                    Array.Copy(pr.PersonalReserve, resCopy, Math.Min(4, pr.PersonalReserve.Length));

                knownList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "playerId", pidHex },
                    { "name", SanitizeForLog(pr.Name) },
                    { "isOnline", pr.IsOnline },
                    { "lastSeenUtcMs", pr.LastSeenUtcMs },
                    { "currencies", curCopy },
                    { "personalReserve", resCopy },
                    { "hasCompletedInitialSpawn", pr.HasCompletedInitialSpawn },
                    { "crewId", knownCrewId },
                    { "crewName", knownCrewName },
                    { "isCrewLeader", knownCrewLeader },
                    { "supportBoatIndex", (int)pr.SupportBoatIndex },
                    { "supportSceneKey", pr.SupportSceneKey ?? "" },
                    { "isAdmin", isAdmin },
                    { "isWhitelisted", isWhitelisted },
                    { "isBanned", isBanned },
                });
            }

            var extraIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectExtraIds(HashSet<string> sourceSet)
            {
                foreach (string id in sourceSet)
                {
                    if (seenKnownIds.Contains(id)) continue;
                    if (id.Length == 64 && IdentityStore.TryDerivePlayerIdFromHexKey(id, out Guid derivedId) &&
                        seenKnownIds.Contains(derivedId.ToString("N")))
                    {
                        continue;
                    }
                    extraIds.Add(id);
                }
            }
            CollectExtraIds(adminSet);
            CollectExtraIds(whitelistSet);
            CollectExtraIds(blacklistSet);
            foreach (string id in extraIds)
            {
                knownList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "playerId", id },
                    { "name", "" },
                    { "isOnline", false },
                    { "lastSeenUtcMs", 0L },
                    { "currencies", new int[4] },
                    { "supportBoatIndex", 0 },
                    { "supportSceneKey", "" },
                    { "isAdmin", adminSet.Contains(id) },
                    { "isWhitelisted", whitelistSet.Contains(id) },
                    { "isBanned", blacklistSet.Contains(id) },
                });
            }

            var sortedVessels = new List<VesselRecord>(database.Vessels.Values);
            sortedVessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            var vesselList = new List<object>(sortedVessels.Count);
            for (int i = 0; i < sortedVessels.Count; i++)
            {
                VesselRecord v = sortedVessels[i];
                int mooredCount = 0;
                if (v.Moorings != null)
                {
                    for (int mIdx = 0; mIdx < v.Moorings.Count; mIdx++)
                    {
                        if (v.Moorings[mIdx].IsActive) mooredCount++;
                    }
                }
                string vOwnerCrewId = v.OwnerCrewId != Guid.Empty ? v.OwnerCrewId.ToString("N") : "";
                string vOwnerCrewName = v.OwnerCrewId != Guid.Empty && database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord vCrew)
                    ? SanitizeForLog(vCrew.Name)
                    : "";
                string vHullName = DescribeBoatSceneIndex(v.PrefabIndex);
                string vCustomName = SanitizeForLog(v.CustomName ?? "", VesselManifestDto.MaxCustomNameChars);
                string vDisplayName = vCustomName.Length > 0 ? vCustomName : vHullName;

                vesselList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "vesselId", v.VesselId.ToString("N") },
                    { "boatIndex", (int)v.BoatIndex },
                    { "prefabIndex", v.PrefabIndex },
                    { "hullName", vHullName },
                    { "customName", vCustomName },
                    { "displayName", vDisplayName },
                    { "ownerCrewId", vOwnerCrewId },
                    { "ownerCrewName", vOwnerCrewName },
                    { "needsInitialDockMooring", v.NeedsInitialDockMooring },
                    { "isStored", v.IsStored },
                    { "storageKind", (int)v.StorageKind },
                    { "simState", v.SimState.ToString() },
                    { "bubbleId", v.AssignedBubbleId },
                    { "x", v.RealPos.x },
                    { "y", v.RealPos.y },
                    { "z", v.RealPos.z },
                    { "hullDamage", v.HullDamage },
                    { "waterLevel", v.WaterLevel },
                    { "oakum", v.Oakum },
                    { "anchorSet", v.AnchorSet },
                    { "mooredCount", mooredCount },
                });
            }

            // Index active contracts once per snapshot. Explicit ActiveContracts below
            // still contribute even when a legacy record has no matching CrewId.
            Dictionary<Guid, HashSet<Guid>> contractsByCrew = null;
            if (database.Crews.Count > 0 && database.Contracts.Count > 0)
            {
                contractsByCrew = new Dictionary<Guid, HashSet<Guid>>();
                foreach (ContractRecord contract in database.Contracts.Values)
                {
                    if (contract == null || contract.Completed || contract.Abandoned) continue;
                    if (!contractsByCrew.TryGetValue(contract.CrewId, out var ids))
                        contractsByCrew.Add(contract.CrewId, ids = new HashSet<Guid>());
                    ids.Add(contract.ContractId);
                }
            }

            var sortedCrews = new List<CrewRecord>(database.Crews.Values);
            sortedCrews.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var crewList = new List<object>(sortedCrews.Count);
            for (int i = 0; i < sortedCrews.Count; i++)
            {
                CrewRecord c = sortedCrews[i];
                var memberIds = new List<string>(c.MemberPlayerIds.Count);
                for (int m = 0; m < c.MemberPlayerIds.Count; m++)
                    memberIds.Add(c.MemberPlayerIds[m].ToString("N"));
                var ownedBoatIndices = new List<int>(c.OwnedVesselIds.Count);
                for (int b = 0; b < c.OwnedVesselIds.Count; b++)
                {
                    if (database.Vessels.TryGetValue(c.OwnedVesselIds[b], out VesselRecord ov))
                        ownedBoatIndices.Add((int)ov.BoatIndex);
                }
                ownedBoatIndices.Sort();
                int activeMissions = 0;
                if (c.SavedMissions != null)
                {
                    for (int m = 0; m < c.SavedMissions.Count; m++)
                        if (c.SavedMissions[m].GoodPrefabIndex != 0 || c.SavedMissions[m].GoodCount != 0)
                            activeMissions++;
                }
                if (contractsByCrew != null)
                {
                    contractsByCrew.TryGetValue(c.CrewId, out var activeContractIds);
                    if (c.ActiveContracts != null)
                    {
                        for (int m = 0; m < c.ActiveContracts.Count; m++)
                        {
                            Guid cid = c.ActiveContracts[m];
                            if (database.Contracts.TryGetValue(cid, out ContractRecord cr) &&
                                cr != null && !cr.Completed && !cr.Abandoned)
                                (activeContractIds ??= new HashSet<Guid>()).Add(cid);
                        }
                    }
                    activeMissions += activeContractIds?.Count ?? 0;
                }
                crewList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "crewId", c.CrewId.ToString("N") },
                    { "name", SanitizeForLog(c.Name) },
                    { "leaderPlayerId", c.LeaderPlayerId != Guid.Empty ? c.LeaderPlayerId.ToString("N") : "" },
                    { "isGlobalSingleCrew", c.IsGlobalSingleCrew },
                    { "isExplicitTeam", c.IsExplicitTeam },
                    { "isSolo", !c.IsExplicitTeam && c.MemberPlayerIds.Count <= 1 },
                    { "useSharedTreasury", c.UseSharedTreasury },
                    { "treasury", c.Treasury ?? new int[4] },
                    { "memberPlayerIds", memberIds },
                    { "ownedBoatIndices", ownedBoatIndices },
                    { "activeMissionCount", activeMissions },
                });
            }

            var requiredMods = config.RequiredModGuids != null ? new List<string>(config.RequiredModGuids) : new List<string>();
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", resolvedState },
                { "version", serverVersion ?? "" },
                { "protocolVersion", Protocol.Version },
                { "vesselAdminVersion", 2 },
                { "worldAdminCapabilities", GetWorldAdminCapabilities() },
                { "boundPort", actualPort },
                { "bindAddress", config.BindAddress ?? "0.0.0.0" },
                { "publicEndpoint", config.PublicEndpoint ?? "" },
                { "joinLink", joinLink },
                { "uptimeSeconds", Math.Max(0L, uptimeSeconds) },
                { "utcMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                { "worldId", database.WorldId ?? "" },
                { "worldEpoch", database.WorldEpoch.ToString(CultureInfo.InvariantCulture) },
                { "recentVesselAlerts", recentVesselAlerts ?? new List<object>(0) },
                { "worldName", config.WorldName ?? "" },
                { "bootstrapOrigin", bootstrapOrigin ?? "" },
                { "startRegion", ServerConfig.FormatRegionName(database.StartRegion) },
                { "serverTick", database.ServerTick },
                { "gameDay", database.GameDay },
                { "timeOfDay", database.TimeOfDay },
                { "paused", paused },
                { "draining", draining },
                { "pauseWhenEmpty", config.PauseWhenEmpty },
                { "missionTimerMode", config.MissionTimerMode },
                { "crewMode", config.NormalizedCrewMode },
                { "spawnPolicy", config.NormalizedSpawnPolicy },
                { "allowCrewVesselTeleport", config.AllowCrewVesselTeleport },
                { "lockVesselsToCrew", config.LockVesselsToCrew },
                { "passOutRecoverToPort", config.PassOutRecoverToPort },
                { "shopsOpenAtNight", config.ShopsOpenAtNight },
                { "secretItemRespawnDays", config.SecretItemRespawnDays },
                { "sharedWallet", config.IsSingleCrewMode },
                { "allowSteamFriendJoin", config.AllowSteamFriendJoin },
                { "hasPasscode", !string.IsNullOrEmpty(config.Passcode) },
                { "maxClients", Math.Max(1, config.MaxClients) },
                { "generation", generation },
                { "lastOperationId", database.LastOperationId },
                { "replayedWalRecords", replayedWalRecords },
                { "itemCount", database.Items.Count },
                { "vesselCount", database.Vessels.Count },
                { "activeBubbles", activeBubbleCount },
                { "onlineCount", playingCount },
                { "connectedPeers", onlineSorted.Count },
                { "requiredModGuids", requiredMods },
                { "pinFirstClientMods", config.PinFirstClientMods },
                { "unknownModPolicy", config.UnknownModPolicy },
#if !THUNDERSTORE
                { "shareMods", config.ShareMods },
#endif
                { "pinnedMods", pinnedMods },
                { "enableServerPlugins", config.EnableServerPlugins },
                { "loadedServerPlugins", loadedServerPlugins ?? new List<object>(0) },
                { "onlinePlayers", onlinePlayers },
                { "knownPlayers", knownList },
                { "vessels", vesselList },
                { "crews", crewList },
            };
        }

        private List<object> BuildLoadedServerPluginsStatus()
        {
            var v4Guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<object>();
            for (int i = 0; i < _v4Plugins.Count; i++)
            {
                RegisteredV4Plugin v4 = _v4Plugins[i];
                if (v4 == null || v4.Metadata == null) continue;
                v4Guids.Add(v4.Metadata.Guid ?? "");
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "guid", v4.Metadata.Guid ?? "" },
                    { "name", v4.Metadata.DisplayName ?? "" },
                    { "version", v4.Metadata.Version ?? "" },
                    { "apiVersion", v4.Metadata.ApiVersion },
                    { "faulted", v4.FaultGuard.Suspended },
                    { "suspended", v4.FaultGuard.Suspended },
                    { "errorCount", v4.FaultGuard.TotalErrorCount },
                });
            }

            ServerPluginRegistrationInfo[] infos = PluginHost != null
                ? PluginHost.GetPluginInfos()
                : Array.Empty<ServerPluginRegistrationInfo>();
            for (int i = 0; i < infos.Length; i++)
            {
                ServerPluginRegistrationInfo p = infos[i];
                if (v4Guids.Contains(p.PluginGuid ?? "")) continue;
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "guid", p.PluginGuid ?? "" },
                    { "name", p.DisplayName ?? "" },
                    { "version", p.Version ?? "" },
                    { "apiVersion", p.ApiVersion },
                    { "faulted", p.Suspended },
                    { "suspended", p.Suspended },
                    { "errorCount", p.ErrorCount },
                });
            }
            return list;
        }
        private static void CollectNormalizedIds(List<string> rawList, HashSet<string> dest)
        {
            if (rawList == null) return;
            for (int i = 0; i < rawList.Count; i++)
            {
                if (IdentityStore.TryNormalizePersistentIdentifier(rawList[i], out string norm))
                    dest.Add(norm);
            }
        }

    }
}
