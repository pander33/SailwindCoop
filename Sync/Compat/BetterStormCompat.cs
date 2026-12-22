using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Better Storm appends nine vanilla WanderingStorm clones in catalog order. The
    /// host drives their centres, enabled state and weather activity. Each guest still renders
    /// the mod's weather and cloud effects relative to its own camera.</summary>
    internal sealed class BetterStormCompat
    {
        public const string Guid = "DogEggz.BetterStorm";
        private const ushort Present = 0x8000;
        private const int StormCount = 9;
        private const float RelocationDistanceSquared = 500f * 500f;

        private static BetterStormCompat _instance;
        internal static bool Ready => _instance != null && ModApi.ModSyncOwnership.AdapterMayRun(Guid);

        private readonly NetClock _clock;
        private readonly Dictionary<Component, Track> _tracks = new Dictionary<Component, Track>();
        private readonly Track[] _ordered = new Track[StormCount];
        private WanderingStorm[] _storms;
        private WeatherStorms _weather;
        private int _vanillaCount;
        private ushort _remoteMask;
        private bool _changingEnabled;
        private bool _warned;

        private object _plugin;
        private Type _controller;
        private object[] _ids;
        private PropertyInfo _definition, _showsCloud, _cloudDistance;
        private FieldInfo _definitionId;
        private MethodInfo _isEnabled, _setEnabled, _emitCloud, _applyMistCloud;
        private int _magneticMistId;

        private sealed class Track
        {
            internal Component Controller;
            internal WanderingStorm Storm;
            internal Vector3 LastPosition;
            internal long LastTick = long.MinValue;
            internal Vector3 LastVelPos;
            internal bool HasVelPos;
            internal readonly NetTransform Pose = new NetTransform
            {
                ToWorldPos = CoordSpace.RealToLocal,
                SmoothUnderruns = true,
            };
        }

        internal BetterStormCompat(NetClock clock) { _clock = clock ?? throw new ArgumentNullException(nameof(clock)); }

        internal void InstallPatches(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null || !info.Instance.enabled)
                return;
            _plugin = info.Instance;
            var pluginType = _plugin.GetType();
            var assembly = pluginType.Assembly;
            _controller = assembly.GetType("BetterStorm.ModStormController", true);
            var stormId = assembly.GetType("BetterStorm.CustomStormId", true);
            var definitionType = assembly.GetType("BetterStorm.StormDefinition", true);
            var ids = Enum.GetValues(stormId);
            if (ids.Length != StormCount) throw new InvalidOperationException("Better Storm's storm catalog has changed.");
            _ids = new object[StormCount];
            foreach (object id in ids)
            {
                int index = Convert.ToInt32(id);
                if (index < 0 || index >= StormCount) throw new InvalidOperationException("Better Storm's storm IDs have changed.");
                _ids[index] = id;
            }
            _magneticMistId = Convert.ToInt32(Enum.Parse(stormId, "MagneticMist"));

            _definition = AccessTools.DeclaredProperty(_controller, "Definition");
            _showsCloud = AccessTools.DeclaredProperty(_controller, "ShowsCloud");
            _cloudDistance = AccessTools.DeclaredProperty(_controller, "CloudDistance");
            _definitionId = AccessTools.DeclaredField(definitionType, "Id");
            _isEnabled = AccessTools.DeclaredMethod(pluginType, "IsEnabled", new[] { stormId });
            _setEnabled = AccessTools.DeclaredMethod(_controller, "SetModEnabled", new[] { typeof(bool) });
            _emitCloud = AccessTools.DeclaredMethod(_controller, "SetParticleEmission", new[] { typeof(bool) });
            _applyMistCloud = AccessTools.DeclaredMethod(_controller, "ApplyMistCloud", Type.EmptyTypes);
            var mist = assembly.GetType("BetterStorm.MistAurora", true);
            var mistVisible = AccessTools.PropertyGetter(mist, "Visible");
            var update = AccessTools.DeclaredMethod(_controller, "CustomUpdate", Type.EmptyTypes);
            if (_definition == null || _showsCloud == null || _cloudDistance == null || _definitionId == null ||
                _isEnabled == null || _setEnabled == null || _emitCloud == null || _applyMistCloud == null ||
                update == null || mistVisible == null ||
                AccessTools.DeclaredField(_controller, "player")?.FieldType != typeof(Transform) ||
                AccessTools.DeclaredField(_controller, "oneSecondTimer")?.FieldType != typeof(float) ||
                AccessTools.DeclaredField(_controller, "mistCloudShown")?.FieldType != typeof(bool))
                throw new MissingMemberException("Better Storm's controller no longer exposes the fields needed for co-op weather.");

            var patches = typeof(BetterStormCompat);
            harmony.Patch(update, prefix: new HarmonyMethod(patches, nameof(PreCustomUpdate)));
            harmony.Patch(_isEnabled, postfix: new HarmonyMethod(patches, nameof(PostIsEnabled)));
            harmony.Patch(_setEnabled, prefix: new HarmonyMethod(patches, nameof(PreSetEnabled)));
            harmony.Patch(mistVisible, prefix: new HarmonyMethod(patches, nameof(PreMistVisible)));
            _instance = this;
            Plugin.Logger.LogInfo("[BetterStorm] Custom storm sync ready for " + info.Metadata.Version + ".");
        }

        internal ushort CaptureEnabled(WanderingStorm[] storms)
        {
            if (!Ready || !Bind(storms)) return 0;
            try
            {
                int result = Present;
                for (int i = 0; i < StormCount; i++)
                {
                    var controller = _ordered[i]?.Controller;
                    if (controller != null && controller.gameObject.activeSelf) result |= 1 << i;
                }
                return (ushort)result;
            }
            catch (Exception e) { Warn(e); return 0; }
        }

        // Return the number of vanilla slots for WeatherStormSync to apply. A mismatch must never
        // apply a custom storm snapshot to a different storm or change an unrelated scene object.
        internal int Apply(WanderingStorm[] storms, StormStateMsg msg, float interpolationMs)
        {
            bool hostHasStorms = (msg.BetterStormEnabled & Present) != 0 && msg.Pos.Length >= StormCount;
            int hostVanillaCount = hostHasStorms ? msg.Pos.Length - StormCount : msg.Pos.Length;
            if (!Bind(storms)) return Mathf.Min(storms.Length, hostVanillaCount);

            if (!Ready) return Mathf.Min(_vanillaCount, hostVanillaCount);

            // Guests that chose to join without the host's mod set still receive vanilla storm slots.
            bool match = hostHasStorms && _vanillaCount == hostVanillaCount;
            _remoteMask = match ? msg.BetterStormEnabled : Present;
            try
            {
                _changingEnabled = true;
                for (int i = 0; i < StormCount; i++)
                {
                    Track track = _ordered[i];
                    bool enabled = IsEnabled(_remoteMask, i);
                    if (track.Controller.gameObject.activeSelf != enabled)
                        _setEnabled.Invoke(track.Controller, new object[] { enabled });
                    track.Storm.active = match && enabled && msg.Active[hostVanillaCount + i];
                    if (!match) continue;

                    Vector3 position = msg.Pos[hostVanillaCount + i];
                    if (float.IsNaN(position.x) || float.IsInfinity(position.x) ||
                        float.IsNaN(position.y) || float.IsInfinity(position.y) ||
                        float.IsNaN(position.z) || float.IsInfinity(position.z))
                        continue;

                    Vector3 vel = Vector3.zero;
                    bool relocated = (position - track.LastPosition).sqrMagnitude > RelocationDistanceSquared;
                    if (relocated)
                    {
                        track.Pose.Clear();
                        track.HasVelPos = false;
                    }
                    else if (track.HasVelPos && msg.Tick > track.LastTick)
                    {
                        double dtSec = (msg.Tick - track.LastTick) * 0.001;
                        if (dtSec > 0.0001 && dtSec <= 5.0)
                            vel = (position - track.LastVelPos) / (float)dtSec;
                    }

                    track.LastPosition = position;
                    track.LastVelPos = position;
                    track.LastTick = msg.Tick;
                    track.HasVelPos = true;
                    track.Pose.ToWorldPos = CoordSpace.RealToLocal;
                    track.Pose.SmoothUnderruns = true;
                    track.Pose.InterpDelayMs = interpolationMs;
                    track.Pose.Push(msg.Tick, position, track.Storm.transform.rotation, vel);
                    track.Pose.Apply(track.Storm.transform, _clock.ServerTimeMs);
                }
            }
            catch (Exception e) { Warn(e); }
            finally { _changingEnabled = false; }
            return Mathf.Min(_vanillaCount, hostVanillaCount);
        }

        internal void Tick()
        {
            if (!RemoteStateCurrent) return;
            double timeMs = _clock.ServerTimeMs;
            foreach (Track track in _ordered)
                if (track.Storm != null && track.Pose.HasData) track.Pose.Apply(track.Storm.transform, timeMs);
        }

        private bool Bind(WanderingStorm[] storms)
        {
            if (_instance != this) return false;
            if (_weather != null && _weather == WeatherStorms.instance && ReferenceEquals(_storms, storms) &&
                _tracks.Count == StormCount && TracksAlive())
                return true;
            Clear();
            int vanillaCount = storms.Length - StormCount;
            if (vanillaCount < 0) return false;
            try
            {
                for (int i = 0; i < StormCount; i++)
                {
                    WanderingStorm storm = storms[vanillaCount + i];
                    Component controller = storm == null ? null : storm.GetComponent(_controller);
                    object definition = controller == null ? null : _definition.GetValue(controller);
                    if (definition == null || Convert.ToInt32(_definitionId.GetValue(definition)) != i) { DropBindings(); return false; }
                    var track = new Track { Storm = storm, Controller = controller };
                    _ordered[i] = track;
                    _tracks.Add(controller, track);
                }
                _weather = WeatherStorms.instance;
                _storms = storms;
                _vanillaCount = vanillaCount;
                return true;
            }
            catch (Exception e) { DropBindings(); Warn(e); return false; }
        }

        internal void Clear()
        {
            bool restore = _remoteMask != 0;
            _remoteMask = 0;
            if (restore)
            {
                try
                {
                    for (int i = 0; i < _ordered.Length; i++)
                    {
                        Track track = _ordered[i];
                        if (track?.Controller == null) continue;
                        bool enabled = (bool)_isEnabled.Invoke(_plugin, new[] { _ids[i] });
                        if (track.Controller.gameObject.activeSelf != enabled)
                            _setEnabled.Invoke(track.Controller, new object[] { enabled });
                    }
                }
                catch (Exception e) { Warn(e); }
            }
            DropBindings();
            _warned = false;
        }

        private bool TracksAlive()
        {
            for (int i = 0; i < _ordered.Length; i++)
                if (_ordered[i]?.Controller == null || _ordered[i].Storm == null) return false;
            return true;
        }

        private void DropBindings()
        {
            _tracks.Clear();
            Array.Clear(_ordered, 0, _ordered.Length);
            _weather = null;
            _storms = null;
        }

        private bool RemoteStateCurrent => Ready && _remoteMask != 0 && _weather != null && _weather == WeatherStorms.instance &&
            SessionGateway.IsBubbleMember() && !GameState.currentlyLoading;

        private static bool IsEnabled(ushort mask, int id) => (mask & (1 << id)) != 0;

        private static void PostIsEnabled(object __0, ref bool __result)
        {
            var self = _instance;
            if (self?.RemoteStateCurrent != true) return;
            try
            {
                int id = Convert.ToInt32(__0);
                if (id >= 0 && id < StormCount) __result = IsEnabled(self._remoteMask, id);
            }
            catch (Exception e) { self.Warn(e); }
        }

        private static bool PreSetEnabled(Component __instance)
        {
            var self = _instance;
            try
            {
                return self?.RemoteStateCurrent != true || self._changingEnabled || !self._tracks.ContainsKey(__instance);
            }
            catch (Exception e) { self?.Warn(e); return true; }
        }

        private static bool PreMistVisible(ref bool __result)
        {
            var self = _instance;
            if (self?.RemoteStateCurrent != true) return true;
            try
            {
                var track = self._magneticMistId >= 0 && self._magneticMistId < self._ordered.Length
                    ? self._ordered[self._magneticMistId]
                    : null;
                var storm = track?.Storm;
                __result = storm != null && storm.active;
                return false;
            }
            catch (Exception e) { self.Warn(e); return true; }
        }

        private static bool PreCustomUpdate(Component __instance, ref Transform ___player, ref float ___oneSecondTimer,
            ref bool ___mistCloudShown)
        {
            var self = _instance;
            if (self?.RemoteStateCurrent != true || !self._tracks.TryGetValue(__instance, out Track track)) return true;
            try
            {
                // CustomUpdate also emits the storm clouds. Retain the renderer's local-camera check
                // while leaving all motion, relocation, magnetic follow and activation to the host.
                ___oneSecondTimer -= Time.unscaledDeltaTime;
                if (___oneSecondTimer > 0f) return false;
                ___oneSecondTimer = 1f;
                if (___player == null && Camera.main != null) ___player = Camera.main.transform;
                if (___player == null) return false;
                Vector3 delta = track.Storm.transform.position - ___player.position;
                delta.y = 0f;
                bool visible = (bool)self._showsCloud.GetValue(__instance);
                if (track == self._ordered[self._magneticMistId])
                {
                    if (visible && !___mistCloudShown) self._applyMistCloud.Invoke(__instance, null);
                    ___mistCloudShown = visible;
                }
                float distance = (float)self._cloudDistance.GetValue(__instance);
                self._emitCloud.Invoke(__instance, new object[] { visible && delta.sqrMagnitude <= distance * distance });
            }
            catch (Exception e) { self.Warn(e); }
            return false;
        }

        private void Warn(Exception e)
        {
            if (_warned) return;
            _warned = true;
            Plugin.Logger.LogWarning("[BetterStorm] Could not sync custom storms: " + (e.InnerException ?? e).Message);
        }
    }
}
