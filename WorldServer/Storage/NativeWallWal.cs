using System;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // The exact scoped facts are also the retry receipt. Live session and
    // lease checks run on both sides of the predecessor checkpoint. Replay
    // reads only the confirmed facts and stable world/actor/item identities.
    internal sealed class NativeWallWal : IWalRecordHandler
    {
        private readonly WalTransactionService _tx;
        internal NativeWallWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.NativeWallV1;

        internal bool TryCommit(Guid actor, Guid request, long utcMs, NativeWallBasis verified,
            NativeWallChange change, Func<bool> sealAndRevalidate, out OperationReceiptMsg receipt)
        {
            receipt = null;
            lock (_tx.SyncRoot)
            {
                var db = _tx.Database;
                if (!db.RequiresNativeWalls || actor == Guid.Empty || request == Guid.Empty || utcMs <= 0 ||
                    db.WorldEpoch != change.Basis.World || !verified.Matches(change.Basis) ||
                    _tx.Wal?.CanWriteDurableFeature(WalJournal.RequiredFeatureFor(OpKind)) != true ||
                    !NativeWallFacts.IsValid(change)) return false;
                byte[] facts = NativeWallFacts.Encode(change);
                if (_tx.Receipts.TryGet(actor, request, utcMs, out var prior))
                    return prior.OpKind == (ushort)OpKind && NativeWallFacts.Equal(prior.ResultPayload, facts) &&
                        _tx.TryGetCachedReceiptLocked(actor, request, utcMs, out receipt);
                uint item = (uint)change.Basis.Item;
                if (!db.Items.TryGetValue(item, out var current) || current == null ||
                    !NativeWallPlacementPlanner.TryPlan(db, actor, verified, change, current.NativeWall, out _) ||
                    sealAndRevalidate?.Invoke() != true ||
                    !db.Items.TryGetValue(item, out current) || current == null ||
                    !NativeWallPlacementPlanner.TryPlan(db, actor, verified, change, current.NativeWall, out var plan))
                    return false;
                plan.Next.LastTickUtcMs = utcMs;
                receipt = _tx.CommitExternalTransaction(OpKind, actor, request, utcMs, facts, facts,
                    _ => db.NativeLampSocketOwnership.ApplyWall(db, plan.Next));
                return true;
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            var db = _tx.Database;
            if (!db.RequiresNativeWalls || record.PlayerId == Guid.Empty || record.ClientRequestGuid == Guid.Empty ||
                record.UtcMs <= 0 || !NativeWallFacts.TryDecode(record.Facts, out var change) ||
                !NativeWallFacts.Equal(record.Facts, record.Receipt) ||
                !db.Items.TryGetValue((uint)change.Basis.Item, out var prior) || prior == null ||
                !NativeWallPlacementPlanner.TryReplay(db, record.PlayerId, change, prior.NativeWall, out var plan))
                throw new InvalidDataException("Invalid or incompatible required native wall WAL operation.");
            plan.Next.LastTickUtcMs = record.UtcMs;
            db.NativeLampSocketOwnership.ApplyWall(db, plan.Next);
        }
    }

    internal static class NativeWallFacts
    {
        internal const int Length = 3 + 8 + 8 + 16 + 2 + 7 * 4 + 7 * 4;
        internal static bool IsValid(NativeWallChange change) =>
            change.Basis.IsValid && change.Pose.IsValid && change.Frame == NativeWallFrame.VesselWalkColV1 &&
            (change.Action == NativeWallAction.Place || change.Action == NativeWallAction.Detach);

        internal static byte[] Encode(NativeWallChange change)
        {
            if (!IsValid(change)) throw new ArgumentException("Invalid wall change.");
            var b = change.Basis;
            var p = change.Pose.Position;
            var q = change.Pose.Rotation;
            using (var stream = new MemoryStream(Length))
            using (var w = new BinaryWriter(stream))
            {
                w.Write((byte)1); w.Write((byte)change.Action); w.Write((byte)change.Frame);
                w.Write(b.Session); w.Write(b.World); w.Write(b.Vessel.ToByteArray()); w.Write(b.Boat);
                w.Write(b.Generation); w.Write(b.Bubble); w.Write(b.Epoch);
                w.Write(b.Item); w.Write(b.Prefab); w.Write(b.Revision); w.Write(b.Lifecycle);
                w.Write(p.x); w.Write(p.y); w.Write(p.z);
                w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w);
                return stream.ToArray();
            }
        }

        internal static bool TryDecode(byte[] wire, out NativeWallChange change)
        {
            change = default;
            if (wire == null || wire.Length != Length || wire[0] != 1) return false;
            using (var r = new BinaryReader(new MemoryStream(wire, false)))
            {
                r.ReadByte();
                var action = (NativeWallAction)r.ReadByte();
                var frame = (NativeWallFrame)r.ReadByte();
                var basis = new NativeWallBasis(r.ReadUInt64(), r.ReadUInt64(), new Guid(r.ReadBytes(16)), r.ReadUInt16(),
                    r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadUInt32(), r.ReadUInt32());
                var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                var rot = new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                change = new NativeWallChange(action, frame, basis, new NativeWallHullPose(pos, rot));
                return IsValid(change);
            }
        }

        internal static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != Length || b.Length != Length) return false;
            for (int i = 0; i < Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
