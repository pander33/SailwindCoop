using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Lifecycle controller for an in-process <see cref="WorldServerHost"/> backed by
    /// <see cref="LiteNetLibWorldTransport"/>.
    /// </summary>
    public sealed partial class EmbeddedHostController : IDisposable
    {
        private readonly EmbeddedStartCandidates _startCandidates = new EmbeddedStartCandidates(LoadServerIdentity);
        private LiteNetLibWorldTransport _transport;
        private WorldServerHost _host;
        private Guid _ownerPlayerId;
        private bool _running;
        private bool _steamFriendsOnly;
        private bool _disposed, _releasing, _menuStopInProgress;
        private enum DeferredClose { None, Stop, Dispose }
        private DeferredClose _deferredClose;
        private FixedTickCadence _realtimeCadence;

        public const string StandaloneNewWorldName = "new-world";

        public bool IsRunning => _running && _host != null && _transport != null;
        public int BoundPort => _transport != null ? _transport.BoundPort : 0;
        public bool SteamRelayActive => IsSteamRelayAdvertising;
        public bool SteamFriendsOnly => _relayOnly || _steamFriendsOnly;
        public bool AcceptingClients => IsRunning && !_host.PreparingStop && !_host.IsDraining && !_host.IsSessionLocked;
        internal string RecoveryMessage { get; private set; }
        internal bool RecoveryRequired => RecoveryMessage != null;
        internal bool RetainsHostedWorld => IsRunning || _startCandidates.HasCandidate;

        // A checkpoint callback can synchronously ask to quit. Let the current
        // writer finish before releasing its resources; never start a second drain.
        private bool TryBeginMenuStopScope()
        {
            if (_disposed || _releasing || _menuStopInProgress || RecoveryRequired) return false;
            _menuStopInProgress = true;
#if EMBEDDED_HOST
            CloseRelayInvitePreviewOffer(_relayInvitePreviewOffer);
#endif
            return true;
        }

        private bool MenuStopStillOwned => _menuStopInProgress && _deferredClose == DeferredClose.None &&
            !_disposed && !RecoveryRequired;

        private void EndMenuStopScope()
        {
            var pending = _deferredClose;
            _menuStopInProgress = false;
            _deferredClose = DeferredClose.None;
            if (pending == DeferredClose.Dispose) Dispose();
            else if (pending == DeferredClose.Stop) Stop();
        }

        private void RequireRecovery(string directory, string reason)
        {
            if (RecoveryRequired) return;
            RecoveryMessage = "Hosted world stopped. Restart and recover from the checkpoint and journal in " +
                directory + ". " + reason;
            LastError = RecoveryMessage;
            Plugin.Logger?.LogError("[EmbeddedHost] " + RecoveryMessage);
        }
        public string WorldDirectory { get; private set; } = "";
        public string SourceSavePath { get; private set; } = "";
        public bool HasSourceSave => !string.IsNullOrWhiteSpace(SourceSavePath);
        public bool IsStandaloneNewWorld { get; private set; }
        public string AdminToken { get; private set; } = "";
        public string LastError { get; private set; } = "";
        public string SteamRelayNote { get; private set; } = "";
        public int LastSyncClonedVesselCount { get; private set; }
        public int LastSyncStoredVesselCount { get; private set; }
        public WorldServerHost Host => _host;

        public int PlayingCount => _host != null ? _host.PlayingCount : 0;
        public int ConnectedPeerCount => _host != null ? _host.ConnectedPeerCount : 0;

        public string SummaryText
        {
            get
            {
                if (!IsRunning)
                {
                    return string.IsNullOrEmpty(LastError)
                        ? "Embedded host stopped"
                        : "Embedded host stopped: " + LastError;
                }

                ServerConfig cfg = _host.Config;
                string name = !string.IsNullOrEmpty(cfg?.WorldName) ? cfg.WorldName : (cfg?.WorldId ?? "world");
                int max = cfg != null ? Math.Max(1, cfg.EmbeddedCapacity) : 16;
                string steam = SteamRelayActive ? "Steam:on" : "Steam:off";
                return name + " (port " + BoundPort + ", players " + PlayingCount + "/" + max +
                       ", peers " + ConnectedPeerCount + ", " + steam + ")";
            }
        }

        public static bool HasStandaloneNewWorldCheckpoint()
            => HasValidWorldCheckpoint(ResolveWorldDirectory(null, StandaloneNewWorldName));

        public bool StartNewOrFromCurrentSave(
            int port,
            bool enableSteam,
            string worldName = null,
            ServerConfig overrideConfig = null,
            string worldDirectory = null,
            bool steamFriendsOnly = true,
            bool forceExportFromSave = false,
            bool allowVanillaSaveImport = true,
            bool resetExistingWorld = false)
        {
            LastError = "In-game hosting is not supported. Run a standalone Dedicated server.";
            return false;
        }

        // Stage New/Continue through the common playable profile before any session
        // change. Preparation does not bind, acquire the writer lock, open the
        // world, or reserve the attempt; Open still revalidates the choice.
        internal bool TryPrepareCanonicalStart(string worldDirectory, PlayableWorldSelection selection,
            out PlayableWorldStartup startup)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(EmbeddedHostController));

            startup = null;
#if !THUNDERSTORE
            if (ModSessionFilter.IsActive) { LastError = "Restore all mods before hosting."; return false; }
