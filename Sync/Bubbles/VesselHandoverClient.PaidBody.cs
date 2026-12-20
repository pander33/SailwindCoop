using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class VesselHandoverClient
    {
        private bool PaidBodyStillCurrent(PendingTakeover item, Transform boat, Rigidbody body)
        {
            if (item.Paid == null || !item.ScopedOffer.HasValue || boat == null || body == null || _boats == null) return false;
            var lease = item.ScopedOffer.Value;
            return _authority.IsBubbleLeader && MatchesScopedRoute(lease) &&
                item.Paid.Uses(lease, boat, body) && _boats.GetBoatByIndex(lease.Boat) == boat &&
                _bubbles != null && _bubbles.TryGetKnownVesselState(lease.Boat, out var state) &&
                state.VesselId == lease.Vessel && state.Generation == lease.Generation &&
                ShipyardSync.TryReadStagedPaidBody(item.Paid.Offer, boat, body, out _);
        }

        // Called only after real ApplyTakeover(staged:true), canonical scoped
        // manifest/deck validation and a pinned kinematic Unity body.
        private void TickStagedPaidProof(PendingTakeover item, Transform boat, Rigidbody body, ScopedLease route, long tick)
        {
            if (!MatchesScopedRoute(route) || !_authority.IsBubbleLeader || !route.Equals(item.Paid.Offer.Cut.Lease) ||
                !CoordSpace.Ready || CoordSpace.ShiftingThisFrame || GameState.waitingForShift || tick < item.Paid.Offer.FirstTick)
                return;
            var flow = item.Paid;
            if (!flow.HasAppliedBody)
            {
                if (ShipyardSync.TryApplyStagedPaidBody(flow.Offer, boat, body, out var installed) &&
                    flow.TryBodyApplied(route, boat, body, Time.frameCount, tick, installed, out var applied))
                {
                    item.Send(applied, DeliveryMethod.ReliableOrdered);
                    Plugin.Logger?.LogInfo("[PaidVesselFixture] BodyApplied boat=" + route.Boat +
                        " generation=" + route.Generation + " op=" + flow.Offer.Cut.PaidOp + " tick=" + tick);
                }
                return;
            }

            if (!PaidBodyStillCurrent(item, boat, body) || !ShipyardSync.TryReadStagedPaidBody(flow.Offer, boat, body, out var seen))
                return;
            BubbleClientController.CaptureBoatSubsystems(boat, out var ropes, out float rudder, out bool locked,
                out var anchor, out var damage);
            // During provisional handover the rigidbody is kinematic and the
            // mooring links are not recreated until Grant. Retain the checked
            // canonical continuation for those fields, not fabricated zeros.
            var snap = item.Snapshot;
            if (snap?.Anchor == null || anchor == null) return;
            anchor.Held = snap.Anchor.Held;
            var sample = new VesselCheckpointDto
            {
                VesselId = route.Vessel, BoatIndex = route.Boat, Generation = route.Generation,
                RealPos = CoordSpace.LocalToReal(body.transform.position), Rot = body.transform.rotation,
                LinearVel = snap.LinearVel, AngularVel = snap.AngularVel, Moorings = snap.Moorings,
                RopeLengths = ropes, RudderInput = rudder, WheelLocked = locked, Anchor = anchor, Damage = damage,
            };
            if (!flow.TryCheckpoint(route, boat, body, Time.frameCount, tick, seen, sample, out var checkpoint)) return;
            item.CommitSent = true;
            item.LastPaidCheckpoint = checkpoint;
            item.Send(checkpoint, DeliveryMethod.ReliableOrdered);
            Plugin.Logger?.LogInfo("[PaidVesselFixture] Body checkpoint sent boat=" + route.Boat + " tick=" + tick);
        }
    }
}
