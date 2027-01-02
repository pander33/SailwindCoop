using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;
using W = SailwindCoop.Net.PaidVesselProofWire;

namespace SailwindCoop.WorldServer
{
    // Smoke-test-only transport with no real socket; a live fixture must prove
    // it used the exclusive loopback binding on LiteNetLibWorldTransport.
    internal interface IInMemoryPaidVesselFixtureTransport
    {
        bool AllowsPaidVesselFixture { get; }
    }

    public sealed partial class WorldServerHost
    {
        private readonly bool _qualifiedPaidVesselWire;

        private static bool IsPrivatePaidVesselTransport(IWorldServerTransport transport) =>
            transport is LiteNetLibWorldTransport socket && socket.IsBoundToPaidFixtureLoopback ||
            transport is IInMemoryPaidVesselFixtureTransport test && test.AllowsPaidVesselFixture;

        private void RestoreStagedPaidVesselWireFences()
        {
            // Called after replay and before binding the network callbacks.
            if (!_qualifiedPaidVesselWire || !Database.RequiresPaidVesselService) return;
            foreach (var vessel in Database.Vessels.Values)
                if (vessel.LastPaidServiceOp != 0 && !vessel.IsStored &&
                    !TryFenceCommittedPaidVessel(vessel.VesselId, out _))
                    throw new InvalidDataException("The private paid vessel fixture cannot rebuild a committed body fence.");
        }

        private bool TryPrepareStagedPaidVesselOffer(VesselRecord vessel, ScopedLease route, long now, out W.Offer offer)
        {
            offer = null;
            if (!_qualifiedPaidVesselWire || vessel.LastPaidServiceOp == 0) return true;
            lock (WalTx.SyncRoot)
            {
                if (!TryFenceCommittedPaidVessel(vessel.VesselId, out var owner) || IsPaused ||
                    now < vessel.SuppressPoseUpdatesUntilLogicMs || !ShipyardOrderWire.ValidColors(vessel.HullColors) ||
                    !IsFinite(vessel.HullDamage) || !IsFinite(vessel.WaterLevel) || vessel.HullDamage < 0f || vessel.WaterLevel < 0f)
                    return false;
                return owner.TryOfferWire(route, new W.Body(vessel.HullColors, vessel.HullDamage, vessel.WaterLevel), now, out offer);
            }
        }