#endif
            if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError)) { LastError=betterFishingError; return false; }
            if (!RadRefinementsCompat.TryPrepareCoop(out string radError)) { LastError=radError; return false; }
            if (RecoveryRequired || _releasing || _menuStopInProgress) return false;
            try
            {
                startup = PlayableWorldStartup.PrepareEmbedded(worldDirectory, selection);
                LastError = "";
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is InvalidDataException || e is ArgumentException || e is NotSupportedException ||
                e is AggregateException)
            {
                LastError = e.Message;
                return false;
            }
        }

        // Internal preparation only. A candidate cannot publish or stop a running host.
        internal bool TryPrepareCanonicalCandidate(string worldDirectory, PlayableWorldSelection selection,
            out EmbeddedStartCandidates.Ticket ticket)
        {
            ticket = null;
#if !THUNDERSTORE
            if (ModSessionFilter.IsActive) { LastError = "Restore all mods before hosting."; return false; }
#endif
            if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError)) { LastError=betterFishingError; return false; }
            if (!RadRefinementsCompat.TryPrepareCoop(out string radError)) { LastError=radError; return false; }
            if (_disposed || RecoveryRequired || _releasing || _menuStopInProgress ||
                _running || _host != null || _transport != null ||
                !_startCandidates.TryPrepare(worldDirectory, selection, out ticket)) return false;
            // The transport can also be opened without a game process by offline tools.
            if (!ReferenceEquals(Plugin.Instance, null)) _startCandidates.ConfigurePrefabs = CaptureHostPrefabs;
            SteamRelayNote = ""; // It described the previous world.
            return true;
        }

        internal bool TryOpenCanonicalCandidate(EmbeddedStartCandidates.Ticket ticket)
        {
            if (ticket != null && _ownerAttempt != null &&
                ReferenceEquals(_ownerPreparation?.Candidate, ticket)) return false;
            return TryOpenCanonicalCandidateCore(ticket);
        }

        private bool TryOpenCanonicalCandidateCore(EmbeddedStartCandidates.Ticket ticket)
            => !_disposed && !RecoveryRequired && !_releasing && !_menuStopInProgress &&
                !_running && _host == null && _transport == null && _startCandidates.TryOpen(ticket);

        internal bool TryCancelCanonicalCandidate(EmbeddedStartCandidates.Ticket ticket)
        {
            if (_releasing || !_startCandidates.OwnsCandidate(ticket)) return false;
            if (_menuStopInProgress)
            {
                // A reentrant owner cancellation cannot release the writer
                // underneath the exact final sample or checkpoint callback.
                if (_deferredClose == DeferredClose.None) _deferredClose = DeferredClose.Stop;
                return false;
            }
            return ReleaseCanonicalCandidate(ticket);
        }

        // The acquired menu transaction may retire its own candidate while
        // ordinary cancellations must wait for EndMenuStopScope.
        private bool ReleaseCanonicalCandidate(EmbeddedStartCandidates.Ticket ticket)
        {
            if (_releasing || !_startCandidates.OwnsCandidate(ticket)) return false;
            _releasing = true;
            try { return ReleaseCandidateResources(ticket); }
            catch (Exception e)
            {
                RequireRecovery(ticket.WorldDirectory, e.Message);
                throw;
            }
            finally { _releasing = false; }
        }

        private bool ReleaseCandidateResources(EmbeddedStartCandidates.Ticket ticket)
        {
#if EMBEDDED_HOST
            CloseToInternet();
            _internet.WaitForRemoval();
#endif
            bool retired = false;
            // The relay carries the server's farewell, so it retires between the final save and the
            // close of the world's socket.
            void RetireRelay() => RetireSteamRelay(ticket ?? _relayTicket);
            try
            {
                if (ticket == null || ReferenceEquals(_ownerPreparation?.Candidate, ticket))
                    DetachOwnerAttempt(_ownerPreparation);
            }
            finally
            {
                // A retire/observer callback cannot strand the actual
                // transport or disk lease. Under _releasing no new candidate can replace it.
                try
                {
                    retired = ticket == null ? _startCandidates.TryCancelCurrent(RetireRelay)
                        : _startCandidates.TryCancel(ticket, RetireRelay);
                }
                finally { RetireSteamRelay(ticket ?? _relayTicket); } // Without a candidate there was no callback.
            }
            return retired;
        }

        internal bool StartNewOrFromCurrentSaveCore(
            int port,
            bool enableSteam,
            string worldName = null,
            ServerConfig overrideConfig = null,
            string worldDirectory = null,
            bool steamFriendsOnly = true,
            bool forceExportFromSave = false,
            bool allowVanillaSaveImport = true,
            bool resetExistingWorld = false,
            Action beforeStart = null,
            string expectedCheckpoint = null)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(EmbeddedHostController));
            if (RecoveryRequired || _releasing || _menuStopInProgress) return false;
#if !THUNDERSTORE
            if (ModSessionFilter.IsActive) { LastError = "Restore all mods before hosting."; return false; }
