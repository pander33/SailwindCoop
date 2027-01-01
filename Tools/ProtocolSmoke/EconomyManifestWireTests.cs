using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace ProtocolSmoke
{
    internal static class EconomyManifestWireTests
    {
        internal static void Run(List<string> failures)
        {
            void Check(bool success, string scenario)
            {
                if (!success) failures.Add("Economy manifest: " + scenario);
            }

            // Old peers may still serialize bit 33. Preserve every wire bit; an
            // authenticated WorldServer negotiates features separately from the manifest.
            const ModFeatures retired = (ModFeatures)(1UL << 33);
            const ModFeatures live = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets;
            var digest = Enumerable.Range(0, ModLimits.HashBytes).Select(i => (byte)i).ToArray();
            var package = new ModEntry { Folder = "EconomyOverhaul", Complete = true,
                Plugins = new[] { new ModPlugin { Guid = ModCatalog.EconomyOverhaulGuid, Version = "1.2.4" } },
                Files = new[] { new ModListFile { Path = "EconomyOverhaul.dll", Hash = digest, Size = 42 } } };
            var row = new ModSetting { Guid = ModCatalog.EconomyOverhaulGuid, Section = "Wood plank", Key = "Join side by side", Value = "True" };
            var manifest = new ModManifestMsg { Features = live | retired, Mods = new[] { package }, Settings = new[] { row } };
            var wire = new NetDataWriter();
            manifest.Serialize(wire);
            var parsed = new ModManifestMsg();
            parsed.Deserialize(new NetDataReader(wire.CopyData()));
            var entry = parsed.Mods.Single();
            Check(parsed.Features == (live | retired) && entry.Plugins.Single().Guid == row.Guid &&
                entry.Plugins.Single().Version == "1.2.4" && entry.Complete && ModPathRules.Validate(entry) == null &&
                entry.Files.Single().Hash.SequenceEqual(digest), "archived bytes retain package, version, digest and all feature bits");
            var otherValue = new ModSetting { Guid = row.Guid, Section = row.Section, Key = row.Key, Value = "False" };
            var differences = ModCatalog.CompareSettings(parsed.Settings, new[] { otherValue });
            Check(differences.Count == 1 && differences[0].Host == "True" && differences[0].Local == "False" &&
                ModCatalog.DescribeSetting(differences[0]).Contains(row.Key), "existing configuration differences remain legible");
            Check(ModFeatures.ClassicEconomyOverhaul124 == retired &&
                ModCapabilityMap.ClampClientFlags(row.Guid, (ulong)(live | retired)) == live &&
                ModCapabilityMap.ClampClientFlags("other.unregistered.mod", (ulong)(live | retired)) == ModFeatures.None,
                "reserved flags do not grant an unknown package any economy functionality");
            Check(ModCatalog.IsEconomyOverhaul124("1.2.4.0") && !ModCatalog.IsEconomyOverhaul124("1.2.3") &&
                !ModCatalog.IsEconomyOverhaul124("1.2.5"), "loaded 1.2.4 recognizes its CLR revision only");
            Check(ModCatalog.SupportsEconomyAdapter("1.3.3") && ModCatalog.SupportsEconomyAdapter("1.3.3.0") &&
                ModCatalog.SupportsEconomyAdapter("1.3.3.1") && ModCatalog.SupportsEconomyAdapter("1.3.2") &&
                !ModCatalog.SupportsEconomyAdapter("") &&
                !ModCatalog.IsEconomyOverhaul124("1.3.3"), "adjacent versions can use the adapter without being treated as 1.2.4");
            // The leader repairs, wets and breaks cargo for everyone, so these settings are compared like Visible traders.
            foreach (string key in new[] { "Visible traders", "Enable water damage", "Water damage speed", "Drying speed",
                "Lantern drying as % covered", "Enable fragile cargo", "Planks needed", "Pole weight", "Tarp wearing" })
                Check(ModCatalog.SimulationSettings.Count(r => r.Guid == ModCatalog.EconomyOverhaulGuid && r.Key == key) == 1, "compared once: " + key);
            // Each mod has its own versions, so only this mod's rows may be asked about them.
            var economyRows = ModCatalog.SimulationSettings.Where(r => r.Guid == ModCatalog.EconomyOverhaulGuid).ToArray();
            Check(economyRows.Where(r => ModCatalog.RemovedSetting(r, new System.Version(1, 3, 3))).Single().Key == "Join side by side" &&
                !economyRows.Any(r => ModCatalog.RemovedSetting(r, new System.Version(1, 2, 4))), "only 1.3 lacks a setting");

            FishCatchMsg Buy(EoCargoPurchase purchase, out byte[] bytes)
            {
                var w = new NetDataWriter();
                new FishCatchMsg { RequestId = 5, PrefabIndex = 21, Purchased = true, CargoPurchase = purchase }.Serialize(w);
                var copy = new FishCatchMsg();
                var reader = new NetDataReader(bytes = w.CopyData());
                copy.Deserialize(reader);
                Check(reader.AvailableBytes == 0 && copy.Purchased && copy.PrefabIndex == 21, "cargo request length");
                return copy;
            }
            var paid = new EoCargoPurchase(70001, 2, 7, 0.05f);
            Check(Buy(paid, out var priced).CargoPurchase.Same(paid) && !Buy(default, out var plain).CargoPurchase.Recorded &&
                priced.Length == plain.Length + EoCargoPurchase.WireBytes, "a cargo request carries the price only when there is one");
            var response = new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Features = live | retired };
            wire = new NetDataWriter();
            response.Serialize(wire);
            var result = new ModSyncResultMsg();
            result.Deserialize(new NetDataReader(wire.CopyData()));
            Check(result.Features == (live | retired) && result.Decision == ModSyncDecision.Proceed,
                "historic replies remain decodable without restoring retired admission");
        }
    }
}
