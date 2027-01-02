using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    /// <summary>
    /// The host's controlled boat pose, in REAL (origin-stable) space. The client
    /// makes its own copy of the same ship kinematic and drives it from this through
    /// <see cref="Sync.NetTransform"/> (interpolation + bounded extrapolation by velocity).
    /// Rotation is identical in both spaces (the origin only translates).
    /// </summary>
    public sealed class BoatStateMsg : INetMessage
    {
        public uint NetId;
        public ushort BoatIndex;
        public long Tick;
        public Vector3 RealPos;   // CoordSpace.LocalToReal(boat.position)
        public Quaternion Rot;    // boat world rotation
        public Vector3 RealVel;   // Native velocity: metres per simulated second
        public float MotionRate = 1f; // Simulated seconds per wall second for this pose (0 at pause)
        public short SimWaveYmm; // leader's mean Crest vertical wave displacement at force points (mm)

        public static short EncodeSimWaveY(float meters)
        {
            if (float.IsNaN(meters) || float.IsInfinity(meters)) return 0;
            float mm = meters * 1000f;
            if (mm > 32000f) return 32000;
            if (mm < -32000f) return -32000;
            return (short)System.Math.Round(mm);
        }

        public static float DecodeSimWaveY(short mm) => mm * 0.001f;

        public MsgType Type => MsgType.BoatState;

        internal static BoatStateMsg ReadCurrentRelay(RelayStampedEnvelopeMsg env, uint bubble, uint epoch, uint leader)
        {
            // Compare at dispatch, before either readiness or interpolation sees the tick.
            if (env == null || env.InnerMsgType != MsgType.BoatState || env.InnerPayload == null ||
                bubble == 0 || leader == 0 || env.BubbleId != bubble ||
                env.BubbleEpoch != epoch || env.TrueSenderNetId != leader) return null;
            var reader = new NetDataReader(env.InnerPayload);
            var pose = Protocol.ReadBody(MsgType.BoatState, reader) as BoatStateMsg;
            return pose != null && reader.AvailableBytes == 0 ? pose : null;
        }

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
            w.Put(BoatIndex);
            w.Put(Tick);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            w.PutVector3(RealVel);
            w.Put(SimWaveYmm);
            w.Put(MotionRate);
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
            BoatIndex = r.GetUShort();
            Tick = r.GetLong();
            RealPos = r.GetVector3();
            Rot = r.GetQuaternion();
            RealVel = r.GetVector3();
            SimWaveYmm = r.GetShort();
            MotionRate = r.GetFloat();
            if (!WorldClockRates.ValidMotionRate(MotionRate)) throw new System.IO.InvalidDataException("Invalid boat motion rate");
        }
    }

    /// <summary>
    /// The boat anchor's pose, set-state and holder. Free payout belongs to ControlState;
    /// during a hold the holder also supplies the length extended by Anchor.ExtraFixedUpdate.
    ///
    /// <para>Frame matters: <b>stowed</b> the anchor is fixed to the deck → <see cref="CoordFrame.Boat"/>
    /// (boat-local, immune to the floating origin and to interp lag while sailing); <b>deployed/set</b>
    /// it sits at a world seabed point the boat swings around → <see cref="CoordFrame.World"/>
    /// (origin-stable real space). The host picks the frame; the client switches converters on change.</para>
    /// </summary>
    public sealed class AnchorStateMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public long Tick;
        public CoordFrame Frame;
        public Vector3 Pos;       // real space (World) or boat-local (Boat), per Frame
        public Quaternion Rot;    // world rotation (World) or boat-local rotation (Boat)
        public Vector3 Vel;       // real-space velocity for extrapolation (World only; else zero)
        public bool Set;          // Anchor.IsSet() — dug into the seabed
        /// <summary>RopeControllerAnchor.canPull: written only by Anchor.ExtraFixedUpdate, which runs on
        /// the host alone; the winch takes no pull while it is false.</summary>
        public bool CanPull;
        public uint HolderNetId;
        public float RopeLength; // Normalized RopeControllerAnchor.currentLength
        public uint Revision; // Order states even when host ticks coincide
        public uint RequesterNetId, RequestId; // Pickup/drop acknowledgement; snapshots use zero
        public uint AuthorityTransfer; // Scoped vessel lease transfer, or the bubble boat-set revision without vessel leases.
        public float Resistance;       // Native winch input, sampled together with CanPull. Not durable.

        // Original server relay context stays with this decoded object through shipyard deferral.
        private uint _originBubble, _originEpoch, _originProducer;

        internal void RememberOrigin(RelayStampedEnvelopeMsg envelope)
        {
            _originBubble = envelope.BubbleId; _originEpoch = envelope.BubbleEpoch; _originProducer = envelope.TrueSenderNetId;
        }

        // A reliable ACK can precede its manifest. Its producer witness is
        // independent of the client's installed layout; that check belongs to application.
        internal bool MatchesWriterScope(uint bubble, uint epoch, uint producer, uint transfer) =>
            _originBubble != 0 && _originBubble == bubble && _originEpoch != 0 && _originEpoch == epoch &&
            _originProducer != 0 && _originProducer == producer && Generation != 0 &&
            AuthorityTransfer != 0 && AuthorityTransfer == transfer;

        internal bool MatchesWriter(uint bubble, uint epoch, uint producer, uint generation, uint transfer) =>
            MatchesWriterScope(bubble, epoch, producer, transfer) && Generation == generation;

        public MsgType Type => MsgType.AnchorState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put(Tick);
            w.Put((byte)Frame);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(Set);
            w.Put(CanPull);
            w.Put(HolderNetId); w.Put(RopeLength); w.Put(Revision); w.Put(RequesterNetId); w.Put(RequestId);
            w.Put(AuthorityTransfer); w.Put(Resistance);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Tick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            Set = r.GetBool();
            CanPull = r.GetBool();
            HolderNetId = r.GetUInt(); RopeLength = r.GetFloat(); Revision = r.GetUInt(); RequesterNetId = r.GetUInt(); RequestId = r.GetUInt();
            AuthorityTransfer = r.GetUInt(); Resistance = r.GetFloat();
            if (float.IsNaN(Resistance) || float.IsInfinity(Resistance))
                throw new System.IO.InvalidDataException("Invalid anchor resistance");
        }
    }

    /// <summary>Boat-local hand pose on the owning deck, real-space on shore and on drop. ReliableOrdered
    /// keeps an older held pose from resurrecting a hold after its drop. Values are trusted.</summary>
    public sealed class AnchorRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash, RequestId;
        public long Tick;
        public bool Held;
        public CoordFrame Frame;
        public Vector3 Pos, Vel;
        public Quaternion Rot;
        public float RopeLength;
        public MsgType Type => MsgType.AnchorRequest;
        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(RequestId); w.Put(Held); w.Put((byte)Frame);
            w.Put(Tick); w.PutVector3(Pos); w.PutQuaternion(Rot); w.PutVector3(Vel); w.Put(RopeLength);
        }
        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); RequestId = r.GetUInt(); Held = r.GetBool(); Frame = (CoordFrame)r.GetByte();
            Tick = r.GetLong(); Pos = r.GetVector3(); Rot = r.GetQuaternion(); Vel = r.GetVector3(); RopeLength = r.GetFloat();
        }
    }

    /// <summary>
    /// The host boat's control surface in one batch. Two parts:
    ///
    /// <para><b>Lengths</b> — every <c>RopeController.currentLength</c> in
    /// <c>GetComponentsInChildren&lt;RopeController&gt;</c> order. These drive the
    /// discrete/continuous rope state: sail reef (furl amount), anchor payout, etc.</para>
    ///
    /// <para><b>Rotations</b> — the local rotation of every moving mechanical part
    /// (sail booms on their <c>HingeJoint</c> and the rudder) in a fixed
    /// enumeration order. The rope length only sets a boom's swing <i>limits</i>; the
    /// actual angle is physics/wind-driven and diverges on the kinematic client, so we
    /// replicate the real rotation instead of hoping the simulation matches. Winch crank
    /// transforms are not included; rope length is the authoritative winch state.</para>
    ///
    /// Identity-by-index is safe because both machines load the same boat; a count
    /// mismatch on either array is detected and that part is skipped.
    /// </summary>
    public struct ControlEpoch
    {
        public uint Revision, Requester, RequestId;
        public void Serialize(NetDataWriter w) { w.Put(Revision); w.Put(Requester); w.Put(RequestId); }
        public void Deserialize(NetDataReader r) { Revision = r.GetUInt(); Requester = r.GetUInt(); RequestId = r.GetUInt(); }
        internal static void Write(NetDataWriter w, ControlEpoch[] values)
        {
            w.Put((ushort)values.Length);
            for (int i = 0; i < values.Length; i++) values[i].Serialize(w);
        }
        internal static ControlEpoch[] Read(NetDataReader r)
        {
            int count = r.GetUShort();
            if (count > r.AvailableBytes / 12) throw new System.FormatException("Truncated control epochs");
            if (count == 0) return System.Array.Empty<ControlEpoch>();
            var values = new ControlEpoch[count];
            for (int i = 0; i < count; i++) values[i].Deserialize(r);
            return values;
        }
        internal static ControlEpoch[] ReadInto(NetDataReader r, ControlEpoch[] existing)
        {
            int count = r.GetUShort();
            if (count > r.AvailableBytes / 12) throw new System.FormatException("Truncated control epochs");
            if (count == 0) return System.Array.Empty<ControlEpoch>();
            var values = existing != null && existing.Length == count ? existing : new ControlEpoch[count];
            for (int i = 0; i < count; i++) values[i].Deserialize(r);
            return values;
        }
    }

    public sealed class ControlStateMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public bool Reconcile;
        public float[] WheelInputs = System.Array.Empty<float>();
        public long Tick;
        public float[] Lengths = System.Array.Empty<float>();
        public Quaternion[] Rotations = System.Array.Empty<Quaternion>();
        public bool[] WheelLocks = System.Array.Empty<bool>();
        public ControlEpoch[] RopeEpochs = System.Array.Empty<ControlEpoch>();
        public ControlEpoch[] WheelEpochs = System.Array.Empty<ControlEpoch>();

        public MsgType Type => MsgType.ControlState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put(Tick);
            w.Put(Reconcile);
            w.Put((ushort)WheelInputs.Length);
            foreach (float input in WheelInputs) w.Put(input);
            w.Put((ushort)Lengths.Length);
            for (int i = 0; i < Lengths.Length; i++) w.Put(Lengths[i]);
            w.Put((ushort)Rotations.Length);
            for (int i = 0; i < Rotations.Length; i++) w.PutQuaternion(Rotations[i]);
            w.Put((ushort)WheelLocks.Length);
            foreach (var locked in WheelLocks) w.Put(locked);
            ControlEpoch.Write(w, RopeEpochs); ControlEpoch.Write(w, WheelEpochs);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Tick = r.GetLong();
            Reconcile = r.GetBool();
            int wheels = r.GetUShort();
            if (wheels > r.AvailableBytes / 4) throw new System.FormatException("Truncated wheel inputs");
            WheelInputs = new float[wheels];
            for (int i = 0; i < WheelInputs.Length; i++) WheelInputs[i] = r.GetFloat();
            int n = r.GetUShort();
            if (n > r.AvailableBytes / 4) throw new System.FormatException("Truncated rope lengths");
            Lengths = new float[n];
            for (int i = 0; i < n; i++) Lengths[i] = r.GetFloat();
            int m = r.GetUShort();
            if (m > r.AvailableBytes / 16) throw new System.FormatException("Truncated node rotations");
            Rotations = new Quaternion[m];
            for (int i = 0; i < m; i++) Rotations[i] = r.GetQuaternion();
            int locks = r.GetUShort();
            if (locks > r.AvailableBytes) throw new System.FormatException("Truncated wheel locks");
            WheelLocks = new bool[locks];
            for (int i = 0; i < locks; i++) WheelLocks[i] = r.GetBool();
            RopeEpochs = ControlEpoch.Read(r); WheelEpochs = ControlEpoch.Read(r);
        }

        internal void DeserializeInto(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Tick = r.GetLong();
            Reconcile = r.GetBool();
            int wheels = r.GetUShort();
            if (wheels > r.AvailableBytes / 4) throw new System.FormatException("Truncated wheel inputs");
            if (WheelInputs == null || WheelInputs.Length != wheels)
                WheelInputs = wheels == 0 ? System.Array.Empty<float>() : new float[wheels];
            for (int i = 0; i < wheels; i++) WheelInputs[i] = r.GetFloat();
            int n = r.GetUShort();
            if (n > r.AvailableBytes / 4) throw new System.FormatException("Truncated rope lengths");
            if (Lengths == null || Lengths.Length != n)
                Lengths = n == 0 ? System.Array.Empty<float>() : new float[n];
            for (int i = 0; i < n; i++) Lengths[i] = r.GetFloat();
            int m = r.GetUShort();
            if (m > r.AvailableBytes / 16) throw new System.FormatException("Truncated node rotations");
            if (Rotations == null || Rotations.Length != m)
                Rotations = m == 0 ? System.Array.Empty<Quaternion>() : new Quaternion[m];
            for (int i = 0; i < m; i++) Rotations[i] = r.GetQuaternion();
            int locks = r.GetUShort();
            if (locks > r.AvailableBytes) throw new System.FormatException("Truncated wheel locks");
            if (WheelLocks == null || WheelLocks.Length != locks)
                WheelLocks = locks == 0 ? System.Array.Empty<bool>() : new bool[locks];
            for (int i = 0; i < locks; i++) WheelLocks[i] = r.GetBool();
            RopeEpochs = ControlEpoch.ReadInto(r, RopeEpochs);
            WheelEpochs = ControlEpoch.ReadInto(r, WheelEpochs);
        }

        internal ControlStateMsg Clone() => new ControlStateMsg
        {
            BoatIndex = BoatIndex,
            LayoutHash = LayoutHash,
            Generation = Generation,
            Tick = Tick,
            Reconcile = Reconcile,
            WheelInputs = CloneArray(WheelInputs),
            Lengths = CloneArray(Lengths),
            Rotations = CloneArray(Rotations),
            WheelLocks = CloneArray(WheelLocks),
            RopeEpochs = CloneArray(RopeEpochs),
            WheelEpochs = CloneArray(WheelEpochs),
        };

        private static T[] CloneArray<T>(T[] src)
        {
            if (src == null || src.Length == 0) return System.Array.Empty<T>();
            var copy = new T[src.Length];
            System.Array.Copy(src, copy, src.Length);
            return copy;
        }
    }

    /// <summary>
    /// A client's request to set one rope's length (it operated a winch). Authority
    /// stays with the host: it applies the value to the real <c>RopeController</c>, its
    /// physics produces the result, and the normal <c>ControlState</c> broadcast carries
    /// the outcome back to everyone. Index matches the host's rope enumeration order
    /// (the same list <c>ControlState.Lengths</c> uses). Reliable so the final value on
    /// release is guaranteed to land. The optional winch rotation is cosmetic host-side
    /// feedback so the host sees the client's hand turning the handle.
    /// </summary>
    public sealed class ControlRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public uint RequestId;
        public float Length;
        public bool HasWinchRotation;
        public Quaternion WinchRotation;

        public MsgType Type => MsgType.ControlRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put(Index);
            w.Put(RequestId);
            w.Put(Length);
            w.Put(HasWinchRotation);
            if (HasWinchRotation) w.PutQuaternion(WinchRotation);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Index = r.GetUShort();
            RequestId = r.GetUInt();
            Length = r.GetFloat();
            HasWinchRotation = r.GetBool();
            WinchRotation = HasWinchRotation ? r.GetQuaternion() : Quaternion.identity;
        }
    }

    /// <summary>
    /// A client's request to set one steering wheel's input (it turned the wheel). The boat
    /// steers off the old <c>Rudder</c>: the wheel's <c>currentInput</c> drives the rudder
    /// hinge's spring target. The host sets the same wheel's <c>currentInput</c> and re-applies
    /// the rudder rotation, so the host boat turns and BoatSync carries the new
    /// heading back to everyone. Index = position in the boat's steering-wheel enumeration.
    /// </summary>
    public sealed class SteerRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public uint RequestId;
        public float Input;

        public MsgType Type => MsgType.SteerRequest;

        public void Serialize(NetDataWriter w) { w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put(RequestId); w.Put(Input); }
        public void Deserialize(NetDataReader r) { BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); RequestId = r.GetUInt(); Input = r.GetFloat(); }
    }

    public sealed class WheelLockRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash, RequestId;
        public ushort Index;
        public bool Locked;
        public float Input;
        public MsgType Type => MsgType.WheelLockRequest;
        public void Serialize(NetDataWriter w) { w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put(RequestId); w.Put(Locked); w.Put(Input); }
        public void Deserialize(NetDataReader r) { BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); RequestId = r.GetUInt(); Locked = r.GetBool(); Input = r.GetFloat(); }
    }

    /// <summary>Mooring action on one rope.</summary>
    public enum MooringKind : byte
    {
        Unmoor = 0,   // PickupableBoatMooringRope.Unmoor()
        Moor = 1,     // MoorTo(dock) — dock found by DockReal position
        Length = 2,   // adjusted rope length — LengthSq is the new currentRopeLengthSquared
    }

    /// <summary>
    /// One mooring action, mirrored both ways and relayed by the host. The rope is referenced by
    /// its index in <c>BoatMooringRopes.ropes</c> (identical on both machines — same ship).
    /// For <see cref="MooringKind.Moor"/> the target dock is given by its real-space position;
    /// the receiver finds the nearest <c>GPButtonDockMooring</c> (docks are static world objects).
    ///
    /// <para>Host→client uses <see cref="MooringStateMsg"/>; client→host uses
    /// <see cref="MooringRequestMsg"/>. Requests are acknowledged with their authenticated player
    /// NetId and request number; unsolicited states use zero for both, so the host stays the
    /// authority (the only spring that holds the authoritative boat is the host's).</para>
    /// </summary>
    public sealed class MooringStateMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public MooringKind Kind;
        public Vector3 DockReal;   // real-space dock position (Moor only)
        public float LengthSq;     // authoritative currentRopeLengthSquared (Moor/Length)
        public uint RequesterNetId; // assigned by the host from the sending peer
        public uint RequestId;      // zero for snapshots/local host events
        public bool StateAvailable = true; // false acknowledges a request without inventing a missing dock
        public bool IsInteraction; // true only for a local action or a response to a client request
        public string DockId = "";
        public MooringOutcome Outcome;

        public MsgType Type => MsgType.MooringState;

        public void Serialize(NetDataWriter w) { w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put((byte)Kind); w.PutVector3(DockReal); w.Put(LengthSq); w.Put(RequesterNetId); w.Put(RequestId); w.Put(StateAvailable); w.Put(IsInteraction); w.Put(DockId); w.Put((byte)Outcome); }
        public void Deserialize(NetDataReader r) { BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); Kind = (MooringKind)r.GetByte(); DockReal = r.GetVector3(); LengthSq = r.GetFloat(); RequesterNetId = r.GetUInt(); RequestId = r.GetUInt(); StateAvailable = r.GetBool(); IsInteraction = r.GetBool(); DockId = r.GetString(); Outcome = (MooringOutcome)r.GetByte(); }
    }

    /// <summary>Client -> host mooring action (see <see cref="MooringStateMsg"/>). Host applies + relays.</summary>
    public sealed class MooringRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public MooringKind Kind;
        public Vector3 DockReal;
        public float LengthSq;
        public uint RequestId;
        public string DockId = "";

        public MsgType Type => MsgType.MooringRequest;

        public void Serialize(NetDataWriter w) { w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put((byte)Kind); w.PutVector3(DockReal); w.Put(LengthSq); w.Put(RequestId); w.Put(DockId); }
        public void Deserialize(NetDataReader r) { BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); Kind = (MooringKind)r.GetByte(); DockReal = r.GetVector3(); LengthSq = r.GetFloat(); RequestId = r.GetUInt(); DockId = r.GetString(); }
    }

    public enum MooringOutcome : byte { Applied, WaitingForDock, MissingObject }

    public enum MooringCarryAction : byte { Pickup, Pose, Drop }

    public abstract class MooringCarryBody : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue, Index;
        public uint LayoutHash, HolderNetId, Revision, Requester, RequestId;
        public byte Part; // 0 rope endpoint, 1 length adjuster
        public MooringCarryAction Action;
        public bool Held, FromDock, LinkPending;
        public CoordFrame Frame;
        public long Tick;
        public Vector3 Pos, Vel;
        public Quaternion Rot;
        public abstract MsgType Type { get; }
        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put(Part); w.Put((byte)Action); w.Put(Held); w.Put(FromDock); w.Put(LinkPending);
            w.Put(HolderNetId); w.Put(Revision); w.Put(Requester); w.Put(RequestId); w.Put((byte)Frame); w.Put(Tick);
            w.PutVector3(Pos); w.PutQuaternion(Rot); w.PutVector3(Vel);
        }
        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); Part = r.GetByte(); Action = (MooringCarryAction)r.GetByte();
            Held = r.GetBool(); FromDock = r.GetBool(); LinkPending = r.GetBool(); HolderNetId = r.GetUInt(); Revision = r.GetUInt();
            Requester = r.GetUInt(); RequestId = r.GetUInt(); Frame = (CoordFrame)r.GetByte(); Tick = r.GetLong();
            Pos = r.GetVector3(); Rot = r.GetQuaternion(); Vel = r.GetVector3();
        }
    }

    // No holder ID, pose, dock or current owner change supplied by the actor.
    // The stamped sender and the simulator's accepted Pickup identify the claim to release.
    public sealed class MooringCarryCancelMsg : INetMessage, IBoatLayoutMessage
    {
        public ushort BoatIndex, Index;
        public uint LayoutHash, Generation, PreviousLeader, PickupRequestId, Bubble, Epoch;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }
        public MsgType Type => MsgType.MooringCarryCancel;
        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); w.Put(Generation); w.Put(Index); w.Put(PreviousLeader); w.Put(PickupRequestId);
            w.Put(Bubble); w.Put(Epoch);
        }
        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort();
            PreviousLeader = r.GetUInt(); PickupRequestId = r.GetUInt(); Bubble = r.GetUInt(); Epoch = r.GetUInt();
        }
    }

    public sealed class MooringCarryRequestMsg : MooringCarryBody { public override MsgType Type => MsgType.MooringCarryRequest; }

    public sealed class MooringCarryStateMsg : MooringCarryBody { public override MsgType Type => MsgType.MooringCarryState; }

    /// <summary>
    /// Host-authoritative boat damage state. The host owns flooding/sinking and bilge pump
    /// effects; clients mirror these scalar fields so water visuals and drag/sink state converge.
    /// </summary>
    public sealed class BoatDamageStateMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public uint Revision;
        public long Tick;
        public float WaterLevel;
        public float HullDamage;
        public float Oakum;
        public float WaterIntakeChunk;
        public bool Sunk;
        public float SunkTime;
        public Quaternion SinkRotation = Quaternion.identity;

        public MsgType Type => MsgType.BoatDamageState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put(Revision);
            w.Put(Tick);
            w.Put(WaterLevel);
            w.Put(HullDamage);
            w.Put(Oakum);
            w.Put(WaterIntakeChunk);
            w.Put(Sunk);
            w.Put(SunkTime);
            w.PutQuaternion(SinkRotation);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Revision = r.GetUInt();
            Tick = r.GetLong();
            WaterLevel = r.GetFloat();
            HullDamage = r.GetFloat();
            Oakum = r.GetFloat();
            WaterIntakeChunk = r.GetFloat();
            Sunk = r.GetBool();
            SunkTime = r.GetFloat();
            SinkRotation = r.GetQuaternion();
        }
    }

    /// <summary>Discrete interaction kind, mirrored from the game's <c>GoPointerButton</c> handlers.</summary>
    public enum InteractKind : byte
    {
        Activate = 0,      // OnActivate(GoPointer) — primary click (toggles, presses)
        AltActivate = 1,   // OnAltActivate(GoPointer) — secondary action (untie, quick-release, unmoor)
        ActivateNoArg = 2, // OnActivate() — simple toggles such as trapdoors
        HatchState = 3,    // Host -> clients: authoritative target, not a toggle request
    }

    /// <summary>
    /// A client's discrete interaction with one of the boat's <c>GoPointerButton</c>s
    /// (anything that isn't a continuous winch/wheel drag): toggling a cleat, quick-release,
    /// untying a mooring line, etc. The button is referenced by its index in the boat's
    /// <c>GetComponentsInChildren&lt;GoPointerButton&gt;</c> order — identical on both machines
    /// because they load the same ship. The host replays the same handler authoritatively (F3),
    /// so its game logic (and the resulting state sync) is the source of truth. ReliableOrdered:
    /// these are one-shot events that must not be dropped.
    /// </summary>
    public sealed class ControlEventMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public InteractKind Kind;
        public bool HatchOpen;

        public MsgType Type => MsgType.ControlEvent;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put(Index);
            w.Put((byte)Kind);
            w.Put(HatchOpen);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Index = r.GetUShort();
            Kind = (InteractKind)r.GetByte();
            HatchOpen = r.GetBool();
        }
    }

    /// <summary>Initial host hatch state for a joining peer or a newly bound hull.</summary>
    public sealed class HatchSnapshotMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public ushort Index;
        public bool Open;
        public MsgType Type => MsgType.HatchSnapshot;
        public void Serialize(NetDataWriter w) { w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation); w.Put(Index); w.Put(Open); }
        public void Deserialize(NetDataReader r) { BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt(); Index = r.GetUShort(); Open = r.GetBool(); }
    }

    internal readonly struct PortablePumpTarget : System.IEquatable<PortablePumpTarget>
    {
        internal const int Prefab = 498;
        internal const ushort Marker = ushort.MaxValue;
        internal const byte Schema = 1;
        internal const int TrailerBytes = sizeof(byte) + sizeof(int) + sizeof(uint);
        internal const float MaxEffort = 25f;
        internal const float MaxDegrees = 1000f;
        internal readonly int Item;
        internal readonly uint Placement;
        internal readonly ushort Boat;
        internal readonly uint Generation;

        internal PortablePumpTarget(int item, uint placement, ushort boat, uint generation)
        { Item = item; Placement = placement; Boat = boat; Generation = generation; }

        internal bool Valid => Item > 0 && Placement != 0 && Boat != ushort.MaxValue && Generation != 0;
        internal static bool Supports(ModFeatures features) => (features & ModFeatures.KemyFurnitureInteractions) != 0;
        internal static bool ValidStroke(float degrees, float effort) =>
            degrees >= 0f && degrees <= MaxDegrees && effort >= 0f && effort <= MaxEffort && (degrees > 0f || effort > 0f);
        internal static bool TryCanonicalDrain(float water, float effort, float drainRate, out float after)
        {
            after = water;
            if (!(water >= 0f && water <= 1f && effort > 0f && effort <= MaxEffort &&
                drainRate > 0f && drainRate <= 1f)) return false;
            after = System.Math.Max(0f, water - effort * drainRate);
            return true;
        }

        internal bool MatchesGuestProjection(bool hasAppliedState, bool placementPending, uint appliedRevision)
            => Valid && hasAppliedState && !placementPending && Placement == appliedRevision;

        internal bool IsSame(PortablePumpTarget other) => Valid && other.Valid && Equals(other);
        public bool Equals(PortablePumpTarget other) => Item == other.Item && Placement == other.Placement &&
            Boat == other.Boat && Generation == other.Generation;
        public override bool Equals(object obj) => obj is PortablePumpTarget other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return ((Item * 397 ^ (int)Placement) * 397 ^ Boat) * 397 ^ (int)Generation; }
        }

        internal static bool NativeUpdateAllowed(bool actualKemyPortable, bool paused)
            => !actualKemyPortable || !paused;

        internal static T[] FixedRoster<T>(T[] raw, System.Predicate<T> actualKemyPortable)
        {
            int first = System.Array.FindIndex(raw, actualKemyPortable);
            if (first < 0) return raw;
            var kept = new System.Collections.Generic.List<T>(raw.Length - 1);
            for (int i = 0; i < first; ++i) kept.Add(raw[i]);
            for (int i = first + 1; i < raw.Length; ++i)
                if (!actualKemyPortable(raw[i])) kept.Add(raw[i]);
            return kept.ToArray();
        }
    }

    public sealed class PumpStrokeMsg : INetMessage, IBoatLayoutMessage
    {
        public ushort BoatIndex;
        public uint Generation;
        public ushort PumpIndex;
        public float Rotation;
        public float Effort;
        internal PortablePumpTarget PortableTarget;
        internal bool IsPortable => PumpIndex == PortablePumpTarget.Marker;

        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }
        public MsgType Type => MsgType.PumpStroke;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(Generation); w.Put(PumpIndex); w.Put(Rotation); w.Put(Effort);
            if (IsPortable)
            {
                if (!PortableTarget.Valid || PortableTarget.Boat != BoatIndex || PortableTarget.Generation != Generation ||
                    !PortablePumpTarget.ValidStroke(Rotation, Effort))
                    throw new System.InvalidOperationException("Invalid portable pump stroke.");
                w.Put(PortablePumpTarget.Schema);
                w.Put(PortableTarget.Item);
                w.Put(PortableTarget.Placement);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); Generation = r.GetUInt(); PumpIndex = r.GetUShort();
            Rotation = r.GetFloat(); Effort = r.GetFloat();
            PortableTarget = default;
            if (IsPortable)
            {
                if (r.AvailableBytes != PortablePumpTarget.TrailerBytes ||
                    r.GetByte() != PortablePumpTarget.Schema ||
                    !PortablePumpTarget.ValidStroke(Rotation, Effort))
                    throw new System.IO.InvalidDataException("Invalid or truncated portable pump stroke.");
                PortableTarget = new PortablePumpTarget(r.GetInt(), r.GetUInt(), BoatIndex, Generation);
                if (!PortableTarget.Valid)
                    throw new System.IO.InvalidDataException("Invalid portable pump target.");
            }
        }
    }

    public enum DamageAction : byte
    {
        AddOakum = 0,
        BailWater = 1,
        /// <summary>Hull damage repaired outside the game's own repair (Economy Overhaul's planks). Protocol 103.</summary>
        RepairHull = 2,
        /// <summary>Oakum used up by such a repair. Protocol 103.</summary>
        RemoveOakum = 3,
    }

    /// <summary>
    /// A client's damage-domain item action. Until full item replication exists, the client
    /// applies vanilla local item logic and forwards only the authoritative scalar delta.
    /// Host clamps the result against its own <c>BoatDamage</c>.
    /// </summary>
    public sealed class DamageRequestMsg : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public DamageAction Action;
        public float Amount;

        public MsgType Type => MsgType.DamageRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.Put((byte)Action);
            w.Put(Amount);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            Action = (DamageAction)r.GetByte();
            Amount = r.GetFloat();
        }
    }

    /// <summary>
    /// A client's continuous push against a shared physics object. The client computes the
    /// same force vector Sailwind would apply locally while the push collider is clicked;
    /// the host applies it to the authoritative rigidbody at the real-space contact point.
    /// </summary>
    public abstract class DeckForceRequest : INetMessage, IBoatLayoutMessage
    {
        public uint Generation;
        ushort IBoatLayoutMessage.LayoutBoat => BoatIndex;
        uint IBoatLayoutMessage.LayoutGeneration { get => Generation; set => Generation = value; }

        public ushort BoatIndex = ushort.MaxValue;
        public uint LayoutHash;
        public Vector3 LinearImpulse, AngularImpulse; // in hull axes, about the target body's center of mass
        public float Seconds;
        public abstract MsgType Type { get; }

        public void Serialize(NetDataWriter w)
        {
            w.Put(BoatIndex); w.Put(LayoutHash); if (Generation == 0) Generation = BoatGenerationBook.Session.Get(BoatIndex); w.Put(Generation);
            w.PutVector3(LinearImpulse); w.PutVector3(AngularImpulse); w.Put(Seconds);
            WriteTarget(w);
        }

        public void Deserialize(NetDataReader r)
        {
            BoatIndex = r.GetUShort(); LayoutHash = r.GetUInt(); Generation = r.GetUInt();
            LinearImpulse = r.GetVector3(); AngularImpulse = r.GetVector3(); Seconds = r.GetFloat();
            ReadTarget(r);
        }

        protected abstract void WriteTarget(NetDataWriter w);
        protected abstract void ReadTarget(NetDataReader r);
    }

    public sealed class PushRequestMsg : DeckForceRequest
    {
        public ushort Index;
        public override MsgType Type => MsgType.PushRequest;
        protected override void WriteTarget(NetDataWriter w) => w.Put(Index);
        protected override void ReadTarget(NetDataReader r) => Index = r.GetUShort();
    }

    public sealed class OarStrokeMsg : DeckForceRequest
    {
        public int InstanceId, PrefabIndex;
        public override MsgType Type => MsgType.OarStroke;
        protected override void WriteTarget(NetDataWriter w) { w.Put(InstanceId); w.Put(PrefabIndex); }
        protected override void ReadTarget(NetDataReader r) { InstanceId = r.GetInt(); PrefabIndex = r.GetInt(); }
    }

    /// <summary>Both directions: a purchasable boat was bought (its <c>SaveableObject.extraSetting</c> flipped
    /// to true). The buyer paid from their own wallet; the other peer just marks the same boat purchased (by
    /// stable <c>sceneIndex</c>) so both enumerate and sync it as a network boat. P4.5.</summary>
    public sealed class BoatPurchaseMsg : INetMessage
    {
        public int SceneIndex;
        /// <summary>False: the boat is no longer owned (a mod's rental returned, a seizure). Protocol 103.</summary>
        public bool Owned = true;

        public MsgType Type => MsgType.BoatPurchase;

        public void Serialize(NetDataWriter w) { w.Put(SceneIndex); w.Put(Owned); }
        public void Deserialize(NetDataReader r) { SceneIndex = r.GetInt(); Owned = r.GetBool(); }
    }

    /// <summary>
    /// Позы AI-кораблей и входы их ИИ, пачкой.
    ///
    /// Появления не передаются намеренно: NPC-лодки — не рантайм-спавн, а фиксированные объекты
    /// сцены. <c>SaveLoadManager</c> держит их editor-assigned массивом и сохраняет ПО ИНДЕКСУ
    /// массива, поэтому у хоста и клиента заведомо один и тот же набор в одном порядке, и
    /// <see cref="Entry.Index"/> — та же нумерация, которой пользуется сам файл сохранения.
    ///
    /// Паруса тоже не передаются. Их анимацию крутит <c>NPCBoatController.Update</c> из трёх полей
    /// ИИ (<c>currentTargetIndex</c>, <c>currentDockIndex</c>, <c>parkedTimer</c>) — синхронизируем
    /// эти ВХОДЫ, а расчёт оставляем локальной симуляции клиента. Приём тот же, что в
    /// <see cref="Sync.CrestWaterSync"/>: писать готовые выходы 5 раз в секунду означало бы
    /// ступеньки вместо плавного набора парусов.
    ///
    /// Пачка ограничена по числу записей (<see cref="MaxPerPacket"/>), чтобы ненадёжный пакет не
    /// перерос MTU и не начал фрагментироваться: потеря одного фрагмента убивает весь пакет.
    /// </summary>
    public sealed class NpcBoatStateMsg : INetMessage
    {
        /// <summary>Сколько записей влезает в один датаграм: 16 × 50 Б + заголовок ≈ 810 Б.</summary>
        public const int MaxPerPacket = 16;

        public struct Entry
        {
            public ushort Index;      // позиция в массиве SaveLoadManager.npcBoats
            public Vector3 RealPos;   // CoordSpace.LocalToReal(boat.position)
            public Quaternion Rot;
            public Vector3 RealVel;   // Native velocity: metres per simulated second
            public short TargetIndex; // NPCBoatController.currentTargetIndex, -1 = нет цели
            public short DockIndex;   // NPCBoatController.currentDockIndex, -1 = не пришвартован
            public float ParkedTimer;
        }

        public long Tick;
        public float MotionRate = 1f; // all NPC entries in this capture share one rate
        public Entry[] Boats = System.Array.Empty<Entry>();
        private Entry[][] _pool;

        public MsgType Type => MsgType.NpcBoatState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Tick);
            int count = Boats != null ? Boats.Length : 0;
            if (count > byte.MaxValue) count = byte.MaxValue;
            w.Put((byte)count);
            w.Put(MotionRate);
            for (int i = 0; i < count; i++)
            {
                var e = Boats[i];
                w.Put(e.Index);
                w.PutVector3(e.RealPos);
                w.PutQuaternion(e.Rot);
                w.PutVector3(e.RealVel);
                w.Put(e.TargetIndex);
                w.Put(e.DockIndex);
                w.Put(e.ParkedTimer);
            }
        }

        public void Deserialize(NetDataReader r) => ReadEntries(r, reusePool: false);

        internal void DeserializeInto(NetDataReader r) => ReadEntries(r, reusePool: true);

        private void ReadEntries(NetDataReader r, bool reusePool)
        {
            Tick = r.GetLong();
            int count = r.GetByte();
            MotionRate = r.GetFloat();
            if (!WorldClockRates.ValidMotionRate(MotionRate)) throw new System.IO.InvalidDataException("Invalid NPC motion rate");
            if (count * 50 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated NPC boat entries");
            Entry[] entries;
            if (count == 0)
            {
                entries = System.Array.Empty<Entry>();
            }
            else if (reusePool && count <= MaxPerPacket)
            {
                if (_pool == null) _pool = new Entry[MaxPerPacket + 1][];
                entries = _pool[count] ?? (_pool[count] = new Entry[count]);
            }
            else
            {
                entries = new Entry[count];
            }
            Boats = entries;
            for (int i = 0; i < count; i++)
            {
                entries[i] = new Entry
                {
                    Index = r.GetUShort(),
                    RealPos = r.GetVector3(),
                    Rot = r.GetQuaternion(),
                    RealVel = r.GetVector3(),
                    TargetIndex = r.GetShort(),
                    DockIndex = r.GetShort(),
                    ParkedTimer = r.GetFloat(),
                };
            }
        }
    }
}
