using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private int _gateExpiries, _oversizedPackets;

        internal void DispatchDedicatedMessage(MsgType type, INetMessage msg, LiteNetLib.NetPeer fromPeer) =>
            OnGameMessage(type, msg, fromPeer);

        internal bool IsCurrentDedicatedDispatch(LiteNetLib.NetPeer peer)
        {
            var client = Dedicated;
            return client != null && client.IsActive && client.IsServerPeer(peer);
        }

        // The authoritative pause snapshot is independent of the Unity clock projection.
        private bool TryReceiveWorldPause(PauseStateMsg state, LiteNetLib.NetPeer fromPeer)
        {
            if (!HasLivePauseWorld || !Dedicated.IsServerPeer(fromPeer) ||
                !SessionGateway.IsServerPushInDedicated(fromPeer)) return false;
            HostPause.OnState(state);
            return true;
        }

        private void OnGameMessage(MsgType type, INetMessage msg, LiteNetLib.NetPeer fromPeer)
        {
            // Both the live callback and shipyard replay carry the original WorldServer peer.
            // Check it before any projection; a previous connection or retained scene is not a route.
            if (!IsCurrentDedicatedDispatch(fromPeer)) return;
            // On replay, the object still holds its original envelope, not today's sender or epoch.
            if (msg is AnchorStateMsg anchorState && !Dedicated.IsCurrentAnchorWriter(anchorState)) return;
            if (msg is AnchorRequestMsg && !Dedicated.Bubbles.HasMember(SessionGateway.SenderNetId())) return;

            if (type == MsgType.PauseState)
            {
                var state = (PauseStateMsg)msg;
                if (TryReceiveWorldPause(state, fromPeer)) Env.OnPauseState(state);
                return;
            }
            // A warm rejoin stays provisional until its own verified catch-up replay.
            if (ClientAwaitingWorldSync && !Dedicated.IsApplyingJoinCatchUp(fromPeer))
            {
                switch (type)
                {
                    case MsgType.AvatarChange:
                        HandleAvatarChange((AvatarChangeMsg)msg, fromPeer);
                        return;
                    case MsgType.ModStateDelta:
                    case MsgType.ModStateBaseline:
                        SailwindCoop.ModApi.ModApiRuntime.HandleWireMessage(type, msg, fromPeer);
                        return;
                    case MsgType.OperationReceipt:
                        SailwindCoop.ModApi.ModApiRuntime.OnOperationReceipt((OperationReceiptMsg)msg);
                        return;
                    default:
                        return;
                }
            }
            if (type == MsgType.VoiceData)
            {
                Voice?.OnRemoteVoice((VoiceDataMsg)msg, fromPeer);
                return;
            }
            if (type == MsgType.RadioAudio)
            {
                RadioCompat.OnAudio((RadioAudioMsg)msg, fromPeer);
                return;
            }
            if (SailwindCoop.ModApi.ModApiRuntime.HandleWireMessage(type, msg, fromPeer))
                return;
            if (type == MsgType.OperationReceipt)
            {
                if(IsDedicatedPlaying && IsCurrentDedicatedDispatch(fromPeer) && SessionGateway.IsServerPushInDedicated(fromPeer))
                    WalletSync.Instance?.ObserveNativeBookReceipt((OperationReceiptMsg)msg);
                SailwindCoop.ModApi.ModApiRuntime.OnOperationReceipt((OperationReceiptMsg)msg);
                return;
            }
            // A cancellation is addressed to the exact live assignment; never replay it out of the refit queue.
            if (type == MsgType.MooringCarryCancel)
            {
                Mooring?.OnCarryCancel((MooringCarryCancelMsg)msg, fromPeer);
                return;
            }
            // A live 1.0.3 Moor refers to a particular authenticated remote hand, not a future refit.
            if (SessionGateway.IsDedicatedPlaying && MooringCarryPatches.UsesVerifiedNativeThrow &&
                msg is MooringRequestMsg nativeMoor && nativeMoor.Kind == MooringKind.Moor)
            {
                Mooring?.OnMooringRequest(nativeMoor, fromPeer);
                return;
            }
            Items.BeforeReceive(type, msg);
            if (Shipyard.Defer(type, msg, fromPeer)) return;
            switch (type)
            {
                case MsgType.CrewNote:
                    CrewMusic.Receive((CrewNoteMsg)msg, fromPeer); break;
                case MsgType.HookAttachment:
                    HooksHangMoreCompat.OnRemoteAttachment((HookAttachmentMsg)msg, fromPeer); break;
                case MsgType.SailDamage:
                    SailDamageCompat.OnRemote((SailDamageMsg)msg, fromPeer); break;
                case MsgType.PetState:
                case MsgType.PetRequest:
                    FurstMateCompat.Receive((PetMessage)msg, fromPeer); break;
                case MsgType.PostalBoardRequest:
                    PostalExpansionCompat.OnBoardRequest((PostalBoardRequestMsg)msg); break;
                case MsgType.PostalBoard:
                    PostalExpansionCompat.OnBoard((PostalBoardMsg)msg); break;
                case MsgType.ClotheslineRequest:
                    ClotheslineCompat.OnRequest((ClotheslineRequestMsg)msg, fromPeer); break;
                case MsgType.ClotheslineState:
                    ClotheslineCompat.OnState((ClotheslineStateMsg)msg); break;
                case MsgType.BetterPortsDock:
                    BetterPortsDockSync.OnRemote((BetterPortsDockMsg)msg); break;
                case MsgType.OvenDoorRequest:
                    BetterStovesDoorCompat.OnRequest((OvenDoorRequestMsg)msg, fromPeer); break;
                case MsgType.VittlesAction:
                    VittlesCompat.OnAction((VittlesActionMsg)msg); break;
                case MsgType.VittlesPourRequest:
                    BetterStovesCompat.OnVittlesPour((VittlesPourRequestMsg)msg, fromPeer); break;
                case MsgType.SoupMugState:
                    BetterStovesCompat.OnRemote((SoupMugStateMsg)msg, fromPeer); break;
                case MsgType.BoatColorState:
                    BoatColorsCompat.OnRemote((BoatColorStateMsg)msg, fromPeer); break;
                case MsgType.TarpState:
                    TentandPlankCompat.OnRemote((TarpStateMsg)msg, fromPeer); break;
                case MsgType.KeepsakeState:
                    SailorsKeepsakesCompat.OnRemote((KeepsakeStateMsg)msg, fromPeer); break;
                case MsgType.PlayerHomeState:
                    PlayerHomeCompat.OnRemote((PlayerHomeStateMsg)msg, fromPeer); break;
                case MsgType.FishingBoatState:
                    BetterNpcBoatsCompat.OnRemote((FishingBoatStateMsg)msg); break;
                case MsgType.EncounterState:
                    RandomEncountersCompat.OnRemote((EncounterStateMsg)msg); break;
                case MsgType.SeaLife:
                    SeaLifeCompat.Receive((SeaLifeMsg)msg); break;
                case MsgType.LeopardState:
                    LeopardCompat.OnRemote((LeopardStateMsg)msg, fromPeer); break;
                case MsgType.AlarmClockState:
                    AlarmClockCompat.OnRemote((AlarmClockStateMsg)msg, fromPeer); break;
                case MsgType.EconomicEventsState:
                    EconomicEventsCompat.OnRemote((EconomicEventsStateMsg)msg, fromPeer); break;
                case MsgType.ThrowingHookPull:
                    ThrowingHooksCompat.OnPull((ThrowingHookPullMsg)msg); break;
                case MsgType.SailPaint:
                    SailCustomizationCompat.Receive((SailPaintMsg)msg, fromPeer); break;
                case MsgType.RadioState:
                    RadioCompat.OnState((RadioStateMsg)msg, fromPeer); break;
                case MsgType.RadioRequest:
                    RadioCompat.OnRequest((RadioRequestMsg)msg, fromPeer); break;
                case MsgType.PaintingState:
                    CustomPaintingsCompat.OnState((PaintingStateMsg)msg, fromPeer); break;
                case MsgType.PaintingImageRequest:
                    CustomPaintingsCompat.OnImageRequest((PaintingImageRequestMsg)msg, fromPeer); break;
                case MsgType.PaintingImageChunk:
                    CustomPaintingsCompat.OnImageChunk((PaintingImageChunkMsg)msg, fromPeer); break;
                case MsgType.DiceState:
                case MsgType.DiceResult:
                case MsgType.DiceBaseline:
                case MsgType.DiceJournal:
                    Dice.Receive(msg, fromPeer); break;
                case MsgType.PlayerState:
                    Players.OnPlayerState((PlayerStateMsg)msg, fromPeer);
                    break;
                case MsgType.BoatState:
                    Boats.OnBoatState((BoatStateMsg)msg, fromPeer);
                    break;
                case MsgType.EnvState:
                    Env.OnEnvState((EnvStateMsg)msg, fromPeer);
                    break;
                case MsgType.ControlState:
                    Controls.OnControlState((ControlStateMsg)msg, fromPeer);
                    break;
                case MsgType.AnchorState:
                    // The exact writer was checked before deferral. Generation is
                    // checked only after the installed layout has caught up.
                    if (Dedicated.IsCurrentAnchorRoute((AnchorStateMsg)msg))
                        Anchor.OnAnchorState((AnchorStateMsg)msg, fromPeer);
                    break;
                case MsgType.AnchorRequest:
                    Anchor.OnAnchorRequest((AnchorRequestMsg)msg, fromPeer);
                    break;
                case MsgType.MooringState:
                    Mooring.OnMooringState((MooringStateMsg)msg, fromPeer);
                    break;
                case MsgType.BoatDamageState:
                    Damage.OnDamageState((BoatDamageStateMsg)msg, fromPeer);
                    break;
                case MsgType.MooringRequest:
                    Mooring.OnMooringRequest((MooringRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SteerRequest:
                    Controls.OnSteerRequest((SteerRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ControlRequest:
                    Controls.OnControlRequest((ControlRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ControlEvent:
                    Interactions.OnControlEvent((ControlEventMsg)msg, fromPeer);
                    break;
                case MsgType.HatchSnapshot:
                    Interactions.OnHatchSnapshot((HatchSnapshotMsg)msg, fromPeer);
                    break;
                case MsgType.PumpStroke:
                    Damage.OnPumpStroke((PumpStrokeMsg)msg, fromPeer);
                    break;
                case MsgType.DamageRequest:
                    Damage.OnDamageRequest((DamageRequestMsg)msg, fromPeer);
                    break;
                case MsgType.PushRequest:
                    Interactions.OnPushRequest((PushRequestMsg)msg, fromPeer);
                    break;
                case MsgType.OarStroke:
                    Interactions.OnOarStroke((OarStrokeMsg)msg, fromPeer);
                    break;
                case MsgType.LightState:
                    Lights.OnLightState((LightStateMsg)msg, fromPeer);
                    break;
                case MsgType.LightRequest:
                    Lights.OnLightRequest((LightRequestMsg)msg, fromPeer);
                    break;
                case MsgType.ItemOperationRequest:
                    Items.OnOperationRequest((ItemOperationRequestMsg)msg, fromPeer); break;
                case MsgType.ItemOperationResult:
                    Items.OnOperationResult((ItemOperationResultMsg)msg, fromPeer); break;
                case MsgType.WheelLockRequest:
                    Controls.OnWheelLockRequest((WheelLockRequestMsg)msg, fromPeer); break;
                case MsgType.MooringCarryRequest:
                    Mooring.OnCarryRequest((MooringCarryRequestMsg)msg, fromPeer); break;
                case MsgType.MooringCarryState:
                    Mooring.OnCarryState((MooringCarryStateMsg)msg, fromPeer); break;
                case MsgType.InstrumentRequest:
                    Items.OnInstrumentRequest((InstrumentRequestMsg)msg, fromPeer); break;
                case MsgType.InstrumentState:
                    Items.OnInstrumentState((InstrumentStateMsg)msg, fromPeer); break;
                case MsgType.OrbRequest:
                    WindTotem.OnOrbRequest((OrbRequestMsg)msg, fromPeer); break;
                case MsgType.HouseDoor:
                    HouseDoors.OnHouseDoor((HouseDoorMsg)msg, fromPeer); break;
                case MsgType.OrbState:
                    WindTotem.OnOrbState((OrbStateMsg)msg, fromPeer); break;
                case MsgType.DirtRequest:
                    Dirt.OnRequest((DirtRequestMsg)msg); break;
                case MsgType.DirtState:
                    Dirt.OnState((DirtStateMsg)msg, fromPeer); break;
                case MsgType.ChartRequest:
                    Charts.OnRequest((ChartRequestMsg)msg, fromPeer); break;
                case MsgType.ChartState:
                    Charts.OnState((ChartStateMsg)msg, fromPeer); break;
                case MsgType.ChartCursor:
                    Charts.OnCursor((ChartCursorMsg)msg, fromPeer); break;
                case MsgType.ItemState:
                    Items.OnItemState((ItemStateMsg)msg, fromPeer);
                    break;
                case MsgType.ItemRequest:
                    Items.OnItemRequest((ItemRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SpawnObject:
                    Items.OnSpawnObject((SpawnObjectMsg)msg, fromPeer);
                    break;
                case MsgType.DespawnObject:
                    Items.OnDespawnObject((DespawnObjectMsg)msg, fromPeer);
                    break;
                case MsgType.ItemExtra:
                    Items.OnItemExtraState((ItemExtraStateMsg)msg, fromPeer);
                    break;
                case MsgType.WindRequest:
                    WindTotem.OnWindRequest((WindRequestMsg)msg);
                    break;
                case MsgType.FishCatch:
                    Items.OnFishCatch((FishCatchMsg)msg, fromPeer);
                    break;
                case MsgType.RodState:
                    Items.OnRodState((RodStateMsg)msg, fromPeer);
                    break;
                case MsgType.WavePhases:
                    CrestWater.OnWavePhases((WavePhasesMsg)msg);
                    break;
                case MsgType.NpcBoatState:
                    NpcBoats.OnNpcBoatState((NpcBoatStateMsg)msg, fromPeer);
                    break;
                case MsgType.StormState:
                    Storms.OnStormState((StormStateMsg)msg, fromPeer);
                    break;
                case MsgType.ClimateState:
                    Storms.OnClimateState((ClimateStateMsg)msg);
                    break;
                case MsgType.WorldClockState:
                    Env?.OnWorldClockState((WorldClockStateMsg)msg);
                    break;
                case MsgType.CargoStorageAge:
                    Items?.OnCargoStorageAge((CargoStorageAgeMsg)msg, fromPeer);
                    break;
                case MsgType.SleepState:
                    Sleep.OnSleepState((SleepStateMsg)msg, fromPeer);
                    break;
                case MsgType.MissionReward:
                    Missions.OnMissionReward((MissionRewardMsg)msg, fromPeer);
                    break;
                case MsgType.CrewMissionState:
                    Missions.OnCrewMissionState((CrewMissionStateMsg)msg, fromPeer);
                    break;
                case MsgType.MoneyTransfer:
                    Wallet.OnMoneyTransfer((MoneyTransferMsg)msg);
                    break;
                case MsgType.MoneyOffer:
                    Wallet.OnMoneyOffer((MoneyOfferMsg)msg, fromPeer);
                    break;
                case MsgType.WalletState:
                    Wallet.OnWalletState((WalletStateMsg)msg);
                    break;
                case MsgType.EconomyState:
                    Markets.OnEconomyState((EconomyStateMsg)msg);
                    break;
                case MsgType.FinancedCargo:
                    FinancedCargo.Receive((FinancedCargoMsg)msg);
                    break;
                case MsgType.WorldAdminEnvelope:
                    Offices?.ReceivePayWages((WorldAdminEnvelopeMsg)msg, fromPeer);
                    break;
                case MsgType.EoTraderVisual:
                    EconomyOverhaulCompat.ReceiveTraderVisuals((EoTraderVisualMsg)msg, fromPeer);
                    break;
                case MsgType.EoTraderFleet:
                    EconomyOverhaulCompat.ReceiveTraderFleet((EoTraderFleetMsg)msg, fromPeer);
                    break;
                case MsgType.OfficeState:
                    Offices.Receive((OfficeStateMsg)msg);
                    break;
                case MsgType.TradeSale:
                    Items.OnTradeSale((TradeSaleMsg)msg);
                    break;
                case MsgType.TradePurchase:
                    Items.OnTradePurchase((TradePurchaseMsg)msg, fromPeer);
                    break;
                case MsgType.TradeSaleReceipt:
                    Items.OnTradeSaleReceipt((TradeSaleReceiptMsg)msg, fromPeer);
                    break;
                case MsgType.EconomyDelta:
                    Markets.OnEconomyDelta((EconomyDeltaMsg)msg, fromPeer);
                    break;
                case MsgType.ShopTaken:
                    Shop.OnShopTaken((ShopTakenMsg)msg, fromPeer);
                    break;
                case MsgType.ForageTaken:
                    Forage.OnForageTaken((ForageTakenMsg)msg, fromPeer);
                    break;
                case MsgType.BeltState:
                    Belts.OnBeltState((BeltStateMsg)msg, fromPeer);
                    break;
                case MsgType.MissionAccept:
                    Missions.OnMissionAccept((MissionAcceptMsg)msg, fromPeer);
                    break;
                case MsgType.MissionAbandon:
                    Missions.OnMissionAbandon((MissionAbandonMsg)msg, fromPeer);
                    break;
                case MsgType.ResyncRequest:
                    if (SessionGateway.IsBubbleLeader() && SessionGateway.SenderNetId() != 0)
                    {
                        var resync = (ResyncRequestMsg)msg;
                        switch (resync.Domain)
                        {
                            case ResyncDomain.Controls: Controls.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Anchor: Anchor.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Mooring: Mooring.Resync(resync.BoatIndex); break;
                            case ResyncDomain.Damage: Damage.Resync(resync.BoatIndex); break;
                            // Orbs are not resent here: a client asks for each orb when it binds it.
                            case ResyncDomain.World:
                                Storms.Resync();
                                Items.ResyncInstruments();
                                Missions.Resync();
                                Interactions.SendInitialHatches();
                                Items.SendTradeSaleBaseline();
                                CrestWater.SendWavePhasesNow();
                                break;
                        }
                    }
                    break;
                case MsgType.MissionDeliver:
                    Missions.OnMissionDeliver((MissionDeliverMsg)msg, fromPeer);
                    break;
                case MsgType.MissionDeliverResult:
                    Missions.OnMissionDeliverResult((MissionDeliverResultMsg)msg, fromPeer);
                    break;
                case MsgType.RefitRequest:
                    Shipyard.OnRefitRequest((RefitRequestMsg)msg, fromPeer); break;
                case MsgType.RefitState:
                    Shipyard.OnRefitState((RefitStateMsg)msg, fromPeer); break;
                case MsgType.BoatPurchase:
                    Shipyard.OnBoatPurchase((BoatPurchaseMsg)msg, fromPeer);
                    break;
                case MsgType.VesselLifecycleState:
                    HandleVesselLifecycleState((VesselLifecycleStateMsg)msg);
                    break;
                case MsgType.AvatarChange:
                    HandleAvatarChange((AvatarChangeMsg)msg, fromPeer);
                    break;
                case MsgType.PlayerSound:
                    PlayerSounds.OnMessage((PlayerSoundMsg)msg, fromPeer);
                    break;
                case MsgType.GameplayNotice:
                {
                    var notice = (GameplayNoticeMsg)msg;
                    _notifications?.AddWithPlayerNames(notice, SessionGateway.GetPlayerName);
                    Sleep?.OnNotice(notice);
                    OriginCatchUp.OnNotice(notice);
                    break;
                }
            }
        }

        private void HandleAvatarChange(AvatarChangeMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            Plugin.Logger.LogInfo("[Coop] AvatarChange NetId=" + msg.NetId + " -> '" + msg.BundleFile + "'");
            Players.ApplyAvatarChange(msg.NetId, msg.BundleFile);
        }

        private void HandleVesselLifecycleState(VesselLifecycleStateMsg msg)
        {
            if (msg == null) return;
            if (Dedicated != null && msg.PoseEpoch != 0 &&
                (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport ||
                 msg.Kind == VesselLifecycleStateMsg.KindVesselJoinCancelled) &&
                !msg.AdvancesPose(Dedicated.PlayerPoseEpoch)) return;
            if (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && msg.Succeeded && msg.BoatIndex != 0)
            {
                if (msg.Manifest != null && BoatGenerationBook.Session.Compare(msg.BoatIndex, msg.Manifest.Generation) == GenerationOrder.Past)
                    return;
                VesselRelocationRunner.SupersedeBoat(msg.BoatIndex);
            }
            if ((msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport ||
                msg.Kind == VesselLifecycleStateMsg.KindVesselJoinCancelled) && msg.PoseEpoch != 0 && Dedicated != null)
            {
                Dedicated.PlayerPoseEpoch = msg.PoseEpoch;
                Teleport?.StopPendingCrewJoin();
                if (msg.IsPanelLanding)
                {
                    VesselRelocationRunner.Cancel();
                    Dedicated.PendingPanelLanding = msg;
                    return;
                }
            }
            if (msg.Kind == VesselLifecycleStateMsg.KindVesselJoinCancelled) return;
            if (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && msg.RequestId >= 0x80000000u)
                _debugPanel?.CompleteAdminTeleport(msg);
            if (!msg.Succeeded)
            {
                if (msg.RequestId != 0u)
                {
                    if (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport)
                    {
                        if (msg.PoseEpoch != 0u && msg.RequestId < 0x80000000u && CoordSpace.Ready)
                        {
                            // Partial recovery: vessel stayed with another crew member; relocate local player ashore safely.
                            RecoveryPort shorePort = VesselRelocationRunner.FindRecoveryPortByIndex(msg.DestinationPortIndex);
                            VesselRelocationRunner.StartPlayerOnlyRelocation(
                                this,
                                shorePort,
                                null,
                                msg.RealPos,
                                recoveryRequestId: msg.RequestId,
                                destinationPortIndex: msg.DestinationPortIndex);
                        }
                        else
                        {
                            RecoveryPatches.NotifyDedicatedRecoveryResolved(msg.RequestId, succeeded: false);
                        }
                    }
                    else if (msg.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone)
                        Shipyard?.ConsumePendingDedicatedPurchaseRequest(msg.RequestId);
                }
                if (!string.IsNullOrEmpty(msg.ErrorReason))
                    ShowToast(msg.ErrorReason, 5f);
                return;
            }

            switch (msg.Kind)
            {
                case VesselLifecycleStateMsg.KindStarterSetGranted:
                    if (Dedicated?.Bubbles?.MarkStarterSetGranted(msg.BoatIndex, msg.VesselId) != true) break;
                    // Atomic grants arrive as authoritative, body-local item snapshots.
                    if (Dedicated?.SupportsAtomicStarterSet != true)
                        StarterSetCatalog.SpawnStarterSetOnVessel(msg.BoatIndex, msg.StarterRegion);
                    break;

                case VesselLifecycleStateMsg.KindSpawnedPurchasedClone:
                {
                    bool requestedByUs = msg.RequestId != 0u && Shipyard != null && Shipyard.ConsumePendingDedicatedPurchaseRequest(msg.RequestId);
                    if (!msg.Succeeded)
                    {
                        if (!string.IsNullOrEmpty(msg.ErrorReason))
                            ShowToast(msg.ErrorReason, 5f);
                        break;
                    }
                    if (msg.Manifest != null)
                    {
                        if (msg.ErrorReason == "admin-moorings")
                        {
                            // Refresh the source vessel without teleporting it or waking its cargo.
                            BoatGenerationBook.Session.Set(msg.BoatIndex, System.Math.Max(1u, msg.Manifest.Generation));
                            if (Dedicated?.Bubbles != null && Dedicated.Bubbles.TryGetKnownVesselState(msg.BoatIndex, out var known))
                            {
                                known.Generation = msg.Manifest.Generation;
                                known.Moorings = msg.Manifest.Moorings;
                            }
                            if (BoatLocator.FindByIndex(msg.BoatIndex) != null)
                                Mooring?.ApplyHandoverMoorings(msg.BoatIndex, msg.Manifest.Moorings);
                            break;
                        }
                        if (msg.ErrorReason == "admin-repair" || msg.ErrorReason == "admin-drain" || msg.ErrorReason == "admin-level")
                        {
                            BoatGenerationBook.Session.Set(msg.BoatIndex, System.Math.Max(1u, msg.Manifest.Generation));
                            if (Dedicated?.Bubbles != null && Dedicated.Bubbles.TryGetKnownVesselState(msg.BoatIndex, out var known))
                            {
                                known.Generation = msg.Manifest.Generation;
                                known.Damage = msg.Manifest.Damage;
                                if (msg.ErrorReason == "admin-level") known.Rot = msg.Rot;
                            }
                            Transform target = BoatLocator.FindByIndex(msg.BoatIndex);
                            if (target == null) break;
                            Transform root = BoatSync.ResolveSaveableBody(target) ?? target;
                            BoatDamage damage = root.GetComponent<BoatDamage>() ?? target.GetComponentInChildren<BoatDamage>(true);
                            if (damage != null && msg.ErrorReason == "admin-repair") damage.hullDamage = 0f;
                            if (damage != null && msg.ErrorReason == "admin-drain")
                            {
                                damage.waterLevel = 0f;
                                BoatDamageSync.ResetFlooding(root, damage);
                                damage.enabled = true;
                                Damage?.ResetRemoteWaterLevel(msg.BoatIndex, 0f);
                            }
                            if (msg.ErrorReason == "admin-level")
                            {
                                Rigidbody rb = root.GetComponent<Rigidbody>();
                                if (rb == null) root.rotation = msg.Rot;
                                else
                                {
                                    rb.rotation = msg.Rot;
                                    if (!rb.isKinematic) rb.velocity = rb.angularVelocity = Vector3.zero;
                                }
                            }
                            break;
                        }
                        bool isInitialStarter = msg.ErrorReason == VesselLifecycleStateMsg.InitialStarterSpawn;
                        bool isStarter = string.Equals(msg.ErrorReason, "starter", System.StringComparison.OrdinalIgnoreCase);
                        bool isRestored = string.Equals(msg.ErrorReason, "restored", System.StringComparison.OrdinalIgnoreCase);
                        bool ownCrew = msg.OwnerCrewId != System.Guid.Empty &&
                            Dedicated?.LatestCrewRoster != null &&
                            Dedicated.LatestCrewRoster.CrewId == msg.OwnerCrewId;
                        bool nearPlayer = requestedByUs;
                        if (!nearPlayer && CoordSpace.Ready && Refs.ovrController != null)
                        {
                            Vector3 playerReal = CoordSpace.LocalToReal(Refs.ovrController.transform.position);
                            nearPlayer = (msg.Manifest.RealPos - playerReal).sqrMagnitude <= 2500f * 2500f;
                        }
                        var bubbles = Dedicated?.Bubbles;
                        if (isInitialStarter && bubbles != null &&
                            bubbles.TryGetKnownVesselState(msg.Manifest.BoatIndex, out _))
                            break;
                        bubbles?.RegisterPurchasedVessel(msg.Manifest, nearPlayer);
                        SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRegistered(msg.Manifest.BoatIndex, msg.Manifest.VesselId, msg.Manifest.PrefabIndex);
                        BoatLocator.ForceRescan();
                        if (requestedByUs)
                        {
                            ShowToast("Purchased " + SailwindCoop.WorldServer.WorldPortCatalog.DescribeHull(msg.Manifest.PrefabIndex), 5f);
                            try { if (UISoundPlayer.instance != null) UISoundPlayer.instance.PlayGoldSound(); } catch { }
                        }
                        else if (isStarter && ownCrew)
                        {
                            ShowToast("Starter boat ready: " + SailwindCoop.WorldServer.WorldPortCatalog.DescribeHull(msg.Manifest.PrefabIndex), 5f);
                        }
                        else if (isRestored && ownCrew)
                        {
                            ShowToast("Stored vessel returned to harbour", 4f);
                        }
                    }
                    break;
                }

                case VesselLifecycleStateMsg.KindRemovedSoldVessel:
                {
                    HouseDoors?.RemoveVessel(msg.BoatIndex, msg.VesselId);
                    BoatColorsCompat.OnVesselRemoved(msg.VesselId, msg.ErrorReason);
                    if (msg.Succeeded && string.IsNullOrEmpty(msg.ErrorReason))
                    {
                        SailCustomizationCompat.OnVesselSold(msg.BoatIndex);
                        SailDamageCompat.OnVesselSold(msg.BoatIndex);
                    }
                    Dedicated?.Handovers?.CancelVessel(msg.BoatIndex);
                    Dedicated?.Bubbles?.RemoveVessel(msg.BoatIndex);
                    Dedicated?.FarBoats?.Remove(msg.BoatIndex);
                    SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRemoved(msg.BoatIndex, msg.VesselId);
                    Boats?.DisengageSlave(msg.BoatIndex);
                    Transform soldHull = BoatLocator.FindByIndex(msg.BoatIndex);
                    Transform resolvedSoldBody = soldHull != null ? BoatSync.ResolveSaveableBody(soldHull) : null;
                    Transform soldBody = resolvedSoldBody != null ? resolvedSoldBody : soldHull;
                    if (soldHull != null)
                        Boats?.ReleaseBoat(soldBody != null ? soldBody : soldHull);
                    if (DynamicBoatCloneManager.IsExpectedClone(msg.BoatIndex) ||
                        DynamicBoatCloneManager.IsClonedSceneIndex(msg.BoatIndex))
                    {
                        DynamicBoatCloneManager.RemoveClone(msg.BoatIndex, notifyNetwork: true);
                        DynamicBoatCloneManager.ExpectClone(msg.BoatIndex, false);
                    }
                    else if (SaveLoadManager.instance != null && msg.BoatIndex > 0)
                    {
                        SaveableObject so = DynamicBoatCloneManager.RegisteredObject(msg.BoatIndex);
                        if (so != null)
                        {
                            if (string.Equals(msg.ErrorReason, "stored", System.StringComparison.OrdinalIgnoreCase))
                                DynamicBoatCloneManager.HideStoredVanillaVessel(msg.BoatIndex, so, so.GetComponent<PurchasableBoat>(), Shipyard);
                            else
                                DynamicBoatCloneManager.UnownAndResetVanillaVessel(msg.BoatIndex, so, so.GetComponent<PurchasableBoat>(), Shipyard, notifyNetwork: true);
                        }
                        else if (soldBody != null)
                            DynamicBoatCloneManager.EvacuateAndDisembarkVessel(msg.BoatIndex, soldBody, null, notifyNetwork: true);
                    }
                    else if (soldBody != null)
                    {
                        DynamicBoatCloneManager.EvacuateAndDisembarkVessel(msg.BoatIndex, soldBody, null, notifyNetwork: true);
                    }
                    DynamicBoatCloneManager.ReevaluateConflictHiddenVanillaVesselsLive();
                    BoatLocator.ForceRescan();
                    if (!string.Equals(msg.ErrorReason, "reset", System.StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(msg.ErrorReason, "stored", System.StringComparison.OrdinalIgnoreCase))
                        ShowToast("Vessel #" + msg.BoatIndex + " sold", 4f);
                    break;
                }

                case VesselLifecycleStateMsg.KindRecoveredVesselTeleport:
                {
                    bool isAdminDebugTp = msg.RequestId >= 0x80000000u;
                    if (msg.BoatIndex == 0 || !CoordSpace.Ready)
                    {
                        if (!isAdminDebugTp && msg.RequestId != 0u && CoordSpace.Ready)
                        {
                            RecoveryPort shorePort = VesselRelocationRunner.FindRecoveryPortByIndex(msg.DestinationPortIndex);
                            VesselRelocationRunner.StartPlayerOnlyRelocation(
                                this,
                                shorePort,
                                null,
                                msg.RealPos,
                                recoveryRequestId: msg.RequestId,
                                destinationPortIndex: msg.DestinationPortIndex);
                        }
                        else
                        {
                            RecoveryPatches.NotifyDedicatedRecoveryResolved(msg.RequestId, succeeded: false);
                        }
                        break;
                    }
                    Dedicated?.FarBoats?.Remove(msg.BoatIndex);
                    var plan = VesselRelocationPlan.FromServer(msg);
                    bool stayAboard = plan.RideWithVessel;
                    bool usedPierBerth = msg.UsedPierBerth;

                    Transform hull = BoatLocator.FindByIndex(msg.BoatIndex);
                    bool alreadyLoaded = hull != null;
                    // The server removed links from other vessels to this hull. Retire
                    // those springs and deferred links before even a remote rider snap.
                    Transform previousBody = BoatSync.ResolveSaveableBody(hull);
                    if (previousBody == null)
                    {
                        // A distance-disabled hull may still have registered tow
                        // cleats before its embark frame returns to BoatLocator.
                        var registered = DynamicBoatCloneManager.RegisteredObject(msg.BoatIndex);
                        if (registered != null && registered.GetComponent<BoatMooringRopes>() != null)
                            previousBody = registered.transform;
                    }
                    MooringSync.ReleaseIncomingMoorings(msg.BoatIndex, previousBody);
                    // This generation supersedes the moving boat's outgoing links
                    // too, even on a replica or before the local hull exists.
                    Mooring?.RetireVessel(msg.BoatIndex);
                    AnchorSync.Instance?.InvalidateHull(msg.BoatIndex);
                    bool instantiateNow = Refs.ovrController != null &&
                        (msg.RealPos - CoordSpace.LocalToReal(Refs.ovrController.transform.position)).sqrMagnitude <= 2500f * 2500f;
                    if (msg.Manifest != null)
                    {
                        if (alreadyLoaded)
                        {
                            // Keep existing rig and live deck items intact; only advance generation and cached pose.
                            Dedicated?.Bubbles?.UpdateRelocatedVesselInPlace(msg.Manifest);
                            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRegistered(msg.Manifest.BoatIndex, msg.Manifest.VesselId, msg.Manifest.PrefabIndex);
                        }
                        else
                        {
                            Dedicated?.Bubbles?.RegisterPurchasedVessel(msg.Manifest, instantiateNow || stayAboard);
                            SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRegistered(msg.Manifest.BoatIndex, msg.Manifest.VesselId, msg.Manifest.PrefabIndex);
                            BoatGenerationBook.Session.Set(msg.BoatIndex, System.Math.Max(1u, msg.Manifest.Generation));
                            if ((instantiateNow || stayAboard) && msg.Manifest.IsDynamicClone && GameState.playing && !GameState.currentlyLoading)
                                DynamicBoatCloneManager.EnsureVesselFromManifest(msg.Manifest, forcePoseUpdate: true);
                        }
                    }

                    hull = BoatLocator.FindByIndex(msg.BoatIndex);
                    Transform resolvedBody = hull != null ? BoatSync.ResolveSaveableBody(hull) : null;
                    Transform body = resolvedBody != null ? resolvedBody : hull;
                    if (body != null)
                    {
                        float targetAnchorLen = msg.Manifest?.Anchor != null ? Mathf.Clamp01(msg.Manifest.Anchor.CurrentLength) : 0f;
                        bool targetAnchorSet = msg.Manifest?.Anchor != null && msg.Manifest.Anchor.Set;
                        uint targetGen = msg.Manifest != null ? msg.Manifest.Generation : 0u;
                        bool weSimulate = VesselRelocationRunner.CanSimulateBoatForRelocation(this, msg.BoatIndex, targetGen);
                        if (stayAboard)
                        {
                            if (!weSimulate && SessionGateway.DrivesRemoteBoat(msg.BoatIndex))
                                Boats?.SnapSlavedVesselImmediate(msg.BoatIndex, msg.RealPos, msg.Rot);
                            VesselRelocationRunner.StartVesselRelocation(
                                this,
                                msg.BoatIndex,
                                msg.RealPos,
                                msg.Rot,
                                plan: plan,
                                usedPierBerth: usedPierBerth,
                                destinationPortIndex: msg.DestinationPortIndex,
                                anchorSet: targetAnchorSet,
                                anchorLength: targetAnchorLen,
                                recoveryRequestId: msg.RequestId,
                                targetGeneration: targetGen);
                            BoatLocator.ForceRescan();
                            break;
                        }

                        // Synchronous projection. No player recovery, world freeze or delayed
                        // writes to the hull from an observer's prior relocation.
                        ShipyardSync.ReleaseControls(msg.BoatIndex);
                        DynamicBoatCloneManager.DropHeldItemsForVessel(body, null, forceAll: false, notifyNetwork: true);
                        Mooring?.UnmoorAll(msg.BoatIndex, hull);
                        BoatMooringRopes ropes = body.GetComponent<BoatMooringRopes>();
                        if (ropes == null) ropes = hull.GetComponentInChildren<BoatMooringRopes>(true);
                        RopeControllerAnchor anchorCtrl = ropes != null ? ropes.GetAnchorController() : null;
                        if (anchorCtrl == null) anchorCtrl = hull.GetComponentInChildren<RopeControllerAnchor>(true);
                        if (ropes != null)
                        {
                            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                            {
                                try { ropes.UnmoorAllRopes(); } catch { }
                            }
                        }
                        BoatDamage dmg = body.GetComponent<BoatDamage>();
                        if (dmg == null) dmg = hull.GetComponentInChildren<BoatDamage>(true);
                        var deck = weSimulate ? Items?.CaptureHandoverDeckItems(hull) : null;
                        if (dmg != null && dmg.sunk)
                            VesselRelocationRunner.PrepareCachedCargo(body, hull);
                        VesselRelocationRunner.ApplyWater(this, msg.BoatIndex, dmg, plan);
                        Boats?.SnapSlavedVesselImmediate(msg.BoatIndex, msg.RealPos, msg.Rot);
                        if (deck != null) Items?.ApplyHandoverDeckItems(hull, deck, out _, restoreVelocity: true);
                        if (weSimulate)
                        {
                            Rigidbody syncRb = body.GetComponent<Rigidbody>();
                            if (syncRb != null && !syncRb.isKinematic)
                            {
                                syncRb.velocity = Vector3.zero;
                                syncRb.angularVelocity = Vector3.zero;
                            }
                        }
                        VesselRelocationRunner.FinishMooring(this, body, hull, msg.BoatIndex, msg.RealPos,
                            weSimulate && usedPierBerth, ropes, anchorCtrl, targetAnchorSet, targetAnchorLen,
                            weSimulate && usedPierBerth ? VesselRelocationRunner.FindRecoveryPortByIndex(msg.DestinationPortIndex) : null,
                            targetGeneration: targetGen);
                        if (weSimulate)
                        {
                            Rigidbody postSyncRb = body.GetComponent<Rigidbody>();
                            if (postSyncRb != null && !postSyncRb.isKinematic)
                                MooringSpringRebinder.RebindForBody(postSyncRb);
                            if (Mooring?.HasPendingInitialOrHandoverMooring(msg.BoatIndex) != true)
                                Dedicated?.Bubbles?.RequestImmediateCheckpoint();
                        }

                    }
                    if (plan.Player == VesselRelocationPlan.PlayerAction.GoAshore ||
                        (body == null && !isAdminDebugTp && msg.RequestId != 0u))
                    {
                        // Keep the landing independent of the boat, even if it is unloaded.
                        RecoveryPort shorePort = VesselRelocationRunner.FindRecoveryPortByIndex(msg.DestinationPortIndex);
                        VesselRelocationRunner.StartPlayerOnlyRelocation(
                            this,
                            shorePort,
                            null,
                            msg.RealPos,
                            recoveryRequestId: msg.RequestId,
                            destinationPortIndex: msg.DestinationPortIndex);
                        BoatLocator.ForceRescan();
                        break;
                    }
                    RecoveryPatches.NotifyDedicatedRecoveryResolved(msg.RequestId);
                    BoatLocator.ForceRescan();
                    break;
                }

                case VesselLifecycleStateMsg.KindHouseOwnershipSync:
                {
                    bool requestedByUs = msg.RequestId != 0u && Shipyard != null && Shipyard.ConsumePendingDedicatedPurchaseRequest(msg.RequestId);
                    System.Guid localCrew = Dedicated?.LatestCrewRoster != null
                        ? Dedicated.LatestCrewRoster.CrewId
                        : (Dedicated?.Bootstrap?.LastBootstrap?.Player != null
                            ? Dedicated.Bootstrap.LastBootstrap.Player.CrewId
                            : System.Guid.Empty);
                    HouseOwnershipSync.ApplyFromLifecycle(msg, localCrew);
                    if (requestedByUs)
                    {
                        ShowToast("Purchased house", 5f);
                        try { if (UISoundPlayer.instance != null) UISoundPlayer.instance.PlayGoldSound(); } catch { }
                    }
                    break;
                }
            }
        }
    }
}
