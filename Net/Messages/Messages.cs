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
        // handshake / session (ReliableOrdered)
        Hello = 1,        // client -> host : version + worldId + name
        HelloAck = 2,     // host -> client : accepted, assigned NetId, server tick
        Reject = 3,       // host -> client : refused, with reason
        Disconnect = 4,   // both          : graceful leave, reason

        // clock (Unreliable)
        TimeSync = 10,    // both          : round-trip clock estimation (F4)

        // object lifecycle (ReliableOrdered) — Stage 1+
        SpawnObject = 20,
        DespawnObject = 21,

        // state snapshots (Unreliable) — Stage 1+
        PlayerState = 30,
        BoatState = 31,
        EnvState = 32,
        ControlState = 33,
        AnchorState = 34,
        MooringState = 35,
        BoatDamageState = 36,

        // discrete control events (ReliableOrdered) — Stage 1+
        ControlEvent = 40,

        // interaction (ReliableOrdered) — Stage 2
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
        MissionJournal = 70,   // retired as a message, do not reuse; its body is part of the Postal offer board
        MissionReward = 71,    // host -> client : credit a mission delivery payout to the client's own wallet
        MissionAccept = 72,    // client -> host : "accept THIS mission" (full spec — offers differ per machine)
        MissionAbandon = 73,   // client -> host : "abandon the mission in slot N"
        BoatPurchase = 74,     // both : a purchasable boat was bought — mark it purchased on the other peer
        AvatarChange = 75,     // both : this player switched to a different NPC avatar appearance mid-session

        // save streaming (ReliableOrdered) — host streams its world save to a joining client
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

        // mod sharing (ReliableOrdered) — between HelloAck and the world transfer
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
        RadioState = 167,          // host -> client : Sailwind Radio devices, stacks & active track info
        RadioRequest = 168,        // client -> host : Sailwind Radio button/knob/stack/unstack action
        RadioAudio = 169,          // host -> client : 48 kHz stereo Opus music frame (Unreliable)
        PaintingState = 170,       // both : Custom Paintings picture hash + fit/background/rotation/filter
        PaintingImageRequest = 171,// both : request compressed picture bytes by SHA-256 hash (Channel 3)
        PaintingImageChunk = 172,  // both : 8 KB chunk of compressed picture bytes (Channel 3)

        EoTraderVisual = 173,  // optional EO 1.2.4 visual actors; not gameplay fleets
        CargoStorageAge = 174, // optional Dedicated server -> client age of stored cargo
        CarrierQuoteRequest = 175, // Dedicated: direct operator-managed carrier wallet/placement
        CarrierQuote = 176,
        CarrierCommit = 177,
        CarrierStatus = 178,
        CarrierReceipt = 179,
        CarrierPlacement = 180, // direct canonical carrier transition, Dedicated server -> simulator
        EoTraderFleet = 181,   // negotiated, full native EO 1.2.4 NPC fleet and authority lease
        MooringCarryCancel = 182, // Dedicated: release one exact superseded pickup, never a generic Drop
        // 183..199 reserved for parallel development on main.

        // Protocol 200+: unified WorldServer + Bubble Authority
        HelloExt = 200,
        HelloExtAck = 201,
        TemplateRequest = 202,
        TemplateChunk = 203,
        TemplateEnd = 204,
        JoinBootstrapBegin = 205,
        JoinBootstrapChunk = 206,
        JoinBootstrapEnd = 207,
        ClientBootstrapReady = 208,
        SpawnGrant = 209,
        CatchUpBarrier = 210,
        CatchUpAck = 211,
        BubbleAssign = 212,
        FarBoatState = 213,
        BubblePrewarm = 214,
        VesselHandoverFreeze = 215,
        VesselHandoverSnapshot = 216,
        VesselHandoverCommit = 217,
        BubbleCheckpoint = 218,
        MarketQuery = 219,
        MarketSnapshot = 220,
        OperationReceipt = 221,
        RelayStampedEnvelope = 222,
        ModPacketReliable = 223,
        ModPacketUnreliable = 224,
        ModStateWrite = 225,
        ModStateDelta = 226,
        ModStateBaseline = 227,
        ModStreamChunk = 228,
        SpawnOptions = 229,
        SpawnSelect = 230,
        CrewRosterState = 231,
        CrewActionRequest = 232,
        CrewMissionRequest = 233,
        CrewMissionState = 234,
        // 235..237 were ChatSend/ChatDeliver/ChatHistory; reserved since protocol 137.
        WorldClockState = 238,
        PlayerCharacterState = 239,
        RecoverVesselRequest = 240,
        VesselPurchaseOrHouseRequest = 241,
        VesselLifecycleState = 242,
        ItemOwnership = 243,
        MarketQuotes = 244, // optional dedicated map telemetry, economy authority -> server
        TradeBookQuotes = 245, // per-currency offers and local availability
        CargoTradeQuoteRequest = 246,
        CargoTradeQuote = 247,
        CargoTradeCommit = 248,
        CargoTradeStatus = 249,
        // 250 remains unassigned (asserted unknown in ProtocolSmoke).
        CargoTradeReceipt = 251,
        FarBoatVisual = 252, // optional, server -> render-only horizon clients
        CrestPrewarmVisual = 253, // optional, leader sample and scoped prewarm
        BubbleControlEnvelope = 254,
        WorldAdminEnvelope = 255,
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
        CrewInviteSent = 15,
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

    public sealed class HelloMsg : INetMessage
    {
        public int ProtocolVersion;
        public string ModVersion = "";
        public string WorldId = "";      // host save identity; must match
        public string PlayerName = "";
        public string SelectedAvatar = ""; // NPC appearance key, e.g. "npc:auto|..." or "npc:custom|..."
        public string PlayerGuid = "";
        public string GameBuild = "";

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
        }
    }

    public sealed class HelloAckMsg : INetMessage
    {
        public uint AssignedNetId;       // the joining player's NetId
        public long ServerTick;          // host clock at send (ms)
        public string HostPlayerName = "";

        public MsgType Type => MsgType.HelloAck;

        public void Serialize(NetDataWriter w)
        {
            w.Put(AssignedNetId);
            w.Put(ServerTick);
            w.Put(HostPlayerName);
        }

        public void Deserialize(NetDataReader r)
        {
            AssignedNetId = r.GetUInt();
            ServerTick = r.GetLong();
            HostPlayerName = r.GetString();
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
        // Reserved reason on the existing WorldServer drain packet. Old clients
        // still display it; the disconnect wire shape is unchanged.
        internal const string WorldServerDrainReason = "Server draining";
        public string Reason = "";

        public MsgType Type => MsgType.Disconnect;

        public void Serialize(NetDataWriter w) => w.Put(Reason);
        public void Deserialize(NetDataReader r) => Reason = r.GetString();
    }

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

    public enum ResyncDomain : byte { Controls, Anchor, Mooring, Damage, World }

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
