using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    internal enum ScopedAuthorityOp : ushort
    {
        JoinBegin = 200,
        JoinFence = 201,
        JoinApplied = 202,
        LiveGranted = 203,
        Resnapshot = 204,
        LeasePrepare = 205,
        LeaseReady = 206,
        LeaseGranted = 207,
        JoinRefresh = 212,
    }

    // One authenticated connection and immutable bootstrap cut. The routing
    // bubble/epoch belongs to the advertised fence, not this visibility key.
    internal readonly struct ScopedJoinKey : IEquatable<ScopedJoinKey>
    {
        internal readonly Guid Run;
        internal readonly uint Session, Subscription;
        internal readonly ulong WorldEpoch, OpId;
        internal readonly long Tick;
        internal readonly uint DomainRevision;

        internal ScopedJoinKey(Guid run, uint session, uint subscription, ulong epoch,
            long tick, ulong opId, uint domainRevision)
        {
            Run = run; Session = session; Subscription = subscription; WorldEpoch = epoch;
            Tick = tick; OpId = opId; DomainRevision = domainRevision;
        }

        internal bool IsValid => Run != Guid.Empty && Session != 0 && Subscription != 0 &&
            WorldEpoch != 0 && Tick >= 0;

        public bool Equals(ScopedJoinKey x) => Run == x.Run && Session == x.Session &&
            Subscription == x.Subscription && WorldEpoch == x.WorldEpoch && Tick == x.Tick &&
            OpId == x.OpId && DomainRevision == x.DomainRevision;
        public override bool Equals(object obj) => obj is ScopedJoinKey x && Equals(x);
        public override int GetHashCode() => Run.GetHashCode() ^ Session.GetHashCode() ^ Subscription.GetHashCode();

        internal void Write(NetDataWriter w)
        {
            BubbleWire.PutGuid(w, Run); w.Put(Session); w.Put(Subscription); w.Put(WorldEpoch);
            w.Put(Tick); w.Put(OpId); w.Put(DomainRevision);
        }
        internal static ScopedJoinKey Read(NetDataReader r) => new ScopedJoinKey(BubbleWire.ReadGuid(r),
            r.GetUInt(), r.GetUInt(), r.GetULong(), r.GetLong(), r.GetULong(), r.GetUInt());
    }

    internal readonly struct ScopedJoinFence : IEquatable<ScopedJoinFence>
    {
        internal readonly ScopedJoinKey Key;
        internal readonly uint Bubble, Epoch, Interactive, Market, Bulk;

        internal ScopedJoinFence(ScopedJoinKey key, uint bubble, uint epoch, uint interactive, uint market, uint bulk)
        {
            Key = key; Bubble = bubble; Epoch = epoch; Interactive = interactive; Market = market; Bulk = bulk;
        }

        internal bool IsValid => Key.IsValid && Bubble != 0u && Epoch != 0u &&
            Interactive != 0u && Market != 0u && Bulk != 0u &&
            Interactive != Market && Interactive != Bulk && Market != Bulk;

        internal bool MatchesSpawn(uint bubble, uint epoch, uint[] seqs) => bubble == Bubble &&
            epoch == Epoch && seqs != null && seqs.Length == 3 &&
            seqs[0] == Interactive && seqs[1] == Market && seqs[2] == Bulk;

        public bool Equals(ScopedJoinFence x) => Key.Equals(x.Key) && Bubble == x.Bubble && Epoch == x.Epoch &&
            Interactive == x.Interactive && Market == x.Market && Bulk == x.Bulk;
        public override bool Equals(object obj) => obj is ScopedJoinFence x && Equals(x);
        public override int GetHashCode() => Key.GetHashCode() ^ Epoch.GetHashCode();

        internal void Write(NetDataWriter w)
        {
            Key.Write(w); w.Put(Bubble); w.Put(Epoch); w.Put(Interactive); w.Put(Market); w.Put(Bulk);
        }
        internal static ScopedJoinFence Read(NetDataReader r) => new ScopedJoinFence(ScopedJoinKey.Read(r),
            r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetUInt());
    }

    // The full lease and signed-in recipient are bound by the immutable Run/Join
    // scope; an offer is not interchangeable with another vessel incarnation.
    internal readonly struct ScopedLease : IEquatable<ScopedLease>
    {
        internal readonly ScopedJoinKey Holder;
        internal readonly Guid Vessel;
        internal readonly uint Transfer, Generation, Bubble, Epoch;
        internal readonly ushort Boat;
        internal readonly long SampleTick;

        internal ScopedLease(ScopedJoinKey holder, Guid vessel, ushort boat, uint generation,
            uint bubble, uint epoch, uint transfer, long sampleTick)
        {
            Holder = holder; Vessel = vessel; Boat = boat; Generation = generation;
            Bubble = bubble; Epoch = epoch; Transfer = transfer; SampleTick = sampleTick;
        }

        internal bool IsValid => Holder.IsValid && Vessel != Guid.Empty && Boat != 0 && Boat != ushort.MaxValue &&
            Generation != 0u && Bubble != 0u && Epoch != 0u && Transfer != 0u && SampleTick >= 0;
        internal bool MatchesSnapshot(VesselHandoverSnapshotMsg snap) => snap != null && Boat == snap.BoatIndex &&
            Transfer == snap.HandoverId && Generation == snap.Generation && Epoch == snap.NewEpoch && SampleTick == snap.Tick;

        public bool Equals(ScopedLease x) => Holder.Equals(x.Holder) && Vessel == x.Vessel &&
            Boat == x.Boat && Transfer == x.Transfer && Generation == x.Generation && Bubble == x.Bubble &&
            Epoch == x.Epoch && SampleTick == x.SampleTick;
        public override bool Equals(object obj) => obj is ScopedLease x && Equals(x);
        public override int GetHashCode() => Holder.GetHashCode() ^ Transfer.GetHashCode();

        internal void Write(NetDataWriter w)
        {
            Holder.Write(w); BubbleWire.PutGuid(w, Vessel); w.Put(Boat); w.Put(Generation);
            w.Put(Bubble); w.Put(Epoch); w.Put(Transfer); w.Put(SampleTick);
        }
        internal static ScopedLease Read(NetDataReader r)
        {
            var holder = ScopedJoinKey.Read(r);
            Guid vessel = BubbleWire.ReadGuid(r);
            return new ScopedLease(holder, vessel, r.GetUShort(), r.GetUInt(),
                r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetLong());
        }
    }

    internal static class ScopedAuthorityWire
    {
        internal const int KeyBytes = 52, FenceBytes = KeyBytes + 20, LeaseBytes = KeyBytes + 42;
        internal const int MaxQueuedMessages = 4096;
        internal const int MaxQueuedBytes = 8 * 1024 * 1024;

        internal static bool IsScoped(ushort op) =>
            (op >= (ushort)ScopedAuthorityOp.JoinBegin && op <= (ushort)ScopedAuthorityOp.LeaseGranted) ||
            op == (ushort)ScopedAuthorityOp.JoinRefresh;
        internal static bool FromClient(ushort op) => op == (ushort)ScopedAuthorityOp.JoinApplied ||
            op == (ushort)ScopedAuthorityOp.LeaseReady;

        internal static BubbleControlEnvelopeMsg Key(ScopedAuthorityOp op, ScopedJoinKey key) => Pack(op, key.Write);
        internal static BubbleControlEnvelopeMsg Fence(ScopedAuthorityOp op, ScopedJoinFence fence) => Pack(op, fence.Write);
        internal static BubbleControlEnvelopeMsg Lease(ScopedAuthorityOp op, ScopedLease lease) => Pack(op, lease.Write);

        internal static bool TryKey(BubbleControlEnvelopeMsg env, out ScopedJoinKey key)
        {
            key = default;
            if (!TryReader(env, KeyBytes, out var r)) return false;
            key = ScopedJoinKey.Read(r);
            return key.IsValid && r.EndOfData;
        }

        internal static bool TryFence(BubbleControlEnvelopeMsg env, out ScopedJoinFence fence)
        {
            fence = default;
            if (!TryReader(env, FenceBytes, out var r)) return false;
            fence = ScopedJoinFence.Read(r);
            return fence.IsValid && r.EndOfData;
        }

        internal static bool TryLease(BubbleControlEnvelopeMsg env, out ScopedLease lease)
        {
            lease = default;
            if (!TryReader(env, LeaseBytes, out var r)) return false;
            lease = ScopedLease.Read(r);
            return lease.IsValid && r.EndOfData;
        }

        private static BubbleControlEnvelopeMsg Pack(ScopedAuthorityOp op, Action<NetDataWriter> write)
        {
            var writer = new NetDataWriter();
            write(writer);
            return new BubbleControlEnvelopeMsg { SubType = (ushort)op, Payload = writer.CopyData() };
        }

        private static bool TryReader(BubbleControlEnvelopeMsg env, int len, out NetDataReader reader)
        {
            reader = null;
            if (env?.Payload == null || env.Payload.Length != len) return false;
            reader = new NetDataReader(env.Payload, 0, len);
            return true;
        }

        internal static bool AllowedBeforeLive(MsgType type)
        {
            switch (type)
            {
                case MsgType.HelloExt:
                case MsgType.SecureStart:
                case MsgType.ModSyncResult:
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
#endif
                case MsgType.TemplateRequest:
                case MsgType.SpawnSelect:
                case MsgType.ClientBootstrapReady:
                case MsgType.TimeSync:
                case MsgType.Disconnect:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool WithinMailbox(int count, int bytes, int packetBytes, int limit) =>
            count < Math.Min(limit, MaxQueuedMessages) && packetBytes >= 0 && bytes >= 0 &&
            packetBytes <= MaxQueuedBytes - bytes;
    }
}
