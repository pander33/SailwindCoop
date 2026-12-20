using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.Sync
{
    internal readonly struct PrefabRegistryFingerprint
    {
        private readonly string _name;
        private readonly int _saveIndex;
        private readonly bool _hasShipItem;
        private readonly string _itemType, _saveType, _cargoType;
        private readonly int _category, _firewood;

        internal PrefabRegistryFingerprint(string name, string itemType, string saveType, string cargoType,
            int saveIndex, bool hasShipItem, int category, int firewood)
        {
            _name = name;
            _itemType = itemType;
            _saveType = saveType;
            _cargoType = cargoType;
            _saveIndex = saveIndex;
            _hasShipItem = hasShipItem;
            _category = category;
            _firewood = firewood;
        }

        // Old hosts and guests must keep advertising the identical raw Classic fingerprint.
        internal JoinWorldManifest.PrefabIdentity Identify(IReadOnlyList<string> sortedMeshes, HashAlgorithm hash)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(_name);
                writer.Write(_itemType);
                writer.Write(_saveType);
                writer.Write(_cargoType);
                writer.Write(_saveIndex);
                if (_hasShipItem)
                {
                    writer.Write(_category);
                    writer.Write(_firewood);
                }
                writer.Write(sortedMeshes.Count);
                foreach (string name in sortedMeshes) writer.Write(name);
                writer.Flush();
                stream.Position = 0;
                byte[] fingerprint = hash.ComputeHash(stream);
                Array.Resize(ref fingerprint, JoinWorldManifest.PrefabHashBytes);
                return new JoinWorldManifest.PrefabIdentity(_name, fingerprint);
            }
        }
    }

    // These are the legacy Classic fingerprint values from the same shipped Better Fishing
    // 1.7.2 templates. Freeze all complete hashes: a different slot, type, category, firewood
    // value, additional mesh or unknown spelling still fails rather than being normalized.
    // Slots 802 and 806-808 share the crate_tobacco mesh and can carry any of its five stock
    // runtime names: crate_tobacco, sealing nails, crate of spoon lures, crate of swimbait lures,
    // or crate of topwater lures.
    internal static class BetterFishingPrefabAliases
    {
        internal static readonly Version Version172 = new Version(1, 7, 2);
        internal static readonly Guid Module172 = new Guid("1158c116-ff6f-4aeb-9ac4-af57afcecc8f");
        internal const int AssemblyLength172 = 62976;
        internal const string AssemblySha256172 = "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3";
        internal const int ToolsBundleLength172 = 23089847;
        internal const string ToolsBundleSha256172 = "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E";

        private static readonly string[] SharedCrateMeshes =
        {
            "crate_tobacco",
            "sealing nails",
            "crate of spoon lures",
            "crate of swimbait lures",
            "crate of topwater lures",
        };

        private static readonly Dictionary<int, Rule> Rules = new Dictionary<int, Rule>
        {
            { 800, new Rule("empty crate", "EmptyCrate", 1096, 2, false,
                new[] { "big_crate", "empty crate" },
                new[] { "6764AA57FE4186655A33775EB3839434", "439328FB17F9F17A483EDAAFBDFDD44C" }) },
            { 802, new Rule("sealing nails", "SealingNails", 816, 1, true,
                SharedCrateMeshes,
                new[]
                {
                    "C78C5CE6A9A9060CB5DEFFB67CFCB41C",
                    "20074ED4E95257AB66AE3FBCA6A240AD",
                    "8F2478412A95EFF464386365E17D2164",
                    "5542172D669F22FA2E5848F184002710",
                    "630C3F4CB0245E30DF7EB00F510AF89E",
                }) },
            { 803, new Rule("spoon lure", "SpoonLure", 10892, 1, false,
                new[] { "flashy_spoon", "spoon lure" },
                new[] { "32DF2334F67C43BCC611904E1A0BB798", "7E36D66D140401E7F842F8C89A74DD2C" }) },
            { 804, new Rule("swimbait lure", "SwimbaitLure", 89257, 1, false,
                new[] { "input", "swimbait lure" },
                new[] { "9C1E3525802AEBC53644BDF4610E5FE1", "EB3D6A14B858404CC9000F4A4C285D1A" }) },
            { 805, new Rule("topwater lure", "TopwaterLure", 75650, 1, false,
                new[] { "lure2", "topwater lure" },
                new[] { "60BFECF6B82C8FC172B60E7874F5283B", "4E60673414309F4348E25BF9DDBD80C7" }) },
            { 806, new Rule("crate of spoon lures", "CrateSpoonLures", 816, 1, true,
                SharedCrateMeshes,
                new[]
                {
                    "0783739D4A680DF634995BA421B30C0A",
                    "5E7DADB2A86652116939BDE87A4F50AF",
                    "08CEA7F7F3C2DDA2E419475E57A0CFC1",
                    "C34F8BFCC45811C373AE938D795C3852",
                    "47F1D79407EBB21B3A07E74B92840D8B",
                }) },
            { 807, new Rule("crate of swimbait lures", "CrateSwimbaitLures", 816, 1, true,
                SharedCrateMeshes,
                new[]
                {
                    "5222DEAE0E4024F40DA83B5FBE7733B6",
                    "7C44A99CAF9C9A08F4569909832A47A6",
                    "D1B255000168402222F441EA6FA2B481",
                    "F1BA6D9D4D7307F288EEE2845E82F243",
                    "7A376104C0BC3E217063B40FC6146146",
                }) },
            { 808, new Rule("crate of topwater lures", "CrateTopwaterLures", 816, 1, true,
                SharedCrateMeshes,
                new[]
                {
                    "EBF78942B7176340E7EC87B678AE8F7E",
                    "56508B68AAE9E303422E07D7A6721907",
                    "C0950A2AA7AF2D5EEC472808C3D5096C",
                    "A78990CECE9003D5001603A163F68701",
                    "D6BC88BEC92D08B50DCFC32FBD05B83F",
                }) },
        };

        internal static bool IsKnownSlot(int index) => Rules.ContainsKey(index);
        internal static bool TryGet(int index, out Rule rule) => Rules.TryGetValue(index, out rule);

        internal readonly struct Rule
        {
            internal readonly string ItemsProperty;
            private readonly string _prefabName;
            private readonly string[] _meshes;
            private readonly bool _quad;
            private readonly int _vertices, _subMeshes;
            private readonly byte[][] _hashes;

            internal Rule(string prefabName, string itemsProperty, int vertices, int subMeshes, bool quad,
                string[] meshes, string[] hashes)
            {
                _prefabName = prefabName;
                ItemsProperty = itemsProperty;
                _vertices = vertices;
                _subMeshes = subMeshes;
                _quad = quad;
                _meshes = meshes;
                _hashes = new byte[hashes.Length][];
                for (int i = 0; i < hashes.Length; i++) _hashes[i] = FingerprintBytes(hashes[i]);
            }

            internal bool TryMatchRawPair(JoinWorldManifest.PrefabIdentity here, JoinWorldManifest.PrefabIdentity remote,
                out string expectedRootMesh)
            {
                expectedRootMesh = null;
                if (here.Name != _prefabName || remote.Name != _prefabName) return false;
                int hereIndex = FindHash(here.Hash);
                int remoteIndex = FindHash(remote.Hash);
                if (hereIndex < 0 || remoteIndex < 0 || hereIndex == remoteIndex) return false;
                expectedRootMesh = _meshes[hereIndex];
                return true;
            }

            internal bool MatchesTopology(string expectedRootMesh, string actualRootMesh, int vertices, int subMeshes,
                string actualLabelMesh)
                => Array.IndexOf(_meshes, expectedRootMesh) >= 0 && expectedRootMesh == actualRootMesh &&
                   vertices == _vertices && subMeshes == _subMeshes && (_quad ? actualLabelMesh == "Quad" : actualLabelMesh == null);

            private int FindHash(byte[] candidate)
            {
                for (int i = 0; i < _hashes.Length; i++)
                    if (ModCatalog.Equal(candidate, _hashes[i])) return i;
                return -1;
            }

            private static byte[] FingerprintBytes(string hash)
            {
                var bytes = new byte[JoinWorldManifest.PrefabHashBytes];
                for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hash.Substring(i * 2, 2), 16);
                return bytes;
            }
        }
    }
}
