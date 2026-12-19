using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class NativeWaterProjectionTests
    {
        internal static void Run(List<string> failures)
        {
            if (!NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: true) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: false) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: false, serverLive: true) ||
                !NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: false, serverVerifiedPair: true) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: false, serverLive: false, serverVerifiedPair: true) ||
                !NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: true, simulator: false, serverLive: false))
                failures.Add("Native water endpoint authority does not distinguish confirmed simulator-authored items from unpublished ones.");
            var scope = new NativeWaterProjection.Scope(100, 2, 8, 41);
            var source = new NativeWaterProjection.Endpoint(5, 200, 12, 4f);
            var target = new NativeWaterProjection.Endpoint(6, 201, 60, 9f);
            var plan = new NativeWaterProjection.Proposal(scope, 43, 7, source, target, 10f, 0.75f);
            if (!NativeWaterProjection.TryCommit(plan, scope, source, target, 10f, false, out var first) ||
                first.Source.Water != 3f || first.Target.Water != 10f ||
                Math.Abs(first.Heat.GetValueOrDefault() - 0.675f) > 0.00001f)
                failures.Add("Native water 9/10 refill lost conservation or native kettle cooling");
            if (NativeWaterProjection.TryCommit(plan, scope, first.Source, first.Target, 10f, false, out _))
                failures.Add("Native water accepted a delayed/replayed stale pair");
            if (NativeWaterProjection.TryCommit(plan, scope, source, target, 10f, true, out _) ||
                NativeWaterProjection.TryCommit(plan, new NativeWaterProjection.Scope(100, 2, 9, 41),
                    source, target, 10f, false, out _) ||
                NativeWaterProjection.TryCommit(plan, scope, source, target, 11f, false, out _))
                failures.Add("Native water accepted a handover, stale scope, or wrong capacity");
            if (NativeWaterProjection.TryCommit(plan, scope, source.Advance(source.Water), target, 10f, false, out _) ||
                NativeWaterProjection.TryCommit(plan, scope, source, target.Advance(target.Water), 10f, false, out _))
                failures.Add("Native water accepted half of a pair after a conflicting revision");
            var intent = new NativeWaterCommitWire.Intent(scope, 43, 7, 5, 200, 6, 201);
            if (!NativeWaterCommitWire.TryIntent(NativeWaterCommitWire.Pack(intent), out var decodedIntent) ||
                !decodedIntent.Matches(plan) ||
                !NativeWaterCommitWire.TryProposal(NativeWaterCommitWire.Pack(plan), out var decodedPlan) ||
                !decodedIntent.Matches(decodedPlan) || decodedPlan.Heat != plan.Heat ||
                !NativeWaterCommitWire.TryCommit(NativeWaterCommitWire.Pack(first), out var decodedCommit) ||
                !decodedCommit.Source.Matches(first.Source) || !decodedCommit.Target.Matches(first.Target))
                failures.Add("Native water intent/proposal/commit roundtrip failed");
            var inconsistent = new NativeWaterProjection.Commit(plan, source.Advance(99f), first.Target, first.Heat);
            if (NativeWaterCommitWire.TryCommit(NativeWaterCommitWire.Pack(inconsistent), out _))
                failures.Add("Native water wire accepted an inconsistent after-image");
            var truncated = NativeWaterCommitWire.Pack(first);
            byte[] shorter = truncated.Payload;
            Array.Resize(ref shorter, shorter.Length - 1);
            truncated.Payload = shorter;
            if (NativeWaterCommitWire.TryCommit(truncated, out _))
                failures.Add("Native water wire accepted a truncated after-image");
            var noOp = new NativeWaterProjection.Proposal(scope, 43, 8, first.Source, first.Target, 10f, null);
            if (!NativeWaterProjection.TryCommit(noOp, scope, first.Source, first.Target, 10f, false, out var full) ||
                full.Source.Water != first.Source.Water || full.Target.Water != first.Target.Water ||
                full.Source.Revision <= first.Source.Revision || full.Target.Revision <= first.Target.Revision)
                failures.Add("Native water no-op lost the scalar revision fence");
        }
    }
}
