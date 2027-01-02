using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Steam 27491577: native EatFood/Drink IL and the PrefabsDirectory food
    // coefficients from the unmodified 1.0.4 assets. No rule for components
    // that run another effect outside the explicitly identified vanilla item types (e.g. mod items).
    internal static class NativeConsumptionRules
    {
        internal readonly struct FoodRecipe
        {
            internal readonly float Energy, RawMultiplier, Protein, Vitamins;
            internal FoodRecipe(float energy, float rawMultiplier, float protein, float vitamins)
            { Energy = energy; RawMultiplier = rawMultiplier; Protein = protein; Vitamins = vitamins; }
        }

        private static readonly Dictionary<int, FoodRecipe> Foods = new Dictionary<int, FoodRecipe>
        {
            [31] = new FoodRecipe(15f, 0.66f, 12f, 0f),
            [32] = new FoodRecipe(12f, 0.66f, 9f, 1f),
            [33] = new FoodRecipe(19f, 0.66f, 16f, 0f),
            [34] = new FoodRecipe(32f, 0.66f, 26f, 0f),
            [35] = new FoodRecipe(18f, 0.66f, 12f, 0f),
            [36] = new FoodRecipe(13f, 0.66f, 9f, 0f),
            [37] = new FoodRecipe(15f, 0.66f, 9f, 0f),
            [38] = new FoodRecipe(12f, 0.66f, 9f, 0f),
            [39] = new FoodRecipe(40f, 0.22f, 30f, 0f),
            [41] = new FoodRecipe(22f, 0.65f, 11f, 0f),
            [42] = new FoodRecipe(9f, 0.88f, 0f, 2f),
            [43] = new FoodRecipe(18f, 0.96f, 0f, 0f),
            [44] = new FoodRecipe(11f, 0.88f, 1f, 2f),
            [45] = new FoodRecipe(4.75f, 0.69f, 4f, 0f),
            [46] = new FoodRecipe(14f, 0.66f, 10f, 0f),
            [48] = new FoodRecipe(6f, .88f, 2f, 3f),
            [49] = new FoodRecipe(28f, 0.88f, 2f, 1f),
            [50] = new FoodRecipe(9f, 0.96f, 0f, 0f),
            [51] = new FoodRecipe(12f, 0.88f, 6f, 0f),
            [52] = new FoodRecipe(25f, 0.94f, 10f, 0f),
            [53] = new FoodRecipe(21f, 0.94f, 12f, 0f),
            [54] = new FoodRecipe(50f, 0.22f, 40f, 0f),
            [140] = new FoodRecipe(28f, 0.69f, 22f, 1f),
            [141] = new FoodRecipe(16f, 0.69f, 12f, 0f),
            [142] = new FoodRecipe(19f, 0.69f, 13f, 0f),
            [143] = new FoodRecipe(10f, 0.94f, 0f, 0f),
            [144] = new FoodRecipe(12f, 0.88f, 4f, 3f),
            [145] = new FoodRecipe(9f, 0.88f, 3f, 2f),
            [146] = new FoodRecipe(7f, 0.88f, 3f, 4f),
            [147] = new FoodRecipe(26f, 0.94f, 0f, 8f),
            [148] = new FoodRecipe(19f, 0.69f, 12f, 0f),
            [149] = new FoodRecipe(10f, 0.94f, 1f, 2f),
            [150] = new FoodRecipe(6f, 0.94f, 1f, 2f),
            [151] = new FoodRecipe(5f, 0.94f, 1f, 2f),
            [152] = new FoodRecipe(18f, 0.33f, 0f, 0f),
            [153] = new FoodRecipe(22f, 0.33f, 0f, 0f),
            [154] = new FoodRecipe(30f, 0.22f, 24f, 0f),
            [155] = new FoodRecipe(12f, 0.94f, 0f, 0f),
            [342] = new FoodRecipe(3f, 0.96f, 0f, 0f),
            [343] = new FoodRecipe(10f, 0.11f, 8f, 0f),
            [344] = new FoodRecipe(5.5f, 0.33f, 0f, 0f),
            [345] = new FoodRecipe(4.5f, 0.33f, 0f, 0f),
            [346] = new FoodRecipe(1f, 0.94f, 0.15f, 0.3f),
            [347] = new FoodRecipe(1f, 0.94f, 0.2f, 0.4f),
            [348] = new FoodRecipe(7f, 0.69f, 5.5f, 0.25f),
            [349] = new FoodRecipe(5.2f, 0.94f, 0f, 1.6f),
            [350] = new FoodRecipe(2.5f, 0.94f, 0.25f, 0.5f),
            [351] = new FoodRecipe(5f, 0.69f, 4f, 0f),
            [352] = new FoodRecipe(4f, 0.69f, 3f, 0.33f),
            [353] = new FoodRecipe(4f, 0.69f, 3f, 0f),
            [354] = new FoodRecipe(8f, 0.69f, 6.5f, 0f),
            [355] = new FoodRecipe(4.5f, 0.69f, 3f, 0f),
            [356] = new FoodRecipe(3.25f, 0.69f, 2.25f, 0f),
            [357] = new FoodRecipe(5f, 0.69f, 3f, 0f),
            [358] = new FoodRecipe(3f, 0.69f, 2.25f, 0f),
            [359] = new FoodRecipe(10f, 0.22f, 7.5f, 0f),
            [360] = new FoodRecipe(12.5f, 0.22f, 10f, 0f),
            [361] = new FoodRecipe(5.5f, 0.65f, 0f, 0f),
            [362] = new FoodRecipe(6.3f, 0.69f, 0f, 0f),
            [363] = new FoodRecipe(3f, 0.96f, 0f, 0f),
            [364] = new FoodRecipe(2.2f, 0.88f, 0f, 0f),
            [365] = new FoodRecipe(4.75f, 0.69f, 0f, 0f),
            [366] = new FoodRecipe(3.5f, 0.69f, 0f, 0f),
            [367] = new FoodRecipe(3f, 0.96f, 0f, 0f),
            [368] = new FoodRecipe(6.25f, 0.94f, 0f, 0f),
            [369] = new FoodRecipe(5.25f, 0.94f, 0f, 0f),
        };

        private const float MaxCookAmount = 2.2f; // CookableFood.Cook clamps burnt food item.amount at 2.2f.

        private static readonly HashSet<int> Bottles = new HashSet<int>
        { 10, 11, 12, 13, 40, 55, 56, 57, 58, 59, 70, 100, 101, 102, 103, 206, 228 };

        internal static bool TryFood(int prefab, out FoodRecipe recipe) => Foods.TryGetValue(prefab, out recipe);

        // Route by the pinned prefab before validating the component, custody or
        // coefficients. A refusal still belongs to the one durable path.
        internal static bool ClaimsEatFood(bool native, bool complete, int prefab) =>
            native && (prefab != 48 || complete) && Foods.ContainsKey(prefab);
        internal static bool IsBottle(int prefab) => Bottles.Contains(prefab);
        internal static bool IsLiquid(float amount) => amount >= 1 && amount <= 13 && amount == (int)amount;

        internal static bool TrySettle(NativeConsumptionWire.Request request, Guid actor, ItemRecord source,
            out ItemRecord item, out ConsumeVitals vitals, byte elixirRoll = 0)
            => TrySettle(request, actor, source, out item, out vitals, out _, elixirRoll);

        private static bool Fail(out string target, string reason) { target = reason; return false; }

        internal static bool TrySettle(NativeConsumptionWire.Request request, Guid actor, ItemRecord source,
            out ItemRecord item, out ConsumeVitals vitals, out string refusalReason, byte elixirRoll = 0)
        {
            item = null; vitals = default; refusalReason = null;
            if (source == null) return Fail(out refusalReason, "missing-item");
            if (actor == Guid.Empty) return Fail(out refusalReason, "empty-actor");
            if (source.ItemId != request.Item) return Fail(out refusalReason, "id-mismatch");
            if (source.ItemRevision != request.Revision) return Fail(out refusalReason, $"rev-mismatch(srv={source.ItemRevision},req={request.Revision})");
            if (source.ItemRevision == uint.MaxValue || source.LifecycleRevision == 0 || source.LifecycleRevision == uint.MaxValue) return Fail(out refusalReason, "rev-bounds");
            if (source.Placement != ItemPlacementKind.PlayerHand) return Fail(out refusalReason, $"not-in-hand(place={source.Placement})");
            if (source.HolderPlayerId != actor) return Fail(out refusalReason, "holder-mismatch");
            if (source.Nailed) return Fail(out refusalReason, "nailed");
            if (source.ParentItemId != 0) return Fail(out refusalReason, $"in-container(parent={source.ParentItemId})");
            if (source.MissionIndex != -1) return Fail(out refusalReason, $"mission-item({source.MissionIndex})");
            if (!source.IsSold) return Fail(out refusalReason, "unsold");
            if (source.NativeSocket != NativeSocketKind.None || source.NativeWall.HasValue) return Fail(out refusalReason, "mounted");
            if (source.ExtraValues == null || source.ExtraValues.Length < 5) return Fail(out refusalReason, "missing-extras");
            if (source.Health != request.Health) return Fail(out refusalReason, FormattableString.Invariant($"health-mismatch(srv={source.Health},req={request.Health})"));
            if (source.Amount != request.Amount) return Fail(out refusalReason, FormattableString.Invariant($"amount-mismatch(srv={source.Amount},req={request.Amount})"));
            if (!Finite(source.Health) || (request.Kind == NativeEatDrinkKind.Elixir ? source.Health != 0f : source.Health <= 0f) || source.Health > 10000f)
                return Fail(out refusalReason, FormattableString.Invariant($"invalid-health({source.Health})"));
            if (!request.Basis.IsValid) return Fail(out refusalReason, "invalid-basis");
            if (request.Kind == NativeEatDrinkKind.Elixir && source.PrefabIndex == 98 ? elixirRoll < 1 || elixirRoll > 7 : elixirRoll != 0)
                return Fail(out refusalReason, "invalid-elixir-roll");

            var before = request.Basis;
            if ((request.Kind == NativeEatDrinkKind.StrangeMushroom && source.PrefabIndex == 48 ||
                 request.Kind == NativeEatDrinkKind.Eat && source.PrefabIndex != 48) && TryFood(source.PrefabIndex, out var food))
            {
                if (!Finite(source.Amount) || source.Amount < 0f || source.Amount > MaxCookAmount)
                    return Fail(out refusalReason, FormattableString.Invariant($"invalid-cook-amount({source.Amount})"));
                if (!Finite(source.ExtraValues[2]) || !Finite(source.ExtraValues[3]))
                    return Fail(out refusalReason, "invalid-food-extras");
                float energy, protein = food.Protein, vitamins = food.Vitamins;
                if (source.Amount < 1.5f)
                    energy = Lerp(food.Energy * food.RawMultiplier, food.Energy, (source.Amount - .75f) / .25f);
                else
                {
                    float toast = (source.Amount - 1.5f) / .25f;
                    energy = Lerp(food.Energy, 0, toast);
                    protein = Lerp(protein, 0, toast);
                    vitamins = Lerp(vitamins, 0, toast);
                }
                float hydration = Lerp(0, -food.Energy, source.ExtraValues[2]);
                if (before.Water + hydration <= 0f)
                    hydration = -before.Water + Math.Min(before.Water, 2f);
                if (source.ExtraValues[3] > .9f)
                {
                    float spoiled = (source.ExtraValues[3] - .9f) / (1f - .9f);
                    energy = Lerp(energy, -3f * food.Energy, spoiled);
                    protein = Lerp(protein, 0, spoiled);
                    vitamins = Lerp(vitamins, 0, spoiled);
                    hydration += Lerp(0, -food.Energy, spoiled);
                }
                vitals = new ConsumeVitals(NativeRange(before.Food + energy * 1.5f), NativeRange(before.Water + hydration),
                    before.Sleep, NativeRange(before.Protein + protein, .01f),
                    NativeRange(before.Vitamins + vitamins, .01f), before.Alcohol);

                item = source.Clone();
                item.Health = 0f;
                item.HolderPlayerId = Guid.Empty;
                item.Placement = ItemPlacementKind.Tombstone;
                item.TombstoneReason = "NativeConsumptionV1";
                item.LifecycleRevision++;
            }
            else if (request.IsSoup && NativeSoupSlice.IsPot(source.PrefabIndex))
            {
                item = source.Clone();
                if (!NativeSoupSlice.Drain(ref item.Health, ref item.Amount, item.ExtraValues,
                    before, request.SoupFrames, out vitals, request.Kind == NativeEatDrinkKind.GalleySoup ? request.Galley : (GalleyPotProfile?)null)) { item = null; return Fail(out refusalReason, "soup-drain-failed"); }
            }
            else if (request.Kind == NativeEatDrinkKind.Drink && IsBottle(source.PrefabIndex) && IsLiquid(source.Amount))
            {
                int liquid = (int)source.Amount;
                int water = liquid == 9 ? -10 : (liquid >= 10 || liquid == 1) ? 10 : liquid >= 6 ? 8 : liquid == 2 ? 4 : 6;
                int alcohol = liquid == 9 ? 0 : (10 - water) * 3;
                int rest = liquid == 10 ? 10 : liquid == 11 ? 4 : liquid == 12 ? 6 : liquid == 13 ? -4 : 0;
                vitals = new ConsumeVitals(before.Food, NativeRange(before.Water + water),
                    NativeRange(before.Sleep + rest), before.Protein, before.Vitamins, NativeRange(before.Alcohol + alcohol));
                item = source.Clone();
                item.Health = Math.Max(0, source.Health - 1);
                if (item.Health == 0) item.Amount = 0;
            }
            else if (request.Kind == NativeEatDrinkKind.Elixir && source.Amount == 0f &&
                TryElixir(source.PrefabIndex, out var sleep, out var water, out var energy))
            {
                float f = before.Food, w = before.Water, s = before.Sleep, a = before.Alcohol;
                // Vanilla selects [0,7); persist a one-based roll (zero means no roll).
                switch (elixirRoll)
                {
                    case 1: s += 100; break;
                    case 2: s -= 100; break;
                    case 3: f += 66; w += 66; break;
                    case 4: f = 0; break;
                    case 5: a = 50; break;
                    // 6/7 are presentation effects; the stat bonus below still applies.
                }
                vitals = new ConsumeVitals(NativeRange(f + energy), NativeRange(w + water), NativeRange(s + sleep),
                    before.Protein, before.Vitamins, NativeRange(a));
                item = source.Clone();
                item.HolderPlayerId = Guid.Empty;
                item.Placement = ItemPlacementKind.Tombstone;
                item.TombstoneReason = "NativeConsumptionV1";
                item.LifecycleRevision++;
            }
            else
            {
                if (request.Kind == NativeEatDrinkKind.Drink && IsBottle(source.PrefabIndex))
                    return Fail(out refusalReason, FormattableString.Invariant($"invalid-liquid({source.Amount})"));
                if (request.Kind == NativeEatDrinkKind.Elixir && TryElixir(source.PrefabIndex, out _, out _, out _))
                    return Fail(out refusalReason, FormattableString.Invariant($"invalid-elixir-amount({source.Amount})"));
                return Fail(out refusalReason, $"unsupported-kind-prefab(kind={request.Kind},prefab={source.PrefabIndex})");
            }

            item.ItemRevision++;
            item.NativeConsumeRevision = item.ItemRevision;
            if (!vitals.IsValid) { item = null; return Fail(out refusalReason, "invalid-result-vitals"); }
            return true;
        }

        internal static float StrangeDose(float cooking) => 69f * Math.Max(0f, Math.Min((cooking - .75f) / .25f, 1f));

        // Read from the 27491577 PrefabsDirectory, not from captions or client-owned fields.
        internal static bool TryElixir(int prefab, out float sleep, out float water, out float food)
        {
            switch (prefab)
            {
                case 96: sleep = 50; water = 15; food = 15; return true;
                case 97: sleep = -50; water = 15; food = 33; return true;
                case 98: sleep = 0; water = 5; food = 0; return true;
                default: sleep = water = food = 0; return false;
            }
        }

        internal static float NativeRange(float v, float min = 0) => Math.Max(min, Math.Min(v, 100f));
        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static float Lerp(float a, float b, float t) => a + (b - a) * Math.Max(0, Math.Min(t, 1));
    }
}
