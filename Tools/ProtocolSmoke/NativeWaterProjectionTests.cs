using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class NativeWaterProjectionTests
    {
        private static void CheckReceiptProjection(List<string> failures)
        {
            var newer = NativeWaterProjection.ProjectEndpoint(5, 3, matches: false, placementPending: true);
            var lagging = NativeWaterProjection.ProjectEndpoint(2, 3, matches: false, placementPending: false);
            var pending = NativeWaterProjection.ProjectEndpoint(2, 3, matches: false, placementPending: true);
            var sameWaterButDifferentHeat = NativeWaterProjection.ProjectEndpoint(3, 3, matches: false, placementPending: false);
            var duplicate = NativeWaterProjection.ProjectEndpoint(3, 3, matches: true, placementPending: true);
            if (newer != NativeWaterProjection.ReceiptProjection.Preserve ||
                lagging != NativeWaterProjection.ReceiptProjection.Apply ||
                sameWaterButDifferentHeat != NativeWaterProjection.ReceiptProjection.Apply ||
                duplicate != NativeWaterProjection.ReceiptProjection.Preserve ||
                !NativeWaterProjection.TryProjectPair(newer, lagging) ||
                !NativeWaterProjection.TryProjectPair(lagging, newer) ||
                !NativeWaterProjection.TryProjectPair(newer, newer) ||
                NativeWaterProjection.TryProjectPair(newer, pending) ||
                NativeWaterProjection.TryProjectPair(lagging, pending))
                failures.Add("Native water after-image must preserve newer state and drain superseded pairs without projecting any unready side.");

            var witness = new NativeWaterProjection.ReceiptWitness();
            witness.ObserveWithoutScalars(previousGate: 2, revision: 4); // own hand report echoed; only metadata applied
            witness.ObserveWithoutScalars(previousGate: 4, revision: 5);
            if (witness.Select(5, 3, matches: false, placementPending: false) != NativeWaterProjection.ReceiptProjection.Apply ||
                witness.Select(5, 3, matches: false, placementPending: true) != NativeWaterProjection.ReceiptProjection.Wait)
                failures.Add("Metadata-only hand echo must not supersede a later-installed liquid receipt.");
            witness.ObserveReceipt(3);
            if (witness.Select(5, 3, matches: false, placementPending: false) != NativeWaterProjection.ReceiptProjection.Preserve ||
                witness.Select(5, 4, matches: false, placementPending: false) != NativeWaterProjection.ReceiptProjection.Apply)
                failures.Add("Same receipt must not undo newer native spill/heat; different missing receipt must still apply.");
            witness.ObserveScalars(5);
            if (witness.Select(5, 4, matches: false, placementPending: true) != NativeWaterProjection.ReceiptProjection.Preserve)
                failures.Add("A genuinely projected newer native state must supersede an older receipt.");
        }

        internal static void Run(List<string> failures)
        {
            if (!NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: true) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: false) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: false, serverLive: true) ||
                !NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: true, serverLive: false, serverVerifiedPair: true) ||
                NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: false, simulator: false, serverLive: false, serverVerifiedPair: true) ||
                !NativeWaterProjection.AcceptCanonicalEndpoint(peerKnown: true, simulator: false, serverLive: false))
                failures.Add("Native water endpoint authority does not distinguish confirmed simulator-authored items from unpublished ones.");
            CheckReceiptProjection(failures);
            var soupDetails = new ItemDetails { RecipeKind = 1, Water = 4f, Energy = 6f, UncookedEnergy = 1f };
            var teaDetails = new ItemDetails { RecipeKind = 2, Water = 4f, TeaAmount = 1f };
            if (!soupDetails.HasFiniteRecipeFields() || !teaDetails.HasFiniteRecipeFields())
                failures.Add("Native water and item persistence disagreed on a valid recipe.");
            soupDetails.Protein = float.PositiveInfinity;
            teaDetails.CookedTeaAmount = float.NaN;
            if (soupDetails.HasFiniteRecipeFields() || teaDetails.HasFiniteRecipeFields() ||
                new ItemDetails { RecipeKind = 3, Water = 1f }.HasFiniteRecipeFields())
                failures.Add("Persistence preconditions can select a recipe with invalid fields or unknown layout.");
            var scope = new NativeWaterProjection.Scope(100, 2, 8, 41);
            var source = new NativeWaterProjection.Endpoint(5, 200, 12, 4f);
            var target = new NativeWaterProjection.Endpoint(6, 201, 60, 9f);
            var plan = new NativeWaterProjection.Proposal(scope, 43, 7, source, target, 10f, 0.75f);
            if (!NativeWaterProjection.TryCommit(plan, scope, source, target, 10f, false, out var first) ||
                first.Source.Water != 3f || first.Target.Water != 10f ||
                Math.Abs(first.Heat.GetValueOrDefault() - 0.675f) > 0.00001f)
                failures.Add("Native water 9/10 refill lost conservation or native kettle cooling");
            var wrongAuthority = new NativeWaterProjection.Scope(100, 2, 9, 41);
            if (!new NativeWaterCommitWire.Detached(scope, 43, 7, first.Target, true, first.Heat).Matches(first) ||
                !new NativeWaterCommitWire.Detached(scope, 43, 7, first.Source, false, null).Matches(first) ||
                new NativeWaterCommitWire.Detached(scope, 43, 7, first.Source, true, first.Heat).Matches(first) ||
                new NativeWaterCommitWire.Detached(wrongAuthority, 43, 7, first.Target, true, first.Heat).Matches(first) ||
                new NativeWaterCommitWire.Detached(scope, 44, 7, first.Target, true, first.Heat).Matches(first) ||
                new NativeWaterCommitWire.Detached(scope, 43, 8, first.Target, true, first.Heat).Matches(first) ||
                new NativeWaterCommitWire.Detached(scope, 43, 7, first.Target, true, .5f).Matches(first) ||
                new NativeWaterCommitWire.Detached(scope, 43, 7, first.Target.Advance(first.Target.Water), true, first.Heat).Matches(first))
                failures.Add("Independent native water receipt may retire only its exact paired scope, operation and after-image.");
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
