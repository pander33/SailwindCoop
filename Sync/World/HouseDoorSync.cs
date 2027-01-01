using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Absolute targets for GPButtonHouseDoor. Island doors retain their packed scene keys.
    /// Cabin doors belong to one vessel, even while the hull or a shipyard option is inactive.
    /// </summary>
    public sealed class HouseDoorSync
    {
        public static HouseDoorSync Instance { get; private set; }

        private const float RescanSeconds = 2f;

        private readonly Dictionary<ushort, bool> _targets = new Dictionary<ushort, bool>();
        private readonly Dictionary<ushort, GPButtonHouseDoor> _doors = new Dictionary<ushort, GPButtonHouseDoor>();
        private readonly Dictionary<GPButtonHouseDoor, ushort> _keys = new Dictionary<GPButtonHouseDoor, ushort>();
        private readonly Dictionary<ushort, Cabin> _cabins = new Dictionary<ushort, Cabin>();
        private float _scannedAt = float.NegativeInfinity;

        private sealed class Cabin
        {
            internal Guid VesselId;
            internal readonly Dictionary<ushort, bool> Targets = new Dictionary<ushort, bool>();
            private SaveableObject _root;
            private GPButtonHouseDoor[] _buttons;
            private int _expectedCount;
            private int _transientCount = -1;
            private float _nextScan;
            private bool _rescanPending;
            private bool _stabilizeAfterRefit;

            internal void Invalidate(bool preserveLayout = true)
            {
                if (!preserveLayout)
                {
                    _root = null;
                    _buttons = null;
                    _expectedCount = 0;
                    _transientCount = -1;
                    _rescanPending = false;
                    _stabilizeAfterRefit = false;
                    _nextScan = float.NegativeInfinity;
                    return;
                }
                // Keep the prior hull layout and expected count across same-hull refit
                // invalidations so a temporarily missing button never shifts ordinals.
                _transientCount = -1;
                _rescanPending = true;
                _stabilizeAfterRefit = true;
                _nextScan = float.NegativeInfinity;
            }

            private bool NeedsRescan(int count, float now)
            {
                if (_rescanPending) return true;
                if (now < _nextScan) return false;
                if (_stabilizeAfterRefit || _transientCount >= 0) return true;
                if (count < _expectedCount) return true;
                foreach (ushort ordinal in Targets.Keys)
                    if (ordinal >= count) return true;
                return false;
            }

            internal GPButtonHouseDoor[] Bind(SaveableObject root, GPButtonHouseDoor activated = null)
            {
                if (_root != root) Invalidate(preserveLayout: false);
                float now = Time.unscaledTime;
                bool missing = _buttons != null && Array.Exists(_buttons, button => button == null);
                bool unknown = activated != null && (_buttons == null || Array.IndexOf(_buttons, activated) < 0);
                if (_buttons != null && !missing && !unknown && !NeedsRescan(_buttons.Length, now))
                    return _buttons;
                if (_buttons != null && missing && !unknown && !_rescanPending && now < _nextScan)
                    return _buttons;
                // Include every variant, so fitting a cabin never renumbers another door.
                var buttons = new List<GPButtonHouseDoor>();
                foreach (var door in root.GetComponentsInChildren<GPButtonHouseDoor>(true))
                    if (door.saveable == root) buttons.Add(door);
                buttons.Sort((a, b) => string.CompareOrdinal(OrderKey(a.transform), OrderKey(b.transform)));
                bool canConfirmTransient = !_rescanPending && now >= _nextScan;
                bool wasPending = _rescanPending;
                _root = root;
                _nextScan = now + RescanSeconds;
                _rescanPending = false;
                return ReconcileLayout(buttons, canConfirmTransient, wasPending);
            }

            internal GPButtonHouseDoor[] ReconcileLayout(IList<GPButtonHouseDoor> buttons,
                bool canConfirmTransient, bool wasPending)
            {
                int count = buttons.Count;
                var previous = _buttons;
                if (_expectedCount == 0 || count == _expectedCount)
                {
                    _expectedCount = count;
                    _transientCount = -1;
                    // Keep one bounded follow-up scan after a refit invalidation in case a
                    // replacement component spawns on a subsequent frame.
                    _stabilizeAfterRefit = wasPending;
                    return _buttons = CopyButtons(buttons);
                }
                if (canConfirmTransient && _transientCount >= 0 && count == _transientCount)
                {
                    _expectedCount = count;
                    _transientCount = -1;
                    _stabilizeAfterRefit = false;
                    return _buttons = CopyButtons(buttons);
                }
                // Unity defers Destroy until end of frame and mods can spawn replacements a frame
                // later, so count may transiently expand ([A, A', B]) or shrink ([B]). Preserve
                // surviving buttons at their established ordinals until a later scan confirms.
                _transientCount = count;
                _stabilizeAfterRefit = true;
                var sparse = PreserveSurvivingPositions(previous, buttons);
                return _buttons = sparse ?? Array.Empty<GPButtonHouseDoor>();
            }

            private static GPButtonHouseDoor[] CopyButtons(IList<GPButtonHouseDoor> buttons)
            {
                var copy = new GPButtonHouseDoor[buttons.Count];
                for (int i = 0; i < buttons.Count; i++) copy[i] = buttons[i];
                return copy;
            }

            internal static GPButtonHouseDoor[] PreserveSurvivingPositions(
                GPButtonHouseDoor[] previous, IList<GPButtonHouseDoor> current)
            {
                if (previous == null || previous.Length == 0 || current == null || current.Count == 0)
                    return null;
                var sparse = new GPButtonHouseDoor[previous.Length];
                int placed = 0;
                for (int i = 0; i < current.Count; i++)
                {
                    var door = current[i];
                    if (ReferenceEquals(door, null)) continue;
                    int oldIdx = -1;
                    for (int k = 0; k < previous.Length; k++)
                        if (ReferenceEquals(previous[k], door)) { oldIdx = k; break; }
                    if (oldIdx < 0 || !ReferenceEquals(sparse[oldIdx], null))
                        continue;
                    sparse[oldIdx] = door;
                    placed++;
                }
                return placed > 0 ? sparse : null;
            }
        }

        private Cabin GetCabin(ushort slot, Guid vesselId)
        {
            if (!_cabins.TryGetValue(slot, out var cabin) || cabin.VesselId != vesselId)
                _cabins[slot] = cabin = new Cabin { VesselId = vesselId };
            return cabin;
        }

        internal void RemoveVessel(ushort slot, Guid vesselId)
        {
            if (_cabins.TryGetValue(slot, out var cabin) && cabin.VesselId == vesselId)
                _cabins.Remove(slot);
        }

        internal void InvalidateVessel(ushort slot)
        {
            if (_cabins.TryGetValue(slot, out var cabin)) cabin.Invalidate();
        }

        // A stock hull survives sale and storage. Keep only targets already received for
        // the incoming identity, even when the new manifest arrived after the door packet.
        internal static void ResetVanillaCabin(ushort slot, SaveableObject root, Guid incoming = default)
        {
            var sync = Instance;
            if (sync != null && sync._cabins.TryGetValue(slot, out var cabin))
            {
                if (incoming == Guid.Empty || cabin.VesselId != incoming) sync._cabins.Remove(slot);
                else cabin.Invalidate();
            }
            if (root == null) return;
            foreach (var door in root.GetComponentsInChildren<GPButtonHouseDoor>(true))
                CabinDoorMotion.ResetClosed(door);
        }

        // Both the Embedded owner and a reconnecting client can keep a live scene.
        // Missing targets mean closed. Preserve any targets buffered for unloaded hulls.
        internal void ResetRetainedCabins()
        {
            foreach (var cabin in _cabins.Values) cabin.Invalidate();
            foreach (var door in Resources.FindObjectsOfTypeAll<GPButtonHouseDoor>())
                if (door != null && door.gameObject.scene.IsValid() && IsCabin(door) && door.saveable.sceneIndex > 0)
                    CabinDoorMotion.ResetClosed(door);
        }

        internal static bool IsCabin(GPButtonHouseDoor door) =>
            door.saveable != null && door.saveable.GetComponent<BoatRefs>() != null;

        private static SaveableObject CabinRoot(ushort slot, out Guid vesselId, out uint generation)
        {
            vesselId = Guid.Empty;
            generation = 0;
            var bubbles = CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles == null || !bubbles.TryGetKnownVesselState(slot, out var state)) return null;
            var root = DynamicBoatCloneManager.RegisteredObject(slot);
            if (root == null || !root.extraSetting || !DynamicBoatCloneManager.MatchesVesselRoot(state, root)) return null;
            vesselId = state.VesselId;
            generation = state.Generation;
            return root;
        }

        public HouseDoorSync() => Instance = this;

        private bool Connected => SessionGateway.IsGameplayConnected();

        public void Tick(float dt)
        {
            if (!Connected || (_targets.Count == 0 && _cabins.Count == 0)) return;
            if (!GameState.playing || GameState.currentlyLoading) return;
            foreach (var target in _targets)
                Apply(Find(target.Key), target.Value);
            foreach (var pair in _cabins)
            {
                var cabin = pair.Value;
                var root = CabinRoot(pair.Key, out Guid id, out _);
                if (root == null || id != cabin.VesselId) continue;
                var buttons = cabin.Bind(root);
                foreach (var target in cabin.Targets)
                    if (target.Key < buttons.Length) Apply(buttons[target.Key], target.Value);
            }
        }

        private static void Apply(GPButtonHouseDoor door, bool open)
        {
            if (door == null || !door.gameObject.activeInHierarchy || door.IsOpen() == open) return;
            // A door in motion or a locked house ignores the call; the next tick asks again.
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                try { door.OnActivate(); }
                catch (Exception e) { Plugin.Logger.LogWarning("[HouseDoorSync] door=" + door.name + " apply: " + e.Message); }
            }
        }

        /// <summary>The local player's click changed a door.</summary>
        internal void LocalChanged(GPButtonHouseDoor door, bool open)
        {
            if (!Connected || door == null) return;
            if (IsCabin(door))
            {
                int scene = door.saveable.sceneIndex;
                if (scene <= 0 || scene >= BoatLocator.NoBoat) return;
                ushort slot = (ushort)scene;
                if (CabinRoot(slot, out Guid id, out uint generation) != door.saveable || id == Guid.Empty) return;
                var cabin = GetCabin(slot, id);
                int ordinal = Array.IndexOf(cabin.Bind(door.saveable, door), door);
                if (ordinal < 0 || ordinal > byte.MaxValue) return;
                cabin.Targets[(ushort)ordinal] = open;
                SessionGateway.Send(new HouseDoorMsg { BoatIndex = slot, VesselId = id, Generation = generation, Door = (ushort)ordinal, Open = open },
                    DeliveryMethod.ReliableOrdered);
                return;
            }
            if (!_keys.TryGetValue(door, out ushort key))
            {
                Scan();
                if (!_keys.TryGetValue(door, out key)) return;
            }
            _targets[key] = open;
            SessionGateway.Send(new HouseDoorMsg { Door = key, Open = open }, DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogInfo("[HouseDoorSync] role=WorldServerClient out door=" + key + " open=" + open);
        }

        // Both live changes and catch-up targets come from the WorldServer.
        public void OnHouseDoor(HouseDoorMsg msg, NetPeer fromPeer)
        {
            if (msg == null || !SessionGateway.IsFromServer(fromPeer)) return;
            if (msg.BoatIndex == 0) _targets[msg.Door] = msg.Open;
            else GetCabin(msg.BoatIndex, msg.VesselId).Targets[msg.Door] = msg.Open;
        }

        public void Clear()
        {
            _targets.Clear();
            _cabins.Clear();
            _doors.Clear();
            _keys.Clear();
            _scannedAt = float.NegativeInfinity;
        }

        private GPButtonHouseDoor Find(ushort key)
        {
            if (_doors.TryGetValue(key, out var door) && door != null) return door;
            if (Time.unscaledTime - _scannedAt < RescanSeconds) return null;
            Scan();
            return _doors.TryGetValue(key, out door) ? door : null;
        }

        private void Scan()
        {
            _scannedAt = Time.unscaledTime;
            _doors.Clear();
            _keys.Clear();
            var groups = new Dictionary<int, List<KeyValuePair<string, GPButtonHouseDoor>>>();
            // Inactive islands are included: FindObjectsOfType would skip their doors.
            foreach (var door in Resources.FindObjectsOfTypeAll<GPButtonHouseDoor>())
            {
                if (door == null || !door.gameObject.scene.IsValid() || IsCabin(door)) continue;
                int scene = door.saveable != null ? door.saveable.sceneIndex : byte.MaxValue;
                if (scene < 0 || scene > byte.MaxValue) continue;
                if (!groups.TryGetValue(scene, out var list))
                    groups[scene] = list = new List<KeyValuePair<string, GPButtonHouseDoor>>();
                list.Add(new KeyValuePair<string, GPButtonHouseDoor>(OrderKey(door.transform), door));
            }
            foreach (var group in groups)
            {
                group.Value.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                for (int i = 0; i < group.Value.Count && i <= byte.MaxValue; i++)
                {
                    ushort key = (ushort)((group.Key << 8) | i);
                    _doors[key] = group.Value[i].Value;
                    _keys[group.Value[i].Value] = key;
                }
            }
        }

        // Scene data only, so both machines order the doors of one house identically.
        private static string OrderKey(Transform door)
        {
            var names = new StringBuilder();
            var siblings = new StringBuilder();
            for (var t = door; t != null; t = t.parent)
            {
                names.Insert(0, "/" + t.name);
                if (t.parent != null) siblings.Insert(0, "/" + t.GetSiblingIndex().ToString("D5"));
            }
            Vector3 p = door.localPosition;
            return names + "|" + p.x.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "," +
                   p.y.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "," +
                   p.z.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "|" + siblings;
        }
    }

    // Disabling a cabin variant stops OpenOrClose before it copies the rotation and
    // clears inMotion. Finish that interrupted swing so the refitted door remains usable.
    internal sealed class CabinDoorMotion : MonoBehaviour
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo Closed = typeof(GPButtonHouseDoor).GetField("closedRot", Fields);
        private static readonly FieldInfo Open = typeof(GPButtonHouseDoor).GetField("openRot", Fields);
        private static readonly FieldInfo IsOpenField = typeof(GPButtonHouseDoor).GetField("open", Fields);
        private static readonly FieldInfo Moving = typeof(GPButtonHouseDoor).GetField("inMotion", Fields);

        internal static void ResetClosed(GPButtonHouseDoor door)
        {
            if (door == null) return;
            try
            {
                door.StopAllCoroutines();
                // Disarm OnDisable before a refit or storage can finish an interrupted opening.
                Moving.SetValue(door, false);
                IsOpenField.SetValue(door, false);
                Quaternion rotation = ClosedRotation(door);
                door.transform.localRotation = rotation;
                if (door.walkCol != null) door.walkCol.localRotation = rotation;
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[CabinDoor] reset: " + e.Message); }
        }

        internal static Quaternion ClosedRotation(GPButtonHouseDoor source)
        {
            try
            {
                if (Closed == null) throw new MissingFieldException("GPButtonHouseDoor.closedRot");
                // An option that never woke has a zero quaternion and is already closed.
                if (Closed.GetValue(source) is Quaternion q && Quaternion.Dot(q, q) > 0.5f) return q;
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[CabinDoor] closed pose: " + e.Message); }
            return source.transform.localRotation;
        }

        private void OnDisable()
        {
            try
            {
                var door = GetComponent<GPButtonHouseDoor>();
                if (door == null || !(bool)Moving.GetValue(door)) return;
                var rotation = (Quaternion)(door.IsOpen() ? Open : Closed).GetValue(door);
                door.transform.localRotation = rotation;
                if (door.walkCol != null) door.walkCol.localRotation = rotation;
                Moving.SetValue(door, false);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[CabinDoor] interrupted motion: " + e.Message); }
        }
    }

    internal static class HouseDoorPatches
    {
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(GPButtonHouseDoor), "OnActivate", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreActivate)), postfix: Callback(nameof(PostActivate))));
            PatchHealth.Report("House doors", hooks);
            Plugin.Logger.LogInfo("[HouseDoorPatches] role=initializing " + hooks.Detail);
        }
        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(HouseDoorPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[HouseDoorPatches] " + error); } catch { }
        }
        private static void PreActivate(GPButtonHouseDoor __instance, out bool __state)
        {
            bool open = false;
            PatchGuard.Run(() => open = __instance != null && __instance.IsOpen(), Report);
            __state = open;
        }
        private static void PostActivate(GPButtonHouseDoor __instance, bool __state)
            => PatchGuard.Run(() => {
                if (__instance == null || __instance.IsOpen() == __state) return;
                if (HouseDoorSync.IsCabin(__instance) && SessionGateway.IsGameplayConnected() &&
                    __instance.GetComponent<CabinDoorMotion>() == null)
                    __instance.gameObject.AddComponent<CabinDoorMotion>();
                if (InteractionContext.Suppressed || !InteractionContext.HasInput) return;
                HouseDoorSync.Instance?.LocalChanged(__instance, __instance.IsOpen());
            }, Report);
    }
}
