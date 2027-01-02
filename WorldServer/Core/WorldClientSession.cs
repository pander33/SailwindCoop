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
        WaitingScopedBootstrap = 8,
    }

    public sealed class WorldClientSession
    {
        internal SailwindCoop.Net.VirtualCrewPayrollWire.AssemblyBuffer VirtualCrewIngress;
        internal System.Collections.Generic.IEnumerator<byte[]> VirtualCrewReply;
        internal long VirtualCrewNextSend;
        public uint SessionId;
        internal bool SupportsLargeWorldBootstrap;
        internal bool SupportsAdminWorkbenchV1;
        internal bool AdminWeatherReceiver;
        internal bool OfferedAdminQuarantine, SupportsAdminQuarantine;
        internal ulong AdminProjectionSession;
        internal long AdminWorkbenchBudgetAtMs;
        internal int AdminWorkbenchBudgetCount;
        internal bool AdminSupportReady, AdminSupportHelp, AdminDirectTeleportPending;
        internal long AdminSupportReadyAt;
        internal bool SupportRepliesChecked;
        internal bool AdminPlayerMoveReady, AdminPlayerMoveLanding;
        internal Guid AdminPlayerMoveToken,AdminPlayerMoveDecisionToken;
        internal long AdminPlayerMoveDecisionUntil;
        internal WorldAdminEnvelopeMsg AdminPlayerMoveDecision;
        internal VesselLifecycleStateMsg AdminPlayerMoveProjection,AdminPlayerMoveShoreProjection;
        internal ushort AdminPlayerMoveLandingBoat;
        internal uint AdminPlayerMoveLandingGeneration;
        internal Vector3 AdminPlayerMoveLandingPos;
        internal long NextAdminSupportConsentAt, NextAdminSupportControlAt, NextSupportHistoryAt;
        // Only a detailed request saved on this connection has a cancellable panel ticket.
        internal string ActiveSupportTicketId;
        // Last terminal acceptance for this connection only. Never retain report text or logs.
        internal Guid LastAcceptedSupportReportId;
        internal string LastAcceptedSupportReportAck;
        // Items of this client that differ from the unmodified game; null until its whole report has arrived.
        internal Dictionary<int, ItemTemplate> ItemTemplates, PendingItemTemplates;
        internal int NextItemTemplatePart, ItemTemplateParts;
        internal uint LastScrollPresentationRequest; // per authenticated connection; not a durable item revision
        public uint NetId;
        internal long NextPrefabWarningMs;
        public Guid PlayerId;
        public string IdentityPubKeyHex = "";
        public string PlayerName = "";
        public string Endpoint = "";
        public PeerJoinStage Stage = PeerJoinStage.Connected;
        public byte[] Challenge = Array.Empty<byte>();
        public bool ChallengeIssued;
        // Key exchange of this connection. The player signs the transcript, which covers the challenge.
        internal SecureOfferMsg SecureOffer;
        internal byte[] SecureEphemeral;
        internal byte[] SecureTranscript;
        public long ConnectedAtMs;
        // Transport telemetry only, independent of gameplay timeout/clock offsets.
        internal long? PendingTransportConnectedTimestamp;

        public bool TemplateTransferActive;
        public int TemplateNextChunkIndex;
        public long TemplateStartedMs;

        public uint SubscriptionId;
        public long LoadingStartedMs;
        public uint NextBarrierSeq = 1;
        public uint CatchUpBarrierMaxSeq;
        // A transient ticket belongs to this authenticated connection *and*
        // authority scope, not the player GUID alone. Never serialized.
        private Guid _atomicRoute;
        internal Guid AtomicBoundMissionBindNonce;
        internal uint LatestAtomicBoundMissionReadyItem;
        internal StagedLeaderFreightHand StagedLeaderFreightHand;
        internal bool StagedFreightScopeWasRevoked;
        private uint _atomicBubble, _atomicEpoch;
        private ScopedJoinKey _atomicJoin;
        internal Guid CurrentAtomicIntentRoute() =>
            Routing.BubbleId != 0 && Routing.BubbleEpoch != 0 && ScopedJoin.IsValid &&
            _atomicBubble == Routing.BubbleId && _atomicEpoch == Routing.BubbleEpoch && _atomicJoin.Equals(ScopedJoin)
                ? _atomicRoute : Guid.Empty;

        internal Guid IssueAtomicIntentRoute()
        {
            _atomicJoin = ScopedJoin; _atomicBubble = Routing.BubbleId; _atomicEpoch = Routing.BubbleEpoch;
            return _atomicRoute = Guid.NewGuid();
        }

        internal Guid ForgetAtomicIntentRoute()
        {
            var old = _atomicRoute;
            _atomicRoute = Guid.Empty; _atomicJoin = default; _atomicBubble = _atomicEpoch = 0;
            return old;
        }

        internal ScopedJoinKey ScopedJoin;
        internal NativeShelfPreparedQuote PreparedNativeShelfQuote;
        internal ulong ScopedCoveredOperation;
        internal uint ScopedCoveredRevision;
        // Only identities delivered in this join may receive detached item deltas.
        internal HashSet<uint> ScopedJoinItems;
        // Current session's delivered projection identities; a native cache can
        // outlive its original bubble. Only used when revoking private cart copies.
        // No persistence, messages or event history.
        internal HashSet<uint> CartProjectionItems;
        // Live items evicted from this peer via DespawnObjectMsg (admin move / vessel storage)
        // that require an explicit baseline restore push when they re-enter this peer's scope.
        internal HashSet<uint> EvictedLiveItems;
        // Personal cart items already restored to this leader for an in-flight member withdrawal
        // (itemId -> ItemRevision), avoiding a redundant duplicate restore between Pickup and Cargo.
        internal Dictionary<uint, uint> RestoredCartReplicas;
        internal ScopedJoinFence? ScopedFence;
        /// <summary>The bubble's boat list revision the fence was cut from. The epoch does not cover it.</summary>
        internal uint ScopedFenceBoatSet;
        internal ScopedSceneReady? DeferredScopedSceneReady;
        internal bool ScopedGrantSent, ScopedResnapshotSent;
        internal bool SupportsNativeLampSocket, NativeLampModeConfirmed, NativeLampBaselineApplied;
        internal uint NativeLampSnapshotBubble, NativeLampSnapshotEpoch, NativeLampSnapshotBoatSet;
        internal int NativeLampPendingBaselines, NativeLampStaleBaselines;
        internal ulong NativeLampSnapshotCut;
        internal Guid NativeLampPoseVessel;
        internal uint NativeLampPoseGeneration, NativeLampPoseBubble, NativeLampPoseEpoch;
        internal long NativeLampPoseAt, NativeLampPoseTick = long.MinValue;
        internal Vector3 NativeLampPose;
        internal int ScopedQueueBytes;
        internal long ScopedLeaseBackoffUntilMs { get; set; }
        internal sealed class ScopedBoatFailure
        {
            internal ScopedLease Offer;
            internal long RetryAtMs;
            internal int ConsecutiveTimeouts;
            internal bool HasLogged;
            internal long LastLoggedAtMs;
            internal int SuppressedLogCount;
            // Cleared by a late Ready. YieldedLead stays, so one boat moves the role off this player only once.
            internal bool Unprepared, YieldedLead;
        }
        // Offers this client let expire, by boat. An entry describes one hull generation in one join.
        internal readonly Dictionary<ushort, ScopedBoatFailure> ScopedBoatFailures = new Dictionary<ushort, ScopedBoatFailure>();
        internal bool TryGetScopedBoatFailure(VesselRecord vessel, out ScopedBoatFailure failure)
        {
            failure = null;
            if (vessel == null || !ScopedBoatFailures.TryGetValue(vessel.BoatIndex, out var saved) ||
                saved.Offer.Vessel != vessel.VesselId || saved.Offer.Generation != vessel.Generation ||
                !saved.Offer.Holder.Equals(ScopedJoin)) return false;
            failure = saved;
            return true;
        }
        internal bool HasFailedScopedBoat(VesselRecord vessel) =>
            TryGetScopedBoatFailure(vessel, out var failure) && failure.Unprepared;
        internal bool IsScopedBoatBackedOff(VesselRecord vessel, long nowMs) =>
            HasFailedScopedBoat(vessel) && nowMs < ScopedBoatFailures[vessel.BoatIndex].RetryAtMs;
        public uint LastWalletDeltaSeq;
        internal uint LastQueuedWalletSeq;
        internal struct PendingWalletDelta
        {
            internal WalletDeltaMsg Message;
            internal long Deadline;
        }
        internal readonly Queue<PendingWalletDelta> PendingWalletDeltas = new Queue<PendingWalletDelta>();
        internal bool DrainingWallet;
        internal NativeRescuePeer NativeRescue;
        internal bool SupportsVanillaExchange;
        internal bool SupportsExactMoneyOffers, SupportsHandTransfers, SupportsDedicatedCaulk;
        internal uint LastCaulkOperation, PendingCaulkOperation, PendingCaulkLife, PendingCaulkLeader, PendingCaulkTransfer;
        internal CaulkIntent PendingCaulkTarget;
        internal float PendingCaulkAmount, PendingCaulkStack;
        internal uint PendingCaulkItemRevision;
        internal uint LastNativeWaterOperation;
        internal bool SupportsNativeConsumption;
        internal ulong ConsumeOperation;
        internal uint ConsumeSequence, ConsumeRequestSequence;
        internal long LastConsumeRefusalLogMs;
        internal uint LastConsumeRefusalItem;
        internal string LastConsumeRefusalReason;
        internal double SoupBudgetSeconds;
        internal long LastSoupSampleMs;
        internal bool SupportsShelfReservations;
        internal bool SupportsNativeShelfCheckout;
        internal int LastShelfRequest;
        internal ushort RequestedRosterBoat;
        internal long NextVesselRosterRequestMs;
        public uint LastOnsenRequestId;
        internal bool SupportsNativeOnsenPurchase;
        internal long NextOfficeWagesRequestMs;
        public readonly Queue<KeyValuePair<byte, INetMessage>> CatchUpQueue = new Queue<KeyValuePair<byte, INetMessage>>();

        // Beginning of the current nonempty interval, even if a send is draining it.
        internal long? CatchUpBacklogStartedTimestamp;

        public int PingMs = 20;
        internal bool HasPingSample;
        internal long NextOnlineRosterRequestMs;
        internal readonly LeaderLinkMeasurements LeaderLink = new LeaderLinkMeasurements();
        public float JitterMs = 2f;
        public float LossRate;
        public long JoinedPlayingAtMs;
        public long SpawnChoiceStartedMs;
        internal VanillaOwnerImport.FreshSpawnKind PrivateImportSpawnOffer;
        internal ScopedInitialSpawn? DeferredInitialSpawn;
        internal ulong DeferredReturningBootstrapOrder;
        internal long DeferredReturningBootstrapAtMs;
        public bool SupportsInteractiveSpawn;
        public bool SupportsHorizonVisual;
        public bool SupportsCrestVisual;
        internal bool SupportsCrestAtomicFollowerClock;
        public bool SupportsCargoStorageAge;
        internal CargoAgeAudienceCursor CargoAgeAudience;
        public bool SupportsAuthoritativeCargoCarrierFees;
        public string EoMarketSettings = "";
        public bool SupportsStampedNpcBoats;
        public bool SupportsDeckHandoverFence;
        internal bool SupportsAtomicStarterSet;
        public bool SupportsBubbleModProducers;
        internal bool LastEncounterProducerAvailable;
        public bool SupportsPreparedMissionDelivery;
        internal bool SupportsCrewPreparedMissionDelivery;
        internal bool SupportsReleasedMissionDelivery;
        internal bool OfferedWorldContentScrollPresentation, SupportsWorldContentScrollPresentation;
        // Independent, monotonic, ephemeral position observation for close-range private page delivery.
        internal readonly Guid MirrorSessionStamp = Guid.NewGuid();
        internal bool HasMirrorPose;
        internal long MirrorPoseTick = long.MinValue, MirrorPoseAt;
        internal Vector3 MirrorPose; // hull-local when MirrorPoseVessel is set
        internal Guid MirrorPoseVessel;
        internal uint MirrorPoseGeneration, MirrorPoseBubble, MirrorPoseEpoch;
        internal Dictionary<uint, WorldServerHost.ReleasedMissionObserverReceipt> ReleasedMissionObserverReceipts;
        internal bool SupportsPreparedMissionHistory;
        internal bool SurveyedVanillaMissionScene;
        internal bool SupportsMissionPortPolicy;
        internal bool UnderstandsBoundMissionCargo;
        internal bool HasBetterPortsForMissionPolicy;
        public ushort AboardBoatIndex;
        internal DeferredBeltWithdrawal BeltWithdrawal;
        internal List<LeaderlessShoreRelease> LeaderlessShoreDrops;
        internal List<WorldServerHost.WaterCustodyIntent> WaterBeltIntents, WaterMoveIntents;
        internal List<PublicHandSample> PublicHands;
        public Vector3 PendingTeleportTargetPos;
        internal AdminVesselJoin PendingAdminVesselJoin;
        internal uint PendingTeleportGeneration;
        internal bool AwaitingPanelLanding;
        // Exact self-teleport landing is natively proven before the new epoch.
        // Its first accepted nearby pose must be published (not RoutingOnly).
        internal bool AwaitingAdminDirectLanding;
        internal Vector3 AdminDirectLandingAnchor;
        internal long AdminDirectLandingUntil;
        internal ushort AdminDeckTravelBoatIndex; internal Vector3 AdminDeckTravelRoutePos; internal bool AdminDeckTravelFence;
        internal bool IsRelocating => PendingTeleportVesselId != Guid.Empty || AwaitingPanelLanding || AdminDeckTravelFence;
        internal bool CanAcceptLivePanelEvacuation => Stage == PeerJoinStage.Playing || Stage == PeerJoinStage.WaitingCatchUpAck;
        internal byte AdminGiveHullMask;
        internal bool AdminGiveNativeBuild107;
        internal bool IsNativeBuild107 => AdminGiveNativeBuild107; // same authenticated HelloExt.GameBuild
        internal bool AdminBodyFlightReceiver;
        internal AdminBodyFlightLease AdminBodyFlight;
        internal AdminFreeBodyFlightLease AdminFreeBodyFlight;
        internal bool AdminFreeBodyUsed;
        internal uint AdminBodyFlightSerial, AdminBodyReleasedEpoch;
        internal Guid AdminBodyPreviewOp,AdminBodyDrainedMarketOp,AdminBodyReleasedOp;
        internal long AdminBodyPreviewUntil,AdminBodyControlNext;
        internal long AdminBodyYieldUntil;
        internal uint PlayerPoseEpoch;
        internal bool HasPlayerPoseSequence;
        internal uint LastPlayerPoseSequence;
        internal uint StalePlayerPoses, WrongEpochPlayerPoses, RejectedPlayerPoses, InterimPlayerPoses;

        internal void ClearRelocationState()
        {
            AwaitingPanelLanding = false;
            AwaitingAdminDirectLanding = false;AdminDirectLandingAnchor=default;AdminDirectLandingUntil=0;
            PendingAdminVesselJoin = null;
            PendingTeleportVesselId = Guid.Empty;
            AdminDeckTravelBoatIndex=0;AdminDeckTravelRoutePos=default;AdminDeckTravelFence=false;
            PendingTeleportTargetBoatIndex = 0;
            PendingTeleportGuardUntilMs = 0L;
            PendingTeleportGeneration = 0u;
            PendingTeleportTargetPos = default;
        }

        internal uint AdvancePlayerPoseEpoch()
        {
            // Zero on a recovery broadcast means that this recipient did not teleport.
            AwaitingPanelLanding = false;
            AwaitingAdminDirectLanding = false;AdminDirectLandingAnchor=default;AdminDirectLandingUntil=0;
            PlayerPoseEpoch = PlayerPoseEpoch == uint.MaxValue ? 1u : PlayerPoseEpoch + 1u;
            HasMirrorPose = false;
            NativeLampPoseVessel = Guid.Empty;
            return PlayerPoseEpoch;
        }
        public Guid PendingTeleportVesselId;
        public Vector3 PendingTeleportSourcePos;
        public ushort PendingTeleportTargetBoatIndex;
        public long PendingTeleportGuardUntilMs;
        public bool DegradedHost;
        internal ushort ShipyardPreviewBoatIndex;
        internal uint ShipyardPreviewBubbleId;
        internal uint ShipyardPreviewBubbleEpoch;
        internal long ShipyardPreviewExpiresAtMs;

        internal void ClearShipyardPreview()
        {
            ShipyardPreviewBoatIndex = 0;
            ShipyardPreviewBubbleId = 0;
            ShipyardPreviewBubbleEpoch = 0;
            ShipyardPreviewExpiresAtMs = 0;
        }
        public ModFeatures ModFeatures = ~ModFeatures.None;
        public ModCapabilityEntry[] Capabilities = Array.Empty<ModCapabilityEntry>();
        /// <summary>Shown to the operator only; never used to decide what the player may do.</summary>
        internal List<string> UnknownMods;
        public ModRegistrationRecord[] ModApis = Array.Empty<ModRegistrationRecord>();
        public NegotiatedModApiEntry[] EffectiveModApis = Array.Empty<NegotiatedModApiEntry>();

        internal bool ReservesWorldOperation(uint mod, ushort message)
        {
            if (!ModWorldOperationWire.IsOpcode(message) || EffectiveModApis == null) return false;
            foreach (var entry in EffectiveModApis)
                if (entry != null && entry.ModId == mod)
                    return (entry.NegotiatedFlags & ModWorldOperationWire.NegotiatedFlag) != 0;
            return false;
        }
        public bool InitialModBaselinesSent;
        public long SkipRepOverwriteUntilWallMs;
        internal bool SupportsPreparedMissionReputationFence;
        internal bool SupportsBoundMissionCargo;
        internal bool UnderstandsExactMissionCargo, SupportsCanonicalMissionAcceptV1;
        internal struct FreightSpawnLease
        {
            internal Guid Id, Crew;
            internal uint Subscription, Bubble, Epoch;
            internal long WaitUntilTick;

            internal bool Matches(WorldClientSession author, Guid id) =>
                Id == id && id != Guid.Empty && Subscription == author.SubscriptionId &&
                author.Stage == PeerJoinStage.Playing && author.Routing.IsBubbleLeader &&
                author.Routing.BubbleId == Bubble && author.Routing.BubbleEpoch == Epoch;

            /// <summary>The accepting session owns the issue, not any subsequent bubble lease.
            /// The journal still checks the exact mission generation and counts its crates.</summary>
            internal bool OwnsIssue(WorldClientSession author, Guid id) =>
                Id == id && id != Guid.Empty && Subscription == author.SubscriptionId &&
                author.Stage == PeerJoinStage.Playing;
        }
        internal readonly FreightSpawnLease[] SpawningFreight = new FreightSpawnLease[CrewMissionStateMsg.MaxMissions];
        internal ulong RequiredReputationGeneration;
        internal long NextReputationProjectionWallMs;
        /// <summary>Logic time of the last demotion from bubble leader, 0 if never.</summary>
        internal long LostLeaderAtMs;
        public long LastCharStateLogicMs = -60000L;
        public long LastRepSyncLogicMs = -60000L;
        public byte SleepPresenceFlags;
        public byte SleepMaxSupportedRate;
        public byte SleepSustainableRate;
        public byte SleepProximityCapRate;
        public byte SleepHazardFlags;
        public long LastSleepPresenceMs;
        public long LastSleepTelemetryMs;

        public void ClearSleepPresence()
        {
            SleepPresenceFlags = 0;
            SleepMaxSupportedRate = 0;
            SleepSustainableRate = 0;
            SleepProximityCapRate = 0;
            SleepHazardFlags = 0;
            LastSleepPresenceMs = 0L;
            LastSleepTelemetryMs = 0L;
        }
        public long BubbleCheckpointsApplied;
        public long CharStatesApplied;

        public readonly PeerEndpointInfo Routing = new PeerEndpointInfo();
        internal ModSetting[] PendingRuleOffers;
        internal ModRegistrationRecord[] PendingRuleProof;
        internal HelloExtMsg PendingAuthHello;
        internal Guid PendingAuthPlayerId;
        internal string PendingAuthPubKeyHex = "";
        internal string PendingAuthPlayerName = "";
        internal long ModCheckEnteredMs;
        internal long ModCheckLastProgressMs;
#if !THUNDERSTORE
        internal long ModSyncBytesSent;
        internal int ModSyncFileRequests;
        internal ServerModCatalogSnapshot OfferedModCatalog;
#endif

        internal Guid EffectivePlayerId
        {
            get
            {
                if (PlayerId != Guid.Empty) return PlayerId;
                return PendingAuthPlayerId;
            }
        }

        internal string EffectivePubKeyHex
        {
            get
            {
                if (!string.IsNullOrEmpty(IdentityPubKeyHex)) return IdentityPubKeyHex;
                return PendingAuthPubKeyHex ?? "";
            }
        }

        internal string EffectivePlayerName
        {
            get
            {
                if (!string.IsNullOrEmpty(PlayerName)) return PlayerName;
                return PendingAuthPlayerName ?? "";
            }
        }
    }
}
