using System;
using System.Diagnostics;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        // Existing world restrictions always win. Auth still goes through IdentityStore.
        internal bool TrySetGuestSessionOptions(Ticket ticket, string passcode, int limit, bool guestsStartInHostCrew = true)
        {
            if (!CanOpenCandidate(ticket) || (limit != 0 && (limit < 2 || limit > 250))) return false;
            var config = _prepared.Config;
            if (config.MaxClients < 2) return false;
            config.EmbeddedSessionLimit = limit;
            config.EmbeddedSessionPasscode = string.IsNullOrEmpty(config.Passcode) ? passcode : null;
            config.EmbeddedGuestsStartInHostCrew = guestsStartInHostCrew;
            return true;
        }

        internal bool CanPrepareLocalGuests(Ticket ticket) =>
            CanOpenCandidate(ticket) && _prepared.Config.MaxClients > 1;

        internal bool IsBoundEmbeddedLan(Ticket ticket) =>
            OwnsCandidate(ticket) && _transport?.IsBoundEmbeddedOwnerLan == true;

        internal bool IsCurrentCandidateBoundEmbeddedLan =>
            HasCandidate && _transport?.IsBoundEmbeddedOwnerLan == true;

        internal bool CanAcceptEmbeddedRelayGuests(Ticket ticket) =>
            OwnsCandidate(ticket) && _host?.CanPumpEmbeddedWorld == true &&
            !_host.PreparingStop && !_host.IsSessionLocked && !_host.RequiresStorageRecovery;

        // Opt-in from a separate closed shell command. Use the same physical
        // loopback listener. Install only within its initial bind, before
        // returning the port to the stock owner Connect or polling requests.
        internal bool TryBindOwnerLoopbackWithLocalGuests(Ticket ticket, Guid player, string publicKey,
            out int port, out EmbeddedGuestAdmission admission)
        {
            port = 0;
            admission = null;
            var host = _host;
            var transport = _transport;
            bool IsExact() => OwnsCandidate(ticket) && ReferenceEquals(_host, host) &&
                ReferenceEquals(_transport, transport) && host?.CanPumpEmbeddedWorld == true && !host.PreparingStop;
            if (!IsExact() || host.Config.MaxClients < 2 ||
                !TryBindOwnerLoopback(ticket, player, publicKey, out int bound))
                return false;

            bool committed = false;
            try
            {
                if (!IsExact() || transport?.IsBoundEmbeddedOwnerLoopback != true ||
                    !host.TryCreateEmbeddedGuestAdmission(transport.RequiredLoopbackOwner, ticket, out var exact) ||
                    !IsExact() || transport.BoundPort != bound)
                    return false;

                port = bound;
                admission = exact;
                return committed = true;
            }
            finally
            {
                if (!committed) transport?.AbortFailedOwnerBind();
            }
        }

        // Canonical M4 LAN/VPN listener bind. Owner remains strictly bound to IPAddress.Loopback +
        // EmbeddedWorldOrigin; remote LAN/VPN guests are admitted only after owner publication via
        // EmbeddedGuestAdmission, and LAN discovery beacons reply ONLY while admission.CanAdvertiseGuests is true.
        internal bool TryBindOwnerLanWithGuests(Ticket ticket, Guid player, string publicKey,
            int listenPort, bool advertiseLan, string modVersion,
            out int port, out EmbeddedGuestAdmission admission)
        {
            port = 0;
            admission = null;
            var host = _host;
            var transport = _transport;
            bool IsExact() => !_disposed && OwnsCandidate(ticket) && ReferenceEquals(_host, host) &&
                ReferenceEquals(_transport, transport) && host?.CanPumpEmbeddedWorld == true &&
                !host.PreparingStop && !host.RequiresStorageRecovery;
            if (!IsExact() || host.Config.MaxClients < 2 || listenPort < 0 || listenPort > ushort.MaxValue ||
                transport?.IsIdleUnboundCandidate != true)
                return false;

            var origin = EmbeddedWorldOrigin.RequireExisting(host.Database, player, publicKey);
            if (!transport.TryBindEmbeddedOwnerLan(origin, listenPort, advertiseLan))
                return false;

            bool committed = false;
            try
            {
                if (!IsExact() || !transport.IsBoundEmbeddedOwnerLan)
                    return false;

                int bound = transport.BoundPort;
                if (bound <= 0 ||
                    !host.TryCreateEmbeddedGuestAdmission(transport.RequiredLoopbackOwner, ticket, out var exact) ||
                    !IsExact() || transport.BoundPort != bound)
                    return false;

                _ownerCadence = new FixedTickCadence(Stopwatch.Frequency, host.Config.TicksPerSecond,
                    Stopwatch.GetTimestamp(), immediate: false);

                host.Config.ServerModVersion = modVersion ?? "";
                if (advertiseLan)
                {
                    string capturedModVersion = modVersion ?? "";
                    transport.LanHostProvider = () => BuildGatedEmbeddedLanHost(ticket, host, transport, exact, bound, capturedModVersion);
                }

                port = bound;
                admission = exact;
                return committed = true;
            }
            finally
            {
                if (!committed) transport.AbortFailedOwnerBind();
            }
        }

        private LanHost BuildGatedEmbeddedLanHost(Ticket ticket, WorldServerHost host,
            LiteNetLibWorldTransport transport, EmbeddedGuestAdmission admission, int boundPort, string modVersion)
        {
            if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                !ReferenceEquals(_transport, transport) || !transport.IsBoundEmbeddedOwnerLan ||
                transport.BoundPort != boundPort || !host.CanPumpEmbeddedWorld ||
                host.PreparingStop || host.IsSessionLocked || host.RequiresStorageRecovery ||
                !admission.CanAdvertiseGuests)
                return null;

            int maxPlayers = admission.Maximum;
            int playing = host.PlayingCount;
            int connected = host.ConnectedPeerCount;
            return new LanHost
            {
                SessionId = LanBeacon.StableSessionId(host.Database?.WorldId),
                ProtocolVersion = Protocol.Version,
                ModVersion = modVersion,
                HostName = !string.IsNullOrWhiteSpace(host.Config?.WorldName) ? host.Config.WorldName : "Sailwind Co-op",
                Players = playing,
                MaxPlayers = maxPlayers,
                Accepting = connected < maxPlayers,
                Address = "",
                Port = boundPort,
                IsDedicated = true,
            };
        }

        // Read-only diagnostic hook for verifying LAN discovery gating in autonomous tests without UDP broadcast races.
        internal LanHost ProbeLanAdvertisementForTest(Ticket ticket) =>
            OwnsCandidate(ticket) && _transport?.IsBoundEmbeddedOwnerLan == true ? _transport.LanHostProvider?.Invoke() : null;
    }
}
