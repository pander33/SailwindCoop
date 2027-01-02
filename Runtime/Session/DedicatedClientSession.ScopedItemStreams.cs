using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsScopedItemStreams { get; private set; }
        private bool _offeredScopedItemStreams;
        private NetDataWriter _scopedItemStreamOut;

        private bool TrySendScopedItemStream(INetMessage msg, DeliveryMethod method)
        {
            var anchor = msg as AnchorStateMsg;
            if (anchor == null && (!SupportsScopedItemStreams || !ScopedItemStreams.IsStream(msg.Type))) return false;
            if (State != DedicatedClientState.Playing || !_joinCommitted || !_authority.HasBubbleAssignment ||
                _authority.IsBubbleLeader != ScopedItemStreams.IsOriginState(msg.Type)) return true;
            if (anchor != null)
            {
                if (!_authority.SimulatesBoat(anchor.BoatIndex)) return true;
                if (!SupportsScopedAuthorityV1)
                {
                    if (!_anchorTransfers.TryGetValue(anchor.BoatIndex, out var cut) || cut.Transfer == 0) return true;
                    anchor.AuthorityTransfer = cut.Transfer;
                }
                else
                {
                    if (!_authority.TryGetActiveScopedLease(anchor.BoatIndex, out var lease) ||
                        BoatGenerationBook.Session.Get(anchor.BoatIndex) != lease.Generation) return true;
                    anchor.AuthorityTransfer = lease.Transfer;
                }
            }
            var writer = _scopedItemStreamOut ?? (_scopedItemStreamOut = new NetDataWriter());
            if (ScopedItemStreams.TryWrite(writer, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, AssignedNetId, msg) &&
                _serverPeer.SendWritten(writer, method))
                PeerExt.ReportOversized(MsgType.RelayStampedEnvelope, writer.Length);
            return true;
        }

        // Only the current reliable cut is retained. The item-deck fence has a
        // different meaning from the writer grant (a valid writer can precede the first pose).
        private readonly struct AnchorWriterCut
        {
            internal readonly uint Transfer;
            internal readonly bool Fenced;
            internal AnchorWriterCut(uint transfer, bool fenced) { Transfer = transfer; Fenced = fenced; }
            internal bool NeedsBaseline(AnchorWriterCut previous, bool routeChanged) =>
                Transfer != 0 && (routeChanged || previous.Transfer != Transfer || (previous.Fenced && !Fenced));
        }

        private readonly System.Collections.Generic.Dictionary<ushort,AnchorWriterCut> _anchorTransfers =
            new System.Collections.Generic.Dictionary<ushort,AnchorWriterCut>();

        // Values arrive exclusively via server-ordered assignment / deck fence messages.
        internal void InstallAnchorAssignment(BubbleAssignMsg assign, bool routeChanged)
        {
            var next = new System.Collections.Generic.Dictionary<ushort,AnchorWriterCut>();
            var fenced = new System.Collections.Generic.HashSet<ushort>(assign.FencedBoatIndices ?? System.Array.Empty<ushort>());
            int i = 0;
            if (assign.AnchorTransfers != null)
            {
                foreach (ushort boat in assign.SimulatedBoatIndices) next[boat] = new AnchorWriterCut(assign.AnchorTransfers[i++], fenced.Contains(boat));
                foreach (ushort boat in assign.SlavedBoatIndices) next[boat] = new AnchorWriterCut(assign.AnchorTransfers[i++], fenced.Contains(boat));
            }
            foreach (var old in _anchorTransfers)
            {
                bool removed = !next.TryGetValue(old.Key, out var value);
                if (routeChanged || removed || (old.Value.Transfer != 0 && old.Value.Transfer != value.Transfer))
                {
                    // A non-scoped transfer is the entire bubble's roster revision.
                    // The retained hull has the same writer and existing applied pose;
                    // invalidate only the anchor stream, not the hull pose readiness
                    // needed e.g. by a suspended pier refit preview.
                    bool resetBoatPoseReadiness = routeChanged || removed || SupportsScopedAuthorityV1;
                    CoopBehaviour.Instance?.Anchor?.ForgetRemoteWriter(old.Key, resetBoatPoseReadiness);
                }
            }

            // The assignment may already have activated the hull and tried to send
            // against the old table. Reannounce from Update only AFTER installing the cut.
            var refresh = new System.Collections.Generic.List<ushort>();
            foreach (var pair in next)
            {
                _anchorTransfers.TryGetValue(pair.Key, out var previous);
                if (pair.Value.NeedsBaseline(previous, routeChanged)) refresh.Add(pair.Key);
            }
            _anchorTransfers.Clear();
            foreach (var pair in next) _anchorTransfers.Add(pair.Key, pair.Value);
            foreach (ushort boat in refresh)
                CoopBehaviour.Instance?.Anchor?.RefreshAnchorBaseline(boat, _authority.IsBubbleLeader);
        }

        private void ObserveAnchorFence(in DeckFenceStateFrame frame)
        {
            if (!_anchorTransfers.TryGetValue(frame.BoatIndex, out var old)) return;
            var next = new AnchorWriterCut(frame.AuthorityTransfer, frame.Fenced);
            if (old.Transfer != 0 && old.Transfer != next.Transfer)
                CoopBehaviour.Instance?.Anchor?.ForgetRemoteWriter(frame.BoatIndex);
            _anchorTransfers[frame.BoatIndex] = next;
            if (next.NeedsBaseline(old, routeChanged: false))
                CoopBehaviour.Instance?.Anchor?.RefreshAnchorBaseline(frame.BoatIndex, _authority.IsBubbleLeader);
        }

        internal bool IsCurrentAnchorWriter(AnchorStateMsg a) =>
            a != null && State == DedicatedClientState.Playing && _authority.HasBubbleAssignment &&
            !_authority.IsBubbleLeader && _authority.DrivesRemoteBoat(a.BoatIndex) &&
            (SupportsScopedAuthorityV1 || !_authority.IsServerBoatFenced(a.BoatIndex)) &&
            _anchorTransfers.TryGetValue(a.BoatIndex, out var cut) && a.MatchesWriterScope(_authority.ActiveBubbleId,
                _authority.ActiveBubbleEpoch, _authority.LeaderNetId, cut.Transfer);

        internal bool IsCurrentAnchorRoute(AnchorStateMsg a) =>
            IsCurrentAnchorWriter(a) && BoatGenerationBook.Session.Compare(a.BoatIndex, a.Generation) == GenerationOrder.Current;

        // A queued request must keep the original grant, not acquire today's grant
        // just because replay runs under its original sender's envelope.
        internal readonly struct DeferredAnchorRequestScope
        {
            private readonly long _joinTicket;
            private readonly uint _bubble, _epoch, _transfer;

            internal DeferredAnchorRequestScope(long joinTicket, uint bubble, uint epoch, uint transfer)
            { _joinTicket = joinTicket; _bubble = bubble; _epoch = epoch; _transfer = transfer; }

            internal bool Matches(DeferredAnchorRequestScope current) =>
                _transfer != 0 && _joinTicket == current._joinTicket && _bubble == current._bubble &&
                _epoch == current._epoch && _transfer == current._transfer;
        }

        internal bool TryCaptureDeferredAnchorRequest(uint actor, ushort boat, out DeferredAnchorRequestScope scope)
        {
            scope = default;
            if (State != DedicatedClientState.Playing || !_authority.HasBubbleAssignment ||
                !_authority.IsBubbleLeader || !Bubbles.HasMember(actor) ||
                !_anchorTransfers.TryGetValue(boat, out var cut) || cut.Transfer == 0) return false;
            scope = new DeferredAnchorRequestScope(JoinTicket, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, cut.Transfer);
            return true;
        }

        internal bool IsCurrentDeferredAnchorRequest(uint actor, AnchorRequestMsg request, DeferredAnchorRequestScope original)
        {
            if (!TryCaptureDeferredAnchorRequest(actor, request.BoatIndex, out var current) ||
                !original.Matches(current) || !_authority.SimulatesBoat(request.BoatIndex) ||
                BoatGenerationBook.Session.Compare(request.BoatIndex, request.Generation) != GenerationOrder.Current) return false;
            if (!SupportsScopedAuthorityV1) return true;
            return _authority.TryGetActiveScopedLease(request.BoatIndex, out var lease) &&
                lease.Generation == request.Generation && lease.Transfer == _anchorTransfers[request.BoatIndex].Transfer;
        }

        private void ResetScopedItemStreams()
        {
            _anchorTransfers.Clear();
            SupportsScopedItemStreams = _offeredScopedItemStreams = false;
            if (_offeredLargeWorldBootstrap) CoopBehaviour.Instance?.Items?.SetWorldSnapshotItemBudget(false);
            _offeredLargeWorldBootstrap = false;
        }
    }
}
