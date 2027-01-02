using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One instance owned by one EmbeddedHostController, on its serialized pump.
    // The ticket spans preparation, opening, owner connection and retirement.
    // No action on an old ticket may affect a replacement world.
    internal sealed partial class EmbeddedStartCandidates : IDisposable
    {
        internal sealed class Ticket
        {
            internal readonly string WorldDirectory;
            internal readonly PlayableWorldSelection Selection;

            internal Ticket(string directory, PlayableWorldSelection selection)
            {
                WorldDirectory = directory;
                Selection = selection;
            }
        }

        private sealed class LegacyReservation : IDisposable
        {
            private readonly EmbeddedStartCandidates _owner;
            internal LegacyReservation(EmbeddedStartCandidates owner) { _owner = owner; }
            public void Dispose()
            {
                if (ReferenceEquals(_owner._legacyStart, this)) _owner._legacyStart = null;
            }
        }

        internal Action<ServerConfig> ConfigurePrefabs;
        private readonly Func<ServerIdentity> _identity;
        private LegacyReservation _legacyStart;
        private Ticket _ticket;
        private PlayableWorldStartup _prepared;
        private WorldServerHost _host;
        private LiteNetLibWorldTransport _transport;
        private bool _disposed;
        private long _openedTick, _openedGeneration;
        private ulong _openedOpId;

        internal EmbeddedStartCandidates(Func<ServerIdentity> identity = null) => _identity = identity;

        internal bool HasCandidate => _ticket != null;
        internal string LastReleaseDirectory { get; private set; }

        internal IDisposable TryAcquireLegacyStart()
        {
            if (_disposed || _ticket != null || _legacyStart != null) return null;
            return _legacyStart = new LegacyReservation(this);
        }

        internal bool TryPrepare(string worldDirectory, PlayableWorldSelection selection, out Ticket ticket)
        {
            ticket = null;
            if (_disposed || _ticket != null || _legacyStart != null) return false;
            var prepared = PlayableWorldStartup.PrepareEmbedded(worldDirectory, selection);
            _prepared = prepared;
            _ticket = ticket = new Ticket(prepared.WorldDirectory, selection);
            return true;
        }

        internal bool TryOpen(Ticket ticket)
        {
            if (_disposed || !Owns(ticket) || _prepared == null || _host != null) return false;

            // The common factory performs exact selection verification under the
            // real writer lock. No update, socket bind or external publication.
            var startup = _prepared;
            _prepared = null;
            LiteNetLibWorldTransport transport = null;
            try
            {
                transport = new LiteNetLibWorldTransport();
                if (_identity != null) transport.Identity = _identity();
                ConfigurePrefabs?.Invoke(startup.Config);
                _host = startup.Open(transport);
                _transport = transport;
                _openedTick = _host.Database.ServerTick;
                _openedOpId = _host.Wal.LastOperationId;
                _openedGeneration = _host.Checkpoints.CurrentGeneration;
                return true;
            }
            catch
            {
                _ticket = null;
                transport?.Dispose();
                throw;
            }
        }

        internal bool OwnsCandidate(Ticket ticket) => !_disposed && Owns(ticket);

        internal bool CanOpenCandidate(Ticket ticket) =>
            OwnsCandidate(ticket) && _prepared != null && _host == null;

#if EMBEDDED_OWNER_UNITY_QA
        // A retained (already bound) transport is not eligible for another
        // preflight/bind. Wrong phase is not a failed owner/catalog proof.
        internal bool CanVerifyUnityQaManifest(Ticket ticket) =>
            OwnsCandidate(ticket) && _host != null && _transport != null &&
            _transport.IsIdleUnboundCandidate;

        internal bool TryBindUnityQaQuarantine(Ticket ticket, SailwindCoop.Runtime.EmbeddedUnityQaOwnerPin pin,
            string pinnedSha256, out string token, out int port)
        {
            token = null;
            port = 0;
            if (!CanVerifyUnityQaManifest(ticket) ||
                !SailwindCoop.Runtime.EmbeddedUnityManifestQa.MatchesApprovedWitness(
                    _host.ModSharing?.GetSnapshot(0), pinnedSha256))
                return false;
            return _transport.TryBindUnityOwnerQuarantine(ticket, pin, out token, out port);
        }

        internal bool TryPreflightUnityQaManifest(Ticket ticket, string pinnedSha256)
        {
            if (!CanVerifyUnityQaManifest(ticket)) return false;
            _preflightQaWitness = null;
            var host = _host;
            var transport = _transport;
            if (!SailwindCoop.Runtime.EmbeddedUnityManifestQa.TryConfigure(host.ModSharing, pinnedSha256) ||
                !Owns(ticket) || !ReferenceEquals(_host, host) || !ReferenceEquals(_transport, transport) ||
                !transport.IsIdleUnboundCandidate) return false;
            _preflightQaWitness = pinnedSha256;
            return true;
        }
#endif

#if HEADLESS_SERVER
        internal bool TryBindOwnerAuthFixture(Ticket ticket, Guid profileId, string publicKey,
            Action<ServerModSharing> configureManifest, out int port, out string data, out string worldId,
            bool allowCanonicalSpawn = false, Func<long> clock = null, long windowTicks = 0)
        {
            port = 0;
            data = worldId = null;
            if (_disposed || !Owns(ticket) || _host == null || _transport == null ||
                !_transport.IsIdleUnboundCandidate || configureManifest == null) return false;
            var host = _host;
            var transport = _transport;
            try
            {
                configureManifest(host.ModSharing);
                if (!Owns(ticket) || !ReferenceEquals(_host, host) || !ReferenceEquals(_transport, transport))
                    return false;
                if (!transport.TryStartOwnerAuthFixture(profileId, publicKey, allowCanonicalSpawn, clock, windowTicks, out data))
                {
                    TryCancel(ticket);
                    return false;
                }
                port = transport.BoundPort;
                worldId = host.Database.WorldId;
                return true;
            }
            catch
            {
                // Allocation occurred under this exact candidate, not an
                // active scene or replacement attempt.
                TryCancel(ticket);
                throw;
            }
        }

        // Read-only observation of the exact fixture's canonical pin state;
        // the deterministic clock regression never edits the live candidate.
        internal bool HasOwnerFixtureCapabilityPin(Ticket ticket)
            => Owns(ticket) && _transport?.OwnerAuthFixture != null &&
                _host?.ModCompat?.HasPinnedCapabilities == true;

        internal struct OwnerFixtureObservation
        {
            internal bool PassedPreAllocation, SpawnCommitted;
            internal PeerJoinStage? Stage;
            internal int Players, PermanentOperators, Playing;
            internal ulong Operation;
        }

        internal bool PollOwnerAuthFixture(Ticket ticket, out bool passedPreAllocation, out int players,
            out int permanentOperators)
        {
            bool polled = PollOwnerAuthFixture(ticket, out OwnerFixtureObservation current);
            passedPreAllocation = current.PassedPreAllocation;
            players = current.Players;
            permanentOperators = current.PermanentOperators;
            return polled;
        }

        internal bool PollOwnerAuthFixture(Ticket ticket, out OwnerFixtureObservation observed)
        {
            observed = default;
            if (_disposed || !Owns(ticket) || _host == null ||
                _transport?.OwnerAuthFixture is not EmbeddedOwnerAuthFixture probe) return false;
            _host.PollNetwork();
            observed = new OwnerFixtureObservation
            {
                PassedPreAllocation = probe.PassedPreAllocation,
                Players = _host.Database.Players.Count,
                PermanentOperators = _host.Config.AdminIds.Count,
                Playing = _host.PlayingCount,
                Operation = _host.Wal.LastOperationId,
                SpawnCommitted = _host.Database.Players.TryGetValue(probe.SelectedPlayerId, out var owner) &&
                    owner.HasCompletedInitialSpawn,
                Stage = _host.Sessions.ById.TryGetValue(probe.Session, out var admitted)
                    ? admitted.Stage : (PeerJoinStage?)null,
            };
            if (probe.Terminal) TryCancel(ticket);
            return true;
        }
#endif

        internal EmbeddedMenuStopTarget GetMenuStopTarget(Ticket ticket)
        {
            var host = _host;
            var transport = _transport;
            bool OwnsExactHost() => !_disposed && Owns(ticket) &&
                ReferenceEquals(_host, host) && ReferenceEquals(_transport, transport);
            return host != null && transport != null && OwnsExactHost()
                ? new EmbeddedMenuStopTarget(host, OwnsExactHost) : null;
        }

        // The callback runs once the world is saved and its peers were told to leave, while the
        // socket that carried those last packets is still open.
        internal bool TryCancel(Ticket ticket, Action beforeSocketCloses = null)
        {
            if (!Owns(ticket)) return false;
            Release(beforeSocketCloses);
            return true;
        }

        internal bool TryCancelCurrent(Action beforeSocketCloses = null)
        {
            if (_ticket == null) return false;
            Release(beforeSocketCloses);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Release();
        }

        private bool Owns(Ticket ticket) => ticket != null && ReferenceEquals(_ticket, ticket);

        private void Release(Action beforeSocketCloses = null)
        {
            var ticket = _ticket;
            if (ticket != null) LastReleaseDirectory = ticket.WorldDirectory;
            var host = _host;
            var transport = _transport;
            _host = null;
            _transport = null;
            _prepared = null;
            _ticket = null;
#if EMBEDDED_OWNER_UNITY_QA
            _ordinaryQaOwner = null;
            _ordinaryQaWitness = null;
            _preflightQaWitness = null;
#endif
            try
            {
                // Only an untouched Continue with a never-bound transport may
                // suppress the extra shutdown checkpoint.
                if (host != null && ticket?.Selection?.IsNew == false &&
                    host.TrySuppressExtraUnpublishedContinueCheckpoint(transport, _openedTick, _openedOpId, _openedGeneration))
                    return;

                // A successfully opened New is left as a normal Continue world,
                // never deleted. Cancel before Open performs no world writes.
                if (host != null && !host.TryFinalizeShutdown(out string reason))
                    throw new IOException("Could not save the unpublished Embedded candidate: " + reason);
            }
            finally
            {
                try { beforeSocketCloses?.Invoke(); }
                finally
                {
                    try { host?.Dispose(); }
                    finally { transport?.Dispose(); }
                }
            }
        }
    }
}
