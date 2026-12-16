using System.Collections.Generic;
using System.Diagnostics;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private readonly EoTraderVisualLease _traderVisuals = new EoTraderVisualLease();
        private double _lastTradersAt = -1;
        private static double TraderSeconds => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        private EoTraderVisualMsg CurrentEoTraders() => !CargoPriceGridActive &&
            _traderVisuals.Current(TraderSeconds) is EoTraderVisualMsg view && view.Actors.Length != 0 ? view : null;

        private bool HandleEoTraders(EoTraderVisualMsg view, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (CargoPriceGridActive || sender == null || !sender.IsPlaying || !sender.IsBubbleLeader ||
                _primaryEconomyNetId == 0 || sender.NetId != _primaryEconomyNetId ||
                (sender.ModFeatures & EoTraderVisualMsg.Feature) != EoTraderVisualMsg.Feature ||
                view == null || view.Source != 0 || !view.Valid() ||
                !EoTraderVisualMsg.NearXZ(view.Center, sender.RealPos, EoTraderVisualMsg.CoverageMeters))
                return false;
            double now = TraderSeconds;
            if (_lastTradersAt >= 0 && now - _lastTradersAt < 0.1) return false;

            var accepted = new EoTraderVisualMsg
            {
                Center = view.Center, Sequence = view.Sequence, Source = sender.NetId,
                Actors = (EoTraderVisualMsg.Entry[])view.Actors.Clone()
            };
            if (!_traderVisuals.Receive(accepted, now)) return false;
            _lastTradersAt = now;
            PublishEoTraders(accepted, transport, peers);
            return true;
        }

        private static void PublishEoTraders(EoTraderVisualMsg accepted, IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers)
        {
            // Different crews in the same harbour may have separate bubbles.
            if (transport != null && peers != null)
                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (peer == null || peer.NetId == accepted.Source || !peer.IsPlaying || peer.SessionId == 0 ||
                        (peer.ModFeatures & EoTraderVisualMsg.Feature) != EoTraderVisualMsg.Feature ||
                        !EoTraderVisualMsg.NearXZ(peer.RealPos, accepted.Center, EoTraderVisualMsg.CoverageMeters + 400f))
                        continue;
                    transport.SendToPeer(peer.SessionId, PeerExt.ChannelFor(accepted.Type), DeliveryMethod.ReliableOrdered, accepted);
                }
        }

        private void RetireEoTraders(IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            var last = CurrentEoTraders();
            ResetEoTraders(); // do not send stale baselines while the server is electing a successor
            if (last == null || last.Sequence == ulong.MaxValue) return;
            PublishEoTraders(new EoTraderVisualMsg
            { Source = last.Source, Sequence = last.Sequence + 1, Center = last.Center }, transport, peers);
        }

        private void ResetEoTraders()
        {
            _traderVisuals.Clear();
            _lastTradersAt = -1;
        }
    }
}
