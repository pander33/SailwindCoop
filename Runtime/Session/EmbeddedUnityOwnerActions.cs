#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Linq;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal enum EmbeddedPrivateOwnerAction : byte { HostNew = 1, Continue = 2 }

    internal readonly struct EmbeddedPrivateOwnerActionProof
    {
        internal readonly EmbeddedUnityQaOwnerPin Pin;
        internal readonly string Witness, Block;
        internal bool Ready => Pin != null && !string.IsNullOrEmpty(Witness) && Block == null;

        internal EmbeddedPrivateOwnerActionProof(string block)
        { Pin = null; Witness = null; Block = block; }

        internal EmbeddedPrivateOwnerActionProof(EmbeddedUnityQaOwnerPin pin, string witness)
        { Pin = pin; Witness = witness; Block = null; }

        internal bool Matches(EmbeddedPrivateOwnerActionProof current) => Ready && current.Ready &&
            Pin.Matches(current.Pin) && string.Equals(Witness, current.Witness, StringComparison.OrdinalIgnoreCase);
    }

    internal static class EmbeddedPrivateOwnerActions
    {
        internal static bool TryParseWorldId(string text, out Guid world) =>
            (Guid.TryParseExact(text?.Trim(), "N", out world) || Guid.TryParseExact(text?.Trim(), "D", out world)) &&
            world != Guid.Empty;

        // Only a deliberate UI action reaches here. A cached view can inhibit
        // a click but never authorize one; refresh its exact proof before selection.
        internal static bool TryDispatch(EmbeddedPrivateOwnerAction action, Guid requestedWorld,
            EmbeddedPrivateOwnerActionProof displayed, Func<EmbeddedPrivateOwnerActionProof> refresh,
            Func<Guid?, EmbeddedUnityQaOwnerPin, PlayableWorldSelection> select,
            Func<PlayableWorldSelection, EmbeddedPrivateOwnerActionProof, bool> start,
            out Guid attemptedWorld, out string message)
        {
            attemptedWorld = Guid.Empty;
            bool isNew = action == EmbeddedPrivateOwnerAction.HostNew;
            if (!(isNew && requestedWorld == Guid.Empty || action == EmbeddedPrivateOwnerAction.Continue && requestedWorld != Guid.Empty))
            {
                message = "Select a valid world ID before continuing.";
                return false;
            }
            if (!displayed.Ready)
            {
                message = displayed.Block ?? "The owner controls are not ready.";
                return false;
            }

            var current = refresh();
            if (!displayed.Matches(current))
            {
                message = current.Block ?? "The owner slot or manifest witness changed. Check the controls and try again.";
                return false;
            }

            var choice = select(isNew ? (Guid?)null : requestedWorld, current.Pin);
            if (choice?.OwnedWorld == null || choice.IsNew != isNew ||
                !Guid.TryParseExact(choice.OwnedWorld.WorldId, "N", out Guid actual) ||
                actual == Guid.Empty || !isNew && requestedWorld != actual)
            {
                message = isNew ? "Could not select a new world for this local slot." :
                    "Could not verify that stopped world for this local slot.";
                return false;
            }

            // Selecting a stopped generation can do disk reads. Keep the
            // witness and slot pinned across it before any host preparation.
            var atStart = refresh();
            if (!current.Matches(atStart))
            {
                message = atStart.Block ?? "The owner slot or manifest witness changed. Check the controls and try again.";
                return false;
            }

            attemptedWorld = actual;
            bool accepted = start(choice, atStart);
            message = accepted ? "Start requested. Wait for the owner's ordinary join." :
                "The owner start did not complete. Check the game log.";
            return accepted;
        }
    }

    public sealed partial class CoopBehaviour
    {
        private bool ShowsPrivateOwnerActions => _overlayVisible && IsolatedUnityQa.HasVerifiedOwnerRun;

        private string ReadPrivateOwnerActionBlock()
        {
            if (!ShowsPrivateOwnerActions) return "Owner actions are only available in verified QA copy A.";
            var host = EmbeddedHost;
            if (host?.RecoveryRequired == true) return "Recovery required. See the game log before opening another world.";
            if (host == null || host.RetainsHostedWorld || !IsPrivateOwnerAtIdleTitle())
                return "Return to an idle title menu before hosting a world.";
            return ReadPrivateOwnerClientBlock();
        }

        private EmbeddedPrivateOwnerActionProof ReadPrivateOwnerActionProof()
        {
            string blocked = ReadPrivateOwnerActionBlock();
            if (blocked != null) return new EmbeddedPrivateOwnerActionProof(blocked);
            if (!EmbeddedUnityManifestQa.TryRequestObserver(out var sha) ||
                sha?.Length != 64 || !sha.All(Uri.IsHexDigit))
                return new EmbeddedPrivateOwnerActionProof("No approved manifest witness pin for this QA run.");

            try
            {
                var client = Dedicated;
                var host = EmbeddedHost;
                if (!IsolatedUnityQa.TryGetOwnerWorldRoot(out var root) ||
                    !EmbeddedUnityManifestQa.TryConfigure(new ServerModSharing(new ServerConfig(), root), sha))
                    return new EmbeddedPrivateOwnerActionProof("The approved manifest witness is missing, not loaded, or does not match.");
                blocked = ReadPrivateOwnerActionBlock();
                if (blocked != null) return new EmbeddedPrivateOwnerActionProof(blocked);
                if (!ReferenceEquals(client, Dedicated) || !ReferenceEquals(host, EmbeddedHost) ||
                    !client.TryPinPrivateUnityOwner(out var pin))
                    return new EmbeddedPrivateOwnerActionProof("This local slot needs its existing verified owner key.");
                return new EmbeddedPrivateOwnerActionProof(pin, sha);
            }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e))
            {
                return new EmbeddedPrivateOwnerActionProof("The manifest witness or local owner key cannot be verified.");
            }
        }

        private PlayableWorldSelection SelectPrivateOwnerActionWorld(Guid? worldToContinue, EmbeddedUnityQaOwnerPin pin)
        {
            var client = Dedicated;
            if (pin == null || client == null || ReadPrivateOwnerActionBlock() != null ||
                !client.TryPinPrivateUnityOwner(out var before) || !pin.Matches(before) ||
                !TrySelectPrivateOwnedWorld(worldToContinue, pin.PublicKey, out var selection) ||
                !ReferenceEquals(client, Dedicated) || !client.TryPinPrivateUnityOwnerForSelection(selection, out var after) ||
                !pin.Matches(after)) return null;
            return selection;
        }

        private bool StartPrivateOwnerFromActions(PlayableWorldSelection selection, EmbeddedPrivateOwnerActionProof proof) =>
            proof.Ready && ReadPrivateOwnerActionBlock() == null &&
            Dedicated.TryPinPrivateUnityOwnerForSelection(selection, out var current) && proof.Pin.Matches(current) &&
            TryStartPrivateOwnerSession(selection, proof.Pin.PublicKey, proof.Witness);

        private bool TryInvokePrivateOwnerHostAction(EmbeddedPrivateOwnerAction action, Guid world,
            EmbeddedPrivateOwnerActionProof displayed, out Guid attemptedWorld, out string message) =>
            EmbeddedPrivateOwnerActions.TryDispatch(action, world, displayed, ReadPrivateOwnerActionProof,
                SelectPrivateOwnerActionWorld, StartPrivateOwnerFromActions, out attemptedWorld, out message);
    }
}
#endif
