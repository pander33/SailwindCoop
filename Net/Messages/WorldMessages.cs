using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Carries wind, sun and moon state, wave parameters and the host simulation rate.
    /// Wandering storm positions and activity travel separately in <see cref="StormStateMsg"/>.
    /// </summary>
    public sealed class EnvStateMsg : INetMessage
    {
        public long Tick;
        // wind (Wind.currentWind / currentBaseWind / windRotation — static)
        public Vector3 Wind;
        public Vector3 BaseWind;
        public Quaternion WindRot;
        // time / sun (Sun.sun.globalTime / localTime / timescale ; GameState.day)
        public float GlobalTime;
        public float LocalTime;
        public float Timescale;
        public bool HasSun;
        public float InitialTimescale;
        public int Day;
        // moon (Moon.instance.currentPhase)
        public float MoonPhase;
        // waves (WavesInertia: transform.rotation / currentInertia / currentMagnitude) —
        // mismatched sea state makes the host-authoritative boat sit under/above the client's water.
        public bool HasWaves;
        public Quaternion WavesRot;
        public float WavesInertia;
        public float WavesMagnitude;
        // вода (Crest)
        // CrestOceanTime задаёт фазу волн у хоста. CrestWaterSync плавно подводит часы клиента к этому времени.
        // OceanUpdaterCrest начинает цикл при загрузке сцены, поэтому на разных машинах один набор волн
        // может одновременно усиливаться и затухать. Передаём входы цикла: клиент сам пересчитывает
        // веса каждый кадр, и поверхность воды плавно реагирует на погоду между пакетами.
        public bool HasCrest;
        public float CrestOceanTime;
        public float CrestCurrentMult;
        public byte CrestWavesUp;
        public float CrestTargetInertiaAngle;
        public float CrestWindWavesWeight;
        // Host simulation rate. Zero marks a world pause. During shared sleep this is measured.
        public float HostTimeScale;
        public uint PauseRevision;
        // The two inputs of OceanUpdaterCrest.DCTInertiaUpdate that belong to the local player:
        // the inertia waves scale with GameState.distanceToLand and drop to a quarter while
        // GameState.eyesFullyClosed. The client runs the updater with the host's values, so its
        // sea is the one the host's boat floats on (Protocol 95).
        public float CrestDistanceToLand;
        public bool CrestEyesClosed;
        // Protocol 161: producer route, wave base correlation, active set mask, and all 3 sets'
        // actual weights and directions so followers replay waves at shared presentation tick R.
        public uint CrestSourceBubble;
        public uint CrestSourceEpoch;
        public uint CrestSourceLeader;
        public uint CrestBaseId;
        public byte CrestActiveMask;
        public float CrestInertia0Weight;
        public float CrestInertia1Weight;
        public float CrestWindDirection;
        public float CrestInertia0Direction;
        public float CrestInertia1Direction;

        public MsgType Type => MsgType.EnvState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Tick);
            w.PutVector3(Wind);
            w.PutVector3(BaseWind);
            w.PutQuaternion(WindRot);
            w.Put(GlobalTime);
            w.Put(LocalTime);
            w.Put(Timescale);
            w.Put(Day);
            w.Put(MoonPhase);
            w.Put(HasWaves);
            w.PutQuaternion(WavesRot);
            w.Put(WavesInertia);
            w.Put(WavesMagnitude);
            w.Put(HasCrest);
            w.Put(CrestOceanTime);
            w.Put(CrestCurrentMult);
            w.Put(CrestWavesUp);
            w.Put(CrestTargetInertiaAngle);
            w.Put(CrestWindWavesWeight);
            w.Put(HostTimeScale);
            w.Put(PauseRevision);
            w.Put(CrestDistanceToLand);
            w.Put(CrestEyesClosed);
            if (HasCrest)
            {
                w.Put(CrestSourceBubble);
                w.Put(CrestSourceEpoch);
                w.Put(CrestSourceLeader);
                w.Put(CrestBaseId);
                w.Put(CrestActiveMask);
                w.Put(CrestInertia0Weight);
                w.Put(CrestInertia1Weight);
                w.Put(CrestWindDirection);
                w.Put(CrestInertia0Direction);
                w.Put(CrestInertia1Direction);
            }
            w.Put(HasSun);
            if (HasSun) w.Put(InitialTimescale);
        }

        public void Deserialize(NetDataReader r)
        {
            Tick = r.GetLong();
            Wind = r.GetVector3();
            BaseWind = r.GetVector3();
            WindRot = r.GetQuaternion();
            GlobalTime = r.GetFloat();
            LocalTime = r.GetFloat();
            Timescale = r.GetFloat();
            Day = r.GetInt();
            MoonPhase = r.GetFloat();
            HasWaves = r.GetBool();
            WavesRot = r.GetQuaternion();
            WavesInertia = r.GetFloat();
            WavesMagnitude = r.GetFloat();
            HasCrest = r.GetBool();
            CrestOceanTime = r.GetFloat();
            CrestCurrentMult = r.GetFloat();
            CrestWavesUp = r.GetByte();
            CrestTargetInertiaAngle = r.GetFloat();
            CrestWindWavesWeight = r.GetFloat();
            HostTimeScale = r.GetFloat();
            PauseRevision = r.GetUInt();
            CrestDistanceToLand = r.GetFloat();
            CrestEyesClosed = r.GetBool();
            if (HasCrest)
            {
                CrestSourceBubble = r.GetUInt();
                CrestSourceEpoch = r.GetUInt();
                CrestSourceLeader = r.GetUInt();
                CrestBaseId = r.GetUInt();
                CrestActiveMask = r.GetByte();
                CrestInertia0Weight = r.GetFloat();
                CrestInertia1Weight = r.GetFloat();
                CrestWindDirection = r.GetFloat();
                CrestInertia0Direction = r.GetFloat();
                CrestInertia1Direction = r.GetFloat();
            }
            else
            {
                CrestSourceBubble = CrestSourceEpoch = CrestSourceLeader = CrestBaseId = 0u;
                CrestActiveMask = 0;
                CrestInertia0Weight = CrestInertia1Weight = 0f;
                CrestWindDirection = CrestInertia0Direction = CrestInertia1Direction = 0f;
            }
            HasSun = r.GetBool();
            InitialTimescale = HasSun ? r.GetFloat() : 0f;
            if (!IsFinite(GlobalTime) || !IsFinite(LocalTime) || !IsFinite(Timescale) || Timescale < 0f ||
                !IsFinite(HostTimeScale) || HostTimeScale < 0f ||
                (HasSun && (!IsFinite(InitialTimescale) || InitialTimescale < 0f)))
                throw new System.IO.InvalidDataException("Invalid environment time values");
            if (HasCrest && !CrestInputsFinite())
                throw new System.IO.InvalidDataException("Invalid Crest values");
        }

        // The sender reuses this DTO and the wire always carries these fields, even
        // without a renderer. Never label an old water sample with a fresh tick.
        internal void ResetCrestSample()
        {
            HasCrest = false;
            CrestOceanTime = CrestCurrentMult = CrestTargetInertiaAngle = 0f;
            CrestWindWavesWeight = CrestDistanceToLand = 0f;
            CrestWavesUp = 0;
            CrestEyesClosed = false;
            CrestSourceBubble = CrestSourceEpoch = CrestSourceLeader = CrestBaseId = 0u;
            CrestActiveMask = 0;
            CrestInertia0Weight = CrestInertia1Weight = 0f;
            CrestWindDirection = CrestInertia0Direction = CrestInertia1Direction = 0f;
        }

        internal bool CrestInputsFinite() =>
            IsFinite(CrestOceanTime) && CrestOceanTime >= 0f && CrestOceanTime <= WavePhasesMsg.MaxOceanTime &&
            IsFinite(CrestCurrentMult) && CrestWavesUp <= 1 &&
            IsFinite(CrestTargetInertiaAngle) && IsFinite(CrestDistanceToLand) &&
            CrestActiveMask <= 7 &&
            ValidWeight(CrestWindWavesWeight) && ValidWeight(CrestInertia0Weight) && ValidWeight(CrestInertia1Weight) &&
            ValidDirection(CrestWindDirection) && ValidDirection(CrestInertia0Direction) && ValidDirection(CrestInertia1Direction);

        private static bool ValidWeight(float w) => IsFinite(w) && w >= 0f && w <= WavePhasesMsg.MaxWaveWeight;
        private static bool ValidDirection(float d) => IsFinite(d) && System.Math.Abs(d) <= 720f;
        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    /// <summary>Client -> host: the wind vector the held WindTotemOrb wants to force.</summary>
    public sealed class WindRequestMsg : INetMessage
    {
        public Vector3 Wind;
        public string OrbId = "";
        public uint RequestId;

        public MsgType Type => MsgType.WindRequest;

        public void Serialize(NetDataWriter w) { w.PutVector3(Wind); w.Put(OrbId); w.Put(RequestId); }
        public void Deserialize(NetDataReader r) { Wind = r.GetVector3(); OrbId = r.GetString(); RequestId = r.GetUInt(); }
    }

    public sealed class StormStateMsg : INetMessage
    {
        public Vector3[] Pos = System.Array.Empty<Vector3>();
        public bool[] Active = System.Array.Empty<bool>();
        public float Distance;
        public float TotemAttraction;
        public uint Revision;
        public long Tick;
        public ushort BetterStormEnabled;

        public MsgType Type => MsgType.StormState;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Pos.Length);
            for (int i = 0; i < Pos.Length; i++) { w.PutVector3(Pos[i]); w.Put(Active[i]); }
            w.Put(Distance);
            w.Put(TotemAttraction); w.Put(Revision); w.Put(Tick);
            w.Put(BetterStormEnabled);
        }

        public void Deserialize(NetDataReader r)
        {
            int n = r.GetByte();
            if (n * 13 + 22 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated storm state");
            Pos = new Vector3[n];
            Active = new bool[n];
            for (int i = 0; i < n; i++) { Pos[i] = r.GetVector3(); Active[i] = r.GetBool(); }
            Distance = r.GetFloat();
            TotemAttraction = r.GetFloat(); Revision = r.GetUInt(); Tick = r.GetLong();
            BetterStormEnabled = r.GetUShort();
        }
    }

    public enum SleepPhase : byte { Awake, Begin, Sleeping, Wake, Cancel }

    public enum SleepSource : byte { Exhaustion, Bed, ItemBed, Tavern, Onsen }

    public enum SleepReply : byte { Applied, ObsoleteCycle, MissingTarget }

    /// <summary>Scene/hierarchy path for static inputs; host item identity for movable beds.
    /// No position, eligibility, payment or personal needs are sent.</summary>
    public sealed class SleepAddress
    {
        public SleepSource Source;
        public string Path = "";
        public int InstanceId, PrefabIndex;
        public bool Timeskip;
        public void Write(NetDataWriter writer)
        {
            writer.Put((byte)Source); writer.Put(Path ?? "");
            writer.Put(InstanceId); writer.Put(PrefabIndex); writer.Put(Timeskip);
        }
        public void Read(NetDataReader reader)
        {
            Source = (SleepSource)reader.GetByte(); Path = reader.GetString(1024);
            InstanceId = reader.GetInt(); PrefabIndex = reader.GetInt(); Timeskip = reader.GetBool();
            if (Source > SleepSource.Onsen) throw new System.IO.InvalidDataException("Unknown sleep source");
        }
    }

    /// <summary>ReliableOrdered absolute target. Islands keep their original scene:ordinal key.
    /// A cabin appends the slot, vessel identity and observed manifest generation.</summary>
    public sealed class HouseDoorMsg : INetMessage
    {
        public ushort Door;
        public bool Open;
        public ushort BoatIndex;
        public System.Guid VesselId;
        public uint Generation;
        public MsgType Type => MsgType.HouseDoor;
        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Door);
            writer.Put(Open);
            if (BoatIndex == 0 && VesselId == System.Guid.Empty && Generation == 0) return;
            ValidateCabin();
            writer.Put(BoatIndex);
            BubbleWire.PutGuid(writer, VesselId);
            writer.Put(Generation);
        }
        public void Deserialize(NetDataReader reader)
        {
            Door = reader.GetUShort();
            Open = reader.GetBool();
            BoatIndex = 0;
            VesselId = System.Guid.Empty;
            Generation = 0;
            // Four bytes including MsgType are a complete island frame. Any extension is a full cabin address.
            if (reader.AvailableBytes == 0) return;
            if (reader.AvailableBytes != 22) throw new System.IO.InvalidDataException("Invalid cabin door address length");
            BoatIndex = reader.GetUShort();
            VesselId = BubbleWire.ReadGuid(reader);
            Generation = reader.GetUInt();
            ValidateCabin();
        }
        private void ValidateCabin()
        {
            if (BoatIndex == 0 || BoatIndex == ushort.MaxValue || VesselId == System.Guid.Empty || Door > byte.MaxValue)
                throw new System.IO.InvalidDataException("Invalid cabin door address");
        }
    }

    /// <summary>Authenticated client -> host, ReliableOrdered. Absolute phase of one actor/request
    /// cycle. Begin allocates the cycle from sender + RequestId; later phases name it explicitly.
    /// Baseline is a quiet query. Retries reuse RequestId and never replay native payment/UI.
    /// Missing targets produce a technical ack; session teardown discards all cycle IDs.</summary>
    public sealed class SleepRequestMsg : INetMessage
    {
        public uint RequestId = 1;
        public uint CycleActor, CycleId;
        public SleepPhase Phase = SleepPhase.Begin;
        public bool Baseline;
        public SleepAddress Address = new SleepAddress();
        public MsgType Type => MsgType.SleepRequest;
        public void Serialize(NetDataWriter writer)
        {
            writer.Put(RequestId); writer.Put(CycleActor); writer.Put(CycleId);
            writer.Put((byte)Phase); writer.Put(Baseline); Address.Write(writer);
        }
        public void Deserialize(NetDataReader reader)
        {
            RequestId = reader.GetUInt(); CycleActor = reader.GetUInt(); CycleId = reader.GetUInt();
            Phase = (SleepPhase)reader.GetByte(); Baseline = reader.GetBool(); Address.Read(reader);
            if (Phase > SleepPhase.Cancel || (!Baseline && (RequestId == 0 ||
                (Phase == SleepPhase.Awake && Address.Source != SleepSource.Onsen))))
                throw new System.IO.InvalidDataException("Invalid sleep request header");
        }
    }

    /// <summary>Client -> host, ReliableOrdered, on change and every 2 s. What the host needs to
    /// decide on the shared sleep: it starts when every loaded player is InBed or Wants, unless all
    /// are Rested where time cannot be skipped; at sea it ends early when everyone is Rested.
    /// Optional 4-byte trailer carries bubble-leader pacing telemetry for adaptive sea sleep.</summary>
    public sealed class SleepPresenceMsg : INetMessage
    {
        public const byte InBed = 1;      // lies in a bed
        public const byte Wants = 2;      // asleep by himself, or lying in a house bed
        public const byte Rested = 4;     // the game would not put this player to sleep (99 and above)
        public const byte Tavern = 8;     // paid for a tavern night
        public const byte Timeskip = 16;  // ashore, in a tavern, or the boat is moored
        public const byte MorningWindow = 32; // local solar time is within vanilla tavern/house morning [7, 10)
        public const byte Afk = 64;           // awake locally with no player input for SharedSleepTiming.AfkThresholdSeconds
        public const byte BlackoutReady = 128; // blackout fade reached full black (ready for fast blackout cruise)

        public const byte HazardNearLand = 1;
        public const byte HazardNearVessel = 2;
        public const byte HazardHeavyStorm = 4;
        public const byte HazardVrHeadset = 8;
        public const byte HazardMenuOpen = 16;
        public const byte HazardRenderSheddingActive = 32;
        public const byte AllHazardFlagsMask = 63;

        public const byte MaxWireSeaRate = 64;

        public byte Flags;
        public byte MaxSupportedSeaRate;
        public byte SustainableSeaRate;
        public byte ProximityCapRate;
        public byte HazardFlags;

        public bool HasTelemetry =>
            MaxSupportedSeaRate != 0 || SustainableSeaRate != 0 || ProximityCapRate != 0 || HazardFlags != 0;

        public MsgType Type => MsgType.SleepPresence;

        public void Serialize(NetDataWriter writer)
        {
            if (MaxSupportedSeaRate > MaxWireSeaRate ||
                SustainableSeaRate > MaxWireSeaRate ||
                ProximityCapRate > MaxWireSeaRate ||
                (HazardFlags & ~AllHazardFlagsMask) != 0)
                throw new System.IO.InvalidDataException("SleepPresenceMsg telemetry exceeds wire bounds");

            writer.Put(Flags);
            if (HasTelemetry)
            {
                writer.Put(MaxSupportedSeaRate);
                writer.Put(SustainableSeaRate);
                writer.Put(ProximityCapRate);
                writer.Put(HazardFlags);
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            if (reader.AvailableBytes < 1)
                throw new System.IO.InvalidDataException("Truncated SleepPresenceMsg");

            Flags = reader.GetByte();
            MaxSupportedSeaRate = 0;
            SustainableSeaRate = 0;
            ProximityCapRate = 0;
            HazardFlags = 0;

            if (reader.AvailableBytes == 0)
                return;
            if (reader.AvailableBytes != 4)
                throw new System.IO.InvalidDataException("Invalid SleepPresenceMsg telemetry trailer");

            byte maxRate = reader.GetByte();
            byte sustRate = reader.GetByte();
            byte proxRate = reader.GetByte();
            byte hazards = reader.GetByte();
            if (maxRate > MaxWireSeaRate || sustRate > MaxWireSeaRate || proxRate > MaxWireSeaRate ||
                (hazards & ~AllHazardFlagsMask) != 0 ||
                (maxRate == 0 && sustRate == 0 && proxRate == 0 && hazards == 0))
                throw new System.IO.InvalidDataException("Invalid SleepPresenceMsg telemetry values");

            MaxSupportedSeaRate = maxRate;
            SustainableSeaRate = sustRate;
            ProximityCapRate = proxRate;
            HazardFlags = hazards;
        }
    }

    /// <summary>Host -> client, ReliableOrdered: full absolute sleep lifecycle and host revision.
    /// Requester/RequestId acknowledge only that actor's request; baseline/retry/echo are quiet.
    /// CycleActor/CycleId order delayed wake against competing begin; Address identifies its input.
    /// Tavern payment/bonus belong only to CycleActor, never to a receiving host singleton.</summary>
    public sealed class SleepStateMsg : INetMessage
    {
        public uint Revision, CycleActor, CycleId, Requester, RequestId;
        public SleepPhase Phase;
        public SleepReply Reply;
        public SleepAddress Address = new SleepAddress();
        public bool EntranceCommitted;
        public SleepAddress Entrance = new SleepAddress();
        public bool Sleeping => Phase == SleepPhase.Sleeping;

        public MsgType Type => MsgType.SleepState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Revision); w.Put(CycleActor); w.Put(CycleId); w.Put(Requester); w.Put(RequestId);
            w.Put((byte)Phase); w.Put((byte)Reply); Address.Write(w);
            w.Put(EntranceCommitted); Entrance.Write(w);
        }
        public void Deserialize(NetDataReader r)
        {
            Revision = r.GetUInt(); CycleActor = r.GetUInt(); CycleId = r.GetUInt(); Requester = r.GetUInt(); RequestId = r.GetUInt();
            Phase = (SleepPhase)r.GetByte(); Reply = (SleepReply)r.GetByte(); Address.Read(r);
            EntranceCommitted = r.GetBool(); Entrance.Read(r);
            if (Phase > SleepPhase.Cancel || Reply > SleepReply.MissingTarget ||
                ((Phase == SleepPhase.Begin || Phase == SleepPhase.Sleeping) && (CycleActor == 0 || CycleId == 0)))
                throw new System.IO.InvalidDataException("Invalid sleep state header");
        }
    }

    /// <summary>
    /// A forage item (game 0.40 <c>WorldItemSpawner</c>: mushrooms, coconuts) was picked up. Every
    /// machine spawns its own item at each spot, so the others remove theirs and take the spot's
    /// respawn time; the picked item itself reaches them as an ordinary shared item.
    /// <see cref="Spawner"/> is the spot's <c>itemSpawnerIndex</c>, <see cref="Cooldown"/> the value
    /// the taker's game wrote to <c>ItemSpawners.cooldowns</c>.
    /// </summary>
    public sealed class ForageTakenMsg : INetMessage
    {
        public int Spawner;
        public float Cooldown;

        public MsgType Type => MsgType.ForageTaken;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Spawner);
            w.Put(Cooldown);
        }

        public void Deserialize(NetDataReader r)
        {
            Spawner = r.GetInt();
            Cooldown = r.GetFloat();
        }
    }

    /// <summary>
    /// The host's Crest wave phase arrays, one per <c>ShapeGerstnerBatched</c> set.
    ///
    /// Gerstner height is <c>sin(k·x + _phases[i] + w_i·CurrentTime)</c>, so <c>_phases</c> is where
    /// the wave sits in space. Crest keeps waves stationary against the floating origin by folding
    /// each shift straight into that array:
    ///
    ///   <c>_phases[i] += dot(newOrigin, dir(_windDirectionAngle + _angleDegs[i])) * 2π/_wavelengths[i]</c>
    ///
    /// — using the wave direction **as it was at the instant of that shift**. The host accumulates its
    /// offset gradually over a voyage while that direction keeps turning; a joining client loads the
    /// same save and covers the identical distance in a single <c>instantShifting</c> burst at one
    /// direction. Both end on the same <c>outCurrentOffset</c> and on unrelated <c>_phases</c>.
    ///
    /// This is measured, not assumed. A dump from both machines (2026-08-13) shows the two inertia
    /// sets differing in all 112 phases by up to 5.8 rad out of 2π, while <c>_wavelengths</c> and
    /// <c>_angleDegs</c> match exactly — and the third set, the wind waves, whose
    /// <c>_windDirectionAngle</c> is permanently 0 and whose compensation is therefore
    /// history-independent, matches to the last bit. That contrast is the proof.
    ///
    /// Nothing derived repairs it: the divergence lives in the history, not in any current value. So
    /// the client adopts the host's array wholesale. Reliable and occasional — a few hundred floats
    /// every few seconds, not part of the 4 Hz environment snapshot.
    /// </summary>
    public sealed class WavePhasesMsg : INetMessage
    {
        public const int SetCount = 3;
        public const int MaxPhasesPerSet = 192;
        public const float MaxWaveWeight = 100f;
        public const float MaxOceanTime = 100000000f;
        public const float MaxRate = 2000f;
        public const float MaxOriginAbs = 10000000f;

        /// <summary>Producer route and monotonic wave base identifier.</summary>
        public uint SourceBubble, SourceEpoch, SourceLeader, BaseId;
        public long ServerTick;
        public float OceanTime, Rate;
        public uint PauseRevision;
        public float OriginX, OriginZ;
        public byte WavesUp, ActiveMask;
        public float CurrentMult, TargetInertiaAngle, WavesInertia, DistanceToLand;
        public bool EyesClosed;

        /// <summary>Per-set layout fingerprint, wind direction angle, weight, and phase arrays in fixed order: wind, inertia0, inertia1.</summary>
        public uint[] Layouts = new uint[SetCount];
        public float[] Directions = new float[SetCount];
        public float[] Weights = new float[SetCount];
        public float[][] Sets = new float[SetCount][];

        public MsgType Type => MsgType.WavePhases;

        public void Serialize(LiteNetLib.Utils.NetDataWriter w)
        {
            if (!ValidHeader())
                throw new System.IO.InvalidDataException("Invalid WavePhases header");
            w.Put(SourceBubble);
            w.Put(SourceEpoch);
            w.Put(SourceLeader);
            w.Put(BaseId);
            w.Put(ServerTick);
            w.Put(OceanTime);
            w.Put(Rate);
            w.Put(PauseRevision);
            w.Put(OriginX);
            w.Put(OriginZ);
            w.Put(WavesUp);
            w.Put(ActiveMask);
            w.Put(CurrentMult);
            w.Put(TargetInertiaAngle);
            w.Put(WavesInertia);
            w.Put(DistanceToLand);
            w.Put(EyesClosed);
            for (int s = 0; s < SetCount; s++)
            {
                if (!ValidSet(s))
                    throw new System.IO.InvalidDataException("Invalid WavePhases set " + s);
                w.Put(Layouts[s]);
                w.Put(Directions[s]);
                w.Put(Weights[s]);
                float[] a = Sets[s];
                w.Put((ushort)a.Length);
                for (int i = 0; i < a.Length; i++) w.Put(a[i]);
            }
        }

        public void Deserialize(LiteNetLib.Utils.NetDataReader r)
        {
            SourceBubble = r.GetUInt();
            SourceEpoch = r.GetUInt();
            SourceLeader = r.GetUInt();
            BaseId = r.GetUInt();
            ServerTick = r.GetLong();
            OceanTime = r.GetFloat();
            Rate = r.GetFloat();
            PauseRevision = r.GetUInt();
            OriginX = r.GetFloat();
            OriginZ = r.GetFloat();
            WavesUp = r.GetByte();
            ActiveMask = r.GetByte();
            CurrentMult = r.GetFloat();
            TargetInertiaAngle = r.GetFloat();
            WavesInertia = r.GetFloat();
            DistanceToLand = r.GetFloat();
            EyesClosed = r.GetBool();
            Layouts = new uint[SetCount];
            Directions = new float[SetCount];
            Weights = new float[SetCount];
            Sets = new float[SetCount][];
            if (!ValidHeader())
                throw new System.IO.InvalidDataException("Invalid WavePhases header");
            for (int s = 0; s < SetCount; s++)
            {
                Layouts[s] = r.GetUInt();
                Directions[s] = r.GetFloat();
                Weights[s] = r.GetFloat();
                int len = r.GetUShort();
                if (len <= 0 || len > MaxPhasesPerSet || len > r.AvailableBytes / 4)
                    throw new System.IO.InvalidDataException("Invalid WavePhases phase count");
                var a = new float[len];
                for (int i = 0; i < len; i++) a[i] = r.GetFloat();
                Sets[s] = a;
                if (!ValidSet(s))
                    throw new System.IO.InvalidDataException("Invalid WavePhases set " + s);
            }
        }

        internal bool ValidHeader() =>
            SourceBubble != 0u && SourceEpoch != 0u && SourceLeader != 0u && BaseId != 0u &&
            ServerTick > 0L &&
            Finite(OceanTime) && OceanTime >= 0f && OceanTime <= MaxOceanTime &&
            Finite(Rate) && Rate >= 0f && Rate <= MaxRate &&
            Finite(OriginX) && System.Math.Abs(OriginX) < MaxOriginAbs &&
            Finite(OriginZ) && System.Math.Abs(OriginZ) < MaxOriginAbs &&
            WavesUp <= 1 && ActiveMask <= 7 &&
            Finite(CurrentMult) && Finite(TargetInertiaAngle) &&
            Finite(WavesInertia) && WavesInertia >= 0f && WavesInertia <= 500f &&
            Finite(DistanceToLand) &&
            Layouts != null && Layouts.Length == SetCount &&
            Directions != null && Directions.Length == SetCount &&
            Weights != null && Weights.Length == SetCount &&
            Sets != null && Sets.Length == SetCount;

        internal bool ValidSet(int s)
        {
            if (s < 0 || s >= SetCount) return false;
            float[] phases = Sets[s];
            if (Layouts[s] == 0u || !Finite(Directions[s]) || System.Math.Abs(Directions[s]) > 720f ||
                !Finite(Weights[s]) || Weights[s] < 0f || Weights[s] > MaxWaveWeight ||
                phases == null || phases.Length == 0 || phases.Length > MaxPhasesPerSet)
                return false;
            for (int i = 0; i < phases.Length; i++)
                if (!Finite(phases[i]) || System.Math.Abs(phases[i]) > MaxOceanTime) return false;
            return true;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }
}
