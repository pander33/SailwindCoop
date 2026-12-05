using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class VittlesCompat
    {
        private static Type _coop, _mill, _cask, _bowl, _jar, _sack;
        private static MethodInfo _soupClick, _bottleClick, _feed, _egg, _grind, _nail, _crateClick;
        private static MethodInfo _sealable, _pointedAt, _takeBaked, _cut, _tip, _emptyCold, _foodKind;
        private static readonly OperationLedger<object> Requests = new OperationLedger<object>();
        private static uint _nextRequest;
        private static bool _replaying;
        private static CoopLog.Repeat _faults;
        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Guest => Net?.Role == Role.Client && Net.State == LinkState.Connected;
        internal static bool Ready { get; private set; }

        internal static void Install(Harmony harmony)
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(BetterStovesCompat.VittlesGuid, out var mod) ||
                mod?.Instance == null || !mod.Instance.enabled) return;
            var assembly = mod.Instance.GetType().Assembly;
            Type TypeOf(string name) => assembly.GetType("Vittles." + name, throwOnError: true);
            _coop = TypeOf("CoopItem");
            _mill = TypeOf("MillButton");
            _cask = TypeOf("CaskItem");
            _bowl = TypeOf("BowlItem");
            _jar = TypeOf("JarItem");
            _sack = TypeOf("SackItem");
            BindState(assembly);
            _soupClick = Method(typeof(ShipItemSoup), "OnItemClick", typeof(PickupableItem));
            _bottleClick = Method(typeof(ShipItemBottle), "OnItemClick", typeof(PickupableItem));
            var hens = TypeOf("Hens");
            _feed = Method(hens, "FeedThrough", _coop, typeof(PickupableItem));
            PatchPrefix(harmony, Method(hens, "BeforeClick", typeof(ShipItem), typeof(PickupableItem),
                typeof(bool).MakeByRefType()), nameof(BeforeFeedClick));
            _egg = Method(TypeOf("Hens"), "TakeEgg", _coop, typeof(GoPointer));
            _grind = Method(TypeOf("Mill"), "Grind", _mill, typeof(ShipItem));
            _nail = Method(TypeOf("SaltMeat"), "BeforeNailItem", typeof(ShipItemHammer), typeof(ShipItem));
            _crateClick = Method(TypeOf("SaltMeat"), "BeforeItemClick", typeof(ShipItem),
                typeof(PickupableItem), typeof(bool).MakeByRefType());
            _sealable = Method(TypeOf("SaltMeat"), "SealableCrate", typeof(ShipItemCrate),
                typeof(System.Collections.Generic.List<ShipItemFood>).MakeByRefType(), typeof(string).MakeByRefType());
            _pointedAt = Method(TypeOf("Patches"), "PointedAt", typeof(GoPointer), typeof(PickupableItem));
            var skillet = TypeOf("SkilletItem");
            _takeBaked = Method(TypeOf("Bake"), "TakePiece", skillet, typeof(Vector3));
            _tip = Method(skillet, "TipOut");
            _cut = Method(typeof(ShipItemKnife), "CutFood", typeof(FoodState));
            _emptyCold = Method(TypeOf("ColdPot"), "Empty", typeof(ShipItemSoup));
            _foodKind = Method(assembly.GetType("SailwindProvisions.Provisions", throwOnError: true),
                "FoodKindOf", typeof(GameObject));
            PatchPrefix(harmony, _cut, nameof(BeforeCut));
            PatchPrefix(harmony, _tip, nameof(BeforeTip));
            PatchPrefix(harmony, _emptyCold, nameof(BeforeEmptyCold));
            PatchPrefix(harmony, Method(TypeOf("Patches"), "BakePickUp", typeof(GoPointer), typeof(PickupableItem), typeof(bool)),
                nameof(BeforeBakePickup));
            PatchPrefix(harmony, _soupClick, nameof(BeforeSoupClick));
            PatchPrefix(harmony, _bottleClick, nameof(BeforeBottleClick));
            PatchPrefix(harmony, _feed, nameof(BeforeFeed));
            PatchPrefix(harmony, _egg, nameof(BeforeEgg));
            PatchPrefix(harmony, _grind, nameof(BeforeGrind));
            PatchPrefix(harmony, _nail, nameof(BeforeNail));
            PatchPrefix(harmony, _crateClick, nameof(BeforeCrateClick));
            PatchPrefix(harmony, Method(TypeOf("SaltMeat"), "BeforeHammerAlt", typeof(ShipItemHammer)), nameof(BeforeHammerAlt));
            PatchTransition(harmony, Method(TypeOf("Jars"), "BeforeDrink", typeof(ShipItemBottle)),
                nameof(BeforeOpenJar), nameof(AfterOpenJar));
            PatchTransition(harmony, Method(TypeOf("Dry"), "OnAlt", typeof(ShipItemSoup)),
                nameof(BeforeDoughAlt), nameof(AfterDoughAlt));
            PatchPrefix(harmony, Method(TypeOf("VittlesPlugin"), "HandOver", typeof(GoPointer), typeof(ShipItem)),
                nameof(BeforeHandOver));
            PatchPrefix(harmony, Method(typeof(CookableFoodSoup), "Cook", typeof(float), typeof(bool)), nameof(BeforeCook));
            PatchPrefix(harmony, Method(TypeOf("Hens"), "Tick"), nameof(BeforeWorldTick));
            PatchPrefix(harmony, Method(TypeOf("SaltMeat"), "Tick"), nameof(BeforeWorldTick));
            Ready = true;
        }

        private static void PatchPrefix(Harmony harmony, MethodInfo target, string callback)
        {
            var prefix = new HarmonyMethod(typeof(VittlesCompat), callback) { priority = Priority.First + 100 };
            harmony.Patch(target, prefix: prefix);
        }

        private static void PatchTransition(Harmony harmony, MethodInfo target, string prefix, string postfix) =>
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(VittlesCompat), prefix),
                postfix: new HarmonyMethod(typeof(VittlesCompat), postfix));

        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.FullName, name);

        private static FieldInfo Field(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

        internal static void Reset()
        {
            _nextRequest = 0;
            Requests.Clear();
            _replaying = false;
            _faults = default;
        }

        private static bool BeforeSoupClick(ShipItemSoup __instance, PickupableItem __0)
            => Forward(VittlesAction.Soup, __instance, __0 as ShipItem);

        private static bool BeforeBottleClick(ShipItemBottle __instance, PickupableItem __0)
        {
            if (!Ready || !Guest || !(__0 is ShipItem ingredient)) return true;
            return PatchGuard.Prefix(() =>
                !(__0 is ShipItemSoup) && !VittlesVessel(__instance) && !VittlesVessel(ingredient) && !UsesGrog(__instance, ingredient) ||
                Forward(VittlesAction.Bottle, __instance, ingredient), Warn);
        }

        private static bool UsesGrog(ShipItemBottle target, ShipItem ingredient)
        {
            if (IsRum(target) || IsRum(ingredient)) return true;
            if (!(ingredient is ShipItemFood)) return false;
            int kind = (int)_foodKind.Invoke(null, new object[] { ingredient.gameObject });
            return kind == 2 || kind == 6;
        }

        private static bool IsRum(ShipItem item)
        {
            if (!(item is ShipItemBottle) || item.health <= 0f) return false;
            int liquid = Mathf.RoundToInt(item.amount);
            return liquid == 2 || liquid == 14 || liquid == 15;
        }

        private static bool BeforeCut(ShipItemKnife __instance, FoodState __0)
        {
            if (!Ready || !Guest || __0 == null) return true;
            return Forward(VittlesAction.Cut, __0.GetComponent<ShipItem>(), __instance);
        }

        private static bool BeforeTip(Component __instance)
            => Forward(VittlesAction.Tip, __instance?.GetComponent<ShipItem>(), null);

        private static bool BeforeEmptyCold(ShipItemSoup __0)
            => Forward(VittlesAction.EmptyCold, __0, null);

        private static bool VittlesVessel(ShipItem item) => item != null &&
            (item.GetComponent(_bowl) != null || item.GetComponent(_jar) != null || item.GetComponent(_sack) != null);

        private static bool BeforeBakePickup(GoPointer __0, PickupableItem __1, bool __2, ref bool __result)
        {
            if (!Ready || !Guest || !__2 || !(__1 is ShipItemSoup pan)) return true;
            try
            {
                if (pan.held != null || pan.GetComponent<CookableFood>()?.GetCurrentCookTrigger() != null ||
                    !BakedPieceAvailable(pan) || !((bool)_pointedAt.Invoke(null, new object[] { __0, pan }))) return true;
                if (Forward(VittlesAction.Baked, pan, null)) return true;
                __result = false;
                return false;
            }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool BeforeFeedClick(ShipItem __0, PickupableItem __1)
        {
            if (!Ready || !Guest || __0 == null || __0.GetComponent(_coop) == null) return true;
            return Forward(VittlesAction.Feed, __0, __1 as ShipItem);
        }

        private static bool BeforeFeed(Component __0, PickupableItem __1)
            => Forward(VittlesAction.Feed, __0?.GetComponent<ShipItem>(), __1 as ShipItem);

        private static bool BeforeEgg(Component __0)
            => Forward(VittlesAction.Egg, __0?.GetComponent<ShipItem>(), null);

        private static bool BeforeGrind(Component __0, ShipItem __1)
        {
            if (!Ready || !Guest || __0 == null || !CoordSpace.Ready) return true;
            return Forward(VittlesAction.Grind, __1, null, CoordSpace.LocalToReal(__0.transform.position));
        }

        private static bool BeforeNail(ShipItemHammer __0, ShipItem __1)
        {
            if (!Ready || !Guest || !(__1 is ShipItemCrate) || !HasVittlesCask(__1)) return true;
            return Forward(VittlesAction.Nail, __1, __0);
        }

        private static bool BeforeCrateClick(ShipItem __0, PickupableItem __1)
        {
            if (!Ready || !Guest || !(__0 is ShipItemCrate crate) || !(__1 is ShipItemHammer hammer)) return true;
            return PatchGuard.Prefix(() => !HasVittlesCask(crate) &&
                (crate.amount > 0f || !((bool)_sealable.Invoke(null, new object[] { crate, null, null }))) ||
                Forward(VittlesAction.Crate, crate, hammer), Warn);
        }

        private static bool BeforeHammerAlt(ShipItemHammer __0)
        {
            if (!Ready || !Guest || __0 == null || __0.held == null ||
                !(__0.held.GetPointedAtItem() is ShipItemCrate crate) || HasVittlesCask(crate)) return true;
            return BeforeCrateClick(crate, __0);
        }

        private static void BeforeOpenJar(ShipItemBottle __0, out bool __state)
        {
            __state = false;
            if (!Ready || !Guest || __0 == null) return;
            try { __state = JarSealed(__0); }
            catch (Exception error) { Warn(error); }
        }

        private static void AfterOpenJar(ShipItemBottle __0, bool __state)
        {
            if (!__state) return;
            try { if (!JarSealed(__0)) Forward(VittlesAction.OpenJar, __0, null); }
            catch (Exception error) { Warn(error); }
        }

        private static void BeforeDoughAlt(ShipItemSoup __0, out bool __state)
        {
            __state = false;
            if (!Ready || !Guest || __0 == null) return;
            try { __state = _flourRecord.Store.Contains(Id(__0)); }
            catch (Exception error) { Warn(error); }
        }

        private static void AfterDoughAlt(ShipItemSoup __0, bool __state)
        {
            if (!__state) return;
            try { if (!_flourRecord.Store.Contains(Id(__0))) Forward(VittlesAction.DiscardDough, __0, null); }
            catch (Exception error) { Warn(error); }
        }

        private static bool HasVittlesCask(ShipItem item)
        {
            // The component is attached to every native Vittles cask variant.
            return item.GetComponent(_cask) != null;
        }



        private static bool BeforeHandOver() => !_replaying;
        private static bool BeforeWorldTick() => !Ready || !Guest;
        private static bool BeforeCook(CookableFoodSoup __instance)
        {
            if (!Ready || !Guest) return true;
            try { return ItemSync.Instance?.IsRemoteSimulationItem(__instance.GetComponent<ShipItem>()) != true; }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool Forward(VittlesAction action, ShipItem target, ShipItem ingredient, Vector3 mill = default)
        {
            if (!Ready || !Guest || InteractionContext.Suppressed || target == null || !target.sold ||
                (ingredient != null && !ingredient.sold)) return true;
            if ((action == VittlesAction.Soup || action == VittlesAction.Bottle || action == VittlesAction.Feed) &&
                ingredient == null) return true;
            try
            {
                var items = ItemSync.Instance;
                if (items == null) return true;
                bool targetShared = items.IsRemoteSimulationItem(target);
                bool ingredientShared = ingredient != null && items.IsRemoteSimulationItem(ingredient);
                                bool creates = action == VittlesAction.Grind || action == VittlesAction.Egg ||
                    action == VittlesAction.Baked || action == VittlesAction.Tip || action == VittlesAction.Cut;
                if (!targetShared && !ingredientShared && !creates) return true;
                if (!targetShared || (ingredient != null && !ingredientShared))
                {
                    CoopBehaviour.Notice("Wait until the Vittles items are shared with the host.");
                    return false;
                }
                Net.SendMod(new VittlesActionMsg
                {
                    Action = action, Request = ++_nextRequest, Target = Id(target),
                    Ingredient = Id(ingredient), Mill = mill,
                }, ModFeatures.VittlesSoup, DeliveryMethod.ReliableOrdered);
                return false;
            }
            catch (Exception error) { Warn(error); return false; }
        }

        internal static void OnAction(VittlesActionMsg msg, NetPeer peer)
        {
            if (!Ready || Net?.Role != Role.Host || CoopBehaviour.Instance?.PlayingCoop != true ||
                (Net.FeaturesOf(peer) & ModFeatures.VittlesSoup) == 0) return;
            uint actor = Net.PlayerNetIdForPeer(peer);
            if (actor == 0 || Requests.TryGet(actor, msg.Request, out _)) return;
            try
            {
                var items = ItemSync.Instance;
                ShipItem target = items?.FindByInstanceId(msg.Target);
                ShipItem ingredient = items?.FindByInstanceId(msg.Ingredient);
                if (target == null || (msg.Ingredient != 0 && ingredient == null)) return;
                Component coop = null, mill = null;
                if (msg.Action == VittlesAction.Egg || msg.Action == VittlesAction.Feed)
                {
                    coop = target.GetComponent(_coop);
                    if (coop == null) return;
                }
                if (msg.Action == VittlesAction.Grind)
                {
                    mill = FindMill(msg.Mill);
                    if (mill == null) return;
                }
                bool creates = msg.Action == VittlesAction.Egg || msg.Action == VittlesAction.Grind ||
                    msg.Action == VittlesAction.Nail || msg.Action == VittlesAction.Crate || msg.Action == VittlesAction.Baked ||
                    msg.Action == VittlesAction.Cut || msg.Action == VittlesAction.Tip;
                bool manyItems = msg.Action == VittlesAction.Grind || msg.Action == VittlesAction.Crate ||
                    msg.Action == VittlesAction.Nail || msg.Action == VittlesAction.Tip;
                using (var operation = ItemOperationCapture.Begin("Vittles " + msg.Action, creates, true,
                    manyItems ? null : target, ingredient, requiresTarget: !manyItems))
                {
                    if (operation == null || !operation.Before.ContainsKey(target) ||
                        (ingredient != null && !operation.Before.ContainsKey(ingredient)) ||
                        !Requests.TryBegin(actor, msg.Request, null, out _)) return;
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        _replaying = true;
                        try
                        {
                            switch (msg.Action)
                            {
                                case VittlesAction.Soup when target is ShipItemSoup:
                                    if (_soupClick.Invoke(target, new object[] { ingredient }) is true && ingredient != null)
                                        items.ReleaseVittlesIngredient(ingredient);
                                    break;
                                case VittlesAction.Bottle when target is ShipItemBottle:
                                    if (_bottleClick.Invoke(target, new object[] { ingredient }) is true && ingredient != null)
                                        items.ReleaseVittlesIngredient(ingredient);
                                    break;
                                case VittlesAction.Feed: _feed.Invoke(null, new object[] { coop, ingredient }); break;
                                case VittlesAction.Egg:
                                    _egg.Invoke(null, new object[] { coop, UnityEngine.Object.FindObjectOfType<GoPointer>() });
                                    break;
                                case VittlesAction.Grind: _grind.Invoke(null, new object[] { mill, target }); break;
                                case VittlesAction.Cut when ingredient is ShipItemKnife:
                                    if (target.GetComponent<FoodState>() is FoodState food && food != null)
                                        _cut.Invoke(ingredient, new object[] { food });
                                    break;
                                case VittlesAction.Tip:
                                    if (target.GetComponent(_panTrigger.DeclaringType) is Component tipped && tipped != null)
                                        _tip.Invoke(tipped, null);
                                    break;
                                case VittlesAction.OpenJar when target is ShipItemBottle && JarSealed(target):
                                    _jarSealed.SetValue(_jarRecord.Read(target, Id(target)), false);
                                    target.UpdateLookText();
                                    break;
                                case VittlesAction.DiscardDough when target is ShipItemSoup doughPot:
                                    if (_flourRecord.Store.Contains(Id(target)))
                                    {
                                        _flourRecord.Store.Remove(Id(target));
                                        doughPot.currentWater = 0f;
                                        target.UpdateLookText();
                                    }
                                    break;
                                case VittlesAction.EmptyCold when target is ShipItemSoup:
                                    _emptyCold.Invoke(null, new object[] { target }); break;
                                case VittlesAction.Baked:
                                    if (target.GetComponent(_panTrigger.DeclaringType) is Component pan && pan != null)
                                        _takeBaked.Invoke(null, new object[] { pan, Vector3.zero });
                                    break;
                                case VittlesAction.Nail when ingredient is ShipItemHammer:
                                    _nail.Invoke(null, new object[] { ingredient, target }); break;
                                case VittlesAction.Crate when ingredient is ShipItemHammer:
                                    _crateClick.Invoke(null, new object[] { target, ingredient, false }); break;
                            }
                        }
                        finally { _replaying = false; }
                    }
                }
            }
            catch (Exception error) { Warn(error); }
        }

        private static Component FindMill(Vector3 real)
        {
            if (!CoordSpace.Ready) return null;
            Vector3 position = CoordSpace.RealToLocal(real);
            Component nearest = null;
            float closest = 1f;
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType(_mill))
            {
                if (!(candidate is Component mill)) continue;
                float distance = (mill.transform.position - position).sqrMagnitude;
                if (distance < closest) { nearest = mill; closest = distance; }
            }
            return nearest;
        }

        private static int Id(ShipItem item) => item != null ? item.GetComponent<SaveablePrefab>()?.instanceId ?? 0 : 0;

        private static void Warn(Exception error)
            => Plugin.Logger.ReportError("[Vittles] synchronization failed", error.InnerException ?? error, ref _faults);
    }

    public sealed partial class ItemSync
    {
        internal void ReleaseVittlesIngredient(ShipItem ingredient)
        {
            if (!_byItem.TryGetValue(ingredient, out var entry)) return;
            entry.HolderNetId = 0;
            entry.InventorySlot = -1;
            _localHeld.Remove(ingredient);
            ingredient.held = null;
            CancelPendingDynamic(ingredient);
            SetPuppet(entry, false);
            RestoreInteractableLayer(ingredient);
        }
    }
}
