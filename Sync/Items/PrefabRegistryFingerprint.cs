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

    // These are the two legacy Classic fingerprint values from the same shipped Better Fishing
    // 1.7.2 templates. Freeze both complete hashes: a different slot, type, category, firewood
    // value, additional mesh or unknown spelling still fails rather than being normalized.
    internal static class BetterFishingPrefabAliases
    {
        private static readonly Dictionary<int, Rule> Rules = new Dictionary<int, Rule>
        {
            { 800, new Rule("empty crate", "EmptyCrate", "big_crate", "empty crate", 1096, 2, false,
                "6764AA57FE4186655A33775EB3839434", "439328FB17F9F17A483EDAAFBDFDD44C") },
            { 802, new Rule("sealing nails", "SealingNails", "crate_tobacco", "sealing nails", 816, 1, true,
                "C78C5CE6A9A9060CB5DEFFB67CFCB41C", "20074ED4E95257AB66AE3FBCA6A240AD") },
            { 803, new Rule("spoon lure", "SpoonLure", "flashy_spoon", "spoon lure", 10892, 1, false,
                "32DF2334F67C43BCC611904E1A0BB798", "7E36D66D140401E7F842F8C89A74DD2C") },
            { 804, new Rule("swimbait lure", "SwimbaitLure", "input", "swimbait lure", 89257, 1, false,
                "9C1E3525802AEBC53644BDF4610E5FE1", "EB3D6A14B858404CC9000F4A4C285D1A") },
            { 805, new Rule("topwater lure", "TopwaterLure", "lure2", "topwater lure", 75650, 1, false,
                "60BFECF6B82C8FC172B60E7874F5283B", "4E60673414309F4348E25BF9DDBD80C7") },
            { 806, new Rule("crate of spoon lures", "CrateSpoonLures", "crate_tobacco", "sealing nails", 816, 1, true,
                "0783739D4A680DF634995BA421B30C0A", "5E7DADB2A86652116939BDE87A4F50AF") },
            { 807, new Rule("crate of swimbait lures", "CrateSwimbaitLures", "crate_tobacco", "sealing nails", 816, 1, true,
                "5222DEAE0E4024F40DA83B5FBE7733B6", "7C44A99CAF9C9A08F4569909832A47A6") },
            { 808, new Rule("crate of topwater lures", "CrateTopwaterLures", "crate_tobacco", "sealing nails", 816, 1, true,
                "EBF78942B7176340E7EC87B678AE8F7E", "56508B68AAE9E303422E07D7A6721907") },
        };

        internal static bool IsKnownSlot(int index) => Rules.ContainsKey(index);
        internal static bool TryGet(int index, out Rule rule) => Rules.TryGetValue(index, out rule);

        internal readonly struct Rule
        {
            internal readonly string ItemsProperty;
            private readonly string _prefabName, _firstMesh, _secondMesh;
            private readonly bool _quad;
            private readonly int _vertices, _subMeshes;
            private readonly byte[] _firstHash, _secondHash;

            internal Rule(string prefabName, string itemsProperty, string firstMesh, string secondMesh,
                int vertices, int subMeshes, bool quad, string firstHash, string secondHash)
            {
                _prefabName = prefabName;
                ItemsProperty = itemsProperty;
                _firstMesh = firstMesh;
                _secondMesh = secondMesh;
                _vertices = vertices;
                _subMeshes = subMeshes;
                _quad = quad;
                _firstHash = FingerprintBytes(firstHash);
                _secondHash = FingerprintBytes(secondHash);
            }

            internal bool TryMatchRawPair(JoinWorldManifest.PrefabIdentity here, JoinWorldManifest.PrefabIdentity remote,
                out string expectedRootMesh)
            {
                expectedRootMesh = null;
                if (here.Name != _prefabName || remote.Name != _prefabName) return false;
                if (ModCatalog.Equal(here.Hash, _firstHash) && ModCatalog.Equal(remote.Hash, _secondHash))
                    expectedRootMesh = _firstMesh;
                else if (ModCatalog.Equal(here.Hash, _secondHash) && ModCatalog.Equal(remote.Hash, _firstHash))
                    expectedRootMesh = _secondMesh;
                return expectedRootMesh != null;
            }

            internal bool MatchesTopology(string expectedRootMesh, string actualRootMesh, int vertices, int subMeshes,
                string actualLabelMesh)
                => (expectedRootMesh == _firstMesh || expectedRootMesh == _secondMesh) && expectedRootMesh == actualRootMesh &&
                   vertices == _vertices && subMeshes == _subMeshes && (_quad ? actualLabelMesh == "Quad" : actualLabelMesh == null);

            private static byte[] FingerprintBytes(string hash)
            {
                var bytes = new byte[JoinWorldManifest.PrefabHashBytes];
                for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hash.Substring(i * 2, 2), 16);
                return bytes;
            }
        }
    }
}
