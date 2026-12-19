using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates the on/off state and fuel or health value of known scene lights.
    /// ItemSync handles ownership and movement.
    /// </summary>
    public sealed class LightSync
    {
        public static LightSync Instance { get; private set; }

        private readonly CoopNet _net;
        private readonly List<ShipItemLight> _lights = new List<ShipItemLight>();
        private readonly List<ShipItem> _sceneBuffer = new List<ShipItem>();
        private const float RefreshInterval = 4f;
        private float _refreshTimer = RefreshInterval;
        private string _last = "—";
        private long _lastTick;

        private static FieldInfo _fOn;
        private static MethodInfo _miSetLight;
        private static Action<ShipItemLight, bool> _setLight;
        private static AccessTools.FieldRef<ShipItemLight, bool> _onRef;
        private static readonly AccessTools.FieldRef<ShipItemLight, Material> PaperOn = FieldRef<Material>("paperOnMat");
        private static readonly AccessTools.FieldRef<ShipItemLight, Material> PaperOff = FieldRef<Material>("paperOffMat");
        private static readonly AccessTools.FieldRef<ShipItemLight, Renderer> Paper = FieldRef<Renderer>("paperRenderer");
        private static readonly AccessTools.FieldRef<ShipItemLight, Light> NativeLight = FieldRef<Light>("light");
        private static ConditionalWeakTable<ShipItemLight, LightProjection> Projections =
            new ConditionalWeakTable<ShipItemLight, LightProjection>();

        private sealed class LightProjection
        {
            internal bool Ready, Pending, On, Hidden;
            internal float Health;
            internal Light[] Emitters;
            internal LightHalo[] Halos;
            internal bool[] EmitterEnabled, HaloEnabled;
        }

        private static AccessTools.FieldRef<ShipItemLight, T> FieldRef<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<ShipItemLight, T>(name); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[LightSync] " + name + ": " + e.Message); return null; }
        }

        private static LightProjection NewProjection(ShipItemLight _) => new LightProjection();

        internal static void BeforeNativeLoad(ShipItemLight light)
        {
            // A repeated load of an already visible paper lantern must not cache its unlit
            // material as the source material for future ignitions.
            if (light != null && Paper != null && PaperOn != null && Paper(light) != null &&
                PaperOn(light) != null)
                Paper(light).sharedMaterial = PaperOn(light);
        }

        internal static void AfterNativeLoad(ShipItemLight light)
        {
            if (light == null) return;
            var state = Projections.GetValue(light, NewProjection);
            state.Ready = true;
            if (state.Pending) ApplyState(light, state.On, state.Health);
            else ReassertHiddenEmitters(state);
        }

        internal static bool HasPendingProjection(ShipItemLight light)
            => light != null && Projections.TryGetValue(light, out var state) && state.Pending;

        internal static bool TryGetPendingProjection(ShipItemLight light, out bool on, out float health)
        {
            on = false; health = 0f;
            if (light == null || !Projections.TryGetValue(light, out var state) || !state.Pending) return false;
            on = state.On; health = state.Health;
            return true;
        }

        // Inventory visibility is presentation only, never an on/off or fuel mutation.
        // Belt avatars have their own emitter and must not be changed here.
        internal static void SetWorldEmissionVisible(ShipItemLight light, bool visible)
        {
            if (light == null) return;
            var state = Projections.GetValue(light, NewProjection);
            if (!visible)
            {
                if (!state.Hidden)
                {
                    state.Emitters = light.GetComponentsInChildren<Light>(true);
                    state.Halos = light.GetComponentsInChildren<LightHalo>(true);
                    state.EmitterEnabled = new bool[state.Emitters.Length];
                    state.HaloEnabled = new bool[state.Halos.Length];
                    for (int i = 0; i < state.Emitters.Length; i++)
                        state.EmitterEnabled[i] = state.Emitters[i] != null && state.Emitters[i].enabled;
                    for (int i = 0; i < state.Halos.Length; i++)
                        state.HaloEnabled[i] = state.Halos[i] != null && state.Halos[i].HaloActive();
                    state.Hidden = true;
                }
                ReassertHiddenEmitters(state);
                return;
            }
            if (!state.Hidden) return;
            state.Hidden = false;
            float health = state.Pending ? state.Health : light.health;
            bool on = IsOn(light) && health > 0f;
            // Recompute native emission from the current fuel/state. The state captured
            // when hidden may be stale after an authoritative burnout.
            ApplyState(light, on, health);
            var native = NativeLight != null ? NativeLight(light) : null;
            for (int i = 0; i < state.Emitters.Length; i++)
                if (state.Emitters[i] != null && state.Emitters[i] != native)
                    state.Emitters[i].enabled = on && state.EmitterEnabled[i];
            for (int i = 0; i < state.Halos.Length; i++)
            {
                var halo = state.Halos[i];
                if (halo == null) continue;
                var emitter = halo.light != null ? halo.light : halo.GetComponent<Light>();
                bool nativeHalo = native != null && (emitter == native || halo.copyColorLight == native);
                halo.ToggleHalo(on && (nativeHalo || state.HaloEnabled[i]));
                if (nativeHalo && emitter != null && emitter != native) emitter.enabled = on;
            }
            state.Emitters = null; state.Halos = null; state.EmitterEnabled = null; state.HaloEnabled = null;
        }

        internal static void OnNativeHaloStarted(LightHalo halo)
        {
            var lamp = halo != null ? halo.GetComponentInParent<ShipItemLight>() : null;
            if (lamp == null || !Projections.TryGetValue(lamp, out var state) || !state.Hidden) return;
            for (int i = 0; i < state.Halos.Length; i++)
                if (state.Halos[i] == halo)
                {
                    state.HaloEnabled[i] = halo.HaloActive();
                    break;
                }
            ReassertHiddenEmitters(state);
        }

        private static void ReassertHiddenEmitters(LightProjection state)
        {
            if (!state.Hidden) return;
            foreach (var emitter in state.Emitters)
                if (emitter != null) emitter.enabled = false;
            foreach (var halo in state.Halos)
                if (halo != null) halo.ToggleHalo(false);
        }

        public float SnapshotHz = 2f;
        public int LightCount => _lights.Count;

        public string LightText
        {
            get
            {
                string last = "—";
                if (_lastTick != 0)
                {
                    long age = _net.Clock.ServerTick - _lastTick;
                    if (age < 0) age = 0;
                    last = _last + " " + age + "ms";
                }
                return _lights.Count + " pcs · " + last;
            }
        }

        public LightSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        public void Tick(float dt)
        { if (SessionGateway.IsConnected(_net)) RefreshLights(dt); }
        public void NotifyLocalLightChanged(ShipItemLight light)
        {
            if (InteractionContext.Suppressed || ItemOperationCapture.Absorb() || light == null) return;
            ItemSync.Instance?.NotifyItemStateChanged(light, "light-change");
            if (SessionGateway.IsConnected(_net)) Remember("light '" + light.name + "' " + (IsOn(light) ? "on" : "off"));
        }
        // Retain registered message slots; Protocol 64 sends all light state through item identity/revision.
        public void OnLightRequest(LightRequestMsg msg, LiteNetLib.NetPeer fromPeer) { }
        public void OnLightState(LightStateMsg msg, LiteNetLib.NetPeer fromPeer) { }
        internal static void ApplyState(ShipItemLight light, bool on, float health)
        {
            if (light == null) return;
            var projection = Projections.GetValue(light, NewProjection);
            on = on && health > 0f;
            // Spawns and shared late-update can run before the native OnLoad. On a paper
            // lantern it must cache the prefab's original material before we touch it.
            if (!projection.Ready && (PaperOff == null || (PaperOff(light) != null &&
                (PaperOn == null || PaperOn(light) == null))))
            {
                projection.Pending = true;
                projection.On = on;
                projection.Health = health;
                ReassertHiddenEmitters(projection);
                return;
            }
            light.health = health;
            light.amount = on ? 1f : 0f;
            projection.Ready = true; // Ordinary lantern, or OnLoad has already cached its material.
            projection.Pending = false;
            try
            {
                // Called every frame for every shared light on a client: a delegate, not Invoke
                // (which allocates an argument array and a box per call).
                if (_miSetLight == null)
                {
                    _miSetLight = typeof(ShipItemLight).GetMethod("SetLight", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_miSetLight != null)
                        try { _setLight = (Action<ShipItemLight, bool>)Delegate.CreateDelegate(typeof(Action<ShipItemLight, bool>), _miSetLight); }
                        catch (Exception e) { Plugin.Logger.LogWarning("[LightSync] SetLight delegate: " + e.Message); }
                }
                if (_setLight != null) _setLight(light, on);
                else if (_miSetLight != null) _miSetLight.Invoke(light, new object[] { on });
                else if (_fOn != null) _fOn.SetValue(light, on);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[LightSync] SetLight failed: " + e.Message); }
            finally { ReassertHiddenEmitters(projection); }
        }

        internal static bool IsOn(ShipItemLight light)
        {
            if (light == null) return false;
            if (Projections.TryGetValue(light, out var projection) && projection.Pending) return projection.On;
            try
            {
                if (_fOn == null)
                {
                    _fOn = typeof(ShipItemLight).GetField("on", BindingFlags.NonPublic | BindingFlags.Instance);
                    // Read every frame per shared light on a client: a field ref does not box.
                    if (_fOn != null)
                        try { _onRef = AccessTools.FieldRefAccess<ShipItemLight, bool>(_fOn); }
                        catch (Exception e) { Plugin.Logger.LogWarning("[LightSync] on field ref: " + e.Message); }
                }
                if (_onRef != null) return _onRef(light);
                return _fOn != null && (bool)_fOn.GetValue(light);
            }
            catch { return light != null && light.amount >= 1f; }
        }

        internal void InvalidateLightCount() => _refreshTimer = RefreshInterval;

        private void RefreshLights(float dt)
        {
            // Light state uses ItemSync; this scan is only a diagnostic count.
            // Cache zero too. New lights invalidate the count on Awake.
            _refreshTimer += dt;
            if (_refreshTimer < RefreshInterval) return;
            _refreshTimer = 0f;
            _lights.Clear();
            // Lights are ship items: the shared registry replaces a scene search of their own (same set:
            // both see only active objects). Count active lights without allocating hierarchy paths.
            ShipItemRegistry.Snapshot(_sceneBuffer);
            for (int i = 0; i < _sceneBuffer.Count; i++)
            {
                if (_sceneBuffer[i] is ShipItemLight light && light != null)
                    _lights.Add(light);
            }
            _sceneBuffer.Clear();
        }

        private void Remember(string text)
        {
            _last = text;
            _lastTick = _net.Clock.ServerTick;
        }

        public void Clear()
        {
            // Items.Clear restores hidden survivors first. Do not replay pending light
            // snapshots from an old session into a reused scene during the next load.
            Projections = new ConditionalWeakTable<ShipItemLight, LightProjection>();
            _lights.Clear();
            _sceneBuffer.Clear();
            InvalidateLightCount();
            _last = "—";
            _lastTick = 0L;
        }
    }

    public static class LightPatches
    {
        public static void Apply(Harmony harmony)
        {
            bool alt = TryPatch(harmony, "OnAltActivate", Type.EmptyTypes, nameof(PostLightChanged));
            // ShipItemLight.OnItemClick delegates all native refueling to LoadFuel. Its
            // ItemOperation capture owns the result; do not also send an absolute State.
            bool load = false;
            try
            {
                var method = typeof(ShipItemLight).GetMethod(nameof(ShipItemLight.OnLoad), BindingFlags.Public | BindingFlags.Instance);
                if (method != null)
                {
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(LightPatches), nameof(PreLightLoad)),
                        postfix: new HarmonyMethod(typeof(LightPatches), nameof(PostLightLoad)));
                    load = true;
                }
            }
            catch (Exception e) { Report(e); }
            bool halo = false;
            try
            {
                var method = typeof(LightHalo).GetMethod("Start", BindingFlags.NonPublic | BindingFlags.Instance);
                if (method != null)
                {
                    harmony.Patch(method, postfix: new HarmonyMethod(typeof(LightPatches), nameof(PostHaloStart)));
                    halo = true;
                }
            }
            catch (Exception e) { Report(e); }
            Plugin.Logger.LogInfo("[LightPatches] Light patches: Alt=" + alt + ", OnLoad=" + load + ", HaloStart=" + halo);
            SailwindCoop.Runtime.PatchHealth.Report("Lights", (alt ? 1 : 0) + (load ? 1 : 0) + (halo ? 1 : 0), 3);
        }

        private static bool TryPatch(Harmony harmony, string method, Type[] args, string postfixName)
        {
            try
            {
                var mi = typeof(ShipItemLight).GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null);
                if (mi == null) return false;
                var postfix = new HarmonyMethod(typeof(LightPatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
                var prefix = new HarmonyMethod(typeof(LightPatches).GetMethod(nameof(PreLightChanged), BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, prefix: prefix, postfix: postfix);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[LightPatches] " + method + ": " + e.Message);
                return false;
            }
        }

        private static void PreLightLoad(ShipItemLight __instance)
            => SailwindCoop.Runtime.PatchGuard.Run(() => LightSync.BeforeNativeLoad(__instance), Report);
        private static void PostLightLoad(ShipItemLight __instance)
            => SailwindCoop.Runtime.PatchGuard.Run(() => LightSync.AfterNativeLoad(__instance), Report);
        private static void PostHaloStart(LightHalo __instance)
            => SailwindCoop.Runtime.PatchGuard.Run(() => LightSync.OnNativeHaloStarted(__instance), Report);

        private struct LightBefore { internal bool Captured, On; internal float Health; }
        private static void PreLightChanged(ShipItemLight __instance, out LightBefore __state)
        {
            var state = new LightBefore();
            SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__instance == null) return;
                state.Captured = true; state.On = LightSync.IsOn(__instance); state.Health = __instance.health;
            }, Report);
            __state = state;
        }
        private static void PostLightChanged(ShipItemLight __instance, LightBefore __state)
            => SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__state.Captured && __instance != null &&
                    (__state.On != LightSync.IsOn(__instance) || !__state.Health.Equals(__instance.health)))
                    LightSync.Instance?.NotifyLocalLightChanged(__instance);
            }, Report);
        private static void Report(Exception error)
        { try { Plugin.Logger?.LogWarning("[LightPatches] " + error); } catch { } }
    }
}
