using System;
using System.Collections.Generic;
using System.Text;

namespace SailwindCoop.Sync
{
    /// <summary>Unity-free view of one TentandPlank TarpState record (filled by reflection in TentandPlankCompat).</summary>
    internal struct TarpRecordView
    {
        public int Ship;
        public string Colour;
        public bool Nailed;
        public float Wear;
        public float[] Corners;
        public float[] Turns;
    }

    /// <summary>Pure comparisons for TentandPlank tarp snapshots (kept Unity-free for RuntimeSmoke).</summary>
    internal static class TarpSnapshotMath
    {
        public const float CornerTolerance = 0.05f;   // metres
        public const float WearTolerance = 2f;        // health points; wear drifts slightly between machines
        public const float TurnDotMin = 0.999f;       // |q·q'|, so q and -q match

        public static bool FitsPayload(string payload, int maxBytes) =>
            payload == null || Encoding.UTF8.GetByteCount(payload) <= maxBytes;

        public static bool SameRecord(TarpRecordView a, TarpRecordView b)
        {
            if (a.Ship != b.Ship || a.Nailed!=b.Nailed || !string.Equals(a.Colour,b.Colour,StringComparison.Ordinal)) return false;
            if (Math.Abs(a.Wear - b.Wear) > WearTolerance) return false;
            if (a.Corners == null || b.Corners == null || a.Corners.Length != b.Corners.Length) return false;
            for (int i = 0; i < a.Corners.Length; i++)
                if (!(Math.Abs(a.Corners[i] - b.Corners[i]) <= CornerTolerance)) return false;
            if (a.Turns == null || b.Turns == null || a.Turns.Length != b.Turns.Length || a.Turns.Length % 4 != 0) return false;
            for (int q = 0; q < a.Turns.Length; q += 4)
            {
                float dot = a.Turns[q] * b.Turns[q] + a.Turns[q + 1] * b.Turns[q + 1] +
                            a.Turns[q + 2] * b.Turns[q + 2] + a.Turns[q + 3] * b.Turns[q + 3];
                if (!(Math.Abs(dot) >= TurnDotMin)) return false;
            }
            return true;
        }

