using System;
using System.IO;
using System.Threading;

namespace SailwindCoop.WorldServer
{
    // Null selection is the CLI's open-or-create policy. A menu choice must never
    // silently become a different world, or an import, while the port is binding.
    internal sealed class PlayableWorldSelection
    {
        private readonly string _id;
        private readonly ulong _epoch;
        private readonly long _generation;
        internal EmbeddedOwnedWorld OwnedWorld { get; }
        internal bool IsNew => OwnedWorld?.IsNew ?? _id == null;
        internal int NewWorldPlayerLimit { get; set; }
        // Host this game only: the guests of the slot's last hosted world join this one before it opens.
        internal HostedCarryoverSource Carryover { get; set; }

        private PlayableWorldSelection(EmbeddedOwnedWorld owned) =>
            OwnedWorld = owned ?? throw new ArgumentNullException(nameof(owned));

        internal static PlayableWorldSelection ForOwnedWorld(EmbeddedOwnedWorld owned) =>
            new PlayableWorldSelection(owned);

        private PlayableWorldSelection(string id, ulong epoch, long generation)
        {
            _id = id;
            _epoch = epoch;
            _generation = generation;
        }

        internal static readonly PlayableWorldSelection New = new PlayableWorldSelection(null, 0, 0);

        internal static PlayableWorldSelection Continue(string id, ulong epoch, long generation)
        {
            DedicatedWorldProfile.RequireWorldId(id);
            if (epoch == 0 || generation <= 0)
                throw new InvalidDataException("A verified world epoch and generation are required.");
            return new PlayableWorldSelection(id, epoch, generation);
        }

        internal void Verify(WorldDatabase db, GenerationManifest manifest)
        {
            if (OwnedWorld != null)
            {
                OwnedWorld.VerifyLoaded(db, manifest);
                return;
            }
            if (_id == null && db == null && manifest == null) return;
            if (_id != null && db != null && manifest != null && _id == db.WorldId &&
                _epoch == db.WorldEpoch && _generation == manifest.Generation) return;
            throw new InvalidDataException("The selected world changed. Refresh the world list before hosting.");
        }
    }

    // One prepared launch owns one deferred publication. The caller owns its
    // transport. The host owns the world lock and releases it even on failure.
    internal sealed class PlayableWorldStartup
    {
        internal readonly string WorldDirectory;
        internal readonly ServerConfig Config;
        internal readonly bool CreatedNewConfig;
#if EMBEDDED_OWNER_UNITY_QA
        internal SailwindCoop.Runtime.EmbeddedUnityQaOwnerPin PrivateOwner;
#endif
        private readonly PlayableWorldSelection _selection;
        private readonly Action<string> _publish;
        private readonly RawSaveWorldImport _import;
        private int _opened;

        private PlayableWorldStartup(string directory, ServerConfig config, bool created,
            Action<string> publish, PlayableWorldSelection selection, RawSaveWorldImport import)
        {
            _import = import;
            WorldDirectory = directory;
            Config = config;
            CreatedNewConfig = created;
            _publish = publish;
            _selection = selection;
        }

        internal static PlayableWorldStartup PrepareEmbedded(string directory, PlayableWorldSelection selection)
        {
            if (selection == null) throw new ArgumentNullException(nameof(selection));
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Select a world directory.", nameof(directory));
            string full = Path.GetFullPath(directory);
            selection.OwnedWorld?.VerifyLocation(full);
            return Prepare(Path.Combine(full, "server.config.json"), full, full, true, selection);
        }

        internal static PlayableWorldStartup PrepareDedicated(string configPath, string configDirectory,
            string explicitWorld, bool worldOnly, string importSavePath = null)
            => Prepare(configPath, configDirectory, explicitWorld, worldOnly, null,
                string.IsNullOrWhiteSpace(importSavePath) ? null : RawSaveWorldImport.Read(importSavePath));

