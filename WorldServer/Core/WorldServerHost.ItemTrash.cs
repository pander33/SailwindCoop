using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldDatabase
    {
        // Transient, populated only for stopped-world inspections and their locked apply.
        internal CargoCarrierFeeCatalog OfflineCarrierFees;
        internal bool OfflineTradeWithoutCredit;

        internal void ReadOfflineAdminCatalogs(string directory)
        {
            OfflineCarrierFees = null;
            OfflineTradeWithoutCredit = false;
            // A pin alone says neither which carriers are managed nor whether credit
            // is enabled. Keep the conservative guards if the pinned files are unavailable.
            if (Sidecars.TryGetValue(CargoTradeCatalog.PinKey, out byte[] trade) && trade != null)
            {
                try
                {
                    var catalog = CargoTradeCatalog.Read(Path.Combine(directory, CargoTradeCatalog.FileName));
                    OfflineTradeWithoutCredit = catalog.Digest == Encoding.ASCII.GetString(trade) && catalog.Credit == null;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is FormatException || e is ArgumentException) { }
            }
            if (Sidecars.TryGetValue(CargoCarrierFeeCatalog.PinKey, out byte[] fees) && fees != null)
            {
                try
                {
                    var catalog = CargoCarrierFeeCatalog.Read(Path.Combine(directory, CargoCarrierFeeCatalog.FileName));
                    if (catalog.Digest == Encoding.ASCII.GetString(fees)) OfflineCarrierFees = catalog;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is FormatException || e is ArgumentException) { }
            }
        }
    }

    public sealed partial class WorldServerHost
    {
        private struct ItemDestination
        {
            public ItemPlacementKind Placement;
            public VesselRecord Vessel; // null ashore
            public Vector3 Pos;
            public string Summary, LayoutWarning;
        }

        /// <summary>A free place on a deck or a pier. False when the target is of another kind.</summary>
        private static bool TryItemDestination(WorldDatabase db, WorldServerHost host, PortCatalogService ports, VesselCatalogService vessels,
            Row target, int defaultPort, uint exceptItem, IReadOnlyList<Vector3> reserved, List<string> blocked, out ItemDestination dst)
        {
            dst = new ItemDestination { Summary = "", LayoutWarning = "", Pos = Vector3.zero };
            string kind = Field(target, "kind").Trim().ToLowerInvariant();
            if (kind == "vessel_deck")
            {
                if (!Guid.TryParse(Field(target, "vesselId"), out Guid id) || !db.Vessels.TryGetValue(id, out VesselRecord vessel) || vessel == null)
                {
                    blocked.Add("target_vessel");
                    return true;
                }
                if (vessel.IsStored) blocked.Add("target_stored");
                if (vessel.ActiveYardVisitId != Guid.Empty) blocked.Add("yard");
                if (host != null && !host._offlineMaintenanceMode && host.Handovers.HasActiveHandover(vessel.BoatIndex)) blocked.Add("handover");
                dst.Placement = ItemPlacementKind.VesselDeck;
                dst.Vessel = vessel;
                if (!AdminItemPlacementLayout.TryDeck(vessel.PrefabIndex, AdminItemPlacementLayout.Occupied(db, id, exceptItem), reserved,
                    out dst.Pos, out dst.LayoutWarning)) blocked.Add("deck_full");
                dst.Summary = "#" + vessel.BoatIndex + " " +
                    (!string.IsNullOrWhiteSpace(vessel.CustomName) ? vessel.CustomName : vessels.DescribeHull(vessel.PrefabIndex));
                return true;
            }
            if (kind != "port_pier") return false;
            int portId = SimpleJson.GetInt(target, "portId", defaultPort);
            if (!(ports != null ? ports.TryGetPort(portId, out PortCatalogEntry port) : WorldPortCatalog.TryGetPort(portId, out port)))
            {
                blocked.Add("port");
                return true;
            }
            dst.Placement = ItemPlacementKind.WorldShore;
            var berths = (ports?.GetAllBerthsForPort(portId) ?? VesselSpawnService.GetAllSurveyedBerths(portId))
                .Where(b => TryPierDockPos(b, out _)).ToList();
            if (berths.Count == 0)
            {
                blocked.Add("port");
                return true;
            }
            var occupied = AdminItemPlacementLayout.Occupied(db, Guid.Empty, exceptItem);
            TryPierDockPos(berths[0], out Vector3 firstDock);
            bool placed = AdminItemPlacementLayout.TryPier(firstDock, berths[0].Rot * Vector3.forward,
                occupied, reserved, out dst.Pos);
            // A whole hull is unloaded along every verified berth of the port, not only the first one.
            for (int b = 1; !placed && b < berths.Count && SimpleJson.GetBool(target, "allBerths", false); b++)
            {
                TryPierDockPos(berths[b], out Vector3 dock);
                placed = AdminItemPlacementLayout.TryPier(dock, berths[b].Rot * Vector3.forward, occupied, reserved, out dst.Pos);
            }
            if (!placed) blocked.Add("pier_full");
            if (!IsFinite(dst.Pos)) blocked.Add("pose");
            dst.Summary = port.Name;
            return true;
        }

        /// <summary>Shows items at their new place to everybody near it, the container before its content.
        /// removeOldFirst: the same numbers were visible somewhere else.</summary>
        private void RespawnItems(IReadOnlyList<uint> parentFirst, VesselRecord vessel, Vector3 shore, bool removeOldFirst)
        {
            if (_sessionsById.Count == 0) return;
            if (removeOldFirst)
                for (int i = parentFirst.Count - 1; i >= 0; i--)
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)parentFirst[i]) });

            // The restore goes through ScopedReplicationService, including parked-scope catch-up.
            var ids = new List<uint>(parentFirst);
            void Send(WorldClientSession peer)
            {
                foreach (uint id in ids)
                    if (Database.Items.TryGetValue(id, out ItemRecord item) && item != null && item.Placement != ItemPlacementKind.Tombstone)
                        SendItemMessageToPeer(peer, BuildDirectItemSpawnMsg(item, vessel), BuildOwnershipMessage(item));
            }
            if (vessel != null)
            {
                if (!vessel.IsStored)
                    Replication.SendToVesselBubbleOrQueue(vessel, Send, parked => QueueTargetedRestoredVesselItems(parked, ids), includeJoiningPeers: true);
            }
            else
                Replication.SendWithinHorizontalRadius(shore, ScopedReplicationService.DefaultShoreItemRadiusMeters, Send, includeJoiningPeers: true);
        }

        // Lumber can be another crew's mission cargo or the security of a loan. Using it up would end neither.
        internal bool MayRemove(ItemRequestMsg use, PlayerRecord actor, ItemRecord item)
        {
            if (use.IsPhysicalConsumption)
            {
                if (!TentAndPlankItems.UsesUp(item.PrefabIndex)) return true;
                if (ModCompat?.IsLoanLocked(item.ItemId) == true) return false;
                if (item.MissionIndex < 0 && !MissionCargo.TryOpenMission(Database, item, out _, out _) &&
                    !Database.Contracts.Values.Any(c => c != null && !c.Completed && !c.Abandoned &&
                        c.CargoItemIds != null && c.CargoItemIds.Contains(item.ItemId)))
                    return true;
            }
            return Config.ItemOwnershipPolicy == ItemOwnershipPolicy.Open || Economy.CanUse(actor, item);
        }

        /// <summary>A moved item no longer hangs on a hook, and nothing hangs on a moved hook. Without this a player who joins
        /// later hangs the item back on a hook that lies on the pier.</summary>
        private void ReleaseHooks(IReadOnlyCollection<uint> moved) =>
            ModCompat?.ReleaseHooks(moved, _transport, BuildActiveModCompatPeers());

        /// <summary>What one batch throws away. Holds what every item would otherwise read again.</summary>
        private sealed class TrashPlan
        {
            internal readonly List<AdminItemTrash.Entry> Entries = new List<AdminItemTrash.Entry>();
            internal readonly ServerModCompatCoordinator Compat;
            internal readonly ModStateStore Mods;
            internal int Rows; // with what is in the trash already

            internal TrashPlan(WorldDatabase db, WorldServerHost host, ServerConfig cfg = null)
            {
                Compat = host?.ModCompat ?? new ServerModCompatCoordinator(db, cfg ?? new ServerConfig());
                Mods = host?.ModApi ?? new ModStateStore(db);
                Rows = AdminItemTrash.CountRows(AdminItemTrash.Read(db));
            }

            internal void Add(AdminItemTrash.Entry entry)
            {
                Entries.Add(entry);
                Rows += entry.Rows.Length;
            }
        }

        private static bool IsCarrierProtected(WorldDatabase db, WorldServerHost host, ServerConfig cfg, ItemRecord item)
        {
            if (item == null) return false;
            if (host != null && !host._offlineMaintenanceMode) return host.IsManagedCarrierItem(unchecked((int)item.ItemId));
            ServerConfig effective = host?.Config ?? cfg;
            bool active = effective?.AuthoritativeCargoCarrierFees == true || db.Sidecars.ContainsKey(CargoCarrierFeeCatalog.PinKey);
            int carrier = CargoCarrierIndex(item);
            return active && carrier >= 0 && (db.OfflineCarrierFees?.ContainsCarrier(carrier) ?? true);
        }

        private static bool IsCreditProtected(WorldDatabase db, WorldServerHost host, ServerConfig cfg, uint itemId, ServerModCompatCoordinator compat = null)
        {
            if (host != null ? host.Economy.IsCargoCreditCollateral(itemId) : EconomyEngine.IsCargoCreditCollateral(db, itemId)) return true;
            compat = compat ?? host?.ModCompat;
            if (compat != null) return compat.IsLoanLocked(itemId);
            ServerConfig effective = host?.Config ?? cfg;
            if (effective?.OwnerBoundFinancedCargo == true || db.Sidecars.ContainsKey("compat:owner_bound_cargo.v1"))
                return new ServerModCompatCoordinator(db, effective ?? new ServerConfig()).IsLoanLocked(itemId);
            return false;
        }

        private static bool HasCargoCreditRules(WorldDatabase db, WorldServerHost host, ServerConfig cfg)
        {
            if (host != null && !host._offlineMaintenanceMode) return host.HasCanonicalCargoCredit;
            ServerConfig effective = host?.Config ?? cfg;
            return EconomyEngine.HasCargoCreditLedger(db) ||
                (db.RequiredDurableFeatures & DurableWorldFeatures.CargoBatchCreditV1) != 0 ||
                (effective?.AuthoritativeCargoTrade == true && db.Sidecars.ContainsKey(CargoTradeCatalog.PinKey) && !db.OfflineTradeWithoutCredit);
        }

        // Why this tree cannot be thrown away. The caller has already checked hands, the yard and a handover.
        // A broken item that cannot be followed to its content goes alone, as with a delete.
        private static void AddTrashBlocks(WorldDatabase db, WorldServerHost host, ServerConfig cfg, ItemGraphSnapshot graph, ItemGraphNode root,
            bool endless, ref List<uint> tree, List<string> blocked, TrashPlan plan = null)
        {
            if (endless)
            {
                if (root.Anomalies.Contains("missing_parent") || root.Anomalies.Contains("parent_tombstoned") || root.Anomalies.Contains("non_finite_pose"))
                    tree = new List<uint> { root.ItemId };
                else blocked.Add("container");
            }
            bool live = host != null && !host._offlineMaintenanceMode;
            ServerModCompatCoordinator compat = plan?.Compat ?? host?.ModCompat;
            if (compat == null && (cfg?.OwnerBoundFinancedCargo == true || db.Sidecars.ContainsKey("compat:owner_bound_cargo.v1")))
                compat = new ServerModCompatCoordinator(db, cfg ?? new ServerConfig());
            foreach (uint id in tree)
            {
                if (!graph.Nodes.TryGetValue(id, out ItemGraphNode node)) continue;
                ItemRecord item = node.Item;
                if (node.EffectiveLocationKind == "PlayerBelt" || graph.BeltOwnerByItemId.ContainsKey(id)) blocked.Add("held_belt");
                if (graph.ActiveMissionCargoIds.Contains(id) || MissionCargo.TryOpenMission(db, item, out _, out _) ||
                    item.MissionIndex < 0 && host != null && host._liveMissionCargoItemIds.Contains(id)) blocked.Add("mission");
                if (db.IsNativeLampSocketEndpoint(id) || item.NativeWall.HasValue || item.NativeSocket != NativeSocketKind.None ||
                    host != null && host.BlocksPendingNativeLampEndpoint(id)) blocked.Add("item_fixture");
                if (item.UnpaidPurchase || item.BeforeSale != null) blocked.Add("pending_trade");
                if (IsCarrierProtected(db, host, cfg, item)) blocked.Add("carrier");
                if (IsCreditProtected(db, host, cfg, id, compat)) blocked.Add("credit");
                if (live && (host.IsDeckAuthorityPending(itemId: id) || host._caulkStacks.ContainsKey(id))) blocked.Add("authority");
            }
            int rows = plan?.Rows ?? AdminItemTrash.CountRows(AdminItemTrash.Read(db));
            if (rows + tree.Count > AdminItemTrash.MaxRows) blocked.Add("trash_full");
            if (!db.Sidecars.ContainsKey(AdminItemTrash.Key) && !CheckpointWriter.HasSidecarRoom(db, 1)) blocked.Add("storage");
        }

        // Drawings, paintings and mod data belong to the number of an item, and a restored item gets a new one.
        private static string[] TrashWarnings(WorldDatabase db, WorldServerHost host, ServerConfig cfg, List<uint> tree, TrashPlan plan)
        {
            plan = plan ?? new TrashPlan(db, host, cfg);
            foreach (uint id in tree)
                if (plan.Compat.HasItemData(id) || plan.Mods.HasItemEntry(id) || DurableChartCheckpoint.Has(db, id)) return new[] { "linked_data" };
            return Array.Empty<string>();
        }

        private static AdminItemTrash.Entry NewTrashEntry(WorldDatabase db, List<uint> tree, string note) => new AdminItemTrash.Entry
        {
            Id = Guid.NewGuid(), UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Note = note,
            Rows = tree.Select(id => db.Items[id].Clone()).ToArray(),
        };

        private void TrashItems(string op, string fingerprint, IReadOnlyList<AdminItemTrash.Entry> entries)
        {
            Economy.CommitAdminItemTrash(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entries);
            RequestCheckpoint();
            var ids = new List<uint>();
            foreach (AdminItemTrash.Entry entry in entries) ids.AddRange(entry.Rows.Select(r => r.ItemId));
            var retired = new HashSet<uint>(ids);
            _tradeItems.RemoveAll(t => t.Row != null && retired.Contains(t.Row.ItemId));
            foreach (uint id in ids)
            {
                _liveMissionCargoItemIds.Remove(id);
                ClearAllPeersEvictedLiveItem(id);
                RetireMissionRelease(id);
            }
            var deltas = new List<ModStateDeltaEntry>();
            ModApi?.PruneOrphanedState(Database, deltas);
            ModCompat?.PruneDeletedEntities(0, ids, Guid.Empty, Guid.Empty, _transport, BuildActiveModCompatPeers());
            if (_sessionsById.Count == 0) return;
            for (int i = ids.Count - 1; i >= 0; i--)
                PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)ids[i]) });
            if (deltas.Count > 0) BroadcastModDeltas(1u, deltas);
        }

        // The list of thrown away items and their way back.
        private static Row ItemTrashAdmin(WorldDatabase db, WorldServerHost host, Row req, PortCatalogService portCatalogOverride,
            VesselCatalogService vesselCatalogOverride, ItemCatalogService itemCatalogOverride)
        {
            PortCatalogService ports = host?.Ports ?? portCatalogOverride;
            VesselCatalogService vessels = host?.VesselCatalog ?? vesselCatalogOverride ?? VesselCatalogService.Default;
            ItemCatalogService names = host?.ItemCatalog ?? itemCatalogOverride ?? ItemCatalogService.Default;
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            string note = Field(req, "note");
            if (mode == "apply")
            {
                Row replay = AdminReplayReply(db, req);
                if (replay != null) return replay;
            }
            List<AdminItemTrash.Entry> trash = AdminItemTrash.Read(db);
            Row EntryRow(AdminItemTrash.Entry entry)
            {
                ItemRecord top = entry.Rows[0];
                return new Row
                {
                    ["id"] = entry.Id.ToString("N"), ["utcMs"] = entry.UtcMs, ["note"] = entry.Note, ["count"] = entry.Rows.Length,
                    ["name"] = names.DescribeItem(top.PrefabIndex), ["prefabIndex"] = top.PrefabIndex, ["itemId"] = top.ItemId,
                    ["owner"] = top.AccessMode == ItemAccessMode.Personal && db.Players.TryGetValue(top.OwnerPlayerId, out PlayerRecord p) ? p.Name ?? "" : "",
                    ["crew"] = top.AccessMode == ItemAccessMode.Crew && db.Crews.TryGetValue(top.OwnerCrewId, out CrewRecord c) ? c.Name ?? "" : "",
                };
            }
            if (mode == "list")
            {
                int offset = Math.Max(0, SimpleJson.GetInt(req, "offset", 0)), limit = Math.Max(1, Math.Min(50, SimpleJson.GetInt(req, "limit", 50)));
                return new Row
                {
                    ["world"] = db.WorldId, ["total"] = trash.Count, ["offset"] = offset, ["limit"] = limit,
                    ["itemRows"] = AdminItemTrash.CountRows(trash), ["limitRows"] = AdminItemTrash.MaxRows,
                    ["rows"] = trash.AsEnumerable().Reverse().Skip(offset).Take(limit).Select(EntryRow).ToList(),
                    ["ports"] = (ports?.GetAllPorts() ?? WorldPortCatalog.Ports).Where(p => TryResolvePortPierDropPos(ports, p, out _))
                        .Select(p => new Row { ["id"] = p.PortIndex, ["name"] = p.Name }).ToList(),
                    ["vessels"] = db.Vessels.Values.Where(v => !v.IsStored).OrderBy(v => v.BoatIndex).Select(v => new Row
                    {
                        ["id"] = v.VesselId.ToString("N"), ["boat"] = v.BoatIndex, ["storage"] = v.StorageKind,
                        ["name"] = !string.IsNullOrWhiteSpace(v.CustomName) ? v.CustomName : vessels.DescribeHull(v.PrefabIndex),
                    }).ToList(),
                };
            }

            if (Field(req, "action") == "empty") return ItemTrashEmpty(db, host, req, trash);

            AdminItemTrash.Entry chosen = Guid.TryParseExact(Field(req, "id"), "N", out Guid entryId) ? trash.Find(e => e.Id == entryId) : null;
            if ((mode != "preview" && mode != "apply") || Field(req, "action") != "restore" || note.Length > 240 || chosen == null) return AdminError("invalid");
            var blocked = new List<string>();
            if (!TryItemDestination(db, host, ports, vessels, SubObj(req, "target") ?? new Row(), -1, 0u, null, blocked, out ItemDestination dst))
                blocked.Add("target_unsupported");
            foreach (var row in chosen.Rows)
                if (db.PrefabAuthority != null && !db.AllowsPrefab(row.PrefabIndex))
                    return AdminError("Cannot restore item with unknown prefab #" + row.PrefabIndex + ". Require its mod first.");
            if (chosen.Rows.Any(r => r.MissionIndex >= 0) && !CheckpointWriter.HasSidecarRoom(db, 1)) blocked.Add("storage");
            bool ownerGone = chosen.Rows.Any(r => EconomyEngine.HasLostOwner(db, r));
            Guid vesselId = dst.Vessel?.VesselId ?? Guid.Empty;
            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "trash", ["action"] = "restore", ["note"] = note, ["entry"] = entryId.ToString("N"),
                ["placement"] = (byte)dst.Placement, ["vessel"] = vesselId.ToString("N"), ["generation"] = dst.Vessel?.Generation ?? 0u,
                ["storage"] = dst.Vessel?.StorageKind ?? 0, ["x"] = dst.Pos.x, ["y"] = dst.Pos.y, ["z"] = dst.Pos.z, ["ownerGone"] = ownerGone,
            });
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["entry"] = EntryRow(chosen), ["affectedCount"] = chosen.Rows.Length, ["targetSummary"] = dst.Summary,
                    ["layoutWarning"] = dst.LayoutWarning, ["warnings"] = ownerGone ? new[] { "owner_gone" } : Array.Empty<string>(),
                    ["blocked"] = blocked.Distinct().ToArray(), ["requiresBackup"] = false, ["offlineOnly"] = false, ["confirmText"] = "",
                    ["fingerprint"] = fingerprint,
                };
            if (blocked.Count != 0 || fingerprint != Field(req, "fingerprint")) return AdminError("conflict");
            if (host == null) return new Row { ["ready"] = true };

            string op = Field(req, "operationId");
            uint[] ids = host.Economy.CommitAdminItemRestore(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entryId, dst.Placement, vesselId, dst.Pos);
            host.RequestCheckpoint();
            host.RespawnItems(ids, dst.Vessel, dst.Pos, removeOldFirst: false);
            return new Row
            {
                ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["affected"] = ids.Length,
                ["itemIds"] = ids.Select(id => (object)id).ToList(), ["targetSummary"] = dst.Summary,
            };
        }

        // For good, so the same rules as for a delete: a stopped server, a backup and a typed word.
        private static Row ItemTrashEmpty(WorldDatabase db, WorldServerHost host, Row req, List<AdminItemTrash.Entry> trash)
        {
            string mode = Field(req, "mode").Trim().ToLowerInvariant();
            if (mode != "preview" && mode != "apply" || Field(req, "note").Length > 240) return AdminError("invalid");
            if (host != null && !host._offlineMaintenanceMode) return AdminError("offlineOnly");
            string fingerprint = ComputeSha256Fingerprint(new Row
            {
                ["world"] = db.WorldId, ["entity"] = "trash", ["action"] = "empty", ["note"] = Field(req, "note"),
                ["entries"] = trash.Select(e => e.Id.ToString("N")).ToList(),
            });
            int rows = AdminItemTrash.CountRows(trash);
            if (mode == "preview")
                return new Row
                {
                    ["world"] = db.WorldId, ["entries"] = trash.Count, ["affectedCount"] = rows, ["warnings"] = Array.Empty<string>(),
                    ["blocked"] = trash.Count == 0 ? new[] { "none_ready" } : Array.Empty<string>(), ["requiresBackup"] = true, ["offlineOnly"] = true,
                    ["confirmText"] = "DELETE", ["fingerprint"] = fingerprint,
                };
            if (trash.Count == 0 || fingerprint != Field(req, "fingerprint") ||
                !string.Equals(Field(req, "confirm").Trim(), "DELETE", StringComparison.OrdinalIgnoreCase)) return AdminError("conflict");
            if (string.IsNullOrWhiteSpace(Field(req, "backupId"))) return AdminError("backupRequired");
            if (host == null) return new Row { ["ready"] = true };
            string op = Field(req, "operationId");
            host.Economy.CommitAdminItemTrashEmpty(op, fingerprint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), trash.Select(e => e.Id).ToArray());
            return new Row { ["applied"] = true, ["operationId"] = op, ["world"] = db.WorldId, ["affected"] = rows };
        }
    }
}
