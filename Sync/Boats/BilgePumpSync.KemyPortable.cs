using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal sealed partial class BilgePumpSync
    {
        private readonly List<BilgePump> _stalePortable = new List<BilgePump>();

        private bool TryPortableKey(ShipItem item, BilgePump handle, out PortablePumpTarget target,
            out Vector3 axis, out float sign)
        {
            target = default; axis = Vector3.up; sign = 1f;
            if (!KemyPortableBilgePump.TryPlacement(item, handle, out _, out ushort boat, out axis, out sign) ||
                ShipyardSync.Suspended(boat) || ItemSync.Instance == null ||
                !ItemSync.Instance.TryKemyPumpPlacement(item, boat, out target)) return false;
            return true;
        }

        private bool SamePortablePlacement(Pump pump)
        {
            if (pump.Handle == null || pump.PortableItem == null ||
                KemyPortableBilgePump.Handle(pump.PortableItem) != pump.Handle ||
                !TryPortableKey(pump.PortableItem, pump.Handle, out var key, out var axis, out var sign)) return false;
            return key.IsSame(pump.Target) && axis.Equals(pump.Axis) && sign == pump.Sign;
        }

        private Pump BindPortable(ShipItem item, BilgePump handle, PortablePumpTarget key, Vector3 axis, float sign)
        {
            if (_bindings.TryGetValue(handle, out var existing))
            {
                if (existing.PortableItem == item && existing.Target.IsSame(key) &&
                    existing.Axis.Equals(axis) && existing.Sign == sign) return existing;
                if (!existing.Target.Valid) return null;
                DestroyPumpAudio(existing);
            }
            var bound = new Pump
            {
                Handle = handle,
                BoatIndex = key.Boat,
                Index = PortablePumpTarget.Marker,
                PortableItem = item,
                Target = key,
                Axis = axis,
                Sign = sign,
            };
            _bindings[handle] = bound;
            return bound;
        }

        private static float Degrees(BilgePump handle, float effort)
        {
            if (!KemyPortableBilgePump.Finite(handle.rotationSpeed) || handle.rotationSpeed <= 0 || handle.damage == null)
                return 0f;
            float multiplier = handle.damage.waterLevel > 0f ? .75f : 2.25f;
            float rotation = effort * 1.4f * handle.rotationSpeed * multiplier;
            return KemyPortableBilgePump.Finite(rotation) ? Mathf.Min(rotation, PortablePumpTarget.MaxDegrees) : 0f;
        }

        private void RecordPortable(BilgePump handle, ShipItem item, float input)
        {
            if (!KemyPortableBilgePump.Finite(input) || input > 50f ||
                CoopBehaviour.Instance?.WorldGameplayPaused == true ||
                !TryPortableKey(item, handle, out var key, out var axis, out var sign)) return;
            bool simulates = SessionGateway.SimulatesBoat(key.Boat);
            if (!simulates && !SessionGateway.HasRemoteModFeature(ModFeatures.KemyFurnitureInteractions)) return;
            var pump = BindPortable(item, handle, key, axis, sign);
            if (pump == null) return;
            float effort = Mathf.Min(input * Time.deltaTime, PortablePumpTarget.MaxEffort);
            float rotation = Degrees(handle, effort);
            if (!PortablePumpTarget.ValidStroke(rotation, effort)) return;
            pump.OutRotation = Mathf.Min(pump.OutRotation + rotation, PortablePumpTarget.MaxDegrees);
            if (!simulates)
                pump.OutEffort = Mathf.Min(pump.OutEffort + effort, PortablePumpTarget.MaxEffort);
        }

        private void SendPortable(PortablePumpTarget key, float degrees, float effort)
        {
            if (!key.Valid || !PortablePumpTarget.ValidStroke(degrees, effort) ||
                KemyFurnitureProtocol.LocalFeature == ModFeatures.None) return;
            SessionGateway.SendMod(new PumpStrokeMsg
            {
                BoatIndex = key.Boat,
                Generation = key.Generation,
                PumpIndex = PortablePumpTarget.Marker,
                PortableTarget = key,
                Rotation = degrees,
                Effort = effort,
            }, ModFeatures.KemyFurnitureInteractions, DeliveryMethod.ReliableOrdered);
        }

        private void ReceivePortable(PumpStrokeMsg msg, NetPeer peer)
        {
            var target = msg.PortableTarget;
            if (!KemyPortableBilgePump.Ready || !target.Valid ||
                CoopBehaviour.Instance?.WorldGameplayPaused == true ||
                !PortablePumpTarget.ValidStroke(msg.Rotation, msg.Effort)) return;

            bool simulates = SessionGateway.SimulatesBoat(target.Boat);
            if (simulates ? (SessionGateway.SenderNetId() == 0 || msg.Effort <= 0f)
                          : (!SessionGateway.IsFromServer(peer) || msg.Effort != 0f))
                return;

            var item = ItemSync.Instance?.FindSharedKemyItem(target.Item, PortablePumpTarget.Prefab);
            var handle = KemyPortableBilgePump.Handle(item);
            if (handle == null || !TryPortableKey(item, handle, out var current, out var axis, out var sign) ||
                !target.IsSame(current)) return;

            var pump = BindPortable(item, handle, current, axis, sign);
            if (pump == null) return;
            if (!simulates)
            {
                if (!IsLocallyHeld(handle)) pump.GuestMotion.Add(msg.Rotation);
                return;
            }

            var damage = handle.damage;
            if (damage == null || damage.sunk ||
                !BoatLocator.FindBoats().Contains(BoatLocator.FindByIndex(current.Boat)) ||
                !PortablePumpTarget.TryCanonicalDrain(damage.waterLevel, msg.Effort, handle.drainRate, out float water)) return;
            float degrees = Degrees(handle, msg.Effort);
            if (degrees <= 0f) return;
            damage.waterLevel = water;
            if (!IsLocallyHeld(handle)) pump.HostMotion.Add(degrees);
            SessionGateway.RelayBubble(new PumpStrokeMsg
            {
                BoatIndex = current.Boat,
                Generation = current.Generation,
                PumpIndex = PortablePumpTarget.Marker,
                PortableTarget = current,
                Rotation = degrees,
                Effort = 0f,
            }, DeliveryMethod.ReliableOrdered);
        }
    }
}
