using System;
using System.Collections.Generic;
using System.Reflection;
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
            light.health = health;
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
        }

        internal static bool IsOn(ShipItemLight light)
        {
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
            bool item = TryPatch(harmony, "OnItemClick", new[] { typeof(PickupableItem) }, nameof(PostLightChanged));
            Plugin.Logger.LogInfo("[LightPatches] Light patches: Alt=" + alt + ", ItemClick=" + item);
            SailwindCoop.Runtime.PatchHealth.Report("Lights", (alt ? 1 : 0) + (item ? 1 : 0), 2);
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
