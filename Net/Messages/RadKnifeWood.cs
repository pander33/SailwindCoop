using System;

namespace SailwindCoop.Net
{
    // Private semantics on the existing mod-world-operation envelope. No generic prefab
    // creation capability is granted by this registration.
    internal static class RadKnifeWood
    {
        internal const string Vendor = "com.raddude.radrefinements";
        internal const string Adapter = "com.pander33.sailwind.radknifewood";
        internal static readonly uint Mod = ModIdHasher.ComputeModId(Adapter);
        internal const uint Flag = 0x02000000u, Fingerprint = 0x14abd24eu;
        internal const int Wood = 71;
        internal static bool Matches(ModRegistrationRecord row) =>
            row != null && row.ModId == Mod && row.ModGuid == Adapter && row.ModVersion == "1.10.0" &&
            row.SchemaVersion == 1 && row.PrefabFingerprint == Fingerprint && row.Requirement == ModRequirementPolicy.ClientOptional &&
            (row.Flags & (Flag | ModWorldOperationWire.RegistrationFlag)) == (Flag | ModWorldOperationWire.RegistrationFlag);

        internal static bool Knife(int prefab) => prefab >= 370 && prefab <= 372;
        internal static bool Bottle(int prefab) => (prefab >= 10 && prefab <= 13) || prefab == 206 || prefab == 228;

        // Survey: 1.0.7 PrefabsDirectory -> exact SaveablePrefab + item type; vendor reads
        // Good.sizeDescription or ShipItem.name. Do not treat generic full freight, loose
        // tobacco, or wood #71/#282/#283 as empty containers. No names are sent by clients.
        internal static int Count(int prefab)
        {
            if (Bottle(prefab)) return 6;
            switch (prefab)
            {
                case 131: case 311: case 313: case 315: case 317: case 319:
                case 373: case 386: case 387: case 388: case 389: return 2;
                case 2: case 19: case 104: case 108: case 207: case 208: case 209:
                case 210: case 211: case 214: case 216: return 4;
                case 1: case 3: case 4: case 6: case 7: case 8: case 9:
                case 14: case 15: case 16: case 18: case 224: return 6;
                case 17: return 8;
                default: return 0;
            }
        }
    }
}
