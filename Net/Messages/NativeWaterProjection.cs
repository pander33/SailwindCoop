using System;
using System.Collections.Generic;

namespace SailwindCoop.Net
{
    // Pure commit/projection rule. No Unity mutation or transport side effects
    // are allowed while preparing a proposal.
    internal static class NativeWaterProjection
    {
        internal readonly struct Scope
        {
            internal readonly ulong World;
            internal readonly uint Bubble, Epoch, Leader;

            internal Scope(ulong world, uint bubble, uint epoch, uint leader)
            { World = world; Bubble = bubble; Epoch = epoch; Leader = leader; }

            internal bool Matches(Scope other) => World != 0 && Bubble != 0 && Epoch != 0 && Leader != 0 &&
                World == other.World && Bubble == other.Bubble && Epoch == other.Epoch && Leader == other.Leader;
        }

        internal readonly struct Endpoint
        {
            internal readonly uint Instance, Revision;
            internal readonly int Prefab;
            internal readonly float Water;

            internal Endpoint(uint instance, int prefab, uint revision, float water)
            { Instance = instance; Prefab = prefab; Revision = revision; Water = water; }

            internal bool Valid => Instance != 0 && Prefab >= 0 && Revision != 0 &&
                Finite(Water) && Water >= 0f;
            internal bool Matches(Endpoint other) => Instance == other.Instance && Prefab == other.Prefab &&
                Revision == other.Revision && Water == other.Water;
            internal Endpoint Advance(float water) => new Endpoint(Instance, Prefab, Revision + 1, water);
        }

        internal readonly struct Proposal
        {
            internal readonly Scope Authority;
            internal readonly uint Actor, Operation;
            internal readonly Endpoint Source, Target;
            internal readonly float Capacity;
            internal readonly float? Heat;

            internal Proposal(Scope authority, uint actor, uint operation, Endpoint source, Endpoint target,
                float capacity, float? heat)
            { Authority = authority; Actor = actor; Operation = operation; Source = source; Target = target;
              Capacity = capacity; Heat = heat; }
        }

        internal readonly struct Commit
        {
            internal readonly Proposal Intent;
            internal readonly Endpoint Source, Target;
            internal readonly float? Heat;
            internal Commit(Proposal intent, Endpoint source, Endpoint target, float? heat)
            { Intent = intent; Source = source; Target = target; Heat = heat; }
        }

        // Non-simulators have no paired ACK obligation and may never materialize
        // both ends. Retain at most the newest pending after-image per identity
        // and scope; an absent old bottle must not block a visible kettle.
        internal sealed class ObserverInbox
        {
            private const int MaxEndpoints = 256;
            private readonly List<NativeWaterCommitWire.Detached> _endpoints = new List<NativeWaterCommitWire.Detached>();

            internal void Enqueue(Commit commit)
            {
                var origin = commit.Intent;
                Enqueue(new NativeWaterCommitWire.Detached(origin.Authority, origin.Actor, origin.Operation,
                    commit.Source, target: false, heat: null));
                Enqueue(new NativeWaterCommitWire.Detached(origin.Authority, origin.Actor, origin.Operation,
                    commit.Target, target: true, heat: commit.Heat));
            }

            internal void Enqueue(NativeWaterCommitWire.Detached after)
            {
                for (int i = 0; i < _endpoints.Count; i++)
                {
                    var earlier = _endpoints[i];
                    if (earlier.After.Instance != after.After.Instance || earlier.After.Prefab != after.After.Prefab ||
                        !earlier.Authority.Matches(after.Authority)) continue;
                    if (earlier.After.Revision >= after.After.Revision) return;
                    _endpoints.RemoveAt(i);
                    break;
                }
                if (_endpoints.Count >= MaxEndpoints) _endpoints.RemoveAt(0);
                _endpoints.Add(after);
            }

            internal void Drain(Scope current, Func<NativeWaterCommitWire.Detached, bool> apply)
            {
                for (int i = 0; i < _endpoints.Count;)
                {
                    var after = _endpoints[i];
                    if (!after.Authority.Matches(current) || apply(after)) _endpoints.RemoveAt(i);
                    else i++;
                }
            }

            internal void Clear() => _endpoints.Clear();
        }

        // A simulator awaiting the full pair still owns the immediate
        // presentation of an item in its own hand or belt. Local catch-up
        // never reports the missing pair as observed.
        internal static bool ProjectForSimulator(Commit commit, Func<Commit, bool> applyPair, Action<Commit> catchUpOwn)
        {
            if (applyPair(commit)) return true;
            catchUpOwn(commit);
            return false;
        }

