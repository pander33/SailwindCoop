using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Entries written by later item operations can be recovered via WAL without a normal
        // checkpoint. The first matching physical catalog must therefore be durable before play.
        private bool _pendingSignalFlaresPinCheckpoint;

        // Without it one address could hold every place and nobody else could log in.
        private const int MaxPendingLoginsPerAddress = 4;

        public void OnPeerConnected(uint sessionId, string endpoint)
        {
#if HEADLESS_SERVER
            if (AdminLabFence.IsLab(Database) && !AdminLabHealth(force: true))
            {
                DisconnectJoinPeer(sessionId, RejectReason.SessionLocked, "LAB isolation proof changed.");
                return;
            }
#endif
            if (_embeddedGuestAdmission != null && _sessionsById.ContainsKey(sessionId)) return;
            long transportConnectedTimestamp = Storage.Performance.ConnectionTimestamp();
            if (IsDraining || PreparingStop)
            {
                DisconnectJoinPeer(sessionId, RejectReason.SessionLocked, "Server is shutting down.");
                return;
            }
            if (IsSessionLocked && !IsLoopbackEndpoint(endpoint))
            {
                DisconnectJoinPeer(sessionId, RejectReason.SessionLocked, "Session is locked by the host.");
                return;
            }

            int unauthedCount = 0, fromSameAddress = 0;
            bool counted = JoinAttemptLimiter.TryGetKey(endpoint, out string address);
            foreach (var existing in _sessionsById.Values)
            {
                if (existing.Stage != PeerJoinStage.Connected) continue;
                unauthedCount++;
                if (counted && JoinAttemptLimiter.TryGetKey(existing.Endpoint, out string other) && other == address) fromSameAddress++;
            }
            if (unauthedCount >= Math.Max(8, Config.EmbeddedCapacity) || fromSameAddress >= MaxPendingLoginsPerAddress)
            {
                DisconnectJoinPeer(sessionId, RejectReason.ServerFull, "Too many pending handshakes.");
                return;
            }

            byte[] challenge = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(challenge);

            var session = new WorldClientSession
            {
                SessionId = sessionId,
                Endpoint = endpoint ?? "",
                Challenge = challenge,
                ConnectedAtMs = CurrentLogicMs(),
                PendingTransportConnectedTimestamp = transportConnectedTimestamp,
            };
            session.Routing.PeerSessionId = sessionId;
            if (_embeddedGuestAdmission != null && !_embeddedGuestAdmission.TryBindOrdinarySession(session))
            {
                DisconnectJoinPeer(sessionId, RejectReason.SessionLocked, "This hosted connection is no longer reserved.");
                return;
            }
            _sessionsById[sessionId] = session;
        }

        internal static bool IsLoopbackEndpoint(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            string s = endpoint.Trim();
            if (s.StartsWith("inproc:", StringComparison.OrdinalIgnoreCase))
                return true;
            string host = s;
            if (host.StartsWith("[", StringComparison.Ordinal))
            {
                int close = host.IndexOf(']');
                if (close <= 1) return false;
                host = host.Substring(1, close - 1);
            }
            else
            {
                int firstColon = host.IndexOf(':');
                int lastColon = host.LastIndexOf(':');
                if (firstColon > 0 && firstColon == lastColon)
                    host = host.Substring(0, firstColon);
            }
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;
            if (IPAddress.TryParse(host, out IPAddress ip))
            {
                if (IPAddress.IsLoopback(ip))
                    return true;
                if (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4()))
                    return true;
            }
            return false;
        }

        private void DisconnectJoinPeer(uint sessionId, RejectReason reason, string detail, bool deadline = false)
        {
            if (!_sessionsById.TryGetValue(sessionId, out var session) || session.Stage != PeerJoinStage.Playing)
                Storage.Performance.RecordJoinReject(reason, deadline);
            _transport.DisconnectPeer(sessionId, reason, detail);
        }

        public void OnPeerDisconnected(uint sessionId, string reason)
            => DisconnectSession(sessionId, reason, recordDeparture: true);

        // Only the optional player-facing history is muted. Transport cleanup, reasons
        // in server diagnostics and authoritative gameplay state remain unchanged.
        private void OnAdminPeerDisconnected(uint sessionId, string reason)
            => DisconnectSession(sessionId, reason, recordDeparture: false);

        private void DisconnectSession(uint sessionId, string reason, bool recordDeparture)
        {
            _embeddedGuestAdmission?.RetireServerSession(sessionId, carrierRetainsSeat: _transport is LiteNetLibWorldTransport);
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;
#if EMBEDDED_OWNER_UNITY_QA
            ForgetPrivateQaGuestStockJoin(session);
#endif
            RetireSupportPeer(session);
            RetireMirrorPeer(session); // private transient display data has no disconnect persistence
            session.ClearShipyardPreview();
            ModCompat?.OnMjolnirSessionClosed(sessionId); // old anonymous replies cannot cross a physical connection
            RevokeScopedAtomicIntentRoute(session); // transient authority only; never appends a world mutation
            if (RequiresStorageRecovery) return; // Persistent cleanup needs a healthy authoritative state.

            uint oldNetId = session.NetId;
            string oldName = session.PlayerName;
            bool wasPlaying = session.NetId != 0u && session.Stage == PeerJoinStage.Playing;
            bool hadMembership = session.NetId != 0u &&
                                 (session.Stage == PeerJoinStage.Playing || session.Stage == PeerJoinStage.WaitingCatchUpAck);
            long logicNowMs = CurrentLogicMs();

            _sessionsById.Remove(sessionId);
            if (session.ScopedJoin.IsValid) Handovers.ForgetFinalSource(session.ScopedJoin);
            if (session.SupportsHorizonVisual) _horizonVisualPeerCount--;
            if (session.PlayerId != Guid.Empty) Economy.ClearCargoQuote(session.PlayerId);
#if !THUNDERSTORE
            ModSharing?.DropSession(sessionId);
            session.OfferedModCatalog = null;
#endif
            session.PendingAuthHello = null;
            session.PendingAuthPlayerId = Guid.Empty;
            session.PendingAuthPubKeyHex = "";
            session.PendingAuthPlayerName = "";
            if (session.NetId != 0u)
            {
                _sessionsByNetId.Remove(session.NetId);
                _routingByNetId.Remove(session.NetId);
                _prewarmStateByNetId.Remove(session.NetId);
            }

            List<ItemRecord> releasedHands = null;
            if (session.PlayerId != Guid.Empty &&
                _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint activeSess) &&
                activeSess == sessionId)
            {
                _onlineSessionByPlayerId.Remove(session.PlayerId);

                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.IsOnline = false;
                    pr.IsSleeping = false;
                    pr.CurrentNetId = 0;
                    pr.CurrentBubbleId = 0;
                    pr.LastSeenUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }

                // Release held items back to LastConfirmedSupport (prevent duplication or lost cargo on Alt+F4).
                releasedHands = Database.ReleaseDisconnectedPlayerHands(session.PlayerId);
                List<uint> affectedTables = Dice.HandlePlayerDisconnected(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out List<Guid> refundedPlayers);
                for (int i = 0; i < refundedPlayers.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(refundedPlayers[i], out uint rSessId) &&
                        _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess) &&
                        rSess.Stage == PeerJoinStage.Playing)
                        SendPersonalWalletSnapshot(rSess);
                }
                for (int i = 0; i < affectedTables.Count; i++)
                {
                    if (Dice.TryGetTableInfo(affectedTables[i], out uint dBubbleId, out _))
                        BroadcastDiceTableState(dBubbleId, affectedTables[i], syncSeatedWallets: false);
                }

                if (session.NetId != 0u)
                {
                    ModCompat?.OnPeerDisconnected(session.NetId, _transport, BuildActiveModCompatPeers());
                }
            }

            if (oldNetId != 0u)
            {
                _pendingJoinWakeElapsedByNetId.Remove(oldNetId);
                ModRouter?.OnPeerDisconnected(sessionId, oldNetId);
                _modScopes.RemovePeer(oldNetId);
            }
            if (session.PlayerId != Guid.Empty)
                ModCompat?.OnSessionPeerDisconnected(session.PlayerId);
            if (wasPlaying && session.PlayerId != Guid.Empty)
                BroadcastPeerDirectoryDelta(oldNetId, session.PlayerId, session.PlayerName, Array.Empty<ModRegistrationRecord>(), deleted: true);
            if (wasPlaying && PluginHost != null && PluginHost.PluginCount > 0)
            {
                PluginHost.NotifyPeerLeft(BuildPeerSnapshot(session), string.IsNullOrWhiteSpace(reason) ? "disconnect" : reason);
            }

            session.ClearSleepPresence();

            if (hadMembership && !_draining)
                StepClustering(logicNowMs, forceRun: true);
            if (oldNetId != 0u && !RequiresScopedAuthorityV1)
            {
                var failovers = Handovers.HandleLeaderDisconnected(
                    oldNetId, logicNowMs, Database, boatIdx => FindReplacementBubble(boatIdx, oldNetId));
                DispatchHandoverSnapshots(failovers);
            }

            long sleepNowMs = CurrentLogicMs();
            UpdateServerSleepState(sleepNowMs, out _, out _, out _, out _, out bool sleepChangedOnLeave);
            if (sleepChangedOnLeave && !_draining)
                BroadcastWorldClockState(sleepNowMs);
            if (releasedHands != null && releasedHands.Count > 0 && !_draining)
                PublishReleasedHandsAfterDisconnect(releasedHands);
            if (session.PlayerId != Guid.Empty && !_draining)
                BroadcastCrewRosterToAllPlaying();

            if (oldNetId != 0u)
            {
                if ((session.StalePlayerPoses | session.WrongEpochPlayerPoses | session.InterimPlayerPoses | session.RejectedPlayerPoses) != 0)
                    EmitLog($"[PlayerPose] NetId={oldNetId} seq={session.LastPlayerPoseSequence} epoch={session.PlayerPoseEpoch} " +
                        $"stale={session.StalePlayerPoses} oldEpoch={session.WrongEpochPlayerPoses} " +
                        $"interim={session.InterimPlayerPoses} rejected={session.RejectedPlayerPoses}");
                EmitLog("Player \"" + SanitizeForLog(oldName) + "\" left the world (NetId=" + oldNetId +
                    ", reason=" + SanitizeForLog(string.IsNullOrWhiteSpace(reason) ? "disconnect" : reason, 48) +
                    ", Online=" + PlayingCount + "/" + Config.EmbeddedCapacity + ")");
                if (wasPlaying && recordDeparture) History?.Append("left", Guid.Empty, 0, session.PlayerId, oldName, SanitizeForLog(reason));
            }
        }

        public void OnPeerLatencyUpdated(uint sessionId, int pingMs)
        {
            if (_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
            {
                session.PingMs = Math.Max(0, pingMs);
                session.HasPingSample = true;
            }
        }

        private void OnPeerLinkSampled(uint sessionId, int averageRtt, int sampleRtt, long sent, long retries)
        {
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;
            session.PingMs = Math.Max(0, averageRtt);
            session.HasPingSample = true;
            session.LeaderLink.RecordTransportSample(CurrentLogicMs(), sampleRtt, sent, retries);
        }

        // Everything the client learns here is already encrypted on a network transport.
        private void SendHelloChallenge(WorldClientSession session, long logicNowMs)
        {
            uint flags = Config.AllowSteamFriendJoin ? (uint)HelloExtServerFlags.AllowSteamFriendJoin : 0u;
            if (Config.MissionTimerMode == ServerConfig.NoDeadline) flags |= (uint)HelloExtServerFlags.NoMissionDeadline;
            if (Config.AllowAllOnlineSleepFastForward) flags |= (uint)HelloExtServerFlags.AllowSleepFastForward;
            if (RequiresScopedAuthorityV1) flags |= (uint)HelloExtServerFlags.ScopedAuthorityV1;

            if (_cargoTradeCatalog?.PriceGrid == null) flags |= (uint)HelloExtServerFlags.EoMarketSettings;
            if (_warehouseProfile != null) flags |= (uint)HelloExtServerFlags.VanillaWarehouseCheckout;
            if (CargoTradeActive) flags |= (uint)HelloExtServerFlags.AuthoritativeCargoTrade;
            if (CargoCarrierFeesActive) flags |= (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees;
            if (_cargoTradeCatalog?.PriceGrid != null) flags |= (uint)HelloExtServerFlags.CargoPriceGrid;
            if (_cargoTradeCatalog?.Credit != null) flags |= (uint)HelloExtServerFlags.AtomicCargoCredit;
            if (_cargoTradeCatalog?.PriceGrid?.NativeQuotes == true) flags |= (uint)HelloExtServerFlags.EconomyNativeQuotes124;
            if (_worldContent != null) flags |= (uint)HelloExtServerFlags.WorldContent;
            flags |= (uint)(HelloExtServerFlags.HorizonVisual | HelloExtServerFlags.CrestVisualPrewarm |
                HelloExtServerFlags.StampedNpcBoats | HelloExtServerFlags.DeckHandoverFence | HelloExtServerFlags.PreparedMissionDelivery);

            if (Config.VanillaShelfReservations) flags |= (uint)HelloExtServerFlags.VanillaShelfReservations;
            flags |= (uint)(HelloExtServerFlags.CargoStorageAge | HelloExtServerFlags.ExactMoneyOffers);
            flags |= (uint)HelloExtServerFlags.CrestAtomicFollowerClock;
            flags |= (uint)HelloExtServerFlags.BoundMissionCargo;
            flags |= (uint)HelloExtServerFlags.BubbleModProducers;
            flags |= (uint)(HelloExtServerFlags.VanillaExchange | HelloExtServerFlags.CrewPreparedMissionDelivery |
                HelloExtServerFlags.ReleasedMissionDelivery |
                HelloExtServerFlags.PreparedMissionReputationFence);

            session.ChallengeIssued = true;
            session.OfferedWorldContentScrollPresentation = _worldContent != null;
            session.OfferedAdminQuarantine = WorkbenchLabActive() || AdminQuarantineVault.Active(Database);
            ModFeatures mode0Features = Config.PinFirstClientMods && ModCompat != null
                ? ModCompat.GetEffectiveModFeatures()
                : ModFeatures.None;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtAckMsg
            {
                Mode = 0,
                AdminWorkbenchV1 = true,
                AdminQuarantineV1 = session.OfferedAdminQuarantine,
                NativeRescueV2 = NativeRescueAdapterActive,
                AtomicNativeShipyardV1 = Config.AtomicNativeShipyard,
                NativeShipyardLeaseContinuity = Config.AtomicNativeShipyard && RequiresScopedAuthorityV1,
                NativeOnsenPurchaseV1 = Config.NativeOnsenPurchases,
                ScopedItemStreamsV1 = true,
                AtomicStarterSetV1 = true,
                DedicatedCaulkV1 = true,
                NativeConsumptionV1 = Database.RequiresNativeConsumption,
                DeckCharts = DeckChartsEnabled,
                CompleteNativeConsumption = CompleteNativeConsumptionEnabled,
                NativeShelfCheckoutV1 = (Database.RequiredDurableFeatures & DurableWorldFeatures.NativeShelfCheckoutV1) != 0,
                AtomicNativeWaterV1 = _requireAtomicNativeWater,
                NativeWaterReceiptV3 = _requireAtomicNativeWater,
                NativeDomainContracts = true,
                StampedBoatState = true,
                WorldContentScrollPresentation = session.OfferedWorldContentScrollPresentation,
                WorldId = Database.WorldId,
                SessionId = session.SessionId,
                AssignedNetId = 0u,
                PlayerId = Guid.Empty,
                ServerTick = logicNowMs,
                ChallengeOrAck = session.Challenge,
                TemplateSha256 = Checkpoints.TemplateSha256,
                TemplateRawBytes = Checkpoints.TemplateBytes.Length,
                ServerFlags = flags | (uint)HelloExtServerFlags.TradeBookQuotes,
                EffectiveModFeatures = (ulong)mode0Features | NativeContentAdmission.SdkOffer | HelloExtMsg.LargeWorldOffer | HelloExtMsg.AtomicMissionOfficeOffer | HelloExtMsg.LegacyRefitReceiptOffer,
                PublicEndpoint = Config.PublicEndpoint ?? "",
            });
        }

        internal void HandleSecureStart(WorldClientSession session, SecureStartMsg start, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Connected || session.SecureOffer == null || session.SecureTranscript != null) return;
            if (!(_transport is ISecureWorldTransport secure) ||
                !SecureHandshake.TryAcceptStart(session.SecureOffer, session.SecureEphemeral, start, out var keys, out byte[] transcript) ||
                !secure.InstallSession(session.SessionId, keys))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Could not establish a secure connection.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            session.SecureTranscript = transcript;
            session.SecureEphemeral = null;
            SendHelloChallenge(session, logicNowMs);
        }

        private void HandleHelloExt(WorldClientSession session, HelloExtMsg hello, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Connected)
                return;

            if (_draining)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (hello == null || hello.ProtocolVersion != Protocol.Version)
            {
                string versionDetail = hello == null
                    ? "Protocol mismatch."
                    : ModVersions.DedicatedProtocolMismatch(Protocol.Version, hello.ProtocolVersion, Config?.ServerModVersion);
                DisconnectJoinPeer(session.SessionId, RejectReason.ProtocolMismatch, versionDetail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (hello.RequestedMode == 0)
            {
                if (!string.IsNullOrEmpty(hello.WorldId) &&
                    !string.IsNullOrEmpty(Config.WorldId) &&
                    !string.Equals(hello.WorldId, Config.WorldId, StringComparison.Ordinal))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.WorldMismatch, "WorldId mismatch.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }

                if (!(_transport is ISecureWorldTransport secure)) SendHelloChallenge(session, logicNowMs);
                else if (session.SecureOffer == null)
                {
                    session.SecureOffer = secure.CreateOffer(Database.WorldId, session.Challenge, out session.SecureEphemeral);
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, session.SecureOffer);
                }
                return;
            }

            if (!session.ChallengeIssued)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Missing handshake challenge; send HelloExt mode 0 first.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            session.ChallengeIssued = false;
            if (_transport is ISecureWorldTransport secureTransport && !secureTransport.IsConfirmed(session.SessionId))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Login requires an encrypted connection.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#if EMBEDDED_OWNER_UNITY_QA
            var guestStockJoin = FindPrivateQaGuestStockJoin(session);
            guestStockJoin?.ObserveConsumedChallenge(session, hello);
#endif

            if (AdminQuarantineVault.Active(Database) && !(session.OfferedAdminQuarantine && hello.AdminQuarantineV1 && hello.AdminWorkbenchV1))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,"This LAB contains quarantined items. Update SailwindCoop before joining.");
                _sessionsById.Remove(session.SessionId);return;
            }
            const HelloExtClientFeatures completeProfileFeatures = HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.ScopedItemStreamsV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1;
            if (CompleteNativeConsumptionEnabled && (!hello.CompleteNativeConsumption || !hello.SupportsInteractiveSpawn ||
                (hello.CoreFeatures & completeProfileFeatures) != completeProfileFeatures ||
                !SailwindBuildProfile.AcceptsNative(hello.GameBuild, hello.NativeDomains, SailwindBuildCapability.NativeConsumptionV1)))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This Dedicated world requires the compatible native consumption adapter. Update SailwindCoop on the client.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (DeckChartsEnabled && (!hello.DeckCharts || !SailwindBuildProfile.AcceptsNative(hello.GameBuild, hello.NativeDomains, SailwindBuildCapability.DeckCharts)))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, "This world requires compatible public deck chart support.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (_requireAtomicNativeWater &&
                (!SailwindBuildProfile.AcceptsNative(hello.GameBuild, hello.NativeDomains, SailwindBuildCapability.NativeWater) || (hello.CoreFeatures & HelloExtClientFeatures.AtomicNativeWaterV1) == 0 ||
                 !hello.NativeWaterReceiptV3))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This Dedicated world requires the compatible water transfer adapter. Update SailwindCoop on the client.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if ((Database.RequiredDurableFeatures & DurableWorldFeatures.NativeShelfCheckoutV1) != 0)
            {
                if (hello.GameBuild != "1.0.4" || (hello.CoreFeatures & HelloExtClientFeatures.NativeShelfCheckoutV1) == 0)
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This world requires Sailwind 1.0.4 and a client with verified native shelf checkout.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                if (NativeShelfCheckoutWire.HasConflictingMods(hello.Capabilities))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This native shelf checkout pilot requires unmodified vanilla shop rules.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                session.SupportsNativeShelfCheckout = true;
            }
            if (Config.NativeOnsenPurchases)
            {
                if ((hello.CoreFeatures & HelloExtClientFeatures.NativeOnsenPurchaseV1) == 0 ||
                    !NativeOnsen104.Matches(hello.GameBuild, hello.NativeOnsenGameAssembly, hello.NativeOnsenSceneDigest))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This world requires Sailwind 1.0.4 and a Co-op client with verified hot springs purchases.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                session.SupportsNativeOnsenPurchase = true;
            }

            const HelloExtClientFeatures scoped = HelloExtClientFeatures.ScopedAuthorityV1 | HelloExtClientFeatures.DeckHandoverFence;
            if (RequiresScopedAuthorityV1 && (hello.CoreFeatures & scoped) != scoped)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This world requires a client with scoped join and simulation grants.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            session.SupportsNativeLampSocket = NativeLampSocketWire.MatchesCapability(hello.CoreFeatures);
            if (NativeLampSocketRuntime && (!session.SupportsNativeLampSocket ||
                Database.RequiresNativeWalls && (hello.CoreFeatures & HelloExtClientFeatures.NativeWallsV1) == 0))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This world requires verified native fitting support.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            Guid playerId = Guid.Empty;
            RejectReason rejectReason = RejectReason.SessionLocked;
            string authDetail = JoinAttemptLimiter.BlockedText;
            bool authorized = !_passcodeFailures.IsBlocked(session.Endpoint, logicNowMs);
