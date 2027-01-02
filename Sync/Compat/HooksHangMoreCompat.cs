using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using LiteNetLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Synchronizes the holder dictionary in bryon82's HooksHangMore 2.2.3 / 2.3.1. Lamp hooks can hold ordinary tools
    /// that bypass the game's HangableItem events. Items using HangableItem already send ItemHung.
    /// </summary>
    public static class HooksHangMoreCompat
    {
        public const string Guid = "com.raddude.hookshangmore";
        private const string AssemblyName = "HooksHangMore";

        private const float PendingPollInterval = 0.25f;

        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.HooksHangMore);
        private static bool CanSend => Active && SessionGateway.IsGameplayConnected();

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static Type _holderType;
        private static Type _attachableType;
        private static MethodInfo _attachItem;     // internal void AttachItem(PickupableItem)
        private static MethodInfo _detachItem;     // internal void DetachItem()
        private static PropertyInfo _attachedItem; // public PickupableItem AttachedItem
        private static PropertyInfo _holder;       // internal AttachableItemHolder Holder (on AttachableItem)
        private static PropertyInfo _attachedItems; // internal static Dictionary<PickupableItem, AttachableItemHolder>
        private static MethodInfo _hookedRodPostfix; // AttachableFishingRodPatches+FishingRodFishPatches.Postfix
        private static MethodInfo _hookedFoodDry;    // HangableFoodPatches+FoodStatePatches.HangDry
        private static MethodInfo _anchorAwakePatch; // AttachableAnchorPatches+AnchorPatches.AwakePatch
        private static FieldInfo _attachedOffsetsField; // Offsets.AttachedItems
        private static readonly HashSet<string> AddedAnchorOffsetAliases = new HashSet<string>(StringComparer.Ordinal);
        private const string CloneAnchorSuffix = "_CoopClone_";

        // Suppress outgoing hook events during remote playback.
        private static bool _applying;

        private static readonly HookBondTracker _bonds = new HookBondTracker();
        private static PropertyInfo _positionOffset, _rotationOffset;
        private static float _nextPendingPoll;

        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _hookedRodPostfix = null;
            _hookedFoodDry = null;
            _anchorAwakePatch = null;
            _attachedOffsetsField = null;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                {
                    Plugin.Logger.LogInfo("[HHMCompat] HooksHangMore not installed.");
                    return;
                }
                IsInstalled = true;
                string version = info.Metadata.Version.ToString();

                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);

                _holderType = asm?.GetType("HooksHangMore.AttachableItemHolder");
                _attachableType = asm?.GetType("HooksHangMore.AttachableItem");
                var pluginType = asm?.GetType("HooksHangMore.HHM_Plugin");

                _attachItem = _holderType != null ? AccessTools.Method(_holderType, "AttachItem", new[] { typeof(PickupableItem) }) : null;
                _detachItem = _holderType != null ? AccessTools.Method(_holderType, "DetachItem") : null;
                _attachedItem = _holderType != null ? AccessTools.Property(_holderType, "AttachedItem") : null;
                _holder = _attachableType != null ? AccessTools.Property(_attachableType, "Holder") : null;
                _positionOffset = _attachableType != null ? AccessTools.Property(_attachableType, "PositionOffset") : null;
                _rotationOffset = _attachableType != null ? AccessTools.Property(_attachableType, "RotationOffset") : null;
                _attachedItems = pluginType != null ? AccessTools.Property(pluginType, "AttachedItems") : null;

                _hookedRodPostfix = ResolveHookedRodPostfix(asm);
                _hookedFoodDry = ResolveHookedFoodDry(asm);
                _anchorAwakePatch = ResolveAnchorAwakePatch(asm);
                _attachedOffsetsField = asm?.GetType("HooksHangMore.Offsets")?.GetField("AttachedItems", BindingFlags.Public | BindingFlags.Static);

                _syncEnabled = _attachItem != null && _detachItem != null && _attachedItem != null && _holder != null && _attachedItems != null;
                if (_syncEnabled)
                    Plugin.Logger.LogInfo($"[HHMCompat] HooksHangMore v{version} detected; hook sync enabled.");
                else
                    Plugin.Logger.LogWarning($"[HHMCompat] HooksHangMore v{version} detected, but its members did not resolve. " +
                        "Hook sync disabled, so items on its hooks will not show for crewmates. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[HHMCompat] Detection threw. Hook sync disabled. " + e);
            }
        }

        private static MethodInfo ResolveHookedRodPostfix(Assembly asm)
        {
            var type = asm?.GetType("HooksHangMore.AttachableFishingRodPatches+FishingRodFishPatches");
            var method = type != null ? AccessTools.DeclaredMethod(type, "Postfix") : null;
            if (method == null || !method.IsStatic) return null;
            var args = method.GetParameters();
            return args.Length >= 2 && args[0].ParameterType == typeof(FishingRodFish) &&
                args[1].ParameterType == typeof(ShipItemFishingRod) ? method : null;
        }

        private static MethodInfo ResolveHookedFoodDry(Assembly asm)
        {
            var type = asm?.GetType("HooksHangMore.HangableFoodPatches+FoodStatePatches");
            var method = type != null ? AccessTools.DeclaredMethod(type, "HangDry", new[] { typeof(FoodState), typeof(ShipItemFood) }) : null;
            return method != null && method.IsStatic ? method : null;
        }

        private static MethodInfo ResolveAnchorAwakePatch(Assembly asm)
        {
            if (asm == null) return null;
            try
            {
                var type = asm.GetType("HooksHangMore.AttachableAnchorPatches+AnchorPatches");
                if (type == null)
                {
                    try { type = asm.GetTypes().FirstOrDefault(t => t != null && t.Name == "AnchorPatches"); }
                    catch (ReflectionTypeLoadException rtle)
                    {
                        type = rtle.Types?.FirstOrDefault(t => t != null && t.Name == "AnchorPatches");
                    }
                }
                var method = type != null ? AccessTools.DeclaredMethod(type, "AwakePatch") : null;
                if (method == null || !method.IsStatic) return null;
                var args = method.GetParameters();
                return args.Length >= 1 && args[0].ParameterType == typeof(Anchor) ? method : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (_syncEnabled)
            {
                try
                {
                    var attachPost = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(AttachPostfix));
                    var detachPre = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(DetachPrefix));
                    if (attachPost != null && Harmony.GetPatchInfo(_attachItem)?.Postfixes.Any(p => p.PatchMethod == attachPost) != true)
                        harmony.Patch(_attachItem, postfix: new HarmonyMethod(attachPost));
                    if (detachPre != null && Harmony.GetPatchInfo(_detachItem)?.Prefixes.Any(p => p.PatchMethod == detachPre) != true)
                        harmony.Patch(_detachItem, prefix: new HarmonyMethod(detachPre));
                    // HHM 2.3.1 infers attachments from temporary load-time overlaps. Only a Solo world
                    // should infer these; network replicas must wait for an explicit bond.
                    var trigger = AccessTools.Method(_attachableType, "OnTriggerEnter", new[] { typeof(Collider) });
                    var allowTrigger = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(AllowLoadTrigger));
                    if (trigger != null && allowTrigger != null &&
                        Harmony.GetPatchInfo(trigger)?.Prefixes.Any(p => p.PatchMethod == allowTrigger) != true)
                        harmony.Patch(trigger, prefix: new HarmonyMethod(allowTrigger));
                    // Guard HHM's save-load anchor coroutine too (SaveablePrefabPatches.LoadAnchorAttached).
                    var savePatchesType = _attachableType?.Assembly?.GetType("HooksHangMore.SaveablePrefabPatches")
                        ?? _attachableType?.Assembly?.GetTypes().FirstOrDefault(t => t.Name == "SaveablePrefabPatches");
                    var loadAnchor = savePatchesType != null ? AccessTools.Method(savePatchesType, "LoadAnchorAttached") : null;
                    var allowLoadAnchor = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(AllowLoadAnchorAttached));
                    if (loadAnchor != null && allowLoadAnchor != null &&
                        Harmony.GetPatchInfo(loadAnchor)?.Prefixes.Any(p => p.PatchMethod == allowLoadAnchor) != true)
                        harmony.Patch(loadAnchor, prefix: new HarmonyMethod(allowLoadAnchor));
                }
                catch (Exception e)
                {
                    _syncEnabled = false;
                    Plugin.Logger.LogWarning("[HHMCompat] Patching threw. Hook sync disabled. " + e);
                }
            }
            ApplyClientSimulationGuards(harmony);
        }

        private static void ApplyClientSimulationGuards(HarmonyLib.Harmony harmony)
        {
            if (!IsInstalled) return;
            TryPatchGuardPrefix(harmony, _hookedRodPostfix, nameof(PreHookedRodFishUpdate), "hooked rod catch guard");
            TryPatchGuardPrefix(harmony, _hookedFoodDry, nameof(PreHookedFoodDry), "hanging food dry guard");
            if (_anchorAwakePatch != null && _attachedOffsetsField != null)
                TryPatchGuardPrefix(harmony, _anchorAwakePatch, nameof(PreAnchorAwakeEnsureCloneOffset), "clone anchor offset alias");
        }

        private static void PreAnchorAwakeEnsureCloneOffset(Anchor __0)
        {
            if (__0 == null || _attachedOffsetsField == null) return;
            string name = __0.name;
            if (string.IsNullOrEmpty(name)) return;
            int mark = name.IndexOf(CloneAnchorSuffix, StringComparison.Ordinal);
            if (mark <= 0) return;
            try
            {
                if (!(_attachedOffsetsField.GetValue(null) is IDictionary dict) || dict.Contains(name))
                    return;
                string baseName = name.Substring(0, mark);
                if (!dict.Contains(baseName) && baseName.EndsWith("(Clone)", StringComparison.Ordinal))
                    baseName = baseName.Substring(0, baseName.Length - "(Clone)".Length);
                if (dict.Contains(baseName))
                {
                    dict[name] = dict[baseName];
                    AddedAnchorOffsetAliases.Add(name);
                }
            }
            catch (Exception error) { Report(error); }
        }

        private static void TryPatchGuardPrefix(HarmonyLib.Harmony harmony, MethodInfo target, string prefixName, string label)
        {
            if (target == null) return;
            try
            {
                var prefix = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), prefixName);
                if (prefix == null) return;
                if (Harmony.GetPatchInfo(target)?.Prefixes.Any(p => p.PatchMethod == prefix) == true) return;
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[HHMCompat] Failed to install {label}: {e.Message}");
            }
        }

        // HooksHangMore attaches Harmony postfixes to FishingRodFish.Update and FoodState.Update.
        // Harmony runs postfixes even when our Priority.First prefix returns false, so suppress
        // their host/leader-owned simulation on clients here without per-frame allocations.
        private static bool PreHookedRodFishUpdate(FishingRodFish __0, ShipItemFishingRod __1)
        {
            var items = ItemSync.Instance;
            if (items == null || !items.IsSessionActive || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return true;
            try
            {
                var rod = __1 != null ? __1 : ItemSync.ReadFishRod(__0);
                return rod == null || !items.SuppressInstrumentSimulation(rod);
            }
            catch (Exception error) { Report(error); return true; }
        }

        private static bool PreHookedFoodDry(FoodState __0, ShipItemFood __1)
        {
            var items = ItemSync.Instance;
            if (items == null || !items.IsClientSession || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return true;
            try
            {
                ShipItem item = __1 != null ? (ShipItem)__1 : (__0 != null ? __0.GetComponent<ShipItem>() : null);
                return !items.IsRemoteSimulationItem(item);
            }
            catch (Exception error) { Report(error); return true; }
        }

        public static void Reset()
        {
            _bonds.Clear();
            _nextPendingPoll = 0f;
            _applying = false;
            if (AddedAnchorOffsetAliases.Count > 0 && _attachedOffsetsField != null)
            {
                try
                {
                    if (_attachedOffsetsField.GetValue(null) is IDictionary dict)
                        foreach (string alias in AddedAnchorOffsetAliases)
                            dict.Remove(alias);
                }
                catch (Exception error) { Report(error); }
                AddedAnchorOffsetAliases.Clear();
            }
        }

        internal static readonly IVesselLifecycleObserver LifecycleObserver = new HhmLifecycleObserver();

        private sealed class HhmLifecycleObserver : IVesselLifecycleObserver
        {
            public void OnVesselTransition(in VesselTransition tr)
            {
                if (!SyncEnabled) return;
                if (tr.To == VesselAuthorityMode.ActiveSimulated || tr.To == VesselAuthorityMode.Slaved)
                    _nextPendingPoll = 0f;
            }
        }

        internal static void StripInheritedAttachables(GameObject obj)
        {
            if (obj == null || _attachableType == null) return;
            try
            {
                var comps = obj.GetComponents(_attachableType);
                if (comps == null) return;
                for (int i = comps.Length - 1; i >= 0; i--)
                    if (comps[i] != null) UnityEngine.Object.DestroyImmediate(comps[i]);
            }
            catch { }
        }

        private static bool AllowLoadAnchorAttached()
        {
            try
            {
                if (!SyncEnabled || (!Active && !SessionGateway.IsGuestWorld())) return true;
                return false;
            }
            catch (Exception e)
            {
                Report(e);
                return true;
            }
        }

        private static bool AllowLoadTrigger(Component __instance)
        {
            try
            {
                if (!SyncEnabled || (!Active && !SessionGateway.IsGuestWorld()) || __instance == null) return true;
                if (__instance.GetComponent<Anchor>() != null) return false;
                var tool = __instance.GetComponent<ShipItem>();
                return tool == null || ItemSync.Instance == null || !ItemSync.Instance.TrySharedIdentity(tool, out _, out _);
            }
            catch (Exception e)
            {
                Report(e);
                return true;
            }
        }

        // Local hook events

        // Only publish hand interactions. The same attach and detach methods also run during save loading and unloading.
        // On pickup the game sets the held flag before the detach callback.

        private static void AttachPostfix(Component __instance, PickupableItem item)
        {
            if (CanSend) PatchGuard.Run(() => AttachPostfixCore(__instance, item), Report);
        }

        private static void AttachPostfixCore(Component __instance, PickupableItem item)
        {
            if (!CanSend || _applying || item == null || item.held == null) return;
            Send(__instance, item, attached: true);
        }

        private static void DetachPrefix(Component __instance)
        {
            if (CanSend) PatchGuard.Run(() => DetachPrefixCore(__instance), Report);
        }

        private static void DetachPrefixCore(Component __instance)
        {
            if (!CanSend || _applying) return;
            var item = _attachedItem.GetValue(__instance, null) as PickupableItem;
            if (item == null) return;

            var hook = __instance.GetComponent<ShipItem>();
            if (item.held == null && (hook == null || hook.held == null)) return;

            Send(__instance, item, attached: false);
        }

        private static void Send(Component holder, PickupableItem item, bool attached)
        {
            if (!TryDescribe(holder, item, attached, out var packet)) return;
            _bonds.Observe(packet, null, false, Time.unscaledTime);
            Send(packet);
        }

        private static bool TryDescribe(Component holder, PickupableItem item, bool attached, out HookAttachmentMsg packet)
        {
            packet = new HookAttachmentMsg { Attached = attached };
            var items = ItemSync.Instance;
            var hook = holder != null ? holder.GetComponent<ShipItem>() : null;
            if (items == null || hook == null || !items.TrySharedIdentity(hook,
                out packet.HookId, out packet.HookPrefab)) return false;

            if (item is Anchor anchor)
            {
                packet.Kind = HookAttachmentKind.Anchor;
                return AnchorSync.Instance.TryGetAttachmentBoat(anchor, out packet.BoatIndex);
            }

            return item is ShipItem shipItem && items.TrySharedIdentity(shipItem, out packet.ItemId, out packet.ItemPrefab);
        }

        private static void Send(HookAttachmentMsg packet)
            => SessionGateway.SendMod(packet, ModFeatures.HooksHangMore, DeliveryMethod.ReliableOrdered);

        // A pickup can happen before the local HHM dictionary is ready (no native DetachItem callback).
        internal static void OnLocalPickup(ShipItem item)
        {
            if (SyncEnabled) PatchGuard.Run(() => OnLocalPickupCore(item), Report);
        }

        private static void OnLocalPickupCore(ShipItem item)
        {
            if (_applying || !CanSend || item == null || ItemSync.Instance == null ||
                !ItemSync.Instance.TrySharedIdentity(item, out var id, out var prefab)) return;
            if (_bonds.TryGetTool(id, out var packet) && packet.ItemPrefab == prefab)
            {
                var proxy = item.GetItemRigidbody();
                if (proxy != null) proxy.attached = false;
            }
            else if (!_bonds.TryGetHook(id, out packet) || packet.HookPrefab != prefab) return;
            var detach = packet.CopyBond(false);
            _bonds.Observe(detach, Release, false, Time.unscaledTime);
            Send(detach);
        }

        // Remote hook updates

        public static void OnRemoteAttachment(HookAttachmentMsg packet, NetPeer sender)
        {
            if (!Active) return;

            if (packet.Kind == HookAttachmentKind.ClearAll)
            {
                Reset();
                DetachEverything();
                return;
            }

            _bonds.Observe(packet, Release, false, Time.unscaledTime);
            if (packet.Attached) TryApply(packet);
        }

        public static void Tick()
        {
            if (!Active || Time.unscaledTime < _nextPendingPoll) return;
            _nextPendingPoll = Time.unscaledTime + PendingPollInterval;
            _bonds.Poll(Time.unscaledTime, TryApply, null);
        }

        private static void Release(HookAttachmentMsg packet)
        {
            var item = Resolve(packet);
            var hook = ItemSync.Instance?.FindSharedItem(packet.HookId, packet.HookPrefab);
            var holder = hook != null ? hook.GetComponent(_holderType) : null;
            var dictionary = AttachedDictionary();
            if (item != null && holder != null && dictionary != null && ReferenceEquals(dictionary[item], holder))
                DetachLocally(item);
        }

        private static bool TryApply(HookAttachmentMsg packet)
        {
            try
            {
                var item = Resolve(packet);
                var items = ItemSync.Instance;
                if (item == null || items == null || item.held != null) return false;
                var hook = items.FindSharedItem(packet.HookId, packet.HookPrefab);
                if (!items.HookEndpointReady(hook)) return false;
                if (item is Anchor anchor && AnchorSync.Instance.IsCarried(anchor)) return false;
                if (item is ShipItem tool && (!items.HookEndpointReady(tool) ||
                    tool.currentActualBoat != hook.currentActualBoat || tool.currentWalkCol != hook.currentWalkCol))
                    return false;

                var holder = hook.GetComponent(_holderType);
                var attachable = item.GetComponent(_attachableType);
                var dictionary = AttachedDictionary();
                if (holder == null || attachable == null || dictionary == null) return false;

                var occupant = _attachedItem.GetValue(holder, null) as PickupableItem;
                if (!ReferenceEquals(dictionary[item], holder) || occupant != item)
                {
                    _applying = true;
                    try
                    {
                        DetachLocally(item);
                        // A half-restored old holder must not detach the occupant from its newer hook.
                        if (occupant != null && occupant != item && ReferenceEquals(dictionary[occupant], holder))
                            DetachLocally(occupant);
                        _attachItem.Invoke(holder, new object[] { item });
                    }
                    finally { _applying = false; }
                }
                if (!ReferenceEquals(dictionary[item], holder) || _attachedItem.GetValue(holder, null) as PickupableItem != item)
                    return false;
                if (!ReferenceEquals(_holder.GetValue(attachable, null), holder))
                    _holder.SetValue(attachable, holder, null);
                if (item is ShipItem bound)
                {
                    if (Project(bound, hook, attachable))
                        ItemSync.AlignHookProxy(bound);
                    WindicatorsCompat.SyncVisual(bound, remoteHeld: false, inInventory: false, attached: true);
                }
                return true;
            }
            catch (Exception e)
            {
                Report(e);
                return false;
            }
        }

        // HHM AttachItem positions only the physics proxy, once. A puppet has that driver disabled
        // and can receive an older loose pose after the hook. Keep its visual in the hook's frame.
        internal static bool ProjectReplica(int id, ShipItem item)
        {
            if (!SyncEnabled || !_bonds.TryGetTool(id, out var packet) || !Active) return false;
            try
            {
                var items = ItemSync.Instance;
                if (items == null || items.FindSharedItem(id, packet.ItemPrefab) != item ||
                    !items.HookEndpointReady(item)) return false;
                var hook = items.FindSharedItem(packet.HookId, packet.HookPrefab);
                if (!items.HookEndpointReady(hook) || hook.currentActualBoat != item.currentActualBoat ||
                    hook.currentWalkCol != item.currentWalkCol) return false;
                var holder = hook.GetComponent(_holderType);
                if (holder == null || !ReferenceEquals(AttachedDictionary()?[item], holder) ||
                    _attachedItem.GetValue(holder, null) as PickupableItem != item) return false;
                return Project(item, hook, item.GetComponent(_attachableType));
            }
            catch (Exception e) { Report(e); return false; }
        }

        private static bool Project(ShipItem item, ShipItem hook, Component attachable)
        {
            if (attachable == null || _positionOffset == null || _rotationOffset == null) return false;
            Vector3 offset = (Vector3)_positionOffset.GetValue(attachable, null);
            Quaternion rotation = Quaternion.Euler((Vector3)_rotationOffset.GetValue(attachable, null));
            // Far from the camera only a shore hook's body follows an origin shift. AlignHookProxy copies this
            // pose into the tool's own body, so a stale hook visual would move the tool 512 m for good.
            Transform anchor = ItemSync.ResolveWorldPoseTransform(hook, usePlayerFrame: false, held: hook.held != null,
                syncVisualToProxy: false);
            item.transform.SetPositionAndRotation(anchor.TransformPoint(offset), anchor.rotation * rotation);
            return true;
        }

        private static bool ClearStaleProxyAttached(object entryKey)
        {
            var proxy = entryKey is ShipItem ship && ship != null && !ship.nailed ? ship.itemRigidbodyC : null;
            if (proxy != null && proxy.attached && !proxy.inStove && proxy.GetCurrentBox() == null &&
                proxy.GetCurrentInventorySlot() == null)
            {
                proxy.attached = false;
                return true;
            }
            return false;
        }

        private static void DetachLocally(PickupableItem item)
        {
            var dictionary = AttachedDictionary();
            if (dictionary == null || !dictionary.Contains(item)) return;
            var holder = dictionary[item] as Component;
            if (holder == null || _attachedItem.GetValue(holder, null) as PickupableItem != item)
            {
                // A destroyed/rebuilt hook can leave just the dictionary entry behind. Calling
                // DetachItem on a different occupant would detach the wrong tool, while doing
                // nothing makes HHM's next AttachedItems.Add fail with a duplicate key.
                dictionary.Remove(item);
                ForgetHolder(item, holder);
                ClearStaleProxyAttached(item);
                if (item is ShipItem detachedStale)
                    WindicatorsCompat.SyncVisual(detachedStale,
                        remoteHeld: ItemSync.Instance?.IsRemoteInHand(detachedStale) == true,
                        inInventory: false, attached: false);
                return;
            }

            bool wasApplying = _applying;
            _applying = true;
            try { _detachItem.Invoke(holder, null); }
            catch (Exception e) { Plugin.Logger.LogWarning($"[HHMCompat] Could not take {item.name} off its hook: {e.Message}"); }
            finally { _applying = wasApplying; }
            if (item is ShipItem detached)
                WindicatorsCompat.SyncVisual(detached,
                    remoteHeld: ItemSync.Instance?.IsRemoteInHand(detached) == true,
                    inInventory: false, attached: false);
        }

        private static void DetachEverything()
        {
            var dictionary = AttachedDictionary();
            if (dictionary == null) return;
            var items = dictionary.Keys.Cast<PickupableItem>().ToList();
            foreach (var item in items)
                if (item != null) DetachLocally(item);
        }

        private static PickupableItem Resolve(HookAttachmentMsg packet)
        {
            if (packet.Kind == HookAttachmentKind.Anchor)
                return AnchorSync.Instance?.GetAttachmentAnchor(packet.BoatIndex);
            return ItemSync.Instance?.FindSharedItem(packet.ItemId, packet.ItemPrefab);
        }

        /// <summary>Forgets items whose holder was destroyed or holds something else. HHM keeps such an entry
        /// forever, and the attached flag it left would freeze the item where the hook used to be.</summary>
        internal static void PurgeStaleHolders()
        {
            if (!SyncEnabled || _attachedItems == null || _attachedItem == null) return;
            try
            {
                var dictionary = AttachedDictionary();
                if (dictionary == null || dictionary.Count == 0) return;
                List<DictionaryEntry> stale = null;
                foreach (DictionaryEntry entry in dictionary)
                {
                    var item = entry.Key as PickupableItem;
                    var holder = entry.Value as Component;
                    if (item == null || holder == null || _attachedItem.GetValue(holder, null) as PickupableItem != item)
                        (stale ?? (stale = new List<DictionaryEntry>())).Add(entry);
                }
                if (stale == null) return;
                foreach (var entry in stale)
                {
                    dictionary.Remove(entry.Key);
                    bool cleared = ClearStaleProxyAttached(entry.Key);
                    if (cleared && entry.Key is ShipItem ship && ship != null)
                        WindicatorsCompat.SyncVisual(ship,
                            remoteHeld: ItemSync.Instance?.IsRemoteInHand(ship) == true,
                            inInventory: false, attached: false);
                }
                foreach (var entry in stale)
                    if (entry.Key is PickupableItem item && item != null) ForgetHolder(item, entry.Value);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void ForgetHolder(PickupableItem item, object holder)
        {
            if (item == null || _attachableType == null || _holder == null) return;
            var attachable = item.GetComponent(_attachableType);
            if (attachable != null && ReferenceEquals(_holder.GetValue(attachable, null), holder))
                _holder.SetValue(attachable, null, null);
        }

        // A dictionary entry alone can survive a destroyed or replaced holder.
        internal static ShipItemLampHook VerifiedHook(ShipItem item)
        {
            if (!Active || item == null || _attachedItems == null || _attachedItem == null ||
                _attachableType == null || _holder == null) return null;
            try
            {
                var holder = AttachedDictionary()?[item] as Component;
                if (holder == null || _attachedItem.GetValue(holder, null) as PickupableItem != item) return null;
                var attachable = item.GetComponent(_attachableType);
                return attachable != null && ReferenceEquals(_holder.GetValue(attachable, null), holder)
                    ? holder.GetComponent<ShipItemLampHook>() : null;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return null; }
        }

        internal static bool IsAttached(PickupableItem item)
        {
            if (!Active || item == null) return false;
            try
            {
                var dictionary = AttachedDictionary();
                return dictionary != null && dictionary.Contains(item);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[HHMCompat] " + error.Message);

        private static IDictionary AttachedDictionary()
        {
            return (IDictionary)_attachedItems.GetValue(null, null);
        }

    }
}
