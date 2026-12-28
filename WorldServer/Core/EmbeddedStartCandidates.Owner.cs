using System;
using System.Diagnostics;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    // One detached cut of the hosted world for the owner's own save.
    internal sealed class OwnerExportSource
    {
        internal readonly WorldDatabase World;
        internal readonly Guid Owner;
        internal readonly byte[] TemplateBytes;
        internal WorldContentCatalog Catalog { get; set; }

        internal OwnerExportSource(WorldDatabase world, Guid owner, byte[] templateBytes)
        {
            World = world;
            Owner = owner;
            TemplateBytes = templateBytes;
        }
    }

    internal sealed partial class EmbeddedStartCandidates
    {
        private FixedTickCadence _ownerCadence;
        private bool _pollingOwner;

        internal bool CanUseSelectedOwnerAccess(Ticket ticket, string identityPath, Guid player, string publicKey)
        {
            if (!CanOpenCandidate(ticket) || ticket.Selection.OwnedWorld?.MatchesSelectedIdentity(
                    identityPath, player, publicKey) != true) return false;
            var config = _prepared.Config;
            if (PlayableWorldStartup.RequiresStandaloneForServerPlugins(config) || config.RequireVerifiedSteamIdentity)
                return false;
            // Do not seed, persist or bypass the configured list. This only
            // rejects an impossible local start; signed Hello is authoritative.
            return AllowsSelectedOwner(new IdentityStore(config), player, publicKey);
        }

        internal bool HasLiveSelectedOwnerAccess(Ticket ticket, Guid player, string publicKey) =>
            OwnsCandidate(ticket) && _host?.CanPumpEmbeddedWorld == true &&
            AllowsSelectedOwner(_host.Identity, player, publicKey);

        internal bool UsesHostCrewWallet(Ticket ticket, Guid crew, Guid player) =>
            OwnsCandidate(ticket) && _host?.CanPumpEmbeddedWorld == true &&
            HostCrewRecord.ForCrew(_host.Database, crew)?.OwnerPlayerId == player;

        private static bool AllowsSelectedOwner(IdentityStore identity, Guid player, string publicKey) =>
            identity != null && player != Guid.Empty && publicKey?.Length == 64 &&
            !identity.IsBanned(player, publicKey) &&
            (identity.IsWhitelisted(player, publicKey) || identity.IsAdmin(player, publicKey));

        internal bool TryPrepareOwnerCatalog(Ticket ticket, Action<ServerModSharing> configure)
        {
            var host = _host;
            var transport = _transport;
            bool IsUnbound() => OwnsCandidate(ticket) && ReferenceEquals(_host, host) &&
                ReferenceEquals(_transport, transport) && host?.CanPumpEmbeddedWorld == true &&
                !host.PreparingStop && transport?.IsIdleUnboundCandidate == true;
            if (configure == null || !IsUnbound() || host.ModSharing == null) return false;
            configure(host.ModSharing);
            if (!IsUnbound()) return false;
            var catalog = host.ModSharing.GetSnapshot(0L);
            // Stock no-mod catalog is valid. The Empty singleton indicates
            // the explicit provider failed; it cannot substitute for success.
            return catalog?.Entries != null && !ReferenceEquals(catalog, ServerModCatalogSnapshot.Empty) && IsUnbound();
        }

        internal bool TryDescribeOwnerLoopback(Ticket ticket, out int port)
        {
            port = 0;
            if (!OwnsCandidate(ticket) || _host?.CanPumpEmbeddedWorld != true ||
                _transport?.IsBoundEmbeddedOwnerLoopback != true) return false;
            port = _transport.BoundPort;
            return true;
        }

        // Unlike TryDescribeOwnerLoopback, this stays true while the world drains and until its socket
        // closes. It is about carrying data away, never a reason to admit or poll anyone.
        internal bool TryObserveBoundSocket(Ticket ticket, int port, out Func<bool> stillOpen)
        {
            stillOpen = null;
            var transport = _transport;
            if (!TryDescribeOwnerLoopback(ticket, out int bound) || bound != port) return false;
            stillOpen = () => transport.IsBoundEmbeddedOwnerLoopback && transport.BoundPort == port;
            return true;
        }

        // Bind only after the shell checked the selected slot, access and catalog.
        // A loopback listener is not evidence that the peer is the owner.
        internal bool TryBindOwnerLoopback(Ticket ticket, Guid player, string publicKey, out int port)
        {
            port = 0;
            if (_disposed || !Owns(ticket) || _host?.CanPumpEmbeddedWorld != true ||
                _transport?.IsIdleUnboundCandidate != true || _host.PreparingStop) return false;
            var origin = EmbeddedWorldOrigin.RequireExisting(_host.Database, player, publicKey);
            if (!_transport.TryBindEmbeddedOwnerLoopback(origin)) return false;
            _ownerCadence = new FixedTickCadence(Stopwatch.Frequency, _host.Config.TicksPerSecond,
                Stopwatch.GetTimestamp(), immediate: false);
            port = _transport.BoundPort;
            return true;
        }

        internal bool MatchesOwnerRoute(Ticket ticket, int port, int clientPort, Guid player,
            string world, uint netId, ScopedJoinKey scope)
        {
            if (!scope.IsValid || !TryDescribeOwnerLoopback(ticket, out int bound) || bound != port ||
                !_transport.MatchesEmbeddedLoopbackPeer(scope.Session, clientPort)) return false;
            var origin = _transport.RequiredLoopbackOwner;
            return origin.Matches(world, scope.WorldEpoch, player, origin.OwnerPublicKey) &&
                _host.MatchesEmbeddedOwnerSession(player, origin.OwnerPublicKey, world, netId, scope);
        }

        internal bool TrySaveOwner(Ticket ticket, ScopedJoinKey scope, BubbleCheckpointMsg vessels,
            PlayerCharacterStateMsg character, EmbeddedWallDeckRetention[] retainedWalls, out string error,
            out EmbeddedOwnerSaveRefusal refusal, Func<AtomicSaveFile.PreparedSlot> stageVanilla = null,
            Action<WorldDatabase> recordStop = null,EmbeddedFreeFlightPose flightPose=null)
        {
            refusal = EmbeddedOwnerSaveRefusal.Candidate;
            error = "The Embedded server is not ready to save.";
            if (!OwnsCandidate(ticket) || _transport?.IsBoundEmbeddedOwnerLoopback != true ||
                !_host.PreparingStop || !_host.CanPumpEmbeddedWorld || !scope.IsValid) return false;
            return _host.TrySaveEmbeddedOwner(_transport.RequiredLoopbackOwner, scope, vessels, character, retainedWalls,
                out error, out refusal, stageVanilla, recordStop,flightPose);
        }

        // Only during the prepared stop of this exact world, for its recorded owner.
        internal bool TryCaptureOwnerExport(Ticket ticket, out OwnerExportSource source)
        {
            source = null;
            if (!OwnsCandidate(ticket) || _transport?.IsBoundEmbeddedOwnerLoopback != true ||
                !_host.PreparingStop || !_host.CanPumpEmbeddedWorld) return false;
            source = _host.CaptureOwnerExport(_transport.RequiredLoopbackOwner.OwnerPlayerId);
            return true;
        }

        // Menu preview only: a detached read of the running world, never a prepared stop or checkpoint.
        internal bool TryCaptureOwnerPreview(Ticket ticket, out OwnerExportSource source)
        {
            source = null;
            if (!OwnsCandidate(ticket) || _host?.CanPumpEmbeddedWorld != true || _host.PreparingStop ||
                _transport?.IsBoundEmbeddedOwnerLoopback != true) return false;
            source = new OwnerExportSource(_host.CaptureVanillaExportSnapshot(shuttingDown: false),
                _transport.RequiredLoopbackOwner.OwnerPlayerId, templateBytes: null);
            return true;
        }

        internal bool TryPollOwner(Ticket ticket, Func<bool> ownsAttempt)
            => TryPollOwner(ticket, ownsAttempt, null);

        internal bool TryPollOwner(Ticket ticket, Func<bool> ownsAttempt, Action<long, long, int, int> onPollSample)
        {
            if (_pollingOwner || ownsAttempt == null) return false;
            var host = _host;
            var transport = _transport;
            bool Current() => !_disposed && Owns(ticket) && ReferenceEquals(host, _host) &&
                ReferenceEquals(transport, _transport) && host?.CanPumpEmbeddedWorld == true &&
                transport?.IsBoundEmbeddedOwnerLoopback == true;
            // Both the attempt clock and application callbacks can close the world.
            // In particular, never spend a replacement's cadence or poll it recursively.
            bool Active() => Current() && ownsAttempt() && Current();
            _pollingOwner = true;
            long startTs = Stopwatch.GetTimestamp();
            int steps = 0;
            int executed = 0;
            int droppedSteps = 0;
            bool tookCadence = false;
            try
            {
                if (!Active()) return false;
                steps = _ownerCadence.TakeEmbeddedTicks(startTs, out droppedSteps);
                tookCadence = true;
                if (steps == 0) host.PollNetwork();
                for (int i = 0; i < steps; i++)
                {
                    if (i != 0 && !Active()) return false;
                    host.Tick(host.ClockMs);
                    executed++;
                }
                return Active();
            }
            finally
            {
                _pollingOwner = false;
                if (tookCadence && onPollSample != null)
                {
                    int totalDropped = (int)Math.Min(int.MaxValue, (long)droppedSteps + Math.Max(0, steps - executed));
                    onPollSample(startTs, Stopwatch.GetTimestamp(), executed, totalDropped);
                }
            }
        }
    }

    public sealed partial class WorldServerHost
    {
        internal bool CanPumpEmbeddedWorld =>
            !_disposed && !IsDraining && _finalDrainPhase == FinalDrainPhase.NotStarted;

        // Only a published, authenticated session can submit the last owner snapshot.
        // The shell separately checks that the current client owns its transport route.
        internal bool MatchesEmbeddedOwnerSession(Guid player, string publicKey, string world,
            uint netId, ScopedJoinKey scope) =>
            CanPumpEmbeddedWorld && scope.IsValid && player != Guid.Empty && publicKey?.Length == 64 &&
            Database.WorldId == world && Database.WorldEpoch == scope.WorldEpoch &&
            _onlineSessionByPlayerId.TryGetValue(player, out uint bound) && bound == scope.Session &&
            _sessionsById.TryGetValue(bound, out var session) && session.SessionId == bound &&
            session.Stage == PeerJoinStage.Playing && session.Routing.IsPlaying && session.ScopedGrantSent &&
            session.SubscriptionId == scope.Subscription && session.ScopedJoin.Equals(scope) &&
            session.NetId == netId && session.PlayerId == player && session.IdentityPubKeyHex == publicKey;

        internal OwnerExportSource CaptureOwnerExport(Guid owner) =>
            new OwnerExportSource(CaptureVanillaExportSnapshot(shuttingDown: false), owner, Checkpoints?.TemplateBytes)
            { Catalog = _worldContent };

        internal bool TrySaveEmbeddedOwner(EmbeddedWorldOrigin origin, ScopedJoinKey scope,
            BubbleCheckpointMsg vessels, PlayerCharacterStateMsg character, EmbeddedWallDeckRetention[] retainedWalls,
            out string error, out EmbeddedOwnerSaveRefusal refusal, Func<AtomicSaveFile.PreparedSlot> stageVanilla = null,
            Action<WorldDatabase> recordStop = null,EmbeddedFreeFlightPose flightPose=null)
        {
            refusal = EmbeddedOwnerSaveRefusal.Origin;
            error = "The final owner state could not be applied. Wait for synchronization and try again.";
            if (!PreparingStop || character == null || origin == null ||
                !ReferenceEquals((_transport as LiteNetLibWorldTransport)?.RequiredLoopbackOwner, origin)) return false;
            refusal = EmbeddedOwnerSaveRefusal.OwnerSession;
            if (!_sessionsById.TryGetValue(scope.Session, out var owner) ||
                !MatchesEmbeddedOwnerSession(origin.OwnerPlayerId, origin.OwnerPublicKey,
                    origin.WorldId.ToString("N"), owner.NetId, scope)) return false;
            EmbeddedWorldOrigin.RequireExisting(Database, origin.OwnerPlayerId, origin.OwnerPublicKey);
            Wal.EnsureCheckpointable();
            if (!TryApplyEmbeddedClientFlush(origin.OwnerPlayerId, vessels, character, scope.Session, retainedWalls,
                out refusal, origin, scope,flightPose)) return false;
            long generation = Checkpoints.CurrentGeneration;
            if (!TrySaveRecordAndDrain(hasOwner: true, stageVanilla, recordStop, out error)) return false;
            if (Checkpoints.CurrentGeneration <= generation)
            {
                error = "The hosted stop checkpoint was not confirmed.";
                return false;
            }
            return true;
        }
    }
}
