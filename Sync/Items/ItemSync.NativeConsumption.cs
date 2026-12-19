using System;
using System.Reflection;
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

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            void Hook(Type type, string name, string prefix) => hooks.Install(type, name, Type.EmptyTypes,
                method => harmony.Patch(method, prefix: new HarmonyMethod(AccessTools.Method(typeof(NativeConsumptionPatches), prefix))
                    { priority = Priority.First + 1 }));
            Hook(typeof(ShipItemFood), nameof(ShipItemFood.EatFood), nameof(BeforeEat));
            Hook(typeof(ShipItemBottle), nameof(ShipItemBottle.Drink), nameof(BeforeDrink));
            Hook(typeof(GoPointer), nameof(GoPointer.DropItem), nameof(BeforeDrop));
            Ready = RawFoodMultiplier != null && hooks.Installed == 3;
            PatchHealth.Report("Native consumption", hooks);
        }

        internal static bool BlocksPendingItem(ShipItem item) => !InteractionContext.Suppressed &&
            CoopBehaviour.Instance?.Dedicated?.ConsumptionPending(item) == true;

        private static bool BeforeDrop(GoPointer __instance) => !BlocksPendingItem(__instance?.GetHeldItem() as ShipItem);
        private static bool BeforeEat(ShipItemFood __instance) => BeforeConsume(__instance, NativeEatDrinkKind.Eat);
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
                    if (!NativeConsumptionRules.TryFood(prefab, out var recipe)) return true;
                    if (!(item is ShipItemFood food) || item.GetType() != typeof(ShipItemFood) ||
                        food.GetEnergyPerBite() != recipe.Energy || food.GetVitamins() != recipe.Vitamins ||
                        food.GetProtein() != recipe.Protein || !Equals(RawFoodMultiplier.GetValue(food), recipe.RawMultiplier))
                        return false;
                    if (PlayerNeeds.instance == null || PlayerNeeds.instance.eatCooldown > 0) return false;
                }
                else
                {
                    if (!NativeConsumptionRules.IsBottle(prefab)) return true;
                    if (item.GetType() != typeof(ShipItemBottle) || !NativeConsumptionRules.IsLiquid(item.amount)) return false;
                }
                if (!item.sold || item.health <= 0f || session.ConsumptionPending(item)) return false;
                if (ItemSync.Instance?.TryNativeConsumptionIdentity(item, out uint id, out uint revision) != true ||
                    !session.TryBeginNativeConsumption(item, kind, id, revision))
                    DedicatedClientSession.NotifyConsumption("Waiting for this item to sync. Try again shortly.");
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
            var held = BuildState(entry, _net.Clock.ServerTick);
            if (held.Frame == CoordFrame.World && held.HolderNetId == session.AssignedNetId &&
                held.CrateId == 0 && held.CargoPort < 0 && held.InventorySlot < 0 && !held.Attached && !held.Nailed)
                session.SendNativeCoconutPickup((uint)entry.InstanceId, held.Revision, held.Pos, held.Rot);
        }

        internal bool TryNativeConsumptionIdentity(ShipItem item, out uint id, out uint revision)
        {
            id = revision = 0;
            if (item != LocalHeldItem || !_byItem.TryGetValue(item, out var entry) ||
                entry.InstanceId <= 0 || !IsCurrentItemEntry(entry) || DeckAuthorityHeld(entry) || entry.Gate.Pending ||
                _localClaimed.Contains(entry.InstanceId) || _tombstones.Contains(entry.InstanceId))
                return false;
            uint tracked = GetTrackedRevision(entry.InstanceId);
            // Defensive wire bounds only: GetTrackedRevision has a baseline
            // fallback, and fresh native authorship does not always have a
            // prior ledger row. The server still verifies canonical custody.
            if (!NativeConsumptionWire.IsRequestItemReady((uint)entry.InstanceId, tracked)) return false;
            id = (uint)entry.InstanceId;
            revision = tracked;
            return true;
        }

        internal void ProjectNativeConsumption(NativeConsumptionWire.ItemProjection projection)
        {
            int id = (int)projection.Item;
            if (_tombstones.Contains(id) || GetTrackedRevision(id) > projection.Revision) return;
            _byInstanceId.TryGetValue(id, out var entry);
            if (entry != null && entry.PrefabIndex != projection.Prefab) return;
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
            }
            if (_pendingSpawns.TryGetValue(id, out var spawn) && spawn.PrefabIndex == projection.Prefab &&
                spawn.Revision <= projection.Revision)
            {
                spawn.Health = projection.Health;
                spawn.Amount = projection.Amount;
                spawn.Revision = projection.Revision;
                spawn.NativeConsumeRevision = projection.Revision;
            }
            if (entry == null || entry.Item == null) return; // Real scope/hand snapshots still own identity and placement.
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                var gate = entry.Gate.CaptureSnapshot();
                gate.HaveState = true; gate.Revision = projection.Revision;
                entry.Gate.Commit(gate);
                entry.Revision = projection.Revision;
                entry.NativeConsumeRevision = projection.Revision;
                entry.AppliedRemoteState = null;
                ApplyScalarState(entry.Item, projection.Amount, projection.Health, entry.Item.sold, entry.Item.nailed);
                if (entry.Item is ShipItemBottle bottle)
                {
                    bottle.UpdateLookText();
                    if (bottle.itemRigidbodyC != null) bottle.itemRigidbodyC.UpdateMass();
                }
            }
        }
    }
}
