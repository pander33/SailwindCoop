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

        internal uint NextNativeWaterOperation()
        {
            // ItemSync may rebuild its registry during a live session. Keep
            // this ordered request sequence with the connection instead.
            if (++_nextNativeWaterOperation == 0) ++_nextNativeWaterOperation;
            return _nextNativeWaterOperation;
        }
        private readonly List<NativeWaterCommitWire.Detached> _pendingDetachedWater = new List<NativeWaterCommitWire.Detached>();
        private readonly List<NativeWaterProjection.Commit> _pendingNativeWaterCommits = new List<NativeWaterProjection.Commit>();

        private void ResetNativeWater()
        {
            DeckCharts = RequiresAtomicNativeWater = false;
            _nextNativeWaterOperation = 0;
            _pendingNativeWaterCommits.Clear();
            _pendingDetachedWater.Clear();
        }

        private void TickNativeWater()
        {
            for (int i = 0; i < _pendingDetachedWater.Count;)
            {
                var detached = _pendingDetachedWater[i];
                if (!detached.Authority.Matches(NativeWaterScope))
                { _pendingDetachedWater.RemoveAt(i); continue; }
                if (ItemSync.Instance?.ApplyDetachedNativeWater(detached) != true) { ++i; continue; }
                if (AssignedNetId == detached.Authority.Leader)
                    SendMarketEnvelope(NativeWaterCommitWire.Pack(detached));
                // When the server switches this operation to independent delivery,
                // the other endpoint may no longer be present in this scene. The
                // old paired row must not hold subsequent work for this live end.
                _pendingNativeWaterCommits.RemoveAll(commit => detached.Matches(commit));
                _pendingDetachedWater.RemoveAt(i);
            }
            if (_pendingNativeWaterCommits.Count == 0) return;
            var blocked = new HashSet<uint>();
            for (int i = 0; i < _pendingNativeWaterCommits.Count;)
            {
                var commit = _pendingNativeWaterCommits[i];
                if (!commit.Intent.Authority.Matches(NativeWaterScope))
                { _pendingNativeWaterCommits.RemoveAt(i); continue; }
                if (blocked.Contains(commit.Source.Instance) || blocked.Contains(commit.Target.Instance) ||
                    ItemSync.Instance?.ApplyNativeWaterCommit(commit) != true)
                {
                    blocked.Add(commit.Source.Instance);
                    blocked.Add(commit.Target.Instance);
                    ++i;
                    continue;
                }
                if (AssignedNetId == commit.Intent.Authority.Leader)
                    SendMarketEnvelope(NativeWaterCommitWire.Pack(commit));
                _pendingNativeWaterCommits.RemoveAt(i);
            }
        }

        internal NativeWaterProjection.Scope NativeWaterScope =>
            new NativeWaterProjection.Scope(WorldEpoch, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, _authority.LeaderNetId);

        private void ReceiveNativeWater(WorldAdminEnvelopeMsg message)
        {
            if (!RequiresAtomicNativeWater || State != DedicatedClientState.Playing)
                return;
            if (NativeWaterCommitWire.TryIntent(message, out var intent) && intent.Authority.Matches(NativeWaterScope) &&
                AssignedNetId == intent.Authority.Leader &&
                ItemSync.Instance?.TryPrepareNativeWater(intent, out var proposal) == true)
                SendMarketEnvelope(NativeWaterCommitWire.Pack(proposal));
            else if (NativeWaterCommitWire.TryDetached(message, out var detached) &&
                detached.Authority.Matches(NativeWaterScope))
            {
                if (_pendingDetachedWater.Count < 256 && !_pendingDetachedWater.Exists(x =>
                    x.Actor == detached.Actor && x.Operation == detached.Operation && x.Target == detached.Target &&
                    x.Authority.Matches(detached.Authority)))
                    _pendingDetachedWater.Add(detached);
                TickNativeWater();
            }
            else if (NativeWaterCommitWire.TryCommit(message, out var commit) &&
                commit.Intent.Authority.Matches(NativeWaterScope))
            {
                if (_pendingNativeWaterCommits.Count < 128 && !_pendingNativeWaterCommits.Exists(x =>
                    x.Intent.Actor == commit.Intent.Actor && x.Intent.Operation == commit.Intent.Operation &&
                    x.Intent.Authority.Matches(commit.Intent.Authority)))
                    _pendingNativeWaterCommits.Add(commit);
                TickNativeWater();
            }
        }
    }
}