using System;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Bounded messages in the negotiated D5 lane. The requester names the
    // observed item, not a row number. Only the current scoped simulator can
    // witness that same contact. No client chooses a resulting placement.
    internal static class NativeWallWire
    {
        private const int IntentLength = 2 + ScopedAuthorityWire.KeyBytes + 16 + NativeWallFacts.Length;
        // A newly bought item need not have existed at join. Its lifecycle
        // must come from the current authoritative hand, never from a default
        // value or a match by local prefab. Queries carry no pose or write.
        private const int HandLength = 2 + ScopedAuthorityWire.KeyBytes + 16 + 2 + 7 * 4;

        internal static BubbleControlEnvelopeMsg Hand(bool reply, ScopedJoinKey actor, NativeWallBasis b)
        {
            if (!ValidHand(reply, actor, b)) throw new ArgumentException("Invalid wall hand identity.");
            var w = NativeLampSocketWire.Start(reply ? NativeSocketPacketKind.WallHandIdentity : NativeSocketPacketKind.WallHandQuery);
            actor.Write(w); BubbleWire.PutGuid(w, b.Vessel); w.Put(b.Boat); w.Put(b.Generation);
            w.Put(b.Bubble); w.Put(b.Epoch); w.Put(b.Item); w.Put(b.Prefab); w.Put(b.Revision); w.Put(b.Lifecycle);
            return NativeLampSocketWire.Finish(w);
        }

        internal static bool TryHand(BubbleControlEnvelopeMsg env, bool reply, out ScopedJoinKey actor, out NativeWallBasis b)
        {
            actor = default; b = default;
            if (!NativeLampSocketWire.TryRead(env, reply ? NativeSocketPacketKind.WallHandIdentity :
                NativeSocketPacketKind.WallHandQuery, HandLength, HandLength, out var r)) return false;
            actor = ScopedJoinKey.Read(r);
            b = new NativeWallBasis(actor.Session, actor.WorldEpoch, BubbleWire.ReadGuid(r), r.GetUShort(),
                r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetInt(), r.GetInt(), r.GetUInt(), r.GetUInt());
            return r.EndOfData && ValidHand(reply, actor, b);
        }

        private static bool ValidHand(bool reply, ScopedJoinKey actor, NativeWallBasis b) =>
            actor.IsValid && b.Session == actor.Session && b.World == actor.WorldEpoch &&
            (reply ? b.IsValid : b.Lifecycle == 0 && b.HasIdentity);

        private const int ProbeLength = 2 + ScopedAuthorityWire.LeaseBytes + 4 + 16 + NativeWallFacts.Length;

        internal static BubbleControlEnvelopeMsg Intent(ScopedJoinKey actor, Guid request, NativeWallChange change)
        {
            if (!actor.IsValid || request == Guid.Empty || actor.Session != change.Basis.Session ||
                actor.WorldEpoch != change.Basis.World) throw new ArgumentException("Invalid wall intent.");
            var writer = NativeLampSocketWire.Start(NativeSocketPacketKind.WallIntent);
            actor.Write(writer);
            BubbleWire.PutGuid(writer, request);
            writer.Put(NativeWallFacts.Encode(change));
            return NativeLampSocketWire.Finish(writer);
        }

        internal static bool TryIntent(BubbleControlEnvelopeMsg env, out ScopedJoinKey actor, out Guid request,
            out NativeWallChange change)
        {
            actor = default; request = Guid.Empty; change = default;
            if (!NativeLampSocketWire.TryRead(env, NativeSocketPacketKind.WallIntent, IntentLength, IntentLength, out var r))
                return false;
            actor = ScopedJoinKey.Read(r);
            request = BubbleWire.ReadGuid(r);
            return request != Guid.Empty && actor.IsValid && ReadChange(r, out change) &&
                actor.Session == change.Basis.Session && actor.WorldEpoch == change.Basis.World;
        }

        internal static BubbleControlEnvelopeMsg Evidence(bool probe, ScopedLease lease, uint actor, Guid request,
            NativeWallChange change)
        {
            if (!ValidScope(lease, actor, request, change.Basis)) throw new ArgumentException("Invalid wall proof.");
            var w = NativeLampSocketWire.Start(probe ? NativeSocketPacketKind.WallProbe : NativeSocketPacketKind.WallWitness);
            lease.Write(w); w.Put(actor); BubbleWire.PutGuid(w, request);
            w.Put(NativeWallFacts.Encode(change));
            return NativeLampSocketWire.Finish(w);
        }

        internal static bool TryEvidence(BubbleControlEnvelopeMsg env, bool probe, out ScopedLease lease,
            out uint actor, out Guid request, out NativeWallChange change)
        {
            lease = default; actor = 0; request = Guid.Empty; change = default;
            if (!NativeLampSocketWire.TryRead(env, probe ? NativeSocketPacketKind.WallProbe : NativeSocketPacketKind.WallWitness,
                ProbeLength, ProbeLength, out var r)) return false;
            lease = ScopedLease.Read(r); actor = r.GetUInt(); request = BubbleWire.ReadGuid(r);
            return ReadChange(r, out change) && ValidScope(lease, actor, request, change.Basis);
        }

        private static bool ReadChange(NetDataReader r, out NativeWallChange change)
        {
            var bytes = new byte[NativeWallFacts.Length];
            r.GetBytes(bytes, bytes.Length);
            return NativeWallFacts.TryDecode(bytes, out change) && r.EndOfData;
        }

        private static bool ValidScope(ScopedLease lease, uint actor, Guid request, NativeWallBasis b) =>
            lease.IsValid && actor != 0 && request != Guid.Empty && b.World == lease.Holder.WorldEpoch &&
            b.Vessel == lease.Vessel && b.Boat == lease.Boat && b.Generation == lease.Generation &&
            b.Bubble == lease.Bubble && b.Epoch == lease.Epoch;
    }
}
