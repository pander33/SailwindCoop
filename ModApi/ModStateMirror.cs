using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Applies replicated ModState deltas into a mod's local state cache with monotonic revision
    /// ordering and serves exact + vessel-fallback lookups.
    /// </summary>
    internal static class ModStateMirror
    {
        public static ModStateChangeEvent? ApplyDeltaToCache(
            Dictionary<ModApiRuntime.ModStateCacheKey, ModApiRuntime.CachedStateValue> stateCache,
            ModStateDeltaEntry e,
            ushort resolvedBoatIndex,
            bool isBaseline)
        {
            if (stateCache == null || e == null) return null;

            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            bool fromPlugin = (e.DeltaFlags & ModStateDeltaFlags.FromServerPlugin) != 0;
            var cacheKey = new ModApiRuntime.ModStateCacheKey
            {
                Scope = e.Scope,
                KeyId = e.KeyId,
                BoatIndex = resolvedBoatIndex,
                VesselId = e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                ItemId = e.Scope == ModStateScope.Item ? e.EntityUInt : 0u,
                PlayerId = e.Scope == ModStateScope.Player ? e.EntityGuid : Guid.Empty,
                SceneKey = e.Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(e.EntitySceneKey) : "",
            };

            if (stateCache.TryGetValue(cacheKey, out ModApiRuntime.CachedStateValue existing) && e.Revision <= existing.Revision)
                return null;

            byte[] valCopy = deleted ? Array.Empty<byte>() : (byte[])(e.Value ?? Array.Empty<byte>()).Clone();
            stateCache[cacheKey] = new ModApiRuntime.CachedStateValue
            {
                Scope = e.Scope,
                Visibility = e.Visibility,
                WritePolicy = e.WritePolicy,
                Deleted = deleted,
                FromServerPlugin = fromPlugin,
                BoatIndex = resolvedBoatIndex,
                VesselId = cacheKey.VesselId,
                ItemId = cacheKey.ItemId,
                PlayerId = cacheKey.PlayerId,
                SceneKey = cacheKey.SceneKey,
                KeyId = e.KeyId,
                Revision = e.Revision,
                Value = valCopy,
            };

            return new ModStateChangeEvent(
                e.Scope,
                e.KeyId,
                resolvedBoatIndex,
                cacheKey.VesselId,
                cacheKey.ItemId,
                cacheKey.PlayerId,
                cacheKey.SceneKey,
                e.Revision,
                deleted,
                fromPlugin,
                isBaseline,
                (byte[])valCopy.Clone());
        }

        public static bool TryLookup(
            Dictionary<ModApiRuntime.ModStateCacheKey, ModApiRuntime.CachedStateValue> stateCache,
            ModApiRuntime.ModStateCacheKey cacheKey,
            out byte[] value,
            out uint revision)
        {
            value = null;
            revision = 0u;
            if (stateCache == null) return false;

            if (stateCache.TryGetValue(cacheKey, out ModApiRuntime.CachedStateValue cached))
            {
                if (cached.Deleted) return false;
                value = (byte[])(cached.Value ?? Array.Empty<byte>()).Clone();
                revision = cached.Revision;
                return true;
            }

            if (cacheKey.Scope != ModStateScope.Vessel || cacheKey.VesselId != Guid.Empty ||
                cacheKey.BoatIndex == 0 || cacheKey.BoatIndex == ushort.MaxValue) return false;

            // Legacy index-only reads are safe only when the index identifies one vessel.
            bool found = false;
            foreach (var cv in stateCache.Values)
            {
                if (cv.Scope != ModStateScope.Vessel || cv.KeyId != cacheKey.KeyId || cv.BoatIndex != cacheKey.BoatIndex) continue;
                if (found || cv.Deleted) return false;
                cached = cv;
                found = true;
            }
            if (!found) return false;
            value = (byte[])(cached.Value ?? Array.Empty<byte>()).Clone();
            revision = cached.Revision;
            return true;
        }
    }
}
