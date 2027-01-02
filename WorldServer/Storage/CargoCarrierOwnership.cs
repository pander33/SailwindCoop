using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Persists per-player port cart ownership independently of the item binary
    // codec so existing v7/v8 checkpoints stay readable and legacy cart items
    // migrate cleanly on load.
    internal static class CargoCarrierOwnership
    {
        internal const string SidecarKey = "item:cargo_carrier_owner.v1";
        private const uint Magic = 0x314F4343u; // CCO1
        private const int RowBytes = 4 + 16;

        // Only attached to the existing transient sale preimage, never journaled or
        // written as a second item. A committed cut may restore the unpaid row after
        // its original parent has disappeared or moved out of this private cart.
        internal sealed class PrivateSaleReturn
        {
            internal readonly Guid Owner;
            private readonly string _scene;
            private readonly Vector3 _position;
            private readonly Quaternion _rotation;

            internal PrivateSaleReturn(Guid owner, string scene, Vector3 position, Quaternion rotation)
            { Owner = owner; _scene = scene; _position = position; _rotation = rotation; }

            internal void RestoreDirect(ItemRecord item, int day)
            {
                bool sameStay = WorldServerHost.CargoCarrierIndex(item) >= 0 &&
                    item.CargoCarrierOwnerPlayerId == Owner && item.SceneKey == _scene;
                item.Placement = ItemPlacementKind.WorldShore;
                item.ParentItemId = 0;
                item.VesselId = item.HolderPlayerId = Guid.Empty;
                item.SlotKey = 0;
                item.SceneKey = item.LastConfirmedSceneKey = _scene;
                item.LocalPos = item.LastConfirmedPos = _position;
                item.LocalRot = item.LastConfirmedRot = _rotation;
                item.LastConfirmedKind = SupportAnchorKind.Shore;
                item.LastConfirmedVesselId = Guid.Empty;
                item.NativeSocket = NativeSocketKind.None;
                item.NativeWall = default;
                item.Nailed = false;
                item.LastLoosePose = default;
                item.CargoCarrierOwnerPlayerId = Owner;
                // A former child is now an independent cart row. It was never
                // charged as a separate stored item; do not inherit its parent's age.
                if (!sameStay)
                {
                    item.DaysInStorage = 0;
                    item.CargoStorageLastCountedDay = Math.Max(1, day);
                    item.CargoStorageStayRevision = Math.Max(1u, item.ItemRevision);
                }
            }
        }

        internal static bool CapturePrivateSaleReturn(WorldDatabase db, ItemRecord cart, ItemRecord preimage)
        {
            preimage.SaleReturnCart = default;
            if (cart == null || cart.CargoCarrierOwnerPlayerId == Guid.Empty) return true;
            if (!db.Players.TryGetValue(cart.CargoCarrierOwnerPlayerId, out var owner) || owner == null ||
                WorldServerHost.CargoCarrierIndex(cart) < 0 || !WorldServerHost.TryGetCargoCarrierShoreAnchor(cart, out var pos))
                return false;
            var rot = pos == cart.LocalPos ? cart.LocalRot : cart.LastConfirmedRot;
            preimage.SaleReturnCart = new PrivateSaleReturn(cart.CargoCarrierOwnerPlayerId, cart.SceneKey, pos,
                WorldPortCatalog.NormalizeOrIdentity(rot));
            return true;
        }

        // A private preimage must not be fed to the generic public shore recovery.
        // Use the original private native slot if its container chain is no longer
        // valid. If that owner no longer exists, preserve the last valid checkpoint
        // and refuse this cut instead of guessing whom the restored item belongs to.
        internal static void RestorePrivateSaleCuts(WorldDatabase db, List<ItemRecord> restoredSales)
        {
            // Generic return support is already resolved. A restored private parent
            // can still move to its own earlier cart, changing a child's effective
            // custody. Each correction removes a parent link; a supported chain has
            // at most eight records. Recheck before discarding any preimage anchor.
            for (int pass = 0; pass < 8; pass++)
            {
                bool moved = false;
                foreach (var restored in restoredSales)
                {
                    var anchor = restored.SaleReturnCart;
                    if (anchor == null) continue;
                    if (!db.Players.TryGetValue(anchor.Owner, out var owner) || owner == null)
                        throw new InvalidDataException("Cannot checkpoint a private cart sale return whose original owner is unavailable.");
                    if (PrivateSalePlacementValid(db, restored, anchor.Owner)) continue;
                    anchor.RestoreDirect(restored, db.GameDay);
                    moved = true;
                }
                if (!moved) break;
            }
            foreach (var restored in restoredSales)
            {
                var anchor = restored.SaleReturnCart;
                if (anchor == null) continue;
                if (!PrivateSalePlacementValid(db, restored, anchor.Owner))
                    throw new InvalidDataException("Cannot checkpoint a private cart sale return with unresolved custody.");
                restored.SaleReturnCart = default;
            }
        }

        private static bool PrivateSalePlacementValid(WorldDatabase db, ItemRecord restored, Guid owner)
        {
            var cart = ResolveCartRoot(db, restored, out bool valid);
            return valid && cart?.CargoCarrierOwnerPlayerId == owner && WorldServerHost.IsReasonablePos(restored.LocalPos) &&
                WorldServerHost.TryGetCargoCarrierShoreAnchor(cart, out _);
        }

        internal static ItemRecord ResolveCartRoot(WorldDatabase db, ItemRecord item)
            => ResolveCartRoot(db, item, out _);

        // A missing root can mean either a valid public support or a broken chain.
        // Mutations must distinguish the two. The bounded walk also rejects cycles.
        internal static ItemRecord ResolveCartRoot(WorldDatabase db, ItemRecord item, out bool valid)
        {
            valid = false;
            // Keep visibility for legacy rows up to eight links from their root,
            // but only accept mutations within bootstrap's eight-record limit.
            for (int depth = 0; depth <= 8 && item != null; depth++)
            {
                if (item.Placement == ItemPlacementKind.Tombstone) return null;
                if (item.ParentItemId == 0)
                {
                    valid = depth < 8;
                    return WorldServerHost.CargoCarrierIndex(item) >= 0 ? item : null;
                }
                if (db == null || !db.Items.TryGetValue(item.ParentItemId, out item)) return null;
            }
            return null;
        }

        internal static List<ItemRecord> CollectSubtreeParentFirst(WorldDatabase db, uint rootItemId)
        {
            if (db == null || rootItemId == 0u ||
                !db.Items.TryGetValue(rootItemId, out ItemRecord root) ||
                root == null || root.Placement == ItemPlacementKind.Tombstone)
                return new List<ItemRecord>();
            return WalkSubtree(db, root, 9, out _);
        }

        private static List<ItemRecord> WalkSubtree(WorldDatabase db, ItemRecord root, int availableDepth, out bool fits)
        {
            fits = true;
            var result = new List<ItemRecord>();
            // Index once. A single cart can hold a container with more than 64
            // descendants; the walk must describe the entire stored tree, not
            // a prefix that a caller might mistake for the complete contents.
            var byParent = new Dictionary<uint, List<ItemRecord>>();
            foreach (var candidate in db.Items.Values)
            {
                if (candidate == null || candidate.ParentItemId == 0u ||
                    candidate.Placement == ItemPlacementKind.Tombstone) continue;
                if (!byParent.TryGetValue(candidate.ParentItemId, out var children))
                    byParent.Add(candidate.ParentItemId, children = new List<ItemRecord>());
                children.Add(candidate);
            }

            var seen = new HashSet<uint> { root.ItemId };
            var queue = new Queue<KeyValuePair<ItemRecord, int>>();
            queue.Enqueue(new KeyValuePair<ItemRecord, int>(root, 0));
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                result.Add(cur.Key);
                if (!byParent.TryGetValue(cur.Key.ItemId, out var children)) continue;
                if (cur.Value + 1 >= availableDepth) { fits = false; continue; }
                children.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
                for (int i = 0; i < children.Count; i++)
                    if (seen.Add(children[i].ItemId))
                        queue.Enqueue(new KeyValuePair<ItemRecord, int>(children[i], cur.Value + 1));
                    else fits = false;
            }
            return result;
        }

        internal static bool IsVisibleTo(ItemRecord item, Guid viewerPlayerId)
        {
            if (item == null || WorldServerHost.CargoCarrierIndex(item) < 0) return true;
            if (item.CargoCarrierOwnerPlayerId == Guid.Empty) return true;
            return viewerPlayerId != Guid.Empty && item.CargoCarrierOwnerPlayerId == viewerPlayerId;
        }

        internal static bool IsVisibleTo(WorldDatabase db, ItemRecord item, Guid viewerPlayerId)
        {
            ItemRecord root = ResolveCartRoot(db, item);
            return root == null || IsVisibleTo(root, viewerPlayerId);
        }

        internal static bool CanWithdraw(ItemRecord item, Guid actorPlayerId)
        {
            if (item == null) return false;
            if (WorldServerHost.CargoCarrierIndex(item) < 0) return true;
            if (item.CargoCarrierOwnerPlayerId == Guid.Empty) return true;
            return actorPlayerId != Guid.Empty && item.CargoCarrierOwnerPlayerId == actorPlayerId;
        }

        internal static bool CanWithdraw(WorldDatabase db, ItemRecord item, Guid actorPlayerId)
        {
            if (item == null) return false;
            ItemRecord root = ResolveCartRoot(db, item);
            return root == null || CanWithdraw(root, actorPlayerId);
        }

        internal static bool FitsInCrate(WorldDatabase db, ItemRecord item, int parentDepth)
        {
            WalkSubtree(db, item, 8 - parentDepth, out bool fits);
            return fits;
        }

        internal static bool CanStore(WorldDatabase db, ItemOwnershipPolicy policy, PlayerRecord actor, ItemRecord item,
            int parentDepth = 0)
        {
            if (db == null || actor == null || item == null) return false;
            // The root may be an unregistered spawn candidate with its final access already assigned.
            var subtree = WalkSubtree(db, item, 8 - parentDepth, out bool fits);
            if (!fits) return false;
            if (policy != ItemOwnershipPolicy.Open)
                foreach (var node in subtree)
                    if (!ItemAccessPolicyEngine.CanUse(actor, node)) return false;
            return true;
        }

        internal static void SyncOwner(ItemRecord item, Guid depositorPlayerId)
        {
            if (item == null) return;
            if (WorldServerHost.CargoCarrierIndex(item) < 0)
            {
                item.CargoCarrierOwnerPlayerId = Guid.Empty;
                return;
            }
            if (depositorPlayerId != Guid.Empty)
                item.CargoCarrierOwnerPlayerId = depositorPlayerId;
        }

        private static bool RetainsRowForCheckpoint(ItemRecord item) =>
            item != null && item.CargoCarrierOwnerPlayerId != Guid.Empty &&
            WorldServerHost.CargoCarrierIndex(item) >= 0;

        internal static bool HasRowsForCheckpoint(WorldDatabase db)
        {
            foreach (var item in db.Items.Values)
                if (RetainsRowForCheckpoint(item)) return true;
            return false;
        }

        internal static void Save(WorldDatabase db)
        {
            var rows = new List<ItemRecord>();
            foreach (var item in db.Items.Values)
                if (RetainsRowForCheckpoint(item))
                    rows.Add(item);
            if (rows.Count == 0) { db.Sidecars.Remove(SidecarKey); return; }
            rows.Sort((a, b) => a.ItemId.CompareTo(b.ItemId));
            using var stream = new MemoryStream(4 + RowBytes * rows.Count);
            using var w = new BinaryWriter(stream);
            w.Write(Magic);
            foreach (var row in rows)
            {
                w.Write(row.ItemId);
                w.Write(row.CargoCarrierOwnerPlayerId.ToByteArray());
            }
            db.Sidecars[SidecarKey] = stream.ToArray();
        }

        internal static void Load(WorldDatabase db)
        {
            var loaded = new HashSet<uint>();
            if (db.Sidecars.TryGetValue(SidecarKey, out var bytes))
            {
                if (bytes == null || bytes.Length < 4 || (bytes.Length - 4) % RowBytes != 0 ||
                    (bytes.Length - 4) / RowBytes > WorldDatabase.MaxStoredItemRecords)
                    throw new InvalidDataException("Invalid cargo carrier ownership sidecar length.");
                using var r = new BinaryReader(new MemoryStream(bytes, false));
                if (r.ReadUInt32() != Magic)
                    throw new InvalidDataException("Invalid cargo carrier ownership sidecar header.");
                uint previous = 0;
                while (r.BaseStream.Position < r.BaseStream.Length)
                {
                    uint id = r.ReadUInt32();
                    Guid owner = new Guid(r.ReadBytes(16));
                    if (id <= previous || owner == Guid.Empty)
                        throw new InvalidDataException("Invalid cargo carrier ownership row.");
                    previous = id;
                    if (db.Items.TryGetValue(id, out var item) && WorldServerHost.CargoCarrierIndex(item) >= 0)
                    {
                        item.CargoCarrierOwnerPlayerId = owner;
                        loaded.Add(id);
                    }
                }
            }

            foreach (var item in db.Items.Values)
            {
                if (item == null) continue;
                if (WorldServerHost.CargoCarrierIndex(item) < 0)
                {
                    item.CargoCarrierOwnerPlayerId = Guid.Empty;
                    continue;
                }
                if (!loaded.Contains(item.ItemId) && item.CargoCarrierOwnerPlayerId == Guid.Empty &&
                    item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId != Guid.Empty)
                {
                    // Migrate pre-existing personal items already stored in a port cart
                    // into their owner's individual cart; non-personal legacy items stay
                    // accessible until withdrawn.
                    item.CargoCarrierOwnerPlayerId = item.OwnerPlayerId;
                }
            }
        }
    }
}