#endif
            using var legacyStart = _startCandidates.TryAcquireLegacyStart();
            if (legacyStart == null)
            {
                LastError = "An Embedded start attempt is already in progress.";
                return false;
            }
            if (IsolatedUnityQa.FixtureBuild)
            {
                LastError = "Use the separate loopback fixture server from this private QA client.";
                return false;
            }

            if (port < 0 || port > 65535)
            {
                LastError = "Port must be between 0 and 65535.";
                return false;
            }

            string savePath = null;
            bool hasSave = allowVanillaSaveImport && TryFindCurrentVanillaSave(out savePath);
            byte[] forcedSaveBytes = null;
            SaveContainer forcedSource = null;
            if (forceExportFromSave)
            {
                if (!hasSave)
                {
                    LastError = "No valid current single-player save was found; the host was not started.";
                    return false;
                }

                // Pin the bytes before session teardown. A missing/unreadable source
                // must not quietly start a different world or alter the active scene.
                try { forcedSaveBytes = File.ReadAllBytes(savePath); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    LastError = "The current single-player save could not be read; the host was not started.";
                    return false;
                }
                if (!TryParseForcedExportSnapshot(forcedSaveBytes, out forcedSource))
                {
                    LastError = "The current single-player save is incomplete or unreadable; the host was not started.";
                    return false;
                }
            }

            beforeStart?.Invoke();
            if (_disposed || RecoveryRequired) return false;
            Stop();
            if (RecoveryRequired) return false;
            LastError = "";
            SteamRelayNote = "";
            SourceSavePath = hasSave ? savePath : "";
            IsStandaloneNewWorld = !hasSave && string.Equals((worldName ?? "").Trim(), StandaloneNewWorldName, StringComparison.OrdinalIgnoreCase);
            _steamFriendsOnly = steamFriendsOnly;

            string targetWorldDir = ResolveWorldDirectory(worldDirectory, worldName);
            WorldDirectory = targetWorldDir;

            CheckpointWriter prelocked = null;
            EmbeddedWorldReplacement replacement = null;
            try
            {
                Directory.CreateDirectory(targetWorldDir);

                prelocked = new CheckpointWriter(targetWorldDir);
                prelocked.AcquireWorldLock();

                ClientIdentity ownerIdentity = LoadOrCreateOwnerIdentity();
                _ownerPlayerId = ownerIdentity.PlayerId;

                // Save and re-export both need the existing config to be readable. Do not
                // discard checkpoints for reset/re-export until that prerequisite is checked,
                // even when an override supplies the in-memory settings.
                string configPath = Path.Combine(targetWorldDir, "server.config.json");
                ServerConfig.PreflightSave(configPath);
                bool hasCheckpoint = !resetExistingWorld && WorldServerHost.HasExistingCheckpointArtifacts(targetWorldDir);
                bool shouldReexport = hasSave && (!hasCheckpoint || forceExportFromSave);
                if ((resetExistingWorld || shouldReexport) && CheckpointWriter.HasDurableCommandLayoutIn(targetWorldDir))
                    throw new InvalidDataException("An existing durable command world cannot be reset or replaced in place.");
                // Recheck under world.lock. Neither a newly appeared checkpoint nor a
                // disappeared resume target is permission to start a different world.
                if (forceExportFromSave || expectedCheckpoint != null)
                    VerifySlotChoice(targetWorldDir, expectedCheckpoint);
                bool standaloneFreshSeed = resetExistingWorld || (!hasSave && !hasCheckpoint);
                if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError)) throw new InvalidOperationException(betterFishingError);
                if (!RadRefinementsCompat.TryPrepareCoop(out string radError)) throw new InvalidOperationException(radError);
                ServerConfig cfg = PrepareServerConfig(targetWorldDir, port, worldName, overrideConfig, ownerIdentity, standaloneFreshSeed, resetExistingWorld);
                cfg.ValidateDurableCommandSource(targetWorldDir);
                if ((resetExistingWorld || shouldReexport) && cfg.DurableCommandWorld == true)
                    throw new InvalidDataException("Create durable command worlds as fresh worlds, not by replacing a save.");
                AdminToken = cfg.AdminToken ?? "";

                _transport = new LiteNetLibWorldTransport(updateTimeMs: 15, disconnectTimeoutMs: 45000, mtuOverride: 0)
                {
                    LanHostProvider = () => BuildLanHostInfo(Plugin.Version),
                    Identity = LoadServerIdentity(),
                };
                if (!_transport.Start(cfg.BindAddress, port, Math.Max(1, cfg.MaxClients)))
                {
                    LastError = "Could not bind embedded WorldServer UDP socket on " + cfg.BindAddress + ":" + port + ".";
                    CleanupPartiallyStarted();
                    return false;
                }

                cfg.Port = BoundPort > 0 ? BoundPort : port;
                CaptureHostPrefabs(cfg);

                if (resetExistingWorld || shouldReexport)
                {
                    // Read the previous epoch while holding the live lock. Prepare the
                    // entire replacement in its own directory before switching artifacts.
                    ulong epoch = EmbeddedWorldReplacement.NextEpoch(targetWorldDir, prelocked);
                    replacement = new EmbeddedWorldReplacement(targetWorldDir);
                    replacement.PrepareConfig(cfg);
                    if (shouldReexport)
                    {
                        LiveFleetSlots.Capture();
                        if (forcedSource != null)
                            WorldPackExporter.ExportSaveContainerToWorldDirectoryAtEpoch(forcedSource, forcedSaveBytes,
                                replacement.Candidate, worldName, ownerIdentity.PlayerId, epoch, hostPrefabs: cfg.EmbeddedPrefabs);
                        else
                            WorldPackExporter.ExportSaveToWorldDirectoryAtEpoch(File.ReadAllBytes(savePath),
                                replacement.Candidate, worldName, ownerIdentity.PlayerId, epoch, hostPrefabs: cfg.EmbeddedPrefabs);
                    }
                    else
                    {
                        using (var candidate = new CheckpointWriter(replacement.Candidate))
                        {
                            candidate.AcquireWorldLock();
                            candidate.EnsureTemplate();
                            WorldDatabase next = WorldDatabase.CreateStarterWorld(cfg.WorldId, cfg.StartRegion);
                            next.WorldEpoch = epoch;
                            candidate.WriteCheckpoint(next, Array.Empty<OperationReceiptRecord>());
                        }
                    }
                    replacement.Install(epoch);
                }
                else
                {
                    cfg.Save(configPath);
                }

                CheckpointWriter lockTransfer = prelocked;
                prelocked = null;
                _host = new WorldServerHost(targetWorldDir, _transport, cfg, lockTransfer, deferModSharingScan: true)
                {
                    EmbeddedOwnerPlayerId = _ownerPlayerId,
                };
                string bepinPluginsPath = TryGetBepInPluginPathSafe();
                if (!string.IsNullOrEmpty(bepinPluginsPath))
                {
                    _host.ModSharing?.ConfigureExplicitHostPlugins(
                        bepinPluginsPath,
                        () =>
                        {
                            try { return ModSync.LoadedPlugins(); }
                            catch { return new System.Collections.Generic.List<LoadedPlugin>(); }
                        },
                        () => ModSync.Excluded(),
#if !THUNDERSTORE
                        () => Plugin.Cfg != null && Plugin.Cfg.ShareMods != null && Plugin.Cfg.ShareMods.Value,
#endif
                        () => ModSync.ReadSettings("Host"));
                }
                if (_ownerPlayerId != Guid.Empty)
                    _host.Identity?.GrantAdmin(_ownerPlayerId.ToString("N"));

                _realtimeCadence = new FixedTickCadence(Stopwatch.Frequency, cfg.TicksPerSecond,
                    Stopwatch.GetTimestamp(), immediate: false);
                TickCadence.Reset();
                _running = true;
                replacement?.Complete(_host.Database.WorldEpoch);
                Plugin.Logger?.LogInfo("[EmbeddedHost] Started in '" + targetWorldDir + "' on port " + BoundPort +
                                       ".");
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.Logger?.LogError("[EmbeddedHost] Failed to start: " + e);
                CleanupPartiallyStarted();
                if (replacement != null)
                {
                    try { replacement.RollBack(prelocked); }
                    catch (Exception rollbackError)
                    {
                        LastError += " Prior world retained in " + replacement.RecoveryDirectory + ".";
                        Plugin.Logger?.LogError("[EmbeddedHost] Restore incomplete: " + rollbackError);
                    }
                }
                return false;
            }
            finally
            {
                if (prelocked != null)
                {
                    try { prelocked.Dispose(); } catch { }
                }
            }
        }

        public void Tick(long clockMs)
        {
            if (!IsRunning)
                return;

            _host.Tick(clockMs);
        }

        internal readonly EmbeddedTickCadenceTracker TickCadence = new EmbeddedTickCadenceTracker();

        internal EmbeddedTickCadenceSnapshot ReadTickCadenceSnapshot() => TickCadence.ReadSnapshot();

        public void TickRealtime()
        {
#if EMBEDDED_HOST
            PollPrivateRelayDeparture();
#endif
            if (!IsRunning)
                return;

            var host = _host;
            long nowClockMs = host.ClockMs;
            long startTs = Stopwatch.GetTimestamp();
            int steps = _realtimeCadence.TakeEmbeddedTicks(startTs, out int droppedSteps);
            int executed = 0;
            try
            {
                if (steps == 0) _host.PollNetwork();
                else
                    for (int i = 0; i < steps && ReferenceEquals(host, _host) && !host.RequiresStorageRecovery; i++)
                    {
                        Tick(nowClockMs);
                        executed++;
                    }
            }
            catch (WalRecoveryRequiredException) { } // Stop reports and preserves the recovery point.
            finally
            {
                long endTs = Stopwatch.GetTimestamp();
                int totalDropped = (int)Math.Min(int.MaxValue, (long)droppedSteps + Math.Max(0, steps - executed));
                double frameMs = UnityEngine.Time.unscaledDeltaTime * 1000.0;
                TickCadence.RecordRealtimeCall(startTs, endTs, executed, totalDropped,
                    frameMs, GameState.currentlyLoading);
                StopFailedHost(host);
            }
        }

        internal bool ConnectLocalOwner(DedicatedClientSession localClient, string playerName,
            string avatar, int coopSlot, bool preserveOwnScene)
        {
            WorldServerHost host = _host;
            int port = BoundPort;
            if (!IsRunning || localClient == null || port <= 0 ||
                !host.HasEmbeddedOwner(_ownerPlayerId))
            {
                LastError = "The local embedded host is not ready.";
                return false;
            }

            localClient.SkipDiskStageForLocalHost = preserveOwnScene;
            localClient.IsLocalEmbeddedOwner = true;
            // Keep the host credential on this one in-process path. Do not copy it
            // to join targets, preferences, retry state or Steam/LAN advertisements.
            return localClient.Connect(IPAddress.Loopback.ToString(), port, playerName, avatar, coopSlot,
                host.Config.Passcode ?? "");
        }

        public void FlushNetworkAndWriteCheckpoint(DedicatedClientSession localClient = null)
        {
            if (!IsRunning || _host == null) return;
            FlushNetworkForCheckpoint(localClient);
            _host.WriteEmbeddedCheckpoint();
        }

        private void FlushNetworkForCheckpoint(DedicatedClientSession localClient)
        {
            var host = _host;
            var owner = _ownerPlayerId;
            long ticket = localClient?.JoinTicket ?? 0L;
            ulong session = localClient?.SessionId ?? 0UL;
            void EnsureCurrent()
            {
                if (!IsRunning || !ReferenceEquals(host, _host) || _ownerPlayerId != owner ||
                    _deferredClose != DeferredClose.None || !host.HasEmbeddedOwner(owner) ||
                    (localClient != null && (session == 0 || localClient.SessionId != session ||
                        localClient.JoinTicket != ticket || localClient.PlayerId != owner ||
                        !localClient.HasPublishedWorldSession || !localClient.IsConnected ||
                        localClient.WorldId != host.Database.WorldId || localClient.WorldEpoch != host.Database.WorldEpoch)) ||
                    (localClient == null && host.Sessions.TryGetByPlayerId(owner, out _)))
                    throw new InvalidOperationException("The hosted session changed during checkpoint preparation.");
                host.Wal.EnsureCheckpointable();
            }

            // Pump already delivered commands before sampling. A later heartbeat
            // or an empty transport queue is not an acknowledgement of this sample.
            EnsureCurrent();
            localClient?.PollNetworkOnce();
            EnsureCurrent();
            Tick(host.ClockMs);
            EnsureCurrent();
            if (localClient == null) return;
            localClient.PollNetworkOnce();
            EnsureCurrent();

            if(CoopBehaviour.Instance?.PrepareAdminFreeBodySave()==false)
                throw new InvalidOperationException("Move clear of solid geometry before saving.");
            if (!localClient.TryCaptureEmbeddedOwnerCheckpoint(out var vessels, out var character, out var retainedWalls,out var flightPose))
                throw new InvalidOperationException("The owner's final state is not ready. Wait for synchronization and try again.");
            EnsureCurrent();
            if (!host.ApplyDirectEmbeddedClientFlush(owner, vessels, character, session, retainedWalls,flightPose))
                throw new InvalidOperationException("The final hosted state was not confirmed.");
            EnsureCurrent();
        }

        public string SyncWorldToSave(string targetSavePath = null, DedicatedClientSession localClient = null)
            => SyncWorldToSaveCore(targetSavePath, localClient, shuttingDown: false);

        private string SyncWorldToSaveCore(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            if (!IsRunning || _host?.Database == null)
                throw new InvalidOperationException("Embedded host is not running.");

            if (shuttingDown) FlushNetworkForCheckpoint(localClient);
            else FlushNetworkAndWriteCheckpoint(localClient);

            return ExportWorldToSave(targetSavePath, localClient, shuttingDown);
        }

        private string ExportWorldToSave(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            using (var staged = StageWorldToSave(targetSavePath, localClient, shuttingDown))
            {
                staged.Publish();
                Plugin.Logger?.LogInfo("[EmbeddedHost] Synced embedded world state to save: " + staged.TargetPath +
                    " (cloned=" + LastSyncClonedVesselCount + ", stored=" + LastSyncStoredVesselCount + " remain in hosted world)");
                return staged.TargetPath;
            }
        }

        private AtomicSaveFile.PreparedSlot StageWorldToSave(string targetSavePath, DedicatedClientSession localClient, bool shuttingDown)
        {
            string resolvedTarget = !string.IsNullOrWhiteSpace(targetSavePath)
                ? targetSavePath
                : (!string.IsNullOrWhiteSpace(SourceSavePath) ? SourceSavePath : null);

            LiveSceneExportOverlay liveOverlay = localClient != null
                ? LiveSceneSaveMerger.TryCaptureFromLiveScene()
                : null;
            WorldDatabase dbSnapshot = _host.CaptureVanillaExportSnapshot(shuttingDown);
            LiveSceneSaveMerger.CountNonVanillaVessels(dbSnapshot, out int clonedVessels, out int storedVessels);
            LastSyncClonedVesselCount = clonedVessels;
            LastSyncStoredVesselCount = storedVessels;

            return WorldPackExporter.StageDatabaseToSave(
                dbSnapshot,
                resolvedTarget,
                _host.Checkpoints?.TemplateBytes,
                _ownerPlayerId,
                preserveBackup: false, // Apply the exporter's slot policy at the resolved path.
                liveOverlay: liveOverlay);
        }

        public void SetAcceptingClients(bool accepting)
        {
            if (!IsRunning || _menuStopInProgress || _host.IsDraining) return;
            _host.SetSessionLocked(!accepting);
        }

        public void SetSteamFriendsOnly(bool friendsOnly)
        {
            _steamFriendsOnly = friendsOnly;
        }

        public LanHost BuildLanHostInfo(string modVersion = "")
        {
            // Withdraw the listing while a stop owns admission; a reversible
            // pre-publication failure leaves the original operator lock untouched.
            if (!IsRunning || _menuStopInProgress || _host.PreparingStop || _host.IsDraining)
                return null;

            ServerConfig cfg = _host.Config;
            int maxPlayers = cfg != null ? Math.Max(1, cfg.EmbeddedCapacity) : 16;
            int players = PlayingCount;
            int connected = _host.ConnectedPeerCount;
            return new LanHost
            {
                SessionId = LanBeacon.StableSessionId(cfg?.WorldId),
                ProtocolVersion = Protocol.Version,
                ModVersion = modVersion ?? "",
                HostName = !string.IsNullOrEmpty(cfg?.WorldName) ? cfg.WorldName : "Sailwind Co-op",
                Players = players,
                MaxPlayers = maxPlayers,
                Accepting = AcceptingClients && connected < maxPlayers,
                Address = cfg != null ? (cfg.BindAddress ?? "") : "",
                Port = BoundPort,
                IsDedicated = true,
            };
        }

        internal bool TrySaveAndStopForMainMenu(DedicatedClientSession localClient, bool syncVanilla,
            bool useLiveVanillaScene, out string error)
        {
            if (!IsRunning)
            {
                error = "The embedded server is not running.";
                return false;
            }

            var host = _host;
            var transport = _transport;
            bool OwnsHost() => IsRunning && ReferenceEquals(host, _host) && ReferenceEquals(transport, _transport);
            var target = new EmbeddedMenuStopTarget(host, OwnsHost);

            bool WriteStop(out string failure)
            {
                FlushNetworkForCheckpoint(localClient);
                if (!MenuStopStillOwned || !OwnsHost())
                {
                    failure = "The embedded server stopped while preparing the checkpoint.";
                    return false;
                }

                Func<AtomicSaveFile.PreparedSlot> stageVanilla = null;
                if (syncVanilla && HasSourceSave && !IsStandaloneNewWorld)
                {
                    stageVanilla = () => StageWorldToSave(null, useLiveVanillaScene ? localClient : null,
                        shuttingDown: false);
                }
                return host.TrySaveAndDrainEmbeddedForMenu(stageVanilla, out failure);
            }

            bool ReleaseHost()
            {
                if (!OwnsHost()) return false;
                StopNow();
                return !OwnsHost();
            }

            return TryRunMenuStop(target, WorldDirectory, WriteStop, ReleaseHost, out error);
        }

        private void StopFailedHost(WorldServerHost host)
        {
            if (host != null && ReferenceEquals(host, _host) && host.HasTerminalDrainFailure) Stop();
        }

        public void Stop()
        {
            if (_menuStopInProgress)
            {
                if (_deferredClose == DeferredClose.None) _deferredClose = DeferredClose.Stop;
                return;
            }
            StopNow();
        }

        private void StopNow()
        {
            if (_releasing) return;
            _releasing = true;
            try
            {
                if (_startCandidates.HasCandidate)
                {
                    try { ReleaseCandidateResources(null); }
                    catch (Exception e) { RequireRecovery(_startCandidates.LastReleaseDirectory, e.Message); }
                    return;
                }
                DetachOwnerAttempt(_ownerPreparation);
                var host = _host;
                var transport = _transport;
                bool wasActive = _running || host != null || transport != null;
                _running = false;
                _realtimeCadence = default;
                _host = null;
                _transport = null;
                try
                {
                    if (host != null && !host.TryFinalizeShutdown(out string saveError))
                    {
                        RequireRecovery(WorldDirectory, saveError);
                        CoopBehaviour.Notice(RecoveryMessage);
                    }
                }
                catch (Exception e) { RequireRecovery(WorldDirectory, e.Message); }
                finally
                {
                    // After successful construction WorldServerHost owns the transport.
                    // An unattached transport (partial start) is still ours to close.
                    try
                    {
                        if (host != null) host.Dispose();
                        else transport?.Dispose();
                    }
                    catch (Exception e) { RequireRecovery(WorldDirectory, e.Message); }
                }
                if (wasActive && !RecoveryRequired) Plugin.Logger?.LogInfo("[EmbeddedHost] Stopped.");
            }
            finally { _releasing = false; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            if (_menuStopInProgress)
            {
                _deferredClose = DeferredClose.Dispose;
                return;
            }
            _disposed = true;
            try { Stop(); }
            finally
            {
                try { _startCandidates.Dispose(); }
                catch (Exception e) { RequireRecovery(_startCandidates.LastReleaseDirectory, e.Message); }
#if EMBEDDED_HOST
                // No later frame will do it.
                if (_departingRelayListener != null) RelaySockets.WaitForLastData();
                CloseDepartingRelayListener();
#endif
            }
        }

        private void CleanupPartiallyStarted()
        {
            var host = _host;
            var transport = _transport;
            _running = false;
            _realtimeCadence = default;
            _host = null;
            _transport = null;
            try
            {
                if (host != null) host.Dispose();
                else transport?.Dispose();
            }
            catch (Exception e) { RequireRecovery(WorldDirectory, e.Message); }
        }

        private static ServerConfig PrepareServerConfig(
            string worldDir,
            int port,
            string worldName,
            ServerConfig overrideConfig,
            ClientIdentity ownerIdentity,
            bool standaloneFreshSeed,
            bool resetExistingWorld)
        {
            string cfgPath = Path.Combine(worldDir, "server.config.json");
            ServerConfig cfg;
            if (overrideConfig != null)
            {
                cfg = overrideConfig;
            }
            else if (resetExistingWorld)
            {
                cfg = new ServerConfig
                {
                    WorldDirectory = ".",
                    WorldId = Guid.NewGuid().ToString("N"),
                    CrewMode = ServerConfig.CrewModeSoloTeams,
                    SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
                    SharedCrewWalletDefault = false,
                    UseRealStarterWorld = true,
                    ConfigFilePath = cfgPath,
                };
            }
            else if (File.Exists(cfgPath) || File.Exists(cfgPath + ".bak"))
            {
                cfg = ServerConfig.LoadOrCreateGuarded(cfgPath, out _, defaultWorldDirectory: ".",
                    beforeWrite: candidate => candidate.ValidateCargoTradeModes());
            }
            else
            {
                cfg = new ServerConfig
                {
                    WorldDirectory = ".",
                    UseRealStarterWorld = true,
                    ConfigFilePath = cfgPath,
                };
            }

            // The caller can install a replacement checkpoint before it creates
            // WorldServerHost, so reject mixed cargo modes here as well.
            cfg.ServerModVersion = Plugin.Version;
            if (cfg.UnknownModPolicyProblem.Length > 0) Plugin.Logger?.LogWarning("[Mods] " + cfg.UnknownModPolicyProblem);
            cfg.ValidateCargoTradeModes();

            if (resetExistingWorld)
            {
                cfg.ImportSave = "";
                cfg.ImportSavePath = "";
                cfg.UseRealStarterWorld = true;
                cfg.WorldId = Guid.NewGuid().ToString("N");
            }
            else if (standaloneFreshSeed)
            {
                cfg.UseRealStarterWorld = true;
            }
            if (!string.IsNullOrWhiteSpace(worldName))
                cfg.WorldName = worldName.Trim();
            if (string.IsNullOrWhiteSpace(cfg.WorldId))
                cfg.WorldId = Guid.NewGuid().ToString("N");
            if (overrideConfig == null || string.IsNullOrWhiteSpace(overrideConfig.BindAddress))
                cfg.BindAddress = "0.0.0.0";

            cfg.Port = port;
            cfg.AllowSteamFriendJoin = false;

            if (string.IsNullOrWhiteSpace(cfg.AdminToken))
                cfg.AdminToken = Guid.NewGuid().ToString("N");

            if (cfg.AdminIds == null)
                cfg.AdminIds = new System.Collections.Generic.List<string>();

            if (ownerIdentity != null && ownerIdentity.PlayerId != Guid.Empty)
            {
                string adminId = ownerIdentity.PlayerId.ToString("N");
                bool exists = false;
                for (int i = 0; i < cfg.AdminIds.Count; i++)
                {
                    if (string.Equals(cfg.AdminIds[i], adminId, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists)
                    cfg.AdminIds.Add(adminId);
            }

            if (overrideConfig == null)
            {
                var registrations = ModApi.ModApiRuntime.BuildHandshakeRecords();
                bool worldContent = File.Exists(Path.Combine(worldDir, WorldContentCatalog.FileName));
                // Preserve the imported (or explicitly configured) requirement verbatim, not a local version substitution.
                var retainedNative = !resetExistingWorld && !standaloneFreshSeed ?
                    cfg.RequiredModGuids?.FindAll(ServerModCompatCoordinator.IsImportedNativeRequirement) : null;
                // Old config files did not distinguish an operator entry from automatically
                // generated requirements. Keep recognizable existing content requirements
                // rather than silently dropping an operator's policy on a no-catalog world.
                var retainedContent = !resetExistingWorld && !worldContent ?
                    cfg.RequiredModGuids?.FindAll(spec => IsConfiguredContentRequirement(spec, registrations)) : null;
                cfg.RequiredModGuids = BuildHostRequiredMods(
                    DedicatedModCapabilities.CollectLocalCapabilities(null), registrations, worldContent);
                void Retain(string spec)
                {
                    if (!cfg.RequiredModGuids.Exists(s => string.Equals(s, spec, StringComparison.OrdinalIgnoreCase)))
                        cfg.RequiredModGuids.Add(spec);
                }
                if (retainedNative != null)
                    foreach (var spec in retainedNative) Retain(spec);
                if (retainedContent != null)
                    foreach (var spec in retainedContent)
                    {
                        Retain(spec);
                        Plugin.Logger?.LogWarning("[Mods] This world has no World Content catalog but its existing configuration requires " +
                            spec + ". The requirement was retained. Restore the catalog or explicitly remove that requirement from server.config.json.");
                    }
            }

            return cfg;
        }

        private static void CaptureHostPrefabs(ServerConfig cfg)
        {
            cfg.EmbeddedPrefabs = ClientPrefabScanner.Scan();
            PrefabInventoryWire.Write(new LiteNetLib.Utils.NetDataWriter(), cfg.EmbeddedPrefabs);
            cfg.EmbeddedPlugins = DedicatedModCapabilities.CollectLocalCapabilities(null);
            cfg.RequireEmbeddedItemMods();
        }

        private static bool IsConfiguredContentRequirement(string spec, ModRegistrationRecord[] registrations)
        {
            if (string.IsNullOrWhiteSpace(spec)) return false;
            ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out _);
            // Herald's published companion is recognizable even if that DLL isn't installed.
            // Other unavailable packages have no persisted classification in legacy configs.
            return string.Equals(guid, "com.pander33.sailwind.heraldchat.content", StringComparison.OrdinalIgnoreCase) ||
                Array.Exists(registrations, row => row != null && (row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0 &&
                    string.Equals(row.ModGuid, guid, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The host's installed mods decide what an Embedded world requires.</summary>
        internal static System.Collections.Generic.List<string> BuildHostRequiredMods(
            ModCapabilityEntry[] caps, ModRegistrationRecord[] registrations, bool worldContent)
        {
            var required = new System.Collections.Generic.List<string>();
            var listed = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Require(string guid, string version)
            {
                guid = guid?.Trim();
                if (string.IsNullOrEmpty(guid) || ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid) || !listed.Add(guid))
                    return;
                required.Add(string.IsNullOrWhiteSpace(version) ? guid : guid + "@" + version.Trim());
            }

            registrations = NativeContentAdmission.SelectRegistrationsForWorldContent(registrations, worldContent);
            foreach (ModCapabilityEntry cap in caps ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && (ModSync.IsEmbeddedHostRequiredSimulationGuid(cap.Guid) || Array.Exists(registrations,
                    r => r != null && r.Requirement != ModRequirementPolicy.ClientOptional &&
                        string.Equals(r.ModGuid, cap.Guid?.Trim(), StringComparison.OrdinalIgnoreCase))))
                    Require(cap.Guid, cap.Version);
            // A mod may register under a GUID other than its plugin's; then only its own version is known.
            foreach (ModRegistrationRecord row in registrations)
                if (row != null && row.Requirement != ModRequirementPolicy.ClientOptional) Require(row.ModGuid, row.ModVersion);
            return required;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string TryGetBepInPluginPathSafe()
        {
            try { return Paths.PluginPath ?? ""; }
            catch { return ""; }
        }

        private static ClientIdentity LoadOrCreateOwnerIdentity() =>
            IdentityCrypto.LoadOrCreateKeyFile(ResolveKeyPath("coop_identity.key"));

        private static ServerIdentity LoadServerIdentity()
        {
            var identity = ServerIdentity.LoadOrCreate(ResolveKeyPath(ServerIdentity.FileName));
            Plugin.Logger?.LogInfo("[Host] Server key: " + IdentityCrypto.ToHex(identity.PublicKey));
            return identity;
        }

        private static string ResolveKeyPath(string baseName)
        {
            string fileName = LocalInstanceSlot.FormatSlotFileName(baseName, LocalInstanceSlot.CurrentSlot);
            string keyPath = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(CoopPaths.ProfileRoot))
                    keyPath = Path.Combine(CoopPaths.ProfileRoot, "SailwindCoop", fileName);
            }
            catch
            {
                keyPath = null;
            }

            if (string.IsNullOrWhiteSpace(keyPath))
                keyPath = Path.Combine(Path.GetTempPath(), "SailwindCoop", fileName);

            return keyPath;
        }

        private static string ResolveWorldDirectory(string explicitWorldDir, string worldName)
        {
            if (!string.IsNullOrWhiteSpace(explicitWorldDir))
                return Path.GetFullPath(explicitWorldDir.Trim());

            string root = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(CoopPaths.ProfileRoot))
                    root = Path.Combine(CoopPaths.ProfileRoot, "SailwindCoop", "embedded-worlds");
            }
            catch
            {
                root = null;
            }

            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Path.GetTempPath(), "SailwindCoop", "embedded-worlds");

            string folder = SanitizeFolderName(worldName);
            return Path.Combine(root, folder);
        }

        private static string SanitizeFolderName(string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
                return "default";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(worldName.Length);
            string trimmed = worldName.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (ch == invalid[j])
                    {
                        bad = true;
                        break;
                    }
                }
                sb.Append(bad ? '_' : ch);
            }

            string result = sb.ToString().Trim('.', ' ');
            return result.Length == 0 ? "default" : result;
        }

        internal static string PreviewSlotCheckpoint(string worldName)
            => ReadSlotCheckpoint(ResolveWorldDirectory(null, worldName));

        internal static string ReadSlotCheckpoint(string worldDir)
        {
            CheckpointWriter.RequireNoPendingReplacement(worldDir);
            if (!WorldServerHost.HasExistingCheckpointArtifacts(worldDir)) return null;
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(worldDir, out _, out _, out var manifest))
                throw new InvalidDataException("The hosted checkpoint could not be verified. Restore its backup before hosting.");
            CheckpointWriter.ReadCheckpointTemplate(worldDir, manifest, out string hash);
            return CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(manifest.ToJson() + hash));
        }

        internal static void VerifySlotChoice(string worldDir, string expectedCheckpoint)
        {
            if (!string.Equals(ReadSlotCheckpoint(worldDir), expectedCheckpoint, StringComparison.Ordinal))
                throw new InvalidDataException("The hosted checkpoint changed. Choose the world again.");
        }

        private static bool HasValidWorldCheckpoint(string worldDir)
        {
            return File.Exists(CheckpointWriter.TemplatePath(worldDir)) &&
                   (File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                    File.Exists(Path.Combine(worldDir, "previous.manifest")));
        }

        internal static bool TryParseForcedExportSnapshot(byte[] bytes, out SaveContainer source)
        {
            try
            {
                source = WorldPackExporter.ReadTrustedLocalSave(bytes);
                return true;
            }
            catch (Exception)
            {
                source = null;
                return false;
            }
        }

        private static bool TryFindCurrentVanillaSave(out string savePath)
        {
            savePath = null;
            try
            {
                return TryFindCurrentVanillaSaveCore(out savePath);
            }
            catch
            {
                savePath = null;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryFindCurrentVanillaSaveCore(out string savePath)
        {
            savePath = null;
            if (string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath))
                return false;

            int slot = SaveSlots.currentSlot;
            if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot)
                return false;

            string candidate = SaveSlots.GetSlotSavePath(slot);
            if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
                return false;
            if (!AtomicSaveFile.LooksLikeValidSaveFile(candidate))
                return false;

            savePath = candidate;
            return true;
        }
    }
}
