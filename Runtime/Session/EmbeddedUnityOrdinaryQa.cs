#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        internal bool TryPreparePrivateUnityQaAccess(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt) =>
            CanAdvanceOwnerAttempt(preparation, attempt) &&
            TryRevalidatePrivateUnityOwnerSelection(preparation, out _) &&
            preparation.Profile != null &&
            _startCandidates.CanUseSelectedOwnerAccess(preparation.Candidate, preparation.Profile.KeyPath,
                preparation.Profile.PlayerId, preparation.Profile.PublicKey) &&
            preparation.Client.TryLoadPrivateOwnerIdentity(preparation.Pin) &&
            CanAdvanceOwnerAttempt(preparation, attempt) &&
            _startCandidates.TryPrepareUnityQaAccess(preparation.Candidate, preparation.Pin);

        internal bool TryPreflightPrivateUnityQaOrdinary(UnityOwnerPreparation preparation,
            EmbeddedOwnerAttempt attempt, string witness) =>
            CanAdvanceOwnerAttempt(preparation, attempt) &&
            TryPreflightPrivateUnityQaManifestCore(preparation, witness,
                () => CanAdvanceOwnerAttempt(preparation, attempt)) &&
            CanAdvanceOwnerAttempt(preparation, attempt);

        internal bool TryBindPrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt,
            string witness, out int port)
        {
            port = 0;
            bool OwnsLiveLease() => CanAdvanceOwnerAttempt(preparation, attempt);
            if (!OwnsLiveLease() || !_startCandidates.CanVerifyUnityQaManifest(preparation.Candidate)) return false;
            bool retained = false;
            try
            {
                if (!TryRevalidatePrivateUnityOwnerSelection(preparation, out var pin) || !OwnsLiveLease()) return false;
                if (!_startCandidates.TryBindStagedUnityQaOrdinary(preparation.Candidate, pin, witness, OwnsLiveLease,
                    out int boundPort) || !OwnsLiveLease()) return false;
                port = boundPort;
                return retained = true;
            }
            finally
            {
                if (!retained) TryCancelOwnerPreparation(preparation);
            }
        }

        internal bool TryPollPrivateUnityQaOrdinary(UnityOwnerPreparation preparation, EmbeddedOwnerAttempt attempt)
        {
            bool OwnsLiveLease() => CanAdvanceOwnerAttempt(preparation, attempt);
            if (!OwnsLiveLease() || !_startCandidates.HasUnityQaOrdinaryLifecycle(preparation.Candidate)) return false;
            bool retained = false;
            try
            {
                return retained = _startCandidates.TryPollStagedUnityQaOrdinary(preparation.Candidate, OwnsLiveLease) &&
                    OwnsLiveLease();
            }
            finally
            {
                if (!retained) TryCancelOwnerPreparation(preparation);
            }
        }
        // The existing exact candidate cancel/Stop/Dispose owns socket teardown.
    }
}
#endif
