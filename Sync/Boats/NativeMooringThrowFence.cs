using System;
using System.Collections;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // A native endpoint hold is created by a reliable Pickup, not by a pose.
    // Cancel-before-pickup retires exactly that ID, not another ordinary action.
    // Once a newer action is accepted, the existing causal order drops older ones.
    internal static class NativeMooringCarryAuthority
    {
        internal static bool MatchesHold(uint holder, uint acceptedPickup, uint actor, uint pickup)
            => actor != 0 && pickup != 0 && holder == actor && acceptedPickup == pickup;

        internal static bool CanAcceptPickup(uint holder, uint actor, bool heldByLocalHand)
            => actor != 0 && !heldByLocalHand && (holder == 0 || holder == actor);

        internal static bool RejectsPredictedPickup(uint actor, uint pickup, uint requester, uint request, uint authoritativeHolder)
            => MatchesHold(requester, request, actor, pickup) && authoritativeHolder != 0 && authoritativeHolder != actor;

        // Both IDs come from the sender's shared mooring action counter.
        internal static bool IsAfterPickup(uint action, uint pickup)
            => action != 0 && pickup != 0 && unchecked((int)(action - pickup)) > 0;

        internal static bool DockAvailable(bool springPresent, bool occupied, bool sameRope, bool sameBody)
            => springPresent && (!occupied || (sameRope && sameBody));

        internal static bool CanRestoreVisual(bool latest, bool held, bool moored, bool authoritativeHolder)
            => latest && !held && !moored && !authoritativeHolder;
    }

    internal sealed class NativeMooringCancelLedger
    {
        private const int Limit = 32; // replay cushion; not an authority or a permanent ban
        private struct Entry { internal uint Actor, Pickup, Layout; }
        private readonly Queue<Entry> _retired = new Queue<Entry>();
        internal bool IsRetired(uint actor, uint pickup, uint layout)
        {
            foreach (var entry in _retired)
                if (entry.Actor == actor && entry.Pickup == pickup && entry.Layout == layout) return true;
            return false;
        }

        internal bool Record(uint holder, uint acceptedPickup, uint acceptedLayout,
            uint actor, uint pickup, uint layout, bool handOrSpringInUse)
        {
            if (actor == 0 || pickup == 0 || layout == 0) return false;
            bool exact = NativeMooringCarryAuthority.MatchesHold(holder, acceptedPickup, actor, pickup) &&
                acceptedLayout == layout;
            if (!IsRetired(actor, pickup, layout))
            {
                if (_retired.Count == Limit) _retired.Dequeue();
                _retired.Enqueue(new Entry { Actor = actor, Pickup = pickup, Layout = layout });
            }
            return exact && !handOrSpringInUse;
        }
    }

    // Binds only the deferred MoorTo inside this iterator. Direct native
    // loads, remote projection and other calls do not inherit its authority.
    internal sealed class NativeMooringThrowFence : IEnumerator, IDisposable
    {
        [ThreadStatic] private static NativeMooringThrowFence _running;
        private readonly IEnumerator _native;
        private readonly object _rope, _dock;
        private readonly Func<bool> _scopeCurrent, _dockAllowed, _commitAllowed;
        private readonly Action _refused;
        private readonly bool _remote;
        private bool _finished;
        internal bool Cancelled { get; private set; }
        internal bool CompletedVisual => _finished && !Cancelled;

        internal NativeMooringThrowFence(IEnumerator native, object rope, object dock,
            Func<bool> scopeCurrent, Func<bool> dockAllowed, Action refused, bool remote, Func<bool> commitAllowed = null)
        {
            _native = native; _rope = rope; _dock = dock;
            _scopeCurrent = scopeCurrent; _dockAllowed = dockAllowed; _refused = refused; _remote = remote;
            _commitAllowed = commitAllowed;
        }

        internal bool IsFor(object dock) => ReferenceEquals(_dock, dock);
        internal object TargetDock => _dock;
        internal bool ScopeCurrent { get { try { return _scopeCurrent(); } catch { return false; } } }
        private bool DockCurrent { get { try { return _dockAllowed(); } catch { return false; } } }

        internal void Cancel()
        {
            if (_finished) return; // end of a valid follower's animation still awaits its separate authority reply
            _finished = true;
            Cancelled = true;
            try { _refused?.Invoke(); }
            catch { } // An unsuccessful cleanup cannot authorize the native mutation.
        }

        internal static bool AllowsMoor(object rope, object dock)
        {
            var current = _running;
            if (current == null || !ReferenceEquals(current._rope, rope) || !current.IsFor(dock)) return true;
            bool allowed;
            try { allowed = !current.Cancelled && current.ScopeCurrent && current.DockCurrent &&
                (current._commitAllowed == null || current._commitAllowed()); }
            catch { allowed = false; }
            if (!allowed) current.Cancel();
            // On a follower the original trigger was already suppressed. The
            // pending throw requests the authoritative Moor followed by Drop.
            return allowed && !current._remote;
        }

        public object Current => _native.Current;
        public bool MoveNext()
        {
            if (_finished) return false;
            // Do not write another visual frame after scope or occupancy is lost.
            if (!ScopeCurrent || !DockCurrent) { Cancel(); return false; }
            var previous = _running;
            _running = this;
            try
            {
                bool hasFrame = _native.MoveNext();
                if (!hasFrame) _finished = true;
                return hasFrame && !Cancelled;
            }
            catch { Cancel(); throw; }
            finally { _running = previous; }
        }

        public void Reset() => _native.Reset();
        public void Dispose()
        {
            Cancel(); // Unity may stop a yielded coroutine without running the native tail.
            (_native as IDisposable)?.Dispose();
        }
    }
}
