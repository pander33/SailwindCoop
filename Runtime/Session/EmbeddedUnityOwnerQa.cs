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
            RetirePreparedPrivateQaGuestIdentity();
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
            var held = LocalInstanceSlot.ReadActiveOwnerLease();
            if (held == null) return false;
            int slot = held.Slot;
            string path = Path.Combine(Paths.ConfigPath, "SailwindCoop",
                LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot));
            if (slot < 0 || !IsolatedUnityQa.IsVerifiedOwnerKeyPath(Paths.ConfigPath, path)) return false;
            if (!EmbeddedUnityQaOwnerPin.TryReadExisting(IsolatedUnityQa.VerifiedRunId, slot, path, out var current) ||
                !LocalInstanceSlot.IsActiveOwnerLease(held)) return false;
            pin = current;
            return true;
        }
    }

    public sealed partial class EmbeddedHostController
    {
        internal sealed class UnityOwnerPreparation : OwnerPreparation
        {
            internal readonly EmbeddedUnityQaOwnerPin Pin;
            private readonly string _witness;

            internal UnityOwnerPreparation(EmbeddedStartCandidates.Ticket candidate, DedicatedClientSession client,
                EmbeddedUnityQaOwnerPin pin, string witness) : base(candidate, client)
            { Pin = pin; _witness = witness; }

            internal override bool Revalidate() => TryRevalidatePrivateUnityOwnerSelection(this, out _) &&
                (Profile == null || Profile.VerifySelection(Candidate.Selection, Paths.ConfigPath));
            internal override bool PrepareAccess(EmbeddedHostController host, EmbeddedOwnerAttempt attempt) =>
                host.TryPreparePrivateUnityQaAccess(this, attempt);
            internal override bool Preflight(EmbeddedHostController host, EmbeddedOwnerAttempt attempt) =>
                host.TryPreflightPrivateUnityQaOrdinary(this, attempt, _witness);
            internal override bool TryBind(EmbeddedHostController host, EmbeddedOwnerAttempt attempt, out int port) =>
                host.TryBindPrivateUnityQaOrdinary(this, attempt, _witness, out port);
            internal override OwnerLink StageLink(EmbeddedHostController host, EmbeddedOwnerAttempt attempt,
                int port, long ticket) => host.StagePrivateUnityQaOwnerLink(this, attempt, port, ticket);
        }

        internal bool TryPreparePrivateUnityQaOwner(DedicatedClientSession client, PlayableWorldSelection selection,
            string witness, out UnityOwnerPreparation preparation)
        {
            preparation = null;
            if (client == null || !TryResolvePrivateUnityOwnerWorld(selection, out string world) ||
                !client.TryPinPrivateUnityOwnerForSelection(selection, out var pin)) return false;
            EmbeddedOwnerProfile profile = null;
            // Keep the older no-client quarantine diagnostics separate. A
            // real owner join always carries an owned world and a held slot.
            if (selection.OwnedWorld != null &&
                (!EmbeddedOwnerProfile.TryRead(Paths.ConfigPath, out profile) ||
                 !profile.VerifySelection(selection, Paths.ConfigPath) || profile.PlayerId != pin.PlayerId ||
                 !string.Equals(profile.PublicKey, pin.PublicKey, StringComparison.Ordinal))) return false;
            if (!TryPrepareCanonicalCandidate(world, selection, out var ticket)) return false;
            var exact = new UnityOwnerPreparation(ticket, client, pin, witness);
            if (profile != null && (!exact.TryPinProfile(profile) || !exact.CanConnectNext(client)))
            {
                TryCancelCanonicalCandidate(ticket);
                return false;
            }
            _ownerPreparation = preparation = exact;
            return true;
        }

        internal bool TryOpenPrivateUnityQaOwner(UnityOwnerPreparation preparation) =>
            _ownerAttempt == null && TryOpenOwnerCore(preparation);

        partial void OnOwnerDetached(OwnerPreparation preparation)
        {
            var link = _unityQaOwnerLink;
            _unityQaOwnerLink = null;
            link?.GuestObservation.RetireOwner(link);
            link?.GuestPlan.ForgetOwner(link);
            preparation.Client?.ClearPrivateQaComparedOffer(link);
        }
    }
}
#endif
