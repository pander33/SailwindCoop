using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Persists hanging geometry through the mod's own save string and the item state stream.</summary>
    internal static class HangingHammocksCompat
    {
        private static readonly Dictionary<ShipItem, string> Pending = new Dictionary<ShipItem, string>();
        private static readonly List<ShipItem> PendingItems = new List<ShipItem>();

        internal const string Guid = "fluffyjesus.sailwind.hanginghammock";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static Type _hanger;
        private static PropertyInfo _hung;
        private static FieldInfo _item, _supportDeadline;
        private static MethodInfo _ensureTwin, _restore, _unhang;
        private static string _keyPrefix;
        internal static string NativeSavePrefix => Ready ? _keyPrefix : null;
        private static readonly ManagedSaveErasures SaveChanges = new ManagedSaveErasures();
        internal static void CaptureErasedKeys(LiveSceneExportOverlay overlay) => SaveChanges.Capture(overlay);
        private static CoopLog.Repeat _faults;

        internal static void Install(Harmony harmony)
        {
            _adapterReady = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var mod) || mod.Instance == null) return;
            _hanger = mod.Instance.GetType().Assembly.GetType("HangingHammock.HammockHanger", true);
            _hung = AccessTools.DeclaredProperty(_hanger, "IsHung");
            _item = AccessTools.DeclaredField(_hanger, "item");
            _supportDeadline = AccessTools.DeclaredField(_hanger, "poleWaitUntil");
            _keyPrefix = AccessTools.DeclaredField(_hanger, "KeyPrefix")?.GetRawConstantValue() as string;
            _ensureTwin = AccessTools.DeclaredMethod(_hanger, "EnsureTwin", Type.EmptyTypes);
            _restore = AccessTools.DeclaredMethod(_hanger, "TryRestore", Type.EmptyTypes);
            _unhang = AccessTools.DeclaredMethod(_hanger, "Unhang", Type.EmptyTypes);
            var save = AccessTools.DeclaredMethod(_hanger, "Save", Type.EmptyTypes);
            var update = AccessTools.DeclaredMethod(_hanger, "Update", Type.EmptyTypes);
            var poleHolds = AccessTools.DeclaredMethod(_hanger, "PoleHolds", Type.EmptyTypes);
            var freePolesHold = AccessTools.DeclaredMethod(_hanger, "FreePolesHold", Type.EmptyTypes);
            if (_hung?.PropertyType != typeof(bool) || _item == null || !typeof(ShipItem).IsAssignableFrom(_item.FieldType)
                || _supportDeadline?.FieldType != typeof(float) || string.IsNullOrEmpty(_keyPrefix)
                || _ensureTwin?.ReturnType != typeof(bool) || _restore == null || _unhang == null || save == null
                || update == null || poleHolds?.ReturnType != typeof(bool) || freePolesHold?.ReturnType != typeof(bool))
                throw new MissingMemberException("Hanging Hammocks item geometry and support");

            harmony.Patch(save, postfix: Patch(nameof(PostSave)));
            harmony.Patch(_unhang, postfix: Patch(nameof(PostUnhang)));
            harmony.Patch(update, prefix: Patch(nameof(PreUpdate)));
            harmony.Patch(poleHolds, prefix: Patch(nameof(PreCheckSupport)));
            harmony.Patch(freePolesHold, prefix: Patch(nameof(PreCheckSupport)));
            _adapterReady = true;
            Plugin.Logger.LogInfo("[HangingHammocksCompat] Ready for Hanging Hammocks " + mod.Metadata.Version);
        }

        private static HarmonyMethod Patch(string method) => new HarmonyMethod(typeof(HangingHammocksCompat), method);

        internal static bool IsHung(ShipItem item)
        {
            if (!Ready || !(item is ShipItemBed)) return false;
            try
            {
                var hanger = item.GetComponent(_hanger);
                return hanger != null && (bool)_hung.GetValue(hanger);
            }
            catch { return false; }
        }

        internal static string Capture(ShipItem item)
        {
            if (!Ready || !(item is ShipItemBed) || item.GetComponent(_hanger) == null) return null;
            if (Pending.TryGetValue(item, out string pending)) return pending;
            string key = SaveKey(item);
            if (key == null || GameState.modData == null) return null;
            return GameState.modData.TryGetValue(key, out string state) && state?.Length > 0
                ? (state.Length <= ItemDetails.MaxHammockLength ? state : null)
                : "";
        }

        internal static void Apply(ShipItem item, string state)
        {
            if (!Ready || state == null || !(item is ShipItemBed) || item.GetComponent(_hanger) == null) return;
            Pending[item] = state;
        }

        internal static void RetryPending(ItemSync items)
        {
            if (Pending.Count == 0) return;
            PendingItems.AddRange(Pending.Keys);
            try
            {
                foreach (var item in PendingItems)
                    if (item == null || TryApply(item, Pending[item], items))
                        Pending.Remove(item);
            }
            finally { PendingItems.Clear(); }
        }

        internal static void Clear() { Pending.Clear(); SaveChanges.Clear(); }

        private static bool TryApply(ShipItem item, string state, ItemSync items)
        {
            if (GameState.currentlyLoading) return false;
            try
            {
                var hanger = item.GetComponent(_hanger);
                string key = SaveKey(item);
                if (hanger == null || key == null) return false;
                bool hung = (bool)_hung.GetValue(hanger);
                if (state.Length == 0)
                {
                    if (hung)
                        using (InteractionContext.Begin(InteractionSource.RemoteApply))
                            _unhang.Invoke(hanger, null);
                    GameState.modData?.Remove(key);
                    SaveChanges.Record(key, present: false);
                    return true;
                }

                if (hung && GameState.modData != null && GameState.modData.TryGetValue(key, out string old) && old == state) return true;
                if (item.held != null || !item.nailed || !items.HammockPoseReady(item) ||
                    item.GetItemRigidbody() == null || !(bool)_ensureTwin.Invoke(hanger, null)) return false;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (hung) _unhang.Invoke(hanger, null);
                    GameState.modData ??= new Dictionary<string, string>();
                    GameState.modData[key] = state;
                    _restore.Invoke(hanger, null);
                    SaveChanges.Record(key, present: true);
                }
                return (bool)_hung.GetValue(hanger);
            }
            catch (Exception error) { Warn(error); return false; }
        }

        private static string SaveKey(ShipItem item)
        {
            int id = item.GetComponent<SaveablePrefab>()?.instanceId ?? 0;
            return id > 0 ? _keyPrefix + id : null;
        }

        private static void PostSave(Component __instance) => Publish(__instance, hung: true);
        private static void PostUnhang(Component __instance) => Publish(__instance, hung: false);

        private static void Publish(Component hanger, bool hung)
        {
            var items = ItemSync.Instance;
            if (!Ready || InteractionContext.Suppressed || items?.IsSessionActive != true || GameState.currentlyLoading)
                return;
            try
            {
                var item = _item.GetValue(hanger) as ShipItem;
                if (item == null || !item.sold || items.IsRemoteHeld(item)) return;
                // A native Unhang has completed, independently of any later network delivery.
                SaveChanges.Record(SaveKey(item), present: hung);
                Pending.Remove(item);
                // A pickup travels through ItemRequest.Pickup. Unhang during that pickup has no
                // new resting pose, but removing the old save string is still a semantic change.
                items.NotifyHammockChanged(item, hung);
            }
            catch (Exception error) { Warn(error); }
        }

        private static bool PreUpdate(Component __instance)
        {
            var items = ItemSync.Instance;
            if (!Ready || items?.IsSessionActive != true) return true;
            try { return !items.IsRemoteHeld(_item.GetValue(__instance) as ShipItem); }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool PreCheckSupport(Component __instance, ref bool __result)
        {
            var items = ItemSync.Instance;
            if (!Ready || items?.IsClientSession != true) return true;
            try
            {
                var item = _item.GetValue(__instance) as ShipItem;
                if (!items.IsRemoteSimulationItem(item) || Time.time < (float)_supportDeadline.GetValue(__instance)) return true;
                // Allow the mod to look for saved poles during its restore window. Once it
                // closes, only the host decides that a missing pole physically drops the bed.
                __result = true;
                return false;
            }
            catch (Exception error) { Warn(error); return true; }
        }

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[HangingHammocks] Sync failed", error.InnerException ?? error, ref _faults);
    }

    public sealed partial class ItemSync
    {
        internal bool HammockPoseReady(ShipItem item)
        {
            if (!_byItem.TryGetValue(item, out var entry) || entry.HolderNetId != 0) return false;
            return SessionGateway.IsBubbleLeader() || (entry.PuppetApplied && entry.RemotePose != null &&
                (entry.RemotePose.Frame != CoordFrame.Boat || BoatLocator.FindByIndex(entry.RemotePose.BoatIndex) != null));
        }

        internal void NotifyHammockChanged(ShipItem item, bool hung)
        {
            // Hang and height adjustment put the physical twin at rest before updating the mesh.
            if (hung) MoveItemToProxy(item);
            NotifyItemStateChanged(item, hung ? "hammock hung or adjusted" : "hammock taken down");
        }
    }
}
