using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static partial class StoppedWorldPackCli
    {
        private static int RunDelivery(string[] args, TextWriter output, TextWriter error)
        {
            bool embedded = args[1] == "plan-embedded" || args[1] == "deliver-embedded";
            bool writing = args[1] == "deliver-dedicated" || args[1] == "deliver-embedded";
            var shell = embedded ? StoppedWorldPackPreparation.TargetShell.Embedded : StoppedWorldPackPreparation.TargetShell.Dedicated;
            var flags = new Dictionary<string, string>(StringComparer.Ordinal);
            if ((args.Length - 2) % 2 != 0) { error.WriteLine(Usage); return 2; }
            for (int i = 2; i < args.Length; i += 2)
            {
                string name = args[i], value = args[i + 1];
                if ((name != "--source" && name != "--under" && name != "--owner-key" && name != "--attempt" && name != "--confirm") ||
                    string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) || !flags.TryAdd(name, value))
                { error.WriteLine(Usage); return 2; }
            }
            if (!flags.ContainsKey("--source") || !flags.ContainsKey("--under") || !flags.ContainsKey("--owner-key") ||
                flags.ContainsKey("--confirm") != writing || writing && !flags.ContainsKey("--attempt"))
            { error.WriteLine(Usage); return 2; }
            Guid attempt = Guid.NewGuid();
            if (flags.TryGetValue("--attempt", out var supplied) && (!Guid.TryParseExact(supplied, "N", out attempt) ||
                attempt == Guid.Empty || attempt.ToString("N") != supplied))
            { error.WriteLine("Use the exact nonempty lowercase attempt from the plan."); return 2; }

            string source = Literal(flags["--source"]), parent = Literal(flags["--under"]), key = Literal(flags["--owner-key"]);
            foreach (string path in new[] { source, parent, key })
                if (!StoppedWorldPackProof.SupportsActivationVolume(path))
                    throw new PlatformNotSupportedException("Full delivery requires a local fixed Windows NTFS volume.");
            using var heldParent = StoppedWorldPackOutputParent.Open(parent);
            StoppedWorldPackPreparation.RequireIndependentStorageParent(parent);
            if (embedded)
            {
                EmbeddedLocalProfilePaths.RequireSelectedWorldRoot(parent, key);
                EmbeddedOwnedWorld.RequireBrowsableIdentityEntries(key);
            }
            if (Overlap(source, parent) || (!embedded && Overlap(parent, Path.GetDirectoryName(key))))
                throw new InvalidDataException("Select a final output parent independent of the source world and owner key directory.");
            using var heldKey = HoldOwnerKey(key, out var owner);
            var plan = DeliveryPlan.Inspect(source, parent, key, owner, attempt, heldParent.Identity, shell);
            string ownedDestination = embedded ? Path.Combine(parent, plan.World.ToString("N")) : null;
            if (embedded)
            {
                if (StoppedWorldPackProof.MarkerExists(parent, plan.World.ToString("N")))
                    throw new IOException("That exact world UUID already exists in the selected Owned root. Nothing was moved or replaced. For an earlier delivery use inspect on the original and " + ownedDestination);
                EmbeddedOwnedWorld.RequireRoomForDelivery(parent);
            }
            if (StoppedWorldPackProof.MarkerExists(parent, Path.GetFileName(plan.Locator)))
                throw new IOException("This attempt was already reserved. Never overwrite its locator: " + plan.Locator +
                    ". If the final destination exists, use inspect on that exact pair. If it is empty or the final destination was never published, keep the original world and request a new plan.");
            if (!writing)
            {
                var proposal = new { state = "delivery-plan", targetShell = shell.ToString(),
                    source, finalParent = parent, locator = plan.Locator, world = plan.World, owner = owner.PlayerId,
                    pendingRecipient = plan.Recipient, epoch = plan.Epoch, generation = plan.Generation, operation = plan.Operation,
                    fingerprint = plan.Fingerprint, attempt = attempt.ToString("N"), next = embedded ? "deliver-embedded" : "deliver-dedicated",
                    confirmation = plan.Token, effect = embedded
                        ? "Write a fenced copy at the displayed Owned world UUID. The original stays playable. Separate retirement and activation are required before Owned Continue."
                        : "Write a new fenced copy in a new private child of finalParent. The original stays playable. Keep the staging area private." };
                if (embedded)
                {
                    var json = JsonSerializer.SerializeToNode(proposal).AsObject();
                    json["destination"] = ownedDestination;
                    output.WriteLine(json.ToJsonString());
                }
                else output.WriteLine(JsonSerializer.Serialize(proposal));
                return 0;
            }
            if (!string.Equals(flags["--confirm"], plan.Token, StringComparison.Ordinal))
                throw new InvalidDataException("This delivery does not match the reviewed world, parent, owner or attempt. Plan it again.");

            // This create-only, bounded text file is only a locator for a lost
            // reply. It is never consumed as a proof or accepted for authority.
            // A crash before it is durable cannot have published a destination.
            StoppedWorldPackPreparation.RequireIndependentStorageParent(parent);
            using var locator = new FileStream(plan.Locator, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
                4096, FileOptions.WriteThrough);
            if (!WindowsRegularReadHandle.Matches(locator.SafeFileHandle, plan.Locator))
                throw new InvalidDataException("Could not reserve the exact new operator locator.");
            using var area = embedded ? StoppedWorldPackDeliveryArea.ForOwnedWorld(heldParent, key, plan.World) :
                StoppedWorldPackDeliveryArea.CreateUnder(parent);
            string destination = Path.Combine(area.DirectoryPath, plan.World.ToString("N"));
            byte[] line = new UTF8Encoding(false).GetBytes(destination + "\n");
            locator.Write(line, 0, line.Length); locator.Flush(flushToDisk: true);
            string stage = area.CreateEmptyStage();
            using var prepared = StoppedWorldPackPreparation.CreateVerifiedActiveSourceStage(source, stage, destination,
                shell, plan.Fingerprint, key);
            var preview = prepared.Preview;
            plan.RequireSame(preview);
            Guid delivery = prepared.DeliverFenced(area, preview);
            output.WriteLine(JsonSerializer.Serialize(new { state = "destination-fenced", source, destination,
                locator = plan.Locator, world = plan.World, delivery, next = "inspect",
                effect = "Original remains playable. Inspect this exact pair before separately retiring the original." }));
            return 0;
        }

        private static bool Overlap(string a, string b)
        {
            a += Path.DirectorySeparatorChar; b += Path.DirectorySeparatorChar;
            return a.StartsWith(b, EmbeddedLocalOwnerPin.PathComparison) || b.StartsWith(a, EmbeddedLocalOwnerPin.PathComparison);
        }

        private sealed class DeliveryPlan
        {
            internal readonly string Locator, Token, Fingerprint;
            internal readonly Guid World;
            internal readonly Guid? Recipient;
            internal readonly ulong Epoch, Operation;
            internal readonly long Generation;
            private readonly Guid _owner;
            private readonly StoppedWorldPackPreparation.TargetShell _shell;
            private readonly string _config, _origin;

            private DeliveryPlan(string source, string parent, string key, EmbeddedLocalOwnerPin owner,
                Guid attempt, StoppedWorldCopyCut cut, string parentIdentity, StoppedWorldPackPreparation.TargetShell shell)
            {
                Locator = Path.Combine(parent, ".world-pack-operator-" + attempt.ToString("N") + ".path");
                _shell = shell;
                World = Guid.ParseExact(cut.WorldId, "N"); _owner = owner.PlayerId; Recipient = cut.PendingRecipient;
                Epoch = cut.WorldEpoch; Operation = cut.OperationId; Generation = cut.Generation;
                Fingerprint = cut.Fingerprint; _config = cut.PrimaryConfigDigest; _origin = cut.BindDeliveredImage(Fingerprint);
                if (_owner != cut.OwnerPlayerId) throw new InvalidDataException("The selected existing key does not own this world.");
                bool embedded = shell == StoppedWorldPackPreparation.TargetShell.Embedded;
                if (embedded)
                {
                    var config = StoppedWorldPackCopy.ReadPortablePrimaryConfig(source, cut.PrimaryConfigDigest);
                    EmbeddedOwnedWorld.RequireEmbeddedShell(config);
                    EmbeddedOwnedWorld.RequireOwnerAccess(config, owner);
                    PlayableWorldStartup.ValidateRules(source, config);
                }
                var terms = string.Join("\n", embedded ? "SailwindCoop/offline-embedded-delivery/v1" : "SailwindCoop/offline-dedicated-delivery/v2", StoppedWorldPackProof.PathPin(source),
                    StoppedWorldPackProof.PathPin(parent), parentIdentity, StoppedWorldPackProof.PathPin(key), owner.PublicKey,
                    World.ToString("N"), _owner.ToString("N"), (Recipient ?? Guid.Empty).ToString("N"), Epoch.ToString(CultureInfo.InvariantCulture),
                    Generation.ToString(CultureInfo.InvariantCulture), Operation.ToString(CultureInfo.InvariantCulture), Fingerprint,
                    _config, _origin, attempt.ToString("N"), StoppedWorldPackProof.PathPin(Locator));
                Token = (embedded ? "deliver-embedded-" : "deliver-dedicated-") + CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(terms));
            }

            internal static DeliveryPlan Inspect(string source, string parent, string key, EmbeddedLocalOwnerPin owner, Guid attempt, string parentIdentity,
                StoppedWorldPackPreparation.TargetShell shell)
            {
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(source);
                stopped.ReadStoppedEmbeddedCurrent(out _, out var current, verifyTemplate: true);
                var cut = StoppedWorldCopyCut.CaptureForFullTransfer(stopped, current.DurableFingerprint(), key);
                cut.RequireUnretiredSource();
                using var origin = cut.HoldSourceOriginForOperation();
                return new DeliveryPlan(source, parent, key, owner, attempt, cut, parentIdentity, shell);
            }

            internal void RequireSame(StoppedWorldPackPreparation.Intent p)
            {
                if (p.Shell != _shell || p.WorldId != World ||
                    p.OwnerPlayerId != _owner || p.PendingRecipient != Recipient || p.WorldEpoch != Epoch ||
                    p.Generation != Generation || p.OperationId != Operation || p.Fingerprint != Fingerprint ||
                    p.SourceConfigDigest != _config || p.SourceLineage != _origin)
                    throw new InvalidDataException("The staged cut is no longer the approved delivery. Nothing was activated.");
            }
        }
    }
}