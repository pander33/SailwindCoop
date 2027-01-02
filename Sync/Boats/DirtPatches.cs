using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class DirtPatches
    {
        private struct Stroke { internal bool Active; internal bool Color; }
        private struct CleanableStartState { internal BoatCloneDirt Owner; internal Material[] PreservedExtraSlots; internal Material PreviousDirtMaterial; }
        private static readonly AccessTools.FieldRef<Cleaner, ShipItem> CleanerItemRef = InitFieldRef<ShipItem>("item");
        private static readonly AccessTools.FieldRef<Cleaner, Renderer> CleanerStaticBroomRef = InitFieldRef<Renderer>("staticBroom");
        private static readonly AccessTools.FieldRef<Cleaner, Renderer> CleanerSkinnedBroomRef = InitFieldRef<Renderer>("skinnedBroom");
        private static readonly AccessTools.FieldRef<Cleaner, Transform> CleanerMovingBroomRef = InitFieldRef<Transform>("movingBroom");
        private static readonly AccessTools.FieldRef<Cleaner, float> CleanerSidesweepRotRef = InitFieldRef<float>("sidesweepRot");
        private static readonly AccessTools.FieldRef<Cleaner, float> CleanerSidesweepMovRef = InitFieldRef<float>("sidesweepMov");
        private static readonly AccessTools.FieldRef<Cleaner, AudioSource> CleanerAudioRef = InitFieldRef<AudioSource>("audio");
        private static readonly AccessTools.FieldRef<Cleaner, ParticleSystem> CleanerParticlesRef = InitFieldRef<ParticleSystem>("particles");
        private static readonly AccessTools.FieldRef<Cleaner, Rigidbody> CleanerBoneRef = InitFieldRef<Rigidbody>("bone");
        private static readonly AccessTools.FieldRef<Cleaner, float> CleanerBoneMultRef = InitFieldRef<float>("boneMult");

        private static AccessTools.FieldRef<Cleaner, TField> InitFieldRef<TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<Cleaner, TField>(name); }
            catch { return null; }
        }
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(Cleaner), "LateUpdate", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreHold)), finalizer: Callback(nameof(EndScope))));
            hooks.Install(typeof(Shipyard), "ConfirmOrder", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreOrder)), postfix: Callback(nameof(EndScope)), finalizer: Callback(nameof(EndScope))));
            hooks.Install(typeof(MasterPainter), "PaintObject", new[] { typeof(CleanableObject), typeof(Vector2), typeof(Texture) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreStroke)), postfix: Callback(nameof(PostStroke))));
            hooks.Install(typeof(MasterPainter), "ApplyCoat", new[] { typeof(CleanableObject), typeof(Texture), typeof(float) }, m => harmony.Patch(m, prefix: Callback(nameof(PreCoat))));
            hooks.Install(typeof(CleanableObject), "Start", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreCleanableStart)), finalizer: Callback(nameof(EndCleanableStart))));
            hooks.Install(typeof(BoatCustomColors), "ApplyMaterial", new[] { typeof(MeshRenderer), typeof(Material) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreApplyColorMaterial))));
            hooks.Install(typeof(CleanableObject), "ApplyNewDirtTexture", new[] { typeof(Texture) }, m => harmony.Patch(m, postfix: Callback(nameof(PostTexture))));
            hooks.Install(typeof(CleanableObject), "CleanFully", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreClean))));
            PatchHealth.Report("Dirt textures", hooks);
        }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(DirtPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[DirtPatches] " + error); } catch { } }
        // Cleaner.LateUpdate runs every frame for every broom: plain try/catch, not PatchGuard (no
        // closure per call). Report never throws.
        private static bool PreHold(Cleaner __instance, out InteractionContext.Scope __state)
        {
            __state = default(InteractionContext.Scope);
            try
            {
                if (__instance == null) return true;
                var item = CleanerItemRef != null ? CleanerItemRef(__instance) : ItemComponents.Read<ShipItem>(__instance, "item");
                var itemSync = ItemSync.Instance;
                if (item != null && item.held == null && itemSync != null && itemSync.IsRemoteBroomVisualItem(item, out bool sweepPulse))
                {
                    AnimateRemoteBroomVisual(__instance, sweepPulse);
                    return false;
                }
                var sync = DirtSync.Instance;
                if (sync == null || !sync.Connected || InteractionContext.Suppressed) return true;
                if (item?.held != null)
                    __state = InteractionContext.Begin(item.held.GetHeldItem() == item ? InteractionSource.ActiveHold : InteractionSource.RemoteApply);
            }
            catch (Exception e) { Report(e); }
            return true;
        }

        private static void AnimateRemoteBroomVisual(Cleaner cleaner, bool sweepPulse)
        {
            var skinned = CleanerSkinnedBroomRef != null ? CleanerSkinnedBroomRef(cleaner) : null;
            if (skinned != null && !skinned.enabled) skinned.enabled = true;
            var stat = CleanerStaticBroomRef != null ? CleanerStaticBroomRef(cleaner) : null;
            if (stat != null && stat.enabled) stat.enabled = false;

            if (cleaner.activated)
            {
                cleaner.targetSidesweep = cleaner.targetSidesweep > 0f ? -1f : 1f;
                cleaner.activated = false;
            }
            else if (!sweepPulse)
            {
                cleaner.targetSidesweep = 0f;
            }

            float dt = Time.deltaTime;
            var movingBroom = CleanerMovingBroomRef != null ? CleanerMovingBroomRef(cleaner) : cleaner.transform.parent;
            if (movingBroom != null)
            {
                float rotAmt = CleanerSidesweepRotRef != null ? CleanerSidesweepRotRef(cleaner) : 0f;
                float movAmt = CleanerSidesweepMovRef != null ? CleanerSidesweepMovRef(cleaner) : 0f;
                float t = dt * 5f;
                movingBroom.localRotation = Quaternion.Slerp(movingBroom.localRotation, Quaternion.Euler(0f, 0f, cleaner.targetSidesweep * rotAmt), t);
                movingBroom.localPosition = Vector3.Lerp(movingBroom.localPosition, new Vector3(cleaner.targetSidesweep * movAmt, 0f, 0f), t);
            }

            var bone = CleanerBoneRef != null ? CleanerBoneRef(cleaner) : null;
            if (bone != null)
            {
                float boneMult = CleanerBoneMultRef != null ? CleanerBoneMultRef(cleaner) : 1f;
                bone.transform.localPosition = Vector3.Lerp(bone.transform.localPosition, new Vector3(0f, -0.5f, 0f), dt * boneMult);
            }

            var audio = CleanerAudioRef != null ? CleanerAudioRef(cleaner) : null;
            if (audio != null)
            {
                if (audio.volume != 0f) audio.volume = 0f;
                if (audio.isPlaying) audio.Stop();
            }

            var particles = CleanerParticlesRef != null ? CleanerParticlesRef(cleaner) : null;
            if (particles != null)
            {
                var emission = particles.emission;
                if (emission.enabled) emission.enabled = false;
            }
        }
        private static void PreOrder(out InteractionContext.Scope __state)
        {
            __state = default(InteractionContext.Scope);
            // Concrete UI command. Failed affordability checks never reach CleanFully.
            try { if (!InteractionContext.Suppressed) __state = InteractionContext.Begin(InteractionSource.LocalInput); }
            catch (Exception e) { Report(e); }
        }
        private static void EndScope(ref InteractionContext.Scope __state)
        {
            try { __state.Dispose(); }
            catch (Exception e) { Report(e); }
        }
        private static bool PreStroke(CleanableObject paintedObject, out Stroke __state)
        {
            __state = default(Stroke);
            try
            {
                var sync = DirtSync.Instance;
                // ItemSync uses a pointer marker for broom animation. It is not a local hand.
                if (InteractionContext.Suppressed || (sync != null && sync.IsClient &&
                    !InteractionContext.HasInput && DirtSync.Registered(paintedObject))) return false;
                if (sync != null && sync.BeforeStroke(paintedObject))
                    __state = new Stroke { Active = true, Color = Input.GetKey("v") };
            }
            catch (Exception e) { Report(e); }
            return true;
        }
        private static void PostStroke(CleanableObject paintedObject, Vector2 offset, Stroke __state)
        {
            if (!__state.Active) return;
            try { DirtSync.Instance?.AfterStroke(paintedObject, offset, __state.Color); }
            catch (Exception e) { Report(e); }
        }
        private static bool PreCoat(CleanableObject paintedObject)
            => PatchGuard.Prefix(() => !(DirtSync.Instance?.IsClient == true && GameState.playing && !GameState.currentlyLoading &&
                !InteractionContext.Suppressed && DirtSync.Registered(paintedObject)), Report);
        private static void PreCleanableStart(CleanableObject __instance, out CleanableStartState __state)
        {
            __state = default(CleanableStartState);
            try
            {
                if (__instance == null) return;
                var owner = __instance.GetComponentInParent<BoatCloneDirt>();
                if (owner == null) return;
                owner.PrepareBeforeCleanableStart(__instance, out var preserved, out var previousDm);
                __state = new CleanableStartState { Owner = owner, PreservedExtraSlots = preserved, PreviousDirtMaterial = previousDm };
            }
            catch (Exception e) { Report(e); }
        }
        private static Exception EndCleanableStart(CleanableObject __instance, Exception __exception, CleanableStartState __state)
        {
            if (__state.Owner != null && __instance != null)
            {
                try { __state.Owner.FinishAfterCleanableStart(__instance, __state.PreservedExtraSlots, __state.PreviousDirtMaterial); }
                catch (Exception e) { Report(e); }
            }
            return __exception;
        }
        // Vanilla BoatCustomColors.ApplyMaterial reads renderer.materials on 2-slot hull meshes,
        // leaking a throwaway slot-1 Material copy on every repaint and instantiating slot-0 dirt
        // materials prematurely (including on inactive BoatPartOptions that never run Start()).
        private static bool PreApplyColorMaterial(MeshRenderer renderer, Material mat)
        {
            try
            {
                if (renderer == null) return false;
                var slots = renderer.sharedMaterials;
                if (slots == null || slots.Length == 0) return false;
                if (slots.Length <= 1)
                {
                    if (renderer.sharedMaterial != mat)
                        renderer.sharedMaterial = mat;
                    return false;
                }
                if (slots[1] != mat)
                {
                    slots[1] = mat;
                    renderer.sharedMaterials = slots;
                }
                return false;
            }
            catch (Exception e)
            {
                Report(e);
                return true;
            }
        }
        private static void PostTexture(CleanableObject __instance) => PatchGuard.Run(() => DirtSync.Instance?.TextureChanged(__instance), Report);
        private static bool PreClean(CleanableObject __instance) => PatchGuard.Prefix(() => !(DirtSync.Instance?.CleanFully(__instance) ?? false), Report);
    }
}
