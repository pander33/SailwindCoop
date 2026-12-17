using System;

namespace SailwindCoop.Sync
{
    // BetterFishing 1.7.2's stock tools can expose two names for the same shared mesh.
    // These are exact complete original fingerprints, not aliases for arbitrary meshes or items.
    internal static class BetterFishingPrefabAliases
    {
        internal static readonly Version Version172 = new Version(1, 7, 2);
        internal static readonly Guid Module172 = new Guid("1158c116-ff6f-4aeb-9ac4-af57afcecc8f");
        internal const int AssemblyLength172 = 62976;
        internal const string AssemblySha256172 = "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3";
        internal const int ToolsBundleLength172 = 23089847;
        internal const string ToolsBundleSha256172 = "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E";

        private sealed class KnownPrefab
        {
            internal readonly string Name, Property;
            internal readonly byte[] BundleHash, RuntimeHash;
            internal readonly int Vertices, SubMeshes;
            internal readonly bool Label;

            internal KnownPrefab(string name, string property, string bundleHash, string runtimeHash,
                int vertices, int subMeshes = 1, bool label = false)
            {
                Name = name;
                Property = property;
                BundleHash = DecodeHash(bundleHash);
                RuntimeHash = DecodeHash(runtimeHash);
                Vertices = vertices;
                SubMeshes = subMeshes;
                Label = label;
            }
        }

        // Slots 800 and 802–808. The hash still binds the exact prefab name, component
        // types, save index, category, firewood amount, and complete mesh-name list.
        private static readonly KnownPrefab[] Prefabs =
        {
            new KnownPrefab("empty crate", "EmptyCrate", "6764AA57FE4186655A33775EB3839434",
                "439328FB17F9F17A483EDAAFBDFDD44C", 1096, 2),
            new KnownPrefab("sealing nails", "SealingNails", "C78C5CE6A9A9060CB5DEFFB67CFCB41C",
                "20074ED4E95257AB66AE3FBCA6A240AD", 816, label: true),
            new KnownPrefab("spoon lure", "SpoonLure", "32DF2334F67C43BCC611904E1A0BB798",
                "7E36D66D140401E7F842F8C89A74DD2C", 10892),
            new KnownPrefab("swimbait lure", "SwimbaitLure", "9C1E3525802AEBC53644BDF4610E5FE1",
                "EB3D6A14B858404CC9000F4A4C285D1A", 89257),
            new KnownPrefab("topwater lure", "TopwaterLure", "60BFECF6B82C8FC172B60E7874F5283B",
                "4E60673414309F4348E25BF9DDBD80C7", 75650),
            new KnownPrefab("crate of spoon lures", "CrateSpoonLures", "0783739D4A680DF634995BA421B30C0A",
                "5E7DADB2A86652116939BDE87A4F50AF", 816, label: true),
            new KnownPrefab("crate of swimbait lures", "CrateSwimbaitLures", "5222DEAE0E4024F40DA83B5FBE7733B6",
                "7C44A99CAF9C9A08F4569909832A47A6", 816, label: true),
            new KnownPrefab("crate of topwater lures", "CrateTopwaterLures", "EBF78942B7176340E7EC87B678AE8F7E",
                "56508B68AAE9E303422E07D7A6721907", 816, label: true),
        };

        internal static bool IsCandidateSlot(int slot) => slot == 800 || (slot >= 802 && slot <= 808);

        private static KnownPrefab Find(int slot) => IsCandidateSlot(slot) ? Prefabs[slot == 800 ? 0 : slot - 801] : null;

        internal static bool HasLabel(int slot) => Find(slot)?.Label == true;

        internal static bool MatchesRootMeshShape(int slot, int vertices, int subMeshes)
        {
            var known = Find(slot);
            return known != null && known.Vertices == vertices && known.SubMeshes == subMeshes;
        }

        internal static bool MatchesOtherMeshNames(int slot, JoinWorldManifest.PrefabIdentity local,
            JoinWorldManifest.PrefabIdentity host, out string registration)
        {
            registration = null;
            var known = Find(slot);
            if (known == null || !string.Equals(known.Name, host.Name, StringComparison.Ordinal) ||
                !string.Equals(known.Name, local.Name, StringComparison.Ordinal))
                return false;

            if (!(ModCatalog.Equal(local.Hash, known.BundleHash) && ModCatalog.Equal(host.Hash, known.RuntimeHash)) &&
                !(ModCatalog.Equal(local.Hash, known.RuntimeHash) && ModCatalog.Equal(host.Hash, known.BundleHash)))
                return false;
            registration = known.Property;
            return true;
        }

        private static byte[] DecodeHash(string value)
        {
            var bytes = new byte[JoinWorldManifest.PrefabHashBytes];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(value.Substring(i * 2, 2), 16);
            return bytes;
        }
    }
}
