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
        internal static bool HasRoom(WorldDatabase db) => db.Sidecars.Count < WorldDatabase.MaxInlineSidecarEntries && CheckpointWriter.HasSidecarRoom(db, 1);
        internal static string Key(uint modId, string product, Guid playerId) =>
            Prefix + modId.ToString("x8", CultureInfo.InvariantCulture) + "." + product + "." + playerId.ToString("N");
    }

    public sealed partial class EconomyEngine
    {
        // Called only by the authenticated server admission path with a product
        // from the exact pinned operator catalog. No client command selects a
        // product, amount, grant ID, actor, or slot.
        internal ItemRecord GrantWorldContentStarterBelt(Guid playerId, WorldContentCatalog catalog,
            WorldContentCatalog.Product product, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (catalog == null || product == null || !product.StarterBelt ||
                    product.Kind != WorldContentCatalog.ProductKind.SingleItem || product.Box != product.Unit || product.Capacity != 1 ||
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
                if (_db.Sidecars.ContainsKey(marker)) return null;
                if (!WorldContentStarterBeltLedger.HasRoom(_db)) return null;
                int slot = FindEmptyStarterBeltSlot(player);
                if (slot < 0) return null;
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
                CommitCrewMutation(playerId, CrewMutationSubOp.WorldContentStarterBelt, nowUtcMs, writer =>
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
                    !WorldContentStarterBeltLedger.HasRoom(_db) || FindEmptyStarterBeltSlot(player) < 0)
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

        private int FindEmptyStarterBeltSlot(PlayerRecord player)
        {
            if (player.BeltItemIds == null || player.BeltItemIds.Length != 5) return -1;
            for (int i = 0; i < 5; i++)
                if (IsFreeStarterBeltSlot(player, i)) return i;
            return -1;
        }

        private bool IsFreeStarterBeltSlot(PlayerRecord player, int slot)
        {
            if (slot < 0 || slot >= 5 || player.BeltItemIds == null ||
                player.BeltItemIds.Length != 5 || player.BeltItemIds[slot] != 0) return false;
            foreach (var existing in _db.Items.Values)
                if (existing != null && existing.Placement == ItemPlacementKind.PlayerBelt &&
                    existing.HolderPlayerId == player.PlayerId && existing.SlotKey == slot) return false;
            return true;
        }

        private void ReplayWorldContentStarterBelt(BinaryReader reader)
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
                _db.Sidecars.ContainsKey(marker) || !WorldContentStarterBeltLedger.HasRoom(_db) ||
                !_db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin) || pin == null || pin.Length != 32 ||
                item.ItemId == 0 || item.ItemId > int.MaxValue || _db.Items.ContainsKey(item.ItemId) ||
                item.PrefabIndex < ModConsumable.FirstWorldContentPrefab || item.PrefabIndex > short.MaxValue ||
                item.HolderPlayerId != actor || item.OwnerPlayerId != actor || item.OwnerCrewId != Guid.Empty ||
                item.AccessMode != ItemAccessMode.Personal || item.Placement != ItemPlacementKind.PlayerBelt ||
                item.ParentItemId != 0 || item.VesselId != Guid.Empty || item.MissionIndex != -1 ||
                !item.IsSold || item.Amount != 1f || item.Health != 1f || item.LifecycleRevision != 1 || item.ItemRevision != 1 ||
                !IsFreeStarterBeltSlot(player, item.SlotKey) ||
                reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Invalid World Content starter belt grant.");
            ApplyWorldContentStarterBelt(marker, player, item);
        }

        private void ApplyWorldContentStarterBelt(string marker, PlayerRecord player, ItemRecord item)
        {
            _db.Items.Add(item.ItemId, item);
            if (_db.NextItemId <= item.ItemId) _db.NextItemId = item.ItemId + 1;
            player.BeltItemIds[item.SlotKey] = item.ItemId;
            // Keep the entitlement distinct from placement and ownership:
            // trading or losing this object must not issue another one.
            _db.Sidecars.Add(marker, BitConverter.GetBytes(item.ItemId));
        }
    }
}
