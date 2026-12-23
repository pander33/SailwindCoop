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
