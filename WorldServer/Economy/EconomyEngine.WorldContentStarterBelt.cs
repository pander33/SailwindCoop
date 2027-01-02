using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class WorldContentStarterBeltLedger
    {
        private const string Prefix = "world.content.v1.starter-belt.";
        internal static bool IsReserved(string key) => key != null && key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
        internal const string SoloMarkerPrefix = "sailwind.world-content.starter-belt.";
        internal static string SoloImportError(IDictionary<string, string> modData, IEnumerable<int> savedPrefabs)
        {
            if (modData == null || savedPrefabs == null) return null;
            foreach (var mark in modData)
                if (mark.Key.StartsWith(SoloMarkerPrefix, StringComparison.Ordinal) &&
                    int.TryParse(mark.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int prefab) &&
                    prefab >= ModConsumable.FirstWorldContentPrefab && prefab <= short.MaxValue &&
                    savedPrefabs.Contains(prefab))
                    return "This Solo save contains a World Content starter item (prefab " + prefab +
                        "). Catalog-aware Solo transfer is not supported. The original save is unchanged.";
            return null;
        }
        // A migrated native entitlement names a product, not the original issued instance.
        // The zero value means already issued, instance unknown. All grant readers test key presence,
        // so an absent, traded or ambiguous original item must never trigger another mint.
        private static string SoloKey(WorldContentCatalog.Product product) =>
            SoloMarkerPrefix + product.Mod.Registration.ModGuid + "." + product.Key;

        private static Dictionary<string, WorldContentCatalog.Product> StarterMarkers(WorldContentCatalog catalog)
        {
            var result = new Dictionary<string, WorldContentCatalog.Product>(StringComparer.Ordinal);
            if (catalog != null)
                foreach (var product in catalog.Prefabs.Values)
                {
                    if (!product.StarterBelt) continue;
                    string key = SoloKey(product);
                    if (result.ContainsKey(key))
                        throw new InvalidDataException("World Content starter marker names conflict.");
                    result.Add(key, product);
                }
            return result;
        }

        internal static void ValidateSoloContent(WorldContentCatalog catalog, IDictionary<string, string> modData,
            IEnumerable<int> prefabs)
        {
            var markers = StarterMarkers(catalog);
            if (modData != null)
                foreach (var mark in modData)
                {
                    if (!mark.Key.StartsWith(SoloMarkerPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!markers.TryGetValue(mark.Key, out var product) ||
                        !int.TryParse(mark.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int prefab) ||
                        prefab != product.Box)
                        throw new InvalidDataException("A Solo World Content starter marker does not match the verified catalog.");
                }
            if (prefabs == null) return;
            foreach (int prefab in prefabs)
                if (prefab >= ModConsumable.FirstWorldContentPrefab && prefab <= short.MaxValue &&
                    (catalog == null || !catalog.Prefabs.ContainsKey(prefab)))
                    throw new InvalidDataException("A Solo World Content item (prefab " + prefab + ") is missing from the verified catalog.");
        }

        // Genesis only, never on a live world. The native slot is a single player's game,
        // so any retained catalog starter or persisted marker proves that player's entitlement
        // has already been fulfilled, regardless of belt, dropped, contained or missing item.
        // Do not guess its issued instance id or change any custody fields.
        internal static void CaptureSoloEntitlements(WorldDatabase db, Guid recipient, WorldContentCatalog catalog,
            IDictionary<string, string> modData)
        {
            if (db == null || recipient == Guid.Empty || !VanillaOwnerImport.IsFreshBoundPrivateTransfer(db, recipient))
                throw new InvalidDataException("World Content requires the exact private Solo import owner.");
            var prefabs = new HashSet<int>(db.Items.Values.Where(item => item != null).Select(item => item.PrefabIndex));
            ValidateSoloContent(catalog, modData, prefabs);
            if (catalog == null) return;
            if (!HasRoom(db)) throw new InvalidDataException("No checkpoint room for the Solo World Content catalog.");
            db.Sidecars.Add(WorldContentCatalog.PinKey, (byte[])catalog.Digest.Clone());
            foreach (var marker in StarterMarkers(catalog))
            {
                var product = marker.Value;
                if ((modData == null || !modData.ContainsKey(marker.Key)) && !prefabs.Contains(product.Box)) continue;
                if (!HasRoom(db)) throw new InvalidDataException("No checkpoint room for the Solo World Content entitlement.");
                db.Sidecars.Add(Key(product.Mod.Registration.ModId, product.Key, recipient), BitConverter.GetBytes(0u));
            }
        }

        internal static bool MatchesPin(WorldDatabase db, WorldContentCatalog catalog) =>
            catalog?.Digest?.Length == 32 && db != null &&
            db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin) && pin != null &&
            pin.SequenceEqual(catalog.Digest);

        // Write the authoritative per-owner entitlement after the native/personal/live overlays,
        // even when the item did not follow its original owner into this export.
        internal static void StampSoloExport(WorldDatabase db, Guid owner, WorldContentCatalog catalog,
            IDictionary<string, string> modData, IEnumerable<int> savedPrefabs)
        {
            if (owner == Guid.Empty || !MatchesPin(db, catalog) || modData == null)
                throw new InvalidDataException("The hosted World Content catalog is not verified for export.");
            var prefabs = new HashSet<int>(savedPrefabs ?? Array.Empty<int>());
            ValidateSoloContent(catalog, modData, prefabs);
            var markers = StarterMarkers(catalog);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var marker in markers)
            {
                var product = marker.Value;
                string key = Key(product.Mod.Registration.ModId, product.Key, owner);
                keys.Add(key);
                bool issued = db.Sidecars.TryGetValue(key, out byte[] receipt);
                if (issued && (receipt == null || receipt.Length != sizeof(uint)))
                    throw new InvalidDataException("The hosted World Content entitlement is invalid.");
                if (issued || prefabs.Contains(product.Box))
                    modData[marker.Key] = product.Box.ToString(CultureInfo.InvariantCulture);
            }
            // Never silently forget a previously issued product if the expected mapping is missing.
            string ownerSuffix = "." + owner.ToString("N");
            foreach (string key in db.Sidecars.Keys)
                if (IsReserved(key) && key.EndsWith(ownerSuffix, StringComparison.OrdinalIgnoreCase) && !keys.Contains(key))
                    throw new InvalidDataException("The hosted World Content entitlement is not present in the pinned catalog.");
        }

        internal static bool HasRoom(WorldDatabase db) => db.Sidecars.Count < WorldDatabase.MaxInlineSidecarEntries && CheckpointWriter.HasSidecarRoom(db, 1);
        internal static string Key(uint modId, string product, Guid playerId) =>
            Prefix + modId.ToString("x8", CultureInfo.InvariantCulture) + "." + product + "." + playerId.ToString("N");

        // Admin reset/purge only: covers products no longer in the catalog as well, so it does not need one.
        internal static void ForgetIssued(WorldDatabase db, Guid playerId)
        {
            if (db == null || playerId == Guid.Empty) return;
            string ownerSuffix = "." + playerId.ToString("N");
            foreach (string key in db.Sidecars.Keys.Where(k =>
                (CoopGuideScrollPolicy.IsReservedSidecar(k) || IsReserved(k)) &&
                k.EndsWith(ownerSuffix, StringComparison.OrdinalIgnoreCase)).ToList())
                db.Sidecars.Remove(key);
        }
    }

    public sealed partial class EconomyEngine
    {
        internal ModConsumable.Reply RecoverHeraldScroll(Guid playerId, WorldContentCatalog catalog,
            uint modId, ModConsumable.Request request, long nowUtcMs)
        {
            ModConsumable.Reply Deny(string reason) => new ModConsumable.Reply { Id = request.Id, Reason = reason };
            if (catalog == null || !catalog.Prefabs.TryGetValue(request.PrefabIndex, out var product) ||
                !product.StarterBelt || product.Mod.Registration.ModId != modId || !product.IsHeraldScroll)
                return Deny("Herald Scroll is unavailable in this world.");

            var grant = GrantStarterBelt(playerId, catalog, product, nowUtcMs, allowReplacement: true, out var reason);
            return grant == null ? Deny(reason ?? "Could not issue a Herald Scroll.") :
                new ModConsumable.Reply { Id = request.Id, Success = true, GrantedId = grant.ItemId, Remaining = grant.SlotKey };
        }

        // Admission remains strictly once per product and player, even after loss or trade.
        internal ItemRecord GrantWorldContentStarterBelt(Guid playerId, WorldContentCatalog catalog,
            WorldContentCatalog.Product product, long nowUtcMs)
            => GrantStarterBelt(playerId, catalog, product, nowUtcMs, allowReplacement: false, out _);

        private ItemRecord GrantStarterBelt(Guid playerId, WorldContentCatalog catalog,
            WorldContentCatalog.Product product, long nowUtcMs, bool allowReplacement, out string reason)
        {
            reason = null;
            lock (_txLock)
            {
                if (catalog == null || product == null || !product.StarterBelt ||
                    product.Kind != WorldContentCatalog.ProductKind.SingleItem || product.Box != product.Unit || product.Capacity != 1 ||
                    (_db.PrefabAuthority != null && !_db.AllowsPrefab(product.Box)) ||
                    !catalog.Prefabs.TryGetValue(product.Box, out var installed) || !ReferenceEquals(product, installed) ||
                    product.Mod?.Registration == null || product.Mod.Registration.ModId == 0 ||
                    !_db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin) ||
                    pin == null || catalog.Digest == null || pin.Length != catalog.Digest.Length ||
                    !SameBytes(pin, catalog.Digest) ||
                    playerId == Guid.Empty || !_db.Players.TryGetValue(playerId, out var player) ||
                    player == null)
                    return null;
                uint modId = product.Mod.Registration.ModId;
                string marker = WorldContentStarterBeltLedger.Key(modId, product.Key, playerId);
                bool replace = _db.Sidecars.TryGetValue(marker, out var receipt);
                if (replace ? !allowReplacement || receipt?.Length != sizeof(uint) : !WorldContentStarterBeltLedger.HasRoom(_db))
                    return null;
                if (allowReplacement && _db.Items.Values.Any(existing => existing != null &&
                    existing.PrefabIndex == product.Box && existing.HolderPlayerId == playerId &&
                    (existing.Placement == ItemPlacementKind.PlayerBelt || existing.Placement == ItemPlacementKind.PlayerHand)))
                {
                    reason = "You already carry a Herald Scroll.";
                    return null;
                }
                int slot = FindEmptyWorldContentStarterSlot(player);
                if (slot < 0)
                {
                    reason = "Free a belt slot first.";
                    return null;
                }
                uint id = PeekNextItemId();
                if (id == 0 || id > int.MaxValue || _db.Items.ContainsKey(id)) return null;
                var item = new ItemRecord
                {
                    ItemId = id,
                    PrefabIndex = product.Box,
                    OwnerPlayerId = playerId,
                    AccessMode = ItemAccessMode.Personal,
                    Placement = ItemPlacementKind.PlayerBelt,
                    HolderPlayerId = playerId,
                    SlotKey = (byte)slot,
                    Health = 1f,
                    Amount = 1f,
                    LocalPos = player.SupportPos,
                    LocalRot = player.SupportRot,
                    LastConfirmedKind = player.SupportKind,
                    LastConfirmedVesselId = player.SupportVesselId,
                    LastConfirmedSceneKey = player.SupportSceneKey ?? "",
                    LastConfirmedPos = player.SupportPos,
                    LastConfirmedRot = player.SupportRot,
                    LastTickUtcMs = nowUtcMs
                };
                var op = replace ? CrewMutationSubOp.ReplaceHeraldScroll : CrewMutationSubOp.WorldContentStarterBelt;
                CommitCrewMutation(playerId, op, nowUtcMs, writer =>
                {
                    writer.Write(modId);
                    writer.Write(product.Key);
                    writer.Write(playerId.ToByteArray());
                    WorldDatabase.WriteItem(writer, item, 7);
                }, () => ApplyWorldContentStarterBelt(marker, player, item));
                return item;
            }
        }

        internal bool CanGrantWorldContentStarterBelt(Guid playerId, WorldContentCatalog catalog, Func<uint, bool> usesMod)
        {
            lock (_txLock)
            {
                if (catalog == null || usesMod == null || playerId == Guid.Empty ||
                    !_db.Players.TryGetValue(playerId, out var player) || player == null ||
                    !WorldContentStarterBeltLedger.HasRoom(_db) || FindEmptyWorldContentStarterSlot(player) < 0)
                    return false;
                foreach (var product in catalog.Prefabs.Values)
                {
                    if (!product.StarterBelt || product.Mod?.Registration == null || !usesMod(product.Mod.Registration.ModId))
                        continue;
                    string key = WorldContentStarterBeltLedger.Key(product.Mod.Registration.ModId, product.Key, playerId);
                    if (!_db.Sidecars.ContainsKey(key)) return true;
                }
                return false;
            }
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private int FindEmptyWorldContentStarterSlot(PlayerRecord player)
        {
            if (player.BeltItemIds == null || player.BeltItemIds.Length != 5) return -1;
            // Guide first, then prefer the first truly empty physical slot after it. An
            // existing/moved/dropped Guide or filled tail must never strand a free earlier slot.
            for (int i = 0; i < player.BeltItemIds.Length; i++)
            {
                if (!_db.Items.TryGetValue(player.BeltItemIds[i], out var guide) || guide == null ||
                    guide.Placement != ItemPlacementKind.PlayerBelt || guide.HolderPlayerId != player.PlayerId ||
                    guide.SlotKey != i || !CoopGuideScrollPolicy.IsGuide(guide.PrefabIndex, guide.Amount)) continue;
                for (int next = i + 1; next < player.BeltItemIds.Length; next++)
                    if (CanUseStarterBeltSlot(player, next)) return next;
                break;
            }
            return FindEmptyStarterBeltSlot(player);
        }

        private int FindEmptyStarterBeltSlot(PlayerRecord player)
        {
            if (player.BeltItemIds == null || player.BeltItemIds.Length != 5) return -1;
            for (int i = 0; i < 5; i++)
                if (CanUseStarterBeltSlot(player, i)) return i;
            return -1;
        }

        private bool CanUseStarterBeltSlot(PlayerRecord player, int slot, bool replay = false)
        {
            if (slot < 0 || slot >= 5 || player?.BeltItemIds == null ||
                player.BeltItemIds.Length != 5) return false;
            // A drop between checkpoint and grant is not journalled. Only replay
            // may displace the checkpoint's matching, unambiguous occupant.
            uint occupant = player.BeltItemIds[slot];
            if (occupant != 0 && (!replay || !_db.Items.TryGetValue(occupant, out var old) ||
                old == null || old.ItemId != occupant || old.Placement != ItemPlacementKind.PlayerBelt ||
                old.HolderPlayerId != player.PlayerId || old.SlotKey != slot)) return false;
            foreach (var existing in _db.Items.Values)
                if (existing != null && existing.Placement == ItemPlacementKind.PlayerBelt &&
                    existing.HolderPlayerId == player.PlayerId && existing.SlotKey == slot &&
                    (occupant == 0 || existing.ItemId != occupant)) return false;
            return true;
        }

        private void ReplayWorldContentStarterBelt(BinaryReader reader, bool replace)
        {
            uint modId = reader.ReadUInt32();
            string productKey = reader.ReadString();
            Guid actor = new Guid(reader.ReadBytes(16));
            var item = WorldDatabase.ReadItem(reader, 7);
            string marker = WorldContentStarterBeltLedger.Key(modId, productKey, actor);
            // The catalog is loaded after replay; the committed facts suffice to
            // restore a grant without trusting any future catalog or client.
            if (modId == 0 || modId == ModConsumable.ModId || !ModConsumable.IsWorldContentKey(productKey) ||
                actor == Guid.Empty || !_db.Players.TryGetValue(actor, out var player) ||
                (replace ? modId != ModIdHasher.ComputeModId(ModConsumable.HeraldContentGuid) ||
                    productKey != ModConsumable.HeraldScrollKey || !_db.Sidecars.TryGetValue(marker, out var receipt) ||
                    receipt?.Length != sizeof(uint) : _db.Sidecars.ContainsKey(marker) || !WorldContentStarterBeltLedger.HasRoom(_db)) ||
                !_db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin) || pin == null || pin.Length != 32 ||
                item.ItemId == 0 || item.ItemId > int.MaxValue || _db.Items.ContainsKey(item.ItemId) ||
                item.PrefabIndex < ModConsumable.FirstWorldContentPrefab || item.PrefabIndex > short.MaxValue ||
                item.HolderPlayerId != actor || item.OwnerPlayerId != actor || item.OwnerCrewId != Guid.Empty ||
                item.AccessMode != ItemAccessMode.Personal || item.Placement != ItemPlacementKind.PlayerBelt ||
                item.ParentItemId != 0 || item.VesselId != Guid.Empty || item.MissionIndex != -1 ||
                !item.IsSold || item.Amount != 1f || item.Health != 1f || item.LifecycleRevision != 1 || item.ItemRevision != 1 ||
                !CanUseStarterBeltSlot(player, item.SlotKey, replay: true) ||
                reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Invalid World Content starter belt grant.");
            ApplyWorldContentStarterBelt(marker, player, item);
        }

        private void ApplyWorldContentStarterBelt(string marker, PlayerRecord player, ItemRecord item)
        {
            _db.Items.Add(item.ItemId, item);
            if (_db.NextItemId <= item.ItemId) _db.NextItemId = item.ItemId + 1;
            RestoreBeltSlot(item, player);
            // Explicit replacement changes the receipt without moving anyone else's item.
            _db.Sidecars[marker] = BitConverter.GetBytes(item.ItemId);
        }
    }
}
