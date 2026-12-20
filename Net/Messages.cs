using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Wire message type. One byte, prepended to every payload (F1).
    /// NEVER renumber existing values — only append. Renumbering breaks the
    /// version contract for anyone on an older build.
    /// </summary>
    public enum MsgType : byte
    {
        // --- handshake / session (ReliableOrdered) ---
        Hello = 1,        // client -> host : version + worldId + name
        HelloAck = 2,     // host -> client : accepted, assigned NetId, server tick
        Reject = 3,       // host -> client : refused, with reason
        Disconnect = 4,   // both          : graceful leave, reason

        // --- clock (Unreliable) ---
        TimeSync = 10,    // both          : round-trip clock estimation (F4)

        // --- object lifecycle (ReliableOrdered) — Stage 1+ ---
        SpawnObject = 20,
        DespawnObject = 21,

        // --- state snapshots (Unreliable) — Stage 1+ ---
        PlayerState = 30,
        BoatState = 31,
        EnvState = 32,
        ControlState = 33,
        AnchorState = 34,
        MooringState = 35,
        BoatDamageState = 36,

        // --- discrete control events (ReliableOrdered) — Stage 1+ ---
        ControlEvent = 40,

        // --- interaction (ReliableOrdered) — Stage 2 ---
        InteractRequest = 50,
        ControlRequest = 51,   // client -> host : "I adjusted rope #i to this length"
        SteerRequest = 52,     // client -> host : "I turned wheel #i to this input"
        MooringRequest = 53,   // client -> host : "I unmoored rope #i"
        // 54 was HoldRequest (pump hold); reserved since protocol 98.
        DamageRequest = 55,    // client -> host : "I repaired/bailed the boat damage state"
        PushRequest = 56,      // client -> host : "I pushed a boat/sail/dock collider this frame"
        LightState = 57,       // host -> client : shared lantern/light state
        LightRequest = 58,     // client -> host : requested lantern/light state change
        ItemState = 59,        // host -> client : replicated physical item pose/state
        ItemRequest = 60,      // client -> host : pickup/drop/held-pose/held-action item intent
        ItemExtra = 62,        // host -> client : per-type item state (cooking/consumption)
        WindRequest = 63,      // client -> host : "I'm steering the wind with a held WindTotemOrb"
        ShopRequest = 64,      // client -> host : "buy this unsold item / sell this held item"
        ShopResult = 65,       // host -> client : buy/sell outcome (ok or reason) for notifications
        FishCatch = 66,        // client -> host : "I caught a fish (prefab P) here" — host authors the real item
        CargoResult = 67,      // host -> client : cargo load/unload outcome; withdraw tells the client to take the item
        StormState = 68,       // host -> client : wandering-storm positions + active flags (re-anchor drift)
        SleepState = 69,       // host -> client : host fell asleep / woke (shared blackout + time-skip)
        MissionJournal = 70,   // host -> client : the shared mission journal (read-only mirror)
        MissionReward = 71,    // host -> client : credit a mission delivery payout to the client's own wallet
        MissionAccept = 72,    // client -> host : "accept THIS mission" (full spec — offers differ per machine)
        MissionAbandon = 73,   // client -> host : "abandon the mission in slot N"
        BoatPurchase = 74,     // both : a purchasable boat was bought — mark it purchased on the other peer
        AvatarChange = 75,     // both : this player switched to a different avatar bundle mid-session

        // --- save streaming (ReliableOrdered) — host streams its world save to a joining client ---
        SaveSnapshotBegin = 76, // host -> client : a save transfer is starting (total size, chunk count, game version)
        SaveSnapshotChunk = 77, // host -> client : one chunk of the serialized SaveContainer bytes
        SaveSnapshotEnd = 78,   // host -> client : transfer complete (final signal; client merges + loads)
        ClientWorldLoaded = 79, // client -> host : "I finished (or failed) loading your world" — host lifts the join-pause

        RodState = 80,          // both : fishing-rod cast visual — bobber real-pos + line length + rod bend from the holder
        WavePhases = 81,        // host -> client : Crest Gerstner _phases arrays (see WavePhasesMsg)
        NpcBoatState = 82,      // host -> client : AI ship poses + AI inputs, batched (see NpcBoatStateMsg)
        SessionRoster = 83,     // host -> client : crew list, join state, ping and boat
        GameplayNotice = 84,    // host -> client : short co-op notification
        MissionDeliver = 85,    // client -> host : mission good carried by the client reached a port
        MissionDeliverResult = 86, // host -> client : delivery result for the UI
        HatchSnapshot = 87,     // host -> client : initial hatch state, never an interaction event
        ItemOperationRequest = 89,
        ItemOperationResult = 90,
        WheelLockRequest = 91,
        MooringCarryRequest = 92,
        MooringCarryState = 93,
        ChartRequest = 94,
        ChartState = 95,
        DirtRequest = 96,
        DirtState = 97,
        OrbRequest = 98,
        OrbState = 99,
        InstrumentRequest = 100,
        InstrumentState = 101,
        RefitRequest = 102,
        RefitState = 103,
        SleepRequest = 104,     // client -> host : addressed absolute shared-sleep transition
        ResyncRequest = 105,    // client -> host : send the current value of a change-only state stream
        HouseDoor = 106,        // client -> host : requested target; host -> clients : island house door target
        AnchorRequest = 88,     // client -> host : pickup/held pose/drop of the addressed boat anchor

        // --- mod sharing (ReliableOrdered) — between HelloAck and the world transfer ---
        ModManifest = 107,      // host -> client : the host's shared mods (plugins, files, hashes)
        ModSyncResult = 108,    // client -> host : proceed with the join / leaving
#if !THUNDERSTORE
        // 109-111 are not compiled into the Thunderstore edition; the numbers stay reserved there.
        ModFileRequest = 109,   // client -> host : send file F of mod M (manifest indices)
        ModFileChunk = 110,     // host -> client : one chunk of a requested mod file
        ModFileEnd = 111,       // host -> client : requested file complete or refused
#endif
        SleepPresence = 112,    // client -> host : in bed / wants to sleep / rested (ReliableOrdered, on change)
        MoneyTransfer = 113,    // client -> host -> client : one player gives money to another (ReliableOrdered)
        MoneyOffer = 114,       // client -> host -> client : a hand held out with money, its withdrawal, or its taking
        WalletState = 115,      // host -> client : shared wallet on/off and the host's balance (ReliableOrdered, on change)
        WalletDelta = 116,      // client -> host : what the client spent from or added to the shared wallet
        ShopTaken = 117,        // buyer -> host -> others : this shelf place of a shop was bought out
        DiceRequest = 118,      // client -> host : one dice table action (place, join, roll, keep, bank, pause, remove)
        DiceState = 119,        // host -> client : full state of one dice table (ReliableOrdered, on change)
        DiceResult = 120,       // host -> client : answer to a DiceRequest by RequestId
        DiceBaseline = 121,     // host -> client : ids of all existing dice tables, sent after their states
        DiceJournal = 122,      // host -> client : summary of completed dice matches for reading
        ForageTaken = 123,      // taker -> host -> others : the item of this forage spot was picked up
        BeltState = 124,        // player -> host -> others : what hangs in a player's five belt slots (visual only)
        PumpStroke = 125,       // operator -> host -> observers : actual pump motion since the previous batch
        OarStroke = 126,        // guest -> host : accumulated force and torque of actual rowing
        EconomyState = 127,     // host -> client : Economy Overhaul markets, currencies and demand events (ReliableOrdered, on change)
        EconomyDelta = 128,     // client -> host : what a client's trade did to markets and currencies
        FinancedCargo = 129,    // host -> client : full set of cargo reserved for host finance
        OfficeState = 130,      // host -> client : Economy Overhaul trade offices (its OfficeState fields, ReliableOrdered, on change)
        CrewNote = 131,         // player -> host -> observers: optional instruments and horn
        HookAttachment = 132,   // HooksHangMore requests and committed attachments
        SailDamage = 133,       // Sail Damage snapshots and repairs
        PetState = 134,         // FurstMate world and pose data
        PetRequest = 135,       // FurstMate guest interactions
        PostalBoardRequest = 136,
        PostalBoard = 137,
        TradeSale = 138,
        TradeSaleReceipt = 139,
        PauseRequest = 140,
        PauseState = 141,
        SoupMugState = 142,     // BetterStoves SoupMug nutrition/heat/spoil on a mug (ShipItemBottle)
        BoatColorState = 143,   // BoatColors live hull/roof/trim color update
        TarpState = 144,        // TentandPlank live tarp/tent snapshot
        KeepsakeState = 145,    // Sailor's Keepsakes racks/stands, Mjolnir storm relay, incense smoke
        PlayerHomeState = 146,  // PlayerHome owned home/tavern ids (baseline & live claims)
        FishingBoatState = 147, // BetterNPCBoats pooled fishing boat poses & visual flags
        EncounterState = 148,   // RandomEncounters host-driven fog, fishing bonanza, storm params, wreckage & whales
        LeopardState = 149,     // HMS Leopard bell, gunports, cannons/carriages, cutter launch/hoist & rowing
        AlarmClockState = 150,
        ClimateState = 151,
        ThrowingHookPull = 152,
        SailPaint = 153,
        SeaLife = 155,
        TradePurchase = 156,
        EconomicEventsState = 157,
        PlayerSound = 158,      // player -> host -> observers : avatar action sound (eat, drink, pipe, clink, clap)
        ChartCursor = 159,      // navigator -> host -> observers : live map table cursor/preview
        VoiceData = 160,        // speaker -> host -> nearby peers : 48 kHz mono Opus voice frame (Unreliable)
        BetterPortsDock = 161,
        ClotheslineRequest = 162,
        ClotheslineState = 163,
        VittlesAction = 164,
        OvenDoorRequest = 165,
        VittlesPourRequest = 166,
    }

    /// <summary>Which shop transaction a <see cref="ShopRequestMsg"/> asks the host to perform.</summary>
    public enum ShopKind : byte
    {
        Buy = 0,   // client buys an unsold shop item (host gold pays; item handed to the client)
        Sell = 1,  // client sells a held item (host gold credited; item destroyed)
    }

    /// <summary>Why a <see cref="ShopResultMsg"/> reports failure.</summary>
    public enum ShopFailReason : byte
    {
        None = 0,
        NotEnoughMoney = 1,
        ItemNotFound = 2,
        ShopNotFound = 3,
    }

    /// <summary>Why the host refused a client (sent in Reject).</summary>
    public enum RejectReason : byte
    {
        None = 0,
        ProtocolMismatch = 1,
        ModVersionMismatch = 2,   // sent only by hosts up to 0.4.2; later hosts accept any version of the same protocol
        WorldMismatch = 3,
        ServerFull = 4,
        AlreadyConnected = 5,
        SessionLocked = 6,
        GameBuildMismatch = 7,
    }

    public enum MemberJoinState : byte
    {
        Handshaking = 0,
        Queued = 1,
        ReceivingWorld = 2,
        LoadingWorld = 3,
        Ready = 4,
        Failed = 5,
        CheckingMods = 6,   // the host sent its mod list and waits for the client's answer
        WaitingForResume = 7,
    }

    public enum GameplayNoticeKind : byte
    {
        PlayerJoined = 0,
        PlayerReady = 1,
        PlayerLeft = 2,
        PlayerKicked = 3,
        SessionOpened = 4,
        SessionLocked = 5,
        AnchorDropped = 6,
        AnchorRaised = 7,
        SleepStarted = 8,
        SleepEnded = 9,
        ItemBought = 10,
        ItemSold = 11,
        BoatAlarm = 12,     // not shown: a boat (Detail = its index) was hit or takes in water; wakes a player asleep alone on it
        OriginOffset = 13,  // not shown: the host's floating-origin offset after its teleport or recovery (Detail = "x,z" in shift steps); a player where the host is takes the same one
        ActionUnavailable = 14, // host -> requester: why a suppressed interaction could not run on the host
    }

    /// <summary>
    /// Every message can write/read its own payload (the MsgType byte is handled
    /// by <see cref="Protocol"/>, not here).
    /// </summary>
    public interface INetMessage
    {
        MsgType Type { get; }
        void Serialize(NetDataWriter w);
        void Deserialize(NetDataReader r);
    }

    // ---------------------------------------------------------------------
    // Handshake
    // ---------------------------------------------------------------------

    public sealed class HelloMsg : INetMessage
    {
        public int ProtocolVersion;
        public string ModVersion = "";
        public string WorldId = "";      // host save identity; must match
        public string PlayerName = "";
        public string SelectedAvatar = ""; // avatar bundle file name, e.g. "avatar1.bundle"
        public string PlayerGuid = "";
        public string GameBuild = "";
        public ClassicMooringSchema NativeMooringSchema;
        public byte[] NativeMooringLayout;

        public MsgType Type => MsgType.Hello;

        public void Serialize(NetDataWriter w)
        {
            w.Put(ProtocolVersion);
            w.Put(ModVersion);
            w.Put(WorldId);
            w.Put(PlayerName);
            w.Put(SelectedAvatar ?? "");
            w.Put(PlayerGuid ?? "");
            w.Put(GameBuild ?? "", 64);
            ClassicGameCompatibility.Write(w, NativeMooringSchema, NativeMooringLayout);
        }

        public void Deserialize(NetDataReader r)
        {
            ProtocolVersion = r.GetInt();
            ModVersion = r.GetString();
            WorldId = r.GetString();
            PlayerName = r.GetString();
            SelectedAvatar = r.GetString();
            PlayerGuid = r.GetString(64);
            GameBuild = r.GetString(64);
            NativeMooringSchema = ClassicGameCompatibility.Read(r, out NativeMooringLayout);
        }
    }

    public sealed class HelloAckMsg : INetMessage
    {
        public uint AssignedNetId;       // the joining player's NetId
        public long ServerTick;          // host clock at send (ms)
        public string HostPlayerName = "";
        public ClassicMooringSchema NativeMooringSchema;
        public byte[] NativeMooringLayout;

        public MsgType Type => MsgType.HelloAck;

        public void Serialize(NetDataWriter w)
        {
            w.Put(AssignedNetId);
            w.Put(ServerTick);
            w.Put(HostPlayerName);
            ClassicGameCompatibility.Write(w, NativeMooringSchema, NativeMooringLayout);
        }

        public void Deserialize(NetDataReader r)
        {
            AssignedNetId = r.GetUInt();
            ServerTick = r.GetLong();
            HostPlayerName = r.GetString();
            NativeMooringSchema = ClassicGameCompatibility.Read(r, out NativeMooringLayout);
        }
    }

    public sealed class RejectMsg : INetMessage
    {
        public RejectReason Reason;
        public string Detail = "";

        public MsgType Type => MsgType.Reject;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Reason);
            w.Put(Detail);
        }

        public void Deserialize(NetDataReader r)
        {
            Reason = (RejectReason)r.GetByte();
            Detail = r.GetString();
        }
    }

    public sealed class DisconnectMsg : INetMessage
    {
        public string Reason = "";

        public MsgType Type => MsgType.Disconnect;

        public void Serialize(NetDataWriter w) => w.Put(Reason);
        public void Deserialize(NetDataReader r) => Reason = r.GetString();
    }

    // ---------------------------------------------------------------------
    // Clock (F4)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Ping-pong for clock offset/RTT. The originator stamps <see cref="ClientSendTick"/>;
    /// the responder echoes it and adds its own <see cref="ServerTick"/>.
    /// </summary>
    public sealed class TimeSyncMsg : INetMessage
    {
        public bool IsReply;
        public long ClientSendTick;      // echoed unchanged on reply
        public long ServerTick;          // responder's clock (ms), valid on reply

        public MsgType Type => MsgType.TimeSync;

        public void Serialize(NetDataWriter w)
        {
            w.Put(IsReply);
            w.Put(ClientSendTick);
            w.Put(ServerTick);
        }

        public void Deserialize(NetDataReader r)
        {
            IsReply = r.GetBool();
            ClientSendTick = r.GetLong();
            ServerTick = r.GetLong();
        }
    }

    // ---------------------------------------------------------------------
    // Player presence (Stage 1) — Unreliable
    // ---------------------------------------------------------------------

    /// <summary>
    /// One player's pose, in REAL (origin-stable) space. Sender stamps its own
    /// <see cref="NetId"/>; the host relays clients' states to other clients.
    /// </summary>
    /// <summary>Coordinate frame a <see cref="PlayerStateMsg"/> is expressed in.</summary>
    public enum CoordFrame : byte
    {
        World = 0,   // Pos = origin-stable real position
        Boat = 1,    // Pos = position local to the player's current boat (shared ship)
    }

    public sealed class PlayerStateMsg : INetMessage
    {
        public uint NetId;
        public long Tick;
        public CoordFrame Frame;
        public ushort BoatIndex;  // valid when Frame == Boat, else NoBoat/ushort.MaxValue
        public Vector3 Pos;       // meaning depends on Frame (real space, or boat-local)
        public Quaternion Rot;    // world rotation, or boat-local rotation
        public Quaternion HeadRot; // world rotation, or boat-local head/camera rotation
        public Vector3 Vel;       // velocity in the same frame, for extrapolation (may be zero)
        public bool Crouch;       // local player crouch intent for remote avatar animation

        // --- сигналы анимации, снятые у отправителя ------------------------------------
        // Почему их нельзя вывести из Vel: Vel — это производная ПЕРЕДАВАЕМОЙ позы в
        // ПЕРЕДАВАЕМОМ кадре. Для экстраполяции это ровно то, что нужно, но как признак
        // «человек идёт» оно неверно: когда кадр — движущийся корпус, в Vel попадает
        // собственный ход лодки, и стоящий на палубе игрок выглядит для соседа шагающим со
        // скоростью судна. Отсюда и баг «аватары ходят на месте, пока лодка плывёт».
        //
        // Поэтому походка и поворот меряются у источника, относительно опоры: CharacterController
        // игрока живёт под walkCol — статической копией лодки, по которой игрок реально ходит, —
        // так что его скорость и его же локальный рыскающий угол это движение ОТНОСИТЕЛЬНО палубы
        // и на суше, и на борту. HasLocalAnim = false означает «источник ещё не поднялся»
        // (мир не загружен), и получатель откатывается на старый вывод из Vel/Rot.
        public bool HasLocalAnim;
        public float MoveSpeed;   // м/с в плоскости, относительно опоры
        public float TurnRate;    // град/с рыскания, относительно опоры

        // --- руки (Protocol 84) ---------------------------------------------------------
        // Точки хвата идут в кадре передаваемой позы игрока (Pos/Rot): он общий для обеих машин
        // и не зависит ни от лодки, ни от плавающего начала координат. Вектор руки пишется в
        // пакет только при выставленном бите.
        public const byte HandRight = 1;
        public const byte HandLeft = 2;
        public byte Hands;
        public Vector3 HandR;
        public Vector3 HandL;

        // --- лежит в койке (Protocol 86) -------------------------------------------------
        // Бит в том же байте Hands. LieHead — точка головы, LieDir — направление от головы к
        // ногам. Оба в кадре Frame, как Pos (палуба лодки или реальное пространство), а не в
        // кадре позы игрока: койка неподвижна, а игрок в ней вертит головой. Пишутся в пакет
        // только при этом бите.
        public const byte Lying = 4;
        public const byte Sitting = 0x80;   // bit 7 free; bits 3-6 belong to StepSignal
        public const byte SitLedge = 1;
        public const byte SitLeanBack = 2;
        public const byte SitLeanRail = 4;
        public byte SitFlags;
        public byte Alcohol;
        public Vector3 LieHead;
        public Vector3 LieDir;

        // --- жест (Protocol 85) ---------------------------------------------------------
        // Emote — значение Sync.EmoteId, 0 = жеста нет. EmoteTick — момент начала по часам хоста:
        // получатель считает фазу жеста от него, поэтому жест идёт у всех одинаково, а потеря
        // отдельных пакетов ничего не сбивает. Пишется в пакет только при ненулевом Emote.
        public byte Emote;
        public long EmoteTick;

        public MsgType Type => MsgType.PlayerState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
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
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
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
        }
    }

    // ---------------------------------------------------------------------
    // Boat replication (Stage 1) — Unreliable, host -> client only
    // ---------------------------------------------------------------------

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
        public Vector3 RealVel;   // real-space velocity for extrapolation (may be zero)

        public MsgType Type => MsgType.BoatState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(NetId);
            w.Put(BoatIndex);
            w.Put(Tick);
            w.PutVector3(RealPos);
            w.PutQuaternion(Rot);
            w.PutVector3(RealVel);
        }

        public void Deserialize(NetDataReader r)
        {
            NetId = r.GetUInt();
            BoatIndex = r.GetUShort();
            Tick = r.GetLong();
            RealPos = r.GetVector3();
            Rot = r.GetQuaternion();
            RealVel = r.GetVector3();
        }
    }

    // ---------------------------------------------------------------------
    // Environment (Stage 1) — Unreliable, host -> client only, a few Hz
    // ---------------------------------------------------------------------

    /// <summary>
    /// Host's environment snapshot. Wind, sun/time-of-day and moon are simple global
    /// state; the client mirrors them so the sky, lighting, flags and sails match.
    /// Weather/storms are NOT here yet — they hang off wandering storms and scene
    /// <c>WeatherSet</c> references that don't serialize, and need their own pass.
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
        // --- вода (Crest) --------------------------------------------------------------
        // OceanTime — это ровно OceanRenderer.CurrentTime хоста, то есть тот самый аргумент, из
        // которого Crest строит фазу Гершнера. Клиент не подставляет его напрямую: он ведёт
        // собственные часы и лишь подтягивается к этому значению (см. CrestWaterSync).
        //
        // Дальше — ВХОДЫ свободно бегущего цикла OceanUpdaterCrest, а не его выходы. Цикл
        // (`currentMult` растёт по локальному deltaTime, на переполнении меняет местами
        // wavesUp/wavesDown и задаёт направление) стартует с загрузки сцены, поэтому у хоста и
        // гостя он идёт вразнобой: у одного набор волн растёт, у другого тот же набор затухает.
        // Синхронизируем состояние цикла и даём апдейтеру гостя пересчитать веса самому — так
        // спектр продолжает жить и отвечать на погоду, а поверхность не дёргается ступеньками
        // от записи готовых весов 4 раза в секунду.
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
            HasSun = r.GetBool();
            InitialTimescale = HasSun ? r.GetFloat() : 0f;
            if (!IsFinite(GlobalTime) || !IsFinite(LocalTime) || !IsFinite(Timescale) || Timescale < 0f ||
                !IsFinite(HostTimeScale) || HostTimeScale < 0f ||
                (HasSun && (!IsFinite(InitialTimescale) || InitialTimescale < 0f)))
                throw new System.IO.InvalidDataException("Invalid environment time values");
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    public sealed class PauseRequestMsg : INetMessage
    {
        public bool Paused;
        public MsgType Type => MsgType.PauseRequest;
        public void Serialize(NetDataWriter w) => w.Put(Paused);
        public void Deserialize(NetDataReader r) => Paused = r.GetBool();
    }

    public sealed class PauseStateMsg : INetMessage
    {
        public uint Revision;
        public WorldPauseReason Reasons;
        public float HostTimeScale;
        public MsgType Type => MsgType.PauseState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Revision);
            w.Put((byte)Reasons);
            w.Put(HostTimeScale);
        }

        public void Deserialize(NetDataReader r)
        {
            Revision = r.GetUInt();
            Reasons = (WorldPauseReason)r.GetByte();
            HostTimeScale = r.GetFloat();
        }
    }

    // ---------------------------------------------------------------------
    // Anchor — host snapshots (Unreliable) and pickup/drop replies (ReliableOrdered)
    // ---------------------------------------------------------------------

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

    // ---------------------------------------------------------------------
    // Controls (Stage 1) — Unreliable, host -> client only
    // ---------------------------------------------------------------------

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

    // ---------------------------------------------------------------------
    // Shared control (Stage 2) — client -> host request, ReliableOrdered
    // ---------------------------------------------------------------------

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
    /// the rudder rotation, so the host's boat actually turns and BoatSync carries the new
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
    public sealed class MooringCarryRequestMsg : MooringCarryBody { public override MsgType Type => MsgType.MooringCarryRequest; }
    public sealed class MooringCarryStateMsg : MooringCarryBody { public override MsgType Type => MsgType.MooringCarryState; }

    // ---------------------------------------------------------------------
    // Boat damage / bilge water (Stage 2) — host -> client snapshot
    // ---------------------------------------------------------------------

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

    // A placed, synchronized item is not a slot in the hull's fixed
    // pump array. v132 peers use this extension only after ModFeatures.
    internal readonly struct PortablePumpTarget : IEquatable<PortablePumpTarget>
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
            after = Math.Max(0f, water - effort * drainRate);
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

        // A v0.14.1 reader cached the raw traversal. It is safe only while
        // every fixed slot is still the identical raw prefix. Once a mixed
        // hull has shown otherwise the unverified legacy map stays closed.
        internal static bool LegacySafe(bool negotiated, bool rawPrefixKnown) => negotiated || rawPrefixKnown;

        internal static bool NativeUpdateAllowed(bool actualKemyPortable, bool paused)
            => !actualKemyPortable || !paused;

        // Preserve the actual legacy traversal, including third-party handles,
        // unless a positively identified Kemy companion belongs to it.
        internal static T[] FixedRoster<T>(T[] raw, Predicate<T> actualKemyPortable)
        {
            int first = Array.FindIndex(raw, actualKemyPortable);
            if (first < 0) return raw;
            var kept = new List<T>(raw.Length - 1);
            for (int i = 0; i < first; ++i) kept.Add(raw[i]);
            for (int i = first + 1; i < raw.Length; ++i)
                if (!actualKemyPortable(raw[i])) kept.Add(raw[i]);
            return kept.ToArray();
        }
    }

    // Per-session observation. Removal does not attest what an earlier
    // v0.14.1 reader cached, so a seen mixed hull never returns to raw ordinals
    // during the same session.
    internal sealed class StockPumpLegacyHistory
    {
        private readonly HashSet<ushort> _mixed = new HashSet<ushort>();
        internal void ObserveMovable(ushort boat) { if (boat != ushort.MaxValue) _mixed.Add(boat); }
        internal bool HasSeenMovable(ushort boat) => _mixed.Contains(boat);
        internal void Reset() => _mixed.Clear();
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
                    throw new InvalidOperationException("Invalid portable pump stroke.");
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
            if (IsPortable && r.AvailableBytes == PortablePumpTarget.TrailerBytes &&
                r.GetByte() == PortablePumpTarget.Schema && PortablePumpTarget.ValidStroke(Rotation, Effort))
                PortableTarget = new PortablePumpTarget(r.GetInt(), r.GetUInt(), BoatIndex, Generation);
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

    /// <summary>Shared lantern/light state, indexed by stable scene hierarchy order.</summary>
    public sealed class LightStateMsg : INetMessage
    {
        public ushort Index;
        public bool On;
        public float Health;

        public MsgType Type => MsgType.LightState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Index);
            w.Put(On);
            w.Put(Health);
        }

        public void Deserialize(NetDataReader r)
        {
            Index = r.GetUShort();
            On = r.GetBool();
            Health = r.GetFloat();
        }
    }

    /// <summary>Client -> host light change request; same payload as <see cref="LightStateMsg"/>.</summary>
    public sealed class LightRequestMsg : INetMessage
    {
        public ushort Index;
        public bool On;
        public float Health;

        public MsgType Type => MsgType.LightRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Index);
            w.Put(On);
            w.Put(Health);
        }

        public void Deserialize(NetDataReader r)
        {
            Index = r.GetUShort();
            On = r.GetBool();
            Health = r.GetFloat();
        }
    }

    // ---------------------------------------------------------------------
    // Physical items (P3) — existing save-loaded ShipItem replication
    // ---------------------------------------------------------------------

    public enum ItemAction : byte
    {
        Pose = 0,
        Pickup = 1,
        Drop = 2,
        AltHeld = 3,      // client holds alt with the item in hand (continuous, throttled) — host replays OnAltHeld
        AltActivate = 4,  // client alt-clicked the held item (discrete) — host replays OnAltActivate
        State = 5,        // client changed held item scalars locally (water in mug, etc.) — host adopts amount/health
        Consume = 6,      // client consumed the item (ate food) — host destroys its copy (no host PlayerNeeds)
        Nail = 7,         // client (un)nailed a TARGET item with a hammer — host sets target.nailed (InstanceId=target)
        Crate = 8,        // client moved a TARGET item in/out of a crate — host mirrors membership (InstanceId=item, CrateId=dest)
        Unseal = 9,       // client unsealed a crate (InstanceId=crate) — host authors the contained items
        Cargo = 10,       // client loaded/unloaded port cargo — host charges the wallet and moves the item
        Inventory = 11,   // client moved an item in/out of a personal belt slot
        RodHook = 12,     // крючок удочки появился/пропал (attach через OnItemClick / DetachHook при сходе рыбы) — хост ставит rod.health из Health и рассылает ItemState
        LampHook = 13,    // client hung a ShipItemHangable on a ShipItemLampHook; CrateId/CargoIndex carry hook id/prefab
    }

    public sealed class ItemStateMsg : INetMessage
    {
        public ushort Index;
        public int InstanceId;
        public int PrefabIndex;
        public long Tick;
        public long PoseTick = long.MinValue; // original holder timestamp when the host relays a pose
        public long SampleTick => PoseTick == long.MinValue ? Tick : PoseTick;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public uint HolderNetId;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;       // SaveablePrefab.currentCrateId — which crate contains this item (0 = none)
        public int CargoPort = -1; // CargoCarrier.portIndex this item is stored in (-1 = not in cargo)
        public int InventorySlot = -1; // personal belt slot 0..4 (-1 = not in a belt slot)
        public bool Attached;      // ItemRigidbody.attached — предмет "положен"/повешен (F-place), физика заморожена

        public uint Revision;
        public uint Requester;
        public uint RequestId;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();

        public MsgType Type => MsgType.ItemState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Revision);
            w.Put(Requester);
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);

            w.Put(Index);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(Tick);
            w.Put(PoseTick);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(HolderNetId);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(InventorySlot);
            w.Put(Attached);
        }

        public void Deserialize(NetDataReader r)
        {
            Revision = r.GetUInt();
            Requester = r.GetUInt();
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();

            Index = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Tick = r.GetLong();
            PoseTick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            HolderNetId = r.GetUInt();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            InventorySlot = r.GetInt();
            Attached = r.GetBool();
        }
    }

    public sealed class ItemRequestMsg : INetMessage
    {
        public bool IsInteraction;
        public ItemAction Action;
        public ushort Index;
        public int InstanceId;
        public int PrefabIndex;
        public long Tick;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;        // Crate action: the crate this item should belong to (0 = withdraw)
        public int CargoPort = -1; // Cargo action: target carrier portIndex
        public int CargoIndex = -1; // Cargo withdraw: index into the carrier's cargo list
        public int InventorySlot = -1; // Inventory action: personal belt slot 0..4 (-1 = withdraw)
        public bool Attached;      // Drop: предмет "положен"/повешен через F-place (ItemRigidbody.attached), Vel игнорируется

        public uint RequestId;
        public uint KnownRevision;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();

        public MsgType Type => MsgType.ItemRequest;

        public void Serialize(NetDataWriter w)
        {
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(KnownRevision);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);

            w.Put(IsInteraction);
            w.Put((byte)Action);
            w.Put(Index);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put(Tick);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(CargoIndex);
            w.Put(InventorySlot);
            w.Put(Attached);
        }

        public void Deserialize(NetDataReader r)
        {
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            KnownRevision = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();

            IsInteraction = r.GetBool();
            Action = (ItemAction)r.GetByte();
            Index = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Tick = r.GetLong();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            CargoIndex = r.GetInt();
            InventorySlot = r.GetInt();
            Attached = r.GetBool();
        }
    }

    // ---------------------------------------------------------------------
    // Item lifecycle (P3) — host-authoritative spawn/despawn of runtime items
    // (caught fish, cooked food, crate contents, …) that aren't in the base save.
    // ReliableOrdered: a missed spawn/despawn leaves the world permanently diverged.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Host -> client: create a physical item that appeared in the host's world after load.
    /// Carries the same pose/scalar payload as <see cref="ItemStateMsg"/> plus a
    /// <see cref="NetObjKind"/> tag (only <c>Item</c> is used today; the field keeps the
    /// channel open for non-item spawns later).
    /// </summary>
    public sealed class SpawnObjectMsg : INetMessage
    {
        public uint AuthorRequester;
        public uint AuthorRequestId;
        public bool IsBaselineItem;
        public bool FarLod;
        public byte Kind;          // NetObjKind (Item)
        public int InstanceId;
        public int PrefabIndex;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Vel;
        public uint HolderNetId;
        public float Amount;
        public float Health;
        public bool Sold;
        public bool Nailed;
        public int CrateId;       // SaveablePrefab.currentCrateId (0 = not in a crate)
        public int CargoPort = -1; // CargoCarrier.portIndex (-1 = not in cargo)
        public int InventorySlot = -1; // personal belt slot 0..4 (-1 = not in a belt slot)

        public bool IsSnapshot; // initial item manifest; not a new-object event
        public int MissionIndex = -1; // Good.missionIndex: the mission slot of a cargo good (-1 = not mission cargo)

        public uint Revision;
        public uint Requester;
        public uint RequestId;
        public bool LightOn;
        public ItemDetails Details = new ItemDetails();
        public float[] Extras = System.Array.Empty<float>();
        public long Tick;
        public bool Attached;

        public MsgType Type => MsgType.SpawnObject;

        public void Serialize(NetDataWriter w)
        {
            w.Put(AuthorRequester);
            w.Put(AuthorRequestId);
            w.Put(IsBaselineItem);
            w.Put(FarLod);
            w.Put(Revision);
            w.Put(Requester);
            Details.Serialize(w);
            w.Put(RequestId);
            w.Put(LightOn);
            w.Put((byte)Extras.Length);
            for (int i = 0; i < Extras.Length; i++) w.Put(Extras[i]);
            w.Put(Tick);
            w.Put(Attached);

            w.Put(Kind);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.PutVector3(Vel);
            w.Put(HolderNetId);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(Nailed);
            w.Put(CrateId);
            w.Put(CargoPort);
            w.Put(InventorySlot);
            w.Put(IsSnapshot);
            w.Put(MissionIndex);
        }

        public void Deserialize(NetDataReader r)
        {
            AuthorRequester = r.GetUInt();
            AuthorRequestId = r.GetUInt();
            IsBaselineItem = r.GetBool();
            FarLod = r.GetBool();
            Revision = r.GetUInt();
            Requester = r.GetUInt();
            Details.Deserialize(r);
            RequestId = r.GetUInt();
            LightOn = r.GetBool();
            int extraCount = r.GetByte();
            if (extraCount > r.AvailableBytes / 4) throw new System.IO.InvalidDataException("truncated item extras");
            Extras = extraCount == 0 ? System.Array.Empty<float>() : new float[extraCount];
            for (int i = 0; i < extraCount; i++) Extras[i] = r.GetFloat();
            Tick = r.GetLong();
            Attached = r.GetBool();

            Kind = r.GetByte();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Vel = r.GetVector3();
            HolderNetId = r.GetUInt();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            Nailed = r.GetBool();
            CrateId = r.GetInt();
            CargoPort = r.GetInt();
            InventorySlot = r.GetInt();
            IsSnapshot = r.GetBool();
            MissionIndex = r.GetInt();
        }
    }

    /// <summary>Host -> client: an item was destroyed/consumed; remove the client's copy.</summary>
    public sealed class DespawnObjectMsg : INetMessage
    {
        public byte Kind;          // NetObjKind (Item)
        public int InstanceId;

        public MsgType Type => MsgType.DespawnObject;

        public void Serialize(NetDataWriter w) { w.Put(Kind); w.Put(InstanceId); }
        public void Deserialize(NetDataReader r) { Kind = r.GetByte(); InstanceId = r.GetInt(); }
    }

    /// <summary>
    /// Host -> client: per-type item state beyond the generic pose/scalars — cooking heat,
    /// fuel lit, food doneness, liquid contents, etc. The field set per type is fixed by an
    /// agreed table on both peers (see <c>ItemSync.ExtraFields</c>), so <see cref="Values"/> is
    /// positional. Floats carry bools (0/1) and enums (cast to int) too; the client converts
    /// back per the real field type via reflection.
    /// </summary>
    public sealed class ItemExtraStateMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public float[] Values = System.Array.Empty<float>();

        public MsgType Type => MsgType.ItemExtra;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.Put((byte)Values.Length);
            for (int i = 0; i < Values.Length; i++) w.Put(Values[i]);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            int n = r.GetByte();
            if (n * sizeof(float) > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated item extra values");
            Values = new float[n];
            for (int i = 0; i < n; i++) Values[i] = r.GetFloat();
        }
    }

    // ---------------------------------------------------------------------
    // WindTotemOrb (Phase 1) — a non-ShipItem PickupableItem whose effect is
    // authoritative world state: while held it drives Wind.instance.ForceNewWind.
    // The client can't own the wind (EnvironmentSync makes it host-authoritative),
    // so it forwards the orb's computed wind vector; the host applies ForceNewWind
    // and EnvironmentSync distributes the result to everyone like any other wind.
    // ---------------------------------------------------------------------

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

    // ---------------------------------------------------------------------
    // Fishing (Phase 1) — the rod/bobber/casting are physics-driven and stay local; only
    // the gameplay outcome is shared. A caught fish is authored on the client (RNG), but
    // ItemSync is host-authoritative, so the client asks the host to create the real fish
    // item; the host's SpawnObject then replicates it and the client remaps its local catch.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Host -> client: outcome of a cargo load/unload. On a successful withdraw the client locally
    /// takes its own copy of the item (by id) out of the carrier and into hand; on failure (no money /
    /// not found) it shows a notification. Insert success needs no result — membership replicates.
    /// </summary>
    public sealed class CargoResultMsg : INetMessage
    {
        public bool Ok;
        public bool IsWithdraw;
        public ShopFailReason Reason;
        public int InstanceId;     // withdraw ok: the item the client should take into hand

        public MsgType Type => MsgType.CargoResult;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Ok);
            w.Put(IsWithdraw);
            w.Put((byte)Reason);
            w.Put(InstanceId);
        }

        public void Deserialize(NetDataReader r)
        {
            Ok = r.GetBool();
            IsWithdraw = r.GetBool();
            Reason = (ShopFailReason)r.GetByte();
            InstanceId = r.GetInt();
        }
    }

    /// <summary>Client -> host: a fish (PrefabsDirectory prefab) was caught at this pose; author it.</summary>
    public sealed class FishCatchMsg : INetMessage
    {
        public uint RequestId;
        public string TradeAuthor = "";
        public int PrefabIndex;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public float Amount;
        public float Health;
        public bool Sold = true;
        public int MissionIndex = -1;
        public bool Held;

        public MsgType Type => MsgType.FishCatch;

        public void Serialize(NetDataWriter w)
        {
            w.Put(RequestId);
            w.Put(TradeAuthor);
            w.Put(PrefabIndex);
            w.Put((byte)Frame);
            w.Put(BoatIndex);
            w.PutVector3(Pos);
            w.PutQuaternion(Rot);
            w.Put(Amount);
            w.Put(Health);
            w.Put(Sold);
            w.Put(MissionIndex);
            w.Put(Held);
        }

        public void Deserialize(NetDataReader r)
        {
            RequestId = r.GetUInt();
            TradeAuthor = r.GetString(32);
            PrefabIndex = r.GetInt();
            Frame = (CoordFrame)r.GetByte();
            BoatIndex = r.GetUShort();
            Pos = r.GetVector3();
            Rot = r.GetQuaternion();
            Amount = r.GetFloat();
            Health = r.GetFloat();
            Sold = r.GetBool();
            MissionIndex = r.GetInt();
            Held = r.GetBool();
        }
    }

    /// <summary>
    /// Держащий удочку игрок -> все остальные (клиент шлёт хосту, хост ретранслирует): косметика
    /// заброса — позиция боббера (real-space), длина лески (linearLimit) и изгиб удилища. Получатель
    /// кинематически ведёт боббер и подставляет currentTargetLength; леску/изгиб рисует ваниль
    /// (ExtraLateUpdate → UpdateRope). Unreliable, ~10 Гц; пропажа потока = таймаут и возврат физики.
    /// </summary>
    public sealed class RodStateMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public Vector3 RealPos;   // боббер в real-координатах (стабильных к floating origin)
        public float Limit;       // bobberJoint.linearLimit.limit — длина отпущенной лески
        public float Bend;        // currentRodBend — изгиб удилища (натяжение)

        public MsgType Type => MsgType.RodState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.PutVector3(RealPos);
            w.Put(Limit);
            w.Put(Bend);
        }

        public void Deserialize(NetDataReader r)
        {
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            RealPos = r.GetVector3();
            Limit = r.GetFloat();
            Bend = r.GetFloat();
        }
    }

    // ---------------------------------------------------------------------
    // Shop economy (Phase 1) — buy/sell is host-authoritative (host's wallet,
    // host's PlayerGold). The client never runs the local transaction (its gold
    // isn't authoritative); it forwards a request, the host runs the vanilla
    // Shopkeeper method, and the result replicates via the normal item channel
    // (a bought item is handed to the client; a sold item despawns).
    // ---------------------------------------------------------------------

    /// <summary>
    /// Client -> host: perform a shop transaction. The keeper is named by a stable
    /// <see cref="ShopLocator"/> index. For a Buy the unsold item is addressed by prefab +
    /// real-space position (unsold shop items aren't save-registered, but sit at fixed
    /// identical positions on both peers). For a Sell the held item carries its instanceId.
    /// </summary>
    public sealed class ShopRequestMsg : INetMessage
    {
        public ShopKind Kind;
        public ushort KeeperIndex;
        public int InstanceId;     // Sell: the held item's id (0 for Buy)
        public int PrefabIndex;    // Buy: which good to match in the keeper's stock
        public Vector3 RealPos;    // Buy: real-space position to disambiguate identical-prefab stock

        public MsgType Type => MsgType.ShopRequest;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(KeeperIndex);
            w.Put(InstanceId);
            w.Put(PrefabIndex);
            w.PutVector3(RealPos);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (ShopKind)r.GetByte();
            KeeperIndex = r.GetUShort();
            InstanceId = r.GetInt();
            PrefabIndex = r.GetInt();
            RealPos = r.GetVector3();
        }
    }

    /// <summary>Host -> client: outcome of a shop transaction (for a client-side notification).</summary>
    public sealed class ShopResultMsg : INetMessage
    {
        public ShopKind Kind;
        public bool Ok;
        public ShopFailReason Reason;
        public int InstanceId;     // Buy ok: the host's stable id for the bought item, for the client to adopt

        public MsgType Type => MsgType.ShopResult;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(Ok);
            w.Put((byte)Reason);
            w.Put(InstanceId);
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (ShopKind)r.GetByte();
            Ok = r.GetBool();
            Reason = (ShopFailReason)r.GetByte();
            InstanceId = r.GetInt();
        }
    }

    // ---------------------------------------------------------------------
    // Weather storms — wandering storms drift by the (synced) wind each frame, but each
    // machine integrates that drift over its own frame times, so positions slowly diverge.
    // The host periodically re-anchors every storm's real-space position + active flag; the
    // weather visuals derive from storm proximity, so syncing storms keeps weather aligned
    // without serializing the non-networkable WeatherSet scene objects.
    // ---------------------------------------------------------------------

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

    public enum ResyncDomain : byte { Controls, Anchor, Mooring, Damage, World }

    /// <summary>ReliableOrdered. Absolute open/closed target of one island house door. A client sends
    /// it to the host after a real click; the host sends it to every client. Door = scene index of
    /// the door's SaveableObject (high byte) and its ordinal among that object's doors (low byte).</summary>
    public sealed class HouseDoorMsg : INetMessage
    {
        public ushort Door;
        public bool Open;
        public MsgType Type => MsgType.HouseDoor;
        public void Serialize(NetDataWriter writer) { writer.Put(Door); writer.Put(Open); }
        public void Deserialize(NetDataReader reader) { Door = reader.GetUShort(); Open = reader.GetBool(); }
    }

    /// <summary>Client -> host, ReliableOrdered. Host state streams are sent only when their value
    /// changes, so a receiver that just bound a boat (join, hull rebuild) asks for the current value
    /// once. World covers storms, wind-totem orbs and instrument children.</summary>
    public sealed class ResyncRequestMsg : INetMessage
    {
        public ushort BoatIndex = ushort.MaxValue;
        public ResyncDomain Domain;
        public MsgType Type => MsgType.ResyncRequest;
        public void Serialize(NetDataWriter writer) { writer.Put(BoatIndex); writer.Put((byte)Domain); }
        public void Deserialize(NetDataReader reader)
        {
            BoatIndex = reader.GetUShort(); Domain = (ResyncDomain)reader.GetByte();
            if (Domain > ResyncDomain.World) throw new System.IO.InvalidDataException("Unknown resync domain");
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
    /// are Rested where time cannot be skipped; at sea it ends early when everyone is Rested.</summary>
    public sealed class SleepPresenceMsg : INetMessage
    {
        public const byte InBed = 1;      // lies in a bed
        public const byte Wants = 2;      // asleep by himself, or lying in a house bed
        public const byte Rested = 4;     // the game would not put this player to sleep (99 and above)
        public const byte Tavern = 8;     // paid for a tavern night
        public const byte Timeskip = 16;  // ashore, in a tavern, or the boat is moored

        public byte Flags;
        public MsgType Type => MsgType.SleepPresence;
        public void Serialize(NetDataWriter writer) { writer.Put(Flags); }
        public void Deserialize(NetDataReader reader) { Flags = reader.GetByte(); }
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

    /// <summary>One active mission, mirroring the game's <c>SaveMissionData</c> (stable port/prefab
    /// indices). The slot is <see cref="MissionIndex"/> (0..4).</summary>
    public struct MissionEntry
    {
        public byte MissionIndex;
        public int OriginPort;
        public int DestinationPort;
        public int GoodPrefabIndex;
        public int GoodCount;
        public int TotalPrice;
        public float InsuranceLevel;
        public float Distance;
        public int DeliveredGoods;
        public int DueDay;
        /// <summary>Economy Overhaul's mission modifiers (its MissionModifier flags); 0 without that mod.</summary>
        public int ModModifiers;
        /// <summary>Bit 0: the Economy Overhaul fields are set. Bit 1: the offer came from the world tab.</summary>
        public byte ModFlags;
        /// <summary>Economy Overhaul 1.2.0: the offer's crate count when fewer were chosen with the
        /// board's arrows (its record's <c>offered</c>); 0 for a mission taken whole.</summary>
        public int ModOffered;
        public byte PostalKind, PostalTab;
        public string PostalLetterId;

        internal void WritePostal(NetDataWriter w)
        {
            w.Put(PostalKind); w.Put(PostalTab); w.Put(PostalLetterId ?? "");
        }

        internal void ReadPostal(NetDataReader r)
        {
            PostalKind = r.GetByte(); PostalTab = r.GetByte();
            string id = r.GetString(512);
            PostalLetterId = id.Length == 0 ? null : id;
        }
    }

    /// <summary>Host → client: the full shared mission journal (read-only mirror). Slots not listed are
    /// empty on the client. Built from <c>PlayerMissions.missions[i].PrepareSaveData()</c>.</summary>
    public sealed class MissionJournalMsg : INetMessage
    {
        public MissionEntry[] Missions = System.Array.Empty<MissionEntry>();

        public MsgType Type => MsgType.MissionJournal;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Missions.Length);
            for (int i = 0; i < Missions.Length; i++)
            {
                var m = Missions[i];
                w.Put(m.MissionIndex);
                w.Put(m.OriginPort); w.Put(m.DestinationPort); w.Put(m.GoodPrefabIndex);
                w.Put(m.GoodCount); w.Put(m.TotalPrice); w.Put(m.InsuranceLevel);
                w.Put(m.Distance); w.Put(m.DeliveredGoods); w.Put(m.DueDay);
                w.Put(m.ModModifiers); w.Put(m.ModFlags); w.Put(m.ModOffered);
                m.WritePostal(w);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            int n = r.GetByte();
            if (n * 50 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated mission journal entries");
            Missions = new MissionEntry[n];
            for (int i = 0; i < n; i++)
            {
                Missions[i] = new MissionEntry
                {
                    MissionIndex = r.GetByte(),
                    OriginPort = r.GetInt(),
                    DestinationPort = r.GetInt(),
                    GoodPrefabIndex = r.GetInt(),
                    GoodCount = r.GetInt(),
                    TotalPrice = r.GetInt(),
                    InsuranceLevel = r.GetFloat(),
                    Distance = r.GetFloat(),
                    DeliveredGoods = r.GetInt(),
                    DueDay = r.GetInt(),
                    ModModifiers = r.GetInt(),
                    ModFlags = r.GetByte(),
                    ModOffered = r.GetInt(),
                };
                Missions[i].ReadPostal(r);
            }
        }
    }

    /// <summary>Host → client: a mission delivery just paid out on the host; credit the same amount to the
    /// client's own wallet (separate-money model — the reward is duplicated to both players).</summary>
    public sealed class MissionRewardMsg : INetMessage
    {
        public int Region;
        public int Amount;
        public int OriginRegion = -1;
        public int DestinationRegion = -1;
        public int RepAmount;
        public int GoodPrefabIndex;
        public string DestinationName = "";
        public int ExpectedReward;
        public bool PostalLetter;
        public int PostalOriginRep, PostalDestinationRep;

        public MsgType Type => MsgType.MissionReward;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Region);
            w.Put(Amount);
            w.Put(OriginRegion);
            w.Put(DestinationRegion);
            w.Put(RepAmount);
            w.Put(GoodPrefabIndex);
            w.Put(DestinationName ?? "");
            w.Put(ExpectedReward);
            w.Put(PostalLetter);
            w.Put(PostalOriginRep);
            w.Put(PostalDestinationRep);
        }

        public void Deserialize(NetDataReader r)
        {
            Region = r.GetInt();
            Amount = r.GetInt();
            OriginRegion = r.GetInt();
            DestinationRegion = r.GetInt();
            RepAmount = r.GetInt();
            GoodPrefabIndex = r.GetInt();
            DestinationName = r.GetString();
            ExpectedReward = r.GetInt();
            PostalLetter = r.GetBool();
            PostalOriginRep = r.GetInt();
            PostalDestinationRep = r.GetInt();
        }
    }

    /// <summary>
    /// One player gives money from their own wallet to another. The giver has already taken the amount
    /// out of its wallet; the receiver adds it. A client sends it to the host, which credits itself or
    /// passes it on. <see cref="Returned"/> marks money coming back to the giver because the receiver
    /// was not there to take it.
    /// </summary>
    public sealed class MoneyTransferMsg : INetMessage
    {
        public uint FromNetId;
        public uint ToNetId;
        public byte Currency;
        public int Amount;
        public bool Returned;

        public MsgType Type => MsgType.MoneyTransfer;

        public void Serialize(NetDataWriter w)
        {
            w.Put(FromNetId);
            w.Put(ToNetId);
            w.Put(Currency);
            w.Put(Amount);
            w.Put(Returned);
        }

        public void Deserialize(NetDataReader r)
        {
            FromNetId = r.GetUInt();
            ToNetId = r.GetUInt();
            Currency = r.GetByte();
            Amount = r.GetInt();
            Returned = r.GetBool();
        }
    }

    /// <summary>
    /// Host → one client. With <see cref="Shared"/> the crew uses the host's wallet: Currency is its
    /// balance and <see cref="AckSeq"/> the last <see cref="WalletDeltaMsg"/> of this client that the
    /// balance already includes. Without it the client goes back to its own wallet.
    /// </summary>
    public sealed class WalletStateMsg : INetMessage
    {
        public const int MaxCurrencies = 16;

        public bool Shared;
        public uint AckSeq;
        public int[] Currency = new int[0];

        public MsgType Type => MsgType.WalletState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Shared);
            w.Put(AckSeq);
            WalletWire.Put(w, Currency);
        }

        public void Deserialize(NetDataReader r)
        {
            Shared = r.GetBool();
            AckSeq = r.GetUInt();
            Currency = WalletWire.Get(r);
        }
    }

    /// <summary>Client → host: a change the client made to the shared wallet, per currency.</summary>
    public sealed class WalletDeltaMsg : INetMessage
    {
        public uint Seq;
        public int[] Delta = new int[0];

        public MsgType Type => MsgType.WalletDelta;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Seq);
            WalletWire.Put(w, Delta);
        }

        public void Deserialize(NetDataReader r)
        {
            Seq = r.GetUInt();
            Delta = WalletWire.Get(r);
        }
    }

    internal static class WalletWire
    {
        public static void Put(NetDataWriter w, int[] values)
        {
            int count = values != null ? System.Math.Min(values.Length, WalletStateMsg.MaxCurrencies) : 0;
            w.Put((byte)count);
            for (int i = 0; i < count; i++) w.Put(values[i]);
        }

        public static int[] Get(NetDataReader r)
        {
            int count = r.GetByte();
            if (count > WalletStateMsg.MaxCurrencies) throw new System.FormatException("wallet currency count " + count);
            var values = new int[count];
            for (int i = 0; i < count; i++) values[i] = r.GetInt();
            return values;
        }
    }

    /// <summary>
    /// A shop item was bought from its shelf. Every machine has its own copy of the shop's stock, so
    /// the others take the item at the same shelf place off sale; the bought item itself reaches them
    /// as an ordinary shared item. <see cref="Pos"/> is the shelf place in real space.
    /// </summary>
    public sealed class ShopTakenMsg : INetMessage
    {
        public int PrefabIndex;
        public Vector3 Pos;

        public MsgType Type => MsgType.ShopTaken;

        public void Serialize(NetDataWriter w)
        {
            w.Put(PrefabIndex);
            w.PutVector3(Pos);
        }

        public void Deserialize(NetDataReader r)
        {
            PrefabIndex = r.GetInt();
            Pos = r.GetVector3();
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

    public enum MoneyOfferKind : byte
    {
        Offer = 0,      // the giver holds out Amount of Currency to ToNetId; repeated while it lasts
        Withdraw = 1,   // the giver lowered the hand
        Take = 2,       // ToNetId is the giver: FromNetId takes what that giver is offering
    }

    /// <summary>
    /// Money handed over in person. An offer moves no money: the giver shows what it holds out, and
    /// when the other player takes it the giver sends an ordinary <see cref="MoneyTransferMsg"/>.
    /// </summary>
    public sealed class MoneyOfferMsg : INetMessage
    {
        public uint FromNetId;
        public uint ToNetId;
        public MoneyOfferKind Kind;
        public byte Currency;
        public int Amount;

        public MsgType Type => MsgType.MoneyOffer;

        public void Serialize(NetDataWriter w)
        {
            w.Put(FromNetId);
            w.Put(ToNetId);
            w.Put((byte)Kind);
            w.Put(Currency);
            w.Put(Amount);
        }

        public void Deserialize(NetDataReader r)
        {
            FromNetId = r.GetUInt();
            ToNetId = r.GetUInt();
            Kind = (MoneyOfferKind)r.GetByte();
            Currency = r.GetByte();
            Amount = r.GetInt();
        }
    }

    /// <summary>Client → host: accept this exact mission. The mission OFFER list is generated from
    /// per-player state (reputation/prices) and can differ between machines, so we send the full spec
    /// (a <see cref="MissionEntry"/>) and the host accepts it directly rather than an offer-list index.</summary>
    public sealed class MissionAcceptMsg : INetMessage
    {
        public MissionEntry Mission;

        public MsgType Type => MsgType.MissionAccept;

        public void Serialize(NetDataWriter w)
        {
            var m = Mission;
            w.Put(m.OriginPort); w.Put(m.DestinationPort); w.Put(m.GoodPrefabIndex);
            w.Put(m.GoodCount); w.Put(m.TotalPrice); w.Put(m.InsuranceLevel);
            w.Put(m.Distance); w.Put(m.DueDay);
            w.Put(m.ModModifiers); w.Put(m.ModFlags); w.Put(m.ModOffered);
            m.WritePostal(w);
        }

        public void Deserialize(NetDataReader r)
        {
            Mission = new MissionEntry
            {
                OriginPort = r.GetInt(),
                DestinationPort = r.GetInt(),
                GoodPrefabIndex = r.GetInt(),
                GoodCount = r.GetInt(),
                TotalPrice = r.GetInt(),
                InsuranceLevel = r.GetFloat(),
                Distance = r.GetFloat(),
                DueDay = r.GetInt(),
                ModModifiers = r.GetInt(),
                ModFlags = r.GetByte(),
                ModOffered = r.GetInt(),
            };
            Mission.ReadPostal(r);
        }
    }

    /// <summary>Client → host: abandon the mission in the given shared journal slot.</summary>
    public sealed class MissionAbandonMsg : INetMessage
    {
        public byte MissionIndex;

        public MsgType Type => MsgType.MissionAbandon;

        public void Serialize(NetDataWriter w) { w.Put(MissionIndex); }
        public void Deserialize(NetDataReader r) { MissionIndex = r.GetByte(); }
    }

    /// <summary>Client -> host: a mission good was carried to a port or delivered from a staging area.</summary>
    public sealed class MissionDeliverMsg : INetMessage
    {
        public int InstanceId;
        public int PrefabIndex;
        public int PortIndex;
        public bool PostalDropOff;
        public uint RequestId;
        public bool StagedCargo;

        public MsgType Type => MsgType.MissionDeliver;

        public void Serialize(NetDataWriter w) { w.Put(InstanceId); w.Put(PrefabIndex); w.Put(PortIndex); w.Put(PostalDropOff); w.Put(RequestId); w.Put(StagedCargo); }
        public void Deserialize(NetDataReader r) { InstanceId = r.GetInt(); PrefabIndex = r.GetInt(); PortIndex = r.GetInt(); PostalDropOff = r.GetBool(); RequestId = r.GetUInt(); StagedCargo = r.GetBool(); }
    }

    /// <summary>Host -> client: notification text for that delivery.</summary>
    public sealed class MissionDeliverResultMsg : INetMessage
    {
        public bool Delivered;
        public string Text = "";
        public uint RequestId;

        public MsgType Type => MsgType.MissionDeliverResult;

        public void Serialize(NetDataWriter w) { w.Put(Delivered); w.Put(Text ?? ""); w.Put(RequestId); }
        public void Deserialize(NetDataReader r) { Delivered = r.GetBool(); Text = r.GetString(); RequestId = r.GetUInt(); }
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

    // ---------------------------------------------------------------------
    // Avatar selection
    // ---------------------------------------------------------------------

    /// <summary>
    /// Sent when a player switches to a different avatar bundle file. The host
    /// rebroadcasts it to other clients so they can rebuild that player's
    /// remote avatar from the new bundle.
    /// </summary>
    public sealed class AvatarChangeMsg : INetMessage
    {
        public uint NetId;                  // the player whose avatar changed
        public string BundleFile = "";      // e.g. "avatar1.bundle"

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

    // ---------------------------------------------------------------------
    // Save streaming — the host serializes its current world save (SaveContainer)
    // and streams the raw bytes to a joining client in chunks over the reliable
    // channel. The client reassembles them, overlays its own character profile
    // (money/reputation/needs/missions), writes the merged save to the coop slot
    // and loads it — so the guest enters the HOST's world but keeps its own progress.
    // ReliableOrdered guarantees in-order, complete delivery.
    // ---------------------------------------------------------------------

    /// <summary>Host -> client: announces a save transfer. <see cref="GameVersion"/> is the host's
    /// <c>SaveLoadManager.gameVersion</c> so the client can refuse a mismatched save format.</summary>
    public sealed class SaveSnapshotBeginMsg : INetMessage
    {
        public const int MaxWorldCompatibilityBytes = 60000;
        public int TotalBytes;   // bytes on the wire (the sum of all chunks)
        public int ChunkCount;
        public int GameVersion;
        public int RawBytes;     // size after gzip unpacking; 0 = the chunks are the save as it is
        public byte[] WorldCompatibility = System.Array.Empty<byte>();

        public MsgType Type => MsgType.SaveSnapshotBegin;

        public void Serialize(NetDataWriter w)
        {
            w.Put(TotalBytes);
            w.Put(ChunkCount);
            w.Put(GameVersion);
            w.Put(RawBytes);
            if (WorldCompatibility.Length > MaxWorldCompatibilityBytes)
                throw new System.IO.InvalidDataException("World compatibility data is too large");
            w.PutBytesWithLength(WorldCompatibility);
        }

        public void Deserialize(NetDataReader r)
        {
            TotalBytes = r.GetInt();
            ChunkCount = r.GetInt();
            GameVersion = r.GetInt();
            RawBytes = r.GetInt();
            if (r.AvailableBytes < sizeof(ushort))
                throw new System.IO.InvalidDataException("Truncated world compatibility length");
            int length = r.GetUShort();
            if (length > MaxWorldCompatibilityBytes || length > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Invalid world compatibility length");
            WorldCompatibility = length == 0 ? System.Array.Empty<byte>() : new byte[length];
            if (length > 0) r.GetBytes(WorldCompatibility, length);
        }
    }

    /// <summary>Host -> client: one ordered chunk of the serialized SaveContainer.</summary>
    public sealed class SaveSnapshotChunkMsg : INetMessage
    {
        public const int MaxBytes = ushort.MaxValue;

        public int Index;
        public byte[] Data = System.Array.Empty<byte>();

        public MsgType Type => MsgType.SaveSnapshotChunk;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Index);
            w.PutBytesWithLength(Data);
        }

        public void Deserialize(NetDataReader r)
        {
            Index = r.GetInt();
            if (r.AvailableBytes < sizeof(ushort))
                throw new System.IO.InvalidDataException("Truncated save snapshot chunk length");
            int len = r.GetUShort();
            if (len > MaxBytes || len > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated save snapshot chunk");
            Data = len == 0 ? System.Array.Empty<byte>() : new byte[len];
            if (len > 0) r.GetBytes(Data, len);
        }
    }

    /// <summary>Host -> client: all chunks sent; the client now merges + loads.</summary>
    public sealed class SaveSnapshotEndMsg : INetMessage
    {
        public bool Ok;

        public MsgType Type => MsgType.SaveSnapshotEnd;

        public void Serialize(NetDataWriter w) { w.Put(Ok); }
        public void Deserialize(NetDataReader r) { Ok = r.GetBool(); }
    }

    /// <summary>Client -> host: the streamed world finished loading (<see cref="Ok"/> = true) or the
    /// load failed/was refused (false). Either way the host lifts its join-pause for this client.</summary>
    public sealed class ClientWorldLoadedMsg : INetMessage
    {
        public bool Ok;

        public MsgType Type => MsgType.ClientWorldLoaded;

        public void Serialize(NetDataWriter w) { w.Put(Ok); }
        public void Deserialize(NetDataReader r) { Ok = r.GetBool(); }
    }

    // ---------------------------------------------------------------------
    // Session roster and notifications
    // ---------------------------------------------------------------------

    public sealed class SessionRosterMsg : INetMessage
    {
        public const int MaxMembers = 16;

        public struct Member
        {
            public uint NetId;
            public string Name;
            public bool IsHost;
            public MemberJoinState State;
            public int PingMs;
            public int BoatIndex;
            public string ModVersion;   // "" from a host that does not send versions
            public string VoiceKey;     // stable privacy-safe mute/volume key derived by the host
        }

        public int Revision;
        public bool AcceptingClients;
        public Member[] Members = new Member[0];

        public MsgType Type => MsgType.SessionRoster;

        public void Serialize(NetDataWriter w)
        {
            int count = Members == null ? 0 : System.Math.Min(Members.Length, MaxMembers);
            w.Put(Revision);
            w.Put(AcceptingClients);
            w.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                Member m = Members[i];
                w.Put(m.NetId);
                w.Put(m.Name ?? "");
                w.Put(m.IsHost);
                w.Put((byte)m.State);
                w.Put(m.PingMs);
                w.Put(m.BoatIndex);
                w.Put(m.VoiceKey ?? "", 32);
            }
            // Appended after the members, so a build that does not know the versions reads the
            // roster as before and leaves these bytes unread.
            for (int i = 0; i < count; i++) w.Put(ModVersions.Clean(Members[i].ModVersion));
        }

        public void Deserialize(NetDataReader r)
        {
            Revision = r.GetInt();
            AcceptingClients = r.GetBool();
            int count = r.GetByte();
            if (count > MaxMembers) throw new System.InvalidOperationException("Roster member count exceeds limit");
            Members = new Member[count];
            for (int i = 0; i < count; i++)
            {
                Members[i] = new Member
                {
                    NetId = r.GetUInt(),
                    Name = r.GetString(),
                    IsHost = r.GetBool(),
                    State = (MemberJoinState)r.GetByte(),
                    PingMs = r.GetInt(),
                    BoatIndex = r.GetInt(),
                    VoiceKey = r.GetString(32),
                };
            }
            // A host that does not send versions ends the roster here.
            bool versions = r.AvailableBytes > 0;
            for (int i = 0; i < count; i++) Members[i].ModVersion = versions ? r.GetString(ModVersions.MaxLength) : "";
        }
    }

    public sealed class GameplayNoticeMsg : INetMessage
    {
        public GameplayNoticeKind Kind;
        public uint ActorNetId;
        public string Detail = "";

        public MsgType Type => MsgType.GameplayNotice;

        public void Serialize(NetDataWriter w)
        {
            w.Put((byte)Kind);
            w.Put(ActorNetId);
            w.Put(Detail ?? "");
        }

        public void Deserialize(NetDataReader r)
        {
            Kind = (GameplayNoticeKind)r.GetByte();
            ActorNetId = r.GetUInt();
            Detail = r.GetString(256);
        }
    }

    // ---------------------------------------------------------------------
    // NPC (AI) boats — Unreliable, host -> client only
    // ---------------------------------------------------------------------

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
            public Vector3 RealVel;   // для экстраполяции; скорость от сдвига начала координат не зависит
            public short TargetIndex; // NPCBoatController.currentTargetIndex, -1 = нет цели
            public short DockIndex;   // NPCBoatController.currentDockIndex, -1 = не пришвартован
            public float ParkedTimer;
        }

        public long Tick;
        public Entry[] Boats = new Entry[0];

        public MsgType Type => MsgType.NpcBoatState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Tick);
            int count = Boats != null ? Boats.Length : 0;
            if (count > byte.MaxValue) count = byte.MaxValue;
            w.Put((byte)count);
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

        public void Deserialize(NetDataReader r)
        {
            Tick = r.GetLong();
            int count = r.GetByte();
            if (count * 50 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("Truncated NPC boat entries");
            Boats = new Entry[count];
            for (int i = 0; i < count; i++)
            {
                Boats[i] = new Entry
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

    // ---------------------------------------------------------------------
    // Shared wire helpers for Vector3/Quaternion (used from Stage 1 on).
    // ---------------------------------------------------------------------

    public static class WireExt
    {
        public static void PutVector3(this NetDataWriter w, Vector3 v)
        {
            w.Put(v.x); w.Put(v.y); w.Put(v.z);
        }

        public static Vector3 GetVector3(this NetDataReader r)
            => new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());

        public static void PutQuaternion(this NetDataWriter w, Quaternion q)
        {
            w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
        }

        public static Quaternion GetQuaternion(this NetDataReader r)
            => new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
    }
}

namespace SailwindCoop.Net
{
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
        /// <summary>One array per Gerstner set, in the order the sender enumerated them.</summary>
        public float[][] Sets = new float[0][];

        public MsgType Type => MsgType.WavePhases;

        public void Serialize(LiteNetLib.Utils.NetDataWriter w)
        {
            w.Put((byte)Sets.Length);
            for (int s = 0; s < Sets.Length; s++)
            {
                float[] a = Sets[s] ?? new float[0];
                w.Put((ushort)a.Length);
                for (int i = 0; i < a.Length; i++) w.Put(a[i]);
            }
        }

        public void Deserialize(LiteNetLib.Utils.NetDataReader r)
        {
            int n = r.GetByte();
            Sets = new float[n][];
            for (int s = 0; s < n; s++)
            {
                int len = r.GetUShort();
                if (len > r.AvailableBytes / 4) throw new System.FormatException("Truncated wave phases");
                var a = new float[len];
                for (int i = 0; i < len; i++) a[i] = r.GetFloat();
                Sets[s] = a;
            }
        }
    }

    /// <summary>One port's market in an <see cref="EconomyStateMsg"/>: the stock of every good and the
    /// capacity bonus (NaN when the port has none).</summary>
    public struct MarketPort
    {
        public short Port;
        public float Bonus;
        public float[] Supply;
    }

    /// <summary>One demand event of Economy Overhaul: a port short of a good another port makes.</summary>
    public struct MarketEvent
    {
        public int Id;
        public short Demand, Producer, Good;
        public int StartDay;
        public float Amount, Added;
    }

    /// <summary>
    /// Host → one client: the host's markets, which with Economy Overhaul are the crew's markets. Holds
    /// only what changed since the last state sent to that client, and everything now and then.
    /// <see cref="AckSeq"/> is the last <see cref="EconomyDeltaMsg"/> of this client already counted.
    /// </summary>
    public sealed class EconomyStateMsg : INetMessage
    {
        public const int MaxPorts = 512, MaxGoods = 1024, MaxEvents = 64, MaxDoubles = 64;

        public uint AckSeq;
        public bool VanillaStock;
        public bool HasFx;
        public int FxDay;
        public double[] Rates = new double[0], Basis = new double[0], Smooth = new double[0], Closes = new double[0];
        public bool HasDemand;
        public MarketEvent[] Events = new MarketEvent[0];
        public MarketPort[] Ports = new MarketPort[0];

        public MsgType Type => MsgType.EconomyState;

        public void Serialize(NetDataWriter w)
        {
            w.Put(AckSeq);
            w.Put(VanillaStock);
            w.Put(HasFx);
            if (HasFx)
            {
                w.Put(FxDay);
                EconomyWire.PutDoubles(w, Rates);
                EconomyWire.PutDoubles(w, Basis);
                EconomyWire.PutDoubles(w, Smooth);
                EconomyWire.PutDoubles(w, Closes);
            }
            w.Put(HasDemand);
            if (HasDemand)
            {
                int events = Events != null ? System.Math.Min(Events.Length, MaxEvents) : 0;
                w.Put((byte)events);
                for (int i = 0; i < events; i++)
                {
                    var e = Events[i];
                    w.Put(e.Id); w.Put(e.Demand); w.Put(e.Producer); w.Put(e.Good);
                    w.Put(e.StartDay); w.Put(e.Amount); w.Put(e.Added);
                }
            }
            int ports = Ports != null ? System.Math.Min(Ports.Length, MaxPorts) : 0;
            w.Put((ushort)ports);
            for (int i = 0; i < ports; i++)
            {
                var p = Ports[i];
                w.Put(p.Port);
                w.Put(p.Bonus);
                int goods = p.Supply != null ? System.Math.Min(p.Supply.Length, MaxGoods) : 0;
                w.Put((ushort)goods);
                for (int g = 0; g < goods; g++) w.Put(p.Supply[g]);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            AckSeq = r.GetUInt();
            VanillaStock = r.GetBool();
            HasFx = r.GetBool();
            if (HasFx)
            {
                FxDay = r.GetInt();
                Rates = EconomyWire.GetDoubles(r);
                Basis = EconomyWire.GetDoubles(r);
                Smooth = EconomyWire.GetDoubles(r);
                Closes = EconomyWire.GetDoubles(r);
            }
            HasDemand = r.GetBool();
            if (HasDemand)
            {
                int events = r.GetByte();
                if (events > MaxEvents || events * 22 > r.AvailableBytes)
                    throw new System.IO.InvalidDataException("demand event count " + events);
                Events = new MarketEvent[events];
                for (int i = 0; i < events; i++)
                    Events[i] = new MarketEvent
                    {
                        Id = r.GetInt(), Demand = r.GetShort(), Producer = r.GetShort(), Good = r.GetShort(),
                        StartDay = r.GetInt(), Amount = r.GetFloat(), Added = r.GetFloat(),
                    };
            }
            int ports = r.GetUShort();
            if (ports > MaxPorts || ports * 8 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("market port count " + ports);
            Ports = new MarketPort[ports];
            for (int i = 0; i < ports; i++)
            {
                var p = new MarketPort { Port = r.GetShort(), Bonus = r.GetFloat() };
                int goods = r.GetUShort();
                if (goods > MaxGoods || goods * sizeof(float) > r.AvailableBytes)
                    throw new System.IO.InvalidDataException("market good count " + goods);
                p.Supply = new float[goods];
                for (int g = 0; g < goods; g++) p.Supply[g] = r.GetFloat();
                Ports[i] = p;
            }
        }
    }

    /// <summary>One good's stock change at one port, made by a client's own trade.</summary>
    public struct MarketChange
    {
        public short Port, Good;
        public float Delta;
    }

    /// <summary>
    /// Client → host: what one of the client's trades did to the markets (stock per good) and to
    /// Economy Overhaul's currencies: the pressure its goods and shop trades queued for the next
    /// midnight, and a booth exchange's move of the live rates. Empty arrays when unchanged.
    /// </summary>
    public sealed class EconomyDeltaMsg : INetMessage
    {
        public const int MaxChanges = 4096;

        public uint Seq;
        public MarketChange[] Changes = new MarketChange[0];
        public double[] Cargo = new double[0], Shops = new double[0], Rates = new double[0];

        public MsgType Type => MsgType.EconomyDelta;

        public void Serialize(NetDataWriter w)
        {
            w.Put(Seq);
            int count = Changes != null ? System.Math.Min(Changes.Length, MaxChanges) : 0;
            w.Put((ushort)count);
            for (int i = 0; i < count; i++)
            {
                w.Put(Changes[i].Port);
                w.Put(Changes[i].Good);
                w.Put(Changes[i].Delta);
            }
            EconomyWire.PutDoubles(w, Cargo);
            EconomyWire.PutDoubles(w, Shops);
            EconomyWire.PutDoubles(w, Rates);
        }

        public void Deserialize(NetDataReader r)
        {
            Seq = r.GetUInt();
            int count = r.GetUShort();
            if (count > MaxChanges || count * 8 > r.AvailableBytes)
                throw new System.IO.InvalidDataException("market change count " + count);
            Changes = new MarketChange[count];
            for (int i = 0; i < count; i++)
                Changes[i] = new MarketChange { Port = r.GetShort(), Good = r.GetShort(), Delta = r.GetFloat() };
            Cargo = EconomyWire.GetDoubles(r);
            Shops = EconomyWire.GetDoubles(r);
            Rates = EconomyWire.GetDoubles(r);
        }
    }

    public sealed class FinancedCargoMsg : INetMessage
    {
        public bool Enabled;
        public int[] InstanceIds = new int[0];
        public MsgType Type => MsgType.FinancedCargo;
        public void Serialize(NetDataWriter w)
        {
            w.Put(Enabled);
            w.Put(InstanceIds.Length);
            foreach (int id in InstanceIds) w.Put(id);
        }
        public void Deserialize(NetDataReader r)
        {
            Enabled = r.GetBool();
            int count = r.GetInt();
            if (count < 0 || count > r.AvailableBytes / sizeof(int)) throw new System.FormatException("financed cargo count " + count);
            InstanceIds = new int[count];
            for (int i = 0; i < count; i++) InstanceIds[i] = r.GetInt();
        }
    }

    /// <summary>Host -> client: Economy Overhaul 1.2.0's trade offices, as named fields of its
    /// <c>OfficeState</c> (built and read in <c>Sync/EconomyOverhaulCompat.Office.cs</c>). The transport
    /// only carries the bytes.</summary>
    public sealed class OfficeStateMsg : INetMessage
    {
        public const int MaxBytes = 64 * 1024;
        public byte[] Data = new byte[0];
        public MsgType Type => MsgType.OfficeState;
        public void Serialize(NetDataWriter w) { w.Put(Data.Length); w.Put(Data); }
        public void Deserialize(NetDataReader r)
        {
            int count = r.GetInt();
            if (count < 0 || count > MaxBytes || count > r.AvailableBytes) throw new System.FormatException("office state " + count + " bytes");
            Data = new byte[count];
            r.GetBytes(Data, count);
        }
    }

    internal static class EconomyWire
    {
        public static void PutDoubles(NetDataWriter w, double[] values)
        {
            int count = values != null ? System.Math.Min(values.Length, EconomyStateMsg.MaxDoubles) : 0;
            w.Put((byte)count);
            for (int i = 0; i < count; i++) w.Put(values[i]);
        }

        public static double[] GetDoubles(NetDataReader r)
        {
            int count = r.GetByte();
            if (count > EconomyStateMsg.MaxDoubles || count * sizeof(double) > r.AvailableBytes)
                throw new System.IO.InvalidDataException("double count " + count);
            var values = new double[count];
            for (int i = 0; i < count; i++) values[i] = r.GetDouble();
            return values;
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
