using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // Built-in one-time belt issuance for the Co-op Guide scroll.
        // Reuses the starter-belt slot search, sidecar room guard and atomic WAL pattern
        // without requiring a World Content catalog.
        internal ItemRecord GrantCoopGuideBelt(Guid playerId, long nowUtcMs)
        {
            lock (_txLock)
            {
                if (playerId == Guid.Empty || !_db.Players.TryGetValue(playerId, out var player) || player == null)
                    return null;
                string marker = CoopGuideScrollPolicy.SidecarKey(playerId);
                if (_db.Sidecars.ContainsKey(marker)) return null;
                if (!WorldContentStarterBeltLedger.HasRoom(_db)) return null;
                int slot = FindEmptyStarterBeltSlot(player);
                if (slot < 0) return null;
                uint id = PeekNextItemId();
                if (id == 0 || id > int.MaxValue || _db.Items.ContainsKey(id)) return null;
                var item = new ItemRecord
                {
                    ItemId = id,
                    PrefabIndex = CoopGuideScrollPolicy.PrefabIndex,
                    OwnerPlayerId = playerId,
                    AccessMode = ItemAccessMode.Personal,
                    Placement = ItemPlacementKind.PlayerBelt,
                    HolderPlayerId = playerId,
                    SlotKey = (byte)slot,
                    Health = 1f,
                    Amount = CoopGuideScrollPolicy.ReservedAmount,
                    LocalPos = player.SupportPos,
                    LocalRot = player.SupportRot,
                    LastConfirmedKind = player.SupportKind,
                    LastConfirmedVesselId = player.SupportVesselId,
                    LastConfirmedSceneKey = player.SupportSceneKey ?? "",
                    LastConfirmedPos = player.SupportPos,
                    LastConfirmedRot = player.SupportRot,
                    LastTickUtcMs = nowUtcMs
                };
                CommitCrewMutation(playerId, CrewMutationSubOp.GrantCoopGuideBelt, nowUtcMs, writer =>
                {
                    writer.Write(playerId.ToByteArray());
                    WorldDatabase.WriteItem(writer, item, 7);
                }, () => ApplyWorldContentStarterBelt(marker, player, item));
                return item;
            }
        }

        internal bool CanGrantCoopGuideBelt(Guid playerId)
        {
            lock (_txLock)
            {
                if (playerId == Guid.Empty || !_db.Players.TryGetValue(playerId, out var player) || player == null)
                    return false;
                if (_db.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(playerId))) return false;
                if (!WorldContentStarterBeltLedger.HasRoom(_db)) return false;
                return FindEmptyStarterBeltSlot(player) >= 0;
            }
        }

        private void ReplayGrantCoopGuideBelt(BinaryReader reader)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position < 16)
                throw new InvalidDataException("Truncated Co-op Guide belt grant.");
            Guid actor = new Guid(reader.ReadBytes(16));
            var item = WorldDatabase.ReadItem(reader, 7);
            string marker = CoopGuideScrollPolicy.SidecarKey(actor);
            if (actor == Guid.Empty || !_db.Players.TryGetValue(actor, out var player) || player == null ||
                _db.Sidecars.ContainsKey(marker) || !WorldContentStarterBeltLedger.HasRoom(_db) ||
                item.ItemId == 0 || item.ItemId > int.MaxValue || _db.Items.ContainsKey(item.ItemId) ||
                !CoopGuideScrollPolicy.IsGuide(item.PrefabIndex, item.Amount) ||
                item.HolderPlayerId != actor || item.OwnerPlayerId != actor || item.OwnerCrewId != Guid.Empty ||
                item.AccessMode != ItemAccessMode.Personal || item.Placement != ItemPlacementKind.PlayerBelt ||
                item.ParentItemId != 0 || item.VesselId != Guid.Empty || item.MissionIndex != -1 ||
                !item.IsSold || item.Health != 1f || item.LifecycleRevision != 1 || item.ItemRevision != 1 ||
                !CanUseStarterBeltSlot(player, item.SlotKey, replay: true) ||
                reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Invalid Co-op Guide belt grant.");
            ApplyWorldContentStarterBelt(marker, player, item);
        }
    }
}
