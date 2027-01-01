using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Immutable input for assessing native generation compatibility. Derived only at world-open
    // from existing template + private import data. No command journal, disk IO in a refit, or wire field.
    internal static class ShipyardRigGeneration
    {
        internal const string Mod = "com.nandbrew.shipyardexpansion";
        internal const string Current = "0.13.1";
        private const string Extended = "SEboatSails.";
        internal sealed class Baseline
        {
            internal string Version;
            internal readonly Dictionary<int, ParsedSaveObject> Boats = new Dictionary<int, ParsedSaveObject>();
            internal readonly Dictionary<int, string> Digests = new Dictionary<int, string>();
        }
        private static readonly ConditionalWeakTable<WorldDatabase, Baseline> Origins = new ConditionalWeakTable<WorldDatabase, Baseline>();

        internal static bool IsVersion(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 32 || !Version.TryParse(value, out var version) || version.Build < 0) return false;
            foreach (char c in value) if (c != '.' && (c < '0' || c > '9')) return false;
            return int.TryParse(value.Replace(".", ""), NumberStyles.None, CultureInfo.InvariantCulture, out _);
        }
        internal static bool TryTrailer(string rig, out string version)
        {
            int bar = rig?.LastIndexOf('|') ?? -1;
            version = bar >= 0 ? rig.Substring(bar + 1) : rig;
            return IsVersion(version);
        }

        // A CLI import intentionally gives guests a neutral starter marker, not the private native save.
        // Old clients infer ONE global marker from boat tails. Refuse ambiguous native generations
        // before any publication rather than giving them a save they could misconvert.
        internal static void RequireRawRepresentable(WorldDatabase db, ParsedVanillaSave parsed)
        {
            parsed.ModData.TryGetValue(Mod, out string native);
            bool defined = parsed.ModData.ContainsKey(Mod);
            if (!defined && !parsed.ModData.Keys.Any(k => k.StartsWith(Extended, StringComparison.Ordinal))) return;
            bool ambiguous = defined && !IsVersion(native);
            bool evidence = false;
            foreach (var boat in db.Vessels.Values)
            {
                if (!boat.HasCustomRig) continue;
                bool tagged = TryTrailer(boat.ModRig, out string encoding);
                if (!tagged) encoding = null;
                if (!tagged && !string.IsNullOrEmpty(boat.ModRig) && boat.ModRig.IndexOf('|') >= 0) ambiguous = true;
                evidence = true;
                if (!string.Equals(native, encoding, StringComparison.Ordinal)) ambiguous = true;
            }
            if (!evidence && defined && native != Current) ambiguous = true;
            if (defined && native != Current && db.Vessels.Values.Any(boat => (boat.PartLayout?.Length ?? 0) > 0))
                ambiguous = true; // an older native order must not be pre-sized to the installed stock hull
            if (defined && native != Current && parsed.ModData.Keys.Any(k =>
                k.StartsWith(Mod + ".", StringComparison.Ordinal) && (k.EndsWith(".partCounts", StringComparison.Ordinal) ||
                k.EndsWith(".partCount", StringComparison.Ordinal)))) ambiguous = true;
            if (ambiguous) throw new InvalidDataException("This CLI import cannot represent the original Shipyard Expansion native generation " +
                "and per-ship migration data. Export a World Pack from a separate copy of the Solo save instead. No world was created.");
        }

        internal static void Bind(WorldDatabase db, byte[] template)
        {
            if (db == null || !db.Sidecars.ContainsKey(VanillaExportState.ModDataKey)) return;
            var privateData = VanillaExportState.ReadModData(db);
            if (privateData == null || (!privateData.ContainsKey(Mod) && !privateData.Keys.Any(k => k.StartsWith(Extended, StringComparison.Ordinal)))) return;
            var state = new Baseline();
            if (privateData.TryGetValue(Mod, out string version) && IsVersion(version)) state.Version = version;
            if (template != null && template.Length > 0 && template[0] == 0 &&
                VanillaSaveImporter.TryParse(template, out var shape, out _))
                foreach (var row in shape.Objects)
                {
                    if (row == null || !row.HasTypedHullCustomization || row.SceneIndex <= 0) continue;
                    privateData.TryGetValue(Extended + row.SceneIndex.ToString(CultureInfo.InvariantCulture), out string rig);
                    row.ModRig = rig ?? "";
                    state.Boats[row.SceneIndex] = state.Boats.ContainsKey(row.SceneIndex) ? null : row;
                }
            Origins.Remove(db); Origins.Add(db, state);
        }

        internal const string ProofPrefix = "SailwindCoop.ImportedShipyardRig.";
        internal static string Digest(string value)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value ?? "")));
        }

        // Old/ordinary neutral templates contain no source proof. Avoid parsing them, and do not read server
        // sidecars on clients: the only positive source match allowed here is the typed published fingerprint.
        internal static Baseline ReadPublicBaseline(byte[] template)
        {
            if (template == null || template.Length == 0 || template[0] != 0) return null;
            byte[] needle = System.Text.Encoding.ASCII.GetBytes(ProofPrefix);
            int i = -1;
            while ((i = Array.IndexOf(template, needle[0], i + 1)) >= 0)
            {
                if (i > template.Length - needle.Length) return null;
                int j = 1;
                while (j < needle.Length && template[i + j] == needle[j]) j++;
                if (j == needle.Length) break;
            }
            if (i < 0 || !VanillaSaveImporter.TryParse(template, out var saved, out _)) return null;
            var result = new Baseline();
            if (saved.ModData.TryGetValue(Mod, out string global) && IsVersion(global)) result.Version = global;
            foreach (var row in saved.Objects)
            {
                if (row == null || !row.HasTypedHullCustomization || row.SceneIndex <= 0 ||
                    !saved.ModData.TryGetValue(ProofPrefix + row.SceneIndex.ToString(CultureInfo.InvariantCulture), out string witness) ||
                    string.IsNullOrEmpty(witness)) continue;
                if (witness.StartsWith("u:", StringComparison.Ordinal) || witness.StartsWith("o:", StringComparison.Ordinal))
                    witness = witness.Substring(2);
                result.Boats[row.SceneIndex] = result.Boats.ContainsKey(row.SceneIndex) ? null : row;
                result.Digests[row.SceneIndex] = witness;
            }
            return result.Boats.Count == 0 ? null : result;
        }

        private static string Native(Baseline origin, VesselRecord hull, int[] parts, NetSailConfiguration[] sails, string rig, out bool original)
        {
            original = false;
            if (origin != null && origin.Boats.TryGetValue(hull.PrefabIndex, out var old) && old != null &&
                (origin.Digests.TryGetValue(hull.PrefabIndex, out string proof)
                    ? string.Equals(proof, Digest(rig), StringComparison.Ordinal)
                    : string.Equals(old.ModRig ?? "", rig ?? "", StringComparison.Ordinal)) &&
                (old.PartLayout ?? Array.Empty<int>()).SequenceEqual(parts ?? Array.Empty<int>()) &&
                (old.Sails?.Length ?? 0) == (sails?.Length ?? 0))
            {
                bool same = true;
                for (int i = 0; i < (sails?.Length ?? 0); i++)
                    if (old.Sails[i] == null || sails[i] == null || old.Sails[i].Prefab != sails[i].Prefab ||
                        old.Sails[i].Mast != sails[i].Mast || !old.Sails[i].Height.Equals(sails[i].Height)) { same = false; break; }
                if (same) { original = true; return origin.Version; }
            }
            return TryTrailer(rig, out string v) ? v : null;
        }

        internal static bool CanPersistRefit(WorldDatabase db, VesselRecord target, RefitBody order)
        {
            if (db == null || target == null || order == null) return false;
            Origins.TryGetValue(db, out var origin);
            return CanProjectRefit(origin, db.Vessels.Values, target, order);
        }

        internal static bool CanProjectRefit(Baseline origin, IEnumerable<VesselRecord> fleet, VesselRecord target, RefitBody order)
        {
            if (target.IsDynamicClone) return true; // these do not participate in exported native fleets
            if (!string.IsNullOrEmpty(order.ModRig) && order.ModRig.IndexOf('|') >= 0 && !TryTrailer(order.ModRig, out _)) return false;
            string before = Native(origin, target, target.PartLayout, target.Sails, target.ModRig, out _);
            string after = Native(origin, target, order.Parts, order.Sails, order.ModRig, out _);
            if (string.Equals(before, after, StringComparison.Ordinal)) return true;
            foreach (var other in fleet)
            {
                if (other == null || other.VesselId == target.VesselId || other.IsDynamicClone ||
                    (!other.HasCustomRig && (other.PartLayout?.Length ?? 0) == 0)) continue;
                string required = Native(origin, other, other.PartLayout, other.Sails, other.ModRig, out bool imported);
                if (!other.HasCustomRig && !imported) continue; // no authoritative evidence for a factory layout
                if (!string.Equals(required, after, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }
}
