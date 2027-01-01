using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Windicators (com.nandbrew.Windicators, WindiBridge.dll):
    /// 1. WindiBridge.AutoLevel locks 3 frames after spawn and only unlocks when local shipItem.held
    ///    is non-null. Hold locked=false and locking=true while a remote player carries the item, then
    ///    clear locking once on drop so it re-levels cleanly on the destination deck.
    /// 2. WindiBridge.InvSwitcher toggles its optional toSwitch visual in ShipItem.OnPickup/OnDrop,
    ///    which ItemSync does not invoke on remote puppets. SyncVisual reconciles toSwitch from
    ///    replicated held/inventory/attached state (including client puppets of hung HangableItems
    ///    where the FixedJoint lives only on the bubble leader and ItemSync sets ItemRigidbody.attached).
    /// </summary>
    public static class WindicatorsCompat
    {
        public const string Guid = "com.nandbrew.Windicators";
        private const string BridgeAssemblyName = "WindiBridge";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static MethodInfo _autoLevelLateUpdate;
        private static FieldInfo _autoLevelShipItem;
        private static FieldInfo _autoLevelLocked;
        private static FieldInfo _autoLevelLocking;
        private static bool _autoLevelReady;

        private static Type _invSwitcherType;
        private static FieldInfo _invToSwitch;
        private static FieldInfo _invHangable;
        private static bool _invSwitcherReady;

        private static readonly HashSet<object> _remoteUnlocked = new HashSet<object>();
        private static readonly Dictionary<object, Transform> _trackedSupport = new Dictionary<object, Transform>();
        private static readonly List<object> _pruneScratch = new List<object>();
        private static float _nextPruneTime;

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            _autoLevelReady = false;
            _invSwitcherReady = false;
            _autoLevelLateUpdate = null;
            _autoLevelShipItem = _autoLevelLocked = _autoLevelLocking = null;
            _invSwitcherType = null;
            _invToSwitch = _invHangable = null;
            _remoteUnlocked.Clear();
            _trackedSupport.Clear();
            _nextPruneTime = 0f;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var bridge = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, BridgeAssemblyName, StringComparison.Ordinal));
                if (bridge == null)
                {
                    Plugin.Logger?.LogWarning("[WindicatorsCompat] Windicators detected, but WindiBridge assembly is not loaded.");
                    return;
                }

                var autoLevel = bridge.GetType("WindiBridge.AutoLevel", false);
                if (autoLevel != null)
                {
                    _autoLevelLateUpdate = AccessTools.DeclaredMethod(autoLevel, "LateUpdate", Type.EmptyTypes);
                    _autoLevelShipItem = AccessTools.Field(autoLevel, "shipItem");
                    _autoLevelLocked = AccessTools.Field(autoLevel, "locked");
                    _autoLevelLocking = AccessTools.Field(autoLevel, "locking");
                    _autoLevelReady = _autoLevelLateUpdate != null &&
                        _autoLevelShipItem != null && typeof(ShipItem).IsAssignableFrom(_autoLevelShipItem.FieldType) &&
                        _autoLevelLocked?.FieldType == typeof(bool) &&
                        _autoLevelLocking?.FieldType == typeof(bool);
                }

                var invSwitcher = bridge.GetType("WindiBridge.InvSwitcher", false);
                if (invSwitcher != null && typeof(Component).IsAssignableFrom(invSwitcher))
                {
                    _invSwitcherType = invSwitcher;
                    var toSwitch = AccessTools.Field(invSwitcher, "toSwitch");
                    var hangable = AccessTools.Field(invSwitcher, "hangableItem");
                    _invToSwitch = toSwitch?.FieldType == typeof(GameObject) ? toSwitch : null;
                    _invHangable = hangable != null && typeof(HangableItem).IsAssignableFrom(hangable.FieldType) ? hangable : null;
                    _invSwitcherReady = _invToSwitch != null;
                }

                SyncEnabled = _autoLevelReady || _invSwitcherReady;
                if (SyncEnabled)
                    Plugin.Logger?.LogInfo("[WindicatorsCompat] Windicators detected (autoLevel=" + _autoLevelReady +
                        ", invSwitcher=" + _invSwitcherReady + ").");
                else
                    Plugin.Logger?.LogWarning("[WindicatorsCompat] Windicators detected, but expected WindiBridge members did not resolve.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger?.LogWarning("[WindicatorsCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_autoLevelReady || _autoLevelLateUpdate == null || harmony == null) return;
            try
            {
                var prefix = AccessTools.DeclaredMethod(typeof(WindicatorsCompat), nameof(PreAutoLevelLateUpdate));
                if (prefix == null) return;
                var existing = Harmony.GetPatchInfo(_autoLevelLateUpdate);
                if (existing?.Prefixes.Any(p => p.owner == harmony.Id && Equals(p.PatchMethod, prefix)) == true)
                    return;
                harmony.Patch(_autoLevelLateUpdate, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception e)
            {
                _autoLevelReady = false;
                SyncEnabled = _invSwitcherReady;
                Plugin.Logger?.LogWarning("[WindicatorsCompat] Patching threw: " + e.Message);
            }
        }

        public static void Reset()
        {
            if (_autoLevelLocking != null && _remoteUnlocked.Count > 0)
            {
                foreach (object o in _remoteUnlocked)
                {
                    if (o is UnityEngine.Object uo && uo == null) continue;
                    try { _autoLevelLocking.SetValue(o, false); } catch { }
                }
            }
            _remoteUnlocked.Clear();
            _trackedSupport.Clear();
            _nextPruneTime = 0f;
        }

        private static void PruneDestroyedTrackers()
        {
            float now = Time.unscaledTime;
            if (now < _nextPruneTime)
                return;
            _nextPruneTime = now + 5f;

            if (_remoteUnlocked.Count > 0)
            {
                _pruneScratch.Clear();
                foreach (object o in _remoteUnlocked)
                    if (o is UnityEngine.Object uo && uo == null)
                        _pruneScratch.Add(o);
                for (int i = 0; i < _pruneScratch.Count; i++)
                    _remoteUnlocked.Remove(_pruneScratch[i]);
            }

            if (_trackedSupport.Count > 0)
            {
                _pruneScratch.Clear();
                foreach (object o in _trackedSupport.Keys)
                    if (o is UnityEngine.Object uo && uo == null)
                        _pruneScratch.Add(o);
                for (int i = 0; i < _pruneScratch.Count; i++)
                    _trackedSupport.Remove(_pruneScratch[i]);
            }
        }

        /// <summary>Reconcile InvSwitcher.toSwitch on remote puppets after custody/attachment/inventory changes.</summary>
        internal static void SyncVisual(ShipItem item, bool remoteHeld, bool inInventory, bool attached)
        {
            if (!_invSwitcherReady || _invSwitcherType == null || item == null || !SyncEnabled) return;
            SyncVisualCore(item, remoteHeld, inInventory, attached);
        }

        // Kept apart so that callers never compile Unity calls while Windicators is absent. The offline
        // smoke cannot compile them at all, and the failure would cut short the item cleanup around it.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVisualCore(ShipItem item, bool remoteHeld, bool inInventory, bool attached)
        {
            try
            {
                var switcher = item.GetComponent(_invSwitcherType) ?? item.GetComponentInChildren(_invSwitcherType, true);
                if (switcher == null) return;
                var toSwitch = _invToSwitch.GetValue(switcher) as GameObject;
                if (toSwitch == null) return;

                var hangable = (_invHangable != null ? _invHangable.GetValue(switcher) as HangableItem : null) ??
                    item.GetComponent<HangableItem>();
                bool held = remoteHeld || item.held != null;
                bool inv = inInventory || item.GetCurrentInventorySlot() > -1;
                bool hanging = hangable != null && hangable.IsHanging();
                bool isAttached = attached;
                if (!isAttached)
                {
                    var irb = item.GetItemRigidbody();
                    if (irb != null && irb.attached) isAttached = true;
                }

                bool? show = WindicatorsVisualPolicy.ShouldShowInvSwitcher(
                    item.sold, held, inv, hanging, isAttached, item.wallAttachment, hangable != null);
                if (show.HasValue && toSwitch.activeSelf != show.Value)
                    toSwitch.SetActive(show.Value);
            }
            catch { }
        }

        private static void PreAutoLevelLateUpdate(object __instance)
        {
            try
            {
                if (__instance == null) return;
                PruneDestroyedTrackers();
                var items = ItemSync.Instance;
                if (items == null || !SyncEnabled || Runtime.CoopBehaviour.Instance?.PlayingCoop != true)
                {
                    if (_remoteUnlocked.Remove(__instance))
                        _autoLevelLocking.SetValue(__instance, false);
                    _trackedSupport.Remove(__instance);
                    return;
                }
                var shipItem = _autoLevelShipItem.GetValue(__instance) as ShipItem;
                if (shipItem == null || !shipItem.sold)
                {
                    if (_remoteUnlocked.Remove(__instance))
                        _autoLevelLocking.SetValue(__instance, false);
                    _trackedSupport.Remove(__instance);
                    return;
                }

                bool remoteHeld = items.IsRemoteInHand(shipItem);
                Transform support = shipItem.currentActualBoat;
                bool hadPrev = _trackedSupport.TryGetValue(__instance, out Transform prevSupport);
                _trackedSupport[__instance] = support;

                if (remoteHeld)
                {
                    // locked=false lets AutoLevel level the instrument; locking=true suppresses
                    // starting a duplicate LockRoutine() coroutine on every frame.
                    _autoLevelLocked.SetValue(__instance, false);
                    _autoLevelLocking.SetValue(__instance, true);
                    _remoteUnlocked.Add(__instance);
                }
                else if (_remoteUnlocked.Remove(__instance))
                {
                    // Released by the remote player: clear locking once so AutoLevel runs one
                    // LockRoutine(), and also unlock loose items in case a pre-pickup LockRoutine()
                    // finished on this exact frame.
                    _autoLevelLocking.SetValue(__instance, false);
                    var hangable = shipItem.GetComponent<HangableItem>();
                    bool hanging = hangable != null && hangable.IsHanging();
                    var irb = shipItem.GetItemRigidbody();
                    bool attached = irb != null && irb.attached;
                    if (!shipItem.nailed && !hanging && !attached)
                        _autoLevelLocked.SetValue(__instance, false);
                }
                else
                {
                    bool supportChanged = hadPrev && !ReferenceEquals(prevSupport, support);
                    if (!supportChanged) return;
                    var hangable = shipItem.GetComponent<HangableItem>();
                    bool hanging = hangable != null && hangable.IsHanging();
                    var irb = shipItem.GetItemRigidbody();
                    bool attached = irb != null && irb.attached;
                    bool inInventory = shipItem.GetCurrentInventorySlot() > -1 || shipItem.gameObject.layer == 26;
                    if (WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                            shipItem.sold,
                            localHeld: shipItem.held != null,
                            remoteHeld: false,
                            nailed: shipItem.nailed,
                            inInventory: inInventory,
                            hanging: hanging,
                            attached: attached,
                            hadTrackedSupport: hadPrev,
                            supportChanged: true))
                    {
                        // Unlock without clearing locking so an in-flight LockRoutine() is not duplicated.
                        _autoLevelLocked.SetValue(__instance, false);
                    }
                }
            }
            catch { }
        }
    }
}
