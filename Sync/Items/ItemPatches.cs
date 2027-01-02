using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class ItemPatches
    {
        internal static bool CargoAgeDayPatchInstalled { get; private set; }
        private static bool _authoritativeCarrierBaseReady;
        private static bool _warehouseDestroyObserverReady, _nativeWarehouseSaleBound;
        private static bool _nativeItemRangeEvictionBound;
        private static Action<ShipItem> _economyRangeCleanup;
        [ThreadStatic] private static ShipItem _nativeRangeEvictionItem;
        private const string NativeRangeEvictionMessage = " is out of range and not on boat, destroying!";
        internal static bool AuthoritativeCargoCarrierReady => _authoritativeCarrierBaseReady &&
            (!EconomyOverhaulCompat.Present || EconomyOverhaulCompat.ManagedCarrierTradeGuardReady);
        private static FieldInfo _fHeldItem;
        private static FieldInfo _fOarIsRowing;
        private static FieldInfo _fPointedAtButton;
        private static FieldInfo _fLookExtraText;
        private static FieldInfo _fCrateButtonItem;

        internal static bool NativeLampHooksInstalled { get; private set; }

        public static void Apply(Harmony harmony)
        {
            var hooks = new SailwindCoop.Runtime.PatchHookCatalog();
            bool pickupFence = TryPatch(harmony, hooks, typeof(GoPointer), "PickUpItem", new[] { typeof(PickupableItem) }, prefixName: nameof(PrePickup), postfixName: nameof(PostPickup));
            bool dropFence = TryPatch(harmony, hooks, typeof(GoPointer), "DropItem", Type.EmptyTypes, prefixName: nameof(PreDrop), postfixName: nameof(PostDrop));
            TryPatch(harmony, hooks, typeof(ItemRigidbody), "Start", Type.EmptyTypes, postfixName: nameof(PostItemRigidbodyStart));
            TryPatch(harmony, hooks, typeof(ItemRigidbody), "EnterInventorySlot", new[] { typeof(Transform) }, prefixName: nameof(PreEnterInventorySlot));
            if (!TryPatch(harmony, hooks, typeof(ItemRigidbody), "FixedUpdate", Type.EmptyTypes,
                prefixName: nameof(PreItemRigidbodyFixedUpdate), postfixName: nameof(PostItemRigidbodyFixedUpdate),
                transpilerName: nameof(BindNativeItemRangeEviction)))
                _nativeItemRangeEvictionBound = false;
            InstallNativeDeckRange(harmony);
            TryPatch(harmony, hooks, typeof(ShipItemBottle), "OnItemClick", new[] { typeof(PickupableItem) },
                prefixName: nameof(PreBottleItemClick), postfixName: nameof(PostBottleItemClick));
            TryPatch(harmony, hooks, typeof(ShipItemOar), "OnAltHeld", Type.EmptyTypes,
                prefixName: nameof(PreOarAltHeld), postfixName: nameof(PostOarAltHeld));
            // Eating food is not an OnAltHeld replay (OnAltHeld only sets a flag; EatFood does the consume
            // + DestroyItem and touches the eater's personal PlayerNeeds). Forward the actual consume so
            // the host destroys its copy without running its own PlayerNeeds.
            TryPatch(harmony, hooks, typeof(ShipItemFood), "EatFood", Type.EmptyTypes, prefixName: nameof(PreEatFood));
            // Hammer nailing targets the item the LOCAL pointer aims at; the held-action replay can't
            // reproduce that aim, so we sync the result (target.nailed) from the two sites that change it:
            // NailItem (nail completes after the 2s hold) and OnAltActivate (instant un-nail).
            bool nailFence = TryPatch(harmony, hooks, typeof(ShipItemHammer), "NailItem", new[] { typeof(ShipItem) }, prefixName: nameof(PreNailItem), postfixName: nameof(PostNailItem));
            bool unNailFence = TryPatch(harmony, hooks, typeof(ShipItemHammer), "OnAltActivate", Type.EmptyTypes, prefixName: nameof(PreHammerAltActivate), postfixName: nameof(PostHammerAltActivate));
            // A caught fish is created on the client by FishingRodFish.CollectFish (returns the new item);
            // forward it so the host authors the authoritative copy (client item replication is host-only).
            TryPatch(harmony, hooks, typeof(FishingRodFish), "CollectFish", Type.EmptyTypes, postfixName: nameof(PostCollectFish));
            // Крючок удочки: наличие = rod.health; ставится/теряется только на машине держащего
            // (OnItemClick attach / DetachHook при сходе рыбы) — форвардим результат, как nail.
            TryPatch(harmony, hooks, typeof(ShipItemFishingRod), "DetachHook", Type.EmptyTypes, prefixName: nameof(PreRodItemClick), postfixName: nameof(PostDetachHook));
            TryPatch(harmony, hooks, typeof(ShipItemFishingRod), "OnItemClick", new[] { typeof(PickupableItem) },
                prefixName: nameof(PreRodItemClick), postfixName: nameof(PostRodItemClick));
            bool lampFence = TryPatch(harmony, hooks, typeof(ShipItemLampHook), "OnItemClick", new[] { typeof(PickupableItem) },
                prefixName: nameof(PreLampHookItemClick), postfixName: nameof(PostLampHookItemClick));
            TryPatch(harmony, hooks, typeof(ShipItemLampHook), "OnPickup", Type.EmptyTypes,
                prefixName: nameof(PreLegacyLampHookMove), postfixName: nameof(PostLegacyLampHookMove));
            TryPatch(harmony, hooks, typeof(ShipItemLampHook), "OnEnterInventory", Type.EmptyTypes,
                prefixName: nameof(PreLegacyLampHookMove), postfixName: nameof(PostLegacyLampHookMove));
            NativeLampHooksInstalled = pickupFence && dropFence && lampFence && nailFence && unNailFence;
            InstallNativeWallInputs(harmony, hooks);
            // Install the consumer first. Only mark rows if the corresponding native restore is bound.
            if (TryPatch(harmony, hooks, typeof(BoatLocalItems), "SpawnCachedItems", Type.EmptyTypes,
                transpilerName: nameof(BindLegacyBoatUnpack)))
                TryPatch(harmony, hooks, typeof(BoatLocalItems), "CacheCurrentItems", new[] { typeof(int) },
                    transpilerName: nameof(BindLegacyBoatPack));
            // Crates: mirror inventory membership (Insert/Withdraw) and relay unseal (item creation) to host.
            TryPatch(harmony, hooks, typeof(CrateInventory), "InsertItem", new[] { typeof(ShipItem) }, postfixName: nameof(PostCrateInsert));
            TryPatch(harmony, hooks, typeof(CrateInventory), "WithdrawItem", new[] { typeof(ShipItem) }, postfixName: nameof(PostCrateWithdraw));
            TryPatch(harmony, hooks, typeof(ShipItemCrate), "UnsealCrate", Type.EmptyTypes, prefixName: nameof(PreUnseal));
            bool destroyFence = TryPatch(harmony, hooks, typeof(ShipItem), "DestroyItem", Type.EmptyTypes,
                prefixName: nameof(PreDestroy), postfixName: nameof(PostWarehouseDestroy));
            _warehouseDestroyObserverReady = destroyFence;
            TryPatch(harmony, hooks, typeof(CrateInventoryUI), "ShowInventory", new[] { typeof(CrateInventory) }, prefixName: nameof(PreShowInventory));
            TryPatch(harmony, hooks, typeof(CrateInventoryUI), "RefreshButtons", Type.EmptyTypes,
                prefixName: nameof(PreRefreshCrateButtons), postfixName: nameof(PostRefreshCrateButtons));
            // Confirm native placement before charging the native local fee. If
            // this game build's entry shape is not recognised, preserve the
            // established membership hooks without inventing a fee.
            if (!PaidCartNativeHooks.Install(harmony, hooks, withdraw: false))
                TryPatch(harmony, hooks, typeof(CargoCarrier), "InsertItem", new[] { typeof(ShipItem) }, prefixName: nameof(PreCargoInsert), postfixName: nameof(PostCargoInsert));
            if (!PaidCartNativeHooks.Install(harmony, hooks, withdraw: true))
                TryPatch(harmony, hooks, typeof(CargoCarrier), "WithdrawItem", new[] { typeof(GoPointer), typeof(int) }, prefixName: nameof(PreCargoWithdraw), postfixName: nameof(PostCargoWithdraw));
            InstallAuthoritativeCarrier(harmony);
            CargoAgeDayPatchInstalled = TryPatch(harmony, hooks, typeof(CargoCarrier), "RegisterDayPassed",
                Type.EmptyTypes, prefixName: nameof(PreCargoStorageDay));
            TryPatch(harmony, hooks, typeof(GPButtonInventorySlot), "InsertItem", new[] { typeof(ShipItem) }, postfixName: nameof(PostInventoryInsert));
            TryPatch(harmony, hooks, typeof(GPButtonInventorySlot), "WithdrawItem", Type.EmptyTypes, prefixName: nameof(PreInventoryWithdraw), postfixName: nameof(PostInventoryWithdraw));
            TryPatch(harmony, hooks, typeof(IslandMarket), "SpawnGood", new[] { typeof(GameObject) },
                prefixName: nameof(PreMarketSpawnGood), postfixName: nameof(PostMarketSpawnGood));
            NativeCargoBuy.Install(harmony);
            TryPatch(harmony, hooks, typeof(IslandMarketWarehouseArea), "IsGoodValid", new[] { typeof(Good) }, postfixName: nameof(CheckWarehouseOwner));
            TryPatch(harmony, hooks, typeof(IslandMarketWarehouseArea), "OnTriggerEnter", new[] { typeof(Collider) }, postfixName: nameof(TrackWarehouseEnter));
            TryPatch(harmony, hooks, typeof(IslandMarketWarehouseArea), "OnTriggerExit", new[] { typeof(Collider) }, postfixName: nameof(TrackWarehouseExit));
            TryPatch(harmony, hooks, typeof(IslandMarketWarehouseArea), "SellGood", new[] { typeof(int) },
                prefixName: nameof(PreWarehouseSellGood), transpilerName: nameof(BindNativeWarehouseSale));
            TryPatch(harmony, hooks, typeof(LookUI), "ShowLookText", new[] { typeof(GoPointerButton) }, postfixName: nameof(PostShowLookText));
            TryPatch(harmony, hooks, typeof(LookUI), "ShowHoldText", new[] { typeof(PickupableItem) }, postfixName: nameof(PostShowHoldText));

            TryPatch(harmony, hooks, typeof(ShipItemBottle), "Drink", Type.EmptyTypes, prefixName: nameof(PreBottleDrink), postfixName: nameof(PostBottleDrink));
            TryPatch(harmony, hooks, typeof(ShipItemFoldable), "OnAltActivate", Type.EmptyTypes,
                prefixName: nameof(PreFoldableAltActivate), postfixName: nameof(PostFoldableAltActivate));
            TryPatch(harmony, hooks, typeof(ShipItemBroom), "OnAltActivate", Type.EmptyTypes,
                postfixName: nameof(PostBroomAltActivate));
            // Every supported action has an explicit result hook. Empty pointer overloads
            // and pending personal/world effects must not become generic host replay.
            InstallNativeScopedCargoFreeze(harmony);
            SailwindCoop.Runtime.PatchHealth.Report("Items", hooks);
            Plugin.Logger.LogInfo("[ItemPatches] " + hooks.Detail);
        }

        private static bool TryPatch(Harmony harmony, SailwindCoop.Runtime.PatchHookCatalog hooks,
            Type type, string method, Type[] args, string prefixName = null, string postfixName = null,
            string transpilerName = null)
        {
            bool ok = hooks.Install(type, method, args, target => {
                HarmonyMethod prefix = prefixName == null ? null : Callback(prefixName);
                if (prefixName == nameof(PreOarAltHeld))
                {
                    prefix.priority = Priority.First;
                    prefix.before = new[] { RadRefinementsCompat.Guid };
                }
                HarmonyMethod postfix = postfixName == null ? null : Callback(postfixName);
                if (postfixName == nameof(PostWarehouseDestroy)) postfix.priority = Priority.First;
                HarmonyMethod transpiler = transpilerName == null ? null : Callback(transpilerName);
                // EO requires exactly one original DestroyItem site. Let it replace that site
                // first, including when Harmony rebuilds FixedUpdate after a late plugin load.
                if (transpilerName == nameof(BindNativeItemRangeEviction))
                    transpiler.after = new[] { EconomyOverhaulCompat.Guid };
                harmony.Patch(target, prefix: prefix, postfix: postfix, transpiler: transpiler);
            });
            if (!ok) WarnPatch("[ItemPatches] role=initializing required hook " +
                SailwindCoop.Runtime.PatchHookCatalog.Signature(type.Name, method, args) +
                " missing/failed; " + hooks.Detail);
            return ok;
        }

        private static IEnumerable<CodeInstruction> BindLegacyBoatPack(IEnumerable<CodeInstruction> instructions)
            => LegacyBoatCargoHooks.BindPack(instructions);
        private static IEnumerable<CodeInstruction> BindLegacyBoatUnpack(IEnumerable<CodeInstruction> instructions)
            => LegacyBoatCargoHooks.BindUnpack(instructions);

        private static HarmonyMethod Callback(string name)
        {
            var method = typeof(ItemPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(typeof(ItemPatches).Name, name);
            return new HarmonyMethod(method);
        }

        private static void WarnPatch(string message)
        {
            try { Plugin.Logger?.LogWarning(message); } catch { }
        }

        private static void CheckWarehouseOwner(Good __0, ref bool __result)
        {
            try { if (__result) __result = ItemOwnership.Allowed(__0); }
            catch (Exception e) { __result = false; WarnPatch("[Ownership] " + e.Message); }
        }

        private static void TrackWarehouseEnter(IslandMarketWarehouseArea __instance, Collider __0)
        {
            try { ItemOwnership.Track(__instance, __0, true); }
            catch (Exception e) { WarnPatch("[Ownership] " + e.Message); }
        }

        private static void TrackWarehouseExit(IslandMarketWarehouseArea __instance, Collider __0)
        {
            try { ItemOwnership.Track(__instance, __0, false); }
            catch (Exception e) { WarnPatch("[Ownership] " + e.Message); }
        }

        private static void PostShowLookText(LookUI __instance, GoPointerButton __0)
        {
            try
            {
                Component target = __0;
                if (__0 is CrateInventoryButton crateBtn)
                {
                    if (_fCrateButtonItem == null)
                        _fCrateButtonItem = typeof(CrateInventoryButton).GetField("currentItem", BindingFlags.Instance | BindingFlags.NonPublic);
                    target = _fCrateButtonItem?.GetValue(crateBtn) as ShipItem;
                }
                AppendCargoLookText(__instance, target);
            }
            catch (Exception e) { WarnPatch("[Ownership] LookUI.ShowLookText: " + e.Message); }
        }

        private static void PostShowHoldText(LookUI __instance, PickupableItem __0)
        {
            try { AppendCargoLookText(__instance, __0); }
            catch (Exception e) { WarnPatch("[Ownership] LookUI.ShowHoldText: " + e.Message); }
        }

        private static void AppendCargoLookText(LookUI ui, Component target)
        {
            if (ui == null || target == null) return;
            string label = ItemOwnership.FormatOwnerLabel(target);
            Mission mission = null;
            var salt = target as ShipItemSalt;
            if (salt != null) MissionSync.Instance?.TryGetSaltMission(salt, out mission);
            if (string.IsNullOrEmpty(label) && mission == null) return;
            if (_fLookExtraText == null)
                _fLookExtraText = typeof(LookUI).GetField("extraText", BindingFlags.Instance | BindingFlags.NonPublic);
            var extra = _fLookExtraText?.GetValue(ui) as TextMesh;
            if (extra == null) return;
            string current = extra.text;
            if (mission != null)
                current = MissionCargoLookText.Salt(current, salt.name, mission.destinationPort.GetPortName(), mission.GetDueText());
            if (!string.IsNullOrEmpty(label))
                current = string.IsNullOrEmpty(current) ? label : current + "\n" + label;
            extra.text = current;
        }

        private static bool PrePickup(GoPointer __instance, PickupableItem item)
        {
            try
            {
                var items = ItemSync.Instance;
                if (item is ShipItem shipItem &&
                    (items?.TakeNativeLampLocalPickup(__instance, shipItem) == true ||
                     items?.HeldByRemotePlayer(shipItem) == true ||
                     items?.DeckAuthorityHeld(shipItem) == true ||
                     items?.IsPendingChopOutput(shipItem) == true ||
                     items?.IsPendingConversionTarget(shipItem) == true))
                    return false;
                MooringPatches.ForgetPickup(item as PickupableBoatMooringRope);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PrePickup: " + e); }
            return true;
        }
        private static void PostPickup(GoPointer __instance, PickupableItem item, bool __runOriginal)
        {
            if (!__runOriginal) return;
            try { ItemSync.Instance?.NotifyPickup(__instance, item); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostPickup: " + e.Message); }
        }

        private sealed class DropState
        {
            public PickupableItem Item;
            public bool SurfacePlaced;
        }

        private static void PreDrop(GoPointer __instance, ref DropState __state)
        {
            try
            {
                if (_fHeldItem == null)
                    _fHeldItem = typeof(GoPointer).GetField("heldItem", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fPointedAtButton == null)
                    _fPointedAtButton = typeof(GoPointer).GetField("pointedAtButton", BindingFlags.NonPublic | BindingFlags.Instance);

                var item = _fHeldItem != null ? _fHeldItem.GetValue(__instance) as PickupableItem : null;
                var pointedAt = _fPointedAtButton != null ? _fPointedAtButton.GetValue(__instance) as GoPointerButton : null;
                MooringPatches.MarkDrop(item as PickupableBoatMooringRope);
                ItemOperationCapture.MarkDrop(item as ShipItem);
                __state = new DropState
                {
                    Item = item,
                    SurfacePlaced = !ForcedHandDrop.InProgress && IsSurfacePlacement(pointedAt, item),
                };
            }
            catch { __state = new DropState(); }
        }

        private static FieldInfo _fCurrentThrowPower;

        private static void PostDrop(GoPointer __instance, DropState __state)
        {
            try { ItemSync.Instance?.NotifyDrop(__instance, __state != null ? __state.Item : null, ComputeThrowVelocity(__instance), __state != null && __state.SurfacePlaced); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostDrop: " + e.Message); }
        }

        private static bool IsSurfacePlacement(GoPointerButton target, PickupableItem held)
        {
            try
            {
                if (target == null || held == null || !target.allowPlacingItems) return false;
                if (target is GPButtonInventorySlot) return false;
                if (target is CrateInventoryButton) return false;
                if (target is ShipItemLampHook) return false;
                return held is ShipItem;
            }
            catch { return false; }
        }

        // Vanilla throws via ThrowItemAfterDelay, started right after DropItem(): one WaitForFixedUpdate
        // later it AddForce(forward * throwForce * f * mass) with ForceMode.Force. Δv = force/mass * dt,
        // so mass cancels: Δv = forward * throwForce * f * fixedDeltaTime, where f = min(power - delay, 1)
        // and the coroutine only runs when power > throwDelay. We replicate that velocity at drop time
        // because the deferred impulse never lands on our kinematic puppet. currentThrowPower is still set
        // here (the game zeroes it after the StartCoroutine call). Returns zero for a plain (non-T) drop.
        private static Vector3 ComputeThrowVelocity(GoPointer pointer)
        {
            try
            {
                if (pointer == null) return Vector3.zero;
                if (_fCurrentThrowPower == null)
                    _fCurrentThrowPower = typeof(GoPointer).GetField("currentThrowPower", BindingFlags.NonPublic | BindingFlags.Instance);
                float power = _fCurrentThrowPower != null ? (float)_fCurrentThrowPower.GetValue(pointer) : 0f;
                if (power <= pointer.throwDelay) return Vector3.zero;
                float f = Mathf.Min(power - pointer.throwDelay, 1f);
                return pointer.transform.forward * pointer.throwForce * f * Time.fixedDeltaTime;
            }
            catch { return Vector3.zero; }
        }

        private static void PostItemRigidbodyStart(ItemRigidbody __instance)
        {
            try { ItemSync.OnItemRigidbodyStart(__instance); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostItemRigidbodyStart: " + e.Message); }
        }

        private static void PreEnterInventorySlot(ItemRigidbody __instance)
        {
            try
            {
                if (InteractionContext.Suppressed || ItemSync.ApplyingCargo || __instance == null ||
                    !GameState.playing || GameState.currentlyLoading || !SessionGateway.IsBubbleLeader())
                    return;
                var item = __instance.GetShipItem();
                if (item != null) ItemSync.Instance?.WakeSupportedItems(item);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreEnterInventorySlot: " + e.Message); }
        }

        private struct CargoStepState
        {
            internal Rigidbody Body;
            internal float? SavedDynamicTimer;
            internal bool HadDeferredRelease;
        }

        private static void PreItemRigidbodyFixedUpdate(ItemRigidbody __instance, ref float ___dynamicColTimer,
            out CargoStepState __state)
        {
            __state = default;
            try
            {
                var body = __instance.GetBody();
                if (body == null) return;
                bool sleeping = ScopedCargoFreeze.CargoSleeping(__instance.GetShipItem());
                if (sleeping) ItemSync.FreezeSleepingCargo(__instance, body);
                if (!body.isKinematic) return;
                __state.Body = body;
                bool deferredRelease = !sleeping && ItemSync.HasDeferredMeshRelease(body);
                __state.HadDeferredRelease = deferredRelease;
                // The deferred network drop still needs its first dynamic step. Ignore the
                // mesh idle shortcut for this step and leave the other vanilla checks in place.
                if (deferredRelease && ___dynamicColTimer <= 0f)
                {
                    __state.SavedDynamicTimer = ___dynamicColTimer;
                    ___dynamicColTimer = Time.fixedDeltaTime;
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] Freezing sleeping cargo: " + e.Message); }
        }

        private static void PostItemRigidbodyFixedUpdate(ItemRigidbody __instance, CargoStepState __state, ref float ___dynamicColTimer)
        {
            try
            {
                // Vanilla ItemRigidbody.FixedUpdate only checks GameState.inBed/sleeping and can flip deck cargo
                // back to dynamic on the same step for an AFK bubble leader not in bed. Re-freeze it immediately.
                if (SleepPhysics.FreezeCargoActive && !GameState.sleeping)
                {
                    var liveBody = __state.Body != null ? __state.Body : __instance.GetBody();
                    if (liveBody != null && !liveBody.isKinematic)
                        ItemSync.FreezeSleepingCargo(__instance, liveBody);
                }
                if (__state.Body == null) return;
                ItemSync.RestoreCargoCollisionMode(__state.Body);
                if (SupportWakePolicy.ShouldKeepDeferredDynamicTimer(__state.HadDeferredRelease, __state.Body.isKinematic))
                {
                    ___dynamicColTimer = Mathf.Max(___dynamicColTimer, SupportWakePolicy.DeferredReleaseDynamicTimerMin);
                    ItemSync.OnDeferredMeshReleaseAwake(__instance, __state.Body);
                }
                else if (__state.SavedDynamicTimer.HasValue)
                {
                    ___dynamicColTimer = __state.SavedDynamicTimer.Value;
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] Restoring cargo collision mode: " + e.Message); }
        }

        private struct BottleClickState
        {
            public bool HasTarget;
            public float TargetAmount;
            public float TargetHealth;
            public bool HasHeld;
            public float HeldAmount;
            public float HeldHealth;
        }

        private static bool PreBottleItemClick(ShipItemBottle __instance, PickupableItem __0, out BottleClickState __state)
        {
            __state = new BottleClickState();
            try
            {
                if (KemySinkCompat.OwnsBottleClick(__instance, __0)) return true;
                if (__instance != null)
                {
                    __state.HasTarget = true;
                    __state.TargetAmount = __instance.amount;
                    __state.TargetHealth = __instance.health;
                }

                var heldBottle = BottleOf(__0);
                if (heldBottle != null)
                {
                    // Vanilla plays the pour sound even when zero liquid can move. On a client this looked
                    // like infinite refills from a barrel with a full mug. Skip the no-op transfer entirely.
                    if (__instance != null && heldBottle.GetRemainingCapacity() <= 0.0001f &&
                        heldBottle.GetCapacity() <= __instance.GetCapacity())
                        return false;
                    __state.HasHeld = true;
                    __state.HeldAmount = heldBottle.amount;
                    __state.HeldHealth = heldBottle.health;
                }
            }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] PreBottleItemClick: " + e.Message);
            }
            return true;
        }

        private static void PostBottleItemClick(ShipItemBottle __instance, PickupableItem __0, BottleClickState __state)
        {
            try
            {
                var sync = ItemSync.Instance;
                if (sync == null) return;

                const float eps = 0.0001f;
                var heldBottle = BottleOf(__0);
                bool targetChanged = __state.HasTarget && __instance != null &&
                    (Mathf.Abs(__instance.amount - __state.TargetAmount) > eps ||
                     Mathf.Abs(__instance.health - __state.TargetHealth) > eps);
                bool heldChanged = __state.HasHeld && heldBottle != null &&
                    (Mathf.Abs(heldBottle.amount - __state.HeldAmount) > eps ||
                     Mathf.Abs(heldBottle.health - __state.HeldHealth) > eps);

                if (targetChanged) sync.NotifyItemStateChanged(__instance, "bottle-click-target");
                if (heldChanged && !ReferenceEquals(heldBottle, __instance)) sync.NotifyItemStateChanged(heldBottle, "bottle-click-held");

                if (targetChanged || heldChanged)
                {
                    Plugin.Logger.LogInfo("[ItemPatches] BottleClick sync target=" +
                        (targetChanged ? __instance.name : "-") + " held=" +
                        (heldChanged && heldBottle != null ? heldBottle.name : "-"));
                }
            }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] PostBottleItemClick: " + e.Message);
            }
        }

        private static bool PreOarAltHeld(ShipItemOar __instance)
        {
            if (!SessionGateway.IsDedicatedActive || InteractionContext.Suppressed ||
                __instance == null || __instance.held == null)
                return true;

            // The native oar pushes GameState.currentBoat.parent's Rigidbody,
            // not the item's previous attachment or who owns the oar.
            if (DedicatedBoatAccess.CanUseBoat(GameState.currentBoat)) return true;
            ItemSync.Instance?.ClearOarStroke();
            return false;
        }

        [HarmonyPriority(Priority.Last)]
        private static void PostOarAltHeld(ShipItemOar __instance)
        {
            try
            {
                if (!OarIsRowing(__instance)) return;
                ItemSync.Instance?.CaptureOarStroke(__instance);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PostOarAltHeld: " + e.Message); }
        }

        private static bool OarIsRowing(ShipItemOar oar)
        {
            try
            {
                if (oar == null) return false;
                if (_fOarIsRowing == null)
                    _fOarIsRowing = typeof(ShipItemOar).GetField("isRowing", BindingFlags.NonPublic | BindingFlags.Instance);
                return _fOarIsRowing != null && (bool)_fOarIsRowing.GetValue(oar);
            }
            catch { return false; }
        }

        // Legacy fallback only. Harmony can still invoke this void prefix after
        // the authoritative prefix suppressed vanilla, including when it refused.
        // Never send the destructive legacy request for a durable food route.
        private static void PreEatFood(ShipItemFood __instance, bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || __instance == null || NativeConsumptionPatches.OwnsNativeFood(__instance)) return;
                if (PlayerNeeds.instance != null && PlayerNeeds.instance.eatCooldown > 0f) return; // won't eat this call
                ItemSync.Instance?.NotifyConsume(__instance);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreEatFood: " + e.Message); }
        }

        // NailItem(item) is where a nail completes (item.nailed set true unless it bailed). Forward the
        // target's resulting nailed flag.
        private sealed class NailBefore { internal ShipItem Target; internal bool Nailed; }
        private static bool PreNailItem(ShipItem __0, out NailBefore __state)
        {
            __state = null;
            try
            {
                if (ItemSync.Instance?.ProtectNativeFitting(__0) == true) return false;
            }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] PreNailItem guard: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
            NailBefore state = null;
            SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__0 != null) state = new NailBefore { Target = __0, Nailed = __0.nailed };
            }, e => WarnPatch("[ItemPatches] PreNailItem: " + e));
            __state = state;
            return true;
        }

        private static void PreLegacyLampHookMove(ShipItemLampHook __instance, out ShipItem __state)
        {
            __state = null;
            try { if (!InteractionContext.Suppressed) __state = ItemSync.Instance?.LegacyHookOccupant(__instance); }
            catch (Exception e) { WarnPatch("[ItemPatches] PreLegacyLampHookMove: " + e.Message); }
        }

        private static void PostLegacyLampHookMove(ShipItem __state)
        {
            try { if (__state != null) ItemSync.Instance?.PublishReleasedLegacyHookOccupant(__state); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostLegacyLampHookMove: " + e.Message); }
        }

        private struct DestroyBefore
        {
            public List<ShipItem> StoveFuel;
            public bool LocalCachePack;
            public bool HasEvictionPosition;
            public Vector3 EvictionRealPos;
        }

        private static bool PreDestroy(ShipItem __instance, out DestroyBefore __state)
        {
            __state = default(DestroyBefore);
            try
            {
                var sync = ItemSync.Instance;
                // ShipItem.DestroyItem() calls ExitBoat(), which overwrites parentObject == -2 with -1
                // and reparents unparented WorldShore items to FloatingOriginManager.instance.transform.
                // Capture both the BoatLocalItems cache-pack marker (-2 / -3 in blackout) and any
                // pre-ExitBoat origin-shifted eviction pose before vanilla mutates them.
                bool warehouseSale = _warehouseSale != null && ReferenceEquals(__instance, _warehouseSale.Item);
                bool sinkingPackWindow = (GameState.recovering || Debugger.debugRecoveryFlag) && GameState.eyesFullyClosed;
                bool localCachePack = !warehouseSale && ItemDisappearancePolicy.IsNativeCacheParent(
                    PatchParentObject(__instance), sinkingPackWindow);
                __state.LocalCachePack = localCachePack;
                if (localCachePack) return true;
                if (ReferenceEquals(__instance, _nativeRangeEvictionItem) && sync != null &&
                    sync.TryCapturePreDestroyEvictionPos(__instance, out Vector3 evictionRealPos))
                {
                    __state.HasEvictionPosition = true;
                    __state.EvictionRealPos = evictionRealPos;
                }
                if (!InteractionContext.Suppressed && !ReferenceEquals(__instance, _nativeRangeEvictionItem) &&
                    GameState.playing && !GameState.currentlyLoading && SessionGateway.IsBubbleLeader())
                    sync?.WakeSupportedItems(__instance);
                if (__instance is ShipItemStove stove && !ReferenceEquals(__instance, _nativeRangeEvictionItem) &&
                    (_nativeItemRangeEvictionBound || InteractionContext.HasInput || _warehouseSale != null))
                    __state.StoveFuel = sync?.CaptureStoveFuelDestruction(stove);
                if (__instance is ShipItemLampHook hook) sync?.ReleaseLegacyHookOccupant(hook);
                return true;
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreDestroy: " + e.Message); return true; }
        }
        private static bool PreHammerAltActivate(ShipItemHammer __instance, out NailBefore __state)
        {
            NailBefore state = null;
            SailwindCoop.Runtime.PatchGuard.Run(() => {
                var target = __instance != null && __instance.held != null ? __instance.held.GetPointedAtItem() : null;
                if (target != null) state = new NailBefore { Target = target, Nailed = target.nailed };
            }, e => WarnPatch("[ItemPatches] PreHammerAltActivate: " + e));
            __state = state;
            try { return state == null || ItemSync.Instance?.ProtectNativeFitting(state.Target) != true; }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] PreHammerAltActivate guard: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }
        private static void PostNailItem(NailBefore __state)
        {
            try { if (__state?.Target != null && __state.Target.nailed != __state.Nailed) ItemSync.Instance?.OnLocalNail(__state.Target); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostNailItem: " + e.Message); }
        }

        // OnAltActivate toggles an already-nailed target off (instant un-nail). Forward the pointed-at
        // Use the captured target; a no-op or a changed pointer must not invent another action.
        private static void PostHammerAltActivate(NailBefore __state) => PostNailItem(__state);

        // Рыба сорвалась (ReleaseFish) или шанс при CollectFish: держащий потерял крючок — форвардим.
        [HarmonyPriority(Priority.Last)]
        private static void PostDetachHook(ShipItemFishingRod __instance, HealthBefore __state)
        {
            try { if (__state.Captured && __instance != null && !__state.Value.Equals(__instance.health)) ItemSync.Instance?.OnLocalRodHook(__instance, attached: false, consumedHook: null); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostDetachHook: " + e.Message); }
        }

        // Attach крючка: ваниль в OnItemClick ставит health=1 и уничтожает крючок-предмет. Ловим
        // переход health 0→>0 (prefix запоминает старое значение) и форвардим + Consume за крючок.
        // Priority.First / Priority.Last гарантируют захват до префиксов модов (например BetterFishing.AttachHookType).
        private struct HealthBefore { internal bool Captured; internal float Value; }

        [HarmonyPriority(Priority.First)]
        private static void PreRodItemClick(ShipItemFishingRod __instance, out HealthBefore __state)
        {
            __state = default(HealthBefore);
            try { if (__instance != null) __state = new HealthBefore { Captured = true, Value = __instance.health }; }
            catch (Exception e) { WarnPatch("[ItemPatches] PreRodItemClick: " + e); }
        }

        [HarmonyPriority(Priority.Last)]
        private static void PostRodItemClick(ShipItemFishingRod __instance, PickupableItem __0, HealthBefore __state)
        {
            try
            {
                if (!__state.Captured || __instance == null || __state.Value > 0f || __instance.health <= 0f) return;
                var hook = __0 != null ? __0.GetComponent<ShipItem>() : null;
                ItemSync.Instance?.OnLocalRodHook(__instance, attached: true, consumedHook: hook);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PostRodItemClick: " + e.Message); }
        }

        private static bool PreLampHookItemClick(ShipItemLampHook __instance, PickupableItem __0, ref bool __result)
        {
            try
            {
                if (ItemSync.Instance?.TakeNativeLampLocalClick(__instance, __0) != true) return true;
                __result = false; // Native will not drop the hand until the authoritative projection.
                return false;
            }
            catch (Exception e)
            {
                WarnPatch("[ItemPatches] PreLampHookItemClick: " + e.Message);
                if (SessionGateway.IsDedicatedPlaying) { __result = false; return false; }
                return true;
            }
        }

        private static void PostLampHookItemClick(ShipItemLampHook __instance, PickupableItem __0, bool __result)
        {
            try
            {
                if (!__result || __0 == null || __0.GetComponent<HangableItem>() == null) return;
                ItemSync.Instance?.NotifyLampHook(__instance, __0);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PostLampHookItemClick: " + e.Message); }
        }

        private static void PreBottleDrink(ShipItemBottle __instance, out BottleClickState __state)
        {
            __state = default(BottleClickState);
            try { if (__instance != null) __state = new BottleClickState {
                HasTarget = true, TargetAmount = __instance.amount, TargetHealth = __instance.health }; }
            catch (Exception e) { WarnPatch("[ItemPatches] PreBottleDrink: " + e); }
        }
        private static void PostBottleDrink(ShipItemBottle __instance, BottleClickState __state)
        {
            try { if (__state.HasTarget && __instance != null &&
                (!__state.TargetAmount.Equals(__instance.amount) || !__state.TargetHealth.Equals(__instance.health)))
                ItemSync.Instance?.NotifyItemStateChanged(__instance, "bottle-drink"); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostBottleDrink: " + e.Message); }
        }

        private static void PreFoldableAltActivate(ShipItemFoldable __instance, ref float __state)
        {
            float captured = 0f;
            SailwindCoop.Runtime.PatchGuard.Run(() => captured = FoldableState.Capture(__instance),
                e => WarnPatch("[ItemPatches] PreFoldableAltActivate: " + e.Message));
            __state = captured;
        }

        private static void PostFoldableAltActivate(ShipItemFoldable __instance, float __state)
        {
            SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__instance != null && FoldableState.Capture(__instance) != __state)
                    ItemSync.Instance?.NotifyItemStateChanged(__instance, "foldable-alt");
            }, e => WarnPatch("[ItemPatches] PostFoldableAltActivate: " + e.Message));
        }

        private static void PostBroomAltActivate(ShipItemBroom __instance)
        {
            try { ItemSync.Instance?.NotifyBroomActivated(__instance); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostBroomAltActivate: " + e.Message); }
        }

        private static ShipItemBottle BottleOf(PickupableItem item)
        {
            try { return item != null ? item.GetComponent<ShipItemBottle>() : null; }
            catch { return null; }
        }

        // FishingRodFish.CollectFish returns the freshly-instantiated fish ShipItem. Forward it so the
        // host authors the authoritative copy (client-only inside NotifyClientAuthored).
        private static void PostCollectFish(ShipItem __result)
        {
            try { if (__result != null) ItemSync.Instance?.NotifyClientAuthored(__result); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostCollectFish: " + e.Message); }
        }

        // Bind to the object the native validation actually selects, not a second scan.
        // Leave the native eligibility checks, stock and money handling in place.
        private static IEnumerable<CodeInstruction> BindNativeWarehouseSale(IEnumerable<CodeInstruction> instructions)
        {
            _nativeWarehouseSaleBound = false;
            var target = AccessTools.DeclaredMethod(typeof(ShipItem), "DestroyItem", Type.EmptyTypes);
            var wrapper = AccessTools.DeclaredMethod(typeof(ItemPatches), nameof(DestroyWarehouseSale));
            var code = new List<CodeInstruction>(instructions);
            int call = -1;
            if (target != null)
                for (int i = 0; i < code.Count; i++)
                {
                    if (!code[i].Calls(target)) continue;
                    if (call >= 0) { call = -1; break; }
                    call = i;
                }
            if (call < 0 || wrapper == null)
            {
                WarnPatch("[ItemPatches] Could not bind the exact vanilla warehouse destruction call; guest sales disabled");
                return code;
            }
            // Mutate the existing instruction so labels and exception boundaries stay attached.
            code[call].opcode = OpCodes.Call;
            code[call].operand = wrapper;
            _nativeWarehouseSaleBound = true;
            return code;
        }

        private static bool UsesModWarehouseHooks => EconomyOverhaulCompat.Present || CargoTradeCapture.Active;

        private sealed class WarehouseSale
        {
            public ShipItem Item;
            public int Instance, Prefab;
            public bool Destroyed;
        }

        [ThreadStatic] private static WarehouseSale _warehouseSale;

        private static void DestroyWarehouseSale(ShipItem item)
        {
            WarehouseSale sale = null;
            try
            {
                if (!UsesModWarehouseHooks && SessionGateway.IsDedicatedPlaying && item != null)
                {
                    var save = item.GetComponent<SaveablePrefab>();
                    if (save != null)
                        sale = new WarehouseSale { Item = item, Instance = save.instanceId, Prefab = save.prefabIndex };
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] Capture warehouse sale: " + e.Message); }
            var previous = _warehouseSale;
            _warehouseSale = sale;
            try { item.DestroyItem(); }
            finally
            {
                _warehouseSale = previous;
                // The native DestroyItem could be skipped by an item-operation or save fence.
                // Conversely, a finished DestroyItem can be followed by a throwing UI postfix.
                if (sale?.Destroyed == true)
                    try
                    {
                        if (!MarketPatches.TryRecordWarehouseItem(sale.Item, sale.Instance, true, sale.Prefab))
                            ItemSync.Instance?.NotifySold(sale.Item, sale.Instance, sale.Prefab);
                    }
                    catch (Exception e) { WarnPatch("[ItemPatches] Complete warehouse sale: " + e.Message); }
            }
        }

        private static IEnumerable<CodeInstruction> BindNativeItemRangeEviction(IEnumerable<CodeInstruction> instructions)
        {
            _nativeItemRangeEvictionBound = false;
            var code = new List<CodeInstruction>(instructions);
            var destroy = AccessTools.DeclaredMethod(typeof(ShipItem), "DestroyItem", Type.EmptyTypes);
            var log = AccessTools.Method(typeof(Debug), nameof(Debug.Log), new[] { typeof(object) });
            var concat = AccessTools.Method(typeof(string), nameof(string.Concat), new[] { typeof(string), typeof(string) });
            var name = AccessTools.PropertyGetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
            var obj = AccessTools.PropertyGetter(typeof(Component), nameof(Component.gameObject));
            int marker = code.FindIndex(i => Equals(i.operand, NativeRangeEvictionMessage));
            int call = marker + 5;
            bool Removal(CodeInstruction i) => (destroy != null && i.Calls(destroy)) ||
                (i.opcode == OpCodes.Call && IsEconomyRangeCleanup(i.operand as MethodInfo));
            if (marker < 4 || code.FindIndex(Removal) != call || code.FindIndex(call + 1, Removal) >= 0 ||
                log == null || concat == null || name == null || obj == null ||
                !code[marker + 2].Calls(log) || !code[marker + 1].Calls(concat) || !code[marker - 1].Calls(name) ||
                !code[marker - 2].Calls(obj) || code[marker - 3].opcode != OpCodes.Ldfld ||
                code[marker - 4].opcode != OpCodes.Ldarg_0 || code[marker + 3].opcode != OpCodes.Ldarg_0 ||
                code[marker + 4].opcode != OpCodes.Ldfld || !Equals(code[marker + 4].operand, code[marker - 3].operand))
            {
                WarnPatch("[ItemPatches] Native range eviction call not recognized; unattributed item loss stays local.");
                return code;
            }
            for (int i = marker - 4; i <= call; i++)
            {
                if (code[i].blocks.Count != 0 || (i != marker - 4 && code[i].labels.Count != 0))
                {
                    WarnPatch("[ItemPatches] Native range diagnostic has unexpected control flow; unattributed item loss stays local.");
                    return code;
                }
            }
            // The transpiler runs before all BepInEx plugins have necessarily started.
            // Bind the actual target in this instruction stream, without running EO discovery.
            bool economy = IsEconomyRangeCleanup(code[call].operand as MethodInfo);
            var wrapper = AccessTools.DeclaredMethod(typeof(ItemPatches),
                economy ? nameof(EvictEconomyItem) : nameof(EvictNativeItem));
            if (economy)
            {
                var target = (MethodInfo)code[call].operand;
                _economyRangeCleanup = (Action<ShipItem>)Delegate.CreateDelegate(typeof(Action<ShipItem>), target);
            }
            // Suppress the native "destroying" diagnostic on each physics tick if
            // we retain the replica. The wrapper logs only actual evictions.
            for (int i = marker - 4; i <= marker + 2; i++)
            {
                code[i].opcode = OpCodes.Nop;
                code[i].operand = null;
            }
            code[call].opcode = OpCodes.Call;
            code[call].operand = wrapper;
            _nativeItemRangeEvictionBound = true;
            return code;
        }

        private static bool IsEconomyRangeCleanup(MethodInfo method)
        {
            if (method?.Name != "Cleanup" || method.DeclaringType?.FullName != "EconomyOverhaul.Loans" ||
                !method.IsStatic || method.ReturnType != typeof(void) || method.IsGenericMethod) return false;
            var assembly = method.DeclaringType.Assembly.GetName();
            var args = method.GetParameters();
            return assembly.Name == "EconomyOverhaul" &&
                args.Length == 1 && args[0].ParameterType == typeof(ShipItem);
        }

        private static void EvictNativeItem(ShipItem item) => NativeItemRangeEviction(item, null);
        private static void EvictEconomyItem(ShipItem item) => NativeItemRangeEviction(item, _economyRangeCleanup);

        private static void NativeItemRangeEviction(ShipItem item, Action<ShipItem> cleanup)
        {
            var sync = ItemSync.Instance;
            // Keep the live simulation copy in an online host/leader. Until interest
            // streaming can restore the same ID on demand, a nearby guest must be
            // able to interact even when the leader's own camera is out of range.
            if (sync != null && sync.RetainAuthoritativeProjection(item, cleanup != null)) return;
            var previous = _nativeRangeEvictionItem;
            _nativeRangeEvictionItem = item;
            try
            {
                Debug.Log(item.gameObject.name + NativeRangeEvictionMessage);
                // Loans.Cleanup collects the debt and calls DestroyItem itself, exactly once.
                if (cleanup != null) cleanup(item);
                else item.DestroyItem();
            }
            finally { _nativeRangeEvictionItem = previous; }
        }

        private static void PostWarehouseDestroy(ShipItem __instance, bool __runOriginal, DestroyBefore __state)
        {
            try
            {
                // The local chop transpiler can veto at original-body entry after
                // Harmony's runOriginal flag was already set. No source/fuel was lost.
                if (!__runOriginal || ItemOperationCapture.IsUncommittedLocalChopSource(__instance)) return;
                bool warehouseSale = _warehouseSale != null && ReferenceEquals(__instance, _warehouseSale.Item);
                if (warehouseSale) _warehouseSale.Destroyed = true;
                ItemSync.Instance?.ObserveCompletedItemDestruction(__instance,
                    ReferenceEquals(__instance, _nativeRangeEvictionItem), __state.LocalCachePack && !warehouseSale,
                    _nativeItemRangeEvictionBound, warehouseSale || InteractionContext.HasInput,
                    __state.HasEvictionPosition, __state.EvictionRealPos);
                ItemSync.Instance?.ObserveDestroyedStoveFuel(__state.StoveFuel);
            }
            catch (Exception ex) { WarnPatch("[ItemPatches] Record native item destruction: " + ex.Message); }
        }

        private sealed class MarketSpawnState
        {
            public int PrefabIndex;
            public Vector3 Pos;
            public HashSet<int> ExistingIds;
        }

        private static void PreMarketSpawnGood(IslandMarket __instance, GameObject goodPrefab, out MarketSpawnState __state)
        {
            __state = null;
            try
            {
                if (NativeCargoBuy.IsScopedSpawn(__instance, goodPrefab)) return;
                __state = new MarketSpawnState
                {
                    PrefabIndex = PatchPrefabIndex(goodPrefab),
                    Pos = __instance != null ? __instance.transform.position : Vector3.zero,
                    ExistingIds = new HashSet<int>(),
                };
                foreach (var item in ShipItemRegistry.Active())
                {
                    int id = PatchInstanceId(item);
                    if (id > 0) __state.ExistingIds.Add(id);
                }
            }
            catch (Exception e) { __state = null; WarnPatch("[ItemPatches] PreMarketSpawnGood: " + e.Message); }
        }

        private static void PostMarketSpawnGood(MarketSpawnState __state)
        {
            try
            {
                if (__state == null || __state.PrefabIndex <= 0) return;
                ShipItem best = null;
                float bestSq = 25f;
                foreach (var item in ShipItemRegistry.Active())
                {
                    if (item == null || !item.sold) continue;
                    int id = PatchInstanceId(item);
                    if (id <= 0 || __state.ExistingIds.Contains(id)) continue;
                    if (PatchPrefabIndex(item.gameObject) != __state.PrefabIndex) continue;
                    var good = item.GetComponent<Good>();
                    if (good == null || good.GetMissionIndex() != -1) continue;
                    float sq = (item.transform.position - __state.Pos).sqrMagnitude;
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        best = item;
                    }
                }

                if (best != null)
                {
                    ItemOwnership.MarkPurchase(best);
                    if (!MarketPatches.TryRecordWarehouseItem(best, PatchInstanceId(best), false))
                        ItemSync.Instance?.NotifyClientAuthored(best);
                    Plugin.Logger.LogInfo("[ItemPatches] Market buy sync prefab=" + __state.PrefabIndex +
                                          " id=" + PatchInstanceId(best) + " '" + best.name + "'");
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PostMarketSpawnGood: " + e.Message); }
        }

        private static FieldInfo _fWarehouseGoodsInArea;
        private static MethodInfo _mWarehouseIsGoodValid;

        private static bool PreWarehouseSellGood(IslandMarketWarehouseArea __instance, int goodIndex)
        {
            if (!UsesModWarehouseHooks)
            {
                if (ItemSync.Instance?.IsClientSession != true || (_nativeWarehouseSaleBound && _warehouseDestroyObserverReady))
                    return true;
                NotificationUi.instance?.ShowNotification("Warehouse sales are unavailable for this client build.");
                return false;
            }
            try
            {
                var good = FindWarehouseGood(__instance, goodIndex);
                if (good != null)
                {
                    var item = good.GetComponent<ShipItem>();
                    var sv = good.GetComponent<SaveablePrefab>();
                    if (item != null && sv != null)
                        ItemSync.Instance?.NotifySold(item, sv.instanceId, sv.prefabIndex);
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreWarehouseSellGood: " + e.Message); }
            return true;
        }

        private static Good FindWarehouseGood(IslandMarketWarehouseArea area, int goodIndex)
        {
            if (area == null) return null;
            if (_fWarehouseGoodsInArea == null)
                _fWarehouseGoodsInArea = typeof(IslandMarketWarehouseArea).GetField("goodsInArea", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_mWarehouseIsGoodValid == null)
                _mWarehouseIsGoodValid = typeof(IslandMarketWarehouseArea).GetMethod("IsGoodValid", BindingFlags.NonPublic | BindingFlags.Instance);
            var goods = _fWarehouseGoodsInArea != null ? _fWarehouseGoodsInArea.GetValue(area) as System.Collections.IEnumerable : null;
            if (goods == null) return null;
            foreach (var obj in goods)
            {
                var good = obj as Good;
                if (good == null) continue;
                if (PatchGoodIndex(good) != goodIndex) continue;
                bool valid = true;
                if (_mWarehouseIsGoodValid != null)
                    valid = (bool)_mWarehouseIsGoodValid.Invoke(area, new object[] { good });
                if (valid) return good;
            }
            return null;
        }

        private static int PatchPrefabIndex(GameObject go)
        {
            var sv = go != null ? go.GetComponent<SaveablePrefab>() : null;
            return sv != null ? sv.prefabIndex : 0;
        }

        private static int PatchInstanceId(ShipItem item)
        {
            var sv = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return sv != null ? sv.instanceId : 0;
        }

        private static int PatchParentObject(ShipItem item)
        {
            var sv = item != null ? item.GetComponent<SaveablePrefab>() : null;
            return sv != null ? sv.GetParentObject() : 0;
        }

        private static int PatchGoodIndex(Good good)
        {
            var sv = good != null ? good.GetComponent<SaveablePrefab>() : null;
            return sv != null ? PrefabsDirectory.ItemToGoodIndex(sv.prefabIndex) : -1;
        }

        // Crate Insert/Withdraw set the item's currentCrateId; forward the membership change (skipped while
        // we're applying a remote one — ItemSync.ApplyingCrate guard).
        private static void PostCrateInsert(ShipItem __0)
        {
            try { if (!ItemSync.ApplyingCrate) ItemSync.Instance?.OnLocalCrate(__0); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostCrateInsert: " + e.Message); }
        }

        private static void PostCrateWithdraw(ShipItem __0)
        {
            try { if (!ItemSync.ApplyingCrate) ItemSync.Instance?.OnLocalCrate(__0); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostCrateWithdraw: " + e.Message); }
        }

        // UnsealCrate authors the contained items. On the client we don't author (phantoms); forward to the
        // host and skip vanilla. Host/offline runs vanilla normally.
        private static bool PreUnseal(ShipItemCrate __instance, bool __runOriginal)
        {
            if (!__runOriginal) return false;
            try
            {

                var sync = ItemSync.Instance;
                if (sync == null) return true;
                return !sync.ForwardUnseal(__instance);   // forwarded → skip vanilla; else run it
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreUnseal: " + e.Message); return true; }
        }

        // UnsealCrate starts OpenAfterDelay, which opens the crate window on the machine it runs on,
        // two frames later. When the host unseals for a client, that one opening is dropped here.
        // Not a prefix of OpenAfterDelay or OpenCrate: both are a few instructions long, Mono
        // inlines them into their callers and the prefix never runs.
        private static bool PreShowInventory(CrateInventory __0)
        {
            try { return !ItemSync.DropsCrateWindow(__0); }
            catch (Exception e) { WarnPatch("[ItemPatches] PreShowInventory: " + e.Message); return true; }
        }

        // RefreshButtons activates and clears only the rows the crate's mesh has, then hands
        // containedItems[j] to buttons[j] whether that button is shown or not. A hidden button keeps
        // the item it had last time, and an item past the visible rows (a mirrored membership can
        // hold more than the crate shows) gets a hidden button whose UpdateItemPos then drags the
        // item to a place nobody can click. Clear hidden buttons before, and return any item a hidden
        // button received to the crate after.
        private static void PreRefreshCrateButtons(CrateInventoryUI __instance)
        {
            try
            {
                var buttons = __instance != null ? __instance.buttons : null;
                if (buttons == null) return;
                foreach (var button in buttons)
                    if (button != null && !button.gameObject.activeSelf) button.ShowItem(null);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreRefreshCrateButtons: " + e.Message); }
        }

        private static void PostRefreshCrateButtons(CrateInventoryUI __instance)
        {
            try
            {
                var buttons = __instance != null ? __instance.buttons : null;
                if (buttons == null || __instance.currentCrate == null) return;
                foreach (var button in buttons)
                    if (button != null && !button.gameObject.activeSelf) button.PutItemBack(__instance.currentCrate);
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PostRefreshCrateButtons: " + e.Message); }
        }

        // The negotiated Dedicated server publishes accrued days. Native
        // midnight must not add another day to the same carrier or replay a rebase.
        private static bool PreCargoStorageDay() => !ItemSync.UsesAuthoritativeCargoAge;

        // Cargo load/unload runs locally (own wallet); we only mirror the resulting membership.
        // After InsertItem the item's CargoPort is the carrier's port — forward it.

        private static bool PreCargoInsert(ShipItem __0)
        {
            try
            {
                if (ItemSync.Instance?.IsConnectedSession == true && !ItemSync.ApplyingCargo && !InteractionContext.Suppressed &&
                    __0 != null && !ItemOwnership.CanStoreInPersonalCart(__0))
                {
                    NotificationUi.instance?.ShowNotification("Cannot store another player's protected item in your cart.");
                    return false;
                }
            }
            catch (Exception e) { WarnPatch("[ItemPatches] PreCargoInsert: " + e.Message); }
            return true;
        }

        private static void PostCargoInsert(ShipItem __0, bool __runOriginal)
        {
            try { if (__runOriginal && !ItemSync.ApplyingCargo) ItemSync.Instance?.OnLocalCargo(__0); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostCargoInsert: " + e.Message); }
        }

        // WithdrawItem(GoPointer, int index) doesn't take the item; capture it from carrier.cargo[index]
        // before vanilla removes it, then forward its new (out-of-carrier) membership afterwards.
        private static void PreCargoWithdraw(CargoCarrier __instance, int __1, out ShipItem __state)
        {
            __state = null;
            try
            {
                if (__instance != null && __instance.cargo != null && __1 >= 0 && __1 < __instance.cargo.Count)
                    __state = __instance.cargo[__1];
            }
            catch { __state = null; }
        }

        private static void PostCargoWithdraw(ShipItem __state, bool __runOriginal)
        {
            try { if (__runOriginal && __state != null && !ItemSync.ApplyingCargo) ItemSync.Instance?.OnLocalCargo(__state); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostCargoWithdraw: " + e.Message); }
        }


        private static void PostInventoryInsert(ShipItem __0, bool __runOriginal)
        {
            try { if (__runOriginal) ItemSync.Instance?.OnLocalInventory(__0); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostInventoryInsert: " + e.Message); }
        }

        private static void PreInventoryWithdraw(GPButtonInventorySlot __instance, out ShipItem __state)
        {
            __state = null;
            try { __state = __instance != null ? __instance.currentItem : null; }
            catch { __state = null; }
        }

        private static void PostInventoryWithdraw(ShipItem __state)
        {
            try { if (__state != null) ItemSync.Instance?.OnLocalInventory(__state); }
            catch (Exception e) { WarnPatch("[ItemPatches] PostInventoryWithdraw: " + e.Message); }
        }
    }
}
