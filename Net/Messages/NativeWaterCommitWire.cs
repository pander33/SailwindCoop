using LiteNetLib.Utils;
using static SailwindCoop.Net.NativeWaterProjection;

namespace SailwindCoop.Net
{
    internal static class NativeWaterCommitWire
    {
        internal const ushort IntentSubtype = 176, ProposalSubtype = 177, CommitSubtype = 178, DetachedSubtype = 179;
        private const int IntentLength = 44, ProposalLength = 69, CommitLength = 82;

        internal readonly struct Intent
        {
            internal readonly Scope Authority;
            internal readonly uint Actor, Operation, Source, Target;
            internal readonly int SourcePrefab, TargetPrefab;

            internal Intent(Scope scope, uint actor, uint operation, uint source, int sourcePrefab, uint target, int targetPrefab)
            { Authority = scope; Actor = actor; Operation = operation; Source = source; SourcePrefab = sourcePrefab;
              Target = target; TargetPrefab = targetPrefab; }

            internal bool Valid => Authority.Matches(Authority) && Actor != 0 && Operation != 0 &&
                Source != 0 && Target != 0 && Source != Target && SourcePrefab >= 0 && TargetPrefab >= 0;
            internal bool Matches(Proposal proposal) => Authority.Matches(proposal.Authority) &&
                Actor == proposal.Actor && Operation == proposal.Operation && Source == proposal.Source.Instance &&
                SourcePrefab == proposal.Source.Prefab && Target == proposal.Target.Instance && TargetPrefab == proposal.Target.Prefab;
        }

        internal static WorldAdminEnvelopeMsg Pack(Intent i)
        {
            var w = new NetDataWriter();
            WriteScope(w, i.Authority);
            w.Put(i.Actor); w.Put(i.Operation);
            w.Put(i.Source); w.Put(i.SourcePrefab); w.Put(i.Target); w.Put(i.TargetPrefab);
            return Envelope(IntentSubtype, w);
        }

        internal static bool TryIntent(WorldAdminEnvelopeMsg e, out Intent intent)
        {
            intent = default;
            if (!Read(e, IntentSubtype, IntentLength, out var r)) return false;
            intent = new Intent(ReadScope(r), r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetInt(), r.GetUInt(), r.GetInt());
            return intent.Valid;
        }

        internal static WorldAdminEnvelopeMsg Pack(Proposal p)
        {
            var w = new NetDataWriter();
            WriteProposal(w, p);
            return Envelope(ProposalSubtype, w);
        }

        internal static bool TryProposal(WorldAdminEnvelopeMsg e, out Proposal proposal)
        {
            proposal = default;
            return Read(e, ProposalSubtype, ProposalLength, out var r) && ReadProposal(r, out proposal);
        }

        internal static WorldAdminEnvelopeMsg Pack(Commit commit)
        {
            var w = new NetDataWriter();
            WriteProposal(w, commit.Intent);
            w.Put(commit.Source.Water); w.Put(commit.Target.Water);
            WriteNullableHeat(w, commit.Heat);
            return Envelope(CommitSubtype, w);
        }

        internal static bool TryCommit(WorldAdminEnvelopeMsg e, out Commit commit)
        {
            commit = default;
            if (!Read(e, CommitSubtype, CommitLength, out var r) || !ReadProposal(r, out var p)) return false;
            float source = r.GetFloat(), target = r.GetFloat();
            if (!ReadNullableHeat(r, out var heat) || !NativeWaterProjection.TryCommit(p, p.Authority, p.Source, p.Target,
                    p.Capacity, false, out var computed) || computed.Source.Water != source ||
                    computed.Target.Water != target || computed.Heat != heat) return false;
            commit = computed;
            return true;
        }

        // A detached endpoint is an after-image of an already accepted pair,
        // never a request to modify one side independently.
        internal readonly struct Detached
        {
            internal readonly Scope Authority;
            internal readonly uint Actor, Operation;
            internal readonly Endpoint After;
            internal readonly bool Target;
            internal readonly float? Heat;
            internal Detached(Scope scope, uint actor, uint operation, Endpoint after, bool target, float? heat)
            { Authority = scope; Actor = actor; Operation = operation; After = after; Target = target; Heat = heat; }

            internal bool Matches(Commit commit) => Authority.Matches(commit.Intent.Authority) &&
                Actor == commit.Intent.Actor && Operation == commit.Intent.Operation &&
                After.Matches(Target ? commit.Target : commit.Source) &&
                Heat == (Target ? commit.Heat : null);
        }

