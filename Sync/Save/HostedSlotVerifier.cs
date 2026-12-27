using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Reads a built save back and compares it with the owner's view before the slot is replaced.</summary>
    internal static class HostedSlotVerifier
    {
        private const float PositionTolerance = 0.01f, ValueTolerance = 0.0001f, MaxGearDistance = 120f;

        internal static bool Matches(byte[] save, OwnerExportView expected, out string difference)
        {
            WorldDatabase db = expected.Database;
            if (!VanillaSaveImporter.TryParse(save, out ParsedVanillaSave actual, out string error))
                difference = "the save cannot be read: " + error;
            else if (db.Players.Count != 1)
                difference = "the owner is missing";
            else
            {
                PlayerRecord owner = db.Players.Values.Single();
                difference = CompareOwner(actual, db, owner) ?? CompareBoats(actual, db) ??
                    CompareItems(actual, db) ?? CompareMissions(actual, db, owner) ?? "";
            }
            return difference.Length == 0;
        }

        private static string CompareOwner(ParsedVanillaSave actual, WorldDatabase db, PlayerRecord owner)
        {
            if (actual.GameDay != db.GameDay) return "day";
            for (int i = 0; i < 4; i++)
                if (At(actual.PlayerCurrency, i) != At(owner.Currencies, i)) return "money " + i;
            if (actual.CurrentCurrency != Math.Max(0, Math.Min(3, owner.CurrentCurrency))) return "selected currency";

            var houses = new HashSet<int>(db.OwnedHouses.Where(h => h.Value == owner.CrewId && h.Value != Guid.Empty)
                .Select(h => (int)h.Key));
            return houses.SetEquals(actual.Objects.Where(o => o.ExtraSetting && o.SceneIndex > 0 && o.SceneIndex < ushort.MaxValue &&
                WorldPortCatalog.IsHouseSceneIndex((ushort)o.SceneIndex)).Select(o => o.SceneIndex)) ? null : "houses";
        }

        private static string CompareBoats(ParsedVanillaSave actual, WorldDatabase db)
        {
            var rows = actual.Objects.Where(o => o.ExtraSetting).ToLookup(o => o.SceneIndex);
            var scenes = new HashSet<int>();
            foreach (VesselRecord boat in db.Vessels.Values)
            {
                int scene = SceneOf(boat);
                scenes.Add(scene);
                string name = "boat " + scene;
                if (rows[scene].Count() != 1) return name + " is missing";
                ParsedSaveObject row = rows[scene].Single();
                if (!Near(row.Position, boat.RealPos)) return name + " position";
                if (!Near(row.Rotation, boat.Rot)) return name + " rotation";
                if (!Near(row.ExtraValue, boat.WaterLevel)) return name + " water";
                if (!Near(row.ExtraValue1, boat.HullDamage)) return name + " damage";
                if (boat.HasCustomRig && !SameSails(row, boat)) return name + " sails";
                if (boat.PartLayout?.Length > 0 && !boat.PartLayout.SequenceEqual(row.PartLayout)) return name + " parts";
                if (boat.HullColors?.Length > 0 && !boat.HullColors.SequenceEqual(row.HullColors)) return name + " colours";
                string gear = CompareGear(rows, boat, scene);
                if (gear != null) return name + " " + gear;
            }
            ParsedSaveObject extra = actual.Objects.FirstOrDefault(o => o.ExtraSetting && o.HasTypedHullCustomization &&
                !scenes.Contains(o.SceneIndex));
            return extra == null ? null : "boat " + extra.SceneIndex + " is not the owner's";
        }

        private static bool SameSails(ParsedSaveObject row, VesselRecord boat)
        {
            var sails = (boat.Sails ?? Array.Empty<NetSailConfiguration>()).Where(s => s != null).ToArray();
            if (sails.Length != row.Sails.Length || (!string.IsNullOrEmpty(boat.ModRig) && boat.ModRig != row.ModRig)) return false;
            for (int i = 0; i < sails.Length; i++)
            {
                NetSailConfiguration a = row.Sails[i], e = sails[i];
                if (a.Prefab != e.Prefab || a.Mast != e.Mast || a.Color != e.Color || !Near(a.Height, e.Height) ||
                    !Near(a.MinAngle, e.MinAngle) || !Near(a.MaxAngle, e.MaxAngle) || !Near(a.Health, e.Health) ||
                    !Near(a.ScaleY, e.ScaleY) || !Near(a.ScaleZ, e.ScaleZ)) return false;
            }
            return true;
        }

        // Only what a vanilla save can hold: lines to a dock and the anchor of a stock hull, near the boat.
        // Other hulls have no known gear numbers, and boat-to-boat lines do not exist in vanilla.
        private static string CompareGear(ILookup<int, ParsedSaveObject> rows, VesselRecord boat, int scene)
        {
            if (!VanillaSaveImporter.IsStockAnchorScene(scene, scene + 9)) return null;
            ParsedSaveObject anchor = rows[scene + 9].FirstOrDefault();
            bool anchored = boat.AnchorSet && boat.AnchorLength > 0.001f && boat.AnchorLength <= 1.05f;
            if (anchored != (anchor != null) || (anchored && !Near(anchor.ExtraValue, boat.AnchorLength))) return "anchor";
            for (int i = 0; VanillaSaveImporter.IsStockMooringScene(scene, i, scene + 1 + i); i++)
            {
                MooringLinkDto line = boat.Moorings?.FirstOrDefault(m => m != null && m.IsActive && !m.IsVesselTarget &&
                    m.MooringIndex == i && (m.TargetRealPos - boat.RealPos).sqrMagnitude <= MaxGearDistance * MaxGearDistance);
                ParsedSaveObject rope = rows[scene + 1 + i].FirstOrDefault();
                if ((line != null) != (rope != null) || (line != null && (!Near(rope.Position, line.TargetRealPos) ||
                    (VanillaSaveImporter.HasSavedMooringLength(rope.ExtraValue, rope.ExtraValue1) &&
                        !Near(rope.ExtraValue1, line.SpringLength))))) return "mooring " + i;
            }
            return null;
        }

        private static string CompareItems(ParsedVanillaSave actual, WorldDatabase db)
        {
            var rows = new Dictionary<uint, ParsedSavePrefab>();
            foreach (ParsedSavePrefab row in actual.Prefabs)
            {
                uint id = unchecked((uint)row.InstanceId);
                if (rows.ContainsKey(id)) return "item " + id + " is saved twice";
                rows.Add(id, row);
            }
            var items = new Dictionary<uint, ItemRecord>();
            foreach (ItemRecord record in db.Items.Values)
            {
                if (record == null || record.Placement == ItemPlacementKind.Tombstone) continue;
                ItemRecord item = record;
                if (item.Placement == ItemPlacementKind.PlayerHand)
                {
                    // Vanilla keeps no hands; the export puts the item, with its contents, back where it was picked up.
                    item = record.Clone();
                    db.RestoreHandPlacement(item);
                }
                items[item.ItemId] = item;
            }
            foreach (ItemRecord item in items.Values)
            {
                string name = "item " + item.ItemId;
                if (!rows.TryGetValue(item.ItemId, out ParsedSavePrefab row)) return name + " is missing";
                rows.Remove(item.ItemId);
                if (row.PrefabIndex != item.PrefabIndex) return name + " type";
                if (!Near(row.ItemAmount, item.Amount) || !Near(row.ItemHealth, item.Health)) return name + " contents";
                if (!Near(row.Position, item.LocalPos)) return name + " position";
                if (row.CrateId != unchecked((int)item.ParentItemId)) return name + " container";
                ClientBootstrapSynthesizer.DecodeItemMetadataKey(item.SceneKey, out _, out int shelf);
                if (row.InventorySlot != (item.Placement == ItemPlacementKind.PlayerBelt ? item.SlotKey : shelf)) return name + " belt slot";
                if (row.ItemParentObject != ParentOf(item, items, db)) return name + " place";
                if (row.ItemMissionIndex != LegacyMissionCargoFence.ProjectSlot(db, item)) return name + " mission";
            }
            return rows.Count == 0 ? null : "item " + rows.Keys.First() + " is not the owner's";
        }

        // The boat or building an item stands in. Something in a crate stands where the crate does.
        private static int ParentOf(ItemRecord item, Dictionary<uint, ItemRecord> items, WorldDatabase db)
        {
            bool nested = item.Placement == ItemPlacementKind.Container || item.Placement == ItemPlacementKind.Fixture;
            for (int depth = 0; item != null && depth <= 8; depth++)
            {
                if ((depth > 0 || nested || item.Placement == ItemPlacementKind.VesselDeck) && item.VesselId != Guid.Empty &&
                    db.Vessels.TryGetValue(item.VesselId, out VesselRecord boat)) return SceneOf(boat);
                ClientBootstrapSynthesizer.DecodeItemMetadataKey(item.SceneKey, out int parent, out _);
                if (parent > 0) return parent;
                if (!nested || item.ParentItemId == 0u || !items.TryGetValue(item.ParentItemId, out item)) break;
            }
            return 0;
        }

        private static string CompareMissions(ParsedVanillaSave actual, WorldDatabase db, PlayerRecord owner)
        {
            var expected = new Dictionary<int, MissionEntry>();
            var postal = new HashSet<int>();
            if (db.Crews.TryGetValue(owner.CrewId, out CrewRecord crew) && crew.SavedMissions != null)
                foreach (MissionEntry m in crew.SavedMissions)
                {
                    if (m.MissionIndex >= 5) continue;
                    if (m.PostalKind != 0 && !m.IsMailParcel) postal.Add(m.MissionIndex); // a letter has no vanilla form
                    else expected[m.MissionIndex] = m;
                }
            foreach (MissionEntry a in actual.SavedMissions)
            {
                if (postal.Contains(a.MissionIndex)) continue;
                if (!expected.TryGetValue(a.MissionIndex, out MissionEntry e) || a.OriginPort != e.OriginPort ||
                    a.DestinationPort != e.DestinationPort || a.GoodPrefabIndex != e.GoodPrefabIndex || a.GoodCount != e.GoodCount ||
                    a.TotalPrice != e.TotalPrice || a.DeliveredGoods != e.DeliveredGoods || a.DueDay != e.DueDay ||
                    !Near(a.InsuranceLevel, e.InsuranceLevel) || !Near(a.Distance, e.Distance)) return "mission " + a.MissionIndex;
                expected.Remove(a.MissionIndex);
            }
            foreach (int index in expected.Keys)
                if (!postal.Contains(index)) return "mission " + index + " is missing";
            return null;
        }

        private static int SceneOf(VesselRecord boat) => boat.PrefabIndex > 0 ? boat.PrefabIndex : boat.BoatIndex;
        private static int At(int[] values, int i) => values != null && i < values.Length ? values[i] : 0;

        // A broken number that is already in the world must not keep the owner from ever saving.
        private static bool Near(float actual, float expected, float tolerance = ValueTolerance) =>
            float.IsNaN(expected) || float.IsInfinity(expected) || Math.Abs(actual - expected) <= tolerance;
        private static bool Near(Vector3 actual, Vector3 expected) => Near(actual.x, expected.x, PositionTolerance) &&
            Near(actual.y, expected.y, PositionTolerance) && Near(actual.z, expected.z, PositionTolerance);
        private static bool Near(Quaternion actual, Quaternion expected) => Near(actual.x, expected.x) &&
            Near(actual.y, expected.y) && Near(actual.z, expected.z) && Near(actual.w, expected.w);
    }
}
