using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Preserve local input/personal consumption; world cooking and fuel remain host simulation.</summary>
    internal static class ItemSimulationPatches
    {
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            Prefix(harmony, hooks, typeof(FoodState), "Update", Type.EmptyTypes);
            Prefix(harmony, hooks, typeof(CookableFood), "Cook", new[] { typeof(float), typeof(bool) });
            Prefix(harmony, hooks, typeof(CookableFoodSoup), "Cook", new[] { typeof(float), typeof(bool) });
            Prefix(harmony, hooks, typeof(CookableFoodKettle), "Cook", new[] { typeof(float), typeof(bool) });
            Prefix(harmony, hooks, typeof(ShipItemSoup), "UpdateSpoiled", Type.EmptyTypes);
            Prefix(harmony, hooks, typeof(ShipItemKettle), "BrewTea", Type.EmptyTypes);
            Prefix(harmony, hooks, typeof(ShipItemStove), "AddHeat", new[] { typeof(float) });
            foreach (var type in new[] { typeof(CookableFood), typeof(CookableFoodSoup), typeof(CookableFoodKettle) })
                Capture(harmony, hooks, type, "Update");
            Capture(harmony, hooks, typeof(ShipItemStove), "ExtraLateUpdate");
            Capture(harmony, hooks, typeof(ShipItemLight), "ExtraLateUpdate");
            Capture(harmony, hooks, typeof(StoveFuel), "Update");
            Capture(harmony, hooks, typeof(ShipItemPipe), "ExtraLateUpdate");
            hooks.Install(typeof(ShipItem), "OnTriggerEnter", new[] { typeof(Collider) },
                m => harmony.Patch(m, prefix: Callback(nameof(PreEmbarkEnter), Priority.First)));
            hooks.Install(typeof(ShipItem), "OnTriggerExit", new[] { typeof(Collider) },
                m => harmony.Patch(m, prefix: Callback(nameof(PreEmbarkExit), Priority.First)));
            hooks.Install(typeof(ShipItem), "ExtraFixedUpdate", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: Callback(nameof(PreBoatMembership), Priority.First)));
            hooks.Install(typeof(BoatMass), "UpdateMass", Type.EmptyTypes,
                m => harmony.Patch(m, prefix: Callback(nameof(PreBoatMassUpdateMass), Priority.First),
                    finalizer: Callback(nameof(FinalBoatMassUpdateMass), Priority.Last)));
            PatchHealth.Report("Item simulation", hooks);
            Plugin.Logger.LogInfo("[ItemSimulationPatches] " + hooks.Detail);
        }
        private static HarmonyMethod Callback(string name, int priority = Priority.Normal)
            => new HarmonyMethod(typeof(ItemSimulationPatches).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic)) { priority = priority };
        // Run before third-party prefixes loaded via SoftDependency so remote simulation suppression
        // and state-capture guards are never skipped by an earlier mod returning false.
        private static void Prefix(Harmony harmony, PatchHookCatalog hooks, Type type, string method, Type[] args)
            => hooks.Install(type, method, args, m => harmony.Patch(m, prefix: Callback(nameof(PreWorld), Priority.First)));
        private static void Capture(Harmony harmony, PatchHookCatalog hooks, Type type, string method)
            => hooks.Install(type, method, Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreSimulation), Priority.First),
                postfix: Callback(nameof(PostSimulation), Priority.Last)));
        private static void Report(Exception e) { try { Plugin.Logger?.LogWarning("[ItemSimulationPatches] " + e); } catch { } }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UnityEngine.Component, ShipItem> _componentItems =
            new System.Runtime.CompilerServices.ConditionalWeakTable<UnityEngine.Component, ShipItem>();
        private static ShipItem Item(object instance)
        {
            if (instance is ShipItem direct) return direct;
            var comp = instance as UnityEngine.Component;
            if (comp == null) return null;
            if (_componentItems.TryGetValue(comp, out var cached) && cached != null) return cached;
            var found = comp.GetComponent<ShipItem>();
            if (found != null)
            {
                _componentItems.Remove(comp);
                _componentItems.Add(comp, found);
            }
            return found;
        }
        private static bool SharedClient(ShipItem item) => item != null && ItemSync.Instance != null && ItemSync.Instance.IsRemoteSimulationItem(item);
        // These hooks run every frame for every food item, stove, lamp and fuel in the world, including
        // single-player. Only a connected client has anything to do here; everyone else returns before
        // a closure is allocated.
        private static bool ClientSession => ItemSync.Instance != null && ItemSync.Instance.IsClientSession;
        private static bool PreWorld(object __instance)
        {
            if (!ClientSession) return true;
            try { return !SharedClient(Item(__instance)); }
            catch (Exception error) { Report(error); return true; }
        }
        private static bool PreEmbarkEnter(ShipItem __instance, Collider other)
        {
            try
            {
                var sync = ItemSync.Instance;
                return sync == null || !sync.IsConnectedSession || other == null || !other.CompareTag("EmbarkCol") ||
                    sync.AllowEmbarkEnter(__instance, other);
            }
            catch (Exception error) { Report(error); return true; }
        }

        private static bool PreEmbarkExit(ShipItem __instance, Collider other)
        {
            try
            {
                var sync = ItemSync.Instance;
                return sync == null || !sync.IsConnectedSession || other == null ||
                    sync.AllowEmbarkExit(__instance, other);
            }
            catch (Exception error) { Report(error); return true; }
        }

        // ShipItem.ExtraFixedUpdate only enters and leaves boats by the embark trigger. On the host an
        // item in a client's hand has its root collider off, so the game sees no trigger and calls
        // ExitBoat two steps after each boat-frame pose had put it back: one "ExitBoat" log line,
        // a BoatMass remove/add and a broken hanging joint per pose. On the client, remote-driven
        // puppets get their boat membership from the host's stream (ApplyRemote), so local trigger
        // enter/exit must not detach settled boat puppets or hijack world puppets onto passing boats.
        // The counter is kept at zero so a drop or local takeover starts with full grace.
        private static bool PreBoatMembership(ShipItem __instance)
        {
            try
            {
                var sync = ItemSync.Instance;
                if (sync == null) return true;
                bool host = sync.IsHostSession;
                if (!host && !sync.IsClientSession) return true;
                bool remote = host ? sync.HeldByRemotePlayer(__instance) : sync.IsRemotePuppetItem(__instance);
                if (!remote && sync.AllowBoatMembership(__instance)) return true;
                __instance.frameCounter = 0;
                return false;
            }
            catch (Exception error) { Report(error); return true; }
        }
        private static AccessTools.FieldRef<BoatMass, List<ItemRigidbody>> _boatMassItems;
        private static bool _boatMassItemsMissing;
        private static AccessTools.FieldRef<BoatMass, Rigidbody> _boatMassBody;
        private static AccessTools.FieldRef<BoatMass, float> _boatMassSelfMass;
        private static bool _boatMassFieldsChecked;
        private static readonly List<ItemRigidbody> _boatMassDeferred = new List<ItemRigidbody>(4);
        private static readonly List<Vector3> _remoteCrewDeckPositions = new List<Vector3>(8);
        private const float MaxBoatLocalMassRadiusSq = 64f * 64f;
        private const float VanillaPlayerMassKg = 160f;
        private static readonly Quaternion BoatMassHullToBodyRot = Quaternion.Euler(0f, -90f, 0f);

        private static bool IsValidBoatLocal(Vector3 p)
            => !float.IsNaN(p.x) && !float.IsNaN(p.y) && !float.IsNaN(p.z) &&
               !float.IsInfinity(p.x) && !float.IsInfinity(p.y) && !float.IsInfinity(p.z) &&
               p.sqrMagnitude <= MaxBoatLocalMassRadiusSq;

        // Guard BoatMass.UpdateMass on the host against newly-spawned proxies whose Start() has not
        // created their Rigidbody yet (would throw NullReferenceException and abort mass calculation)
        // and against proxies whose transform is not in the boat's walkCol frame or has an extreme
        // localPosition (e.g. after ResetPos() or clipping out of the hull), which would otherwise
        // throw centerOfMass far outside the hull and violently jerk or launch the ship.
        private static void PreBoatMassUpdateMass(BoatMass __instance)
        {
            var sync = ItemSync.Instance;
            if (sync == null || !sync.IsHostSession || __instance == null) return;
            try
            {
                if (_boatMassItems == null && !_boatMassItemsMissing)
                {
                    try { _boatMassItems = AccessTools.FieldRefAccess<BoatMass, List<ItemRigidbody>>("itemsOnBoat"); }
                    catch (Exception e) { _boatMassItemsMissing = true; Report(e); }
                }
                if (_boatMassItems == null) return;
                var list = _boatMassItems(__instance);
                if (list == null || list.Count == 0) return;

                _boatMassDeferred.Clear();
                Transform boatRoot = __instance.transform;
                int write = 0;
                int count = list.Count;
                for (int i = 0; i < count; i++)
                {
                    var irb = list[i];
                    if (irb == null) { list[write++] = null; continue; }
                    if (!irb.gameObject.activeInHierarchy || irb.GetCurrentBox() != null)
                    {
                        _boatMassDeferred.Add(irb);
                        continue;
                    }
                    var body = irb.GetBody();
                    if (body == null)
                    {
                        _boatMassDeferred.Add(irb);
                        continue;
                    }
                    float mass = body.mass;
                    if (float.IsNaN(mass) || float.IsInfinity(mass) || mass < 0f)
                    {
                        _boatMassDeferred.Add(irb);
                        continue;
                    }
                    var item = irb.GetShipItem();
                    if (item == null)
                    {
                        continue;
                    }
                    if (item.currentActualBoat == null || item.currentActualBoat.parent != boatRoot)
                    {
                        continue;
                    }
                    // Locally host-held items use Refs.observerMirror.transform.localPosition in vanilla
                    // BoatMass.UpdateMass(), not irb.transform.localPosition.
                    if (item.held != null) { list[write++] = irb; continue; }
                    bool badParent = item.currentWalkCol != null && irb.transform.parent != item.currentWalkCol;
                    bool badPos = !IsValidBoatLocal(irb.transform.localPosition);
                    if (badParent || badPos)
                    {
                        if (item.currentWalkCol != null && sync.HeldByRemotePlayer(item))
                        {
                            if (badParent) irb.transform.parent = item.currentWalkCol;
                            irb.ForceRigidbodyToWalkCol();
                            badParent = false;
                            badPos = !IsValidBoatLocal(irb.transform.localPosition);
                        }
                        if (badParent || badPos)
                        {
                            _boatMassDeferred.Add(irb);
                            continue;
                        }
                    }
                    list[write++] = irb;
                }
                if (write < count) list.RemoveRange(write, count - write);
            }
            catch (Exception error) { Report(error); }
        }

        private static void FinalBoatMassUpdateMass(BoatMass __instance, Exception __exception)
        {
            if (_boatMassDeferred.Count > 0)
            {
                try
                {
                    if (__instance != null && _boatMassItems != null)
                    {
                        var list = _boatMassItems(__instance);
                        if (list != null)
                        {
                            for (int i = 0; i < _boatMassDeferred.Count; i++)
                            {
                                var irb = _boatMassDeferred[i];
                                if (irb != null) list.Add(irb);
                            }
                        }
                    }
                }
                catch (Exception error) { Report(error); }
                finally { _boatMassDeferred.Clear(); }
            }

            if (__exception != null || __instance == null) return;
            ApplyRemoteCrewMass(__instance);
        }

        /// <summary>
        /// Vanilla <c>BoatMass.UpdateMass()</c> only adds the local player's 160 kg (via
        /// <c>GameState.currentBoat</c> and <c>Refs.observerMirror.localPosition</c>). Add every
        /// remote player aboard this simulated hull using the exact same mass and lever formula so
        /// crew weight and heeling match single-player regardless of who is BubbleLeader/Host.
        /// </summary>
        private static void ApplyRemoteCrewMass(BoatMass boatMass)
        {
            var sync = ItemSync.Instance;
            if (sync == null || !sync.IsHostSession) return;
            var coop = Runtime.CoopBehaviour.Instance;
            var players = coop != null ? coop.Players : null;
            if (players == null || players.RemoteCount == 0) return;

            try
            {
                if (!_boatMassFieldsChecked)
                {
                    _boatMassFieldsChecked = true;
                    try { _boatMassBody = AccessTools.FieldRefAccess<BoatMass, Rigidbody>("body"); }
                    catch (Exception e) { Report(e); }
                    try { _boatMassSelfMass = AccessTools.FieldRefAccess<BoatMass, float>("selfMass"); }
                    catch (Exception e) { Report(e); }
                }
                if (_boatMassBody == null || _boatMassSelfMass == null) return;

                Rigidbody body = _boatMassBody(boatMass);
                if (body == null || body.isKinematic) return;
                float selfMass = _boatMassSelfMass(boatMass);
                if (float.IsNaN(selfMass) || float.IsInfinity(selfMass) || selfMass <= 1f) return;

                _remoteCrewDeckPositions.Clear();
                players.CollectRemoteDeckPositions(boatMass.transform, _remoteCrewDeckPositions);
                if (_remoteCrewDeckPositions.Count == 0) return;

                // Never add crew mass to an unowned hull (unsynced across peers).
                SaveableObject so = boatMass.GetComponent<SaveableObject>();
                if (so != null && !so.extraSetting)
                    return;

                float extraMass = 0f;
                Vector3 extraCom = Vector3.zero;
                float ratio = VanillaPlayerMassKg / selfMass;
                float leverage = boatMass.leverageMult;
                for (int i = 0; i < _remoteCrewDeckPositions.Count; i++)
                {
                    Vector3 hullLocal = _remoteCrewDeckPositions[i];
                    if (!IsValidBoatLocal(hullLocal)) continue;
                    extraMass += VanillaPlayerMassKg;
                    extraCom += BoatMassHullToBodyRot * hullLocal * ratio * leverage;
                }
                if (extraMass > 0f)
                {
                    body.mass += extraMass;
                    body.centerOfMass += extraCom;
                }
            }
            catch (Exception error) { Report(error); }
            finally { _remoteCrewDeckPositions.Clear(); }
        }

        private struct Before
        {
            internal ShipItem Item; internal bool Captured, LightOn; internal float Heat, Health, Amount;
            internal bool PipeLocal;
        }
        private static bool PreSimulation(object __instance, out Before __state)
        {
            if (__instance is StoveFuel && ItemSync.Instance is ItemSync sync && sync.IsHostSession &&
                SessionGateway.IsDedicatedActive)
            {
                try
                {
                    // Becoming the bubble leader alone is not the deck grant. A burnout in
                    // this window destroys the local copy before a despawn can reach the server.
                    var item = Item(__instance);
                    if (ItemComponents.TryGetBoundFuelStove(item, out var stove) &&
                        (sync.DeckAuthorityHeld(stove) || sync.DeckAuthorityHeld(item)))
                    {
                        __state = default(Before);
                        return false;
                    }
                }
                catch (Exception error) { Report(error); }
            }
            if (!ClientSession) { __state = default(Before); return true; }
            return PreSimulationClient(__instance, out __state);
        }
        // Per-frame, per-item hooks: a plain try/catch, not PatchGuard — its closure and delegates were
        // most of a client's garbage (65 food items, every frame).
        private static bool PreSimulationClient(object __instance, out Before __state)
        {
            __state = default(Before);
            try
            {
                var item = Item(__instance);
                if (!SharedClient(item) || (item is ShipItemLight waitingLamp && LightSync.HasPendingProjection(waitingLamp)))
                    return true;
                var state = new Before();
                state.Item = item; state.Captured = true; state.Health = item.health; state.Amount = item.amount;
                state.PipeLocal = item is ShipItemPipe && item.held != null;
                if (__instance is CookableFood cook) state.Heat = cook.GetCurrentHeat();
                else if (__instance is ShipItemStove stove) state.Heat = stove.GetHeat();
                else if (__instance is ShipItemLight light) state.LightOn = LightSync.IsOn(light);
                __state = state;
                // Fuel destruction belongs to the host; don't run the client's terminal branch.
                return !(__instance is StoveFuel && item.health <= 0f);
            }
            catch (Exception error) { Report(error); return true; }
        }
        // currentHeat is put back every frame for every shared cooking item: a field ref, not
        // FieldInfo.SetValue, which boxes the float.
        private static AccessTools.FieldRef<CookableFood, float> _cookHeat;
        private static AccessTools.FieldRef<ShipItemStove, float> _stoveHeat;
        private static bool _heatRefsTried;
        private static void SetHeat(object instance, float heat)
        {
            if (!_heatRefsTried)
            {
                _heatRefsTried = true;
                try { _cookHeat = AccessTools.FieldRefAccess<CookableFood, float>("currentHeat"); } catch (Exception e) { Report(e); }
                try { _stoveHeat = AccessTools.FieldRefAccess<ShipItemStove, float>("currentHeat"); } catch (Exception e) { Report(e); }
            }
            if (instance is CookableFood cook && _cookHeat != null) _cookHeat(cook) = heat;
            else if (instance is ShipItemStove stove && _stoveHeat != null) _stoveHeat(stove) = heat;
            else ItemComponents.Set(instance, "currentHeat", heat);
        }
        private static void PostSimulation(object __instance, Before __state)
        {
            if (__state.Captured) PostSimulationClient(__instance, __state);
        }
        private static void PostSimulationClient(object __instance, Before __state)
        {
            try
            {
                if (!__state.Captured || __state.Item == null) return;
                if (__state.PipeLocal)
                {
                    if (!__state.Health.Equals(__state.Item.health) || !__state.Amount.Equals(__state.Item.amount))
                        ItemSync.Instance?.NotifyPipeUse(__state.Item);
                    return;
                }
                if (__instance is CookableFood)
                {
                    SetHeat(__instance, __state.Heat);
                    if (__instance is CookableFoodKettle kettle) ItemComponents.BoilSound(kettle);
                }
                else if (__instance is ShipItemStove) SetHeat(__instance, __state.Heat);
                else if (__instance is ShipItemLight light) LightSync.ApplyState(light, __state.LightOn, __state.Health);
                else if (__instance is StoveFuel) __state.Item.health = __state.Health;
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }
    }
}