        /// <summary>Order-free set equality within tolerance (each record matched once).</summary>
        public static bool SameSet(IList<TarpRecordView> a, IList<TarpRecordView> b)
        {
            int na = a?.Count ?? 0, nb = b?.Count ?? 0;
            if (na != nb) return false;
            if (na == 0) return true;
            var used = new bool[nb];
            for (int i = 0; i < na; i++)
            {
                bool matched = false;
                for (int j = 0; j < nb; j++)
                {
                    if (used[j] || !SameRecord(a[i], b[j])) continue;
                    used[j] = matched = true;
                    break;
                }
                if (!matched) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Host clock for the crew while the host's Photo Mode scrubs its own sun: the last normal sample is
    /// advanced at the last observed rate (hours per scaled second), rolling the day over at midnight.
    /// </summary>
    internal static class PhotoModeClock
    {
        public static void Extrapolate(int day, float global, float local, float rate, float elapsed,
            out int outDay, out float outGlobal, out float outLocal)
        {
            double advance = Math.Max(0.0, rate) * Math.Max(0.0, elapsed);
            if (double.IsNaN(advance) || double.IsInfinity(advance)) advance = 0.0;
            double absolute = day * 24.0 + global + advance;
            outDay = (int)Math.Floor(absolute / 24.0);
            outGlobal = (float)(absolute - outDay * 24.0);
            if (outGlobal >= 24f) { outGlobal = 0f; outDay++; }
            if (outGlobal < 0f) outGlobal = 0f;
            double l = (local + advance) % 24.0;
            if (l < 0.0) l += 24.0;
            outLocal = (float)l;
            if (outLocal >= 24f) outLocal = 0f;
        }

        /// <summary>Rate between two normal samples; false when the sample is unusable (pause, jump, scrub).</summary>
        public static bool SampleRate(float previousGlobal, float global, float scaledSeconds, out float rate)
        {
            rate = 0f;
            if (!(scaledSeconds > 0.05f)) return false;
            float delta = global - previousGlobal;
            if (delta < -12f) delta += 24f;   // midnight wrap
            float r = delta / scaledSeconds;
            if (!(r >= 0f && r < 1f)) return false;
            rate = r;
            return true;
        }
    }

    /// <summary>Which Shipyard Expansion version a save assembled from the server's records must name.</summary>
    internal static class ShipyardExpansionSave
    {
        // A transient clone save may fill missing tail options from the exact live hull,
        // but must never truncate or reinterpret its authored part selections.
        internal static string ClonePartProjectionProblem(IList<int> recorded, IList<int> staged, IList<int> optionCounts)
        {
            if (staged == null || optionCounts == null || staged.Count != optionCounts.Count ||
                (recorded != null && recorded.Count > staged.Count)) return "part layout length differs from the local hull";
            for (int i = 0; i < staged.Count; i++)
            {
                if (recorded != null && i < recorded.Count && staged[i] != recorded[i])
                    return "recorded option differs at part " + i;
                // -1 is the native no-selection state. RefreshParts disables all options in that case.
                if (optionCounts[i] < 0 || staged[i] < -1 || staged[i] >= optionCounts[i])
                    return "unsupported option " + staged[i] + " at part " + i;
            }
            return null;
        }

        // SE 0.13.1 ConvertSave adds (mastHeight - cachedHeight) to the saved sail height.
        internal static bool IsZeroMastConversion(float cached, float current) =>
            !float.IsNaN(cached) && !float.IsInfinity(cached) && cached == current;

        internal static string CloneSailProjectionProblem(IEnumerable<int> mastIndices, Func<int, bool> exactActiveMast,
            Func<int, bool> migrationMast, bool migrationHull)
        {
            if (migrationHull) return "clone is registered as a native migration hull";
            foreach (int mast in mastIndices)
            {
                if (mast < 0 || !exactActiveMast(mast)) return "saved mast " + mast + " is not uniquely active on this hull";
                if (migrationMast(mast)) return "saved mast " + mast + " is registered as a legacy migration mast";
            }
            return null;
        }
        // Vendor reads both dotted integer fields and their concatenated digits as an Int32.
        internal static bool IsNativeVersion(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 32 ||
                !System.Version.TryParse(value, out var version) || version.Build < 0) return false;
            foreach (char c in value) if (c != '.' && (c < '0' || c > '9')) return false;
            return int.TryParse(value.Replace(".", ""), out _);
        }

        internal static bool TryReadRigVersion(string rig, out string version)
        {
            int bar = rig?.LastIndexOf('|') ?? -1;
            version = bar >= 0 ? rig.Substring(bar + 1) : rig; // vendor also accepts a bare legacy version token
            return IsNativeVersion(version);
        }

        // A genuinely mixed native cohort cannot be represented by one SE global migration setting.
        // Leave the canonical world/slot untouched rather than silently converting the wrong hull.
        public static string Version(IEnumerable<KeyValuePair<string, bool>> rigs, string installed)
        {
            string common = null; bool known = false;
            foreach (var row in rigs)
            {
                if (!TryReadRigVersion(row.Key, out string version))
                {
                    if (!string.IsNullOrEmpty(row.Key) && row.Key.IndexOf('|') >= 0)
                        throw new System.IO.InvalidDataException("Invalid Shipyard Expansion rig version; the original save was not changed.");
                    if (!row.Value) continue; // untouched factory rig
                    version = null;          // unversioned native layout
                }
                if (known && !string.Equals(common, version, StringComparison.Ordinal))
                    throw new System.IO.InvalidDataException("The ships require different Shipyard Expansion save conversions. " +
                        "Migrate the affected ships together on a separate copy before retrying. Keep the existing world and original save; neither was changed.");
                common = version; known = true;
            }
            return known ? common : installed;
        }
    }

    /// <summary>Pure visual visibility rules for Windicators InvSwitcher.toSwitch (kept Unity-free for RuntimeSmoke).</summary>
    internal static class WindicatorsVisualPolicy
    {
        /// <summary>Null: the mod leaves the part as it was (<c>ShipItemPatches.DropPatch</c> skips stored items).</summary>
        public static bool? ShouldShowInvSwitcher(bool sold, bool held, bool inInventory, bool hanging,
            bool attached, bool wallAttachment, bool hasHangable)
        {
            if (held) return true;
            if (inInventory) return null;
            if (!sold) return false;
            if (hanging) return true;
            return attached && (wallAttachment || hasHangable);
        }
    }

    /// <summary>Pure AutoLevel re-leveling rules for Windicators when a remote instrument changes boat/ground support.</summary>
    internal static class WindicatorsAutoLevelPolicy
    {
        public static bool ShouldRelevelOnSupportChange(bool sold, bool localHeld, bool remoteHeld,
            bool nailed, bool inInventory, bool hanging, bool attached, bool hadTrackedSupport, bool supportChanged)
        {
            if (!sold || localHeld || remoteHeld || nailed || inInventory || hanging || attached)
                return false;
            return hadTrackedSupport && supportChanged;
        }
    }

    /// <summary>Pure simulation and well-sync rules for ISA_RainCollector (kept Unity-free for RuntimeSmoke).</summary>
    internal static class RainCollectorPolicy
    {
        public const float ScalarEpsilon = 0.0001f;

        /// <summary>In single-player the mod works as it is. In co-op one machine collects, while the world's time runs.</summary>
        public static bool ShouldRunRainCollection(bool inCoop, bool ownsBottle, bool worldPaused)
            => !inCoop || (ownsBottle && !worldPaused);

        public static bool DidBottleScalarChange(float beforeAmount, float beforeHealth, float afterAmount, float afterHealth)
            => Math.Abs(afterAmount - beforeAmount) > ScalarEpsilon ||
               Math.Abs(afterHealth - beforeHealth) > ScalarEpsilon;
    }

    /// <summary>Rain caught by one shared bottle but not yet in it. The mod adds a little every frame; the bottle
    /// gets it in steps, so that between steps its level equals the published one. The mod's heaviest rain
    /// gives a barrel 0.006 a second, and a mug one whole unit at a time.</summary>
    internal sealed class RainWater
    {
        public const float StepSeconds = 2f, StepAmount = 0.05f;

        private float _caught, _liquid, _nextStep, _heldUntil;

        public void Hold(float until) => _heldUntil = Math.Max(_heldUntil, until);
        public bool Held(float now) => now < _heldUntil;

        /// <summary>The level the bottle must have after one run of the mod. <paramref name="publish"/> is true
        /// when a step went into the bottle and has to be reported.</summary>
        public float Step(float beforeAmount, float beforeHealth, float afterAmount, float afterHealth,
            float capacity, float now, out bool publish)
        {
            publish = false;
            if (!beforeAmount.Equals(_liquid)) { _caught = 0f; _liquid = beforeAmount; }
            // The first water in an empty mug, a drink the rain turned into water, or a mug that spills.
            if (!afterAmount.Equals(beforeAmount) || !(afterHealth >= beforeHealth)) return afterHealth;
            _caught += afterHealth - beforeHealth;
            if (now < _nextStep || !(_caught >= StepAmount || _caught > 0f && beforeHealth + _caught >= capacity))
                return beforeHealth;
            float level = Math.Max(beforeHealth, Math.Min(capacity, beforeHealth + _caught));
            _caught = 0f;
            _nextStep = now + StepSeconds;
            publish = level > beforeHealth;
            return level;
        }
    }
}
