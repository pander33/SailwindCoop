using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal enum NativeEatDrinkKind : byte { Eat = 1, Drink = 2 }

    // Only the six needs mutated by verified EatFood/Drink. Passive survival
    // and the remainder of PlayerCharacterState retain their existing owner.
    internal readonly struct ConsumeVitals
    {
        internal readonly float Food, Water, Sleep, Protein, Vitamins, Alcohol;
        internal ConsumeVitals(float food, float water, float sleep, float protein, float vitamins, float alcohol)
        { Food = food; Water = water; Sleep = sleep; Protein = protein; Vitamins = vitamins; Alcohol = alcohol; }
        private static bool InRange(float n, float min) =>
            !float.IsNaN(n) && !float.IsInfinity(n) && n >= min && n <= 100f;
        internal bool IsValid => InRange(Food, 0) && InRange(Water, 0) && InRange(Sleep, 0) &&
            InRange(Protein, .01f) && InRange(Vitamins, .01f) && InRange(Alcohol, 0);
        internal void Write(NetDataWriter w)
        { w.Put(Food); w.Put(Water); w.Put(Sleep); w.Put(Protein); w.Put(Vitamins); w.Put(Alcohol); }
        internal static ConsumeVitals Read(NetDataReader r) =>
            new ConsumeVitals(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
    }

    internal static class NativeConsumptionWire
    {
        internal const ushort Intent = 228, Result = 229, Sample = 230, PublicItem = 231, FirstCoconutPickup = 232;
        internal const int CoconutPrefab = 49;
        internal const float FreshCoconutHealth = 3f;
        private const int PickupBytes = 4 * sizeof(uint) + 7 * sizeof(float);
        internal const int IntentBytes = 1 + 16 + 3 * sizeof(ulong) + 3 * sizeof(uint) + 8 * sizeof(float);
        private const int PublicBytes = 2 * sizeof(ulong) + 2 * sizeof(uint) + sizeof(int) + 2 * sizeof(float) + 1;
        private const int ReceiptBytes = PublicBytes + 1 + 16 + sizeof(ulong) + 6 * sizeof(float);

        // A server commit is newer than any hand report built without seeing it,
        // even when that report is from the player who requested the action.
        internal static bool CanApplyHolderScalars(uint consumedRevision, uint knownRevision) =>
            consumedRevision == 0 || knownRevision >= consumedRevision;

        // Compare only scalar authority. A packet at the commit revision can
        // still acknowledge a physical Drop and carry a valid newer pose.
        internal static bool MaskReplicaScalars(uint consumedRevision, uint stateRevision,
            float currentAmount, float currentHealth, ref float amount, ref float health)
        {
            if (consumedRevision == 0 || stateRevision > consumedRevision) return false;
            amount = currentAmount;
            health = currentHealth;
            return true;
        }

        internal static void CarryPendingSpawnScalarFence(SpawnObjectMsg pending, SpawnObjectMsg next)
        {
            if (pending.InstanceId != next.InstanceId || pending.PrefabIndex != next.PrefabIndex ||
                pending.NativeConsumeRevision <= next.NativeConsumeRevision) return;
            next.NativeConsumeRevision = pending.NativeConsumeRevision;
            MaskReplicaScalars(pending.NativeConsumeRevision, next.Revision, pending.Amount, pending.Health,
                ref next.Amount, ref next.Health);
        }

        internal enum Outcome : byte { Applied = 1, Refused = 2, Uncertain = 3 }

        internal readonly struct Request
        {
            internal readonly NativeEatDrinkKind Kind;
            internal readonly Guid Id;
            internal readonly ulong Epoch, Session, ObservedOperation;
            internal readonly uint Item, Revision, Sequence;
            internal readonly float Amount, Health;
            internal readonly ConsumeVitals Basis;
            internal Request(NativeEatDrinkKind kind, Guid id, ulong epoch, ulong session, ulong observedOperation,
                uint sequence, uint item, uint revision, float amount, float health, ConsumeVitals basis)
            {
                Kind = kind; Id = id; Epoch = epoch; Session = session; ObservedOperation = observedOperation;
                Sequence = sequence; Item = item; Revision = revision; Amount = amount; Health = health; Basis = basis;
            }
            internal bool IsValid =>
                (Kind == NativeEatDrinkKind.Eat || Kind == NativeEatDrinkKind.Drink) &&
                Id != Guid.Empty && Epoch != 0 && Session != 0 &&
                Sequence != 0 && IsRequestItemReady(Item, Revision) &&
                Finite(Amount) && Finite(Health) && Basis.IsValid;

            internal byte[] Encode()
            {
                var w = new NetDataWriter();
                w.Put((byte)Kind); BubbleWire.PutGuid(w, Id);
                w.Put(Epoch); w.Put(Session); w.Put(ObservedOperation); w.Put(Sequence); w.Put(Item); w.Put(Revision);
                w.Put(Amount); w.Put(Health); Basis.Write(w);
                return w.CopyData();
            }
        }

        internal static bool IsRequestItemReady(uint item, uint revision) =>
            item > 0 && item < int.MaxValue && revision > 0 && revision < uint.MaxValue;

        internal static bool TryRequest(byte[] raw, out Request request)
        {
            request = default;
            if (raw?.Length != IntentBytes) return false;
            var r = new NetDataReader(raw);
            request = new Request((NativeEatDrinkKind)r.GetByte(), BubbleWire.ReadGuid(r), r.GetULong(), r.GetULong(),
                r.GetULong(), r.GetUInt(), r.GetUInt(), r.GetUInt(), r.GetFloat(), r.GetFloat(), ConsumeVitals.Read(r));
            return request.IsValid;
        }

        internal readonly struct ItemProjection
        {
            internal readonly ulong Epoch, Operation;
            internal readonly uint Item, Revision;
            internal readonly int Prefab;
            internal readonly float Amount, Health;
            internal readonly bool Retired;
            internal ItemProjection(ulong epoch, ulong operation, uint item, uint revision,
                int prefab, float amount, float health, bool retired)
            {
                Epoch = epoch; Operation = operation; Item = item; Revision = revision;
                Prefab = prefab; Amount = amount; Health = health; Retired = retired;
            }
            internal void Write(NetDataWriter w)
            { w.Put(Epoch); w.Put(Operation); w.Put(Item); w.Put(Revision); w.Put(Prefab); w.Put(Amount); w.Put(Health); w.Put(Retired); }
            internal static ItemProjection Read(NetDataReader r) =>
                new ItemProjection(r.GetULong(), r.GetULong(), r.GetUInt(), r.GetUInt(), r.GetInt(), r.GetFloat(), r.GetFloat(), r.GetBool());
            internal bool Valid => Epoch != 0 && Operation != 0 && Item > 0 && Item < int.MaxValue &&
                Revision > 0 && Prefab > 0 && Finite(Amount) && Finite(Health);
        }

        internal static BubbleControlEnvelopeMsg Wrap(ushort kind, byte[] payload) =>
            new BubbleControlEnvelopeMsg { SubType = kind, Payload = payload };

        internal static bool IsEnvelope(ArraySegment<byte> wire)
        {
            if (wire.Array == null || wire.Count < 2) return false;
            int at = wire.Offset;
            int kind = wire.Array[at] | wire.Array[at + 1] << 8;
            return kind >= Intent && kind <= FirstCoconutPickup;
        }

        // A leader can report a real first pickup on the same ordered lane as Eat.
        // No client-provided food values or durable placement are part of this hint.
        internal static BubbleControlEnvelopeMsg EncodeCoconutPickup(uint bubble, uint epoch, uint item,
            uint revision, Vector3 pos, Quaternion rot)
        {
            var w = new NetDataWriter();
            w.Put(bubble); w.Put(epoch); w.Put(item); w.Put(revision);
            w.PutVector3(pos); w.PutQuaternion(rot);
            return Wrap(FirstCoconutPickup, w.CopyData());
        }

        internal static bool TryCoconutPickup(byte[] raw, out uint bubble, out uint epoch, out uint item,
            out uint revision, out Vector3 pos, out Quaternion rot)
        {
            bubble = epoch = item = revision = 0;
            pos = default; rot = default;
            if (raw?.Length != PickupBytes) return false;
            var r = new NetDataReader(raw);
            bubble = r.GetUInt(); epoch = r.GetUInt(); item = r.GetUInt(); revision = r.GetUInt();
            pos = r.GetVector3(); rot = r.GetQuaternion();
            return bubble != 0 && epoch != 0 && item > 0 && item < int.MaxValue &&
                revision > 0 && revision < uint.MaxValue;
        }

        internal static BubbleControlEnvelopeMsg EncodeItem(ItemProjection row)
        {
            var w = new NetDataWriter();
            row.Write(w);
            return Wrap(PublicItem, w.CopyData());
        }

        internal static bool TryItem(byte[] raw, out ItemProjection row)
        {
            row = default;
            if (raw?.Length != PublicBytes) return false;
            row = ItemProjection.Read(new NetDataReader(raw));
            return row.Valid;
        }

        internal static BubbleControlEnvelopeMsg EncodeResult(Request request, Outcome outcome,
            ItemProjection item = default, ConsumeVitals vitals = default)
        {
            var w = new NetDataWriter();
            w.Put((byte)outcome); BubbleWire.PutGuid(w, request.Id); w.Put(request.Session);
            item.Write(w); vitals.Write(w);
            return Wrap(Result, w.CopyData());
        }

        internal static bool TryResult(byte[] raw, out Guid id, out ulong session, out Outcome outcome,
            out ItemProjection item, out ConsumeVitals vitals)
        {
            id = default; session = 0; outcome = default; item = default; vitals = default;
            if (raw?.Length != ReceiptBytes) return false;
            var r = new NetDataReader(raw);
            outcome = (Outcome)r.GetByte(); id = BubbleWire.ReadGuid(r); session = r.GetULong();
            item = ItemProjection.Read(r); vitals = ConsumeVitals.Read(r);
            return id != Guid.Empty && session != 0 && (outcome == Outcome.Applied ? item.Valid && vitals.IsValid :
                outcome == Outcome.Refused || outcome == Outcome.Uncertain);
        }

        internal static BubbleControlEnvelopeMsg EncodeSample(PlayerCharacterStateMsg state)
        {
            var w = new NetDataWriter();
            w.Put(state.ConsumeEpoch); w.Put(state.ConsumeSession);
            w.Put(state.ConsumeOperation); w.Put(state.ConsumeSequence);
            state.Serialize(w);
            return Wrap(Sample, w.CopyData());
        }

        internal static bool TrySample(byte[] raw, out PlayerCharacterStateMsg state)
        {
            state = null;
            int stampBytes = 3 * sizeof(ulong) + sizeof(uint);
            if (raw == null || raw.Length != stampBytes + PlayerCharacterStateMsg.WireBytes &&
                raw.Length != stampBytes + PlayerCharacterStateMsg.WireBytes + sizeof(ulong)) return false;
            try
            {
                var r = new NetDataReader(raw);
                ulong epoch = r.GetULong(), session = r.GetULong(), operation = r.GetULong();
                uint sequence = r.GetUInt();
                if (epoch == 0 || session == 0 || sequence == 0) return false;
                var parsed = new PlayerCharacterStateMsg();
                parsed.Deserialize(r);
                parsed.ConsumeEpoch = epoch; parsed.ConsumeSession = session;
                parsed.ConsumeOperation = operation; parsed.ConsumeSequence = sequence;
                state = parsed;
                return true;
            }
            catch (InvalidDataException) { return false; }
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }
}
