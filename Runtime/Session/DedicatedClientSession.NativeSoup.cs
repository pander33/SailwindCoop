using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private ShipItemSoup _soupPot;
        private readonly NativeSoupFrameBatch _soupFrames = new NativeSoupFrameBatch();
        private int _soupFrame = -1;
        private float _galleyWait;

        private void ResetSoupFrames()
        { _soupFrames.Clear(); _soupPot = null; _soupFrame = -1; _galleyWait = 0f; }

        internal bool HasQueuedSoup(ShipItem item) => item != null && item == _soupPot && _soupFrames.HasFrames;
        internal void QueueSoupFrame(ShipItemSoup pot)
        {
            if (!SupportsCompleteNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering) return;
            var sync = ItemSync.Instance;
            string idReason = "no-sync";
            if (sync == null || !sync.TryNativeConsumptionIdentity(pot, out _, out _, out idReason, publishLeaderHand: false))
            {
                string reason = idReason ?? "no-sync";
                int rawId = pot != null && pot.GetComponent<SaveablePrefab>() is SaveablePrefab sp ? sp.instanceId : 0;
                NativeConsumptionPatches.LogConsumeWarningThrottled(rawId, reason,
                    $"[Consumption] Local Soup wait id={rawId}: {reason}");
                return;
            }
            if (_soupPot != pot) { ResetSoupFrames(); _soupPot = pot; }
            if (_soupFrame == Time.frameCount) return;
            _soupFrame = Time.frameCount;
            _soupFrames.TryAppend(Time.deltaTime);
        }

        private void FlushSoupFrames()
        {
            if (!_soupFrames.HasFrames || _awaitConsume.Id != Guid.Empty) return;
            if (!SupportsCompleteNativeConsumption || _soupPot == null || _soupPot.currentWater <= 0)
            { ResetSoupFrames(); return; }
            bool shouldFlush = _soupFrames.ShouldFlush(inputContinues: Time.frameCount - _soupFrame <= 1);
            var sync = ItemSync.Instance;
            string idReason = "no-sync";
            if (sync == null || !sync.TryNativeConsumptionIdentity(_soupPot, out uint id, out uint revision, out idReason,
                publishLeaderHand: shouldFlush))
            {
                string reason = idReason ?? "no-sync";
                int rawId = _soupPot.GetComponent<SaveablePrefab>() is SaveablePrefab sp ? sp.instanceId : 0;
                NativeConsumptionPatches.LogConsumeWarningThrottled(rawId, reason,
                    $"[Consumption] Local Soup flush wait id={rawId}: {reason}");
                ResetSoupFrames();
                return;
            }
            if (!shouldFlush) return;
            float[] frames = _soupFrames.Peek();
            bool modded = GalleyPotCompat.Installed;
            GalleyPotProfile profile = default;
            if (modded && (EffectiveModFeatures & ModFeatures.GalleyPotV1) == 0) { ResetSoupFrames(); return; }
            // Acknowledging the recipe may take longer than one frame. Do not lose the sampled sip or act locally.
            if (modded && !GalleyPotCompat.TryRead(_soupPot, out profile))
            {
                if (_galleyWait == 0f) _galleyWait = Time.realtimeSinceStartup;
                else if (Time.realtimeSinceStartup - _galleyWait >= 8f)
                { ResetSoupFrames(); NotifyConsumption("The pot recipe hasn't finished syncing. No soup was consumed."); }
                return;
            }
            _galleyWait = 0f;
            if (TryBeginNativeConsumption(_soupPot, modded ? NativeEatDrinkKind.GalleySoup : NativeEatDrinkKind.Soup, id, revision, out string beginReason, frames, profile))
                _soupFrames.Remove(frames.Length);
            else
            {
                string reason = beginReason ?? "begin-failed";
                NativeConsumptionPatches.LogConsumeWarningThrottled((int)id, reason,
                    $"[Consumption] Local Soup begin wait id={id} rev={revision}: {reason}");
                ResetSoupFrames();
            }
        }
    }
}
