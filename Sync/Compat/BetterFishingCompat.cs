using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class BetterFishingCompat
    {
        internal const string Guid = "com.raddude.betterfishing";
        internal static bool Ready { get => _adapterReady && _nativeGuardsReady && !_failed && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;
        private static Harmony _pendingHarmony;
        private static Assembly _vendor;
        private static BepInEx.PluginInfo _plugin;
        private static FieldInfo[] _assetFields;
        private static Type _nailsType;
        private static bool _installed, _failed, _nativeGuardsReady;
        private static float _nextAssetProbe;

        private static FieldInfo _sealingNails;
        private static FieldInfo _hammer;
        private static MethodInfo _findFish;
        private static PropertyInfo _fishCrateIndex;
        private static PropertyInfo _movementFish;

        internal static void Init(Harmony harmony)
        {
            _adapterReady=false;_nativeGuardsReady=false;
            if(!Chainloader.PluginInfos.TryGetValue(Guid,out var plugin)||plugin.Instance==null)return;
            _plugin=plugin;_vendor=plugin.Instance.GetType().Assembly;_pendingHarmony=harmony;
            try
            {
                // No vendor detours at plugin Awake. The 1.7.2 asset coroutine has not
                // necessarily completed; patch preparation can permanently poison Lure..cctor.
                if(!BetterFishingShopMeshContract.IsReleasedBuild(plugin.Metadata.Version,_vendor.ManifestModule.ModuleVersionId,_vendor.Location))
                { _failed=true;return; }
                _assetFields=BetterFishingAssetReadiness.Bind(_vendor.GetType("BetterFishing.Items"),typeof(GameObject));
                _nailsType=_vendor.GetType("BetterFishing.ShipItemSealingNails");
                if(_assetFields==null||_nailsType==null||_nailsType.TypeInitializer!=null||!typeof(Component).IsAssignableFrom(_nailsType))_failed=true;
            }
            catch(Exception e){_failed=true;PatchGuard.Fail(Report,e);}
        }

        internal static void Tick()
        {
            if(_plugin==null||_installed||_failed||Time.realtimeSinceStartup<_nextAssetProbe)return;
            _nextAssetProbe=Time.realtimeSinceStartup+0.1f;
            TryCompleteInitialization();
        }

        internal static bool TryPrepareCoop(out string reason)
        {
            reason=null;
            if(_plugin==null||!ModApi.ModSyncOwnership.AdapterMayRun(Guid))return true;
            TryCompleteInitialization();
            if(_nativeGuardsReady&&_adapterReady)return true;
            reason=_failed?"Better Fishing's co-op adapter could not initialize safely. Check the game log and use stock Better Fishing 1.7.2.":
                "Better Fishing assets are still loading. Please wait a moment and try Co-op again.";
            return false;
        }

        private static void TryCompleteInitialization()
        {
            if(_plugin==null||_installed||_failed)return;
            try
            {
                if(!BetterFishingAssetReadiness.TryRead(_assetFields,o=>o is GameObject go&&go!=null,out var assets))return;
                // AssetLoader assigns all 8 objects, then calls Items.Initialize synchronously.
                // Its first native step creates the sealing nails component. Polling in a
                // later main-thread Update cannot interleave with that initialization.
                if(((GameObject)assets[1]).GetComponent(_nailsType)==null)return;
                foreach(int i in new[]{0,5,6,7})if(((GameObject)assets[i]).GetComponent<ShipItemCrate>()==null)return;
                for(int i=2;i<=4;i++)
                {
                    var lure=(GameObject)assets[i];var mesh=lure.GetComponent<MeshFilter>();var render=lure.GetComponent<MeshRenderer>();
                    if(lure.GetComponent<ShipItemFishingHook>()==null||mesh==null||mesh.sharedMesh==null||render==null||render.sharedMaterial==null)return;
                }
                _installed=true;InstallReadyAdapters(_pendingHarmony,_vendor,_plugin);
                if(!_nativeGuardsReady||!_adapterReady)_failed=true;
            }
            catch(Exception e){_failed=true;PatchGuard.Fail(Report,e);}
        }

        private static void InstallReadyAdapters(Harmony harmony,Assembly assembly,BepInEx.PluginInfo plugin)
        {
            try
            {
                // Assets have been proven ready without touching the risky Lure type.
                bool lureGuardReady=TryInstallLureSwapPatch(harmony,assembly);
                if(lureGuardReady)BetterFishingSwapLureClient.Init(assembly,plugin.Metadata.Version);
                var sealer = assembly.GetType("BetterFishing.HammerCrateSealer", throwOnError: true);
                var sealCrate = AccessTools.DeclaredMethod(sealer, "SealCrate", new[] { typeof(ShipItemCrate) });
                // The native guard must be installed before optional fish motion checks, so a
                // borrowed bootstrap never falls into the vendor coroutine during teardown.
                var preSeal = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreSealCrate));
                if (sealCrate == null || sealCrate.IsStatic || sealCrate.ReturnType != typeof(void) || preSeal == null)
                    throw new MissingMemberException("Better Fishing SealCrate signature");
                if (Harmony.GetPatchInfo(sealCrate)?.Prefixes.Any(p => p.PatchMethod == preSeal) != true)
                    harmony.Patch(sealCrate, prefix: new HarmonyMethod(preSeal));
                _nativeGuardsReady=lureGuardReady&&Harmony.GetPatchInfo(sealCrate)?.Prefixes.Any(p=>p.PatchMethod==preSeal)==true;
                var fishData = assembly.GetType("BetterFishing.FishData", throwOnError: true);
                var movement = assembly.GetType("BetterFishing.FishMovement", throwOnError: true);
                var movementUpdate = AccessTools.DeclaredMethod(movement, "Update", Type.EmptyTypes);
                _sealingNails = AccessTools.DeclaredField(sealer, "closestNailsInRange");
                _hammer = AccessTools.DeclaredField(sealer, "hammer");
                _findFish = AccessTools.DeclaredMethod(fishData, "TryGetByItemIndex",
                    new[] { typeof(int), fishData.MakeByRefType() });
                _fishCrateIndex = AccessTools.DeclaredProperty(fishData, "CrateIndex");
                _movementFish = AccessTools.DeclaredProperty(movement, "Fish");
                if (sealCrate == null || movementUpdate == null || _sealingNails == null ||
                    !typeof(ShipItem).IsAssignableFrom(_sealingNails.FieldType) || _hammer?.FieldType != typeof(ShipItemHammer) ||
                    _findFish?.ReturnType != typeof(bool) || !_findFish.IsStatic ||
                    _fishCrateIndex?.PropertyType != typeof(int) || _movementFish?.PropertyType != typeof(FishingRodFish))
                    throw new MissingMemberException("Better Fishing crate sealing or fish movement");


                var preMove = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreFishMovement));
                if (preMove != null && Harmony.GetPatchInfo(movementUpdate)?.Prefixes.Any(p => p.PatchMethod == preMove) != true)
                    harmony.Patch(movementUpdate, prefix: new HarmonyMethod(preMove));
                BetterFishingShopMeshPatch.TryInstall(harmony, plugin);
                bool tensionReady=TryInstallLineTensionGuard(harmony, assembly);
                BetterFishingSealCrateClient.Init(assembly, plugin.Metadata.Version);
                _adapterReady = _nativeGuardsReady && tensionReady && Harmony.GetPatchInfo(movementUpdate)?.Prefixes.Any(p=>p.PatchMethod==preMove)==true &&
                    (!SwapLureWire.NativeProjectionQualified || BetterFishingSwapLureClient.RegistrationReady) &&
                    (!SealCrateWire.NativeProjectionQualified || BetterFishingSealCrateClient.RegistrationReady);
                if(!_adapterReady)throw new InvalidOperationException("Better Fishing guards or negotiated registrations did not complete.");
                Plugin.Logger.LogInfo("[BetterFishingCompat] Ready for Better Fishing " + plugin.Metadata.Version);
            }
            catch (Exception error) { _adapterReady=false;_nativeGuardsReady=false;_failed=true;PatchGuard.Fail(Report, error); }
        }

        private static bool TryInstallLureSwapPatch(Harmony harmony, Assembly assembly)
        {
            bool outerReady=false;
            try
            {
                // Patch the vendor Harmony prefix itself, not just its iterator. It sets
                // rod health and hook visuals and may destroy the incoming hook before
                // the iterator ever executes. An exact unknown signature is never guessed.
                var outerType = assembly.GetType("BetterFishing.LurePatches+ShipItemFishingRodPatches");
                var outer = outerType == null ? null : AccessTools.DeclaredMethod(outerType, "AttachHookType",
                    new[] { typeof(PickupableItem), typeof(ShipItemFishingRod), typeof(GameObject), typeof(bool).MakeByRefType() });
                if (BetterFishingLureContract.IsOuterPrefix(outer, typeof(PickupableItem), typeof(ShipItemFishingRod), typeof(GameObject)))
                {
                    var outerGuard = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreAttachHookType));
                    if (Harmony.GetPatchInfo(outer)?.Prefixes.Any(p => p.PatchMethod == outerGuard) != true)
                        harmony.Patch(outer, prefix: new HarmonyMethod(outerGuard));
                    outerReady=outerGuard!=null&&Harmony.GetPatchInfo(outer)?.Prefixes.Any(p=>p.PatchMethod==outerGuard)==true;
                }
                else
                    Plugin.Logger.LogWarning("[BetterFishingCompat] Outer lure guard was not installed: unsupported AttachHookType signature.");

                var lurePatches = assembly.GetType("BetterFishing.LurePatches");
                var swapping = lurePatches != null ? AccessTools.DeclaredMethod(lurePatches, "SwappingLures",
                    new[] { typeof(GameObject), typeof(PickupableItem) }) : null;
                if (swapping == null || swapping.ReturnType != typeof(IEnumerator) || !swapping.IsStatic || swapping.IsGenericMethod)
                {
                    Plugin.Logger.LogWarning("[BetterFishingCompat] Lure swap guard was not installed: expected BetterFishing.LurePatches.SwappingLures was not found.");
                    return false;
                }
                var preSwap = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreSwappingLures));
                if (preSwap == null) return false;
                if (Harmony.GetPatchInfo(swapping)?.Prefixes.Any(p => p.PatchMethod == preSwap) != true)
                    harmony.Patch(swapping, prefix: new HarmonyMethod(preSwap));
                return outerReady&&Harmony.GetPatchInfo(swapping)?.Prefixes.Any(p=>p.PatchMethod==preSwap)==true;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static bool PreAttachHookType(PickupableItem __0, ShipItemFishingRod __1, ref bool __3, ref bool __result)
        {
            var coop = CoopBehaviour.Instance;
            if (coop?.HasDedicatedSceneOrTransition != true) return true; // Solo retains native behaviour.
            if (BetterFishingLureContract.AllowNativeOrFailClosed(() =>
            {
                if (!ModApi.ModSyncOwnership.AdapterMayRun(Guid) || __0 == null || __0.GetComponent<ShipItemFishingHook>() == null)
                    return true;
                if (coop.Dedicated?.HasPublishedWorldSession == true && !InteractionContext.Suppressed && !BetterFishingSwapLureClient.TryRequest(__1, __0))
                    coop.ShowToast(ModApi.ModApiRuntime.IsSwapLureNegotiated()
                        ? "The rod and lure must finish syncing. Try using the lure on the rod again."
                        : "Lure swapping was not enabled for this session. Your current lure was not changed.");
                return false;
            }, error => PatchGuard.Fail(Report, error))) return true;
            // Return false from the vendor Harmony prefix as well as bypassing its body;
            // the underlying vanilla AttachHookType must not run either.
            return BetterFishingLureContract.SuppressOuterMutation(ref __3, ref __result);
        }
        private static bool PreSwappingLures(ref IEnumerator __result)
        {
            // Consume + author are separate legacy sends. WorldServer cannot safely replace a
            // lure that way: a rejected authoring request would leave the original consumed.
            // Block before the mod starts any coroutine, including scoped join and teardown.
            var coop = CoopBehaviour.Instance;
            if (ModApi.ModSyncOwnership.AdapterMayRun(Guid) && coop?.HasDedicatedSceneOrTransition == true)
            {
                if (coop.Dedicated?.HasPublishedWorldSession == true && !InteractionContext.Suppressed)
                    coop.ShowToast(ModApi.ModApiRuntime.IsSwapLureNegotiated()
                        ? "The rod and lure must finish syncing. Try using the lure on the rod again."
                        : "Lure swapping was not enabled for this session. Your current lure was not changed.");
                __result = EmptyCoroutine();
                return false;
            }

            return true;
        }

        private static IEnumerator EmptyCoroutine() { yield break; }

        // HarmonyX still invokes subsequent prefixes after InstrumentPosePatches.PreFish returns false.
        // Patch Better Fishing's FishingLineTension prefix directly so remote rods never simulate
        // local bobber forces, tension audio or line snapping.
        private static bool TryInstallLineTensionGuard(Harmony harmony, Assembly assembly)
        {
            try
            {
                var rodPatches = assembly.GetType("BetterFishing.FishingPatches+FishingRodFishPatches");
                var tension = rodPatches != null ? AccessTools.DeclaredMethod(rodPatches, "FishingLineTension") : null;
                if (tension == null || !tension.IsStatic || tension.ReturnType != typeof(bool))
                    return false;
                var args = tension.GetParameters();
                if (args.Length < 3 || args[0].ParameterType != typeof(FishingRodFish) ||
                    args[2].ParameterType != typeof(ShipItemFishingRod))
                    return false;
                var pre = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreFishingLineTension));
                if (pre == null) return false;
                if (Harmony.GetPatchInfo(tension)?.Prefixes.Any(p => p.PatchMethod == pre) == true) return true;
                harmony.Patch(tension, prefix: new HarmonyMethod(pre));
                return Harmony.GetPatchInfo(tension)?.Prefixes.Any(p=>p.PatchMethod==pre)==true;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static bool PreFishingLineTension(FishingRodFish __0, ShipItemFishingRod __2, ref bool __result)
        {
            var items = ItemSync.Instance;
            if (!Ready || items == null || !items.IsSessionActive) return true;
            try
            {
                var rod = __2 != null ? __2 : ItemSync.ReadFishRod(__0);
                if (rod != null && items.SuppressInstrumentSimulation(rod))
                {
                    __result = false;
                    return false;
                }
                return true;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return true; }
        }

        private static bool PreSealCrate(Component __instance, ShipItemCrate __0)
        {
            var items = ItemSync.Instance;
            var coop = CoopBehaviour.Instance;
            bool veto = SealCrateWire.BlockNativeDuringTransition(SealCrateWire.NativeProjectionQualified,
                ModApi.ModSyncOwnership.AdapterMayRun(Guid), coop?.HasDedicatedSceneOrTransition == true);
            if (!veto && (!Ready || items?.IsSessionActive != true)) return true; // True Solo and existing unqualified sessions retain their prior path.
            if (veto && (!Ready || items?.IsSessionActive != true || coop.Dedicated?.HasPublishedWorldSession != true)) return false;
            if (InteractionContext.Suppressed || __0 == null || __instance == null) return false;
            try
            {
                var hammer = (ShipItemHammer)_hammer.GetValue(__instance);
                if (hammer?.held == null || hammer.held.GetHeldItem() != hammer) return false;
                var contents = __0.GetComponent<CrateInventory>()?.containedItems;
                var nails = (ShipItem)_sealingNails.GetValue(__instance);
                if (contents == null || contents.Count == 0 || contents[0] == null || nails == null) return false;
                if (SealCrateWire.UseAtomicSealing(SealCrateWire.NativeProjectionQualified, ModApi.ModApiRuntime.IsSealCrateNegotiated()))
                {
                    if (!BetterFishingSealCrateClient.TryRequest(__0, nails, hammer, contents))
                        CoopBehaviour.Instance?.ShowToast("Atomic crate sealing is not available in this session. Your items were not changed.");
                    return false;
                }
                object[] fish = { contents[0].GetPrefabIndex(), null };
                // The native method consumes immediately and creates a new crate at end of frame.
                // Send the whole conversion before either the old crate or the nails can change locally.
                if ((bool)_findFish.Invoke(null, fish) && fish[1] != null &&
                    items.RequestSealFishCrate(__0, contents, nails, (int)_fishCrateIndex.GetValue(fish[1])))
                    UISoundPlayer.instance?.PlaySmallItemDropSound();
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
            return false;
        }

        private static bool PreFishMovement(Component __instance)
        {
            var items = ItemSync.Instance;
            if (!Ready || items?.IsSessionActive != true) return true;
            try
            {
                var fish = (FishingRodFish)_movementFish.GetValue(__instance);
                var rod = fish != null ? ItemComponents.Read<ShipItemFishingRod>(fish, "rod") : null;
                return rod != null && !items.SuppressInstrumentSimulation(rod);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static void Report(Exception error)
            => Plugin.Logger.LogWarning("[BetterFishingCompat] " + error);
    }

    public sealed partial class ItemSync
    {
        internal bool RequestSealFishCrate(ShipItemCrate crate, List<ShipItem> contents,
            ShipItem nails, int sealedPrefabIndex)
        {
            if (IsPendingConversionTarget(crate) || IsOperationDestroying(crate)) return false;
            var before = CaptureOperationParticipants(crate, nails);
            if (!before.TryGetValue(crate, out var source) || !before.TryGetValue(nails, out var fasteners))
                return false;

            var consumed = new int[contents.Count + 1];
            for (int i = 0; i < contents.Count; i++)
            {
                var fish = contents[i];
                CaptureOperationParticipant(before, fish);
                if (fish == null || !before.TryGetValue(fish, out var member)) return false;
                consumed[i] = member.InstanceId;
            }
            consumed[contents.Count] = source.InstanceId;

            var directory = PrefabsDirectory.instance?.directory;
            if (directory == null || sealedPrefabIndex <= 0 || sealedPrefabIndex >= directory.Length) return false;
            var prefab = directory[sealedPrefabIndex];
            var sealedCrate = prefab != null ? prefab.GetComponent<ShipItemCrate>() : null;
            if (sealedCrate == null || prefab.GetComponent<Good>() == null) return false;
            if (++_nextRequest == 0) ++_nextRequest;
            var request = new ItemOperationRequestMsg
            {
                Actor = SessionGateway.LocalNetId(),
                OperationId = _nextRequest,
                WorldEffects = ItemOperationBody.SealCrate,
                SealNailsId = fasteners.InstanceId,
                SealNailsPrefab = fasteners.PrefabIndex,
                SealNailsDelta = -1f,
                Created = new[]
                {
                    new CreatedItemState
                    {
                        LocalId = source.InstanceId,
                        State = new ItemStateMsg
                        {
                            PrefabIndex = sealedPrefabIndex, InstanceId = source.InstanceId, Sold = true,
                            Frame = source.Frame, BoatIndex = source.BoatIndex, Pos = source.Pos, Rot = source.Rot,
                            Amount = sealedCrate.amount, Health = sealedCrate.health,
                        },
                    },
                },
                Consumed = consumed,
            };
            if (IsClientSession)
            {
                _localOperations.Add(request.OperationId, new LocalOperation
                {
                    // Track the source until the authoritative result. Nothing was changed locally.
                    DeferredTarget = source.InstanceId,
                    Created = new Dictionary<int, ShipItem>(),
                });
                SessionGateway.Send(request, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            else ApplyOperation(request, null);
            return true;
        }
    }
}
