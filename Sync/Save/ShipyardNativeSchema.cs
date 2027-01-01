using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // SE 0.13.1 ConvertSave uses ONE save-wide schema for native mast heights and part
    // positions. LoadSailConfig decodes the extended fields with EACH boat's own trailer.
    // These are independent. Compare the original layout before reusing its global schema.
    internal static class ShipyardNativeSchema
    {
        private const string Guid = ShipyardExpansionRig.Guid;
        private const string Evidence = ShipyardRigGeneration.ProofPrefix;
        private const string Sails = "SEboatSails.";
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SaveContainer,object> LocalDonors = new System.Runtime.CompilerServices.ConditionalWeakTable<SaveContainer,object>();
        private static string Key(int id) => id.ToString(CultureInfo.InvariantCulture);
        private static string Digest(string value) => ShipyardRigGeneration.Digest(value);

        // A headless neutral marker can fall back to a snapshot of THIS client's scene. It is not
        // the world's original source. Strip only SE data on a detached dictionary, never in GameState.
        internal static void MarkLocalDonor(SaveContainer image)
        {
            if (image == null) return;
            if (image.modData != null)
            {
                var copy = new Dictionary<string,string>(image.modData, StringComparer.Ordinal);
                foreach (string key in copy.Keys.Where(IsManaged).ToArray()) copy.Remove(key);
                image.modData = copy;
            }
            LocalDonors.GetValue(image, _ => new object());
        }

        internal static bool IsManaged(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key == Guid || key.StartsWith(Sails, StringComparison.Ordinal) || key.StartsWith(Evidence, StringComparison.Ordinal)) return true;
            if (!key.StartsWith(Guid + ".", StringComparison.Ordinal)) return false;
            string suffix = key.EndsWith(".partCounts", StringComparison.Ordinal) ? ".partCounts"
                : key.EndsWith(".partCount", StringComparison.Ordinal) ? ".partCount" : null;
            return suffix != null && key.Length > Guid.Length + 1 + suffix.Length &&
                int.TryParse(key.Substring(Guid.Length + 1, key.Length - Guid.Length - 1 - suffix.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index > 0 && index < ushort.MaxValue;
        }

        private static string Global(IDictionary<string,string> data)
        {
            if (data == null || !data.TryGetValue(Guid, out string value)) return null;
            if (!ShipyardExpansionSave.IsNativeVersion(value))
                throw new InvalidDataException("Invalid Shipyard Expansion native save version; the original save was not changed.");
            return value;
        }

        private static void CopyCounts(IDictionary<string,string> from, Dictionary<string,string> to, string id)
        {
            foreach (string suffix in new[] { ".partCount", ".partCounts" })
            {
                string key = Guid + "." + id + suffix;
                if (from == null || !from.TryGetValue(key, out string value)) continue;
                // Vendor writes comma-separated nonnegative option counts, usually with a trailing comma.
                if (value == null || value.Length > 4096) throw InvalidCounts(id);
                var fields = value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > Net.VesselManifestDto.MaxParts ||
                    (suffix == ".partCount" && (fields.Length != 1 || value.IndexOf(',') >= 0)) ||
                    fields.Any(s => !int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 0))
                    throw InvalidCounts(id);
                to[key] = value;
            }
        }
        private static InvalidDataException InvalidCounts(string id) =>
            new InvalidDataException("Invalid Shipyard Expansion part counts on ship #" + id + "; the original save was not changed.");

        // Neutral guest templates do not carry the original mod dictionary. Keep only the vendor's
        // typed version/counts and a comparison digest, never the owner's arbitrary source values.
        internal static void CopyNativeForFirstLoad(SaveContainer source, Dictionary<string,string> target)
        {
            if (source?.modData == null || source.savedObjects == null) return;
            string version = Global(source.modData);
            if (version != null) target[Guid] = version;
            foreach (var row in source.savedObjects)
            {
                if (row?.customization == null || row.sceneIndex <= 0 || row.sceneIndex >= ushort.MaxValue) continue;
                string id = Key(row.sceneIndex);
                source.modData.TryGetValue(Sails + id, out string extended);
                if (version == null && string.IsNullOrEmpty(extended)) continue;
                // The neutralizer clears ownership on every template row: preserve positive proof that
                // a particular row really was an unused showroom, not an omitted/stored player's vessel.
                target[Evidence + id] = (row.extraSetting ? "o:" : "u:") + Digest(extended);
                CopyCounts(source.modData, target, id);
            }
        }

        private static bool SameNativeLayout(SaveBoatCustomizationData original, VesselRecord vessel)
        {
            if (original == null) return false;
            if ((original.partActiveOptions?.Count ?? 0) != (vessel.PartLayout?.Length ?? 0) ||
                (original.sails?.Count ?? 0) != (vessel.Sails?.Length ?? 0)) return false;
            for (int i = 0; i < (original.partActiveOptions?.Count ?? 0); i++)
                if (original.partActiveOptions[i] != vessel.PartLayout[i]) return false;
            for (int i = 0; i < (original.sails?.Count ?? 0); i++)
            {
                var old = original.sails[i]; var now = vessel.Sails[i];
                if (old == null || now == null || old.prefabIndex != now.Prefab || old.mastIndex != now.Mast ||
                    !old.installHeight.Equals(now.Height)) return false;
            }
            return true;
        }

        internal static HashSet<int> Resolve(SaveContainer image, IEnumerable<VesselRecord> vessels, bool joining, string installed,
            Dictionary<string,string> importedSource)
        {
            var data = image.modData;
            var source = importedSource ?? data;
            string sourceVersion = Global(source);
            var original = new Dictionary<int, SaveBoatCustomizationData>();
            if (!LocalDonors.TryGetValue(image, out _) && image.savedObjects != null)
                foreach (var row in image.savedObjects)
                    if (row?.customization != null && row.sceneIndex > 0)
                        original[row.sceneIndex] = original.ContainsKey(row.sceneIndex) ? null : row.customization;
            var requirements = new List<KeyValuePair<string,bool>>();
            var copiedCounts = new Dictionary<string,string>();
            var discardedCounts = new HashSet<string>();
            var represented = new HashSet<int>();
            var keepOriginalParts = new HashSet<int>();
            var defaults = new HashSet<int>();
            if (vessels != null)
                foreach (var vessel in vessels)
                {
                    if (vessel != null) represented.Add(vessel.IsDynamicClone ? vessel.BoatIndex : vessel.PrefabIndex);
                    if (vessel == null || (!vessel.HasCustomRig && (vessel.PartLayout?.Length ?? 0) == 0)) continue;
                    bool tagged = ShipyardExpansionSave.TryReadRigVersion(vessel.ModRig, out _);
                    // The native guard later proves a registered nonstock clone's actual layout and zero
                    // migration delta, or aborts this temporary join. A legacy nonempty extended body
                    // without a trailer still depends on the global version to decode its fields.
                    if (joining && installed == "0.13.1" && vessel.IsDynamicClone && vessel.HasCustomRig &&
                        (tagged || string.IsNullOrEmpty(vessel.ModRig))) continue;
                    int scene = vessel.IsDynamicClone ? vessel.BoatIndex : vessel.PrefabIndex;
                    string id = Key(scene), rig = vessel.ModRig ?? "";
                    bool hasSourceRig = source.TryGetValue(Sails + id, out string sourceRig);
                    bool hasProof = data.TryGetValue(Evidence + id, out string fingerprint);
                    if (hasProof && fingerprint != null && (fingerprint.StartsWith("u:", StringComparison.Ordinal) ||
                        fingerprint.StartsWith("o:", StringComparison.Ordinal))) fingerprint = fingerprint.Substring(2);
                    bool ownSource = !vessel.IsDynamicClone && original.TryGetValue(scene, out var saved) && SameNativeLayout(saved, vessel) &&
                        (hasProof ? string.Equals(fingerprint, Digest(rig), StringComparison.Ordinal)
                            : (sourceVersion != null || hasSourceRig) && string.Equals(sourceRig ?? "", rig, StringComparison.Ordinal));
                    if (!vessel.HasCustomRig && !ownSource) continue; // unproven bare/factory parts do not establish a version
                    if (ownSource)
                    {
                        CopyCounts(source, copiedCounts, id);
                        if (joining && installed == ShipyardRigGeneration.Current && sourceVersion != installed)
                            keepOriginalParts.Add(scene);
                    }
                    else
                    {
                        // Counts describe the source parts, not a later refit/new generation occupying this index.
                        discardedCounts.Add(Guid + "." + id + ".partCount");
                        discardedCounts.Add(Guid + "." + id + ".partCounts");
                    }
                    requirements.Add(new KeyValuePair<string,bool>(ownSource ? (sourceVersion == null ? "" : "|" + sourceVersion) : rig, true));
                }
            // The vendor visits inactive template hulls too. Do not select a conflicting schema for a
            // remaining authored native rig just because the server is not currently simulating it.
            foreach (var row in original)
            {
                if (represented.Contains(row.Key) || row.Value == null) continue;
                string id = Key(row.Key);
                if ((row.Value.sails?.Count ?? 0) == 0 && (row.Value.partActiveOptions?.Count ?? 0) == 0) continue;
                if (data.TryGetValue(Evidence + id, out string proof) && proof != null &&
                    proof.StartsWith("u:", StringComparison.Ordinal) &&
                    !(image.savedPrefabs?.Any(item => item != null && item.itemParentObject == row.Key) ?? false))
                    defaults.Add(row.Key); // no canonical vessel, originally inactive, and not supporting a saved item
                else if (source.ContainsKey(Sails + id) || data.ContainsKey(Evidence + id))
                    requirements.Add(new KeyValuePair<string,bool>(sourceVersion == null ? "" : "|" + sourceVersion, true));
            }
            string version = ShipyardExpansionSave.Version(requirements, sourceVersion ?? installed);
            if (sourceVersion != version && defaults.Count != 0)
            {
                // In this derived image only, let the native scene supply its own unused showroom models.
                // Never rewrite their old part indexes under the newly refitted owned vessel's schema.
                image.savedObjects = image.savedObjects.Where(row => row?.customization == null || !defaults.Contains(row.sceneIndex)).ToList();
                foreach (int scene in defaults)
                {
                    string id = Key(scene);
                    discardedCounts.Add(Guid + "." + id + ".partCount"); discardedCounts.Add(Guid + "." + id + ".partCounts");
                    data.Remove(Sails + id);
                }
            }
            foreach (string key in discardedCounts) data.Remove(key);
            foreach (var entry in copiedCounts) data[entry.Key] = entry.Value;
            foreach (string key in data.Keys.Where(k => k.StartsWith(Evidence, StringComparison.Ordinal)).ToArray()) data.Remove(key);
            if (version == null) data.Remove(Guid);
            else data[Guid] = version;
            return keepOriginalParts;
        }
    }
}
