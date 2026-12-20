using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal sealed partial class BilgePumpSync
    {
        private readonly StockPumpLegacyHistory _legacyHistory = new StockPumpLegacyHistory();
        private readonly List<BilgePump> _stalePortable = new List<BilgePump>();
        private readonly List<BilgePump> _stockProbe = new List<BilgePump>(8);
        private readonly Dictionary<ushort, int> _stockProbeFrames = new Dictionary<ushort, int>();

        internal void NotePortableHull(ushort boat)
        {
            _legacyHistory.ObserveMovable(boat);
        }

        // A new guest must not run native Update on a fixed handle whose
        // physical effort cannot safely be credited by the older host.
        internal bool CanUseLegacyFixedPump(BilgePump handle)
        {
            if (handle == null) return true;
            for (var t = handle.transform; t != null; t = t.parent)
            {
                ushort boat = BoatLocator.IndexOf(t);
                if (boat == BoatLocator.NoBoat || BoatLocator.FindByIndex(boat) != t) continue;
                if (_legacyHistory.HasSeenMovable(boat)) return false;
                return LegacyPumpMapSafe(boat, ResolveHull(boat, t));
            }
            return true;
        }

        private bool LegacyPumpMapSafe(ushort boat, Hull hull)
        {
            if (hull == null || hull.Boat == null || _legacyHistory.HasSeenMovable(boat)) return false;
            if (ItemSync.Instance?.HasKemyPumpOnBoat(boat) == true)
            {
                NotePortableHull(boat);
                return false;
            }
            if (_stockProbeFrames.TryGetValue(boat, out int frame) && frame == Time.frameCount) return true;
            _stockProbe.Clear();
            hull.Boat.GetComponentsInChildren(true, _stockProbe);
            // Old peers cache the raw traversal. Presence alone invalidates
            // our proof of their ordering; we cannot infer a moved pump's old
            // ordinal from the new local hierarchy, even if it is now last.
            bool exact = _stockProbe.Count == hull.Pumps.Length;
            for (int i = 0; exact && i < _stockProbe.Count; ++i)
                exact = _stockProbe[i] == hull.Pumps[i].Handle;
            _stockProbe.Clear();
            if (!exact) NotePortableHull(boat);
            else _stockProbeFrames[boat] = Time.frameCount;
            return exact;
        }

        private bool PeerUsesFixedPumpMap(NetPeer peer, bool host)
            => KemyFurnitureProtocol.CanExchange(host ? _net.FeaturesOf(peer) : _net.HostModFeatures);

        private bool TryPortableKey(ShipItem item, BilgePump handle, out PortablePumpTarget target,
            out Vector3 axis, out float sign)
        {
            target = default; axis = Vector3.up; sign = 1f;
            if (!KemyPortableBilgePump.TryPlacement(item, handle, out _, out ushort boat, out axis, out sign) ||
                ShipyardSync.Suspended(boat) || ItemSync.Instance == null ||
                !ItemSync.Instance.TryKemyPumpPlacement(item, boat, out target)) return false;
            NotePortableHull(boat);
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
                // The old batch's rotation/audio belongs to its old installation.
                if (!existing.Target.Valid) return null;
                DestroyPumpAudio(existing);
            }
            var bound = new Pump { Handle = handle, BoatIndex = key.Boat, Index = PortablePumpTarget.Marker,
                PortableItem = item, Target = key, Axis = axis, Sign = sign };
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
                (_net.Role == Role.Client && !KemyFurnitureProtocol.CanExchange(_net.HostModFeatures)) ||
                !TryPortableKey(item, handle, out var key, out var axis, out var sign)) return;
            var pump = BindPortable(item, handle, key, axis, sign);
            if (pump == null) return;
            float effort = Mathf.Min(input * Time.deltaTime, PortablePumpTarget.MaxEffort);
            float rotation = Degrees(handle, effort);
            if (!PortablePumpTarget.ValidStroke(rotation, effort)) return;
            pump.OutRotation = Mathf.Min(pump.OutRotation + rotation, PortablePumpTarget.MaxDegrees);
            if (_net.Role == Role.Client)
                pump.OutEffort = Mathf.Min(pump.OutEffort + effort, PortablePumpTarget.MaxEffort);
        }

        private void SendPortable(PortablePumpTarget key, float degrees, float effort, NetPeer except = null)
        {
            if (!key.Valid || !PortablePumpTarget.ValidStroke(degrees, effort) ||
                KemyFurnitureProtocol.LocalFeature == ModFeatures.None ||
                (_net.Role == Role.Client && !KemyFurnitureProtocol.CanExchange(_net.HostModFeatures))) return;
            _net.SendMod(new PumpStrokeMsg
            {
                BoatIndex = key.Boat, Generation = key.Generation, PumpIndex = PortablePumpTarget.Marker,
                PortableTarget = key, Rotation = degrees, Effort = effort,
            }, ModFeatures.KemyFurnitureInteractions, DeliveryMethod.ReliableOrdered, except);
        }

        private void ReceivePortable(PumpStrokeMsg msg, NetPeer peer, bool host)
        {
            var target = msg.PortableTarget;
            if (!KemyPortableBilgePump.Ready || !target.Valid || _net.ReceivingUnreliable ||
                CoopBehaviour.Instance?.WorldGameplayPaused == true ||
                !PeerUsesFixedPumpMap(peer, host) || (host && !_net.HasReadyPeerFeature(peer, ModFeatures.KemyFurnitureInteractions)) ||
                !PortablePumpTarget.ValidStroke(msg.Rotation, msg.Effort) ||
                (host ? msg.Effort <= 0f : msg.Effort != 0f)) return;
            var item = ItemSync.Instance?.FindSharedItem(target.Item, PortablePumpTarget.Prefab);
            var handle = KemyPortableBilgePump.Handle(item);
            if (handle == null || !TryPortableKey(item, handle, out var current, out var axis, out var sign) ||
                !target.IsSame(current)) return;

            var pump = BindPortable(item, handle, current, axis, sign);
            if (pump == null) return;
            if (!host)
            {
                pump.GuestMotion.Add(msg.Rotation);
                return;
            }

            // Execute while the same canonical installation is present, not
            // on a later tick after pickup/replacement. A guest reports work;
            // this host derives both its physical drain and rendered travel.
            var damage = handle.damage;
            if (damage == null || damage.sunk ||
                !BoatLocator.FindBoats().Contains(BoatLocator.FindByIndex(current.Boat)) ||
                !PortablePumpTarget.TryCanonicalDrain(damage.waterLevel, msg.Effort, handle.drainRate, out float water)) return;
            float degrees = Degrees(handle, msg.Effort);
            if (degrees <= 0f) return;
            damage.waterLevel = water;
            pump.InRotation = Mathf.Min(pump.InRotation + degrees, PortablePumpTarget.MaxDegrees);
            SendPortable(current, degrees, 0f, peer);
        }
    }
}
