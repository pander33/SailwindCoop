using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>The economy authority publishes office snapshots through WorldServer.</summary>
    public sealed partial class OfficeStateSync
    {
        public static OfficeStateSync Instance { get; private set; }
        private const float CheckSeconds = 1f;
        private byte[] _sent, _pending;
        private float _checkAt;
        private bool _baselineRejected;

        public OfficeStateSync() { Instance = this; }

        public void Tick()
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            TickWageReceipts();
            // A dedicated catch-up may promote us before EO has created its World.State.
            // Apply the accepted baseline first, never publish our empty local office over it.
            if (!ApplyPending()) return;
            if (OfficeWagesPending || !EconomyOverhaulCompat.Present || Time.unscaledTime < _checkAt) return;
            if (!SessionGateway.IsEconomyAuthority())
            {
                _checkAt = Time.unscaledTime + CheckSeconds;
                if (SessionGateway.IsDedicatedPlaying) EconomyOverhaulCompat.RefreshCouncil();
                return;
            }
            PublishOfficeState();
        }

        // Called inline after a native guest payment as well as by the regular tick.
        // MarketChannel orders these snapshots with dedicated authority handovers.
        private void PublishOfficeState()
        {
            _checkAt = Time.unscaledTime + CheckSeconds;
            if (!SessionGateway.IsDedicatedPlaying || !SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul)) return;
            var data = Read();
            if (data == null || Same(data, _sent)) return;
            SessionGateway.SendMod(new OfficeStateMsg { Data = data }, ModFeatures.EconomyOverhaul, DeliveryMethod.ReliableOrdered);
            _sent = data;
        }

        public void Receive(OfficeStateMsg msg)
        {
            if ((!SessionGateway.IsDedicatedCatchingUp && SessionGateway.IsEconomyAuthority()) ||
                !SessionGateway.CanReceiveModState() || msg == null || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul)) return;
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
            // The next authority runs what waited: EO counts the days since the last paid midnight.
            if (!isAuthority) { ClearWagePreview(); ClearDeferred(); }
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
