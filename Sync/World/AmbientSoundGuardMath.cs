using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure, engine-free decision and sanitization rules for <see cref="WindSoundPatches"/> and
    /// <see cref="EnvironmentSync"/>. Kept free of UnityEngine types so <c>RuntimeSmoke</c> can
    /// exercise every boundary directly.
    /// </summary>
    internal static class AmbientSoundGuardMath
    {
        internal const float DefaultMinWindSqrMagnitude = 1e-4f;
        internal const float MinValidPitch = 0.01f;

        // Only the last-resort search for an orphaned playing sound needs this budget.
        // An actually free pool slot is still returned by the native lookup immediately.
        internal static bool MayInspectWinchOwners(int pool, float now, ref int lastPool, ref float lastAt)
        {
            if (!IsFinite(now) || (pool == lastPool && now >= lastAt && now - lastAt < 0.25f)) return false;
            lastPool = pool;
            lastAt = now;
            return true;
        }

        internal static bool IsFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsFinite3(float x, float y, float z)
            => IsFinite(x) && IsFinite(y) && IsFinite(z);

        internal static bool IsFiniteQuat(float x, float y, float z, float w)
            => IsFinite(x) && IsFinite(y) && IsFinite(z) && IsFinite(w);

        internal static bool ShouldSkipZeroDeltaStep(float timeScale, float deltaTime)
            => IsFinite(timeScale) && timeScale > 0f && (!IsFinite(deltaTime) || deltaTime <= 0f);

        internal static bool ShouldSkipTimedAudioStep(float timeScale, float deltaTime)
            => !IsFinite(timeScale) || timeScale <= 0f || !IsFinite(deltaTime) || deltaTime <= 0f;

        internal static bool ShouldSkipWinchUpdate(bool hasStickyClick, float deltaTime)
            => hasStickyClick && (!IsFinite(deltaTime) || deltaTime <= 0f);

        internal static float FadeWaveVolumeInCalmWind(
            float currentVolume, float minVolume, float deltaTime, float volumeDeltaTimeMult)
        {
            if (!IsFinite(currentVolume)) return minVolume;
            if (currentVolume <= minVolume) return currentVolume;
            float rate = IsFinite(volumeDeltaTimeMult) && volumeDeltaTimeMult > 0f ? volumeDeltaTimeMult : 1f;
            float t = IsFinite(deltaTime) && deltaTime > 0f ? deltaTime * rate : 0f;
            if (!IsFinite(t) || t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            float next = currentVolume + (minVolume - currentVolume) * t;
            return next < minVolume ? minVolume : next;
        }

        internal static bool IsWindSpeedSafeForWaveSound(
            float wx, float wy, float wz,
            float minWindSqrMagnitude = DefaultMinWindSqrMagnitude)
        {
            if (!IsFinite3(wx, wy, wz)) return false;
            float sqr = wx * wx + wy * wy + wz * wz;
            return IsFinite(sqr) && sqr >= minWindSqrMagnitude;
        }

        internal static bool IsEnvWindSnapshotValid(
            float wx, float wy, float wz,
            float bx, float by, float bz,
            float rx, float ry, float rz, float rw)
            => IsFinite3(wx, wy, wz) && IsFinite3(bx, by, bz) && IsFiniteQuat(rx, ry, rz, rw);

        internal static bool ShouldSnapWind(
            bool haveTarget,
            float angleDegrees,
            float snapThresholdDegrees,
            bool currentWindFinite,
            bool currentBaseWindFinite,
            bool currentRotationFinite)
            => !haveTarget ||
               !currentWindFinite ||
               !currentBaseWindFinite ||
               !currentRotationFinite ||
               !IsFinite(angleDegrees) ||
               angleDegrees > snapThresholdDegrees;

        internal static float SanitizeFinite(float value, float fallback, out bool wasBroken)
        {
            if (IsFinite(value))
            {
                wasBroken = false;
                return value;
            }

            wasBroken = true;
            return fallback;
        }

        internal static float SanitizePitch(float value, float minPitch, float fallback, out bool wasBroken)
        {
            if (IsFinite(value) && value >= minPitch)
            {
                wasBroken = false;
                return value;
            }

            wasBroken = true;
            return fallback;
        }

        internal static bool ShouldReleaseWinchAudio(bool hasAudio, float volume, float pitch)
            => hasAudio && (!IsFinite(volume) || !IsFinite(pitch));

        internal static bool ShouldRestartLoopingSource(
            bool componentEnabled,
            bool activeInHierarchy,
            bool hasClip,
            bool isLooping,
            bool isPlaying)
            => componentEnabled && activeInHierarchy && hasClip && isLooping && !isPlaying;

        internal static bool ShouldRunAudioResetRecovery(
            bool resetPending,
            bool currentlyLoading,
            bool listenerPaused)
            => resetPending && !currentlyLoading && !listenerPaused;

        /// <summary>
        /// Vanilla <c>SleepUI.Update</c> calls <c>SetOutlineAndSounds(false)</c> (which disables
        /// <c>outline</c> and transitions to <c>gameSleepSnapshot</c>) even on frames where it
        /// immediately hides <c>UI</c> because <c>inCursorMenu</c> is true or <c>!eyesFullyClosed</c>.
        /// When sleep/recovery later ends while <c>UI</c> is hidden, vanilla skips
        /// <c>SetOutlineAndSounds(true)</c>, leaving the sleep mixer snapshot stuck forever.
        /// </summary>
        internal static bool ShouldRestoreSleepAudioAfterUpdate(
            bool sleeping,
            bool recovering,
            bool hasOutline,
            bool outlineEnabled,
            ref bool sawSleepOrRecovery)
        {
            if (sleeping || recovering)
            {
                sawSleepOrRecovery = true;
                return false;
            }

            bool needRestore = sawSleepOrRecovery && (!hasOutline || !outlineEnabled);
            sawSleepOrRecovery = false;
            return needRestore;
        }
    }
}
