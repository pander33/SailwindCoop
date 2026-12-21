#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private bool CanAdvancePrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedUnityWholeAttempt attempt)
        {
            if (attempt == null || !ReferenceEquals(_unityQaWholeAttempt, attempt) ||
                !IsCurrentUnityQaOwner(preparation) || !attempt.CanAdvance(preparation)) return false;
            return ReferenceEquals(_unityQaWholeAttempt, attempt) && IsCurrentUnityQaOwner(preparation);
        }

        // Claim the deadline before opening, catalog, bind or pump.
        internal bool TryPreparePrivateUnityQaOrdinary(DedicatedClientSession client, PlayableWorldSelection selection,
            out UnityOwnerPreparation preparation, out EmbeddedUnityWholeAttempt attempt)
        {
            preparation = null;
            attempt = null;
            if (!TryPreparePrivateUnityQaOwner(client, selection, out var exact)) return false;
            bool retained = false;
            try
            {
                if (!TryBeginPrivateUnityWholeAttempt(exact, out var lease) ||
                    !CanAdvancePrivateUnityQaOrdinary(exact, lease)) return false;
                preparation = exact;
                attempt = lease;
                return retained = true;
            }
            finally
            {
                if (!retained) TryCancelPrivateUnityQaOwner(exact);
            }
        }

        internal bool TryPreparePrivateUnityQaAccess(UnityOwnerPreparation preparation, EmbeddedUnityWholeAttempt attempt) =>
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt) &&
            preparation.Client.TryLoadPrivateOwnerIdentity(preparation.Pin) &&
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt) &&
            _startCandidates.TryPrepareUnityQaAccess(preparation.Candidate, preparation.Pin);

        internal bool TryOpenPrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedUnityWholeAttempt attempt) =>
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt) &&
            TryOpenPrivateUnityQaOwnerCore(preparation, () => CanAdvancePrivateUnityQaOrdinary(preparation, attempt)) &&
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt);

        internal bool TryPreflightPrivateUnityQaOrdinary(UnityOwnerPreparation preparation,
            EmbeddedUnityWholeAttempt attempt, string witness) =>
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt) &&
            TryPreflightPrivateUnityQaManifestCore(preparation, witness,
                () => CanAdvancePrivateUnityQaOrdinary(preparation, attempt)) &&
            CanAdvancePrivateUnityQaOrdinary(preparation, attempt);

        internal bool TryBindPrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedUnityWholeAttempt attempt,
            string witness, out int port)
        {
            port = 0;
            bool OwnsLiveLease() => CanAdvancePrivateUnityQaOrdinary(preparation, attempt);
            if (!OwnsLiveLease() || !_startCandidates.CanVerifyUnityQaManifest(preparation.Candidate)) return false;
            bool retained = false;
            try
            {
                if (!IsolatedUnityQa.TryGetOwnerCandidateWorld(out var world) ||
                    !string.Equals(preparation.Candidate.WorldDirectory, world, StringComparison.OrdinalIgnoreCase) ||
                    !preparation.Client.TryPinPrivateUnityOwner(out var pin) || !preparation.Pin.Matches(pin) ||
                    !OwnsLiveLease()) return false;
                if (!_startCandidates.TryBindStagedUnityQaOrdinary(preparation.Candidate, pin, witness, OwnsLiveLease,
                    out int boundPort) || !OwnsLiveLease()) return false;
                port = boundPort;
                return retained = true;
            }
            finally
            {
                if (!retained) TryCancelPrivateUnityQaOwner(preparation);
            }
        }

        internal bool TryPollPrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedUnityWholeAttempt attempt)
        {
            bool OwnsLiveLease() => CanAdvancePrivateUnityQaOrdinary(preparation, attempt);
            if (!OwnsLiveLease() || !_startCandidates.HasUnityQaOrdinaryLifecycle(preparation.Candidate)) return false;
            bool retained = false;
            try
            {
                return retained = _startCandidates.TryPollStagedUnityQaOrdinary(preparation.Candidate, OwnsLiveLease) &&
                    OwnsLiveLease();
            }
            finally
            {
                if (!retained) TryCancelPrivateUnityQaOwner(preparation);
            }
        }
        // The existing exact candidate cancel/Stop/Dispose owns socket teardown.
    }
}
#endif
