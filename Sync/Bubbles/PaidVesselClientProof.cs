using System;
using SailwindCoop.Net;
using W = SailwindCoop.Net.PaidVesselProofWire;

namespace SailwindCoop.Sync
{
    // One prospective body, not a local lease. Only the Unity handover path
    // supplies these instance witnesses after native apply and physical readback.
    internal sealed class PaidVesselClientProof
    {
        internal readonly W.Offer Offer;
        private object _hull, _rigidbody;
        private int _installedFrame;
        private long _installedTick;
        private long _checkpointTick;
        internal bool HasAppliedBody => _rigidbody != null;

        internal PaidVesselClientProof(W.Offer offer)
        {
            if (offer?.Valid != true) throw new ArgumentException("A verified paid offer is required.");
            Offer = offer;
        }

        internal bool TryBodyApplied(ScopedLease active, object hull, object rigidbody, int frame, long tick, W.Body readback,
            out BubbleControlEnvelopeMsg evidence)
        {
            evidence = null;
            if (!active.Equals(Offer.Cut.Lease) || HasAppliedBody || hull == null || rigidbody == null ||
                frame < 0 || tick < Offer.FirstTick || tick == long.MaxValue || !Offer.Canonical.Same(readback)) return false;
            evidence = W.PackBodyApplied(Offer.Cut, tick, readback);
            _hull = hull; _rigidbody = rigidbody; _installedFrame = frame; _installedTick = tick;
            return true;
        }

        internal bool Uses(ScopedLease active, object hull, object rigidbody) => active.Equals(Offer.Cut.Lease) &&
            HasAppliedBody && ReferenceEquals(_hull, hull) && ReferenceEquals(_rigidbody, rigidbody);

        internal bool TryCheckpoint(ScopedLease active, object hull, object rigidbody, int frame, long tick, W.Body readback,
            VesselCheckpointDto sample, out BubbleControlEnvelopeMsg evidence)
        {
            evidence = null;
            if (!Uses(active, hull, rigidbody) || frame <= _installedFrame || tick <= _installedTick ||
                tick <= _checkpointTick || tick == long.MaxValue || !Offer.Canonical.Same(readback) ||
                sample?.Damage == null || sample.Generation != active.Generation || sample.BoatIndex != active.Boat ||
                sample.VesselId != active.Vessel || sample.Damage.HullDamage != readback.Damage ||
                sample.Damage.WaterLevel != readback.Water) return false;
            evidence = W.PackCheckpoint(Offer.Cut, tick, sample);
            _checkpointTick = tick;
            return true;
        }
    }
}
