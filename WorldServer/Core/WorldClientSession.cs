using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public enum PeerJoinStage : byte
    {
        Connected = 0,
        Handshaked = 1,
        StreamingTemplate = 2,
        LoadingBootstrap = 3,
        WaitingCatchUpAck = 4,
        Playing = 5,
        WaitingSpawnChoice = 6,
        CheckingMods = 7,
    }

    public sealed class WorldClientSession
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public string IdentityPubKeyHex = "";
        public string PlayerName = "";
        public string Endpoint = "";
        public PeerJoinStage Stage = PeerJoinStage.Connected;
        public byte[] Challenge = Array.Empty<byte>();
        public bool ChallengeIssued;
        public long ConnectedAtMs;

        public bool TemplateTransferActive;
        public int TemplateNextChunkIndex;
        public long TemplateStartedMs;

        public uint SubscriptionId;
        public long LoadingStartedMs;
        public uint NextBarrierSeq = 1;
        public uint CatchUpBarrierMaxSeq;
        public uint LastWalletDeltaSeq;
        internal ushort RequestedRosterBoat;
        internal long NextVesselRosterRequestMs;
        public uint LastOnsenRequestId;
        public readonly Queue<KeyValuePair<byte, INetMessage>> CatchUpQueue = new Queue<KeyValuePair<byte, INetMessage>>();

        public int PingMs = 20;
        public float JitterMs = 2f;
        public float LossRate;
        public long JoinedPlayingAtMs;
        public long SpawnChoiceStartedMs;
        public bool SupportsInteractiveSpawn;
        public ushort AboardBoatIndex;
        public Vector3 PendingTeleportTargetPos;
        public ushort PendingTeleportTargetBoatIndex;
        public long PendingTeleportGuardUntilMs;
        public bool DegradedHost;
        public ModFeatures ModFeatures = ~ModFeatures.None;
        public ModCapabilityEntry[] Capabilities = Array.Empty<ModCapabilityEntry>();
        public ModRegistrationRecord[] ModApis = Array.Empty<ModRegistrationRecord>();
        public NegotiatedModApiEntry[] EffectiveModApis = Array.Empty<NegotiatedModApiEntry>();
        public bool InitialModBaselinesSent;
        public long SkipRepOverwriteUntilWallMs;
        public long LastCharStateLogicMs = -60000L;
        public long LastRepSyncLogicMs = -60000L;
        public byte SleepPresenceFlags;
        public long LastSleepPresenceMs;
        public long BubbleCheckpointsApplied;
        public long CharStatesApplied;

        public readonly PeerEndpointInfo Routing = new PeerEndpointInfo();
#if !THUNDERSTORE
        internal HelloExtMsg PendingAuthHello;
        internal Guid PendingAuthPlayerId;
        internal string PendingAuthPubKeyHex = "";
        internal string PendingAuthPlayerName = "";
        internal long ModCheckEnteredMs;
        internal long ModCheckLastProgressMs;
        internal long ModSyncBytesSent;
        internal int ModSyncFileRequests;
        internal ServerModCatalogSnapshot OfferedModCatalog;
#endif

        internal Guid EffectivePlayerId
        {
            get
            {
                if (PlayerId != Guid.Empty) return PlayerId;
#if !THUNDERSTORE
                return PendingAuthPlayerId;
#else
                return Guid.Empty;
#endif
            }
        }

        internal string EffectivePubKeyHex
        {
            get
            {
                if (!string.IsNullOrEmpty(IdentityPubKeyHex)) return IdentityPubKeyHex;
#if !THUNDERSTORE
                return PendingAuthPubKeyHex ?? "";
#else
                return "";
#endif
            }
        }

        internal string EffectivePlayerName
        {
            get
            {
                if (!string.IsNullOrEmpty(PlayerName)) return PlayerName;
#if !THUNDERSTORE
                return PendingAuthPlayerName ?? "";
#else
                return "";
#endif
            }
        }
    }
}
