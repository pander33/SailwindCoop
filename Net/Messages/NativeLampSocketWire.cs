using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Net
{
    internal enum NativeSocketPacketKind : byte { Mode = 1, ModeAck, Witness, Snapshot, Delta, Intent, Probe, Refused, Applied, BaselineApplied,
        WallMode, WallModeAck, WallIntent, WallProbe, WallWitness, FixtureSnapshot, FixtureDelta, WallHandQuery, WallHandIdentity }
    internal enum NativeSocketDisposition : byte { Attached = 1, DetachedToHand }

    // A cold mount can legitimately wait while out of range. A detach,
    // however, retires the mount's spawn source and has to leave the fitting
    // path. Never keep a writer fenced forever behind a missing endpoint.
    internal sealed class NativeHandProjectionDeadline
    {
        private readonly Dictionary<uint, float> _expires = new Dictionary<uint, float>();
        internal const float Seconds = 8f;

        internal bool Expired(uint item, float now)
        {
            if (_expires.TryGetValue(item, out var end)) return now >= end;
            _expires.Add(item, now + Seconds);
            return false;
        }

        internal void Forget(uint item) => _expires.Remove(item);
        internal void Reset() => _expires.Clear();
    }

    internal readonly struct NativeLampSocketBinding : IEquatable<NativeLampSocketBinding>
    {
        internal readonly NativeSocketDisposition Disposition;
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly uint Generation, Item, Hook, Revision, Life, Holder;
        internal readonly int ItemPrefab, HookPrefab;
        internal const int Bytes = 51;

        internal NativeLampSocketBinding(NativeSocketDisposition disposition, Guid vessel, ushort boat, uint generation,
            uint item, int itemPrefab, uint hook, int hookPrefab, uint revision, uint life, uint holder)
        {
            Disposition = disposition; Vessel = vessel; Boat = boat; Generation = generation;
            Item = item; ItemPrefab = itemPrefab; Hook = hook; HookPrefab = hookPrefab;
            Revision = revision; Life = life; Holder = holder;
        }

        internal bool IsValid => Vessel != Guid.Empty && Boat != 0 && Boat != ushort.MaxValue && Generation != 0 &&
            Item > 0 && Item <= int.MaxValue && Hook > 0 && Hook <= int.MaxValue && Item != Hook &&
            NativeLampSocketCatalog.Matches(HookPrefab, ItemPrefab) && Revision > 1 && Life > 1 &&
            (Disposition == NativeSocketDisposition.Attached && Holder == 0 ||
             Disposition == NativeSocketDisposition.DetachedToHand && Holder != 0);

        internal void Write(NetDataWriter w)
        {
            w.Put((byte)Disposition); BubbleWire.PutGuid(w, Vessel); w.Put(Boat); w.Put(Generation);
            w.Put(Item); w.Put(ItemPrefab); w.Put(Hook); w.Put(HookPrefab);
            w.Put(Revision); w.Put(Life); w.Put(Holder);
        }

        internal static NativeLampSocketBinding Read(NetDataReader r) => new NativeLampSocketBinding(
            (NativeSocketDisposition)r.GetByte(), BubbleWire.ReadGuid(r), r.GetUShort(), r.GetUInt(),
            r.GetUInt(), r.GetInt(), r.GetUInt(), r.GetInt(), r.GetUInt(), r.GetUInt(), r.GetUInt());

        public bool Equals(NativeLampSocketBinding other) =>
            Disposition == other.Disposition && Vessel == other.Vessel && Boat == other.Boat &&
            Generation == other.Generation && Item == other.Item && ItemPrefab == other.ItemPrefab &&
            Hook == other.Hook && HookPrefab == other.HookPrefab && Revision == other.Revision &&
            Life == other.Life && Holder == other.Holder;
        public override bool Equals(object obj) => obj is NativeLampSocketBinding binding && Equals(binding);
        public override int GetHashCode() => (int)(Item ^ Revision ^ Life);
    }

    internal readonly struct NativeLampSocketIntent : IEquatable<NativeLampSocketIntent>
    {
        internal readonly ScopedJoinKey Actor;
        internal readonly Guid Request, Vessel;
        internal readonly NativeLampSocketAction Action;
        internal readonly ushort Boat;
        internal readonly uint Generation, Bubble, Epoch, Item, Hook;
        internal const int Bytes = ScopedAuthorityWire.KeyBytes + 2 * 16 + 1 + 2 + 5 * 4;

        internal NativeLampSocketIntent(ScopedJoinKey actor, Guid request, Guid vessel, NativeLampSocketAction action,
            ushort boat, uint generation, uint bubble, uint epoch, uint item, uint hook)
        {
            Actor = actor; Request = request; Vessel = vessel; Action = action; Boat = boat; Generation = generation;
            Bubble = bubble; Epoch = epoch; Item = item; Hook = hook;
        }

        internal bool IsValid => Actor.IsValid && Request != Guid.Empty && Vessel != Guid.Empty &&
            (Action == NativeLampSocketAction.AttachFromHand || Action == NativeLampSocketAction.DetachToHand) &&
            Boat > 0 && Boat < ushort.MaxValue && Generation != 0 && Bubble != 0 && Epoch != 0 &&
            Item > 0 && Item <= int.MaxValue && Hook > 0 && Hook <= int.MaxValue && Item != Hook;

        internal void Write(NetDataWriter w)
        {
            Actor.Write(w); BubbleWire.PutGuid(w, Request); BubbleWire.PutGuid(w, Vessel);
            w.Put((byte)Action); w.Put(Boat); w.Put(Generation); w.Put(Bubble); w.Put(Epoch); w.Put(Item); w.Put(Hook);
        }
        internal static NativeLampSocketIntent Read(NetDataReader r) => new NativeLampSocketIntent(ScopedJoinKey.Read(r),
            BubbleWire.ReadGuid(r), BubbleWire.ReadGuid(r), (NativeLampSocketAction)r.GetByte(), r.GetUShort(),
            r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetUInt());

        public bool Equals(NativeLampSocketIntent other) => Actor.Equals(other.Actor) && Request == other.Request &&
            Vessel == other.Vessel && Action == other.Action && Boat == other.Boat && Generation == other.Generation &&
            Bubble == other.Bubble && Epoch == other.Epoch && Item == other.Item && Hook == other.Hook;
        public override bool Equals(object obj) => obj is NativeLampSocketIntent intent && Equals(intent);
        public override int GetHashCode() => Actor.GetHashCode() ^ Request.GetHashCode();
    }

    internal static class NativeLampSocketWire
    {
        internal const ushort SubType = 208;
        internal const byte Version = 1;
        internal const int MaxRows = 32, MaxParts = 128;
        private const int ModeBytes = 3 + ScopedAuthorityWire.KeyBytes;
        private const int WitnessBytes = 2 + ScopedAuthorityWire.LeaseBytes + 4 + 16 + NativeLampSocketChange.EncodedLength;
        private const int BatchHeaderBytes = 2 + ScopedAuthorityWire.KeyBytes + 4 + 4 + 8 + 2 + 2 + 2;

        // Admission agreement is deliberately separate from the D4c feature.
        // Classic and legacy Dedicated callers must never advertise/use it.
        internal static bool MatchesCapability(HelloExtClientFeatures features)
        {
            const HelloExtClientFeatures required = HelloExtClientFeatures.NativeLampSocketsV1 |
                HelloExtClientFeatures.ScopedAuthorityV1;
            return (features & required) == required;
        }

        internal static bool IsEnvelope(BubbleControlEnvelopeMsg env) => env?.SubType == SubType;
        internal static bool IsEnvelope(ArraySegment<byte> wire) => wire.Array != null && wire.Count >= sizeof(ushort) &&
            (wire.Array[wire.Offset] | wire.Array[wire.Offset + 1] << 8) == SubType;

        internal static BubbleControlEnvelopeMsg Mode(ScopedJoinKey scope, bool confirmed, bool walls = false)
        {
            if (!scope.IsValid) throw new ArgumentException("Native socket mode needs its exact join scope.");
            var writer = Start(walls ? (confirmed ? NativeSocketPacketKind.WallModeAck : NativeSocketPacketKind.WallMode) :
                (confirmed ? NativeSocketPacketKind.ModeAck : NativeSocketPacketKind.Mode));
            writer.Put(NativeLampSocketCatalog.Version);
            scope.Write(writer);
            return Finish(writer);
        }

        internal static bool TryMode(BubbleControlEnvelopeMsg env, bool fromServer, out ScopedJoinKey scope, bool walls = false)
        {
            scope = default;
            if (!TryRead(env, walls ? (fromServer ? NativeSocketPacketKind.WallMode : NativeSocketPacketKind.WallModeAck) :
                (fromServer ? NativeSocketPacketKind.Mode : NativeSocketPacketKind.ModeAck),
                ModeBytes, ModeBytes, out var r) || r.GetByte() != NativeLampSocketCatalog.Version) return false;
            scope = ScopedJoinKey.Read(r);
            return scope.IsValid && r.EndOfData;
        }

        internal static BubbleControlEnvelopeMsg Intent(NativeLampSocketIntent intent)
        {
            if (!intent.IsValid) throw new ArgumentException("Invalid native socket intent.");
            var writer = Start(NativeSocketPacketKind.Intent);
            intent.Write(writer);
            return Finish(writer);
        }

        internal static bool TryIntent(BubbleControlEnvelopeMsg env, out NativeLampSocketIntent intent)
        {
            intent = default;
            int length = 2 + NativeLampSocketIntent.Bytes;
            if (!TryRead(env, NativeSocketPacketKind.Intent, length, length, out var r)) return false;
            intent = NativeLampSocketIntent.Read(r);
            return intent.IsValid && r.EndOfData;
        }

        internal static BubbleControlEnvelopeMsg Witness(ScopedLease lease, uint actor, Guid request,
            NativeLampSocketChange change) => WriteWitness(NativeSocketPacketKind.Witness, lease, actor, request, change);

        internal static BubbleControlEnvelopeMsg Probe(ScopedLease lease, uint actor, Guid request,
            NativeLampSocketChange change) => WriteWitness(NativeSocketPacketKind.Probe, lease, actor, request, change);

        private static BubbleControlEnvelopeMsg WriteWitness(NativeSocketPacketKind kind, ScopedLease lease, uint actor,
            Guid request, NativeLampSocketChange change)
        {
            if (!ValidWitness(lease, actor, request, change)) throw new ArgumentException("Invalid native socket witness.");
            var writer = Start(kind);
            lease.Write(writer);
            writer.Put(actor);
            BubbleWire.PutGuid(writer, request);
            writer.Put(change.Encode());
            return Finish(writer);
        }

        internal static bool TryWitness(BubbleControlEnvelopeMsg env, out ScopedLease lease, out uint actor,
            out Guid request, out NativeLampSocketChange change) =>
            ReadWitness(env, NativeSocketPacketKind.Witness, out lease, out actor, out request, out change);

        internal static bool TryProbe(BubbleControlEnvelopeMsg env, out ScopedLease lease, out uint actor,
            out Guid request, out NativeLampSocketChange change) =>
            ReadWitness(env, NativeSocketPacketKind.Probe, out lease, out actor, out request, out change);

        private static bool ReadWitness(BubbleControlEnvelopeMsg env, NativeSocketPacketKind kind, out ScopedLease lease,
            out uint actor, out Guid request, out NativeLampSocketChange change)
        {
            lease = default; actor = 0; request = Guid.Empty; change = default;
            if (!TryRead(env, kind, WitnessBytes, WitnessBytes, out var r)) return false;
            lease = ScopedLease.Read(r);
            actor = r.GetUInt();
            request = BubbleWire.ReadGuid(r);
            byte[] facts = new byte[NativeLampSocketChange.EncodedLength];
            r.GetBytes(facts, facts.Length);
            return r.EndOfData && NativeLampSocketChange.TryDecode(facts, out change) && ValidWitness(lease, actor, request, change);
        }

        private static bool ValidWitness(ScopedLease lease, uint actor, Guid request, NativeLampSocketChange change) =>
            lease.IsValid && actor != 0 && request != Guid.Empty && change.IsWellFormed &&
            change.Vessel == lease.Vessel && change.Generation == lease.Generation;

        internal static BubbleControlEnvelopeMsg Deliver(bool baseline, ScopedJoinKey recipient, uint bubble, uint epoch,
            ulong cut, ushort part, ushort parts, NativeLampSocketBinding[] rows)
        {
            if (!recipient.IsValid || bubble == 0 || epoch == 0 || cut < recipient.OpId ||
                !ValidBatch(baseline, part, parts, rows)) throw new ArgumentException("Invalid native socket delivery.");
            var writer = Start(baseline ? NativeSocketPacketKind.Snapshot : NativeSocketPacketKind.Delta);
            recipient.Write(writer);
            writer.Put(bubble); writer.Put(epoch); writer.Put(cut);
            writer.Put(part); writer.Put(parts); writer.Put((ushort)rows.Length);
            foreach (var row in rows) row.Write(writer);
            return Finish(writer);
        }

        internal static bool TryDelivery(BubbleControlEnvelopeMsg env, bool baseline, ScopedJoinKey recipient,
            uint currentBubble, uint currentEpoch, out ulong cut, out ushort part, out ushort parts,
            out NativeLampSocketBinding[] rows)
        {
            cut = 0; part = 0; parts = 0; rows = null;
            if (!recipient.IsValid || currentBubble == 0 || currentEpoch == 0 ||
                !TryRead(env, baseline ? NativeSocketPacketKind.Snapshot : NativeSocketPacketKind.Delta,
                    BatchHeaderBytes, BatchHeaderBytes + MaxRows * NativeLampSocketBinding.Bytes, out var r) ||
                !ScopedJoinKey.Read(r).Equals(recipient) || r.GetUInt() != currentBubble || r.GetUInt() != currentEpoch)
                return false;
            cut = r.GetULong();
            part = r.GetUShort(); parts = r.GetUShort();
            ushort count = r.GetUShort();
            if (cut < recipient.OpId || count > MaxRows || r.AvailableBytes != count * NativeLampSocketBinding.Bytes)
                return false;
            var incoming = new NativeLampSocketBinding[count];
            for (int i = 0; i < count; ++i) incoming[i] = NativeLampSocketBinding.Read(r);
            if (!r.EndOfData || !ValidBatch(baseline, part, parts, incoming)) return false;
            rows = incoming;
            return true;
        }

        private static bool ValidBatch(bool baseline, ushort part, ushort parts, NativeLampSocketBinding[] rows)
        {
            if (rows == null || rows.Length > MaxRows || part >= parts || parts > MaxParts ||
                (!baseline && (rows.Length != 1 || parts != 1)) ||
                (baseline && parts > 1 && rows.Length == 0)) return false;
            var seenItems = new HashSet<uint>();
            var seenHooks = new HashSet<uint>();
            foreach (var row in rows)
                if (!row.IsValid || baseline && row.Disposition != NativeSocketDisposition.Attached ||
                    !seenItems.Add(row.Item) || !seenHooks.Add(row.Hook)) return false;
            return true;
        }

        internal static BubbleControlEnvelopeMsg BaselineApplied(ScopedJoinKey recipient, uint bubble, uint epoch, ulong cut)
        {
            if (!recipient.IsValid || bubble == 0 || epoch == 0 || cut < recipient.OpId)
                throw new ArgumentException("Invalid applied lamp snapshot identity.");
            var writer = Start(NativeSocketPacketKind.BaselineApplied);
            recipient.Write(writer);
            writer.Put(bubble); writer.Put(epoch); writer.Put(cut);
            return Finish(writer);
        }

        internal static bool TryBaselineApplied(BubbleControlEnvelopeMsg env, ScopedJoinKey recipient,
            out uint bubble, out uint epoch, out ulong cut)
        {
            bubble = epoch = 0; cut = 0;
            const int length = 2 + ScopedAuthorityWire.KeyBytes + 4 + 4 + 8;
            if (!recipient.IsValid || !TryRead(env, NativeSocketPacketKind.BaselineApplied, length, length, out var r) ||
                !ScopedJoinKey.Read(r).Equals(recipient))
                return false;
            bubble = r.GetUInt(); epoch = r.GetUInt(); cut = r.GetULong();
            return bubble != 0 && epoch != 0 && cut >= recipient.OpId && r.EndOfData;
        }

        internal static BubbleControlEnvelopeMsg Outcome(ScopedJoinKey recipient, Guid request, bool applied)
        {
            if (!recipient.IsValid || request == Guid.Empty) throw new ArgumentException("Invalid native socket reply.");
            var w = Start(applied ? NativeSocketPacketKind.Applied : NativeSocketPacketKind.Refused);
            recipient.Write(w);
            BubbleWire.PutGuid(w, request);
            return Finish(w);
        }

        internal static bool TryOutcome(BubbleControlEnvelopeMsg env, ScopedJoinKey recipient, bool applied, out Guid request)
        {
            request = Guid.Empty;
            const int length = 2 + ScopedAuthorityWire.KeyBytes + 16;
            if (!recipient.IsValid || !TryRead(env, applied ? NativeSocketPacketKind.Applied : NativeSocketPacketKind.Refused,
                length, length, out var r) || !ScopedJoinKey.Read(r).Equals(recipient)) return false;
            request = BubbleWire.ReadGuid(r);
            return request != Guid.Empty && r.EndOfData;
        }

        internal static NetDataWriter Start(NativeSocketPacketKind kind)
        {
            var writer = new NetDataWriter();
            writer.Put(Version);
            writer.Put((byte)kind);
            return writer;
        }

        internal static BubbleControlEnvelopeMsg Finish(NetDataWriter writer) =>
            new BubbleControlEnvelopeMsg { SubType = SubType, Payload = writer.CopyData() };

        internal static bool TryRead(BubbleControlEnvelopeMsg env, NativeSocketPacketKind kind,
            int minLength, int maxLength, out NetDataReader reader)
        {
            reader = null;
            if (!IsEnvelope(env) || env.Payload == null || env.Payload.Length < minLength ||
                env.Payload.Length > maxLength || env.Payload[0] != Version || env.Payload[1] != (byte)kind)
                return false;
            reader = new NetDataReader(env.Payload, 0, env.Payload.Length);
            reader.GetByte(); reader.GetByte();
            return true;
        }
    }
}
