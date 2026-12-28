using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    internal sealed class EmbeddedOwnedWorldSummary
    {
        internal Guid WorldGuid { get; }
        internal string WorldId { get; }
        internal string WorldName { get; }
        internal long Generation { get; }
        internal int GameDay { get; }
        internal float TimeOfDay { get; }
        internal bool IsSoloActivation { get; }
        internal bool IsWorldPackTransfer { get; }
        internal bool CanContinue { get; }
        internal int MaxClients { get; set; } = 16;
        internal string Fingerprint { get; }
        internal string RefusalReason { get; }
        // False only when the world was read and nobody has entered it since its import.
        internal bool OwnerHasPlayed { get; set; } = true;

        internal EmbeddedOwnedWorldSummary(Guid worldGuid, string worldId, string worldName,
            long generation, int gameDay, float timeOfDay,
            bool isSoloActivation, bool isWorldPackTransfer, bool canContinue, string refusalReason,
            string fingerprint = null)
        {
            WorldGuid = worldGuid;
            WorldId = worldId ?? "";
            WorldName = string.IsNullOrWhiteSpace(worldName) ? "Sailwind Co-op" : worldName.Trim();
            Generation = Math.Max(0L, generation);
            GameDay = Math.Max(0, gameDay);
            TimeOfDay = float.IsNaN(timeOfDay) || float.IsInfinity(timeOfDay) ? 0f : timeOfDay;
            IsSoloActivation = isSoloActivation;
            IsWorldPackTransfer = isWorldPackTransfer;
            CanContinue = canContinue;
            Fingerprint = fingerprint;
            RefusalReason = refusalReason ?? "";
        }
    }

    // A choice from the caller's private worlds root and selected local slot. It
    // verifies provenance for opening storage, not a join, owner session or admin grant.
    // The controller must pin the current slot and prove possession on the ordinary route.
    internal sealed class EmbeddedOwnedWorld
    {
        private readonly EmbeddedLocalOwnerPin _owner;
        private readonly string _fingerprint;
        private readonly ulong _epoch;
        private readonly StoppedWorldPackProof _activation;
        private readonly SoloActiveProof _soloActivation;
        private readonly string _activationConfigDigest;
        private readonly Guid? _requiredSoloImportRecipient;
        internal bool IsSoloActivation => _soloActivation != null;
        internal string WorldDirectory { get; }
        internal string WorldId { get; }
        internal long Generation { get; }
        internal ulong Epoch => _epoch;
        internal bool IsNew => _fingerprint == null;

        internal bool MatchesListing(EmbeddedOwnedWorldSummary displayed) =>
            !IsNew && displayed?.CanContinue == true && displayed.WorldGuid != Guid.Empty &&
            WorldId == displayed.WorldGuid.ToString("N") && Generation == displayed.Generation &&
            _fingerprint == displayed.Fingerprint;

        private EmbeddedOwnedWorld(string directory, string worldId, EmbeddedLocalOwnerPin owner,
            ulong epoch = 0, GenerationManifest manifest = null, StoppedWorldPackProof activation = null,
            string activationConfigDigest = null, SoloActiveProof soloActivation = null,
            Guid? requiredSoloImportRecipient = null)
        {
            WorldDirectory = directory;
            WorldId = worldId;
            _owner = owner;
            _epoch = epoch;
            Generation = manifest?.Generation ?? 0;
            _fingerprint = manifest?.DurableFingerprint();
            _activation = activation;
            _soloActivation = soloActivation;
            _activationConfigDigest = activationConfigDigest;
            _requiredSoloImportRecipient = requiredSoloImportRecipient;
        }

        internal static EmbeddedOwnedWorld SelectNew(string privateRoot, string selectedLocalIdentityPath)
        {
            Guid id = Guid.NewGuid();
            string worldId = id.ToString("N");
            string directory = ResolveDirectory(privateRoot, id, allowMissing: true);
            return new EmbeddedOwnedWorld(directory, worldId, EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath));
        }

        private const int MaxListedWorldEntries = 256;

        private static bool IsWorldLeaf(string leaf, out Guid world)
        {
            world = Guid.Empty;
            return leaf != null && leaf.Length == 32 && Guid.TryParseExact(leaf, "N", out world) &&
                world != Guid.Empty && string.Equals(leaf, world.ToString("N"), StringComparison.Ordinal);
        }

        // A newly delivered UUID must not be hidden beyond the browser's cap.
        internal static void RequireRoomForDelivery(string root, Guid? ownClaim = null)
        {
            const string full = "The selected Owned world list is full. Nothing was replaced.";
            var worlds = new HashSet<Guid>();
            foreach (string dir in Directory.EnumerateDirectories(root))
                if (IsWorldLeaf(Path.GetFileName(dir), out var world) && worlds.Add(world) && worlds.Count >= MaxListedWorldEntries)
                    throw new InvalidDataException(full);
            // Claims are per UUID. After publication the UUID counts only once even
            // if its writer is still closing its delete-on-close claim.
            foreach (string path in Directory.EnumerateFiles(root, OwnedWorldPublication.ClaimPrefix + "*"))
            {
                string leaf = Path.GetFileName(path);
                if (leaf.StartsWith(OwnedWorldPublication.ClaimPrefix, StringComparison.Ordinal) &&
                    IsWorldLeaf(leaf.Substring(OwnedWorldPublication.ClaimPrefix.Length), out var world) &&
                    world != ownClaim && StoppedWorldPackDeliveryArea.IsReservationHeld(path) &&
                    worlds.Add(world) && worlds.Count >= MaxListedWorldEntries)
                    throw new InvalidDataException(full);
            }
        }

        // Called only at the first directory mutation of a confirmed, verified New.
        // The UUID is counted before the checkpoint constructor runs. Continue
        // never allocates a slot and no world.lock is acquired under the root lease.
        internal StoppedWorldPackOutputParent PublishNewDirectory()
        {
            if (!IsNew) return null;
            VerifyNewBeforeOpening();
            string root = Path.GetDirectoryName(WorldDirectory);
            bool pinned = StoppedWorldPackProof.SupportsActivationVolume(root);
#if HEADLESS_SERVER
            pinned = PinsNewDirectoryForTest ?? pinned;
#endif
            StoppedWorldPackOutputParent held = null;
            if (pinned)
            {
                // A substituted drive, an ancestor this user may not list or another
                // program renaming it does not make an ordinary New unsafe to publish.
                try { held = StoppedWorldPackOutputParent.OpenForNewRoot(root); }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException) { }
            }
            if (held == null)
            {
                PublishNewWithoutPins(root);
                return null;
            }
            try
            {
                using (StoppedWorldPackDeliveryArea.ReserveExactSibling(root, WorldDirectory))
                {
                    OwnedWorldPublication.PublishNew(root, () => held.CreateAndPinWorld(Guid.ParseExact(WorldId, "N")));
                }
#if HEADLESS_SERVER
                AfterNewDirectoryPublishedForTest?.Invoke();
#endif
                held.RequireHeldWorld(WorldDirectory);
                return held;
            }
            catch { held.Dispose(); throw; }
        }

        // World Pack activation needs verified NTFS renames, an ordinary New does not.
        // Elsewhere keep the same election and no-replace publication, without the pins.
        private void PublishNewWithoutPins(string root)
        {
            RequireUnlinkedDirectory(root, allowMissing: true);
            Directory.CreateDirectory(root);
            RequireUnlinkedDirectory(root, allowMissing: false);
            using var uuid = StoppedWorldPackDeliveryArea.ReserveExactSibling(root, WorldDirectory);
            OwnedWorldPublication.PublishNew(root, () =>
            {
                if (Directory.Exists(WorldDirectory) || File.Exists(WorldDirectory))
                    throw new InvalidDataException("This New selection is no longer an empty Embedded directory.");
                // Directory.Move never replaces an existing name on a single volume.
                string scratch = Path.Combine(root, ".owned-new-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(scratch);
                try { Directory.Move(scratch, WorldDirectory); }
                catch { Directory.Delete(scratch, recursive: false); throw; }
            });
        }

#if HEADLESS_SERVER
        internal Action AfterNewDirectoryPublishedForTest { get; set; }
        internal bool? PinsNewDirectoryForTest { get; set; }
#endif

        internal static EmbeddedOwnedWorldSummary[] ListSummaries(string privateRoot, string selectedLocalIdentityPath)
        {
            if (string.IsNullOrWhiteSpace(privateRoot) || string.IsNullOrWhiteSpace(selectedLocalIdentityPath))
                return Array.Empty<EmbeddedOwnedWorldSummary>();

            string fullRoot = Path.GetFullPath(privateRoot);
            RequireUnlinkedDirectory(fullRoot, allowMissing: true);
            if (!Directory.Exists(fullRoot))
                return Array.Empty<EmbeddedOwnedWorldSummary>();

            string fullKey = Path.GetFullPath(selectedLocalIdentityPath);
            string keyDir = Path.GetDirectoryName(fullKey);
            if (!string.IsNullOrWhiteSpace(keyDir))
                RequireUnlinkedDirectory(keyDir, allowMissing: true);
            RequireBrowsableIdentityEntries(fullKey);

            // Listing NEVER mints an identity key or creates any directories/files.
            if (!File.Exists(fullKey) && !File.Exists(fullKey + ".bak"))
                return Array.Empty<EmbeddedOwnedWorldSummary>();
            var existingOwner = EmbeddedLocalOwnerPin.ReadExisting(fullKey);

            var results = new List<EmbeddedOwnedWorldSummary>();
            foreach (string candidateDir in Directory.EnumerateDirectories(fullRoot))
            {
                if (results.Count >= MaxListedWorldEntries)
                    break;
                string leaf = Path.GetFileName(candidateDir);
                if (!IsWorldLeaf(leaf, out Guid worldGuid))
                    continue;

                results.Add(InspectSummary(candidateDir, worldGuid, leaf, fullKey, existingOwner));
            }

            results.Sort((a, b) =>
            {
                int c = b.CanContinue.CompareTo(a.CanContinue);
                if (c != 0) return c;
                int g = b.Generation.CompareTo(a.Generation);
                if (g != 0) return g;
                return string.Compare(a.WorldId, b.WorldId, StringComparison.Ordinal);
            });
            return results.ToArray();
        }

        // One known world, with the same checks as in the list.
        internal static EmbeddedOwnedWorldSummary InspectOne(string privateRoot, Guid world, string selectedLocalIdentityPath)
        {
            string directory = ResolveDirectory(privateRoot, world, allowMissing: true);
            string id = world.ToString("N"), key = Path.GetFullPath(selectedLocalIdentityPath);
            if (!Directory.Exists(directory))
                return new EmbeddedOwnedWorldSummary(world, id, null, 0L, 0, 0f, false, false, canContinue: false,
                    refusalReason: "The hosted world is no longer on this computer.");
            RequireBrowsableIdentityEntries(key);
            return InspectSummary(directory, world, id, key, EmbeddedLocalOwnerPin.ReadExisting(key));
        }

        internal static void RequireBrowsableIdentityEntries(string fullKey)
        {
            RequireRegularIdentityFileIfPresent(fullKey);
            RequireRegularIdentityFileIfPresent(fullKey + ".bak");
        }

        private static void RequireRegularIdentityFileIfPresent(string path)
        {
            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new InvalidDataException("The selected owner identity path must be a regular local file.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        private static EmbeddedOwnedWorldSummary InspectSummary(string candidateDir,
            Guid worldGuid, string worldId, string selectedLocalIdentityPath, EmbeddedLocalOwnerPin existingOwner)
        {
            bool isSolo = false;
            bool isTransfer = false;
            long generation = 0L;
            int gameDay = 0;
            float timeOfDay = 0f;
            string worldName = "Sailwind Co-op";
            try
            {
                RequireUnlinkedDirectory(candidateDir, allowMissing: false);
                var expectedSolo = SoloActiveProof.ReadIfCompleted(candidateDir);
                isSolo = expectedSolo != null;
                if (!isSolo) CheckpointWriter.RequireUnstagedForHosting(candidateDir);
                CheckpointWriter.RequireNoPendingReplacement(candidateDir);
                var owner = isSolo
                    ? EmbeddedLocalOwnerPin.ReadExactPrimary(selectedLocalIdentityPath)
                    : existingOwner;
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(candidateDir);
                var solo = SoloActiveProof.ReadIfCompleted(candidateDir);
                if (expectedSolo == null ? solo != null : !expectedSolo.Matches(solo))
                    throw new InvalidDataException("The selected Solo activation changed while taking the stopped world lock.");
                var activation = solo == null ? StoppedWorldPackProof.ReadCompletedActivationIfPresent(candidateDir) : null;
                isTransfer = activation != null;
                stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
                generation = current?.Generation ?? 0L;
                gameDay = db?.GameDay ?? 0;
                timeOfDay = db?.TimeOfDay ?? 0f;
                if (!string.Equals(db?.WorldId, worldId, StringComparison.Ordinal))
                    throw new InvalidDataException("The selected directory does not contain its registered Embedded world.");

                string configPath = Path.Combine(candidateDir, "server.config.json");
                var config = ServerConfig.ReadRequiredPrimaryConfig(configPath, canonicalDedicated: true, out _);
                if (!string.IsNullOrWhiteSpace(config.WorldName))
                    worldName = config.WorldName;
                RequireEmbeddedShell(config);
                if (!string.Equals(config.WorldId, worldId, StringComparison.Ordinal) ||
                    !config.PointsAtWorld(configPath, candidateDir))
                    throw new InvalidDataException("The Embedded world's primary configuration does not match this world.");
                DedicatedWorldProfile.RejectRawImport(config);
                PlayableWorldStartup.ValidateRules(candidateDir, config);

                RequireOwnerAccess(config, owner);

                owner.RequireUnchanged();
                owner.RequireExistingOrigin(db);
                if (solo != null)
                {
                    owner.RequireExactPrimaryUnchanged();
                    solo.RequireSelectedProfile(owner);
                    solo.VerifySelectedCheckpoint(db, current);
                    RequireSoloImportRecipient(db, current, solo, config);
                }
                else if (activation != null)
                {
                    activation.VerifySelectedCheckpoint(db, current);
                    if (current.Generation == activation.Generation &&
                        (VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) ?? Guid.Empty) != activation.Recipient)
                        throw new InvalidDataException("The selected World Pack does not match its recorded private import recipient.");
                }

                return new EmbeddedOwnedWorldSummary(worldGuid, worldId, worldName,
                    generation, gameDay, timeOfDay, isSolo, isTransfer, canContinue: true, refusalReason: "",
                    fingerprint: current.DurableFingerprint())
                {
                    MaxClients = config.MaxClients,
                    // The checkpoint may be older than the last minutes, so any later operation counts as played.
                    // A world which was never opened has no operation directory yet.
                    OwnerHasPlayed = !VanillaOwnerImport.HasPending(db) ||
                        Directory.Exists(Path.Combine(candidateDir, "operations")) &&
                        WalJournal.ScanReadOnlyForTransfer(candidateDir, current.LastOperationId).Count != 0,
                };
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException ||
                e is UnauthorizedAccessException || e is ArgumentException ||
                e is FormatException || e is NotSupportedException ||
                e is OverflowException || e is System.Security.SecurityException ||
                e is AggregateException)
            {
                string detail = e is AggregateException agg ? (agg.Flatten().InnerExceptions.Count > 0 ? agg.Flatten().InnerExceptions[0].Message : e.Message) : e.Message;
                return new EmbeddedOwnedWorldSummary(worldGuid, worldId, worldName,
                    generation, gameDay, timeOfDay, isSolo, isTransfer, canContinue: false, refusalReason: detail);
            }
        }

        internal static void RequireEmbeddedShell(ServerConfig config)
        {
            if (PlayableWorldStartup.RequiresStandaloneForServerPlugins(config))
                throw new InvalidDataException("Server plugins require the standalone Dedicated server.");
            if (config.RequireVerifiedSteamIdentity)
                throw new InvalidDataException("Worlds requiring verified Steam identity require the standalone Dedicated server.");
        }

        internal static void RequireOwnerAccess(ServerConfig config, EmbeddedLocalOwnerPin owner)
        {
            var acl = new IdentityStore(config);
            if (acl.IsBanned(owner.PlayerId, owner.PublicKey) ||
                (!acl.IsWhitelisted(owner.PlayerId, owner.PublicKey) && !acl.IsAdmin(owner.PlayerId, owner.PublicKey)))
                throw new InvalidDataException("The selected local profile is not permitted by this world's access list.");
        }

        internal static EmbeddedOwnedWorld SelectCurrent(string privateRoot, Guid selectedWorldId, string selectedLocalIdentityPath)
        {
            string worldId = selectedWorldId.ToString("N");
            string directory = ResolveDirectory(privateRoot, selectedWorldId, allowMissing: false);
            var expectedSolo = SoloActiveProof.ReadIfCompleted(directory);
            if (expectedSolo == null) CheckpointWriter.RequireUnstagedForHosting(directory);
            var owner = expectedSolo != null
                ? EmbeddedLocalOwnerPin.ReadExactPrimary(selectedLocalIdentityPath)
                : EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath);
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(directory);
            var solo = SoloActiveProof.ReadIfCompleted(directory);
            if (expectedSolo == null ? solo != null : !expectedSolo.Matches(solo))
                throw new InvalidDataException("The selected Solo activation changed while taking the stopped world lock.");
            var activation = solo == null ? StoppedWorldPackProof.ReadCompletedActivationIfPresent(directory) : null;
            stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: true);
            if (!string.Equals(db.WorldId, worldId, StringComparison.Ordinal))
                throw new InvalidDataException("The selected directory does not contain its registered Embedded world.");

            // This is the ordinary Continue choice. A copied world must already
            // have completed activation; selecting it cannot move a marker,
            // reopen the retired source, or infer ownership from a recipient.
            string configDigest = null;
            Guid? requiredSoloRecipient = null;
            if (activation != null || solo != null)
            {
                string configPath = Path.Combine(directory, "server.config.json");
                var config = ServerConfig.ReadRequiredPrimaryConfig(configPath,
                    canonicalDedicated: true, out configDigest);
                if (PlayableWorldStartup.RequiresStandaloneForServerPlugins(config))
                    throw new InvalidDataException("Server plugins require the standalone Dedicated server.");
                if (solo != null)
                {
                    if (!string.Equals(config.WorldId, worldId, StringComparison.Ordinal) ||
                        !config.PointsAtWorld(configPath, directory))
                        throw new InvalidDataException("The activated Solo world's primary configuration does not match this world.");
                    requiredSoloRecipient = RequireSoloImportRecipient(db, current, solo, config);
                }
            }
            var choice = new EmbeddedOwnedWorld(directory, worldId, owner, db.WorldEpoch, current, activation,
                configDigest, solo, requiredSoloRecipient);
            choice.VerifyLoaded(db, current);
            return choice;
        }

        internal static Guid? RequireSoloImportRecipient(WorldDatabase db, GenerationManifest current,
            SoloActiveProof solo, ServerConfig config)
        {
            var pending = VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db);
            if (current.Generation == SoloActiveProof.InitialGeneration)
            {
                if (pending != solo.Owner)
                    throw new InvalidDataException("The activated Solo genesis does not match its original private recipient.");
                if (config != null && config.ImportOwnerPlayerId != solo.Owner)
                    throw new InvalidDataException("The activated Solo world's configured import recipient differs from its recorded owner.");
                return solo.Owner;
            }
            if (pending.HasValue)
            {
                if (pending.Value != solo.Owner)
                    throw new InvalidDataException("The activated Solo world's remaining private import does not match its recorded owner.");
                if (config != null && config.ImportOwnerPlayerId != solo.Owner)
                    throw new InvalidDataException("The activated Solo world's configured import recipient differs from its remaining private import.");
                return solo.Owner;
            }
            return null;
        }

        internal bool MatchesSelectedIdentity(string path, Guid playerId, string publicKey) =>
            _owner.MatchesSelection(path, playerId, publicKey);

        internal void VerifyLocation(string worldDirectory)
        {
            if (!string.Equals(WorldDirectory, Path.GetFullPath(worldDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("The Embedded world was redirected outside its selected directory.");
            RequireUnlinkedDirectory(WorldDirectory, allowMissing: IsNew);
        }

        internal void RequireHostingFence(string worldDirectory)
        {
            if (_soloActivation == null)
            {
                CheckpointWriter.RequireUnstagedForHosting(worldDirectory);
                return;
            }
            VerifyLocation(worldDirectory);
            VerifySoloWriterProof();
        }

        // Only the existing Owned Continue choice passes this evidence to a
        // live writer. The exact proof is rechecked before checkpoint writes.
        internal SoloActiveProof VerifySoloWriterProof(WorldDatabase snapshot = null)
        {
            var current = SoloActiveProof.ReadIfCompleted(WorldDirectory);
            if (_soloActivation == null || !_soloActivation.Matches(current))
                throw new InvalidDataException("The selected Solo activation evidence changed. Select the current world again.");
            _owner.RequireExactPrimaryUnchanged();
            current.RequireSelectedProfile(_owner);
            if (snapshot != null)
            {
                current.VerifyWorldLineage(snapshot);
                _owner.RequireExistingOrigin(snapshot);
                var pending = VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(snapshot);
                if (pending.HasValue && pending.Value != current.Owner)
                    throw new InvalidDataException("The activated Solo world's remaining private import does not match its recorded owner.");
            }
            return current;
        }

        internal void RequireMatchingConfig(ServerConfig config)
        {
            if (!string.Equals(config.WorldId, WorldId, StringComparison.Ordinal))
                throw new InvalidDataException("The Embedded configuration does not match the selected world.");
            if ((_activation != null || _soloActivation != null) &&
                !string.Equals(config.ExactPrimaryStartupDigest, _activationConfigDigest, StringComparison.Ordinal))
                throw new InvalidDataException("The transferred Embedded world's primary configuration changed. Select the current world again.");
            if (_soloActivation != null && _requiredSoloImportRecipient.HasValue &&
                config.ImportOwnerPlayerId != _requiredSoloImportRecipient.Value)
                throw new InvalidDataException("The activated Solo world's configured import recipient differs from its recorded owner.");
        }

        internal void VerifyPreparedCurrent()
        {
            if (IsNew) throw new InvalidOperationException("The new world has no checkpoint yet.");
            using var stopped = CheckpointWriter.OpenExistingStoppedWorld(WorldDirectory);
            stopped.ReadStoppedEmbeddedCurrent(out var db, out var current, verifyTemplate: false);
            VerifyLoaded(db, current);
        }

        internal void VerifyNewBeforeOpening()
        {
            if (!IsNew) return;
            _owner.RequireUnchanged();
            if (DedicatedWorldProfile.IsInitializedOrIncomplete(WorldDirectory))
                throw new InvalidDataException("This New selection is no longer an empty Embedded directory.");
        }

        internal void VerifyLoaded(WorldDatabase db, GenerationManifest current)
        {
            _owner.RequireUnchanged();
            if (IsNew && db == null && current == null) return;
            if (IsNew || db == null || current == null || db.WorldId != WorldId || db.WorldEpoch != _epoch ||
                current.Generation != Generation || current.DurableFingerprint() != _fingerprint)
                throw new InvalidDataException("The Embedded world changed. Select the current checkpoint again before hosting.");
            _owner.RequireExistingOrigin(db);
            if (_soloActivation != null)
            {
                var verified = VerifySoloWriterProof();
                verified.VerifySelectedCheckpoint(db, current);
                RequireSoloImportRecipient(db, current, verified, config: null);
            }
            else VerifyTransferActivation(db, current);
        }

        private void VerifyTransferActivation(WorldDatabase db, GenerationManifest current)
        {
            // Called again while opening under the ordinary writer lock. Two
            // missing markers must not turn a selected transfer into an
            // ordinary world with the very same checkpoint bytes.
            var seen = StoppedWorldPackProof.ReadCompletedActivationIfPresent(WorldDirectory);
            if (_activation == null ? seen != null : seen == null || !_activation.SameDelivery(seen))
                throw new InvalidDataException("The selected World Pack activation evidence changed. Select the current world again.");
            if (_activation == null) return;

            _activation.VerifySelectedCheckpoint(db, current);
            // The original cut still contains its recorded recipient. A
            // later ordinary checkpoint can legitimately consume that remainder.
            if (current.Generation == _activation.Generation &&
                (VanillaOwnerImport.ReadPendingPrivateRecipientForTransfer(db) ?? Guid.Empty) != _activation.Recipient)
                throw new InvalidDataException("The selected World Pack does not match its recorded private import recipient.");
        }

        internal void RecordReadyGenesis(WorldDatabase database)
        {
            if (!IsNew || database.WorldId != WorldId)
                throw new InvalidOperationException("An Embedded origin can only be recorded for the selected new world.");
            _owner.RequireUnchanged();
            EmbeddedWorldOrigin.RecordNew(database, _owner.PlayerId, _owner.PublicKey);
        }

        internal static string ResolveDirectory(string root, Guid id, bool allowMissing)
        {
            if (string.IsNullOrWhiteSpace(root) || id == Guid.Empty)
                throw new ArgumentException("Select an Embedded worlds root and non-empty world identifier.");
            string path = Path.Combine(Path.GetFullPath(root), id.ToString("N"));
            RequireUnlinkedDirectory(path, allowMissing);
            return path;
        }

        internal static void RequireUnlinkedDirectory(string directory, bool allowMissing)
        {
            for (var entry = new DirectoryInfo(directory); entry != null; entry = entry.Parent)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry.FullName); }
                catch (FileNotFoundException) when (allowMissing) { continue; }
                catch (DirectoryNotFoundException) when (allowMissing) { continue; }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("Embedded world folders must be regular directories, not links.");
            }
        }
    }
}
