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
    /// MaterialPropertyBlock (_MainTex_ST) on the shared Standard rope material, and stops
    /// MooringRopeLengthAdjuster.Awake() from leaking a new static pullMaterial on every boat clone.
    /// </summary>
    internal static class RopeMaterialIsolationPatches
    {
        private static readonly int MainTexStId = Shader.PropertyToID("_MainTex_ST");
        private static readonly MaterialPropertyBlock ScratchBlock = new MaterialPropertyBlock();
        private static readonly Dictionary<int, LineRenderer> OverriddenRenderers = new Dictionary<int, LineRenderer>();
        private static bool _usedVanillaWinchFallback;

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
                bool active = __instance.rope != null && (ReadIsClicked(__instance) || ReadStickyClickedBy(__instance) != null);
                if (active)
                {
                    var mat = lr.sharedMaterial;
                    if (mat == null || !mat.HasProperty(MainTexStId))
                    {
                        _usedVanillaWinchFallback = true;
                        return true;
                    }

                    Vector4 st = mat.GetVector(MainTexStId);
                    st.z = __instance.rope.currentLength * 10f;
                    ScratchBlock.Clear();
                    lr.GetPropertyBlock(ScratchBlock);
                    ScratchBlock.SetVector(MainTexStId, st);
                    lr.SetPropertyBlock(ScratchBlock);
                    OverriddenRenderers[id] = lr;
                }
                else if (OverriddenRenderers.Remove(id))
                {
                    lr.SetPropertyBlock(null);
                }
                else if (_usedVanillaWinchFallback)
                {
                    var mat = lr.sharedMaterial;
                    if (mat == null || !mat.HasProperty(MainTexStId)) return true;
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
                    if (__instance.boatAttachment == null || __instance.mooringRope == null) return;
                    var mat = lr.sharedMaterial;
                    if (mat == null || !mat.HasProperty(MainTexStId)) return;

                    float num = Vector3.SqrMagnitude(__instance.transform.position - __instance.boatAttachment.position) * 6f;
                    Vector4 st = new Vector4(
                        num * 0.015f + 4f,
                        0.44f,
                        num * -0.002f + __instance.mooringRope.currentRopeLengthSquared * 15f,
                        0f);
                    ScratchBlock.Clear();
                    lr.GetPropertyBlock(ScratchBlock);
                    ScratchBlock.SetVector(MainTexStId, st);
                    lr.SetPropertyBlock(ScratchBlock);
                    OverriddenRenderers[id] = lr;
                }
                else if (OverriddenRenderers.ContainsKey(id) && !ReadAdjusterReturning(__instance))
                {
                    OverriddenRenderers.Remove(id);
                    lr.SetPropertyBlock(null);
                }
            }
            catch (Exception e) { Report(e); }
        }

        internal static void ClearRendererOverride(LineRenderer lr)
        {
            if (lr == null) return;
            if (OverriddenRenderers.Remove(lr.GetInstanceID()))
                lr.SetPropertyBlock(null);
        }

        internal static void ClearOverridesUnder(GameObject root)
        {
            if (root == null || OverriddenRenderers.Count == 0) return;
            foreach (var lr in root.GetComponentsInChildren<LineRenderer>(true))
                if (lr != null) ClearRendererOverride(lr);
        }

        internal static void Clear()
        {
            _usedVanillaWinchFallback = false;
            if (OverriddenRenderers.Count == 0) return;
            foreach (var lr in OverriddenRenderers.Values)
            {
                try { if (lr != null) lr.SetPropertyBlock(null); }
                catch (Exception e) { Report(e); }
            }
            OverriddenRenderers.Clear();
        }
    }
}
