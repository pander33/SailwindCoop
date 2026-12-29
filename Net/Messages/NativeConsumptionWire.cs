using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal enum NativeEatDrinkKind : byte { Eat = 1, Drink = 2, StrangeMushroom = 3, Elixir = 4, Soup = 5, GalleySoup = 6 }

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
        internal const int MaxVanillaSoupBytes = IntentBytes + NativeSoupSlice.MaxFrames * sizeof(float);
        internal const int MaxIntentBytes = MaxVanillaSoupBytes + GalleyPotProfile.Bytes;
        private const int SampleBytes = 3 * sizeof(ulong) + sizeof(uint) + PlayerCharacterStateMsg.WireBytes;
        private const int EnvelopeHeaderBytes = sizeof(ushort) + sizeof(int);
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
            if (MaskReplicaScalars(pending.NativeConsumeRevision, next.Revision, pending.Amount, pending.Health,
                ref next.Amount, ref next.Health) && NativeSoupSlice.IsPot(next.PrefabIndex))
                NativeSoupSlice.CopyRecipe(next.Details, pending.Details);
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
            internal readonly float[] SoupFrames;
            internal readonly GalleyPotProfile Galley;
            internal bool IsSoup => Kind == NativeEatDrinkKind.Soup || Kind == NativeEatDrinkKind.GalleySoup;
            internal Request(NativeEatDrinkKind kind, Guid id, ulong epoch, ulong session, ulong observedOperation,
                uint sequence, uint item, uint revision, float amount, float health, ConsumeVitals basis, float[] soupFrames = null, GalleyPotProfile galley = default)
            {
                Kind = kind; Id = id; Epoch = epoch; Session = session; ObservedOperation = observedOperation;
                Sequence = sequence; Item = item; Revision = revision; Amount = amount; Health = health; Basis = basis; SoupFrames = soupFrames; Galley = galley;
            }
            internal bool IsValid =>
                ((Kind == NativeEatDrinkKind.Eat || Kind == NativeEatDrinkKind.Drink ||
                  Kind == NativeEatDrinkKind.StrangeMushroom || Kind == NativeEatDrinkKind.Elixir) ? SoupFrames == null :
                 IsSoup && (Kind != NativeEatDrinkKind.GalleySoup || Galley.Valid) && NativeSoupSlice.ValidFrames(SoupFrames)) &&
                Id != Guid.Empty && Epoch != 0 && Session != 0 &&
                Sequence != 0 && IsRequestItemReady(Item, Revision) &&
                Finite(Amount) && Finite(Health) && Basis.IsValid;

            internal byte[] Encode()
            {
                var w = new NetDataWriter();
                w.Put((byte)Kind); BubbleWire.PutGuid(w, Id);
                w.Put(Epoch); w.Put(Session); w.Put(ObservedOperation); w.Put(Sequence); w.Put(Item); w.Put(Revision);
                w.Put(Amount); w.Put(Health); Basis.Write(w);
                if (Kind == NativeEatDrinkKind.GalleySoup) Galley.Write(w);
                if (IsSoup)
                    foreach (float dt in SoupFrames) w.Put(dt);
                return w.CopyData();
            }
        }

        internal static bool IsRequestItemReady(uint item, uint revision) =>
            item > 0 && item < int.MaxValue && revision > 0 && revision < uint.MaxValue;

        // A Refused receipt already has a fixed-size item slot. Operation zero
        // is not a commit. Old servers leave the whole slot empty.
        internal static bool CanReconcileHand(Request request, ItemProjection hint, int prefab,
            uint tracked, uint seeded, uint gate, uint consumed) =>
            hint.Operation == 0 && hint.Epoch == request.Epoch && hint.Item == request.Item &&
            hint.Prefab == prefab && !hint.Retired && IsRequestItemReady(hint.Item, hint.Revision) &&
            hint.Health == request.Health && hint.Amount == request.Amount &&
            tracked == request.Revision && hint.Revision < tracked &&
            gate <= tracked && hint.Revision >= seeded && hint.Revision >= consumed;

        internal static bool TryRequest(byte[] raw, out Request request)
        {
            request = default;
            if (raw == null || raw.Length < IntentBytes || raw.Length > MaxIntentBytes) return false;
            bool galley = raw[0] == (byte)NativeEatDrinkKind.GalleySoup;
            bool soup = raw[0] == (byte)NativeEatDrinkKind.Soup || galley;
            if (galley && (raw.Length <= IntentBytes + GalleyPotProfile.Bytes || raw[IntentBytes] != GalleyPotProfile.Schema)) return false;
            int extra = raw.Length - IntentBytes - (galley ? GalleyPotProfile.Bytes : 0);
            if (extra > NativeSoupSlice.MaxFrames * sizeof(float)) return false;
            if (soup ? extra == 0 || extra % sizeof(float) != 0 : extra != 0) return false;
            var r = new NetDataReader(raw);
            var kind = (NativeEatDrinkKind)r.GetByte(); var id = BubbleWire.ReadGuid(r);
            ulong epoch = r.GetULong(), session = r.GetULong(), observed = r.GetULong();
            uint seq = r.GetUInt(), item = r.GetUInt(), revision = r.GetUInt(); float a = r.GetFloat(), h = r.GetFloat();
            var basis = ConsumeVitals.Read(r); var profile = default(GalleyPotProfile);
            if (galley) { r.GetByte(); profile = GalleyPotProfile.Read(r); }
            request = new Request(kind, id, epoch, session, observed, seq, item, revision, a, h, basis,
                soup ? ReadFloats(r, extra / sizeof(float)) : null, profile);
            return request.IsValid;
        }

        private static float[] ReadFloats(NetDataReader r, int n)
        {
            var a = new float[n]; for (int i = 0; i < n; ++i) a[i] = r.GetFloat(); return a;
        }

        internal readonly struct ItemProjection
        {
            internal readonly ulong Epoch, Operation;
            internal readonly uint Item, Revision;
            internal readonly int Prefab;
            internal readonly float Amount, Health;
            internal readonly bool Retired;
            internal readonly float[] SoupExtras;
            internal ItemProjection(ulong epoch, ulong operation, uint item, uint revision,
                int prefab, float amount, float health, bool retired, float[] soupExtras = null)
            {
                Epoch = epoch; Operation = operation; Item = item; Revision = revision;
                Prefab = prefab; Amount = amount; Health = health; Retired = retired; SoupExtras = soupExtras;
            }
            internal void Write(NetDataWriter w)
            { w.Put(Epoch); w.Put(Operation); w.Put(Item); w.Put(Revision); w.Put(Prefab); w.Put(Amount); w.Put(Health); w.Put(Retired); if (SoupExtras != null) foreach (float f in SoupExtras) w.Put(f); }
            internal static ItemProjection Read(NetDataReader r, bool hasSoup = false) =>
                new ItemProjection(r.GetULong(), r.GetULong(), r.GetUInt(), r.GetUInt(), r.GetInt(), r.GetFloat(), r.GetFloat(), r.GetBool(),
                    hasSoup ? ReadFloats(r, 5) : null);
            internal bool Valid => Epoch != 0 && Operation != 0 && Item > 0 && Item < int.MaxValue &&
                Revision > 0 && Prefab > 0 && Finite(Amount) && Finite(Health) &&
                (NativeSoupSlice.IsPot(Prefab) ? !Retired && NativeSoupSlice.ValidRecipe(Health, Amount, SoupExtras) : SoupExtras == null);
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

        // Bound each inbound payload before the generic envelope decoder allocates.
        // The large allowance is only for a soup intent, not ordinary consumption/samples.
        internal static bool IsBoundedClientEnvelope(ArraySegment<byte> wire)
        {
            if (!IsEnvelope(wire) || wire.Count <= EnvelopeHeaderBytes) return false;
            int at = wire.Offset;
            int kind = wire.Array[at] | wire.Array[at + 1] << 8;
            int payloadBytes = wire.Count - EnvelopeHeaderBytes;
            switch (kind)
            {
                case FirstCoconutPickup: return payloadBytes == PickupBytes;
                case Sample: return ValidSampleBytes(payloadBytes);
                case Intent:
                    if (wire.Array[at + EnvelopeHeaderBytes] == (byte)NativeEatDrinkKind.GalleySoup)
                        return payloadBytes > IntentBytes + GalleyPotProfile.Bytes && payloadBytes <= MaxIntentBytes;
                    return wire.Array[at + EnvelopeHeaderBytes] == (byte)NativeEatDrinkKind.Soup
                        ? payloadBytes > IntentBytes && payloadBytes <= MaxVanillaSoupBytes
                        : payloadBytes == IntentBytes;
                default: return false;
            }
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

        internal static BubbleControlEnvelopeMsg EncodeItem(ItemProjection row, bool liveRainbow = false)
        {
            var w = new NetDataWriter();
            row.Write(w);
            if (liveRainbow) w.Put((byte)7);
            return Wrap(PublicItem, w.CopyData());
        }

        internal static bool TryItem(byte[] raw, out ItemProjection row)
        {
            row = default;
            if (raw == null || (raw.Length != PublicBytes && raw.Length != PublicBytes + 1 && raw.Length != PublicBytes + 20))
                return false;
            row = ItemProjection.Read(new NetDataReader(raw), raw.Length == PublicBytes + 20);
            return row.Valid && (raw.Length != PublicBytes + 1 || row.Prefab == 98 && row.Retired && HasLiveRainbow(raw));
        }

        internal static bool HasLiveRainbow(byte[] payload) => payload?.Length == PublicBytes + 1 && payload[PublicBytes] == 7;

        internal static BubbleControlEnvelopeMsg EncodeResult(Request request, Outcome outcome,
            ItemProjection item = default, ConsumeVitals vitals = default, byte elixirRoll = 0, byte mushroomChange = 0)
        {
            var w = new NetDataWriter();
            w.Put((byte)outcome); BubbleWire.PutGuid(w, request.Id); w.Put(request.Session);
            item.Write(w); vitals.Write(w);
            if (elixirRoll != 0) w.Put(elixirRoll);
            else if (mushroomChange != 0) w.Put(mushroomChange);
            return Wrap(Result, w.CopyData());
        }

        internal static bool TryResult(byte[] raw, out Guid id, out ulong session, out Outcome outcome,
            out ItemProjection item, out ConsumeVitals vitals)
        {
            id = default; session = 0; outcome = default; item = default; vitals = default;
            if (raw == null || (raw.Length != ReceiptBytes && raw.Length != ReceiptBytes + 1 && raw.Length != ReceiptBytes + 20))
                return false;
            var r = new NetDataReader(raw);
            outcome = (Outcome)r.GetByte(); id = BubbleWire.ReadGuid(r); session = r.GetULong();
            item = ItemProjection.Read(r, raw.Length == ReceiptBytes + 20); vitals = ConsumeVitals.Read(r);
            bool random = outcome == Outcome.Applied && item.Retired && item.Prefab == 98;
            bool mushroom = outcome == Outcome.Applied && item.Retired && item.Prefab == 48 && r.AvailableBytes == 1;
            if (random ? r.AvailableBytes != 1 || raw[raw.Length - 1] < 1 || raw[raw.Length - 1] > 7 :
                mushroom ? GetMushroomChange(raw) == 0 : r.AvailableBytes != 0) return false;
            return id != Guid.Empty && session != 0 && (outcome == Outcome.Applied ? item.Valid && vitals.IsValid :
                raw.Length == ReceiptBytes && (outcome == Outcome.Refused || outcome == Outcome.Uncertain));
        }

        // Only call for a validated mushroom result: 1 adds to a still live queue; 2 starts afresh.
        internal static byte GetMushroomChange(byte[] raw) =>
            raw?.Length == ReceiptBytes + 1 && (raw[ReceiptBytes] == 1 || raw[ReceiptBytes] == 2) ? raw[ReceiptBytes] : (byte)0;

        internal static BubbleControlEnvelopeMsg EncodeSample(PlayerCharacterStateMsg state)
        {
            var w = new NetDataWriter();
            w.Put(state.ConsumeEpoch); w.Put(state.ConsumeSession);
            w.Put(state.ConsumeOperation); w.Put(state.ConsumeSequence);
            if (state.MushroomOperation != 0)
            {
                w.Put(state.MushroomOperation);
                w.Put(state.MushroomRemaining);
            }
            state.Serialize(w);
            return Wrap(Sample, w.CopyData());
        }

        private static bool ValidSampleBytes(int bytes) =>
            bytes == SampleBytes || bytes == SampleBytes + sizeof(ulong) ||
            bytes == SampleBytes + NativeMushroomDose.ProgressBytes ||
            bytes == SampleBytes + NativeMushroomDose.ProgressBytes + sizeof(ulong);

        internal static bool TrySample(byte[] raw, out PlayerCharacterStateMsg state)
        {
            state = null;
            if (raw == null || !ValidSampleBytes(raw.Length)) return false;
            try
            {
                var r = new NetDataReader(raw);
                ulong epoch = r.GetULong(), session = r.GetULong(), operation = r.GetULong();
                uint sequence = r.GetUInt();
                if (epoch == 0 || session == 0 || sequence == 0) return false;
                ulong mushroom = 0;
                float remaining = 0;
                if (raw.Length >= SampleBytes + NativeMushroomDose.ProgressBytes)
                {
                    mushroom = r.GetULong(); remaining = r.GetFloat();
                    if (mushroom == 0 || !NativeMushroomDose.ValidProgress(mushroom, remaining)) return false;
                }
                var parsed = new PlayerCharacterStateMsg();
                parsed.Deserialize(r);
                parsed.MushroomOperation = mushroom; parsed.MushroomRemaining = remaining;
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
