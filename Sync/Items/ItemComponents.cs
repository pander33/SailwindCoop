using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class ItemComponents
    {
        // SaveablePrefab.Load also registers the object and moves it. Restore only its
        // saved component fields on objects already bound by ItemSync.
        internal static void RestoreSavedValues(ShipItem item, SailwindCoop.WorldServer.ItemRecord record)
        {
            var extra = record.ExtraValues;
            if (item == null || extra == null || extra.Length < 5) return;
            var food = item.GetComponent<FoodState>();
            if (food != null)
            {
                food.dried = extra[0];
                food.smoked = extra[1];
                food.salted = extra[2];
                food.spoiled = extra[3];
                try { FoodLookText?.Invoke(food, null); }
                catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Refresh restored food: " + e.Message); }
            }
            bool refreshLook = false;
            if (item is ShipItemSoup soup)
            {
                soup.currentWater = record.Health;
                soup.currentEnergy = record.Amount;
                soup.currentUncookedEnergy = extra[0];
                soup.currentSpoiled = extra[1];
                soup.currentSalted = extra[2];
                soup.currentVitamins = extra[3];
                soup.currentProtein = extra[4];
                refreshLook = true;
            }
            if (item is ShipItemKettle kettle)
            {
                kettle.currentWater = record.Health;
                kettle.currentTeaType = (LiquidType)record.Amount;
                kettle.currentTeaAmount = extra[0];
                kettle.currentCookedTeaAmount = extra[1];
                refreshLook = true;
            }
            if (refreshLook)
            {
                try { item.UpdateLookText(); } catch { }
                if (item.itemRigidbodyC != null)
                {
                    try { item.itemRigidbodyC.UpdateMass(); }
                    catch (NullReferenceException) { }
                }
            }
        }

        private static readonly Dictionary<Type, Dictionary<string, FieldInfo>> Fields = new Dictionary<Type, Dictionary<string, FieldInfo>>();
        private static readonly Dictionary<ShipItem, ItemDetails> Pending = new Dictionary<ShipItem, ItemDetails>();
        private static readonly MethodInfo FoodLookText = typeof(FoodState).GetMethod("UpdateLookText", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly List<ShipItem> StoveLookupItems = new List<ShipItem>();
        private static readonly Dictionary<int, ShipItemStove> SceneStoves = new Dictionary<int, ShipItemStove>();
        private static readonly List<KeyValuePair<ShipItem, ItemDetails>> WaitingBindings = new List<KeyValuePair<ShipItem, ItemDetails>>();
        private static int _stoveLookupFrame = -1;
        private static float _nextBindingRetry;
        internal const int VittlesPanSlot = -2;
        internal const int VittlesSoakSlotBase = -10;

        internal static void Clear()
        {
            Pending.Clear();
            SceneStoves.Clear();
            _stoveLookupFrame = -1;
            _nextBindingRetry = 0f;
            ClearSpyglassTargets();
        }
        internal static void RemoveBindings(ShipItem item)
        {
            if (item == null) return;
            Pending.Remove(item);
            ClearCookBinding(item);
            var fuel = item.GetComponent<StoveFuel>();
            if (fuel == null) return;
            var trigger = Read<StoveFuelTrigger>(fuel, "fuelTrigger");
            fuel.inserted = false;
            Set(fuel, "lit", false);
            Set(fuel, "fuelTrigger", null);
            Set(fuel, "cookTrigger", null);
            RebuildFuelCount(trigger);
        }
        internal static void RetryBindings()
        {
            if (Pending.Count == 0 || Time.unscaledTime < _nextBindingRetry) return;
            _nextBindingRetry = Time.unscaledTime + 0.1f;
            WaitingBindings.AddRange(Pending);
            try
            {
                foreach (var pair in WaitingBindings)
                {
                    if (pair.Key == null) { Pending.Remove(pair.Key); continue; }
                    var cook = pair.Key.GetComponent<CookableFood>();
                    bool ready = !pair.Value.HasCookable || cook == null || ApplyCookBinding(pair.Key, cook, pair.Value.CookStoveId, pair.Value.CookSlot);
                    ready &= ApplyFuelBinding(pair.Key, pair.Value);
                    if (ready) Pending.Remove(pair.Key);
                }
            }
            finally { WaitingBindings.Clear(); }
        }
        internal static FieldInfo Field(Type type, string name)
        {
            // Read/Set are used on per-frame paths; the lookup must not build a key string each time.
            if (!Fields.TryGetValue(type, out var byName)) Fields[type] = byName = new Dictionary<string, FieldInfo>();
            if (byName.TryGetValue(name, out var cached)) return cached;
            FieldInfo field = null;
            for (var t = type; t != null && field == null; t = t.BaseType)
                field = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (field == null) throw new MissingFieldException(type.Name, name);
            return byName[name] = field;
        }
        internal static T Read<T>(object value, string name) => (T)Field(value.GetType(), name).GetValue(value);
        internal static void Set(object value, string name, object state) => Field(value.GetType(), name).SetValue(value, state);
        internal struct StoveBindings
        {
            internal StoveCookTrigger Cook;
            internal StoveFuelTrigger Fuel;
        }

        internal static bool BindingsReady(ShipItem item, ItemDetails state) => BindingsReady(item, state, out _);

        internal static bool BindingsReady(ShipItem item, ItemDetails state, out StoveBindings targets)
        {
            targets = default;
            if (state == null) return true;
            if (item == null) return false;
            if (state.HasCookable)
            {
                targets.Cook = FindCookSlot(state.CookStoveId, state.CookSlot);
                if (item.GetComponent<CookableFood>() == null || (state.CookStoveId != 0 && targets.Cook == null))
                    return false;
            }
            if (state.HasFuel)
            {
                targets.Fuel = FindFuelTrigger(state.FuelStoveId);
                if (item.GetComponent<StoveFuel>() == null || (state.FuelStoveId != 0 && targets.Fuel == null))
                    return false;
            }
            return true;
        }
        internal static bool HasPendingBinding(ShipItem item) => Pending.ContainsKey(item);
        internal static bool SaveLoaded(ShipItem item)
        {
            try { return Read<bool>(item.GetComponent<SaveablePrefab>(), "loaded"); }
            catch (Exception error)
            {
                Plugin.Logger.LogWarning("[ItemSync] Не удалось проверить загрузку save identity id=" + Id(item) + ": " + error);
                return false;
            }
        }
        private static readonly HarmonyLib.AccessTools.FieldRef<StoveFuel, bool> FuelLitRef = InitItemFieldRef<StoveFuel, bool>("lit");
        private static readonly HarmonyLib.AccessTools.FieldRef<StoveFuel, StoveFuelTrigger> FuelTriggerRef = InitItemFieldRef<StoveFuel, StoveFuelTrigger>("fuelTrigger");
        private static readonly HarmonyLib.AccessTools.FieldRef<CookableFood, float> CookHeatRef = InitItemFieldRef<CookableFood, float>("currentHeat");
        private static readonly HarmonyLib.AccessTools.FieldRef<ShipItemStove, float> StoveHeatRef = InitItemFieldRef<ShipItemStove, float>("currentHeat");
        private static readonly HarmonyLib.AccessTools.FieldRef<ShipItemPipe, float> PipeHeatRef = InitItemFieldRef<ShipItemPipe, float>("currentHeat");
        private static readonly HarmonyLib.AccessTools.FieldRef<CookableFoodKettle, ShipItemKettle> CookKettleRef = InitItemFieldRef<CookableFoodKettle, ShipItemKettle>("kettle");
        private static readonly HarmonyLib.AccessTools.FieldRef<ShipItemStove, StoveFuelTrigger> StoveFuelTriggerRef = InitItemFieldRef<ShipItemStove, StoveFuelTrigger>("fuelTrigger");
        private static readonly HarmonyLib.AccessTools.FieldRef<StoveFuelTrigger, int> TriggerCurrentFuelRef = InitItemFieldRef<StoveFuelTrigger, int>("currentFuel");
        private static readonly HarmonyLib.AccessTools.FieldRef<CookableFoodKettle, AudioSource> CookBoilAudioRef = InitItemFieldRef<CookableFoodKettle, AudioSource>("boilAudio");
        private static readonly HarmonyLib.AccessTools.FieldRef<Mug, float> MugHeatRef = InitItemFieldRef<Mug, float>("currentHeat");

        internal static bool IsFuelLit(StoveFuel fuel)
            => fuel != null && (FuelLitRef != null ? FuelLitRef(fuel) : Read<bool>(fuel, "lit"));

        internal static void SetCookHeat(CookableFood cook, float heat)
        {
            if (cook == null) return;
            if (CookHeatRef != null) CookHeatRef(cook) = heat;
            else Set(cook, "currentHeat", heat);
        }

        internal static void SetStoveHeat(ShipItemStove stove, float heat)
        {
            if (stove == null) return;
            if (StoveHeatRef != null) StoveHeatRef(stove) = heat;
            else Set(stove, "currentHeat", heat);
        }

        private static HarmonyLib.AccessTools.FieldRef<T, TField> InitItemFieldRef<T, TField>(string name)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static int Id(ShipItem item) => item != null ? item.GetComponent<SaveablePrefab>()?.instanceId ?? 0 : 0;
        internal static ItemDetails Capture(ShipItem item)
        {
            var state = new ItemDetails();
            CaptureInto(item, state, item.GetComponent<FoodState>(), item.GetComponent<CookableFood>(), item.GetComponent<StoveFuel>());
            return state;
        }
        internal static void CaptureInto(ShipItem item, ItemDetails state, FoodState food, CookableFood cook, StoveFuel fuel,
            Mug mug = null, bool mugResolved = false, int instanceId = 0, byte[] previousVittles = null)
        {
            state.Reset();
            if (food != null)
            {
                state.HasFood = true; state.Dried = food.dried; state.Smoked = food.smoked;
                state.Salted = food.salted; state.Spoiled = food.spoiled; state.InWater = food.inWater;
            }
            if (cook != null)
            {
                state.HasCookable = true; state.CookHeat = cook.GetCurrentHeat();
                var slot = cook.GetCurrentCookTrigger();
                if (slot != null && slot.stove != null)
                { state.CookStoveId = Id(slot.stove); state.CookSlot = Array.IndexOf(slot.stove.slots, slot); }
                else if (VittlesCompat.PanId(slot) is int pan && pan != 0)
                { state.CookStoveId = pan; state.CookSlot = VittlesPanSlot; }
                else if (VittlesCompat.TryGetSoakSlot(slot, out int soakPot, out int soakIndex))
                { state.CookStoveId = soakPot; state.CookSlot = VittlesSoakSlotBase - soakIndex; }
            }
            if (item is ShipItemSoup soup)
            {
                state.RecipeKind = 1; state.Water = soup.currentWater; state.Energy = soup.currentEnergy;
                state.UncookedEnergy = soup.currentUncookedEnergy; state.Vitamins = soup.currentVitamins;
                state.Protein = soup.currentProtein; state.SoupSpoiled = soup.currentSpoiled; state.SoupSalted = soup.currentSalted;
            }
            if (item is ShipItemKettle kettle)
            {
                state.RecipeKind = 2; state.Water = kettle.currentWater; state.TeaAmount = kettle.currentTeaAmount;
                state.CookedTeaAmount = kettle.currentCookedTeaAmount; state.TeaType = (int)kettle.currentTeaType;
            }
            if (item is ShipItemStove stove) { state.HasStove = true; state.StoveHeat = stove.GetHeat(); }
            if (fuel != null)
            {
                state.HasFuel = true;
                state.FuelLit = IsFuelLit(fuel);
                state.FuelInserted = fuel.inserted;
                var trigger = FuelTriggerRef != null ? FuelTriggerRef(fuel) : Read<StoveFuelTrigger>(fuel, "fuelTrigger");
                if (trigger != null) state.FuelStoveId = Id(trigger.GetComponentInParent<ShipItemStove>());
            }
            if (item is ShipItemPipe pipe)
            {
                state.HasPipe = true;
                state.PipeHeat = PipeHeatRef != null ? PipeHeatRef(pipe) : Read<float>(pipe, "currentHeat");
            }
            if (!mugResolved && mug == null && item != null) mug = item.GetComponent<Mug>();
            if (mug != null)
            {
                state.HasMug = true;
                state.MugHeat = MugHeatRef != null ? MugHeatRef(mug) : Read<float>(mug, "currentHeat");
            }
            CaptureInstruments(item, state);
            state.Hammock = HangingHammocksCompat.Capture(item);
            state.Vittles = VittlesCompat.CaptureState(item, instanceId, previousVittles);
            state.OvenDoor = BetterStovesDoorCompat.Capture(item);
        }
        internal static void Apply(ShipItem item, ItemDetails state, StoveBindings? targets = null)
        {
            if (state == null || item == null) return;
            HangingHammocksCompat.Apply(item, state.Hammock);
            Pending.Remove(item);
            var food = item.GetComponent<FoodState>();
            if (state.HasFood && food != null)
            {
                food.dried = state.Dried; food.smoked = state.Smoked; food.salted = state.Salted;
                food.spoiled = state.Spoiled; food.inWater = state.InWater;
            }
            var cook = item.GetComponent<CookableFood>();
            if (state.HasCookable && cook != null)
            {
                SetCookHeat(cook, state.CookHeat);
                if (!ApplyCookBinding(item, cook, state.CookStoveId, state.CookSlot, targets)) Pending[item] = state;
                // The base material updater assumes food-specific renderer fields exist.
                if (cook.GetType() == typeof(CookableFood)) cook.UpdateMaterial();
            }
            if (item is ShipItemSoup soup && state.RecipeKind == 1)
            {
                soup.currentWater = state.Water; soup.currentEnergy = state.Energy; soup.currentUncookedEnergy = state.UncookedEnergy;
                soup.currentVitamins = state.Vitamins; soup.currentProtein = state.Protein;
                soup.currentSpoiled = state.SoupSpoiled; soup.currentSalted = state.SoupSalted;
            }
            if (item is ShipItemKettle kettle && state.RecipeKind == 2)
            {
                kettle.currentWater = state.Water; kettle.currentTeaAmount = state.TeaAmount;
                kettle.currentCookedTeaAmount = state.CookedTeaAmount; kettle.currentTeaType = (LiquidType)state.TeaType;
            }
            if (state.HasStove && item is ShipItemStove stove) SetStoveHeat(stove, state.StoveHeat);
            if (!ApplyFuelBinding(item, state, targets)) Pending[item] = state;
            if (state.HasPipe && item is ShipItemPipe pipe)
            {
                Set(pipe, "currentHeat", state.PipeHeat);
                var renderer = Read<Renderer>(pipe, "tobaccoGraphics");
                if (renderer != null) renderer.gameObject.SetActive(pipe.health > 0f);
            }
            if (state.HasMug)
                ApplyMugHeat(item, state.MugHeat);
            VittlesCompat.ApplyState(item, state.Vittles);
            BetterStovesDoorCompat.Apply(item, state.OvenDoor);
            ApplyInstruments(item, state);
            try { item.UpdateLookText(); }
            catch (Exception) { }
            if (food != null)
            {
                try { FoodLookText?.Invoke(food, null); }
                catch (Exception) { }
            }
            // An item created in this frame (SpawnObject) has an ItemRigidbody whose Start has not run:
            // UpdateMass throws there, which used to abort the item's first state — it stayed at its
            // spawn pose under local physics. Its own Start sets the mass a frame later.
            if (item.itemRigidbodyC != null)
            {
                try { item.itemRigidbodyC.UpdateMass(); }
                catch (NullReferenceException) { }
            }
        }
        internal static void ApplyOperation(ShipItem item, ItemDetails state, ItemOperationChange change)
        {
            if (change.Has(ItemOperationFields.Smoked | ItemOperationFields.Salted | ItemOperationFields.InWater) &&
                item.GetComponent<FoodState>() is FoodState food)
            {
                food.smoked = state.Smoked;
                food.salted = state.Salted;
                food.inWater = state.InWater;
                FoodLookText?.Invoke(food, null);
            }
            if (change.Has(ItemOperationFields.CookBinding) && item.GetComponent<CookableFood>() is CookableFood cook)
            {
                if (!ApplyCookBinding(item, cook, state.CookStoveId, state.CookSlot))
                    throw new InvalidOperationException("Cook binding remains pending");
                if (cook.GetType() == typeof(CookableFood)) cook.UpdateMaterial();
            }
            if (change.Has(ItemOperationFields.Water | ItemOperationFields.Energy | ItemOperationFields.UncookedEnergy |
                ItemOperationFields.Vitamins | ItemOperationFields.Protein | ItemOperationFields.SoupSalted |
                ItemOperationFields.SoupDrink | ItemOperationFields.SoupIngredient) && item is ShipItemSoup soup)
            {
                soup.currentWater = state.Water;
                soup.currentEnergy = state.Energy;
                soup.currentUncookedEnergy = state.UncookedEnergy;
                soup.currentVitamins = state.Vitamins;
                soup.currentProtein = state.Protein;
                soup.currentSpoiled = state.SoupSpoiled;
                soup.currentSalted = state.SoupSalted;
            }
            if (change.Has(ItemOperationFields.Water | ItemOperationFields.TeaAmount | ItemOperationFields.CookedTeaAmount |
                ItemOperationFields.TeaType) && item is ShipItemKettle kettle)
            {
                kettle.currentWater = state.Water;
                kettle.currentTeaAmount = state.TeaAmount;
                kettle.currentCookedTeaAmount = state.CookedTeaAmount;
                kettle.currentTeaType = (LiquidType)state.TeaType;
            }
            if (change.Has(ItemOperationFields.FuelLit | ItemOperationFields.FuelInserted | ItemOperationFields.FuelStove) &&
                !ApplyFuelBinding(item, state))
                throw new InvalidOperationException("Fuel binding remains pending");
            if (change.Has(ItemOperationFields.TotemSpent)) ApplyInstruments(item, state);
            if (change.Has(ItemOperationFields.MugHeat) && state.HasMug)
                ApplyMugHeat(item, state.MugHeat);
            item.UpdateLookText();
            if (item.itemRigidbodyC != null)
            {
                try { item.itemRigidbodyC.UpdateMass(); }
                catch (NullReferenceException) { }
            }
        }

        /// <summary>
        /// Host side of the world-owned item contract (drop and non-interactive holder reports):
        /// overwrites only the fields owned by the host's world simulation on <paramref name="incoming"/>
        /// straight from cached components without allocating a temporary <see cref="ItemDetails"/>,
        /// and returns the authoritative <c>health</c> (preserving burning lamp/fuel health).
        /// </summary>
        internal static float PreserveWorldOwned(
            ShipItem item,
            ItemDetails incoming,
            float incomingHealth,
            FoodState food,
            CookableFood cook,
            StoveFuel fuel,
            Mug mug,
            bool mugResolved,
            bool captureModPayloads = true,
            int instanceId = 0)
        {
            if (item == null || incoming == null) return incomingHealth;
            if (captureModPayloads)
            {
                incoming.Vittles = VittlesCompat.CaptureState(item, instanceId, incoming.Vittles);
                incoming.OvenDoor = BetterStovesDoorCompat.Capture(item);
            }
            if (incoming.HasFood && food != null)
            {
                incoming.Dried = food.dried;
                incoming.Spoiled = food.spoiled;
            }
            if (incoming.HasCookable && cook != null)
                incoming.CookHeat = cook.GetCurrentHeat();
            if (incoming.HasStove && item is ShipItemStove stove)
                incoming.StoveHeat = stove.GetHeat();
            if (!mugResolved && mug == null) mug = item.GetComponent<Mug>();
            if (incoming.HasMug && mug != null)
                incoming.MugHeat = MugHeatRef != null ? MugHeatRef(mug) : Read<float>(mug, "currentHeat");
            if (incoming.RecipeKind == 1 && item is ShipItemSoup soup)
            {
                incoming.SoupSpoiled = ItemDetails.ScaleSoupSpoiled(
                    soup.currentSpoiled,
                    soup.currentEnergy + soup.currentUncookedEnergy,
                    incoming.Energy + incoming.UncookedEnergy);
            }
            if (item is ShipItemLight light && LightSync.IsOn(light)) return item.health;
            if (IsFuelLit(fuel)) return item.health;
            return incomingHealth;
        }

        /// <summary>
        /// Client side of the world-owned item contract (echo of the local hand's own <c>SendHolderReport</c>):
        /// applies only the host-world-owned fields onto the locally held item so fresher hand-owned scalars
        /// (<c>Amount</c>, non-burning <c>Health</c>, liquid/tobacco levels) are not rolled back by one RTT.
        /// </summary>
        internal static void ApplyWorldOwned(
            ShipItem item,
            ItemDetails state,
            float health,
            bool lightOn,
            FoodState food,
            CookableFood cook,
            StoveFuel fuel,
            Mug mug,
            bool mugResolved)
        {
            if (item == null || state == null) return;
            if (food != null && state.HasFood)
            {
                bool foodChanged = !food.dried.Equals(state.Dried) || !food.spoiled.Equals(state.Spoiled);
                food.dried = state.Dried;
                food.spoiled = state.Spoiled;
                if (foodChanged) FoodLookText?.Invoke(food, null);
            }
            if (cook != null && state.HasCookable)
                SetCookHeat(cook, state.CookHeat);
            if (state.HasStove && item is ShipItemStove stove)
                SetStoveHeat(stove, state.StoveHeat);
            if (state.HasMug)
            {
                if (!mugResolved && mug == null) mug = item.GetComponent<Mug>();
                ApplyMugHeat(item, mug, state.MugHeat);
            }
            VittlesCompat.ApplyState(item, state.Vittles);
            BetterStovesDoorCompat.Apply(item, state.OvenDoor);
            if (item is ShipItemSoup soup && state.RecipeKind == 1)
                soup.currentSpoiled = state.SoupSpoiled;
            if (item is ShipItemLight light && LightSync.IsOn(light))
            {
                if (!lightOn && health <= 0f) LightSync.ApplyState(light, false, health);
                else if (lightOn) light.health = health;
            }
            else if (fuel != null && state.HasFuel && state.FuelLit)
            {
                item.health = health;
            }
        }

        internal static void ApplyMugHeat(ShipItem item, float rawHeat)
            => ApplyMugHeat(item, item != null ? item.GetComponent<Mug>() : null, rawHeat);

        internal static void ApplyMugHeat(ShipItem item, Mug mug, float rawHeat)
        {
            if (item == null || mug == null) return;
            float heat = (float.IsNaN(rawHeat) || float.IsInfinity(rawHeat) || item.health <= 0f)
                ? 0f : Mathf.Clamp(rawHeat, 0f, 2f);
            mug.SetHeat(heat);
        }

        internal static void ClearCookBinding(ShipItem item)
        {
            var cook = item.GetComponent<CookableFood>();
            if (cook != null) ApplyCookBinding(item, cook, 0, -1);
        }
        internal static StoveCookTrigger FindCookSlot(int id, int slot)
        {
            if (slot == VittlesPanSlot) return VittlesCompat.FindPan(id);
            if (slot <= VittlesSoakSlotBase) return VittlesCompat.FindSoakSlot(id, VittlesSoakSlotBase - slot);
            var stove = FindStove(id);
            return stove != null && stove.slots != null && slot >= 0 && slot < stove.slots.Length
                ? stove.slots[slot] : null;
        }

        private static StoveFuelTrigger NativeFuelTrigger(ShipItemStove stove) => stove == null ? null :
            StoveFuelTriggerRef != null ? StoveFuelTriggerRef(stove) : Read<StoveFuelTrigger>(stove, "fuelTrigger");

        internal static bool MatchesFuelSocket(ShipItemStove stove, Vector3 localPosition)
        {
            var trigger = NativeFuelTrigger(stove);
            return trigger != null && DedicatedItemPolicy.DeckPositionMatches(
                (trigger.transform.localPosition - localPosition).sqrMagnitude);
        }

        private static StoveFuelTrigger FindFuelTrigger(int id)
        {
            var stove = FindStove(id);
            return stove != null ? stove.GetComponentInChildren<StoveFuelTrigger>(true) : null;
        }

        // A wood prefab or proximity to a stove is not a binding. Check the exact
        // native trigger and the actual child installed by StoveFuelTrigger.InsertFuel.
        internal static bool TryGetBoundFuelStove(ShipItem item, out ShipItemStove stove)
        {
            stove = null;
            if (!(item is ShipItemStoveFuel)) return false;
            var fuel = item.GetComponent<StoveFuel>();
            if (fuel == null || !fuel.inserted) return false;
            var trigger = FuelTriggerRef != null ? FuelTriggerRef(fuel) : Read<StoveFuelTrigger>(fuel, "fuelTrigger");
            Transform parent = item.transform.parent;
            if (parent == null || trigger == null || trigger.transform.parent != parent) return false;
            var candidate = parent.GetComponent<ShipItemStove>();
            if (candidate == null || NativeFuelTrigger(candidate) != trigger) return false;
            stove = candidate;
            return true;
        }

        internal static bool HasActiveStoveFire(ShipItemStove stove)
        {
            if (stove == null) return false;
            if (stove.GetHeat() > 0.01f) return true;
            var trigger = NativeFuelTrigger(stove);
            return trigger != null && (TriggerCurrentFuelRef != null
                ? TriggerCurrentFuelRef(trigger) : Read<int>(trigger, "currentFuel")) > 0;
        }

        private static bool ApplyCookBinding(ShipItem item, CookableFood cook, int stoveId, int slotIndex, StoveBindings? targets = null)
        {
            var previous = cook.GetCurrentCookTrigger();
            var target = targets.HasValue ? targets.Value.Cook : FindCookSlot(stoveId, slotIndex);
            // Missing target is loading, not evidence that the cookable was removed.
            if (stoveId != 0 && target == null) return false;
            if (previous != null && previous.currentFood == cook) previous.currentFood = null;
            Set(cook, "currentTrigger", target);
            if (target != null)
            {
                target.currentFood = cook;
                if (slotIndex <= VittlesSoakSlotBase) VittlesCompat.StandInSoakSlot(target, item, stoveId);
            }
            var body = item.GetItemRigidbody();
            if (body != null) { body.inStove = target != null; body.disableCol = target != null; if (target != null) body.attached = true; }
            return true;
        }
        private static bool ApplyFuelBinding(ShipItem item, ItemDetails state, StoveBindings? targets = null)
        {
            var fuel = item.GetComponent<StoveFuel>();
            if (!state.HasFuel || fuel == null) return true;
            var old = Read<StoveFuelTrigger>(fuel, "fuelTrigger");
            var target = state.FuelInserted
                ? (targets.HasValue ? targets.Value.Fuel : FindFuelTrigger(state.FuelStoveId))
                : null;
            if (state.FuelInserted && state.FuelStoveId != 0 && target == null) return false;
            var cook = target != null ? Read<StoveCookTrigger>(target, "cookTrigger") : null;
            bool inserted = target != null;
            bool membershipChanged = fuel.inserted != inserted || old != target;
            fuel.inserted = inserted;
            // Native fuel.Update dereferences both triggers when lit.
            Set(fuel, "lit", inserted && cook != null && state.FuelLit);
            Set(fuel, "fuelTrigger", target);
            Set(fuel, "cookTrigger", cook);
            PlaceFuel(item, target);
            if (membershipChanged)
            {
                RebuildFuelCount(old);
                if (target != old) RebuildFuelCount(target);
            }
            return true;
        }
        internal static bool InStove(ShipItem item)
        {
            if (item == null) return false;
            var parent = item.transform.parent;
            return parent != null && parent != item.currentActualBoat && parent.GetComponent<ShipItemStove>() != null;
        }
        // The rest of vanilla StoveFuelTrigger.InsertFuel: the log leaves physics and sits inside the
        // stove as its child. Without it the burning log stays a loose item that can be picked up, on
        // every machine except the one where it was inserted.
        private static void PlaceFuel(ShipItem item, StoveFuelTrigger target)
        {
            var proxy = item.GetItemRigidbody();
            if (target != null)
            {
                Transform stove = target.transform.parent;
                if (proxy != null)
                {
                    if (!proxy.inStove || proxy.gameObject.activeSelf)
                    {
                        proxy.inStove = true;
                        var boatMass = item.currentActualBoat != null && item.currentActualBoat.parent != null
                            ? item.currentActualBoat.parent.GetComponent<BoatMass>() : null;
                        if (boatMass != null) boatMass.RemoveItem(proxy);
                        if (proxy.gameObject.activeSelf) proxy.gameObject.SetActive(false);
                    }
                }
                ItemSync.SetRootCollider(item, false);
                item.forceDisableRedOutline = true;
                if (item.transform.parent == stove) return;
                item.transform.parent = stove;
                item.transform.localPosition = target.transform.localPosition;
                return;
            }
            if (!InStove(item)) return;
            if (proxy != null)
            {
                proxy.inStove = false;
                proxy.gameObject.SetActive(true);
            }
            ItemSync.SetRootCollider(item, true);
            item.forceDisableRedOutline = false;
            Transform home = item.currentActualBoat != null ? item.currentActualBoat
                : FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null;
            item.transform.parent = home;
        }
        // The game raises a kettle's boil sound inside Cook, which a client does not run; the
        // kettle's own Update only fades it. Same condition and rate as CookableFoodKettle.Cook
        // for one burning log.
        internal static void BoilSound(CookableFoodKettle cook)
        {
            var slot = cook.GetCurrentCookTrigger();
            if (slot == null || slot.stove == null || cook.GetCurrentHeat() < 1f) return;
            var kettle = CookKettleRef != null ? CookKettleRef(cook) : Read<ShipItemKettle>(cook, "kettle");
            if (kettle == null || kettle.currentWater <= 0f) return;
            var fire = StoveFuelTriggerRef != null ? StoveFuelTriggerRef(slot.stove) : Read<StoveFuelTrigger>(slot.stove, "fuelTrigger");
            bool heating = slot.stove.GetHeat() > 0.001f ||
                (fire != null && (TriggerCurrentFuelRef != null ? TriggerCurrentFuelRef(fire) : Read<int>(fire, "currentFuel")) > 0);
            if (!heating) return;
            var audio = CookBoilAudioRef != null ? CookBoilAudioRef(cook) : Read<AudioSource>(cook, "boilAudio");
            if (audio == null) return;
            if (!audio.enabled) { audio.enabled = true; audio.Play(); }
            audio.volume = Mathf.Min(1f, audio.volume + Time.deltaTime * 0.22f);
        }
        private static void RebuildFuelCount(StoveFuelTrigger trigger)
        {
            if (trigger == null) return;
            int count = 0;
            foreach (var fuel in UnityEngine.Object.FindObjectsOfType<StoveFuel>())
                if (fuel != null && fuel.inserted && Read<StoveFuelTrigger>(fuel, "fuelTrigger") == trigger) count++;
            if (Read<int>(trigger, "currentFuel") == count) return;
            Set(trigger, "currentFuel", count);
            // The game writes the stove's look text only from its own insertion and burn-out.
            var stove = trigger.transform.parent != null ? trigger.transform.parent.GetComponent<ShipItemStove>() : null;
            if (stove != null) stove.description = count == 0 ? "" : count + " / " + Read<int>(trigger, "maxFuel");
        }
        private static ShipItemStove FindStove(int id)
        {
            if (id == 0) return null;
            var tracked = ItemSync.Instance?.FindTrackedStove(id);
            if (tracked != null) return tracked;

            // A stove can appear before ItemSync rebuilds its index, or be absent from the shared set.
            if (_stoveLookupFrame != Time.frameCount)
            {
                _stoveLookupFrame = Time.frameCount;
                SceneStoves.Clear();
                ShipItemRegistry.Snapshot(StoveLookupItems);
                foreach (var item in StoveLookupItems)
                    if (item is ShipItemStove stove && stove != null) SceneStoves[Id(stove)] = stove;
                StoveLookupItems.Clear();
            }
            return SceneStoves.TryGetValue(id, out var found) && found != null && found.gameObject.activeInHierarchy &&
                Id(found) == id ? found : null;
        }
    }
}
