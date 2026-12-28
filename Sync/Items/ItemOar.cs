using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private const float OarBatchSeconds = 1f / 15f;
        private DeckForceBatch _oarForce;
        private ItemEntry _rowingOar;
        private ushort _rowingBoat;
        private int _lastRowFrame;

        internal void CaptureOarStroke(ShipItemOar oar)
        {
            if (InteractionContext.Suppressed || ItemOperationCapture.Absorb() || !IsConnectedSession ||
                oar == null || !LocalHand(oar) || Time.deltaTime <= 0f ||
                !_byItem.TryGetValue(oar, out var entry) || !_hostIds.Contains(entry.InstanceId)) return;
            Transform hull = GameState.currentBoat;
            if (!DedicatedBoatAccess.CanUseBoat(hull, notify: false))
            {
                ClearOarStroke();
                return;
            }
            ushort boat = BoatLocator.IndexOf(hull);
            var body = InteractionSync.BoatForceBody(hull);
            if (boat == BoatLocator.NoBoat || body == null || oar.waterPos == null ||
                !SessionGateway.DrivesRemoteBoat(boat)) return;

            if (_rowingOar != entry || _rowingBoat != boat) FlushOarStroke();
            _rowingOar = entry;
            _rowingBoat = boat;
            _lastRowFrame = Time.frameCount;
            float dir = PowerfulOarCompat.IsReverseRowHeld() ? 1f : -1f;
            // The leader applies the stroke in the primary hull's axes, whichever deck the rower is on.
            DeckForcePlayback.Accumulate(ref _oarForce, BoatLocator.NetworkFrame(hull) ?? hull, body, dir * oar.waterPos.forward * oar.rowForce, oar.waterPos.position, Time.deltaTime);
            if (_oarForce.Seconds >= OarBatchSeconds) FlushOarStroke();
        }

        private void FlushOarStroke()
        {
            if (_rowingOar == null || _oarForce.Seconds <= 0f) return;
            if (SessionGateway.IsDedicatedActive &&
                (!DedicatedBoatAccess.CanUseBoatIndex(_rowingBoat, notify: false) ||
                 !SessionGateway.DrivesRemoteBoat(_rowingBoat)))
            {
                ClearOarStroke();
                return;
            }
            var msg = new OarStrokeMsg { BoatIndex = _rowingBoat, InstanceId = _rowingOar.InstanceId, PrefabIndex = _rowingOar.PrefabIndex };
            _oarForce.Write(msg);
            SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
            ClearOarStroke();
        }

        internal void ClearOarStroke()
        {
            _oarForce = default;
            _rowingOar = null;
        }

        private readonly System.Collections.Generic.Dictionary<ShipItemOar, bool> _remoteOarOverWater =
            new System.Collections.Generic.Dictionary<ShipItemOar, bool>();

        // ShipItemOar uses exactly 0/1 as a presentation flag, not an impulse or an inventory quantity.
        private static bool ValidOarWaterAmount(float amount) => amount == 0f || amount == 1f;

        internal void RecordRemoteOarAmount(ShipItemOar oar, float amount)
        {
            if (ReferenceEquals(oar, null)) return;
            if (amount < 0f)
            {
                _remoteOarOverWater.Remove(oar);
                return;
            }
            if (oar == null || !ValidOarWaterAmount(amount)) return;
            _remoteOarOverWater[oar] = amount == 1f;
        }

        internal bool TryGetRemoteOarInfo(ShipItemOar oar, out Transform boat, out bool syncedOverWater)
        {
            boat = null;
            syncedOverWater = false;
            if (oar == null || !_byItem.TryGetValue(oar, out var entry)) return false;
            if (entry.HolderNetId == 0 || entry.HolderNetId == SessionGateway.LocalNetId()) return false;
            if (entry.HeldSample != null)
                boat = entry.HeldSample.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(entry.HeldSample.BoatIndex) : null;
            else if (entry.RemotePose != null)
                boat = entry.RemotePose.Frame == CoordFrame.Boat ? BoatLocator.FindByIndex(entry.RemotePose.BoatIndex) : null;
            else if (entry.LastFrame == CoordFrame.Boat)
                boat = BoatLocator.FindByIndex(entry.LastBoatIndex);
            else
                boat = oar.currentActualBoat;
            syncedOverWater = _remoteOarOverWater.TryGetValue(oar, out bool over) ? over : oar.amount >= 0.5f;
            return true;
        }

        internal ShipItemOar FindOar(int id, int prefabIndex)
        {
            var entry = HostLookup(id, prefabIndex);
            if (entry == null) { RefreshItems(force: true); entry = HostLookup(id, prefabIndex); }
            return entry?.Item as ShipItemOar;
        }
    }
}
