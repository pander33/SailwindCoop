using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    // At most one local hand action. A bare durable outcome must never
    // authorize a later native pickup at the same item on a different hull.
    internal sealed class NativeLampLocalRequest
    {
        private NativeLampSocketIntent _pending;
        private float _deadline;

        internal bool HasPending => _pending.IsValid;
        internal bool BlocksRefit(ushort boat) => HasPending && _pending.Boat == boat;
        internal void Clear() { _pending = default; _deadline = 0f; }

        internal bool Start(NativeLampSocketIntent intent, float now)
        {
            if (HasPending || !intent.IsValid || float.IsNaN(now) || float.IsInfinity(now)) return false;
            _pending = intent;
            _deadline = now + 8f; // server ticket plus bounded reliable-channel grace
            return true;
        }

        internal bool Expire(ScopedJoinKey scope, uint bubble, uint epoch, float now)
        {
            if (!HasPending || IsCurrent(scope, bubble, epoch, now)) return false;
            Clear();
            return true;
        }

        internal bool Refuse(Guid request)
        {
            if (!HasPending || _pending.Request != request) return false;
            Clear();
            return true;
        }

        internal bool Matches(NativeLampSocketBinding row, NativeLampSocketAction action, ScopedJoinKey scope,
            uint bubble, uint epoch, float now) =>
            IsCurrent(scope, bubble, epoch, now) && _pending.Action == action && _pending.Item == row.Item &&
            _pending.Hook == row.Hook && _pending.Vessel == row.Vessel && _pending.Generation == row.Generation &&
            _pending.Boat == row.Boat;

        internal bool Complete(NativeLampSocketBinding row, ScopedJoinKey scope, uint bubble, uint epoch, float now)
        {
            var action = row.Disposition == NativeSocketDisposition.Attached ?
                NativeLampSocketAction.AttachFromHand : NativeLampSocketAction.DetachToHand;
            if (!Matches(row, action, scope, bubble, epoch, now)) return false;
            Clear();
            return true;
        }

        private bool IsCurrent(ScopedJoinKey scope, uint bubble, uint epoch, float now) =>
            HasPending && _pending.Actor.Equals(scope) && _pending.Bubble == bubble && _pending.Epoch == epoch &&
            now < _deadline;
    }
}
