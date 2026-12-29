using System;

namespace SailwindCoop.Net
{
    // Native ShipItemSoup.DrinkOrSpill(false), Steam 27491577. Keep frame slices:
    // vanilla scales the remaining spoilage once per frame, not once per drink.
    internal static class NativeSoupSlice
    {
        internal const int MaxFrames = 256;
        internal const float MaxSeconds = .5f;
        internal static bool IsPot(int prefab) => prefab == 156 || prefab == 157;
        internal static bool ValidFrames(float[] frames)
        {
            if (frames == null || frames.Length == 0 || frames.Length > MaxFrames) return false;
            float total = 0;
            foreach (float dt in frames) { if (!(dt > 0 && dt <= MaxSeconds)) return false; total += dt; }
            return total <= MaxSeconds;
        }

        internal static bool ValidRecipe(float water, float cooked, float[] x)
        {
            if (!(water >= 0 && water <= 10000) || !Nutrient(cooked) || x?.Length != 5) return false;
            // currentSpoiled can legitimately become negative under the native drain formula.
            return Nutrient(x[0]) && x[1] >= -1000000 && x[1] <= 1000000 &&
                Nutrient(x[2]) && Nutrient(x[3]) && Nutrient(x[4]);
        }

        private static bool Nutrient(float v) => v >= 0 && v <= 1000000;
        private static float Clamp(float x, float a, float b) => Math.Max(a, Math.Min(b, x));
        private static float Lerp(float a, float b, float t) => a + (b - a) * Clamp(t, 0, 1);

        internal static bool Drain(ref float water, ref float cooked, float[] extra, ConsumeVitals before,
            float[] frames, out ConsumeVitals after, GalleyPotProfile? galley = null)
        {
            after = default;
            if (!ValidFrames(frames) || !ValidRecipe(water, cooked, extra) || water <= 0 || !before.IsValid) return false;
            float food = before.Food, hydration = before.Water, vitamins = before.Vitamins, protein = before.Protein, alcohol = before.Alcohol;
            foreach (float dt in frames)
            {
                if (water <= 0) break;
                float sip = Math.Min(water, 2f * dt);
                bool last = sip == water;
                float energy = cooked / water * sip;
                float raw = extra[0] / water * sip;
                float v = extra[3] / water * sip;
                float p = extra[4] / water * sip;
                float oldWater = water, taken = sip, oldSpoil = extra[1];
                float nativeEnergy = energy, nativeV = v, nativeP = p;
                // BetterStoves 1.0.20 SoupSpoilFix.Before compensates the vanilla subtraction for this frame.
                if (galley.HasValue && oldSpoil > 0f && energy + raw < .95f)
                    extra[1] = oldSpoil * (1f - sip / water) / (1f - (energy + raw));
                water -= sip; cooked -= energy; extra[0] -= raw; extra[3] -= v; extra[4] -= p;
                extra[1] -= (energy + raw) * extra[1]; // vanilla, not a division by current total
                float remainingEnergy = cooked + extra[0];
                float bonus = Lerp(1f, 1.25f, remainingEnergy == 0 ? 0 : cooked / remainingEnergy);
                float spoiled = remainingEnergy == 0 ? 0 : extra[1] / remainingEnergy;
                if (spoiled > .9f)
                {
                    float t = Clamp((spoiled - .9f) / (1f - .9f), 0, 1);
                    energy = Lerp(energy, -3f * energy, t);
                    p = Lerp(p, 0, t); v = Lerp(v, 0, t);
                    sip = Lerp(0, -energy, t);
                }
                // Native effects above use post-drain fields, including rounding at the last sip.
                // Discard only sub-ulp nutrient residue after the vessel is dry.
                if (last) { cooked = 0; extra[0] = 0; extra[3] = 0; extra[4] = 0; }
                hydration = Clamp(hydration + 10f * sip, 0, 100);
                food = Clamp(food + energy * 1.5f * bonus, 0, 100);
                vitamins = Clamp(vitamins + v * bonus, .01f, 100);
                protein = Clamp(protein + p * bonus, .01f, 100);
                if (galley is GalleyPotProfile profile)
                {
                    if (oldSpoil > 0) extra[1] = oldSpoil * Clamp(water / oldWater, 0, 1);
                    float corrected = remainingEnergy == 0 ? 0 : extra[1] / remainingEnergy;
                    if (profile.Mode == 1)
                    {
                        alcohol = Clamp(alcohol + profile.AlcoholPerWater * taken * (1f - profile.Done), 0, 100);
                        if (corrected <= .9f)
                        {
                            if (profile.DrinkFraction * oldWater > .01f)
                                hydration = Clamp(hydration + profile.MeanHydrationDelta * Clamp(profile.DrinkFraction, 0, 1) * taken, 0, 100);
                            food = Clamp(food + nativeEnergy * 1.5f * profile.DishExtra, 0, 100);
                            vitamins = Clamp(vitamins + nativeV * profile.DishExtra, .01f, 100);
                            protein = Clamp(protein + nativeP * profile.DishExtra, .01f, 100);
                        }
                    }
                    if (profile.Mode >= 2)
                    {
                        hydration = Clamp(hydration - 2f * taken, 0, 100);
                        alcohol = Clamp(alcohol + 4.5f * taken, 0, 100);
                        if (profile.Mode == 3) vitamins = Clamp(vitamins + taken, .01f, 100);
                        if (water < .001f) { water = 0f; extra[2] = 0f; }
                    }
                }
            }
            after = new ConsumeVitals(food, hydration, before.Sleep, protein, vitamins, alcohol);
            return after.IsValid && ValidRecipe(water, cooked, extra);
        }

