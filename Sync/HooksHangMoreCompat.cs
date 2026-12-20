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
    /// HooksHangMore (bryon82, com.raddude.hookshangmore) lets a fishing rod, broom, chip log, quadrant, knife,
    /// hammer, oar, anemometer or a boat's anchor hang on a lamp hook. It does not use HangableItem, so the ItemHung
    /// path never sees it: AttachableItemHolder keeps the item in a dictionary local to each machine and sets
    /// `attached` on the item's rigidbody. Everyone else only got an ordinary drop at the hand, so the rod fell to the
    /// deck on their screens.
    ///
    /// Built against 2.2.3. All reflected, because the mod may be absent, and a miss turns this off with a warning.
    /// Its buckets, kettles, pots, mugs and fish do use HangableItem and sync through ItemHung already.
    /// </summary>
    public static class HooksHangMoreCompat
    {
        public const string Guid = "com.raddude.hookshangmore";
        private const string AssemblyName = "HooksHangMore";

        private const float PendingPollInterval = 0.25f;
        private const float PendingTimeout = 15f;

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => Net?.Role == Role.Host;
        private static bool Active => SyncEnabled && CoopBehaviour.Instance?.PlayingCoop == true &&
            (Host || (Net.HostModFeatures & ModFeatures.HooksHangMore) != 0);

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get; private set; }

        private static Type _holderType;
        private static Type _attachableType;
        private static MethodInfo _attachItem;     // internal void AttachItem(PickupableItem)
        private static MethodInfo _detachItem;     // internal void DetachItem()
        private static PropertyInfo _attachedItem; // public PickupableItem AttachedItem
        private static PropertyInfo _holder;       // internal AttachableItemHolder Holder (on AttachableItem)
        private static PropertyInfo _attachedItems; // internal static Dictionary<PickupableItem, AttachableItemHolder>
        private static MethodInfo _hookedRodPostfix; // AttachableFishingRodPatches+FishingRodFishPatches.Postfix
        private static MethodInfo _hookedFoodDry;    // HangableFoodPatches+FoodStatePatches.HangDry

        // While this machine applies a crewmate's change, HooksHangMore's own methods must not broadcast it back.
        private static bool _applying;

        // An attach is sent while the item is still in the hanger's hand, ahead of the drop, and it may name an item
        // this machine has not spawned yet. It waits here until the item is at rest.
        private class PendingAttach
        {
            public HookAttachmentMsg Packet;
            public NetPeer Sender;
            public float Time;
        }

        private static readonly Dictionary<string, PendingAttach> _pending = new Dictionary<string, PendingAttach>();
        private static readonly List<string> _pendingScratch = new List<string>();
        private static float _nextPendingPoll;

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            _hookedRodPostfix = null;
            _hookedFoodDry = null;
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
                _attachedItems = pluginType != null ? AccessTools.Property(pluginType, "AttachedItems") : null;

                _hookedRodPostfix = ResolveHookedRodPostfix(asm);
                _hookedFoodDry = ResolveHookedFoodDry(asm);

                SyncEnabled = _attachItem != null && _detachItem != null && _attachedItem != null && _holder != null && _attachedItems != null;
                if (SyncEnabled)
                    Plugin.Logger.LogInfo($"[HHMCompat] HooksHangMore v{version} detected; hook sync enabled.");
                else
                    Plugin.Logger.LogWarning($"[HHMCompat] HooksHangMore v{version} detected, but its members did not resolve. " +
                        "Hook sync disabled, so items on its hooks will not show for crewmates. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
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

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (SyncEnabled)
            {
                try
                {
                    var attachPost = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(AttachPostfix));
                    var detachPre = AccessTools.DeclaredMethod(typeof(HooksHangMoreCompat), nameof(DetachPrefix));
                    if (attachPost != null && Harmony.GetPatchInfo(_attachItem)?.Postfixes.Any(p => p.PatchMethod == attachPost) != true)
                        harmony.Patch(_attachItem, postfix: new HarmonyMethod(attachPost));
                    if (detachPre != null && Harmony.GetPatchInfo(_detachItem)?.Prefixes.Any(p => p.PatchMethod == detachPre) != true)
                        harmony.Patch(_detachItem, prefix: new HarmonyMethod(detachPre));
                }
                catch (Exception e)
                {
                    SyncEnabled = false;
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
        // their host-owned simulation on clients here without per-frame allocations.
        private static bool PreHookedRodFishUpdate(FishingRodFish __0, ShipItemFishingRod __1)
        {
            var items = ItemSync.Instance;
            if (items == null || !items.IsSessionActive) return true;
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
            if (items == null || !items.IsClientSession) return true;
            try
            {
                ShipItem item = __1 != null ? (ShipItem)__1 : (__0 != null ? __0.GetComponent<ShipItem>() : null);
                return !items.IsRemoteSimulationItem(item);
            }
            catch (Exception error) { Report(error); return true; }
        }

        public static void Reset()
        {
            _pending.Clear();
            _applying = false;
        }

        // === Sending ===

        // HooksHangMore's own trigger path re-attaches items while a save loads, on every machine from its own data,
        // and its OnDestroy paths detach what goes out of range. Only a hand starts or ends a real change: the click
        // path runs with the item held, and OnPickup runs after GoPointer.PickUpItem has set held.

        private static void AttachPostfix(Component __instance, PickupableItem item)
        {
            if (Active) PatchGuard.Run(() => AttachPostfixCore(__instance, item), Report);
        }

        private static void AttachPostfixCore(Component __instance, PickupableItem item)
        {
            if (!Active || _applying || item == null || item.held == null) return;
            Send(__instance, item, attached: true);
        }

        private static void DetachPrefix(Component __instance)
        {
            if (Active) PatchGuard.Run(() => DetachPrefixCore(__instance), Report);
        }

        private static void DetachPrefixCore(Component __instance)
        {
            if (!Active || _applying) return;
            var item = _attachedItem.GetValue(__instance, null) as PickupableItem;
            if (item == null) return;

            var hook = __instance.GetComponent<ShipItem>();
            if (item.held == null && (hook == null || hook.held == null)) return;

            Send(__instance, item, attached: false);
        }

        private static void Send(Component holder, PickupableItem item, bool attached)
        {
            if (!TryDescribe(holder, item, attached, out var packet)) return;
            SupersedePending(packet);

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

        private static void Send(HookAttachmentMsg packet, NetPeer except = null)
            => Net.SendMod(packet, ModFeatures.HooksHangMore, DeliveryMethod.ReliableOrdered, except);

        /// <summary>Host: the save data for a hook's anchor is not in the join snapshot, so tell the joiner everything.</summary>
        public static void ResyncTo(NetPeer peer)
        {
            if (!Active || !Host || (Net.FeaturesOf(peer) & ModFeatures.HooksHangMore) == 0) return;
            peer.Send(new HookAttachmentMsg { Kind = HookAttachmentKind.ClearAll }, DeliveryMethod.ReliableOrdered);
            var dictionary = AttachedDictionary();
            if (dictionary == null) return;
            foreach (DictionaryEntry entry in dictionary)
                if (TryDescribe(entry.Value as Component, entry.Key as PickupableItem, true, out var packet))
                    peer.Send(packet, DeliveryMethod.ReliableOrdered);
        }

        // === Receiving ===

        public static void OnRemoteAttachment(HookAttachmentMsg packet, NetPeer sender)
        {
            if (!Active) return;
            if (Host && (Net.FeaturesOf(sender) & ModFeatures.HooksHangMore) == 0) return;


            if (packet.Kind == HookAttachmentKind.ClearAll)
            {
                if (Host) return;
                _pending.Clear();
                DetachEverything();
                return;
            }

            string key = PendingKey(packet);
            SupersedePending(packet);
            if (!packet.Attached)
            {
                var item = Resolve(packet);
                var hook = ItemSync.Instance?.FindSharedItem(packet.HookId, packet.HookPrefab);
                var holder = hook != null ? hook.GetComponent(_holderType) : null;
                var dictionary = AttachedDictionary();
                if (item != null && holder != null && dictionary != null && ReferenceEquals(dictionary[item], holder))
                    DetachLocally(item);
                if (Host) Send(packet, sender);
                return;
            }

            if (TryApply(packet))
            {
                if (Host) Send(packet, sender);
            }
            else _pending[key] = new PendingAttach { Packet = packet, Sender = sender, Time = Time.unscaledTime };
        }

        public static void Tick()
        {
            if (!Active) return;
            if (_pending.Count == 0 || Time.unscaledTime < _nextPendingPoll) return;
            _nextPendingPoll = Time.unscaledTime + PendingPollInterval;

            _pendingScratch.Clear();
            foreach (var kvp in _pending)
            {
                if (Time.unscaledTime - kvp.Value.Time > PendingTimeout)
                {
                    Plugin.Logger.LogWarning($"[HHMCompat] Gave up hanging {kvp.Key} on hook {kvp.Value.Packet.HookId}");
                    _pendingScratch.Add(kvp.Key);
                }
                else if (TryApply(kvp.Value.Packet))
                {
                    if (Host) Send(kvp.Value.Packet, kvp.Value.Sender);
                    _pendingScratch.Add(kvp.Key);
                }
            }
            foreach (var key in _pendingScratch) _pending.Remove(key);
            _pendingScratch.Clear();
        }

        private static bool TryApply(HookAttachmentMsg packet)
        {
            var item = Resolve(packet);
            if (item == null) return false;

            // Still on its way out of a crewmate's hands: the drop that follows the attach would undo this.
            if (item is Anchor anchor)
            {
                if (AnchorSync.Instance.IsCarried(anchor)) return false;
            }
            else if (item is ShipItem shipItem && ItemSync.Instance?.HeldByRemotePlayer(shipItem) == true)
            {
                return false;
            }
            if (item.held != null) return false;

            var hook = ItemSync.Instance?.FindSharedItem(packet.HookId, packet.HookPrefab);
            var holder = hook != null ? hook.GetComponent(_holderType) : null;
            var attachable = item.GetComponent(_attachableType);
            if (holder == null || attachable == null) return false;

            var dictionary = AttachedDictionary();
            if (dictionary == null) return false;
            if (ReferenceEquals(dictionary[item], holder)) return true;

            _applying = true;
            try
            {
                // AttachItem adds to a dictionary and throws on a second add, and a hook holds one thing.
                DetachLocally(item);
                var occupant = _attachedItem.GetValue(holder, null) as PickupableItem;
                if (occupant != null) DetachLocally(occupant);

                _attachItem.Invoke(holder, new object[] { item });
                _holder.SetValue(attachable, holder, null);

            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[HHMCompat] Could not hang {item.name} on hook {packet.HookId}: {e.Message}");
                return false;
            }
            finally
            {
                _applying = false;
            }
            return true;
        }

        private static void DetachLocally(PickupableItem item)
        {
            var dictionary = AttachedDictionary();
            var holder = dictionary != null ? dictionary[item] : null;
            if (holder == null) return;

            bool wasApplying = _applying;
            _applying = true;
            try { _detachItem.Invoke(holder, null); }
            catch (Exception e) { Plugin.Logger.LogWarning($"[HHMCompat] Could not take {item.name} off its hook: {e.Message}"); }
            finally { _applying = wasApplying; }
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

        private static string PendingKey(HookAttachmentMsg packet)
        {
            return packet.Kind == HookAttachmentKind.Anchor ? "anchor of " + packet.BoatIndex : "item " + packet.ItemId;
        }

        private static void SupersedePending(HookAttachmentMsg packet)
        {
            string key = PendingKey(packet);
            if (packet.Attached)
            {
                _pending.Remove(key);
                foreach (var other in _pending.Where(entry => SameHook(entry.Value.Packet, packet)).Select(entry => entry.Key).ToArray())
                    _pending.Remove(other);
            }
            else if (_pending.TryGetValue(key, out var pending) && SameHook(pending.Packet, packet))
                _pending.Remove(key);
        }

        private static bool SameHook(HookAttachmentMsg a, HookAttachmentMsg b)
            => a.HookId == b.HookId && a.HookPrefab == b.HookPrefab;
    }
}
