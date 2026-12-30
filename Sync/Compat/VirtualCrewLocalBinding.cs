using System;

namespace SailwindCoop.Sync
{
    // One staged captain profile. Never reconstruct a destination from mutable globals during teardown.
    internal sealed class VirtualCrewLocalBinding
    {
        private readonly object _client, _manager;
        private readonly string _world, _path;
        private readonly ulong _epoch, _session;
        private readonly long _ticket;
        private readonly Guid _captain;
        private readonly int _slot;

        internal VirtualCrewLocalBinding(object client, object manager, string world, ulong epoch,
            Guid captain, int slot, ulong session, long ticket, string path)
        {
            if (client == null || manager == null || string.IsNullOrEmpty(world) || epoch == 0 ||
                captain == Guid.Empty || slot < 0 || session == 0 || ticket <= 0 || string.IsNullOrEmpty(path))
                throw new ArgumentException("Cannot bind an unidentified crew profile.");
            _client=client; _manager=manager; _world=world; _epoch=epoch; _captain=captain;
            _slot=slot; _session=session; _ticket=ticket; _path=path;
        }

        internal bool SameSession(object client, string world, ulong epoch, Guid captain, int slot, ulong session, long ticket) =>
            ReferenceEquals(client, _client) && session == _session && ticket == _ticket &&
            epoch == _epoch && captain == _captain && slot == _slot && string.Equals(world, _world, StringComparison.Ordinal);

        internal bool Matches(object client, object manager, string world, ulong epoch, Guid captain,
            int slot, ulong session, long ticket, string loadedPath) =>
            ReferenceEquals(manager, _manager) && SameSession(client, world, epoch, captain, slot, session, ticket) &&
            string.Equals(loadedPath, _path, StringComparison.Ordinal);

        internal bool Flush(object client, object manager, string world, ulong epoch, Guid captain,
            int slot, ulong session, long ticket, string loadedPath, Action<string> capture)
        {
            if (!Matches(client, manager, world, epoch, captain, slot, session, ticket, loadedPath)) return false;
            capture(_path);
            return true;
        }
    }
}
