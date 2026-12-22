using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static Assembly _verifiedAliasAssembly;
        private static string _verifiedAliasLocation;
        private static bool _aliasPackageMatches;

        internal static bool OwnsPinnedPrefabAlias(string itemsProperty, GameObject prefab)
        {
            if (prefab == null || !Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) ||
                plugin?.Instance == null || !plugin.Instance.enabled ||
                plugin.Metadata?.Version != BetterFishingPrefabAliases.Version172)
                return false;
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                if (assembly.ManifestModule.ModuleVersionId != BetterFishingPrefabAliases.Module172) return false;
                var items = assembly.GetType("BetterFishing.Items");
                var owned = items?.GetField("<" + itemsProperty + ">k__BackingField",
                    BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.NonPublic);
                if (owned?.FieldType != typeof(GameObject) || !ReferenceEquals(owned.GetValue(null), prefab))
                    return false;
                var location = plugin.Location;
                // Both peers already compare their simulation DLL builds. Pin our actual tools
                // bundle too, once for this loaded package, only after an exact alternate hash.
                if (!ReferenceEquals(_verifiedAliasAssembly, assembly) || _verifiedAliasLocation != location)
                {
                    _verifiedAliasAssembly = assembly;
                    _verifiedAliasLocation = location;
                    _aliasPackageMatches = false;
                    var folder = Path.GetDirectoryName(location);
                    string bundle = Path.Combine(folder, "Assets", "tools_bundle");
                    if (!File.Exists(bundle)) bundle = Path.Combine(folder, "tools_bundle");
                    _aliasPackageMatches = HasHash(location, BetterFishingPrefabAliases.AssemblyLength172, BetterFishingPrefabAliases.AssemblySha256172) &&
                        HasHash(bundle, BetterFishingPrefabAliases.ToolsBundleLength172, BetterFishingPrefabAliases.ToolsBundleSha256172);
                }
                return _aliasPackageMatches;
            }
            catch (Exception)
            {
                // An unavailable or different package never broadens the registry check.
                return false;
            }
        }

        private static bool HasHash(string path, long length, string expected)
        {
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
                return stream.Length == length && BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "") == expected;
        }

        private static FieldInfo _sealingNails;
        private static FieldInfo _hammer;
        private static MethodInfo _findFish;
        private static PropertyInfo _fishCrateIndex;
        private static PropertyInfo _movementFish;

        internal static void Init(Harmony harmony)
        {
            _adapterReady = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin.Instance == null) return;
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                // The Dedicated veto must not depend on the unrelated crate or fish patches.
                TryInstallLureSwapPatch(harmony, assembly);
                var sealer = assembly.GetType("BetterFishing.HammerCrateSealer", throwOnError: true);
                var fishData = assembly.GetType("BetterFishing.FishData", throwOnError: true);
                var movement = assembly.GetType("BetterFishing.FishMovement", throwOnError: true);
                var sealCrate = AccessTools.DeclaredMethod(sealer, "SealCrate", new[] { typeof(ShipItemCrate) });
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

                var preSeal = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreSealCrate));
                var preMove = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreFishMovement));
                if (preSeal != null && Harmony.GetPatchInfo(sealCrate)?.Prefixes.Any(p => p.PatchMethod == preSeal) != true)
                    harmony.Patch(sealCrate, prefix: new HarmonyMethod(preSeal));
                if (preMove != null && Harmony.GetPatchInfo(movementUpdate)?.Prefixes.Any(p => p.PatchMethod == preMove) != true)
                    harmony.Patch(movementUpdate, prefix: new HarmonyMethod(preMove));
                BetterFishingShopMeshPatch.TryInstall(harmony, plugin);
                TryInstallLineTensionGuard(harmony, assembly);
                _adapterReady = true;
                Plugin.Logger.LogInfo("[BetterFishingCompat] Ready for Better Fishing " + plugin.Metadata.Version);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void TryInstallLureSwapPatch(Harmony harmony, Assembly assembly)
        {
            try
            {
                var lurePatches = assembly.GetType("BetterFishing.LurePatches");
                var swapping = lurePatches != null ? AccessTools.DeclaredMethod(lurePatches, "SwappingLures",
                    new[] { typeof(GameObject), typeof(PickupableItem) }) : null;
                if (swapping == null || swapping.ReturnType != typeof(IEnumerator) || !swapping.IsStatic || swapping.IsGenericMethod)
                {
                    Plugin.Logger.LogWarning("[BetterFishingCompat] Lure swap guard was not installed: expected BetterFishing.LurePatches.SwappingLures was not found.");
                    return;
                }
                var preSwap = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreSwappingLures));
                if (preSwap == null) return;
                if (Harmony.GetPatchInfo(swapping)?.Prefixes.Any(p => p.PatchMethod == preSwap) != true)
                    harmony.Patch(swapping, prefix: new HarmonyMethod(preSwap));
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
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
                    coop.ShowToast("Swapping lures is not supported on Dedicated servers yet. Your current lure was not changed.");
                __result = EmptyCoroutine();
                return false;
            }

            return true;
        }

        private static IEnumerator EmptyCoroutine() { yield break; }

        // HarmonyX still invokes subsequent prefixes after InstrumentPosePatches.PreFish returns false.
        // Patch Better Fishing's FishingLineTension prefix directly so remote rods never simulate
        // local bobber forces, tension audio or line snapping.
        private static void TryInstallLineTensionGuard(Harmony harmony, Assembly assembly)
        {
            try
            {
                var rodPatches = assembly.GetType("BetterFishing.FishingPatches+FishingRodFishPatches");
                var tension = rodPatches != null ? AccessTools.DeclaredMethod(rodPatches, "FishingLineTension") : null;
                if (tension == null || !tension.IsStatic || tension.ReturnType != typeof(bool))
                    return;
                var args = tension.GetParameters();
                if (args.Length < 3 || args[0].ParameterType != typeof(FishingRodFish) ||
                    args[2].ParameterType != typeof(ShipItemFishingRod))
                    return;
                var pre = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreFishingLineTension));
                if (pre == null) return;
                if (Harmony.GetPatchInfo(tension)?.Prefixes.Any(p => p.PatchMethod == pre) == true) return;
                harmony.Patch(tension, prefix: new HarmonyMethod(pre));
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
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
            if (!Ready || items?.IsSessionActive != true) return true;
            if (InteractionContext.Suppressed || __0 == null || __instance == null) return false;
            try
            {
                var hammer = (ShipItemHammer)_hammer.GetValue(__instance);
                if (hammer?.held == null || hammer.held.GetHeldItem() != hammer) return false;
                var contents = __0.GetComponent<CrateInventory>()?.containedItems;
                var nails = (ShipItem)_sealingNails.GetValue(__instance);
                if (contents == null || contents.Count == 0 || contents[0] == null || nails == null) return false;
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
