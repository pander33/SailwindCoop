using System;

namespace SailwindCoop.Net
{
    public sealed class ClientPrefabGroup
    {
        public string OwnerGuid = "", OwnerName = "", SampleItemName = "";
        public ulong CatalogDigest;
        public ushort[] PrefabIndices = Array.Empty<ushort>();
    }
}
