using System;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        internal bool CanPrepareLocalGuests(Ticket ticket) =>
            CanOpenCandidate(ticket) && _prepared.Config.MaxClients > 1;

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
                !TryBindOwnerLoopback(ticket, player, publicKey, out int bound) ||
                !IsExact() || transport?.IsBoundEmbeddedOwnerLoopback != true ||
                !host.TryCreateEmbeddedGuestAdmission(transport.RequiredLoopbackOwner, ticket, out var exact) ||
                !IsExact() || transport.BoundPort != bound)
                return false;

            port = bound;
            admission = exact;
            return true;
        }
    }
}