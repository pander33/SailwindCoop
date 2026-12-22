#if EMBEDDED_HOST_PREVIEW
using System;
using System.IO;
using System.Text;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal sealed partial class HostPreviewSoloImport
    {
        // A lookup hint, not a credential or an import approval. No native
        // fingerprint, identity, path, save contents or access secret is exported.
        internal sealed class ResumeCode
        {
            private const string Prefix = "SW-SOLO-1:";
            internal readonly Guid World;
            internal readonly string Scope;
            internal ResumeCode(Guid world, string scope) { World = world; Scope = scope; }
            internal string Encode() => Prefix + World.ToString("N") + ":" + Scope;
            internal static ResumeCode Parse(string text)
            {
                if (text == null || text.Length != Prefix.Length + 32 + 1 + 16 ||
                    !text.StartsWith(Prefix, StringComparison.Ordinal) || text[Prefix.Length + 32] != ':' ||
                    !Guid.TryParseExact(text.Substring(Prefix.Length, 32), "N", out var world) || world == Guid.Empty)
                    throw new InvalidDataException("Copy a complete From Solo recovery code and select its original Solo slot.");
                string tag = text.Substring(Prefix.Length + 33);
                foreach (char c in tag) if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))
                    throw new InvalidDataException("The From Solo recovery code is not valid.");
                var result = new ResumeCode(world, tag);
                if (result.Encode() != text) throw new InvalidDataException("Use the original From Solo recovery code.");
                return result;
            }
        }

        internal sealed partial class Source
        {
            // Prevent accidentally opening a different profile or slot's stage
            // on paste. The real authority remains the independently held key,
            // receipt, exact stage+destination and stopped image, not this tag.
            private string ScopeTag(Guid world)
            {
                string input = "SailwindCoop/LocalSoloResume/v1\n" + _owner.ToString("N") + "\n" + Number(_slot) + "\n" +
                    StoppedWorldPackProof.PathPin(_primary) + "\n" + StoppedWorldPackProof.PathPin(_ownerKey) + "\n" + world.ToString("N");
                return CheckpointWriter.ComputeSha256Hex(Encoding.ASCII.GetBytes(input)).Substring(0, 16).ToLowerInvariant();
            }

            internal string RecoveryCode(Approval approved)
            {
                if (approved == null || !ReferenceEquals(approved.Selected, this) || approved.WorldId == Guid.Empty)
                    throw new InvalidDataException("Preview the selected Solo save before copying its recovery code.");
                return new ResumeCode(approved.WorldId, ScopeTag(approved.WorldId)).Encode();
            }

            internal Page Recover(ResumeCode code, Func<bool> current)
            {
                Require(current);
                if (code == null || code.Scope != ScopeTag(code.World))
                    throw new InvalidDataException("Select the original Solo slot and local co-op profile for this code.");
                CheckInputs(); // Directory boundaries only; no native save read or creation.
                using var owner = HoldOwner();
                string pathPin = StoppedWorldPackProof.PathPin(_primary);
                if (!StoppedWorldPackProof.MarkerExists(_stageRoot,
                    Path.GetFileName(PreparedSoloWorldImport.ReservedStagePath(_stageRoot, code.World))))
                    throw new InvalidDataException("No private copy was staged for this code in the selected profile.");
                var state = PreparedSoloWorldDelivery.InspectKnownStage(_stageRoot, _ownedRoot, code.World, _slot,
                    pathPin, _ownerKey, current, out string digest);
                Require(current);
                var a = new Approval(this, code.World, digest, pathPin);
                string which = CoopSettingsLogic.FormatSaveSlot(_slot) + " / world " + code.World.ToString("N").Substring(0, 8) + ". ";
                switch (state)
                {
                    case PreparedSoloWorldDelivery.RecoveryState.Staged:
                        return new Page(Step.Deliver, which + "Private copy verified. Add it to this profile's worlds?", a);
                    case PreparedSoloWorldDelivery.RecoveryState.Delivered:
                        return new Page(Step.Activate, which + "Copy delivered but not active. Activate it for ordinary Continue?", a);
                    case PreparedSoloWorldDelivery.RecoveryState.Active:
                        return new Page(Step.Done, which + "Already active. Select Continue when you want to host.", a);
                    default: throw new InvalidDataException("The private copy could not be verified.");
                }
            }
        }

        internal string RecoveryNotice { get; private set; }
        private bool CanUseRecovery(Page shown) => shown != null && !Busy && !_closed &&
            _selectionCurrent() && ReferenceEquals(shown, Current);

        internal void CopyRecovery(Page shown, Action<string> writeClipboard)
        {
            if (!CanUseRecovery(shown) || shown.Import == null || writeClipboard == null || shown.Next == Step.Done) return;
            try
            {
                writeClipboard(shown.Import.Selected.RecoveryCode(shown.Import));
                RecoveryNotice = "Recovery code copied. Keep it for this slot and profile.";
            }
            catch { RecoveryNotice = "Could not copy the recovery code."; }
        }

        internal void PasteRecovery(Page shown, Func<string> readClipboard)
        {
            if (!CanUseRecovery(shown) || shown.Next != Step.Inspect || readClipboard == null) return;
            string text;
            try { text = readClipboard(); }
            catch { RecoveryNotice = "Could not read the clipboard."; return; }
            try { Dispatch(shown, ResumeCode.Parse(text)); }
            catch (InvalidDataException ex) { RecoveryNotice = ex.Message; }
        }
    }
}
#endif
