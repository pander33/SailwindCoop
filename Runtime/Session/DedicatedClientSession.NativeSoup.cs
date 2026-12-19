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

        private void ResetSoupFrames()
        { _soupFrames.Clear(); _soupPot = null; _soupFrame = -1; }

        internal bool HasQueuedSoup(ShipItem item) => item != null && item == _soupPot && _soupFrames.HasFrames;
        internal void QueueSoupFrame(ShipItemSoup pot)
        {
            if (!SupportsCompleteNativeConsumption || !_joinCommitted || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                ItemSync.Instance?.TryNativeConsumptionIdentity(pot, out _, out _) != true) return;
            if (_soupPot != pot) { ResetSoupFrames(); _soupPot = pot; }
            if (_soupFrame == Time.frameCount) return;
            _soupFrame = Time.frameCount;
            _soupFrames.TryAppend(Time.deltaTime);
        }

        private void FlushSoupFrames()
        {
            if (!_soupFrames.HasFrames || _awaitConsume.Id != Guid.Empty) return;
            if (!SupportsCompleteNativeConsumption || _soupPot == null || _soupPot.currentWater <= 0 ||
                ItemSync.Instance?.TryNativeConsumptionIdentity(_soupPot, out uint id, out uint revision) != true)
            { ResetSoupFrames(); return; }
            if (!_soupFrames.ShouldFlush(inputContinues: Time.frameCount - _soupFrame <= 1)) return;
            float[] frames = _soupFrames.Peek();
            if (TryBeginNativeConsumption(_soupPot, NativeEatDrinkKind.Soup, id, revision, frames))
                _soupFrames.Remove(frames.Length);
            else ResetSoupFrames();
        }
    }
}
