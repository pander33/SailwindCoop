using System.Collections;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private int _gateExpiries, _oversizedPackets;

        internal void DispatchDedicatedMessage(MsgType type, INetMessage msg, LiteNetLib.NetPeer fromPeer)
        {
            if (IsCurrentDedicatedDispatch(fromPeer))
                OnGameMessage(type, msg, fromPeer);
        }

        internal bool IsCurrentDedicatedDispatch(LiteNetLib.NetPeer peer)
        {
            var client = Dedicated;
            return client != null && client.IsActive && client.IsServerPeer(peer);
        }

        private static ModFeatures RequiredP2PSenderFeature(MsgType type)
        {
            switch (type)
            {
                case MsgType.BoatColorState: return ModFeatures.BoatColors;
                case MsgType.TarpState: return ModFeatures.TentandPlank;
                case MsgType.KeepsakeState: return ModFeatures.SailorsKeepsakes;
                case MsgType.PlayerHomeState: return ModFeatures.PlayerHome;
                case MsgType.LeopardState: return ModFeatures.Leopard;
                default: return ModFeatures.None;
            }
        }

        private void OnGameMessage(MsgType type, INetMessage msg, LiteNetLib.NetPeer fromPeer)
        {
            // Refit replay carries the original peer; a replacement connection can't authorize it.
            bool dedicated = HasDedicatedSceneOrTransition;
            if (dedicated && !IsCurrentDedicatedDispatch(fromPeer)) return;
            var legacyTransport = dedicated ? null : Net;
            if (!dedicated && (legacyTransport == null || legacyTransport.Role == Role.None)) return;

            // Pause control stays live through other subsystems' buffering windows.
            if (type == MsgType.PauseRequest)
            {
                if (legacyTransport?.Role == Role.Host && CanUseWorldPause && legacyTransport.CanPeerExchangeItems(fromPeer))
                    Pause.SetManual(((PauseRequestMsg)msg).Paused);
                return;
            }
            if (type == MsgType.PauseState)
            {
                if (dedicated ? SessionGateway.IsDedicatedPlaying && SessionGateway.IsServerPushInDedicated(fromPeer) : legacyTransport.Role == Role.Client && !ClientAwaitingWorldSync)
                {
                    var state = (PauseStateMsg)msg;
                    HostPause.OnState(state);
                    Env.OnPauseState(state);
                }
                return;
            }
            if (legacyTransport?.Role == Role.Host && !legacyTransport.CanPeerExchangeItems(fromPeer))
            {
                switch (type)
                {
                    case MsgType.ModSyncResult:
                        Mods.OnResult((ModSyncResultMsg)msg, fromPeer);
                        return;
#if !THUNDERSTORE
                    case MsgType.ModFileRequest:
                        Mods.OnFileRequest((ModFileRequestMsg)msg, fromPeer);
                        return;
#endif
                    case MsgType.AvatarChange:
                        HandleAvatarChange((AvatarChangeMsg)msg, fromPeer);
                        return;
                    case MsgType.ClientWorldLoaded:
                        uint abortedNetId = legacyTransport.PlayerNetIdForPeer(fromPeer);
                        Plugin.Logger.LogInfo("[Coop] Client NetId=" + abortedNetId + " aborted before world sync");
                        legacyTransport.SetMemberState(abortedNetId, MemberJoinState.Failed);
                        Pause.Release(abortedNetId);
                        return;
                    default:
                        return;
                }
            }
            // A warm rejoin is still provisional here. Allow only the current
            // Dedicated peer's accepted catch-up replay through; a late packet
            // from the old attempt or classic transport must stay gated.
            if (ClientAwaitingWorldSync && !(dedicated && Dedicated.IsApplyingJoinCatchUp(fromPeer)))
            {
                switch (type)
                {
                    case MsgType.ModManifest:
                        Mods.OnManifest((ModManifestMsg)msg);
                        return;
#if !THUNDERSTORE
                    case MsgType.ModFileChunk:
                        Mods.OnFileChunk((ModFileChunkMsg)msg);
                        return;
                    case MsgType.ModFileEnd:
                        Mods.OnFileEnd((ModFileEndMsg)msg);
                        return;
#endif
                    case MsgType.AvatarChange:
                        HandleAvatarChange((AvatarChangeMsg)msg, fromPeer);
                        return;
                    case MsgType.SaveSnapshotBegin:
                        SaveTransfer.OnBegin((SaveSnapshotBeginMsg)msg);
                        return;
                    case MsgType.SaveSnapshotChunk:
                        SaveTransfer.OnChunk((SaveSnapshotChunkMsg)msg);
                        return;
                    case MsgType.SaveSnapshotEnd:
                        SaveTransfer.OnEnd((SaveSnapshotEndMsg)msg);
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
                SailwindCoop.ModApi.ModApiRuntime.OnOperationReceipt((OperationReceiptMsg)msg);
                return;
            }
            if (!dedicated && CoopNet.IsP2PHost(legacyTransport))
            {
                ModFeatures required = RequiredP2PSenderFeature(type);
                if (required != ModFeatures.None && !SessionGateway.HasPeerModFeature(required))
                    return;
            }
            // A cancellation is addressed to the exact live assignment; never replay it out of the refit queue.
            if (type == MsgType.MooringCarryCancel)
            {
                Mooring?.OnCarryCancel((MooringCarryCancelMsg)msg, fromPeer);
                return;
            }
            // A live 1.0.3 Moor refers to a particular authenticated remote hand, not a future refit.
            if (dedicated && SessionGateway.IsDedicatedPlaying && MooringCarryPatches.UsesVerifiedNativeThrow &&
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
                    PostalExpansionCompat.OnBoardRequest((PostalBoardRequestMsg)msg, fromPeer); break;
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
                    VittlesCompat.OnAction((VittlesActionMsg)msg, fromPeer); break;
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
                    ThrowingHooksCompat.OnPull((ThrowingHookPullMsg)msg, fromPeer); break;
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
                case MsgType.DiceRequest:
                case MsgType.DiceState:
                case MsgType.DiceResult:
                case MsgType.DiceBaseline:
                case MsgType.DiceJournal:
                    Dice.Receive(msg, fromPeer); break;
                case MsgType.ModManifest:
                    Mods.OnManifest((ModManifestMsg)msg); break;
                case MsgType.ModSyncResult:
                    Mods.OnResult((ModSyncResultMsg)msg, fromPeer); break;
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
                    Mods.OnFileRequest((ModFileRequestMsg)msg, fromPeer); break;
                case MsgType.ModFileChunk:
                    Mods.OnFileChunk((ModFileChunkMsg)msg); break;
                case MsgType.ModFileEnd:
                    Mods.OnFileEnd((ModFileEndMsg)msg); break;
#endif
                case MsgType.PlayerState:
                    Players.OnPlayerState((PlayerStateMsg)msg, fromPeer);
                    break;
                case MsgType.SessionRoster:
                    // Handled in CoopNet.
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
                    Dirt.OnRequest((DirtRequestMsg)msg, fromPeer); break;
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
                    WindTotem.OnWindRequest((WindRequestMsg)msg, fromPeer);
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
                case MsgType.SleepRequest:
                    Sleep.OnSleepRequest((SleepRequestMsg)msg, fromPeer);
                    break;
                case MsgType.SleepPresence:
                    Sleep.OnSleepPresence((SleepPresenceMsg)msg, fromPeer);
                    break;
                case MsgType.MissionJournal:
                    Missions.OnMissionJournal((MissionJournalMsg)msg, fromPeer);
                    break;
                case MsgType.MissionReward:
                    Missions.OnMissionReward((MissionRewardMsg)msg, fromPeer);
                    break;
                case MsgType.CrewMissionState:
                    Missions.OnCrewMissionState((CrewMissionStateMsg)msg, fromPeer);
                    break;
                case MsgType.MoneyTransfer:
                    Wallet.OnMoneyTransfer((MoneyTransferMsg)msg, fromPeer);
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
                    var admin = (WorldAdminEnvelopeMsg)msg;
                    if (admin.SubType == (ushort)WorldAdminSubType.ClassicCarrierTransactions)
                    {
                        if (!dedicated) Items?.OnClassicCarrier(admin, fromPeer);
                    }
                    else if (admin.SubType == (ushort)WorldAdminSubType.ClassicLanCarrier)
                    {
                        if (!dedicated) Items?.OnClassicLanCart(admin, fromPeer);
                    }
                    else if (admin.SubType == (ushort)WorldAdminSubType.ClassicNativeRental)
                    {
                        if (!dedicated) Shipyard?.OnClassicRental(admin, fromPeer);
                    }
                    else Offices?.ReceivePayWages(admin, fromPeer);
                    break;
                case MsgType.EoTraderVisual:
                    EconomyOverhaulCompat.ReceiveTraderVisuals(legacyTransport, (EoTraderVisualMsg)msg, fromPeer);
                    break;
                case MsgType.EoTraderFleet:
                    EconomyOverhaulCompat.ReceiveTraderFleet(legacyTransport, (EoTraderFleetMsg)msg, fromPeer);
                    break;
                case MsgType.OfficeState:
                    Offices.Receive((OfficeStateMsg)msg);
                    break;
                case MsgType.TradeSale:
                    Items.OnTradeSale((TradeSaleMsg)msg, fromPeer);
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
                                HouseDoors.Resync();
                                Interactions.SendInitialHatches();
                                Items.SendTradeSaleBaseline(fromPeer);
                                if (!dedicated && CoopNet.IsP2PHost(legacyTransport)) EconomicEventsCompat.ResyncTo(fromPeer);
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
                    if (dedicated) _notifications?.AddWithPlayerNames(notice, SessionGateway.GetPlayerName);
                    else _notifications?.Add(notice, legacyTransport);
                    Sleep?.OnNotice(notice);
                    OriginCatchUp.OnNotice(notice, legacyTransport);
                    break;
                }
                case MsgType.SaveSnapshotBegin:
                    SaveTransfer.OnBegin((SaveSnapshotBeginMsg)msg);
                    break;
                case MsgType.SaveSnapshotChunk:
                    SaveTransfer.OnChunk((SaveSnapshotChunkMsg)msg);
                    break;
                case MsgType.SaveSnapshotEnd:
                    SaveTransfer.OnEnd((SaveSnapshotEndMsg)msg);
                    break;
                case MsgType.ClientWorldLoaded:
                    if (legacyTransport?.Role == Role.Host)
                    {
                        uint netId = legacyTransport.PlayerNetIdForPeer(fromPeer);
                        bool ok = ((ClientWorldLoadedMsg)msg).Ok && legacyTransport.CanPeerExchangeItems(fromPeer);
                        Plugin.Logger.LogInfo("[Coop] Client NetId=" + netId + " loaded world: " +
                                              (ok ? "ok" : "with error"));
                        legacyTransport.SetMemberState(netId, ok
                            ? MemberJoinState.Ready
                            : MemberJoinState.Failed);
                        if (ok && netId != 0)
                        {
                            Shipyard.SendBaseline(fromPeer);
                            NpcBoats.QueueClassicBaseline(fromPeer);
                            FinancedCargo.SendBaseline(fromPeer);
                            EconomyOverhaulCompat.SendTraderVisualBaseline(legacyTransport, fromPeer);
                            EconomyOverhaulCompat.SendTraderFleetBaseline(legacyTransport, fromPeer);
                            Items.SendTradeSaleBaseline(fromPeer);
                            HooksHangMoreCompat.ResyncTo(fromPeer);
                            SailDamageCompat.ResyncTo(fromPeer);
                            FurstMateCompat.ResyncTo(fromPeer);
                            BetterStovesCompat.ResyncTo(fromPeer);
                            ClotheslineCompat.ResyncTo(fromPeer);
                            BoatColorsCompat.ResyncTo(fromPeer);
                            TentandPlankCompat.ResyncTo(fromPeer);
                            SailorsKeepsakesCompat.ResyncTo(fromPeer);
                            PlayerHomeCompat.ResyncTo(fromPeer);
                            RandomEncountersCompat.ResyncTo(fromPeer);
                            SeaLifeCompat.ResyncTo(fromPeer);
                            LeopardCompat.ResyncTo(fromPeer);
                            AlarmClockCompat.ResyncTo(fromPeer);
                            EconomicEventsCompat.ResyncTo(fromPeer);
                            SailCustomizationCompat.ResyncTo(fromPeer);
                            RadioCompat.ResyncTo(fromPeer);
                            CustomPaintingsCompat.ResyncTo(fromPeer);
                            Interactions.SendInitialHatches(fromPeer);
                            Sleep.SendBaseline(fromPeer);
                            Missions.SendBaseline(fromPeer);
                            HouseDoors.SendBaseline(fromPeer);
                            Forage.SendBaseline(fromPeer);
                            Shop.SendBaseline(fromPeer);
                            Dice.SendBaseline(netId);
                            SailwindCoop.ModApi.ModApiRuntime.OnP2PClientReady(netId, fromPeer);
                            ResendBoatState();
                            legacyTransport.BroadcastNotice(GameplayNoticeKind.PlayerReady, netId);
                        }
                        Pause.Release(netId);
                        if (ok && netId != 0)
                            legacyTransport.SendToPlayer(netId, CaptureWorldPause(), LiteNetLib.DeliveryMethod.ReliableOrdered);
                    }
                    break;
            }
        }

        /// <summary>True while one join owns the host: from taking the queue slot until the transfer
        /// coroutine finishes. See <see cref="JoinInFlight"/> for the other half of the window.</summary>
        private bool _streamingSave;

        /// <summary>The host is writing its world for a joining client; the game cannot save with
        /// its clock stopped, so nothing else may stop it now.</summary>
        public bool SavingForJoin => _streamingSave;
        private float _streamingSaveDeadline;

        /// <summary>
        /// Ownership token for the queue slot. A coroutine may still be running long after the slot was
        /// force-released (teardown, timeout) — without this, its <c>finally</c> would land later and
        /// clear the slot belonging to a *different*, still-active join, letting two of them run the
        /// "save the world while the clock may be stopped" path at once.
        /// </summary>
        private int _streamingSaveEpoch;
        private int _sessionGen;

        /// <summary>Ceiling on how long one join may hold the queue. Generous: the inner routine can
        /// legitimately spend 15 s waiting for a save window plus 10 s for the write, then transfer.</summary>
        private const float StreamSaveTimeoutSec = 60f;

        private bool StreamQueueAborted(LiteNetLib.NetPeer peer, int sessionGen) =>
            Net == null || Net.Role != Role.Host || sessionGen != _sessionGen ||
            peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected;

        private bool AbortIfSaveStopped(LiteNetLib.NetPeer peer, uint netId, int sessionGen, int epoch)
        {
            if (StreamQueueAborted(peer, sessionGen)) return true;
            if (_streamingSaveEpoch == epoch) return false;
            Plugin.Logger.LogWarning("[Coop] Save transfer for NetId=" + netId +
                                     " timed out or was superseded - disconnecting client");
            Net.SetMemberState(netId, MemberJoinState.Failed);
            Net.DisconnectPlayer(netId, "World transfer timed out.", kicked: false);
            return true;
        }

        /// <summary>
        /// Keeps the save slot occupied through transfer and the technical pause while a guest loads.
        /// Starting another save during that pause can deadlock the game. Expire the slot if scene teardown
        /// interrupts the streaming coroutine before its cleanup runs.
        /// </summary>
        private bool JoinInFlight()
        {
            if (_streamingSave && Time.realtimeSinceStartup >= _streamingSaveDeadline)
            {
                Plugin.Logger.LogWarning("[Coop] Save-stream slot was never released within " +
                                         StreamSaveTimeoutSec + " s - clearing it so joins keep working");
                ResetJoinStreaming();
            }
            return _streamingSave || (SaveTransfer != null && SaveTransfer.Sending) || (Pause != null && Pause.Technical);
        }

        /// <summary>Teardown: drop the queue slot so a later session does not inherit a stuck join.</summary>
        private void ResetJoinStreaming()
        {
            _streamingSave = false;
            _streamingSaveDeadline = 0f;
            _streamingSaveEpoch++;
        }

        /// <summary>
        /// Queues overlapping joins so a second guest cannot request a save during the first guest’s loading pause.
        /// The coroutine yields frames while waiting, so it can resume even when game time is stopped.
        /// </summary>
        private IEnumerator StreamSaveToClient(LiteNetLib.NetPeer peer, uint netId)
        {
            int sessionGen = _sessionGen;
            if (StreamQueueAborted(peer, sessionGen)) yield break;
            if (JoinInFlight())
                Plugin.Logger.LogInfo("[Coop] NetId=" + netId + " is queued behind another join");
            Net.SetMemberState(netId, MemberJoinState.Queued);
            while (JoinInFlight())
            {
                // A peer that gives up or a session that ends while queued must not keep the next one waiting.
                if (StreamQueueAborted(peer, sessionGen))
                {
                    if (Net != null && Net.Role == Role.Host && sessionGen == _sessionGen)
                        Plugin.Logger.LogWarning("[Coop] Client NetId=" + netId + " left while queued for the world transfer");
                    yield break;
                }
                yield return null;
            }
            if (StreamQueueAborted(peer, sessionGen)) yield break;

            _streamingSave = true;
            Net.SetMemberState(netId, MemberJoinState.ReceivingWorld);
            _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
            int epoch = ++_streamingSaveEpoch;
            try { yield return StreamSaveToClientInner(peer, netId, epoch, sessionGen); }
            finally { if (_streamingSaveEpoch == epoch) _streamingSave = false; }
        }

        /// <summary>
        /// Host side: when a client finishes the handshake, save the host's world fresh (so the client
        /// gets the up-to-date economy/objects/position), then stream the save file to that client.
        ///
        /// The join hold begins after the save is on disk, covering the window from snapshot
        /// transmission to the client entering the world. If a manual pause overlaps the save,
        /// it may finish under that pause; a blocked save waits for a player to resume.
        /// </summary>
        private IEnumerator StreamSaveToClientInner(LiteNetLib.NetPeer peer, uint netId, int epoch, int sessionGen)
        {
            // Give the handshake a frame to settle.
            yield return null;
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;

            if (!GameState.playing)
            {
                // Without a loaded world SaveSlots.currentSlot points at an arbitrary slot —
                // never stream that to a client.
                Plugin.Logger.LogError("[Coop] Host is not in-game (save not loaded) - world was not sent to client. " +
                                       "Load a save before accepting clients.");
                Notice("Client rejected: this host has no world loaded. Load a save, then host again.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host has no world loaded.", kicked: false);
                yield break;
            }

            FurstMateCompat.PrepareHostSave(peer);
            Items.PrepareTradeSaleWorld(peer);
            System.Guid liveSessionGuid = EnsureHostLiveSessionGuid();
            while (SaveLoadManager.instance != null)
            {
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                // SaveGame silently refuses while busy / in bed / in shipyard / not ready — wait for a
                // window where it can run, then verify it really started (DoSaveGame flips its private
                // 'busy' flag synchronously inside the SaveGame call).
                bool started = false;
                for (float t = 0f; !started && t < 15f; t += Time.unscaledDeltaTime)
                {
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    if (SaveLoadManager.readyToSave && !SaveTransferSync.HostSaveBusy() &&
                        !GameState.inBed && !GameState.currentShipyard)
                    {
                        try { SaveLoadManager.instance.SaveGame(compressed: true); }
                        catch (System.Exception e)
                        {
                            Plugin.Logger.LogWarning("[Coop] Forced host save failed: " + e.Message);
                            break;
                        }
                        started = SaveTransferSync.HostSaveBusy();
                    }
                    if (!started) yield return null;
                }

                if (started)
                {
                    // Wait for DoSaveGame to finish writing the file (timeout guards a stuck save).
                    for (float t = 0f; SaveTransferSync.HostSaveBusy() && t < 10f; t += Time.unscaledDeltaTime)
                    {
                        if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                        yield return null;
                    }
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    yield return new WaitForEndOfFrame();
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    if (!SaveTransferSync.HostSaveBusy()) break;
                }

                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                if (!Pause.Manual)
                {
                    Plugin.Logger.LogWarning("[Coop] Could not finish a fresh save for the joining player - using the last save on disk");
                    break;
                }

                Notice("A player is waiting for a save. Resume the world to let them join.");
                Net.SetMemberState(netId, MemberJoinState.WaitingForResume);
                while (Pause.Manual)
                {
                    if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                    _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
                    yield return null;
                }
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                Net.SetMemberState(netId, MemberJoinState.ReceivingWorld);
            }

            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
            if (SavePatches.CurrentSlotSaveFailed)
            {
                Notice("The last save failed. Save this world again before a player can join.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "The host's last save failed.", kicked: false);
                yield break;
            }
            byte[] bytes = SaveTransferSync.ReadHostSaveBytes();
            // Length check matters as much as null: SendSaveTo silently returns on an empty array, and
            // with the pause taken just below that would freeze the host until the 120 s safety timeout,
            // because no client would ever report ClientWorldLoaded.
            if (bytes == null || bytes.Length == 0)
            {
                Plugin.Logger.LogError("[Coop] No host save available to send to client (" +
                                       (bytes == null ? "unreadable" : "empty file") + ")");
                Notice("Could not read this host's save file - the world was not sent to the client.");
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host could not read its save file.", kicked: false);
                yield break;
            }
            if (peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected)
            {
                Plugin.Logger.LogWarning("[Coop] Client disconnected before save transfer");
                yield break;
            }
            // Commit point. Everything above is read-only; below we freeze the host and put bytes on the
            // wire. If the session was torn down or our slot was force-released while we waited for the
            // save (up to 25 s of yields), do neither — a freeze taken here would have no client left to
            // release it and would sit until the 120 s safety timeout.
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;

            if (!SaveTransfer.TryPrepareWorldCompatibility(out byte[] worldCompatibility, out string compatibilityProblem))
            {
                Notice(compatibilityProblem);
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, compatibilityProblem, kicked: false);
                yield break;
            }

            // Compress off the main thread BEFORE freezing the world for other connected players.
            _streamingSaveDeadline = Time.realtimeSinceStartup + StreamSaveTimeoutSec;
            byte[] cleaned = null;
            var packTask = System.Threading.Tasks.Task.Run(() =>
            {
                cleaned = SaveTransferSync.StampLiveSessionToken(bytes, liveSessionGuid);
                return SaveCompression.Pack(cleaned);
            });
            while (!packTask.IsCompleted)
            {
                if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
                yield return null;
            }
            if (packTask.IsFaulted)
            {
                var ex = packTask.Exception;
                Plugin.Logger.LogWarning("[SaveTransfer] Save compression faulted: " + (ex?.GetBaseException().Message ?? "unknown error"));
            }
            if (peer == null || peer.ConnectionState != LiteNetLib.ConnectionState.Connected)
            {
                Plugin.Logger.LogWarning("[Coop] Client disconnected while preparing save transfer");
                yield break;
            }
            if (AbortIfSaveStopped(peer, netId, sessionGen, epoch)) yield break;
            byte[] packed = packTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? packTask.Result : null;

            bool held = false;
            try
            {
                if (cleaned == null)
                    throw new System.InvalidOperationException("Could not prepare a safe guest snapshot.");
                // The snapshot is ready and about to go out — freeze now so items/anchor/moorings/waves
                // still match it by the time the client is standing in the world.
                if (GameState.playing)
                {
                    Pause.Hold(netId);
                    held = true;
                }

                // Compression can fail independently of parsing: send the already sanitized
                // bytes uncompressed, never the original disk payload.
                SaveTransfer.SendSaveTo(peer, netId, cleaned, packed, worldCompatibility);
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogError("[SaveTransfer] Starting world transfer failed for NetId=" + netId + ": " + e);
                SaveTransfer?.ClearRemoteActor(netId);
                if (held) Pause.Release(netId);
                Notice("World transfer failed: " + e.Message);
                Net.SetMemberState(netId, MemberJoinState.Failed);
                Net.DisconnectPlayer(netId, "Host could not start the world transfer.", kicked: false);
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
            if (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && msg.RequestId >= 0x80000000u)
                _debugPanel?.CompleteAdminTeleport(msg);
            if (!msg.Succeeded)
            {
                if (msg.RequestId != 0u)
                {
                    if (msg.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport)
                        RecoveryPatches.NotifyDedicatedRecoveryResolved(msg.RequestId);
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
                                damage.sunk = false;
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
                        SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRegistered(msg.Manifest.BoatIndex, msg.Manifest.VesselId);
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
                    if (msg.BoatIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex)
                    {
                        DynamicBoatCloneManager.RemoveClone(msg.BoatIndex);
                    }
                    else if (SaveLoadManager.instance != null && msg.BoatIndex > 0)
                    {
                        SaveableObject so = SaveLoadManager.instance.GetObject(msg.BoatIndex);
                        if (so != null)
                        {
                            if (string.Equals(msg.ErrorReason, "stored", System.StringComparison.OrdinalIgnoreCase))
                                DynamicBoatCloneManager.HideStoredVanillaVessel(msg.BoatIndex, so, so.GetComponent<PurchasableBoat>(), Shipyard);
                            else
                                DynamicBoatCloneManager.UnownAndResetVanillaVessel(msg.BoatIndex, so, so.GetComponent<PurchasableBoat>(), Shipyard);
                        }
                        else if (soldBody != null)
                            DynamicBoatCloneManager.EvacuateAndDisembarkVessel(msg.BoatIndex, soldBody, null);
                    }
                    else if (msg.BoatIndex < DynamicBoatCloneManager.FirstClonedSceneIndex && soldBody != null)
                    {
                        DynamicBoatCloneManager.EvacuateAndDisembarkVessel(msg.BoatIndex, soldBody, null);
                    }
                    BoatLocator.ForceRescan();
                    if (!string.Equals(msg.ErrorReason, "reset", System.StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(msg.ErrorReason, "stored", System.StringComparison.OrdinalIgnoreCase))
                        ShowToast("Vessel #" + msg.BoatIndex + " sold", 4f);
                    break;
                }

                case VesselLifecycleStateMsg.KindRecoveredVesselTeleport:
                {
                    RecoveryPatches.NotifyDedicatedRecoveryResolved(msg.RequestId);
                    if (msg.BoatIndex == 0 || !CoordSpace.Ready)
                        break;
                    Dedicated?.FarBoats?.Remove(msg.BoatIndex);
                    bool instantiateNow = Refs.ovrController != null &&
                        (msg.RealPos - CoordSpace.LocalToReal(Refs.ovrController.transform.position)).sqrMagnitude <= 2500f * 2500f;
                    if (msg.Manifest != null)
                    {
                        Dedicated?.Bubbles?.RegisterPurchasedVessel(msg.Manifest, instantiateNow);
                        SailwindCoop.ModApi.ModApiRuntime.OnDedicatedVesselRegistered(msg.Manifest.BoatIndex, msg.Manifest.VesselId);
                        BoatGenerationBook.Session.Set(msg.BoatIndex, System.Math.Max(1u, msg.Manifest.Generation));
                        if (instantiateNow && msg.BoatIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex && GameState.playing && !GameState.currentlyLoading)
                            DynamicBoatCloneManager.EnsureVesselFromManifest(msg.Manifest, forcePoseUpdate: true);
                    }

                    Transform hull = BoatLocator.FindByIndex(msg.BoatIndex);
                    Transform resolvedBody = hull != null ? BoatSync.ResolveSaveableBody(hull) : null;
                    Transform body = resolvedBody != null ? resolvedBody : hull;
                    if (body != null)
                    {
                        ShipyardSync.ReleaseControls(msg.BoatIndex);
                        DynamicBoatCloneManager.DropHeldItemsForVessel(body, hull);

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
                        if (dmg != null)
                        {
                            dmg.waterLevel = 0f;
                            dmg.sunk = false;
                            dmg.enabled = true;
                            Damage?.ResetRemoteWaterLevel(msg.BoatIndex, 0f);
                        }
                        Vector3 localPos = CoordSpace.RealToLocal(msg.RealPos);
                        Rigidbody rb = body.GetComponent<Rigidbody>();
                        if (rb != null)
                        {
                            rb.position = localPos;
                            rb.rotation = msg.Rot;
                            if (!rb.isKinematic)
                            {
                                rb.velocity = Vector3.zero;
                                rb.angularVelocity = Vector3.zero;
                            }
                        }
                        body.SetPositionAndRotation(localPos, msg.Rot);
                        BoatSync.SnapDetachedAnchorIfStretched(hull, body);
                        Physics.SyncTransforms();

                        SaveableObject so = body.GetComponent<SaveableObject>();
                        if (so == null && SaveLoadManager.instance != null)
                            so = SaveLoadManager.instance.GetObject(msg.BoatIndex);
                        Anchor anc = anchorCtrl != null && anchorCtrl.joint != null ? anchorCtrl.joint.GetComponent<Anchor>() : null;
                        if (anc == null && so != null && so.anchor != null)
                            anc = so.anchor.GetComponent<Anchor>();
                        if (anc == null)
                            anc = body.GetComponentInChildren<Anchor>(true);
                        float targetAnchorLen = msg.Manifest?.Anchor != null ? Mathf.Clamp01(msg.Manifest.Anchor.CurrentLength) : 0f;
                        bool targetAnchorSet = msg.Manifest?.Anchor != null && msg.Manifest.Anchor.Set;
                        AnchorSync.ApplyAuthoritativeAnchorState(body, anc, anchorCtrl, targetAnchorSet, targetAnchorLen);
                        if (Authority != null && Authority.SimulatesBoat(msg.BoatIndex))
                        {
                            if (Dedicated?.Handovers?.IsHandoverAwaitingSnapshot(msg.BoatIndex) == true)
                            {
                                Dedicated.Handovers.CancelVessel(msg.BoatIndex);
                                Boats?.DisengageSlave(msg.BoatIndex);
                                if (msg.Manifest?.DeckItems != null)
                                    Items?.ReconcileColdWakeupDeckItems(msg.BoatIndex, hull, msg.Manifest.DeckItems);
                                Items?.ReleaseHandoverDeckItems(hull, null);
                            }
                            RecoveryPatches.SettleMovedBoat();
                        }
                    }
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
