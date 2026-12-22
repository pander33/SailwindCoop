using System;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// PowerfulOar (DogEggz.PowerfulOar, 1.1.5) adds scaled oars (Big Oar, Huge Oar, BFO 5000),
    /// Q-key reverse rowing in ShipItemOar.OnAltHeld, and a Bone Island BFO 5000 display item
    /// that calls SaveablePrefab.RegisterToSave() when picked up.
    ///
    /// Scaled oar rowForce/maxBoatSpeed and shop purchases already flow through ItemSync; this
    /// adapter forwards reverse rowing direction in CaptureOarStroke, authors the Bone Island
    /// BFO 5000 when picked up, and clears any unpicked local Bone Island display copy when
    /// another player claims it.
    /// </summary>
    internal static class PowerfulOarCompat
    {
        internal const string Guid = "DogEggz.PowerfulOar";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static Func<bool> _reverseRowHeld;
        private static Type _bfoDisplayType;
        private static FieldInfo _bfoReleased;
        private static FieldInfo _bfoItem;

        internal static void Init(Harmony harmony)
        {
            _adapterReady = false;
            _reverseRowHeld = null;
            _bfoDisplayType = null;
            _bfoReleased = null;
            _bfoItem = null;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin?.Instance == null) return;
            try
            {
                var asm = plugin.Instance.GetType().Assembly;
                bool reverseReady = TryBindReverseRow(asm);
                bool bfoReady = TryPatchBoneIslandBfo(harmony, asm);
                _adapterReady = reverseReady || bfoReady;
                if (_adapterReady)
                    Plugin.Logger.LogInfo("[PowerfulOarCompat] Ready for PowerfulOar " + plugin.Metadata?.Version +
                        " (reverseRow=" + reverseReady + ", bfoDisplay=" + bfoReady + ")");
                else
                    Plugin.Logger.LogWarning("[PowerfulOarCompat] PowerfulOar detected, but expected members did not resolve.");
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static bool TryBindReverseRow(Assembly asm)
        {
            var inputType = asm.GetType("PowerfulOar.PowerfulOarInput");
            var getter = inputType != null ? AccessTools.DeclaredPropertyGetter(inputType, "ReverseRowHeld") : null;
            if (getter == null || !getter.IsStatic || getter.ReturnType != typeof(bool) || getter.GetParameters().Length != 0)
                return false;
            _reverseRowHeld = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
            return true;
        }

        private static bool TryPatchBoneIslandBfo(Harmony harmony, Assembly asm)
        {
            var displayType = asm.GetType("PowerfulOar.BoneIslandBfoDisplay");
            if (displayType == null) return false;
            var update = AccessTools.DeclaredMethod(displayType, "Update", Type.EmptyTypes);
            var released = AccessTools.DeclaredField(displayType, "released");
            var item = AccessTools.DeclaredField(displayType, "item");
            if (update == null || released?.FieldType != typeof(bool) || item == null || !typeof(ShipItem).IsAssignableFrom(item.FieldType))
                return false;

            _bfoDisplayType = displayType;
            _bfoReleased = released;
            _bfoItem = item;
            var pre = AccessTools.DeclaredMethod(typeof(PowerfulOarCompat), nameof(PreBfoUpdate));
            var post = AccessTools.DeclaredMethod(typeof(PowerfulOarCompat), nameof(PostBfoUpdate));
            if (pre == null || post == null) return false;
            var existing = Harmony.GetPatchInfo(update);
            bool hasPre = existing?.Prefixes.Any(p => p.PatchMethod == pre) == true;
            bool hasPost = existing?.Postfixes.Any(p => p.PatchMethod == post) == true;
            if (!hasPre || !hasPost)
                harmony.Patch(update,
                    prefix: hasPre ? null : new HarmonyMethod(pre),
                    postfix: hasPost ? null : new HarmonyMethod(post));
            return true;
        }

        internal static bool IsReverseRowHeld()
        {
            var fn = _reverseRowHeld;
            if (fn == null) return false;
            try { return fn(); }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static void PreBfoUpdate(Component __instance, out bool __state)
        {
            var items = ItemSync.Instance;
            if (!ModApi.ModSyncOwnership.AdapterMayRun(Guid) || items == null || !items.IsConnectedSession || __instance == null || _bfoReleased == null)
            {
                __state = true;
                return;
            }
            try { __state = (bool)_bfoReleased.GetValue(__instance); }
            catch (Exception error) { __state = true; PatchGuard.Fail(Report, error); }
        }

        private static void PostBfoUpdate(Component __instance, bool __state)
        {
            if (__state || __instance == null || _bfoReleased == null || _bfoItem == null) return;
            try
            {
                if (!(bool)_bfoReleased.GetValue(__instance)) return;
                var bfo = _bfoItem.GetValue(__instance) as ShipItem;
                if (bfo != null) ItemSync.Instance?.NotifyClientAuthored(bfo);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        internal static void OnSharedItemSpawned(int prefabIndex, ShipItem item)
        {
            if (!Ready || item == null || !(item is ShipItemOar) || _bfoDisplayType == null || _bfoReleased == null) return;
            try
            {
                var displays = UnityEngine.Object.FindObjectsOfType(_bfoDisplayType);
                if (displays == null || displays.Length == 0) return;
                for (int i = 0; i < displays.Length; i++)
                {
                    var display = displays[i] as Behaviour;
                    if (display == null || (bool)_bfoReleased.GetValue(display)) continue;
                    var displayItem = _bfoItem != null ? _bfoItem.GetValue(display) as ShipItem : display.GetComponent<ShipItem>();
                    if (displayItem == null || ReferenceEquals(displayItem, item)) continue;
                    if (displayItem.GetPrefabIndex() != prefabIndex) continue;
                    // Mark released before destroying so BoneIslandBfoDisplay.OnDestroy does not re-queue
                    // a replacement display when Bone Island stays loaded.
                    _bfoReleased.SetValue(display, true);
                    display.enabled = false;
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        displayItem.DestroyItem();
                }
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void Report(Exception error)
            => Plugin.Logger.LogWarning("[PowerfulOarCompat] " + error);
    }
}
