using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service facade over vessel lifecycle, spawning, recovery, and storage operations.
    /// Enforces server-thread affinity for authoritative mutations.
    /// </summary>
    public sealed class VesselDomainService
    {
        private readonly WorldServerHost _host;

        public VesselDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public IReadOnlyList<VesselRecord> GetAllVessels(bool includeStored = false)
        {
            lock (_host.WalTx.SyncRoot)
            {
                var list = new List<VesselRecord>(_host.Database.Vessels.Count);
                foreach (VesselRecord v in _host.Database.Vessels.Values)
                {
                    if (v == null) continue;
                    if (!includeStored && v.IsStored) continue;
                    list.Add(v);
                }
                return list;
            }
        }

        public bool TryGetVessel(Guid vesselId, out VesselRecord vessel)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Vessels.TryGetValue(vesselId, out vessel) && vessel != null;
        }

        public bool TryGetVesselByBoatIndex(ushort boatIndex, out VesselRecord vessel)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.TryGetVesselByBoatIndex(boatIndex, out vessel) && vessel != null;
        }

        public VesselSpawnPlan PlanStarterSpawn(int region, int prefabIndex = 10)
            => VesselSpawnService.PlanStarterSpawn(_host.Database, region, prefabIndex, _host.Ports);

        public VesselSpawnPlan PlanPurchaseSpawn(int portIndex, int prefabIndex, Vector3 requestedPos, Quaternion requestedRot)
            => VesselSpawnService.PlanPurchaseSpawn(_host.Database, prefabIndex, portIndex, requestedPos, requestedRot, _host.Ports, _host.VesselCatalog);

        public bool RenameVessel(Guid actorPlayerId, Guid crewId, ushort boatIndex, string customName, bool bypassLeaderCheck, out VesselRecord renamed, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(RenameVessel));
            Guid targetVesselId = Guid.Empty;
            if (boatIndex > 0)
            {
                lock (_host.WalTx.SyncRoot)
                {
                    if (crewId != Guid.Empty && _host.Database.Vessels.ContainsKey(crewId))
                    {
                        targetVesselId = crewId;
                    }
                    else if (!bypassLeaderCheck && crewId != Guid.Empty && !_host.Economy.IsSingleCrewMode &&
                             _host.Database.TryGetVesselByBoatIndex(boatIndex, out VesselRecord byBoat) &&
                             byBoat != null && byBoat.OwnerCrewId != crewId)
                    {
                        renamed = null;
                        error = "Your crew does not own this vessel.";
                        return false;
                    }
                }
            }
            else
            {
                targetVesselId = crewId;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.RenameCrewVessel(actorPlayerId, targetVesselId, boatIndex, customName, bypassLeaderCheck, nowMs, out renamed, out error);
            if (ok && renamed != null)
            {
                _host.NotifyVesselMetadataChangedExternal(renamed, "renamed");
            }
            return ok;
        }

        public bool AssignVesselToCrew(ushort boatIndex, Guid targetCrewId, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(AssignVesselToCrew));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.AssignVesselToCrew(boatIndex, targetCrewId, nowMs, out error);
            if (ok && _host.Database.TryGetVesselByBoatIndex(boatIndex, out VesselRecord assigned) && assigned != null)
            {
                _host.NotifyVesselMetadataChangedExternal(assigned, "reassigned");
            }
            return ok;
        }

        public int SweepIdleStarterBoats()
        {
            _host.Scheduler.AssertServerThread(nameof(SweepIdleStarterBoats));
            return _host.SweepIdleStarterBoats(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _host.ClockMs);
        }

        public Dictionary<string, object> RunVesselAdminAction(Dictionary<string, object> request)
        {
            _host.Scheduler.AssertServerThread(nameof(RunVesselAdminAction));
            return _host.RunVesselAdmin(request);
        }

        /// <summary>
        /// Single Write Path for programmatic / plugin vessel spawning:
        /// unified port planning -> VesselSpawnPlanningEvent -> WAL commit ->
        /// VesselLifecycleStateMsg -> clustering -> roster -> VesselLifecycleEvent.
        /// </summary>
        public bool SpawnVessel(
            int prefabIndex,
            int portIndex,
            Guid ownerCrewId,
            Guid ownerPlayerId,
            Vector3 requestedPos,
            Quaternion requestedRot,
            out ushort boatIndex,
            out Guid vesselId,
            out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(SpawnVessel));
            boatIndex = 0;
            vesselId = Guid.Empty;

            Vector3 reqPos = requestedPos;
            if (reqPos == Vector3.zero && _host.Ports.TryGetPort(portIndex, out PortCatalogEntry port))
                reqPos = new Vector3(port.X, 0f, port.Z);

            VesselSpawnPlan plan = VesselSpawnService.PlanPurchaseSpawn(_host.Database, prefabIndex, 0, reqPos, requestedRot, _host.Ports, _host.VesselCatalog);
            if (!_host.Economy.TryRunVesselSpawnPlanningHook(ref plan, prefabIndex, isStarterSpawn: false, out string denyReason))
            {
                error = string.IsNullOrEmpty(denyReason) ? "Vessel spawn denied." : denyReason;
                return false;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginSpawnVessel(prefabIndex, ownerCrewId, ownerPlayerId, plan, nowMs, out VesselRecord spawned, out error))
                return false;

            boatIndex = spawned.BoatIndex;
            vesselId = spawned.VesselId;
            _host.PublishItemUpdateExternal(new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                Succeeded = true,
                BoatIndex = spawned.BoatIndex,
                VesselId = spawned.VesselId,
                OwnerCrewId = spawned.OwnerCrewId,
                Manifest = _host.BuildVesselManifestExternal(spawned),
            });
            _host.StepClustering(_host.CurrentLogicMsExternal(), forceRun: true);
            _host.BroadcastCrewRosterExternal();
            _host.PublishVesselLifecycleEvent("spawned", spawned);
            return true;
        }
    }

    /// <summary>
    /// Domain service facade over wallets, treasury, economy adjustments, and reputation.
    /// </summary>
    public sealed class EconomyDomainService
    {
        private readonly WorldServerHost _host;

        public EconomyDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool IsSingleCrewMode => _host.Economy.IsSingleCrewMode;
        public ulong DomainRevision => _host.Database.DomainRevision;

        public OperationReceiptMsg AdjustWallet(Guid playerId, int currencyRegion, int delta, bool allowDebt = false)
        {
            _host.Scheduler.AssertServerThread(nameof(AdjustWallet));
            if (playerId == Guid.Empty)
                throw new ArgumentException("PlayerId must not be empty.", nameof(playerId));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            OperationReceiptMsg receipt = _host.Economy.ApplyWalletDeltaExplicit(
                playerId,
                Guid.NewGuid(),
                currencyRegion,
                delta,
                allowDebt,
                nowMs);
            if ((OperationReceiptStatus)receipt.Status == OperationReceiptStatus.Applied)
                _host.NotifyWalletChangedExternal(playerId);
            return receipt;
        }

        public bool AdjustCrewTreasury(Guid crewId, int currencyRegion, int delta, bool allowDebt, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(AdjustCrewTreasury));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.AdjustCrewTreasuryExplicit(crewId, currencyRegion, delta, allowDebt, nowMs, out error);
            if (ok) _host.NotifyCrewWalletChangedExternal(crewId);
            return ok;
        }

        public bool CreateContract(
            int originPortId,
            int destinationPortId,
            int goodPrefabIndex,
            int goodCount,
            int totalPrice,
            int currencyIndex,
            int dueDay,
            Guid crewId,
            out Guid contractId,
            out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(CreateContract));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return _host.Economy.PluginCreateContract(
                originPortId, destinationPortId, goodPrefabIndex, goodCount, totalPrice, currencyIndex, dueDay, crewId, nowMs,
                out contractId, out error);
        }

        public bool CompleteContract(Guid contractId, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(CompleteContract));
            Guid crewId = Guid.Empty;
            lock (_host.WalTx.SyncRoot)
            {
                if (_host.Database.Contracts.TryGetValue(contractId, out ContractRecord cr) && cr != null)
                    crewId = cr.CrewId;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool ok = _host.Economy.PluginCompleteContract(contractId, nowMs, out error);
            if (ok && crewId != Guid.Empty)
                _host.NotifyCrewWalletChangedExternal(crewId);
            return ok;
        }
    }

    /// <summary>
    /// Domain service facade over world clock, pause control, and gameplay notices.
    /// </summary>
    public sealed class WorldEnvironmentDomainService
    {
        private readonly WorldServerHost _host;

        public WorldEnvironmentDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool IsPaused => _host.IsPaused;
        public int GameDay => _host.Database.GameDay;
        public float TimeOfDay => _host.Database.TimeOfDay;
        public long ServerTick => _host.Database.ServerTick;

        public void SetPaused(bool paused)
        {
            _host.Scheduler.AssertServerThread(nameof(SetPaused));
            _host.ExecuteAdminCommand(paused ? "pause on" : "pause off");
        }

        public void SetTimeOfDay(float hours, int? gameDay = null)
        {
            _host.Scheduler.AssertServerThread(nameof(SetTimeOfDay));
            if (float.IsNaN(hours) || float.IsInfinity(hours))
                throw new ArgumentOutOfRangeException(nameof(hours));
            float wrapped = hours % 24f;
            if (wrapped < 0f) wrapped += 24f;
            _host.Database.TimeOfDay = wrapped;
            if (gameDay.HasValue && gameDay.Value >= 1)
                _host.Database.GameDay = gameDay.Value;
            _host.BroadcastWorldClockExternal();
        }

        public void SendNoticeToPlayer(uint targetNetId, GameplayNoticeKind kind, string text)
        {
            _host.Scheduler.AssertServerThread(nameof(SendNoticeToPlayer));
            _host.SendGameplayNoticeExternal(targetNetId, 0u, kind, text);
        }

        public void BroadcastNotice(GameplayNoticeKind kind, string text, uint bubbleId = 0u)
        {
            _host.Scheduler.AssertServerThread(nameof(BroadcastNotice));
            _host.SendGameplayNoticeExternal(0u, bubbleId, kind, text);
        }
    }

    /// <summary>
    /// Domain service facade over crews, membership queries, and social features.
    /// </summary>
    public sealed class CrewDomainService
    {
        private readonly WorldServerHost _host;

        public CrewDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool TryGetCrew(Guid crewId, out CrewRecord crew)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Crews.TryGetValue(crewId, out crew) && crew != null;
        }

        public bool TryGetPlayerCrew(Guid playerId, out CrewRecord crew)
        {
            lock (_host.WalTx.SyncRoot)
            {
                if (_host.Database.Players.TryGetValue(playerId, out PlayerRecord pr) &&
                    pr != null && pr.CrewId != Guid.Empty &&
                    _host.Database.Crews.TryGetValue(pr.CrewId, out crew) && crew != null)
                {
                    return true;
                }
                crew = null;
                return false;
            }
        }
    }

    /// <summary>
    /// Domain service facade over bubble clustering and spatial queries.
    /// </summary>
    public sealed class BubbleDomainService
    {
        private readonly WorldServerHost _host;

        public BubbleDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public int ActiveBubbleCount => _host.ActiveBubbleCount;

        public ClusterStepResult ForceRecluster()
        {
            _host.Scheduler.AssertServerThread(nameof(ForceRecluster));
            return _host.StepClustering(_host.ClockMs, forceRun: true);
        }
    }

    /// <summary>
    /// Domain service facade over player moderation (kick/ban/unban/whitelist/op).
    /// </summary>
    public sealed class ModerationDomainService
    {
        private readonly WorldServerHost _host;

        public ModerationDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void KickPeer(uint netId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(KickPeer));
            _host.KickPeerExternal(netId, reason);
        }

        public void BanPlayer(Guid playerId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(BanPlayer));
            _host.BanPlayerExternal(playerId, reason);
        }

        private static readonly HashSet<string> AllowedModerationCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "kick", "ban", "unban", "banlist", "whitelist", "op", "deop", "players", "status",
        };

        public string ExecuteModerationCommand(string commandLine)
        {
            _host.Scheduler.AssertServerThread(nameof(ExecuteModerationCommand));
            string trimmed = (commandLine ?? "").Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("Command line must not be empty.", nameof(commandLine));
            int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t' });
            string verb = spaceIdx > 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
            if (!AllowedModerationCommands.Contains(verb))
                throw new UnauthorizedAccessException("Moderation permission cannot execute non-moderation command '" + verb + "'.");
            return _host.ExecuteAdminCommand(trimmed);
        }
    }

    /// <summary>
    /// Domain service facade over peer authentication, join sessions, and online player lookups.
    /// </summary>
    public sealed class AuthAndJoinService
    {
        private readonly WorldServerHost _host;

        public AuthAndJoinService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public int ConnectedPeerCount => _host.Sessions.ConnectedCount;
        public int PlayingCount => _host.Sessions.PlayingCount;

        public bool TryGetSessionByNetId(uint netId, out WorldClientSession session)
            => _host.Sessions.TryGetByNetId(netId, out session);

        public bool TryGetSessionByPlayerId(Guid playerId, out WorldClientSession session)
            => _host.Sessions.TryGetByPlayerId(playerId, out session);

        public bool IsAdmin(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsAdmin(playerId, pubKeyHex);

        public bool IsBanned(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsBanned(playerId, pubKeyHex);
    }

    /// <summary>
    /// Domain service facade over authoritative item queries and lifecycle mutations.
    /// </summary>
    public sealed class ItemDomainService
    {
        private readonly WorldServerHost _host;

        public ItemDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool TryGetItem(uint itemId, out ItemRecord item)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Items.TryGetValue(itemId, out item) && item != null;
        }

        public IReadOnlyList<ItemRecord> GetItemsOnVessel(Guid vesselId)
        {
            lock (_host.WalTx.SyncRoot)
            {
                var list = new List<ItemRecord>();
                foreach (ItemRecord item in _host.Database.Items.Values)
                {
                    if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                    if (item.VesselId == vesselId)
                        list.Add(item);
                }
                return list;
            }
        }

        /// <summary>
        /// Single Write Path for spawning an authoritative item with scoped replication
        /// (vessel bubble or parked-vessel restore queue, or horizontal shore radius).
        /// </summary>
        public bool SpawnItem(
            int prefabIndex,
            ItemPlacementKind placement,
            Guid vesselId,
            Vector3 pos,
            Quaternion rot,
            Guid ownerPlayerId,
            Guid ownerCrewId,
            out uint itemId,
            out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(SpawnItem));
            itemId = 0u;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginSpawnItem(
                prefabIndex,
                placement,
                vesselId,
                pos,
                rot,
                ownerPlayerId,
                ownerCrewId,
                nowMs,
                out ItemRecord spawned,
                out error))
            {
                return false;
            }
            itemId = spawned.ItemId;
            ushort boatIdx = 0;
            VesselRecord targetVessel = null;
            if (spawned.VesselId != Guid.Empty &&
                _host.Database.Vessels.TryGetValue(spawned.VesselId, out VesselRecord vr) &&
                vr != null)
            {
                targetVessel = vr;
                boatIdx = vr.BoatIndex;
            }
            _host.PublishScopedPluginItemSpawn(spawned, targetVessel, new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item,
                IsSnapshot = true,
                IsBaselineItem = true,
                Attached = spawned.Placement == ItemPlacementKind.Fixture,
                CargoPort = -1,
                MissionIndex = spawned.MissionIndex,
                InstanceId = (int)spawned.ItemId,
                PrefabIndex = spawned.PrefabIndex,
                Revision = spawned.ItemRevision,
                Frame = boatIdx != 0 ? CoordFrame.Boat : CoordFrame.World,
                BoatIndex = boatIdx,
                Pos = spawned.LocalPos,
                Rot = spawned.LocalRot,
                Sold = true,
                Health = spawned.Health,
                Amount = spawned.Amount,
            });
            return true;
        }

        public bool DespawnItem(uint itemId, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(DespawnItem));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginDespawnItem(itemId, nowMs, out error))
                return false;
            _host.PublishItemUpdateExternal(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)itemId });
            return true;
        }

        public bool SetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, ItemAccessMode mode, out string error)
        {
            _host.Scheduler.AssertServerThread(nameof(SetItemOwner));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!_host.Economy.PluginSetItemOwner(itemId, ownerPlayerId, ownerCrewId, mode, nowMs, out error))
                return false;
            _host.PublishItemUpdateExternal(new ItemOwnershipMsg
            {
                ItemId = itemId,
                Mode = (byte)mode,
                Owner = mode == ItemAccessMode.Crew ? ownerCrewId : ownerPlayerId,
                MissionIndex = -1,
            });
            return true;
        }
    }

    /// <summary>
    /// Domain service facade over exclusive houses and owned property queries.
    /// </summary>
    public sealed class HouseDomainService
    {
        private readonly WorldServerHost _host;

        public HouseDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public IReadOnlyDictionary<ushort, Guid> GetOwnedHousesSnapshot()
        {
            lock (_host.WalTx.SyncRoot)
                return new Dictionary<ushort, Guid>(_host.Database.OwnedHouses);
        }

        public bool TryGetHouseOwner(ushort houseSceneIndex, out Guid ownerCrewId)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.OwnedHouses.TryGetValue(houseSceneIndex, out ownerCrewId) && ownerCrewId != Guid.Empty;
        }
    }
}
