using System;
using System.Globalization;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal enum EmbeddedHostStage : byte
    {
        Stopped, Starting, Connecting, Running, RecoveringOwner, PreparingStop, Draining, RecoveryRequired,
    }

    // Only immutable observations, shared by local status surfaces. No launch
    // arguments, credentials, decisions about permission, or gameplay authority.
    internal readonly struct EmbeddedHostStatus
    {
        internal enum Core : byte { Closed, Retained, PreparingStop, Draining, RecoveryRequired }
        internal enum Owner : byte { NotPublished, PublishedRoute, LostPublishedRoute }

        internal EmbeddedHostStage Stage { get; }
        internal int UdpPort { get; }
        internal int Playing { get; }
        internal int Connected { get; }
        internal long CheckpointGeneration { get; }
        internal bool Paused { get; }
        internal bool Locked { get; }
        internal bool LoopbackOnly { get; }
        internal bool PassOutRecoverToPort { get; }
        internal bool ShopsOpenAtNight { get; }

        internal EmbeddedHostStatus(Core core, Owner owner, int udpPort, int playing, int connected,
            long generation, bool paused, bool loopbackOnly)
            : this(core, owner, udpPort, playing, connected, generation, paused, locked: false, loopbackOnly, passOutRecoverToPort: false)
        {
        }

        internal EmbeddedHostStatus(Core core, Owner owner, int udpPort, int playing, int connected,
            long generation, bool paused, bool locked, bool loopbackOnly, bool passOutRecoverToPort = false,
            bool shopsOpenAtNight = false)
        {
            bool bound = udpPort > 0 && udpPort <= ushort.MaxValue;
            Stage = core switch
            {
                Core.RecoveryRequired => EmbeddedHostStage.RecoveryRequired,
                Core.Draining => EmbeddedHostStage.Draining,
                Core.PreparingStop => EmbeddedHostStage.PreparingStop,
                Core.Retained when owner == Owner.LostPublishedRoute => EmbeddedHostStage.RecoveringOwner,
                Core.Retained when !bound => EmbeddedHostStage.Starting,
                Core.Retained when owner == Owner.PublishedRoute && playing > 0 && connected >= playing => EmbeddedHostStage.Running,
                Core.Retained => EmbeddedHostStage.Connecting,
                _ => EmbeddedHostStage.Stopped,
            };
            bool unavailable = Stage == EmbeddedHostStage.Stopped || Stage == EmbeddedHostStage.RecoveryRequired;
            UdpPort = !unavailable && bound ? udpPort : 0;
            Playing = !unavailable ? Math.Max(0, playing) : 0;
            Connected = !unavailable ? Math.Max(0, connected) : 0;
            CheckpointGeneration = !unavailable ? Math.Max(0, generation) : 0;
            Paused = !unavailable && paused;
            Locked = !unavailable && locked;
            LoopbackOnly = loopbackOnly;
            PassOutRecoverToPort = !unavailable && passOutRecoverToPort;
            ShopsOpenAtNight = !unavailable && shopsOpenAtNight;
        }

        internal string StageLabel => Stage switch
        {
            EmbeddedHostStage.Starting => "Starting",
            EmbeddedHostStage.Connecting => "Connecting",
            EmbeddedHostStage.Running => "Running",
            EmbeddedHostStage.RecoveringOwner => "Recovering owner",
            EmbeddedHostStage.PreparingStop => "Preparing to stop",
            EmbeddedHostStage.Draining => "Draining",
            EmbeddedHostStage.RecoveryRequired => "Recovery required",
            _ => "Stopped",
        };

        internal string SummaryText
        {
            get
            {
                string header = (LoopbackOnly ? "Private Embedded host: " : "Embedded host: ") + StageLabel;
                if (Stage == EmbeddedHostStage.RecoveryRequired)
                    return header + ". See the game log for the world path and recovery details.";
                if (Stage == EmbeddedHostStage.Connecting)
                    header += ". Waiting for the owner's world to finish joining.";
                else if (Stage == EmbeddedHostStage.RecoveringOwner)
                    header += ". The previous owner connection is no longer confirmed.";
                if (UdpPort > 0)
                    header += string.Format(CultureInfo.InvariantCulture, "\n{0}UDP port {1}. Playing: {2}. Connected: {3}.",
                        LoopbackOnly ? "Loopback " : "", UdpPort, Playing, Connected);
                if (CheckpointGeneration > 0)
                    header += "\nCheckpoint generation " + CheckpointGeneration.ToString(CultureInfo.InvariantCulture) + ".";
                if ((Paused || Locked) && !header.EndsWith(".", StringComparison.Ordinal))
                    header += ".";
                if (Paused) header += " World paused.";
                if (Locked) header += " Session locked.";
                return header;
            }
        }

        internal static EmbeddedHostStatus Read(WorldServerHost host, Core shell, Owner owner, int port, bool loopback)
        {
            Core core = shell;
            if (host?.HasTerminalDrainFailure == true) core = Core.RecoveryRequired;
            else if (core != Core.RecoveryRequired)
            {
                if (host?.IsDraining == true) core = Core.Draining;
                else if (core != Core.Draining && host?.PreparingStop == true) core = Core.PreparingStop;
            }
            if (core == Core.Closed || core == Core.RecoveryRequired)
                return new EmbeddedHostStatus(core, Owner.NotPublished, 0, 0, 0, 0L, false, false, loopback);
            return new EmbeddedHostStatus(core, owner, port, host?.PlayingCount ?? 0, host?.ConnectedPeerCount ?? 0,
                host?.Checkpoints?.CurrentGeneration ?? 0L, host?.IsPaused == true, host?.IsSessionLocked == true, loopback,
                host?.PassOutRecoverToPort == true, host?.ShopsOpenAtNight == true);
        }
    }

    public sealed partial class EmbeddedHostController
    {
        private EmbeddedHostStatus.Core ReadStatusOfShell()
        {
            if (RecoveryRequired) return EmbeddedHostStatus.Core.RecoveryRequired;
            if (_releasing) return EmbeddedHostStatus.Core.Draining;
            bool retained = _startCandidates.HasCandidate || _host != null || _transport != null;
            if (_menuStopInProgress || OwnerReconnect.Phase == EmbeddedOwnerReconnectPhase.StopRequested)
                return retained ? EmbeddedHostStatus.Core.PreparingStop : EmbeddedHostStatus.Core.Draining;
            return retained ? EmbeddedHostStatus.Core.Retained : EmbeddedHostStatus.Core.Closed;
        }

        internal EmbeddedHostStatus ReadLocalOwnerStatus(DedicatedClientSession client, bool scenePublished)
        {
            var core = ReadStatusOfShell();
            if (_startCandidates.HasCandidate)
            {
                var state = EmbeddedHostStatus.Owner.NotPublished;
                var link = _activeOwnerLink;
                long ticket = _publishedOwnerTicket;
                if (ticket > 0 && link?.Published == true && link.Ticket == ticket &&
                    ReferenceEquals(_ownerAttempt, link.Attempt) && IsCurrentOwnerPreparation(link.Owner))
                {
                    state = EmbeddedHostStatus.Owner.LostPublishedRoute;
                    if (OwnerReconnect.Phase != EmbeddedOwnerReconnectPhase.Recovering &&
                        scenePublished && ReferenceEquals(client, link.Owner.Client) &&
                        MatchesOwnerRoute(link.Owner, ticket, out var route) && route.Equals(_publishedOwnerScope))
                        state = EmbeddedHostStatus.Owner.PublishedRoute;
                }
                // Local diagnostics only. A reserved ephemeral port is not a join target.
                bool loopbackOnly = !_startCandidates.IsCurrentCandidateBoundEmbeddedLan;
                return _startCandidates.ReadHostStatus(core, state, privateLoopback: loopbackOnly);
            }
            var host = _host;
            var owner = EmbeddedHostStatus.Owner.NotPublished;
            int port = _transport?.BoundPort ?? 0;
            if (scenePublished && client != null && client.IsLocalEmbeddedOwner && host?.HasEmbeddedOwner(client.PlayerId) == true &&
                client.IsConnected && client.HasPublishedWorldSession && client.Port == port && client.WorldId == host.Database.WorldId &&
                client.WorldEpoch == host.Database.WorldEpoch && host.Sessions.TryGetByPlayerId(client.PlayerId, out var peer) &&
                peer.Stage == PeerJoinStage.Playing && peer.SessionId == client.SessionId && peer.NetId == client.AssignedNetId)
                owner = EmbeddedHostStatus.Owner.PublishedRoute;
            return EmbeddedHostStatus.Read(host, core, owner, port, loopback: false);
        }

#if EMBEDDED_OWNER_UNITY_QA
        internal EmbeddedHostStatus ReadPrivateOwnerStatus(PrivateQaOwnerLink link, bool scenePublished,
            out DedicatedClientSession.PrivateQaAdmissionObservation published)
        {
            published = default;
            var owner = EmbeddedHostStatus.Owner.NotPublished;
            if (link?.Published == true && ReferenceEquals(_unityQaOwnerLink, link) && IsCurrentOwnerPreparation(link.Preparation))
            {
                owner = EmbeddedHostStatus.Owner.LostPublishedRoute;
                // Do not call TryReadPrivateUnityQaRoutePair here: that path
                // advances the owner deadline and may retire the candidate.
                if (scenePublished && IsPrivateUnityQaOfferLinkObservable(link) &&
                    link.Preparation.Client.TryReadPrivateQaOwnerRoute(link.Ticket, link.Port, link.Preparation.Pin,
                        out var clientJoin, out int localPort) &&
                    _startCandidates.MatchesUnityQaOrdinaryPublishedServerRoute(link.Preparation.Candidate,
                        link.Port, localPort, clientJoin, link.Preparation.Pin))
                {
                    owner = EmbeddedHostStatus.Owner.PublishedRoute;
                    published = clientJoin;
                }
            }
            return _startCandidates.ReadHostStatus(ReadStatusOfShell(), owner, privateLoopback: true);
        }
#endif
    }

    public sealed partial class CoopBehaviour
    {
        // Presentation only; menus must still use their own verified action gates.
        internal EmbeddedHostStatus ReadEmbeddedHostStatus()
        {
            var host = EmbeddedHost;
            if (host == null) return default;
#if EMBEDDED_OWNER_UNITY_QA
            if (IsolatedUnityQa.HasVerifiedOwnerRun)
                return host.ReadPrivateOwnerStatus(_privateOwnerJoin, EmbeddedOwnerPlaying, out _);
#endif
            return host.ReadLocalOwnerStatus(Dedicated, _clientCoopWorldLoaded);
        }
    }
}

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        // The snapshot borrows values, never the candidate host/lock/transport.
        internal SailwindCoop.Runtime.EmbeddedHostStatus ReadHostStatus(
            SailwindCoop.Runtime.EmbeddedHostStatus.Core shell,
            SailwindCoop.Runtime.EmbeddedHostStatus.Owner owner, bool privateLoopback)
        {
            var host = HasCandidate ? _host : null;
            bool isLan = _transport?.IsBoundEmbeddedOwnerLan == true;
            int port = host != null && (privateLoopback
                ? _transport?.IsBoundEmbeddedOwnerLoopback == true && !isLan
                : isLan)
                ? _transport.BoundPort : 0;
            return SailwindCoop.Runtime.EmbeddedHostStatus.Read(host, shell, owner, port, privateLoopback);
        }
    }
}
