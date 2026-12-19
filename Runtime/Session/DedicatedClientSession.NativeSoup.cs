using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private ShipItemSoup _soupPot;
        private readonly float[] _soupFrames = new float[NativeSoupSlice.MaxFrames];
        private int _soupCount, _soupFrame = -1;
        private float _soupDuration;

        private void ResetSoupFrames()
        { _soupCount = 0; _soupDuration = 0; _soupPot = null; _soupFrame = -1; }

        internal bool HasQueuedSoup(ShipItem item) => item != null && item == _soupPot && _soupCount > 0;
        internal void QueueSoupFrame(ShipItemSoup pot)
        {
            if (!SupportsCompleteNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                ItemSync.Instance?.TryNativeConsumptionIdentity(pot, out _, out _) != true) return;
            if (_soupPot != pot) { ResetSoupFrames(); _soupPot = pot; }
            if (_soupFrame == Time.frameCount) return;
            _soupFrame = Time.frameCount;
            float dt = Math.Min(Time.deltaTime, NativeSoupSlice.MaxSeconds - _soupDuration);
            if (!(dt > 0) || _soupCount == _soupFrames.Length) return;
            _soupFrames[_soupCount++] = dt; _soupDuration += dt;
        }

        private void FlushSoupFrames()
        {
            if (_soupCount == 0) return;
            if (!SupportsCompleteNativeConsumption || _soupPot == null || _soupPot.currentWater <= 0 ||
                ItemSync.Instance?.TryNativeConsumptionIdentity(_soupPot, out uint id, out uint revision) != true)
            { ResetSoupFrames(); return; }
            if (_awaitConsume.Id != Guid.Empty || (_soupCount < _soupFrames.Length &&
                _soupDuration < .20f && Time.frameCount - _soupFrame <= 1)) return;
            float[] frames = new float[_soupCount]; Array.Copy(_soupFrames, frames, _soupCount);
            if (TryBeginNativeConsumption(_soupPot, NativeEatDrinkKind.Soup, id, revision, frames))
            { _soupDuration = 0; _soupCount = 0; }
            else ResetSoupFrames();
        }
    }
}
