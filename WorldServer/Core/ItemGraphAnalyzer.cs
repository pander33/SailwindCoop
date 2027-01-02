using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class ItemGraphNode
    {
        public uint ItemId;
        public ItemRecord Item;
        public uint RootItemId;
        public readonly List<uint> ParentChain = new List<uint>();
        public int Depth;
        public int DirectChildCount;
        public int TotalDescendantCount;
        public string EffectiveLocationKind = "Broken";
        public Guid EffectiveVesselId;
        public ushort EffectiveBoatIndex;
        public byte VesselStorageKind;
        public bool OnStoredVessel;
        public int PortIndex = -1;
        public int CargoCarrierId = -1;
        public int HouseSceneIndex;
        public bool HasRealPos;
        public Vector3 RealPos;
        public bool IsMissionCargo;
        public Guid MissionContractId;
        public Guid BeltOwnerPlayerId;
        public bool HeldByOnlinePlayer;
        public readonly List<string> Anomalies = new List<string>();
    }

    internal sealed class ItemGraphSnapshot
    {
        public readonly Dictionary<uint, ItemGraphNode> Nodes = new Dictionary<uint, ItemGraphNode>();
        public readonly Dictionary<uint, List<uint>> ChildrenByParent = new Dictionary<uint, List<uint>>();
        public readonly HashSet<uint> ActiveMissionCargoIds = new HashSet<uint>();
        public readonly Dictionary<uint, Guid> ContractByCargoItemId = new Dictionary<uint, Guid>();
        public readonly Dictionary<uint, Guid> BeltOwnerByItemId = new Dictionary<uint, Guid>();

        public int ActiveTotal;
        public int StoredVesselItems;
        public int Tombstones;
        public int Anomalies;
        public int OfflineHands;
        public int MissionCargo;

        public List<uint> CollectSubtreeParentFirst(uint rootItemId, out bool hasCycle, out bool depthOverflow, out int maxRelativeDepth)
        {
            hasCycle = false;
            depthOverflow = false;
            maxRelativeDepth = 0;
            var result = new List<uint>();
            if (rootItemId == 0u || !Nodes.ContainsKey(rootItemId))
                return result;

            var visited = new HashSet<uint>();
            var queue = new Queue<KeyValuePair<uint, int>>();
            visited.Add(rootItemId);
            queue.Enqueue(new KeyValuePair<uint, int>(rootItemId, 0));

            while (queue.Count > 0)
            {
                KeyValuePair<uint, int> cur = queue.Dequeue();
                uint id = cur.Key;
                int depth = cur.Value;
                result.Add(id);
                if (depth > maxRelativeDepth) maxRelativeDepth = depth;
                if (depth > 8) depthOverflow = true;

                if (ChildrenByParent.TryGetValue(id, out List<uint> children) && children != null)
                {
                    for (int i = 0; i < children.Count; i++)
                    {
                        uint cid = children[i];
                        if (!Nodes.TryGetValue(cid, out ItemGraphNode childNode) ||
                            childNode.Item == null ||
                            childNode.Item.Placement == ItemPlacementKind.Tombstone)
                            continue;
                        if (!visited.Add(cid))
                        {
                            hasCycle = true;
                            continue;
                        }
                        if (visited.Count > 64)
                        {
                            depthOverflow = true;
                            continue;
                        }
                        queue.Enqueue(new KeyValuePair<uint, int>(cid, depth + 1));
                    }
                }
            }
            return result;
        }
    }

    internal enum ItemAncestorIssue { None, MissingParent, Retired, Cycle, DepthOverflow, InvalidPlacement }

    internal readonly struct ItemAncestorTrace
    {
        internal readonly ItemRecord Root;
        internal readonly int Depth;
        internal readonly ItemAncestorIssue Issue;
        internal bool Resolved => Issue == ItemAncestorIssue.None && Root != null;

        internal ItemAncestorTrace(ItemRecord root, int depth, ItemAncestorIssue issue)
        {
            Root = root;
            Depth = depth;
            Issue = issue;
        }
    }

    internal static class ItemGraphAnalyzer
    {
        // Resolve identity before looking at any pose or cached VesselId.
        // Legacy imports can carry a descendant's old vessel/scene metadata.
        internal static ItemAncestorTrace TraceRoot(ItemRecord item, IReadOnlyDictionary<uint, ItemRecord> items,
            HashSet<uint> visited, List<uint> path = null, int maxDepth = 7, bool strict = true)
        {
            if (item == null) return new ItemAncestorTrace(null, 0, ItemAncestorIssue.MissingParent);
            visited.Clear();
            visited.Add(item.ItemId);
            var current = item;
            int depth = 0;
            while (true)
            {
                if (current.Placement == ItemPlacementKind.Tombstone)
                    return new ItemAncestorTrace(current, depth, ItemAncestorIssue.Retired);
                uint parentId = current.ParentItemId;
                if (parentId == 0)
                    return new ItemAncestorTrace(current, depth,
                        strict && current.Placement == ItemPlacementKind.Container
                            ? ItemAncestorIssue.MissingParent : ItemAncestorIssue.None);
                if (strict && current.Placement != ItemPlacementKind.Container && current.Placement != ItemPlacementKind.Fixture)
                    return new ItemAncestorTrace(current, depth, ItemAncestorIssue.InvalidPlacement);
                if (!visited.Add(parentId)) return new ItemAncestorTrace(current, depth, ItemAncestorIssue.Cycle);
                if (depth >= maxDepth) return new ItemAncestorTrace(current, depth, ItemAncestorIssue.DepthOverflow);
                if (!items.TryGetValue(parentId, out var parent) || parent == null || strict && parent.ItemId != parentId)
                    return new ItemAncestorTrace(current, depth, ItemAncestorIssue.MissingParent);
                if (path != null && path.Count < 8) path.Add(parentId);
                if (parent.Placement == ItemPlacementKind.Tombstone)
                    return new ItemAncestorTrace(current, depth, ItemAncestorIssue.Retired);
                current = parent;
                depth++;
            }
        }

        internal static int Builds; // for tests: a build walks every item of the world

        public static ItemGraphSnapshot Build(
            WorldDatabase db,
            PortCatalogService ports,
            VesselCatalogService vesselCatalog,
            HashSet<uint> liveMissionCargoIds,
            HashSet<Guid> onlinePlayerIds)
        {
            Builds++;
            var snap = new ItemGraphSnapshot();
            if (db == null) return snap;

            // 1. Index active contracts and player belts.
            snap.ActiveMissionCargoIds.UnionWith(MissionCargo.TakenByOthers(db, Guid.Empty, -1));
            foreach (ContractRecord c in db.Contracts.Values)
            {
                if (c == null || c.Completed || c.Abandoned || c.CargoItemIds == null) continue;
                for (int i = 0; i < c.CargoItemIds.Count; i++)
                {
                    uint iid = c.CargoItemIds[i];
                    if (iid == 0u) continue;
                    if (!snap.ContractByCargoItemId.ContainsKey(iid))
                        snap.ContractByCargoItemId[iid] = c.ContractId;
                }
            }

            foreach (PlayerRecord p in db.Players.Values)
            {
                if (p == null || p.BeltItemIds == null) continue;
                for (int i = 0; i < p.BeltItemIds.Length; i++)
                {
                    uint iid = p.BeltItemIds[i];
                    if (iid != 0u && !snap.BeltOwnerByItemId.ContainsKey(iid))
                        snap.BeltOwnerByItemId[iid] = p.PlayerId;
                }
            }

            // 2. Build direct children map (non-tombstone children).
            foreach (ItemRecord item in db.Items.Values)
            {
                if (item == null) continue;
                if (item.ParentItemId != 0u && item.Placement != ItemPlacementKind.Tombstone)
                {
                    if (!snap.ChildrenByParent.TryGetValue(item.ParentItemId, out List<uint> list))
                    {
                        list = new List<uint>();
                        snap.ChildrenByParent[item.ParentItemId] = list;
                    }
                    list.Add(item.ItemId);
                }
            }
            foreach (List<uint> list in snap.ChildrenByParent.Values)
                list.Sort();

            // 3. Analyze every ItemRecord.
            var visited = new HashSet<uint>();
            foreach (ItemRecord item in db.Items.Values)
            {
                if (item == null) continue;
                var node = new ItemGraphNode
                {
                    ItemId = item.ItemId,
                    Item = item,
                    RootItemId = item.ItemId,
                };
                if (snap.ChildrenByParent.TryGetValue(item.ItemId, out List<uint> directChildren))
                    node.DirectChildCount = directChildren.Count;

                if (snap.BeltOwnerByItemId.TryGetValue(item.ItemId, out Guid beltOwner))
                {
                    node.BeltOwnerPlayerId = beltOwner;
                    if (onlinePlayerIds != null && onlinePlayerIds.Contains(beltOwner))
                        node.HeldByOnlinePlayer = true;
                }

                if (item.Placement == ItemPlacementKind.Tombstone)
                {
                    node.EffectiveLocationKind = "Tombstone";
                    snap.Tombstones++;
                    snap.Nodes[item.ItemId] = node;
                    continue;
                }

                snap.ActiveTotal++;

                // The inspector keeps legacy diagnostic behavior; live
                // projection uses the same traversal with strict edge checks.
                var trace = TraceRoot(item, db.Items, visited, node.ParentChain, maxDepth: 33, strict: false);
                var cur = trace.Root;
                bool missingParent = trace.Issue == ItemAncestorIssue.MissingParent;
                bool parentTombstoned = trace.Issue == ItemAncestorIssue.Retired;
                bool cycle = trace.Issue == ItemAncestorIssue.Cycle;
                int depth = trace.Depth;

                node.Depth = depth;
                node.RootItemId = cur.ItemId;

                if (db.PrefabAuthority?.Unknown(item) == true) AddAnomaly(node, "item_unknown_prefab");
                if (cycle) AddAnomaly(node, "cycle");
                if (missingParent) AddAnomaly(node, "missing_parent");
                if (parentTombstoned) AddAnomaly(node, "parent_tombstoned");
                if (depth > 8 || trace.Issue == ItemAncestorIssue.DepthOverflow) AddAnomaly(node, "depth_overflow");

                // Owner anomaly check.
                if ((item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == Guid.Empty) ||
                    (item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId == Guid.Empty))
                    AddAnomaly(node, "orphan_owner");

                // Mission cargo check.
                bool isMission = item.MissionIndex >= 0 ||
                                 snap.ActiveMissionCargoIds.Contains(item.ItemId) ||
                                 (liveMissionCargoIds != null && liveMissionCargoIds.Contains(item.ItemId));
                node.IsMissionCargo = isMission;
                if (snap.ContractByCargoItemId.TryGetValue(item.ItemId, out Guid cid))
                    node.MissionContractId = cid;
                if (isMission) snap.MissionCargo++;

                // Determine effective location based on root item `cur`.
                DecodeSceneMetadata(cur.SceneKey, out int metaParentObj, out int metaInvSlot);
                if (metaParentObj == 0 && metaInvSlot < 0)
                    DecodeSceneMetadata(item.SceneKey, out metaParentObj, out metaInvSlot);

                bool rootHeldInBelt = cur.Placement == ItemPlacementKind.PlayerBelt ||
                                      snap.BeltOwnerByItemId.ContainsKey(cur.ItemId);
                bool rootHeldInHand = cur.Placement == ItemPlacementKind.PlayerHand;

                if (rootHeldInHand)
                {
                    node.EffectiveLocationKind = "PlayerHand";
                    Guid holder = cur.HolderPlayerId;
                    bool playerExists = holder != Guid.Empty && db.Players.ContainsKey(holder);
                    bool isOnline = onlinePlayerIds != null && holder != Guid.Empty && onlinePlayerIds.Contains(holder);
                    node.HeldByOnlinePlayer = isOnline;
                    if (!playerExists || (onlinePlayerIds != null && !isOnline))
                    {
                        AddAnomaly(node, "offline_hand");
                        snap.OfflineHands++;
                    }
                    else if (onlinePlayerIds == null)
                    {
                        // Offline inspection: any PlayerHand still stored is an offline hand.
                        AddAnomaly(node, "offline_hand");
                        snap.OfflineHands++;
                    }
                }
                else if (rootHeldInBelt)
                {
                    node.EffectiveLocationKind = "PlayerBelt";
                    Guid holder = cur.HolderPlayerId != Guid.Empty ? cur.HolderPlayerId :
                        (snap.BeltOwnerByItemId.TryGetValue(cur.ItemId, out Guid bo) ? bo : Guid.Empty);
                    if (holder != Guid.Empty && onlinePlayerIds != null && onlinePlayerIds.Contains(holder))
                        node.HeldByOnlinePlayer = true;
                }
                else if (metaInvSlot >= 100)
                {
                    // Keep the existing location kind/filter for panel compatibility.
                    node.EffectiveLocationKind = "PortWarehouse";
                    node.CargoCarrierId = metaInvSlot - 100;
                    if (WorldServerHost.TryGetCargoCarrierShoreAnchor(cur, out Vector3 cartPos))
                    {
                        node.HasRealPos = true;
                        node.RealPos = cartPos;
                        if (FindNearestPort(ports, cartPos, out PortCatalogEntry nearPort, out float distance) &&
                            distance <= WorldPortCatalog.SellProximityMeters)
                            node.PortIndex = nearPort.PortIndex;
                    }
                }
                else if (metaParentObj > 0 && IsHouseScene(vesselCatalog, metaParentObj))
                {
                    node.EffectiveLocationKind = "House";
                    node.HouseSceneIndex = metaParentObj;
                }
                else if (cycle || missingParent || parentTombstoned)
                {
                    node.EffectiveLocationKind = "Broken";
                }
                else if (cur.Placement == ItemPlacementKind.WorldShore)
                {
                    node.EffectiveLocationKind = depth > 0 ? "ShoreContainer" : "Shore";
                    if (cur.VesselId != Guid.Empty)
                        AddAnomaly(node, "stale_vessel_on_shore");
                    if (IsFiniteVec(cur.LocalPos) && IsFiniteQuat(cur.LocalRot))
                    {
                        node.HasRealPos = true;
                        node.RealPos = cur.LocalPos;
                        if (Math.Abs(cur.LocalPos.y) > 1000f || IsRemotePos(ports, cur.LocalPos))
                            AddAnomaly(node, "non_finite_pose");
                        else if (FindNearestPort(ports, cur.LocalPos, out PortCatalogEntry nearPort, out _))
                            node.PortIndex = nearPort.PortIndex;
                    }
                    else
                    {
                        AddAnomaly(node, "non_finite_pose");
                    }
                }
                else if (cur.VesselId != Guid.Empty)
                {
                    if (db.Vessels.TryGetValue(cur.VesselId, out VesselRecord vr) && vr != null)
                    {
                        node.EffectiveVesselId = vr.VesselId;
                        node.EffectiveBoatIndex = vr.BoatIndex;
                        node.VesselStorageKind = vr.StorageKind;
                        node.OnStoredVessel = vr.IsStored;
                        if (vr.IsStored) snap.StoredVesselItems++;

                        if (depth > 0)
                            node.EffectiveLocationKind = "VesselContainer";
                        else if (item.Placement == ItemPlacementKind.Fixture)
                            node.EffectiveLocationKind = "VesselFixture";
                        else
                            node.EffectiveLocationKind = "VesselDeck";

                        if (item.VesselId != Guid.Empty && item.VesselId != cur.VesselId)
                            AddAnomaly(node, "stored_vessel_mismatch");

                        if (TryTransformVesselLocal(vr, cur.LocalPos, out Vector3 worldPos) && IsFiniteQuat(item.LocalRot))
                        {
                            node.HasRealPos = true;
                            node.RealPos = worldPos;
                            if (!vr.IsStored && (Math.Abs(worldPos.y) > 1000f || IsRemotePos(ports, worldPos)))
                                AddAnomaly(node, "non_finite_pose");
                            else if (FindNearestPort(ports, worldPos, out PortCatalogEntry nearPort, out _))
                                node.PortIndex = nearPort.PortIndex;
                        }
                        else
                        {
                            AddAnomaly(node, "non_finite_pose");
                        }
                    }
                    else
                    {
                        node.EffectiveLocationKind = "Broken";
                        AddAnomaly(node, "missing_vessel");
                    }
                }
                else if (cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture)
                {
                    // Root container/fixture with VesselId == Empty -> shore container/fixture.
                    node.EffectiveLocationKind = "ShoreContainer";
                    if (IsFiniteVec(cur.LocalPos) && IsFiniteQuat(cur.LocalRot))
                    {
                        node.HasRealPos = true;
                        node.RealPos = cur.LocalPos;
                        if (Math.Abs(cur.LocalPos.y) > 1000f || IsRemotePos(ports, cur.LocalPos))
                            AddAnomaly(node, "non_finite_pose");
                        else if (FindNearestPort(ports, cur.LocalPos, out PortCatalogEntry nearPort, out _))
                            node.PortIndex = nearPort.PortIndex;
                    }
                    else
                    {
                        AddAnomaly(node, "non_finite_pose");
                    }
                }
                else
                {
                    node.EffectiveLocationKind = "Broken";
                    if (item.VesselId != Guid.Empty && !db.Vessels.ContainsKey(item.VesselId))
                        AddAnomaly(node, "missing_vessel");
                }

                // Pose check on child item itself (finite local pos/rot).
                if (!IsFiniteVec(item.LocalPos) || !IsFiniteQuat(item.LocalRot))
                    AddAnomaly(node, "non_finite_pose");

                if (item.VesselId != Guid.Empty && cur.VesselId != Guid.Empty && item.VesselId != cur.VesselId)
                    AddAnomaly(node, "stored_vessel_mismatch");

                if (node.Anomalies.Count > 0)
                    snap.Anomalies++;

                snap.Nodes[item.ItemId] = node;
            }

            // 4. Compute TotalDescendantCount via iterative BFS only for nodes that have direct children.
            foreach (ItemGraphNode node in snap.Nodes.Values)
            {
                if (node.DirectChildCount == 0) continue;
                var sub = snap.CollectSubtreeParentFirst(node.ItemId, out _, out _, out _);
                node.TotalDescendantCount = Math.Max(0, sub.Count - 1);
            }

            return snap;
        }

        internal static void DecodeSceneMetadata(string sceneKey, out int parentObject, out int inventorySlot)
        {
            parentObject = 0;
            inventorySlot = -1;
            if (string.IsNullOrWhiteSpace(sceneKey)) return;
            string[] parts = sceneKey.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.StartsWith("parent:", StringComparison.Ordinal))
                {
                    if (int.TryParse(part.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0)
                        parentObject = p;
                }
                else if (part.StartsWith("obj:", StringComparison.Ordinal))
                {
                    if (int.TryParse(part.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0)
                        parentObject = p;
                }
                else if (part.StartsWith("inv:", StringComparison.Ordinal))
                {
                    if (int.TryParse(part.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int inv) && inv >= 100)
                        inventorySlot = inv;
                }
            }
        }

        private static bool IsHouseScene(VesselCatalogService vesselCatalog, int sceneIndex)
        {
            if (sceneIndex <= 0 || sceneIndex > ushort.MaxValue) return false;
            return (vesselCatalog ?? VesselCatalogService.Default).IsHouseSceneIndex((ushort)sceneIndex);
        }

        private static bool FindNearestPort(PortCatalogService ports, Vector3 pos, out PortCatalogEntry entry, out float dist)
            => ports != null ? ports.FindNearestPort(pos, out entry, out dist) : WorldPortCatalog.FindNearestPort(pos, out entry, out dist);

        private static bool IsRemotePos(PortCatalogService ports, Vector3 pos)
            => !FindNearestPort(ports, pos, out _, out float dist) || dist > 130000f;

        private static void AddAnomaly(ItemGraphNode node, string code)
        {
            if (!node.Anomalies.Contains(code))
                node.Anomalies.Add(code);
        }

        private static bool IsFiniteFloat(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
        private static bool IsFiniteVec(Vector3 v) => IsFiniteFloat(v.x) && IsFiniteFloat(v.y) && IsFiniteFloat(v.z);
        private static bool IsFiniteQuat(Quaternion q) => IsFiniteFloat(q.x) && IsFiniteFloat(q.y) && IsFiniteFloat(q.z) && IsFiniteFloat(q.w);

        private static bool TryTransformVesselLocal(VesselRecord vessel, Vector3 localPos, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (vessel == null || !IsFiniteVec(vessel.RealPos) || !IsFiniteVec(localPos))
                return false;
            Quaternion q = vessel.Rot;
            double lenSq = IsFiniteQuat(q)
                ? (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w
                : 0.0;
            if (lenSq <= 1e-10 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
                q = Quaternion.identity;
            else
            {
                float inv = (float)(1.0 / Math.Sqrt(lenSq));
                q = new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
            }
            Vector3 res = vessel.RealPos + (q * localPos);
            if (!IsFiniteVec(res)) return false;
            worldPos = res;
            return true;
        }
    }
}