#if HEADLESS_SERVER
            if (authorized && AdminLabFence.IsLab(Database) && !AdminLabHealth(force: true))
            {
                authorized = false;
                authDetail = "LAB isolation proof changed.";
            }
#endif
            if (authorized)
            {
                bool acceptedPasscode = Identity.AcceptsPasscode(hello.Passcode);
                authorized = Identity.AuthorizeJoin(hello, Config.WorldId, Protocol.Version, session.SecureTranscript ?? session.Challenge,
                    out playerId, out rejectReason, out authDetail);
                // A client without a stored passcode sends an empty one first. That is not a guess.
                if (!acceptedPasscode && !string.IsNullOrEmpty(hello.Passcode))
                    _passcodeFailures.RecordFailure(session.Endpoint, logicNowMs);
                else if (authorized)
                    _passcodeFailures.RecordSuccess(session.Endpoint);
            }
            // Do not retain credentials during mod verification or invoke plugin hooks with them.
            hello.Passcode = "";
            if (hello.SteamTicketOpt != null) Array.Clear(hello.SteamTicketOpt, 0, hello.SteamTicketOpt.Length);
            hello.SteamTicketOpt = Array.Empty<byte>();
            if (!authorized)
            {
#if EMBEDDED_OWNER_UNITY_QA
                guestStockJoin?.ObserveOrdinaryResult(session, hello, false, Guid.Empty, null, rejectReason);
#endif
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(authDetail, 120));
                DisconnectJoinPeer(session.SessionId, rejectReason, authDetail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            string authPubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            // The common Embedded shell may opt into scoped guest capacity.
            // Until it does, retain the original one-client owner-only gate.
            if (_embeddedGuestAdmission != null)
            {
                if (!ContinueEmbeddedAuthenticatedJoin(session, playerId, authPubKeyHex,
                    (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0)) return;
            }
            else if ((_transport as LiteNetLibWorldTransport)?.RequiredLoopbackOwner is EmbeddedWorldOrigin requiredOwner &&
                (!requiredOwner.Matches(Database.WorldId, Database.WorldEpoch, playerId, authPubKeyHex) ||
                 (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) == 0))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked,
                    "This connection is reserved for the selected world owner.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#if EMBEDDED_OWNER_UNITY_QA
            guestStockJoin?.ObserveOrdinaryResult(session, hello, true, playerId, authPubKeyHex, RejectReason.None);
#endif
            if (IsSessionLocked && !Identity.IsAdmin(playerId, authPubKeyHex) &&
                !IsVerifiedEmbeddedOwnerBypassingSessionLock(session, playerId, authPubKeyHex))
            {
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) + ": session is locked by the host.");
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Session is locked by the host.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (PluginHost != null && PluginHost.PluginCount > 0)
            {
                string pubKeyHex = authPubKeyHex;
                ModHookVerdict authVerdict = PluginHost.EvaluateAuthenticating(new PeerAuthContext
                {
                    SessionId = session.SessionId,
                    PlayerId = playerId,
                    PlayerName = hello.PlayerName ?? "",
                    Endpoint = session.Endpoint ?? "",
                    IdentityPubKeyHex = pubKeyHex,
                    IsAdmin = Identity.IsAdmin(playerId, pubKeyHex),
                    ClientModApis = hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>(),
                });
                if (authVerdict.IsDenied)
                {
                    EmitLog("Plugin rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                        (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                        ": " + SanitizeForLog(authVerdict.Reason, 120));
                    DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, authVerdict.Reason);
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
            }

            if (_carrierFeeCatalog != null && !_carrierFeeCatalog.MatchesClient(hello))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "Managed carriers require the approved game assembly, mod settings and cargo fee adapter.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (_cargoTradeCatalog?.Credit is CargoCreditSchedule credit && (!credit.Supports(hello) ||
                (hello.CoreFeatures & HelloExtClientFeatures.CreditNativeMissionFence) == 0))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This world requires the updated Economy Overhaul cargo credit and native mission safeguards.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (_cargoTradeCatalog?.PriceGrid != null && !_cargoTradeCatalog.PriceGrid.Matches(hello))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This pilot requires the approved Economy Overhaul 1.2.4 DLL and matching settings.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (_worldContent != null && (hello.RequestedMode & HelloExtMsg.ModeFlagWorldContent) == 0)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This world requires a client with World Content v1 support.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