        internal static void ProjectOwnEndpoints<T>(Commit commit, T context, Func<T, Endpoint, bool> heldOrBelted,
            Action<T, NativeWaterCommitWire.Detached> apply)
        {
            var p = commit.Intent;
            if (heldOrBelted(context, commit.Source))
                apply(context, new NativeWaterCommitWire.Detached(p.Authority, p.Actor, p.Operation,
                    commit.Source, target: false, heat: null));
            if (heldOrBelted(context, commit.Target))
                apply(context, new NativeWaterCommitWire.Detached(p.Authority, p.Actor, p.Operation,
                    commit.Target, target: true, heat: commit.Heat));
        }

        internal enum ReceiptProjection : byte { Wait, Preserve, Apply }

        internal static ReceiptProjection ProjectEndpoint(uint revision, uint afterRevision, bool matches, bool placementPending)
        {
            // A newer accepted semantic state must never be rolled back, even
            // when its water/heat are different from this committed receipt.
            if (revision > afterRevision || (revision == afterRevision && matches))
                return ReceiptProjection.Preserve;
            return placementPending ? ReceiptProjection.Wait : ReceiptProjection.Apply;
        }

        internal static bool TryProjectPair(ReceiptProjection source, ReceiptProjection target) =>
            source != ReceiptProjection.Wait && target != ReceiptProjection.Wait;

        // ItemStateGate orders placement and metadata too. A holder-report echo
        // can advance that gate without installing any authoritative liquid.
        internal struct ReceiptWitness
        {
            private uint _applied, _withoutScalars, _received;

            private uint AppliedAt(uint gate) =>
                gate == _withoutScalars ? _applied : Math.Max(_applied, gate);

            internal void ObserveWithoutScalars(uint previousGate, uint revision)
            {
                _applied = AppliedAt(previousGate);
                _withoutScalars = revision;
            }

            internal void ObserveScalars(uint revision)
            {
                _applied = Math.Max(_applied, revision);
                if (revision >= _withoutScalars) _withoutScalars = 0;
            }

            internal ReceiptProjection Select(uint gate, uint afterRevision, bool matches, bool placementPending) =>
                _received != 0 && _received >= afterRevision
                    ? ReceiptProjection.Preserve
                    : ProjectEndpoint(AppliedAt(gate), afterRevision, matches, placementPending);

            internal void ObserveReceipt(uint revision)
            {
                ObserveScalars(revision);
                _received = Math.Max(_received, revision);
            }
        }

        // For an already validated local entry, the active simulator can
        // witness its own creation through the server-backed Dedicated ledger.
        internal static bool AcceptCanonicalEndpoint(bool peerKnown, bool simulator, bool serverLive, bool serverVerifiedPair = false) =>
            peerKnown || (simulator && (serverLive || serverVerifiedPair));

        // The server calls under its world ordering fence and with the current
        // live records, after transfer/presence/custody and catalogue checks.
        internal static bool TryCommit(Proposal proposal, Scope current, Endpoint source, Endpoint target,
            float catalogCapacity, bool handoverPending, out Commit accepted)
        {
            accepted = default;
            if (handoverPending || !proposal.Authority.Matches(current) || proposal.Actor == 0 ||
                proposal.Operation == 0 || !source.Valid || !target.Valid || source.Instance == target.Instance ||
                source.Revision == uint.MaxValue || target.Revision == uint.MaxValue ||
                !proposal.Source.Matches(source) || !proposal.Target.Matches(target) ||
                !Finite(catalogCapacity) || catalogCapacity <= 0f || proposal.Capacity != catalogCapacity ||
                (proposal.Heat.HasValue && !Finite(proposal.Heat.Value)))
                return false;

            // Native behavior floors the free space, not the available liquid.
            // Do not repair previously overfilled vessels as a side effect.
            float moved = Math.Min(source.Water, Math.Max(0f, (float)Math.Floor(catalogCapacity - target.Water)));
            float sourceAfter = source.Water - moved, targetAfter = target.Water + moved;
            float? heatAfter = proposal.Heat.HasValue
                ? (float?)(proposal.Heat.Value - proposal.Heat.Value * (moved / catalogCapacity)) : null;
            // Keep a strict revision even for a no-op, fencing delayed writes
            // from the same actor without affecting placement.
            accepted = new Commit(proposal, source.Advance(sourceAfter), target.Advance(targetAfter), heatAfter);
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
