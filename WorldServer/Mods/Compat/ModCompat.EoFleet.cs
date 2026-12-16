using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        internal const string EoFleetSidecar = "compat:eo-124-npc-fleet-v1";
        private byte[] _eoFleet;
        private bool _eoFleetInvalid;
        private double _eoFleetClock;
        private Guid _fleetWriterLease, _fleetViewerLease;
        private ulong _fleetWriterSequence, _fleetViewerSequence;
        private double _fleetWrittenAt = -1;
        private readonly Dictionary<uint, double> _fleetQueries = new Dictionary<uint, double>();

        internal bool EoLogicalFleetEnabled => !CargoPriceGridActive;
        internal static bool SupportsEoFleet(ModCompatSenderContext peer) =>
            peer != null && peer.IsPlaying && peer.SessionId != 0 &&
            (peer.ModFeatures & EoTraderFleetMsg.Feature) == EoTraderFleetMsg.Feature;

        private void LoadEoFleet()
        {
            _eoFleet = null;
            _eoFleetInvalid = false;
            _eoFleetClock = 0;
            _fleetViewerLease = Guid.NewGuid();
            _fleetViewerSequence = 0;
            _fleetQueries.Clear();
            RenewEoFleetWriter();
            if (!_db.Sidecars.TryGetValue(EoFleetSidecar, out var saved)) return;
            try
            {
                _eoFleetClock = EoTraderFleetState.Decode(saved).TrafficTime;
                _eoFleet = (byte[])saved.Clone();
                _fleetViewerSequence = 1;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is ArgumentException || ex is FormatException)
            {
                // A bad checkpoint must not silently bootstrap a new independent
                // economy/fleet over the previous canonical state.
                _eoFleetInvalid = true;
            }
        }

        private void RenewEoFleetWriter()
        {
            _fleetWriterLease = Guid.NewGuid();
            _fleetWriterSequence = 0;
            _fleetWrittenAt = -1;
        }

        private EoTraderFleetMsg CurrentEoFleetView() => EoLogicalFleetEnabled && _eoFleet != null
            ? new EoTraderFleetMsg { Stage = EoTraderFleetMsg.Phase.View, Lease = _fleetViewerLease,
                Sequence = _fleetViewerSequence, Data = _eoFleet } : null;

        private EoTraderFleetMsg EoFleetSeed() => EoLogicalFleetEnabled && !_eoFleetInvalid
            ? new EoTraderFleetMsg { Stage = EoTraderFleetMsg.Phase.Seed, Lease = _fleetWriterLease,
                Data = _eoFleet ?? Array.Empty<byte>() } : null;

        private static void SendEoFleet(IWorldServerTransport transport, ModCompatSenderContext peer, EoTraderFleetMsg msg)
        {
            if (transport != null && msg != null && SupportsEoFleet(peer))
                transport.SendToPeer(peer.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, msg);
        }

        private bool HandleEoFleet(EoTraderFleetMsg msg, ModCompatSenderContext sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!EoLogicalFleetEnabled || !SupportsEoFleet(sender) || msg == null) return false;
            bool issuer = sender.IsBubbleLeader && sender.NetId != 0 && sender.NetId == _primaryEconomyNetId;
            double now = TraderSeconds;
            if (msg.Stage == EoTraderFleetMsg.Phase.Query)
            {
                if (_fleetQueries.TryGetValue(sender.NetId, out double sentAt) && now - sentAt < 1) return false;
                _fleetQueries[sender.NetId] = now;
                SendEoFleet(transport, sender, issuer ? EoFleetSeed() : CurrentEoFleetView());
                return true;
            }

            return false; // Standalone fleet offers must never become durable without their market checkpoint.
        }

        private bool TryPreparePairedFleet(EoTraderFleetMsg msg, ModCompatSenderContext sender, out double clock)
        {
            clock = 0;
            if (msg == null || !EoLogicalFleetEnabled || !SupportsEoFleet(sender) ||
                !sender.IsBubbleLeader || sender.NetId != _primaryEconomyNetId || _eoFleetInvalid || msg.Stage != EoTraderFleetMsg.Phase.Publish ||
                msg.Lease != _fleetWriterLease || msg.Sequence <= _fleetWriterSequence ||
                _fleetViewerSequence == ulong.MaxValue)
                return false;
            EoTraderFleetState snapshot;
            try { snapshot = EoTraderFleetState.Decode(msg.Data); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is ArgumentException || ex is FormatException)
            { return false; }
            if (snapshot.TrafficTime < _eoFleetClock) return false;
            clock = snapshot.TrafficTime;
            return true;
        }

        private void CommitPairedFleet(EoTraderFleetMsg msg, double clock, uint sender,
            IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            _eoFleetClock = clock;
            _fleetWriterSequence = msg.Sequence;
            _fleetWrittenAt = TraderSeconds;
            _eoFleet = (byte[])msg.Data.Clone();
            _db.Sidecars[EoFleetSidecar] = _eoFleet;
            _fleetViewerSequence++;
            var view = CurrentEoFleetView();
            if (peers != null)
                for (int i = 0; i < peers.Count; i++)
                    if (peers[i]?.NetId != sender) SendEoFleet(transport, peers[i], view);
        }

        internal void SendEoFleetGrant(IWorldServerTransport transport, ModCompatSenderContext authorityPeer)
        {
            if (authorityPeer?.NetId == _primaryEconomyNetId && authorityPeer?.IsBubbleLeader == true)
                SendEoFleet(transport, authorityPeer, EoFleetSeed());
        }
    }
}
