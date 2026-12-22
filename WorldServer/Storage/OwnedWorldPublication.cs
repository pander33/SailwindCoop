using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One extra UUID consumes one slot, not the whole root. A slow mirror holds
    // only its own delete-on-close claim. The root lock never acquires a target
    // or a world lock or runs I/O proportional to the contents of a world.
    internal sealed class OwnedWorldPublication : IDisposable
    {
        internal const string ClaimPrefix = ".owned-pending-";
        private readonly string _root;
        private readonly Guid _world;
        private FileStream _claim;

        private OwnedWorldPublication(string root, Guid world, FileStream claim)
        { _root = root; _world = world; _claim = claim; }

        internal static OwnedWorldPublication Reserve(string root, Guid world)
        {
            if (world == Guid.Empty) throw new ArgumentException("Select a regular world UUID.", nameof(world));
            using (StoppedWorldPackDeliveryArea.LockOwnedCapacity(root))
            {
                EmbeddedOwnedWorld.RequireRoomForDelivery(root);
                var claim = StoppedWorldPackDeliveryArea.OpenReservation(Path.Combine(root, ClaimPrefix + world.ToString("N")));
                return new OwnedWorldPublication(root, world, claim);
            }
        }

        internal static void PublishNew(string root, Action create)
        {
            // New has no slow payload to prepare: elect and publish under a single
            // acquisition, not competing claim/reacquisition pairs.
            using (StoppedWorldPackDeliveryArea.LockOwnedCapacity(root))
            {
                EmbeddedOwnedWorld.RequireRoomForDelivery(root);
#if HEADLESS_SERVER
                BeforeNewIsCreatedForTest?.Invoke();
#endif
                create();
            }
        }

#if HEADLESS_SERVER
        internal static Action BeforeNewIsCreatedForTest { get; set; }
#endif

        // Caller already owns its UUID reservation, and passes ONLY the native
        // no-replace move/create. Release the root before opening the world writer.
        internal void Publish(Action createOrRename)
        {
            if (_claim == null) throw new InvalidOperationException("The Owned publication reservation has ended.");
            using (StoppedWorldPackDeliveryArea.LockOwnedCapacity(_root, finishingClaim: true))
            {
                EmbeddedOwnedWorld.RequireRoomForDelivery(_root, _world);
                createOrRename();
            }
        }

        public void Dispose()
        {
            _claim?.Dispose();
            _claim = null;
        }
    }
}
