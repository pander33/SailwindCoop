#if EMBEDDED_OWNER_UNITY_QA
using System;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal static class EmbeddedPrivateOwnerWorldBrowser
    {
        // Selecting a displayed UUID only fills the input. The separate
        // Continue action must still re-read and verify the stopped world.
        internal static bool AllowsDisplayedChoice(EmbeddedSavedWorldListing listing,
            EmbeddedPrivateOwnerActionProof listedFor, EmbeddedPrivateOwnerActionProof displayed,
            EmbeddedPrivateOwnerActionProof current, Guid choice) =>
            choice != Guid.Empty && listing?.HasEmbeddedCandidate(choice) == true && listedFor.Matches(displayed) &&
            displayed.Matches(current);
    }

    public sealed partial class CoopBehaviour
    {
        private bool TryReadPrivateOwnerWorldList(EmbeddedPrivateOwnerActionProof displayed,
            out EmbeddedSavedWorldListing listing, out EmbeddedPrivateOwnerActionProof listedFor, out string message)
        {
            listing = null;
            listedFor = default;
            message = displayed.Block ?? "The owner controls are not ready.";
            if (!displayed.Ready) return false;

            var before = ReadPrivateOwnerActionProof();
            message = before.Block ?? "The owner slot or manifest witness changed. Refresh and try again.";
            if (!displayed.Matches(before)) return false;
            var client = Dedicated;
            if (client == null || !client.TryReadPrivateOwnerWorldListForSlot(before.Pin, out var found))
            {
                message = "Could not verify the current local slot or its saved-world folder.";
                return false;
            }

            var after = ReadPrivateOwnerActionProof();
            if (!before.Matches(after) || !ReferenceEquals(client, Dedicated))
            {
                message = after.Block ?? message;
                return false;
            }
            listedFor = after;
            listing = found;
            message = null;
            return true;
        }
    }

    public sealed partial class DedicatedClientSession
    {
        private bool TryReadPrivateOwnerWorldListSlot(EmbeddedUnityQaOwnerPin expected) =>
            expected != null && TryPinPrivateUnityOwner(out var exact) && expected.Matches(exact) &&
            IsPrivateOwnerSelectedKey(Paths.ConfigPath, ResolveIdentityKeyPath(out _), exact);

        internal bool TryReadPrivateOwnerWorldListForSlot(EmbeddedUnityQaOwnerPin expected,
            out EmbeddedSavedWorldListing listing)
        {
            listing = null;
            try
            {
                if (!TryReadPrivateOwnerWorldListSlot(expected) || !IsolatedUnityQa.TryGetOwnerWorldRoot(out var root))
                    return false;
                var found = CheckpointWriter.ReadPrivateQaSavedWorlds(root, expected.PlayerId, expected.PublicKey);
                if (!TryReadPrivateOwnerWorldListSlot(expected)) return false;
                listing = found;
                return true;
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e)) { return false; }
        }
    }
}
#endif