        private bool TryHandleStagedPaidVesselPacket(WorldClientSession session, byte channel, DeliveryMethod method, ArraySegment<byte> wire)
        {
            if (!W.ClaimsEnvelope(wire)) return false;
            if (!_qualifiedPaidVesselWire || !Database.RequiresPaidVesselService || !session.ScopedGrantSent ||
                session.Stage != PeerJoinStage.Playing || method != DeliveryMethod.ReliableOrdered ||
                channel != PeerExt.InteractiveChannel || wire.Count > W.MaximumEnvelopeBytes) return true;
            var r = new NetDataReader(wire.Array, wire.Offset, wire.Offset + wire.Count);
            if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, r) is BubbleControlEnvelopeMsg message) || !r.EndOfData)
                return true;

            ScopedLease grant = default;
            bool newlyGranted = false;
            string log = null;
            lock (WalTx.SyncRoot)
            {
                WalTx.EnsureCommittedCutLocked();
                if (W.TryBodyApplied(message, out var cut, out long tick, out var readback) &&
                    _paidMaterializations.TryGetValue(cut.Lease.Vessel, out var holder) &&
                    holder.MatchesWireCut(cut) && holder.MayAcceptWireBody(tick) &&
                    ReceivePaidBodyApplied(holder, session, cut.Lease, cut.Token, cut.PaidOp,
                        new PaidVesselBodyCut(cut.Revision, readback.CopyColors(), readback.Damage, readback.Water),
                        cut.Revision, channel, method))
                {
                    holder.NoteWireBody(tick);
                    log = "[PaidVesselFixture] BodyApplied accepted boat=" + cut.Lease.Boat +
                        " generation=" + cut.Lease.Generation + " op=" + cut.PaidOp + " tick=" + tick;
                }
                else if (W.TryCheckpoint(message, out cut, out tick, out var sample) &&
                    _paidMaterializations.TryGetValue(cut.Lease.Vessel, out holder) && holder.MatchesWireCut(cut))
                {
                    if (holder.IsSameAcceptedWireCheckpoint(tick) && holder.IsReadyFor(holder.Marker, cut.Lease) &&
                        session.ScopedJoin.Equals(cut.Lease.Holder) &&
                        CanPublishScopedVessel(session, cut.Lease.Boat))
                        grant = cut.Lease; // Reissue visibility only; never apply the checkpoint twice.
                    else if (holder.MayAcceptWireCheckpoint(tick) &&
                        TryGetPaidCandidate(holder, session, cut.Lease, channel, method, out _, out _, out var pending) &&
                        TryPreservePaidCheckpointContinuation(pending?.OfferedSnapshot, sample) &&
                        PaidCheckpointApplied.TryAccept(this, holder, session, cut.Lease, cut.Token,
                            cut.Revision, channel, method, new BubbleCheckpointMsg
                            {
                                BubbleId = cut.Lease.Bubble, BubbleEpoch = cut.Lease.Epoch, Tick = tick,
                                Vessels = new[] { sample },
                            }))
                    {
                        holder.NoteWireCheckpoint(tick);
                        grant = cut.Lease;
                        newlyGranted = true;
                        // Only the first accepted checkpoint arms the fence. Re-sending a grant
                        // after activation must not close the deck again.
                        _deckAwaitingPose[grant.Boat] = grant;
                        log = "[PaidVesselFixture] Motion+Details accepted, sending LeaseGranted boat=" + grant.Boat +
                            " transfer=" + grant.Transfer + " tick=" + tick;
                    }
                }
            }

            // The grant is sequenced after both accepted checkpoint parts;
            // receipt and ordinary heartbeat paths never enter this code.
            if (log != null) EmitLog(log);
            if (grant.IsValid && !IsDraining && CanPublishScopedVessel(session, grant.Boat))
                SendScopedLeaseGrant(session, grant, announceAnchorWriter: newlyGranted);
            return true;
        }

        private static bool TryPreservePaidCheckpointContinuation(VesselHandoverSnapshotMsg snap, VesselCheckpointDto sample)
        {
            if (snap?.Damage == null || snap.Anchor == null || !ValidVesselCheckpointValues(sample) ||
                !sample.LinearVel.Equals(snap.LinearVel) || !sample.AngularVel.Equals(snap.AngularVel) ||
                !SamePaidMoorings(sample.Moorings, snap.Moorings) ||
                (sample.RealPos - snap.RealPos).sqrMagnitude > .0625f ||
                !SamePaidRotation(sample.Rot, snap.Rot, .001f)) return false;

            // This is the first advancing checkpoint from a body that was
            // deliberately held kinematic, not an ordinary physics write.
            // Apply the observed Motion and paid damage/water, preserve the
            // authoritative continuation of ungranted subsystems from the
            // exact still-current snapshot. Their later motion is granted normally.
            sample.LinearVel = snap.LinearVel; sample.AngularVel = snap.AngularVel;
            sample.RopeLengths = snap.RopeLengths; sample.RudderInput = snap.RudderInput;
            sample.WheelLocked = snap.WheelLocked; sample.Anchor = snap.Anchor;
            sample.Moorings = snap.Moorings; sample.Damage.Oakum = snap.Damage.Oakum;
            return true;
        }

        private static bool SamePaidMoorings(MooringLinkDto[] a, MooringLinkDto[] b)
        {
            if ((a?.Length ?? 0) != (b?.Length ?? 0)) return false;
            if (a == null || a.Length == 0) return true;
            var left = new NetDataWriter();
            var right = new NetDataWriter();
            for (int i = 0; i < a.Length; ++i)
            {
                if (a[i] == null || b[i] == null) return false;
                a[i].Write(left); b[i].Write(right);
            }
            return left.CopyData().SequenceEqual(right.CopyData());
        }

        private static bool SamePaidRotation(Quaternion a, Quaternion b, float tolerance)
        {
            float dot = Math.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w);
            float mag = a.x * a.x + a.y * a.y + a.z * a.z + a.w * a.w;
            return Math.Abs(dot - 1f) <= tolerance && Math.Abs(mag - 1f) <= tolerance;
        }
    }
}
