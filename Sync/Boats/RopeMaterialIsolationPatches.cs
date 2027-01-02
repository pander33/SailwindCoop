using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Isolates per-rope UV animation for GPButtonRopeWinch and MooringRopeLengthAdjuster using
    /// short-lived, explicitly owned UV material copies, leaving foreign property blocks untouched, and stops
    /// MooringRopeLengthAdjuster.Awake() from leaking a new static pullMaterial on every boat clone.
    /// </summary>
    internal static class RopeMaterialIsolationPatches
    {
        private static readonly int MainTexStId = Shader.PropertyToID("_MainTex_ST");
        // Unity 2019 cannot remove a single property from a MaterialPropertyBlock or
        // enumerate foreign properties. A bounded active lease avoids corrupting those
        // blocks (including writes made during the interaction) and avoids static UV sharing.
        private static readonly Dictionary<int, RopeUvLease> OverriddenRenderers = new Dictionary<int, RopeUvLease>();
        private static readonly Dictionary<Material, Material> AnimatedSources = new Dictionary<Material, Material>();
        private static readonly WinchFallbackCycles<LineRenderer> WinchFallbacks = new WinchFallbackCycles<LineRenderer>();

        private sealed class RopeUvLease
        {
            internal LineRenderer Renderer;
            internal Material Source, Owned;
            internal RopeUvOwner Owner;

            internal void Release()
            {
                AnimatedSources.Remove(Owned);
                try
                {
                    if (Renderer != null && Renderer.sharedMaterial == Owned)
                        Renderer.sharedMaterial = Source;
                }
                finally { if (Owned != null) UnityEngine.Object.Destroy(Owned); }
            }
        }

        // Native or modded rope renderers can also be destroyed outside clone teardown.
        // The nonserialized binding belongs to a real lease or vanilla winch cycle.
        internal sealed class RopeUvOwner : MonoBehaviour
        {
            private int _id;
            private LineRenderer _renderer;
            internal bool Matches(int id) => _id == id;
            internal void Bind(int id, LineRenderer renderer) { _id = id; _renderer = renderer; }
            private void OnDisable() => ReleaseOwned(false);
            private void OnDestroy() => ReleaseOwned(true);
            private void ReleaseOwned(bool destroyed)
            {
                try
                {
                    if (destroyed) WinchFallbacks.Remove(_id, _renderer);
                    if (OverriddenRenderers.TryGetValue(_id, out var lease) && ReferenceEquals(lease.Owner, this))
                    {
                        OverriddenRenderers.Remove(_id);
                        lease.Release();
                    }
                }
                catch (Exception e) { Report(e); }
            }
        }

        private static readonly AccessTools.FieldRef<GPButtonRopeWinch, LineRenderer> WinchRopeEffectRef =
            InitFieldRef<GPButtonRopeWinch, LineRenderer>("ropeEffect");
        private static readonly AccessTools.FieldRef<GoPointerButton, bool> ButtonIsClickedRef =
            InitFieldRef<GoPointerButton, bool>("isClicked");
        private static readonly AccessTools.FieldRef<GoPointerButton, GoPointer> ButtonStickyClickedByRef =
            InitFieldRef<GoPointerButton, GoPointer>("stickyClickedBy");

        private static readonly AccessTools.FieldRef<MooringRopeLengthAdjuster, LineRenderer> AdjusterRendererRef =
            InitFieldRef<MooringRopeLengthAdjuster, LineRenderer>("ropeRenderer");
        private static readonly AccessTools.FieldRef<MooringRopeLengthAdjuster, bool> AdjusterReturningRef =
            InitFieldRef<MooringRopeLengthAdjuster, bool>("returnSequencePlaying");

        private static readonly FieldInfo WinchRopeEffectField =
            typeof(GPButtonRopeWinch).GetField("ropeEffect", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo WinchPullMatField =
            typeof(GPButtonRopeWinch).GetField("pullMaterial", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo WinchDefaultMatField =
            typeof(GPButtonRopeWinch).GetField("defaultMaterial", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo ButtonIsClickedField =
            typeof(GoPointerButton).GetField("isClicked", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ButtonStickyClickedByField =
            typeof(GoPointerButton).GetField("stickyClickedBy", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo AdjusterRendererField =
            typeof(MooringRopeLengthAdjuster).GetField("ropeRenderer", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo AdjusterReturningField =
            typeof(MooringRopeLengthAdjuster).GetField("returnSequencePlaying", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo AdjusterDefaultMatField =
            typeof(MooringRopeLengthAdjuster).GetField("defaultMaterial", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo AdjusterPullMatField =
            typeof(MooringRopeLengthAdjuster).GetField("pullMaterial", BindingFlags.Static | BindingFlags.NonPublic);

        private struct AdjusterAwakeState
        {
            internal Material SavedDefault;
            internal Material SavedPull;
        }

        private static AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static LineRenderer ReadWinchRopeEffect(GPButtonRopeWinch winch)
        {
            if (winch == null) return null;
            if (WinchRopeEffectRef != null) return WinchRopeEffectRef(winch);
            return WinchRopeEffectField?.GetValue(winch) as LineRenderer;
        }

        private static bool ReadIsClicked(GoPointerButton button)
        {
            if (button == null) return false;
            if (ButtonIsClickedRef != null) return ButtonIsClickedRef(button);
            return ButtonIsClickedField?.GetValue(button) is bool b && b;
        }

        private static GoPointer ReadStickyClickedBy(GoPointerButton button)
        {
            if (button == null) return null;
            if (ButtonStickyClickedByRef != null) return ButtonStickyClickedByRef(button);
            return ButtonStickyClickedByField?.GetValue(button) as GoPointer;
        }

        private static LineRenderer ReadAdjusterRenderer(MooringRopeLengthAdjuster adjuster)
        {
            if (adjuster == null) return null;
            if (AdjusterRendererRef != null) return AdjusterRendererRef(adjuster);
            return AdjusterRendererField?.GetValue(adjuster) as LineRenderer;
        }

        private static bool ReadAdjusterReturning(MooringRopeLengthAdjuster adjuster)
        {
            if (adjuster == null) return false;
            if (AdjusterReturningRef != null) return AdjusterReturningRef(adjuster);
            return AdjusterReturningField?.GetValue(adjuster) is bool b && b;
        }

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(GPButtonRopeWinch), "UpdateMaterial", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreWinchUpdateMaterial))));
            hooks.Install(typeof(GPButtonRopeWinch), "AttachToController", new[] { typeof(RopeController) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreWinchAttachToController))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "Awake", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreAdjusterAwake)), finalizer: Callback(nameof(EndAdjusterAwake))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "OnPickup", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostAdjusterOnPickup))));
            hooks.Install(typeof(MooringRopeLengthAdjuster), "Update", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostAdjusterUpdate))));
            PatchHealth.Report("Rope materials", hooks);
        }

        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(RopeMaterialIsolationPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[RopeMaterials] " + error.Message); } catch { }
        }

        private static bool PreWinchUpdateMaterial(GPButtonRopeWinch __instance)
        {
            try
            {
                if (__instance == null) return true;
                var lr = ReadWinchRopeEffect(__instance);
                if (lr == null) return false;

                int id = lr.GetInstanceID();
                bool nativeActive = ReadIsClicked(__instance) || ReadStickyClickedBy(__instance) != null;
                bool active = __instance.rope != null && nativeActive;
                if (WinchFallbacks.ContinueFallback(id, lr, active)) return true;
                var mat = lr.sharedMaterial;
                var pull = WinchPullMatField?.GetValue(null) as Material;
                bool exactNativePull = pull != null && mat == pull;
                // Cleanup or rebind may have retired the cycle before the native resting frame.
                // Never lease the static pull or override a foreign renderer assignment.
                if (WinchFallbackCycles<LineRenderer>.NeedsRestingRecovery(nativeActive, exactNativePull)) return true;
                if (active)
                {
                    if (mat == null || !mat.HasProperty(MainTexStId) || exactNativePull)
                    {
                        ClearRendererOverride(lr);
                        BindOwner(lr, id);
                        WinchFallbacks.BeginFallback(id, lr);
                        return true;
                    }

                    Vector4 st = mat.GetVector(MainTexStId);
                    st.z = __instance.rope.currentLength * 10f;
                    ApplyUv(lr, st);
                }
                else if (OverriddenRenderers.ContainsKey(id))
                {
                    ClearRendererOverride(lr);
                }
                return false;
            }
            catch (Exception e)
            {
                Report(e);
                return true;
            }
        }

        private static void PreWinchAttachToController(GPButtonRopeWinch __instance)
        {
            try
            {
                if (__instance == null) return;
                ClearRendererOverride(ReadWinchRopeEffect(__instance));
            }
            catch (Exception e) { Report(e); }
        }

        private static void PreAdjusterAwake(out AdjusterAwakeState __state)
        {
            __state = default(AdjusterAwakeState);
            try
            {
                __state.SavedDefault = AdjusterDefaultMatField?.GetValue(null) as Material;
                __state.SavedPull = AdjusterPullMatField?.GetValue(null) as Material;
            }
            catch (Exception e) { Report(e); }
        }

        // MooringRopeLengthAdjuster.Awake unconditionally runs `pullMaterial = new Material(defaultMaterial)`
        // on every spawned boat clone. Keep the single existing pullMaterial (distinct from defaultMaterial)
        // and destroy the redundant newly allocated material immediately, even if Awake throws later.
        private static Exception EndAdjusterAwake(Exception __exception, AdjusterAwakeState __state)
        {
            try
            {
                if (__state.SavedPull == null || AdjusterPullMatField == null) return __exception;
                var currentPull = AdjusterPullMatField.GetValue(null) as Material;
                if (currentPull != null && currentPull != __state.SavedPull)
                {
                    AdjusterPullMatField.SetValue(null, __state.SavedPull);
                    if (__state.SavedDefault != null && AdjusterDefaultMatField != null)
                        AdjusterDefaultMatField.SetValue(null, __state.SavedDefault);
                    if (currentPull != __state.SavedDefault)
                        UnityEngine.Object.Destroy(currentPull);
                }
            }
            catch (Exception e) { Report(e); }
            return __exception;
        }

        // Keep both local and remote adjusters on the shared defaultMaterial instead of static pullMaterial.
        private static void PostAdjusterOnPickup(MooringRopeLengthAdjuster __instance)
        {
            try
            {
                if (__instance == null) return;
                var lr = ReadAdjusterRenderer(__instance);
                var defMat = AdjusterDefaultMatField?.GetValue(null) as Material;
                if (lr != null && defMat != null && defMat.HasProperty(MainTexStId))
                    lr.sharedMaterial = defMat;
            }
            catch (Exception e) { Report(e); }
        }

        // Strictly a Postfix so InputScopePatches, WindSoundGuard, UpdateAudio, col.enabled,
        // and coiledRopeVisual stay untouched. Vanilla's writes to static pullMaterial are
        // harmless because no LineRenderer displays pullMaterial.
        private static void PostAdjusterUpdate(MooringRopeLengthAdjuster __instance)
        {
            try
            {
                if (__instance == null) return;
                var lr = ReadAdjusterRenderer(__instance);
                if (lr == null) return;

                int id = lr.GetInstanceID();
                if (__instance.held != null)
                {
                    if (__instance.boatAttachment == null || __instance.mooringRope == null) { ClearRendererOverride(lr); return; }
                    var mat = lr.sharedMaterial;
                    if (mat == null || !mat.HasProperty(MainTexStId)) { ClearRendererOverride(lr); return; }

                    float num = Vector3.SqrMagnitude(__instance.transform.position - __instance.boatAttachment.position) * 6f;
                    Vector4 st = new Vector4(
                        num * 0.015f + 4f,
                        0.44f,
                        num * -0.002f + __instance.mooringRope.currentRopeLengthSquared * 15f,
                        0f);
                    ApplyUv(lr, st);
                }
                else if (OverriddenRenderers.ContainsKey(id) && !ReadAdjusterReturning(__instance))
                {
                    ClearRendererOverride(lr);
                }
            }
            catch (Exception e) { Report(e); }
        }

        private static RopeUvOwner BindOwner(LineRenderer lr, int id)
        {
            RopeUvOwner owner = null;
            foreach (var candidate in lr.GetComponents<RopeUvOwner>())
                if (candidate.Matches(id) || candidate.Matches(0)) { owner = candidate; break; }
            if (owner == null) owner = lr.gameObject.AddComponent<RopeUvOwner>();
            owner.Bind(id, lr);
            return owner;
        }

        private static void ApplyUv(LineRenderer lr, Vector4 st)
        {
            int id = lr.GetInstanceID();
            if (OverriddenRenderers.TryGetValue(id, out var lease) &&
                (lease.Renderer != lr || lease.Owned == null || lr.sharedMaterial != lease.Owned))
            {
                OverriddenRenderers.Remove(id);
                lease.Release();
                lease = null;
            }
            if (lease == null)
            {
                var source = lr.sharedMaterial;
                if (source != null && AnimatedSources.TryGetValue(source, out var original)) source = original;
                if (source == null || !source.HasProperty(MainTexStId)) return;
                var owner = BindOwner(lr, id);
                var owned = new Material(source);
                lease = new RopeUvLease { Renderer = lr, Source = source, Owned = owned, Owner = owner };
                try
                {
                    AnimatedSources.Add(owned, source);
                    OverriddenRenderers.Add(id, lease);
                    lr.sharedMaterial = owned;
                }
                catch
                {
                    OverriddenRenderers.Remove(id);
                    lease.Release();
                    throw;
                }
            }
            lease.Owned.mainTextureScale = new Vector2(st.x, st.y);
            lease.Owned.mainTextureOffset = new Vector2(st.z, st.w);
        }

        private static void RestoreNativePull(LineRenderer lr)
        {
            try
            {
                if (lr == null) return;
                var pull = WinchPullMatField?.GetValue(null) as Material;
                var resting = WinchDefaultMatField?.GetValue(null) as Material;
                // Only restore the exact native fallback material we left installed.
                // Do not write to the material itself or replace an intervening foreign material.
                if (pull != null && resting != null && resting != pull && lr.sharedMaterial == pull)
                    lr.sharedMaterial = resting;
            }
            catch (Exception e) { Report(e); }
        }
        internal static void ClearRendererOverride(LineRenderer lr)
        {
            if (lr == null) return;
            int id = lr.GetInstanceID();
            if (WinchFallbacks.Remove(id, lr)) RestoreNativePull(lr);
            if (!OverriddenRenderers.TryGetValue(id, out var lease)) return;
            OverriddenRenderers.Remove(id);
            lease.Release();
        }

        // Inactive prototypes and clones copy serialized renderer materials. Do not retain
        // a temporary material that will be destroyed when the source rope is released.
        internal static void RestoreInheritedUnder(GameObject root)
        {
            if (root == null || AnimatedSources.Count == 0) return;
            foreach (var lr in root.GetComponentsInChildren<LineRenderer>(true))
                if (lr != null && lr.sharedMaterial != null && AnimatedSources.TryGetValue(lr.sharedMaterial, out var source))
                    lr.sharedMaterial = source;
        }
        internal static void ClearOverridesUnder(GameObject root)
        {
            if (root == null || (OverriddenRenderers.Count == 0 && WinchFallbacks.Count == 0)) return;
            foreach (var lr in root.GetComponentsInChildren<LineRenderer>(true))
                if (lr != null) ClearRendererOverride(lr);
        }

        internal static void Clear()
        {
            WinchFallbacks.Clear(RestoreNativePull);
            if (OverriddenRenderers.Count == 0) return;
            foreach (var lease in OverriddenRenderers.Values)
            {
                try { lease.Release(); }
                catch (Exception e) { Report(e); }
            }
            OverriddenRenderers.Clear();
            AnimatedSources.Clear();
        }
    }
}
