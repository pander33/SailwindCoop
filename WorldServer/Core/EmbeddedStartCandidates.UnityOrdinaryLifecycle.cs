#if EMBEDDED_OWNER_UNITY_QA
using System;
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
            exactHost.PollNetwork();
            // The pump invokes application callbacks. A callback can retire
            // this candidate, change policy, or take storage into recovery.
            // Never inspect or retire a replacement as if it were this one.
            return OwnsExactHealthy() && HasExistingOrdinaryQaPolicy(exactOwner, exactWitness) &&
                ownsLiveLease() && OwnsExactHealthy();
        }
    }
}
#endif
