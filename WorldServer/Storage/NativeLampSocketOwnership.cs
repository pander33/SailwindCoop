using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    internal sealed class NativeLampSocketOwnership
    {
        private readonly Dictionary<uint, uint> _occupants = new Dictionary<uint, uint>();
        private readonly Dictionary<System.Guid, int> _perVessel = new Dictionary<System.Guid, int>();
        internal int WallCount { get; private set; }
        internal bool Any => _perVessel.Count != 0;
        internal bool HasVessel(System.Guid vessel) => vessel != System.Guid.Empty && _perVessel.ContainsKey(vessel);

        private void AdjustVessel(System.Guid vessel, int delta)
        {
            _perVessel.TryGetValue(vessel, out int current);
            int next = current + delta;
            if (vessel == System.Guid.Empty || next < 0) throw new InvalidDataException("Invalid native lamp vessel occupancy.");
            if (next == 0) _perVessel.Remove(vessel);
            else _perVessel[vessel] = next;
        }

        internal bool HasMountedChild(uint hook) => hook != 0 && _occupants.ContainsKey(hook);

        internal void Restore(IEnumerable<ItemRecord> items)
        {
            _occupants.Clear();
            _perVessel.Clear();
            WallCount = 0;
            foreach (var row in items)
            {
                if (row?.NativeWall != null)
                {
                    if (row.NativeSocket != NativeSocketKind.None)
                        throw new InvalidDataException("A wall fitting cannot also be a lamp occupant.");
                    AdjustVessel(row.VesselId, 1);
                    WallCount++;
                }
                if (row == null || row.NativeSocket == NativeSocketKind.None) continue;
                if (row.NativeSocket != NativeSocketKind.VanillaLamp || row.ParentItemId == 0 ||
                    _occupants.ContainsKey(row.ParentItemId))
                    throw new InvalidDataException("A verified native lamp socket cannot contain multiple occupants.");
                _occupants.Add(row.ParentItemId, row.ItemId);
                AdjustVessel(row.VesselId, 1);
            }
        }

        internal void ApplyWall(WorldDatabase db, ItemRecord next)
        {
            var current = db.Items[next.ItemId];
            if (current.NativeWall.HasValue == next.NativeWall.HasValue || current.VesselId != next.VesselId ||
                HasMountedChild(next.ItemId) || next.NativeSocket != NativeSocketKind.None)
                throw new InvalidDataException("Invalid applied wall transition.");
            int delta = next.NativeWall.HasValue ? 1 : -1;
            AdjustVessel(next.VesselId, delta);
            WallCount += delta;
            db.Items[next.ItemId] = next;
        }

        // Called only during applied WAL or its replay. Derive and update the
        // hook index with the same stable item record; it is not another writer.
        internal void Apply(WorldDatabase db, ItemRecord next)
        {
            ItemRecord current = db.Items[next.ItemId];
            if (next.NativeSocket == NativeSocketKind.VanillaLamp)
            {
                if (current.NativeSocket != NativeSocketKind.None || next.ParentItemId == 0 ||
                    _occupants.ContainsKey(next.ParentItemId))
                    throw new InvalidDataException("Invalid applied native lamp attachment.");
                _occupants.Add(next.ParentItemId, next.ItemId);
                AdjustVessel(next.VesselId, 1);
            }
            else
            {
                if (next.NativeSocket != NativeSocketKind.None || current.NativeSocket != NativeSocketKind.VanillaLamp ||
                    !_occupants.TryGetValue(current.ParentItemId, out uint occupant) || occupant != next.ItemId)
                    throw new InvalidDataException("Invalid applied native lamp detachment.");
                _occupants.Remove(current.ParentItemId);
                AdjustVessel(current.VesselId, -1);
            }
            db.Items[next.ItemId] = next;
        }
    }

    public sealed partial class WorldServerHost
    {
        private bool BlocksNativeLampPlacement(uint id) => Database.IsNativeLampSocketEndpoint(id) || BlocksPendingNativeLampEndpoint(id);

        private bool IsLegacyNativeLampRequest(SailwindCoop.Net.ItemRequestMsg request) =>
            BlocksNativeLampPlacement((uint)System.Math.Max(0, request.InstanceId)) ||
            BlocksNativeLampPlacement((uint)System.Math.Max(0, request.CrateId)) ||
            NativeLampSocketRuntime && request.Action == SailwindCoop.Net.ItemAction.LampHook &&
                NativeLampSocketCatalog.Matches(request.CargoIndex, request.PrefabIndex);

        private bool BlocksNativeLampRetirement(int id) => id > 0 &&
            (BlocksNativeLampPlacement((uint)id) ||
             Database.Items.TryGetValue((uint)id, out var item) && item?.NativeSocketReleaseRevision > 0);

        private bool BlocksNativeLampState(SailwindCoop.Net.ItemStateMsg row) =>
            row.InstanceId > 0 && BlocksNativeLampPlacement((uint)row.InstanceId) ||
            row.CrateId > 0 && BlocksNativeLampPlacement((uint)row.CrateId);

        private bool BlocksNativeLampOperation(SailwindCoop.Net.ItemOperationResultMsg operation)
        {
            foreach (int id in operation.Consumed) if (BlocksNativeLampRetirement(id)) return true;
            foreach (var row in operation.Created) if (BlocksNativeLampState(row.State)) return true;
            foreach (var row in operation.Changed) if (BlocksNativeLampState(row)) return true;
            return false;
        }

        private bool BlocksNativeLampOperation(SailwindCoop.Net.ItemOperationRequestMsg operation)
        {
            foreach (int id in operation.Consumed) if (BlocksNativeLampRetirement(id)) return true;
            foreach (var row in operation.Created) if (BlocksNativeLampState(row.State)) return true;
            foreach (var change in operation.Changes)
                if (BlocksNativeLampState(change.Values) || BlocksNativeLampRetirement(change.IngredientId) ||
                    BlocksNativeLampRetirement(change.OilSourceId) || BlocksNativeLampRetirement(change.SaltTargetId)) return true;
            return false;
        }

        private bool BlocksPendingNativeLampVessel(System.Guid vessel)
        {
            foreach (var wall in _nativeWallTickets.Values)
                if (wall.Change.Basis.Vessel == vessel) return true;
            foreach (var ticket in _nativeSocketTickets.Values)
                if (ticket.Intent.Vessel == vessel) return true;
            return false;
        }
    }

    public sealed partial class EconomyEngine
    {
        internal System.Func<uint, bool> NativeSocketEndpointInFlight;
        internal System.Func<System.Guid, bool> NativeSocketVesselInFlight;

        private bool BlocksNativeSocketItem(uint item) =>
            _db.IsNativeLampSocketEndpoint(item) || NativeSocketEndpointInFlight?.Invoke(item) == true;

        internal bool BlocksNativeSocketVessel(System.Guid vessel) =>
            _db.NativeLampSocketOwnership.HasVessel(vessel) || NativeSocketVesselInFlight?.Invoke(vessel) == true;
    }
}
