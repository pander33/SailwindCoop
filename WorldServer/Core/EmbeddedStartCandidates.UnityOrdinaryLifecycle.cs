#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        private EmbeddedUnityQaOwnerPin _ordinaryQaOwner;
        private string _ordinaryQaWitness, _preflightQaWitness;

        // Only the isolated New fixture may seed its initially empty list.
        // A Continue must already name this exact key, with no administrator.
        internal bool TryPrepareUnityQaAccess(Ticket ticket, EmbeddedUnityQaOwnerPin pin)
        {
            if (!CanOpenCandidate(ticket) || pin?.PublicKey?.Length != 64) return false;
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
            OwnsCandidate(ticket) && _ordinaryQaOwner != null;

        internal bool HasCurrentUnityQaOwnerPolicy(Ticket ticket) =>
            HasUnityQaOrdinaryLifecycle(ticket) && HasExistingOrdinaryQaPolicy(_ordinaryQaOwner, _ordinaryQaWitness);

        private bool HasExistingOrdinaryQaPolicy(EmbeddedUnityQaOwnerPin pin, string witness) =>
            witness != null && string.Equals(witness, _preflightQaWitness, StringComparison.OrdinalIgnoreCase) &&
            pin != null && _host?.CanPumpEmbeddedWorld == true &&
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
                !exactHost.CanPumpEmbeddedWorld || !TryBindOwnerLoopback(ticket, pin.PlayerId, pin.PublicKey, out port))
                return false;
            _ordinaryQaOwner = pin;
            _ordinaryQaWitness = witness;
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
                exactHost?.CanPumpEmbeddedWorld == true && exactTransport?.IsBoundEmbeddedOwnerLoopback == true;

            if (!OwnsExactHealthy() || !HasExistingOrdinaryQaPolicy(exactOwner, exactWitness) ||
                !ownsLiveLease() || !OwnsExactHealthy()) return false;
            if (exactTransport.ReconcileUnityQaGuestObservation() &&
                (!OwnsExactHealthy() || !ownsLiveLease() || !OwnsExactHealthy())) return false;
            try
            {
                if (!TryPollOwner(ticket, ownsLiveLease)) return false;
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