        private static PlayableWorldStartup Prepare(string configPath, string configDirectory,
            string explicitWorld, bool worldOnly, PlayableWorldSelection selection, RawSaveWorldImport import = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitWorld))
                RequireOrdinaryStartupDirectory(explicitWorld, selection?.OwnedWorld);
            RequireOrdinaryStartupDirectory(configDirectory, selection?.OwnedWorld);
            string directory = explicitWorld;
            bool unrelated = false;
            ServerConfig config = ServerConfig.PrepareLoadOrCreate(configPath, out bool created,
                worldOnly ? "." : "world", candidate =>
                {
                    candidate.SecondarySaveSearchDir = worldOnly ? "" : configDirectory;
                    if (string.IsNullOrWhiteSpace(explicitWorld))
                        directory = candidate.ResolveWorldDirectory(configDirectory);
                    else if (selection != null)
                    {
                        ValidateEmbeddedConfig(directory, candidate);
                        if (selection.OwnedWorld is EmbeddedOwnedWorld owned)
                        {
                            if (owned.IsNew)
                            {
                                candidate.WorldId = owned.WorldId;
                                // Allow a larger first session before the initial config is captured.
                                // A small session must not permanently shrink the world's default.
                                candidate.MaxClients = Math.Max(candidate.MaxClients, Math.Min(250, selection.NewWorldPlayerLimit));
                            }
                            owned.RequireMatchingConfig(candidate);
                        }
                    }
                    else
                    {
                        try { unrelated = !candidate.PointsAtWorld(candidate.ConfigFilePath, directory); }
                        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                        {
                            // A malformed default route may still be overridden for this CLI launch.
                            unrelated = true;
                        }
                        if (unrelated) candidate.WorldId = Guid.NewGuid().ToString("N");
                    }
                    RequireOrdinaryStartupDirectory(directory, selection?.OwnedWorld);
                    if (selection?.OwnedWorld?.IsNew == false)
                    {
                        DedicatedWorldProfile.RejectRawImport(candidate);
                        selection.OwnedWorld.VerifyPreparedCurrent();
                    }
                    else DedicatedWorldProfile.Preflight(directory, candidate, selection, explicitImport: import != null);
                    ValidateRules(directory, candidate);
                }, out var publish, canonicalDedicated: true, requireExactPrimary: selection?.OwnedWorld?.IsNew == false);

            if (selection?.IsNew == true && !created)
                throw new InvalidDataException("Choose a new world directory without an existing server configuration.");
            if (unrelated)
            {
                // A one-launch --world override must never publish to the default world's config.
                config.AccessChangesSessionOnly = true;
                publish = _ => { };
                created = false;
            }
            return new PlayableWorldStartup(directory, config, created, publish, selection, import);
        }

        private static void RequireOrdinaryStartupDirectory(string directory, EmbeddedOwnedWorld owned)
        {
            if (owned != null) owned.RequireHostingFence(directory);
            else CheckpointWriter.RequireUnstagedForHosting(directory);
            CheckpointWriter.RequireNoPendingReplacement(directory);
        }

        internal static bool RequiresStandaloneForServerPlugins(ServerConfig candidate) => candidate.EnableServerPlugins;

        private static void ValidateEmbeddedConfig(string directory, ServerConfig candidate)
        {
            if (RequiresStandaloneForServerPlugins(candidate))
                throw new InvalidDataException("Server plugins require the standalone Dedicated server.");
            string expected = Path.GetFullPath(Path.Combine(directory, "server.config.json"));
            if (!string.Equals(expected, candidate.ConfigFilePath, StringComparison.Ordinal))
                throw new InvalidDataException("The embedded configuration path changed during startup.");
            try
            {
                if (candidate.PointsAtWorld(expected, directory)) return;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw new InvalidDataException("Invalid embedded world directory.", ex);
            }
            throw new InvalidDataException("The embedded configuration points to a different world.");
        }

        internal static void ValidateRules(string directory, ServerConfig candidate)
        {
            candidate.ValidateCargoTradeModes();
            DedicatedGameplayPolicy.Apply(candidate);
            candidate.ValidateDurableCommandSource(directory, standardStandaloneWorlds: true);
            WorldServerHost.RequireUnstagedRecoveryLayout(directory, candidate);
        }

        internal WorldServerHost Open(IWorldServerTransport transport
#if HEADLESS_SERVER
            , AdminLabProvision adminLab = null
#endif
            )
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            if (Interlocked.Exchange(ref _opened, 1) != 0)
                throw new InvalidOperationException("Prepare a new startup after each host attempt.");
            // Config is mutable while the caller binds the transport. The locked disk
            // check in WorldServerHost cannot detect edits to the in-memory candidate.
            if (_selection != null)
            {
                ValidateEmbeddedConfig(WorldDirectory, Config);
                _selection.OwnedWorld?.VerifyLocation(WorldDirectory);
                _selection.OwnedWorld?.RequireMatchingConfig(Config);
                _selection.OwnedWorld?.VerifyNewBeforeOpening();
            }
            return new WorldServerHost(WorldDirectory, transport, Config, prelockedCheckpoints: null,
                deferModSharingScan: _selection != null, standardStandaloneWorlds: true,
                publishStartupConfig: _publish, selection: _selection, saveImport: _import
#if HEADLESS_SERVER
                , adminLab: adminLab
#endif
#if EMBEDDED_OWNER_UNITY_QA
                , privateOwner: PrivateOwner
#endif
            );
        }

        // Used by startup race tests to interpose a competing config writer.
        internal void PublishForTest(string worldId) => _publish(worldId);
    }
}
