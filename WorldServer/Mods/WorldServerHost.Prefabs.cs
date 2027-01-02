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
            Config.RequireEmbeddedItemMods();
            lock (WalTx.SyncRoot)
            {
                Database.PrefabAuthority = new WorldPrefabAuthority(Database, Config, ItemCatalog, _worldContent, ModCompat, catalog);
                if (PrefabAuthority.CacheProblem != null)
                    PrefabLog("[Prefabs] Ignoring unreadable item catalog cache. " + PrefabAuthority.CacheProblem);
                if (!_offlineMaintenanceMode) SaveWorldPrefabs();
            }
        }

        private string CheckWorldPrefabs(Guid player, HelloExtMsg hello, List<string> prohibited = null) =>
            HasEmbeddedOwner(player) && Config.EmbeddedPrefabs != null ? null :
                PrefabAuthority.Evaluate(hello, prohibited, learnLate: !_onlineSessionByPlayerId.Keys.Any(id => id != player));

        // A shared optional file is not a world requirement. ModSessionFilter must never
        // see the same plugin as both an installation candidate and a prohibited mod.
        internal static ServerModCatalogSnapshot PrefabOffer(ServerModCatalogSnapshot catalog, HashSet<string> offenders)
        {
            if (offenders.Count == 0) return catalog;
            var indices = Enumerable.Range(0, catalog.Entries.Length).Where(i =>
                catalog.Entries[i]?.Plugins?.Any(p => p?.Guid != null && offenders.Contains(p.Guid.Trim())) != true).ToArray();
            if (indices.Length == catalog.Entries.Length) return catalog;
            var offer = new ServerModCatalogSnapshot { Entries = indices.Select(i => catalog.Entries[i]).ToArray() };
#if !THUNDERSTORE
            // File requests use manifest indices, even after removing a middle entry.
            if (catalog.Items?.Length == catalog.Entries.Length)
                offer.Items = indices.Select(i => catalog.Items[i]).ToArray();
            offer.TotalFiles = catalog.TotalFiles;
            offer.TotalBytes = catalog.TotalBytes;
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
                        Database.PrefabAuthority = next;
                        _pendingPrefabCheckpoint = true;
                    }
                    if (_pendingPrefabCheckpoint) SaveWorldPrefabs();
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

        private void SaveWorldPrefabs()
        {
            _pendingPrefabCheckpoint |= PrefabAuthority.Save();
            if (PrefabAuthority.IsCatalogComplete) _pendingPrefabCheckpoint |= ProtectOrphanedItems();
            else PrefabLog("[Prefabs] Learning required mod catalogs. Orphan cleanup deferred until admission.");
            if (_pendingPrefabCheckpoint && WriteAndPruneCheckpoint(adminBaseline: true) == null)
                throw new IOException("Could not checkpoint the world item catalog.");
            _pendingPrefabCheckpoint = false;
        }

        private bool ProtectOrphanedItems()
        {
            // Use the same sale preimages as CloneCommittedSnapshot. Otherwise an unpaid sale
            // hides the root until the next checkpoint resurrects it outside the trash.
            var active = Database.Items.Values.Where(i => i != null).Select(i => i.BeforeSale ?? i)
                .Where(i => i.Placement != ItemPlacementKind.Tombstone).ToArray();
            var unknown = active.Where(PrefabAuthority.Unknown).OrderBy(i => i.ItemId).ToArray();
            PrefabAuthority.Hidden.Clear();
            if (unknown.Length == 0) return false;
            var children = active.ToLookup(i => i.ParentItemId);
            var hidden = new HashSet<uint>(unknown.Select(i => i.ItemId));
            var queue = new Queue<uint>(hidden);
            while (queue.Count > 0)
                foreach (var child in children[queue.Dequeue()])
                    if (hidden.Add(child.ItemId)) queue.Enqueue(child.ItemId);
            // A provisional buy is not owned yet. Putting it into recoverable trash would
            // let an unpaid purchase survive a restart and be restored for free.
            bool retiredPurchase = false;
            foreach (uint id in hidden)
                if (Database.Items[id].UnpaidPurchase)
                {
                    RetireUnpaidPurchaseRow(Database.Items[id]);
                    retiredPurchase = true;
                }
            if (retiredPurchase) return ProtectOrphanedItems(); // Children may now be detached.
            PrefabAuthority.Hidden = hidden;
            var summary = string.Join(", ", unknown.GroupBy(i => i.PrefabIndex).Select(g => "#" + g.Key + " x" + g.Count()));
            PrefabLog("[Prefabs] WARNING item_unknown_prefab: " + summary + ". Including descendants: " + hidden.Count +
                ". Policy: " + Config.OrphanedPrefabPolicy + ".");
            if (PrefabAuthority.HasUnresolvedEmptyGroup)
                PrefabLog("[Prefabs] Empty required catalog may still register items. Holding unknown item trees without quarantine.");
            int room = Config.OrphanedPrefabPolicy == "Warn" || PrefabAuthority.HasUnresolvedEmptyGroup ? 0 :
                AdminItemTrash.MaxRows - AdminItemTrash.CountRows(AdminItemTrash.Read(Database));
            int needed = (Database.Sidecars.ContainsKey(AdminItemTrash.Key) ? 0 : 1) +
                (Database.Sidecars.ContainsKey(EconomyEngine.AdminReceiptHistoryKey) ? 0 : 1);
            if (!CheckpointWriter.HasSidecarRoom(Database, needed)) room = 0;
            var visited = new HashSet<uint>();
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
            // Process top-level unknown roots first. A remaining component can only be a cycle.
            foreach (var root in unknown.OrderBy(i => hidden.Contains(i.ParentItemId)).ToArray())
            {
                if (room == 0) break;
                if (!hidden.Contains(root.ItemId) || !visited.Add(root.ItemId)) continue;
                var tree = new List<uint> { root.ItemId };
                for (int i = 0; i < tree.Count; i++)
                    foreach (var child in children[tree[i]])
                        if (hidden.Contains(child.ItemId) && visited.Add(child.ItemId)) tree.Add(child.ItemId);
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
            // TrashItems already sent despawns. Warn and capacity overflow keep their
            // durable rows but must retire live replicas and queued catch-up copies too.
            if (_sessionsById.Count != 0)
                foreach (uint id in hidden)
                {
                    ClearAllPeersEvictedLiveItem(id);
                    PublishItemUpdate(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = unchecked((int)id) });
                }
            PrefabLog("[Prefabs] Moved " + moved + " item(s) to admin trash. " + hidden.Count + " remain hidden.");
            return moved > 0;
        }
    }
}
