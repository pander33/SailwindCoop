using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static partial class StoppedWorldPackCli
    {
        private static string LocatorPath(string parent, Guid attempt) =>
            Path.Combine(parent, ".world-pack-operator-" + attempt.ToString("N") + ".path");

        // Deliberately separate from retire/activate: inspection prepares and
        // disposes a stopped proof without calling either mutating action.
        private static (ConfirmedCut Cut, string State, bool Complete) InspectStoppedPair(string source,
            string destination, string key, EmbeddedLocalOwnerPin owner)
        {
            var hint = ReadHint(source, destination, out bool retired);
            string fingerprint = hint.Fingerprint.ToLowerInvariant();
            if (retired)
            {
                using var p = StoppedWorldPackActivation.Prepare(source, destination, hint.DeliveryId, fingerprint, key);
                if (!p.MatchesSelectedDelivery(hint)) throw new InvalidDataException("The selected activation changed while inspecting.");
                bool complete = p.Preview.ConfirmsExistingActivation;
                return (new ConfirmedCut(hint, p.Preview.Owner, owner, source, destination, key, "activate"),
                    complete ? "activated" : "source-retired", complete);
            }
            using var r = StoppedWorldPackRetirement.Prepare(source, destination, hint.DeliveryId, fingerprint, key);
            if (!r.MatchesSelectedDelivery(hint)) throw new InvalidDataException("The selected delivery changed while inspecting.");
            return (new ConfirmedCut(hint, r.Preview.Owner, owner, source, destination, key, "retire"), "destination-fenced", false);
        }

        private static int Recover(string[] args, TextWriter output, TextWriter error)
        {
            if (args.Length != 10) { error.WriteLine(Usage); return 2; }
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 2; i < args.Length; i += 2)
            {
                string k = args[i], v = args[i + 1];
                if ((k != "--source" && k != "--under" && k != "--owner-key" && k != "--attempt") ||
                    string.IsNullOrWhiteSpace(v) || v.StartsWith("--", StringComparison.Ordinal) || !fields.TryAdd(k, v))
                { error.WriteLine(Usage); return 2; }
            }
            if (!CanonicalId(fields["--attempt"], out Guid attempt))
            { error.WriteLine("Use the exact nonempty lowercase attempt from the delivery plan."); return 2; }
            string source = Literal(fields["--source"]), parent = Literal(fields["--under"]), key = Literal(fields["--owner-key"]);
            if (Overlap(source, parent) || !StoppedWorldPackProof.SupportsActivationVolume(key))
                throw new InvalidDataException("Select the original stopped source, its independent final parent and its existing local owner key.");
            using var outputRoot = StoppedWorldPackOutputParent.Open(parent);
            using var sourceRoot = StoppedWorldPackOutputParent.Open(source);
            string keyDir = Path.GetDirectoryName(key);
            using var keyParent = keyDir == Path.GetPathRoot(key) ? null : StoppedWorldPackOutputParent.Open(keyDir);
            using var ownerFile = HoldOwnerKey(key, out var owner);
            StoppedWorldPackPreparation.RequireIndependentStorageParent(parent);

            // Validate every byte and component lexically before any filesystem
            // call is made with a string obtained from the locator.
            using var loc = WindowsRegularReadHandle.OpenExactReadOnly(LocatorPath(parent, attempt));
            using var file = new FileStream(loc, FileAccess.Read);
            string destination = ReadLocator(file, parent, out var world, out bool embedded);
            if (embedded)
            {
                EmbeddedLocalProfilePaths.RequireSelectedWorldRoot(parent, key);
                EmbeddedOwnedWorld.RequireBrowsableIdentityEntries(key);
            }
            else if (Overlap(parent, keyDir))
                throw new InvalidDataException("The Dedicated delivery parent cannot overlap its owner key directory.");
            RequireSelectedSourceOwner(source, key, owner, world);
            // Do not chase junctions or traverse an unrelated UUID, and keep the
            // actual selected roots held throughout both ordinary proof checks.
            using var target = StoppedWorldPackOutputParent.Open(destination);
            var pair = InspectStoppedPair(source, destination, key, owner);
            pair.Cut.ShowRecovered(output, pair.State, attempt, world);
            return 0;
        }

        private static bool CanonicalId(string text, out Guid id) =>
            Guid.TryParseExact(text, "N", out id) && id != Guid.Empty && text == id.ToString("N");

        private static string ReadLocator(FileStream file, string parent, out Guid world, out bool embedded)
        {
            const int MaxBytes = 32767 * 3 + 1; // One valid Windows path in UTF-8, plus one final LF.
            if (file.Length < 2 || file.Length > MaxBytes)
                throw InvalidLocator();
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes, 0, bytes.Length);
            if (file.ReadByte() != -1) throw InvalidLocator();
            string line;
            try { line = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { throw InvalidLocator(); }
            if (line.Length < 2 || line[line.Length - 1] != '\n') throw InvalidLocator();
            string path = line.Substring(0, line.Length - 1);
            foreach (char c in path) if (char.IsControl(c)) throw InvalidLocator();
            string prefix = parent + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) throw InvalidLocator();
            string[] parts = path.Substring(prefix.Length).Split(Path.DirectorySeparatorChar);
            embedded = parts.Length == 1;
            if ((!embedded && (parts.Length != 2 || !parts[0].StartsWith(StoppedWorldPackDeliveryArea.SpoolPrefix, StringComparison.Ordinal) ||
                !CanonicalId(parts[0].Substring(StoppedWorldPackDeliveryArea.SpoolPrefix.Length), out _))) ||
                !CanonicalId(parts[parts.Length - 1], out world)) throw InvalidLocator();
            return embedded ? Path.Combine(parent, world.ToString("N")) : Path.Combine(parent, parts[0], world.ToString("N"));
        }

        private static InvalidDataException InvalidLocator() => new InvalidDataException(
            "The named locator is incomplete or does not name one canonical published world under this exact parent. No result or absence is proven; do not retry a mutation based on this hint.");

        private static void RequireSelectedSourceOwner(string source, string key, EmbeddedLocalOwnerPin owner, Guid world)
        {
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(source);
            StoppedWorldPackProof retired = null;
            string fingerprint;
            if (StoppedWorldPackProof.MarkerExists(source, StoppedWorldPackProof.RetirementMarker))
            {
                retired = StoppedWorldPackProof.Read(stopped, retired: true);
                if (retired.WorldId != world || retired.Owner != owner.PlayerId || retired.SourcePathPin != StoppedWorldPackProof.PathPin(source))
                    throw new InvalidDataException("The locator is not for the selected original world and owner.");
                fingerprint = retired.Fingerprint.ToLowerInvariant();
            }
            else
            {
                stopped.ReadStoppedEmbeddedCurrent(out _, out var current, verifyTemplate: true);
                fingerprint = current.DurableFingerprint();
            }
            var cut = StoppedWorldCopyCut.CaptureForFullTransfer(stopped, fingerprint, key, retired);
            if (retired == null) cut.RequireUnretiredSource();
            if (cut.OwnerPlayerId != owner.PlayerId || cut.WorldId != world.ToString("N"))
                throw new InvalidDataException("The locator is not for the selected original world and owner.");
        }
    }
}
