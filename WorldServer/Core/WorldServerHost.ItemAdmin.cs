using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private static HashSet<Guid> BuildOnlinePlayerSet(WorldServerHost host)
        {
            if (host == null || host._offlineMaintenanceMode) return null;
            var set = new HashSet<Guid>();
            foreach (WorldClientSession s in host._sessionsById.Values)
            {
                if (s != null && s.PlayerId != Guid.Empty)
                    set.Add(s.PlayerId);
            }
            return set;
        }

        private static string FormatAccessMode(ItemAccessMode mode)
        {
            switch (mode)
            {
                case ItemAccessMode.Personal: return "personal";
                case ItemAccessMode.Crew: return "crew";
                default: return "public";
            }
        }

        private static bool TryParseAccessMode(string raw, out ItemAccessMode mode)
        {
            mode = ItemAccessMode.Public;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "public":
                case "0":
                    mode = ItemAccessMode.Public;
                    return true;
                case "personal":
                case "1":
                    mode = ItemAccessMode.Personal;
                    return true;
                case "crew":
                case "2":
                    mode = ItemAccessMode.Crew;
                    return true;
                default:
                    return false;
            }
        }

        private static string FilterStr(Row req, Row filters, string key)
        {
            if (filters != null)
            {
                string v = Field(filters, key);
                if (!string.IsNullOrEmpty(v)) return v;
            }
            return Field(req, key);
        }

        private static bool FilterBool(Row req, Row filters, string key, bool fallback = false)
        {
            if (filters != null && filters.ContainsKey(key))
                return SimpleJson.GetBool(filters, key, fallback);
            if (req != null && req.ContainsKey(key))
                return SimpleJson.GetBool(req, key, fallback);
            return fallback;
        }

        private static int FilterInt(Row req, Row filters, string key, int fallback = -1)
        {
            if (filters != null && filters.ContainsKey(key))
                return SimpleJson.GetInt(filters, key, fallback);
            if (req != null && req.ContainsKey(key))
                return SimpleJson.GetInt(req, key, fallback);
            return fallback;
        }

        private static bool IsLooseShore(ItemGraphNode node) => node.HasRealPos &&
            (node.EffectiveLocationKind == "Shore" || node.EffectiveLocationKind == "ShoreContainer");

        private static bool IsUnderwater(ItemGraphNode node) => IsLooseShore(node) &&
            node.Item.Placement == ItemPlacementKind.WorldShore && node.RealPos.y < -2f;

        private static double AdminDistance(Vector3 a, Vector3 b)
        {
            double x = (double)a.x - b.x, z = (double)a.z - b.z;
            return Math.Sqrt(x * x + z * z);
        }

        private static float AdminRadius(Row input, string key)
        {
            float radius = SimpleJson.GetFloat(input, key, 100);
            return IsFinite(radius) ? Math.Max(1f, Math.Min(500f, radius)) : 100;
        }

        private static Row ItemAdmin(
            WorldDatabase db,
            WorldServerHost host,
            Row req,
            PortCatalogService portCatalogOverride = null,
            VesselCatalogService vesselCatalogOverride = null,
            ItemCatalogService itemCatalogOverride = null,
            bool skipAdminBaseline = false, List<Vector3> reservedPositions = null,
            ItemGraphSnapshot sharedGraph = null, List<Action<string, long>> plannedMoves = null)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            ItemCatalogService itemCatalog = host?.ItemCatalog ?? itemCatalogOverride ?? ItemCatalogService.Default;
            bool isOffline = host == null || host._offlineMaintenanceMode;

            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string action = Field(req, "action").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            string op = Field(req, "operationId");
            string expected = Field(req, "fingerprint");

            if (mode == "apply")
            {
                if (!Guid.TryParseExact(op, "N", out _)) return AdminError("operation");
                string prior = EconomyEngine.FindAdminReceipt(db, op);
                if (prior != null)
                    return prior == expected ? new Row { ["applied"] = true, ["operationId"] = op } : AdminError("conflict");
            }

            var onlinePlayers = BuildOnlinePlayerSet(host);
            var graph = sharedGraph ?? ItemGraphAnalyzer.Build(
                db,
                ports,
                vesselCatalog,
                host?._liveMissionCargoItemIds,
                onlinePlayers);

            string PlayerName(Guid pid) => pid != Guid.Empty && db.Players.TryGetValue(pid, out var p) && p != null ? (p.Name ?? "") : "";
            string CrewName(Guid cid) => cid != Guid.Empty && db.Crews.TryGetValue(cid, out var c) && c != null ? (c.Name ?? "") : "";
            string PortName(int pIdx) => pIdx >= 0 && (ports != null ? ports.TryGetPort(pIdx, out var pe) : WorldPortCatalog.TryGetPort(pIdx, out pe)) ? pe.Name : "";
            object Finite(float f) => IsFinite(f) ? (object)f : null;

            Vector3? near = null;

            Row BuildItemRow(ItemGraphNode node)
            {
                ItemRecord it = node.Item;
                string vesselName = "";
                if (node.EffectiveVesselId != Guid.Empty && db.Vessels.TryGetValue(node.EffectiveVesselId, out VesselRecord vr) && vr != null)
                    vesselName = !string.IsNullOrWhiteSpace(vr.CustomName) ? vr.CustomName : vesselCatalog.DescribeHull(vr.PrefabIndex);
                return new Row
                {
                    ["id"] = it.ItemId,
                    ["prefabIndex"] = it.PrefabIndex,
                    ["name"] = itemCatalog.DescribeItem(it.PrefabIndex),
                    ["category"] = itemCatalog.GetCategory(it.PrefabIndex),
                    ["isContainer"] = itemCatalog.IsContainerPrefab(it.PrefabIndex) || node.DirectChildCount > 0,
                    ["placement"] = it.Placement.ToString(),
                    ["locationKind"] = node.EffectiveLocationKind,
                    ["vesselId"] = node.EffectiveVesselId != Guid.Empty ? node.EffectiveVesselId.ToString("N") : "",
                    ["boat"] = node.EffectiveBoatIndex,
                    ["vesselName"] = vesselName,
                    ["vesselStorage"] = node.VesselStorageKind,
                    ["onStoredVessel"] = node.OnStoredVessel,
                    ["parentItemId"] = it.ParentItemId,
                    ["rootItemId"] = node.RootItemId,
                    ["depth"] = node.Depth,
                    ["directChildren"] = node.DirectChildCount,
                    ["childCount"] = node.DirectChildCount,
                    ["underwater"] = IsUnderwater(node),
                    ["distanceMeters"] = near.HasValue && node.HasRealPos ? (double?)AdminDistance(node.RealPos, near.Value) : null,
                    ["descendants"] = node.TotalDescendantCount,
                    ["portId"] = node.PortIndex,
                    ["portName"] = PortName(node.PortIndex),
                    ["cargoCarrierId"] = node.CargoCarrierId >= 0 ? (object)node.CargoCarrierId : null,
                    ["houseSceneIndex"] = node.HouseSceneIndex,
                    ["sceneKey"] = it.SceneKey ?? "",
                    ["accessMode"] = FormatAccessMode(it.AccessMode),
                    ["ownerId"] = it.OwnerPlayerId != Guid.Empty ? it.OwnerPlayerId.ToString("N") : "",
                    ["owner"] = PlayerName(it.OwnerPlayerId),
                    ["crewId"] = it.OwnerCrewId != Guid.Empty ? it.OwnerCrewId.ToString("N") : "",
                    ["crew"] = CrewName(it.OwnerCrewId),
                    ["holderId"] = it.HolderPlayerId != Guid.Empty ? it.HolderPlayerId.ToString("N") : "",
                    ["holder"] = PlayerName(it.HolderPlayerId),
                    ["heldOnline"] = node.HeldByOnlinePlayer,
                    ["isMission"] = node.IsMissionCargo,
                    ["missionIndex"] = it.MissionIndex,
                    ["missionContractId"] = node.MissionContractId != Guid.Empty ? node.MissionContractId.ToString("N") : "",
                    ["nailed"] = it.Nailed,
                    ["health"] = Finite(it.Health),
                    ["amount"] = Finite(it.Amount),
                    ["x"] = node.HasRealPos ? Finite(node.RealPos.x) : null,
                    ["y"] = node.HasRealPos ? Finite(node.RealPos.y) : null,
                    ["z"] = node.HasRealPos ? Finite(node.RealPos.z) : null,
                    ["anomalies"] = node.Anomalies.ToArray(),
                    ["tombstoneReason"] = it.TombstoneReason ?? "",
                };
            }

            if (mode == "list")
            {
                Row filters = SubObj(req, "filters");
                string q = FilterStr(req, filters, "q").Trim();
                string placement = FilterStr(req, filters, "placement").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(placement)) placement = "all";
                string storageFilter = FilterStr(req, filters, "storage").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(storageFilter)) storageFilter = "all";
                string vesselIdStr = FilterStr(req, filters, "vesselId").Trim();
                Guid filterVesselId = Guid.Empty;
                if (!string.IsNullOrEmpty(vesselIdStr)) Guid.TryParse(vesselIdStr, out filterVesselId);
                int filterBoat = FilterInt(req, filters, "boatIndex", -1);
                if (filterBoat < 0) filterBoat = FilterInt(req, filters, "boat", -1);
                int filterParent = FilterInt(req, filters, "parentItemId", -1);
                string ownerIdStr = FilterStr(req, filters, "ownerId").Trim();
                Guid filterOwnerId = Guid.Empty;
                if (!string.IsNullOrEmpty(ownerIdStr)) Guid.TryParse(ownerIdStr, out filterOwnerId);
                string crewIdStr = FilterStr(req, filters, "crewId").Trim();
                Guid filterCrewId = Guid.Empty;
                if (!string.IsNullOrEmpty(crewIdStr)) Guid.TryParse(crewIdStr, out filterCrewId);
                bool missionOnly = FilterBool(req, filters, "missionOnly", false);
                bool anomaliesOnly = FilterBool(req, filters, "anomaliesOnly", false);
                bool includeTombstones = FilterBool(req, filters, "includeTombstones", false) || placement == "tombstone";

                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0));
                int limit = Math.Max(1, Math.Min(50, SimpleJson.GetInt(req, "limit", 50)));

                var rows = new List<Row>();
                int total = 0;

                bool underwaterOnly = FilterBool(req, filters, "underwaterOnly");
                string nearId = FilterStr(req, filters, "nearVesselId");
                Row point = filters != null && (filters.ContainsKey("nearX") || filters.ContainsKey("nearZ")) ? filters : req;
                if (point.ContainsKey("nearX") || point.ContainsKey("nearZ"))
                {
                    if (nearId.Length != 0 || !TryAdminPoint(point, "nearX", "nearZ", out Vector3 centre))
                        return AdminError("invalid");
                    near = centre;
                }
                else if (nearId.Length != 0)
                {
                    if (!Guid.TryParseExact(nearId, "N", out Guid vid) ||
                        !db.Vessels.TryGetValue(vid, out var origin) || !IsFinite(origin.RealPos)) return AdminError("invalid");
                    near = origin.RealPos;
                }
                float radius = AdminRadius(filters?.ContainsKey("radiusMeters") == true ? filters : req, "radiusMeters");
                IEnumerable<ItemGraphNode> candidates = graph.Nodes.Values;
                if (underwaterOnly) candidates = candidates.Where(IsUnderwater);
                candidates = near.HasValue
                    ? candidates.Where(n => IsLooseShore(n) && AdminDistance(n.RealPos, near.Value) <= radius)
                        .OrderBy(n => AdminDistance(n.RealPos, near.Value)).ThenBy(n => n.ItemId)
                    : candidates.OrderBy(n => n.ItemId);
                foreach (ItemGraphNode node in candidates)
                {
                    ItemRecord it = node.Item;
                    bool isTombstone = it.Placement == ItemPlacementKind.Tombstone;
                    if (isTombstone && !includeTombstones) continue;

                    switch (placement)
                    {
                        case "vessel":
                            if (node.EffectiveLocationKind != "VesselDeck" &&
                                node.EffectiveLocationKind != "VesselContainer" &&
                                node.EffectiveLocationKind != "VesselFixture") continue;
                            break;
                        case "shore":
                            if (node.EffectiveLocationKind != "Shore" &&
                                node.EffectiveLocationKind != "ShoreContainer") continue;
                            break;
                        case "warehouse":
                            if (node.EffectiveLocationKind != "PortWarehouse") continue;
                            break;
                        case "house":
                            if (node.EffectiveLocationKind != "House") continue;
                            break;
                        case "hand_belt":
                            if (node.EffectiveLocationKind != "PlayerHand" &&
                                node.EffectiveLocationKind != "PlayerBelt") continue;
                            break;
                        case "tombstone":
                            if (!isTombstone) continue;
                            break;
                        case "broken":
                            if (node.EffectiveLocationKind != "Broken") continue;
                            break;
                    }

                    if (storageFilter == "active_only" && node.OnStoredVessel) continue;
                    if (storageFilter == "stored_only" && !node.OnStoredVessel) continue;
                    if (filterVesselId != Guid.Empty && node.EffectiveVesselId != filterVesselId && it.VesselId != filterVesselId) continue;
                    if (filterBoat >= 0 && node.EffectiveBoatIndex != filterBoat) continue;
                    if (filterParent >= 0 && it.ParentItemId != (uint)filterParent) continue;
                    if (filterOwnerId != Guid.Empty && it.OwnerPlayerId != filterOwnerId && it.HolderPlayerId != filterOwnerId) continue;
                    if (filterCrewId != Guid.Empty && it.OwnerCrewId != filterCrewId) continue;
                    if (missionOnly && !node.IsMissionCargo) continue;
                    if (anomaliesOnly && node.Anomalies.Count == 0) continue;

                    Row row = BuildItemRow(node);
                    if (q.Length > 0)
                    {
                        bool match =
                            it.ItemId.ToString(CultureInfo.InvariantCulture).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            it.PrefabIndex.ToString(CultureInfo.InvariantCulture).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Convert.ToString(row["name"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Convert.ToString(row["owner"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Convert.ToString(row["crew"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Convert.ToString(row["vesselName"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Convert.ToString(row["sceneKey"]).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (node.EffectiveBoatIndex > 0 && node.EffectiveBoatIndex.ToString(CultureInfo.InvariantCulture).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!match) continue;
                    }

                    if (total++ >= offset && rows.Count < limit)
                        rows.Add(row);
                }

                return new Row
                {
                    ["world"] = db.WorldId,
                    ["total"] = total,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["rows"] = rows,
                    ["summary"] = new Row
                    {
                        ["activeTotal"] = graph.ActiveTotal,
                        ["storedVesselItems"] = graph.StoredVesselItems,
                        ["tombstones"] = graph.Tombstones,
                        ["anomalies"] = graph.Anomalies,
                        ["offlineHands"] = graph.OfflineHands,
                        ["missionCargo"] = graph.MissionCargo,
                    },
                    ["ports"] = (ports?.GetAllPorts() ?? WorldPortCatalog.Ports)
                        .Select(p => new Row { ["id"] = p.PortIndex, ["name"] = p.Name })
                        .ToList(),
                    ["vessels"] = db.Vessels.Values
                        .OrderBy(v => v.BoatIndex)
                        .Select(v => new Row
                        {
                            ["id"] = v.VesselId.ToString("N"),
                            ["boat"] = v.BoatIndex,
                            ["name"] = !string.IsNullOrWhiteSpace(v.CustomName) ? v.CustomName : vesselCatalog.DescribeHull(v.PrefabIndex),
                            ["storage"] = v.StorageKind,
                        })
                        .ToList(),
                    ["crews"] = db.Crews.Values
                        .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(c => new Row { ["id"] = c.CrewId.ToString("N"), ["name"] = c.Name ?? "" })
                        .ToList(),
                    ["players"] = db.Players.Values
                        .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(p => new Row { ["id"] = p.PlayerId.ToString("N"), ["name"] = p.Name ?? "", ["crewId"] = p.CrewId.ToString("N") })
                        .ToList(),
                };
            }

            if (!uint.TryParse(Field(req, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint itemId) ||
                itemId == 0u ||
                !graph.Nodes.TryGetValue(itemId, out ItemGraphNode targetNode))
            {
                return AdminError("invalid");
            }

            ItemRecord targetItem = targetNode.Item;

            if (mode == "detail")
            {
                var row = BuildItemRow(targetNode);
                row["itemRevision"] = targetItem.ItemRevision;
                row["lifecycleRevision"] = targetItem.LifecycleRevision;
                row["slotKey"] = targetItem.SlotKey;
                row["localX"] = Finite(targetItem.LocalPos.x);
                row["localY"] = Finite(targetItem.LocalPos.y);
                row["localZ"] = Finite(targetItem.LocalPos.z);
                row["lastTickUtcMs"] = targetItem.LastTickUtcMs;

                var parentChain = new List<Row>();
                for (int i = 0; i < targetNode.ParentChain.Count; i++)
                {
                    uint pid = targetNode.ParentChain[i];
                    db.Items.TryGetValue(pid, out ItemRecord pRec);
                    parentChain.Add(new Row
                    {
                        ["id"] = pid,
                        ["prefabIndex"] = pRec?.PrefabIndex ?? -1,
                        ["name"] = pRec != null ? itemCatalog.DescribeItem(pRec.PrefabIndex) : ("#" + pid),
                        ["tombstone"] = pRec != null && pRec.Placement == ItemPlacementKind.Tombstone,
                    });
                }

                var children = new List<Row>();
                if (graph.ChildrenByParent.TryGetValue(itemId, out List<uint> direct))
                {
                    for (int i = 0; i < direct.Count && children.Count < 50; i++)
                    {
                        if (graph.Nodes.TryGetValue(direct[i], out ItemGraphNode cn))
                        {
                            children.Add(new Row
                            {
                                ["id"] = cn.ItemId,
                                ["prefabIndex"] = cn.Item.PrefabIndex,
                                ["name"] = itemCatalog.DescribeItem(cn.Item.PrefabIndex),
                                ["descendants"] = cn.TotalDescendantCount,
                                ["isMission"] = cn.IsMissionCargo,
                            });
                        }
                    }
                }

                Row vesselSummary = null;
                if (targetNode.EffectiveVesselId != Guid.Empty &&
                    db.Vessels.TryGetValue(targetNode.EffectiveVesselId, out VesselRecord ev) && ev != null)
                {
                    vesselSummary = new Row
                    {
                        ["id"] = ev.VesselId.ToString("N"),
                        ["boat"] = ev.BoatIndex,
                        ["name"] = !string.IsNullOrWhiteSpace(ev.CustomName) ? ev.CustomName : vesselCatalog.DescribeHull(ev.PrefabIndex),
                        ["storage"] = ev.StorageKind,
                        ["owner"] = PlayerName(ev.OriginalOwnerPlayerId),
                        ["crew"] = CrewName(ev.OwnerCrewId),
                    };
                }

                var moveBlocks = new List<string>();
                var ownerBlocks = new List<string>();
                var deleteBlocks = new List<string>();
                if (targetItem.Placement == ItemPlacementKind.Tombstone)
                {
                    moveBlocks.Add("tombstone");
                    ownerBlocks.Add("tombstone");
                    deleteBlocks.Add("tombstone");
                }
                else
                {
                    if (targetNode.HeldByOnlinePlayer)
                    {
                        moveBlocks.Add("held_online");
                        ownerBlocks.Add("held_online");
                        deleteBlocks.Add("held_online");
                    }
                    if (targetNode.IsMissionCargo)
                    {
                        ownerBlocks.Add("mission");
                        deleteBlocks.Add("mission");
                    }
                    if (targetNode.EffectiveLocationKind == "PlayerBelt" || graph.BeltOwnerByItemId.ContainsKey(itemId))
                        deleteBlocks.Add("held_belt");
                    if (!isOffline)
                        deleteBlocks.Add("offlineOnly");
                }

                var availableActions = new List<string>();
                if (targetItem.Placement != ItemPlacementKind.Tombstone)
                {
                    availableActions.Add("move");
                    availableActions.Add("set-owner");
                    availableActions.Add("delete");
                }

                return new Row
                {
                    ["world"] = db.WorldId,
                    ["item"] = row,
                    ["parentChain"] = parentChain,
                    ["children"] = children,
                    ["vesselSummary"] = vesselSummary,
                    ["availableActions"] = availableActions,
                    ["actionBlocks"] = new Row
                    {
                        ["move"] = moveBlocks.ToArray(),
                        ["set-owner"] = ownerBlocks.ToArray(),
                        ["delete"] = deleteBlocks.ToArray(),
                    },
                };
            }

            if ((mode != "preview" && mode != "apply") || note.Length > 240)
                return AdminError("invalid");

            if (targetItem.Placement == ItemPlacementKind.Tombstone)
                return AdminError("invalid");

            if (action != "move" && action != "set-owner" && action != "delete")
                return AdminError("invalid");

            if (action == "delete" && !isOffline)
                return AdminError("offlineOnly");

            var subtree = graph.CollectSubtreeParentFirst(itemId, out bool hasCycle, out bool depthOverflow, out int subtreeDepth);
            var blocked = new List<string>();
            Row targetObj = SubObj(req, "target") ?? new Row();

            // Check online held status across whole subtree.
            bool anyHeldOnline = targetNode.HeldByOnlinePlayer;
            bool anyInBelt = targetNode.EffectiveLocationKind == "PlayerBelt" || graph.BeltOwnerByItemId.ContainsKey(itemId);
            bool anyMission = targetNode.IsMissionCargo;
            for (int i = 0; i < subtree.Count; i++)
            {
                if (graph.Nodes.TryGetValue(subtree[i], out ItemGraphNode sn))
                {
                    if (sn.HeldByOnlinePlayer) anyHeldOnline = true;
                    if (sn.EffectiveLocationKind == "PlayerBelt" || graph.BeltOwnerByItemId.ContainsKey(sn.ItemId)) anyInBelt = true;
                    if (sn.IsMissionCargo) anyMission = true;
                }
            }
            if (anyHeldOnline) blocked.Add("held_online");

            // Check source vessel yard / handover.
            VesselRecord srcVessel = null;
            if (targetNode.EffectiveVesselId != Guid.Empty && db.Vessels.TryGetValue(targetNode.EffectiveVesselId, out srcVessel) && srcVessel != null)
            {
                if (srcVessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
                if (host != null && !host._offlineMaintenanceMode && host.Handovers.HasActiveHandover(srcVessel.BoatIndex))
                    blocked.Add("handover");
            }

            // Action-specific validation & plan
            ItemPlacementKind newPlacement = targetItem.Placement;
            Guid newVesselId = Guid.Empty;
            VesselRecord dstVessel = null;
            uint newParentId = 0u;
            string newSceneKey = "";
            Vector3 newPos = Vector3.zero;
            Quaternion newRot = Quaternion.identity;
            string targetSummary = "";
            ItemAccessMode newAccessMode = targetItem.AccessMode;
            Guid newOwnerPlayerId = targetItem.OwnerPlayerId;
            Guid newOwnerCrewId = targetItem.OwnerCrewId;
            bool applyToChildren = SimpleJson.GetBool(targetObj, "applyToChildren", false);
            bool forceMission = SimpleJson.GetBool(targetObj, "forceMission", false);
            bool allowBelt = SimpleJson.GetBool(targetObj, "allowBelt", false);
            bool brokenNodeOnly = false;
            string layoutWarning = "";

            if (action == "move")
            {
                if (hasCycle || targetNode.Anomalies.Contains("cycle")) blocked.Add("cycle");
                if (targetNode.Anomalies.Contains("missing_parent") || targetNode.Anomalies.Contains("parent_tombstoned"))
                {
                    // Moving a broken orphan out of a missing/tombstoned parent is allowed to repair it!
                }
                if (depthOverflow || subtreeDepth > 8) blocked.Add("depth");

                string targetKind = Field(targetObj, "kind").Trim().ToLowerInvariant();
                if (targetKind == "vessel_deck")
                {
                    if (!Guid.TryParse(Field(targetObj, "vesselId"), out Guid dstVid) ||
                        !db.Vessels.TryGetValue(dstVid, out dstVessel) || dstVessel == null)
                    {
                        blocked.Add("target_vessel");
                    }
                    else
                    {
                        if (dstVessel.IsStored) blocked.Add("target_stored");
                        if (dstVessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
                        if (host != null && !host._offlineMaintenanceMode && host.Handovers.HasActiveHandover(dstVessel.BoatIndex))
                            blocked.Add("handover");
                        newPlacement = ItemPlacementKind.VesselDeck;
                        newVesselId = dstVessel.VesselId;
                        newParentId = 0u;
                        newSceneKey = "";
                        if (!AdminItemPlacementLayout.TryDeck(dstVessel.PrefabIndex,
                            AdminItemPlacementLayout.Occupied(db, newVesselId, itemId), reservedPositions,
                            out newPos, out layoutWarning)) blocked.Add("deck_full");
                        targetSummary = "#" + dstVessel.BoatIndex + " " +
                            (!string.IsNullOrWhiteSpace(dstVessel.CustomName) ? dstVessel.CustomName : vesselCatalog.DescribeHull(dstVessel.PrefabIndex));
                    }
                }
                else if (targetKind == "container")
                {
                    int rawParent = SimpleJson.GetInt(targetObj, "parentItemId", 0);
                    if (rawParent <= 0 || !graph.Nodes.TryGetValue((uint)rawParent, out ItemGraphNode dstCont) ||
                        dstCont.Item == null || dstCont.Item.Placement == ItemPlacementKind.Tombstone)
                    {
                        blocked.Add("container");
                    }
                    else
                    {
                        uint dstParentId = (uint)rawParent;
                        if (dstParentId == itemId || subtree.Contains(dstParentId))
                            blocked.Add("cycle");
                        if (dstCont.EffectiveLocationKind == "PlayerHand" || dstCont.EffectiveLocationKind == "PlayerBelt")
                            blocked.Add("held_online");
                        if (dstCont.EffectiveLocationKind == "PortWarehouse")
                            blocked.Add("target_unsupported");
                        if (dstCont.OnStoredVessel)
                            blocked.Add("target_stored");
                        if (dstCont.Depth + 1 + subtreeDepth > 8)
                            blocked.Add("depth");
                        if (dstCont.EffectiveVesselId != Guid.Empty &&
                            db.Vessels.TryGetValue(dstCont.EffectiveVesselId, out dstVessel) && dstVessel != null)
                        {
                            if (dstVessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
                            if (host != null && !host._offlineMaintenanceMode && host.Handovers.HasActiveHandover(dstVessel.BoatIndex))
                                blocked.Add("handover");
                        }
                        newPlacement = ItemPlacementKind.Container;
                        newVesselId = dstCont.EffectiveVesselId;
                        newParentId = dstParentId;
                        newSceneKey = "";
                        newPos = Vector3.zero;
                        targetSummary = "Container #" + dstParentId + " (" + itemCatalog.DescribeItem(dstCont.Item.PrefabIndex) + ")";
                    }
                }
                else if (targetKind == "port_pier")
                {
                    int portId = SimpleJson.GetInt(targetObj, "portId", SimpleJson.GetInt(req, "port", -1));
                    bool foundPort = ports != null ? ports.TryGetPort(portId, out PortCatalogEntry pe) : WorldPortCatalog.TryGetPort(portId, out pe);
                    if (!foundPort)
                    {
                        blocked.Add("port");
                    }
                    else
                    {
                        newPlacement = ItemPlacementKind.WorldShore;
                        newVesselId = Guid.Empty;
                        newParentId = 0u;
                        newSceneKey = "";
                        var berths = ports?.GetAllBerthsForPort(portId) ?? VesselSpawnService.GetAllSurveyedBerths(portId);
                        Vector3 along = berths.Count > 0 ? berths[0].Rot * Vector3.forward : Vector3.right;
                        var occupied = AdminItemPlacementLayout.Occupied(db, Guid.Empty, itemId);
                        bool placed = AdminItemPlacementLayout.TryPier(ResolvePortPierDropPos(ports, pe), along,
                            occupied, reservedPositions, out newPos);
                        // A whole hull is unloaded along every berth of the port, not only the first one.
                        for (int b = 1; !placed && b < berths.Count && SimpleJson.GetBool(targetObj, "allBerths", false); b++)
                        {
                            Vector3 dock = berths[b].ToBerth().PlayerDockPos;
                            placed = IsFinite(dock) && dock != Vector3.zero && AdminItemPlacementLayout.TryPier(
                                dock + Vector3.up * .5f, berths[b].Rot * Vector3.forward, occupied, reservedPositions, out newPos);
                        }
                        if (!placed) blocked.Add("pier_full");
                        if (!IsFinite(newPos)) blocked.Add("pose");
                        targetSummary = pe.Name;
                    }
                }
                else if (targetKind == "port_warehouse")
                {
                    blocked.Add("target_unsupported");
                }
                else
                {
                    blocked.Add("target_unsupported");
                }
            }
            else if (action == "set-owner")
            {
                if (!TryParseAccessMode(Field(targetObj, "accessMode"), out newAccessMode))
                    blocked.Add("invalid_mode");

                if (newAccessMode == ItemAccessMode.Personal)
                {
                    if (!Guid.TryParse(Field(targetObj, "ownerPlayerId"), out newOwnerPlayerId) || !db.Players.ContainsKey(newOwnerPlayerId))
                        blocked.Add("target_owner");
                    newOwnerCrewId = Guid.Empty;
                    targetSummary = "Personal: " + PlayerName(newOwnerPlayerId);
                }
                else if (newAccessMode == ItemAccessMode.Crew)
                {
                    if (!Guid.TryParse(Field(targetObj, "ownerCrewId"), out newOwnerCrewId) || !db.Crews.ContainsKey(newOwnerCrewId))
                        blocked.Add("target_crew");
                    newOwnerPlayerId = Guid.Empty;
                    targetSummary = "Crew: " + CrewName(newOwnerCrewId);
                }
                else
                {
                    newOwnerPlayerId = Guid.Empty;
                    newOwnerCrewId = Guid.Empty;
                    targetSummary = "Public";
                }

                if (applyToChildren)
                {
                    if (anyMission) blocked.Add("mission");
                }
                else if (targetNode.IsMissionCargo)
                {
                    blocked.Add("mission");
                }
            }
            else if (action == "delete")
            {
                if (anyInBelt && !allowBelt) blocked.Add("held_belt");
                bool hasStructuralAnomaly = targetNode.Anomalies.Contains("non_finite_pose") ||
                                            targetNode.Anomalies.Contains("missing_parent") ||
                                            targetNode.Anomalies.Contains("parent_tombstoned") ||
                                            targetNode.Anomalies.Contains("cycle") ||
                                            targetNode.Anomalies.Contains("depth_overflow") ||
                                            targetNode.Anomalies.Contains("missing_vessel");
                if (anyMission && !(forceMission && hasStructuralAnomaly)) blocked.Add("mission");
                for (int i = 0; i < subtree.Count; i++)
                {
                    uint tid = subtree[i];
                    if (db.IsNativeLampSocketEndpoint(tid) ||
                        (host != null && host.BlocksPendingNativeLampEndpoint(tid)) ||
                        (db.Items.TryGetValue(tid, out var ti) && ti != null &&
                         (ti.NativeWall.HasValue || ti.NativeSocket != NativeSocketKind.None)))
                    {
                        blocked.Add("nativeFixture");
                        break;
                    }
                }
                if (hasCycle || depthOverflow)
                {
                    bool hasRepairableBroken = targetNode.Anomalies.Contains("missing_parent") ||
                                               targetNode.Anomalies.Contains("parent_tombstoned") ||
                                               targetNode.Anomalies.Contains("non_finite_pose");
                    if (hasRepairableBroken)
                    {
                        brokenNodeOnly = true;
                        subtree = new List<uint> { itemId };
                    }
                    else
                    {
                        blocked.Add("container");
                    }
                }
            }

            List<uint> affectedIds = (action == "set-owner" && !applyToChildren)
                ? new List<uint> { itemId }
                : subtree;

            // Build deterministic SHA-256 fingerprint.
            var facts = new List<string>(affectedIds.Count + 4);
            var sortedAffected = affectedIds.OrderBy(x => x).ToList();
            for (int i = 0; i < sortedAffected.Count; i++)
            {
                if (db.Items.TryGetValue(sortedAffected[i], out ItemRecord ir) && ir != null)
                {
                    facts.Add($"i{ir.ItemId}/{ir.ParentItemId}/{(byte)ir.Placement}/{ir.VesselId:N}/{ir.HolderPlayerId:N}/{ir.ItemRevision}/{ir.LifecycleRevision}/{(byte)ir.AccessMode}/{ir.OwnerPlayerId:N}/{ir.OwnerCrewId:N}/{ir.MissionIndex}");
                }
            }
            if (srcVessel != null)
                facts.Add($"sv{srcVessel.VesselId:N}/{srcVessel.Generation}/{srcVessel.StorageKind}");
            if (dstVessel != null)
                facts.Add($"dv{dstVessel.VesselId:N}/{dstVessel.Generation}/{dstVessel.StorageKind}");
            if (newParentId != 0u && db.Items.TryGetValue(newParentId, out ItemRecord dp) && dp != null)
                facts.Add($"dp{dp.ItemId}/{dp.VesselId:N}/{dp.ParentItemId}/{dp.ItemRevision}/{dp.LifecycleRevision}");
            facts.Sort(StringComparer.Ordinal);

            var signature = new Row
            {
                ["world"] = db.WorldId,
                ["entity"] = "item",
                ["action"] = action,
                ["rootItemId"] = itemId,
                ["note"] = note,
                ["newPlacement"] = (byte)newPlacement,
                ["newVesselId"] = newVesselId.ToString("N"),
                ["newParentId"] = newParentId,
                ["newPosX"] = newPos.x, ["newPosY"] = newPos.y, ["newPosZ"] = newPos.z,
                ["newAccessMode"] = (byte)newAccessMode,
                ["newOwnerPlayerId"] = newOwnerPlayerId.ToString("N"),
                ["newOwnerCrewId"] = newOwnerCrewId.ToString("N"),
                ["applyToChildren"] = applyToChildren,
                ["forceMission"] = forceMission,
                ["allowBelt"] = allowBelt,
                ["brokenNodeOnly"] = brokenNodeOnly,
                ["facts"] = facts,
            };
            string fingerprint = ComputeSha256Fingerprint(signature);
            bool isDelete = action == "delete";
            if (mode == "preview" && action == "move" && blocked.Count == 0)
            {
                reservedPositions?.Add(newPos);
                plannedMoves?.Add(CommitMove);
            }

            if (mode == "preview")
            {
                return new Row
                {
                    ["world"] = db.WorldId,
                    ["item"] = BuildItemRow(targetNode),
                    ["layoutWarning"] = layoutWarning,
                    ["targetX"] = newPos.x, ["targetY"] = newPos.y, ["targetZ"] = newPos.z,
                    ["affectedCount"] = affectedIds.Count,
                    ["descendantCount"] = Math.Max(0, affectedIds.Count - 1),
                    ["targetSummary"] = targetSummary,
                    ["blocked"] = blocked.Distinct().ToArray(),
                    ["requiresBackup"] = isDelete,
                    ["offlineOnly"] = isDelete,
                    ["confirmText"] = isDelete ? "DELETE" : "",
                    ["fingerprint"] = fingerprint,
                };
            }

            if (blocked.Count > 0 || fingerprint != expected)
                return AdminError("conflict");
            if (isDelete)
            {
                string confirm = Field(req, "confirm").Trim();
                if (!string.Equals(confirm, "DELETE", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(confirm, "DELETE " + itemId, StringComparison.OrdinalIgnoreCase))
                    return AdminError("conflict");
                if (string.IsNullOrWhiteSpace(Field(req, "backupId")))
                    return AdminError("backupRequired");
            }
            if (host == null) return new Row { ["ready"] = true };

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (action == "move")
            {
                if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                    host.WriteAndPruneCheckpoint(adminBaseline: true);

                CommitMove(op, nowUtcMs);
                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                    ["id"] = itemId, ["affected"] = subtree.Count, ["targetSummary"] = targetSummary,
                };
            }

            void CommitMove(string moveOp, long moveUtcMs)
            {
                // The old visual is removed only after the same-ID move is durable.
                // A failed journal write must leave existing replicas alone.
                host.Economy.CommitAdminItemMove(
                    moveOp, fingerprint, moveUtcMs,
                    itemId, newPlacement, newVesselId, newParentId, newSceneKey,
                    newPos, newRot, clearNailed: true, subtree);

                // Live: evict old replicas leaf-first, then restore in the target
                // scope parent-first. The database row is live throughout the move.
                if (host._sessionsById.Count > 0)
                {
                    for (int i = subtree.Count - 1; i >= 0; i--)
                        host.PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)subtree[i]) });
                }

                // Restore through ScopedReplicationService, including parked-scope catch-up.
                if (host._sessionsById.Count > 0)
                {
                    if (newVesselId != Guid.Empty && db.Vessels.TryGetValue(newVesselId, out VesselRecord liveDst) && liveDst != null && !liveDst.IsStored)
                    {
                        var subtreeCopy = new List<uint>(subtree);
                        int sent = host.Replication.SendToVesselBubbleOrQueue(
                            liveDst,
                            peer =>
                            {
                                for (int i = 0; i < subtreeCopy.Count; i++)
                                {
                                    if (!db.Items.TryGetValue(subtreeCopy[i], out ItemRecord it) || it == null || it.Placement == ItemPlacementKind.Tombstone)
                                        continue;
                                    host.SendItemMessageToPeer(peer, host.BuildDirectItemSpawnMsg(it, liveDst), host.BuildOwnershipMessage(it));
                                }
                            },
                            parkedVesselId => host.QueueTargetedRestoredVesselItems(parkedVesselId, subtreeCopy),
                            includeJoiningPeers: true);
                        _ = sent;
                    }
                    else if (newVesselId == Guid.Empty)
                    {
                        Vector3 shoreOrigin = newPos;
                        if (newParentId != 0u)
                        {
                            if (graph.Nodes.TryGetValue(newParentId, out ItemGraphNode dstParentNode) && dstParentNode.HasRealPos)
                                shoreOrigin = dstParentNode.RealPos;
                            else if (db.Items.TryGetValue(newParentId, out ItemRecord parentRec) && parentRec != null && IsFinite(parentRec.LocalPos))
                                shoreOrigin = parentRec.LocalPos;
                        }
                        host.Replication.SendWithinHorizontalRadius(
                            shoreOrigin,
                            ScopedReplicationService.DefaultShoreItemRadiusMeters,
                            peer =>
                            {
                                for (int i = 0; i < subtree.Count; i++)
                                {
                                    if (!db.Items.TryGetValue(subtree[i], out ItemRecord it) || it == null || it.Placement == ItemPlacementKind.Tombstone)
                                        continue;
                                    host.SendItemMessageToPeer(peer, host.BuildDirectItemSpawnMsg(it, null), host.BuildOwnershipMessage(it));
                                }
                            },
                            includeJoiningPeers: true);
                    }
                }

            }

            if (action == "set-owner")
            {
                if (!skipAdminBaseline && !host._offlineMaintenanceMode)
                    host.WriteAndPruneCheckpoint(adminBaseline: true);

                host.Economy.CommitAdminItemSetOwner(
                    op, fingerprint, nowUtcMs,
                    itemId, newAccessMode, newOwnerPlayerId, newOwnerCrewId, applyToChildren, affectedIds);

                if (host._sessionsById.Count > 0)
                {
                    for (int i = 0; i < affectedIds.Count; i++)
                    {
                        if (db.Items.TryGetValue(affectedIds[i], out ItemRecord it) && it != null && it.Placement != ItemPlacementKind.Tombstone)
                            host.PublishOwnership(it);
                    }
                }

                return new Row
                {
                    ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                    ["id"] = itemId, ["affected"] = affectedIds.Count, ["accessMode"] = FormatAccessMode(newAccessMode),
                };
            }

            // action == "delete" (offline-only in Stage 3c)
            host.Economy.CommitAdminItemDelete(op, fingerprint, nowUtcMs, "AdminDeleted", subtree);
            for (int i = 0; i < subtree.Count; i++)
            {
                host._liveMissionCargoItemIds.Remove(subtree[i]);
                host.ClearAllPeersEvictedLiveItem(subtree[i]);
            }
            host.ModApi?.PruneOrphanedState(db);
            host.ModCompat?.PruneDeletedEntities(0, subtree);

            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId,
                ["id"] = itemId, ["deleted"] = subtree.Count,
            };
        }

        private static Vector3 ResolvePortPierDropPos(PortCatalogService ports, PortCatalogEntry port)
        {
            var berths = ports != null
                ? ports.GetAllBerthsForPort(port.PortIndex)
                : VesselSpawnService.GetAllSurveyedBerths(port.PortIndex);
            if (berths != null && berths.Count > 0)
            {
                Vector3 dockPos = berths[0].ToBerth().PlayerDockPos;
                if (IsFinite(dockPos) && dockPos != Vector3.zero)
                    return new Vector3(dockPos.x, dockPos.y + 0.5f, dockPos.z);
            }
            return new Vector3(port.X, 1.5f, port.Z);
        }
    }
}
