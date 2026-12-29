using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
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
        private static MethodInfo _soupClick, _bottleClick, _feed, _egg, _grind, _millTick, _nail, _crateClick;
        private static MethodInfo _sealable, _pointedAt, _takeBaked, _cut, _tip, _emptyCold, _foodKind;
        private static MethodInfo _hensOf, _hensLive, _isDoughPot, _doughBalls, _riceDoughPot, _dryBeforePickUp, _soakBeforePickUp;
        private static FieldInfo _millNext, _eggFrame, _vittlesKey, _pointedAtButton;
        private const int MaxWaiting = 64;
        private const float RetryInterval = 0.1f;
        private const float WaitingTimeoutSeconds = 5f;
        private sealed class WaitingAction
        {
            internal uint Actor;
            internal VittlesActionMsg Message;
            internal float Waited;
        }
        private static readonly OperationLedger<object> Requests = new OperationLedger<object>();
        private static readonly Dictionary<ulong, WaitingAction> _waiting = new Dictionary<ulong, WaitingAction>();
        private static readonly List<WaitingAction> _waitingScratch = new List<WaitingAction>();
        private static float _nextRetry;
        private static uint _nextRequest;
        private static bool _replaying;
        private static CoopLog.Repeat _faults;
        private static bool Guest => SessionGateway.IsBubbleMember();
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(BetterStovesCompat.VittlesGuid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        internal static void Install(Harmony harmony)
        {
            _adapterReady = false;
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
            _egg = Method(hens, "TakeEgg", _coop, typeof(GoPointer));
            _eggFrame = Field(hens, "_eggFrame");
            _hensOf = Method(hens, "Of", typeof(Component));
            _hensLive = Method(hens, "Live", _flockRecord.RecordType);
            _vittlesKey = Field(TypeOf("VittlesPlugin"), "VittlesKey");
            _pointedAtButton = Field(typeof(GoPointer), "pointedAtButton");
            var millType = TypeOf("Mill");
            _grind = Method(millType, "Grind", _mill, typeof(ShipItem));
            _millTick = Method(millType, "Tick");
            _millNext = Field(millType, "_next");
            var saltMeat = TypeOf("SaltMeat");
            _nail = Method(saltMeat, "BeforeNailItem", typeof(ShipItemHammer), typeof(ShipItem));
            _crateClick = Method(saltMeat, "BeforeItemClick", typeof(ShipItem),
                typeof(PickupableItem), typeof(bool).MakeByRefType());
            _sealable = Method(saltMeat, "SealableCrate", typeof(ShipItemCrate),
                typeof(System.Collections.Generic.List<ShipItemFood>).MakeByRefType(), typeof(string).MakeByRefType());
            _soakBeforePickUp = Method(saltMeat, "BeforePickUp", typeof(GoPointer), typeof(PickupableItem), typeof(bool));
            _pointedAt = Method(TypeOf("Patches"), "PointedAt", typeof(GoPointer), typeof(PickupableItem));
            var dry = TypeOf("Dry");
            _isDoughPot = Method(dry, "IsDoughPot", typeof(ShipItemSoup));
            _doughBalls = Method(dry, "Balls", typeof(ShipItemSoup));
            _riceDoughPot = Method(dry, "RiceDoughPot", typeof(ShipItemSoup));
            _dryBeforePickUp = Method(dry, "BeforePickUp", typeof(GoPointer), typeof(PickupableItem), typeof(bool));
            var skillet = TypeOf("SkilletItem");
            _takeBaked = Method(TypeOf("Bake"), "TakePiece", skillet, typeof(Vector3));
            _tip = Method(skillet, "TipOut");
            _cut = Method(typeof(ShipItemKnife), "CutFood", typeof(FoodState));
            _emptyCold = Method(TypeOf("ColdPot"), "Empty", typeof(ShipItemSoup));
            _foodKind = Method(assembly.GetType("SailwindProvisions.Provisions", throwOnError: true),
                "FoodKindOf", typeof(GameObject));
            PatchPrefix(harmony, _pointedAt, nameof(BeforePointedAt));
            PatchPrefix(harmony, Method(hens, "AfterMainButtonDown", typeof(GoPointer), typeof(bool).MakeByRefType()),
                nameof(BeforeMainButtonEgg));
            PatchPrefix(harmony, _dryBeforePickUp, nameof(BeforeDryPickup));
            PatchPrefix(harmony, _soakBeforePickUp, nameof(BeforeSoakPickup));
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
            PatchPrefix(harmony, Method(saltMeat, "BeforeHammerAlt", typeof(ShipItemHammer)), nameof(BeforeHammerAlt));
            PatchTransition(harmony, Method(TypeOf("Jars"), "BeforeDrink", typeof(ShipItemBottle)),
                nameof(BeforeOpenJar), nameof(AfterOpenJar));
            PatchTransition(harmony, Method(dry, "OnAlt", typeof(ShipItemSoup)),
                nameof(BeforeDoughAlt), nameof(AfterDoughAlt));
            PatchTransition(harmony, Method(dry, "NotDoughSpill", typeof(ShipItemSoup), typeof(bool)),
                nameof(BeforeDoughSpill), nameof(AfterDoughSpill));
            PatchTransition(harmony, Method(saltMeat, "PotAlt", typeof(ShipItemSoup)),
                nameof(BeforeBrineAlt), nameof(AfterBrineAlt));
            PatchPrefix(harmony, Method(TypeOf("VittlesPlugin"), "HandOver", typeof(GoPointer), typeof(ShipItem)),
                nameof(BeforeHandOver));
            PatchPrefix(harmony, Method(typeof(CookableFoodSoup), "Cook", typeof(float), typeof(bool)), nameof(BeforeCook));
            PatchPrefix(harmony, Method(TypeOf("Hens"), "Tick"), nameof(BeforeWorldTick));
            PatchPrefix(harmony, Method(TypeOf("SaltMeat"), "Tick"), nameof(BeforeWorldTick));
            _adapterReady = true;
            InstallScopeBinding(mod.Metadata.Version.ToString());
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
            _waiting.Clear();
            _waitingScratch.Clear();
            _nextRetry = 0f;
            _replaying = false;
            _faults = default;
        }

        /// <summary>An action still waiting for its item belongs to the simulator that accepted it.</summary>
        internal static void OnAuthorityChanged()
        {
            _waiting.Clear();
            _waitingScratch.Clear();
            _nextRetry = 0f;
        }

        internal static void ForgetActor(uint actor)
        {
            if (actor != 0 && _waiting.Count != 0)
                ItemOperationWaiting.RemoveActor(_waiting, actor);
        }

        private static bool BeforeSoupClick(ShipItemSoup __instance, PickupableItem __0)
            => Forward(VittlesAction.Soup, __instance, __0 as ShipItem);

        private static bool BeforeBottleClick(ShipItemBottle __instance, PickupableItem __0)
        {
            if (!Ready || !Guest || !(__0 is ShipItem ingredient)) return true;
            return PatchGuard.Prefix(() =>
                KemySinkCompat.OwnsBottleClick(__instance, __0) ||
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

        internal static bool IsCustomSinkVessel(ShipItem item) => Ready && VittlesVessel(item);

        private static bool VittlesVessel(ShipItem item) => item != null &&
            (item.GetComponent(_bowl) != null || item.GetComponent(_jar) != null || item.GetComponent(_sack) != null);

        private static bool VittlesKeyHeld()
            => _vittlesKey?.GetValue(null) is ConfigEntry<KeyCode> entry && entry.Value != KeyCode.None && Input.GetKey(entry.Value);

        private static bool BeforePointedAt(ref bool __result)
        {
            if (!_replaying) return true;
            __result = true;
            return false;
        }

        private static bool BeforeMainButtonEgg(GoPointer __0, ref bool __1)
        {
            if (!Ready || !Guest || !__1 || __0 == null || __0.GetHeldItem() != null || VittlesKeyHeld()) return true;
            try
            {
                var button = _pointedAtButton.GetValue(__0) as GoPointerButton;
                var coop = button != null ? button.GetComponent(_coop) : null;
                var ship = coop != null ? coop.GetComponent<ShipItem>() : null;
                if (ship == null || !ship.sold) return true;
                var flock = _hensOf.Invoke(null, new object[] { coop });
                _hensLive.Invoke(null, new object[] { flock });
                if ((float)_flockEggs.GetValue(flock) < 1f) return true;
                if (Forward(VittlesAction.Egg, ship, null)) return true;
                __1 = false;
                return false;
            }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool BeforeDryPickup(GoPointer __0, PickupableItem __1, bool __2, ref bool __result)
        {
            if (!Ready || !Guest || _replaying || !__2 || !(__1 is ShipItemSoup pot) ||
                !pot.sold || pot.held != null || pot.GetComponent(_skillet) != null) return true;
            try
            {
                if (!((bool)_pointedAt.Invoke(null, new object[] { __0, pot }))) return true;
                bool doughReady = (bool)_isDoughPot.Invoke(null, new object[] { pot }) &&
                    (int)_doughBalls.Invoke(null, new object[] { pot }) >= 1;
                bool riceReady = !doughReady && (bool)_riceDoughPot.Invoke(null, new object[] { pot }) &&
                    pot.GetComponent<CookableFood>()?.GetCurrentCookTrigger() == null;
                if (!doughReady && !riceReady) return true;
                if (Forward(VittlesAction.TakeDryBall, pot, null)) return true;
                __result = false;
                return false;
            }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool BeforeSoakPickup(GoPointer __0, PickupableItem __1, bool __2, ref bool __result)
        {
            if (!Ready || !Guest || _replaying || !__2 || !(__1 is ShipItemSoup pot) ||
                !pot.sold || pot.held != null) return true;
            try
            {
                if (!((bool)_pointedAt.Invoke(null, new object[] { __0, pot })) || !HasSoakingMeat(pot)) return true;
                if (Forward(VittlesAction.TakeSoakedMeat, pot, null)) return true;
                __result = false;
                return false;
            }
            catch (Exception error) { Warn(error); return true; }
        }

        private static bool HasSoakingMeat(ShipItemSoup pot)
        {
            if (!(_soakPlaces.Invoke(null, new object[] { pot, false }) is IList list)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is StoveCookTrigger slot && slot.currentFood != null &&
                    slot.currentFood.GetComponent<ShipItemFood>() != null)
                    return true;
            }
            return false;
        }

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

        private static void BeforeDoughSpill(ShipItemSoup __0, bool __1, out byte __state)
        {
            __state = 0;
            if (!Ready || !Guest || !__1 || __0 == null || !__0.sold) return;
            try
            {
                if (_flourRecord.Store.Contains(Id(__0))) __state = 1;
                else if ((bool)_riceDoughPot.Invoke(null, new object[] { __0 })) __state = 2;
            }
            catch (Exception error) { Warn(error); }
        }

        private static void AfterDoughSpill(ShipItemSoup __0, byte __state)
        {
            if (__state == 0 || __0 == null) return;
            try
            {
                if (__state == 1 && !_flourRecord.Store.Contains(Id(__0))) Forward(VittlesAction.DiscardDough, __0, null);
                else if (__state == 2 && __0.currentWater <= 0.001f) Forward(VittlesAction.EmptyCold, __0, null);
            }
            catch (Exception error) { Warn(error); }
        }

        private static void BeforeBrineAlt(ShipItemSoup __0, out bool __state)
        {
            __state = false;
            if (!Ready || !Guest || __0 == null) return;
            try { __state = HasBrine(__0); }
            catch (Exception error) { Warn(error); }
        }

        private static void AfterBrineAlt(ShipItemSoup __0, bool __state)
        {
            if (!__state || __0 == null) return;
            try { if (!HasBrine(__0)) Forward(VittlesAction.DiscardBrine, __0, null); }
            catch (Exception error) { Warn(error); }
        }

        private static bool HasBrine(ShipItem pot)
        {
            int id = Id(pot);
            if (id == 0) return false;
            if (_brineRecord.Flags != null) return _brineRecord.Flags.Contains(id);
            return _brineRecord.Store != null && _brineRecord.Store.Contains(id) && (bool)_brineRecord.Store[id];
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
                    action == VittlesAction.Baked || action == VittlesAction.Tip || action == VittlesAction.Cut ||
                    action == VittlesAction.TakeDryBall;
                if (!targetShared && !ingredientShared && !creates) return true;
                if (!targetShared || (ingredient != null && !ingredientShared))
                {
                    CoopBehaviour.Notice("Wait until the Vittles items are shared with the host.");
                    return false;
                }
                items.PrepareHostItemAction(target, ingredient);
                SessionGateway.SendMod(new VittlesActionMsg
                {
                    Action = action, Request = ++_nextRequest, Target = Id(target),
                    Ingredient = Id(ingredient), Mill = mill,
                }, ModFeatures.VittlesSoup, DeliveryMethod.ReliableOrdered);
                return false;
            }
            catch (Exception error) { Warn(error); return false; }
        }

        internal static void OnAction(VittlesActionMsg msg)
        {
            if (!Ready || !SessionGateway.IsHostOrBubbleLeader() || CoopBehaviour.Instance?.PlayingCoop != true ||
                !SessionGateway.HasPeerModFeature(ModFeatures.VittlesSoup)) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || Requests.TryGet(actor, msg.Request, out _)) return;
            ulong key = ((ulong)actor << 32) | msg.Request;
            if (_waiting.TryGetValue(key, out var queued)) msg = queued.Message;
            if (TryExecuteAction(actor, key, msg, out string unavailable))
            {
                _waiting.Remove(key);
                return;
            }
            if (unavailable != null)
            {
                FinishUnavailable(actor, key, msg, unavailable);
                return;
            }
            if (!_waiting.ContainsKey(key) && _waiting.Count >= MaxWaiting)
            {
                FinishUnavailable(actor, key, msg, "Too many Vittles actions are waiting on the host.");
                return;
            }
            if (!_waiting.ContainsKey(key))
                _waiting[key] = new WaitingAction { Actor = actor, Message = msg, Waited = 0f };
        }

        internal static void Tick(float dt)
        {
            if (!Ready || !SessionGateway.IsHostOrBubbleLeader() || CoopBehaviour.Instance?.PlayingCoop != true || _waiting.Count == 0)
                return;
            bool unpaused = Time.timeScale > 0f && !GameState.currentlyLoading;
            if (unpaused && dt > 0f)
                foreach (var entry in _waiting.Values)
                    if (entry != null) entry.Waited += dt;
            float now = Time.unscaledTime;
            if (now < _nextRetry) return;
            _nextRetry = now + RetryInterval;
            _waitingScratch.Clear();
            _waitingScratch.AddRange(_waiting.Values);
            try
            {
                for (int i = 0; i < _waitingScratch.Count; i++)
                {
                    var waiting = _waitingScratch[i];
                    if (waiting?.Message == null) continue;
                    ulong key = ((ulong)waiting.Actor << 32) | waiting.Message.Request;
                    if (!_waiting.ContainsKey(key)) continue;
                    if (TryExecuteAction(waiting.Actor, key, waiting.Message, out string unavailable))
                    {
                        _waiting.Remove(key);
                        continue;
                    }
                    if (unavailable != null)
                    {
                        FinishUnavailable(waiting.Actor, key, waiting.Message, unavailable);
                        continue;
                    }
                    if (unpaused && waiting.Waited >= WaitingTimeoutSeconds)
                    {
                        FinishUnavailable(waiting.Actor, key, waiting.Message,
                            waiting.Message.Action == VittlesAction.Grind
                                ? "The mill is not loaded on the host yet."
                                : "That Vittles item is not loaded on the host yet.");
                    }
                }
            }
            finally { _waitingScratch.Clear(); }
        }

        private static void FinishUnavailable(uint actor, ulong key, VittlesActionMsg msg, string reason)
        {
            _waiting.Remove(key);
            if (!Requests.TryBegin(actor, msg.Request, null, out _)) return;
            ItemSync.Instance?.BroadcastCurrentState(msg.Target);
            if (msg.Ingredient != 0) ItemSync.Instance?.BroadcastCurrentState(msg.Ingredient);
            if (!string.IsNullOrEmpty(reason))
                SessionGateway.Send(new GameplayNoticeMsg
                {
                    Kind = GameplayNoticeKind.ActionUnavailable,
                    ActorNetId = actor,
                    Detail = reason,
                }, DeliveryMethod.ReliableOrdered);
        }

        private static bool TryExecuteAction(uint actor, ulong key, VittlesActionMsg msg, out string unavailableReason)
        {
            unavailableReason = null;
            try
            {
                var items = ItemSync.Instance;
                if (items == null) return false;
                if (items.IsTombstoned(msg.Target) || items.IsTombstoned(msg.Ingredient))
                {
                    unavailableReason = "That Vittles item was already used or removed.";
                    return false;
                }
                ShipItem target = items.ResolveHostItem(msg.Target);
                ShipItem ingredient = items.ResolveHostItem(msg.Ingredient);
                if (target == null || (msg.Ingredient != 0 && ingredient == null)) return false;
                Component coop = null, mill = null;
                if (msg.Action == VittlesAction.Egg || msg.Action == VittlesAction.Feed)
                {
                    coop = target.GetComponent(_coop);
                    if (coop == null)
                    {
                        unavailableReason = "That chicken coop is unavailable on the host.";
                        return false;
                    }
                }
                if (msg.Action == VittlesAction.Grind)
                {
                    mill = FindMill(msg.Mill);
                    if (mill == null) return false;
                }
                bool creates = msg.Action == VittlesAction.Egg || msg.Action == VittlesAction.Grind ||
                    msg.Action == VittlesAction.Nail || msg.Action == VittlesAction.Crate || msg.Action == VittlesAction.Baked ||
                    msg.Action == VittlesAction.Cut || msg.Action == VittlesAction.Tip || msg.Action == VittlesAction.TakeDryBall;
                bool manyItems = msg.Action == VittlesAction.Grind || msg.Action == VittlesAction.Crate ||
                    msg.Action == VittlesAction.Nail || msg.Action == VittlesAction.Tip || msg.Action == VittlesAction.TakeSoakedMeat;
                using (var operation = ItemOperationCapture.Begin("Vittles " + msg.Action, creates, true,
                    manyItems ? null : target, ingredient, requiresTarget: !manyItems))
                {
                    if (operation == null || !operation.Before.ContainsKey(target) ||
                        (ingredient != null && !operation.Before.ContainsKey(ingredient))) return false;
                    if (!Requests.TryBegin(actor, msg.Request, null, out _)) return true;
                    _waiting.Remove(key);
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
                                    _eggFrame.SetValue(null, -1);
                                    _egg.Invoke(null, new object[] { coop, UnityEngine.Object.FindObjectOfType<GoPointer>() });
                                    break;
                                case VittlesAction.TakeDryBall when target is ShipItemSoup:
                                    _dryBeforePickUp.Invoke(null, new object[] { null, target, true });
                                    break;
                                case VittlesAction.TakeSoakedMeat when target is ShipItemSoup:
                                    _soakBeforePickUp.Invoke(null, new object[] { null, target, true });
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
                                        try { target.itemRigidbodyC?.UpdateMass(); }
                                        catch (NullReferenceException) { }
                                    }
                                    break;
                                case VittlesAction.DiscardBrine when target is ShipItemSoup brinePot:
                                    if (HasBrine(target))
                                    {
                                        _brineRecord.Flags?.Remove(Id(target));
                                        _brineRecord.Store?.Remove(Id(target));
                                        brinePot.currentWater = 0f;
                                        target.UpdateLookText();
                                        try { target.itemRigidbodyC?.UpdateMass(); }
                                        catch (NullReferenceException) { }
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
                    return true;
                }
            }
            catch (Exception error)
            {
                Warn(error);
                unavailableReason = "Vittles action failed on the host.";
                return false;
            }
        }

        private static Component FindMill(Vector3 real)
        {
            if (!CoordSpace.Ready) return null;
            Vector3 position = CoordSpace.RealToLocal(real);
            var found = ScanMills(position);
            if (found != null || _millTick == null || _millNext == null) return found;
            try
            {
                _millNext.SetValue(null, 0f);
                _millTick.Invoke(null, null);
            }
            catch (Exception error) { Warn(error); }
            return ScanMills(position);
        }

        private static Component ScanMills(Vector3 position)
        {
            Component nearest = null;
            // IslandHorizon shifts island Y at 1-1.8 km while horizontal coordinates stay aligned.
            float closestHorizontal = 9f;
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType(_mill))
            {
                if (!(candidate is Component mill) || !mill.gameObject.activeInHierarchy) continue;
                Vector3 delta = mill.transform.position - position;
                if (Mathf.Abs(delta.y) > 30f) continue;
                float horizontal = delta.x * delta.x + delta.z * delta.z;
                if (horizontal < closestHorizontal) { nearest = mill; closestHorizontal = horizontal; }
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
            SetHolder(entry, 0);
            entry.InventorySlot = -1;
            _localHeld.Remove(ingredient);
            ingredient.held = null;
            CancelPendingDynamic(ingredient);
            SetPuppet(entry, false);
            RestoreInteractableLayer(ingredient);
        }
    }
}
