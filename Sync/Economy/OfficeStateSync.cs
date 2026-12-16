using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Economy Overhaul 1.2.0's trade offices are the host's (<see cref="EconomyOverhaulCompat"/>): the
    /// host sends its office state to clients with EO when it changes, checked once a second, and to a
    /// client whose world has just loaded. Same shape as <see cref="FinancedCargoSync"/>.
    /// </summary>
    public sealed partial class OfficeStateSync
    {
        public static OfficeStateSync Instance { get; private set; }
        private const float CheckSeconds = 1f;
        private readonly CoopNet _net;
        private byte[] _sent, _pending;
        private float _checkAt;
        private bool _baselineRejected;

        public OfficeStateSync(CoopNet net) { _net = net; Instance = this; }

        public void Tick()
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            TickWageReceipts();
            // A dedicated catch-up may promote us before EO has created its World.State.
            // Apply the accepted baseline first, never publish our empty local office over it.
            if (!ApplyPending()) return;
            if (!SessionGateway.IsEconomyAuthority(_net) || OfficeWagesPending || !EconomyOverhaulCompat.Present) return;
            if (Time.unscaledTime < _checkAt) return;
            PublishOfficeState();
        }

        // Called inline after a native guest payment as well as by the regular tick.
        // MarketChannel orders these snapshots with dedicated authority handovers.
        private void PublishOfficeState()
        {
            _checkAt = Time.unscaledTime + CheckSeconds;
            if (SessionGateway.IsDedicatedPlaying)
            {
                var data = Read();
                if (data == null || Same(data, _sent)) return;
                SessionGateway.SendMod(_net, new OfficeStateMsg { Data = data }, ModFeatures.EconomyOverhaul, DeliveryMethod.ReliableOrdered);
                _sent = data;
                return;
            }
            var ready = _net.ReadyClientIds(ModFeatures.EconomyOverhaul);
            if (ready.Length == 0) return;
            var p2pData = Read();
            if (p2pData == null || Same(p2pData, _sent)) return;
            var msg = new OfficeStateMsg { Data = p2pData };
            foreach (uint id in ready) _net.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
            _sent = p2pData;
        }

        public void SendBaseline(NetPeer peer)
        {
            if (!SessionGateway.IsP2PHost(_net) || peer == null || _baselineRejected || _pending != null || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasPeerModFeature(_net, peer, ModFeatures.EconomyOverhaul)) return;
            var data = Read();
            if (data == null) return;
            peer.Send(new OfficeStateMsg { Data = data }, DeliveryMethod.ReliableOrdered);
            // The others get it from Tick if it changed; the joining peer now holds the current one.
            if (!Same(data, _sent))
            {
                _sent = data;
                uint joining = _net.PlayerNetIdForPeer(peer);
                var msg = new OfficeStateMsg { Data = data };
                foreach (uint id in _net.ReadyClientIds(ModFeatures.EconomyOverhaul))
                    if (id != joining) _net.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
            }
        }

        public void Receive(OfficeStateMsg msg)
        {
            if ((!SessionGateway.IsDedicatedCatchingUp && SessionGateway.IsEconomyAuthority(_net)) ||
                !SessionGateway.CanReceiveClientModState(_net) || msg == null || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasRemoteModFeature(_net, ModFeatures.EconomyOverhaul)) return;
            if (msg.Data == null || msg.Data.Length > OfficeStateMsg.MaxBytes) return;
            // ReliableOrdered snapshots are complete replacements, including an empty clear.
            _pending = (byte[])msg.Data.Clone();
            if (GameState.playing && !GameState.currentlyLoading) ApplyPending();
        }

        private bool ApplyPending()
        {
            if (_pending == null) return !_baselineRejected;
            if (!EconomyOverhaulCompat.OfficeWorldReady) return false;
            var data = _pending;
            _pending = null;
            _baselineRejected = !EconomyOverhaulCompat.WriteOffice(data);
            // Do not operate on or republish stale local office data after a
            // rejected authoritative snapshot. A newer valid baseline clears this.
            return !_baselineRejected;
        }

        public void OnEconomyAuthorityChanged(bool isAuthority)
        {
            _sent = null;
            _checkAt = 0f;
            if (!isAuthority) ClearWagePreview();
        }

        public void Clear() { _sent = _pending = null; _baselineRejected = false; _checkAt = 0; ClearWageReceipts(); }

        private static byte[] Read()
        {
            if (!EconomyOverhaulCompat.OfficeWorldReady) return null;
            var data = EconomyOverhaulCompat.ReadOffice();
            if (data != null && data.Length > OfficeStateMsg.MaxBytes)
            {
                Plugin.Logger.LogWarning("[OfficeStateSync] office state too large to send: " + data.Length + " bytes");
                return null;
            }
            return data;
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
