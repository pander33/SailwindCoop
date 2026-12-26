using System;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class PortableTransferAuthoring
    {
        private static bool KnownPort(int port) => Port.ports != null && port >= 0 && port < Port.ports.Length &&
            Port.ports[port] != null && Port.ports[port].portIndex == port;

        private static void ValidateOwnerRegistry(PortableTransferReader transfer, SaveableObject[] registry,
            PrefabsDirectory prefabs, out Vector3 position, out Quaternion rotation)
        {
            var p = transfer.Bootstrap.Player;
            Require(p.LastVisitedPort == -1 || KnownPort(p.LastVisitedPort), "Unknown last visited port.");
            foreach (ushort house in transfer.Bootstrap.PlayerCrewHouses)
                Require(house < registry.Length && registry[house] != null && registry[house].sceneIndex == house &&
                    registry[house].dontLoadPosition, "Unsupported property scene #" + house);
            foreach (var mission in transfer.Missions)
            {
                int index = mission.GoodPrefabIndex;
                Require(KnownPort(mission.OriginPort) && KnownPort(mission.DestinationPort) &&
                    index < prefabs.directory.Length && prefabs.directory[index] != null &&
                    prefabs.directory[index].GetComponent<ShipItem>() != null &&
                    prefabs.directory[index].GetComponent<Good>() != null, "Unknown mission port or goods.");
            }
            foreach (var item in transfer.Bootstrap.Items)
            {
                if (item.Placement != ItemPlacementKind.PlayerBelt) continue;
                var prefab = item.PrefabIndex < prefabs.directory.Length ? prefabs.directory[item.PrefabIndex] : null;
                var native = prefab != null ? prefab.GetComponent<ShipItem>() : null;
                var bottle = prefab != null ? prefab.GetComponent<ShipItemBottle>() : null;
                Require(native != null && !native.big && (bottle == null || bottle.GetCapacity() <= 10f) &&
                    GPButtonInventorySlot.inventorySlots != null && item.SlotKey < GPButtonInventorySlot.inventorySlots.Length &&
                    GPButtonInventorySlot.inventorySlots[item.SlotKey] != null, "Unsupported owner belt item or slot.");
            }

            position = p.SupportPos;
            rotation = WorldPortCatalog.NormalizeOrIdentity(p.SupportRot);
            if (p.SupportKind != SupportAnchorKind.Vessel) return;
            var vessel = transfer.Bootstrap.Vessels.Single(v => v.VesselId == p.SupportVesselId);
            int scene = vessel.PrefabIndex;
            Require(scene < registry.Length && registry[scene] != null && registry[scene].sceneIndex == scene,
                "Owner's vessel is not available in the native scene.");
            // The canonical avatar is hull-local but SaveableObject.Load uses the body
            // in real coordinates. Read only the factory hull/body relation, not the
            // loaded game slot's moving vessel, active clone, cached offsets or pose.
            var body = registry[scene].transform;
            var colliders = body.GetComponentsInChildren<BoatEmbarkCollider>(true);
            Require(colliders.Length == 1 && colliders[0] != null && colliders[0].transform.parent != null,
                "Cannot verify the owner's deck frame.");
            var hull = colliders[0].transform.parent;
            var relative = WorldPortCatalog.NormalizeOrIdentity(Quaternion.Inverse(body.rotation) * hull.rotation);
            var bodyRot = WorldPortCatalog.NormalizeOrIdentity(vessel.Rot);
            position = vessel.RealPos + bodyRot * body.InverseTransformPoint(hull.TransformPoint(p.SupportPos));
            rotation = WorldPortCatalog.NormalizeOrIdentity(bodyRot * relative * WorldPortCatalog.NormalizeOrIdentity(p.SupportRot));
        }

        // Pure DTO projection, exercised against the game's real serialization classes
        // without opening a game slot or a Unity scene.
        internal static void ApplyOwner(SaveContainer save, PortableTransferReader transfer)
        {
            var p = transfer.Bootstrap.Player;
            save.playerCurrency = (int[])p.Currencies.Clone();
            save.currentCurrency = p.CurrentCurrency;
            save.playerReputation = new int[4];
            Array.Copy(p.Reputation, save.playerReputation, 4);
            save.food = p.Food;
            save.foodDebt = p.FoodDebt;
            save.water = p.Water;
            save.sleep = p.Sleep;
            save.sleepDebt = p.SleepDebt;
            save.protein = p.Protein;
            save.vitamins = p.Vitamins;
            save.alcohol = p.Alcohol;
            save.tobaccoWhite = p.Tobacco;
            save.tobaccoGreen = p.TobaccoGreen;
            save.tobaccoBlack = p.TobaccoBlack;
            save.tobaccoBrown = p.TobaccoBrown;
            save.lastVisitedPort = p.LastVisitedPort;
            foreach (var m in transfer.Missions)
                save.savedMissions[m.MissionIndex] = new SaveMissionData(m.MissionIndex, m.OriginPort, m.DestinationPort,
                    m.GoodPrefabIndex, m.GoodCount, m.TotalPrice, m.InsuranceLevel, m.Distance, m.DeliveredGoods, m.DueDay);
        }

        internal static SavePrefabData ProjectItem(ItemRecord item, VesselRecord ship, Vector3 pilot)
        {
            bool belt = item.Placement == ItemPlacementKind.PlayerBelt;
            Quaternion orientation = item.VesselId != Guid.Empty && ship != null
                ? ship.Rot * item.LocalRot : item.LocalRot;
            return new SavePrefabData(belt ? pilot : item.LocalPos, orientation, item.PrefabIndex, item.IsSold,
                item.Nailed, item.Health, item.Amount, belt ? (int)item.SlotKey : -1,
                checked((int)item.ParentItemId), item.MissionIndex, ship?.PrefabIndex ?? 0,
                item.DaysInStorage, checked((int)item.ItemId))
            {
                extraValue0 = item.ExtraValues[0], extraValue1 = item.ExtraValues[1], extraValue2 = item.ExtraValues[2],
                extraValue3 = item.ExtraValues[3], extraValue4 = item.ExtraValues[4],
            };
        }

        // The game constructs the mast reset table. LoadData uses its length to clear the
        // factory rig, not its bits. Do not copy 1.0.6's numeric bound to other builds.
        private static class NativeRigFormat
        {
            internal static readonly int MastSlots = new SaveBoatCustomizationData().masts?.Length ?? -1;
        }

        private enum RigLoss { None, Customization, MastCoverage, PartOptions, HullColors, SailLayout }

        private static string RigLossLabel(RigLoss loss)
        {
            switch (loss)
            {
                case RigLoss.Customization: return "the customization record";
                case RigLoss.MastCoverage: return "the mast reset span";
                case RigLoss.PartOptions: return "the selected hull parts";
                case RigLoss.HullColors: return "the hull colors";
                case RigLoss.SailLayout: return "the installed sails and their settings";
                default: throw new ArgumentOutOfRangeException(nameof(loss));
            }
        }

        private static RigLoss CompareNativeRig(ParsedSaveObject actual, SaveBoatCustomizationData expected)
        {
            if (expected == null) return actual.HasCustomization ? RigLoss.Customization : RigLoss.None;
            if (!actual.HasTypedHullCustomization) return RigLoss.Customization;
            int span = expected.masts?.Length ?? -1;
            if (span <= 0 || span != NativeRigFormat.MastSlots || actual.SerializedMastSlots != span)
                return RigLoss.MastCoverage;
            if ((expected.partActiveOptions != null) != actual.HasSerializedPartOptions ||
                (expected.partActiveOptions != null && !expected.partActiveOptions.SequenceEqual(actual.PartLayout)))
                return RigLoss.PartOptions;
            if ((expected.customColors != null) != actual.HasSerializedHullColors ||
                (expected.customColors != null && !expected.customColors.SequenceEqual(actual.HullColors)))
                return RigLoss.HullColors;
            if (expected.sails == null || !actual.HasExactNativeSails || actual.SerializedSailCount != expected.sails.Count ||
                actual.Sails.Length != expected.sails.Count)
                return RigLoss.SailLayout;
            for (int i = 0; i < actual.Sails.Length; i++)
            {
                var a = actual.Sails[i];
                var b = expected.sails[i];
                if (b == null || a == null || a.Prefab != b.prefabIndex || a.Mast != b.mastIndex ||
                    a.Color != b.sailColor || a.Height != b.installHeight || a.MinAngle != b.minAngle ||
                    a.MaxAngle != b.maxAngle || a.Health != b.health || a.ScaleY != b.scaleY || a.ScaleZ != b.scaleZ)
                    return RigLoss.SailLayout;
            }
            return RigLoss.None;
        }

        // The loader keeps the scene's own demand and price reports only when it finds no rows to
        // apply. It needs an empty demand table, not a missing one, and it takes the length of the
        // price row of every port that has a supply. Prices themselves follow from the supply.
        private static bool PreservesPorts(ParsedVanillaSave actual, SaveContainer expected)
        {
            if (actual.NativeDemandRows != 0) return false;
            var supply = expected.marketsSupply;
            if (supply == null) return actual.NativeSupply == null;
            if (actual.NativeSupply == null || actual.NativeSupply.Length != supply.Length ||
                actual.NativePriceRows == null || actual.NativePriceRows.Length != supply.Length) return false;
            for (int i = 0; i < supply.Length; i++)
            {
                var row = actual.NativeSupply[i];
                if (supply[i] == null ? row != null
                    : row == null || !row.SequenceEqual(supply[i]) || actual.NativePriceRows[i] != 0) return false;
            }
            return true;
        }

        internal static void VerifyNativeCopy(SaveContainer expected, byte[] bytes)
        {
            // Only inspect bytes just produced by this process, via the bounded data-only
            // parser. No BinaryFormatter deserialization, callbacks or foreign templates.
            Require(VanillaSaveImporter.TryParseNativeCopy(bytes, typeof(System.Collections.Generic.List<SaveSailData>).FullName,
                typeof(SaveSailData).Assembly.FullName, out var actual, out _),
                "Cannot verify the generated native save.");
            Require(actual.HasPlayerPose && actual.ModData.Count == 0 &&
                actual.GameDay == expected.day && actual.TimeOfDay == expected.time % 24f &&
                actual.PlayerCurrency.SequenceEqual(expected.playerCurrency) &&
                actual.PlayerReputation.SequenceEqual(expected.playerReputation) &&
                actual.CurrentCurrency == expected.currentCurrency && actual.LastVisitedPort == expected.lastVisitedPort &&
                actual.Food == expected.food && actual.FoodDebt == expected.foodDebt && actual.Water == expected.water &&
                actual.Sleep == expected.sleep && actual.SleepDebt == expected.sleepDebt &&
                actual.Protein == (expected.protein > 0 ? expected.protein : 100f) &&
                actual.Vitamins == (expected.vitamins > 0 ? expected.vitamins : 100f) &&
                actual.Alcohol == expected.alcohol && actual.TobaccoWhite == expected.tobaccoWhite &&
                actual.TobaccoGreen == expected.tobaccoGreen && actual.TobaccoBlack == expected.tobaccoBlack &&
                actual.TobaccoBrown == expected.tobaccoBrown &&
                (expected.currencyRates == null ? actual.CurrencyRates == null :
                    actual.CurrencyRates != null && actual.CurrencyRates.SequenceEqual(expected.currencyRates)) &&
                actual.Objects.Count == expected.savedObjects.Count && actual.Prefabs.Count == expected.savedPrefabs.Count &&
                actual.SavedMissions.Count == expected.savedMissions.Count(m => m != null),
                "Native save failed player, clock or coverage verification.");
            Require(PreservesPorts(actual, expected), "Native copy cannot preserve port supplies, prices or demand. No save was written.");
            for (int i = 0; i < actual.Objects.Count; i++)
            {
                var a = actual.Objects[i];
                var b = expected.savedObjects[i];
                Require(a.SceneIndex == b.sceneIndex && a.ExtraSetting == b.extraSetting && a.ExtraValue == b.extraValue &&
                    a.ExtraValue1 == b.extraValue1 && a.ExtraValue2 == b.extraValue2 &&
                    a.Position.Equals((Vector3)b.position) && a.Rotation.Equals((Quaternion)b.rotation),
                    "Native save failed scene verification.");
                var loss = CompareNativeRig(a, b.customization);
                if (loss != RigLoss.None)
                    throw new System.IO.InvalidDataException("Native copy cannot preserve " + RigLossLabel(loss) +
                        " for hull #" + b.sceneIndex + ". No save was written.");
            }
            for (int i = 0; i < actual.Prefabs.Count; i++)
            {
                var a = actual.Prefabs[i];
                var b = expected.savedPrefabs[i];
                Require(a.InstanceId == b.instanceId && a.PrefabIndex == b.prefabIndex && a.InventorySlot == b.inventorySlot &&
                    a.CrateId == b.crateId && a.IsSold == b.isSold && a.IsNailed == b.isNailed && a.ItemHealth == b.itemHealth &&
                    a.ItemAmount == b.itemAmount && a.ItemMissionIndex == b.itemMissionIndex &&
                    a.ItemParentObject == b.itemParentObject && a.DaysInStorage == b.daysInStorage &&
                    a.Position.Equals((Vector3)b.position) && a.Rotation.Equals((Quaternion)b.rotation) &&
                    a.ExtraValues[0] == b.extraValue0 && a.ExtraValues[1] == b.extraValue1 && a.ExtraValues[2] == b.extraValue2 &&
                    a.ExtraValues[3] == b.extraValue3 && a.ExtraValues[4] == b.extraValue4,
                    "Native save failed item or belt verification.");
            }
            foreach (var a in actual.SavedMissions)
            {
                var b = expected.savedMissions[a.MissionIndex];
                Require(b != null && a.OriginPort == b.originPort && a.DestinationPort == b.destinationPort &&
                    a.GoodPrefabIndex == b.goodPrefabIndex && a.GoodCount == b.goodCount &&
                    a.TotalPrice == b.totalPrice && a.InsuranceLevel == b.insuranceLevel && a.Distance == b.distance &&
                    a.DeliveredGoods == b.deliveredGoods && a.DueDay == b.dueDay, "Native save failed mission verification.");
            }
        }
    }
}
