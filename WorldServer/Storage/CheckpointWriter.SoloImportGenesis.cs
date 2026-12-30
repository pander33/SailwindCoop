using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // This capability never leaves the single synchronous genesis write
        // below. It cannot attach to an existing or ordinary host writer.
        private WorldDatabase _soloGenesis;

        internal static InvalidDataException PrivateSoloStagingPathTooLong() =>
            new InvalidDataException("The private Solo stage path is too long. Select an independent staging folder closer to the drive root.");

        internal static void RequireSoloImportPathBudget(string directory, WorldDatabase genesis = null)
        {
            // The reservation itself supports an extended path, but the
            // managed .NET 4.6 writer and readers still use ordinary paths.
            // These Windows limits include room for the terminating NUL.
            const int MaxFilePath = 260, MaxDirectoryPath = 248;
            // AtomicSaveFile.StageFile appends ".<GUID N>.tmp" to the full target.
            const string AtomicStageSuffix = ".00000000000000000000000000000000.tmp";
            const string GenerationOne = "000001";
            string generation = Path.Combine(directory, "generations", GenerationOne);
            string sidecars = Path.Combine(generation, "sidecars");
            if (sidecars.Length >= MaxDirectoryPath) throw PrivateSoloStagingPathTooLong();

            void CheckFile(string path)
            {
                if (path.Length >= MaxFilePath) throw PrivateSoloStagingPathTooLong();
            }
            foreach (string name in new[] { "world.lock", "template.save", WorldPackStageMarker, DurableCommandArchiveMarker })
                CheckFile(Path.Combine(directory, name));
            foreach (string name in new[] { "world-state.bin", "profiles.bin", "markets.bin", "manifest.json" })
                CheckFile(Path.Combine(generation, name));
            CheckFile(Path.Combine(sidecars, "sidecars.pack"));
            foreach (string name in new[] { "server.config.json", "current.manifest", StoppedWorldPackProof.SoloImportReceipt, WorldContentCatalog.FileName })
                CheckFile(Path.Combine(directory, name) + AtomicStageSuffix);
            foreach (string key in WorldDatabase.PossibleCheckpointMaterializationKeys())
                CheckFile(Path.Combine(sidecars, SanitizeFileName(key) + ".bin"));
            if (genesis != null)
            {
                RequireUniqueStarterProjectionNames(genesis.Sidecars.Keys);
                foreach (string key in genesis.Sidecars.Keys)
                    CheckFile(Path.Combine(sidecars, SanitizeFileName(key) + ".bin"));
            }
        }

        internal static GenerationManifest WriteFreshSoloImportGenesis(string stagedDirectory,
            WorldDatabase genesis, ServerConfig config, byte[] neutralTemplate, out string generatedConfigDigest) =>
            WriteFreshSoloImportGenesisWithCatalog(stagedDirectory, genesis, config, neutralTemplate, null, out generatedConfigDigest);

        internal static GenerationManifest WriteFreshSoloImportGenesisWithCatalog(string stagedDirectory,
            WorldDatabase genesis, ServerConfig config, byte[] neutralTemplate, byte[] catalogBytes, out string generatedConfigDigest)
        {
            string directory = Path.GetFullPath(stagedDirectory);
            if (genesis == null || config == null || genesis.WorldId != config.WorldId ||
                Path.GetFileName(directory) != WorldPackStagePrefix + genesis.WorldId ||
                !genesis.IsDurableCommandWorld || !VittlesNativeSave.ValidSoloFeatures(genesis,DedicatedWorldProfile.RequiredFeatures) ||
                genesis.WorldEpoch != 1 || genesis.LastOperationId != 0 || genesis.IsNewWorld ||
                config.WorldDirectory != "." || config.AdminIds.Count != 0 || config.WhitelistIds.Count != 0 ||
                config.EnableServerPlugins || !VanillaOwnerImport.IsFreshBoundPrivateTransfer(genesis, config.ImportOwnerPlayerId) ||
                !genesis.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) ||
                !EmbeddedWorldOrigin.TryDecode(originBytes, out var origin) ||
                origin.WorldId.ToString("N") != genesis.WorldId || origin.Epoch != genesis.WorldEpoch ||
                origin.OwnerPlayerId != config.ImportOwnerPlayerId || neutralTemplate == null || neutralTemplate.Length == 0)
                throw new InvalidDataException("A fresh, fenced and exactly owner-bound Solo import genesis is required.");

            DedicatedWorldProfile.RejectRawImport(config);
            string catalogDigest = catalogBytes == null ? null : SoloContentCatalogPin.Hash(catalogBytes);
            SoloContentCatalogPin.RequireDatabase(genesis, catalogDigest, fresh: true);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: false);
            StoppedWorldPackCopy.RequireKnownFence(directory, WorldPackStageMarker);
            string prefix = Path.Combine(directory, WorldPackStageMarker);
            if (!Directory.EnumerateFileSystemEntries(directory).SequenceEqual(new[] { prefix }, StringComparer.Ordinal))
                throw new IOException("The elected Solo import stage is not empty. No entries were replaced.");

            using var writer = new CheckpointWriter(directory, createDirectories: false)
            {
                _lockStream = new FileStream(Path.Combine(directory, "world.lock"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None),
                _soloGenesis = genesis,
            };
            writer.RequireSoloGenesisMutation(genesis);
            writer._lockStream.Flush(true); // Create the normal empty stopped-lease marker; don't advertise a host.
            Directory.CreateDirectory(writer._generationsDir);
            byte[] configBytes = Encoding.UTF8.GetBytes(config.ToJson());
            generatedConfigDigest = ComputeSha256Hex(configBytes);
            AtomicSaveFile.WriteNew(Path.Combine(directory, "server.config.json"),
                stream => stream.Write(configBytes, 0, configBytes.Length));
            writer.CreateFreshDurableCommandLayout(genesis.RequiredDurableFeatures);
            writer.EnsureTemplate(neutralTemplate);
            if (catalogBytes != null)
                AtomicSaveFile.WriteNew(Path.Combine(directory, WorldContentCatalog.FileName),
                    stream => stream.Write(catalogBytes, 0, catalogBytes.Length));
            using var heldCatalog = SoloContentCatalogPin.Hold(directory, catalogDigest, fresh: true);
            return writer.WriteCheckpoint(genesis, Array.Empty<OperationReceiptRecord>());
        }

        internal string RequireSoloImportStoppedLease()
        {
            string path = RequireStoppedWorldLease();
            if (!WindowsRegularReadHandle.Matches(_lockStream.SafeFileHandle, Path.Combine(path, "world.lock")))
                throw new InvalidDataException("The private Solo stage needs its exact regular, unlinked stopped lock.");
            return path;
        }

        internal static string[] RequireSoloGenesisFiles(string directory, WorldDatabase state)
        {
            RequireUniqueStarterProjectionNames(state.Sidecars.Keys);
            string generation = Path.Combine(directory, "generations", "000001");
            string sidecars = Path.Combine(generation, "sidecars");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(sidecars, allowMissing: false);
            var expected = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
            {
                Path.Combine(generation, "world-state.bin"), Path.Combine(generation, "profiles.bin"),
                Path.Combine(generation, "markets.bin"), Path.Combine(generation, "manifest.json"), sidecars,
                Path.Combine(sidecars, "sidecars.pack"),
            };
            foreach (string key in state.Sidecars.Keys)
                expected.Add(Path.Combine(sidecars, SanitizeFileName(key) + ".bin"));
            string[] files = expected.Where(p => p != sidecars).Select(p => p.Substring(directory.Length + 1)).ToArray();
            foreach (string entry in Directory.EnumerateFileSystemEntries(generation).Concat(Directory.EnumerateFileSystemEntries(sidecars)))
            {
                if (!expected.Remove(entry))
                    throw new InvalidDataException("The Solo genesis contains a foreign checkpoint entry.");
                if (entry == sidecars) continue;
                if (!IsRegularCheckpointEntry(entry))
                    throw new InvalidDataException("The Solo genesis contains an irregular checkpoint entry.");
                using var file = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!WindowsRegularReadHandle.Matches(file.SafeFileHandle, entry))
                    throw new InvalidDataException("A Solo genesis checkpoint entry no longer has its exact independent file.");
            }
            if (expected.Count != 0)
                throw new InvalidDataException("The Solo genesis checkpoint inventory is incomplete.");
            return files;
        }

        private void WriteCheckpointEntry(string path, byte[] bytes)
        {
            if (_soloGenesis == null)
            {
                WriteFileDurable(path, bytes);
                return;
            }
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.WriteThrough);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        private void RequireSoloGenesisMutation(WorldDatabase snapshot)
        {
            if (_disposed || _lockStream?.CanWrite != true || _soloGenesis == null ||
                (snapshot != null && !ReferenceEquals(snapshot, _soloGenesis)))
                throw new InvalidOperationException("The exact private Solo genesis writer is required.");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(_worldDir, allowMissing: false);
            StoppedWorldPackCopy.RequireKnownFence(_worldDir, WorldPackStageMarker);
            RequireNoPendingReplacement(_worldDir);
            foreach (string unexpected in new[] { "current.manifest", "current.manifest.bak", "previous.manifest",
                "previous.manifest.bak", "operations", StoppedWorldPackProof.RetirementMarker, StoppedWorldPackProof.DeliveryMarker,
                StoppedWorldPackProof.ActivationPendingMarker, StoppedWorldPackProof.ActivatedMarker, StoppedWorldPackProof.SoloImportReceipt })
                if (StoppedWorldPackProof.MarkerExists(_worldDir, unexpected))
                    throw new InvalidDataException("A fresh Solo import cannot replace or accumulate existing world state.");
        }
    }
}
