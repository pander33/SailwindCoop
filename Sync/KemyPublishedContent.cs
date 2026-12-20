using System;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.Sync
{
    internal static class KemyPublishedContent
    {
        private const long BundleBytes = 17212675;
        private const string BundleName = "kemyfurnitureassets";
        private const string BundleDigest = "4471802817C08DAEC3BEEEF0D5A540F3353EBDBE2494D730791942943A321334";

        internal static bool MatchesSiblingBundle(string dllPath)
        {
            if (string.IsNullOrEmpty(dllPath)) return false;
            string folder = Path.GetDirectoryName(Path.GetFullPath(dllPath));
            if (folder == null) return false;
            string bundle = Path.Combine(folder, BundleName);
            if (!File.Exists(bundle)) return false;
            using (var stream = File.OpenRead(bundle))
            {
                if (stream.Length != BundleBytes) return false;
                using (var digest = SHA256.Create())
                    return BitConverter.ToString(digest.ComputeHash(stream)).Replace("-", "") == BundleDigest;
            }
        }

        internal static bool CanAdvertise(bool exactContent, bool sinkReady, bool portableReady) =>
            exactContent && sinkReady && portableReady;
    }
}
