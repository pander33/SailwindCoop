using System;
using System.Diagnostics;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        private FixedTickCadence _ownerCadence;
        private bool _pollingOwner;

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
            if (!OwnsCandidate(ticket) || _transport?.IsBoundEmbeddedOwnerLoopback != true ||
                _transport.BoundPort != port || !_transport.MatchesEmbeddedLoopbackPeer(scope.Session, clientPort))
                return false;
            var origin = _transport.RequiredLoopbackOwner;
            return origin.OwnerPlayerId == player &&
                _host.MatchesEmbeddedOwnerSession(player, origin.OwnerPublicKey, world, netId, scope);
        }

        internal bool TrySaveOwner(Ticket ticket, ScopedJoinKey scope, BubbleCheckpointMsg vessels,
            PlayerCharacterStateMsg character, out string error)
        {
            error = "The Embedded server is not ready to save.";
            if (!OwnsCandidate(ticket) || _transport?.IsBoundEmbeddedOwnerLoopback != true ||
                !_host.PreparingStop || !_host.CanPumpEmbeddedWorld || !scope.IsValid) return false;
            return _host.TrySaveEmbeddedOwner(_transport.RequiredLoopbackOwner, scope, vessels, character, out error);
        }

        internal bool TryPollOwner(Ticket ticket, Func<bool> ownsAttempt)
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
            try
            {
                if (!Active()) return false;
                int steps = _ownerCadence.TakeEmbeddedTicks(Stopwatch.GetTimestamp());
                if (steps == 0) host.PollNetwork();
                for (int i = 0; i < steps; i++)
                {
                    if (i != 0 && !Active()) return false;
                    host.Tick(host.ClockMs);
                }
                return Active();
            }
            finally { _pollingOwner = false; }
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

        internal bool TrySaveEmbeddedOwner(EmbeddedWorldOrigin origin, ScopedJoinKey scope,
            BubbleCheckpointMsg vessels, PlayerCharacterStateMsg character, out string error)
        {
            error = "The final owner state could not be applied. Wait for synchronization and try again.";
            if (!PreparingStop || character == null || origin == null ||
                !ReferenceEquals((_transport as LiteNetLibWorldTransport)?.RequiredLoopbackOwner, origin) ||
                !_sessionsById.TryGetValue(scope.Session, out var owner) ||
                !MatchesEmbeddedOwnerSession(origin.OwnerPlayerId, origin.OwnerPublicKey,
                    origin.WorldId.ToString("N"), owner.NetId, scope)) return false;
            EmbeddedWorldOrigin.RequireExisting(Database, origin.OwnerPlayerId, origin.OwnerPublicKey);
            Wal.EnsureCheckpointable();
            if (!ApplyDirectEmbeddedClientFlush(origin.OwnerPlayerId, vessels, character, scope.Session)) return false;
            long generation = Checkpoints.CurrentGeneration;
            if (!TrySaveAndDrainForMenu(hasOwner: true, stageVanilla: null, out error)) return false;
            if (Checkpoints.CurrentGeneration <= generation)
            {
                error = "The hosted stop checkpoint was not confirmed.";
                return false;
            }
            return true;
        }
    }
}
