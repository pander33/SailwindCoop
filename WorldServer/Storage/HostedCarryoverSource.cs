using System;
using System.Diagnostics;
using System.IO;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// The previous hosted world of a slot, read once without changing its folder. The new world takes the guests
    /// from it before its services exist, see <see cref="HostedGuestCarryover"/>.
    /// </summary>
    internal sealed class HostedCarryoverSource
    {
        private readonly WorldDatabase _world;
        private readonly EmbeddedLocalOwnerPin _owner;
        internal Guid WorldId { get; }
        internal long Generation { get; }
        internal long ReadMs { get; private set; }

        private HostedCarryoverSource(Guid id, long generation, WorldDatabase world, EmbeddedLocalOwnerPin owner)
        {
            WorldId = id; Generation = generation; _world = world; _owner = owner;
        }

        /// <summary>Any thread. Throws with a reason fit for the player.</summary>
        internal static HostedCarryoverSource Read(string privateRoot, Guid previousWorld, string selectedLocalIdentityPath)
        {
            var watch = Stopwatch.StartNew();
            string directory = EmbeddedOwnedWorld.ResolveDirectory(privateRoot, previousWorld, allowMissing: true);
            if (!Directory.Exists(directory))
                throw new InvalidDataException("The last hosted world is no longer on this computer");
            var owner = EmbeddedLocalOwnerPin.ReadExisting(selectedLocalIdentityPath);
            using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(directory))
            {
                var config = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(directory, "server.config.json"),
                    canonicalDedicated: true, out _);
                var snapshot = PortableWorldTransfer.ReadSnapshotLocked(stopped, config, includeCatalogEvidence: false, ordinaryWriterSizes: true);
                if (!string.Equals(snapshot.Database.WorldId, previousWorld.ToString("N"), StringComparison.Ordinal))
                    throw new InvalidDataException("The folder of the last hosted world contains another world");
                owner.RequireExistingOrigin(snapshot.Database);
                return new HostedCarryoverSource(previousWorld, snapshot.Manifest.Generation, snapshot.Database, owner) { ReadMs = watch.ElapsedMilliseconds };
            }
        }

        /// <summary>The same run on a copy of the new, still unopened world. Null when that world takes no guests.</summary>
        internal HostedGuestCarryoverReport Try(string freshWorldDirectory)
        {
            using (var stopped = CheckpointWriter.OpenExistingStoppedWorld(freshWorldDirectory))
            {
                stopped.ReadStoppedEmbeddedCurrent(out var fresh, out _, verifyTemplate: false);
                return ApplyTo(fresh);
            }
        }

        /// <summary>Null when fresh is not an unplayed import of this owner, or already has its guests.</summary>
        internal HostedGuestCarryoverReport ApplyTo(WorldDatabase fresh)
        {
            if (!HostedGuestCarryover.CanApplyTo(fresh, _owner.PlayerId)) return null;
            _owner.RequireExistingOrigin(fresh);
            return HostedGuestCarryover.Apply(fresh, _world, Generation, _owner.PlayerId);
        }
    }
}
