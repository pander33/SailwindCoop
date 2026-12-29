using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldDatabase
    {
        // A Solo save is a local storage projection, not a network transfer. Preserve the same
        // player/boat normalization and five vanilla item values without staging a second JBOT image.
        internal JoinBootstrapData CreateSoloExportProjection(Guid owner)
        {
            var data = SelectBootstrapRows(owner, ServerTick, fullWorldExport: true, includeEoConditions: false,
                visibleItems: null, joinPlayer: null, adminProjection: false, itemLimit: MaxStoredItemRecords);
            if (data.WorldEpoch == 0 || data.Vessels.Count > MaxVesselRecords)
                throw new InvalidDataException("Invalid world epoch or vessel count for Solo export.");
            JoinBootstrapCodec.ValidateHouses(data.AllPurchasedHouses, data.PlayerCrewHouses,
                data.AllPurchasedHouseCrewIds, data.Player.CrewId, CurrentSchemaVersion);

            // These codecs define the Solo-visible player/boat fields (including bounded rigging,
            // private field removal, name normalization and legacy defaults). Reuse one row buffer.
            using (var row = new MemoryStream())
            using (var w = new BinaryWriter(row, Encoding.UTF8, true))
            using (var r = new BinaryReader(row, Encoding.UTF8, true))
            {
                WritePlayer(w, data.Player);
                row.Position = 0;
                data.Player = ReadPlayer(r);
                for (int i = 0; i < data.Vessels.Count; i++)
                {
                    row.SetLength(0);
                    WriteVessel(w, data.Vessels[i]);
                    row.Position = 0;
                    data.Vessels[i] = ReadVessel(r);
                }
            }

            for (int i = 0; i < data.Items.Count; i++) data.Items[i] = SoloItem(data.Items[i]);
            return data;
        }

        // Copy only the neutral item row. Do not copy private server pointers, an uncommitted
        // BeforeSale, native ownership, EO's private extra tail or live-only revision fences.
        private static ItemRecord SoloItem(ItemRecord src)
        {
            if (src.ExtraValues == null || src.ExtraValues.Length < 5 ||
                (src.AccessMode != ItemAccessMode.Public && src.AccessMode != ItemAccessMode.Personal && src.AccessMode != ItemAccessMode.Crew))
                throw new InvalidDataException("Invalid item row in Solo export: " + src.ItemId);
            var dst = new ItemRecord
            {
                ItemId = src.ItemId, PrefabIndex = src.PrefabIndex, LifecycleRevision = src.LifecycleRevision, ItemRevision = src.ItemRevision,
                Placement = src.Placement, VesselId = src.VesselId, ParentItemId = src.ParentItemId, HolderPlayerId = src.HolderPlayerId,
                SlotKey = src.SlotKey, SceneKey = src.SceneKey ?? "", LocalPos = src.LocalPos, LocalRot = src.LocalRot, Nailed = src.Nailed,
                LastConfirmedKind = src.LastConfirmedKind, LastConfirmedVesselId = src.LastConfirmedVesselId,
                LastConfirmedSceneKey = src.LastConfirmedSceneKey ?? "", LastConfirmedPos = src.LastConfirmedPos,
                LastConfirmedRot = src.LastConfirmedRot, Health = src.Health, Amount = src.Amount, LastTickUtcMs = src.LastTickUtcMs,
                TombstoneReason = src.TombstoneReason ?? "", AccessMode = src.AccessMode,
                OwnerPlayerId = src.AccessMode == ItemAccessMode.Personal ? src.OwnerPlayerId : Guid.Empty,
                OwnerCrewId = src.AccessMode == ItemAccessMode.Crew ? src.OwnerCrewId : Guid.Empty,
                MissionIndex = src.MissionIndex, IsSold = src.IsSold, DaysInStorage = src.DaysInStorage
            };
            Array.Copy(src.ExtraValues, dst.ExtraValues, dst.ExtraValues.Length);
            return dst;
        }
    }
}
