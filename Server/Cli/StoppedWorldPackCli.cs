using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    // An operator may run the tool; this does not make them the saved world's
    // owner. Open both stopped worlds and validate the selected owner, cut and
    // image anew on every command. This is not a remote migration or a server.
    internal static partial class StoppedWorldPackCli
    {
        private const string Usage =
            "Offline World Pack (local Windows NTFS; no server or SSH connection).\n" +
            "--world-pack plan-dedicated --source <original> --under <final-parent> --owner-key <primary.key> [--attempt <uuid N>]\n" +
            "--world-pack deliver-dedicated --source <original> --under <final-parent> --owner-key <primary.key> --attempt <uuid N> --confirm <token>\n" +
            "--world-pack plan-embedded|deliver-embedded --source <original> --under <game-config/SailwindCoop/embedded-worlds> --owner-key <coop_identity[.slot].key> [--attempt <uuid N>] [--confirm <token>]\n" +
            "For Embedded, use the actual game profile and an unoccupied world UUID. The plan is read-only. Delivery requires both its attempt and confirmation.\n" +
            "The original remains active after delivery. The exact final directory is recorded in a new .path file under the selected parent.\n" +
            "If interrupted, inspect the recorded pair. If it was never published, keep the original and request a new plan; do not adopt unfinished staging.\n" +
            "--world-pack recover --source <original> --under <original-final-parent> --owner-key <primary.key> --attempt <uuid N>\n" +
            "recover verifies one named destination from a lost delivery reply without changing files or authorizing any action; it does not search for worlds.\n" +
            "--world-pack inspect --source <original> --destination <delivered> --owner-key <primary.key>\n" +
            "--world-pack retire|activate --source <original> --destination <delivered> --owner-key <primary.key> --confirm <token>\n" +
            "Select the exact published destination, not a staging directory. inspect only verifies; it also recovers a lost delivery ID.\n" +
            "retire permanently fences the original. Inspect again and explicitly activate the destination. Never move either folder or copy an owner key.\n" +
            "After normal play advances an activated world, use ordinary Continue, not the original transfer.";

        internal static int Run(string[] args, TextWriter output, TextWriter error)
        {
            if (args?.Length == 2 && args[1] == "--help") { output.WriteLine(Usage); return 0; }
            try
            {
                if (args?.Length >= 2 && string.Equals(args[0], "--world-pack", StringComparison.OrdinalIgnoreCase) &&
                    (args[1] == "plan-dedicated" || args[1] == "deliver-dedicated" ||
                     args[1] == "plan-embedded" || args[1] == "deliver-embedded"))
                    return RunDelivery(args, output, error);
                if (args?.Length >= 2 && string.Equals(args[0], "--world-pack", StringComparison.OrdinalIgnoreCase) && args[1] == "recover")
                    return Recover(args, output, error);
                if (!TryParse(args, out var action, out var values))
                { error.WriteLine(Usage); return 2; }
                string source = Literal(values["--source"]), destination = Literal(values["--destination"]);
                string key = Literal(values["--owner-key"]);
                if (string.Equals(source, destination, EmbeddedLocalOwnerPin.PathComparison) ||
                    !Path.GetExtension(key).Equals(".key", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Select distinct source and destination directories and the exact local primary .key file.");
                foreach (string path in new[] { source, destination, key })
                    if (!StoppedWorldPackProof.SupportsActivationVolume(path))
                        throw new PlatformNotSupportedException("This World Pack operation requires a local fixed Windows NTFS volume.");
                using var ownerFile = HoldOwnerKey(key, out var owner);
                if (action == "inspect")
                {
                    var pair = InspectStoppedPair(source, destination, key, owner);
                    pair.Cut.Show(output, pair.State, pair.Complete);
                    return 0;
                }
                var proof = ReadHint(source, destination, out bool retired);
                // WDP1/WRP1 store canonical uppercase hex; the existing checkpoint
                // selector compares the normal lowercase DurableFingerprint text.
                string checkpointFingerprint = proof.Fingerprint.ToLowerInvariant();
                // Headers only route to one validator. A missing, replaced or
                // inconsistent proof never falls back to another ownership mode.
                if (retired)
                {
                    using var ready = StoppedWorldPackActivation.Prepare(source, destination, proof.DeliveryId, checkpointFingerprint, key);
                    var p = ready.Preview;
                    if (!ready.MatchesSelectedDelivery(proof)) throw new InvalidDataException("The selected activation changed while inspecting.");
                    var plan = new ConfirmedCut(proof, p.Owner, owner, source, destination, key, "activate");
                    plan.Require(action, values["--confirm"]);
                    var result = ready.Activate(p);
                    plan.Show(output, result == StoppedWorldPackActivation.Outcome.AlreadyCommitted ? "already-activated" : "activated", true);
                    return 0;
                }
                using (var ready = StoppedWorldPackRetirement.Prepare(source, destination, proof.DeliveryId, checkpointFingerprint, key))
                {
                    var p = ready.Preview;
                    if (!ready.MatchesSelectedDelivery(proof)) throw new InvalidDataException("The selected delivery changed while inspecting.");
                    var plan = new ConfirmedCut(proof, p.Owner, owner, source, destination, key, "retire");
                    plan.Require(action, values["--confirm"]);
                    ready.Retire(p);
                    // Do not suggest a cached activation token. A fresh inspect
                    // must validate the actually retired pair before that consent.
                    plan.Show(output, "source-retired", true);
                    return 0;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException || ex is InvalidOperationException ||
                ex is FormatException || ex is OverflowException || ex is System.Security.SecurityException)
            { error.WriteLine("World Pack: " + ex.Message); return 1; }
        }

        private static FileStream HoldOwnerKey(string key, out EmbeddedLocalOwnerPin owner)
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(Path.GetDirectoryName(key), allowMissing: false);
            if (!Path.GetExtension(key).Equals(".key", StringComparison.OrdinalIgnoreCase) ||
                !CheckpointWriter.IsRegularCheckpointEntry(key))
                throw new InvalidDataException("A literal existing local owner key primary is required.");
            var file = new FileStream(key, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, key))
                    throw new InvalidDataException("Select the exact ordinary, unlinked local owner key.");
                owner = EmbeddedLocalOwnerPin.ReadHeldPrimary(file);
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        private static bool TryParse(string[] args, out string action, out Dictionary<string, string> values)
        {
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            action = args?.Length >= 2 ? args[1] : "";
            if (args == null || args.Length < 2 || !string.Equals(args[0], "--world-pack", StringComparison.OrdinalIgnoreCase) ||
                (action != "inspect" && action != "retire" && action != "activate") || (args.Length - 2) % 2 != 0) return false;
            for (int i = 2; i < args.Length; i += 2)
            {
                string name = args[i], value = args[i + 1];
                if ((name != "--source" && name != "--destination" && name != "--owner-key" && name != "--confirm") ||
                    string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) ||
                    !values.TryAdd(name, value)) return false;
            }
            return values.ContainsKey("--source") && values.ContainsKey("--destination") && values.ContainsKey("--owner-key") &&
                (values.ContainsKey("--confirm") == (action != "inspect"));
        }

        private static string Literal(string value)
        {
            string full = StoppedWorldPackPreparation.ResolveNamedDirectory(value);
            if (!Path.IsPathFullyQualified(value) || !string.Equals(full,
                value.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar), EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("Use literal absolute local paths, not relative paths, aliases or trailing separators.");
            return full;
        }

        private static StoppedWorldPackProof ReadHint(string source, string destination, out bool retired)
        {
            using var original = CheckpointWriter.OpenExistingStoppedWorld(source);
            retired = StoppedWorldPackProof.MarkerExists(source, StoppedWorldPackProof.RetirementMarker);
            if (retired) return StoppedWorldPackProof.Read(original, retired: true);
            using var published = CheckpointWriter.OpenExistingStoppedWorld(destination);
            return StoppedWorldPackProof.Read(published, retired: false);
        }

        private sealed class ConfirmedCut
        {
            private readonly StoppedWorldPackProof _proof;
            private readonly string _source, _destination, _action, _token;

            internal ConfirmedCut(StoppedWorldPackProof proof, Guid verifiedOwner, EmbeddedLocalOwnerPin owner,
                string source, string destination, string key, string action)
            {
                if (owner.PlayerId != verifiedOwner || owner.PlayerId != proof.Owner)
                    throw new InvalidDataException("The selected key does not identify this World Pack owner.");
                _proof = proof; _source = source; _destination = destination; _action = action;
                var terms = string.Join("\n", "SailwindCoop/offline-world-pack/v1", action,
                    StoppedWorldPackProof.PathPin(source), StoppedWorldPackProof.PathPin(destination),
                    StoppedWorldPackProof.PathPin(key), owner.PublicKey, proof.DeliveryId.ToString("N"),
                    proof.WorldId.ToString("N"), proof.Owner.ToString("N"), proof.Recipient.ToString("N"),
                    proof.Epoch.ToString(CultureInfo.InvariantCulture), proof.Generation.ToString(CultureInfo.InvariantCulture),
                    proof.Operation.ToString(CultureInfo.InvariantCulture), proof.Fingerprint, proof.SourceConfigPin,
                    proof.DestinationConfigPin, proof.ImagePin);
                _token = action + "-" + CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(terms));
            }

            internal void Require(string requested, string confirmation)
            {
                if (!string.Equals(requested, _action, StringComparison.Ordinal) ||
                    !string.Equals(confirmation, _token, StringComparison.Ordinal))
                    throw new InvalidDataException("This action or confirmation does not match the currently verified transfer. Run inspect again.");
            }

            // A locator is not a signed/per-attempt receipt. Return only the
            // independently verified pair, never consent for a later mutation.
            internal void ShowRecovered(TextWriter output, string state, Guid attempt, Guid expectedWorld)
            {
                if (_proof.WorldId != expectedWorld)
                    throw new InvalidDataException("The selected source world changed during recovery. No result was confirmed.");
                output.WriteLine(JsonSerializer.Serialize(new { state, source = _source, destination = _destination,
                    locatorAttempt = attempt.ToString("N"), attemptProven = false,
                    world = _proof.WorldId, owner = _proof.Owner, pendingRecipient = _proof.Recipient == Guid.Empty ? (Guid?)null : _proof.Recipient,
                    delivery = _proof.DeliveryId, epoch = _proof.Epoch, generation = _proof.Generation,
                    operation = _proof.Operation, fingerprint = _proof.Fingerprint,
                    next = state == "activated" ? null : "inspect",
                    note = "Only this source/destination pair and phase were verified. The locator does not prove which command created it. No change was made." }));
            }

            internal void Show(TextWriter output, string state, bool complete) =>
                output.WriteLine(JsonSerializer.Serialize(new { state, source = _source, destination = _destination,
                    world = _proof.WorldId, owner = _proof.Owner, pendingRecipient = _proof.Recipient == Guid.Empty ? (Guid?)null : _proof.Recipient,
                    delivery = _proof.DeliveryId, epoch = _proof.Epoch, generation = _proof.Generation,
                    operation = _proof.Operation, fingerprint = _proof.Fingerprint,
                    next = complete ? (state == "source-retired" ? "inspect" : null) : _action, confirmation = complete ? null : _token,
                    effect = complete ? null : _action == "retire" ? "Permanently fence the original; destination remains inactive."
                        : "Activate this verified destination; the original stays retired." }));
        }
    }
}