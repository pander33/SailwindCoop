using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal WorldPrefabAuthority PrefabAuthority => Database.PrefabAuthority;
        private bool _pendingPrefabCheckpoint;
        internal readonly List<string> PrefabStartupLog = new List<string>();

        private void PrefabLog(string message)
        {
            if (LogSink == null && PrefabStartupLog.Count < 8) PrefabStartupLog.Add(message);
            else EmitLog(message);
        }

        private void ConfigureWorldPrefabs(ServerModCatalogSnapshot catalog)
        {
            if (Config.OrphanedPrefabPolicyProblem.Length != 0) PrefabLog("[Prefabs] " + Config.OrphanedPrefabPolicyProblem);
            if (Config.ConfirmedNonItemModsProblem.Length != 0) PrefabLog("[Prefabs] WARNING " + Config.ConfirmedNonItemModsProblem);
            Config.RequireEmbeddedItemMods();
            lock (WalTx.SyncRoot)
            {
                var next = new WorldPrefabAuthority(Database, Config, ItemCatalog, _worldContent, ModCompat, catalog);
                if (next.CacheProblem != null)
                    PrefabLog("[Prefabs] Ignoring unreadable item catalog cache. " + next.CacheProblem);
                PublishWorldPrefabs(next);
            }
        }

        private string CheckWorldPrefabs(Guid player, HelloExtMsg hello, List<string> prohibited = null) =>
            HasEmbeddedOwner(player) && Config.EmbeddedPrefabs != null ? null :
                PrefabAuthority.Evaluate(hello, prohibited, learnLate: !_onlineSessionByPlayerId.Keys.Any(id => id != player));

        // A shared optional file is not a world requirement. ModSessionFilter must never
        // see the same plugin as both an installation candidate and a prohibited mod.
        internal static ServerModCatalogSnapshot PrefabOffer(ServerModCatalogSnapshot catalog, HashSet<string> offenders)
        {
            if (catalog == null || catalog.Entries == null || offenders == null || offenders.Count == 0) return catalog;
            var indices = Enumerable.Range(0, catalog.Entries.Length).Where(i =>
                catalog.Entries[i]?.Plugins?.Any(p => p?.Guid != null && offenders.Contains(p.Guid.Trim())) != true).ToArray();
            if (indices.Length == catalog.Entries.Length) return catalog;
            var offer = new ServerModCatalogSnapshot { Entries = indices.Select(i => catalog.Entries[i]).ToArray() };
#if !THUNDERSTORE
            // File requests use manifest indices, even after removing a middle entry.
            if (catalog.Items?.Length == catalog.Entries.Length)
                offer.Items = indices.Select(i => catalog.Items[i]).ToArray();
            offer.TotalFiles = 0;
            offer.TotalBytes = 0L;
            for (int i = 0; i < offer.Entries.Length; i++)
                ServerModSharing.AccumulateCatalogTotals(offer.Entries[i], ref offer.TotalFiles, ref offer.TotalBytes);
#endif
            return offer;
        }

        private bool CommitWorldPrefabs(WorldClientSession session, Guid player, HelloExtMsg hello, ServerModCatalogSnapshot catalog)
        {
            if (Config.EmbeddedPrefabs != null) return true;
            try
            {
                lock (WalTx.SyncRoot)
                {
                    // An async registration may fill an empty snapshot only on a fresh join.
                    // Never expand a catalog underneath clients that joined without those slots.
                    if (!PrefabAuthority.IsCatalogComplete || PrefabAuthority.CanLearnLateGroup(hello))
                    {
                        var next = new WorldPrefabAuthority(Database, Config, ItemCatalog, _worldContent, ModCompat, catalog);
                        string problem = next.Evaluate(hello, null, commit: true,
                            learnLate: !_onlineSessionByPlayerId.Keys.Any(id => id != player));
                        if (problem != null) throw new InvalidDataException(problem);
                        PublishWorldPrefabs(next, admission: true);
                    }
                    else if (_pendingPrefabCheckpoint) CheckpointWorldPrefabs();
                }
                return true;
            }
            catch (Exception ex)
            {
                PrefabLog("[Prefabs] Failed to commit world item catalog: " + ex.Message);
                ModCompat.OnSessionPeerDisconnected(player);
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Could not save the world item catalog. " + ex.Message);
                _sessionsById.Remove(session.SessionId);
                return false;
            }
        }

        private void CheckpointWorldPrefabs()
        {
            if (_pendingPrefabCheckpoint && WriteAndPruneCheckpoint(adminBaseline: true) == null)
                throw new IOException("Could not checkpoint the world item catalog.");
            _pendingPrefabCheckpoint = false;
        }

        private sealed class HiddenClosure
        {
            internal ItemRecord[] Unknown;
            internal readonly HashSet<uint> Hidden = new HashSet<uint>();
            internal readonly List<List<uint>> Trees = new List<List<uint>>();
        }

        private static HiddenClosure BuildHiddenClosure(IEnumerable<ItemRecord> items, WorldPrefabAuthority authority)
        {
            // Use the same sale preimages as CloneCommittedSnapshot. Otherwise an unpaid sale
            // hides the root until the next checkpoint resurrects it outside the trash.
            var active = items.Where(i => i != null).Select(i => i.BeforeSale ?? i)
                .Where(i => i.Placement != ItemPlacementKind.Tombstone).ToArray();
            var unknown = active.Where(i => !authority.IsAllowed(i.PrefabIndex)).OrderBy(i => i.ItemId).ToArray();
            var closure = new HiddenClosure { Unknown = unknown };
            if (unknown.Length == 0) return closure;
            var children = active.ToLookup(i => i.ParentItemId);
            var hidden = closure.Hidden;
            hidden.UnionWith(unknown.Select(i => i.ItemId));
            var queue = new Queue<uint>(hidden);
            while (queue.Count > 0)
                foreach (var child in children[queue.Dequeue()])
                    if (hidden.Add(child.ItemId)) queue.Enqueue(child.ItemId);

            // A second pass starts only at component roots. Seeding the order with
            // every unknown slot would put nested unknowns ahead of their parents.
            var visited = new HashSet<uint>();
            void Collect(uint root)
            {
                var tree = new List<uint> { root };
                visited.Add(root);
                for (int i = 0; i < tree.Count; i++)
                    foreach (var child in children[tree[i]])
                        if (visited.Add(child.ItemId)) tree.Add(child.ItemId);
                closure.Trees.Add(tree);
            }
            foreach (var root in unknown)
                if (!hidden.Contains(root.ParentItemId)) Collect(root.ItemId);
            if (visited.Count != hidden.Count)
            {
                // Start on the cycle itself, so a branch cannot be quarantined separately.
                var rows = active.ToDictionary(i => i.ItemId);
                foreach (var root in unknown)
                {
                    if (visited.Contains(root.ItemId)) continue;
                    var path = new HashSet<uint>();
                    var node = root;
                    while (path.Add(node.ItemId)) node = rows[node.ParentItemId];
                    while (authority.IsAllowed(node.PrefabIndex)) node = rows[node.ParentItemId];
                    Collect(node.ItemId);
                }
            }
            return closure;
        }

        // Called under WalTx.SyncRoot. Never expose a new allowlist with an old or empty closure.
        private void PublishWorldPrefabs(WorldPrefabAuthority next, bool admission = false)
        {
            var previous = PrefabAuthority?.Hidden;
            var closure = BuildHiddenClosure(Database.Items.Values, next);
            if (!_offlineMaintenanceMode && next.IsCatalogComplete)
            {
                // An unpaid purchase must never be recoverable from trash. Retiring it
                // can detach children, so rebuild before publishing or writing the cache.
                var unpaid = closure.Hidden.Select(id => Database.Items[id]).Where(i => i.UnpaidPurchase).ToArray();
                foreach (var row in unpaid) RetireUnpaidPurchaseRow(row);
                if (unpaid.Length != 0) closure = BuildHiddenClosure(Database.Items.Values, next);
            }
            next.Hidden = closure.Hidden;
            if (!_offlineMaintenanceMode) _pendingPrefabCheckpoint |= next.Save() || admission;
            Database.PrefabAuthority = next;
            if (_offlineMaintenanceMode) return;

            bool canTrash = next.CanQuarantine(PrefabLog, _sessionsById.Values.SelectMany(s => s.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                .Concat(Config.EmbeddedPlugins ?? Array.Empty<ModCapabilityEntry>()));
            if (closure.Unknown.Length != 0)
            {
                var summary = string.Join(", ", closure.Unknown.GroupBy(i => i.PrefabIndex).Select(g => "#" + g.Key + " x" + g.Count()));
                PrefabLog("[Prefabs] WARNING item_unknown_prefab: " + summary + ". Including descendants: " + next.Hidden.Count +
                    ". Policy: " + Config.OrphanedPrefabPolicy + ".");
                if (canTrash && Config.OrphanedPrefabPolicy == "Trash")
                    _pendingPrefabCheckpoint |= ProtectOrphanedItems(closure.Trees);
            }
            if (_sessionsById.Count != 0) UpdatePrefabVisibility(previous, closure);
            CheckpointWorldPrefabs();
        }

        private void UpdatePrefabVisibility(HashSet<uint> previous, HiddenClosure closure)
        {
            foreach (var tree in closure.Trees)
                for (int i = tree.Count - 1; i >= 0; i--)
                {
                    uint id = tree[i];
                    if (!closure.Hidden.Contains(id)) continue; // TrashItems already sent the removal.
                    if (previous?.Contains(id) != true)
                        PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)id) });
                    // Publishing a removal normally schedules live rows for revival.
                    ClearAllPeersEvictedLiveItem(id);
                }
            if (previous == null) return;
            foreach (uint id in previous)
            {
                if (closure.Hidden.Contains(id) || !Database.Items.TryGetValue(id, out var item) || !IsRevivableNonCustodyPlacement(item)) continue;
                foreach (var peer in _sessionsById.Values)
                    if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck ||
                        peer.Stage == PeerJoinStage.LoadingBootstrap) MarkPeerEvictedLiveItem(peer, id);
            }
        }

        private bool ProtectOrphanedItems(List<List<uint>> trees)
        {
            int room = AdminItemTrash.MaxRows - AdminItemTrash.CountRows(AdminItemTrash.Read(Database));
            int needed = (Database.Sidecars.ContainsKey(AdminItemTrash.Key) ? 0 : 1) +
                (Database.Sidecars.ContainsKey(EconomyEngine.AdminReceiptHistoryKey) ? 0 : 1);
            if (!CheckpointWriter.HasSidecarRoom(Database, needed)) room = 0;
            int moved = 0;
            const int payloadLimit = WalJournal.MaxRecordBytes - 1024;
            var batch = new List<AdminItemTrash.Entry>();
            long batchBytes = 0;
            void Flush()
            {
                if (batch.Count == 0) return;
                string op = batch[0].Id.ToString("N");
                string fingerprint = ComputeSha256Fingerprint(new Dictionary<string, object>
                    { ["world"] = Database.WorldId, ["entries"] = batch.Select(e => e.Id.ToString("N")).ToArray() });
                TrashItems(op, fingerprint, batch);
                batch.Clear();
                batchBytes = 0;
            }
            foreach (var tree in trees)
            {
                if (room <= 0) break;
                var root = Database.Items[tree[0]];
                root = root.BeforeSale ?? root;
                // A tombstone cannot retain a typed socket or wall bond. Moving collateral
                // or bound freight independently would invalidate its other durable ledger.
                // Keep the entire tree hidden until those dependencies can be resolved.
                if (tree.Count > room || tree.Any(id =>
                {
                    var item = Database.Items[id];
                    return Database.IsNativeLampSocketEndpoint(id) || item.NativeWall.HasValue ||
                        item.NativeSocket != NativeSocketKind.None || BlocksPendingNativeLampEndpoint(id) ||
                        IsCarrierProtected(Database, this, Config, item) || IsCreditProtected(Database, this, Config, id) ||
                        Economy.IsBoundFreightItem(item) || IsDeckAuthorityPending(itemId: id) || _caulkStacks.ContainsKey(id);
                })) continue;
                var entry = NewTrashEntry(Database, tree, "Auto-quarantined unknown prefab #" + root.PrefabIndex + " (mod not installed on server)");
                for (int i = 0; i < tree.Count; i++)
                    if (Database.Items[tree[i]].BeforeSale is ItemRecord saved) entry.Rows[i] = saved.Clone();
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    AdminItemTrash.WriteEntry(writer, entry);
                    if (stream.Length > payloadLimit) continue;
                    if (batch.Count == AdminItemTrash.MaxBatch || batchBytes + stream.Length > payloadLimit) Flush();
                    batchBytes += stream.Length;
                }
                batch.Add(entry);
                moved += tree.Count;
                room -= tree.Count;
            }
            Flush();
            PrefabLog("[Prefabs] Moved " + moved + " item(s) to admin trash. " + PrefabAuthority.Hidden.Count + " remain hidden.");
            return moved > 0;
        }
    }
}
