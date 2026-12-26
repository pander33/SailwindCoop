using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // The entire old public Flags word was plugin metadata. Reading a names-only SMC3
        // fingerprint with today's flag mask cannot establish what those numbers meant.
        // Leave SMC3 byte-compatible, and witness only NEW, independently negotiated pins.
        private bool NeedsNativeWitness(ModRegistrationRecord row) => row != null && row.PrefabFingerprint != 0 &&
            !IsWorldContentRegistration(row) && !ModConsumable.IsCompatible(row) && !KemyNavigationWire.Matches(row) &&
            !SwapLureWire.IsCompatible(row) && !SealCrateWire.IsCompatible(row);

        private static string NativeWitnessKey(uint id) => "compat:native_catalog_v1:" + id.ToString("x8");

        private static byte[] NativeWitness(ModRegistrationRecord pin)
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream,Encoding.UTF8,true);
            w.Write(0x31434d4eu); // NMC1
            w.Write(ModIdHasher.NormalizeGuid(pin.ModGuid)); w.Write(pin.ModVersion ?? "");
            w.Write(pin.ModId); w.Write(pin.SchemaVersion); w.Write((byte)pin.Requirement);
            w.Write(pin.ConfigFingerprint); w.Write(pin.PrefabFingerprint); w.Write(pin.Flags);
            w.Flush(); return stream.ToArray();
        }

        private bool OpaqueNativePin(ModRegistrationRecord pin) => NeedsNativeWitness(pin) &&
            (!_db.Sidecars.TryGetValue(NativeWitnessKey(pin.ModId),out var proof) ||
             proof == null || !proof.SequenceEqual(NativeWitness(pin)));
    }
}
