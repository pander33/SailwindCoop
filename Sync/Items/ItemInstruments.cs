using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class ItemComponents
    {
        private static readonly Dictionary<int, bool> SpyglassLoweredTarget = new Dictionary<int, bool>();
        private static readonly Dictionary<int, float> SpyglassRemoteTargetOffset = new Dictionary<int, float>();
        private static readonly Dictionary<int, int> SpyglassLastSlewFrame = new Dictionary<int, int>();
        private static readonly Dictionary<int, float> CompassRemoteDialOpen = new Dictionary<int, float>();
        private static readonly Dictionary<ChronometerLatitude, ShipItemCompass> ChronoToCompass =
            new Dictionary<ChronometerLatitude, ShipItemCompass>();
        private static readonly Dictionary<ChronometerLatitude, float> ChronoPendingRot =
            new Dictionary<ChronometerLatitude, float>();
        private static readonly HashSet<ChronometerLatitude> DirtyLocalChronos =
            new HashSet<ChronometerLatitude>();
        private static readonly Dictionary<int, float> TotemRemoteCharge = new Dictionary<int, float>();
        private static readonly AccessTools.FieldRef<ShipItemCompass, Quaternion> CompassActiveRotRef =
            InitInstrumentFieldRef<ShipItemCompass, Quaternion>("sundialActiveRot");
        private static readonly AccessTools.FieldRef<ShipItemCompass, Quaternion> CompassFoldedRotRef =
            InitInstrumentFieldRef<ShipItemCompass, Quaternion>("sundialFoldedRot");
        private static readonly AccessTools.FieldRef<ChronometerLatitude, float> ChronoCurrentRotRef =
            InitInstrumentFieldRef<ChronometerLatitude, float>("currentRot");
        private static readonly AccessTools.FieldRef<ShipItemTotem, bool> TotemCastingRef =
            InitInstrumentFieldRef<ShipItemTotem, bool>("casting");
        private static readonly AccessTools.FieldRef<ShipItemTotem, float> TotemCastingTimeRef =
            InitInstrumentFieldRef<ShipItemTotem, float>("castingTime");
        private static readonly AccessTools.FieldRef<ShipItemTotem, ParticleSystem> TotemParticlesRef =
            InitInstrumentFieldRef<ShipItemTotem, ParticleSystem>("castParticles");
        private static readonly AccessTools.FieldRef<ShipItemTotem, Renderer> TotemRendererRef =
            InitInstrumentFieldRef<ShipItemTotem, Renderer>("totem");
        private static readonly AccessTools.FieldRef<ShipItemTotem, AudioSource> TotemAudioRef =
            InitInstrumentFieldRef<ShipItemTotem, AudioSource>("castAudio");

        private static AccessTools.FieldRef<T, TField> InitInstrumentFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly MethodInfo SpyUpdateMovingParts =
            typeof(ShipItemSpyglass).GetMethod("UpdateMovingParts", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo SpyUpdateCapsuleCol =
            typeof(ShipItemSpyglass).GetMethod("UpdateCapsuleCol", BindingFlags.NonPublic | BindingFlags.Instance);

        internal static void ClearSpyglassTargets()
        {
            SpyglassLoweredTarget.Clear();
            SpyglassRemoteTargetOffset.Clear();
            SpyglassLastSlewFrame.Clear();
            CompassRemoteDialOpen.Clear();
            DirtyLocalChronos.Clear();
            ChronoPendingRot.Clear();
            ChronoToCompass.Clear();
            TotemRemoteCharge.Clear();
        }

        internal static void ClearSpyglassTarget(ShipItemSpyglass spy)
        {
            if (spy == null) return;
            int id = spy.GetInstanceID();
            SpyglassLoweredTarget.Remove(id);
            SpyglassRemoteTargetOffset.Remove(id);
            SpyglassLastSlewFrame.Remove(id);
        }

        internal static void SetRemoteSpyglassTarget(ShipItemSpyglass spy, float targetOffset)
        {
            if (spy == null) return;
            int id = spy.GetInstanceID();
            if (!SpyglassRemoteTargetOffset.ContainsKey(id))
                spy.heldRotationOffset = targetOffset;
            SpyglassRemoteTargetOffset[id] = targetOffset;
        }

        internal static void TickRemoteSpyglassSlew(ShipItemSpyglass spy, float dt)
        {
            if (spy == null || spy.held != null) return;
            int id = spy.GetInstanceID();
            int frame = Time.frameCount;
            if (SpyglassLastSlewFrame.TryGetValue(id, out int lastFrame) && lastFrame == frame) return;
            SpyglassLastSlewFrame[id] = frame;
            if (!SpyglassRemoteTargetOffset.TryGetValue(id, out float target)) return;
            if (!Mathf.Approximately(spy.heldRotationOffset, target))
                spy.heldRotationOffset = Mathf.MoveTowards(spy.heldRotationOffset, target, Mathf.Max(0f, dt) * 70f);
        }

        internal static void UnfoldRemoteCompassSundial(ShipItemCompass compass)
        {
            if (compass == null || compass.sunCompassSundial == null) return;
            Quaternion activeRot = CompassActiveRotRef != null ? CompassActiveRotRef(compass) : Read<Quaternion>(compass, "sundialActiveRot");
            Quaternion foldedRot = CompassFoldedRotRef != null ? CompassFoldedRotRef(compass) : Read<Quaternion>(compass, "sundialFoldedRot");
            int id = compass.GetInstanceID();
            float open = CompassRemoteDialOpen.TryGetValue(id, out float prev) ? prev : 0f;
            open = Mathf.MoveTowards(open, 1f, Mathf.Max(0f, Time.deltaTime) * 8f);
            CompassRemoteDialOpen[id] = open;
            compass.sunCompassSundial.localRotation = Quaternion.Slerp(foldedRot, activeRot, open);
        }

        internal static void ClearRemoteCompassState(ShipItemCompass compass)
        {
            if (compass != null) CompassRemoteDialOpen.Remove(compass.GetInstanceID());
        }

        internal static void MarkLocalChronometerDirty(ShipItemCompass compass)
        {
            if (compass == null || compass.chronoLatitude == null) return;
            ChronoToCompass[compass.chronoLatitude] = compass;
            DirtyLocalChronos.Add(compass.chronoLatitude);
        }

        internal static void ApplyChronometerStart(ChronometerLatitude chrono)
        {
            if (chrono == null || ChronoCurrentRotRef == null) return;
            if (ChronoPendingRot.TryGetValue(chrono, out float pending))
                ChronoCurrentRotRef(chrono) = pending;
        }

        internal static void FlushDirtyChronometer(ChronometerLatitude chrono)
        {
            if (DirtyLocalChronos.Count == 0 || chrono == null || !DirtyLocalChronos.Remove(chrono)) return;
            if (!ChronoToCompass.TryGetValue(chrono, out var compass) || compass == null)
            {
                compass = chrono.GetComponentInParent<ShipItemCompass>();
                if (compass == null) return;
                ChronoToCompass[chrono] = compass;
            }
            if (ChronoCurrentRotRef == null) return;
            float rot = Mathf.Clamp(ChronoCurrentRotRef(chrono), -45f, -11f);
            ChronoPendingRot[chrono] = rot;
            if (!compass.amount.Equals(rot))
            {
                compass.amount = rot;
                ItemSync.Instance?.NotifyItemStateChanged(compass, "chronometer latitude");
            }
        }

        internal static void ApplyRemoteChronometer(ShipItemCompass compass, float amount)
        {
            if (compass == null || compass.chronoLatitude == null) return;
            if (amount < -45.5f || amount > -10.5f) return;
            var chrono = compass.chronoLatitude;
            ChronoToCompass[chrono] = compass;
            float rot = Mathf.Clamp(amount, -45f, -11f);
            ChronoPendingRot[chrono] = rot;
            if (ChronoCurrentRotRef != null)
            {
                float cur = ChronoCurrentRotRef(chrono);
                if (!Mathf.Approximately(cur, rot))
                    ChronoCurrentRotRef(chrono) = rot;
            }
        }

        internal static void ApplyRemoteTotemCharge(ShipItemTotem totem, float amount)
        {
            if (totem == null) return;
            int id = totem.GetInstanceID();
            if (totem.health < 0f || amount <= 0.001f)
                TotemRemoteCharge.Remove(id);
            else
                TotemRemoteCharge[id] = Mathf.Clamp(amount, 0f, 0.98f);
        }

        internal static void ResetTotemCasting(ShipItemTotem totem)
        {
            if (totem == null || totem.health < 0f) return;
            if (TotemCastingRef != null) TotemCastingRef(totem) = false;
            if (TotemCastingTimeRef != null) TotemCastingTimeRef(totem) = 0f;
            ParticleSystem ps = TotemParticlesRef != null ? TotemParticlesRef(totem) : null;
            if (ps != null)
            {
                var emission = ps.emission;
                emission.enabled = false;
            }
            AudioSource castAudio = TotemAudioRef != null ? TotemAudioRef(totem) : null;
            if (castAudio != null)
            {
                if (castAudio.isPlaying) castAudio.Stop();
                castAudio.enabled = false;
            }
        }

        internal static bool HandleTotemLateUpdate(ShipItemTotem totem)
        {
            if (totem == null) return true;
            var itemSync = ItemSync.Instance;
            if (itemSync == null || !itemSync.IsConnectedSession) return true;

            int id = totem.GetInstanceID();
            if (totem.held != null)
            {
                TotemRemoteCharge.Remove(id);
                if (TotemCastingRef != null && TotemCastingTimeRef != null)
                {
                    bool casting = TotemCastingRef(totem);
                    float castingTime = TotemCastingTimeRef(totem);
                    ParticleSystem ps = TotemParticlesRef != null ? TotemParticlesRef(totem) : null;
                    float dur = ps != null ? ps.main.duration : 3f;
                    float targetAmt = casting && totem.sold && totem.health > -1f && dur > 0.01f
                        ? Mathf.Clamp(Mathf.Round(Mathf.Clamp01(castingTime / dur) * 10f) / 10f, 0.1f, 0.9f)
                        : 0f;
                    if (!totem.amount.Equals(targetAmt))
                    {
                        totem.amount = targetAmt;
                        itemSync.NotifyItemStateChanged(totem, "totem charge");
                    }
                }
                return true;
            }

            if (totem.health < 0f || !itemSync.IsRemoteHeld(totem) ||
                !TotemRemoteCharge.TryGetValue(id, out float charge) || charge <= 0.001f)
            {
                TotemRemoteCharge.Remove(id);
                if (totem.health >= 0f && totem.amount > 0f && !itemSync.IsRemoteHeld(totem))
                    totem.amount = 0f;
                return true;
            }

            ParticleSystem remotePs = TotemParticlesRef != null ? TotemParticlesRef(totem) : null;
            if (remotePs != null)
            {
                var emission = remotePs.emission;
                emission.enabled = true;
                emission.rateOverTime = charge * totem.maxEmission;
            }
            AudioSource castAudio = TotemAudioRef != null ? TotemAudioRef(totem) : null;
            if (castAudio != null)
            {
                castAudio.volume = Mathf.Clamp01(charge * 0.6f);
                castAudio.pitch = totem.basePitch + charge;
                if (castAudio.volume > 0f && !castAudio.isPlaying)
                {
                    castAudio.enabled = true;
                    castAudio.Play();
                }
            }
            Renderer totemRend = TotemRendererRef != null ? TotemRendererRef(totem) : null;
            if (totemRend != null && totemRend.sharedMaterial != null)
            {
                Color c = Color.Lerp(totemRend.sharedMaterial.GetColor("_EmissionColor"), totem.maxColor * 3f, charge * 0.08f);
                totemRend.material.SetColor("_EmissionColor", c);
            }
            return false;
        }

        internal static void SetSpyglassTarget(ShipItemSpyglass spy, bool lowered)
        {
            if (spy != null) SpyglassLoweredTarget[spy.GetInstanceID()] = lowered;
        }

        internal static float QuantizeSpyglassZoom(float zoom)
            => Mathf.Round(Mathf.Clamp01(zoom) * 20f) / 20f;

        private static bool IsSpyglassLowered(ShipItemSpyglass spy)
        {
            if (spy == null || spy.held == null) return false;
            try
            {
                if (Read<bool>(spy, "rotating") && SpyglassLoweredTarget.TryGetValue(spy.GetInstanceID(), out bool target))
                    return target;
            }
            catch { }
            return spy.heldRotationOffset < -10f;
        }

        private static void CaptureInstruments(ShipItem item, ItemDetails state)
        {
            if (item is ShipItemClock clock) { state.HasClock = true; state.ClockOpen = Read<bool>(clock, "lidOpen"); }
            if (item is ShipItemQuadrant quadrant) { state.HasQuadrant = true; state.QuadrantInspect = Read<bool>(quadrant, "inspecting"); }
            if (item is ShipItemScroll scroll)
            { state.HasScroll = true; state.ScrollOpen = Read<Renderer>(scroll, "page")?.enabled ?? false; state.ScrollPage = Read<int>(scroll, "currentPage"); }
            if (item is ShipItemTotem totem) { state.HasTotem = true; state.TotemSpent = totem.health < 0; }
            if (item is ShipItemSpyglass spy)
            {
                state.HasSpyglass = true;
                state.SpyglassZoom = QuantizeSpyglassZoom(Read<float>(spy, "currentZoom"));
                state.SpyglassLowered = IsSpyglassLowered(spy);
            }
        }
        private static void Animate(ShipItem item, string method, object target)
        {
            var call = item.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance);
            if (call == null) throw new MissingMethodException(item.GetType().Name, method);
            item.StartCoroutine((IEnumerator)call.Invoke(item, new[] { target }));
        }
        internal static void ApplyInstruments(ShipItem item, ItemDetails state)
        {
            if (state.HasClock && item is ShipItemClock clock && Read<bool>(clock, "lidOpen") != state.ClockOpen)
            {
                clock.StopAllCoroutines(); Set(clock, "lidOpen", state.ClockOpen); Set(clock, "lidAnimPlaying", true);
                Animate(clock, "RotateLid", state.ClockOpen ? 105f : 0f);
            }
            if (state.HasQuadrant && item is ShipItemQuadrant quadrant && Read<bool>(quadrant, "inspecting") != state.QuadrantInspect)
            {
                quadrant.StopAllCoroutines(); Set(quadrant, "inspecting", state.QuadrantInspect);
                Animate(quadrant, "SmoothlyRotate", Read<Quaternion>(quadrant, state.QuadrantInspect ? "inspectRot" : "initialRot"));
            }
            if (state.HasScroll && item is ShipItemScroll scroll)
            {
                var pages = Read<Texture[]>(scroll, "pages"); var page = Read<Renderer>(scroll, "page");
                if (pages != null && state.ScrollPage >= 0 && state.ScrollPage < pages.Length)
                { Set(scroll, "currentPage", state.ScrollPage); if (page != null) page.material.mainTexture = pages[state.ScrollPage]; }
                if (page != null) page.enabled = state.ScrollOpen;
                var filter = Read<MeshFilter>(scroll, "filter"); if (filter != null) filter.sharedMesh = Read<Mesh>(scroll, state.ScrollOpen ? "openMesh" : "closedMesh");
                Read<GameObject>(scroll, "arrowUp")?.SetActive(state.ScrollOpen && state.ScrollPage > 0);
                Read<GameObject>(scroll, "arrowDown")?.SetActive(state.ScrollOpen && pages != null && state.ScrollPage < pages.Length - 1);
            }
            if (state.HasTotem && item is ShipItemTotem totem && state.TotemSpent)
            {
                Set(totem, "casting", false); Set(totem, "castingTime", 0f);
                Read<Renderer>(totem, "rune").gameObject.SetActive(true);
                Read<Renderer>(totem, "totem").enabled = false; totem.GetComponent<Renderer>().enabled = false;
            }
            if (state.HasSpyglass && item is ShipItemSpyglass spy)
            {
                float zoom = float.IsNaN(state.SpyglassZoom) || float.IsInfinity(state.SpyglassZoom)
                    ? 0f : Mathf.Clamp01(state.SpyglassZoom);
                float cur = QuantizeSpyglassZoom(Read<float>(spy, "currentZoom"));
                if (!cur.Equals(QuantizeSpyglassZoom(zoom)))
                {
                    Set(spy, "currentZoom", zoom);
                    SpyUpdateMovingParts?.Invoke(spy, null);
                    if (Read<CapsuleCollider>(spy, "col") != null)
                        SpyUpdateCapsuleCol?.Invoke(spy, null);
                }
                if (spy.held == null)
                    SetRemoteSpyglassTarget(spy, state.SpyglassLowered ? -22f : 0f);
            }
        }
    }
    internal static class ItemInstrumentPatches
    {
        private struct SpyglassAltState
        {
            internal ItemDetails Details;
            internal float Offset;
            internal bool WasRotating;
        }

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            foreach (var type in new[] { typeof(ShipItemClock), typeof(ShipItemQuadrant) })
                hooks.Install(type, "OnAltActivate", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreState)), postfix: Callback(nameof(PostState))));
            hooks.Install(typeof(ShipItemSpyglass), "OnAltActivate", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreSpyglassAlt)), postfix: Callback(nameof(PostSpyglassAlt))));
            hooks.Install(typeof(ShipItemSpyglass), "OnScroll", new[] { typeof(float) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreState)), postfix: Callback(nameof(PostState))));
            hooks.Install(typeof(ShipItemSpyglass), "OnPickup", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostSpyglassReset))));
            hooks.Install(typeof(ShipItemSpyglass), "OnDrop", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostSpyglassReset))));
            hooks.Install(typeof(ShipItemSpyglass), "OnEnterInventory", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostSpyglassReset))));
            hooks.Install(typeof(ShipItemScroll), "OnScroll", new[] { typeof(float) }, m => harmony.Patch(m, prefix: Callback(nameof(PreState)), postfix: Callback(nameof(PostState))));
            hooks.Install(typeof(ShipItem), "OnPickup", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostShipItemPickup))));
            hooks.Install(typeof(ShipItemCompass), "OnDrop", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostCompassReset))));
            hooks.Install(typeof(ShipItemCompass), "OnEnterInventory", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostCompassReset))));
            hooks.Install(typeof(ShipItemCompass), "OnScroll", new[] { typeof(float) }, m => harmony.Patch(m, postfix: Callback(nameof(PostCompassScroll))));
            hooks.Install(typeof(ShipItemCompass), "ExtraLateUpdate", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostCompassLateUpdate))));
            hooks.Install(typeof(ChronometerLatitude), "Start", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostChronometerStart))));
            hooks.Install(typeof(ChronometerLatitude), "Update", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostChronometerUpdate))));
            hooks.Install(typeof(ShipItemTotem), "ExtraLateUpdate", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreTotemLateUpdate))));
            // Remote shared resource destruction is delivered by the authoritative lifecycle.
            hooks.Install(typeof(ShipItem), "DestroyItem", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreDestroy))));
            PatchHealth.Report("Special item visuals", hooks);
        }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ItemInstrumentPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[ItemInstrumentPatches] " + error); } catch { } }
        private static void PreSpyglassAlt(ShipItemSpyglass __instance, out SpyglassAltState __state)
        {
            var state = default(SpyglassAltState);
            PatchGuard.Run(() =>
            {
                if (__instance == null || !__instance.sold || !InteractionContext.HasInput || InteractionContext.Suppressed) return;
                state.Details = ItemComponents.Capture(__instance);
                state.Offset = __instance.heldRotationOffset;
                state.WasRotating = ItemComponents.Read<bool>(__instance, "rotating");
            }, Report);
            __state = state;
        }
        private static void PostSpyglassAlt(ShipItemSpyglass __instance, SpyglassAltState __state)
            => PatchGuard.Run(() =>
            {
                if (__state.Details == null || __instance == null || InteractionContext.Suppressed) return;
                bool nowRotating = ItemComponents.Read<bool>(__instance, "rotating");
                if (!__state.WasRotating && nowRotating)
                    ItemComponents.SetSpyglassTarget(__instance, __state.Offset == 0f);
                if (!__state.Details.Equals(ItemComponents.Capture(__instance)))
                    ItemSync.Instance?.NotifyItemStateChanged(__instance, "spyglass toggle");
            }, Report);
        private static void PostSpyglassReset(ShipItemSpyglass __instance)
            => PatchGuard.Run(() => ItemComponents.ClearSpyglassTarget(__instance), Report);
        private static void PreState(ShipItem __instance, out ItemDetails __state)
        {
            ItemDetails state = null;
            PatchGuard.Run(() => { if (__instance != null && __instance.sold && InteractionContext.HasInput && !InteractionContext.Suppressed) state = ItemComponents.Capture(__instance); }, Report);
            __state = state;
        }
        private static void PostState(ShipItem __instance, ItemDetails __state)
            => PatchGuard.Run(() => { if (__state != null && __instance != null && !InteractionContext.Suppressed && !__state.Equals(ItemComponents.Capture(__instance)))
                ItemSync.Instance?.NotifyItemStateChanged(__instance, "instrument target"); }, Report);
        private static void PostShipItemPickup(ShipItem __instance)
        {
            try
            {
                if (__instance is ShipItemCompass compass)
                    ItemComponents.ClearRemoteCompassState(compass);
                else if (__instance is ShipItemTotem totem)
                    ItemComponents.ApplyRemoteTotemCharge(totem, 0f);
            }
            catch (Exception error) { Report(error); }
        }
        private static void PostCompassReset(ShipItemCompass __instance)
        {
            try { ItemComponents.ClearRemoteCompassState(__instance); }
            catch (Exception error) { Report(error); }
        }
        private static void PostCompassScroll(ShipItemCompass __instance)
        {
            try
            {
                if (__instance != null && __instance.sold && InteractionContext.HasInput && !InteractionContext.Suppressed)
                    ItemComponents.MarkLocalChronometerDirty(__instance);
            }
            catch (Exception error) { Report(error); }
        }
        private static void PostChronometerStart(ChronometerLatitude __instance)
        {
            try { ItemComponents.ApplyChronometerStart(__instance); }
            catch (Exception error) { Report(error); }
        }
        private static void PostChronometerUpdate(ChronometerLatitude __instance)
        {
            try { ItemComponents.FlushDirtyChronometer(__instance); }
            catch (Exception error) { Report(error); }
        }
        private static bool PreTotemLateUpdate(ShipItemTotem __instance)
        {
            try { return ItemComponents.HandleTotemLateUpdate(__instance); }
            catch (Exception error) { Report(error); return true; }
        }
        private static void PostCompassLateUpdate(ShipItemCompass __instance)
        {
            try
            {
                if (__instance == null) return;
                if (__instance.held != null || __instance.sunCompassSundial == null)
                {
                    ItemComponents.ClearRemoteCompassState(__instance);
                    return;
                }
                if (ItemSync.Instance != null && ItemSync.Instance.IsRemoteInHand(__instance))
                    ItemComponents.UnfoldRemoteCompassSundial(__instance);
                else
                    ItemComponents.ClearRemoteCompassState(__instance);
            }
            catch (Exception error) { Report(error); }
        }

        private static bool PreDestroy(ShipItem __instance)
            => PatchGuard.Prefix(() => !(__instance is ShipItemTotem && (ItemSync.Instance?.IsRemoteSimulationItem(__instance) ?? false) &&
                !InteractionContext.HasInput && !InteractionContext.Suppressed), Report);
    }
}
