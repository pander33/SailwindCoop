using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// RadRefinements (com.raddude.radrefinements) adds:
    /// - KnifeWood.CutContainer (breaks empty crates/barrels/bottles into firewood prefab 71)
    /// - SwapSlot.SwapItems / SwapSlotToOpenInvSlot / WithdrawFromSwapSlot (bypasses InsertItem/WithdrawItem)
    /// - Continual rowing in ShipItemOar.OnAltHeld (handled via Priority.Last on ItemPatches.PostOarAltHeld).
    /// </summary>
    public static class RadRefinementsCompat
    {
        public const string Guid = "com.raddude.radrefinements";
        private const string AssemblyName = "RadRefinements";

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get => _syncEnabled && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _syncEnabled = value; }
        private static bool _syncEnabled;

        private static MethodInfo _cutContainer;
        private static MethodInfo _swapItems;
        private static MethodInfo _swapToOpen;
        private static MethodInfo _withdrawSwap;
        private static PropertyInfo _swapSlotProp;
        private static float _nextCutUnavailableNotice;
        private static ModApi.ICoopModHandle _knife;
        private static readonly HashSet<uint> PendingCuts = new HashSet<uint>();

        // The claim is about the actually installed native guard, independently of
        // belt swapping. Registration of the exact vendor build alone is insufficient.
        internal static bool KnifeCutReady
        {
            get
            {
                if (_cutContainer == null || !ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return false;
                try
                {
                    var prefix = AccessTools.DeclaredMethod(typeof(RadRefinementsCompat), nameof(PreCutContainer));
                    return HasInstalledCutGuard(_cutContainer, prefix);
                }
                catch { return false; }
            }
        }

        private static bool HasInstalledCutGuard(MethodInfo target, MethodInfo prefix) =>
            target != null && prefix != null && Harmony.GetPatchInfo(target)?.Prefixes.Any(p => p.PatchMethod == prefix) == true;

        internal static bool TryPrepareCoop(out string reason)
        {
            reason = null;
            // 1.11 removed KnifeWood; an independent self-syncing adapter owns its
            // own native methods. Neither of those needs this built-in cut guard.
            if (_cutContainer == null || !ModApi.ModSyncOwnership.AdapterMayRun(Guid) || KnifeCutReady) return true;
            reason = "RadRefinements container cutting could not be synchronized. Restart with compatible mod hooks before joining or hosting.";
            return false;
        }

        private static void RegisterReleasedKnife(Assembly assembly)
        {
            if (_knife != null || _cutContainer == null || UnityEngine.Application.version != "1.0.7" ||
                assembly?.ManifestModule.ModuleVersionId.ToString("D") != "291a3243-3939-4790-8d78-0fe43e70203a" ||
                !BetterFishingLureContract.ExactFile(assembly.Location, "14ABD24E439C021EDB6AEA286EBC94B52354D3D2A24377A80BC250B17654D567")) return;
            _knife=ModApi.CoopModApi.RegisterMod(new ModApi.ModRegistrationSpec{ModGuid=RadKnifeWood.Adapter,DisplayName="RadRefinements container cutting",
                ModVersion="1.10.0",SchemaVersion=1,Requirement=ModRequirementPolicy.ClientOptional,
                Flags=RadKnifeWood.Flag|ModWorldOperationWire.RegistrationFlag,PrefabFingerprint=RadKnifeWood.Fingerprint});
            _knife.SessionEnded+=_=>PendingCuts.Clear();
            _knife.ItemDespawned+=id=>PendingCuts.Remove(id);
        }

        private static bool TrySubmitCut(ShipItem container)
        {
            if (_knife == null || !KnifeCutReady || !ModApi.ModApiRuntime.IsRadKnifeNegotiated() || !_knife.World.IsAvailable ||
                container == null || !_knife.Entities.TryGetItemId(container, out uint id) || id == 0) return false;
            int n=RadKnifeWood.Count(container.GetPrefabIndex());
            if (n == 0) return false;
            var directory=PrefabsDirectory.instance?.directory;
            var wood=directory!=null && directory.Length>RadKnifeWood.Wood ? directory[RadKnifeWood.Wood] : null;
            var fuel=wood!=null ? wood.GetComponent<ShipItemStoveFuel>() : null;
            if (fuel==null || wood.GetComponent<SaveablePrefab>()?.prefabIndex!=RadKnifeWood.Wood || fuel.health!=0f || fuel.amount!=0f) return false;
            if (PendingCuts.Contains(id)) return true;
            if (PendingCuts.Count >= 16) return false;
            var anchor = container.transform.position; var op=System.Guid.NewGuid();
            PendingCuts.Add(id);
            try
            {
                if (_knife.World.Submit(op, b=>
                {
                    b.Consume(id);
                    for(int i=0;i<n;i++) b.CreateOnShore(RadKnifeWood.Wood,anchor,UnityEngine.Quaternion.identity,0f);
                }, reply =>
                {
                    PendingCuts.Remove(id);
                    if (reply.Status == OperationReceiptStatus.UnknownOrArchived || reply.Status == OperationReceiptStatus.Pending)
                        Runtime.CoopBehaviour.Instance?.ShowToast("The cut was not confirmed. Check the container after reconnecting.");
                    else if (reply.Status != OperationReceiptStatus.Applied && reply.Status != OperationReceiptStatus.DuplicateCached)
                        Runtime.CoopBehaviour.Instance?.ShowToast("This container was not cut. Check that it is empty and that you are holding a knife.");
                })) return true;
            }
            catch { PendingCuts.Remove(id); throw; }
            PendingCuts.Remove(id); return false;
        }


        public static void Init()
        {
            IsInstalled = false;
            _syncEnabled = false;
            _cutContainer = _swapItems = _swapToOpen = _withdrawSwap = null;
            _swapSlotProp = null;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);

                var knifeType = asm?.GetType("RadRefinements.KnifeWood");
                var swapType = asm?.GetType("RadRefinements.SwapSlot");
                _cutContainer = knifeType != null ? AccessTools.Method(knifeType, "CutContainer", new[] { typeof(ShipItem) }) : null;
                _swapItems = swapType != null ? AccessTools.Method(swapType, "SwapItems", new[] { typeof(PickupableItem), typeof(GPButtonInventorySlot) }) : null;
                _swapToOpen = swapType != null ? AccessTools.Method(swapType, "SwapSlotToOpenInvSlot", Type.EmptyTypes) : null;
                _withdrawSwap = swapType != null ? AccessTools.Method(swapType, "WithdrawFromSwapSlot", Type.EmptyTypes) : null;
                _swapSlotProp = swapType != null ? AccessTools.Property(swapType, "Slot") : null;

                _syncEnabled = _cutContainer != null || _swapItems != null;
                RegisterReleasedKnife(asm);
                if (_syncEnabled)
                    Plugin.Logger.LogInfo("[RadRefinementsCompat] RadRefinements detected; KnifeWood/SwapSlot sync enabled.");
                else
                    Plugin.Logger.LogWarning("[RadRefinementsCompat] RadRefinements detected, but target methods did not resolve.");
            }
            catch (Exception e)
            {
                _syncEnabled = false;
                Plugin.Logger.LogWarning("[RadRefinementsCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!_syncEnabled) return;
            try
            {
                if (_cutContainer != null)
                    harmony.Patch(_cutContainer,
                        prefix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PreCutContainer)) { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PostCutContainer)));
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RadRefinementsCompat] Container cut hook: " + e.Message);
            }
            bool swapReady = false;
            try
            {
                if (_swapItems != null)
                    harmony.Patch(_swapItems,
                        prefix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PreSwapItems)),
                        postfix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PostSwapItems)));
                if (_swapToOpen != null && _swapSlotProp != null)
                    harmony.Patch(_swapToOpen,
                        prefix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PreSwapSlotItem)),
                        postfix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PostSwapSlotItem)));
                if (_withdrawSwap != null && _swapSlotProp != null)
                    harmony.Patch(_withdrawSwap,
                        prefix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PreSwapSlotItem)),
                        postfix: new HarmonyMethod(typeof(RadRefinementsCompat), nameof(PostSwapSlotItem)));
                swapReady = _swapItems != null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RadRefinementsCompat] Belt swap hooks: " + e.Message);
            }
            _syncEnabled = KnifeCutReady || swapReady;
        }

        private static bool IsClient =>
            ItemSync.Instance?.IsClientSession == true;

        private static bool PreCutContainer(ShipItem __0, out HashSet<ShipItemStoveFuel> __state)
        {
            __state = null;
            if (!ModApi.ModSyncOwnership.AdapterMayRun(Guid)) return true;
            if (SessionGateway.IsDedicatedActive)
            {
                if (SessionGateway.IsDedicatedPlaying && !InteractionContext.Suppressed)
                {
                    try { if (TrySubmitCut(__0)) return false; }
                    catch (Exception e) { Plugin.Logger.LogWarning("[RadRefinementsCompat] Container cut was not queued: " + e.Message); }
                }
                // A separate spawn followed by Consume is not atomic. It also cannot
                // remove this source via the Dedicated food/hook consumption path.
                // Do not perform either local effect, even on the bubble simulator.
                if (SessionGateway.IsDedicatedPlaying && !InteractionContext.Suppressed &&
                    UnityEngine.Time.unscaledTime >= _nextCutUnavailableNotice)
                {
                    _nextCutUnavailableNotice = UnityEngine.Time.unscaledTime + 2f;
                    const string text = "Cutting containers into firewood is unavailable on this server.";
                    Runtime.CoopBehaviour.Notice(text);
                    try { NotificationUi.instance?.ShowNotification(text); }
                    catch { /* The native cut must stay blocked even if the UI is unavailable. */ }
                }
                return false;
            }

            try
            {
                if (IsClient)
                    __state = new HashSet<ShipItemStoveFuel>(UnityEngine.Object.FindObjectsOfType<ShipItemStoveFuel>());
            }
            catch { __state = null; }
            return true;
        }

        private static void PostCutContainer(ShipItem __0, HashSet<ShipItemStoveFuel> __state)
        {
            try
            {
                if (__state == null || !IsClient) return;
                var items = ItemSync.Instance;
                if (items == null) return;
                int spawned = 0;
                foreach (var log in UnityEngine.Object.FindObjectsOfType<ShipItemStoveFuel>())
                {
                    if (log == null || __state.Contains(log)) continue;
                    items.NotifyClientAuthored(log);
                    spawned++;
                }
                if (spawned > 0 && __0 != null)
                    items.NotifyConsume(__0);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RadRefinementsCompat] PostCutContainer: " + e.Message);
            }
        }

        private static void PreSwapItems(GPButtonInventorySlot __1, out ShipItem __state)
        {
            __state = null;
            try
            {
                if (Runtime.CoopBehaviour.Instance?.PlayingCoop != true || !ModApi.ModSyncOwnership.AdapterMayRun(Guid) || __1 == null) return;
                __state = __1.currentItem;
            }
            catch { __state = null; }
        }

        private static void PostSwapItems(GPButtonInventorySlot __1, ShipItem __state)
        {
            try
            {
                if (Runtime.CoopBehaviour.Instance?.PlayingCoop != true || !ModApi.ModSyncOwnership.AdapterMayRun(Guid) || __1 == null) return;
                var inserted = __1.currentItem;
                if (inserted == __state) return;
                var items = ItemSync.Instance;
                if (items == null) return;
                if (inserted != null) items.OnLocalInventory(inserted);
                if (__state != null) items.OnLocalInventory(__state);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RadRefinementsCompat] PostSwapItems: " + e.Message);
            }
        }

        private static void PreSwapSlotItem(out ShipItem __state)
        {
            __state = null;
            try
            {
                if (Runtime.CoopBehaviour.Instance?.PlayingCoop != true || !ModApi.ModSyncOwnership.AdapterMayRun(Guid) || _swapSlotProp == null) return;
                var slot = _swapSlotProp.GetValue(null, null) as GPButtonInventorySlot;
                __state = slot != null ? slot.currentItem : null;
            }
            catch { __state = null; }
        }

        private static void PostSwapSlotItem(ShipItem __state)
        {
            try
            {
                if (Runtime.CoopBehaviour.Instance?.PlayingCoop != true || !ModApi.ModSyncOwnership.AdapterMayRun(Guid) || __state == null) return;
                ItemSync.Instance?.OnLocalInventory(__state);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[RadRefinementsCompat] PostSwapSlotItem: " + e.Message);
            }
        }
    }
}
