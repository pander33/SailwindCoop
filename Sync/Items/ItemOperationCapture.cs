using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ItemOperationCapture
    {
        private static Scope _active;
        // A drop lets the game put the item into a stove by itself, as the player's own action. The
        // mark lasts as long as a thrown item can fly: an item that lies on the deck and is pushed
        // into a stove later is the world's doing, not the player's.
        private const float DropWindow = 5f;
        private static readonly Dictionary<ShipItem, float> _dropped = new Dictionary<ShipItem, float>();
        private static readonly List<ShipItem> _expired = new List<ShipItem>();
        internal static bool Absorb() => _active != null;
        internal static void Clear() { _active = null; _dropped.Clear(); }
        internal static void MarkDrop(ShipItem item)
        {
            if (!InteractionContext.HasInput || InteractionContext.Suppressed || item == null ||
                (item.GetComponent<StoveFuel>() == null && item.GetComponent<CookableFood>() == null)) return;
            float now = Time.unscaledTime;
            foreach (var pair in _dropped) if (pair.Key == null || now - pair.Value > DropWindow) _expired.Add(pair.Key);
            foreach (var old in _expired) _dropped.Remove(old);
            _expired.Clear();
            _dropped[item] = now;
        }
        internal static bool TakeDrop(ShipItem item)
        {
            if (item == null || !_dropped.TryGetValue(item, out float at)) return false;
            _dropped.Remove(item);
            return Time.unscaledTime - at <= DropWindow;
        }
        internal static bool Consume(ShipItem item)
        {
            if (_active == null || item == null || !_active.Before.TryGetValue(item, out var before)) return true;
            // RegisterToSave may have returned without assigning an ID (or another hook may
            // have removed a product). Do not retire a real source for unaddressable wood.
            if (_active.Chop != null && before.InstanceId == _active.CreationFrame.InstanceId &&
                !_active.Chop.AllAddressable(ItemSync.ChopProductId)) return false;
            // For a local leader, reaching a prefix is not proof of native destruction.
            if (_active.Chop != null && before.InstanceId == _active.CreationFrame.InstanceId &&
                !_active.DeferConsumption) return _active.ArmLocalChopRemoval(item);
            _active.Dead.Add(before.InstanceId);
            // Leave the guest's source intact until the host confirms its removal.
            if (_active.DeferConsumption) return false;
            ItemSync.Instance?.MarkOperationDestroy(item);
            return true;
        }
        internal static bool Damage(DamageRequestMsg damage)
        { if (_active == null) return false; _active.Hull.Add(damage); return true; }
        internal static void RainbowEffect() { if (_active != null && !InteractionContext.Suppressed) _active.WorldEffects |= 1; }
        internal static void TotemEffect()
        { if (_active != null && !InteractionContext.Suppressed) { _active.WorldEffects |= 2; _active.TotemAttraction = WeatherStorms.totemAttraction; } }
        internal static Scope Begin(string label, bool creates, bool completedInput, ShipItem first, ShipItem second,
            bool requiresTarget = false)
        {
            if (_active != null || InteractionContext.Suppressed || (!InteractionContext.HasInput && !completedInput) ||
                ItemSync.Instance == null || !ItemSync.Instance.IsSessionActive) return null;
            if (requiresTarget && first == null) return null;
            var before = first != null ? ItemSync.Instance.CaptureOperationParticipants(first, second) :
                ItemSync.Instance.CaptureOperationItems();
            // Firewood from a local-only item has no shared source to consume.
            if (requiresTarget && !before.ContainsKey(first)) return null;
            var scope = new Scope
            {
                Label = label,
                Before = before,
                CreationFrame = requiresTarget ? before[first] : null,
                DeferConsumption = requiresTarget && ItemSync.Instance.IsClientSession,
            };
            if (requiresTarget && ItemOperationPatches.NativeChopTracking)
                scope.Chop = new NativeChopBatch<GameObject>();
            else if (creates)
            {
                scope.Original = new HashSet<int>();
                foreach (var item in ShipItemRegistry.Active()) if (item != null) scope.Original.Add(item.GetInstanceID());
            }
            _active = scope; return scope;
        }
        // Inserted after the native Instantiate<GameObject> call and before the next game or
        // mod callback. A concurrent/spontaneous spawn is never mistaken for this axe's output.
        internal static GameObject TrackChopProduct(GameObject product)
        {
            _active?.Chop?.Track(product);
            return product;
        }
        internal static bool QueueLocalChopRemoval(ShipItem item)
        {
            var scope = _active;
            if (scope == null || scope.Chop == null || scope.DeferConsumption ||
                !scope.Before.TryGetValue(item, out var before) || before.InstanceId != scope.CreationFrame.InstanceId) return true;
            return scope.QueueLocalChopRemoval(item);
        }

        // Registration callbacks can refresh the registry synchronously. A provisional
        // product must not escape before the local call publishes the correlated result.
        internal static bool IsProvisionalChopProduct(ShipItem item)
        {
            var chop = _active?.Chop;
            if (chop == null || item == null) return false;
            foreach (var product in chop.Products)
                if (ReferenceEquals(product, item.gameObject)) return true;
            return false;
        }

        internal static bool IsQueuedLocalChopSource(int id) =>
            _active?.Chop?.LocalRemovalQueued == true && _active.CreationFrame.InstanceId == id;

        internal static bool IsUncommittedLocalChopSource(ShipItem item)
        {
            var scope = _active;
            return scope?.Chop != null && !scope.DeferConsumption && !scope.Chop.LocalRemovalQueued &&
                item != null && scope.Before.TryGetValue(item, out var before) &&
                before.InstanceId == scope.CreationFrame.InstanceId;
        }

        internal static bool IsLocalChopQueued(UnityEngine.Object target) =>
            _active?.Chop?.LocalRemovalQueued == true && ReferenceEquals(target, _active.LocalChopObject);

        internal sealed class Scope : IDisposable
        {
            internal string Label;
            internal Dictionary<ShipItem, ItemStateMsg> Before;
            internal ItemStateMsg CreationFrame;
            internal NativeChopBatch<GameObject> Chop;
            internal ShipItemLight RefuelLamp;
            internal ShipItemLanternFuel RefuelSource;
            internal ShipItemFood SoupIngredient;
            internal ShipItemSalt SaltSource;
            internal ShipItemFood SaltTarget;
            internal bool DeferConsumption;
            internal HashSet<int> Original;
            internal readonly HashSet<int> Dead = new HashSet<int>();
            internal readonly List<DamageRequestMsg> Hull = new List<DamageRequestMsg>();
            internal byte WorldEffects;
            internal float TotemAttraction;
            private bool _disposed;
            private ShipItem _localChopSource;
            internal GameObject LocalChopObject;
            private Action _localChopCleanup;
            internal bool ArmLocalChopRemoval(ShipItem item)
            {
                if (!ItemOperationPatches.NativeChopRemovalBound) return false;
                _localChopSource = item;
                return true;
            }
            internal bool QueueLocalChopRemoval(ShipItem item)
            {
                if (!ReferenceEquals(item, _localChopSource) || item == null ||
                    Chop.Products.Count != item.firewoodAmount) return false;
                if (!ItemSync.TryPrepareLocalChopCleanup(item, CreationFrame.InstanceId, out var cleanup)) return false;
                var go = item.gameObject;
                if (!Chop.TryQueueLocalRemoval(ItemSync.ChopProductId, () => UnityEngine.Object.Destroy(go))) return false;
                LocalChopObject = go;
                _localChopCleanup = cleanup;
                ItemSync.Instance?.MarkOperationDestroy(item);
                return true;
            }
            internal void SettleLocalChopRemoval()
            {
                if (Chop?.LocalRemovalQueued != true) return;
                // The original body queued the exact source even if native cleanup or
                // a postfix threw later. Never roll its products back in that case.
                Dead.Add(CreationFrame.InstanceId);
                try { _localChopCleanup?.Invoke(); }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[ItemSync] Local hatchet cleanup: " + ex.Message); }
            }
            internal void Cancel()
            {
                _disposed = true;
                if (_active == this) _active = null;
            }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                bool publish;
                try
                {
                    SettleLocalChopRemoval();
                    publish = Chop == null || Chop.CanPublish(Dead.Contains(CreationFrame.InstanceId), ItemSync.DiscardInterruptedChop);
                }
                finally { if (_active == this) _active = null; }
                if (!publish) return;
                ItemSync.Instance?.SendOperation(Before, Dead, Original, Hull, Label, WorldEffects, TotemAttraction,
                    CreationFrame, RefuelLamp, RefuelSource, SoupIngredient, SaltSource, SaltTarget, Chop);
            }
        }
    }

    internal static class ItemOperationPatches
    {
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            Install(harmony, hooks, typeof(ShipItemKnife), "CutFood", new[] { typeof(FoodState) });
            Install(harmony, hooks, typeof(ShipItemTobaccoPack), "CutPack", Type.EmptyTypes);
            var axe = typeof(ShipItem).Assembly.GetType("ShipItemAxe");
            if (axe != null) hooks.Install(axe, "ChopItem", new[] { typeof(ShipItem) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreOperation), Priority.First), postfix: Callback(nameof(FinishOperation), Priority.Last),
                transpiler: Callback(nameof(CaptureNativeChopCreations), Priority.First), finalizer: Callback(nameof(FinishOperation), Priority.Last), ilmanipulator: null));
            Install(harmony, hooks, typeof(ShipItemElixir), "OnAltActivate", Type.EmptyTypes);
            Install(harmony, hooks, typeof(ShipItemRandomElixir), "OnAltActivate", Type.EmptyTypes);
            Install(harmony, hooks, typeof(ShipItemOakum), "OnAltActivate", Type.EmptyTypes);
            Install(harmony, hooks, typeof(ShipItemTotem), "FinishCast", Type.EmptyTypes);
            Install(harmony, hooks, typeof(HullDamageButton), "OnItemClick", new[] { typeof(PickupableItem) });
            Install(harmony, hooks, typeof(BoatDamageWaterButton), "OnItemClick", new[] { typeof(PickupableItem) });
            Install(harmony, hooks, typeof(ShipItemLight), "LoadFuel", new[] { typeof(ShipItemLanternFuel) });
            Install(harmony, hooks, typeof(ShipItemLight), "OnAltActivate", Type.EmptyTypes);
            NativeWaterInterceptionReady = true;
            foreach (var type in new[] { typeof(ShipItemBottle), typeof(ShipItemSoup), typeof(ShipItemKettle),
                typeof(ShipItemPipe), typeof(ShipItemSalt), typeof(ShipItemStove) })
            {
                bool installed = Install(harmony, hooks, type, "OnItemClick", new[] { typeof(PickupableItem) });
                if (type == typeof(ShipItemBottle) || type == typeof(ShipItemSoup) || type == typeof(ShipItemKettle))
                    NativeWaterInterceptionReady &= installed;
            }
            Install(harmony, hooks, typeof(ShipItemBottle), "Drink", Type.EmptyTypes);
            Install(harmony, hooks, typeof(ShipItemFood), "EatFood", Type.EmptyTypes);
            hooks.Install(typeof(ShipItemSoup), "DrinkOrSpill", new[] { typeof(bool) }, m => harmony.Patch(m,
                // A finalizer, not a postfix: the game's call ends in ItemRigidbody.UpdateMass,
                // and a throw there must not leave the level that already changed unreported.
                prefix: Callback(nameof(PreDrain), Priority.First), finalizer: Callback(nameof(PostDrain), Priority.Last)));
            Install(harmony, hooks, typeof(CookableFood), "InsertIntoCookTrigger", new[] { typeof(StoveCookTrigger) });
            Install(harmony, hooks, typeof(StoveFuelTrigger), "InsertFuel", new[] { typeof(ShipItem) });
            _nativeChopRemovalInstalled = false;
            _nativeChopRemovalInstalled = hooks.Install(typeof(ShipItem), "DestroyItem", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreDestroy), Priority.First), transpiler: Callback(nameof(CaptureNativeChopRemoval), Priority.First)));
            hooks.Install(typeof(Rainbow), "ForceShowRainbow", Type.EmptyTypes, m => harmony.Patch(m, postfix: Callback(nameof(PostRainbow), Priority.Last)));
            PatchHealth.Report("Item results", hooks);
            Plugin.Logger.LogInfo("[ItemOperationPatches] " + hooks.Detail);
        }
        // A receiver replay or an exact local chop arms this scope. Enter the original DestroyItem body after other
        // prefixes (a refusal must stay a refusal), and queue the irreversible Unity removal before
        // native cleanup can detach/unregister half a source and throw. Ordinary destruction keeps
        // the original order and target. A later throwing postfix cannot undo a queued destruction.
        private static bool _nativeChopRemovalInstalled, _nativeChopRemovalMatched;
        internal static bool NativeChopRemovalBound => _nativeChopRemovalInstalled && _nativeChopRemovalMatched;
        private static IEnumerable<CodeInstruction> CaptureNativeChopRemoval(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = new List<CodeInstruction>(instructions);
            bool QueueDestroy(CodeInstruction i) => i.opcode == OpCodes.Call && i.operand is MethodInfo m &&
                m.DeclaringType == typeof(UnityEngine.Object) && m.Name == "Destroy" && m.GetParameters().Length == 1;
            int last = code.FindIndex(QueueDestroy);
            _nativeChopRemovalMatched = last > 0 && code[0].blocks.Count == 0 && last == code.FindLastIndex(QueueDestroy) &&
                code.Exists(i => i.operand is MethodInfo m && m.DeclaringType == typeof(SaveablePrefab) && m.Name == "Unregister");
            if (_nativeChopRemovalMatched)
            {
                code[last].operand = AccessTools.DeclaredMethod(typeof(ItemSync), nameof(ItemSync.FinishNativeChopRemoval));
                Label originalBody = generator.DefineLabel();
                code[0].labels.Add(originalBody);
                code.InsertRange(0, new[] { new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ItemSync), nameof(ItemSync.BeginNativeChopRemoval))),
                    new CodeInstruction(OpCodes.Brtrue, originalBody),
                    new CodeInstruction(OpCodes.Ret) });
            }
            return code;
        }

        internal static bool NativeChopTracking { get; private set; }
        private static IEnumerable<CodeInstruction> CaptureNativeChopCreations(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            bool Clone(CodeInstruction i) => i.opcode == OpCodes.Call && i.operand is MethodInfo m &&
                m.DeclaringType == typeof(UnityEngine.Object) && m.Name == "Instantiate" && m.IsGenericMethod &&
                m.ReturnType == typeof(GameObject) && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(GameObject);
            int call = code.FindIndex(Clone);
            NativeChopTracking = call >= 0 && code.FindLastIndex(Clone) == call;
            if (NativeChopTracking)
                code.Insert(call + 1, new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(ItemOperationCapture), nameof(ItemOperationCapture.TrackChopProduct))));
            return code; // Unknown game/patch layout retains its existing general capture, not guessed ownership.
        }
        internal static bool NativeWaterInterceptionReady { get; private set; }
        private static bool Install(Harmony harmony, PatchHookCatalog hooks, Type type, string name, Type[] args)
            => hooks.Install(type, name, args, m => harmony.Patch(m,
                prefix: Callback(nameof(PreOperation), Priority.First),
                postfix: Callback(nameof(FinishOperation), Priority.Last), finalizer: Callback(nameof(FinishOperation), Priority.Last)));
        private static HarmonyMethod Callback(string name, int priority)
            => new HarmonyMethod(typeof(ItemOperationPatches).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)) { priority = priority };
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[ItemOperationPatches] " + error); } catch { } }
        private static bool PreOperation(object __instance, object[] __args, MethodBase __originalMethod, out ItemOperationCapture.Scope __state)
        {
            ItemOperationCapture.Scope state = null;
            bool run = true;
            PatchGuard.Run(() => {
                string name = __originalMethod.Name;
                if (name == "OnItemClick" && __originalMethod.DeclaringType == typeof(ShipItemBottle) &&
                    __instance is ShipItemBottle cabinet && __args != null && __args.Length == 1 &&
                    KemySinkCompat.OwnsBottleClick(cabinet, __args[0] as PickupableItem)) return;
                if (NativeConsumptionPatches.BlocksPendingItem(__instance as ShipItem)) { run = false; return; }
                for (int i = 0; __args != null && i < __args.Length; ++i)
                    if (NativeConsumptionPatches.BlocksPendingItem(__args[i] as ShipItem)) { run = false; return; }
                // The alternative action on an item that is still for sale is its purchase
                // (ShipItem.OnAltActivate -> Shopkeeper.TryToSellItem), not the item's own operation.
                // A capture opened here would absorb the report of the bought item, and the host
                // would never learn about it.
                if (name == "OnAltActivate" && __instance is ShipItem bought && !bought.sold) return;
                bool completion = name == "Drink" || name == "EatFood" || name == "FinishCast";
                if (name == "InsertFuel" || name == "InsertIntoCookTrigger")
                {
                    var item = __instance is CookableFood cook ? cook.GetComponent<ShipItem>() : __args[0] as ShipItem;
                    completion = ItemOperationCapture.TakeDrop(item);
                    if (ItemSync.Instance != null && ItemSync.Instance.IsClientSession &&
                        !InteractionContext.HasInput && !completion && !InteractionContext.Suppressed) { run = false; return; }
                }
                var type = __originalMethod.DeclaringType;
                bool chopping = name == "ChopItem";
                ShipItem first = null, second = null;
                // These vanilla methods mutate only the receiver, their explicit item argument,
                // and (for cutting) the newly created items tracked by the scope.
                if (name == "OnItemClick" && (type == typeof(ShipItemBottle) || type == typeof(ShipItemSoup) ||
                    type == typeof(ShipItemKettle) || type == typeof(ShipItemPipe) ||
                    type == typeof(ShipItemSalt) || type == typeof(ShipItemStove)) ||
                    name == "LoadFuel")
                {
                    first = __instance as ShipItem;
                    second = __args[0] as ShipItem;
                }
                else if (name == "OnItemClick" && (type == typeof(HullDamageButton) || type == typeof(BoatDamageWaterButton)) ||
                    name == "InsertFuel")
                    first = __args[0] as ShipItem;
                else if (name == "InsertIntoCookTrigger")
                    first = (__instance as CookableFood)?.GetComponent<ShipItem>();
                else if (name == "CutFood")
                {
                    first = __instance as ShipItem;
                    second = (__args[0] as FoodState)?.GetComponent<ShipItem>();
                }
                else if (chopping)
                {
                    first = __args[0] as ShipItem;
                    // Unity defers destruction until end of frame. The host can still see the
                    // target here after applying a guest's operation in Update.
                    var items = ItemSync.Instance;
                    if (items?.IsOperationDestroying(first) == true || items?.IsPendingConversionTarget(first) == true)
                    { run = false; return; }
                    if (InteractionContext.HasInput && !InteractionContext.Suppressed && items?.IsAwaitingChopIdentity(first) == true)
                    {
                        run = false;
                        NotificationUi.instance?.ShowNotification("Waiting for this item to sync.");
                        return;
                    }
                }
                else if (name == "CutPack" || name == "Drink" || name == "EatFood" || name == "FinishCast" ||
                    ((type == typeof(ShipItemLight) || type == typeof(ShipItemOakum) ||
                      type == typeof(ShipItemElixir) || type == typeof(ShipItemRandomElixir)) && name == "OnAltActivate"))
                    first = __instance as ShipItem;

                if (name == "OnItemClick" && first != null && second != null && !ItemOperationCapture.Absorb() &&
                    InteractionContext.HasInput && !InteractionContext.Suppressed &&
                    ItemSync.Instance?.RequestAtomicNativeWater(first, second) == true)
                { run = false; return; }
                if (name == "LoadFuel" && !ItemOperationCapture.Absorb() && InteractionContext.HasInput &&
                    !InteractionContext.Suppressed && first is ShipItemLight lamp && second is ShipItemLanternFuel fuel &&
                    ItemSync.Instance?.RequestLegacyLampFuel(lamp, fuel) == true)
                { run = false; return; }
                state = ItemOperationCapture.Begin(type.Name + "." + name,
                    type == typeof(ShipItemKnife) || type == typeof(ShipItemTobaccoPack) || chopping,
                    completion, first, second, requiresTarget: chopping);
                if (chopping && state != null && !state.DeferConsumption && Application.version == "1.0.7" &&
                    (state.Chop == null || !NativeChopRemovalBound))
                {
                    state.Cancel();
                    state = null;
                    run = false;
                    NotificationUi.instance?.ShowNotification("The container cannot be cut while the item hooks are unavailable.");
                    return;
                }
                if (state != null && name == "LoadFuel")
                {
                    state.RefuelLamp = first as ShipItemLight;
                    state.RefuelSource = second as ShipItemLanternFuel;
                }
                if (state != null && type == typeof(ShipItemSoup) && name == "OnItemClick")
                    state.SoupIngredient = second as ShipItemFood;
                if (state != null && type == typeof(ShipItemSalt) && name == "OnItemClick")
                {
                    state.SaltSource = first as ShipItemSalt;
                    state.SaltTarget = second as ShipItemFood;
                }
            }, Report);
            __state = state;
            return run;
        }
        private static void FinishOperation(ItemOperationCapture.Scope __state, MethodBase __originalMethod)
            => PatchGuard.Run(() => {
                if (__state != null && __originalMethod.Name == "FinishCast") ItemOperationCapture.TotemEffect();
                if (__state != null && __originalMethod.Name == "CutPack") RegisterCreated(__state);
                __state?.Dispose();
            }, Report);
        // CutPack, unlike CutFood, leaves its tobacco without an instance id; the item layer
        // addresses items by that id, so assign it before the operation snapshot is taken.
        private static void RegisterCreated(ItemOperationCapture.Scope scope)
        {
            if (scope.Original == null) return;
            foreach (var item in ShipItemRegistry.Active())
            {
                if (item == null || scope.Original.Contains(item.GetInstanceID())) continue;
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable != null && saveable.instanceId == 0 && item.sold) saveable.RegisterToSave();
            }
        }
        // The game calls DrinkOrSpill every frame while a pot is tilted, on every machine that sees
        // it tilted. One machine empties the pot (ItemSync.OwnsDrain) and the level travels as item
        // state: an operation per frame took a snapshot of every item each time, and a watcher's
        // copy spilled along with the holder's.
        private struct DrainCapture
        {
            public float Water;
            public bool Spilling, Entered;
            public ItemOperationCapture.Scope Scope;
        }

        private static bool PreDrain(ShipItemSoup __instance, bool __0, out DrainCapture __state)
        {
            __state = new DrainCapture { Water = float.NaN, Spilling = __0, Entered = true };
            // Called every frame for a tilted pot, also outside a session: no closure.
            try
            {
                var sync = ItemSync.Instance;
                if (sync == null || !sync.IsSessionActive) return true;
                __state.Water = __instance.currentWater;
                // Not spilled but poured into this machine's own player: nobody else can feed him.
                if (__0 && !InteractionContext.Suppressed) return sync.OwnsDrain(__instance);
                if (!__0)
                    __state.Scope = ItemOperationCapture.Begin("ShipItemSoup.DrinkOrSpill", false, true, __instance, null);
            }
            catch (Exception error) { Report(error); }
            return true;
        }
        private static void PostDrain(ShipItemSoup __instance, DrainCapture __state)
        {
            // A higher-priority Dedicated prefix can replace drinking entirely; Harmony still calls postfixes.
            // Default(__state).Water is zero, not the pot's observed preimage.
            if (!__state.Entered) return;
            if (__state.Scope != null)
            {
                PatchGuard.Run(__state.Scope.Dispose, Report);
                return;
            }
            if ((!__state.Spilling && ItemOperationCapture.Absorb()) || float.IsNaN(__state.Water) ||
                __instance == null || __state.Water.Equals(__instance.currentWater)) return;
            PatchGuard.Run(() => ItemSync.Instance?.NotifyDrain(__instance), Report);
        }
        private static bool PreDestroy(ShipItem __instance) => PatchGuard.Prefix(() => ItemOperationCapture.Consume(__instance), Report);
        private static void PostRainbow() => PatchGuard.Run(ItemOperationCapture.RainbowEffect, Report);
    }
}
