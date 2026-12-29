using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class PortableTransferReader
    {
        internal static readonly string[] OwnerOmissions =
        {
            "other players and crews, shared wallets, contracts and non-vanilla missions",
            "mods, custom rigs, plugin files, scene props, chart drawings, logs and receipts",
            "vessel control transients, weather, event and shelf state, fixtures and scene metadata",
        };
        internal bool HasOwner { get; private set; }
        internal DurableWorldFeatures RequiredFeatures { get; private set; }
        internal readonly List<MissionEntry> Missions = new List<MissionEntry>();
        private string _binding;

        // A wrong-slot guard, NOT encryption or proof of authenticity. Treat the
        // handoff as a private save; no local identity file or public key is copied.
        internal static string OwnerBinding(string worldId, Guid id)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(StrictUtf8.GetBytes(
                    "sailwind-owner-copy-v2:" + worldId + ":" + id.ToString("N")))).Replace("-", "");
        }

        internal void RequireOwner(Guid actual)
        {
            if (HasOwner)
                Require(actual != Guid.Empty && _binding == OwnerBinding(Bootstrap.WorldId, actual),
                    "Open this private copy with the original owner's co-op identity.");
        }

        private void ReadV2()
        {
            First("requiredFeatures"); RequiredFeatures = (DurableWorldFeatures)Int(0, int.MaxValue);
            // Reject unknown capabilities and incomplete prerequisite masks before
            // accepting the projection. No durable world is created from this JSON.
            Require(DurableWorldLayout.Decode(DurableWorldLayout.Encode(RequiredFeatures)) == RequiredFeatures,
                "Invalid required world features.");
            Require((RequiredFeatures & DurableWorldFeatures.VittlesScopedItemsV1) == 0, "Portable JSON cannot preserve Vittles item state; use a full WorldPack.");
            Require((RequiredFeatures & DurableWorldFeatures.GalleyPotV1) == 0, "Portable JSON cannot preserve galley serving receipts; use a full WorldPack.");
            Require((RequiredFeatures & DurableWorldFeatures.PlayerHomeDeedsV1) == 0, PlayerHomeDeeds.PortableRefusal);
            Require((RequiredFeatures & RentalWal.Feature) == 0,
                "Portable JSON cannot preserve rental leases, hulls and payments; use a full WorldPack.");
            DurableWorldLayout.RequireRepresentableCrew(RequiredFeatures);
            Require((RequiredFeatures & DurableWorldFeatures.SwapLureV1) == 0,
                "Portable JSON cannot preserve the atomic lure slot and receipt history; use a full WorldPack.");
            Require((RequiredFeatures & DurableWorldFeatures.CargoBatchCreditV1) == 0, EconomyEngine.BatchCreditTransferRefusal);
            Require((RequiredFeatures & DurableWorldFeatures.SealCrateV1) == 0, "Portable JSON cannot preserve atomic seal receipts; use a full WorldPack.");
            Require((RequiredFeatures & DurableWorldFeatures.AdminWorkbenchV1) == 0,
                "Portable JSON cannot preserve admin workbench receipts and provenance; use a full WorldPack.");
            Require(!AdminLabFence.IsLab(RequiredFeatures), AdminLabFence.Refusal);
            Next("world"); ReadPayload(true);
            bool durable = Bootstrap.SchemaVersion == WorldDatabase.DurableCommandSchemaVersion;
            Require(durable || RequiredFeatures == DurableWorldFeatures.None, "Unexpected required world features.");
            Next("owner");
            if (HasOwner) ReadOwner();
            else Expect("null");
            Expect("}");
        }

        private void ReadOwner()
        {
            var p = Bootstrap.Player;
            First("binding"); _binding = Quoted(64);
            Require(_binding.Length == 64, "Invalid owner binding.");
            Next("balances"); p.Currencies = Many(4, () => Int(0, int.MaxValue)).ToArray();
            Next("CurrentCurrency"); p.CurrentCurrency = Int(0, 3);
            Next("Reputation"); p.Reputation = Many(8, () => Int(int.MinValue, int.MaxValue)).ToArray();
            Require(p.Currencies.Length == 4 && p.Reputation.Length == 8 && p.Reputation[4] == 0 &&
                p.Reputation[5] == 0 && p.Reputation[6] == 0 && p.Reputation[7] == 0, "Unexpected player economy shape.");
            Next("Food"); p.Food = Need();
            Next("FoodDebt"); p.FoodDebt = Need();
            Next("Water"); p.Water = Need();
            Next("Sleep"); p.Sleep = Need();
            Next("SleepDebt"); p.SleepDebt = Need();
            Next("Vitamins"); p.Vitamins = Real(0, 100000);
            Next("Protein"); p.Protein = Real(0, 100000);
            Next("Alcohol"); p.Alcohol = Need();
            Next("Tobacco"); p.Tobacco = Need();
            Next("TobaccoGreen"); p.TobaccoGreen = Need();
            Next("TobaccoBlack"); p.TobaccoBlack = Need();
            Next("TobaccoBrown"); p.TobaccoBrown = Need();
            Next("LastVisitedPort"); p.LastVisitedPort = (short)Int(-1, 1023);
            Next("SupportKind"); p.SupportKind = (SupportAnchorKind)Int(0, 1);
            Next("SupportVesselId"); p.SupportVesselId = Id();
            Next("SupportBoatIndex"); p.SupportBoatIndex = (ushort)Int(0, 65400);
            Next("position"); p.SupportPos = Point();
            Next("orientation"); p.SupportRot = Rotation();
            if (p.SupportKind == SupportAnchorKind.Vessel)
                Require(_ships.TryGetValue(p.SupportVesselId, out var support) && support.BoatIndex == p.SupportBoatIndex &&
                    p.SupportPos.sqrMagnitude > 0 && p.SupportPos.sqrMagnitude < 10000, "Invalid owner deck position.");
            else
                Require(p.SupportVesselId == Guid.Empty && p.SupportBoatIndex == 0 && p.SupportPos.sqrMagnitude > 0,
                    "Unresolved owner shore position.");

            Next("BeltItemIds"); p.BeltItemIds = Many(5, () => (uint)Unsigned(int.MaxValue)).ToArray();
            Require(p.BeltItemIds.Length == 5, "Expected five belt slots.");
            var houses = new HashSet<ushort>();
            Next("houses"); Bootstrap.PlayerCrewHouses = Many(JoinBootstrapCodec.MaxHouses, () =>
            {
                ushort scene = (ushort)Int(1, ushort.MaxValue);
                Require(WorldPortCatalog.IsHouseSceneIndex(scene) && houses.Add(scene), "Unknown or duplicate house scene.");
                return scene;
            }).ToArray();

            var journal = new Dictionary<byte, MissionEntry>();
            Next("missions"); Missions.AddRange(Many(5, () =>
            {
                var m = new MissionEntry();
                First("MissionIndex"); m.MissionIndex = (byte)Int(0, 4);
                Next("OriginPort"); m.OriginPort = Int(0, 1023);
                Next("DestinationPort"); m.DestinationPort = Int(0, 1023);
                Next("GoodPrefabIndex"); m.GoodPrefabIndex = Int(0, 65535);
                Next("GoodCount"); m.GoodCount = Int(1, 50000);
                Next("TotalPrice"); m.TotalPrice = Int(0, int.MaxValue);
                Next("InsuranceLevel"); m.InsuranceLevel = Real(0, 100000);
                Next("Distance"); m.Distance = Real(0.000001f, 10000000);
                Next("DeliveredGoods"); m.DeliveredGoods = Int(0, m.GoodCount - 1);
                Next("DueDay"); m.DueDay = Int(0, int.MaxValue);
                Expect("}");
                Require(!journal.ContainsKey(m.MissionIndex) &&
                    PortableItemCatalog103.IsMissionGood(m.GoodPrefabIndex), "Invalid or duplicate mission.");
                journal.Add(m.MissionIndex, m);
                return m;
            }));

            int index = 0;
            var bound = new uint[5];
            var remaining = new int[5];
            Next("details"); Many(Bootstrap.Items.Count, () =>
            {
                var item = Bootstrap.Items[index++];
                First("ItemId"); Require(Unsigned(int.MaxValue) == item.ItemId, "Mismatched item detail.");
                Next("slot"); int slot = Int(-1, 4);
                if (item.Placement == ItemPlacementKind.PlayerBelt)
                {
                    Require(slot >= 0 && bound[slot] == 0, "Invalid or duplicate belt slot.");
                    item.SlotKey = (byte)slot;
                    bound[slot] = item.ItemId;
                }
                else Require(slot == -1, "Unexpected inventory slot.");
                Next("MissionIndex"); item.MissionIndex = Int(-1, 4);
                if (item.MissionIndex >= 0)
                    Require(slot == -1 && journal.TryGetValue((byte)item.MissionIndex, out var mission) &&
                        mission.GoodPrefabIndex == item.PrefabIndex &&
                        ++remaining[item.MissionIndex] <= mission.GoodCount - mission.DeliveredGoods, "Unbound mission cargo.");
                Next("ExtraValues"); item.ExtraValues = Many(5, () => Real(-1000000, 1000000)).ToArray();
                Require(item.ExtraValues.Length == 5, "Invalid native item state.");
                Expect("}");
                return true;
            });
            Require(index == Bootstrap.Items.Count, "Missing item details.");
            for (int slot = 0; slot < bound.Length; slot++)
                Require(bound[slot] == p.BeltItemIds[slot], "Missing or inconsistent owner belt.");
            foreach (var m in Missions)
                Require(remaining[m.MissionIndex] == m.GoodCount - m.DeliveredGoods, "Incomplete mission cargo.");
            Expect("}");
        }

        private float Need() => Real(-100000, 100000);
    }
}
