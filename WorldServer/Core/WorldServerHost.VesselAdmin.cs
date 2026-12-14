using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly HashSet<Guid> _pendingRestoredVesselItems = new HashSet<Guid>();

        internal static Row AdminError(string error) => new Row { ["error"] = error };
        private static string Field(Row r, string key) => SimpleJson.GetString(r, key, "");

        internal static Row OfflineVesselAdmin(string world, ServerConfig cfg, Row request)
        {
            if (!Directory.Exists(world)) return AdminError("missingWorld");
            if (Field(request, "mode") != "apply")
                return InspectWorldOfflineObject(world, cfg, "", request);
            using (var writer = new CheckpointWriter(world))
            {
                try { writer.AcquireWorldLock(); }
                catch (IOException) { return AdminError("locked"); }
                var read = InspectWorldOfflineObject(world, cfg, "", request);
                if (!read.ContainsKey("ready")) return read;
                using (var host = new WorldServerHost(world, new OfflineNoOpTransport(), cfg, writer, offlineMaintenanceMode: true))
                {
                    host._shutdownSaved = true;
                    var result = VesselAdmin(host.Database, host, request);
                    if (result.ContainsKey("applied")) host.WriteAndPruneCheckpoint();
                    return result;
                }
            }
        }

        private readonly Dictionary<string, Func<Row, Row>> _customPanelRpcHandlers =
            new Dictionary<string, Func<Row, Row>>(StringComparer.OrdinalIgnoreCase);

        internal void RegisterPanelRpcHandler(string actionName, Func<Row, Row> handler)
        {
            if (string.IsNullOrWhiteSpace(actionName) || handler == null) return;
            _customPanelRpcHandlers[actionName.Trim()] = handler;
        }

        internal void UnregisterPanelRpcHandler(string actionName)
        {
            if (string.IsNullOrWhiteSpace(actionName)) return;
            _customPanelRpcHandlers.Remove(actionName.Trim());
        }

        internal Row RunPanelRpc(Row request)
        {
            if (_draining) return AdminError("busy");
            string action = Field(request, "action");
            if (!string.IsNullOrEmpty(action) && _customPanelRpcHandlers.TryGetValue(action, out Func<Row, Row> custom))
            {
                try { return custom(request) ?? new Row { ["ok"] = true }; }
                catch (Exception ex) { return AdminError(ex.Message ?? "failed"); }
            }
            return VesselAdmin(Database, this, request);
        }

        internal Row RunVesselAdmin(Row request) => _draining ? AdminError("busy") : VesselAdmin(Database, this, request);

        // Only ports with surveyed or plugin-registered water-side anchorage poses.
        private static bool HasAnchorage(PortCatalogService ports, int port)
            => ports != null ? ports.HasSurveyedAnchorage(port) : VesselSpawnService.HasSurveyedAnchorage(port);

        private static Row VesselAdmin(WorldDatabase db, WorldServerHost host, Row req, PortCatalogService portCatalogOverride = null, VesselCatalogService vesselCatalogOverride = null)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            string mode = Field(req, "mode"), action = Field(req, "action"), note = Field(req, "note");
            string op = Field(req, "operationId"), expected = Field(req, "fingerprint");
            if (mode == "apply" || mode == "operation")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return mode == "operation" || prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
                if (mode == "operation") return AdminError("unknown");
            }
            string Player(Guid id) => db.Players.TryGetValue(id, out var p) ? p.Name : "";
            object Coord(float f) => IsFinite(f) ? (object)f : null;
            bool IsRemote(Vector3 pos)
            {
                bool found = ports != null ? ports.FindNearestPort(pos, out _, out float distance)
                    : WorldPortCatalog.FindNearestPort(pos, out _, out distance);
                return !found || distance > 130000;
            }
            Row Summary(VesselRecord v) => new Row
            {
                ["id"] = v.VesselId.ToString("N"), ["boat"] = v.BoatIndex,
                ["name"] = v.CustomName ?? "", ["hull"] = vesselCatalog.DescribeHull(v.PrefabIndex),
                ["owner"] = Player(v.OriginalOwnerPlayerId), ["ownerId"] = v.OriginalOwnerPlayerId.ToString("N"),
                ["crew"] = db.Crews.TryGetValue(v.OwnerCrewId, out var c) ? c.Name : "",
                ["crewId"] = v.OwnerCrewId.ToString("N"), ["storage"] = v.StorageKind, ["note"] = v.StorageNote,
                ["x"] = Coord(v.RealPos.x), ["y"] = Coord(v.RealPos.y), ["z"] = Coord(v.RealPos.z),
                ["damage"] = Coord(v.HullDamage), ["water"] = Coord(v.WaterLevel), ["moorings"] = v.Moorings.Count,
                ["outlier"] = !IsFinite(v.RealPos.x) || !IsFinite(v.RealPos.y) || !IsFinite(v.RealPos.z) ||
                    !IsFinite(v.Rot) || Math.Abs(v.RealPos.y) > 1000 || IsRemote(v.RealPos),
                ["clone"] = v.BoatIndex >= WorldDatabase.FirstClonedBoatIndex
            };
            if (mode == "list")
            {
                string query = Field(req, "q").Trim();
                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0));
                int storage = SimpleJson.GetInt(req, "storage", -1);
                var rows = new List<Row>();
                int count = 0;
                foreach (var v in db.Vessels.Values.OrderBy(x => x.BoatIndex))
                {
                    if (storage >= 0 && storage != v.StorageKind) continue;
                    var row = Summary(v);
                    if (query.Length > 0 && !new[] { "id","boat","name","hull","owner","ownerId","crew","crewId" }
                        .Any(k => Convert.ToString(row[k]).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    if (count++ >= offset && rows.Count < 50) rows.Add(row);
                }
                return new Row { ["rows"] = rows, ["total"] = count, ["world"] = db.WorldId,
                    ["ports"] = (ports?.GetAllPorts() ?? WorldPortCatalog.Ports).Where(p => HasAnchorage(ports, p.PortIndex)).Select(p => new Row { ["id"] = p.PortIndex, ["name"] = p.Name }).ToList() };
            }
            if ((mode != "preview" && mode != "apply") || note.Length > 240 ||
                !Guid.TryParse(Field(req, "id"), out Guid id) || !db.Vessels.TryGetValue(id, out var vessel)) return AdminError("invalid");
            bool hide = action == "trash" || action == "quarantine";
            bool move = action == "restore" || action == "recover";
            if (!(action == "trash" && vessel.StorageKind != 3 ||
                  action == "quarantine" && vessel.StorageKind <= 1 ||
                  action == "restore" && vessel.IsStored ||
                  !vessel.IsStored && (action == "recover" || action == "level" || action == "repair" || action == "drain")))
                return AdminError("transition");

            var blocked = new List<string>();
            var aboard = new List<string>();
            var offline = new List<string>();
            var facts = new List<string>();
            ushort boat = vessel.BoatIndex;
            if (!db.VesselByBoatIndex.TryGetValue(boat, out var mapped) || mapped != id ||
                db.Vessels.Values.Any(x => x.BoatIndex == boat && x.VesselId != id)) blocked.Add("index");
            if (!hide && !move && (!IsFinite(vessel.RealPos) || !IsFinite(vessel.Rot))) blocked.Add("pose");
            if (vessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
            if (host != null)
            {
                if (host.Handovers.HasActiveHandover(boat)) blocked.Add("handover");
                if (host.Dice.HasTableOn(boat)) blocked.Add("dice");
                foreach (var s in host._sessionsById.Values)
                    if (s.AboardBoatIndex == boat) aboard.Add(s.PlayerName);
            }
            foreach (var p in db.Players.Values)
            {
                if (!EconomyEngine.SupportsVessel(db, p, vessel, out bool conflict))
                {
                    if (conflict) blocked.Add("support");
                    continue;
                }
                if (host != null && host._sessionsById.Values.Any(s => s.PlayerId == p.PlayerId)) aboard.Add(p.Name);
                else offline.Add(p.Name);
                facts.Add($"p{p.PlayerId}/{p.SupportVesselId}/{p.SupportBoatIndex}");
            }
            if (aboard.Count != 0) blocked.Add("aboard");
            var cargo = new HashSet<uint>(db.Contracts.Values.Where(c => !c.Completed && !c.Abandoned).SelectMany(c => c.CargoItemIds));
            var belts = new HashSet<uint>(db.Players.Values.SelectMany(p => p.BeltItemIds ?? Array.Empty<uint>()));
            var items = new Dictionary<uint, int>();
            int foreign = 0, missions = 0;
            var visited = new HashSet<uint>();
            foreach (var item in db.Items.Values)
            {
                if (item.Placement == ItemPlacementKind.Tombstone) continue;
                var cur = item;
                bool related = false, bad = false, held = false;
                visited.Clear();
                while (true)
                {
                    related |= cur.VesselId == id;
                    if (!visited.Add(cur.ItemId) || visited.Count > 64 || cur.Placement == ItemPlacementKind.Tombstone)
                    { bad = true; break; }
                    if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt || belts.Contains(cur.ItemId))
                    { held = true; break; }
                    if (cur.ParentItemId == 0) break;
                    if (!db.Items.TryGetValue(cur.ParentItemId, out cur)) { bad = true; break; }
                }
                if (held)
                {
                    if (related && cur.Placement != ItemPlacementKind.PlayerHand && cur.Placement != ItemPlacementKind.PlayerBelt)
                        blocked.Add("container");
                    continue;
                }
                if (bad || visited.Count > 8)
                {
                    if (related || item.LastConfirmedVesselId == id) blocked.Add("container");
                    continue;
                }
                bool validRoot = cur.Placement == ItemPlacementKind.WorldShore
                    ? cur.VesselId == Guid.Empty
                    : cur.Placement == ItemPlacementKind.VesselDeck
                        ? cur.VesselId != Guid.Empty && db.Vessels.ContainsKey(cur.VesselId)
                        : (cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture) &&
                          (cur.VesselId == Guid.Empty || db.Vessels.ContainsKey(cur.VesselId));
                if (!validRoot)
                {
                    if (related) blocked.Add("container");
                    continue;
                }
                if (cur.VesselId != id || cur.Placement == ItemPlacementKind.WorldShore)
                    continue;
                items.Add(item.ItemId, visited.Count);
                facts.Add($"i{item.ItemId}/{item.ParentItemId}/{item.LifecycleRevision}/{item.OwnerPlayerId}/{item.OwnerCrewId}/{item.AccessMode}");
                if (cargo.Contains(item.ItemId) || item.MissionIndex >= 0 || host?._liveMissionCargoItemIds.Contains(item.ItemId) == true) missions++;
                if ((item.OwnerPlayerId != Guid.Empty && item.OwnerPlayerId != vessel.OriginalOwnerPlayerId) ||
                    (item.OwnerCrewId != Guid.Empty && item.OwnerCrewId != vessel.OwnerCrewId) ||
                    (item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == Guid.Empty) ||
                    (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == Guid.Empty)) foreign++;
            }
            if (hide && foreign > 0) blocked.Add("foreign");
            if (hide && missions > 0) blocked.Add("mission");
            int portId = SimpleJson.GetInt(req, "port", -1);
            Vector3 berth = Vector3.zero;
            if (move)
            {
                if (!HasAnchorage(ports, portId) || !(ports != null ? ports.TryGetPort(portId, out var port) : WorldPortCatalog.TryGetPort(portId, out port))) blocked.Add("port");
                else
                {
                    float clearance = VesselSpawnService.GetHullAnchorageClearance(vessel.PrefabIndex, vesselCatalog);
                    berth = VesselSpawnService.FindPortHarbourAnchoragePose(
                        db,
                        port.PortIndex,
                        clearance,
                        out _,
                        excludeVesselId: id,
                        portCatalog: ports);
                    foreach (var other in db.Vessels.Values)
                    {
                        if (other.IsStored || other.VesselId == id) continue;
                        float required = Math.Max(clearance, VesselSpawnService.GetHullAnchorageClearance(other.PrefabIndex, vesselCatalog));
                        float dx = other.RealPos.x - berth.x, dz = other.RealPos.z - berth.z;
                        if (dx * dx + dz * dz < required * required) { blocked.Add("occupied"); break; }
                    }
                }
            }
            bool last = hide && !vessel.AdminStored && !db.Vessels.Values.Any(x => x.VesselId != id && !x.AdminStored && x.OwnerCrewId == vessel.OwnerCrewId);
            var linked = new HashSet<VesselRecord>();
            int incoming = 0, outgoing = 0;
            if (hide || move)
            {
                var writer = new NetDataWriter();
                foreach (var x in db.Vessels.Values)
                foreach (var m in x.Moorings)
                {
                    if (m == null || (x != vessel && !(m.IsVesselTarget && m.TargetBoatIndex == boat))) continue;
                    if (x == vessel) outgoing++;
                    else
                    {
                        incoming++;
                        if (linked.Add(x) && host != null && host.Handovers.HasActiveHandover(x.BoatIndex))
                            blocked.Add("handover");
                    }
                    writer.Reset();
                    m.Write(writer);
                    facts.Add($"m{x.VesselId}/{x.Generation}/{Convert.ToBase64String(writer.Data, 0, writer.Length)}");
                }
            }
            facts.Sort(StringComparer.Ordinal);
            Vector3 shore = db.DefaultSpawnPos;
            if (shore == Vector3.zero || !IsReasonablePos(shore))
            {
                int region = Math.Max(0, Math.Min(2, db.StartRegion));
                WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out shore, out _, out _, out _, out _, out _, out _);
            }
            var signature = new Row { ["world"] = db.WorldId, ["vessel"] = id.ToString("N"), ["generation"] = vessel.Generation,
                ["owner"] = vessel.OriginalOwnerPlayerId.ToString(), ["crew"] = vessel.OwnerCrewId.ToString(),
                ["boat"] = boat, ["state"] = vessel.StorageKind, ["last"] = last, ["action"] = action, ["note"] = note,
                ["port"] = portId, ["items"] = facts, ["shoreX"] = shore.x, ["shoreZ"] = shore.z, ["x"] = berth.x, ["z"] = berth.z };
            string fingerprint;
            using (var hash = SHA256.Create())
                fingerprint = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(signature, false))));
            if (mode == "preview")
                return new Row { ["vessel"] = Summary(vessel), ["blocked"] = blocked.Distinct().ToArray(),
                    ["portName"] = (ports != null ? ports.TryGetPort(portId, out var selectedPort) : WorldPortCatalog.TryGetPort(portId, out selectedPort)) ? selectedPort.Name : "—",
                    ["incomingMoorings"] = incoming, ["outgoingMoorings"] = outgoing,
                    ["items"] = items.Count, ["foreign"] = foreign, ["missions"] = missions, ["last"] = last,
                    ["aboard"] = aboard.Distinct().ToArray(), ["offline"] = offline, ["fingerprint"] = fingerprint };
            if (blocked.Count > 0 || fingerprint != expected || (last && Field(req, "confirm") != boat.ToString())) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };
            // Live movement and container transfers are not journalled. Persist the exact
            // validated graph before the WAL can refer to it, even if the process dies immediately.
            host.WriteAndPruneCheckpoint(adminBaseline: true);
            host.Economy.CommitAdminVessel(vessel, action, op, fingerprint, note, berth, shore, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (host._sessionsById.Count != 0)
                foreach (var source in linked)
                {
                    if (source.IsStored) continue;
                    host.PublishItemUpdate(new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone, ErrorReason = "admin-moorings",
                        BoatIndex = source.BoatIndex, VesselId = source.VesselId, OwnerCrewId = source.OwnerCrewId,
                        Manifest = host.BuildVesselManifest(source)
                    });
                }
            host.NotifyAdminVessel(vessel, items.OrderBy(i => i.Value).ThenBy(i => i.Key).Select(i => i.Key).ToList(), action);
            return new Row { ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["port"] = portId,
                ["items"] = items.Count, ["offline"] = offline.Count, ["incomingMoorings"] = incoming, ["outgoingMoorings"] = outgoing };
        }

        private void NotifyAdminVessel(VesselRecord v, List<uint> items, string action)
        {
            if (_sessionsById.Count == 0) return;
            bool maintenance = action == "repair" || action == "drain" || action == "level";
            if (!maintenance)
            {
                InvalidateRefitLeasesForBoat(v.BoatIndex);
                _lastFarStateTickByBoat.Remove(v.BoatIndex);
                Handovers.CancelBoat(v.BoatIndex);
                Clusterer.ResetVesselBubbleAffinity(v.BoatIndex);
                foreach (var bubble in Clusterer.CurrentBubbles.Values) bubble.SimulatedBoatIndices.Remove(v.BoatIndex);
                v.SuppressPoseUpdatesUntilLogicMs = CurrentLogicMs() + 3000;
            }
            var notice = new VesselLifecycleStateMsg
            {
                Kind = v.IsStored ? VesselLifecycleStateMsg.KindRemovedSoldVessel :
                    action == "restore" || maintenance ? VesselLifecycleStateMsg.KindSpawnedPurchasedClone : VesselLifecycleStateMsg.KindRecoveredVesselTeleport,
                Succeeded = true, BoatIndex = v.BoatIndex, VesselId = v.VesselId, OwnerCrewId = v.OwnerCrewId,
                ErrorReason = v.IsStored ? "stored" : action == "restore" ? "restored" : maintenance ? "admin-" + action : "",
                RealPos = v.IsStored ? Vector3.zero : v.RealPos, Rot = v.IsStored ? Quaternion.identity : v.Rot
            };
            if (!v.IsStored) notice.Manifest = BuildVesselManifest(v);
            PublishItemUpdate(notice);
            if (v.IsStored)
            {
                _pendingRestoredVesselItems.Remove(v.VesselId);
                for (int i = items.Count - 1; i >= 0; i--)
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)items[i] });
            }
            else if (action == "restore")
            {
                // Defer nested item snapshots until a bubble actually wakes the hull so far-away
                // clients cannot later resurrect items consumed or moved in another bubble.
                _pendingRestoredVesselItems.Add(v.VesselId);
            }
            if (!maintenance)
            {
                StepClustering(CurrentLogicMs(), forceRun: true);
                BroadcastCrewRosterToAllPlaying();
                string lifecycleKind = v.IsStored ? "stored" : (action == "restore" ? "restored" : (action == "recover" ? "recovered" : action));
                PublishVesselLifecycleEvent(lifecycleKind, v);
            }
        }

        private void FlushPendingRestoredVesselItems()
        {
            if (_pendingRestoredVesselItems.Count == 0) return;
            if (_sessionsById.Count == 0)
            {
                _pendingRestoredVesselItems.Clear();
                return;
            }
            List<Guid> completed = null;
            foreach (Guid vesselId in _pendingRestoredVesselItems)
            {
                if (!Database.Vessels.TryGetValue(vesselId, out VesselRecord v) || v == null || v.IsStored)
                {
                    (completed ?? (completed = new List<Guid>())).Add(vesselId);
                    continue;
                }
                if (v.AssignedBubbleId == 0u ||
                    !Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId, out ActiveBubble bubble) ||
                    bubble == null || !bubble.SimulatedBoatIndices.Contains(v.BoatIndex))
                    continue;

                var recipients = new List<WorldClientSession>();
                foreach (uint netId in bubble.MemberNetIds)
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession peer) && peer != null)
                        recipients.Add(peer);
                if (recipients.Count == 0) continue;

                var ordered = CollectRestoredVesselItemsParentFirst(Database, vesselId);
                // DeckItems is capped and cannot represent crate membership. Direct server
                // snapshots use body-local poses, in parent-first order on the lifecycle channel.
                foreach (uint itemId in ordered)
                {
                    var item = Database.Items[itemId];
                    var spawn = new SpawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item, IsSnapshot = true, IsBaselineItem = true,
                        InstanceId = (int)itemId, PrefabIndex = item.PrefabIndex, Revision = item.ItemRevision,
                        Frame = CoordFrame.Boat, BoatIndex = v.BoatIndex, Pos = item.LocalPos, Rot = item.LocalRot,
                        CrateId = (int)item.ParentItemId, Attached = item.Placement == ItemPlacementKind.Fixture,
                        CargoPort = TryExtractCargoInventorySlot(item.SceneKey, out int slot) && slot >= 100 ? slot - 100 : -1,
                        MissionIndex = item.MissionIndex, Sold = true, Nailed = item.Nailed,
                        Health = item.Health, Amount = item.Amount, Extras = item.ExtraValues ?? Array.Empty<float>()
                    };
                    var ownership = new ItemOwnershipMsg
                    {
                        ItemId = item.ItemId, Mode = (byte)item.AccessMode,
                        Owner = item.AccessMode == ItemAccessMode.Crew ? item.OwnerCrewId : item.OwnerPlayerId,
                        MissionIndex = item.MissionIndex,
                    };
                    for (int r = 0; r < recipients.Count; r++)
                    {
                        WorldClientSession peer = recipients[r];
                        if (!_sessionsById.ContainsKey(peer.SessionId)) continue;
                        if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                        {
                            _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, spawn);
                            _transport.SendToPeer(peer.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, ownership);
                        }
                        else if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                        {
                            EnqueueCatchUp(peer, PeerExt.InteractiveChannel, spawn);
                            EnqueueCatchUp(peer, PeerExt.InteractiveChannel, ownership);
                        }
                    }
                }
                (completed ?? (completed = new List<Guid>())).Add(vesselId);
            }
            if (completed != null)
                for (int i = 0; i < completed.Count; i++) _pendingRestoredVesselItems.Remove(completed[i]);
        }

        private static List<uint> CollectRestoredVesselItemsParentFirst(WorldDatabase db, Guid vesselId)
        {
            var items = new Dictionary<uint, int>();
            var visited = new HashSet<uint>();
            foreach (var item in db.Items.Values)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                var cur = item;
                bool skip = false;
                visited.Clear();
                while (true)
                {
                    if (!visited.Add(cur.ItemId) || visited.Count > 8 ||
                        cur.Placement == ItemPlacementKind.Tombstone ||
                        cur.Placement == ItemPlacementKind.PlayerHand ||
                        cur.Placement == ItemPlacementKind.PlayerBelt)
                    { skip = true; break; }
                    if (cur.ParentItemId == 0u) break;
                    if (!db.Items.TryGetValue(cur.ParentItemId, out cur) || cur == null) { skip = true; break; }
                }
                if (skip || cur.Placement == ItemPlacementKind.WorldShore || cur.VesselId != vesselId) continue;
                items[item.ItemId] = visited.Count;
            }
            return items.OrderBy(i => i.Value).ThenBy(i => i.Key).Select(i => i.Key).ToList();
        }
    }
}
