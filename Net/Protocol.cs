using System;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Encodes each packet as a one-byte message type followed by its payload.
    /// Increment <see cref="Version"/> when a change breaks wire compatibility. The handshake rejects mismatched versions.
    /// </summary>
    public static class Protocol
    {
        /// <summary>Wire protocol version. Increment on any breaking format change.</summary>
        // 101: ModManifest carries other mods' simulation settings, RefitBody carries Shipyard
        // Expansion's sail data, dock identities use name ordinals, mooring points are no longer
        // shared deck buttons.
        // 102: InstrumentBody preserves fish simulation timers and filtered force on handoff.
        // 103: Economy Overhaul: MissionEntry carries mission modifiers, BoatPurchase carries
        // ownership both ways, DamageRequest gains RepairHull and RemoveOakum.
        // 104: Economy Overhaul's markets shared: EconomyState (127) and EconomyDelta (128).
        // 105: authoritative financed cargo ids; client finance guards precede action relays.
        // 106: mod capabilities in the join exchange and a dedicated market snapshot channel.
        // 107: Economy Overhaul 1.2.0: MissionEntry carries the offered crate count (ModOffered);
        // OfficeState (130) mirrors the trade offices.
        // 108: optional crew mod synchronization.
        // 109: sail repair deltas, dog purchase results, correlated postal delivery replies.
        // 110: sail repair acknowledgements and recoverable dog purchase results.
        // 111: recoverable Economy Overhaul sales and empty office snapshots.
        // 112: AnchorState carries the host's RopeControllerAnchor.canPull.
        // 113: explicit world pause and environment snapshots ordered against pause transitions.
        // 114: widened ModFeatures (ushort) and mod compatibility sync (BetterStoves SoupMug,
        // BoatColors live paint, TentandPlank tarps, Sailor's Keepsakes racks/storm/incense).
        // 115: PlayerHome ownership, BetterNPCBoats fishing boats, RandomEncounters, and HMS Leopard.
        // 116: FishCatchMsg carries Held so client belt withdrawals author directly as held boat puppets.
        // 117: shipyard hull colors, per-surface dirt and floating items' long-range LOD.
        // 118: shipyard cleaning sends surface commands; Hello carries the game build.
        // 119: world compatibility before loading, 32-bit mod features, shared base sun speed and live mod state,
        // including native hanging hammock geometry in ItemDetails.
        // 120: field-level item operation requests and new compatibility adapters.
        // 121: durable cargo trade outcomes and additive salt consumption.
        // 122: rejected cargo restoration and host-authoritative salting targets.
        // 123: player action sounds (158) and sitting pose bit.
        // 124: extended crew action sounds, pipe smoke, lean/alcohol state, and link health.
        // 125: spyglass/mug heat details, live chart navigator cursor, and deck life 3D audio/effects.
        // 126: mid-air item catch 3D sound and hardened shared onsen entrance.
        // 127: 4-channel packet routing, paced world transfer, and hot-path stabilization/optimization.
        // 128: spatial proximity voice frames (VoiceData 160) and SessionRoster VoiceKey (main),
        // plus Vittles pour requests, Better Ports dock phase and Dizzy.Clothesline synchronization (mod-compat).
        // 129: host Vittles recipes, per-item Vittles state and Better Stoves oven doors and ladling.
        // 130: KnownRevision on ItemRequest, ActionUnavailable notice, and VittlesPourRequest moved to 166.
        // 131: BetterPortsDock bidirectional shipyard occupancy, extended VittlesAction cases, soaking-slot CookSlot encoding, and MaxSettings 192.
        // 132: merged main (VoiceData 160, SessionRoster VoiceKey) and dev/mod-compatibility (161-166, Vittles/BetterStoves/Clothesline/BetterPorts).
        // 133: 64-bit ModFeatures, Sailwind Radio state/requests/stereo Opus audio (167-169), Custom Paintings (170-172), and WorldServer/Bubble Protocol 200..255.
        // 134: Modder Network API (223..228) and registered ModApi handshake capabilities.
        // 135: First-join spawn selector (229..230), Solo/Team crew roster & actions (231..232),
        //      crew-scoped mission journal/delivery (233..234), VesselManifestDto cold-wakeup state,
        //      and MooringLinkDto TargetRealPos.
        // 136: (merged standalone work) Diegetic Herald chat over ShipItemScroll (235..237).
        // 137: Schema v3 dedicated world gameplay (238..242, JBS2 bootstrap, fleet/refit/house/clock wire extensions)
        //      and retirement/reservation of 235..237 to the standalone SailwindHeraldChat ModApi v2 / ServerPlugin v3 mod.
        // 138: SoloTeams guest join on online boats, CrewActionKind.ClaimStarterBoat (15),
        //      CrewRosterStateMsg.CanClaimStarterBoat, 1-per-player starter boat limit, and idle starter boat storage (Schema v4).
        // 139: market snapshot revisions, server-credited mission payouts, and shelf replay expiry.
        // 140: team policies, ownership, private boat controls and Schema v5.
        // 141: crew mission edits carry the pre-edit journal for per-slot conflict checks.
        // 142: require clients with operator-gated debug tools and updated crew/vessel handling.
        // 144: signed key exchange before login (198..199) and encrypted datagrams.
        // 145: built-in Co-op Guide scroll on player belt (prefab 91, reserved amount 100).
        // 146: one-time 0.14.x guest character import in SpawnOptions and SpawnSelect.
        // 147: scoped join refresh on a loaded scene (ScopedAuthorityOp.JoinRefresh = 212).
        // 148: ordered player poses, per-player transition epoch on spawn and recovery.
        // 149: PlayerState carries optional unsold shop item preview (prefab + player-frame pose).
        // 150: BubbleAssign member FencedBoatIndices + DeckFenceWire (213..214), AnchorSnapshotDto v2 pose,
        //      and leader SimWaveYmm on BoatState/FarBoatState for distant LOD-5 visual parity.
        // 151: CrewRosterState.PassOutRecoverToPort toggle, RecoverVesselRequest ModePlayerAndVesselAboard,
        //      and VesselLifecycleState recovery flags + destination port index.
        // 152: WalletDelta names the exact legacy trade and its items. Lifecycle flags distinguish pending wallet trades.
        // 153: live vessel handover and damage updates carry bilge intake, sinking state, decay and sink rotation.
        // 154: native boat slots through 9999, new clone blocks start at 10000. Older clients
        // would materialize high native vessels as clones and strip them from saves.
        // 155: clients report the start values of items the server does not know (0x6ac0), so that mod items can be given.
        // 156: ordered mod manifest pages, wider mod counts, complete online rosters and larger world joins.
        // 157: adaptive fast sea sleep (WorldClockState WarpMode, SleepPresence pacing telemetry & blackout readiness).
        // 158: native m/s + source simulated-seconds / wall-second rate on each near/far pose and NPC batch.
        // Mandatory float field; the 157 wire layout/velocity semantics are incompatible.
        // Update Embedded, Dedicated and both client editions together. Durable vessel poses remain native.
        // EconomyState carries the goods of the mission offices, EconomyDelta the goods taken from them.
        // HouseDoor appends the vessel slot, Guid and manifest generation for cabins. Island frames are unchanged.
        // 159: individual per-player port carts (CargoCarrier): cart items are isolated to their depositor
        // and never replicated into other players' CargoCarrier.cargo.
        // 160: CrewRosterState world rules byte: bit 1 = shops and shipyards open at night.
        // 161: Unified Crest follower wave replay at shared presentation tick R: WavePhases carries
        // producer route, BaseId, capture tick, wave evaluation time, rate, pause revision, origin XZ,
        // cycle inputs and 3-set layout/direction/weight/active metadata; EnvState carries Crest
        // producer route, BaseId, active mask and all 3 sets' actual weights and directions;
        // Crest wave weights allow native values above 1.0.
        // 162: Authenticated HelloExt includes the saved item prefab inventory. Mode-zero probe unchanged.
        // 163: AnchorState carries the scoped vessel transfer and native winch resistance; DeckFenceState carries the current writer transfer.
        // 164: Accelerated mod file transfers: TransferId correlation, adaptive FramedDeflate compression, TotalChunks end marker, multi-file pipelining, and 4-lane ReliableUnordered striping.
        public const int Version = 164; // Dedicated / EmbeddedHost.
        internal const int DedicatedFieldsVersion = 143;
        /// <summary>Can this build join an advertised host? Only a WorldServer of the same version.</summary>
        internal static bool CanJoinAdvertised(int version, bool worldServer) => worldServer && version == Version;

        [System.ThreadStatic]
        private static NetDataWriter _sharedWriter;

        /// <summary>Writes [msgType][payload] into a fresh writer ready to send.</summary>
        public static NetDataWriter Write(INetMessage msg)
        {
            var w = new NetDataWriter();
            w.Put((byte)msg.Type);
            msg.Serialize(w);
            return w;
        }

        /// <summary>Writes [msgType][payload] into a reusable thread-local writer for synchronous sends.</summary>
        internal static NetDataWriter WriteShared(INetMessage msg)
        {
            var w = _sharedWriter;
            if (w == null)
            {
                w = new NetDataWriter(true, 256);
                _sharedWriter = w;
            }
            else
            {
                w.Reset();
            }
            w.Put((byte)msg.Type);
            msg.Serialize(w);
            return w;
        }

        /// <summary>Reads the leading msgType byte without consuming the payload position semantics.</summary>
        public static MsgType PeekType(NetPacketReader reader)
        {
            return (MsgType)reader.GetByte();
        }

        /// <summary>
        /// Reads a message of the given type from a reader whose msgType byte has
        /// already been consumed (see <see cref="PeekType"/>). Returns null for
        /// unknown types — and for truncated/corrupt payloads, which would otherwise
        /// throw out of the receive callback and take down the whole frame's tick —
        /// so the caller can log and drop rather than crash.
        /// </summary>
        [System.ThreadStatic]
        private static ControlStateMsg _controlStateScratch;
        [System.ThreadStatic]
        private static VoiceDataMsg _voiceScratch;
        [System.ThreadStatic]
        private static RadioAudioMsg _radioAudioScratch;
        [System.ThreadStatic]
        private static BoatStateMsg _boatStateScratch;
        [System.ThreadStatic]
        private static EnvStateMsg _envStateScratch;
        [System.ThreadStatic]
        private static TimeSyncMsg _timeSyncScratch;
        [System.ThreadStatic]
        private static NpcBoatStateMsg _npcBoatStateScratch;
        [System.ThreadStatic]
        private static PlayerStateMsg _playerStateScratch;

        internal static bool IsPooledScratch(INetMessage msg)
            => msg != null && (
               ReferenceEquals(msg, _controlStateScratch)
            || ReferenceEquals(msg, _voiceScratch)
            || ReferenceEquals(msg, _radioAudioScratch)
            || ReferenceEquals(msg, _boatStateScratch)
            || ReferenceEquals(msg, _envStateScratch)
            || ReferenceEquals(msg, _timeSyncScratch)
            || ReferenceEquals(msg, _npcBoatStateScratch)
            || ReferenceEquals(msg, _playerStateScratch));

        public static INetMessage ReadBody(MsgType type, NetDataReader r)
            => ReadBodyInternal(type, r, usePool: false);

        internal static INetMessage ReadBodyPooled(MsgType type, NetDataReader r)
            => ReadBodyInternal(type, r, usePool: true);

        private static INetMessage ReadBodyInternal(MsgType type, NetDataReader r, bool usePool)
        {
            INetMessage msg = null;
            bool pooledControl = false, pooledVoice = false, pooledRadioAudio = false, pooledNpcBoat = false;
            if (usePool)
            {
                switch (type)
                {
                    case MsgType.ControlState:
                        pooledControl = true;
                        msg = _controlStateScratch ?? (_controlStateScratch = new ControlStateMsg());
                        break;
                    case MsgType.VoiceData:
                        pooledVoice = true;
                        msg = _voiceScratch ?? (_voiceScratch = new VoiceDataMsg());
                        break;
                    case MsgType.RadioAudio:
                        pooledRadioAudio = true;
                        msg = _radioAudioScratch ?? (_radioAudioScratch = new RadioAudioMsg());
                        break;
                    case MsgType.BoatState:
                        msg = _boatStateScratch ?? (_boatStateScratch = new BoatStateMsg());
                        break;
                    case MsgType.EnvState:
                        msg = _envStateScratch ?? (_envStateScratch = new EnvStateMsg());
                        break;
                    case MsgType.TimeSync:
                        msg = _timeSyncScratch ?? (_timeSyncScratch = new TimeSyncMsg());
                        break;
                    case MsgType.NpcBoatState:
                        pooledNpcBoat = true;
                        msg = _npcBoatStateScratch ?? (_npcBoatStateScratch = new NpcBoatStateMsg());
                        break;
                    case MsgType.PlayerState:
                        msg = _playerStateScratch ?? (_playerStateScratch = new PlayerStateMsg());
                        break;
                }
            }
            if (msg == null) msg = Create(type);
            if (msg == null) return null;
            try
            {
                if (pooledControl) ((ControlStateMsg)msg).DeserializeInto(r);
                else if (pooledVoice) ((VoiceDataMsg)msg).DeserializeInto(r);
                else if (pooledRadioAudio) ((RadioAudioMsg)msg).DeserializeInto(r);
                else if (pooledNpcBoat) ((NpcBoatStateMsg)msg).DeserializeInto(r);
                else msg.Deserialize(r);
                // LiteNetLib getters can read beyond the logical packet length when the
                // pooled backing array is larger; reject both underflow and unconsumed trailing bytes.
                if (r.AvailableBytes != 0) throw new System.IO.InvalidDataException("Invalid packet payload boundary (remaining=" + r.AvailableBytes + ")");
            }
            catch (Exception e)
            {
                // Throttled: a corrupt or spoofed UDP stream on the port would otherwise write a line
                // per datagram. ShouldReport increments first, so nothing is built when suppressed.
#if PROTOCOL_SMOKE || HEADLESS_SERVER
                _malformedCount++;
                _ = e;
#else
                if (Plugin.Logger.ShouldReport(ref _malformedCount))
                    Plugin.Logger.LogWarning("[Protocol] Malformed " + type + " payload dropped " +
                                             "(occurrence #" + _malformedCount + "): " + e.Message);
#endif
                return null;
            }
            return msg;
        }

        private static int _malformedCount;

        private static INetMessage Create(MsgType type)
        {
            switch (type)
            {
                case MsgType.Reject: return new RejectMsg();
                case MsgType.Disconnect: return new DisconnectMsg();
                case MsgType.TimeSync: return new TimeSyncMsg();
                case MsgType.PlayerState: return new PlayerStateMsg();
                case MsgType.BoatState: return new BoatStateMsg();
                case MsgType.EnvState: return new EnvStateMsg();
                case MsgType.PauseState: return new PauseStateMsg();
                case MsgType.ControlState: return new ControlStateMsg();
                case MsgType.AnchorState: return new AnchorStateMsg();
                case MsgType.AnchorRequest: return new AnchorRequestMsg();
                case MsgType.MooringState: return new MooringStateMsg();
                case MsgType.BoatDamageState: return new BoatDamageStateMsg();
                case MsgType.ControlRequest: return new ControlRequestMsg();
                case MsgType.ControlEvent: return new ControlEventMsg();
                case MsgType.HatchSnapshot: return new HatchSnapshotMsg();
                case MsgType.SteerRequest: return new SteerRequestMsg();
                case MsgType.MooringRequest: return new MooringRequestMsg();
                case MsgType.DamageRequest: return new DamageRequestMsg();
                case MsgType.PushRequest: return new PushRequestMsg();
                case MsgType.LightState: return new LightStateMsg();
                case MsgType.LightRequest: return new LightRequestMsg();
                case MsgType.ItemOperationRequest: return new ItemOperationRequestMsg();
                case MsgType.ItemOperationResult: return new ItemOperationResultMsg();
                case MsgType.WheelLockRequest: return new WheelLockRequestMsg();
                case MsgType.MooringCarryRequest: return new MooringCarryRequestMsg();
                case MsgType.MooringCarryCancel: return new MooringCarryCancelMsg();
                case MsgType.MooringCarryState: return new MooringCarryStateMsg();
                case MsgType.ChartRequest: return new ChartRequestMsg();
                case MsgType.ChartState: return new ChartStateMsg();
                case MsgType.ChartCursor: return new ChartCursorMsg();
                case MsgType.VoiceData: return new VoiceDataMsg();
                case MsgType.DirtRequest: return new DirtRequestMsg();
                case MsgType.DirtState: return new DirtStateMsg();
                case MsgType.OrbRequest: return new OrbRequestMsg();
                case MsgType.OrbState: return new OrbStateMsg();
                case MsgType.InstrumentRequest: return new InstrumentRequestMsg();
                case MsgType.RefitRequest: return new RefitRequestMsg();
                case MsgType.RefitState: return new RefitStateMsg();
                case MsgType.InstrumentState: return new InstrumentStateMsg();
                case MsgType.ItemState: return new ItemStateMsg();
                case MsgType.ItemRequest: return new ItemRequestMsg();
                case MsgType.SpawnObject: return new SpawnObjectMsg();
                case MsgType.DespawnObject: return new DespawnObjectMsg();
                case MsgType.ItemExtra: return new ItemExtraStateMsg();
                case MsgType.WindRequest: return new WindRequestMsg();
                case MsgType.ShopRequest: return new ShopRequestMsg();
                case MsgType.ShopResult: return new ShopResultMsg();
                case MsgType.FishCatch: return new FishCatchMsg();
                case MsgType.CargoResult: return new CargoResultMsg();
                case MsgType.StormState: return new StormStateMsg();
                case MsgType.SleepState: return new SleepStateMsg();
                case MsgType.SleepRequest: return new SleepRequestMsg();
                case MsgType.SleepPresence: return new SleepPresenceMsg();
                case MsgType.ResyncRequest: return new ResyncRequestMsg();
                case MsgType.HouseDoor: return new HouseDoorMsg();
                case MsgType.MissionJournal: return new MissionJournalMsg();
                case MsgType.MissionReward: return new MissionRewardMsg();
                case MsgType.MoneyTransfer: return new MoneyTransferMsg();
                case MsgType.MoneyOffer: return new MoneyOfferMsg();
                case MsgType.WalletState: return new WalletStateMsg();
                case MsgType.WalletDelta: return new WalletDeltaMsg();
                case MsgType.TradeBookQuotes: return new TradeBookQuotesMsg();
                case MsgType.MarketQuotes: return new MarketQuotesMsg();
                case MsgType.EconomyState: return new EconomyStateMsg();
                case MsgType.EconomyDelta: return new EconomyDeltaMsg();
                case MsgType.FinancedCargo: return new FinancedCargoMsg();
                case MsgType.OfficeState: return new OfficeStateMsg();
                case MsgType.EoTraderVisual: return new EoTraderVisualMsg();
                case MsgType.EoTraderFleet: return new EoTraderFleetMsg();
                case MsgType.CrewNote: return new CrewNoteMsg();
                case MsgType.HookAttachment: return new HookAttachmentMsg();
                case MsgType.SailDamage: return new SailDamageMsg();
                case MsgType.PetState: return new PetStateMsg();
                case MsgType.PetRequest: return new PetRequestMsg();
                case MsgType.PostalBoardRequest: return new PostalBoardRequestMsg();
                case MsgType.PostalBoard: return new PostalBoardMsg();
                case MsgType.TradeSale: return new TradeSaleMsg();
                case MsgType.TradeSaleReceipt: return new TradeSaleReceiptMsg();
                case MsgType.SoupMugState: return new SoupMugStateMsg();
                case MsgType.VittlesPourRequest: return new VittlesPourRequestMsg();
                case MsgType.VittlesAction: return new VittlesActionMsg();
                case MsgType.OvenDoorRequest: return new OvenDoorRequestMsg();
                case MsgType.BetterPortsDock: return new BetterPortsDockMsg();
                case MsgType.RadioState: return new RadioStateMsg();
                case MsgType.RadioRequest: return new RadioRequestMsg();
                case MsgType.RadioAudio: return new RadioAudioMsg();
                case MsgType.PaintingState: return new PaintingStateMsg();
                case MsgType.PaintingImageRequest: return new PaintingImageRequestMsg();
                case MsgType.PaintingImageChunk: return new PaintingImageChunkMsg();
                case MsgType.ClotheslineRequest: return new ClotheslineRequestMsg();
                case MsgType.ClotheslineState: return new ClotheslineStateMsg();
                case MsgType.BoatColorState: return new BoatColorStateMsg();
                case MsgType.TarpState: return new TarpStateMsg();
                case MsgType.KeepsakeState: return new KeepsakeStateMsg();
                case MsgType.PlayerHomeState: return new PlayerHomeStateMsg();
                case MsgType.FishingBoatState: return new FishingBoatStateMsg();
                case MsgType.EncounterState: return new EncounterStateMsg();
                case MsgType.LeopardState: return new LeopardStateMsg();
                case MsgType.AlarmClockState: return new AlarmClockStateMsg();
                case MsgType.ClimateState: return new ClimateStateMsg();
                case MsgType.ThrowingHookPull: return new ThrowingHookPullMsg();
                case MsgType.SeaLife: return new SeaLifeMsg();
                case MsgType.EconomicEventsState: return new EconomicEventsStateMsg();
                case MsgType.TradePurchase: return new TradePurchaseMsg();
                case MsgType.CarrierQuoteRequest: return new CarrierQuoteRequestMsg();
                case MsgType.CarrierQuote: return new CarrierQuoteMsg();
                case MsgType.CarrierCommit: return new CarrierCommitMsg();
                case MsgType.CarrierStatus: return new CarrierStatusMsg();
                case MsgType.CarrierReceipt: return new CarrierReceiptMsg();
                case MsgType.CarrierPlacement: return new CarrierPlacementMsg();
                case MsgType.CargoTradeQuoteRequest: return new CargoTradeQuoteRequestMsg();
                case MsgType.CargoTradeQuote: return new CargoTradeQuoteMsg();
                case MsgType.CargoTradeCommit: return new CargoTradeCommitMsg();
                case MsgType.CargoTradeStatus: return new CargoTradeStatusMsg();
                case MsgType.CargoTradeReceipt: return new CargoTradeReceiptMsg();
                case MsgType.PlayerSound: return new PlayerSoundMsg();
                case MsgType.SailPaint: return new SailPaintMsg();
                case MsgType.ShopTaken: return new ShopTakenMsg();
                case MsgType.ForageTaken: return new ForageTakenMsg();
                case MsgType.BeltState: return new BeltStateMsg();
                case MsgType.PumpStroke: return new PumpStrokeMsg();
                case MsgType.OarStroke: return new OarStrokeMsg();
                case MsgType.DiceRequest: return new DiceRequestMsg();
                case MsgType.DiceState: return new DiceStateMsg();
                case MsgType.DiceResult: return new DiceResultMsg();
                case MsgType.DiceBaseline: return new DiceBaselineMsg();
                case MsgType.DiceJournal: return new DiceJournalMsg();
                case MsgType.MissionAccept: return new MissionAcceptMsg();
                case MsgType.MissionAbandon: return new MissionAbandonMsg();
                case MsgType.BoatPurchase: return new BoatPurchaseMsg();
                case MsgType.AvatarChange: return new AvatarChangeMsg();
                case MsgType.RodState: return new RodStateMsg();
                case MsgType.WavePhases: return new WavePhasesMsg();
                case MsgType.NpcBoatState: return new NpcBoatStateMsg();
                case MsgType.GameplayNotice: return new GameplayNoticeMsg();
                case MsgType.MissionDeliver: return new MissionDeliverMsg();
                case MsgType.MissionDeliverResult: return new MissionDeliverResultMsg();
                case MsgType.ModManifest: return new ModManifestMsg();
                case MsgType.ModSyncResult: return new ModSyncResultMsg();
#if !THUNDERSTORE
                case MsgType.ModFileRequest: return new ModFileRequestMsg();
                case MsgType.ModFileChunk: return new ModFileChunkMsg();
                case MsgType.ModFileEnd: return new ModFileEndMsg();
#endif
                case MsgType.SecureOffer: return new SecureOfferMsg();
                case MsgType.SecureStart: return new SecureStartMsg();
                case MsgType.HelloExt: return new HelloExtMsg();
                case MsgType.HelloExtAck: return new HelloExtAckMsg();
                case MsgType.TemplateRequest: return new TemplateRequestMsg();
                case MsgType.TemplateChunk: return new TemplateChunkMsg();
                case MsgType.TemplateEnd: return new TemplateEndMsg();
                case MsgType.JoinBootstrapBegin: return new JoinBootstrapBeginMsg();
                case MsgType.JoinBootstrapChunk: return new JoinBootstrapChunkMsg();
                case MsgType.JoinBootstrapEnd: return new JoinBootstrapEndMsg();
                case MsgType.ClientBootstrapReady: return new ClientBootstrapReadyMsg();
                case MsgType.SpawnGrant: return new SpawnGrantMsg();
                case MsgType.CatchUpBarrier: return new CatchUpBarrierMsg();
                case MsgType.CatchUpAck: return new CatchUpAckMsg();
                case MsgType.BubbleAssign: return new BubbleAssignMsg();
                case MsgType.FarBoatState: return new FarBoatStateMsg();
                case MsgType.FarBoatVisual: return new FarBoatVisualMsg();
                case MsgType.CrestPrewarmVisual: return new CrestPrewarmVisualMsg();
                case MsgType.BubblePrewarm: return new BubblePrewarmMsg();
                case MsgType.VesselHandoverFreeze: return new VesselHandoverFreezeMsg();
                case MsgType.VesselHandoverSnapshot: return new VesselHandoverSnapshotMsg();
                case MsgType.VesselHandoverCommit: return new VesselHandoverCommitMsg();
                case MsgType.BubbleCheckpoint: return new BubbleCheckpointMsg();
                case MsgType.MarketQuery: return new MarketQueryMsg();
                case MsgType.MarketSnapshot: return new MarketSnapshotMsg();
                case MsgType.OperationReceipt: return new OperationReceiptMsg();
                case MsgType.RelayStampedEnvelope: return new RelayStampedEnvelopeMsg();
                case MsgType.ModPacketReliable: return new ModPacketReliableMsg();
                case MsgType.ModPacketUnreliable: return new ModPacketUnreliableMsg();
                case MsgType.ModStateWrite: return new ModStateWriteMsg();
                case MsgType.ModStateDelta: return new ModStateDeltaMsg();
                case MsgType.ModStateBaseline: return new ModStateBaselineMsg();
                case MsgType.ModStreamChunk: return new ModStreamChunkMsg();
                case MsgType.SpawnOptions: return new SpawnOptionsMsg();
                case MsgType.SpawnSelect: return new SpawnSelectMsg();
                case MsgType.ItemOwnership: return new ItemOwnershipMsg();
                case MsgType.CrewRosterState: return new CrewRosterStateMsg();
                case MsgType.CrewActionRequest: return new CrewActionRequestMsg();
                case MsgType.CrewMissionRequest: return new CrewMissionRequestMsg();
                case MsgType.CrewMissionState: return new CrewMissionStateMsg();
                case MsgType.WorldClockState: return new WorldClockStateMsg();
                case MsgType.CargoStorageAge: return new CargoStorageAgeMsg();
                case MsgType.PlayerCharacterState: return new PlayerCharacterStateMsg();
                case MsgType.RecoverVesselRequest: return new RecoverVesselRequestMsg();
                case MsgType.VesselPurchaseOrHouseRequest: return new VesselPurchaseOrHouseRequestMsg();
                case MsgType.VesselLifecycleState: return new VesselLifecycleStateMsg();
                case MsgType.BubbleControlEnvelope: return new BubbleControlEnvelopeMsg();
                case MsgType.WorldAdminEnvelope: return new WorldAdminEnvelopeMsg();
                default: return null;
            }
        }
    }

    /// <summary>Zero-allocation per-message-type traffic counters indexed by MsgType byte value.</summary>
    public static class NetTrafficStats
    {
        public static readonly long[] SentPackets = new long[256];
        public static readonly long[] SentBytes = new long[256];
        public static readonly long[] RecvPackets = new long[256];
        public static readonly long[] RecvBytes = new long[256];
        public static long TotalSentPackets;
        public static long TotalSentBytes;
        public static long TotalRecvPackets;
        public static long TotalRecvBytes;

        internal static void RecordSend(MsgType type, int bytes)
        {
            byte idx = (byte)type;
            SentPackets[idx]++;
            SentBytes[idx] += bytes;
            TotalSentPackets++;
            TotalSentBytes += bytes;
        }

        internal static void RecordRecv(MsgType type, int bytes)
        {
            byte idx = (byte)type;
            RecvPackets[idx]++;
            RecvBytes[idx] += bytes;
            TotalRecvPackets++;
            TotalRecvBytes += bytes;
        }

        public static void Reset()
        {
            Array.Clear(SentPackets, 0, SentPackets.Length);
            Array.Clear(SentBytes, 0, SentBytes.Length);
            Array.Clear(RecvPackets, 0, RecvPackets.Length);
            Array.Clear(RecvBytes, 0, RecvBytes.Length);
            TotalSentPackets = 0;
            TotalSentBytes = 0;
            TotalRecvPackets = 0;
            TotalRecvBytes = 0;
        }
    }

    /// <summary>Convenience send helpers over a LiteNetLib peer.</summary>
    public static class PeerExt
    {
        public const byte InteractiveChannel = 0;
        // Market snapshots can span several fragments. Keep their ordered queue separate from
        // interactive boat/item actions while preserving the order of snapshots and trade receipts.
        public const byte MarketChannel = 1;
        public const byte BulkStateChannel = 2;
        public const byte FileTransferChannel = 3;
        public const byte ChannelCount = 4;

        /// <summary>Diagnostics: (type, bytes) of an Unreliable packet that did not fit one datagram.</summary>
        public static System.Action<MsgType, int> Oversized;

        /// <summary>Fired whenever a reliable datagram is queued to a peer so loss rate tracks reliable + probe traffic.</summary>
        public static event System.Action<NetPeer, int> ReliablePacketSent;

        public static byte ChannelFor(MsgType type, bool oversizedFallback = false)
        {
            switch (type)
            {
                case MsgType.PaintingImageRequest:
                case MsgType.PaintingImageChunk:
                case MsgType.TemplateRequest:
                case MsgType.TemplateChunk:
                case MsgType.TemplateEnd:
#if !THUNDERSTORE
                case MsgType.ModFileRequest:
                case MsgType.ModFileChunk:
                case MsgType.ModFileEnd:
#endif
                case MsgType.ModStreamChunk:
                    return FileTransferChannel;

                case MsgType.DirtState:
                case MsgType.WavePhases:
                case MsgType.JoinBootstrapBegin:
                case MsgType.JoinBootstrapChunk:
                case MsgType.JoinBootstrapEnd:
                case MsgType.FarBoatState:
                case MsgType.FarBoatVisual:
                case MsgType.CrestPrewarmVisual:
                case MsgType.BubbleCheckpoint:
                case MsgType.ModStateDelta:
                case MsgType.ModStateBaseline:
                    return BulkStateChannel;

                case MsgType.TradeBookQuotes:
                case MsgType.MarketQuotes:
                case MsgType.EconomyState:
                case MsgType.EconomyDelta:
                case MsgType.OfficeState:
                case MsgType.MissionJournal:
                case MsgType.MissionReward:
                case MsgType.PostalBoard:
                case MsgType.EconomicEventsState:
                case MsgType.EoTraderFleet:
                case MsgType.TradeSale:
                case MsgType.TradePurchase:
                case MsgType.TradeSaleReceipt:
                case MsgType.WalletState:
                case MsgType.WalletDelta:
                case MsgType.MarketQuery:
                case MsgType.MarketSnapshot:
                case MsgType.OperationReceipt:
                    return MarketChannel;

                default:
                    return oversizedFallback ? BulkStateChannel : InteractiveChannel;
            }
        }

        public static void Send(this NetPeer peer, INetMessage msg, DeliveryMethod method)
        {
            var writer = Protocol.WriteShared(msg);
            int len = writer.Length;
            if (peer.SendWritten(writer, method, msg.Type))
                ReportOversized(msg.Type, len);
        }

        // Dedicated transfer follows previously queued wallet deltas on the same
        // reliable stream. The ordinary Classic/legacy Send still uses Interactive.
        internal static bool SendDedicatedWalletTransfer(this NetPeer peer, MoneyTransferMsg msg)
        {
            if (msg == null || peer?.ConnectionState != ConnectionState.Connected) return false;
            var writer = Protocol.WriteShared(msg);
            peer.Send(writer, MarketChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, writer.Length);
            try { ReliablePacketSent?.Invoke(peer, 1); } catch { }
            return true;
        }

        /// <summary>Sends an already written message (see <see cref="Protocol.Write"/>); one writer can go
        /// to several peers, LiteNetLib copies its bytes. True when it went reliably for being too large;
        /// the caller reports that once (<see cref="ReportOversized"/>).</summary>
        public static bool SendWritten(this NetPeer peer, NetDataWriter writer, DeliveryMethod method)
        {
            MsgType type = writer != null && writer.Length > 0 ? (MsgType)writer.Data[0] : MsgType.Hello;
            return SendWritten(peer, writer, method, type);
        }

        internal static byte ChannelForSend(MsgType type, int payloadLength, int maxSinglePacketSize, DeliveryMethod method,
            out DeliveryMethod actual, out bool upgraded)
        {
            // Voice, radio audio, and mod unreliable stream frames must stay strictly Unreliable on InteractiveChannel and never upgrade or block.
            if (type == MsgType.VoiceData || type == MsgType.RadioAudio || type == MsgType.ModPacketUnreliable)
            {
                upgraded = false;
                actual = DeliveryMethod.Unreliable;
                return InteractiveChannel;
            }
            // LiteNetLib throws on an Unreliable payload above the peer MTU and only fragments reliable
            // channels. Only Unreliable snapshots that spill into ReliableOrdered detour to BulkStateChannel;
            // explicit ReliableOrdered messages on InteractiveChannel keep strict per-channel ordering.
            bool oversized = payloadLength > maxSinglePacketSize;
            upgraded = oversized && method == DeliveryMethod.Unreliable;
            actual = upgraded ? DeliveryMethod.ReliableOrdered : method;
            return ChannelFor(type, upgraded);
        }

        private static bool SendWritten(this NetPeer peer, NetDataWriter writer, DeliveryMethod method, MsgType type)
        {
            int maxSingle = peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable);
            if ((type == MsgType.VoiceData || type == MsgType.RadioAudio || type == MsgType.ModPacketUnreliable) && writer.Length > maxSingle)
                return false;
            byte channel = ChannelForSend(type, writer.Length, maxSingle, method, out DeliveryMethod actual, out bool upgraded);
            peer.Send(writer, channel, actual);
            NetTrafficStats.RecordSend(type, writer.Length);
            if (actual != DeliveryMethod.Unreliable)
            {
                try
                {
                    int safeMax = System.Math.Max(1, maxSingle);
                    int segments = System.Math.Max(1, (writer.Length + safeMax - 1) / safeMax);
                    ReliablePacketSent?.Invoke(peer, segments);
                }
                catch { }
            }
            return upgraded;
        }

        public static void ReportOversized(MsgType type, int bytes)
        {
            try { Oversized?.Invoke(type, bytes); } catch { }
        }
    }
}