#if HEADLESS_SERVER
            var ownerProbe = (_transport as LiteNetLibWorldTransport)?.OwnerAuthFixture;
            if (ownerProbe != null && !ownerProbe.TryVerify(session.SessionId, playerId, authPubKeyHex))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "The selected fixture owner identity did not match.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#endif

            bool modCheckRequested = (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0;
            bool hasProfileCap = Array.Exists(hello.Capabilities ?? Array.Empty<ModCapabilityEntry>(), c => c != null &&
                Array.Exists(DedicatedManifestMeta.RuleProfileGuids, g => string.Equals(g, c.Guid?.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (ModSharing != null && (modCheckRequested || hasProfileCap))
            {
                ServerModCatalogSnapshot catalog = ModSharing.GetSnapshot(logicNowMs) ?? ServerModCatalogSnapshot.Empty;
                var ruleOffers = ModSharing.PrepareRuleOffers(hello, catalog, out var sourceSettings);
                if (!modCheckRequested && ruleOffers != null)
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This world requires the simulation settings check. Update Sailwind Co-op and reconnect.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                List<ModCapabilityEntry> unknownMods = FindUnknownMods(hello, catalog);
                var prohibitedMods = modCheckRequested && ModCompat != null
                    ? ModCompat.FindProhibitedClientMods(hello, Config) : new List<string>();
                var prefabOffenders = new List<string>();
                string prefabProblem = modCheckRequested ? CheckWorldPrefabs(playerId, hello, prefabOffenders) : null;
                if (modCheckRequested && (prefabProblem != null || catalog.Entries.Length > 0 || ruleOffers != null || unknownMods.Count > 0 ||
                    prohibitedMods.Count > 0 || ModVersions.IsPlainReleaseVersion(Config.ServerModVersion)))
                {
                    var staleModCheckIds = new List<uint>();
                    int activeModChecks = 0;
                    foreach (WorldClientSession existing in _sessionsById.Values)
                    {
                        if (existing.SessionId == session.SessionId || existing.Stage != PeerJoinStage.CheckingMods)
                            continue;
                        if (existing.PendingAuthPlayerId == playerId)
                            staleModCheckIds.Add(existing.SessionId);
                        else
                            activeModChecks++;
                    }
                    for (int i = 0; i < staleModCheckIds.Count; i++)
                    {
                        DisconnectJoinPeer(staleModCheckIds[i], RejectReason.AlreadyConnected, "Reconnected from new connection.");
                        OnPeerDisconnected(staleModCheckIds[i], "reconnect-evicted");
                    }
                    if (activeModChecks >= Math.Max(8, Config.EmbeddedCapacity))
                    {
                        DisconnectJoinPeer(session.SessionId, RejectReason.ServerFull, "Too many pending mod checks.");
                        _sessionsById.Remove(session.SessionId);
                        return;
                    }

                    string compatProblem = "";
                    if (ModCompat != null)
                    {
                        if (!ModCompat.EvaluateClientModApis(
                                playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: false,
                                out _, out string modApiDetail, out _, hello.Capabilities))
                        {
                            compatProblem = modApiDetail;
                        }
                        else if (!ModCompat.EvaluateCapabilities(
                                hello, Config, out _, out string capDetail, out _, commitPins: false))
                        {
                            compatProblem = capDetail;
                        }
                        else if (!EvaluateFirstClientOfferedSimulationMods(hello, catalog, out string simDetail))
                        {
                            compatProblem = simDetail;
                        }
                    }

                    if (prefabProblem != null && (prefabOffenders.Count != 0 || string.IsNullOrEmpty(compatProblem)))
                        compatProblem = string.IsNullOrEmpty(compatProblem) ? prefabProblem : prefabProblem + "\n" + compatProblem;
                    string unknownRefusal = UnknownModRefusal(playerId, unknownMods);
                    bool askUnknown = Config.UnknownModPolicy == ServerConfig.UnknownModsAsk;
                    bool offerAsk = askUnknown && string.IsNullOrEmpty(compatProblem);
                    if (unknownRefusal != null || offerAsk)
                        foreach (var mod in unknownMods)
                            if (!prohibitedMods.Exists(g => string.Equals(g, mod.Guid, StringComparison.OrdinalIgnoreCase)))
                                prohibitedMods.Add(mod.Guid);
                    if (string.IsNullOrEmpty(compatProblem)) compatProblem = unknownRefusal ?? "";
                    if (!string.IsNullOrEmpty(compatProblem))
                        compatProblem = catalog.EnrichProblemText(compatProblem);

                    long enteredMs = Math.Max(1L, logicNowMs);
                    session.PendingRuleOffers = ruleOffers;
                    session.UnknownMods = UnknownModLabels(unknownMods);
                    session.PendingAuthHello = hello;
                    session.PendingAuthPlayerId = playerId;
                    session.PendingAuthPubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
                    session.PendingAuthPlayerName = SanitizeForLog(hello.PlayerName ?? "");
                    session.ModCheckEnteredMs = enteredMs;
                    session.ModCheckLastProgressMs = enteredMs;
                    var offenderSet = new HashSet<string>(prefabOffenders, StringComparer.OrdinalIgnoreCase);
                    catalog = PrefabOffer(catalog, offenderSet);
#if !THUNDERSTORE
                    session.ModSyncBytesSent = 0L;
                    session.ModSyncFileRequests = 0;
                    session.OfferedModCatalog = catalog;
#endif
                    session.Stage = PeerJoinStage.CheckingMods;

                    ModFeatures manifestFeatures = Config.PinFirstClientMods && ModCompat != null
                        ? ModCompat.GetEffectiveModFeatures()
                        : ModFeatures.None;
                    ModRegistrationRecord[] manifestApis = ModCompat != null
                        ? ModCompat.GetPinnedModApisSnapshot()
                        : Array.Empty<ModRegistrationRecord>();
                    if (prohibitedMods.Count > 0 && manifestApis.Length > 0)
                    {
                        var pinnedApis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var api in manifestApis) pinnedApis.Add(api.ModGuid);
                        prohibitedMods.RemoveAll(pinnedApis.Contains);
                    }
                    // A config-following API pin can still be in the old manifest after reload.
                    if (offenderSet.Count != 0)
                        manifestApis = Array.FindAll(manifestApis, api => !offenderSet.Contains(api.ModGuid));
                    foreach (string offender in prefabOffenders)
                        if (!prohibitedMods.Exists(g => string.Equals(g, offender, StringComparison.OrdinalIgnoreCase)))
                            prohibitedMods.Add(offender);

                    var manifest = new ModManifestMsg
                    {
#if !THUNDERSTORE
                        FilesOffered = ModSharing.IsShareEnabled,
#endif
                        Mods = catalog.Entries,
                        Settings = ModSharing.BuildManifestSettings(Config.WorldName, compatProblem, ruleOffers, sourceSettings, catalog,
                            unknownMods, askUnknown, prohibitedMods,
                            offerAsk ? DedicatedManifestMeta.ProhibitedPolicyAsk : DedicatedManifestMeta.ProhibitedPolicyRefuse,
                            Config.PinFirstClientMods && prohibitedMods.Count > 0 ? ModCompat?.GetPinnedCapabilitiesSnapshot() : null),
                        Features = manifestFeatures,
                        HostModApis = manifestApis,
                    };
                    if (!manifest.TryGetPages(out var pages))
                    {
                        DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked,
                            "The server mod manifest exceeds the file index or metadata capacity.");
                        _sessionsById.Remove(session.SessionId);
                        return;
                    }
#if EMBEDDED_OWNER_UNITY_QA
                    var guestStockOffer = guestStockJoin?.CaptureApprovedStockOffer(session, catalog, manifest);
                    using (TryArmPrivateUnityQaSignedOffer(session, authPubKeyHex, catalog, manifest))
#endif
                    foreach (var page in pages)
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, page);
#if EMBEDDED_OWNER_UNITY_QA
                    guestStockJoin?.ObserveStockOfferSendReturned(session, catalog, manifest, guestStockOffer);
                    if (UnityQaOwnerEvidence != null &&
                        _sessionsById.TryGetValue(session.SessionId, out var currentOfferedPeer) &&
                        ReferenceEquals(currentOfferedPeer, session))
                        UnityQaOwnerEvidence.ObserveActualOffer(currentOfferedPeer);
#endif
                    return;
                }
            }

#if HEADLESS_SERVER
            if (ownerProbe != null)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, "The fixture requires an actual mod manifest.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#endif
            CompleteAuthenticatedJoin(session, hello, playerId, logicNowMs, wallNowMs);
        }

        private void HandleModSyncResult(WorldClientSession session, ModSyncResultMsg msg, long logicNowMs, long wallNowMs)
        {
            if (session == null || session.Stage != PeerJoinStage.CheckingMods || msg == null)
                return;

#if HEADLESS_SERVER
            if (AdminLabFence.IsLab(Database) && !AdminLabHealth(force: true))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "LAB isolation proof changed.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#endif
            HelloExtMsg hello = session.PendingAuthHello;
            Guid playerId = session.PendingAuthPlayerId;
#if EMBEDDED_OWNER_UNITY_QA
            FindPrivateQaGuestStockJoin(session)?.ObserveModSyncBeforeCleanup(session);
            var unityQaOriginalOffer = UnityQaOwnerEvidence != null ? session.OfferedModCatalog : null;
#endif
            session.PendingAuthHello = null;
            session.PendingAuthPlayerId = Guid.Empty;
            session.PendingAuthPubKeyHex = "";
            session.PendingAuthPlayerName = "";
#if !THUNDERSTORE
            session.OfferedModCatalog = null;
            ModSharing?.DropSession(session.SessionId);
#endif

            if (_draining)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (msg.Decision != ModSyncDecision.Proceed || hello == null || playerId == Guid.Empty)
            {
                EmitLog("Player \"" + SanitizeForLog(hello != null ? hello.PlayerName : session.Endpoint) +
                    "\" left at mod check from " + SanitizeForLog(session.Endpoint, 64) + ".");
                DisconnectJoinPeer(session.SessionId, RejectReason.None, "");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            session.PendingRuleProof = session.PendingRuleOffers == null ? null : msg.ClientModApis;
            string pubHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            if (Identity.IsBanned(playerId, pubHex))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Player is banned from this server.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (!Identity.IsAdmin(playerId, pubHex) && !Identity.IsWhitelisted(playerId, pubHex))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Player is not on the server allowlist.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (IsSessionLocked && !Identity.IsAdmin(playerId, pubHex) &&
                !IsVerifiedEmbeddedOwnerBypassingSessionLock(session, playerId, pubHex))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Session is locked by the host.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

#if HEADLESS_SERVER
            if ((_transport as LiteNetLibWorldTransport)?.OwnerAuthFixture is EmbeddedOwnerAuthFixture fixture &&
                !fixture.TryCompleteMods(session.SessionId, playerId, pubHex))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "The fixture owner route is no longer current.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
#endif
            CompleteAuthenticatedJoin(session, hello, playerId, logicNowMs, wallNowMs
#if EMBEDDED_OWNER_UNITY_QA
                , unityQaOriginalOffer, pubHex
#endif
            );
        }

        private bool IsVerifiedEmbeddedOwnerBypassingSessionLock(WorldClientSession session, Guid playerId, string pubKeyHex)
        {
            if (session == null || playerId == Guid.Empty || string.IsNullOrEmpty(pubKeyHex))
                return false;
            if (_embeddedGuestAdmission != null)
                return _embeddedGuestAdmission.IsArmedOwnerSession(session, playerId, pubKeyHex);
            if ((_transport as LiteNetLibWorldTransport)?.RequiredLoopbackOwner is EmbeddedWorldOrigin requiredOwner)
                return requiredOwner.Matches(Database.WorldId, Database.WorldEpoch, playerId, pubKeyHex);
            return false;
        }

        private bool EvaluateFirstClientOfferedSimulationMods(HelloExtMsg hello, ServerModCatalogSnapshot catalog, out string detail)
        {
            detail = "";
            bool enforceCatalog = Config.AutoRequireSharedClientMods ||
                (Config.PinFirstClientMods && ModCompat != null && !ModCompat.HasPinnedCapabilities);
            if (!enforceCatalog)
                return true;
            if (catalog == null || catalog.Entries == null || catalog.Entries.Length == 0)
                return true;

            var clientCaps = new Dictionary<string, ModCapabilityEntry>(StringComparer.OrdinalIgnoreCase);
            if (hello != null && hello.Capabilities != null)
            {
                for (int i = 0; i < hello.Capabilities.Length; i++)
                {
                    ModCapabilityEntry cap = hello.Capabilities[i];
                    if (cap != null && !string.IsNullOrWhiteSpace(cap.Guid))
                        clientCaps[cap.Guid.Trim()] = cap;
                }
            }

            List<string> missing = null;
            List<string> mismatched = null;
            for (int i = 0; i < catalog.Entries.Length; i++)
            {
                ModPlugin[] plugins = catalog.Entries[i]?.Plugins;
                if (plugins == null) continue;
                for (int p = 0; p < plugins.Length; p++)
                {
                    ModPlugin plug = plugins[p];
                    if (plug == null || string.IsNullOrWhiteSpace(plug.Guid)) continue;
                    string guid = plug.Guid.Trim();
                    if (ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid) ||
                        !ServerModCompatCoordinator.IsWorldCriticalOrFeatureMod(guid))
                    {
                        continue;
                    }

                    string ver = (plug.Version ?? "").Trim();
                    if (!clientCaps.TryGetValue(guid, out ModCapabilityEntry clientEntry))
                    {
                        (missing ?? (missing = new List<string>())).Add(
                            ver.Length > 0 ? (guid + " (" + ver + ")") : guid);
                    }
                    else if (ver.Length > 0 &&
                             !string.Equals((clientEntry.Version ?? "").Trim(), ver, StringComparison.OrdinalIgnoreCase))
                    {
                        (mismatched ?? (mismatched = new List<string>())).Add(
                            guid + " (expected " + ver + ", client has " + (clientEntry.Version ?? "") + ")");
                    }
                }
            }

            if ((missing == null || missing.Count == 0) && (mismatched == null || mismatched.Count == 0))
                return true;

            var sb = new StringBuilder();
            if (missing != null && missing.Count > 0)
            {
                sb.Append(missing.Count == 1 ? "Missing server simulation mod: " : "Missing server simulation mods: ")
                  .Append(string.Join(", ", missing))
                  .Append('.');
            }
            if (mismatched != null && mismatched.Count > 0)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(mismatched.Count == 1 ? "Server simulation mod version mismatch for " : "Server simulation mod version mismatches: ")
                  .Append(string.Join(", ", mismatched))
                  .Append('.');
            }
            detail = sb.ToString();
            return false;
        }

        private bool HasJoinedSharedMarketPeer()
        {
            foreach (var active in _sessionsByNetId.Values)
                if ((active.ModFeatures & ModFeatures.SharedMarkets) != 0)
                    return true;
            return false;
        }

        private bool TryCompleteJoinCapabilities(WorldClientSession session, HelloExtMsg hello,
            ServerModCatalogSnapshot currentCatalog, bool commitPins)
        {
            // The adapter publishes native state which must survive a checkpoint.
            // Reserve its one sidecar at admission (old worlds can be exactly full).
            bool managedHammock = HammockSaveLedger.NeedsReservation(Database, hello.Capabilities);
            if (managedHammock && !HammockSaveLedger.HasRoom(Database))
            {
                DisconnectJoinPeer(session.SessionId,RejectReason.SessionLocked,HammockSaveLedger.CapacityError);
                _sessionsById.Remove(session.SessionId);
                return false;
            }
            if (ModCompat == null || ModCompat.EvaluateCapabilities(hello, Config, out RejectReason modReject,
                out string modDetail, out _, commitPins: commitPins))
            {
                if (!managedHammock || !commitPins || HammockSaveLedger.TryReserve(Database)) return true;
                DisconnectJoinPeer(session.SessionId,RejectReason.SessionLocked,HammockSaveLedger.CapacityError);
                _sessionsById.Remove(session.SessionId);
                return false;
            }

            if (currentCatalog != null)
                modDetail = currentCatalog.EnrichProblemText(modDetail);
            EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                ": " + SanitizeForLog(modDetail, 120));
            DisconnectJoinPeer(session.SessionId, modReject, modDetail);
            _sessionsById.Remove(session.SessionId);
            return false;
        }

        private void CompleteAuthenticatedJoin(WorldClientSession session, HelloExtMsg hello, Guid playerId, long logicNowMs, long wallNowMs
#if EMBEDDED_OWNER_UNITY_QA
            , ServerModCatalogSnapshot unityQaOriginalOffer = null, string unityQaVerifiedPublicKey = null
#endif
        )
        {
            if (_draining)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Server is shutting down.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            uint flags = Config.AllowSteamFriendJoin ? (uint)HelloExtServerFlags.AllowSteamFriendJoin : 0u;
            if (Config.MissionTimerMode == ServerConfig.NoDeadline) flags |= (uint)HelloExtServerFlags.NoMissionDeadline;
            if (Config.AllowAllOnlineSleepFastForward) flags |= (uint)HelloExtServerFlags.AllowSleepFastForward;
            if (RequiresScopedAuthorityV1) flags |= (uint)HelloExtServerFlags.ScopedAuthorityV1;

            if (NativeRescueAdapterActive)
            {
                if (!AllowsNativeRescueClient(hello))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This experimental recovery world requires the verified vanilla Sailwind and matching recovery adapter.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                session.NativeRescue = new NativeRescuePeer();
            }

            if (Config.AtomicNativeShipyard && !AllowsNativeShipyardClient(hello))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This experimental world requires the verified vanilla Sailwind 1.0.4 shipyard adapter. Update Sailwind Co-op and verify the vanilla game files.");
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (_warehouseProfile != null)
            {
                string incompatible = null;
                if (!SailwindBuildProfile.SupportsClaimedVersion(hello.GameBuild, SailwindBuildCapability.VanillaWarehouse))
                    incompatible = "This server requires a verified Sailwind build for vanilla warehouse checkout (1.0.2 or 1.0.3).";
                else if ((hello.CoreFeatures & HelloExtClientFeatures.VanillaWarehouseCheckout) == 0)
                    incompatible = "This server requires vanilla warehouse checkout. Update Sailwind Co-op and verify the vanilla game files.";
                foreach (var cap in hello.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                    if (cap != null && !string.IsNullOrWhiteSpace(cap.Guid) &&
                        (ModCapabilityMap.ClampClientFlags(cap.Guid, cap.FeatureFlags) &
                            (ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul | ModFeatures.BetterTradeBook | ModFeatures.VirtualCrewTrade)) != 0)
                        incompatible = "Vanilla warehouse checkout cannot use economy mods, trade book mods or Virtual Crew.";
                if (incompatible != null)
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, incompatible);
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                flags |= (uint)HelloExtServerFlags.VanillaWarehouseCheckout;
            }

            if (CargoTradeActive)
            {
                if ((hello.RequestedMode & HelloExtMsg.ModeFlagCargoTrade) == 0 ||
                    !string.Equals(hello.GameBuild, _cargoTradeCatalog.GameVersion, StringComparison.Ordinal))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This world requires the authoritative cargo adapter for Sailwind " + _cargoTradeCatalog.GameVersion + ".");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                if (_cargoTradeCatalog.PriceGrid != null)
                {
                    if (!_cargoTradeCatalog.PriceGrid.Matches(hello))
                    {
                        DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                            "This pilot requires the approved Economy Overhaul 1.2.4 DLL and matching settings.");
                        _sessionsById.Remove(session.SessionId);
                        return;
                    }
                    flags |= (uint)HelloExtServerFlags.CargoPriceGrid;
                    if (_cargoTradeCatalog.PriceGrid.NativeQuotes) flags |= (uint)HelloExtServerFlags.EconomyNativeQuotes124;
                }
                if (_cargoTradeCatalog.Credit != null) flags |= (uint)HelloExtServerFlags.AtomicCargoCredit;
                flags |= (uint)HelloExtServerFlags.AuthoritativeCargoTrade;
            }

            if (_worldContent != null)
            {
                if ((hello.RequestedMode & HelloExtMsg.ModeFlagWorldContent) == 0)
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This world requires a client with World Content v1 support.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                flags |= (uint)HelloExtServerFlags.WorldContent;
            }

            if (Config.VanillaShelfReservations)
            {
                if (!CanReserveNativeShelves(hello))
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                        "This server requires vanilla Sailwind 1.0.2 with physical shelf reservations.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                session.SupportsShelfReservations = true;
                flags |= (uint)HelloExtServerFlags.VanillaShelfReservations;
            }

            if (Database.RequiresNativeConsumption &&
                ((hello.CoreFeatures & HelloExtClientFeatures.NativeConsumptionV1) == 0 ||
                 !SailwindBuildProfile.AcceptsNative(hello.GameBuild, hello.NativeDomains, SailwindBuildCapability.NativeConsumptionV1)))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch,
                    "This world requires a compatible native consumption adapter.");
                _sessionsById.Remove(session.SessionId);
                return;
            }
            session.SupportsNativeConsumption = Database.RequiresNativeConsumption;

            var offenders = new List<string>();
            string prefabProblem = CheckWorldPrefabs(playerId, hello, offenders);
            NegotiatedModApiEntry[] effectiveModApis = Array.Empty<NegotiatedModApiEntry>();
            if (ModCompat != null && !ModCompat.EvaluateClientModApis(
                    playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: false,
                    out RejectReason modApiReject, out string modApiDetail, out effectiveModApis, hello.Capabilities))
            {
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(modApiDetail, 120));
                DisconnectJoinPeer(session.SessionId, modApiReject, offenders.Count == 0 ? modApiDetail : prefabProblem + "\n" + modApiDetail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            if (ModWorldPolicy.IsInactive(effectiveModApis, ModIdHasher.ComputeModId(ModCapabilityMap.ShipyardExpansionGuid)) &&
                ShipyardRigContinuity.WorldNeedsAdapter(Database))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, ShipyardRigContinuity.AdapterNeeded);
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (!TryAdmitVittlesBinding(session, hello, effectiveModApis, out string vittlesProblem))
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, vittlesProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (_embeddedGuestAdmission != null && !ContinueEmbeddedAuthenticatedJoin(session, playerId,
                IdentityCrypto.ToHex(hello.IdentityPubKey), (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0, final: true))
                return;
            ServerModCatalogSnapshot currentCatalog = ModSharing != null ? ModSharing.GetSnapshot(logicNowMs) : null;
            if (prefabProblem != null)
            {
                EmitLog("[Prefabs] " + SanitizeForLog(prefabProblem, 512));
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, prefabProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (currentCatalog != null && !EvaluateFirstClientOfferedSimulationMods(hello, currentCatalog, out string firstClientSimProblem))
            {
                string enrichedSimProblem = currentCatalog.EnrichProblemText(firstClientSimProblem);
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(enrichedSimProblem, 120));
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, enrichedSimProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            // Before the pins are committed: a refused player must not leave their mods in them.
            List<ModCapabilityEntry> unknownMods = FindUnknownMods(hello, currentCatalog);
            string unknownModProblem = UnknownModRefusal(playerId, unknownMods);
            if (unknownModProblem != null)
            {
                EmitLog("Rejected join from " + SanitizeForLog(session.Endpoint, 64) +
                    (!string.IsNullOrWhiteSpace(hello.PlayerName) ? " (\"" + SanitizeForLog(hello.PlayerName) + "\")" : "") +
                    ": " + SanitizeForLog(unknownModProblem, 1000));
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, unknownModProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }
            session.UnknownMods = UnknownModLabels(unknownMods);

#if HEADLESS_SERVER
            if ((_transport as LiteNetLibWorldTransport)?.OwnerAuthFixture is EmbeddedOwnerAuthFixture ownerFixture)
            {
                if (!TryCompleteJoinCapabilities(session, hello, currentCatalog, commitPins: false)) return;

                // The sole cancellation boundary is after read-only checks,
                // immediately before the common committing phase. A timeout
                // observed after it may end the connection, but cannot undo
                // or relabel anything this serialized ordinary join commits.
                bool passed = ownerFixture.MarkPreAllocationCut(session.SessionId);
                if (!passed || !ownerFixture.AllowCanonicalSpawn)
                {
                    DisconnectJoinPeer(session.SessionId, passed ? RejectReason.None : RejectReason.SessionLocked,
                        passed ? "Owner admission fixture complete." : "Owner admission fixture route is no longer current.");
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
            }
#endif
            if (_embeddedGuestAdmission != null && !ContinueEmbeddedAuthenticatedJoin(session, playerId,
                IdentityCrypto.ToHex(hello.IdentityPubKey), (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0, final: true))
                return;
            string profileProblem = ModSharing?.RuleProofProblem(session.PendingRuleOffers, session.PendingRuleProof);
            if (profileProblem != null)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.ModVersionMismatch, profileProblem);
                _sessionsById.Remove(session.SessionId);
                return;
            }
            if (!TryCompleteJoinCapabilities(session, hello, currentCatalog, commitPins: true)) return;

            ModCapabilityEntry[] normalizedCaps = hello.Capabilities ?? Array.Empty<ModCapabilityEntry>();
            ModFeatures capsMask = ModFeatures.None;
            for (int i = 0; i < normalizedCaps.Length; i++)
            {
                ModCapabilityEntry entry = normalizedCaps[i];
                if (entry != null && !string.IsNullOrWhiteSpace(entry.Guid) &&
                    !ModWorldPolicy.IsInactive(effectiveModApis, ModIdHasher.ComputeModId(entry.Guid)) &&
                    !ServerModCompatCoordinator.SynchronizesItself(hello.ClientModApis, entry.Guid))
                    capsMask |= ModCapabilityMap.ClampClientFlags(entry.Guid, entry.FeatureFlags);
            }
            const ModFeatures perPeerEconomyFeatures = ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124 | OfficeWagesReceipt.Feature |
                ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1;
            if (_cargoTradeCatalog?.PriceGrid == null &&
                (capsMask & ModFeatures.EoMarketContinuation124) != 0 &&
                (hello.CoreFeatures & HelloExtClientFeatures.EoMarketSettings) != 0 &&
                EoMarketContinuation.ValidSettings(hello.EoMarketSettings))
            {
                session.EoMarketSettings = hello.EoMarketSettings;
                flags |= (uint)HelloExtServerFlags.EoMarketSettings;
            }
            else capsMask &= ~(ModFeatures.EoMarketContinuation124 | ModFeatures.EoTraderFleet124);
            bool galleyPot = (capsMask & ModFeatures.GalleyPotV1) != 0 && CompleteNativeConsumptionEnabled &&
                Array.Exists(normalizedCaps, c => c != null && string.Equals(c.Guid, "com.dixiecapt.sailwind.betterstoves", StringComparison.OrdinalIgnoreCase) &&
                    (c.Version == "1.0.20" || c.Version == "1.0.20.0")) &&
                !Array.Exists(normalizedCaps, c => c != null && string.Equals(c.Guid, "com.dixiecapt.sailwind.vittles", StringComparison.OrdinalIgnoreCase) &&
                    c.Version != "1.0.80" && c.Version != "1.0.80.0");
            bool climateLease = (capsMask & ClimateStateMsg.LeaseFeature) == ClimateStateMsg.LeaseFeature;
            const ModFeatures fireflyFeatures = ModFeatures.SailorsKeepsakes | ModFeatures.KeepsakesFireflyVisual;
            bool keepsakesFireflyVisual = (capsMask & fireflyFeatures) == fireflyFeatures;
            ModFeatures perPeerEconomy = capsMask & perPeerEconomyFeatures;
            if (_cargoTradeCatalog?.Credit?.Native != true)
                perPeerEconomy &= ~(ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1);
            capsMask &= ~(ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1);
            if (Config.PinFirstClientMods && ModCompat != null)
                capsMask &= ModCompat.GetEffectiveModFeatures();
            capsMask |= perPeerEconomy;
            capsMask &= ~(ModFeatures.GalleyPotV1 | ModFeatures.ClimateWriterLease | ModFeatures.KeepsakesFireflyVisual);
            if (galleyPot && (capsMask & (ModFeatures.BetterStoves | ModFeatures.VittlesSoup)) != 0) capsMask |= ModFeatures.GalleyPotV1;
            if (climateLease && (capsMask & ModFeatures.Climate)!=0) capsMask |= ModFeatures.ClimateWriterLease;
            if (keepsakesFireflyVisual && (capsMask & ModFeatures.SailorsKeepsakes)!=0) capsMask |= ModFeatures.KeepsakesFireflyVisual;
            // A strict grid requires the adapter independently of the general
            // mod pin. Its build/settings handshake has already checked the bit.
            bool strictCargoCondition = _cargoTradeCatalog?.PriceGrid?.RequiresVerifiedCondition == true ||
                ServerModCompatCoordinator.RequiresEo133Condition(Config);
            const ModFeatures conditionRequirements = ModFeatures.EconomyOverhaul | ModFeatures.EconomyCargoCondition124;
            if (strictCargoCondition) capsMask |= conditionRequirements;
            if (_cargoTradeCatalog?.PriceGrid?.NativeQuotes == true)
                capsMask |= ModFeatures.EconomyNativeQuotes124; // The catalog already proved client readiness.
            if (_cargoTradeCatalog?.Credit?.Native == true)
                capsMask |= ModFeatures.EconomyNativeCredit124;
            if (strictCargoCondition ||
                (Config.PinFirstClientMods && (capsMask & conditionRequirements) == conditionRequirements))
                flags |= (uint)HelloExtServerFlags.VerifiedCargoCondition;
            session.Capabilities = normalizedCaps;
            session.ModFeatures = capsMask;

            // Reconnect handling: cleanly terminate any stale session for the same PlayerId first
            if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint oldSessionId) && oldSessionId != session.SessionId)
            {
                DisconnectJoinPeer(oldSessionId, RejectReason.AlreadyConnected, "Reconnected from new connection.");
                OnPeerDisconnected(oldSessionId, "reconnect-evicted");
            }

            if (ModCompat != null)
            {
                bool hadPhysicalPin = Array.Exists(ModCompat.GetPinnedModApisSnapshot(), ModConsumable.IsCompatible);
                if (!ModCompat.EvaluateClientModApis(
                    playerId, hello.ClientModApis, Config, PluginHost, commitSessionPins: true,
                    out RejectReason commitReject, out string commitDetail, out effectiveModApis, normalizedCaps))
                {
                    DisconnectJoinPeer(session.SessionId, commitReject, commitDetail);
                    _sessionsById.Remove(session.SessionId);
                    return;
                }
                if ((!hadPhysicalPin && Array.Exists(ModCompat.GetPinnedModApisSnapshot(), ModConsumable.IsCompatible)) ||
                    _pendingSignalFlaresPinCheckpoint)
                {
                    _pendingSignalFlaresPinCheckpoint = true;
                    try
                    {
                        if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                            throw new IOException("No checkpoint was written.");
                        _pendingSignalFlaresPinCheckpoint = false;
                    }
                    catch (Exception ex)
                    {
                        EmitLog("[Mods] Failed to save Signal Flares world requirements: " + ex.Message);
                        ModCompat.OnSessionPeerDisconnected(playerId);
                        DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Could not save required world mods.");
                        _sessionsById.Remove(session.SessionId);
                        return;
                    }
                }
            }
            // Inactive rows stay out, so the router, the state store and baselines refuse them for old clients too.
            session.ModApis = Array.FindAll(SanitizeSessionModApis(hello.ClientModApis),
                row => !ModWorldPolicy.IsInactive(effectiveModApis, row.ModId));
            session.EffectiveModApis = effectiveModApis ?? Array.Empty<NegotiatedModApiEntry>();
            // Only worlds offering the starter scroll advertise recovery. Older clients ignore this bit.
            if (TryGroundScrollProduct(0, out var herald) && herald.StarterBelt)
                foreach (var entry in session.EffectiveModApis)
                    if (entry.ModId == herald.Mod.Registration.ModId &&
                        (entry.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0)
                        entry.NegotiatedFlags |= ModConsumable.HeraldRecoveryFlag;

#if EMBEDDED_OWNER_UNITY_QA
            // Observation only: normal caps, Mod API and required checkpoint
            // work all succeeded. This is not a profile/spawn/Playing result.
            if (unityQaOriginalOffer != null && UnityQaOwnerEvidence != null &&
                _sessionsById.TryGetValue(session.SessionId, out var currentAdjudicatedPeer) &&
                ReferenceEquals(currentAdjudicatedPeer, session))
                UnityQaOwnerEvidence.ObserveActualOrdinaryCapabilities(currentAdjudicatedPeer, hello, playerId,
                    unityQaVerifiedPublicKey, unityQaOriginalOffer);
#endif
            if (_embeddedGuestAdmission != null && !ContinueEmbeddedAuthenticatedJoin(session, playerId,
                IdentityCrypto.ToHex(hello.IdentityPubKey), (hello.RequestedMode & HelloExtMsg.ModeFlagModCheck) != 0, final: true))
                return;
            if (!CommitWorldPrefabs(session, playerId, hello, currentCatalog)) return;
            bool willDeferStarterGrant = Database.IsNewWorld || hello.SupportsInteractiveSpawn;
            PlayerRecord pr = Economy.EnsureAuthenticatedPlayerCreated(playerId, hello.PlayerName, hello.Avatar, wallNowMs, Config.IsSingleCrewMode, deferStarterGrant: willDeferStarterGrant);
            if (Config.IsSingleCrewMode)
                Economy.ReconcilePlayerForSingleCrewMode(playerId, wallNowMs);
            uint netId = Sessions.AllocateNetId();

            pr.IsOnline = true;
            pr.CurrentNetId = netId;
            pr.LastSeenUtcMs = wallNowMs;

            session.NetId = netId;
            session.PlayerId = playerId;
            session.IdentityPubKeyHex = IdentityCrypto.ToHex(hello.IdentityPubKey);
            session.PlayerName = pr.Name;
            session.SupportsInteractiveSpawn = hello.SupportsInteractiveSpawn;
            session.SupportsHorizonVisual = (hello.RequestedMode & HelloExtMsg.ModeFlagHorizonVisual) != 0;
            if (session.SupportsHorizonVisual) _horizonVisualPeerCount++;
            session.SupportsCrestVisual = (hello.RequestedMode & HelloExtMsg.ModeFlagCrestVisual) != 0;
            session.SupportsCrestAtomicFollowerClock = session.SupportsCrestVisual &&
                (hello.CoreFeatures & HelloExtClientFeatures.CrestAtomicFollowerClock) != 0;
            // The fence is optional and uses the existing real-stock seed path. Never make
            // an EO provider or the separate authoritative checkout satisfy this contract.
            if (!CargoTradeActive && ModCompat?.SupportsVanillaWarehouseStockFence == true &&
                (session.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.BetterTradeBook | ModFeatures.SharedMarkets)) == 0 &&
                !HasJoinedSharedMarketPeer())
                flags |= (uint)HelloExtServerFlags.VanillaWarehouseStockFence;
            session.SupportsLargeWorldBootstrap = hello.LargeWorldBootstrap;
            session.SupportsExactMoneyOffers = (hello.CoreFeatures & HelloExtClientFeatures.ExactMoneyOffers) != 0;
            if (session.SupportsExactMoneyOffers) flags |= (uint)HelloExtServerFlags.ExactMoneyOffers;
            session.SupportsHandTransfers = Database.RequiresHandTransfers && session.SupportsExactMoneyOffers &&
                (hello.CoreFeatures & HelloExtClientFeatures.HandTransfersV1) != 0;
            session.SupportsVanillaExchange = (hello.CoreFeatures & HelloExtClientFeatures.VanillaExchange) != 0;
            if (session.SupportsVanillaExchange) flags |= (uint)HelloExtServerFlags.VanillaExchange;
            session.SupportsCargoStorageAge = (hello.CoreFeatures & HelloExtClientFeatures.CargoStorageAge) != 0;
            session.SupportsAuthoritativeCargoCarrierFees = _carrierFeeCatalog?.MatchesClient(hello) == true;
            if (session.SupportsAuthoritativeCargoCarrierFees) flags |= (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees;
            if (session.SupportsCargoStorageAge) flags |= (uint)HelloExtServerFlags.CargoStorageAge;
            if (session.SupportsCrestVisual) flags |= (uint)HelloExtServerFlags.CrestVisualPrewarm;
            if (session.SupportsCrestAtomicFollowerClock) flags |= (uint)HelloExtServerFlags.CrestAtomicFollowerClock;
            if (session.SupportsHorizonVisual) flags |= (uint)HelloExtServerFlags.HorizonVisual;
            if (_transport is LiteNetLibWorldTransport) flags |= (uint)HelloExtServerFlags.CharacterOnDisconnect;
            session.SupportsPreparedMissionDelivery = (hello.CoreFeatures & HelloExtClientFeatures.PreparedMissionDelivery) != 0;
            session.SupportsMissionPortPolicy = (hello.CoreFeatures & HelloExtClientFeatures.MissionPortPolicy) != 0;
            session.UnderstandsBoundMissionCargo = session.SupportsMissionPortPolicy ||
                (hello.CoreFeatures & HelloExtClientFeatures.BoundMissionCargo) != 0;
            session.HasBetterPortsForMissionPolicy = MissionPortPolicy.HasBetterPorts(normalizedCaps) ||
                (session.ModFeatures & ModFeatures.BetterPorts) != 0;
            bool knownNativeMissionBuild = SailwindBuildProfile.AcceptsNative(
                hello.GameBuild, hello.NativeDomains, SailwindBuildCapability.VanillaMissionScene);
            session.SurveyedVanillaMissionScene = knownNativeMissionBuild && session.SupportsMissionPortPolicy &&
                session.SupportsPreparedMissionDelivery && !session.HasBetterPortsForMissionPolicy &&
                (hello.CoreFeatures & HelloExtClientFeatures.CrewPreparedMissionDelivery) != 0;
            session.SupportsCrewPreparedMissionDelivery = session.SurveyedVanillaMissionScene;
            if (session.SupportsCrewPreparedMissionDelivery) flags |= (uint)HelloExtServerFlags.CrewPreparedMissionDelivery;
            session.SupportsReleasedMissionDelivery = session.SupportsCrewPreparedMissionDelivery &&
                (hello.CoreFeatures & HelloExtClientFeatures.ReleasedMissionDelivery) != 0;
            if (session.SupportsReleasedMissionDelivery) flags |= (uint)HelloExtServerFlags.ReleasedMissionDelivery;
            session.SupportsPreparedMissionHistory = session.SupportsCrewPreparedMissionDelivery && !HasCanonicalCargoCredit &&
                (hello.CoreFeatures & HelloExtClientFeatures.PreparedMissionHistory) != 0;
            session.SupportsPreparedMissionReputationFence = knownNativeMissionBuild && session.SupportsMissionPortPolicy &&
                (hello.CoreFeatures & HelloExtClientFeatures.PreparedMissionReputationFence) != 0;
            if (session.SupportsPreparedMissionReputationFence) flags |= (uint)HelloExtServerFlags.PreparedMissionReputationFence;
            session.SupportsBoundMissionCargo = session.SupportsPreparedMissionReputationFence && session.SupportsCrewPreparedMissionDelivery &&
                !HasCanonicalCargoCredit && (session.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.MissionRework | ModFeatures.BetterPorts | ModFeatures.PostalExpansion)) == 0 &&
                (hello.CoreFeatures & HelloExtClientFeatures.BoundMissionCargo) != 0;
            if (session.SupportsBoundMissionCargo) flags |= (uint)HelloExtServerFlags.BoundMissionCargo;
            session.UnderstandsExactMissionCargo = (hello.CoreFeatures & HelloExtClientFeatures.CanonicalMissionAcceptV1) != 0;
            session.SupportsCanonicalMissionAcceptV1 = session.UnderstandsExactMissionCargo && session.SupportsBoundMissionCargo;
            session.SupportsDedicatedCaulk = (hello.CoreFeatures & HelloExtClientFeatures.DedicatedCaulkV1) != 0 &&
                NativeCaulkCatalog.Matches(hello.GameBuild, hello.NativeCaulkCatalogDigest);
            session.SupportsDeckHandoverFence = (hello.CoreFeatures & HelloExtClientFeatures.DeckHandoverFence) != 0;
            session.SupportsAtomicStarterSet = (hello.CoreFeatures & HelloExtClientFeatures.AtomicStarterSetV1) != 0;
            if (session.SupportsDeckHandoverFence) flags |= (uint)HelloExtServerFlags.DeckHandoverFence;
            session.Routing.SupportsStampedBoatState = hello.StampedBoatState;
            session.Routing.SupportsScopedItemStreams = (hello.CoreFeatures & HelloExtClientFeatures.ScopedItemStreamsV1) != 0;
            session.SupportsWorldContentScrollPresentation = session.OfferedWorldContentScrollPresentation &&
                (flags & (uint)HelloExtServerFlags.WorldContent) != 0 && hello.RequestsWorldContentScrollPresentation;
            session.SupportsAdminWorkbenchV1 = hello.AdminWorkbenchV1;
            // Match the exact admitted game version; neither Hello nor the hull witness attests the loaded scene.
            session.AdminGiveNativeBuild107 = string.Equals(hello.GameBuild,"1.0.7",StringComparison.Ordinal);
            session.AdminGiveHullMask = 0;
            session.SupportsAdminQuarantine = session.OfferedAdminQuarantine && hello.AdminWorkbenchV1 && hello.AdminQuarantineV1;
            session.SupportsBubbleModProducers = (hello.CoreFeatures & HelloExtClientFeatures.BubbleModProducers) != 0;
            if (session.SupportsBubbleModProducers) flags |= (uint)HelloExtServerFlags.BubbleModProducers;
            session.SupportsStampedNpcBoats = (hello.RequestedMode & HelloExtMsg.ModeFlagStampedNpcBoats) != 0;
            if (session.SupportsStampedNpcBoats) flags |= (uint)HelloExtServerFlags.StampedNpcBoats;
            ModSharing?.CommitRuleProof(session.PendingRuleOffers, session.PendingRuleProof);
            session.PendingRuleOffers = null;
            session.PendingRuleProof = null;
            session.Stage = PeerJoinStage.Handshaked;
            session.SubscriptionId = _nextSubscriptionId++;
            session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
            session.Routing.NetId = netId;
            session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);

            _onlineSessionByPlayerId[playerId] = session.SessionId;
            _sessionsByNetId[netId] = session;
            _routingByNetId[netId] = session.Routing;

            EmitLog("Player \"" + SanitizeForLog(session.PlayerName) + "\" authenticated from " +
                SanitizeForLog(session.Endpoint, 64) + " (NetId=" + netId + ", PlayerId=" + playerId.ToString("N") + ")");
            if (unknownMods.Count > 0)
                EmitLog("[Mods] Player \"" + SanitizeForLog(session.PlayerName) + "\" has mods this server does not know: " +
                    DescribeUnknownMods(unknownMods) + ". Suspect them first if this player sees a different world.");

            ModFeatures effectiveModFeatures = Config.PinFirstClientMods && ModCompat != null
                ? ModCompat.GetEffectiveModFeatures()
                : capsMask;
            if (strictCargoCondition) effectiveModFeatures |= conditionRequirements;
            if (_cargoTradeCatalog?.Credit?.Native == true)
                effectiveModFeatures |= ModFeatures.EconomyNativeCredit124;
            effectiveModFeatures = (effectiveModFeatures & ~perPeerEconomyFeatures) | perPeerEconomy;
            effectiveModFeatures = (effectiveModFeatures & ~ModFeatures.GalleyPotV1) | (capsMask & ModFeatures.GalleyPotV1);
            effectiveModFeatures = (effectiveModFeatures & ~ModFeatures.ClimateWriterLease) | (capsMask & ModFeatures.ClimateWriterLease);
            effectiveModFeatures = (effectiveModFeatures & ~ModFeatures.KeepsakesFireflyVisual) | (capsMask & ModFeatures.KeepsakesFireflyVisual);

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtAckMsg
            {
                Mode = 1,
                AdminWorkbenchV1 = session.SupportsAdminWorkbenchV1,
                AdminQuarantineV1 = session.SupportsAdminQuarantine,
                NativeRescueV2 = session.NativeRescue != null,
                AtomicNativeShipyardV1 = Config.AtomicNativeShipyard,
                NativeShipyardLeaseContinuity = Config.AtomicNativeShipyard && RequiresScopedAuthorityV1,
                HandTransfersV1 = session.SupportsHandTransfers,
                ScopedItemStreamsV1 = session.Routing.SupportsScopedItemStreams,
                AtomicStarterSetV1 = session.SupportsAtomicStarterSet,
                NativeConsumptionV1 = session.SupportsNativeConsumption,
                CanonicalMissionAcceptV1 = session.SupportsCanonicalMissionAcceptV1,
                DedicatedCaulkV1 = session.SupportsDedicatedCaulk,
                PreparedMissionHistory = session.SupportsPreparedMissionHistory,
                NativeOnsenPurchaseV1 = session.SupportsNativeOnsenPurchase,
                NativeShelfCheckoutV1 = session.SupportsNativeShelfCheckout,
                DeckCharts = DeckChartsEnabled,
                CompleteNativeConsumption = CompleteNativeConsumptionEnabled,
                AtomicNativeWaterV1 = _requireAtomicNativeWater,
                NativeWaterReceiptV3 = _requireAtomicNativeWater,
                NativeDomainContracts = hello.NativeDomains != NativeDomainContract.None,
                WorldContentScrollPresentation = session.SupportsWorldContentScrollPresentation,
                WorldId = Database.WorldId,
                WorldEpoch = Database.WorldEpoch,
                SessionId = session.SessionId,
                AssignedNetId = netId,
                PlayerId = playerId,
                ServerTick = logicNowMs,
                ChallengeOrAck = session.Challenge,
                TemplateSha256 = Checkpoints.TemplateSha256,
                TemplateRawBytes = Checkpoints.TemplateBytes.Length,
                ServerFlags = flags | (uint)HelloExtServerFlags.TradeBookQuotes,
                EffectiveModFeatures = ((ulong)effectiveModFeatures & ~HelloExtMsg.LargeWorldOffer) |
                    (session.SupportsLargeWorldBootstrap ? HelloExtMsg.LargeWorldOffer : 0UL) |
                    HelloExtMsg.LegacyRefitReceiptOffer,
                PublicEndpoint = Config.PublicEndpoint ?? "",
                EffectiveModApis = session.EffectiveModApis,
                PreparedMissionPortMask = session.SupportsMissionPortPolicy
                    ? PreparedMissionPorts.BuildAllowedMask(Ports) : (ulong?)null,
            });
            SendModWorldStatuses(session, hello);
        }

        // The configured owner always decides. An imported save or a new World Pack names
        // nobody: it goes to an operator, or to the first player if there are none.
        internal bool MayClaimPrivateImport(Guid playerId, string pubKeyHex)
        {
            if (playerId == Guid.Empty) return false;
            if (Config.ImportOwnerPlayerId != Guid.Empty) return playerId == Config.ImportOwnerPlayerId;
            return VanillaOwnerImport.IsOpenTo(Database, playerId, out bool alreadyBound) &&
                (alreadyBound || !Identity.HasAdmins || Identity.IsAdmin(playerId, pubKeyHex));
        }

        private void BeginBootstrapForSession(WorldClientSession session, long nowMs)
        {
            if (MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex))
                Economy.TryCompletePendingVanillaOwnerImport(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Economy.EnsureHostCrew(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            GrantCoopGuideBeltBeforeBootstrap(session);
            GrantWorldContentStarterBeltBeforeBootstrap(session);
            session.Stage = PeerJoinStage.LoadingBootstrap;
            session.ClearRelocationState();
            session.LoadingStartedMs = nowMs;
            session.CatchUpQueue.Clear();

            long baselineTick = Database.ServerTick;
            if (RequiresScopedAuthorityV1) BeginScopedJoin(session, baselineTick);
            if (NativeLampSocketRuntime)
            {
                session.NativeLampModeConfirmed = false;
                session.NativeLampBaselineApplied = false;
                session.NativeLampSnapshotBubble = session.NativeLampSnapshotEpoch = session.NativeLampSnapshotBoatSet = 0;
                session.NativeLampPendingBaselines = session.NativeLampStaleBaselines = 0;
                session.NativeLampSnapshotCut = 0;
                _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered,
                    NativeLampSocketWire.Mode(session.ScopedJoin, confirmed: false, walls: Database.RequiresNativeWalls));
                return; // ModeAck is on the authenticated interactive lane.
            }
            SendJoinBootstrapAtCut(session, baselineTick);
        }

        internal void SendJoinBootstrapAtCut(WorldClientSession session, long baselineTick)
        {
            // Capture and enqueue from the same closed cut, never from an in-flight reducer.
            try
            {
                lock (WalTx.SyncRoot)
                {
                    WalTx.EnsureCommittedCutLocked();
                    Wal.EnterCommittedRead();
                    try
                    {
                        byte[] packed = PrepareJoinBootstrap(session, baselineTick, null, out int rawBytes, out uint crc32, out var visible);
                        SendPreparedJoinBootstrap(session, baselineTick, packed, rawBytes, crc32, visible);
                    }
                    finally { Wal.ExitCommittedRead(); }
                }
            }
            catch (BootstrapLimitException e) { RefuseBootstrapLimit(session, e); }
        }

        private void RefuseBootstrapLimit(WorldClientSession session, BootstrapLimitException error)
        {
            // Cleanup can write the WAL. Never invoke it inside a committed read.
            DisconnectJoinPeer(session.SessionId, RejectReason.WorldMismatch, error.Message);
            OnPeerDisconnected(session.SessionId, "bootstrap-limit");
        }

        private byte[] PrepareJoinBootstrap(WorldClientSession session, long tick, PlayerRecord player,
            out int rawBytes, out uint crc32, out HashSet<uint> visible)
        {
            visible = new HashSet<uint>();
            return Database.BuildJoinBootstrapCompressed(session.PlayerId, tick, out rawBytes, out crc32,
                includeEoConditions: (session.ModFeatures & ModFeatures.EconomyCargoCondition124) != 0,
                visibleItems: visible, joinPlayer: player, adminProjection: session.SupportsAdminQuarantine,
                largeWorld: session.SupportsLargeWorldBootstrap);
        }

        private void SendPreparedJoinBootstrap(WorldClientSession session, long baselineTick, byte[] packed,
            int rawBytes, uint crc32, HashSet<uint> visible)
        {
            session.ScopedJoinItems = RequiresScopedAuthorityV1 ? visible : null;
            // Keep the sent identities across a join refresh: the native cache
            // may still contain rows from the earlier cut.
            if (session.CartProjectionItems == null)
                session.CartProjectionItems = RequiresScopedAuthorityV1 ? new HashSet<uint>(visible) : visible;
            else foreach (uint id in visible)
                NoteCartProjection(session, id);
            session.EvictedLiveItems = null;
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.JoinBootstrapChunkBytes));
            int chunkCount = Math.Max(1, (packed.Length + chunkSize - 1) / chunkSize);

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapBeginMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                TotalBytes = packed.Length,
                ChunkCount = chunkCount,
                RawBytes = rawBytes,
                PayloadCrc32 = crc32,
            });

            SendBootstrapChunks(_transport, session.SessionId, packed, chunkSize, chunkCount);

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapEndMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                Ok = true,
                Error = "",
            });
        }

        internal static void SendBootstrapChunks(IWorldServerTransport transport, uint sessionId,
            byte[] packed, int chunkSize, int chunkCount)
        {
            // Only reuse a frame when the transport explicitly consumes it synchronously.
            // Retaining transports must still get independent, exact-sized chunk payloads.
            var frames = transport as IWorldFrameTransport;
            var frame = frames == null ? null : new NetDataWriter(true,
                Math.Min(chunkSize, packed.Length) + sizeof(byte) + sizeof(ulong) + 2 * sizeof(int));
            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * chunkSize;
                int count = Math.Min(chunkSize, packed.Length - offset);
                if (frames != null)
                {
                    frame.Reset();
                    frame.Put((byte)MsgType.JoinBootstrapChunk);
                    JoinBootstrapChunkMsg.WriteBody(frame, sessionId, c, new ArraySegment<byte>(packed, offset, count));
                    frames.SendFrame(sessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered,
                        MsgType.JoinBootstrapChunk, frame, true);
                    continue;
                }

                byte[] slice = new byte[count];
                if (count > 0) Buffer.BlockCopy(packed, offset, slice, 0, count);
                transport.SendToPeer(sessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapChunkMsg
                {
                    SessionId = sessionId,
                    ChunkIndex = c,
                    Data = slice,
                });
            }
        }

        private void GateSpawnOrBeginBootstrap(WorldClientSession session, long logicNowMs, long wallNowMs)
        {
            if (!ContinueEmbeddedReadyJoin(session)) return;
            if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr) &&
                !pr.HasCompletedInitialSpawn)
            {
                // Only an already-authenticated, explicitly bound T08 owner can skip the usual
                // spawn options. Keep guests, ordinary Host New and ordinary imports unchanged.
                if (Config.ImportOwnerPlayerId == session.PlayerId && VanillaOwnerImport.HasHostResume(Database))
                {
                    if (DeferScopedInitialSpawn(session, selection: null, logicNowMs)) return;
                    CompleteAutomaticInitialSpawn(session, logicNowMs, wallNowMs);
                    return;
                }
                // An explicit Embedded guest seat means one internal host-directed option.
                // Keep the legacy payload exchange for capable clients, while old noninteractive
                // clients join the same authoritative support without a legacy payload.
                if (IsDirectedEmbeddedGuest(session))
                {
                    if (session.SupportsInteractiveSpawn)
                    {
                        session.Stage = PeerJoinStage.WaitingSpawnChoice;
                        session.SpawnChoiceStartedMs = Math.Max(1L, logicNowMs);
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                            BuildDirectedEmbeddedGuestOffer(session));
                    }
                    else
                    {
                        if (DeferScopedInitialSpawn(session, selection: null, logicNowMs)) return;
                        CompleteAutomaticInitialSpawn(session, logicNowMs, wallNowMs);
                    }
                    return;
                }
                if (session.SupportsInteractiveSpawn &&
                    string.Equals(Config.NormalizedSpawnPolicy, ServerConfig.SpawnPolicyPlayerChoice, StringComparison.Ordinal))
                {
                    session.Stage = PeerJoinStage.WaitingSpawnChoice;
                    session.SpawnChoiceStartedMs = Math.Max(1L, logicNowMs);
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsgForSession(session, pr));
                    return;
                }

                if (Database.IsNewWorld || session.SupportsInteractiveSpawn)
                {
                    if (DeferScopedInitialSpawn(session, selection: null, logicNowMs)) return;
                    CompleteAutomaticInitialSpawn(session, logicNowMs, wallNowMs);
                    return;
                }
            }

            if (!DeferScopedReturningBootstrap(session, logicNowMs))
                BeginReturningBootstrap(session, logicNowMs, wallNowMs);
        }

        private void BeginReturningBootstrap(WorldClientSession session, long logicNowMs, long wallNowMs)
        {
            if (!ContinueEmbeddedReadyJoin(session)) return;
            if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
            {
                RestoreStoredVesselsOnReconnect(session, pr, logicNowMs, wallNowMs);
                EnsurePlayerSupportNotStored(session, pr);
            }
            BeginBootstrapForSession(session, logicNowMs);
        }

        private void CompleteAutomaticInitialSpawn(WorldClientSession session, long logicNowMs, long wallNowMs)
        {
            if (IsDirectedEmbeddedGuest(session))
            {
                CompleteDirectedEmbeddedGuestSpawn(session, null, logicNowMs, wallNowMs);
                return;
            }
            if (!CompletePlayerSpawnAndNotify(session, 0, Database.StartRegion, Guid.Empty, logicNowMs, wallNowMs,
                preserveExistingWorldSpawn: ShouldPreserveImportedSpawn(session.PlayerId, 0, Database.StartRegion),
                automatic: true))
                return;
            if (Database.Players.TryGetValue(session.PlayerId, out var pr))
            {
                RestoreStoredVesselsOnReconnect(session, pr, logicNowMs, wallNowMs);
                EnsurePlayerSupportNotStored(session, pr);
            }
            BeginBootstrapForSession(session, logicNowMs);
        }

        private void EnsurePlayerSupportNotStored(WorldClientSession session, PlayerRecord pr)
        {
            if (session == null || !TryFallbackToStarterPier(pr)) return;
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = pr.SupportPos;
        }

        private bool TryFallbackToStarterPier(PlayerRecord pr)
        {
            if (pr == null || pr.SupportKind != SupportAnchorKind.Vessel) return false;
            VesselRecord supV = null;
            if (pr.SupportVesselId != Guid.Empty)
                Database.Vessels.TryGetValue(pr.SupportVesselId, out supV);
            if (supV == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out supV);
            if (supV != null && !supV.IsStored)
                return false;

            int fallbackRegion = supV != null
                ? Math.Max(0, Math.Min(2, (int)supV.StarterRegion))
                : Math.Max(0, Math.Min(2, Database.StartRegion));
            WorldDatabase.GetRegionStarterSpec(fallbackRegion, out _, out _, out _, out Vector3 dockPos, out Quaternion dockRot, out _, out string sceneKey, out _, out _, out _);
            pr.SupportKind = SupportAnchorKind.Shore;
            pr.SupportVesselId = Guid.Empty;
            pr.SupportBoatIndex = 0;
            pr.SupportSceneKey = sceneKey;
            pr.SupportPos = dockPos;
            pr.SupportRot = dockRot;
            return true;
        }

        private void RestoreStoredVesselsOnReconnect(WorldClientSession session, PlayerRecord pr, long logicNowMs, long wallNowMs)
        {
            if (session == null || pr == null || session.PlayerId == Guid.Empty)
                return;
            if (!Economy.RestoreStoredVesselsForPlayer(session.PlayerId, wallNowMs, out List<VesselRecord> restored) ||
                restored == null || restored.Count == 0)
                return;

            session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
            session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);
            StepClustering(logicNowMs, forceRun: true);

            var peers = new List<WorldClientSession>(_sessionsById.Values);
            for (int i = 0; i < restored.Count; i++)
            {
                VesselRecord rv = restored[i];
                if (rv == null) continue;
                var restoredNotice = new VesselLifecycleStateMsg
                {
                    Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                    Succeeded = true,
                    BoatIndex = rv.BoatIndex,
                    VesselId = rv.VesselId,
                    OwnerCrewId = rv.OwnerCrewId,
                    Manifest = BuildVesselManifest(rv),
                    ErrorReason = "restored",
                };
                for (int pi = 0; pi < peers.Count; pi++)
                {
                    WorldClientSession s = peers[pi];
                    if (s == null || s.SessionId == session.SessionId) continue;
                    if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                    {
                        NoteCartManifestProjection(s, restoredNotice.Manifest);
                        _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, restoredNotice);
                    }
                    else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                    {
                        NoteCartManifestProjection(s, restoredNotice.Manifest);
                        EnqueueCatchUp(s, PeerExt.InteractiveChannel, restoredNotice);
                    }
                }
                PublishVesselLifecycleEvent("restored", rv);
            }
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[StarterStorage] Restored " + restored.Count + " stored starter boat(s) for \"" + SanitizeForLog(session.PlayerName) + "\".");
        }

        private bool CanOfferOldCharacterImport(WorldClientSession session, PlayerRecord joiner)
        {
            if (joiner == null || joiner.PlayerId == Guid.Empty || joiner.HasCompletedInitialSpawn)
                return false;
            if (LegacyCharacterImport.HasImported(Database, joiner.PlayerId))
                return false;
            if (!WorldContentStarterBeltLedger.HasRoom(Database))
                return false;

            EmbeddedWorldOrigin embeddedOrigin = null;
            bool isEmbedded = Database.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) &&
                EmbeddedWorldOrigin.TryDecode(originBytes, out embeddedOrigin) &&
                embeddedOrigin.Epoch == Database.WorldEpoch &&
                string.Equals(embeddedOrigin.WorldId.ToString("N"), Database.WorldId, StringComparison.Ordinal);
            if (!isEmbedded && !Config.AllowOldCharacters)
                return false;

            // Never offered to the owner of a world made from their own save.
            if (!Database.IsNewWorld)
            {
                if (MayClaimPrivateImport(joiner.PlayerId, session?.IdentityPubKeyHex))
                    return false;
                if (HostCrewRecord.Read(Database) is HostCrewRecord hostCrew && hostCrew.OwnerPlayerId == joiner.PlayerId)
                    return false;
                if (isEmbedded && embeddedOrigin.OwnerPlayerId == joiner.PlayerId)
                    return false;
            }
            return true;
        }


        private int[] CollectExtraKnownBeltPrefabs(WorldClientSession session)
        {
            var seen = new HashSet<int>();
            var extra = new List<int>();
            bool kemy = KemyNavigationWire.AllowsImport(session?.EffectiveModApis);
            void AddExtra(int prefab)
            {
                if (!Database.AllowsPrefab(prefab)) return;
                if (KemyNavigationWire.IsPrefab(prefab) && !kemy) return;
                if (LegacyCharacterImport.IsKnownVanillaPrefab(prefab)) return;
                if (ItemCatalogService.Default.TryGetItem(prefab, out _)) return;
                if (seen.Add(prefab))
                    extra.Add(prefab);
            }

            if (ItemCatalog != null)
            {
                int[] catalogIds = ItemCatalog.GetKnownPrefabIndices();
                for (int i = 0; i < catalogIds.Length; i++)
                    AddExtra(catalogIds[i]);
            }
            if (_worldContent != null)
            {
                foreach (int prefab in _worldContent.Prefabs.Keys)
                    AddExtra(prefab);
            }
            if (UsesConsumableCatalog(session))
            {
                for (int prefab = ModConsumable.FirstBox; prefab < ModConsumable.FirstUnit + 4; prefab++)
                    AddExtra(prefab);
            }
            if (kemy)
                for (int id = KemyNavigationWire.FirstPrefab; id <= KemyNavigationWire.LastPrefab; id++) AddExtra(id);
            foreach (int id in PrefabAuthority.ExtraSlots) AddExtra(id);
            // The wire hint is bounded. An admitted client's own verified directory
            // supplies the other local IDs; the server still checks every belt row.
            if (extra.Count == 0) return Array.Empty<int>();
            extra.Sort((a, b) =>
            {
                int order = KemyNavigationWire.IsPrefab(b).CompareTo(KemyNavigationWire.IsPrefab(a));
                return order != 0 ? order : a.CompareTo(b);
            });
            if (extra.Count > SpawnOptionsMsg.MaxExtraKnownPrefabs)
                extra.RemoveRange(SpawnOptionsMsg.MaxExtraKnownPrefabs, extra.Count - SpawnOptionsMsg.MaxExtraKnownPrefabs);
            extra.Sort();
            return extra.ToArray();
        }

        private SpawnOptionsMsg BuildSpawnOptionsMsg(PlayerRecord joiner)
            => BuildSpawnOptionsMsgForSession(null, joiner);

        private bool IsDirectedEmbeddedGuest(WorldClientSession session) =>
            Config.EmbeddedGuestsStartInHostCrew && _embeddedGuestAdmission?.IsGuestSession(session) == true;

        private int DirectedEmbeddedOfferRegion => Math.Max(0, Math.Min(2, Database.StartRegion));

        private SpawnOptionsMsg BuildDirectedEmbeddedGuestOffer(WorldClientSession session)
        {
            int[] catalog = CollectExtraKnownBeltPrefabs(session);
            byte region = (byte)DirectedEmbeddedOfferRegion;
            // Do not write host world/deck coordinates or the selected vessel into the offer.
            // Legacy-aware clients need the offer to read a local file, not to choose a spawn.
            // Even when ledger capacity is exhausted, a readable legacy profile must fail at
            // commit rather than be silently replaced by a fresh character.
            return new SpawnOptionsMsg
            {
                CrewMode = 0, DefaultRegion = region, AllowOldCharacters = true,
                ExtraKnownPrefabs = catalog,
                Options = new[] { new SpawnOptionDto
                {
                    OptionId = 1, Kind = SpawnOptionDto.KindEmbeddedHost, Region = region,
                    VesselId = Guid.Empty, BoatIndex = 0, Title = "Join host", CurrencyRegion = region,
                    Subtitle = "",
                    HullName = EmbeddedLegacyBeltWire.OfferMarker,
                } },
            };
        }

        private void RefuseDirectedGuestSpawn(WorldClientSession session, string detail)
        {
            DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, detail);
            OnPeerDisconnected(session.SessionId, "directed-guest-spawn-denied");
        }

        private void CompleteDirectedEmbeddedGuestSpawn(WorldClientSession session, LegacyCharacterImportDto legacy,
            long logicNowMs, long wallNowMs)
        {
            // Both the immediate and deferred scoped paths repeat the admission check,
            // then sample the owner publication and current server profile at commit time.
            if (!ContinueEmbeddedReadyJoin(session)) return;
            if (_embeddedGuestAdmission == null ||
                !_embeddedGuestAdmission.TryGetPublishedOwnerForGuest(session, out var owner) ||
                owner.AdminDeckTravelFence || owner.AdminPlayerMoveToken!=Guid.Empty || owner.AdminPlayerMoveLanding || owner.PendingTeleportVesselId != Guid.Empty || owner.PendingTeleportGuardUntilMs > logicNowMs ||
                !Database.Players.TryGetValue(owner.PlayerId, out var ownerProfile) ||
                (owner.AboardBoatIndex != ownerProfile.SupportBoatIndex&&!FreeBodySupportHeld(owner)))
            {
                RefuseDirectedGuestSpawn(session, "The host's current position is not available. Wait for the host and reconnect.");
                return;
            }
            if (legacy != null &&
                (!Database.Players.TryGetValue(session.PlayerId, out var guest) ||
                 !CanOfferOldCharacterImport(session, guest) || !LegacyCharacterImport.Validate(legacy, out _)))
            {
                RefuseDirectedGuestSpawn(session, "Your earlier co-op character cannot be imported now. No new character was created.");
                return;
            }
            int region = WorldPortCatalog.FindNearestPort(owner.Routing.RealPos, out var nearest, out _)
                ? nearest.Region : DirectedEmbeddedOfferRegion;
            Vector3? flightFallback=null;
            if(FreeBodySupportHeld(owner))
            {
                // A first guest cannot spawn on an airborne visual point.
                // Keep the owner's last valid support if eligible; otherwise
                // use a surveyed eligible pier, without changing owner.
                if(NativeRecoveryCatalog.TryFindGuestFallback(Ports,owner.Routing.RealPos,out var safe))flightFallback=safe.RealPos;
            }
            if (!CompletePlayerSpawnAndNotify(session, 0, region, Guid.Empty, logicNowMs, wallNowMs,
                automatic: true, legacyCharacter: legacy, directedEmbeddedOwner: owner.PlayerId,
                directedEmbeddedFlightFallback:flightFallback,
                directedEmbeddedFlightSupport:FreeBodySupportHeld(owner)?owner.AdminFreeBodyFlight.GuestSupport:(AdminFlightGuestSupport?)null)) return;
            BeginBootstrapForSession(session, logicNowMs);
        }

        // Private restore options use a disjoint range so a stale click cannot
        // become a regular starter grant after an open claim changes recipient.
        private const byte PrivateImportRegionOption = 0x90;

        private VanillaOwnerImport.FreshSpawnKind ClaimablePrivateSpawn(WorldClientSession session, PlayerRecord joiner)
        {
            if (session == null || joiner == null || joiner.HasCompletedInitialSpawn || session.PlayerId != joiner.PlayerId ||
                !MayClaimPrivateImport(joiner.PlayerId, session.IdentityPubKeyHex) ||
                (HostCrewRecord.Read(Database) is HostCrewRecord host && host.OwnerPlayerId != joiner.PlayerId))
                return VanillaOwnerImport.FreshSpawnKind.None;
            return VanillaOwnerImport.ReadFreshOrdinarySpawn(Database, joiner.PlayerId);
        }

        private SpawnOptionsMsg BuildSpawnOptionsMsgForSession(WorldClientSession session, PlayerRecord joiner)
        {
            if (IsDirectedEmbeddedGuest(session))
                return BuildDirectedEmbeddedGuestOffer(session);
            var options = new List<SpawnOptionDto>();
            bool isSingle = Config.IsSingleCrewMode;
            var host = HostCrewRecord.Read(Database);
            bool hostGuest = host != null && host.OwnerPlayerId != joiner.PlayerId && Config.EmbeddedGuestsStartInHostCrew;
            var privateImport = ClaimablePrivateSpawn(session, joiner);
            if (session != null) session.PrivateImportSpawnOffer = privateImport;
            bool privateRestore = privateImport != VanillaOwnerImport.FreshSpawnKind.None;
            bool restoresVessels = privateImport == VanillaOwnerImport.FreshSpawnKind.RestoreProfileAndVessels;
            byte nextOptId = 1;

            bool anySpawned = false;
            foreach (var p in Database.Players.Values)
            {
                if (p.PlayerId != joiner.PlayerId && p.HasCompletedInitialSpawn)
                {
                    anySpawned = true;
                    break;
                }
            }

            if (!privateRestore && (hostGuest || (isSingle && (anySpawned || !Database.IsNewWorld) && Database.Vessels.Count > 0)))
            {
                var vesselsSorted = new List<VesselRecord>(Database.Vessels.Values);
                vesselsSorted.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < vesselsSorted.Count && options.Count < SpawnOptionsMsg.MaxOptions - 3; i++)
                {
                    VesselRecord vr = vesselsSorted[i];
                    if (vr == null || vr.IsStored || (hostGuest && (host.CrewId == Guid.Empty || vr.OwnerCrewId != host.CrewId))) continue;
                    string hullName = DescribeBoatSceneIndex(vr.PrefabIndex);
                    options.Add(new SpawnOptionDto
                    {
                        OptionId = nextOptId++,
                        Kind = 1,
                        Region = hostGuest ? byte.MaxValue : (byte)0,
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Title = "Join Crew Vessel: " + hullName + " (#" + vr.BoatIndex + ")",
                        Subtitle = "Spawn directly aboard active crew vessel",
                        HullName = hullName,
                        StarterAmount = 0,
                        CurrencyRegion = 0,
                    });
                }
            }
            else if (!privateRestore && !isSingle)
            {
                var onlineBoatHostNames = new Dictionary<Guid, string>();
                var onlineVessels = new List<VesselRecord>();
                foreach (var s in _sessionsById.Values)
                {
                    if (s == null || s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty || s.PlayerId == joiner.PlayerId)
                        continue;
                    string hostName = !string.IsNullOrWhiteSpace(s.PlayerName) ? SanitizeForLog(s.PlayerName, 24) : "Sailor";
                    if (s.AboardBoatIndex > 0 &&
                        Database.TryGetVesselByBoatIndex(s.AboardBoatIndex, out VesselRecord aboardVr) &&
                        aboardVr != null &&
                        !aboardVr.IsStored)
                    {
                        if (!onlineBoatHostNames.ContainsKey(aboardVr.VesselId))
                        {
                            onlineBoatHostNames[aboardVr.VesselId] = hostName;
                            onlineVessels.Add(aboardVr);
                        }
                    }
                    if (Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr) &&
                        opr != null &&
                        opr.CrewId != Guid.Empty &&
                        Database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew) &&
                        oCrew != null)
                    {
                        for (int vi = 0; vi < oCrew.OwnedVesselIds.Count; vi++)
                        {
                            if (Database.Vessels.TryGetValue(oCrew.OwnedVesselIds[vi], out VesselRecord ownedVr) &&
                                ownedVr != null &&
                                !ownedVr.IsStored &&
                                !onlineBoatHostNames.ContainsKey(ownedVr.VesselId))
                            {
                                onlineBoatHostNames[ownedVr.VesselId] = hostName;
                                onlineVessels.Add(ownedVr);
                            }
                        }
                    }
                }
                onlineVessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                for (int i = 0; i < onlineVessels.Count && options.Count < SpawnOptionsMsg.MaxOptions - 3; i++)
                {
                    VesselRecord vr = onlineVessels[i];
                    string hostName = onlineBoatHostNames[vr.VesselId];
                    string hullName = DescribeBoatSceneIndex(vr.PrefabIndex);
                    options.Add(new SpawnOptionDto
                    {
                        OptionId = nextOptId++,
                        Kind = 1,
                        Region = byte.MaxValue,
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Title = "Join " + hostName + "'s " + hullName + " (#" + vr.BoatIndex + ")",
                        Subtitle = "Spawn aboard as guest (keep starter boat for later)",
                        HullName = hullName,
                        StarterAmount = 0,
                        CurrencyRegion = 0,
                    });
                }
            }

            bool globalTreasurySeeded = false;
            if (isSingle && Database.Crews.TryGetValue(joiner.CrewId, out CrewRecord gCrew))
                globalTreasurySeeded = gCrew.StarterGrantClaimed && (anySpawned || !Database.IsNewWorld);

            for (int r = 0; r < 3; r++)
            {
                WorldDatabase.GetRegionStarterSpec(
                    r,
                    out ushort primaryBoatIndex,
                    out _,
                    out _,
                    out _,
                    out _,
                    out int[] starterCur,
                    out _,
                    out string regionTitle,
                    out string portName,
                    out string hullName);

                string subtitle;
                if (restoresVessels)
                {
                    subtitle = portName + " pier - Restore imported character and ships";
                }
                else if (isSingle || hostGuest)
                {
                    subtitle = portName + " pier";
                }
                else
                {
                    bool primaryTaken = (host != null && host.OwnerPlayerId != joiner.PlayerId) ||
                                        (Database.TryGetVesselByBoatIndex(primaryBoatIndex, out VesselRecord existingPrim) &&
                                         existingPrim.OwnerCrewId != Guid.Empty &&
                                         (!Database.IsNewWorld || anySpawned));
                    bool pierBerthFree = !primaryTaken || VesselSpawnService.TryFindFreePierBerthForAdmin(Database,
                        VesselSpawnService.GetStarterPortIndexForRegion(r), out _, out _, out _, default,
                        VesselCatalog.GetHullAnchorageClearance(primaryBoatIndex), Ports, VesselCatalog);
                    subtitle = !primaryTaken
                        ? portName + " - Starter " + hullName + " moored at pier"
                        : pierBerthFree
                            ? portName + " - Cloned " + hullName + " moored at pier"
                            : portName + " - Cloned " + hullName + " anchored in harbour";
                }

                if (privateRestore && !restoresVessels) subtitle += " (imported character)";
                int amount = privateRestore || globalTreasurySeeded ? 0 : starterCur[r];
                bool hideStarterBoatInfo = restoresVessels || hostGuest || (isSingle && (anySpawned || !Database.IsNewWorld));
                options.Add(new SpawnOptionDto
                {
                    OptionId = privateRestore ? (byte)(PrivateImportRegionOption + r) : nextOptId++,
                    Kind = 0,
                    Region = (byte)r,
                    VesselId = Guid.Empty,
                    BoatIndex = hideStarterBoatInfo ? (ushort)0 : primaryBoatIndex,
                    Title = privateRestore ? regionTitle + " - Restore save" : regionTitle,
                    Subtitle = subtitle,
                    HullName = hideStarterBoatInfo ? "" : hullName,
                    StarterAmount = amount,
                    CurrencyRegion = (byte)r,
                });
            }

            bool allowOld = !privateRestore && CanOfferOldCharacterImport(session, joiner);
            return new SpawnOptionsMsg
            {
                CrewMode = (byte)(isSingle ? 1 : 0),
                DefaultRegion = (byte)Math.Max(0, Math.Min(2, Database.StartRegion)),
                Options = options.ToArray(),
                AllowOldCharacters = allowOld,
                ExtraKnownPrefabs = allowOld ? CollectExtraKnownBeltPrefabs(session) : Array.Empty<int>(),
            };
        }

        private void HandleSpawnSelect(WorldClientSession session, SpawnSelectMsg msg, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.WaitingSpawnChoice ||
                DeferScopedInitialSpawn(session, msg, logicNowMs))
                return;
            ApplySpawnSelection(session, msg, logicNowMs, wallNowMs);
        }

        private void ApplySpawnSelection(WorldClientSession session, SpawnSelectMsg msg, long logicNowMs, long wallNowMs)
        {
            if (!ContinueEmbeddedReadyJoin(session)) return;
            if (IsDirectedEmbeddedGuest(session))
            {
                if (!EmbeddedLegacyBeltWire.Matches(msg) ||
                    msg.Region != DirectedEmbeddedOfferRegion || msg.VesselId != Guid.Empty)
                {
                    RefuseDirectedGuestSpawn(session, msg.LegacyCharacter != null
                        ? "Your earlier character was not imported. Update Co-op to a version supporting lossless Embedded belt import, then reconnect."
                        : "The hosted guest must use the server-directed host spawn.");
                    return;
                }
                CompleteDirectedEmbeddedGuestSpawn(session, msg.LegacyCharacter, logicNowMs, wallNowMs);
                return;
            }
            if (msg.Kind == SpawnOptionDto.KindEmbeddedHost)
            {
                RefuseDirectedGuestSpawn(session, "No server-directed Embedded host spawn was offered.");
                return;
            }
            // The lossless marker is reserved to the directed offer, never a regular region/vessel option.
            if (msg.OptionId == EmbeddedLegacyBeltWire.ImportOptionId)
            {
                RefuseDirectedGuestSpawn(session, "No lossless Embedded legacy spawn was offered.");
                return;
            }
            if (Database.Players.TryGetValue(session.PlayerId, out var selecting) && !selecting.HasCompletedInitialSpawn)
            {
                var currentImport = ClaimablePrivateSpawn(session, selecting);
                bool privateOption = msg.OptionId >= PrivateImportRegionOption && msg.OptionId < PrivateImportRegionOption + 3;
                // Repeated after a queued initial-spawn cut. Another entitled
                // player may have received the open import while this one waited.
                if (currentImport != session.PrivateImportSpawnOffer ||
                    (currentImport == VanillaOwnerImport.FreshSpawnKind.None ? privateOption :
                        !privateOption || msg.Kind != 0 || msg.Region > 2 || msg.VesselId != Guid.Empty ||
                        msg.LegacyCharacter != null || msg.OptionId != PrivateImportRegionOption + msg.Region))
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                        BuildSpawnOptionsMsgForSession(session, selecting));
                    return;
                }
            }
            int kind = msg.Kind == 1 ? 1 : 0;
            int region;
            if (kind == 1)
            {
                if (msg.VesselId == Guid.Empty)
                {
                    kind = 0;
                    region = msg.Region <= 2 ? (int)msg.Region : Math.Max(0, Math.Min(2, Database.StartRegion));
                }
                else if (!Database.Vessels.TryGetValue(msg.VesselId, out VesselRecord targetVr) ||
                         targetVr == null ||
                         targetVr.IsStored)
                {
                    if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord retryPr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsgForSession(session, retryPr));
                    }
                    return;
                }
                else if (WorldPortCatalog.FindNearestPort(targetVr.RealPos, out PortCatalogEntry nearPort, out _))
                {
                    region = Math.Max(0, Math.Min(2, nearPort.Region));
                }
                else if (targetVr.IsStarterVessel)
                {
                    region = Math.Max(0, Math.Min(2, (int)targetVr.StarterRegion));
                }
                else
                {
                    region = Math.Max(0, Math.Min(2, Database.StartRegion));
                }
            }
            else
            {
                region = Math.Max(0, Math.Min(2, (int)msg.Region));
            }
            LegacyCharacterImportDto legacyCharacter = msg.LegacyCharacter;
            if (legacyCharacter != null)
            {
                if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord checkPr) ||
                    !CanOfferOldCharacterImport(session, checkPr) ||
                    !LegacyCharacterImport.Validate(legacyCharacter, out _))
                {
                    if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord retryPr) &&
                        !retryPr.HasCompletedInitialSpawn)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsgForSession(session, retryPr));
                    }
                    return;
                }
            }
            if (!CompletePlayerSpawnAndNotify(
                session,
                kind,
                region,
                msg.VesselId,
                logicNowMs,
                wallNowMs,
                preserveExistingWorldSpawn: legacyCharacter == null && ShouldPreserveImportedSpawn(session.PlayerId, kind, region),
                legacyCharacter: legacyCharacter)) return;
            BeginBootstrapForSession(session, logicNowMs);
        }

        private bool ShouldPreserveImportedSpawn(Guid joiningPlayerId, int kind, int region)
        {
            if (Database.IsNewWorld || Database.ImportedCurrencyClaimed || Database.Vessels.Count == 0)
                return false;
            if (HostCrewRecord.Read(Database) is HostCrewRecord host && host.OwnerPlayerId != joiningPlayerId)
                return false;
            if (!Config.IsSingleCrewMode && kind == 1)
                return false;
            if (kind != 1 && region != Database.StartRegion)
                return false;
            bool anyOtherSpawned = false;
            foreach (var op in Database.Players.Values)
            {
                if (op.PlayerId != joiningPlayerId && op.HasCompletedInitialSpawn)
                {
                    anyOtherSpawned = true;
                    break;
                }
            }
            return !anyOtherSpawned || Economy.HasOrphanedImportedAssets();
        }

        private bool CompletePlayerSpawnAndNotify(
            WorldClientSession session,
            int kind,
            int region,
            Guid requestedVesselId,
            long logicNowMs,
            long wallNowMs,
            bool preserveExistingWorldSpawn = false,
            bool automatic = false,
            LegacyCharacterImportDto legacyCharacter = null,
            Guid directedEmbeddedOwner = default,
            Vector3? directedEmbeddedFlightFallback = null, AdminFlightGuestSupport? directedEmbeddedFlightSupport = null)
        {
            if (!ContinueEmbeddedReadyJoin(session)) return false;
            // The preview uses the admitted client inventory; server-side import
            // still validates every item before committing the one-shot ledger.
            if (legacyCharacter != null)
            {
                bool kemy = KemyNavigationWire.AllowsImport(session.EffectiveModApis);
                string denied = null;
                if (!kemy && Array.Exists(legacyCharacter.BeltItems ?? Array.Empty<LegacyBeltItemDto>(),
                    row => row != null && KemyNavigationWire.IsPrefab(row.PrefabIndex)))
                    denied = "The Kemy navigation tools on the old belt need a matching world catalog. No character was imported.";
                if (denied != null)
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, denied);
                    OnPeerDisconnected(session.SessionId, "legacy-belt-catalog-mismatch");
                    return false;
                }
            }
            if (!Economy.CompleteInitialPlayerSpawn(
                session.PlayerId,
                kind,
                region,
                requestedVesselId,
                wallNowMs,
                out bool createdNewVessel,
                out VesselRecord affectedVessel,
                preserveExistingWorldSpawn: preserveExistingWorldSpawn,
                claimPrivateImport: legacyCharacter == null && MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex),
                legacyCharacter: legacyCharacter,
                itemCatalog: ItemCatalog,
                isExtraKnownPrefab: prefab => KemyNavigationWire.IsPrefab(prefab)
                    ? KemyNavigationWire.AllowsImport(session.EffectiveModApis)
                    : Database.AllowsPrefab(prefab),
                directedEmbeddedOwner: directedEmbeddedOwner,directedEmbeddedFlightFallback:directedEmbeddedFlightFallback,
                directedEmbeddedFlightSupport:directedEmbeddedFlightSupport,
                autoJoinHostCrew: Config.EmbeddedGuestsStartInHostCrew))
            {
                if (!automatic && session.Stage == PeerJoinStage.WaitingSpawnChoice &&
                    Database.Players.TryGetValue(session.PlayerId, out PlayerRecord retry))
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildSpawnOptionsMsgForSession(session, retry));
                }
                else
                {
                    DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, directedEmbeddedOwner == Guid.Empty
                        ? "Starter spawn unavailable." : "The host support or your character could not be committed. No new character was created. Reconnect when the host is ready.");
                    OnPeerDisconnected(session.SessionId, "spawn-denied");
                }
                return false;
            }

            if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
            {
                session.ClearRelocationState();
                session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
                session.Routing.RealPos = ResolveInitialSessionWorldPos(pr, session.SupportsInteractiveSpawn);
            }

            if (createdNewVessel && affectedVessel != null)
            {
                BroadcastStarterVesselSpawn(affectedVessel, session.SessionId);
                StepClustering(logicNowMs, forceRun: true);
                BroadcastCrewRosterToAllPlaying();
            }
            return true;
        }

        private Vector3 ResolveInitialSessionWorldPos(PlayerRecord pr, bool supportsInteractiveSpawn = false)
        {
            if (pr != null && pr.SupportKind == SupportAnchorKind.Vessel &&
                TryFindPlayerSupportVessel(pr, out VesselRecord supportVessel) &&
                TryResolveAboardPlayerWorldPose(null, pr, supportVessel, out Vector3 aboardWorldPos, out _, out _))
            {
                return aboardWorldPos;
            }
            if (pr != null && pr.SupportKind != SupportAnchorKind.Vessel && pr.SupportPos != Vector3.zero && IsReasonablePos(pr.SupportPos))
                return pr.SupportPos;
            if (Database.DefaultSpawnPos != Vector3.zero && IsReasonablePos(Database.DefaultSpawnPos))
                return Database.DefaultSpawnPos;
            if ((Database.IsNewWorld || Config.UseRealStarterWorld || supportsInteractiveSpawn) &&
                (pr == null || !pr.HasCompletedInitialSpawn))
            {
                WorldDatabase.GetRegionStarterSpec(
                    Database.StartRegion,
                    out _,
                    out _,
                    out _,
                    out Vector3 dockPos,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);
                return dockPos;
            }
            return Vector3.zero;
        }

        private VesselRecord ClaimPurchasedBoatIfTracked(Guid playerId, ushort boatIndex, long nowWallMs)
        {
            if (boatIndex == 0 || boatIndex >= WorldDatabase.FirstClonedBoatIndex)
                return null;
            if (!Database.Players.TryGetValue(playerId, out PlayerRecord pr))
                return null;
            Vector3 worldPos = Database.DefaultSpawnPos;
            if (Database.TryGetVesselByBoatIndex(boatIndex, out VesselRecord existing) && existing != null && IsReasonablePos(existing.RealPos))
                worldPos = existing.RealPos;
            else if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessId) &&
                     _sessionsById.TryGetValue(sessId, out WorldClientSession sess) &&
                     sess.Routing.RealPos != Vector3.zero &&
                     IsReasonablePos(sess.Routing.RealPos))
                worldPos = sess.Routing.RealPos;
            else if (pr.SupportKind == SupportAnchorKind.Vessel &&
                     Database.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord supV) &&
                     supV != null && !supV.IsStored &&
                     IsReasonablePos(supV.RealPos))
                worldPos = supV.RealPos;
            else if (pr.SupportKind == SupportAnchorKind.Shore &&
                     pr.SupportPos != Vector3.zero &&
                     IsReasonablePos(pr.SupportPos))
                worldPos = pr.SupportPos;
            return Economy.ClaimOrRegisterPurchasedSceneVessel(boatIndex, playerId, worldPos, nowWallMs);
        }

        private void HandleClientBootstrapReady(WorldClientSession session, ClientBootstrapReadyMsg ready, long nowMs)
        {
            if (session.Stage != PeerJoinStage.LoadingBootstrap || session.DeferredScopedSceneReady.HasValue)
                return;

            if (!ready.SceneLoadOk)
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.WorldMismatch, ready.Error);
                OnPeerDisconnected(session.SessionId, "bootstrap-failed");
                return;
            }

            if (!ContinueEmbeddedReadyJoin(session) || !VerifyScopedBootstrapReady(session, ready) ||
                DeferScopedSceneReady(session, ready, nowMs)) return;
            PublishReadyCatchUp(session, nowMs);
        }

        private void PublishReadyCatchUp(WorldClientSession session, long nowMs)
        {
            if (!ContinueEmbeddedReadyJoin(session)) return;
            // Assign bubble before emitting SpawnGrant so client knows authoritative leader/bubble
            session.LoadingStartedMs = nowMs;
            session.Stage = PeerJoinStage.WaitingCatchUpAck;
            StepClustering(nowMs, forceRun: true);

            while (session.CatchUpQueue.Count > 0)
            {
                var queued = session.CatchUpQueue.Dequeue();
                _transport.SendToPeer(session.SessionId, queued.Key, DeliveryMethod.ReliableOrdered, queued.Value);
            }

            // These streams only fan out to Playing peers. Snapshot at ACK so changes during
            // catch-up cannot strand an attachment, an animal or a recycled encounter slot.
            const ModFeatures atAdmission = ModFeatures.HooksHangMore | ModFeatures.SeaLife | ModFeatures.RandomEncounters;
            ModCompat?.SendBaselineSidecars(_transport, session.SessionId, session.ModFeatures & ~atAdmission, session.Routing.BubbleId, session.PlayerId);
            if (_cargoTradeCatalog?.Credit != null) SendCargoReply(session, CargoCreditView());
            SendCargoAgeBaseline(session);
            if (ModApi != null)
            {
                double joinElapsedHours = 0.0;
                double joinElapsedRealSec = 0.0;
                if (_pendingJoinWakeElapsedByNetId.TryGetValue(session.NetId, out double[] pendingElapsed))
                {
                    joinElapsedHours = pendingElapsed[0];
                    joinElapsedRealSec = pendingElapsed[1];
                    _pendingJoinWakeElapsedByNetId.Remove(session.NetId);
                }
                Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble joinBubble);
                List<ModStateDeltaEntry> peerDir = BuildSystemPeerDirectoryEntries(session.NetId);
                List<ModStateBaselineMsg> modBaselines = ModApi.BuildWorldJoinBaselines(session.PlayerId, session.ModApis, joinBubble, peerDir, joinElapsedHours, joinElapsedRealSec);
                SendModBaselines(session, modBaselines, PeerExt.InteractiveChannel);
                session.InitialModBaselinesSent = true;
            }

            uint seq0 = session.NextBarrierSeq++;
            uint seq1 = session.NextBarrierSeq++;
            uint seq2 = session.NextBarrierSeq++;
            session.CatchUpBarrierMaxSeq = seq2;
            if (!PublishScopedJoinFence(session, seq0, seq1, seq2)) return;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.InteractiveChannel, Seq = seq0 });
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.MarketChannel, Seq = seq1 });
            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.BulkStateChannel, Seq = seq2 });

            PlayerRecord pr = Database.Players[session.PlayerId];
            uint leaderNetId = session.NetId;
            if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble b))
                leaderNetId = b.LeaderNetId;

            Vector3 spawnPos = pr.SupportPos;
            Quaternion spawnRot = NormalizePlayerSupportRot(pr.SupportRot);
            ushort boatIdx = 0;
            uint gen = 1;
            if (pr.SupportKind == SupportAnchorKind.Vessel &&
                TryFindPlayerSupportVessel(pr, out VesselRecord vessel))
            {
                boatIdx = vessel.BoatIndex;
                gen = vessel.Generation;
                if (TryResolveAboardPlayerWorldPose(null, pr, vessel, out Vector3 worldPos, out Quaternion worldRot, out _))
                {
                    spawnPos = worldPos;
                    spawnRot = worldRot;
                }
                else
                {
                    spawnPos = vessel.RealPos;
                    spawnRot = NormalizePlayerSupportRot(vessel.Rot);
                }
            }

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SpawnGrantMsg
            {
                PoseEpoch = session.PlayerPoseEpoch,
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                LeaderNetId = leaderNetId,
                SupportKind = (byte)pr.SupportKind,
                VesselId = pr.SupportVesselId,
                BoatIndex = boatIdx,
                Generation = gen,
                PosePos = spawnPos,
                PoseRot = spawnRot,
                CatchUpBarrierSeq = new[] { seq0, seq1, seq2 },
            });
        }

        private void PumpTemplateTransfers(long nowMs)
        {
            byte[] template = Checkpoints.TemplateBytes;
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
            int totalChunks = Math.Max(1, (template.Length + chunkSize - 1) / chunkSize);
            int maxPerTick = Math.Max(1, Config.TemplateChunksPerTickPerClient);

            foreach (var sess in _sessionsById.Values)
            {
                if (!sess.TemplateTransferActive) continue;
                int sent = 0;
                while (sess.TemplateNextChunkIndex < totalChunks && sent < maxPerTick)
                {
                    int idx = sess.TemplateNextChunkIndex++;
                    int offset = idx * chunkSize;
                    int len = Math.Min(chunkSize, template.Length - offset);
                    byte[] slice = new byte[len];
                    if (len > 0) Buffer.BlockCopy(template, offset, slice, 0, len);

                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateChunkMsg
                    {
                        ChunkIndex = idx,
                        Data = slice,
                    });
                    sent++;
                    sess.TemplateStartedMs = nowMs;
                    TemplateChunksSentCount++;
                }

                if (sess.TemplateNextChunkIndex >= totalChunks)
                {
                    sess.TemplateTransferActive = false;
                    sess.TemplateStartedMs = nowMs;
                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                    {
                        Ok = true,
                        TemplateSha256 = Checkpoints.TemplateSha256,
                        Error = "",
                    });
                }
            }
        }

        private readonly struct TimedOutJoin
        {
            internal readonly uint SessionId;
            internal readonly PeerJoinStage Stage;
            internal readonly string Reason;
            internal readonly string ClientMessage;
            internal readonly long ElapsedMs;
            internal readonly long BudgetMs;

            internal TimedOutJoin(uint sessionId, PeerJoinStage stage, string reason, string clientMessage,
                long elapsedMs, long budgetMs)
            {
                SessionId = sessionId;
                Stage = stage;
                Reason = reason;
                ClientMessage = clientMessage;
                ElapsedMs = elapsedMs;
                BudgetMs = budgetMs;
            }
        }

        private void CheckLoadingDeadlines(long nowMs)
        {
            long maxLoadMs = Math.Max(5, Config.CatchUpMaxLoadSeconds) * 1000L;
            long maxSceneMs = Math.Max(maxLoadMs, ScopedJoinTiming.SceneApplyMs);
            const long maxHandshakeMs = 30000L;
            var timedOut = new List<TimedOutJoin>();
            foreach (var s in _sessionsById.Values)
            {
                if ((s.Stage == PeerJoinStage.Connected || s.Stage == PeerJoinStage.Handshaked) &&
                    s.ConnectedAtMs > 0 &&
                    nowMs - s.ConnectedAtMs > maxHandshakeMs)
                {
                    timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "handshake-timeout",
                        "Join handshake deadline exceeded.", nowMs - s.ConnectedAtMs, maxHandshakeMs));
                }
                else if (s.Stage == PeerJoinStage.WaitingSpawnChoice)
                {
                    long startedMs = s.SpawnChoiceStartedMs > 0 ? s.SpawnChoiceStartedMs : s.ConnectedAtMs;
                    if (startedMs > 0 && nowMs - startedMs > ScopedPreBootstrapWaitMs)
                    {
                        bool queuedAfterChoice = s.DeferredInitialSpawn.HasValue;
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage,
                            queuedAfterChoice ? "bootstrap-queue-timeout" : "spawn-choice-timeout",
                            queuedAfterChoice ? "Join load deadline exceeded." : "Spawn selection timed out.",
                            nowMs - startedMs, ScopedPreBootstrapWaitMs));
                    }
                }
                else if (s.Stage == PeerJoinStage.WaitingScopedBootstrap)
                {
                    long startedMs = s.DeferredReturningBootstrapAtMs > 0 ? s.DeferredReturningBootstrapAtMs : s.ConnectedAtMs;
                    if (startedMs > 0 && nowMs - startedMs > ScopedPreBootstrapWaitMs)
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "bootstrap-queue-timeout",
                            "Join load deadline exceeded.", nowMs - startedMs, ScopedPreBootstrapWaitMs));
                }
                else if (s.Stage == PeerJoinStage.CheckingMods)
                {
                    long enteredMs = s.ModCheckEnteredMs > 0 ? s.ModCheckEnteredMs : s.ConnectedAtMs;
                    long lastProgressMs = s.ModCheckLastProgressMs > 0 ? s.ModCheckLastProgressMs : enteredMs;
                    // A download that still moves may take as long as it needs; its size is limited per session.
                    if (enteredMs > 0 && nowMs - enteredMs > 900000L && nowMs - lastProgressMs > 30000L)
                    {
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "mod-check-timeout",
                            "Mod synchronization timed out.", nowMs - enteredMs, 900000L));
                    }
                    else if (lastProgressMs > 0 && nowMs - lastProgressMs > 180000L)
                    {
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "mod-check-timeout",
                            "Mod synchronization timed out.", nowMs - lastProgressMs, 180000L));
                    }
                }
                else if (s.Stage == PeerJoinStage.StreamingTemplate)
                {
                    long startedMs = s.TemplateStartedMs > 0 ? s.TemplateStartedMs : s.ConnectedAtMs;
                    if (startedMs > 0 && nowMs - startedMs > maxLoadMs)
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "loading-timeout",
                            "Join load deadline exceeded.", nowMs - startedMs, maxLoadMs));
                }
                else if (s.Stage == PeerJoinStage.LoadingBootstrap &&
                         s.DeferredScopedSceneReady is ScopedSceneReady ready)
                {
                    long elapsed = nowMs - ready.EnqueuedAtMs;
                    if (elapsed >= ScopedJoinTiming.ReadyQueueWaitMs)
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "loading-timeout",
                            "Join load deadline exceeded.", elapsed, ScopedJoinTiming.ReadyQueueWaitMs));
                }
                else if ((s.Stage == PeerJoinStage.LoadingBootstrap || s.Stage == PeerJoinStage.WaitingCatchUpAck) &&
                         s.LoadingStartedMs > 0)
                {
                    long budget = s.Stage == PeerJoinStage.WaitingCatchUpAck ? maxSceneMs : maxLoadMs;
                    long elapsed = nowMs - s.LoadingStartedMs;
                    if (elapsed > budget)
                        timedOut.Add(new TimedOutJoin(s.SessionId, s.Stage, "loading-timeout",
                            "Join load deadline exceeded.", elapsed, budget));
                }
            }
            int totalTemplateChunks = 0;
            if (timedOut.Count > 0 && Checkpoints?.TemplateBytes != null)
            {
                int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
                totalTemplateChunks = Math.Max(1, (Checkpoints.TemplateBytes.Length + chunkSize - 1) / chunkSize);
            }
            for (int i = 0; i < timedOut.Count; i++)
            {
                var t = timedOut[i];
                if (_sessionsById.TryGetValue(t.SessionId, out var peer) && peer != null)
                {
                    Guid effectivePid = peer.EffectivePlayerId;
                    bool initialSpawnDone = effectivePid != Guid.Empty &&
                        Database.Players.TryGetValue(effectivePid, out var pr) && pr != null &&
                        pr.HasCompletedInitialSpawn;
                    EmitLog("[JoinTimeout] player=\"" + SanitizeForLog(peer.EffectivePlayerName) + "\" NetId=" + peer.NetId +
                        " stage=" + t.Stage + " reason=" + t.Reason +
                        " elapsed=" + t.ElapsedMs + "ms budget=" + t.BudgetMs + "ms" +
                        " initialSpawn=" + initialSpawnDone + " deferredSpawn=" + peer.DeferredInitialSpawn.HasValue +
                        " deferredReady=" + peer.DeferredScopedSceneReady.HasValue +
                        " template=" + peer.TemplateNextChunkIndex + "/" + totalTemplateChunks +
                        " queueBytes=" + peer.ScopedQueueBytes +
                        " rtt=" + peer.PingMs + "ms");
                }
                DisconnectJoinPeer(t.SessionId, RejectReason.SessionLocked, t.ClientMessage, deadline: true);
                OnPeerDisconnected(t.SessionId, t.Reason);
            }
        }

    }
}
