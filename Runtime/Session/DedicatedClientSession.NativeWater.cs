using System;
using SailwindCoop.Net;
using System.Collections.Generic;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool DeckCharts { get; private set; }
        internal bool RequiresAtomicNativeWater { get; private set; }
        private uint _nextNativeWaterOperation;
        // A4 observes the local send boundary. Allocating an operation can precede a failed proposal.
        private NativeWaterCommitWire.Intent LastSentNativeWaterIntent { get; set; }

        internal uint NextNativeWaterOperation()
        {
            // ItemSync may rebuild its registry during a live session. Keep
            // this ordered request sequence with the connection instead.
            if (++_nextNativeWaterOperation == 0) ++_nextNativeWaterOperation;
            return _nextNativeWaterOperation;
        }
        private Func<NativeWaterCommitWire.Detached, bool> _projectObservedWater;
        private readonly NativeWaterProjection.ObserverInbox _nativeWaterObserverInbox = new NativeWaterProjection.ObserverInbox();
        private readonly List<NativeWaterCommitWire.Detached> _pendingDetachedWater = new List<NativeWaterCommitWire.Detached>();
        // A bounded subset of the scoped join mailbox. A scene item can materialize
        // after grant, and the original writer's bubble need not be ours.
        private readonly List<NativeWaterCommitWire.Detached> _pendingJoinWater = new List<NativeWaterCommitWire.Detached>();
        private readonly List<NativeWaterProjection.Commit> _pendingNativeWaterCommits = new List<NativeWaterProjection.Commit>();

        private void ResetNativeWater()
        {
            DeckCharts = RequiresAtomicNativeWater = false;
            _nextNativeWaterOperation = 0;
            LastSentNativeWaterIntent = default;
            _nativeWaterObserverInbox.Clear();
            _pendingNativeWaterCommits.Clear();
            _pendingDetachedWater.Clear();
            _pendingJoinWater.Clear();
        }

        private void TickNativeWater()
        {
            for (int i = _pendingJoinWater.Count - 1; i >= 0; --i)
                if (ProjectObservedNativeWater(_pendingJoinWater[i])) _pendingJoinWater.RemoveAt(i);
            _nativeWaterObserverInbox.Drain(NativeWaterScope, _projectObservedWater ??= ProjectObservedNativeWater);
            for (int i = 0; i < _pendingDetachedWater.Count;)
            {
                var detached = _pendingDetachedWater[i];
                if (!detached.Authority.Matches(NativeWaterScope))
                { _pendingDetachedWater.RemoveAt(i); continue; }
                if (ItemSync.Instance?.ApplyDetachedNativeWater(detached) != true) { ++i; continue; }
                if (AssignedNetId == detached.Authority.Leader)
                    Send(NativeWaterCommitWire.Pack(detached)); // default ReliableOrdered on Interactive
                // When the server switches this operation to independent delivery,
                // the other endpoint may no longer be present in this scene. The
                // old paired row must not hold subsequent work for this live end.
                _pendingNativeWaterCommits.RemoveAll(commit =>
                {
                    if (!detached.Matches(commit)) return false;
                    // The server intentionally no longer sends the private
                    // sibling to the bubble. This copy had already authenticated
                    // the pair; install only a still-local hand/belt sibling.
                    ItemSync.Instance?.ProjectOwnNativeWater(commit);
                    return true;
                });
                _pendingDetachedWater.RemoveAt(i);
            }
            if (_pendingNativeWaterCommits.Count == 0) return;
            var blocked = new HashSet<uint>();
            for (int i = 0; i < _pendingNativeWaterCommits.Count;)
            {
                var commit = _pendingNativeWaterCommits[i];
                if (!commit.Intent.Authority.Matches(NativeWaterScope))
                { _pendingNativeWaterCommits.RemoveAt(i); continue; }
                if (blocked.Contains(commit.Source.Instance) || blocked.Contains(commit.Target.Instance))
                {
                    ItemSync.Instance?.ProjectOwnNativeWater(commit);
                    blocked.Add(commit.Source.Instance);
                    blocked.Add(commit.Target.Instance);
                    ++i;
                    continue;
                }
                if (!NativeWaterProjection.ProjectForSimulator(commit,
                        static pair => ItemSync.Instance?.ApplyNativeWaterCommit(pair) == true,
                        static pair => ItemSync.Instance?.ProjectOwnNativeWater(pair)))
                {
                    blocked.Add(commit.Source.Instance);
                    blocked.Add(commit.Target.Instance);
                    ++i;
                    continue;
                }
                if (AssignedNetId == commit.Intent.Authority.Leader)
                    Send(NativeWaterCommitWire.Pack(commit));
                _pendingNativeWaterCommits.RemoveAt(i);
            }
        }

        private bool ProjectObservedNativeWater(NativeWaterCommitWire.Detached endpoint) =>
            ItemLedger.IsTombstoned(endpoint.After.Instance) || ItemSync.Instance?.ApplyDetachedNativeWater(endpoint) == true;

        internal NativeWaterProjection.Scope NativeWaterScope =>
            new NativeWaterProjection.Scope(WorldEpoch, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, _authority.LeaderNetId);

        private void ReceiveNativeWater(WorldAdminEnvelopeMsg message)
        {
            if (!RequiresAtomicNativeWater || State != DedicatedClientState.Playing)
                return;
            if (NativeWaterCommitWire.TryIntent(message, out var intent) && intent.Authority.Matches(NativeWaterScope) &&
                AssignedNetId == intent.Authority.Leader &&
                ItemSync.Instance?.TryPrepareNativeWater(intent, out var proposal) == true)
                Send(NativeWaterCommitWire.Pack(proposal));
            else if (NativeWaterCommitWire.TryDetached(message, out var detached) &&
                detached.Authority.Matches(NativeWaterScope))
            {
                if (AssignedNetId != detached.Authority.Leader)
                    _nativeWaterObserverInbox.Enqueue(detached);
                else if (_pendingDetachedWater.Count < 256 && !_pendingDetachedWater.Exists(x =>
                    x.Actor == detached.Actor && x.Operation == detached.Operation && x.Target == detached.Target &&
                    x.Authority.Matches(detached.Authority)))
                    _pendingDetachedWater.Add(detached);
                TickNativeWater();
            }
            else if (NativeWaterCommitWire.TryCommit(message, out var commit) &&
                commit.Intent.Authority.Matches(NativeWaterScope))
            {
                if (AssignedNetId != commit.Intent.Authority.Leader)
                    _nativeWaterObserverInbox.Enqueue(commit);
                else if (_pendingNativeWaterCommits.Count < 128 && !_pendingNativeWaterCommits.Exists(x =>
                    x.Intent.Actor == commit.Intent.Actor && x.Intent.Operation == commit.Intent.Operation &&
                    x.Intent.Authority.Matches(commit.Intent.Authority)))
                    _pendingNativeWaterCommits.Add(commit);
                TickNativeWater();
            }
        }
    }
}
