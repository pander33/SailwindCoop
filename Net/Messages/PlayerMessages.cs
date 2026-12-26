using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    public sealed class PlayerStateMsg : INetMessage
    {
        public uint NetId;
        // Per connection, independent of clock corrections and bubble membership.
        public uint PoseSequence;
        // Issued by WorldServer on a vessel join or shore recovery.
        public uint PoseEpoch;
        public long Tick;
        public CoordFrame Frame;
        public ushort BoatIndex;  // valid when Frame == Boat, else NoBoat/ushort.MaxValue
        public Vector3 Pos;       // meaning depends on Frame (real space, or boat-local)
        public Quaternion Rot;    // world rotation, or boat-local rotation
        public Quaternion HeadRot; // world rotation, or boat-local head/camera rotation
        public Vector3 Vel;       // velocity in the same frame, for extrapolation (may be zero)
        public bool Crouch;       // local player crouch intent for remote avatar animation

        // сигналы анимации, снятые у отправителя
        // Vel служит для экстраполяции позы и может включать движение лодки. Чтобы стоящий на палубе
        // игрок не выглядел шагающим, отправитель измеряет скорость и поворот CharacterController
        // относительно опоры (на борту это walkCol). Пока мир загружается, HasLocalAnim равен false:
        // получатель временно вычисляет анимацию по Vel и Rot.
        public bool HasLocalAnim;
        public float MoveSpeed;   // м/с в плоскости, относительно опоры
        public float TurnRate;    // град/с рыскания, относительно опоры

        // руки (Protocol 84)
        // Точки хвата идут в кадре передаваемой позы игрока (Pos/Rot): он общий для обеих машин
        // и не зависит ни от лодки, ни от плавающего начала координат. Вектор руки пишется в
        // пакет только при выставленном бите.
        public const byte HandRight = 1;
        public const byte HandLeft = 2;
        public byte Hands;
        public Vector3 HandR;
        public Vector3 HandL;

        // лежит в койке (Protocol 86)
        // Бит в том же байте Hands. LieHead — точка головы, LieDir — направление от головы к
        // ногам. Оба в кадре Frame, как Pos (палуба лодки или реальное пространство), а не в
        // кадре позы игрока: койка неподвижна, а игрок в ней вертит головой. Пишутся в пакет
        // только при этом бите.
        public const byte Lying = 4;
        public const byte Sitting = 0x80;   // bit 7 marks sitting; bits 3–6 encode StepSignal
        public const byte SitLedge = 1;
        public const byte SitLeanBack = 2;
        public const byte SitLeanRail = 4;
        public byte SitFlags;
        public byte Alcohol;
        public Vector3 LieHead;
        public Vector3 LieDir;

        // жест (Protocol 85)
        // Emote — значение Sync.EmoteId, 0 = жеста нет. EmoteTick — момент начала по часам хоста:
        // получатель считает фазу жеста от него, поэтому жест идёт у всех одинаково, а потеря
        // отдельных пакетов ничего не сбивает. Пишется в пакет только при ненулевом Emote.
        public byte Emote;
        public long EmoteTick;

        // Unbought shop item held in hand (Protocol 149): visual-only preview for other players
        // until purchased (when ItemSync takes over). Written only when UnsoldHeldPrefab > 0.
        public int UnsoldHeldPrefab;
        public Vector3 UnsoldHeldPos;
        public Quaternion UnsoldHeldRot = Quaternion.identity;

        public MsgType Type => MsgType.PlayerState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
            w.Put(PoseSequence);
            w.Put(PoseEpoch);
            w.Put(Tick);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutQuaternion(HeadRot);
            w.PutVector3(Vel);
            w.Put(Crouch);
            w.Put(HasLocalAnim);
            w.Put(MoveSpeed);
            w.Put(TurnRate);
            w.Put(Hands);
            if ((Hands & HandRight) != 0) w.PutVector3(HandR);
            if ((Hands & HandLeft) != 0) w.PutVector3(HandL);
            if ((Hands & Lying) != 0) { w.PutVector3(LieHead); w.PutVector3(LieDir); }
            if ((Hands & Sitting) != 0) w.Put(SitFlags);
            w.Put(Emote);
            if (Emote != 0) w.Put(EmoteTick);
            w.Put(Alcohol);
            bool hasUnsoldHeld = UnsoldHeldPrefab > 0;
            w.Put(hasUnsoldHeld);
            if (hasUnsoldHeld)
            {
                w.Put(UnsoldHeldPrefab);
                w.PutVector3(UnsoldHeldPos);
                w.PutQuaternion(UnsoldHeldRot);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
            PoseSequence = r.GetUInt();
            PoseEpoch = r.GetUInt();
            Tick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            HeadRot = r.GetQuaternion();
            Vel = r.GetVector3();
            Crouch = r.GetBool();
            HasLocalAnim = r.GetBool();
            MoveSpeed = r.GetFloat();
            TurnRate = r.GetFloat();
            Hands = r.GetByte();
            HandR = (Hands & HandRight) != 0 ? r.GetVector3() : Vector3.zero;
            HandL = (Hands & HandLeft) != 0 ? r.GetVector3() : Vector3.zero;
            bool lying = (Hands & Lying) != 0;
            LieHead = lying ? r.GetVector3() : Vector3.zero;
            LieDir = lying ? r.GetVector3() : Vector3.zero;
            SitFlags = (Hands & Sitting) != 0 ? r.GetByte() : (byte)0;
            Emote = r.GetByte();
            EmoteTick = Emote != 0 ? r.GetLong() : 0L;
            Alcohol = r.GetByte();
            if (r.GetBool())
            {
                int prefab = r.GetInt();
                Vector3 pos = r.GetVector3();
                Quaternion rot = r.GetQuaternion();
                if (prefab > 0)
                {
                    UnsoldHeldPrefab = prefab;
                    UnsoldHeldPos = pos;
                    UnsoldHeldRot = rot;
                }
                else
                {
                    UnsoldHeldPrefab = 0;
                    UnsoldHeldPos = Vector3.zero;
                    UnsoldHeldRot = Quaternion.identity;
                }
            }
            else
            {
                UnsoldHeldPrefab = 0;
                UnsoldHeldPos = Vector3.zero;
                UnsoldHeldRot = Quaternion.identity;
            }
        }
    }

    /// <summary>
    /// What hangs in one player's belt (the game's five <c>GPButtonInventorySlot</c>s). Belt items
    /// are player-local and are not in the shared item set, so the others show a visual copy on
    /// that player's avatar from this. <see cref="Prefabs"/> holds the prefab index per slot (0 =
    /// empty), <see cref="Lit"/> one bit per slot for a burning lamp. Sent on change and repeated
    /// now and then for players who joined later. The host takes <see cref="NetId"/> from the
    /// sending connection, as for <c>PlayerState</c>.
    /// </summary>
    public sealed class BeltStateMsg : INetMessage
    {
        public const int Slots = 5;

        public uint NetId;
        public int[] Prefabs = new int[Slots];
        public byte Lit;

        public MsgType Type => MsgType.BeltState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
            for (int i = 0; i < Slots; i++) w.Put(Prefabs != null && i < Prefabs.Length ? Prefabs[i] : 0);
            w.Put(Lit);
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
            Prefabs = new int[Slots];
            for (int i = 0; i < Slots; i++) Prefabs[i] = r.GetInt();
            Lit = r.GetByte();
        }
    }

    /// <summary>
    /// Sent when a player switches to a different NPC avatar appearance. The host
    /// rebroadcasts it to other clients so they can restyle or rebuild that player's
    /// remote avatar.
    /// </summary>
    public sealed class AvatarChangeMsg : INetMessage
    {
        public uint NetId;                  // the player whose avatar changed
        public string BundleFile = "";      // NPC appearance wire key (field name kept for wire clarity)

        public MsgType Type => MsgType.AvatarChange;

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
            w.Put(BundleFile ?? "");
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
            BundleFile = r.GetString();
        }
    }

    /// <summary>
    /// 48 kHz mono Opus voice frame (always sent Unreliable on InteractiveChannel, never upgraded).
    /// Client -> host ignores <see cref="SpeakerNetId"/>; the host stamps it from the sender peer.
    /// </summary>
    public sealed class VoiceDataMsg : INetMessage
    {
        public const int MaxPayloadBytes = 240;

        public uint SpeakerNetId;
        public ushort Sequence;
        public byte Flags;
        public int Length;
        public byte[] Buffer = new byte[MaxPayloadBytes];

        public MsgType Type => MsgType.VoiceData;

        public void Serialize(NetDataWriter w)
        {
            int len = Length;
            if (len < 0) len = 0;
            if (Buffer == null) len = 0;
            else if (len > Buffer.Length) len = Buffer.Length;
            if (len > MaxPayloadBytes) len = MaxPayloadBytes;

            w.Put(SpeakerNetId);
            w.Put(Sequence);
            w.Put(Flags);
            w.Put((byte)len);
            if (len > 0) w.Put(Buffer, 0, len);
        }

        public void Deserialize(NetDataReader r) => DeserializeInto(r);

        internal void DeserializeInto(NetDataReader r)
        {
            SpeakerNetId = r.GetUInt();
            Sequence = r.GetUShort();
            Flags = r.GetByte();
            int len = r.GetByte();
            if (len > MaxPayloadBytes || len > r.AvailableBytes)
                throw new System.IO.InvalidDataException("voice payload length " + len);
            if (Buffer == null || Buffer.Length < MaxPayloadBytes)
                Buffer = new byte[MaxPayloadBytes];
            if (len > 0) r.GetBytes(Buffer, len);
            Length = len;
        }
    }
}
