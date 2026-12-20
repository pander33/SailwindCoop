using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Storage supplies this marker from its one committed vessel after-image. It is
    // not a receipt, a second ledger, a cached lease, or a request to perform work.
    internal readonly struct PaidVesselServiceMarker
    {
        internal readonly Guid Vessel;
        internal readonly ulong WorldEpoch, PaidOp, MaterializationRevision;
        internal readonly uint Generation;

        internal PaidVesselServiceMarker(Guid vessel, ulong worldEpoch, uint generation, ulong paidOp, ulong revision)
        {
            Vessel = vessel; WorldEpoch = worldEpoch; Generation = generation; PaidOp = paidOp; MaterializationRevision = revision;
        }

        internal bool Same(PaidVesselServiceMarker other) => Vessel == other.Vessel && WorldEpoch == other.WorldEpoch &&
            Generation == other.Generation && PaidOp == other.PaidOp && MaterializationRevision == other.MaterializationRevision;

        internal bool IsValid => Vessel != Guid.Empty && WorldEpoch != 0 && Generation > 1 && PaidOp != 0 && MaterializationRevision != 0;
    }

    // Snapshot of the CURRENT paid components, never the damage/water from an old
    // payment receipt. Equal revisions must have equal values. Copied arrays pin
    // appearance even when the owner of the source buffer later edits it.
    internal sealed class PaidVesselBodyCut
    {
        internal readonly ulong Revision;
        internal readonly float HullDamage, WaterLevel;
        private readonly int[] _colors;

        internal PaidVesselBodyCut(ulong revision, int[] colors, float damage, float water)
        {
            if (revision == 0 || !ShipyardOrderWire.ValidColors(colors) || !WorldServerHost.IsFinite(damage) ||
                !WorldServerHost.IsFinite(water) || damage < 0f || water < 0f)
                throw new ArgumentException("Invalid paid vessel materialization.");
            Revision = revision; HullDamage = damage; WaterLevel = water; _colors = (int[])colors.Clone();
        }

        internal bool Matches(ulong revision, int[] colors, float damage, float water) =>
            Revision == revision && ShipyardOrderWire.SameColors(_colors, colors) && HullDamage == damage && WaterLevel == water;

        internal int[] CopyColors() => (int[])_colors.Clone();

        internal bool Same(PaidVesselBodyCut other) => other != null && Matches(other.Revision, other._colors, other.HullDamage, other.WaterLevel);
    }

    internal enum PaidVesselStage { WaitingForHolder, AwaitingBody, AwaitingCheckpoint, NeedsSnapshot, Parked, ReadyForService }
    internal enum PaidVesselRetry { None, ResendSameCut, RequestFreshCut, Park }

    // One instance per canonical paid marker, owned by a single world writer.
    // Reconstruct from the marker after restart: never persist an offered token,
    // a ready holder, a retry counter, a client body reference, or a producer tick.
    internal sealed class PaidVesselReadiness
    {
        internal const long RetryMs = 1000;
        internal const int MaxResends = 2, MaxCutsPerRoute = 2;
        internal readonly PaidVesselServiceMarker Marker;
        private readonly Guid _run;
        private ScopedLease _route;
        private Guid _token;
        private PaidVesselBodyCut _body;
        private int _cutCount, _resends;
        private long _sendAt, _minTick;
        internal PaidVesselStage Stage { get; private set; }
        private PaidVesselProofWire.Offer _wireOffer;
        private long _wireBodyTick, _wireCheckpointTick;

        internal PaidVesselReadiness(PaidVesselServiceMarker marker, Guid run)
        {
            if (!marker.IsValid || run == Guid.Empty) throw new ArgumentException("Invalid paid vessel fence.");
            Marker = marker; _run = run;
        }

        // Called only for a currently authenticated, separately qualified candidate.
        // minProducerTick is from THIS producer's clock; a predecessor's Final or
        // lease.SampleTick is from a different clock and is not a valid floor.
        internal bool TryOffer(ScopedLease route, PaidVesselBodyCut current, long minProducerTick, long now, out Guid cutToken)
        {
            cutToken = Guid.Empty;
            if ((Stage != PaidVesselStage.WaitingForHolder && Stage != PaidVesselStage.NeedsSnapshot && Stage != PaidVesselStage.Parked) ||
                !route.IsValid || route.Holder.Run != _run || route.Holder.WorldEpoch != Marker.WorldEpoch ||
                route.Vessel != Marker.Vessel || route.Generation != Marker.Generation || now < 0 || minProducerTick <= 0 ||
                current == null || current.Revision < Marker.MaterializationRevision ||
                (_body != null && (current.Revision < _body.Revision || (current.Revision == _body.Revision && !current.Same(_body)))))
                return false;

            bool sameRoute = _route.Equals(route);
            if (sameRoute && _cutCount >= MaxCutsPerRoute) return false;
            _cutCount = sameRoute ? _cutCount + 1 : 1;
            _body = current; _route = route; _minTick = minProducerTick; _resends = 0; _sendAt = now;
            cutToken = _token = Guid.NewGuid();
            Stage = PaidVesselStage.AwaitingBody;
            return true;
        }

        internal bool TryOfferWire(ScopedLease route, PaidVesselProofWire.Body actual, long now, out PaidVesselProofWire.Offer offered)
        {
            offered = null;
            if (actual == null) return false;
            var colors = actual.CopyColors();
            if (_wireOffer != null && _wireOffer.Cut.Lease.Equals(route))
            {
                if (!Matches(route, _wireOffer.Cut.Token) || !_wireOffer.Canonical.Same(actual)) return false;
                offered = _wireOffer;
                return true; // Exact replay, no token/clock renewal.
            }
            if (_token != Guid.Empty && !_route.Equals(route)) Retire(_route, _token);
            ulong revision = _body?.Revision ?? Marker.MaterializationRevision;
            if (_body != null && !_body.Matches(revision, colors, actual.Damage, actual.Water))
            {
                if (revision == ulong.MaxValue) return false;
                revision++;
            }
            // A handover snapshot tick is not the new producer's clock.
            // The token binds the route; require a positive first sample and
            // an independently advancing producer tick after BodyApplied.
            const long minimumTick = 1;
            var body = new PaidVesselBodyCut(revision, colors, actual.Damage, actual.Water);
            if (!TryOffer(route, body, minimumTick, now, out var token)) return false;
            _wireBodyTick = _wireCheckpointTick = 0;
            offered = _wireOffer = new PaidVesselProofWire.Offer(
                new PaidVesselProofWire.Cut(route, token, Marker.PaidOp, revision), minimumTick, actual);
            return true;
        }

        internal bool MatchesWireCut(PaidVesselProofWire.Cut cut) =>
            _wireOffer != null && _wireOffer.Cut.Same(cut) && Matches(cut.Lease, cut.Token);
        internal bool MayAcceptWireBody(long tick) =>
            _wireOffer != null && tick >= _wireOffer.FirstTick && (_wireBodyTick == 0 || _wireBodyTick == tick);
        internal void NoteWireBody(long tick) { _wireBodyTick = tick; }
        internal bool MayAcceptWireCheckpoint(long tick) => _wireBodyTick != 0 && tick > _wireBodyTick && _wireCheckpointTick == 0;
        internal void NoteWireCheckpoint(long tick) { _wireCheckpointTick = tick; }
        internal bool IsSameAcceptedWireCheckpoint(long tick) => _wireCheckpointTick != 0 && tick == _wireCheckpointTick;

        // Stage is for diagnostics. Admission must bind the current durable
        // paid marker and live lease instead of reading ReadyForService alone.
        internal bool IsReadyFor(PaidVesselServiceMarker current, ScopedLease route) =>
            Stage == PaidVesselStage.ReadyForService && route.Equals(_route) && Marker.Same(current);

        private bool Matches(ScopedLease route, Guid token) => token != Guid.Empty && token == _token && route.Equals(_route);

        // Only the future BodyApplied receive path may call this, after normal
        // sender binding and reading back the actual installed Unity body at cut.
        internal bool BodyApplied(ScopedLease route, Guid token, ulong paidOp, PaidVesselBodyCut installed)
        {
            if ((Stage != PaidVesselStage.AwaitingBody && Stage != PaidVesselStage.AwaitingCheckpoint) || !Matches(route, token) ||
                paidOp != Marker.PaidOp || !_body.Same(installed)) return false;
            Stage = PaidVesselStage.AwaitingCheckpoint;
            return true;
        }

        internal bool MayAcceptCheckpoint(ScopedLease route, Guid token, long producerTick, VesselRecord current,
            ulong currentRevision, VesselCheckpointDto sample) =>
            Stage == PaidVesselStage.AwaitingCheckpoint && Matches(route, token) && producerTick >= _minTick &&
            current != null && sample?.Damage != null && current.VesselId == Marker.Vessel && sample.VesselId == Marker.Vessel &&
            current.BoatIndex == route.Boat && sample.BoatIndex == route.Boat && sample.Generation == Marker.Generation &&
            current.Generation == Marker.Generation && _body.Matches(currentRevision, current.HullColors, current.HullDamage, current.WaterLevel) &&
            sample.Damage.HullDamage == _body.HullDamage && sample.Damage.WaterLevel == _body.WaterLevel;

        // This transition requires a receipt minted at the end of the actual
        // authoritative checkpoint apply, not a combination of booleans from ingress.
        internal bool ObserveCheckpoint(WorldServerHost.PaidCheckpointApplied proof)
        {
            if (proof == null || Stage != PaidVesselStage.AwaitingCheckpoint || proof.Owner != this ||
                !Matches(proof.Route, proof.Token) || proof.Tick < _minTick) return false;
            _cutCount = 0; // A resolved incident must not spend a later genuine replacement's recovery budget.
            Stage = PaidVesselStage.ReadyForService;
            return true;
        }

        // Loss or replacement retires just this exact attempt. Keeping the last
        // route and canonical component revision prevents reconnect churn from
        // buying an unbounded same-route retry budget or rolling back fresh damage.
        internal bool Retire(ScopedLease route, Guid token)
        {
            if (!Matches(route, token)) return false;
            _token = Guid.Empty; Stage = PaidVesselStage.WaitingForHolder;
            return true;
        }

        internal void LostAuthoritativeRoute(ScopedLease route) { if (_route.Equals(route) && _token != Guid.Empty) Retire(route, _token); }

        internal PaidVesselRetry Poll(long now)
        {
            if ((Stage != PaidVesselStage.AwaitingBody && Stage != PaidVesselStage.AwaitingCheckpoint) ||
                now < _sendAt || now - _sendAt < RetryMs) return PaidVesselRetry.None;
            _sendAt = now;
            if (_resends < MaxResends) { ++_resends; return PaidVesselRetry.ResendSameCut; }
            _token = Guid.Empty;
            if (_cutCount < MaxCutsPerRoute) { Stage = PaidVesselStage.NeedsSnapshot; return PaidVesselRetry.RequestFreshCut; }
            Stage = PaidVesselStage.Parked;
            return PaidVesselRetry.Park;
        }
    }
}
