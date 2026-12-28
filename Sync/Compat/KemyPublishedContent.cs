using System.IO;

namespace SailwindCoop.Sync
{
    internal static class KemyPublishedContent
    {
        private const string BundleName = "kemyfurnitureassets";

        internal static bool MatchesSiblingBundle(string dllPath)
        {
            if (string.IsNullOrEmpty(dllPath)) return false;
            string folder = Path.GetDirectoryName(Path.GetFullPath(dllPath));
            if (folder == null) return false;
            string bundle = Path.Combine(folder, BundleName);
            return File.Exists(bundle) && new FileInfo(bundle).Length > 0;
        }

        internal const int AllPrefabBits = 0b1111;

        internal static int PrefabBit(int prefab)
        {
            switch (prefab)
            {
                case 488: return 1;
                case 496: return 2;
                case 497: return 4;
                case 498: return 8;
                default: return 0;
            }
        }

        internal static bool CanAdvertise(bool exactContent, bool sinkReady, bool portableReady) =>
            exactContent && sinkReady && portableReady;
    }
}
