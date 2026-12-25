using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void SendScopedJoinRefresh(WorldClientSession s, ScopedJoinFence applied)
        {
            long logicNowMs = CurrentLogicMs();
            PlayerRecord joinPlayer = null;
            lock (WalTx.SyncRoot)
            {
                WalTx.EnsureCommittedCutLocked();
                Wal.EnterCommittedRead();
                try
                {
                    if (s.ScopedResnapshotSent || s.ScopedGrantSent || !VerifyScopedJoinScope(s))
                    {
                        RequestScopedResnapshot(s, "applied-cut");
                        return;
                    }
                    if (s.Routing.BubbleId != applied.Bubble || s.Routing.BubbleEpoch != applied.Epoch)
                    {
                        RequestScopedResnapshot(s, "applied-route");
                        return;
                    }

                    uint seq0 = s.NextBarrierSeq++;
                    uint seq1 = s.NextBarrierSeq++;
                    uint seq2 = s.NextBarrierSeq++;
                    var refreshFence = new ScopedJoinFence(s.ScopedJoin, applied.Bubble, applied.Epoch, seq0, seq1, seq2);
                    if (!refreshFence.IsValid)
                    {
                        RequestScopedResnapshot(s, "refresh-fence");
                        return;
                    }

                    // Send native lamp baseline before step 3a (JoinRefresh) so a baseline failure
                    // restarts cleanly without leaving a partially sent JoinRefresh on the wire.
                    if (NativeLampSocketRuntime && !SendNativeLampBaseline(s, refreshFence.Bubble, refreshFence.Epoch))
                    {
                        RequestScopedResnapshot(s, "native-lamp-refresh");
                        return;
                    }

                    // Resolve support and shore item relevance against the same detached view.
                    // Keep the live player and the fence route unchanged through LiveGranted.
                    if (!Database.Players.TryGetValue(s.PlayerId, out var player))
                    {
                        RequestScopedResnapshot(s, "refresh-player");
                        return;
                    }
                    joinPlayer = player.Clone();
                    TryFallbackToStarterPier(joinPlayer);

                    s.CatchUpBarrierMaxSeq = seq2;
                    s.ScopedFence = refreshFence;
                    s.ScopedCoveredOperation = Database.LastOperationId;
                    s.ScopedCoveredRevision = Database.DomainRevision;

                    // a. JoinRefresh with the same key and route and three new barriers, on the interactive lane.
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinRefresh, refreshFence));

                    // b. Current snapshot on the bulk lane, replacing ScopedJoinItems. No journal writes.
                    SendCommittedJoinBootstrap(s, Database.ServerTick, joinPlayer);

                    // c. Three new barriers, one per lane.
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        new CatchUpBarrierMsg { SubscriptionId = s.SubscriptionId, ChannelIndex = PeerExt.InteractiveChannel, Seq = seq0 });
                    _transport.SendToPeer(s.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        new CatchUpBarrierMsg { SubscriptionId = s.SubscriptionId, ChannelIndex = PeerExt.MarketChannel, Seq = seq1 });
                    _transport.SendToPeer(s.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered,
                        new CatchUpBarrierMsg { SubscriptionId = s.SubscriptionId, ChannelIndex = PeerExt.BulkStateChannel, Seq = seq2 });

                    // d. LiveGranted with the new fence.
                    s.ScopedGrantSent = true;
                    SendScopedLiveGrant(s, refreshFence);
                }
                finally
                {
                    Wal.ExitCommittedRead();
                }
            }

            s.AboardBoatIndex = joinPlayer.SupportKind == SupportAnchorKind.Vessel ? joinPlayer.SupportBoatIndex : (ushort)0;
            s.Routing.RealPos = ResolveInitialSessionWorldPos(joinPlayer, s.SupportsInteractiveSpawn);
            // In-place item reconciliation clears authoritative cargo age; resend post-barrier.
            SendCargoAgeBaseline(s);
            CompleteJoinAdmission(s, logicNowMs);
        }
    }
}
