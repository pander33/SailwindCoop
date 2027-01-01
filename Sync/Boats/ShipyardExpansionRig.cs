using System;
using System.Reflection;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The per-sail data of the Shipyard Expansion mod (sail angle, jib flip, texture), which lives
    /// outside the game's customization data: in <c>GameState.modData["SEboatSails.{sceneIndex}"]</c>.
    /// SE applies it only from its postfix on <c>SaveableBoatCustomization.LoadData</c>; a refit
    /// rebuilds sails with <c>Mast.LoadSail</c> and never runs that postfix, so the entry is carried in
    /// <c>RefitBody.ModRig</c> and applied here. Everything goes through SE's own public
    /// <c>ShipyardExpansion.SailDataManager.SaveSailConfig/LoadSailConfig(BoatRefs)</c>, found by
    /// reflection. Without SE, vanilla boats have no entry; a present but failing writer is never a vanilla boat.
    /// </summary>
    internal static class ShipyardExpansionRig
    {
        internal const string Guid = "com.nandbrew.shipyardexpansion";
        private const string KeyPrefix = "SEboatSails.";
        /// <summary>Wire ceiling for one boat's entry.</summary>
        internal const int MaxChars = 16 * 1024;

        private static bool _resolved;
        private static MethodInfo _save, _load;
        private static CoopLog.Repeat _faults;

        internal static bool Present => Resolve();

        // 0.13.1 instantiates every optional part from a static, empty scene object.
        // Unity destroys it on return to title, but the readonly field survives the scene.
        internal static void PreservePartTemplate()
        {
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var mod) ||
                    mod?.Instance == null) return;
                var util = mod.Instance.GetType().Assembly.GetType("ShipyardExpansion.Util");
                var field = util?.GetField("refObject", BindingFlags.Static | BindingFlags.NonPublic);
                if (field?.GetValue(null) is UnityEngine.GameObject template && template != null &&
                    template.transform.parent == null && template.transform.childCount == 0 &&
                    template.GetComponents<UnityEngine.Component>().Length == 1)
                    UnityEngine.Object.DontDestroyOnLoad(template);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[Shipyard] Cannot retain part template: " + e.Message); }
        }

        private static bool Resolve()
        {
            if (_resolved) return _save != null && _load != null;
            _resolved = true;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out BepInEx.PluginInfo info) || info?.Instance == null)
                    return false;
                Type manager = info.Instance.GetType().Assembly.GetType("ShipyardExpansion.SailDataManager");
                var args = new[] { typeof(BoatRefs) };
                _save = manager?.GetMethod("SaveSailConfig", BindingFlags.Public | BindingFlags.Static, null, args, null);
                _load = manager?.GetMethod("LoadSailConfig", BindingFlags.Public | BindingFlags.Static, null, args, null);
                if (_save == null || _load == null)
                    Plugin.Logger?.LogWarning("[Shipyard] Shipyard Expansion is loaded but SailDataManager.SaveSailConfig/LoadSailConfig " +
                                             "were not found; sail angle, flip and texture will not follow refits");
                else Plugin.Logger?.LogInfo("[Shipyard] Shipyard Expansion found: its sail data follows refits");
            }
            catch (Exception e)
            {
                _save = _load = null;
                Plugin.Logger?.LogWarning("[Shipyard] Shipyard Expansion lookup failed: " + e.Message);
            }
            return _save != null && _load != null;
        }

        private static bool Parts(SaveableBoatCustomization custom, out BoatRefs refs, out string key)
        {
            refs = null; key = null;
            if (custom == null || GameState.modData == null) return false;
            refs = custom.GetComponent<BoatRefs>();
            var saveable = custom.GetComponent<SaveableObject>();
            if (refs == null || saveable == null) return false;
            key = KeyPrefix + saveable.sceneIndex;
            return true;
        }

        internal static string ReadStored(SaveableBoatCustomization custom) =>
            Parts(custom, out _, out string key) && GameState.modData.TryGetValue(key, out string old) ? old : null;

        internal static string Capture(SaveableBoatCustomization custom) => CaptureSelected(custom, false);

        internal static string CaptureSelected(SaveableBoatCustomization custom, bool includePreview)
        {
            if (!Resolve())
            {
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Guid) || !string.IsNullOrEmpty(ReadStored(custom)))
                    throw new InvalidOperationException("Shipyard Expansion sail data is present but its writer is unavailable");
                return "";
            }
            if (!Parts(custom, out var refs, out string key) || refs.masts == null)
                throw new InvalidOperationException("Shipyard Expansion hull is not ready");
            bool had = GameState.modData.TryGetValue(key, out string before);
            try
            {
                // Missing scaler and skipSailData return normally without writing anything.
                GameState.modData.Remove(key);
                _save.Invoke(null, new object[] { refs });
                if (!GameState.modData.TryGetValue(key, out string raw) || string.IsNullOrEmpty(raw) || raw.Length > MaxChars)
                    throw new InvalidOperationException("Shipyard Expansion did not produce a complete sail entry");
                var masts = new System.Collections.Generic.List<int>();
                var prefabs = new System.Collections.Generic.List<int>();
                var selected = new System.Collections.Generic.List<bool>();
                foreach (var m in refs.masts)
                {
                    if (m == null || m.sails == null) continue;
                    foreach (var obj in m.sails)
                    {
                        var sail = obj == null ? null : obj.GetComponent<Sail>();
                        if (sail == null) throw new InvalidOperationException("missing sail in Shipyard Expansion capture");
                        masts.Add(m.orderIndex); prefabs.Add(sail.prefabIndex);
                        selected.Add(m.gameObject.activeSelf && (includePreview || sail.IsInstalled()));
                    }
                }
                string result = ShipyardRigRows.Project(raw, masts.ToArray(), prefabs.ToArray(), selected.ToArray());
                if (string.IsNullOrEmpty(result)) throw new InvalidOperationException("Shipyard Expansion sail rows changed during capture");
                GameState.modData[key] = result;
                return result;
            }
            catch
            {
                if (had) GameState.modData[key] = before; else GameState.modData.Remove(key);
                throw;
            }
        }

        // Proof of the live decorated sails, not merely of a value last put in GameState.modData.
        // Reading must not replace the per-boat entry (especially while a pier preview is open).
        internal static bool MatchesLive(SaveableBoatCustomization custom, string expected)
        {
            if (string.IsNullOrEmpty(expected)) return true;
            if (!Parts(custom, out _, out string key)) return false;
            bool had = GameState.modData.TryGetValue(key, out string before);
            try { return ShipyardRigRows.Matches(expected, Capture(custom)); }
            catch (Exception e) { Fault("verify", e); return false; }
            finally { if (had) GameState.modData[key] = before; else GameState.modData.Remove(key); }
        }

        internal static void Apply(SaveableBoatCustomization custom, string rig)
        {
            if (string.IsNullOrEmpty(rig)) { Capture(custom); return; }
            if (!Resolve() || !Parts(custom, out var refs, out string key))
                throw new InvalidOperationException("Shipyard Expansion is required to restore the saved sails");
            bool had = GameState.modData.TryGetValue(key, out string before);
            try
            {
                if (refs.masts == null) throw new InvalidOperationException("missing target masts");
                // The vendor indexes its arrays in-place by mast and by sail position. Validate the
                // actual list it will index (including previews), before permitting a single write.
                var masts = new System.Collections.Generic.List<int>();
                var prefabs = new System.Collections.Generic.List<int>();
                var keep = new System.Collections.Generic.List<bool>();
                foreach (var mast in refs.masts)
                {
                    if (mast == null || mast.sails == null || !mast.gameObject.activeSelf) continue;
                    foreach (var obj in mast.sails)
                    {
                        var sail = obj == null ? null : obj.GetComponent<Sail>();
                        if (sail == null) throw new InvalidOperationException("missing live sail");
                        masts.Add(mast.orderIndex); prefabs.Add(sail.prefabIndex); keep.Add(true);
                    }
                }
                if (ShipyardRigRows.Project(rig, masts.ToArray(), prefabs.ToArray(), keep.ToArray()) == null)
                    throw new InvalidOperationException("Shipyard Expansion entry does not match the live mast and sail order");
                GameState.modData[key] = rig;
                _load.Invoke(null, new object[] { refs });
                if (!MatchesLive(custom, rig)) throw new InvalidOperationException("Shipyard Expansion could not restore the complete sail entry");
            }
            catch
            {
                if (had) GameState.modData[key] = before; else GameState.modData.Remove(key);
                throw;
            }
        }

        /// <summary>SE's <c>LoadSailConfig</c> can flip a jib but never flips one back, so it can bring
        /// existing sails to an entry only when no sail goes from flipped to not flipped. True when the
        /// two entries differ in any sail's flip: the sails must then be rebuilt. Entry format:
        /// <c>mast(prefab,scaleZ,scaleY,angle,flipped,texture]...)...|version</c>.</summary>
        internal static bool FlipsDiffer(string current, string wanted)
        {
            if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(wanted)) return false;
            var a = Flips(current); var b = Flips(wanted);
            if (a.Count != b.Count) return true;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return true;
            return false;
        }

        private static System.Collections.Generic.List<bool> Flips(string rig)
        {
            var flips = new System.Collections.Generic.List<bool>();
            int bar = rig.IndexOf('|');
            string body = bar >= 0 ? rig.Substring(0, bar) : rig;
            foreach (string token in body.Split(']'))
            {
                string sail = token.Substring(token.LastIndexOf('(') + 1);
                string[] fields = sail.Split(',');
                if (fields.Length < 4) continue; // ")" between masts
                flips.Add(fields.Length >= 5 && string.Equals(fields[4].Trim(), "true", StringComparison.OrdinalIgnoreCase));
            }
            return flips;
        }

        /// <summary>Puts a known entry back without touching the sails: after SE's own <c>GetData</c>
        /// postfix wrote the preview of a boat being edited.</summary>
        internal static void Restore(SaveableBoatCustomization custom, string rig)
        {
            if (!Parts(custom, out _, out string key)) return;
            if (rig == null || rig.Length == 0) GameState.modData.Remove(key);
            else GameState.modData[key] = rig;
        }

        /// <summary>SE takes a save without its version for a vanilla one and converts it on load: it moves
        /// the sails on every mast it made taller and changes parts of the sanbuq and the jong. The save a
        /// client assembles from the server's records must therefore name the version they were made with.</summary>
        internal static System.Collections.Generic.HashSet<int> StampSave(SaveContainer image, System.Collections.Generic.IEnumerable<WorldServer.VesselRecord> vessels,
            bool joining, System.Collections.Generic.Dictionary<string,string> importedSource)
        {
            if (image?.modData == null) return null;
            string installed = null;
            try
            {
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out BepInEx.PluginInfo info))
                    installed = info?.Metadata?.Version?.ToString();
            }
            catch { } // no plugin loader: an offline export
            return ShipyardNativeSchema.Resolve(image, vessels, joining, installed, importedSource);
        }

        /// <summary>
        /// Native SE 0.13.1 ConvertSave and CleanLoad inspect BoatRefs.masts before the game's
        /// LoadData applies saved part options. A stock clone has not awakened the optional
        /// masts selected by the server's rig yet. Materialize those exact options in the
        /// temporary cold-join clone, then prove the vendor's legacy conversion is a no-op
        /// for this body. No global version override and no changes to native Solo saves.
        /// </summary>
        internal static void PrepareColdJoinCloneRig(WorldServer.VesselRecord vessel, SaveBoatCustomizationData data, int sceneIndex)
        {
            if (vessel == null || !vessel.IsDynamicClone || !vessel.HasCustomRig || data == null) return;
            PrepareColdUnityRig(vessel,data,sceneIndex);
        }

        // Pure stock/import paths must not JIT Unity engine internal calls in a headless DTO process.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void PrepareColdUnityRig(WorldServer.VesselRecord vessel, SaveBoatCustomizationData data, int sceneIndex)
        {
            if (SaveLoadManager.instance == null || !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) ||
                info?.Instance == null || info.Metadata?.Version?.ToString() != "0.13.1") return;

            System.IO.InvalidDataException Refusal(string why) => new System.IO.InvalidDataException(
                "Shipyard Expansion cannot load the recorded rig of ship " + sceneIndex + ": " + why +
                ". The server world was not changed.");
            var root = DynamicBoatCloneManager.RegisteredObject(sceneIndex);
            if (sceneIndex != vessel.BoatIndex || root == null || !DynamicBoatCloneManager.OwnsRoot(sceneIndex, root))
                throw Refusal("the exact local clone is not registered");
            var refs = root.GetComponent<BoatRefs>();
            var body = root.GetComponent<UnityEngine.Rigidbody>();
            var parts = root.GetComponent<BoatCustomParts>();
            if (refs == null || body == null || parts == null || parts.availableParts == null || !root.gameObject.activeInHierarchy)
                throw Refusal("the local hull is not ready");

            var counts = new int[parts.availableParts.Count];
            for (int i = 0; i < counts.Length; i++)
            {
                var part = parts.availableParts[i];
                if (part == null || part.partOptions == null) throw Refusal("missing local part " + i);
                counts[i] = part.partOptions.Count;
                for (int j = 0; j < counts[i]; j++)
                    if (part.partOptions[j] == null) throw Refusal("missing local option " + j + " at part " + i);
            }
            string problem = ShipyardExpansionSave.ClonePartProjectionProblem(vessel.PartLayout, data.partActiveOptions, counts);
            if (problem != null) throw Refusal(problem);

            // RefreshParts only applies the part selectors to this exact temporary native hull.
            // No vendor purchase, save, payment or server command is invoked in this scope.
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                for (int i = 0; i < counts.Length; i++) parts.availableParts[i].activeOption = data.partActiveOptions[i];
                parts.RefreshParts();
            }

            // A newly enabled native Mast.Awake registers its orderIndex synchronously.
            // Refuse rather than synthesizing a mast/reference or dropping a saved sail.
            var active = new System.Collections.Generic.Dictionary<int, Mast>();
            var ambiguous = new System.Collections.Generic.HashSet<int>();
            foreach (var mast in root.GetComponentsInChildren<Mast>(true))
            {
                if (mast == null || !mast.gameObject.activeInHierarchy || !ReferenceEquals(mast.shipRigidbody, body)) continue;
                if (active.ContainsKey(mast.orderIndex)) ambiguous.Add(mast.orderIndex);
                else active.Add(mast.orderIndex, mast);
            }
            bool ExactActiveMast(int index) => refs.masts != null && index >= 0 && index < refs.masts.Length &&
                !ambiguous.Contains(index) && active.TryGetValue(index, out var expected) && expected != null &&
                ReferenceEquals(refs.masts[index], expected);

            // SE 0.13.1's old-save branch only adjusts sail heights for entries in mastHeights.
            // Its other generic conversions are behind stockParts.ContainsKey(BoatRefs), and
            // its hard-coded native slot conversions cannot match a dynamic clone. Require
            // the hull non-membership and an exact zero height delta for tracked own masts.
            const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type vendor = info.Instance.GetType();
            var stock = vendor.GetField("stockParts", statics)?.GetValue(null) as System.Collections.IDictionary;
            var heights = vendor.GetField("mastHeights", statics)?.GetValue(null) as System.Collections.IDictionary;
            if (stock == null || heights == null) throw Refusal("the installed Shipyard Expansion migration tables are not available");
            var mastIndices = new System.Collections.Generic.List<int>();
            if (data.sails == null) throw Refusal("the recorded sail list is missing");
            foreach (var sail in data.sails)
            {
                if (sail == null) throw Refusal("the recorded sail list contains an empty entry");
                var prefabs = PrefabsDirectory.instance?.sails;
                if (prefabs == null || sail.prefabIndex < 0 || sail.prefabIndex >= prefabs.Length || prefabs[sail.prefabIndex] == null)
                    throw Refusal("saved sail prefab " + sail.prefabIndex + " is unavailable");
                mastIndices.Add(sail.mastIndex);
            }
            problem = ShipyardExpansionSave.CloneSailProjectionProblem(mastIndices, ExactActiveMast,
                index => heights.Contains(refs.masts[index]) &&
                    (!(heights[refs.masts[index]] is float original) ||
                     !ShipyardExpansionSave.IsZeroMastConversion(original, refs.masts[index].mastHeight)), stock.Contains(refs));
            if (problem != null) throw Refusal(problem);
            if (refs.masts == null) throw Refusal("the local hull has no mast table");
            // This is a complete canonical custom rig, including a deliberately bare rig.
            // Native LoadData clears only the mast slots named by the length of this array.
            // SE expands the local table to 128; a 48-slot copy would leave high-slot stock sails.
            if (data.masts == null || data.masts.Length != refs.masts.Length)
                data.masts = new bool[refs.masts.Length];
        }
        private static void Fault(string stage, Exception e)
        {
            Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            Plugin.Logger?.ReportError("[Shipyard] Shipyard Expansion " + stage, inner.Message, ref _faults);
        }
    }
}
