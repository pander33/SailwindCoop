using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// BoatColors (com.nandbrew.boatcolors) repaints hull/cabin/trim materials via
    /// ShipColors.UpdateColor(string, Color) and ShipColors.ResetColor(string).
    /// Sync live repaints/resets across the crew and send the host's current palette to late joiners.
    /// </summary>
    public static partial class BoatColorsCompat
    {
        public const string Guid = "com.nandbrew.boatcolors";
        private const string AssemblyName = "BoatColors";

        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.BoatColors);
        private static bool CanSend => Active && SessionGateway.IsGameplayConnected();

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private const float OutgoingDebounceSeconds = 0.25f;
        // Every cloned ship has its own three keys. The server keeps this many.
        private const int MaxPendingColors = 4096;

        private struct PendingOutgoing
        {
            public BoatColorStateMsg Message;
            public float DueAt;
        }

        private static MethodInfo _updateColor;
        private static MethodInfo _resetColor;
        private static FieldInfo _boatMats;
        private static bool _applying;
        private static readonly System.Collections.Generic.Dictionary<string, BoatColorStateMsg> _pendingColors =
            new System.Collections.Generic.Dictionary<string, BoatColorStateMsg>(StringComparer.Ordinal);
        private static readonly System.Collections.Generic.Dictionary<string, PendingOutgoing> _pendingOutgoing =
            new System.Collections.Generic.Dictionary<string, PendingOutgoing>(StringComparer.Ordinal);
        private static readonly System.Collections.Generic.List<string> _flushScratch =
            new System.Collections.Generic.List<string>();
        private static float _nextPendingPoll;

        public static void Tick()
        {
            if (!Active) return;
            float now = Time.unscaledTime;
            if (_pendingOutgoing.Count > 0 && CanSend) SendDue(now);
            if (_pendingColors.Count == 0 || now < _nextPendingPoll) return;
            _nextPendingPoll = now + 0.5f;
            try
            {
                var dict = _boatMats?.GetValue(null) as IDictionary;
                if (dict == null || dict.Count == 0) return;
                System.Collections.Generic.List<string> applied = null;
                foreach (var kv in _pendingColors)
                {
                    string local = LocalKey(kv.Key);
                    if (local == null || !dict.Contains(local)) continue;
                    var msg = kv.Value;
                    _applying = true;
                    try { _updateColor.Invoke(null, new object[] { local, new Color(msg.R, msg.G, msg.B, msg.A) }); }
                    finally { _applying = false; }
                    (applied ?? (applied = new System.Collections.Generic.List<string>())).Add(kv.Key);
                }
                if (applied != null)
                    for (int i = 0; i < applied.Count; i++)
                        _pendingColors.Remove(applied[i]);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatColorsCompat] Tick: " + e.Message);
            }
        }

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _updateColor = null;
            _resetColor = null;
            _boatMats = null;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                var type = asm?.GetType("BoatColors.ShipColors");
                _updateColor = type != null ? AccessTools.Method(type, "UpdateColor", new[] { typeof(string), typeof(Color) }) : null;
                _resetColor = type != null ? AccessTools.Method(type, "ResetColor", new[] { typeof(string) }) : null;
                _boatMats = type != null ? AccessTools.Field(type, "boatMats") : null;
                _cache = type?.GetMethod("Cache3", new[] { typeof(Transform) });
                _defaults = type?.GetField("defaultColors");
                _syncEnabled = _updateColor != null && _boatMats != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo("[BoatColorsCompat] BoatColors detected; live paint sync enabled.");
                else
                    Plugin.Logger.LogWarning("[BoatColorsCompat] BoatColors detected, but ShipColors members did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[BoatColorsCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_syncEnabled || _updateColor == null) return;
            InstallCacheHooks(harmony);
            try
            {
                harmony.Patch(_updateColor,
                    prefix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(PreUpdateColor)),
                    postfix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(PostUpdateColor)));
                if (_resetColor != null)
                    harmony.Patch(_resetColor,
                        prefix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(PreResetColor)),
                        postfix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(PostResetColor)));
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[BoatColorsCompat] Patching threw: " + e.Message);
            }
        }

        private static void QueueColor(BoatColorStateMsg msg, float now)
        {
            _pendingColors.Remove(msg.Key);
            RememberVesselPaint(msg);
            _pendingOutgoing[msg.Key] = new PendingOutgoing { Message = msg, DueAt = now + OutgoingDebounceSeconds };
        }

        private static BoatColorStateMsg TakeDue(string key, float now)
        {
            if (!_pendingOutgoing.TryGetValue(key, out var entry) || now < entry.DueAt) return null;
            _pendingOutgoing.Remove(key);
            return entry.Message;
        }

        // A hull put away within the debounce has no material left. The queued colour is still the last one chosen.
        private static bool StillChosen(bool hullHere, Color? worn, BoatColorStateMsg msg) =>
            !hullHere || worn.HasValue && Same(worn.Value, new Color(msg.R, msg.G, msg.B, msg.A));

        private static void SendDue(float now)
        {
            _flushScratch.Clear();
            foreach (var kv in _pendingOutgoing)
                if (now >= kv.Value.DueAt) _flushScratch.Add(kv.Key);
            for (int i = 0; i < _flushScratch.Count; i++)
            {
                var msg = TakeDue(_flushScratch[i], now);
                if (msg == null) continue;
                try
                {
                    string local = LocalKey(msg.Key);
                    var mat = MaterialOf(local);
                    if (StillChosen(local != null, mat != null ? mat.color : (Color?)null, msg) && CanSend)
                        PaintDelivery.Send(msg, ModFeatures.BoatColors);
                }
                catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Send: " + e.Message); }
            }
            _flushScratch.Clear();
        }

        internal static bool FlushPendingOutgoing()
        {
            if (_pendingOutgoing.Count == 0) return false;
            try
            {
                if (!CanSend) return false;
                SendDue(float.PositiveInfinity);
                return true;
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Flush: " + e.Message); return false; }
            finally { _pendingOutgoing.Clear(); }
        }

        public static void Reset()
        {
            _applying = false;
            _pendingColors.Clear();
            _vesselPaint.Clear();
            if (CloneBodies.Count != 0) ResetClones();
            _pendingOutgoing.Clear();
            _flushScratch.Clear();
            _nextPendingPoll = 0f;
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static Material MaterialOf(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            var dict = _boatMats.GetValue(null) as IDictionary;
            return dict != null && dict.Contains(key) ? dict[key] as Material : null;
        }

        private static bool Same(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) < 0.002f && Mathf.Abs(a.g - b.g) < 0.002f && Mathf.Abs(a.b - b.b) < 0.002f && Mathf.Abs(a.a - b.a) < 0.002f;

        private struct PaintState
        {
            public bool Known;
            public Color Before;
        }

        private static void PreUpdateColor(string __0, out PaintState __state)
        {
            __state = default;
            try
            {
                var mat = MaterialOf(__0);
                if (mat != null) __state = new PaintState { Known = true, Before = mat.color };
            }
            catch { __state = default; }
        }

        private static void PostUpdateColor(string __0, Color __1, PaintState __state)
        {
            try
            {
                if (_applying || !CanSend || string.IsNullOrEmpty(__0)) return;
                // Unknown key (boat not cached) changes nothing. Re-applying the current colour is an echo:
                // BoatColors' EnterBoat postfix loads the boat's colours into its config sliders, whose
                // SettingChanged calls UpdateColor with the colour already shown.
                // While a send is waiting, even a tiny slider step must replace the colour it carries.
                string key = WireKey(__0);
                if (!__state.Known || key == null || (Same(__state.Before, __1) && !_pendingOutgoing.ContainsKey(key))) return;
                QueueColor(new BoatColorStateMsg { Key = key, R = __1.r, G = __1.g, B = __1.b, A = __1.a },
                    Time.unscaledTime);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatColorsCompat] PostUpdateColor: " + e.Message);
            }
        }

        private static void PreResetColor(string __0, out PaintState __state) => PreUpdateColor(__0, out __state);

        private static void PostResetColor(string __0, PaintState __state)
        {
            try
            {
                if (_applying || !CanSend || string.IsNullOrEmpty(__0)) return;
                var mat = MaterialOf(__0);
                if (mat == null) return;
                Color c = mat.color;
                // Already the default colour, and nothing else is on its way.
                string key = WireKey(__0);
                if (!__state.Known || key == null || (Same(__state.Before, c) && !_pendingOutgoing.ContainsKey(key))) return;
                _pendingColors.Remove(key);
                _pendingOutgoing.Remove(key);
                var reset = new BoatColorStateMsg { Key = key, R = c.r, G = c.g, B = c.b, A = c.a };
                RememberVesselPaint(reset);
                PaintDelivery.Send(reset, ModFeatures.BoatColors);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatColorsCompat] PostResetColor: " + e.Message);
            }
        }

        public static void OnRemote(BoatColorStateMsg msg, NetPeer fromPeer)
        {
            if (!Active || msg == null || string.IsNullOrEmpty(msg.Key)) return;
            if (!IsFinite(msg.R) || !IsFinite(msg.G) || !IsFinite(msg.B) || !IsFinite(msg.A)) return;
            _pendingOutgoing.Remove(msg.Key);
            RememberVesselPaint(msg);
            try
            {
                var dict = _boatMats?.GetValue(null) as IDictionary;
                string local = LocalKey(msg.Key);
                if (dict == null || local == null || !dict.Contains(local))
                {
                    if (_pendingColors.Count < MaxPendingColors || _pendingColors.ContainsKey(msg.Key))
                        _pendingColors[msg.Key] = msg;
                    _nextPendingPoll = 0f;
                }
                else
                {
                    _pendingColors.Remove(msg.Key);
                    _applying = true;
                    try
                    {
                        _updateColor.Invoke(null, new object[] { local, new Color(msg.R, msg.G, msg.B, msg.A) });
                    }
                    finally { _applying = false; }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatColorsCompat] OnRemote: " + e.Message);
            }
        }
    }
}