        internal static WorldAdminEnvelopeMsg Pack(Detached d)
        {
            var w = new NetDataWriter();
            WriteScope(w, d.Authority); w.Put(d.Actor); w.Put(d.Operation);
            WriteEndpoint(w, d.After); w.Put((byte)(d.Target ? 1 : 0)); WriteNullableHeat(w, d.Heat);
            return Envelope(DetachedSubtype, w);
        }

        internal static bool TryDetached(WorldAdminEnvelopeMsg e, out Detached d)
        {
            d = default;
            if (!Read(e, DetachedSubtype, 50, out var r)) return false;
            var scope = ReadScope(r);
            uint actor = r.GetUInt(), operation = r.GetUInt();
            var endpoint = ReadEndpoint(r);
            byte target = r.GetByte();
            if (!scope.Matches(scope) || actor == 0 || operation == 0 || !endpoint.Valid || target > 1 ||
                !ReadNullableHeat(r, out var heat) || (target == 0 && heat.HasValue)) return false;
            d = new Detached(scope, actor, operation, endpoint, target == 1, heat);
            return true;
        }

        private static bool Read(WorldAdminEnvelopeMsg e, ushort subtype, int size, out NetDataReader r)
        {
            r = null;
            if (e?.SubType != subtype || e.Payload?.Length != size) return false;
            r = new NetDataReader(e.Payload);
            return true;
        }

        private static WorldAdminEnvelopeMsg Envelope(ushort subtype, NetDataWriter w) =>
            new WorldAdminEnvelopeMsg { SubType = subtype, Payload = w.CopyData() };

        private static void WriteScope(NetDataWriter w, Scope s)
        { w.Put(s.World); w.Put(s.Bubble); w.Put(s.Epoch); w.Put(s.Leader); }

        private static Scope ReadScope(NetDataReader r) => new Scope(r.GetULong(), r.GetUInt(), r.GetUInt(), r.GetUInt());

        private static void WriteEndpoint(NetDataWriter w, Endpoint e)
        { w.Put(e.Instance); w.Put(e.Prefab); w.Put(e.Revision); w.Put(e.Water); }

        private static Endpoint ReadEndpoint(NetDataReader r) =>
            new Endpoint(r.GetUInt(), r.GetInt(), r.GetUInt(), r.GetFloat());

        private static void WriteNullableHeat(NetDataWriter w, float? h)
        { w.Put((byte)(h.HasValue ? 1 : 0)); w.Put(h.GetValueOrDefault()); }

        private static bool ReadNullableHeat(NetDataReader r, out float? heat)
        {
            byte present = r.GetByte();
            float raw = r.GetFloat();
            heat = present == 1 ? (float?)raw : null;
            return present == 1 ? !float.IsNaN(raw) && !float.IsInfinity(raw) : present == 0 && raw == 0f;
        }

        private static void WriteProposal(NetDataWriter w, Proposal p)
        {
            WriteScope(w, p.Authority); w.Put(p.Actor); w.Put(p.Operation);
            WriteEndpoint(w, p.Source); WriteEndpoint(w, p.Target); w.Put(p.Capacity); WriteNullableHeat(w, p.Heat);
        }

        private static bool ReadProposal(NetDataReader r, out Proposal p)
        {
            Scope scope = ReadScope(r);
            uint actor = r.GetUInt(), operation = r.GetUInt();
            var source = ReadEndpoint(r); var target = ReadEndpoint(r);
            float capacity = r.GetFloat();
            if (!ReadNullableHeat(r, out var heat)) { p = default; return false; }
            p = new Proposal(scope, actor, operation, source, target, capacity, heat);
            // Validate shape, not catalogue/scope authority; the recipient applies those checks.
            return NativeWaterProjection.TryCommit(p, scope, source, target, capacity, false, out _);
        }
    }
}