        internal static void CopyRecipe(ItemDetails d, ItemDetails other)
        {
            if (d == null || other?.RecipeKind != 1) return;
            d.RecipeKind = 1; d.Energy = other.Energy; d.Water = other.Water;
            d.UncookedEnergy = other.UncookedEnergy; d.SoupSpoiled = other.SoupSpoiled;
            d.SoupSalted = other.SoupSalted; d.Vitamins = other.Vitamins; d.Protein = other.Protein;
        }

        internal static void CopyRecipe(ItemDetails d, float amount, float health, float[] extra)
        {
            if (d == null || extra?.Length != 5) return;
            d.RecipeKind = 1; d.Energy = amount; d.Water = health; d.UncookedEnergy = extra[0];
            d.SoupSpoiled = extra[1]; d.SoupSalted = extra[2]; d.Vitamins = extra[3]; d.Protein = extra[4];
        }
    }

    // Queue only real native slices, including input while one commit is outstanding.
    // Retry tails can use newly acknowledged item state without predicting revisions.
    internal sealed class NativeSoupFrameBatch
    {
        private const float SubmitSeconds = .20f;
        private const float MaxQueuedSeconds = 2 * NativeSoupSlice.MaxSeconds;
        private readonly float[] _frames = new float[2 * NativeSoupSlice.MaxFrames];
        private int _head, _count;
        private double _duration;

        internal bool HasFrames => _count != 0;
        internal bool ShouldFlush(bool inputContinues) => HasFrames &&
            (!inputContinues || _count >= NativeSoupSlice.MaxFrames || _duration >= SubmitSeconds);

        internal bool TryAppend(float dt)
        {
            if (!(dt > 0 && dt <= NativeSoupSlice.MaxSeconds) ||
                _count == _frames.Length || _duration + dt > MaxQueuedSeconds) return false;
            _frames[(_head + _count++) % _frames.Length] = dt;
            _duration += dt;
            return true;
        }

        internal float[] Peek()
        {
            int length = 0;
            float seconds = 0;
            while (length < _count && length < NativeSoupSlice.MaxFrames)
            {
                float next = seconds + _frames[(_head + length) % _frames.Length];
                if (next > NativeSoupSlice.MaxSeconds) break;
                seconds = next; length++;
            }
            var frames = new float[length];
            for (int i = 0; i < length; i++) frames[i] = _frames[(_head + i) % _frames.Length];
            return frames;
        }

        internal void Remove(int count)
        {
            for (int i = 0; i < count; i++) _duration -= _frames[(_head + i) % _frames.Length];
            _head = (_head + count) % _frames.Length;
            _count -= count;
            if (_count == 0) Clear();
        }

        internal void Clear() { _head = _count = 0; _duration = 0; }
    }
}
