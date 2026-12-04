using System;
using LiteNetLib;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Single (de)serialization entry point (F1). Every packet on the wire is:
    ///   [ byte msgType ][ message payload ]
    /// Bump <see cref="Version"/> whenever the wire format of any message changes
    /// in a non-backward-compatible way; the handshake compares versions and a
    /// mismatch is rejected with a clear reason.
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
        public const int Version = 125;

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
        public static INetMessage ReadBody(MsgType type, NetDataReader r)
        {
            INetMessage msg = Create(type);
            if (msg == null) return null;
            try
            {
                msg.Deserialize(r);
                // LiteNetLib getters can read beyond the logical packet length when the
                // pooled backing array is larger; do not accept those stale buffer bytes.
                if (r.AvailableBytes < 0) throw new System.IO.InvalidDataException("Read past packet boundary");
            }
            catch (Exception e)
            {
                // Throttled: a corrupt or spoofed UDP stream on the port would otherwise write a line
                // per datagram. ShouldReport increments first, so nothing is built when suppressed.
#if PROTOCOL_SMOKE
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
                case MsgType.Hello: return new HelloMsg();
                case MsgType.HelloAck: return new HelloAckMsg();
                case MsgType.Reject: return new RejectMsg();
                case MsgType.Disconnect: return new DisconnectMsg();
                case MsgType.TimeSync: return new TimeSyncMsg();
                case MsgType.PlayerState: return new PlayerStateMsg();
                case MsgType.BoatState: return new BoatStateMsg();
                case MsgType.EnvState: return new EnvStateMsg();
                case MsgType.PauseRequest: return new PauseRequestMsg();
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
                case MsgType.MooringCarryState: return new MooringCarryStateMsg();
                case MsgType.ChartRequest: return new ChartRequestMsg();
                case MsgType.ChartState: return new ChartStateMsg();
                case MsgType.ChartCursor: return new ChartCursorMsg();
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
                case MsgType.EconomyState: return new EconomyStateMsg();
                case MsgType.EconomyDelta: return new EconomyDeltaMsg();
                case MsgType.FinancedCargo: return new FinancedCargoMsg();
                case MsgType.OfficeState: return new OfficeStateMsg();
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
                case MsgType.SaveSnapshotBegin: return new SaveSnapshotBeginMsg();
                case MsgType.SaveSnapshotChunk: return new SaveSnapshotChunkMsg();
                case MsgType.SaveSnapshotEnd: return new SaveSnapshotEndMsg();
                case MsgType.ClientWorldLoaded: return new ClientWorldLoadedMsg();
                case MsgType.RodState: return new RodStateMsg();
                case MsgType.WavePhases: return new WavePhasesMsg();
                case MsgType.NpcBoatState: return new NpcBoatStateMsg();
                case MsgType.SessionRoster: return new SessionRosterMsg();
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
                // Stage 1+ message bodies are registered here as they land.
                default: return null;
            }
        }
    }

    /// <summary>Convenience send helpers over a LiteNetLib peer.</summary>
    public static class PeerExt
    {
        // Market snapshots can span several fragments. Keep their ordered queue separate from
        // item/boat actions while preserving the order of snapshots and trade acknowledgements.
        internal const byte MarketChannel = 1;

        /// <summary>Diagnostics: (type, bytes) of an Unreliable packet that did not fit one datagram.</summary>
        public static System.Action<MsgType, int> Oversized;

        /// <summary>Fired whenever a reliable datagram is queued to a peer so loss rate tracks reliable + probe traffic.</summary>
        public static event System.Action<NetPeer, int> ReliablePacketSent;

        public static void Send(this NetPeer peer, INetMessage msg, DeliveryMethod method)
        {
            var writer = Protocol.WriteShared(msg);
            int len = writer.Length;
            if (peer.SendWritten(writer, method, msg.Type == MsgType.EconomyState ? MarketChannel : (byte)0))
                ReportOversized(msg.Type, len);
        }

        /// <summary>Sends an already written message (see <see cref="Protocol.Write"/>); one writer can go
        /// to several peers, LiteNetLib copies its bytes. True when it went reliably for being too large;
        /// the caller reports that once (<see cref="ReportOversized"/>).</summary>
        public static bool SendWritten(this NetPeer peer, NetDataWriter writer, DeliveryMethod method)
            => SendWritten(peer, writer, method, 0);

        private static bool SendWritten(this NetPeer peer, NetDataWriter writer, DeliveryMethod method, byte channel)
        {
            // LiteNetLib throws on an Unreliable payload above the peer MTU and only fragments reliable
            // channels. A snapshot that outgrew one datagram (a large hull's ControlState) is still
            // delivered, in order, instead of failing every send. The MTU is per peer.
            bool oversized = method == DeliveryMethod.Unreliable && writer.Length > peer.GetMaxSinglePacketSize(method);
            DeliveryMethod actual = oversized ? DeliveryMethod.ReliableOrdered : method;
            peer.Send(writer, channel, actual);
            if (actual != DeliveryMethod.Unreliable)
            {
                try
                {
                    int maxSingle = System.Math.Max(1, peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable));
                    int segments = System.Math.Max(1, (writer.Length + maxSingle - 1) / maxSingle);
                    ReliablePacketSent?.Invoke(peer, segments);
                }
                catch { }
            }
            return oversized;
        }

        public static void ReportOversized(MsgType type, int bytes)
        {
            try { Oversized?.Invoke(type, bytes); } catch { }
        }
    }
}
