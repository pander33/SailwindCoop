using System;
using System.Collections.Generic;
using System.Linq;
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
        private bool _offeredLargeWorldBootstrap;

        public void NotifyWorldSceneLoaded() => NotifyWorldSceneLoaded(JoinTicket);

        internal void NotifyWorldSceneLoaded(long ticket)
        {
            if (State != DedicatedClientState.WaitingCatchUp && State != DedicatedClientState.LoadingBootstrap)
                return;
            if (_joinAttempt.SceneLoaded(ticket))
            {
                Telemetry.MarkSceneLoaded(ticket);
                TryCompleteCatchUp();
            }
        }

        private void TryCompleteCatchUp()
        {
            if (SupportsScopedAuthorityV1)
            {
                TryApplyScopedJoin();
                return;
            }
            long ticket = JoinTicket;
            if (State != DedicatedClientState.WaitingCatchUp || !IsConnected || PendingSpawnGrant == null ||
                !_joinAttempt.TryApplyCatchUp(ticket, PendingSpawnGrant.CatchUpBarrierSeq, _receivedBarrierSeqs))
                return;

            bool wasInPlace = InPlaceReconnectMode;
            try
            {
                ApplyCatchUpProjection(ticket, wasInPlace);
                if (!IsCurrentJoin(ticket)) return;
                // In-place rejoins also need native Start/OnLoad before belt insertion.
                CoopBehaviour.Instance?.Items?.QueueColdBootstrapBeltRepair(this);
            }
            catch (Exception e)
            {
                if (IsCurrentJoin(ticket))
                {
                    Plugin.Logger?.LogWarning("[Dedicated] Catch-up projection failed: " + e);
                    EndLink("catch-up-projection-failed", "Could not apply dedicated world synchronization.",
                        preserveHouseScene: wasInPlace);
                }
                return;
            }

            var ready = _joinAttempt.End(ticket, DedicatedJoinOutcome.Ready, "");
            if (!ready.HasValue) return;
            _joinCommitted = true;
            Telemetry.MarkCatchUpComplete(ticket);
            Telemetry.MarkPublishedPlaying(ticket);
            RestoreBootstrapMushroom();
            _lastScopedRun = Guid.Empty;
            PublishTradeReceipts(ticket);
            ReportJoinResult(ready);
            CompletePublishedLegacyGuestPersonalSource(ticket);
            if (!IsPublishedJoin(ticket)) return;
            CoopBehaviour.Instance?.Items?.FlushDeferredDedicatedBeltConsumes();
            if (wasInPlace)
                OnInPlaceReconnectCompleted?.Invoke(this);
            if (!IsPublishedJoin(ticket)) return;
            Plugin.Logger?.LogInfo("[Dedicated] Scene and catch-up applied; CatchUpAck sent (NetId=" + AssignedNetId + ")");
            // The projector seeded these already, before replaying removals and
            // replacements. Reapplying the old baseline would resurrect them.
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedCatchUpComplete(WorldId, AssignedNetId, PlayerId, bootstrap: null);
            if (!IsPublishedJoin(ticket)) return;
            Modules.NotifyWorldLoaded();
        }

        private void ApplyCatchUpProjection(long ticket, bool wasInPlace)
        {
            uint subId = _subscriptionId != 0u ? _subscriptionId : 1u;
            Send(new CatchUpAckMsg
            {
                SubscriptionId = subId,
                LastSeq = _maxBarrierSeq,
            }, DeliveryMethod.ReliableOrdered);

            ClearInPlaceJoin();
            State = DedicatedClientState.Playing;
            if (wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.ReconcileAllMooringsAndAnchorsInPlace(Bootstrap.LastBootstrap.Vessels);
            else if (!wasInPlace && GameState.playing && !GameState.currentlyLoading && Bootstrap.LastBootstrap != null)
                DynamicBoatCloneManager.HideConflictingUnownedStarterVanillaVessels(Bootstrap.LastBootstrap.Vessels);
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop != null && coop.Items != null)
            {
                coop.Items.QueueColdBootstrapMemberships(Bootstrap.LastBootstrap, Bootstrap.TakeDeferredSceneItems());
            }
            Guid bootstrapCrewId = LatestCrewRoster != null
                ? LatestCrewRoster.CrewId
                : (Bootstrap.LastBootstrap != null && Bootstrap.LastBootstrap.Player != null ? Bootstrap.LastBootstrap.Player.CrewId : Guid.Empty);
            HouseOwnershipSync.ApplyFromBootstrap(Bootstrap.LastBootstrap, bootstrapCrewId);
            Bubbles.ApplyBootstrapSailState();
            Bubbles.ProcessPendingColdWakeups();
            SailwindCoop.ModApi.ModApiRuntime.SeedDedicatedBootstrapVessels(Bootstrap.LastBootstrap);
            PendingModBaseline[] pendingAfter = null;
            if (_pendingModBaselines.Count > 0)
            {
                pendingAfter = _pendingModBaselines.ToArray();
                _pendingModBaselines.Clear();
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    if (!IsCurrentJoin(ticket)) return;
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
                    if (!IsCurrentJoin(ticket)) return;
                    PendingModBaseline b = pendingAfter[i];
                    if ((b.Type == MsgType.ModStateBaseline &&
                         !(b.Message is ModStateBaselineMsg bMsg && bMsg.Reason == ModBaselineReason.WorldJoin)) ||
                        b.Type == MsgType.ModStateDelta)
                    {
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }

            if (pendingAfter != null)
            {
                for (int i = 0; i < pendingAfter.Length; i++)
                {
                    if (!IsCurrentJoin(ticket)) return;
                    PendingModBaseline b = pendingAfter[i];
                    if (b.Message is ItemOwnershipMsg ownership)
                    {
                        ItemOwnership.Apply(ownership);
                        if (ownership.ItemId > 0u)
                            ItemLedger.TryUpdateOwnership(ownership.ItemId, ownership.Owner, ownership.Mode);
                    }
                    else if (IsNativeConsumptionItem(b.Message))
                        ReplayNativeConsumptionItem(b.Message);
                    else if (b.Type != MsgType.ModStateBaseline && b.Type != MsgType.ModStateDelta)
                    {
                        if (b.Message is SpawnObjectMsg spPending && spPending.Kind == (byte)NetObjKind.Item && spPending.InstanceId > 0)
                        {
                            bool lureGrant = BetterFishingSwapLureClient.IsReservedPrivateGrant(spPending, AssignedNetId);
                            bool accepted = ItemLedger.TryAcceptSnapshot((uint)spPending.InstanceId, spPending.Revision, spPending.BoatIndex, (uint)Math.Max(0, spPending.CrateId), spPending.IsBaselineItem, explicitRestore: spPending.IsSnapshot && spPending.IsBaselineItem && !lureGrant);
                            if (lureGrant && !accepted) continue;
                        }
                        else if (b.Message is DespawnObjectMsg dsoPending && dsoPending.Kind == (byte)NetObjKind.Item && dsoPending.InstanceId > 0)
                            ItemLedger.MarkTombstone((uint)dsoPending.InstanceId);
                        OnGameMessage?.Invoke(b.Type, b.Message, b.Peer);
                    }
                }
            }
        }

        private void ClearInPlaceJoin()
        {
            InPlaceReconnectMode = false;
            InPlaceExpectedWorldId = "";
            InPlaceExpectedPlayerId = Guid.Empty;
            _inPlaceExpectedWorldEpoch = 0UL;
            _inPlaceExpectedTemplateSha = "";
            _inPlaceDisconnectedAt = 0.0;
        }

        private static void ApplyBootstrapPlayerInPlace(PlayerRecord player, bool strict = false)
        {
            if (player == null)
            {
                if (strict) throw new InvalidOperationException("Missing refresh player.");
                return;
            }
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
                    try { existingRep = PlayerReputation.GetSaveData(); } catch when (!strict) { }
                    int repLen = existingRep != null && existingRep.Length > 0 ? existingRep.Length : 4;
                    int[] rep = new int[repLen];
                    Array.Copy(player.Reputation, rep, Math.Min(repLen, player.Reputation.Length));
                    try { PlayerReputation.LoadReputation(rep); } catch when (!strict) { }
                }

                if (global::Port.ports != null)
                {
                    GameState.lastVisitedPort = (player.LastVisitedPort >= 0 && player.LastVisitedPort < global::Port.ports.Length)
                        ? global::Port.ports[player.LastVisitedPort]
                        : null;
                }
            }
            catch (Exception e) when (!strict)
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
            if (IsRetiredHostInput(type)) return; // Also applies to internal dispatch/replay.
            if (HoldNativeRescueWalletState(msg)) return;
            if (Modules.TryDispatchPacket(type, msg, peer))
                return;

            switch (msg)
            {
                case HelloExtAckMsg ack:
                    if (_manifestReceiver != null)
                    {
                        EndLink("incomplete-mod-manifest", "Incomplete server mod list.");
                        return;
                    }
                    if (State == DedicatedClientState.Handshaking || State == DedicatedClientState.CheckingMods)
                        HandleHelloExtAck(ack);
                    break;

                case ModManifestMsg page:
                    if (State != DedicatedClientState.Handshaking)
                        break;
                    _manifestReceiver ??= new ModManifestReceiver();
                    if (!_manifestReceiver.Accept(page, out var modManifest))
                    {
                        EndLink("invalid-mod-manifest", "Inconsistent server mod list.");
                        return;
                    }
                    if (modManifest == null) break;
                    _manifestReceiver = null;
                    State = DedicatedClientState.CheckingMods;
                    if (OnModManifestReceived != null)
                    {
#if EMBEDDED_OWNER_UNITY_QA
                        PrivateQaIncomingManifestPeer = peer;
                        _privateQaProceedSendReturned = false;
                        try { OnModManifestReceived(modManifest); }
                        finally
                        {
                            PrivateQaIncomingManifestPeer = null;
                            _privateQaProceedSendReturned = false;
                        }
#else
                        OnModManifestReceived(modManifest);
#endif
                    }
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
                        EndLink("template-failed", LastError);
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
                    if (!_joinAttempt.Pending) break;
                    // If the automatic choice was already sent, another picker
                    // is not a second consent. Never discard the detached local
                    // journal source from a possibly committed first spawn.
                    if (_automaticEmbeddedSpawnTicket > 0 && _automaticEmbeddedSpawnTicket == JoinTicket)
                    {
                        EndLink("embedded-guest-spawn-repeated", "The host did not accept the automatic guest spawn. Rejoin to retry safely.");
                        break;
                    }
                    bool autoHostSpawn = TryGetEmbeddedHostSpawnOption(spawnOpts, out var autoOption, out bool malformedAuto);
                    if (malformedAuto || (autoHostSpawn && (State != DedicatedClientState.LoadingBootstrap ||
                        !Bootstrap.TemplateReady || WorldEpoch == 0UL || string.IsNullOrEmpty(WorldId) ||
                        SessionId == 0UL || PlayerId == Guid.Empty || AssignedNetId == 0u)))
                    {
                        EndLink("embedded-guest-spawn-invalid", "The host sent an invalid automatic guest spawn option.");
                        break;
                    }
                    Bootstrap.ClearLegacyGuestPersonalSource(WorldId, WorldEpoch, PlayerId);
                    if (InPlaceReconnectMode)
                    {
                        EndLink("fast-reconnect-spawn-choice", "Character requires spawn selection; reloading to rejoin.",
                            DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                        break;
                    }
                    PendingSpawnOptions = spawnOpts;
                    if (spawnOpts.AllowOldCharacters)
                    {
                        PendingLegacyProfile = LegacyGuestCharacter.ReadDefault(
                            prefab => LegacyGuestCharacter.IsKnownAdmittedWorldPrefab(spawnOpts, prefab, _offeredSlots.Contains(prefab)),
                            LegacyGuestCharacter.ResolveUnityItemName);
                        PendingLegacyDecision = PendingLegacyProfile != null &&
                            PendingLegacyProfile.Status != LegacyGuestProfileStatus.Missing
                            ? LegacyProfileDecision.Undecided
                            : LegacyProfileDecision.NotApplicable;
                    }
                    else
                    {
                        PendingLegacyProfile = null;
                        PendingLegacyDecision = LegacyProfileDecision.NotApplicable;
                    }
                    State = DedicatedClientState.WaitingSpawnSelection;
                    Telemetry.MarkSpawnChoiceStarted(JoinTicket);
                    // This is synchronous in the receive batch: the UI never
                    // observes the automatic path in WaitingSpawnSelection.
                    if (autoHostSpawn && !TrySelectEmbeddedHostSpawn(autoOption, out string autoFailure))
                        EndLink("embedded-guest-spawn-unavailable", autoFailure);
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
                    if (jbBegin.SessionId != SessionId)
                        break;
                    if (State == DedicatedClientState.LoadingBootstrap)
                    {
                        Bootstrap.OnJoinBootstrapBegin(jbBegin);
                        StopOnTransferError();
                    }
                    else if (State == DedicatedClientState.WaitingLiveGrant && SupportsScopedAuthorityV1)
                        HandleScopedRefreshBootstrapBegin(jbBegin);
                    break;

                case JoinBootstrapChunkMsg jbChunk:
                    if (jbChunk.SessionId != SessionId)
                        break;
                    if (State == DedicatedClientState.LoadingBootstrap)
                    {
                        Bootstrap.OnJoinBootstrapChunk(jbChunk);
                        StopOnTransferError();
                    }
                    else if (State == DedicatedClientState.WaitingLiveGrant && SupportsScopedAuthorityV1)
                        HandleScopedRefreshBootstrapChunk(jbChunk);
                    break;

                case JoinBootstrapEndMsg jbEnd:
                    if (jbEnd.SessionId != SessionId)
                        break;
                    if (State == DedicatedClientState.LoadingBootstrap)
                        HandleJoinBootstrapEnd(jbEnd);
                    else if (State == DedicatedClientState.WaitingLiveGrant && SupportsScopedAuthorityV1)
                        HandleScopedRefreshBootstrapEnd(jbEnd);
                    break;

                case CatchUpBarrierMsg barrier:
                    if (!_joinAttempt.Pending) break;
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
                            // A late crew grant must not supersede a newer panel landing.
                            if (!VesselLifecycleStateMsg.IsNewPoseEpoch(spawnGrant.PoseEpoch, PlayerPoseEpoch)) break;
                            PlayerPoseEpoch = spawnGrant.PoseEpoch;
                            CoopBehaviour coop = CoopBehaviour.Instance;
                            if (GameState.playing && !GameState.currentlyLoading && coop != null && coop.Teleport != null)
                                coop.Teleport.RequestTargetBoat(spawnGrant.BoatIndex, spawnGrant.PosePos, spawnGrant.VesselId);
                            else
                                SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.CancelVesselTeleport, TargetVesselId = spawnGrant.VesselId });
                        }
                        break;
                    }
                    if ((State != DedicatedClientState.LoadingBootstrap && State != DedicatedClientState.WaitingCatchUp) ||
                        !_joinAttempt.TryRequestScene())
                        break;
                    PendingSpawnGrant = spawnGrant;
                    PlayerPoseEpoch = spawnGrant.PoseEpoch;
                    Telemetry.MarkSceneLoadStarted(JoinTicket);
                    if (InPlaceReconnectMode)
                    {
                        if (GameState.playing && !GameState.currentlyLoading)
                            NotifyWorldSceneLoaded();
                        else
                            EndLink("fast-reconnect-scene-lost", "The loaded scene changed during reconnect. Reloading the world.",
                                DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                    }
                    else
                        OnWorldLoadRequested?.Invoke(_coopSlot, spawnGrant);
                    break;

                case TimeSyncMsg tSync:
                    if (tSync.IsReply && _clock != null)
                    {
                        if (ReceivingUnreliable)
                            _linkProbes.RecordReply(JoinTicket, SessionId, tSync.ClientSendTick, _clock.LocalTick);
                        _clock.OnReply(tSync.ClientSendTick, tSync.ServerTick);
                    }
                    ServerTick = _clock != null ? _clock.ServerTick : tSync.ServerTick;
                    break;

                case WorldAdminEnvelopeMsg adminReply:
                    HandleWorldAdminReply(adminReply);
                    break;

                case DisconnectMsg disconnect:
                    LastDisconnectReason = string.IsNullOrWhiteSpace(disconnect.Reason)
                        ? "Dedicated server closed the session." : disconnect.Reason;
                    LastError = LastDisconnectReason;
                    EndLink("server-disconnected", LastError);
                    break;

                case RejectMsg reject:
                    LastRejectReason = reject.Reason;
                    LastError = string.IsNullOrEmpty(reject.Detail) ? "Rejected by dedicated server (" + reject.Reason + ")." : reject.Detail;
                    EndLink("rejected:" + reject.Reason, LastError);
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
            EndLink("invalid-world-transfer", LastError);
            return true;
        }

        private void ObserveMissionPortPolicy(ModStateDeltaMsg delta, NetPeer peer, byte channel, DeliveryMethod method)
        {
            if (!HasMissionPortPolicy || !IsServerPeer(peer) || channel != PeerExt.InteractiveChannel ||
                method != DeliveryMethod.ReliableOrdered ||
                delta.SourceNetId != 1u || delta.ModId != WorldServerHost.SystemServerEndpointsModId) return;
            foreach (var e in delta.Entries ?? Array.Empty<ModStateDeltaEntry>())
                if (e != null && e.ModId == delta.ModId && e.KeyId == MissionPortPolicy.SystemKey &&
                    e.Scope == ModStateScope.Global && e.Visibility == ModVisibility.Public &&
                    e.WritePolicy == ModWritePolicy.ServerPluginOnly && e.DeltaFlags == ModStateDeltaFlags.FromServerPlugin &&
                    e.EntityUInt == 0u && e.EntityGuid == Guid.Empty && MissionPortPolicy.TryDecode(e.Value, out ulong mask))
                    _preparedMissionPortMask = mask;
        }

        internal bool SupportsCompleteNativeConsumption => _offeredCompleteNativeConsumption && SupportsNativeConsumption;
        private bool _offeredCompleteNativeConsumption, _offeredNativeDomains;

        private const HelloExtServerFlags RequiredDedicatedProfileFlags =
            HelloExtServerFlags.ScopedAuthorityV1 | HelloExtServerFlags.DeckHandoverFence |
            HelloExtServerFlags.ExactMoneyOffers;

        private static bool HasRequiredDedicatedProfileFlags(uint granted) =>
            (granted & (uint)RequiredDedicatedProfileFlags) == (uint)RequiredDedicatedProfileFlags;

        private ModRegistrationRecord[] _offeredNativeModRows;
        private NegotiatedModApiEntry[] _acceptedNativeGrants;

        private string CheckNativeProjection(JoinBootstrapData snapshot)
        {
            bool navigation = false, flares = false;
            if (snapshot?.Items == null) return null;
            foreach (var item in snapshot.Items)
            {
                if (item == null || item.Placement == ItemPlacementKind.Tombstone) continue;
                navigation |= KemyNavigationWire.IsPrefab(item.PrefabIndex);
                flares |= ModConsumable.IsPrefab(item.PrefabIndex);
                if (navigation && flares) break;
            }
            try
            {
                if (_acceptedNativeGrants != null && Array.Exists(_acceptedNativeGrants, e => e != null &&
                    (e.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0) &&
                    !NativeContentAdmission.ConfirmGrant(_offeredNativeModRows, ModApi.ModApiRuntime.BuildHandshakeRecords(),
                        _acceptedNativeGrants, out string catalogError)) return catalogError;
                var maps = ModApi.ModApiRuntime.ImportedLegacyRequirements(snapshot.Items
                    .Where(item => item != null && item.Placement != ItemPlacementKind.Tombstone).Select(item => item.PrefabIndex), requireLive: true);
                string mapError = NativeContentAdmission.ProjectedMapError(maps, _offeredNativeModRows, _acceptedNativeGrants);
                if (mapError != null || (!navigation && !flares)) return mapError;
                return NativeContentAdmission.ProjectionError(navigation, flares, ModApi.ModApiRuntime.BuildHandshakeRecords(), _acceptedNativeGrants);
            }
            catch (Exception) { return "The required native item catalog is unavailable. Rejoin with the matching mods."; }
        }


        // Initial hello flags; the remaining capabilities are negotiated below.
        internal byte BuildBaseHelloMode(bool hasEncounters, bool hasHooks)
        {
            byte mode = 1;
            // A retained scene is not a mod-admission grant. Embedded also uses the
            // ordinary client route for both the owner and guests on reconnect.
            if (!SkipDiskStageForLocalHost || hasEncounters || hasHooks)
                mode |= HelloExtMsg.ModeFlagModCheck;
            return mode;
        }

        private void HandleHelloExtAck(HelloExtAckMsg ack)
        {
            if (ack.Mode == 0)
            {
                if (string.IsNullOrEmpty(ack.WorldId) || ack.ChallengeOrAck == null || ack.ChallengeOrAck.Length != 32)
                {
                    LastError = "Dedicated server returned an invalid handshake challenge.";
                    EndLink("invalid-challenge", LastError);
                    return;
                }
                if (InPlaceReconnectMode &&
                    !string.Equals(ack.WorldId ?? "", InPlaceExpectedWorldId, StringComparison.Ordinal))
                {
                    EndLink("fast-reconnect-world-mismatch", "Dedicated server world changed; reloading to rejoin.",
                        DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                    return;
                }

                // A title-scene reload can finish after the server challenge. Wait for
                // PrefabsDirectory.Start and registration callbacks on the main thread.
                if (!ClientPrefabScanner.Ready)
                {
                    if (_waitingForDirectory == null) _directoryDeadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
                    _waitingForDirectory = ack;
                    return;
                }
                _waitingForDirectory = null;
                if (!BetterFishingCompat.TryPrepareCoop(out string betterFishingError))
                {
                    EndLink("better-fishing-not-ready", betterFishingError);
                    return;
                }
                if (!RadRefinementsCompat.TryPrepareCoop(out string radError))
                {
                    EndLink("rad-refinements-not-ready", radError);
                    return;
                }
                // Adopt the server's World Content catalog setting: if the server has no catalog,
                // OnWorldContentHandshake leaves local content packages unnegotiated instead of blocking join.
                _acceptedNativeGrants = null;
                WorldId = ack.WorldId;
                _lastKnownTemplateSha = ack.TemplateSha256 ?? "";
                // The server waits for TemplateRequest after the final ack. Verify the cache
                // there once, against the SHA and size it confirms for this session.
                _helloSendLocalTick = _clock != null ? _clock.LocalTick : 0L;

                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(
                    Protocol.Version,
                    ack.WorldId,
                    _identity.PublicKey,
                    _secure.Transcript);
                byte[] sig = IdentityCrypto.Sign(_identity.PrivateKey, hash);

                byte requestedMode = BuildBaseHelloMode(
                    BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(DedicatedManifestMeta.EncounterGuid),
                    BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(DedicatedManifestMeta.HooksGuid));
                if (Plugin.Cfg != null && Plugin.Cfg.RenderOnlyHorizon.Value &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.HorizonVisual) != 0u)
                    requestedMode |= HelloExtMsg.ModeFlagHorizonVisual;
                if (CrestPhaseMath.CanUseExtendedPrewarm(Plugin.Cfg?.CrestExtendedPrewarm.Value == true,
                    (ack.ServerFlags & (uint)HelloExtServerFlags.CrestVisualPrewarm) != 0u, CrestWaveClockPatches.Installed))
                    requestedMode |= HelloExtMsg.ModeFlagCrestVisual;
                bool worldContent = (ack.ServerFlags & (uint)HelloExtServerFlags.WorldContent) != 0u;
                if (worldContent)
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
                _offeredLargeWorldBootstrap = (ack.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0;
                _offeredAtomicMissionOffice = (ack.EffectiveModFeatures & HelloExtMsg.AtomicMissionOfficeOffer) != 0;
                _offeredLegacyRefitReceipts=HelloExtMsg.HasLegacyRefitReceipts(ack.EffectiveModFeatures);
                _offeredScopedItemStreams = ack.ScopedItemStreamsV1;
                _offeredWorldContentScrollPresentation = ack.OffersWorldContentScrollPresentation;
                _offeredAdminWorkbenchV1 = ack.AdminWorkbenchV1;
                _offeredAdminQuarantine = ack.AdminWorkbenchV1 && ack.AdminQuarantineV1;
                if (ack.AtomicStarterSetV1) coreFeatures |= HelloExtClientFeatures.AtomicStarterSetV1;
                if (_offeredScopedItemStreams) coreFeatures |= HelloExtClientFeatures.ScopedItemStreamsV1;
                string caulkCatalog = ack.DedicatedCaulkV1 && BoatDamagePatches.DedicatedCaulkReady ? NativeSailwindBuild.CaulkCatalogIdentity : "";
                if (caulkCatalog.Length != 0) coreFeatures |= HelloExtClientFeatures.DedicatedCaulkV1;
                // Older protocol-143 challenges without the SCF1 extension
                // still receive their original featureless response.
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.CrewPreparedMissionDelivery) != 0)
                    coreFeatures |= HelloExtClientFeatures.MissionPortPolicy | HelloExtClientFeatures.CanonicalMissionAcceptV1;
                bool nativeMissionScene = NativeSailwindBuild.Supports(SailwindBuildCapability.VanillaMissionScene);
                if (!ShipyardOrderWire.MatchesLeaseCapability(ack.AtomicNativeShipyardV1,
                    (ack.ServerFlags & (uint)HelloExtServerFlags.ScopedAuthorityV1) != 0, ack.NativeShipyardLeaseContinuity))
                {
                    EndLink("native-shipyard-lease-mismatch", "Update the Dedicated server to use scoped shipyard checkout safely.");
                    return;
                }
                if (ack.AtomicNativeShipyardV1)
                {
                    if (Application.version != SailwindCoop.WorldServer.NativeShipyard104.GameVersion ||
                        !nativeMissionScene || !ShipyardSync.AtomicShipyardHooksReady || ShipyardExpansionRig.Present)
                    {
                        EndLink("native-shipyard-build-mismatch", "This world requires the verified vanilla Sailwind 1.0.4 shipyard adapter.");
                        return;
                    }
                    coreFeatures |= HelloExtClientFeatures.AtomicNativeShipyardV1;
                    _offeredAtomicNativeShipyard = true;
                    _offeredNativeShipyardLeaseContinuity = ack.NativeShipyardLeaseContinuity;
                }
                string nativeRescueGame = "", nativeRescueScene = "";
                // A server advertises the independent adapter only after opt-in.
                _offeredHandTransfers = (ack.ServerFlags & (uint)HelloExtServerFlags.ExactMoneyOffers) != 0;
                if (_offeredHandTransfers) coreFeatures |= HelloExtClientFeatures.HandTransfersV1;
                // Dedicated sends dock identity and length explicitly. Each client must
                // be able to project that state into its own verified native layout.
                if (NativeSailwindBuild.MooringLayout == NativeMooringLayout.Unsupported)
                {
                    EndLink("native-mooring-build-mismatch", "The installed game has an unsupported mooring save layout.");
                    return;
                }
                _offeredNativeDomains = ack.NativeDomainContracts;
                if (!_offeredNativeDomains && !SailwindBuildProfile.AcceptsNative(Application.version, NativeDomainContract.None,
                    SailwindBuildCapability.NativeConsumptionV1))
                {
                    EndLink("native-contract-server-update", "Update the Dedicated server to negotiate this game's native adapters.");
                    return;
                }
                _offeredNativeConsumption = ack.NativeConsumptionV1 && NativeConsumptionPatches.Ready &&
                    NativeSailwindBuild.Supports(SailwindBuildCapability.NativeConsumptionV1);
                if (ack.NativeConsumptionV1 && !_offeredNativeConsumption)
                {
                    EndLink("native-consume-build-mismatch", "The installed game does not match the required food/drink adapter.");
                    return;
                }
                if (_offeredNativeConsumption) coreFeatures |= HelloExtClientFeatures.NativeConsumptionV1;
                _offeredCompleteNativeConsumption = ack.CompleteNativeConsumption && _offeredNativeConsumption &&
                    NativeConsumptionPatches.SpecialReady && NativeConsumptionPatches.SoupReady;
                if (ack.AtomicNativeWaterV1 && !ack.HasCurrentNativeWaterContract)
                {
                    EndLink("native-water-receipt-mismatch", "The Dedicated server must be updated to match this SailwindCoop client (water transfer adapter).");
                    return;
                }
                if (!_offeredCompleteNativeConsumption || !ack.DeckCharts || !ack.HasCurrentNativeWaterContract ||
                    !ack.ScopedItemStreamsV1 || !HasRequiredDedicatedProfileFlags(ack.ServerFlags))
                {
                    EndLink("dedicated-world-profile-mismatch", "This Co-op build requires a current Dedicated server and compatible food, water and public chart adapters.");
                    return;
                }
                bool serverNeedsNativeRescue = ack.NativeRescueV2;
                _offeredNativeRescue = serverNeedsNativeRescue && TryGetNativeRescueGameIdentity(out nativeRescueGame, out nativeRescueScene);
                if (serverNeedsNativeRescue && !_offeredNativeRescue)
                {
                    EndLink("native-rescue-build-mismatch", "This world requires a verified vanilla game build and recovery adapter.");
                    return;
                }
                if (_offeredNativeRescue) coreFeatures |= HelloExtClientFeatures.NativeRescueV2;
                _offeredNativeShelfCheckout = ack.NativeShelfCheckoutV1;
                if (_offeredNativeShelfCheckout)
                {
                    if (Application.version != "1.0.4" || !ShopPatches.NativeShelfCheckoutReady ||
                        !NativeSailwindBuild.Supports(SailwindBuildCapability.VanillaMissionScene) ||
                        EconomyOverhaulCompat.Present || BetterTradeBookCompat.Present ||
                        NativeShelfCheckoutWire.HasConflictingMods(GetLocalCapabilities()))
                    {
                        EndLink("native-shelf-build-mismatch", "This world requires verified Sailwind 1.0.4 native shelf checkout and unmodified vanilla shop rules.");
                        return;
                    }
                    coreFeatures |= HelloExtClientFeatures.NativeShelfCheckoutV1;
                }
                RequiresNativeOnsen = ack.NativeOnsenPurchaseV1;
                DeckCharts = ack.DeckCharts && ChartPatches.DeckEditReady && NativeSailwindBuild.Supports(SailwindBuildCapability.DeckCharts);
                if (ack.DeckCharts && !DeckCharts) { EndLink("chart-build-mismatch", "This world requires a compatible public deck chart adapter."); return; }
                RequiresAtomicNativeWater = ack.AtomicNativeWaterV1;
                if (RequiresAtomicNativeWater && (!ItemOperationPatches.NativeWaterInterceptionReady ||
                    !NativeSailwindBuild.Supports(SailwindBuildCapability.NativeWater)))
                {
                    EndLink("native-water-hook-mismatch", "Native water capture is not available in this game build.");
                    return;
                }
                if (RequiresAtomicNativeWater) coreFeatures |= HelloExtClientFeatures.AtomicNativeWaterV1;
                string onsenGame = "", onsenScene = "";
                if (RequiresNativeOnsen)
                {
                    if (!SleepPatches.NativeOnsenGuardReady || !NativeSailwindBuild.TryOnsenIdentity(out onsenGame, out onsenScene))
                    {
                        EndLink("native-onsen-build-mismatch", "This world requires verified Sailwind 1.0.4 hot springs support.");
                        return;
                    }
                    coreFeatures |= HelloExtClientFeatures.NativeOnsenPurchaseV1;
                }
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.ExactMoneyOffers) != 0)
                    coreFeatures |= HelloExtClientFeatures.ExactMoneyOffers;
                if ((requestedMode & HelloExtMsg.ModeFlagCrestVisual) != 0 &&
                    (ack.ServerFlags & (uint)HelloExtServerFlags.CrestAtomicFollowerClock) != 0)
                    coreFeatures |= HelloExtClientFeatures.CrestAtomicFollowerClock;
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
                        nativeMissionScene && !WorldContentCompat.HasBetterPorts)
                    {
                        coreFeatures |= HelloExtClientFeatures.CrewPreparedMissionDelivery;
                        // Keeping a legacy native scene is the exception, not
                        // ownership of the process. A cold owner join uses the
                        // same dedicated cursor and history as every other join.
                        if (!SkipDiskStageForLocalHost) coreFeatures |= HelloExtClientFeatures.PreparedMissionHistory;
                        if ((ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0)
                            coreFeatures |= HelloExtClientFeatures.ReleasedMissionDelivery;
                    }
                }
                if (fees) coreFeatures |= HelloExtClientFeatures.AuthoritativeCargoCarrierFees;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.DeckHandoverFence) != 0)
                    coreFeatures |= HelloExtClientFeatures.DeckHandoverFence;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.ScopedAuthorityV1) != 0)
                {
                    coreFeatures |= HelloExtClientFeatures.ScopedAuthorityV1;
                    _nativeLampAdvertised = NativeLampClientQualification.CanAdvertise;
                    if (_nativeLampAdvertised) coreFeatures |= HelloExtClientFeatures.NativeLampSocketsV1;
                    if (_nativeLampAdvertised && NativeWallAdapterReady) coreFeatures |= HelloExtClientFeatures.NativeWallsV1;
                }
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.BubbleModProducers) != 0)
                    coreFeatures |= HelloExtClientFeatures.BubbleModProducers;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.AtomicCargoCredit) != 0 && MissionPatches.CreditMissionFenceReady)
                    coreFeatures |= HelloExtClientFeatures.CreditNativeMissionFence;
                if ((ack.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionReputationFence) != 0 && nativeMissionScene)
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
                _offeredNativeModRows = NativeContentAdmission.SelectRegistrationsForWorldContent(
                    SailwindCoop.ModApi.ModApiRuntime.BuildHandshakeRecords(), worldContent);
                var login = new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = requestedMode,
                    CoreFeatures = coreFeatures,
                    LargeWorldBootstrap = _offeredLargeWorldBootstrap,
                    DeckCharts = DeckCharts,
                    CompleteNativeConsumption = _offeredCompleteNativeConsumption,
                    NativeWaterReceiptV3 = RequiresAtomicNativeWater,
                    StampedBoatState = SupportsStampedBoatState = ack.StampedBoatState,
                    WorldContentScrollPresentation = _offeredWorldContentScrollPresentation,
                    AdminWorkbenchV1 = _offeredAdminWorkbenchV1,
                    AdminQuarantineV1 = _offeredAdminQuarantine,
                    NativeDomains = ack.NativeDomainContracts ?
                        ((_offeredCompleteNativeConsumption ? NativeDomainContract.Meals : 0) |
                        (RequiresAtomicNativeWater ? NativeDomainContract.Water : 0) |
                        (DeckCharts ? NativeDomainContract.Charts : 0) |
                        (nativeMissionScene ? NativeDomainContract.Freight : 0)) : NativeDomainContract.None,
                    EoMarketSettings = marketSettings,
                    CarrierGameAssembly = carrierGame, CarrierEoAssembly = carrierEo, CarrierEoSettings = carrierSettings,
                    NativeRescueGameAssembly = nativeRescueGame, NativeRescueSceneDigest = nativeRescueScene,
                    NativeOnsenGameAssembly = onsenGame, NativeOnsenSceneDigest = onsenScene,
                    NativeCaulkCatalogDigest = caulkCatalog,
                    WorldId = ack.WorldId,
                    PlayerName = _playerName,
                    Avatar = _avatar,
                    IdentityPubKey = _identity.PublicKey,
                    AuthSignature = sig,
                    Passcode = _passcode,
                    Capabilities = NativeContentAdmission.OfferCatalog(GetLocalCapabilities(), _offeredNativeModRows, ack.EffectiveModFeatures),
                    ClientModApis = _offeredNativeModRows,
                    GameBuild = Application.version ?? "",
                    SupportsInteractiveSpawn = true,
                    CargoProviderAssembly = cargoAssembly,
                    CargoProviderSettings = cargoSettings,
                };
                try
                {
                    login.ClientPrefabGroups = ClientPrefabScanner.Scan();
                    RememberPrefabInventory(login.ClientPrefabGroups);
                    PrefabInventoryWire.Write(new LiteNetLib.Utils.NetDataWriter(), login.ClientPrefabGroups);
                }
                catch (Exception ex)
                {
                    EndLink("item-inventory", "Cannot check installed item mods. " + ex.Message);
                    return;
                }
                // The unauthenticated receive path has a byte budget. Never silently omit the last plugins.
                if (login.Capabilities.Length > HelloExtMsg.MaxCapabilities ||
                    Protocol.Write(login).Length - 1 > BubbleWire.MaxEnvelopeBytes)
                {
                    EndLink("login-too-large", "Your mod inventory and profile exceed the server login packet size.");
                    return;
                }
                Send(login, DeliveryMethod.ReliableOrdered);
                return;
            }

            if (ack.Mode != 1 || ack.WorldEpoch == 0UL)
            {
                LastError = "Dedicated server returned an invalid world epoch.";
                EndLink("invalid-world-epoch", LastError);
                return;
            }
            try
            {
                if (_offeredInventory == null || !PrefabInventoryBuilder.Matches(_offeredInventory, ClientPrefabScanner.Scan()))
                {
                    EndLink("item-inventory-changed", "Item mods changed while connecting. Reconnect to verify the new items.");
                    return;
                }
            }
            catch (Exception ex)
            {
                EndLink("item-inventory", "Cannot recheck installed item mods. " + ex.Message);
                return;
            }
            if (!NativeContentAdmission.ConfirmGrant(_offeredNativeModRows, SailwindCoop.ModApi.ModApiRuntime.BuildHandshakeRecords(),
                ack.EffectiveModApis, out string catalogError))
            {
                EndLink("native-content-admission-mismatch", catalogError);
                return;
            }
            if (!_offeredCompleteNativeConsumption || !ack.CompleteNativeConsumption || !ack.NativeConsumptionV1 ||
                !ack.HandTransfersV1 || !ack.ScopedItemStreamsV1 || !HasRequiredDedicatedProfileFlags(ack.ServerFlags))
            {
                EndLink("dedicated-world-grant-mismatch", "The server did not grant the required Dedicated gameplay capabilities.");
                return;
            }
            if (((ack.EffectiveModFeatures & HelloExtMsg.LargeWorldOffer) != 0) != _offeredLargeWorldBootstrap)
            {
                EndLink("large-bootstrap-grant-mismatch", "World snapshot limits changed during join. Reconnect to the server.");
                return;
            }
            if (!ack.MatchesScrollPresentationGrant(_offeredWorldContentScrollPresentation))
            {
                EndLink("scroll-presentation-grant-mismatch", "Scroll presentation support changed during join.");
                return;
            }
            if (ack.NativeDomainContracts != _offeredNativeDomains) { EndLink("native-contract-grant-mismatch", "Native adapter negotiation changed during join."); return; }
            if (ack.DeckCharts != DeckCharts) { EndLink("chart-grant-mismatch", "Chart support changed during join."); return; }
            if (ack.AtomicNativeWaterV1 != RequiresAtomicNativeWater ||
                ack.NativeWaterReceiptV3 != RequiresAtomicNativeWater)
            {
                EndLink("native-water-grant-mismatch", "The server changed its native water requirements during join.");
                return;
            }
            if (ack.NativeShelfCheckoutV1 != _offeredNativeShelfCheckout)
            {
                EndLink("native-shelf-grant-mismatch", "The server changed its native shelf checkout requirements during join.");
                return;
            }
            SupportsNativeShelfCheckout = ack.NativeShelfCheckoutV1;
            if (ack.NativeOnsenPurchaseV1 != RequiresNativeOnsen)
            {
                EndLink("native-onsen-grant-mismatch", "The server changed its hot springs compatibility requirements during join.");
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
                    EndLink("fast-reconnect-world-reset", "The server world was reset. Reloading to rejoin.",
                        DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                    return;
                }
                if (!string.Equals(WorldId, InPlaceExpectedWorldId, StringComparison.Ordinal) ||
                    PlayerId != InPlaceExpectedPlayerId ||
                    !FastReconnectPolicy.DedicatedTemplateMatches(_inPlaceExpectedTemplateSha, ack.TemplateSha256))
                {
                    EndLink("fast-reconnect-baseline-mismatch", "Dedicated server world, template, or identity changed. Reloading to rejoin.",
                        DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                    return;
                }
            }
            _clock?.OnReply(_helloSendLocalTick, ack.ServerTick);
            ServerTick = _clock != null ? _clock.ServerTick : ack.ServerTick;
            SupportsVanillaExchange = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaExchange) != 0;
            SupportsExactMoneyOffers = (ack.ServerFlags & (uint)HelloExtServerFlags.ExactMoneyOffers) != 0;
            SupportsHandTransfers = _offeredHandTransfers && SupportsExactMoneyOffers && ack.HandTransfersV1;
            SupportsScopedItemStreams = _offeredScopedItemStreams && ack.ScopedItemStreamsV1;
            SupportsWorldContentScrollPresentation = _offeredWorldContentScrollPresentation && ack.WorldContentScrollPresentation;
            SupportsAdminWorkbenchV1 = _offeredAdminWorkbenchV1 && ack.AdminWorkbenchV1;
            SupportsAdminQuarantine = SupportsAdminWorkbenchV1 && _offeredAdminQuarantine && ack.AdminQuarantineV1;
            SupportsAtomicStarterSet = ack.AtomicStarterSetV1;
            if (ack.NativeConsumptionV1 != _offeredNativeConsumption)
            {
                EndLink("native-consume-negotiation-changed", "The consumption capability changed during join.");
                return;
            }
            SupportsNativeConsumption = _offeredNativeConsumption;
            _preparedMissionPortMask = ack.PreparedMissionPortMask;
            bool verifiedMissionScene = NativeSailwindBuild.Supports(SailwindBuildCapability.VanillaMissionScene);
            SupportsCrewPreparedMissionDelivery = verifiedMissionScene && !WorldContentCompat.HasBetterPorts &&
                MissionPatches.CreditMissionFenceReady &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.CrewPreparedMissionDelivery) != 0;
            SupportsReleasedMissionDelivery = SupportsCrewPreparedMissionDelivery &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.ReleasedMissionDelivery) != 0;
            _supportsPreparedMissionHistory = SupportsCrewPreparedMissionDelivery && ack.PreparedMissionHistory &&
                !SkipDiskStageForLocalHost;
            NoMissionDeadline = (ack.ServerFlags & (uint)HelloExtServerFlags.NoMissionDeadline) != 0;
            SupportsPreparedMissionReputationFence = verifiedMissionScene &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.PreparedMissionReputationFence) != 0;
            SupportsBoundMissionCargo = MissionPatches.BoundFreightReady && SupportsCrewPreparedMissionDelivery &&
                SupportsPreparedMissionReputationFence && (ack.ServerFlags & (uint)HelloExtServerFlags.BoundMissionCargo) != 0;
            SupportsCanonicalMissionAcceptV1 = SupportsBoundMissionCargo && ack.CanonicalMissionAcceptV1;
            if (ack.AtomicNativeShipyardV1 != _offeredAtomicNativeShipyard ||
                ack.NativeShipyardLeaseContinuity != _offeredNativeShipyardLeaseContinuity ||
                !ShipyardOrderWire.MatchesLeaseCapability(ack.AtomicNativeShipyardV1,
                    (ack.ServerFlags & (uint)HelloExtServerFlags.ScopedAuthorityV1) != 0, ack.NativeShipyardLeaseContinuity))
            {
                EndLink("native-shipyard-admission-mismatch", "The server did not confirm the requested shipyard checkout mode.");
                return;
            }
            SupportsAtomicNativeShipyard = ack.AtomicNativeShipyardV1;
            SupportsLegacyRefitReceipts=_offeredLegacyRefitReceipts && HelloExtMsg.HasLegacyRefitReceipts(ack.EffectiveModFeatures);
            _nativeShipyardLeaseContinuity = ack.NativeShipyardLeaseContinuity;
            SupportsDedicatedCaulk = BoatDamagePatches.DedicatedCaulkReady && ack.DedicatedCaulkV1 &&
                NativeSailwindBuild.CaulkCatalogIdentity.Length != 0;
            SupportsVanillaWarehouseCheckout = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseCheckout) != 0;
            SupportsVanillaWarehouseStockFence = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseStockFence) != 0;
            SupportsTradeBookQuotes = (ack.ServerFlags & (uint)HelloExtServerFlags.TradeBookQuotes) != 0;
            SupportsShelfReservations = (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaShelfReservations) != 0;
            SupportsDeckHandoverFence = (ack.ServerFlags & (uint)HelloExtServerFlags.DeckHandoverFence) != 0;
            SupportsNativeRescueV2 = ack.NativeRescueV2;
            if (SupportsNativeRescueV2 != _offeredNativeRescue)
            {
                EndLink("native-rescue-negotiation-changed", "Recovery capability changed during join.");
                return;
            }
            SupportsScopedAuthorityV1 = (ack.ServerFlags & (uint)HelloExtServerFlags.ScopedAuthorityV1) != 0;
            if (SupportsScopedAuthorityV1 && !SupportsDeckHandoverFence)
            {
                EndLink("invalid-scoped-capabilities", "The server did not negotiate the required simulation fence.");
                return;
            }
            if (InPlaceReconnectMode && !SupportsScopedAuthorityV1 && _lastScopedRun != Guid.Empty)
            {
                EndLink("scoped-mode-changed", "The server authority mode changed. Reloading to rejoin.",
                    DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                return;
            }
            _characterOnDisconnect = (ack.ServerFlags & (uint)HelloExtServerFlags.CharacterOnDisconnect) != 0;
            SupportsBubbleModProducers = (ack.ServerFlags & (uint)HelloExtServerFlags.BubbleModProducers) != 0;
            SupportsStampedNpcBoats = (ack.ServerFlags & (uint)HelloExtServerFlags.StampedNpcBoats) != 0;
            SupportsCrestVisual = CrestPhaseMath.CanUseExtendedPrewarm(Plugin.Cfg?.CrestExtendedPrewarm.Value == true,
                (ack.ServerFlags & (uint)HelloExtServerFlags.CrestVisualPrewarm) != 0u, CrestWaveClockPatches.Installed);
            SupportsCrestAtomicFollowerClock = SupportsCrestVisual &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.CrestAtomicFollowerClock) != 0u;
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
            ApplyWorldServerModGrant(ack);
            ServerPublicEndpoint = ack.PublicEndpoint ?? "";
            _lastKnownTemplateSha = ack.TemplateSha256 ?? "";

            _acceptedNativeGrants = ack.EffectiveModApis;
            Bootstrap.OnHelloExtAck(ack, Send);
            if (StopOnTransferError()) return;
            CoopBehaviour.Instance?.Items?.SetWorldSnapshotItemBudget(_offeredLargeWorldBootstrap);
            SailwindCoop.ModApi.ModApiRuntime.OnWorldContentHandshake(ack.EffectiveModApis, ack.ServerFlags);
            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedHandshakeAck(ack.EffectiveModApis, AssignedNetId, PlayerId);
            Telemetry.MarkHandshakeAck(JoinTicket);
            State = Bootstrap.TemplateReady ? DedicatedClientState.LoadingBootstrap : DedicatedClientState.FetchingTemplate;

            Send(new TimeSyncMsg
            {
                IsReply = false,
                ClientSendTick = _clock != null ? _clock.LocalTick : 0L,
            }, DeliveryMethod.Unreliable);

            ArmSteamInvite();
        }

        private void ApplyWorldServerModGrant(HelloExtAckMsg grant)
        {
            EffectiveModFeatures = (ModFeatures)(grant.EffectiveModFeatures & ~(HelloExtMsg.LargeWorldOffer | HelloExtMsg.LegacyRefitReceiptOffer));
            if ((grant.ServerFlags & (uint)HelloExtServerFlags.EoMarketSettings) == 0)
                EffectiveModFeatures &= ~ModFeatures.EoMarketContinuation124;
        }

        private void HandleJoinBootstrapEnd(JoinBootstrapEndMsg jbEnd)
        {
            if (SupportsScopedAuthorityV1 &&
                (!_scopedJoin.IsValid || jbEnd.SessionId != _scopedJoin.Session || jbEnd.BaselineTick != _scopedJoin.Tick))
            {
                EndLink("scoped-bootstrap-mismatch", "The server bootstrap did not match its advertised scope.");
                return;
            }
            if (!Bootstrap.TemplateReady)
            {
                LastError = "Dedicated server finished world bootstrap before template was ready.";
                EndLink("bootstrap-without-template", LastError);
                return;
            }
            if (InPlaceReconnectMode && (!GameState.playing || GameState.currentlyLoading ||
                GameState.currentShipyard != null || GameState.recovering ||
                !FastReconnectPolicy.IsOfflineWindowOpen(Time.realtimeSinceStartup - _inPlaceDisconnectedAt)))
            {
                EndLink("fast-reconnect-unsafe-state", "The loaded scene is no longer eligible for fast reconnect. Reloading the world.",
                    DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: true);
                return;
            }
            if (!Bootstrap.OnJoinBootstrapEnd(jbEnd, _coopSlot, Send, SkipDiskStageForLocalHost || InPlaceReconnectMode))
            {
                LastError = string.IsNullOrEmpty(Bootstrap.LastError) ? "Failed to initialize dedicated world bootstrap." : Bootstrap.LastError;
                EndLink("bootstrap-failed", LastError);
                return;
            }
            Telemetry.MarkBootstrapReady(JoinTicket);

            try
            {
                // Install once before catch-up, including embedded hosts that skip disk staging.
                if (Bootstrap.LastBootstrap != null)
                {
                    // Retained Unity objects outlive the session's door targets. Do this before
                    // either catch-up path, including a subsequent scoped JoinRefresh.
                    if (SkipDiskStageForLocalHost || InPlaceReconnectMode)
                        CoopBehaviour.Instance?.HouseDoors?.ResetRetainedCabins();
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
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Dedicated] Initial world projection failed: " + e);
                EndLink("bootstrap-projection-failed", "Could not apply the dedicated world bootstrap.",
                    preserveHouseScene: InPlaceReconnectMode);
                return;
            }
            State = DedicatedClientState.WaitingCatchUp;
            _joinAttempt.AwaitSpawnGrant(SupportsScopedAuthorityV1);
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
            if (AdminWorkbenchWire.IsSubtype(adminReply.SubType)) return; // only direct authenticated typed lane
            if (adminReply.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1)
            {
                ReceiveNativeOnsenReply(adminReply);
                return;
            }
            if (adminReply.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1)
            {
                MissionSync.Instance?.ReceiveCanonicalMissionAcceptReceipt(adminReply);
                return;
            }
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
                if (payload != null && (payload.Length == 12 || payload.Length == 20))
                {
                    if (payload.Length == 20 && (!SupportsAdminWorkbenchV1 || !SessionGateway.IsGameplayConnected() ||
                        !AdminEnvironmentWire.MatchesScopedStorm(payload, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch,
                            _authority.HasBubbleAssignment && _authority.IsBubbleLeader))) return;
                    // Legacy 12-byte requests retain their original compatibility path.
                    Vector3 pos = new Vector3(
                        BitConverter.ToSingle(payload, 0),
                        BitConverter.ToSingle(payload, 4),
                        BitConverter.ToSingle(payload, 8));
                    if (!float.IsNaN(pos.x) && !float.IsInfinity(pos.x) &&
                        !float.IsNaN(pos.y) && !float.IsInfinity(pos.y) &&
                        !float.IsNaN(pos.z) && !float.IsInfinity(pos.z))
                    {
                        if (WeatherStormSync.ForceStormAtRealPosition(pos))
                            Plugin.Logger?.LogInfo("[Dedicated] Admin debug storm applied.");
                        else
                            Plugin.Logger?.LogInfo("[Dedicated] Admin debug storm could not be applied locally.");
                    }
                }
                return;
            }
            string replyText = adminReply.Payload != null && adminReply.Payload.Length > 0
                ? Encoding.UTF8.GetString(adminReply.Payload)
                : "";
            var type = (WorldAdminSubType)adminReply.SubType;
            if (type == WorldAdminSubType.CommandResult) AdminReplies.CompleteCommand(replyText, Time.unscaledTime);
            PresentAdminReply(type, replyText);
        }

        internal void RecordCanonicalPauseReply(string replyText) =>
            PresentAdminReply(WorldAdminSubType.CommandResult, replyText);

        private void PresentAdminReply(WorldAdminSubType type, string replyText)
        {
            LastAdminCommandResult = replyText;
            LastAdminResultVersion++;
            if (type == WorldAdminSubType.CommandResult) AdminReplies.Record(replyText);
            Plugin.Logger?.LogInfo("[Dedicated] Admin (" + type + "): " + replyText);
            OnAdminCommandResult?.Invoke(replyText);
        }

        private void HandleGameplayOrCatchUpFallback(MsgType type, INetMessage msg, NetPeer peer)
        {
            if ((State == DedicatedClientState.LoadingBootstrap ||
                 State == DedicatedClientState.WaitingCatchUp) &&
                (IsNativeConsumptionItem(msg) ||
                 ServerModCompatCoordinator.IsHandledMsgType(type) ||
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
                    EndLink("catch-up-overflow", LastError);
                }
                return;
            }
            if (msg is ShopResultMsg result)
            {
                if (SupportsShelfReservations && ReferenceEquals(peer, _serverPeer)) ReceiveShelfGrant(result);
                return;
            }
            // Protocol 161: EnvState and WavePhases always arrive stamped in RelayStampedEnvelope.
            // Never accept an unscoped sample delayed behind a BubbleAssign on another channel.
            if (CrestWaveRouting.IsLegacyStream(type))
                return;
            if (_authority.HasBubbleAssignment && !IsAcceptedBubblePeerMessage(msg))
                return;
            if (msg is SpawnObjectMsg sp && sp.Kind == (byte)NetObjKind.Item && sp.InstanceId > 0)
            {
                bool lureGrant = BetterFishingSwapLureClient.IsReservedPrivateGrant(sp, AssignedNetId);
                bool explicitRestore = sp.IsSnapshot && sp.IsBaselineItem && !lureGrant;
                if (!ItemLedger.TryAcceptSnapshot((uint)sp.InstanceId, sp.Revision, sp.BoatIndex, (uint)Math.Max(0, sp.CrateId), sp.IsBaselineItem, explicitRestore: explicitRestore) &&
                    (explicitRestore || lureGrant))
                    return;
            }
            else if (msg is DespawnObjectMsg dso && dso.Kind == (byte)NetObjKind.Item && dso.InstanceId > 0)
                ItemLedger.MarkTombstone((uint)dso.InstanceId);
            OnGameMessage?.Invoke(type, msg, peer);
        }
    }
}
