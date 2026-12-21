#if EMBEDDED_OWNER_UNITY_QA
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private EmbeddedOwnerAttempt _unityQaWholeAttempt;

        // Obtain the exact attempt before any open, bind or network pump.
        private bool TryBeginPrivateUnityWholeAttempt(UnityOwnerPreparation preparation,
            out EmbeddedOwnerAttempt attempt)
        {
            attempt = null;
            if (!IsCurrentUnityQaOwner(preparation) || _unityQaWholeAttempt != null ||
                !_startCandidates.CanOpenUnityQaCandidate(preparation.Candidate)) return false;
            attempt = _unityQaWholeAttempt = new EmbeddedOwnerAttempt(preparation, () =>
            {
                if (ReferenceEquals(_unityQaOwner, preparation))
                    TryCancelPrivateUnityQaOwner(preparation);
            });
            if (attempt.CanAdvance(preparation)) return true;
            attempt = null;
            return false;
        }

        private void DetachPrivateUnityWholeAttempt(UnityOwnerPreparation preparation)
        {
            if (preparation == null || !ReferenceEquals(_unityQaOwner, preparation)) return;
            var exact = _unityQaWholeAttempt;
            _unityQaWholeAttempt = null;
            var link = _unityQaOwnerLink;
            _unityQaOwnerLink = null;
            link?.GuestObservation.RetireOwner(link);
            link?.GuestPlan.ForgetOwner(link);
            preparation.Client?.ClearPrivateQaComparedOffer(link);
            exact?.DetachForOwnerRetirement(preparation);
        }
    }
}
#endif
