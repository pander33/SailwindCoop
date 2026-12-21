#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Detached canonical description using ordinary manifest serialization:
    // neither the original packet nor a send/receipt, verified identity, or
    // approval decision. Capture on the serialized pump before any receiver
    // mutation; the DTO and snapshot must not be concurrently modified. The
    // immutable retained copy is capped at 16 KiB, not the writer allocation.
    // A real producer must independently associate its exact live lease and
    // physical server peer before observing the actual signed ordinary send.
    internal sealed class EmbeddedUnityOfferDescriptor
    {
        private const int MaxSettings = 16, MaxApis = 8, MaxEncodedBytes = 16 * 1024;
        private readonly byte[] _encoded;

        private EmbeddedUnityOfferDescriptor(byte[] encoded) => _encoded = encoded;

        // Only the exact Entries attached to the candidate's approved snapshot
        // may describe the ordinary server's prospective offer.
        internal static EmbeddedUnityOfferDescriptor CaptureApprovedOfferDescription(
            ServerModCatalogSnapshot original, ModManifestMsg offer, string witness) =>
            original != null && offer != null && ReferenceEquals(original.Entries, offer.Mods)
                ? CaptureComparableDescription(offer, witness) : null;

        // Capture at raw delivery, before the ordinary client's compare can edit
        // metadata on the incoming manifest. It still needs the actual clean
        // comparison result from the corresponding live client ticket.
        internal static EmbeddedUnityOfferDescriptor CaptureComparableDescription(ModManifestMsg offer, string witness)
        {
            if (offer == null || offer.FilesOffered ||
                !EmbeddedUnityManifestQa.MatchesApprovedWitnessEntries(offer.Mods, witness) ||
                !Bounded(offer.Mods[0].Plugins[0].Name, ModLimits.MaxTextChars) ||
                offer.Settings == null || offer.Settings.Length > Math.Min(MaxSettings, ModLimits.MaxSettings) ||
                offer.HostModApis == null || offer.HostModApis.Length > Math.Min(MaxApis, HelloExtMsg.MaxClientModApis)) return null;

            foreach (var setting in offer.Settings)
                if (setting == null || !Bounded(setting.Guid, ModLimits.MaxTextChars) ||
                    !Bounded(setting.Section, ModLimits.MaxTextChars) || !Bounded(setting.Key, ModLimits.MaxTextChars) ||
                    !Bounded(setting.Value, ModLimits.MaxTextChars)) return null;
            foreach (var api in offer.HostModApis)
                if (api == null || (byte)api.Requirement > (byte)ModRequirementPolicy.WorldCritical ||
                    !Bounded(api.ModGuid, ModIdHasher.MaxGuidChars) ||
                    !Bounded(api.DisplayName, ModIdHasher.MaxDisplayNameChars) ||
                    !Bounded(api.ModVersion, ModIdHasher.MaxModVersionChars)) return null;

            try
            {
                // Use the ordinary serializer and a fresh writer. A detached
                // copy never aliases a mutable packet or the shared send buffer.
                byte[] encoded = Protocol.Write(offer).CopyData();
                return encoded.Length <= MaxEncodedBytes ? new EmbeddedUnityOfferDescriptor(encoded) : null;
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidDataException || e is InvalidOperationException)
            {
                return null;
            }
        }

        private static bool Bounded(string value, int length) => value == null || value.Length <= length;

        internal bool SameDescription(EmbeddedUnityOfferDescriptor other) =>
            other != null && MatchesSerialized(other._encoded, other._encoded.Length);

        internal bool MatchesSerialized(byte[] bytes, int length)
        {
            if (bytes == null || length != _encoded.Length || length > bytes.Length) return false;
            for (int i = 0; i < length; i++)
                if (_encoded[i] != bytes[i]) return false;
            return true;
        }
    }
}
#endif
