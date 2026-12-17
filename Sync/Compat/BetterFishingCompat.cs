using System;
using System.Collections.Generic;
using System.IO;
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
        internal static bool Ready { get; private set; }

        private static readonly Version AliasModVersion = new Version(1, 7, 2);
        private static readonly System.Guid AliasAssemblyMvid = new System.Guid("1158c116-ff6f-4aeb-9ac4-af57afcecc8f");
        private const long AliasBundleSize = 23089847;
        private const string AliasDllHash = "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3";
        private const string AliasBundleHash = "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E";
        private static Assembly _verifiedAliasAssembly;
        private static string _verifiedAliasLocation;
        private static bool _aliasPackageMatches;

        internal static bool OwnsPinnedPrefabAlias(string itemsProperty, GameObject prefab)
        {
            if (prefab == null || !Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) ||
                plugin?.Instance == null || !plugin.Instance.enabled || plugin.Metadata?.Version != AliasModVersion)
                return false;
            try
            {
                var assembly = plugin.Instance.GetType().Assembly;
                if (assembly.ManifestModule.ModuleVersionId != AliasAssemblyMvid) return false;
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
                    _aliasPackageMatches = HasHash(location, 62976, AliasDllHash) &&
                        HasHash(bundle, AliasBundleSize, AliasBundleHash);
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
            Ready = false;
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

                harmony.Patch(sealCrate, prefix: new HarmonyMethod(typeof(BetterFishingCompat), nameof(PreSealCrate)));
                harmony.Patch(movementUpdate, prefix: new HarmonyMethod(typeof(BetterFishingCompat), nameof(PreFishMovement)));
                Ready = true;
                Plugin.Logger.LogInfo("[BetterFishingCompat] Ready for Better Fishing " + plugin.Metadata.Version);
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
                Actor = SessionGateway.LocalNetId(_net),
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
                SessionGateway.Send(_net, request, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            else ApplyOperation(request, null);
            return true;
        }
    }
}
