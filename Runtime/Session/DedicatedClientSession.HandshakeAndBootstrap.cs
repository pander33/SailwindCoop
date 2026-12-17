using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        public void NotifyWorldSceneLoaded()
        {
            if (State != DedicatedClientState.WaitingCatchUp && State != DedicatedClientState.LoadingBootstrap)
                return;

            _worldSceneLoaded = true;
            TryCompleteCatchUp();
        }

        private void TryCompleteCatchUp()
        {
            if (State != DedicatedClientState.WaitingCatchUp)
                return;
            if (!_worldSceneLoaded || PendingSpawnGrant == null)
                return;

            uint[] requiredBarriers = PendingSpawnGrant.CatchUpBarrierSeq;
            if (requiredBarriers != null)
            {
                for (int i = 0; i < requiredBarriers.Length; i++)
                {
                    if (!_receivedBarrierSeqs.Contains(requiredBarriers[i]))
                        return;
                }
            }

            uint subId = _subscriptionId != 0u ? _subscriptionId : 1u;
            Send(new CatchUpAckMsg
            {
                SubscriptionId = subId,
                LastSeq = _maxBarrierSeq,
            }, DeliveryMethod.ReliableOrdered);

            bool wasInPlace = InPlaceReconnectMode;
            InPlaceReconnectMode = false;
            InPlaceExpectedWorldId = "";
            InPlaceExpectedPlayerId = Guid.Empty;
            _inPlaceExpectedWorldEpoch = 0UL;
            _inPlaceExpectedTemplateSha = "";
            _inPlaceDisconnectedAt = 0.0;
            State = DedicatedClientState.Playing;
            if (wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.ReconcileAllMooringsAndAnchorsInPlace(Bootstrap.LastBootstrap.Vessels);
            else if (!wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.HideConflictingUnownedStarterVanillaVessels(Bootstrap.LastBootstrap.Vessels);
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop != null && coop.Items != null)
            {
                coop.Items.QueueColdBootstrapMemberships(Bootstrap.LastBootstrap, Bootstrap.TakeDeferredSceneItems());
                coop.Items.FlushDeferredDedicatedBeltConsumes();
            }
            Guid bootstrapCrewId = LatestCrewRoster != null
                ? LatestCrewRoster.CrewId
                : (Bootstrap.LastBootstrap != null && Bootstrap.LastBootstrap.Player != null ? Bootstrap.LastBootstrap.Player.CrewId : Guid.Empty);
            HouseOwnershipSync.ApplyFromBootstrap(Bootstrap.LastBootstrap, bootstrapCrewId);
            Bubbles.ApplyBootstrapSailState();
            Bubbles.ProcessPendingColdWakeups();
            if (wasInPlace)
                OnInPlaceReconnectCompleted?.Invoke(this);

            SailwindCoop.ModApi.ModApiRuntime.SeedDedicatedBootstrapVessels(Bootstrap.LastBootstrap);
            PendingModBaseline[] pendingAfter = null;
            if (_pendingModBaselines.Count > 0)
            {
                pendingAfter = _pendingModBaselines.ToArray();
                _pendingModBaselines.Clear();
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if (b.Type == MsgType.ModStateBaseline &&
                        b.Message is ModStateBaselineMsg bMsg &&
                        bMsg.Reason == ModBaselineReason.WorldJoin)
                    {
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if ((b.Type == MsgType.ModStateBaseline &&
                         !(b.Message is ModStateBaselineMsg bMsg && bMsg.Reason == ModBaselineReason.WorldJoin)) ||
                        b.Type == MsgType.ModStateDelta)
                    {
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }

            Plugin.Logger?.LogInfo("[Dedicated] Scene ready; CatchUpAck sent (Sub=" + subId + ", NetId=" + AssignedNetId + ")");
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedCatchUpComplete(WorldId, AssignedNetId, PlayerId, Bootstrap.LastBootstrap);
            Modules.NotifyWorldLoaded();

            if (pendingAfter != null)
            {
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    PendingModBaseline b = pendingAfter[i];
                    if (b.Message is ItemOwnershipMsg ownership)
                    {
                        ItemOwnership.Apply(ownership);
                        if (ownership.ItemId > 0u)
                            ItemLedger.TryUpdateOwnership(ownership.ItemId, ownership.Owner, ownership.Mode);
                    }
                    else if (b.Type != MsgType.ModStateBaseline && b.Type != MsgType.ModStateDelta)
                    {
                        if (b.Message is SpawnObjectMsg spPending && spPending.Kind == (byte)NetObjKind.Item && spPending.InstanceId > 0)
                            ItemLedger.TryAcceptSnapshot((uint)spPending.InstanceId, spPending.Revision, spPending.BoatIndex, (uint)Math.Max(0, spPending.CrateId), spPending.IsBaselineItem, explicitRestore: spPending.IsSnapshot && spPending.IsBaselineItem);
                        else if (b.Message is DespawnObjectMsg dsoPending && dsoPending.Kind == (byte)NetObjKind.Item && dsoPending.InstanceId > 0)
                            ItemLedger.MarkTombstone((uint)dsoPending.InstanceId);
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }
            // In-place rejoins also need native Start/OnLoad before belt insertion.
            coop?.Items?.QueueColdBootstrapBeltRepair(this);
        }

        private static void ApplyBootstrapPlayerInPlace(PlayerRecord player)
        {
            if (player == null) return;
            try
            {
                PlayerNeeds.food = SanitizeNeed(player.Food, PlayerNeeds.food, 0f, 100f);
                PlayerNeeds.foodDebt = SanitizeNeed(player.FoodDebt, PlayerNeeds.foodDebt, 0.01f, 100f);
                PlayerNeeds.water = SanitizeNeed(player.Water, PlayerNeeds.water, 0f, 100f);
                PlayerNeeds.sleep = SanitizeNeed(player.Sleep, PlayerNeeds.sleep, 0f, 100f);
                PlayerNeeds.sleepDebt = SanitizeNeed(player.SleepDebt, PlayerNeeds.sleepDebt, 0.01f, 100f);
                PlayerNeeds.vitamins = player.HasCompletedInitialSpawn
                    ? Mathf.Max(0.01f, SanitizeNeed(player.Vitamins, 100f, 0.01f, 100f))
                    : SanitizeNeed(player.Vitamins > 0f ? player.Vitamins : 100f, 100f, 0.01f, 100f);
                PlayerNeeds.protein = player.HasCompletedInitialSpawn
                    ? Mathf.Max(0.01f, SanitizeNeed(player.Protein, 100f, 0.01f, 100f))
                    : SanitizeNeed(player.Protein > 0f ? player.Protein : 100f, 100f, 0.01f, 100f);
                PlayerNeeds.alcohol = SanitizeNeed(player.Alcohol, PlayerNeeds.alcohol, 0f, 100f);

                if (PlayerTobacco.instance != null)
                {
                    PlayerTobacco.instance.white = SanitizeNeed(player.Tobacco, PlayerTobacco.instance.white, 0f, 100f);
                    PlayerTobacco.instance.green = SanitizeNeed(player.TobaccoGreen, PlayerTobacco.instance.green, 0f, 100f);
                    PlayerTobacco.instance.black = SanitizeNeed(player.TobaccoBlack, PlayerTobacco.instance.black, 0f, 100f);
                    PlayerTobacco.instance.brown = SanitizeNeed(player.TobaccoBrown, PlayerTobacco.instance.brown, 0f, 100f);
                }

                if (player.Currencies != null && player.Currencies.Length > 0)
                {
                    if (PlayerGold.currency == null || PlayerGold.currency.Length < 4)
                        PlayerGold.currency = new int[4];
                    Array.Copy(player.Currencies, PlayerGold.currency, Math.Min(PlayerGold.currency.Length, player.Currencies.Length));
                    GameState.currentCurrency = Mathf.Clamp(player.CurrentCurrency, 0, PlayerGold.currency.Length - 1);
                }

                if (player.Reputation != null && player.Reputation.Length > 0)
                {
                    int[] existingRep = null;
                    try { existingRep = PlayerReputation.GetSaveData(); } catch { }
                    int repLen = existingRep != null && existingRep.Length > 0 ? existingRep.Length : 4;
                    int[] rep = new int[repLen];
                    Array.Copy(player.Reputation, rep, Math.Min(repLen, player.Reputation.Length));
                    try { PlayerReputation.LoadReputation(rep); } catch { }
                }

                if (global::Port.ports != null)
                {
                    GameState.lastVisitedPort = (player.LastVisitedPort >= 0 && player.LastVisitedPort < global::Port.ports.Length)
                        ? global::Port.ports[player.LastVisitedPort]
                        : null;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Dedicated] ApplyBootstrapPlayerInPlace failed: " + e.Message);
            }
        }

        private static float SanitizeNeed(float value, float fallback, float min, float max)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return Mathf.Clamp(float.IsNaN(fallback) || float.IsInfinity(fallback) ? min : fallback, min, max);
            return Mathf.Clamp(value, min, max);
        }

        private void HandleMessage(MsgType type, INetMessage msg, NetPeer peer)
        {
            if (Modules.TryDispatchPacket(type, msg, peer))
                return;

            switch (msg)
            {
                case HelloExtAckMsg ack:
                    if (State == DedicatedClientState.Handshaking || State == DedicatedClientState.CheckingMods)
                        HandleHelloExtAck(ack);
                    break;

                case ModManifestMsg modManifest:
                    if (State != DedicatedClientState.Handshaking)
                        break;
                    State = DedicatedClientState.CheckingMods;
                    if (OnModManifestReceived != null)
                        OnModManifestReceived(modManifest);
                    else
                        Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed }, DeliveryMethod.ReliableOrdered);
                    break;

#if !THUNDERSTORE
                case ModFileChunkMsg modChunk:
                    if (State == DedicatedClientState.CheckingMods)
                        OnModFileChunkReceived?.Invoke(modChunk);
                    break;

                case ModFileEndMsg modEnd:
                    if (State == DedicatedClientState.CheckingMods)
                        OnModFileEndReceived?.Invoke(modEnd);
                    break;
#endif

                case TemplateChunkMsg tChunk:
                    if (State != DedicatedClientState.FetchingTemplate)
                        break;
                    Bootstrap.OnTemplateChunk(tChunk);
                    StopOnTransferError();
                    break;

                case TemplateEndMsg tEnd:
                    if (State != DedicatedClientState.FetchingTemplate)
                        break;
                    Bootstrap.OnTemplateEnd(tEnd);
                    if (!string.IsNullOrEmpty(Bootstrap.LastError) || !Bootstrap.TemplateReady)
                    {
                        LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to verify world template." : Bootstrap.LastError;
                        Stop("template-failed", failed: true);
                        OnDisconnected?.Invoke(LastError);
                    }
                    else
                    {
                        State = DedicatedClientState.LoadingBootstrap;
                        Send(new TemplateRequestMsg
                        {
                            TemplateSha256 = string.IsNullOrEmpty(_lastKnownTemplateSha) ? (tEnd.TemplateSha256 ?? "") : _lastKnownTemplateSha,
                            ResumeChunkIndex = -1,
                        }, DeliveryMethod.ReliableOrdered);
                    }
                    break;

                case SpawnOptionsMsg spawnOpts:
                    if (InPlaceReconnectMode)
                    {
                        Stop("fast-reconnect-spawn-choice", failed: false);
                        OnFastReconnectFallbackRequired?.Invoke("Character requires spawn selection; reloading to rejoin.");
                        break;
                    }
                    PendingSpawnOptions = spawnOpts;
                    State = DedicatedClientState.WaitingSpawnSelection;
                    break;

                case ItemOwnershipMsg ownership when State != DedicatedClientState.LoadingBootstrap && State != DedicatedClientState.WaitingCatchUp:
                    ItemOwnership.Apply(ownership);
                    if (ownership.ItemId > 0u)
                        ItemLedger.TryUpdateOwnership(ownership.ItemId, ownership.Owner, ownership.Mode);
                    break;

                case GameplayNoticeMsg inviteNotice when inviteNotice.Kind == GameplayNoticeKind.CrewInviteSent:
                    CoopBehaviour.Instance?.ShowToast(inviteNotice.Detail, 4f);
                    break;

                case CrewRosterStateMsg crewRoster:
                    HandleCrewRosterState(crewRoster);
                    break;

                case JoinBootstrapBeginMsg jbBegin:
                    if (State != DedicatedClientState.LoadingBootstrap || jbBegin.SessionId != SessionId)
                        break;
                    Bootstrap.OnJoinBootstrapBegin(jbBegin);
                    StopOnTransferError();
                    break;

                case JoinBootstrapChunkMsg jbChunk:
                    if (State != DedicatedClientState.LoadingBootstrap || jbChunk.SessionId != SessionId)
                        break;
                    Bootstrap.OnJoinBootstrapChunk(jbChunk);
                    StopOnTransferError();
                    break;

                case JoinBootstrapEndMsg jbEnd:
                    if (State == DedicatedClientState.LoadingBootstrap && jbEnd.SessionId == SessionId)
                        HandleJoinBootstrapEnd(jbEnd);
                    break;

                case CatchUpBarrierMsg barrier:
                    _subscriptionId = barrier.SubscriptionId;
                    _receivedBarrierSeqs.Add(barrier.Seq);
                    if (barrier.Seq > _maxBarrierSeq) _maxBarrierSeq = barrier.Seq;
                    TryCompleteCatchUp();
                    break;

                case SpawnGrantMsg spawnGrant:
                    if (State == DedicatedClientState.Playing)
                    {
                        if (spawnGrant.SupportKind == (byte)SupportAnchorKind.Vessel && spawnGrant.BoatIndex > 0)
                        {
                            CoopBehaviour coop = CoopBehaviour.Instance;
                            if (GameState.playing && !GameState.currentlyLoading && coop != null && coop.Teleport != null)
                                coop.Teleport.RequestTargetBoat(spawnGrant.BoatIndex, spawnGrant.PosePos, spawnGrant.VesselId);
                            else
                                SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.CancelVesselTeleport, TargetVesselId = spawnGrant.VesselId });
                        }
                        break;
                    }
                    PendingSpawnGrant = spawnGrant;
                    if (InPlaceReconnectMode && GameState.playing && !GameState.currentlyLoading)
                        NotifyWorldSceneLoaded();
                    else
                        OnWorldLoadRequested?.Invoke(_coopSlot, spawnGrant);
                    break;

                case TimeSyncMsg tSync:
                    if (tSync.IsReply && _clock != null)
                        _clock.OnReply(tSync.ClientSendTick, tSync.ServerTick);
                    ServerTick = _clock != null ? _clock.ServerTick : tSync.ServerTick;
                    break;

                case WorldAdminEnvelopeMsg adminReply:
                    HandleWorldAdminReply(adminReply);
                    break;

                case DisconnectMsg disconnect:
                    LastDisconnectReason = string.IsNullOrWhiteSpace(disconnect.Reason)
                        ? "Dedicated server closed the session." : disconnect.Reason;
                    LastError = LastDisconnectReason;
                    Stop("server-disconnected", failed: true);
                    OnDisconnected?.Invoke(LastError);
                    break;

                case RejectMsg reject:
                    LastRejectReason = reject.Reason;
                    LastError = string.IsNullOrEmpty(reject.Detail) ? "Rejected by dedicated server (" + reject.Reason + ")." : reject.Detail;
                    Stop("rejected:" + reject.Reason, failed: true);
                    OnDisconnected?.Invoke(LastError);
                    break;

                default:
                    HandleGameplayOrCatchUpFallback(type, msg, peer);
                    break;
            }
        }

        private bool StopOnTransferError()
        {
            if (string.IsNullOrEmpty(Bootstrap.LastError)) return false;
            LastError = Bootstrap.LastError;
            Stop("invalid-world-transfer", failed: true);
            OnDisconnected?.Invoke(LastError);
            return true;
        }

        private void HandleHelloExtAck(HelloExtAckMsg ack)
        {
            if (ack.Mode == 0)
            {
                if (string.IsNullOrEmpty(ack.WorldId) || ack.ChallengeOrAck == null || ack.ChallengeOrAck.Length != 32)
                {
                    LastError = "Dedicated server returned an invalid handshake challenge.";
                    Stop("invalid-challenge", failed: true);
                    OnDisconnected?.Invoke(LastError);
                    return;
                }
                if (InPlaceReconnectMode &&
                    !string.Equals(ack.WorldId ?? "", InPlaceExpectedWorldId, StringComparison.Ordinal))
                {
                    Stop("fast-reconnect-world-mismatch", failed: false);
                    OnFastReconnectFallbackRequired?.Invoke("Dedicated server world changed; reloading to rejoin.");
                    return;
                }

                if (SailwindCoop.ModApi.ModApiRuntime.RequiresWorldContent &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.WorldContent) == 0)
                {
                    LastError = "This server has no world content catalog. Disable the content mod or join a compatible world.";
                    Stop("world-content-unsupported", failed: true);
                    OnDisconnected?.Invoke(LastError);
                    return;
                }
                WorldId = ack.WorldId;
                _lastKnownTemplateSha = ack.TemplateSha256 ?? "";
                // The server waits for TemplateRequest after the final ack. Verify the cache
                // there once, against the SHA and size it confirms for this session.
                _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;

                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(
                    Protocol.Version,
                    ack.WorldId,
                    _identity.PublicKey,
                    ack.ChallengeOrAck);
                byte[] sig = IdentityCrypto.Sign(_identity.PrivateKey, hash);

                byte requestedMode = 1;
                if (!InPlaceReconnectMode && !SkipDiskStageForLocalHost && !IsLocalEmbeddedOwner)
                    requestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck);
                if (Plugin.Cfg != null && Plugin.Cfg.RenderOnlyHorizon.Value &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.HorizonVisual) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagHorizonVisual;
                if (Plugin.Cfg != null && Plugin.Cfg.CrestExtendedPrewarm.Value &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.CrestVisualPrewarm) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagCrestVisual;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.WorldContent) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagWorldContent;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.StampedNpcBoats) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagStampedNpcBoats;
                if (AuthoritativeCargoTradePatches.Installed &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoTrade) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagCargoTrade;
                bool cargoAge = ItemPatches.CargoAgeDayPatchInstalled &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.CargoStorageAge) != 0;
                string carrierGame = "", carrierEo = "", carrierSettings = "";
                bool fees = cargoAge && ItemPatches.AuthoritativeCargoCarrierReady &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees) != 0 &&
                    EconomyOverhaulCompat.TryCarrierFeeIdentity(out carrierGame, out carrierEo, out carrierSettings);
                var coreFeatures = cargoAge ? HelloExtClientFeatures.CargoStorageAge : HelloExtClientFeatures.None;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseCheckout) != 0 &&
                    AuthoritativeCargoTradePatches.CanUseVanillaCheckout())
                    coreFeatures |= HelloExtClientFeatures.VanillaWarehouseCheckout;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.VanillaShelfReservations) != 0 &&
                    Application.version == "1.0.2" && ShopPatches.ShelfGuardReady && ShelfFieldsReady &&
                    !EconomyOverhaulCompat.Present && !BetterTradeBookCompat.Present)
                    coreFeatures |= HelloExtClientFeatures.VanillaShelfReservations;
                if (MarketPatches.ExchangeReady && !EconomyOverhaulCompat.Present &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaExchange) != 0)
                    coreFeatures |= HelloExtClientFeatures.VanillaExchange;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionDelivery) != 0 && MissionPatches.CreditMissionFenceReady)
                {
                    coreFeatures |= HelloExtClientFeatures.PreparedMissionDelivery;
                    if ((ack.ServerFlags & (uint)HelloExtServerFlags.CrewPreparedMissionDelivery) != 0 &&
                        string.Equals(Application.version, "1.0.2", StringComparison.Ordinal))
                    {
                        coreFeatures |= HelloExtClientFeatures.CrewPreparedMissionDelivery;
                        if ((ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0)
                            coreFeatures |= HelloExtClientFeatures.ReleasedMissionDelivery;
                    }
                }
                if (fees) coreFeatures |= HelloExtClientFeatures.AuthoritativeCargoCarrierFees;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.DeckHandoverFence) != 0)
                    coreFeatures |= HelloExtClientFeatures.DeckHandoverFence;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.BubbleModProducers) != 0)
                    coreFeatures |= HelloExtClientFeatures.BubbleModProducers;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.AtomicCargoCredit) != 0 && MissionPatches.CreditMissionFenceReady)
                    coreFeatures |= HelloExtClientFeatures.CreditNativeMissionFence;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionReputationFence) != 0 &&
                    string.Equals(Application.version, "1.0.2", StringComparison.Ordinal))
                    coreFeatures |= HelloExtClientFeatures.PreparedMissionReputationFence;
                if (MissionPatches.BoundFreightReady && (coreFeatures & HelloExtClientFeatures.PreparedMissionReputationFence) != 0 &&
                    (coreFeatures & HelloExtClientFeatures.CrewPreparedMissionDelivery) != 0 &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.BoundMissionCargo) != 0)
                    coreFeatures |= HelloExtClientFeatures.BoundMissionCargo;
                string marketSettings = "";
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.EoMarketSettings) != 0 &&
                    EconomyOverhaulCompat.TryBindMarketSettings(out marketSettings))
                    coreFeatures |= HelloExtClientFeatures.EoMarketSettings;
                string cargoAssembly = "", cargoSettings = "";
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.CargoPriceGrid) != 0u &&
                    EconomyOverhaulCompat.TryCargoPilotIdentity(out cargoAssembly, out cargoSettings))
                    requestedMode |= HelloExtMsg.ModeFlagCargoPriceGrid;
                Send(new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = requestedMode,
                    CoreFeatures = coreFeatures,
                    EoMarketSettings = marketSettings,
                    CarrierGameAssembly = carrierGame, CarrierEoAssembly = carrierEo, CarrierEoSettings = carrierSettings,
                    WorldId = ack.WorldId,
                    PlayerName = _playerName,
                    Avatar = _avatar,
                    IdentityPubKey = _identity.PublicKey,
                    AuthSignature = sig,
                    Passcode = _passcode,
                    Capabilities = GetLocalCapabilities(),
                    ClientModApis = SailwindCoop.ModApi.ModApiRuntime.BuildHandshakeRecords(),
                    GameBuild = Application.version ?? "",
                    SupportsInteractiveSpawn = true,
                    CargoProviderAssembly = cargoAssembly,
                    CargoProviderSettings = cargoSettings,
                }, DeliveryMethod.ReliableOrdered);
                return;
            }

            if (ack.Mode != 1 || ack.WorldEpoch == 0UL)
            {
                LastError = "Dedicated server returned an invalid world epoch.";
                Stop("invalid-world-epoch", failed: true);
                OnDisconnected?.Invoke(LastError);
                return;
            }
            WorldId = ack.WorldId ?? "";
            WorldEpoch = ack.WorldEpoch;
            SessionId = ack.SessionId;
            AssignedNetId = ack.AssignedNetId;
            PlayerId = ack.PlayerId;
            if (InPlaceReconnectMode)
            {
                if (!FastReconnectPolicy.DedicatedEpochMatches(_inPlaceExpectedWorldEpoch, WorldEpoch))
                {
                    Stop("fast-reconnect-world-reset", failed: false);
                    OnFastReconnectFallbackRequired?.Invoke("The server world was reset. Reloading to rejoin.");
                    return;
                }
                if (!string.Equals(WorldId, InPlaceExpectedWorldId, StringComparison.Ordinal) ||
                    PlayerId != InPlaceExpectedPlayerId ||
                    !FastReconnectPolicy.DedicatedTemplateMatches(_inPlaceExpectedTemplateSha, ack.TemplateSha256))
                {
                    Stop("fast-reconnect-baseline-mismatch", failed: false);
                    OnFastReconnectFallbackRequired?.Invoke("Dedicated server world, template, or identity changed. Reloading to rejoin.");
                    return;
                }
            }
            _clock?.OnReply(_helloSendLocalTick, ack.ServerTick);
            ServerTick = _clock != null ? _clock.ServerTick : ack.ServerTick;
            SupportsVanillaExchange = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaExchange) != 0;
            SupportsCrewPreparedMissionDelivery = (ack.ServerFlags & (uint)HelloExtServerFlags.CrewPreparedMissionDelivery) != 0;
            SupportsReleasedMissionDelivery = SupportsCrewPreparedMissionDelivery &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0;
            SupportsBoundMissionCargo = (ack.ServerFlags & (uint)HelloExtServerFlags.BoundMissionCargo) != 0;
            SupportsPreparedMissionReputationFence = (ack.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionReputationFence) != 0;
            SupportsVanillaWarehouseCheckout = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseCheckout) != 0;
            SupportsVanillaWarehouseStockFence = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseStockFence) != 0;
            SupportsTradeBookQuotes = (ack.ServerFlags & (uint)HelloExtServerFlags.TradeBookQuotes) != 0;
            SupportsShelfReservations = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaShelfReservations) != 0;
            SupportsDeckHandoverFence = (ack.ServerFlags & (uint)HelloExtServerFlags.DeckHandoverFence) != 0;
            _characterOnDisconnect = (ack.ServerFlags & (uint)HelloExtServerFlags.CharacterOnDisconnect) != 0;
            SupportsBubbleModProducers = (ack.ServerFlags & (uint)HelloExtServerFlags.BubbleModProducers) != 0;
            SupportsStampedNpcBoats = (ack.ServerFlags & (uint)HelloExtServerFlags.StampedNpcBoats) != 0;
            SupportsCrestVisual = Plugin.Cfg != null && Plugin.Cfg.CrestExtendedPrewarm.Value &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.CrestVisualPrewarm) != 0u;
            SupportsAuthoritativeCargoTrade = AuthoritativeCargoTradePatches.Installed &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoTrade) != 0;
            SupportsCargoPriceGrid = SupportsAuthoritativeCargoTrade && (ack.ServerFlags & (uint)HelloExtServerFlags.CargoPriceGrid) != 0;
            SupportsVerifiedCargoCondition = (ack.ServerFlags & (uint)HelloExtServerFlags.VerifiedCargoCondition) != 0;
            SupportsCargoStorageAge = ItemPatches.CargoAgeDayPatchInstalled &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.CargoStorageAge) != 0;
            SupportsAuthoritativeCargoCarrierFees = SupportsCargoStorageAge && ItemPatches.AuthoritativeCargoCarrierReady &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.AuthoritativeCargoCarrierFees) != 0;
            ItemSync.Instance?.ClearAuthoritativeCargoAge();
            SupportsNativeCargoQuotes = SupportsCargoPriceGrid && SupportsVerifiedCargoCondition &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.EconomyNativeQuotes124) != 0;
            SupportsAtomicCargoCredit = SupportsCargoPriceGrid && SupportsVerifiedCargoCondition &&
                (!SupportsNativeCargoQuotes ||
                    (EconomyOverhaulCompat.FinanceReady && EconomyOverhaulCompat.NativeCargoQuotesReady &&
                     ((ModFeatures)ack.EffectiveModFeatures & ModFeatures.EconomyNativeCredit124) != 0)) &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.AtomicCargoCredit) != 0;
            AllowSteamFriendJoin = (ack.ServerFlags & (uint)HelloExtServerFlags.AllowSteamFriendJoin) != 0u;
            EffectiveModFeatures = (ModFeatures)ack.EffectiveModFeatures;
            if ((ack.ServerFlags & (uint)HelloExtServerFlags.EoMarketSettings) == 0)
                EffectiveModFeatures &= ~ModFeatures.EoMarketContinuation124;
            ServerPublicEndpoint = ack.PublicEndpoint ?? "";
            _lastKnownTemplateSha = ack.TemplateSha256 ?? "";

            try
            {
                CoopBehaviour coopInst = CoopBehaviour.Instance;
                CoopNet hostNet = coopInst != null ? coopInst.Net : null;
                if (hostNet != null)
                    hostNet.HostModFeatures = EffectiveModFeatures;
            }
            catch { }

            Bootstrap.OnHelloExtAck(ack, Send);
            if (StopOnTransferError()) return;
            SailwindCoop.ModApi.ModApiRuntime.OnWorldContentHandshake(ack.EffectiveModApis, ack.ServerFlags);
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedHandshakeAck(ack.EffectiveModApis, AssignedNetId, PlayerId);
            State = Bootstrap.TemplateReady ? DedicatedClientState.LoadingBootstrap : DedicatedClientState.FetchingTemplate;

            Send(new TimeSyncMsg
            {
                IsReply = false,
                ClientSendTick = _clock != null ? _clock.LocalTick : 0L,
            }, DeliveryMethod.Unreliable);

            ArmSteamInvite();
        }

        private void HandleJoinBootstrapEnd(JoinBootstrapEndMsg jbEnd)
        {
            if (!Bootstrap.TemplateReady)
            {
                LastError = "Dedicated server finished world bootstrap before template was ready.";
                Stop("bootstrap-without-template", failed: true);
                OnDisconnected?.Invoke(LastError);
                return;
            }
            if (InPlaceReconnectMode && (!GameState.playing || GameState.currentlyLoading ||
                GameState.currentShipyard != null || GameState.recovering ||
                !FastReconnectPolicy.IsOfflineWindowOpen(Time.realtimeSinceStartup - _inPlaceDisconnectedAt)))
            {
                Stop("fast-reconnect-unsafe-state", failed: false);
                OnFastReconnectFallbackRequired?.Invoke("The loaded scene is no longer eligible for fast reconnect. Reloading the world.");
                return;
            }
            if (!Bootstrap.OnJoinBootstrapEnd(jbEnd, _coopSlot, Send, SkipDiskStageForLocalHost || InPlaceReconnectMode))
            {
                LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to initialize dedicated world bootstrap." : Bootstrap.LastError;
                Stop("bootstrap-failed", failed: true);
                OnDisconnected?.Invoke(LastError);
                return;
            }

            // Install once before catch-up, including embedded hosts that skip disk staging.
            if (Bootstrap.LastBootstrap != null)
            {
                ItemDedicatedBridge.SeedFromBootstrap(ItemLedger, Bootstrap.LastBootstrap);
                CoopBehaviour.Instance?.Items?.SeedServerBeltIds(Bootstrap.LastBootstrap.Items, PlayerId);
            }
            if (InPlaceReconnectMode && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
            {
                DynamicBoatCloneManager.ReconcileClonesInPlace(Bootstrap.LastBootstrap.Vessels);
                DynamicBoatCloneManager.ReconcileVanillaVesselsInPlace(Bootstrap.LastBootstrap.Vessels);
                ApplyBootstrapPlayerInPlace(Bootstrap.LastBootstrap.Player);
                Runtime.CoopBehaviour coopInst = Runtime.CoopBehaviour.Instance;
                if (coopInst != null && coopInst.Items != null)
                {
                    coopInst.Items.ReconcileDedicatedBootstrapItemsInPlace(
                        Bootstrap.LastBootstrap.Items,
                        Bootstrap.LastBootstrap.Vessels,
                        PlayerId);
                }
            }
            Bubbles.RegisterBootstrapVessels(Bootstrap.LastBootstrap);
            State = DedicatedClientState.WaitingCatchUp;
            TryCompleteCatchUp();
        }

        private void HandleCrewRosterState(CrewRosterStateMsg crewRoster)
        {
            CrewRosterStateMsg prevRoster = LatestCrewRoster;
            LatestCrewRoster = crewRoster;
            ItemOwnership.RememberRoster(crewRoster);
            if (prevRoster == null || prevRoster.CrewId != crewRoster.CrewId ||
                prevRoster.OwnershipPolicy != crewRoster.OwnershipPolicy)
            {
                if (prevRoster == null || prevRoster.CrewId != crewRoster.CrewId)
                    ItemOwnership.RefreshMissionBindings();
                ItemOwnership.Refresh();
            }
            HouseOwnershipSync.ApplyFromCrewRoster(crewRoster.CrewId);
            NotifyCrewRosterTransitions(prevRoster, crewRoster);
            OnCrewRosterUpdated?.Invoke(crewRoster);
        }

        private void HandleWorldAdminReply(WorldAdminEnvelopeMsg adminReply)
        {
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.VanillaExchangeResult)
            {
                ReceiveExchangeResult(adminReply.Payload);
                return;
            }
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.EconomyOfficeWagesOrder ||
                (WorldAdminSubType)adminReply.SubType == WorldAdminSubType.EconomyOfficeWagesResult)
            {
                CoopBehaviour.Instance?.Offices?.ReceiveWagesReceipt(adminReply, null);
                return;
            }
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.EconomyOfficePayWages)
            {
                CoopBehaviour.Instance?.Offices?.ReceivePayWages(adminReply, null);
                return;
            }
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.EconomyAuthority)
            {
                bool nextEcoAuth = adminReply.Payload != null && adminReply.Payload.Length > 0 && adminReply.Payload[0] != 0;
                bool changed = !_economyAuthorityReceived || nextEcoAuth != IsEconomyAuthority;
                _economyAuthorityReceived = true;
                IsEconomyAuthority = nextEcoAuth;
                if (changed)
                {
                    OnEconomyAuthorityChanged?.Invoke(nextEcoAuth);
                    if (nextEcoAuth) MarketSync.Instance?.ReceiveDedicatedFxGrant(adminReply.Payload);
                }
                return;
            }
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.DebugForceStorm)
            {
                byte[] payload = adminReply.Payload;
                if (payload != null && payload.Length >= 12)
                {
                    Vector3 pos = new Vector3(
                        BitConverter.ToSingle(payload, 0),
                        BitConverter.ToSingle(payload, 4),
                        BitConverter.ToSingle(payload, 8));
                    if (!float.IsNaN(pos.x) && !float.IsInfinity(pos.x) &&
                        !float.IsNaN(pos.y) && !float.IsInfinity(pos.y) &&
                        !float.IsNaN(pos.z) && !float.IsInfinity(pos.z))
                    {
                        WeatherStormSync.ForceStormAtRealPosition(pos);
                        Plugin.Logger?.LogInfo("[Dedicated] Admin debug storm applied at " + pos);
                    }
                }
                return;
            }
            string replyText = adminReply.Payload != null && adminReply.Payload.Length > 0
                ? Encoding.UTF8.GetString(adminReply.Payload)
                : "";
            LastAdminCommandResult = replyText;
            LastAdminResultVersion++;
            if ((WorldAdminSubType)adminReply.SubType == WorldAdminSubType.CommandResult)
            {
                AdminReplies.Record(replyText);
                AdminReplies.CompleteCommand(replyText, Time.unscaledTime);
            }
            Plugin.Logger?.LogInfo("[Dedicated] Admin (" + (WorldAdminSubType)adminReply.SubType + "): " + replyText);
            OnAdminCommandResult?.Invoke(replyText);
        }

        private void HandleGameplayOrCatchUpFallback(MsgType type, INetMessage msg, NetPeer peer)
        {
            if ((State == DedicatedClientState.LoadingBootstrap ||
                 State == DedicatedClientState.WaitingCatchUp) &&
                (ServerModCompatCoordinator.IsHandledMsgType(type) ||
                 type == MsgType.SpawnObject ||
                 msg is ItemOwnershipMsg ||
                 type == MsgType.DespawnObject ||
                 type == MsgType.ModStateBaseline ||
                 type == MsgType.ModStateDelta ||
                 type == MsgType.OperationReceipt ||
                 type == MsgType.VesselLifecycleState ||
                 type == MsgType.SleepState))
            {
                if (_pendingModBaselines.Count < 4096)
                {
                    _pendingModBaselines.Add(new PendingModBaseline
                    {
                        Type = type,
                        Message = msg,
                        Peer = peer,
                    });
                }
                else
                {
                    LastError = "Too many world updates during loading. Reconnect for a fresh snapshot.";
                    Stop("catch-up-overflow", failed: true);
                    OnDisconnected?.Invoke(LastError);
                }
                return;
            }
            if (msg is ShopResultMsg result)
            {
                if (SupportsShelfReservations && ReferenceEquals(peer, _serverPeer)) ReceiveShelfGrant(result);
                return;
            }
            if (_authority.HasBubbleAssignment && !IsAcceptedBubblePeerMessage(msg))
                return;
            if (msg is SpawnObjectMsg sp && sp.Kind == (byte)NetObjKind.Item && sp.InstanceId > 0)
            {
                bool explicitRestore = sp.IsSnapshot && sp.IsBaselineItem;
                if (!ItemLedger.TryAcceptSnapshot((uint)sp.InstanceId, sp.Revision, sp.BoatIndex, (uint)Math.Max(0, sp.CrateId), sp.IsBaselineItem, explicitRestore: explicitRestore) &&
                    explicitRestore)
                    return;
            }
            else if (msg is DespawnObjectMsg dso && dso.Kind == (byte)NetObjKind.Item && dso.InstanceId > 0)
                ItemLedger.MarkTombstone((uint)dso.InstanceId);
            OnGameMessage?.Invoke(type, msg, peer);
        }
    }
}
