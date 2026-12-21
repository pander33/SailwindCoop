#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;

namespace SailwindCoop.Runtime
{
    // Private QA lifetime only. This type has no admission or gameplay meaning.
    // One instance per exact preparation, used on the serialized owner pump.
    internal sealed class EmbeddedUnityWholeAttempt
    {
        internal enum Outcome { Pending, Completed, Cancelled, TimedOut, ClockFault }

        private readonly object _preparation;
        private readonly Func<long> _clock;
        private readonly long _window, _started;
        private long _last;
        private Action _retire;
        private bool _published;
        internal Outcome Result { get; private set; }

        internal EmbeddedUnityWholeAttempt(object preparation, Action retire)
            : this(preparation, retire, Stopwatch.GetTimestamp, 45L * Stopwatch.Frequency) { }

        internal EmbeddedUnityWholeAttempt(object preparation, Action retire, Func<long> clock, long window)
        {
            _preparation = preparation ?? throw new ArgumentNullException(nameof(preparation));
            _retire = retire ?? throw new ArgumentNullException(nameof(retire));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _window = window > 0L ? window : throw new ArgumentOutOfRangeException(nameof(window));
            try { _started = _last = _clock(); }
            catch (Exception) { _started = _last = -1L; }
        }

        private bool MatchesPending(object preparation) =>
            Result == Outcome.Pending && ReferenceEquals(preparation, _preparation);

        // The serialized diagnostic callback may look at deadline freshness,
        // but only the owning wrapper can latch expiry or perform teardown.
        internal bool IsObservable(object preparation)
        {
            if (!MatchesPending(preparation) || _started < 0L) return false;
            try
            {
                long now = _clock();
                return MatchesPending(preparation) && now >= _last && (_published || now - _started < _window);
            }
            catch (Exception) { return false; }
        }

        internal bool CanAdvance(object preparation)
        {
            if (!MatchesPending(preparation)) return false;
            if (_started < 0L)
            {
                End(Outcome.ClockFault, invokeRetirement: true);
                return false;
            }
            long now;
            try { now = _clock(); }
            catch (Exception)
            {
                End(Outcome.ClockFault, invokeRetirement: true);
                return false;
            }
            if (!MatchesPending(preparation)) return false;
            if (now < _last)
            {
                End(Outcome.ClockFault, invokeRetirement: true);
                return false;
            }
            _last = now;
            if (!_published && now - _started >= _window)
            {
                End(Outcome.TimedOut, invokeRetirement: true);
                return false;
            }
            return true;
        }

        // Only the matched live server/client pair may switch from the join
        // deadline to session lifetime. Cancellation and clock faults still apply.
        internal bool TryRetainPublished(object preparation)
        {
            if (_published || !CanAdvance(preparation)) return false;
            _published = true;
            return true;
        }

        // Completion is a caller lifecycle result, not a proof of Playing.
        internal bool TryComplete(object preparation) => CanAdvance(preparation) &&
            End(Outcome.Completed, invokeRetirement: true);

        internal bool TryCancel(object preparation) => MatchesPending(preparation) &&
            End(Outcome.Cancelled, invokeRetirement: true);

        // Existing exact Stop/Dispose/cancel owns actual retirement on this path.
        internal void DetachForOwnerRetirement(object preparation)
        {
            if (MatchesPending(preparation)) End(Outcome.Cancelled, invokeRetirement: false);
        }

        private bool End(Outcome outcome, bool invokeRetirement)
        {
            if (Result != Outcome.Pending) return false;
            var retire = _retire;
            Result = outcome;
            _retire = null; // Latch before any reentrant or throwing teardown.
            if (invokeRetirement) retire();
            return true;
        }
    }

    public sealed partial class EmbeddedHostController
    {
        private EmbeddedUnityWholeAttempt _unityQaWholeAttempt;

        // Obtain the exact attempt before any open, bind or network pump.
        private bool TryBeginPrivateUnityWholeAttempt(UnityOwnerPreparation preparation,
            out EmbeddedUnityWholeAttempt attempt)
        {
            attempt = null;
            if (!IsCurrentUnityQaOwner(preparation) || _unityQaWholeAttempt != null ||
                !_startCandidates.CanOpenUnityQaCandidate(preparation.Candidate)) return false;
            attempt = _unityQaWholeAttempt = new EmbeddedUnityWholeAttempt(preparation, () =>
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
            preparation.Client?.ClearPrivateQaComparedOffer(link);
            exact?.DetachForOwnerRetirement(preparation);
        }
    }
}
#endif
