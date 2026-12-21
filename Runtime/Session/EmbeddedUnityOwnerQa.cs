#if EMBEDDED_OWNER_UNITY_QA && !ISOLATED_UNITY_QA
#error Embedded owner Unity preparation must also use the verified isolated QA environment.
#endif
#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.IO;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // An in-process proof for future native-loopback composition, not a join
    // target, connection key, admin grant, or instruction to load the game.
    internal sealed class EmbeddedUnityQaOwnerPin
    {
        internal readonly string Run, PublicKey;
        internal readonly int Slot;
        internal readonly Guid PlayerId;

        internal EmbeddedUnityQaOwnerPin(string run, int slot, Guid playerId, string publicKey)
        {
            Run = run;
            Slot = slot;
            PlayerId = playerId;
            PublicKey = publicKey;
        }

        internal static bool TryReadExisting(string run, int slot, string path, out EmbeddedUnityQaOwnerPin pin)
        {
            pin = null;
            ClientIdentity existing = null;
            try
            {
                // No LoadOrCreate, cache inheritance or replacement writes.
                existing = IdentityCrypto.ReadExistingKeyFile(path);
                if (existing == null || existing.PlayerId == Guid.Empty) return false;
                string key = IdentityCrypto.ToHex(existing.PublicKey);
                if (key.Length != 64) return false;
                pin = new EmbeddedUnityQaOwnerPin(run, slot, existing.PlayerId, key);
                return true;
            }
            catch (Exception e) when (IsIdentityReadFailure(e)) { return false; }
            finally
            {
                if (existing?.PrivateKey != null) Array.Clear(existing.PrivateKey, 0, existing.PrivateKey.Length);
            }
        }

        internal static bool IsIdentityReadFailure(Exception error)
        {
            if (error is AggregateException aggregate)
            {
                var failures = aggregate.Flatten().InnerExceptions;
                if (failures.Count == 0) return false;
                foreach (var failure in failures)
                    if (!IsIdentityReadFailure(failure)) return false;
                return true;
            }
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is FormatException || error is NotSupportedException ||
                error is System.Security.SecurityException;
        }

        internal bool Matches(EmbeddedUnityQaOwnerPin current) =>
            current != null && Slot == current.Slot && PlayerId == current.PlayerId &&
            string.Equals(Run, current.Run, StringComparison.Ordinal) &&
            string.Equals(PublicKey, current.PublicKey, StringComparison.Ordinal);
    }

    public sealed partial class DedicatedClientSession
    {
        // A fresh Unity process has no cached signing key. Never create or
        // repair a key here, and never replace a different cached identity.
        internal bool TryLoadPrivateOwnerIdentity(EmbeddedUnityQaOwnerPin pin)
        {
            if (pin == null || !TryPinPrivateUnityOwner(out var current) || !pin.Matches(current)) return false;
            if (_identity != null) return HasPrivateQaPinnedCachedIdentity(pin);
            string path = ResolveIdentityKeyPath(out _);
            if (!IsolatedUnityQa.IsVerifiedOwnerKeyPath(Paths.ConfigPath, path)) return false;
            ClientIdentity existing = null;
            try
            {
                existing = IdentityCrypto.ReadExistingKeyFile(path);
                if (existing == null || existing.PlayerId != pin.PlayerId || existing.PublicKey?.Length != 32 ||
                    !string.Equals(IdentityCrypto.ToHex(existing.PublicKey), pin.PublicKey, StringComparison.Ordinal) ||
                    !TryPinPrivateUnityOwner(out current) || !pin.Matches(current)) return false;
                _identity = existing;
                PlayerId = existing.PlayerId;
                existing = null;
                return true;
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e)) { return false; }
            finally
            {
                if (existing?.PrivateKey != null) Array.Clear(existing.PrivateKey, 0, existing.PrivateKey.Length);
            }
        }

        internal bool TryPinPrivateUnityOwner(out EmbeddedUnityQaOwnerPin pin)
        {
            pin = null;
            if (_disposed || IsActive || !IsolatedUnityQa.IsVerifiedOwnerConfig(Paths.ConfigPath)) return false;
            int slot = LocalInstanceSlot.CurrentSlot;
            string path = ResolveIdentityKeyPath(out _);
            if (slot < 0 || !IsolatedUnityQa.IsVerifiedOwnerKeyPath(Paths.ConfigPath, path)) return false;
            if (!EmbeddedUnityQaOwnerPin.TryReadExisting(IsolatedUnityQa.VerifiedRunId, slot, path, out var current) ||
                slot != LocalInstanceSlot.CurrentSlot) return false;
            pin = current;
            return true;
        }
    }

    public sealed partial class EmbeddedHostController
    {
        internal sealed class UnityOwnerPreparation
        {
            internal readonly EmbeddedStartCandidates.Ticket Candidate;
            internal readonly DedicatedClientSession Client;
            internal readonly EmbeddedUnityQaOwnerPin Pin;

            internal UnityOwnerPreparation(EmbeddedStartCandidates.Ticket candidate, DedicatedClientSession client,
                EmbeddedUnityQaOwnerPin pin)
            { Candidate = candidate; Client = client; Pin = pin; }
        }

        private UnityOwnerPreparation _unityQaOwner;

        private bool IsCurrentUnityQaOwner(UnityOwnerPreparation preparation) =>
            !_disposed && preparation != null && ReferenceEquals(_unityQaOwner, preparation) &&
            _startCandidates.OwnsUnityQaCandidate(preparation.Candidate);

        // Private and dormant: no menu/cmdline caller. The only possible world
        // is the new run's disposable directory, not a supplied user save.
        internal bool TryPreparePrivateUnityQaOwner(DedicatedClientSession client, PlayableWorldSelection selection,
            out UnityOwnerPreparation preparation)
        {
            preparation = null;
            if (client == null || !IsolatedUnityQa.TryGetOwnerCandidateWorld(out string world) ||
                !client.TryPinPrivateUnityOwner(out var pin) || !TryPrepareCanonicalCandidate(world, selection, out var ticket))
                return false;
            preparation = _unityQaOwner = new UnityOwnerPreparation(ticket, client, pin);
            return true;
        }

        // Stages the exact common host and lock, but never binds/polls/socket
        // joins or assigns Ready/Playing on behalf of the local Unity client.
        internal bool TryOpenPrivateUnityQaOwner(UnityOwnerPreparation preparation) =>
            _unityQaWholeAttempt == null && TryOpenPrivateUnityQaOwnerCore(preparation);

        private bool TryOpenPrivateUnityQaOwnerCore(UnityOwnerPreparation preparation, Func<bool> ownsLiveLease = null)
        {
            if (!IsCurrentUnityQaOwner(preparation) ||
                !_startCandidates.CanOpenUnityQaCandidate(preparation.Candidate)) return false;
            if (!IsolatedUnityQa.TryGetOwnerCandidateWorld(out string world) ||
                !string.Equals(preparation.Candidate.WorldDirectory, world, StringComparison.OrdinalIgnoreCase) ||
                !preparation.Client.TryPinPrivateUnityOwner(out var current) || !preparation.Pin.Matches(current))
            {
                TryCancelPrivateUnityQaOwner(preparation);
                return false;
            }
            if (ownsLiveLease != null && !ownsLiveLease()) return false;
            try
            {
                return ownsLiveLease == null ? TryOpenCanonicalCandidate(preparation.Candidate)
                    : TryOpenCanonicalCandidateCore(preparation.Candidate);
            }
            finally
            {
                if (ReferenceEquals(_unityQaOwner, preparation) &&
                    !_startCandidates.OwnsUnityQaCandidate(preparation.Candidate))
                {
                    DetachPrivateUnityWholeAttempt(preparation);
                    _unityQaOwner = null;
                }
            }
        }

        internal bool TryCancelPrivateUnityQaOwner(UnityOwnerPreparation preparation)
        {
            if (preparation == null || !ReferenceEquals(_unityQaOwner, preparation)) return false;
            return TryCancelCanonicalCandidate(preparation.Candidate);
        }
    }
}
#endif
