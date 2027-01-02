using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    // What is wrong in the world and needs an admin. Only reads: every row names an action that already exists.
    public sealed partial class WorldServerHost
    {
        private const int AttentionDefaultRows = 100;
        private const int AttentionMaxRows = AttentionDefaultRows + 500; // allow for hidden rows in the panel
        private const int AttentionMinIdleDays = 14; // the automatic storing starts earlier, too early for a warning
        private const float AttentionSunkWater = 0.95f;
        private const float AttentionFloodingWater = 0.5f;
        private const float AttentionSunkHeight = -4f;
        private const float AttentionMaxHeight = 1000f; // also the farthest place on a deck

        private static int AttentionSeverity(string code) =>
            code == "vessel_idle" ? 1 : code == "vessel_outlier" || code == "vessel_sunk" || code == "item_unknown_prefab" || code == "item_lost" ? 3 : 2;

        private static string AttentionAction(string code)
        {
            switch (code)
            {
                case "vessel_outlier": return "recover";
                case "vessel_sunk": return "rescue_bundle";
                case "vessel_flooding": return "drain";
                case "item_lost": return "move";
                case "item_unknown_prefab": return "trash";
                case "mission_blocked": return "";
                default: return "quarantine";
            }
        }

        private static bool IsLostPosition(PortCatalogService ports, Vector3 pos)
        {
            if (!IsFinite(pos) || Math.Abs(pos.y) > AttentionMaxHeight) return true;
            bool found = ports != null ? ports.FindNearestPort(pos, out _, out float distance)
                : WorldPortCatalog.FindNearestPort(pos, out _, out distance);
            return !found || distance > 130000;
        }

        private static Row AttentionAdmin(WorldDatabase db, WorldServerHost host, ServerConfig cfg, Row req,
            PortCatalogService portCatalogOverride, VesselCatalogService vesselCatalogOverride, ItemCatalogService itemCatalogOverride)
        {
            if (Field(req, "mode").Trim().ToLowerInvariant() != "list") return AdminError("invalid");
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vesselCatalog = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            ItemCatalogService itemCatalog = host?.ItemCatalog ?? itemCatalogOverride ?? ItemCatalogService.Default;
            cfg = host?.Config ?? cfg ?? new ServerConfig();
            var rows = new List<Row>();
            AddVesselProblems(rows, db, host, cfg, ports, vesselCatalog);
            AddLostItems(rows, db, ports, vesselCatalog, itemCatalog);
            AddBlockedMissions(rows, db, host, cfg, itemCatalog);

            var counts = new Row();
            foreach (Row row in rows)
            {
                string code = (string)row["code"];
                counts[code] = counts.TryGetValue(code, out object n) ? (int)n + 1 : 1;
            }
            // The lists are already in the order of ship numbers and item IDs; the sort is stable.
            rows = rows.OrderByDescending(r => (int)r["severity"])
                .ThenByDescending(r => (string)r["code"] == "item_unknown_prefab").ToList();
            int limit = Math.Max(1, Math.Min(AttentionMaxRows, SimpleJson.GetInt(req, "limit", AttentionDefaultRows)));
            bool truncated = rows.Count > limit;
            if (truncated) rows.RemoveRange(limit, rows.Count - limit);
            return new Row { ["world"] = db.WorldId, ["truncated"] = truncated, ["counts"] = counts, ["rows"] = rows };
        }

        private static Row AttentionRow(string code, string id, string title, object boat, string owner, Vector3? pos)
        {
            bool placed = pos.HasValue && IsFinite(pos.Value);
            return new Row
            {
                ["code"] = code, ["severity"] = AttentionSeverity(code), ["entity"] = code == "item_unknown_prefab" || code == "item_lost" ? "item" : code == "mission_blocked" ? "mission" : "vessel",
                ["id"] = id, ["title"] = title ?? "", ["boat"] = boat, ["owner"] = owner ?? "",
                ["other"] = null, ["otherId"] = "", ["also"] = Array.Empty<string>(),
                ["x"] = placed ? (object)pos.Value.x : null, ["y"] = placed ? (object)(double)pos.Value.y : null,
                ["z"] = placed ? (object)pos.Value.z : null,
                ["place"] = placed ? WorldPortCatalog.FormatLocationHint(pos.Value) : "",
                ["days"] = null, ["water"] = null, ["action"] = AttentionAction(code),
            };
        }

        private static void AddVesselProblems(List<Row> rows, WorldDatabase db, WorldServerHost host,
            ServerConfig cfg, PortCatalogService ports, VesselCatalogService vesselCatalog)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sessions = LiveSessions(host);
            var ships = db.Vessels.Values.Where(v => v != null && v.StorageKind == 0).OrderBy(v => v.BoatIndex).ToList();
            var activity = new Dictionary<Guid, long>(ships.Count);
            var busy = new HashSet<Guid>();
            foreach (VesselRecord v in ships)
            {
                long ms = VesselActivityMs(db, sessions, v, out bool online);
                activity[v.VesselId] = online ? now : ms;
                if (online || v.ActiveYardVisitId != Guid.Empty || sessions != null && host.Handovers.HasActiveHandover(v.BoatIndex))
                    busy.Add(v.VesselId);
            }

            // One shared crew: nobody owns a ship alone, so nothing can be missing or doubled.
            var keeps = cfg.IsSingleCrewMode ? new Dictionary<Guid, VesselRecord>() : FindDuplicateStarters(db, ships, activity);
            long idleMs = Math.Max(AttentionMinIdleDays, cfg.StoreIdleStarterBoatAfterDays) * 86400000L;
            foreach (VesselRecord v in ships)
            {
                long seen = activity[v.VesselId];
                bool aboard = sessions != null && sessions.Values.Any(s => s != null && s.AboardBoatIndex == v.BoatIndex);
                bool sunk = v.WaterLevel >= AttentionSunkWater || v.RealPos.y < AttentionSunkHeight;
                var codes = new List<string>(); // the worst first: the first one names the row
                if (!IsFinite(v.Rot) || IsLostPosition(ports, v.RealPos)) codes.Add("vessel_outlier");
                if (sunk) codes.Add("vessel_sunk");
                if (!sunk && v.WaterLevel >= AttentionFloodingWater && !aboard) codes.Add("vessel_flooding");
                if (!cfg.IsSingleCrewMode && !busy.Contains(v.VesselId))
                {
                    bool hasOwner = v.OriginalOwnerPlayerId != Guid.Empty && db.Players.ContainsKey(v.OriginalOwnerPlayerId);
                    bool hasCrew = db.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord crew) && crew?.MemberPlayerIds.Count > 0;
                    if (!hasOwner && !hasCrew) codes.Add("vessel_no_owner");
                    if (keeps.ContainsKey(v.VesselId)) codes.Add("vessel_duplicate");
                    if (v.IsStarterVessel && seen != 0 && now - seen >= idleMs) codes.Add("vessel_idle");
                }
                if (codes.Count == 0) continue;

                Row row = AttentionRow(codes[0], v.VesselId.ToString("N"),
                    !string.IsNullOrWhiteSpace(v.CustomName) ? v.CustomName : vesselCatalog.DescribeHull(v.PrefabIndex),
                    v.BoatIndex, db.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord owner) ? owner?.Name : "", v.RealPos);
                row["also"] = codes.Skip(1).ToArray();
                if (keeps.TryGetValue(v.VesselId, out VesselRecord other) && codes.Contains("vessel_duplicate"))
                {
                    row["other"] = other.BoatIndex;
                    row["otherId"] = other.VesselId.ToString("N");
                }
                row["days"] = seen == 0 ? null : (object)Math.Round((now - seen) / 86400000.0, 1);
                row["water"] = IsFinite(v.WaterLevel) ? (object)v.WaterLevel : null;
                rows.Add(row);
            }
        }

        /// <summary>Every surplus starter ship and the one of the same player that should stay. A second account with
        /// the same name counts as the same player: this is a hint for the admin, nothing happens by itself.</summary>
        private static Dictionary<Guid, VesselRecord> FindDuplicateStarters(WorldDatabase db, List<VesselRecord> ships,
            Dictionary<Guid, long> activity)
        {
            var result = new Dictionary<Guid, VesselRecord>();
            var groups = ships.Where(v => v.IsStarterVessel && v.OriginalOwnerPlayerId != Guid.Empty).GroupBy(v =>
            {
                string name = db.Players.TryGetValue(v.OriginalOwnerPlayerId, out PlayerRecord p) ? (p?.Name ?? "").Trim() : "";
                return name.Length == 0 ? "id:" + v.OriginalOwnerPlayerId.ToString("N") : "name:" + name.ToUpperInvariant();
            }, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var byActivity = group.OrderByDescending(v => activity[v.VesselId]).ThenBy(v => v.BoatIndex).ToList();
                for (int i = 1; i < byActivity.Count; i++) result[byActivity[i].VesselId] = byActivity[0];
            }
            return result;
        }

        // A full item graph costs tens of milliseconds in a large world, too much for the game thread.
        private static void AddLostItems(List<Row> rows, WorldDatabase db, PortCatalogService ports,
            VesselCatalogService vesselCatalog, ItemCatalogService itemCatalog)
        {
            var belts = new HashSet<uint>(db.Players.Values.Where(p => p?.BeltItemIds != null).SelectMany(p => p.BeltItemIds));
            var visited = new HashSet<uint>();
            var lost = new Dictionary<uint, ItemRecord>(); // the item and the root of its containers
            foreach (ItemRecord item in db.Items.Values)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                ItemRecord root = item;
                bool broken = false;
                if (item.ParentItemId != 0)
                {
                    var trace = ItemGraphAnalyzer.TraceRoot(item, db.Items, visited, maxDepth: 33, strict: false);
                    root = trace.Root;
                    broken = trace.Issue == ItemAncestorIssue.MissingParent || trace.Issue == ItemAncestorIssue.Retired ||
                        trace.Issue == ItemAncestorIssue.Cycle;
                }
                if (db.PrefabAuthority?.Unknown(item) == true)
                {
                    AddItemProblem("item_unknown_prefab", "Unknown prefab #" + item.PrefabIndex, item, root);
                    continue;
                }
                if (root.Placement == ItemPlacementKind.PlayerHand || root.Placement == ItemPlacementKind.PlayerBelt ||
                    belts.Contains(root.ItemId)) continue;
                VesselRecord ship = null;
                bool aboard = root.VesselId != Guid.Empty && root.Placement != ItemPlacementKind.WorldShore;
                if (aboard && db.Vessels.TryGetValue(root.VesselId, out ship) && ship.IsStored) continue;

                bool own = !IsFinite(item.LocalPos) || !IsFinite(item.LocalRot);
                bool place = aboard && ship == null;
                // Judged by its place on the ship: a lost ship has its own row, its cargo does not need one each.
                if (!place && !own && root == item)
                    place = aboard ? Math.Abs(item.LocalPos.x) > AttentionMaxHeight || Math.Abs(item.LocalPos.y) > AttentionMaxHeight ||
                        Math.Abs(item.LocalPos.z) > AttentionMaxHeight : IsLostPosition(ports, item.LocalPos);
                if (broken || own || place && !IsKeptIndoors(root, item, vesselCatalog)) lost[item.ItemId] = root;
            }

            foreach (uint id in lost.Keys.OrderBy(k => k))
            {
                ItemRecord item = db.Items[id], root = lost[id];
                // Whoever repairs the container repairs what is inside.
                if (lost.ContainsKey(item.ParentItemId) && !IsLowestInCycle(db, item)) continue;
                AddItemProblem("item_lost", itemCatalog.DescribeItem(item.PrefabIndex), item, root);
            }

            void AddItemProblem(string code, string title, ItemRecord item, ItemRecord root)
            {
                string owner = db.Players.TryGetValue(item.OwnerPlayerId, out PlayerRecord p) ? p?.Name
                    : db.Crews.TryGetValue(item.OwnerCrewId, out CrewRecord c) ? c?.Name
                    : db.Players.TryGetValue(root.HolderPlayerId, out var holder) ? holder?.Name : "";
                VesselRecord ship = null;
                if (root.VesselId != Guid.Empty && root.Placement != ItemPlacementKind.WorldShore) db.Vessels.TryGetValue(root.VesselId, out ship);
                rows.Add(AttentionRow(code, item.ItemId.ToString(CultureInfo.InvariantCulture), title,
                    ship == null ? null : (object)ship.BoatIndex, owner,
                    ship != null ? ship.RealPos : root.VesselId == Guid.Empty && root.ParentItemId == 0 &&
                    root.Placement != ItemPlacementKind.PlayerHand && root.Placement != ItemPlacementKind.PlayerBelt ? root.LocalPos : (Vector3?)null));
            }
        }

        // Carrier storage and house rooms have coordinates of their own.
        private static bool IsKeptIndoors(ItemRecord root, ItemRecord item, VesselCatalogService vesselCatalog)
        {
            ItemGraphAnalyzer.DecodeSceneMetadata(root.SceneKey, out int scene, out int slot);
            if (scene == 0 && slot < 0) ItemGraphAnalyzer.DecodeSceneMetadata(item.SceneKey, out scene, out slot);
            return slot >= 100 || scene > 0 && scene <= ushort.MaxValue && vesselCatalog.IsHouseSceneIndex((ushort)scene);
        }

        private static bool IsLowestInCycle(WorldDatabase db, ItemRecord start)
        {
            uint id = start.ParentItemId;
            for (int step = 0; step < 64; step++)
            {
                if (id == start.ItemId) return true;
                if (id < start.ItemId || !db.Items.TryGetValue(id, out ItemRecord next)) return false;
                id = next.ParentItemId;
            }
            return false;
        }
    }
}
