using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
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
        internal static bool Ready { get; private set; }

        private static FieldInfo _sealingNails;
        private static FieldInfo _hammer;
        private static MethodInfo _findFish;
        private static PropertyInfo _fishCrateIndex;
        private static PropertyInfo _movementFish;
        private static PropertyInfo _goPointer;
        private static Assembly _checkedToolsAssembly;
        private static string _checkedToolsLocation;
        private static bool _stockToolsPackage;

        internal static bool Owns172ToolsPrefab(GameObject prefab, int slot, string registration)
        {
            if (!Ready || prefab == null || !Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) ||
                plugin?.Instance == null || !plugin.Instance.enabled ||
                plugin.Metadata?.Version != BetterFishingPrefabAliases.Version172)
                return false;
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                if (assembly.ManifestModule.ModuleVersionId != BetterFishingPrefabAliases.Module172) return false;

                var items = assembly.GetType("BetterFishing.Items");
                var property = items?.GetProperty(registration,
                    BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public);
                if (property?.PropertyType != typeof(GameObject) || property.GetIndexParameters().Length != 0)
                    return false;

                var original = (GameObject)property.GetValue(null, null);
                return original != null && original == prefab && HasStockToolsShape(prefab, slot) &&
                    HasStockToolsPackage(assembly, plugin.Location);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); return false; }
        }

        private static bool HasStockToolsShape(GameObject prefab, int slot)
        {
            var filter = prefab.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null || !BetterFishingPrefabAliases.MatchesRootMeshShape(slot, mesh.vertexCount, mesh.subMeshCount))
                return false;
            if (!BetterFishingPrefabAliases.HasLabel(slot)) return true;

            var label = prefab.transform.Find("label");
            var labelFilter = label != null ? label.GetComponent<MeshFilter>() : null;
            var labelMesh = labelFilter != null ? labelFilter.sharedMesh : null;
            return labelMesh != null && string.Equals(labelMesh.name, "Quad", StringComparison.Ordinal) &&
                !string.Equals(mesh.name, "Quad", StringComparison.Ordinal);
        }

        private static bool HasStockToolsPackage(Assembly assembly, string pluginLocation)
        {
            // Only consulted after a full alternate hash and the live prefab reference match.
            // Avoid reading these files on startup, for normal matches, or again for each slot.
            if (ReferenceEquals(_checkedToolsAssembly, assembly) && _checkedToolsLocation == pluginLocation)
                return _stockToolsPackage;
            _checkedToolsAssembly = assembly;
            _checkedToolsLocation = pluginLocation;
            _stockToolsPackage = false;

            var directory = Path.GetDirectoryName(pluginLocation);
            if (string.IsNullOrEmpty(directory) ||
                !MatchesStockFile(pluginLocation, BetterFishingPrefabAliases.AssemblyLength172,
                    BetterFishingPrefabAliases.AssemblySha256172))
                return false;

            // Keep BetterFishing.AssetLoader's lookup order, including installed legacy layouts.
            var bundle = Path.Combine(directory, "Assets", "tools_bundle");
            if (!File.Exists(bundle)) bundle = Path.Combine(directory, "tools_bundle");
            return _stockToolsPackage = MatchesStockFile(bundle, BetterFishingPrefabAliases.ToolsBundleLength172,
                BetterFishingPrefabAliases.ToolsBundleSha256172);
        }

        private static bool MatchesStockFile(string path, int length, string expectedDigest)
        {
            if (!File.Exists(path)) return false;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length != length) return false;
                using (var hash = SHA256.Create())
                {
                    string digest = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
                    return string.Equals(digest, expectedDigest, StringComparison.Ordinal);
                }
            }
        }

        internal static void Init(Harmony harmony)
        {
            Ready = false;
            _goPointer = null;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin.Instance == null) return;
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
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
                TryInstallLureSwapPatch(harmony, assembly);
                TryInstallLineTensionGuard(harmony, assembly);
                Ready = true;
                Plugin.Logger.LogInfo("[BetterFishingCompat] Ready for Better Fishing " + plugin.Metadata.Version);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static void TryInstallLureSwapPatch(Harmony harmony, Assembly assembly)
        {
            try
            {
                var lurePatches = assembly.GetType("BetterFishing.LurePatches");
                var goType = assembly.GetType("BetterFishing.Go");
                var swapping = lurePatches != null ? AccessTools.DeclaredMethod(lurePatches, "SwappingLures",
                    new[] { typeof(GameObject), typeof(PickupableItem) }) : null;
                var pointer = goType != null ? AccessTools.DeclaredProperty(goType, "Pointer") : null;
                if (swapping == null || swapping.ReturnType != typeof(IEnumerator) || !swapping.IsStatic ||
                    pointer == null || pointer.PropertyType != typeof(GoPointer) || pointer.GetGetMethod(true)?.IsStatic != true)
                {
                    Plugin.Logger.LogWarning("[BetterFishingCompat] Optional lure swap sync was not installed: expected BetterFishing.LurePatches.SwappingLures or Go.Pointer was not found.");
                    return;
                }
                var preSwap = AccessTools.DeclaredMethod(typeof(BetterFishingCompat), nameof(PreSwappingLures));
                if (preSwap == null) return;
                _goPointer = pointer;
                if (Harmony.GetPatchInfo(swapping)?.Prefixes.Any(p => p.PatchMethod == preSwap) == true) return;
                harmony.Patch(swapping, prefix: new HarmonyMethod(preSwap));
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static bool PreSwappingLures(GameObject __0, PickupableItem __1, ref IEnumerator __result)
        {
            var items = ItemSync.Instance;
            if (!Ready || items == null || !items.IsClientSession) return true;
            if (InteractionContext.Suppressed)
            {
                __result = EmptyCoroutine();
                return false;
            }
            __result = ClientSwapLures(__0, __1);
            return false;
        }

        private static IEnumerator EmptyCoroutine() { yield break; }

        private static IEnumerator ClientSwapLures(GameObject prefab, PickupableItem heldItem)
        {
            yield return new WaitForEndOfFrame();
            if (prefab == null || heldItem == null || prefab.GetComponent<ShipItemFishingHook>() == null) yield break;
            ShipItem shipItem = null;
            try
            {
                var items = ItemSync.Instance;
                var consumed = heldItem.GetComponent<ShipItem>();
                Vector3 heldPos = heldItem.transform.position;
                Quaternion heldRot = heldItem.transform.rotation;
                Transform heldParent = heldItem.transform.parent;
                if (consumed != null)
                {
                    // Notify host to destroy the shared lure/hook before destroying our local copy.
                    items?.NotifyConsume(consumed);
                    consumed.DestroyItem();
                }
                var lure = UnityEngine.Object.Instantiate(prefab, heldPos, heldRot, heldParent);
                if (lure == null) yield break;
                lure.GetComponent<SaveablePrefab>()?.RegisterToSave();
                shipItem = lure.GetComponent<ShipItemFishingHook>();
                if (shipItem == null) yield break;
                shipItem.sold = true;
            }
            catch (Exception error)
            {
                PatchGuard.Fail(Report, error);
                yield break;
            }
            yield return new WaitForEndOfFrame();
            if (shipItem == null) yield break;
            try
            {
                var pointer = _goPointer != null ? _goPointer.GetValue(null, null) as GoPointer : null;
                if (pointer != null && pointer.GetHeldItem() == null) pointer.PickUpItem(shipItem);
                ItemSync.Instance?.NotifyClientAuthored(shipItem);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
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
                Actor = _net.MyNetId,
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
                _net.Broadcast(request, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            else ApplyOperation(request, null);
            return true;
        }
    }
}
