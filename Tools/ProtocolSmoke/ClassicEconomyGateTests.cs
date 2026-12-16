using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace ProtocolSmoke
{
    internal static class ClassicEconomyGateTests
    {
        internal static void Run(List<string> failures)
        {
            void Check(bool success, string scenario)
            {
                if (!success) failures.Add("Classic Economy Overhaul: " + scenario);
            }

            var package = new ModEntry { Folder = "EconomyOverhaul", Complete = true };
            package.Plugins = new[] { new ModPlugin { Guid = ModCatalog.ClassicEconomyGuid, Version = "1.2.4" } };
            package.Files = new[] { new ModListFile { Path = "EconomyOverhaul.dll", Hash = new byte[ModLimits.HashBytes], Size = 42 } };

            string build = "1.2.4 " + new string('A', 64);
            List<ModSetting> Settings() => ModCatalog.ClassicEconomySettings.Select(rule =>
                new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "True" }).ToList();
            // EO 1.2.4 binds this shared plank/pole switch under Wood plank, not Wood pole.
            Check(ModCatalog.ClassicEconomySettings.Any(r => r.Key == "Join side by side" && r.Section == "Wood plank"),
                "Join side by side must match EO Settings.Bind");
            var hostSettings = Settings();
            hostSettings.Add(new ModSetting { Guid = ModCatalog.ClassicEconomyGuid, Section = ModCatalog.ClassicEconomySection,
                Key = ModCatalog.ClassicEconomyBuildKey, Value = build });
            Check(ModCatalog.SimulationSettings.Length + hostSettings.Count < ModLimits.MaxSettings,
                "required settings no longer fit in the manifest");

            var supported = ModCatalog.ClassicEconomyFeatures;
            var manifest = new ModManifestMsg { Mods = new[] { package }, Features = supported, Settings = hostSettings.ToArray() };
            var wire = new NetDataWriter();
            manifest.Serialize(wire);
            var parsed = new ModManifestMsg();
            parsed.Deserialize(new NetDataReader(wire.CopyData()));

            string Problem(ModFeatures features, bool lists124, bool local124, bool localAdapterReady, string localBuild,
                IEnumerable<ModSetting> localSettings) => ModCatalog.ClassicEconomyProblem(features, lists124, local124,
                    localAdapterReady, localBuild, parsed.Settings, localSettings);

            Check(ModCatalog.ManifestHasClassicEconomy(parsed.Mods) && parsed.Features == supported &&
                  Problem(parsed.Features, true, true, true, build, Settings()) == null,
                "matching metadata and settings should admit");
            Check(Problem(parsed.Features, true, true, true, build + "different", Settings()) != null,
                "same release label but different DLL must not admit");
            foreach (var rule in ModCatalog.ClassicEconomySettings)
            {
                var wrong = Settings();
                wrong.Single(s => s.Key == rule.Key && s.Section == rule.Section).Value = "False";
                Check(Problem(supported, true, true, true, build, wrong)?.Contains(rule.Key) == true,
                    "mismatch did not name setting " + rule.Key);
            }
            var missing = Settings();
            missing.RemoveAt(0);
            Check(Problem(supported, true, true, true, build, missing) != null,
                "missing critical setting admitted");
            Check(Problem(supported, true, true, false, build, Settings()) != null &&
                  Problem(supported & ~ModFeatures.SharedMarkets, true, true, true, build, Settings()) != null,
                "an absent adapter or advertised market feature admitted");
            Check(Problem(supported, true, false, false, null, null) != null &&
                  Problem(ModFeatures.None, false, true, true, build, Settings()) != null,
                "mixed vanilla/1.2.4 worlds must fail in either direction");
            Check(Problem(supported & ~ModFeatures.ClassicEconomyOverhaul124, true, true, true, build, Settings()) != null,
                "a legacy co-op host offering 1.2.4 cannot establish the new contract");
            Check(Problem(ModFeatures.None, false, false, false, null, null) == null &&
                  Problem(ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets, false, false, false, null, null) == null,
                "vanilla and older EO keep their existing admission");
            Check(ModCatalog.IsClassicEconomyVersion("1.2.4.0") && !ModCatalog.IsClassicEconomyVersion("1.2.3") &&
                  !ModCatalog.IsClassicEconomyVersion("1.2.5"), "gate must not apply to other EO releases");

            var ack = new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Features = supported };
            wire = new NetDataWriter();
            ack.Serialize(wire);
            var response = new ModSyncResultMsg();
            response.Deserialize(new NetDataReader(wire.CopyData()));
            Check(ModCatalog.CanAcceptClassicEconomyGuest(response.Features) &&
                  !ModCatalog.CanAcceptClassicEconomyGuest(response.Features & ~ModFeatures.ClassicEconomyOverhaul124) &&
                  !ModCatalog.CanAcceptClassicEconomyGuest(response.Features & ~ModFeatures.EconomyTradeSales),
                "host must require strict acknowledgement and live economy features");

            var matching = new[] { new ModDiff { Entry = parsed.Mods[0], Kind = ModDiffKind.Same } };
            Check(ModCatalog.ClassicEconomyPackageProblem(matching) == null,
                "complete verified mod manifest should admit");
            Check(ModCatalog.ClassicEconomyPackageProblem(Array.Empty<ModDiff>()) != null,
                "missing EO manifest package admitted");
            matching[0].Kind = ModDiffKind.Different;
            Check(ModCatalog.ClassicEconomyPackageProblem(matching) != null,
                "different EO manifest package admitted");
            matching[0].Kind = ModDiffKind.Same;
            matching[0].Entry.Complete = false;
            Check(ModCatalog.ClassicEconomyPackageProblem(matching) != null,
                "incomplete EO manifest package admitted");
        }
    }
}
