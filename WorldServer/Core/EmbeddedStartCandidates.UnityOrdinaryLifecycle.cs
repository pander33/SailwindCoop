#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // The ordinary pump silently ignores disposed/recovery/final-drain
        // hosts; a private candidate must retire its socket on those cuts.
        internal bool CanRetainUnityQaOrdinaryPump =>
            !_disposed && !IsDraining && _finalDrainPhase == FinalDrainPhase.NotStarted;
    }

    internal sealed partial class EmbeddedStartCandidates
    {
        private EmbeddedUnityQaOwnerPin _ordinaryQaOwner;
        private string _ordinaryQaWitness, _preflightQaWitness;
        private FixedTickCadence _ordinaryCadence;

        // Only the isolated New fixture may seed its initially empty list.
        // A Continue must already name this exact key, with no administrator.
        internal bool TryPrepareUnityQaAccess(Ticket ticket, EmbeddedUnityQaOwnerPin pin)
        {
            if (!CanOpenUnityQaCandidate(ticket) || pin?.PublicKey?.Length != 64) return false;
            var config = _prepared.Config;
            if (config.AdminIds.Count != 0 || !string.IsNullOrEmpty(config.AdminToken) ||
                config.BlacklistIds.Count != 0) return false;
            if (ticket.Selection.IsNew)
            {
                if (!_prepared.CreatedNewConfig || config.WhitelistIds.Count != 0) return false;
                // ToFields retains the new list for the guarded first config publication.
                config.WhitelistIds.Add(pin.PublicKey);
            }
            if (config.WhitelistIds.Count != 1 ||
                !string.Equals(config.WhitelistIds[0], pin.PublicKey, StringComparison.OrdinalIgnoreCase)) return false;
            _prepared.PrivateOwner = pin;
            return true;
        }

        internal bool HasUnityQaOrdinaryLifecycle(Ticket ticket) =>
            OwnsUnityQaCandidate(ticket) && _ordinaryQaOwner != null;

        private bool HasExistingOrdinaryQaPolicy(EmbeddedUnityQaOwnerPin pin, string witness) =>
            witness != null && string.Equals(witness, _preflightQaWitness, StringComparison.OrdinalIgnoreCase) &&
            pin != null && _host?.CanRetainUnityQaOrdinaryPump == true &&
            _host.Identity?.HasExclusiveExistingQaAcl(pin.PublicKey) == true &&
            EmbeddedUnityManifestQa.MatchesApprovedWitness(_host.ModSharing?.GetSnapshot(0), witness);

        // The serialized private controller is the sole holder of this
        // candidate table and supplies the exact lease predicate. It is an
        // intra-assembly lifetime check, not an authorization boundary.
        internal bool TryBindStagedUnityQaOrdinary(Ticket ticket, EmbeddedUnityQaOwnerPin pin,
            string witness, Func<bool> ownsLiveLease, out int port)
        {
            port = 0;
            if (ownsLiveLease == null || !ownsLiveLease() || !CanVerifyUnityQaManifest(ticket) ||
                _ordinaryQaOwner != null) return false;
            var exactHost = _host;
            var exactTransport = _transport;
            if (!HasExistingOrdinaryQaPolicy(pin, witness) || !ownsLiveLease() || !CanVerifyUnityQaManifest(ticket) ||
                !ReferenceEquals(_host, exactHost) || !ReferenceEquals(_transport, exactTransport) ||
                !exactHost.CanRetainUnityQaOrdinaryPump || !exactTransport.TryBindUnityQaOrdinaryLoopback())
                return false;
            _ordinaryQaOwner = pin;
            _ordinaryQaWitness = witness;
            _ordinaryCadence = new FixedTickCadence(Stopwatch.Frequency, exactHost.Config.TicksPerSecond,
                Stopwatch.GetTimestamp(), immediate: false);
            port = exactTransport.BoundPort;
            return true;
        }

        internal bool TryPollStagedUnityQaOrdinary(Ticket ticket, Func<bool> ownsLiveLease)
        {
            if (ownsLiveLease == null || !ownsLiveLease() || !HasUnityQaOrdinaryLifecycle(ticket)) return false;
            var exactHost = _host;
            var exactTransport = _transport;
            var exactOwner = _ordinaryQaOwner;
            var exactWitness = _ordinaryQaWitness;
            bool OwnsExactHealthy() =>
                HasUnityQaOrdinaryLifecycle(ticket) && ReferenceEquals(_host, exactHost) &&
                ReferenceEquals(_transport, exactTransport) && ReferenceEquals(_ordinaryQaOwner, exactOwner) &&
                string.Equals(_ordinaryQaWitness, exactWitness, StringComparison.Ordinal) &&
                exactHost?.CanRetainUnityQaOrdinaryPump == true && exactTransport?.IsBoundUnityQaOrdinary == true;

            if (!OwnsExactHealthy() || !HasExistingOrdinaryQaPolicy(exactOwner, exactWitness) ||
                !ownsLiveLease() || !OwnsExactHealthy()) return false;
            if (exactTransport.ReconcileUnityQaGuestObservation() &&
                (!OwnsExactHealthy() || !ownsLiveLease() || !OwnsExactHealthy())) return false;
            try
            {
                int steps = _ordinaryCadence.TakeEmbeddedTicks(Stopwatch.GetTimestamp());
                if (steps == 0) exactHost.PollNetwork();
                for (int i = 0; i < steps; i++)
                {
                    if (i != 0 && (!OwnsExactHealthy() || !ownsLiveLease() || !OwnsExactHealthy())) return false;
                    exactHost.Tick(exactHost.ClockMs);
                }
            }
            finally { exactTransport.ReconcileUnityQaGuestObservation(); }
            // The pump invokes application callbacks. A callback can retire
            // this candidate, change policy, or take storage into recovery.
            // Never inspect or retire a replacement as if it were this one.
            return OwnsExactHealthy() && HasExistingOrdinaryQaPolicy(exactOwner, exactWitness) &&
                ownsLiveLease() && OwnsExactHealthy();
        }
    }
}
#endif
