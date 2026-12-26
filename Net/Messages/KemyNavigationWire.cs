using System;

namespace SailwindCoop.Net
{
    // One audited release, not a generic allow-list for native slots 830-832.
    // These flags live in existing mod-specific registration/negotiation fields.
    internal static class KemyNavigationWire
    {
        internal const string Guid = "com.larsonlogistics.sailwind.navsuite", Version = "1.0.0";
        internal const string DllSha256 = "3E9077E5E86D136FE4EB50BBFEF005E93A16724CA2289C3B1FF3254C6D51D7F5";
        internal const string BundleSha256 = "5BAEDBCE0E62A68B6295BEA8683D111F8765A62445E12E90462014FF286AFC31";
        internal const int FirstPrefab = 830, LastPrefab = 832;
        internal const uint Flag = 0x40000u;
        internal const ushort Schema = 1;
        internal static readonly uint ModId = ModIdHasher.ComputeModId(Guid);
        internal static bool IsPrefab(int id) => id >= FirstPrefab && id <= LastPrefab;
        // The adapter, not BepInEx version metadata alone, attests BOTH full digests and ALL live bindings.
        internal static ModRegistrationRecord ProvenRegistration() => new ModRegistrationRecord
        {
            ModGuid = Guid, DisplayName = "Kemy's Navigation Tools", ModId = ModId, ModVersion = Version,
            SchemaVersion = Schema, Requirement = ModRequirementPolicy.ClientOptional,
            ConfigFingerprint = 0x3E9077E5u, PrefabFingerprint = 0x5BAEDBCEu, Flags = Flag,
        };
        internal static bool Matches(ModRegistrationRecord row) =>
            row != null && row.ModId == ModId && string.Equals(row.ModGuid, Guid, StringComparison.OrdinalIgnoreCase) &&
            row.ModVersion == Version && row.SchemaVersion == Schema && row.Requirement == ModRequirementPolicy.ClientOptional &&
            row.ConfigFingerprint == 0x3E9077E5u && row.PrefabFingerprint == 0x5BAEDBCEu && (row.Flags & Flag) != 0;
        internal static bool AllowsImport(NegotiatedModApiEntry[] entries) => entries != null &&
            Array.Exists(entries, row => row != null && row.ModId == ModId && row.SchemaVersion == Schema &&
                (row.NegotiatedFlags & (Flag | 0x100u | 0x200u)) == (Flag | 0x100u));
    }
}
