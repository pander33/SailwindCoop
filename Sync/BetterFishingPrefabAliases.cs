using System;

namespace SailwindCoop.Sync
{
    // BetterFishing 1.7.2's stock tools can expose multiple runtime names for the same shared mesh
    // when AddShopItems.MakeShopItem accesses MeshFilter.mesh on loaded prefabs (in particular, slots
    // 802 and 806-808 share the single crate_tobacco mesh, which adopts the last small crate loaded at
    // Gold Rock City, Dragon Cliffs, Fort Aestrin, or Oasis/Happy Bay/Fire Fish Town).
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
            internal readonly byte[][] ValidHashes;
            internal readonly int Vertices, SubMeshes;
            internal readonly bool Label;

            internal KnownPrefab(string name, string property, int vertices, int subMeshes, bool label,
                params string[] validHashes)
            {
                Name = name;
                Property = property;
                Vertices = vertices;
                SubMeshes = subMeshes;
                Label = label;
                ValidHashes = new byte[validHashes.Length][];
                for (int i = 0; i < validHashes.Length; i++)
                    ValidHashes[i] = DecodeHash(validHashes[i]);
            }

            internal int IndexOf(byte[] hash)
            {
                for (int i = 0; i < ValidHashes.Length; i++)
                    if (ModCatalog.Equal(hash, ValidHashes[i])) return i;
                return -1;
            }
        }

        // Slots 800 and 802–808. Each hash binds the exact prefab name, component types, save index,
        // category, firewood amount, and complete mesh-name list. Slots 802 and 806–808 share the
        // crate_tobacco mesh and can carry any of its five stock spellings: crate_tobacco, sealing nails,
        // crate of spoon lures, crate of swimbait lures, or crate of topwater lures.
        private static readonly KnownPrefab[] Prefabs =
        {
            new KnownPrefab("empty crate", "EmptyCrate", 1096, 2, false,
                "6764AA57FE4186655A33775EB3839434",
                "439328FB17F9F17A483EDAAFBDFDD44C"),
            new KnownPrefab("sealing nails", "SealingNails", 816, 1, true,
                "C78C5CE6A9A9060CB5DEFFB67CFCB41C",
                "20074ED4E95257AB66AE3FBCA6A240AD",
                "8F2478412A95EFF464386365E17D2164",
                "5542172D669F22FA2E5848F184002710",
                "630C3F4CB0245E30DF7EB00F510AF89E"),
            new KnownPrefab("spoon lure", "SpoonLure", 10892, 1, false,
                "32DF2334F67C43BCC611904E1A0BB798",
                "7E36D66D140401E7F842F8C89A74DD2C"),
            new KnownPrefab("swimbait lure", "SwimbaitLure", 89257, 1, false,
                "9C1E3525802AEBC53644BDF4610E5FE1",
                "EB3D6A14B858404CC9000F4A4C285D1A"),
            new KnownPrefab("topwater lure", "TopwaterLure", 75650, 1, false,
                "60BFECF6B82C8FC172B60E7874F5283B",
                "4E60673414309F4348E25BF9DDBD80C7"),
            new KnownPrefab("crate of spoon lures", "CrateSpoonLures", 816, 1, true,
                "0783739D4A680DF634995BA421B30C0A",
                "5E7DADB2A86652116939BDE87A4F50AF",
                "08CEA7F7F3C2DDA2E419475E57A0CFC1",
                "C34F8BFCC45811C373AE938D795C3852",
                "47F1D79407EBB21B3A07E74B92840D8B"),
            new KnownPrefab("crate of swimbait lures", "CrateSwimbaitLures", 816, 1, true,
                "5222DEAE0E4024F40DA83B5FBE7733B6",
                "7C44A99CAF9C9A08F4569909832A47A6",
                "D1B255000168402222F441EA6FA2B481",
                "F1BA6D9D4D7307F288EEE2845E82F243",
                "7A376104C0BC3E217063B40FC6146146"),
            new KnownPrefab("crate of topwater lures", "CrateTopwaterLures", 816, 1, true,
                "EBF78942B7176340E7EC87B678AE8F7E",
                "56508B68AAE9E303422E07D7A6721907",
                "C0950A2AA7AF2D5EEC472808C3D5096C",
                "A78990CECE9003D5001603A163F68701",
                "D6BC88BEC92D08B50DCFC32FBD05B83F"),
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

            int localVariant = known.IndexOf(local.Hash);
            int hostVariant = known.IndexOf(host.Hash);
            if (localVariant < 0 || hostVariant < 0 || localVariant == hostVariant)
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
