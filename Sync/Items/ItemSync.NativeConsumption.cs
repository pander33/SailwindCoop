using System;
using System.Reflection;
using BepInEx.Bootstrap;
using UnityEngine;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    internal static class NativeConsumptionPatches
    {
        private static readonly FieldInfo RawFoodMultiplier = AccessTools.Field(typeof(ShipItemFood), "rawEnergyMult");
        internal static bool Ready { get; private set; }
        private static float _nextModdedSoupNotice;
        private static float _nextConsumeWarnAt;
        private static int _lastConsumeWarnItem;
        private static string _lastConsumeWarnReason;

        internal static void ResetDiagnostics()
        {
            _nextConsumeWarnAt = 0f;
            _lastConsumeWarnItem = 0;
            _lastConsumeWarnReason = null;
        }

        internal static void LogConsumeWarningThrottled(int itemId, string reason, string message)
        {
            float now = Time.realtimeSinceStartup;
            bool same = itemId == _lastConsumeWarnItem && string.Equals(reason, _lastConsumeWarnReason, StringComparison.Ordinal);
            if (_nextConsumeWarnAt > 0f && same && now < _nextConsumeWarnAt) return;
            if (_nextConsumeWarnAt > 0f && !same && now < _nextConsumeWarnAt - 2.5f) return;
            _lastConsumeWarnItem = itemId;
            _lastConsumeWarnReason = reason;
            _nextConsumeWarnAt = now + 3f;
            Plugin.Logger?.LogWarning(message);
        }
        internal static bool SoupReady { get; private set; }
        internal static bool SpecialReady { get; private set; }
        internal static readonly MethodInfo PlayDisco = AccessTools.Method(typeof(ShipItemRandomElixir), "PlayTribalDisco", Type.EmptyTypes);

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            void Hook(Type type, string name, string prefix) => hooks.Install(type, name, Type.EmptyTypes,
                method => harmony.Patch(method, prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeConsumptionPatches), prefix))
                    { priority = Priority.First + 1 }));
            Hook(typeof(ShipItemFood), nameof(ShipItemFood.EatFood), nameof(BeforeEat));
            Hook(typeof(ShipItemBottle), nameof(ShipItemBottle.Drink), nameof(BeforeDrink));
            Hook(typeof(GoPointer), nameof(GoPointer.DropItem), nameof(BeforeDrop));
            Ready = RawFoodMultiplier != null && hooks.Installed == 3 && ItemPatches.NativeConsumeCustodyInputReady;
            Hook(typeof(ShipItemElixir), nameof(ShipItemElixir.OnAltActivate), nameof(BeforeElixir));
            Hook(typeof(ShipItemRandomElixir), nameof(ShipItemRandomElixir.OnAltActivate), nameof(BeforeElixir));
            SpecialReady = Ready && hooks.Installed == 5 && PlayDisco != null;
            PatchHealth.Report("Native consumption", hooks);
            var soupHooks = new PatchHookCatalog();
            soupHooks.Install(typeof(ShipItemSoup), "DrinkOrSpill", new[] { typeof(bool) },
                method => harmony.Patch(method, prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeConsumptionPatches), nameof(BeforeSoup)))
                    { priority = Priority.First + 1 }));
            SoupReady = soupHooks.Installed == 1;
            PatchHealth.Report("Native soup consumption", soupHooks);
        }

        internal static bool BlocksPendingItem(ShipItem item) => !InteractionContext.Suppressed &&
            CoopBehaviour.Instance?.Dedicated?.ConsumptionPending(item) == true;

        private static bool BeforeSoup(ShipItemSoup __instance, bool __0)
        {
            var session = CoopBehaviour.Instance?.Dedicated;
            if (session?.SupportsCompleteNativeConsumption != true) return true;
            try
            {
                if (__instance == null || __instance.GetType() != typeof(ShipItemSoup) ||
                    !NativeSoupSlice.IsPot(__instance.GetComponent<SaveablePrefab>()?.prefabIndex ?? -1)) return true;
                if (__0) return !session.ConsumptionPending(__instance); // Never apply drinking effects to spills.
                if (InteractionContext.Suppressed || !__instance.sold || __instance.currentWater <= 0f ||
                    CoopBehaviour.Instance?.Knockdown?.Down == true) return false;
                if (GalleyPotCompat.Installed && ((session.EffectiveModFeatures & ModFeatures.GalleyPotV1) == 0 || !GalleyPotCompat.Qualified))
                {
                    if (Time.realtimeSinceStartup >= _nextModdedSoupNotice)
                    {
                        _nextModdedSoupNotice = Time.realtimeSinceStartup + 4f;
                        DedicatedClientSession.NotifyConsumption("This client and server need matching galley pot support to drink from this pot.");
                    }
                    return false;
                }
                // Leave brine, rice, dough and cold mixes to the mod's own interaction, never convert them into a drinking action.
                if (GalleyPotCompat.Installed && !GalleyPotCompat.Ordinary(__instance)) return true;
                session.QueueSoupFrame(__instance);
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Consumption] Could not queue the native soup drink: " + ex.Message); }
            return false;
        }


        private static bool BeforeDrop(GoPointer __instance)
        {
            if (CoopBehaviour.Instance?.Dedicated?.SupportsNativeConsumption != true) return true;
            try { return !BlocksPendingItem(__instance?.GetHeldItem() as ShipItem); }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Consumption] Could not verify custody before native drop: " + ex.Message);
                return false;
            }
        }
        private static bool BeforeEat(ShipItemFood __instance) => BeforeConsume(__instance, NativeEatDrinkKind.Eat);
        private static bool BeforeElixir(ShipItem __instance) => BeforeConsume(__instance, NativeEatDrinkKind.Elixir);
        // Harmony's void prefixes without ref/out still run after another prefix skips the original.
        internal static bool OwnsNativeFood(ShipItemFood food)
        {
            var session = CoopBehaviour.Instance?.Dedicated;
            return food != null && session?.SupportsNativeConsumption == true &&
                NativeConsumptionRules.ClaimsEatFood(true, session.SupportsCompleteNativeConsumption,
                    food.GetComponent<SaveablePrefab>()?.prefabIndex ?? -1);
        }

        private static bool BeforeDrink(ShipItemBottle __instance) => BeforeConsume(__instance, NativeEatDrinkKind.Drink);

        private static bool BeforeConsume(ShipItem item, NativeEatDrinkKind kind)
        {
            var session = CoopBehaviour.Instance?.Dedicated;
            if (session?.SupportsNativeConsumption != true) return true;
            if (item == null || InteractionContext.Suppressed) return false;
            try
            {
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable == null) return true; // An unsupported, non-native item is not part of this contract.
                int prefab = saveable.prefabIndex;
                if (kind == NativeEatDrinkKind.Eat)
                {
                    if (!NativeConsumptionRules.ClaimsEatFood(true, session.SupportsCompleteNativeConsumption, prefab)) return true;
                    if (prefab == 48)
                    {
                        kind = NativeEatDrinkKind.StrangeMushroom;
                        if (PlayerTobacco.instance == null) return false;
                    }
                    if (!NativeConsumptionRules.TryFood(prefab, out var recipe)) return true;
                    if (!(item is ShipItemFood food) || item.GetType() != typeof(ShipItemFood) ||
                        food.GetEnergyPerBite() != recipe.Energy || food.GetVitamins() != recipe.Vitamins ||
                        food.GetProtein() != recipe.Protein || !Equals(RawFoodMultiplier.GetValue(food), recipe.RawMultiplier))
                    {
                        LogConsumeWarningThrottled(saveable.instanceId, "recipe-mismatch",
                            $"[Consumption] Blocked Eat for prefab={prefab} type={item.GetType().Name}: recipe mismatch.");
                        return false;
                    }
                    if (PlayerNeeds.instance == null || PlayerNeeds.instance.eatCooldown > 0) return false;
                }
                else if (kind == NativeEatDrinkKind.Elixir)
                {
                    if (!session.SupportsCompleteNativeConsumption || !item.sold ||
                        !NativeConsumptionRules.TryElixir(prefab, out float sleep, out float water, out float food)) return true;
                    if (prefab == 98)
                    {
                        if (item.GetType() != typeof(ShipItemRandomElixir) || !(item is ShipItemRandomElixir e) ||
                            e.addedSleep != sleep || e.addedWater != water || e.addedFood != food ||
                            item.transform.childCount == 0 || Refs.observerMirror == null || Rainbow.instance == null) return false;
                    }
                    else if (item.GetType() != typeof(ShipItemElixir) || !(item is ShipItemElixir e) ||
                        e.addedSleep != sleep || e.addedWater != water || e.addedFood != food) return false;
                }
                else
                {
                    if (!NativeConsumptionRules.IsBottle(prefab)) return true;
                    if (item.GetType() != typeof(ShipItemBottle) || !NativeConsumptionRules.IsLiquid(item.amount)) return false;
                }
                if (!item.sold || (kind == NativeEatDrinkKind.Elixir ? item.health != 0f : item.health <= 0f) || session.ConsumptionPending(item)) return false;
                var sync = ItemSync.Instance;
                uint id = 0, revision = 0;
                string idReason = "no-sync";
                if (sync == null || !sync.TryNativeConsumptionIdentity(item, out id, out revision, out idReason))
                {
                    string reason = idReason ?? "no-sync";
                    LogConsumeWarningThrottled(saveable.instanceId, reason,
                        $"[Consumption] Local {kind} wait for prefab={prefab} id={saveable.instanceId}: {reason}");
                    DedicatedClientSession.NotifyConsumption("Waiting for this item to sync. Try again shortly.");
                }
                else if (!session.TryBeginNativeConsumption(item, kind, id, revision, out string beginReason))
                {
                    string reason = beginReason ?? "begin-failed";
                    LogConsumeWarningThrottled((int)id, reason,
                        $"[Consumption] Local {kind} wait for prefab={prefab} id={id} rev={revision}: {reason}");
                    DedicatedClientSession.NotifyConsumption("Waiting for this item to sync. Try again shortly.");
                }
                return false; // Neither the Unity effect nor ItemOperationCapture is allowed to run.
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Consumption] Could not submit the native item action: " + ex.Message);
                return false;
            }
        }
    }

    public sealed partial class ItemSync
    {
        private static void ApplyProjectedSoup(ShipItemSoup pot, ItemDetails d)
        {
            if (d?.RecipeKind != 1) return;
            pot.currentEnergy = d.Energy; pot.currentWater = d.Water; pot.currentUncookedEnergy = d.UncookedEnergy;
            pot.currentSpoiled = d.SoupSpoiled; pot.currentSalted = d.SoupSalted;
            pot.currentVitamins = d.Vitamins; pot.currentProtein = d.Protein;
        }

        internal void NotifyFirstNativeCoconutPickup(ShipItem item)
        {
            var session = CoopBehaviour.Instance?.Dedicated;
            if (session?.SupportsNativeConsumption != true || !CoordSpace.Ready || !item.sold ||
                item.GetType() != typeof(ShipItemFood) || PrefabIndexOf(item) != NativeConsumptionWire.CoconutPrefab ||
                item.amount != 0f || item.health != NativeConsumptionWire.FreshCoconutHealth ||
                LocalPlayerBoat(resolveNow: true) != null)
                return;
            RefreshItems(force: true);
            if (!_byItem.TryGetValue(item, out var entry) || entry.InstanceId <= 0 ||
                !IsCurrentItemEntry(entry) || DeckAuthorityHeld(entry) || _localClaimed.Contains(entry.InstanceId) ||
                _tombstones.Contains(entry.InstanceId) || ItemDedicatedBridge.IsAuthoritativeLiveItem(entry.InstanceId))
                return;
            var held = BuildState(entry, _clock.ServerTick);
            if (held.Frame == CoordFrame.World && held.HolderNetId == session.AssignedNetId &&
                held.CrateId == 0 && held.CargoPort < 0 && held.InventorySlot < 0 && !held.Attached && !held.Nailed)
                session.SendNativeCoconutPickup((uint)entry.InstanceId, held.Revision, held.Pos, held.Rot);
        }

        private static bool IsNativeConsumableItem(ShipItem item) =>
            item is ShipItemFood || item is ShipItemBottle || item is ShipItemElixir ||
            item is ShipItemRandomElixir || item is ShipItemSoup;

        internal bool TryNativeConsumptionIdentity(ShipItem item, out uint id, out uint revision)
            => TryNativeConsumptionIdentity(item, out id, out revision, out _, publishLeaderHand: true);

        internal bool TryNativeConsumptionIdentity(ShipItem item, out uint id, out uint revision, out string reason,
            bool publishLeaderHand = true)
        {
            id = revision = 0;
            reason = null;
            if (item == null) { reason = "null-item"; return false; }
            if (item != LocalHeldItem) { reason = "not-local-held"; return false; }
            if (!_byItem.TryGetValue(item, out var entry)) { reason = "untracked"; return false; }
            if (entry.InstanceId <= 0) { reason = "no-instance-id"; return false; }
            if (!IsCurrentItemEntry(entry)) { reason = "stale-entry"; return false; }
            if (DeckAuthorityHeld(entry)) { reason = "deck-authority-held"; return false; }
            if (entry.Gate.Pending) { reason = "gate-pending"; return false; }
            if (_localClaimed.Contains(entry.InstanceId)) { reason = "local-claimed"; return false; }
            if (_tombstones.Contains(entry.InstanceId)) { reason = "tombstoned"; return false; }
            // WithdrawItem can publish the loose item before PickUpItem. Ordinary
            // held poses are unreliable. Order this leader's consumable hand before
            // its intent on Interactive, even if the pose has already been sent.
            if (publishLeaderHand && IsNativeConsumableItem(item) && IsHostSession)
            {
                if (CrateIdOf(entry) != 0 || PersonalInventorySlotOf(item) >= 0 || CargoPortOf(item) >= 0 ||
                    entry.InventorySlot >= 0 || IsBeltProjectionPending(entry.InstanceId) ||
                    (entry.HolderNetId != 0 && entry.HolderNetId != SessionGateway.LocalNetId()))
                { reason = "hand-not-ready"; return false; }
                var held = BuildStateInto(entry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false,
                    includePose: true, authorRevision: false);
                ushort heldBoat = held.Frame == CoordFrame.Boat ? held.BoatIndex : BoatLocator.NoBoat;
                if (held.HolderNetId != SessionGateway.LocalNetId() || held.InventorySlot >= 0 ||
                    held.CrateId != 0 || held.CargoPort >= 0 ||
                    DeckAuthorityHeld(heldBoat) || BlockHandoverItemMessage(held))
                { reason = "hand-not-ready"; return false; }
                // held carries the tracked revision (server seed, entry or gate), which is also what
                // the intent below names. A handover can leave the entry behind the gate; sending
                // that older revision makes the server refuse either this hand or the intent.
                if (held.Revision > entry.Revision) entry.Revision = held.Revision;
                if (!IsBeltProjectionPending(entry.InstanceId) && !DeckAuthorityHeld(entry) &&
                    !ItemSemanticState.Settled(entry.LastSemantic, held, LampFull(entry)))
                {
                    if (++entry.Revision == 0) ++entry.Revision;
                    entry.LastSemantic = held;
                }
                held.Revision = entry.Revision;
                entry.InstrumentEpoch.Observe(held.Revision, held.Requester, held.RequestId);
                SessionGateway.Send(held, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            uint tracked = GetTrackedRevision(entry.InstanceId);
            // Defensive wire bounds only: GetTrackedRevision has a baseline
            // fallback, and fresh native authorship does not always have a
            // prior ledger row. The server still verifies canonical custody.
            if (!NativeConsumptionWire.IsRequestItemReady((uint)entry.InstanceId, tracked)) { reason = $"unready-rev({tracked})"; return false; }
            id = (uint)entry.InstanceId;
            revision = tracked;
            return true;
        }

        internal void ReconcileRefusedConsumption(ShipItem held, NativeConsumptionWire.Request request,
            NativeConsumptionWire.ItemProjection hint)
        {
            if (held == null || held != LocalHeldItem || !_byItem.TryGetValue(held, out var entry) ||
                entry.InstanceId != (int)request.Item || !IsCurrentItemEntry(entry) ||
                _tombstones.Contains(entry.InstanceId) || _localClaimed.Contains(entry.InstanceId) ||
                DeckAuthorityHeld(entry) || entry.Gate.Pending) return;
            _seededServerRevisions.TryGetValue(entry.InstanceId, out uint seeded);
            if (!NativeConsumptionWire.CanReconcileHand(request, hint, entry.PrefabIndex,
                GetTrackedRevision(entry.InstanceId), seeded, entry.Gate.Version, entry.NativeConsumeRevision)) return;

            // Both the previous simulator and a relayed peer manifest can be
            // ahead of the server. Keep pose ordering and never lower a server
            // seed or committed debit. Do not mark new scalar state as received.
            var gate = entry.Gate.CaptureSnapshot();
            if (gate.Revision > hint.Revision)
            {
                gate.Revision = hint.Revision;
                entry.Gate.Commit(gate);
            }
            if (entry.Revision > hint.Revision)
                entry.Revision = hint.Revision;
        }

        internal void ProjectNativeConsumption(NativeConsumptionWire.ItemProjection projection)
        {
            int id = (int)projection.Item;
            if (_tombstones.Contains(id)) return;
            _byInstanceId.TryGetValue(id, out var entry);
            if (entry != null && entry.PrefabIndex != projection.Prefab) return;
            if (GetTrackedRevision(id) > projection.Revision)
            {
                // The ordinary native projection intentionally fences on full item revision. A SealCrate
                // debit is different: its scalar is server-owned, and a speculative newer local pose is
                // not evidence of a newer debit. Preserve the pose/gate and apply only decreasing nails.
                if (SealCrateWire.NativeProjectionQualified && ModApi.ModApiRuntime.IsSealCrateNegotiated())
                {
                    if (_pendingDedicatedBootstrapSpawns.TryGet(id, out var pendingNails) && pendingNails.Record.PrefabIndex == projection.Prefab &&
                        SealCrateWire.TryProjectNewerNailDebit(projection.Prefab, projection.Retired, projection.Revision, pendingNails.Record.NativeConsumeRevision,
                            pendingNails.Record.Amount, projection.Amount, out float pendingAmount))
                    {
                        pendingNails.Record.Amount = pendingAmount;
                        pendingNails.Record.NativeConsumeRevision = Math.Max(pendingNails.Record.NativeConsumeRevision, projection.Revision);
                    }
                    if (_pendingSpawns.TryGetValue(id, out var spawnNails) && spawnNails.PrefabIndex == projection.Prefab &&
                        SealCrateWire.TryProjectNewerNailDebit(projection.Prefab, projection.Retired, projection.Revision, spawnNails.NativeConsumeRevision,
                            spawnNails.Amount, projection.Amount, out float spawnAmount))
                    {
                        spawnNails.Amount = spawnAmount;
                        spawnNails.NativeConsumeRevision = Math.Max(spawnNails.NativeConsumeRevision, projection.Revision);
                    }
                    if (entry?.Item != null && SealCrateWire.TryProjectNewerNailDebit(projection.Prefab, projection.Retired, projection.Revision,
                        entry.NativeConsumeRevision, entry.Item.amount, projection.Amount, out float amount))
                    {
                        using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        {
                            entry.NativeConsumeRevision = Math.Max(entry.NativeConsumeRevision, projection.Revision);
                            entry.AppliedRemoteState = null;
                            ApplyScalarState(entry.Item, amount, entry.Item.health, entry.Item.sold, entry.Item.nailed);
                        }
                    }
                }
                return;
            }
            if (projection.Retired)
            {
                RemoveConsumedProjection(id, entry); // No native EatFood/needs side effects are replayed.
                CoopBehaviour.Instance?.Dedicated?.ItemLedger.MarkTombstone(projection.Item, projection.Revision);
                return;
            }
            if (_pendingDedicatedBootstrapSpawns.TryGet(id, out var pending) &&
                pending.Record.PrefabIndex == projection.Prefab && pending.Record.ItemRevision <= projection.Revision)
            {
                pending.Record.Health = projection.Health;
                pending.Record.Amount = projection.Amount;
                pending.Record.ItemRevision = projection.Revision;
                pending.Record.NativeConsumeRevision = projection.Revision;
                if (projection.SoupExtras != null) projection.SoupExtras.CopyTo(pending.Record.ExtraValues, 0);
            }
            if (_pendingSpawns.TryGetValue(id, out var spawn) && spawn.PrefabIndex == projection.Prefab &&
                spawn.Revision <= projection.Revision)
            {
                spawn.Health = projection.Health;
                spawn.Amount = projection.Amount;
                spawn.Revision = projection.Revision;
                spawn.NativeConsumeRevision = projection.Revision;
                if (projection.SoupExtras != null) NativeSoupSlice.CopyRecipe(spawn.Details, projection.Amount, projection.Health, projection.SoupExtras);
            }
            if (entry == null || entry.Item == null) return; // Real scope/hand snapshots still own identity and placement.
            // The server already gave this debit its revision. Were it compared with the state before it, a
            // leader would raise the revision again and the drinker's next quick sip would be refused.
            // Anything else still waiting to be published keeps its own revision.
            bool published = entry.LastSemantic != null && ItemSemanticState.Settled(entry.LastSemantic,
                BuildStateInto(entry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false, includePose: false, authorRevision: false),
                LampFull(entry));
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var gate = entry.Gate.CaptureSnapshot();
                gate.HaveState = true; gate.Revision = projection.Revision;
                entry.Gate.Commit(gate);
                entry.Revision = projection.Revision;
                entry.NativeConsumeRevision = projection.Revision;
                entry.AppliedRemoteState = null;
                ApplyScalarState(entry.Item, projection.Amount, projection.Health, entry.Item.sold, entry.Item.nailed);
                ObserveConfirmedRodWear(entry, projection.Revision, projection.Health);
                if (projection.SoupExtras != null && entry.Item is ShipItemSoup pot)
                {
                    float beforeWater = pot.currentWater;
                    bool cupDrinks = pot.currentSalted < 7700f; // Provisions skips the normal drinks map, including the final sip.
                    pot.currentEnergy = projection.Amount; pot.currentWater = projection.Health;
                    var x = projection.SoupExtras;
                    pot.currentUncookedEnergy = x[0]; pot.currentSpoiled = x[1]; pot.currentSalted = x[2];
                    pot.currentVitamins = x[3]; pot.currentProtein = x[4];
                    // May receive the same receipt and public projection; equal water never scales the recipe twice.
                    if (cupDrinks) GalleyPotCompat.ProjectDrinks(pot, beforeWater);
                    entry.WaterReceipt.ObserveScalars(projection.Revision);
                    pot.UpdateLookText(); if (pot.itemRigidbodyC != null) pot.itemRigidbodyC.UpdateMass();
                }
                if (entry.Item is ShipItemBottle bottle)
                {
                    entry.WaterReceipt.ObserveScalars(projection.Revision);
                    bottle.UpdateLookText();
                    if (bottle.itemRigidbodyC != null) bottle.itemRigidbodyC.UpdateMass();
                }
            }
            if (published)
                entry.LastSemantic = BuildStateInto(entry, _clock.ServerTick, new ItemStateMsg(), allowReuse: false,
                    includePose: false, authorRevision: false);
        }
    }
}
