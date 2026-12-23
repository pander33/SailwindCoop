namespace SailwindCoop.Net
{
    public enum MsgFlow : byte { None, ToHost, ToClient, Both }

    /// <summary>
    /// Central post-handshake sender/direction gate. A packet is checked here before its body is
    /// parsed, so a peer that never completed Hello cannot reach a gameplay handler (where an
    /// unauthenticated sender resolves to NetId 0), and a wrong-direction type is dropped once
    /// instead of relying on every handler's own role check. This is a transport check only: it
    /// never looks at the payload and adds no gameplay eligibility.
    /// </summary>
    public static class MessageDirection
    {
        public static MsgFlow Of(MsgType type)
        {
            switch (type)
            {
                case MsgType.Hello:
                case MsgType.HelloExt:
                case MsgType.TemplateRequest:
                case MsgType.ClientBootstrapReady:
                case MsgType.CatchUpAck:
                case MsgType.BubbleCheckpoint:
                case MsgType.MarketQuery:
                case MsgType.ControlRequest:
                case MsgType.SteerRequest:
                case MsgType.MooringRequest:
                case MsgType.DamageRequest:
                case MsgType.PushRequest:
                case MsgType.OarStroke:
                case MsgType.LightRequest:
                case MsgType.WindRequest:
                case MsgType.ShopRequest:
                case MsgType.FishCatch:
                case MsgType.MissionAccept:
                case MsgType.MissionAbandon:
                case MsgType.MissionDeliver:
                case MsgType.ClientWorldLoaded:
                case MsgType.PauseRequest:
                case MsgType.ItemOperationRequest:
                case MsgType.VittlesPourRequest:
                case MsgType.VittlesAction:
                case MsgType.OvenDoorRequest:
                case MsgType.ClotheslineRequest:
                case MsgType.WheelLockRequest:
                case MsgType.MooringCarryRequest:
                case MsgType.MooringCarryCancel:
                case MsgType.ChartRequest:
                case MsgType.DirtRequest:
                case MsgType.OrbRequest:
                case MsgType.InstrumentRequest:
                case MsgType.RefitRequest:
                case MsgType.SleepRequest:
                case MsgType.SleepPresence:
                case MsgType.ResyncRequest:
                case MsgType.AnchorRequest:
                case MsgType.ModSyncResult:
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
#endif
                case MsgType.WalletDelta:
                case MsgType.TradeBookQuotes:
                case MsgType.MarketQuotes:
                case MsgType.EconomyDelta:
                case MsgType.DiceRequest:
                case MsgType.PetRequest:
                case MsgType.PostalBoardRequest:
                case MsgType.TradeSale:
                case MsgType.TradePurchase:
                case MsgType.RadioRequest:
                case MsgType.ModStateWrite:
                case MsgType.SpawnSelect:
                case MsgType.CrewActionRequest:
                case MsgType.CrewMissionRequest:
                case MsgType.PlayerCharacterState:
                case MsgType.RecoverVesselRequest:
                case MsgType.VesselPurchaseOrHouseRequest:
                case MsgType.CarrierQuoteRequest:
                case MsgType.CarrierCommit:
                case MsgType.CarrierStatus:
                case MsgType.CargoTradeQuoteRequest:
                case MsgType.CargoTradeCommit:
                case MsgType.CargoTradeStatus:
                    return MsgFlow.ToHost;

                case MsgType.HelloAck:
                case MsgType.Reject:
                case MsgType.SpawnObject:
                case MsgType.DespawnObject:
                case MsgType.BoatState:
                case MsgType.EnvState:
                case MsgType.PauseState:
                case MsgType.ControlState:
                case MsgType.AnchorState:
                case MsgType.MooringState:
                case MsgType.BoatDamageState:
                case MsgType.LightState:
                case MsgType.ItemState:
                case MsgType.ItemExtra:
                case MsgType.ShopResult:
                case MsgType.CargoResult:
                case MsgType.StormState:
                case MsgType.SleepState:
                case MsgType.MissionJournal:
                case MsgType.MissionReward:
                case MsgType.MissionDeliverResult:
                case MsgType.SaveSnapshotBegin:
                case MsgType.SaveSnapshotChunk:
                case MsgType.SaveSnapshotEnd:
                case MsgType.WavePhases:
                case MsgType.NpcBoatState:
                case MsgType.SessionRoster:
                case MsgType.GameplayNotice:
                case MsgType.HatchSnapshot:
                case MsgType.ItemOperationResult:
                case MsgType.SoupMugState:
                case MsgType.ClotheslineState:
                case MsgType.MooringCarryState:
                case MsgType.ChartState:
                case MsgType.DirtState:
                case MsgType.OrbState:
                case MsgType.InstrumentState:
                case MsgType.RefitState:
                case MsgType.ModManifest:
#if !THUNDERSTORE
                case MsgType.ModFileChunk:
                case MsgType.ModFileEnd:
#endif
                case MsgType.WalletState:
                case MsgType.EconomyState:
                case MsgType.FinancedCargo:
                case MsgType.EoTraderVisual:
                case MsgType.EoTraderFleet:
                case MsgType.OfficeState:
                case MsgType.TradeSaleReceipt:
                case MsgType.DiceState:
                case MsgType.DiceResult:
                case MsgType.DiceBaseline:
                case MsgType.DiceJournal:
                case MsgType.PetState:
                case MsgType.PostalBoard:
                case MsgType.FishingBoatState:
                case MsgType.EncounterState:
                case MsgType.SeaLife:
                case MsgType.ClimateState:
                case MsgType.RadioState:
                case MsgType.RadioAudio:
                case MsgType.HelloExtAck:
                case MsgType.FarBoatVisual:
                case MsgType.TemplateChunk:
                case MsgType.TemplateEnd:
                case MsgType.JoinBootstrapBegin:
                case MsgType.JoinBootstrapChunk:
                case MsgType.JoinBootstrapEnd:
                case MsgType.SpawnGrant:
                case MsgType.CatchUpBarrier:
                case MsgType.BubbleAssign:
                case MsgType.BubblePrewarm:
                case MsgType.VesselHandoverFreeze:
                case MsgType.MarketSnapshot:
                case MsgType.OperationReceipt:
                case MsgType.RelayStampedEnvelope:
                case MsgType.ModStateDelta:
                case MsgType.ModStateBaseline:
                case MsgType.SpawnOptions:
                case MsgType.ItemOwnership:
                case MsgType.CrewRosterState:
                case MsgType.CrewMissionState:
                case MsgType.WorldClockState:
                case MsgType.CargoStorageAge:
                case MsgType.VesselLifecycleState:
                case MsgType.CarrierQuote:
                case MsgType.CarrierReceipt:
                case MsgType.CarrierPlacement:
                case MsgType.CargoTradeQuote:
                case MsgType.CargoTradeReceipt:
                    return MsgFlow.ToClient;

                // Relayed by the host to the other clients, or genuinely sent by either side.
                case MsgType.Disconnect:
                case MsgType.TimeSync:
                case MsgType.PlayerState:
                case MsgType.ControlEvent:
                case MsgType.ItemRequest:
                case MsgType.BoatPurchase:
                case MsgType.AvatarChange:
                case MsgType.HouseDoor:
                case MsgType.MoneyTransfer:
                case MsgType.MoneyOffer:
                case MsgType.ShopTaken:
                case MsgType.ForageTaken:
                case MsgType.BeltState:
                case MsgType.PumpStroke:
                case MsgType.CrewNote:
                case MsgType.HookAttachment:
                case MsgType.SailDamage:
                case MsgType.BoatColorState:
                case MsgType.TarpState:
                case MsgType.KeepsakeState:
                case MsgType.PlayerHomeState:
                case MsgType.LeopardState:
                case MsgType.AlarmClockState:
                case MsgType.EconomicEventsState:
                case MsgType.ThrowingHookPull:
                case MsgType.SailPaint:
                case MsgType.PlayerSound:
                case MsgType.ChartCursor:
                case MsgType.VoiceData:
                case MsgType.BetterPortsDock:
                case MsgType.PaintingState:
                case MsgType.PaintingImageRequest:
                case MsgType.PaintingImageChunk:
                case MsgType.FarBoatState:
                case MsgType.CrestPrewarmVisual:
                case MsgType.VesselHandoverSnapshot:
                case MsgType.VesselHandoverCommit:
                case MsgType.BubbleControlEnvelope:
                case MsgType.WorldAdminEnvelope:
                case MsgType.ModPacketReliable:
                case MsgType.ModPacketUnreliable:
                case MsgType.ModStreamChunk:
                    return MsgFlow.Both;

                default:
                    return MsgFlow.None;
            }
        }

        /// <summary>
        /// True when a message represents a physical deck/interaction request targeting the current BubbleLeader
        /// (routed via RelayStampedEnvelope by WorldServer).
        /// </summary>
        public static bool IsBubbleLeaderRequest(MsgType type)
        {
            switch (type)
            {
                case MsgType.ControlRequest:
                case MsgType.SteerRequest:
                case MsgType.MooringRequest:
                case MsgType.DamageRequest:
                case MsgType.PushRequest:
                case MsgType.WheelLockRequest:
                case MsgType.MooringCarryRequest:
                case MsgType.MooringCarryCancel:
                case MsgType.DirtRequest:
                case MsgType.AnchorRequest:
                case MsgType.PumpStroke:
                case MsgType.OarStroke:
                case MsgType.LightRequest:
                case MsgType.OrbRequest:
                case MsgType.InstrumentRequest:
                case MsgType.ItemRequest:
                case MsgType.ItemOperationRequest:
                case MsgType.ChartRequest:
                case MsgType.WindRequest:
                case MsgType.FishCatch:
                case MsgType.ResyncRequest:
                case MsgType.TradeSale:
                case MsgType.TradePurchase:
                case MsgType.RefitRequest:
                case MsgType.MissionAccept:
                case MsgType.MissionAbandon:
                case MsgType.MissionDeliver:
                case MsgType.VittlesPourRequest:
                case MsgType.VittlesAction:
                case MsgType.OvenDoorRequest:
                case MsgType.ClotheslineRequest:
                case MsgType.PetRequest:
                case MsgType.PostalBoardRequest:
                case MsgType.RadioRequest:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when a message is a bubble simulation state frame broadcast from BubbleLeader to BubbleMembers.
        /// </summary>
        public static bool IsBubbleBroadcastState(MsgType type)
        {
            switch (type)
            {
                case MsgType.BoatState:
                case MsgType.ControlState:
                case MsgType.AnchorState:
                case MsgType.MooringState:
                case MsgType.BoatDamageState:
                case MsgType.NpcBoatState:
                case MsgType.EnvState:
                case MsgType.HatchSnapshot:
                case MsgType.MooringCarryState:
                case MsgType.DirtState:
                case MsgType.WavePhases:
                case MsgType.PlayerState:
                case MsgType.ItemState:
                case MsgType.LightState:
                case MsgType.BeltState:
                case MsgType.CrewNote:
                case MsgType.PlayerSound:
                case MsgType.ChartCursor:
                case MsgType.ControlEvent:
                case MsgType.ThrowingHookPull:
                case MsgType.BubbleControlEnvelope:
                case MsgType.SpawnObject:
                case MsgType.DespawnObject:
                case MsgType.ItemExtra:
                case MsgType.ItemOperationResult:
                case MsgType.InstrumentState:
                case MsgType.OrbState:
                case MsgType.ChartState:
                case MsgType.StormState:
                case MsgType.TradeSaleReceipt:
                case MsgType.RefitState:
                case MsgType.MissionJournal:
                case MsgType.MissionReward:
                case MsgType.MissionDeliverResult:
                case MsgType.PumpStroke:
                case MsgType.SeaLife:
                case MsgType.ClotheslineState:
                case MsgType.SoupMugState:
                case MsgType.ClimateState:
                case MsgType.EncounterState:
                case MsgType.FishingBoatState:
                case MsgType.PetState:
                case MsgType.PostalBoard:
                case MsgType.RadioState:
                case MsgType.RadioAudio:
                    return true;
                default:
                    return false;
            }
        }

        // A direction of ToHost names the original wire direction (client -> authority),
        // not an assumption that the receiver runs a Classic Host or owns a player.
        private static bool TryAcceptSessionControl(MsgType type, MsgFlow inbound, bool senderHandshaked, out bool accept)
        {
            switch (type)
            {
                case MsgType.Hello:
                case MsgType.HelloExt:
                    accept = inbound == MsgFlow.ToHost && !senderHandshaked;
                    return true;
                case MsgType.HelloAck:
                case MsgType.HelloExtAck:
                case MsgType.Reject:
                    accept = inbound == MsgFlow.ToClient;
                    return true;
                case MsgType.Disconnect:
                    accept = true;
                    return true;
                default:
                    accept = false;
                    return false;
            }
        }

        private static bool MatchesInboundDirection(MsgType type, MsgFlow inbound)
        {
            MsgFlow flow = Of(type);
            return flow == MsgFlow.Both || flow == inbound;
        }

        /// <summary>Original receiver-role API retained for the Classic transport.</summary>
        public static bool Accept(MsgType type, bool receiverIsHost, bool senderHandshaked)
        {
            MsgFlow inbound = receiverIsHost ? MsgFlow.ToHost : MsgFlow.ToClient;
            return TryAcceptSessionControl(type, inbound, senderHandshaked, out bool accept)
                ? accept : senderHandshaked && MatchesInboundDirection(type, inbound);
        }

        private static bool IsWorldServerModCompatRelay(MsgType type)
        {
            switch (type)
            {
                case MsgType.FinancedCargo:
                case MsgType.EoTraderVisual:
                case MsgType.EoTraderFleet:
                case MsgType.OfficeState:
                case MsgType.EconomyState:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// WorldServer inbound contract. Session control is independent of gameplay leadership.
        /// Admission stage, negotiated features, and per-vessel authority are checked by the dispatcher.
        /// </summary>
        public static bool AcceptOnWorldServer(MsgType type, bool senderHandshaked, bool senderIsBubbleLeader)
        {
            if (TryAcceptSessionControl(type, MsgFlow.ToHost, senderHandshaked, out bool accept)) return accept;
            if (!senderHandshaked) return false;

            switch (type)
            {
                case MsgType.ClientWorldLoaded:
                case MsgType.PauseRequest:
                    return false;
                case MsgType.MissionReward:
                    return true;
                case MsgType.GameplayNotice:
                    return senderIsBubbleLeader;
            }

            return MatchesInboundDirection(type, MsgFlow.ToHost) || IsWorldServerModCompatRelay(type) ||
                   (senderIsBubbleLeader && IsBubbleBroadcastState(type));
        }
    }
}
