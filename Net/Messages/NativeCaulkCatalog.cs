using System;

namespace SailwindCoop.Net
{
    // CAP11 is a compatibility declaration for caulking only, not a permission to alter a hull.
    // The host still derives the actor, checks the held item, lease and generation, and commits both deltas.
    internal static class NativeCaulkCatalog
    {
        internal const int OakumPrefab = 166;
        // SHA-256 of the UTF-8 header sailwind.native-caulk.v1 + LF, native shape id + LF,
        // and LF-terminated Caulk rows from NativeGameplayAssets.v1.txt, in survey order.
        internal const string ContractDigest = "11982792d0cdb4f002b32164e880251effb1fea56bebdb9a9554bc92a74243b9";

        // Pre-contract CAP11 named the 1.0.4 assembly + level24 + globalgamemanagers.assets
        // + sharedassets1.assets pins (not an alias for the new shape on another release).
        internal const string Legacy104PrefabDigest = "4e998153631792491342d9e807c6874a852b52edbd21a44b805ae96e37bb932f";
        internal const string Legacy104Digest = "acf8ecc392ee569082b3f0ed482da552a4a7410fada311fc7552e72373af3218";

        internal static bool Matches(string version, string digest) =>
            (string.Equals(digest, ContractDigest, StringComparison.OrdinalIgnoreCase) && SailwindBuildProfile.IsNativePatchFamily(version)) ||
            (string.Equals(digest, Legacy104Digest, StringComparison.OrdinalIgnoreCase) && version == "1.0.4");
    }
}
