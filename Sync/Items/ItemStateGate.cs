using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    /// <summary>Orders complete semantic state independently of pose samples and own pending input.</summary>
    internal sealed class ItemStateGate
    {
        /// <summary>A request the host dropped without a reply must not shut the object off from host
        /// state for the rest of the session: after this long the pending request is abandoned and the
        /// next host state applies normally. Real time, so a paused world does not stretch it.</summary>
        internal const long PendingTimeoutMs = 5000;
        internal static Func<long> Clock = () => System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency;
        /// <summary>Diagnostics only: raised with the abandoned request id.</summary>
        internal static Action<uint> Expired;
        private uint _pending, _revision, _expiredRequest;
        private long _pendingSince;
        private long _poseTick = long.MinValue;
        private bool _haveState;
        internal bool Pending { get { Expire(); return _pending != 0; } }
        internal uint PendingRequest { get { Expire(); return _pending; } }
        internal uint Version => _revision;
        internal bool HasState => _haveState;
        internal struct Snapshot
        {
            internal uint Pending, Revision, ExpiredRequest;
            internal long PendingSince, PoseTick;
            internal bool HaveState;
            internal bool Receive(uint revision, long poseTick, uint requester, uint request, uint localPlayer,
                out bool newRevision, out bool newPose)
            {
                newRevision = newPose = false;
                if (Pending != 0 && Clock() - PendingSince >= PendingTimeoutMs)
                {
                    uint abandoned = Pending; Pending = 0; ExpiredRequest = abandoned;
                    try { Expired?.Invoke(abandoned); } catch { }
                }
                bool ack = Pending != 0 && requester == localPlayer && request == Pending;
                if (Pending != 0 && !ack) return false;
                int delta = unchecked((int)(revision - Revision));
                if (HaveState && delta < 0) return false;
                if (ack) Pending = 0;
                newRevision = !HaveState || delta > 0;
                newPose = newRevision || poseTick > PoseTick;
                if (!newRevision && !newPose && !ack) return false;
                HaveState = true; Revision = revision; ExpiredRequest = 0;
                if (newPose) PoseTick = poseTick;
                return true;
            }
        }
        // A layout may be queued while a local editor is open. Until installation
        // succeeds, keep both its revision and any acknowledgement off the live gate.
        internal readonly struct StagedRevision
        {
            internal readonly Snapshot State;
            private readonly uint _pendingAtReceipt;
            internal StagedRevision(Snapshot state, uint pending)
            { State = state; _pendingAtReceipt = pending; }

            internal bool IsSuperseded(BoatGenerationBook generations, ushort boat)
                => generations.Compare(boat, State.Revision) == GenerationOrder.Past;

            internal bool Ready(ItemStateGate gate)
            {
                uint pending = gate.PendingRequest;
                return pending == 0 || pending == _pendingAtReceipt;
            }
        }

        internal StagedRevision? StageRevision(uint revision, uint requester, uint request, uint localPlayer,
            StagedRevision? deferred = null)
        {
            uint pending = PendingRequest;
            Snapshot next = deferred.HasValue && deferred.Value.Ready(this)
                ? deferred.Value.State : CaptureSnapshot();
            if (!next.Receive(revision, 0, requester, request, localPlayer, out _, out _)) return null;
            return new StagedRevision(next, pending);
        }

        internal Snapshot CaptureSnapshot() => new Snapshot
        {
            Pending = _pending, PendingSince = _pendingSince, Revision = _revision, PoseTick = _poseTick, HaveState = _haveState, ExpiredRequest = _expiredRequest
        };
        internal void Commit(in Snapshot accepted)
        {
            _pending = accepted.Pending; _pendingSince = accepted.PendingSince;
            _revision = accepted.Revision; _poseTick = accepted.PoseTick; _haveState = accepted.HaveState; _expiredRequest = accepted.ExpiredRequest;
        }
        internal ItemStateGate Copy() => new ItemStateGate { _pending = _pending, _pendingSince = _pendingSince, _revision = _revision, _poseTick = _poseTick, _haveState = _haveState, _expiredRequest = _expiredRequest };
        internal void Commit(ItemStateGate accepted)
        { _pending = accepted._pending; _pendingSince = accepted._pendingSince; _revision = accepted._revision; _poseTick = accepted._poseTick; _haveState = accepted._haveState; _expiredRequest = accepted._expiredRequest; }
        internal ItemApplyStatus Apply(ItemStateGate accepted, Func<ItemApplyStatus> apply)
        {
            var status = apply();
            if (status == ItemApplyStatus.Applied) Commit(accepted);
            return status;
        }
        internal void Cancel(uint requester, uint request, uint localPlayer)
        {
            if (requester != localPlayer) return;
            if (_pending != 0 && request == _pending) _pending = 0;
            if (request == _expiredRequest) _expiredRequest = 0;
        }
        // A missing reply can leave an optimistic projection with no later traffic. Only a real
        // timeout of this exact request, not cancellation or successful state application, needs recovery.
        internal bool TakeExpiredRequest(uint request)
        {
            Expire();
            if (request == 0 || _expiredRequest != request) return false;
            _expiredRequest = 0;
            return true;
        }
        internal void ForgetPose() { _poseTick = long.MinValue; }
        internal void Clear() { _pending = _revision = _expiredRequest = 0; _haveState = false; _poseTick = long.MinValue; }
        internal void Begin(uint request) { if (request != 0) { _pending = request; _expiredRequest = 0; _pendingSince = Clock(); } }
        private void Expire()
        {
            if (_pending == 0 || Clock() - _pendingSince < PendingTimeoutMs) return;
            uint abandoned = _pending; _pending = 0; _expiredRequest = abandoned;
            try { Expired?.Invoke(abandoned); } catch { }
        }
        internal bool Receive(uint revision, long poseTick, uint requester, uint request, uint localPlayer,
            out bool newRevision, out bool newPose)
        {
            newRevision = newPose = false;
            Expire();
            bool ack = _pending != 0 && requester == localPlayer && request == _pending;
            if (_pending != 0 && !ack) return false;
            int delta = unchecked((int)(revision - _revision));
            if (_haveState && delta < 0) return false;
            if (ack) _pending = 0;
            newRevision = !_haveState || delta > 0;
            newPose = newRevision || poseTick > _poseTick;
            if (!newRevision && !newPose && !ack) return false;
            _haveState = true; _revision = revision; _expiredRequest = 0;
            if (newPose) _poseTick = poseTick;
            return true;
        }
    }

    internal enum PickupReassertChange : byte { Keep, Arm, Cancel }

    /// <summary>Client: what a new request does to a pickup that no leader has acknowledged yet.
    /// Vanilla picks an item up inside WithdrawItem, so the cargo or belt request can follow the
    /// Pickup, and the player can drink or use the item during a vacancy. Neither ends the hand.</summary>
    internal static class PickupReassertPolicy
    {
        internal static PickupReassertChange Decide(bool pickup, bool crateWithdrawal, bool releases,
            bool vacant, bool inHand)
        {
            if (vacant && (pickup || crateWithdrawal && inHand)) return PickupReassertChange.Arm;
            return pickup || releases || !inHand ? PickupReassertChange.Cancel : PickupReassertChange.Keep;
        }
    }

    /// <summary>Host causal order per item/sender, without ownership or gameplay eligibility checks.</summary>
    internal sealed class ItemRequestOrder
    {
        private readonly Dictionary<uint, uint> _actions = new Dictionary<uint, uint>();
        private Dictionary<uint, PoseOrder> _poses;

        private struct PoseOrder
        {
            internal uint Request;
            internal long Tick;
        }

        // A reliable action can clear the render buffer after a pose with the same request
        // has already arrived. Keep the sender's ordering independently of that buffer.
        internal bool AcceptPose(uint actor, uint request, long tick)
        {
            if (!Accept(actor, request, pose: true)) return false;
            if (_poses == null) _poses = new Dictionary<uint, PoseOrder>();
            if (_poses.TryGetValue(actor, out var previous))
            {
                int order = request == 0 || previous.Request == 0
                    ? 0 : unchecked((int)(request - previous.Request));
                if (order < 0 || (order == 0 && tick < previous.Tick)) return false;
            }
            _poses[actor] = new PoseOrder { Request = request, Tick = tick };
            return true;
        }

        internal void Clear()
        {
            _actions.Clear();
            _poses?.Clear();
        }

        internal void RemoveActor(uint actor)
        {
            _actions.Remove(actor);
            _poses?.Remove(actor);
        }

        internal bool WouldAccept(uint actor, uint request, bool pose)
        {
            if (request == 0) return true;
            uint previous;
            if (_actions.TryGetValue(actor, out previous))
            {
                int delta = unchecked((int)(request - previous));
                if (delta < 0 || (!pose && delta == 0)) return false;
            }
            return true;
        }

        internal bool Accept(uint actor, uint request, bool pose)
        {
            if (request == 0) return true; // manifest and older domain requests have no local prediction.
            uint previous;
            if (_actions.TryGetValue(actor, out previous))
            {
                int delta = unchecked((int)(request - previous));
                if (delta < 0 || (!pose && delta == 0)) return false;
            }
            if (!pose) _actions[actor] = request;
            return true;
        }
    }

    /// <summary>Host: tracks the latest non-ageing content revision authored by the host or another
    /// player so a holder's Drop or hand report built from an older revision preserves the newer contents.</summary>
    internal struct ItemContentEpoch
    {
        private uint _revision;
        private uint _author;
        private bool _strict;

        internal void Record(uint revision, uint author, bool strict = false)
        {
            if (revision == 0 || author == 0) return;
            _revision = revision;
            _author = author;
            _strict = strict;
        }

        internal bool SupersedesClientScalars(uint actor, uint knownRevision)
            => _revision != 0 && (_strict || _author != actor) &&
               (knownRevision == 0 || unchecked((int)(_revision - knownRevision)) > 0);
    }

    internal sealed class PendingItemStateQueue<T>
    {
        private struct Entry
        {
            internal T State;
            internal float Time;
        }

        private readonly int _capacity;
        private readonly float _timeout;
        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private readonly List<int> _scratch = new List<int>();

        internal PendingItemStateQueue(int capacity, float timeout)
        {
            _capacity = capacity;
            _timeout = timeout;
        }

        internal int Count => _entries.Count;

        internal void Clear()
        {
            _entries.Clear();
            _scratch.Clear();
        }

        internal bool Remove(int instanceId) => _entries.Remove(instanceId);

        internal void Receive(int instanceId, T state, float now, Func<T, bool> tryApply)
        {
            if (instanceId == 0) return;
            if (tryApply(state))
            {
                _entries.Remove(instanceId);
                return;
            }
            if (_entries.ContainsKey(instanceId) || _entries.Count < _capacity)
                _entries[instanceId] = new Entry { State = state, Time = now };
        }

        internal void Drain(float now, Func<T, bool> tryApply)
        {
            if (_entries.Count == 0) return;
            _scratch.Clear();
            foreach (var kv in _entries)
                if (now - kv.Value.Time > _timeout || tryApply(kv.Value.State))
                    _scratch.Add(kv.Key);
            for (int i = 0; i < _scratch.Count; i++)
                _entries.Remove(_scratch[i]);
            _scratch.Clear();
        }
    }
}
