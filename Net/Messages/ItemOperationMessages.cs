using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public sealed class CreatedItemState
    {
        public int LocalId;
        public ItemStateMsg State = new ItemStateMsg();
    }
    /// <summary>Absolute world results; personal needs and UI are never replayed remotely.</summary>
    public abstract class ItemOperationBody : INetMessage
    {
        public uint OperationId, Actor;
        public ItemStateMsg[] Changed = Array.Empty<ItemStateMsg>();
        public CreatedItemState[] Created = Array.Empty<CreatedItemState>();
        public int[] Consumed = Array.Empty<int>();
        public DamageRequestMsg[] Damage = Array.Empty<DamageRequestMsg>();
        public byte WorldEffects;
        internal const byte SealCrate = 4, Caulk = 0x20;
        internal bool HasCaulk => (WorldEffects & Caulk) != 0;
        internal CaulkIntent CaulkTarget;
        internal uint CaulkLease;
        internal float CaulkAmount, CaulkUnits;
        internal uint CaulkSourceRevision, CaulkHullRevision;
        internal long CaulkProjectionTick;
        public float TotemAttraction;
        public uint WeatherRevision;
        public long WorldTick;
        public BoatDamageStateMsg[] Hull = Array.Empty<BoatDamageStateMsg>();
        internal const byte WaitingTarget = 3, CaulkProjected = 4;
        internal const byte Applied = 0, MissingTarget = 1, PartialFault = 2;
        public byte Status;
        public abstract MsgType Type { get; }
        public virtual void Serialize(NetDataWriter w)
        {
            w.Put(OperationId); w.Put(Actor); w.Put(Status); w.Put(WorldEffects);
            w.Put(TotemAttraction); w.Put(WeatherRevision); w.Put(WorldTick);
            PutCount(w, Changed.Length); foreach (var state in Changed) state.Serialize(w);
            PutCount(w, Created.Length); foreach (var item in Created) { w.Put(item.LocalId); item.State.Serialize(w); }
            PutCount(w, Consumed.Length); foreach (int id in Consumed) w.Put(id);
            PutCount(w, Hull.Length); foreach (var state in Hull) state.Serialize(w);
            PutCount(w, Damage.Length); foreach (var damage in Damage) damage.Serialize(w);
            WriteCaulk(w);
        }
        public virtual void Deserialize(NetDataReader r)
        {
            OperationId = r.GetUInt(); Actor = r.GetUInt(); Status = r.GetByte(); WorldEffects = r.GetByte();
            TotemAttraction = r.GetFloat(); WeatherRevision = r.GetUInt(); WorldTick = r.GetLong();
            Changed = new ItemStateMsg[Count(r, 100)];
            for (int i = 0; i < Changed.Length; i++) { Changed[i] = new ItemStateMsg(); Changed[i].Deserialize(r); }
            Created = new CreatedItemState[Count(r, 104)];
            for (int i = 0; i < Created.Length; i++) { Created[i] = new CreatedItemState { LocalId = r.GetInt() }; Created[i].State.Deserialize(r); }
            Consumed = new int[Count(r, 4)]; for (int i = 0; i < Consumed.Length; i++) Consumed[i] = r.GetInt();
            Hull = new BoatDamageStateMsg[Count(r, 35)];
            for (int i = 0; i < Hull.Length; i++) { Hull[i] = new BoatDamageStateMsg(); Hull[i].Deserialize(r); }
            Damage = new DamageRequestMsg[Count(r, 11)];
            for (int i = 0; i < Damage.Length; i++) { Damage[i] = new DamageRequestMsg(); Damage[i].Deserialize(r); }
            ReadCaulk(r);
        }

        protected void WriteCaulk(NetDataWriter w)
        {
            if (!HasCaulk) return;
            CaulkTarget.Write(w);
            w.Put(CaulkLease);
            w.Put(CaulkAmount);
            w.Put(CaulkUnits); w.Put(CaulkSourceRevision); w.Put(CaulkHullRevision); w.Put(CaulkProjectionTick);
        }
        protected void ReadCaulk(NetDataReader r)
        {
            CaulkTarget = default; CaulkLease = 0; CaulkAmount = 0f;
            if (!HasCaulk) return;
            CaulkTarget = CaulkIntent.Read(r);
            CaulkLease = r.GetUInt();
            CaulkAmount = r.GetFloat();
            CaulkUnits = r.GetFloat(); CaulkSourceRevision = r.GetUInt();
            CaulkHullRevision = r.GetUInt(); CaulkProjectionTick = r.GetLong();
            if (WorldEffects != Caulk || OperationId == 0 || !CaulkTarget.Valid || !CaulkMath.Finite(CaulkAmount) || !CaulkMath.Finite(CaulkUnits) ||
                CaulkProjectionTick < 0 ||
                Created.Length != 0 || Consumed.Length != 0 || Damage.Length != 0 || r.AvailableBytes != 0)
                throw new InvalidDataException("Invalid Dedicated caulk action.");
        }
        protected static void PutCount(NetDataWriter w, int count)
        { if (count > ushort.MaxValue) throw new InvalidDataException("operation count exceeds wire format"); w.Put((ushort)count); }
        protected static int Count(NetDataReader r, int minimumBytes)
        {
            int count = r.GetUShort();
            if (count > r.AvailableBytes / minimumBytes) throw new InvalidDataException("truncated operation array");
            return count;
        }
    }
    public sealed class ItemOperationRequestMsg : ItemOperationBody
    {
        public override MsgType Type => MsgType.ItemOperationRequest;
        public ItemOperationChange[] Changes = Array.Empty<ItemOperationChange>();
        public int SealNailsId, SealNailsPrefab;
        public float SealNailsDelta;
        internal const byte KemySinkPair = 8; // optional request-only extension; never sent to unnegotiated peers
        internal KemySinkRequest Sink;

        public override void Serialize(NetDataWriter w)
        {
            w.Put(OperationId); w.Put(WorldEffects); w.Put(TotemAttraction);
            PutCount(w, Changes.Length); foreach (var change in Changes) change.Serialize(w);
            PutCount(w, Created.Length); foreach (var item in Created) { w.Put(item.LocalId); item.State.Serialize(w); }
            PutCount(w, Consumed.Length); foreach (int id in Consumed) w.Put(id);
            PutCount(w, Damage.Length); foreach (var damage in Damage) damage.Serialize(w);
            if ((WorldEffects & SealCrate) != 0)
            {
                w.Put(SealNailsId); w.Put(SealNailsPrefab); w.Put(SealNailsDelta);
            }
            if ((WorldEffects & KemySinkPair) != 0) Sink.Write(w);
            WriteCaulk(w);
        }

        public override void Deserialize(NetDataReader r)
        {
            OperationId = r.GetUInt(); WorldEffects = r.GetByte(); TotemAttraction = r.GetFloat();
            Changes = new ItemOperationChange[Count(r, 12)];
            for (int i = 0; i < Changes.Length; i++)
            {
                Changes[i] = new ItemOperationChange();
                Changes[i].Deserialize(r);
            }
            Created = new CreatedItemState[Count(r, 104)];
            for (int i = 0; i < Created.Length; i++) { Created[i] = new CreatedItemState { LocalId = r.GetInt() }; Created[i].State.Deserialize(r); }
            Consumed = new int[Count(r, 4)]; for (int i = 0; i < Consumed.Length; i++) Consumed[i] = r.GetInt();
            Damage = new DamageRequestMsg[Count(r, 11)]; for (int i = 0; i < Damage.Length; i++) { Damage[i] = new DamageRequestMsg(); Damage[i].Deserialize(r); }
            if ((WorldEffects & SealCrate) != 0)
            {
                SealNailsId = r.GetInt(); SealNailsPrefab = r.GetInt(); SealNailsDelta = r.GetFloat();
            }
            Sink = default;
            if ((WorldEffects & KemySinkPair) != 0)
            {
                if (HasCaulk) throw new InvalidDataException("Kemy sink and caulk flags are mutually exclusive.");
                Sink = KemySinkRequest.Read(r);
            }
            ReadCaulk(r);
            if (HasCaulk && (Changes.Length != 0 || !CaulkMath.Positive(CaulkAmount) || CaulkUnits != 0f ||
                CaulkSourceRevision != 0 || CaulkHullRevision != 0 || CaulkProjectionTick != 0))
                throw new InvalidDataException("A caulk request cannot carry pre-applied effects.");
        }
    }

    /// <summary>References two canonical item revisions, never a quantity or liquid supplied by a peer.</summary>
    internal readonly struct KemySinkRequest
    {
        internal readonly byte Input;
        internal readonly int SinkId, SinkPrefab, HeldId, HeldPrefab;
        internal readonly uint SinkRevision, HeldRevision;
        internal KemySinkRequest(byte input, int sinkId, int sinkPrefab, uint sinkRevision,
            int heldId, int heldPrefab, uint heldRevision)
        {
            Input = input; SinkId = sinkId; SinkPrefab = sinkPrefab; SinkRevision = sinkRevision;
            HeldId = heldId; HeldPrefab = heldPrefab; HeldRevision = heldRevision;
        }

        internal bool WellFormed => (Input == 1 || Input == 2) &&
            SinkId > 0 && HeldId > 0 && SinkId != HeldId && SinkPrefab > 0 && HeldPrefab > 0 &&
            SinkRevision != 0 && HeldRevision != 0;

        internal void Write(NetDataWriter writer)
        {
            if (!WellFormed) throw new InvalidDataException("invalid Kemy sink reference");
            writer.Put(Input); writer.Put(SinkId); writer.Put(SinkPrefab); writer.Put(SinkRevision);
            writer.Put(HeldId); writer.Put(HeldPrefab); writer.Put(HeldRevision);
        }

        internal static KemySinkRequest Read(NetDataReader reader)
        {
            if (reader.AvailableBytes != 25) throw new InvalidDataException("invalid Kemy sink payload length");
            var value = new KemySinkRequest(reader.GetByte(), reader.GetInt(), reader.GetInt(), reader.GetUInt(),
                reader.GetInt(), reader.GetInt(), reader.GetUInt());
            if (!value.WellFormed) throw new InvalidDataException("invalid Kemy sink reference");
            return value;
        }
    }
    public sealed class ItemOperationResultMsg : ItemOperationBody { public override MsgType Type => MsgType.ItemOperationResult; }
}
