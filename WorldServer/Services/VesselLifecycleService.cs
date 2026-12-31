using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning vessel lifecycle, spawning, recovery, renaming, crew assignment,
    /// and post-gate vessel packet handlers.
    /// </summary>
    public sealed class VesselDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public VesselDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.VesselPurchaseOrHouseRequest, (in PacketDispatchContext ctx) =>
                _host.HandleVesselPurchaseOrHouseRequestExternal(ctx.Session, (VesselPurchaseOrHouseRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.BoatPurchase, (in PacketDispatchContext ctx) =>
                HandleBoatPurchase(ctx.Session, (BoatPurchaseMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.RecoverVesselRequest, (in PacketDispatchContext ctx) =>
                _host.HandleRecoverVesselRequestExternal(ctx.Session, (RecoverVesselRequestMsg)ctx.Message, ctx.LogicNowMs));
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
            => VesselSpawnService.PlanStarterSpawn(_host.Database, region, prefabIndex, _host.Ports,
                _host.VesselCatalog, reserveShowcase: false);

        public VesselSpawnPlan PlanPurchaseSpawn(int portIndex, int prefabIndex, Vector3 requestedPos, Quaternion requestedRot)
        {
            Vector3 reqPos = requestedPos;
            if (reqPos == Vector3.zero && _host.Ports.TryGetPort(portIndex, out PortCatalogEntry port))
                reqPos = new Vector3(port.X, 0f, port.Z);
            return VesselSpawnService.PlanPurchaseSpawn(_host.Database, prefabIndex, 0, reqPos, requestedRot, _host.Ports, _host.VesselCatalog);
        }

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

        private void HandleBoatPurchase(WorldClientSession session, BoatPurchaseMsg boatPurchase, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !boatPurchase.Owned ||
                boatPurchase.SceneIndex <= 0 ||
                boatPurchase.SceneIndex >= WorldDatabase.FirstClonedBoatIndex ||
                WorldPortCatalog.IsHouseSceneIndex((ushort)boatPurchase.SceneIndex))
                return;

            if (_host.ClaimPurchasedBoatIfTrackedExternal(session.PlayerId, (ushort)boatPurchase.SceneIndex, wallNowMs) != null)
            {
                _host.StepClustering(logicNowMs, forceRun: true);
                foreach (var other in _host.SessionsByIdInternal.Values)
                {
                    if (other.SessionId != session.SessionId && other.Stage == PeerJoinStage.Playing)
                        _host.TransportInternal.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, boatPurchase);
                }
                _host.BroadcastCrewRosterExternal();
            }
        }
    }
}
