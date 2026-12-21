#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.IO;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        // Explicit fixture action; selecting storage never prepares a host, changes
        // a client or grants admission. Keep the UUID independently of the attempt.
        internal bool TrySelectPrivateOwnedWorld(Guid? worldToContinue, string expectedPublicKey,
            out PlayableWorldSelection selection)
        {
            selection = null;
            var client = Dedicated;
            var host = EmbeddedHost;
            if (client == null || host == null || !CanSelectPrivateOwner() || host.RecoveryRequired ||
                !client.TrySelectPrivateOwnedWorldForSlot(worldToContinue, expectedPublicKey, out var selected) ||
                !CanSelectPrivateOwner() || !ReferenceEquals(client, Dedicated) ||
                !ReferenceEquals(host, EmbeddedHost) || host.RecoveryRequired)
                return false;
            selection = selected;
            return true;
        }
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool TrySelectPrivateOwnedWorldForSlot(Guid? worldToContinue, string expectedPublicKey,
            out PlayableWorldSelection selection)
        {
            selection = null;
            if (!TryPinPrivateUnityOwner(out var before) ||
                !string.Equals(before.PublicKey, expectedPublicKey, StringComparison.OrdinalIgnoreCase)) return false;
            string keyPath = ResolveIdentityKeyPath(out _);
            if (!TryCreatePrivateOwnedWorldSelection(worldToContinue, Paths.ConfigPath, keyPath, before, out var chosen) ||
                !TryPinPrivateUnityOwnerForSelection(chosen, out var after) || !before.Matches(after)) return false;
            selection = chosen;
            return true;
        }

        // Do not turn a verified key or stopped generation into an owner grant.
        // Compare the immutable storage descriptor with the exact current slot pin.
        internal bool TryPinPrivateUnityOwnerForSelection(PlayableWorldSelection choice, out EmbeddedUnityQaOwnerPin pin)
        {
            pin = null;
            if (choice == null || !TryPinPrivateUnityOwner(out var exact)) return false;
            if (choice.OwnedWorld is EmbeddedOwnedWorld owned)
            {
                string keyPath = ResolveIdentityKeyPath(out _);
                if (exact.Slot != LocalInstanceSlot.CurrentSlot ||
                    !MatchesPrivateOwnerSelectedKey(owned, Paths.ConfigPath, keyPath, exact)) return false;
            }
            pin = exact;
            return true;
        }

        private static bool IsPrivateOwnerSelectedKey(string config, string keyPath, EmbeddedUnityQaOwnerPin pin) =>
            pin != null && pin.Slot >= 0 && !string.IsNullOrEmpty(pin.Run) &&
            string.Equals(pin.Run, IsolatedUnityQa.VerifiedRunId, StringComparison.Ordinal) &&
            string.Equals(Path.GetFileName(keyPath), LocalInstanceSlot.FormatSlotFileName("coop_identity.key", pin.Slot),
                StringComparison.OrdinalIgnoreCase) && IsolatedUnityQa.IsVerifiedOwnerKeyPath(config, keyPath);

        private static bool MatchesPrivateOwnerSelectedKey(EmbeddedOwnedWorld owned, string config, string keyPath,
            EmbeddedUnityQaOwnerPin pin) =>
            IsPrivateOwnerSelectedKey(config, keyPath, pin) && owned.MatchesSelectedIdentity(keyPath, pin.PlayerId, pin.PublicKey);

        private static bool TryCreatePrivateOwnedWorldSelection(Guid? worldToContinue, string config, string keyPath,
            EmbeddedUnityQaOwnerPin pin, out PlayableWorldSelection selection)
        {
            selection = null;
            try
            {
                if (worldToContinue == Guid.Empty || !IsPrivateOwnerSelectedKey(config, keyPath, pin) ||
                    !IsolatedUnityQa.TryGetOwnerWorldRoot(out string root)) return false;

                EmbeddedOwnedWorld owned = worldToContinue.HasValue
                    ? EmbeddedOwnedWorld.SelectCurrent(root, worldToContinue.Value, keyPath)
                    : EmbeddedOwnedWorld.SelectNew(root, keyPath);
                if (!MatchesPrivateOwnerSelectedKey(owned, config, keyPath, pin)) return false;
                selection = PlayableWorldSelection.ForOwnedWorld(owned);
                return true;
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e)) { return false; }
        }
    }

    public sealed partial class EmbeddedHostController
    {
        private static bool TryResolvePrivateUnityOwnerWorld(PlayableWorldSelection selection, out string world)
        {
            world = null;
            if (selection == null) return false;
            if (!(selection.OwnedWorld is EmbeddedOwnedWorld owned))
                return IsolatedUnityQa.TryGetOwnerCandidateWorld(out world); // older isolated diagnostics only
            try
            {
                if (!Guid.TryParseExact(owned.WorldId, "N", out Guid id) || id == Guid.Empty ||
                    !string.Equals(id.ToString("N"), owned.WorldId, StringComparison.Ordinal) ||
                    !IsolatedUnityQa.TryGetOwnerWorldRoot(out var root)) return false;
                string canonical = Path.Combine(root, id.ToString("N"));
                owned.VerifyLocation(canonical);
                world = canonical;
                return true;
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e)) { return false; }
        }

        private static bool TryRevalidatePrivateUnityOwnerSelection(UnityOwnerPreparation preparation,
            out EmbeddedUnityQaOwnerPin pin)
        {
            pin = null;
            if (preparation == null ||
                !TryResolvePrivateUnityOwnerWorld(preparation.Candidate.Selection, out var world) ||
                !string.Equals(preparation.Candidate.WorldDirectory, world, StringComparison.OrdinalIgnoreCase) ||
                preparation.Client == null ||
                !preparation.Client.TryPinPrivateUnityOwnerForSelection(preparation.Candidate.Selection, out var actual) ||
                preparation.Pin?.Matches(actual) != true) return false;
            pin = actual;
            return true;
        }
    }
}
#endif
