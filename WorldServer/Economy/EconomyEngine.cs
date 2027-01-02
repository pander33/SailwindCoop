using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Single-writer WAL-backed transactional engine for wallets, shops, markets, missions,
    /// boat purchases, shipyard refits, and compound item conversions.
    /// Zero Unity dependencies.
    /// </summary>
    public sealed partial class EconomyEngine
    {
        private object _txLock = new object();
        private readonly WorldDatabase _db;
        private readonly WalJournal _wal;
        private readonly ReceiptCache _receipts;
        private bool _replayingWal;
        internal ServerPluginHost PluginHooks;
        internal WalTransactionService WalTx;
        internal PortCatalogService Ports;
        internal VesselCatalogService VesselCatalog;
        internal ServerEventBus EventBus;
        private string _ambientPluginGuid;

        internal string AmbientPluginGuid
        {
            get => WalTx != null && !string.IsNullOrEmpty(WalTx.AmbientPluginGuid) ? WalTx.AmbientPluginGuid : _ambientPluginGuid;
            set
            {
                _ambientPluginGuid = value;
                if (WalTx != null) WalTx.AmbientPluginGuid = value;
            }
        }

        internal void BindTransactionService(WalTransactionService walTx)
        {
            if (walTx == null) return;
            WalTx = walTx;
            _txLock = walTx.SyncRoot;
            walTx.RegisterFallbackReplayHandler(ApplyWalReplayCore);
        }

        internal bool TryRunVesselSpawnPlanningHook(ref VesselSpawnPlan plan, int prefabIndex, bool isStarterSpawn, out string denyReason)
        {
            denyReason = "";
            if (EventBus == null || !EventBus.HasSubscribers<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>())
                return true;
            var evt = new SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent
            {
                PortIndex = plan.PortIndex,
                PrefabIndex = prefabIndex,
                IsStarterSpawn = isStarterSpawn,
                Position = new SailwindCoop.Server.Contracts.WorldVec3(plan.RealPos.x, plan.RealPos.y, plan.RealPos.z),
                Rotation = new SailwindCoop.Server.Contracts.WorldQuat(plan.Rot.x, plan.Rot.y, plan.Rot.z, plan.Rot.w),
                AnchorSet = plan.AnchorSet,
                AnchorLength = plan.AnchorLength,
                NeedsInitialDockMooring = plan.NeedsInitialDockMooring,
            };
            EventBus.Publish(evt);
            if (evt.Verdict.IsDenied)
            {
                denyReason = evt.Verdict.Reason;
                return false;
            }
            if (evt.Modified)
            {
                var pos = new Vector3(evt.Position.X, evt.Position.Y, evt.Position.Z);
                if (!IsFiniteVec3(pos)) pos = plan.RealPos;
                Quaternion rot = NormalizeQuatOrIdentity(new Quaternion(evt.Rotation.X, evt.Rotation.Y, evt.Rotation.Z, evt.Rotation.W));
                float anchorLen = float.IsNaN(evt.AnchorLength) || float.IsInfinity(evt.AnchorLength)
                    ? plan.AnchorLength
                    : Math.Max(0f, Math.Min(1f, evt.AnchorLength));
                WorldDatabase.StarterPierBerth berth = default;
                bool dock = evt.NeedsInitialDockMooring &&
                    VesselSpawnService.TryIdentifyPierBerth(pos, out berth, Ports?.ExtraBerths);
                bool missingPier = evt.NeedsInitialDockMooring && !dock;
                plan = new VesselSpawnPlan(
                    pos, rot, !dock && (evt.AnchorSet || missingPier),
                    dock ? 0f : missingPier ? VesselSpawnService.DefaultAnchorageAnchorLength : anchorLen,
                    dock, usedPierBerth: dock, portIndex: evt.PortIndex, pierBerth: berth);
            }
            return true;
        }

        public bool IsSingleCrewMode { get; set; }

        internal object TxSyncRoot => _txLock;

        public EconomyEngine(WorldDatabase db, WalJournal wal, ReceiptCache receipts, bool isSingleCrewMode = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = wal ?? throw new ArgumentNullException(nameof(wal));
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            IsSingleCrewMode = isSingleCrewMode;
            BindTransactionService(new WalTransactionService(_db, _wal, _receipts, readOnlyMode: false));
        }

        internal EconomyEngine(WorldDatabase db, ReceiptCache receipts, bool isSingleCrewMode, bool readOnlyMode)
        {
            if (!readOnlyMode)
                throw new ArgumentException("Use public constructor when WAL writer is active.", nameof(readOnlyMode));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = null;
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            IsSingleCrewMode = isSingleCrewMode;
            BindTransactionService(new WalTransactionService(_db, null, _receipts, readOnlyMode: true));
        }

        internal static bool SharesTreasury(CrewRecord crew, bool singleCrewWorld) =>
            singleCrewWorld && crew.IsGlobalSingleCrew || crew.UseSharedTreasury &&
            (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1);

        public int[] ResolveActiveWallet(PlayerRecord player, out CrewRecord sharedCrew)
        {
            sharedCrew = null;
            if (player == null) return null;
            if (_db.Crews.TryGetValue(player.CrewId, out CrewRecord crew) && crew != null &&
                SharesTreasury(crew, !_replayingWal && IsSingleCrewMode))
            {
                sharedCrew = crew;
                return crew.Treasury;
            }
            return player.Currencies;
        }

        public void ApplyWalReplay(WalRecord record)
        {
            if (record == null) return;
            if (WalTx != null && WalTx.TryReplayCustom(record))
            {
                lock (_txLock)
                {
                    if (record.OperationId > _db.LastOperationId)
                        AdvanceOp(record.OperationId);
                }
                return;
            }
            ApplyWalReplayCore(record);
        }

        internal void ApplyWalReplayCore(WalRecord record)
        {
            if (record == null) return;
            lock (_txLock)
            {
                if (record.OperationId <= _db.LastOperationId) return;
                var kind = (WalOpKind)record.OpKind;
                if (!Enum.IsDefined(typeof(WalOpKind), kind) || kind == WalOpKind.None ||
                    record.Facts == null || record.Facts.Length == 0)
                    throw new InvalidDataException("Unsupported or missing required WAL facts for operation kind " + record.OpKind + ".");
                if (kind == WalOpKind.VanillaExchange || kind == WalOpKind.EconomyOfficeWages ||
                    kind == WalOpKind.EconomyRental || kind == WalOpKind.PairedEconomyMarket ||
                    kind == WalOpKind.ModStateTransaction || kind == WalOpKind.DurableRescueV1 ||
                    kind == WalOpKind.NativeLampSocketV1 || kind == WalOpKind.NativeWallV1 || kind == WalOpKind.HandTransferV1 || kind == WalOpKind.NativeConsumptionV1 ||
                    kind == WalOpKind.DiceMatchV1)
                    throw new InvalidDataException("Required typed WAL replay handler is missing for " + kind + ".");

                _replayingWal = true;
                try
                {
                using (var ms = new MemoryStream(record.Facts, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte tag = br.ReadByte();
                    bool strictTransferReplay = WalTx?.StrictTransferReplay == true;
                    if (record.OpKind == (ushort)WalOpKind.ManagedCarrier && tag != ManagedCarrierWalTag)
                        throw new InvalidDataException("Invalid managed carrier WAL tag.");
                    if (record.OpKind == (ushort)WalOpKind.CargoCheckout && tag != CargoCheckoutWalTag)
                        throw new InvalidDataException("Invalid cargo checkout WAL tag.");
                    if (record.OpKind == (ushort)WalOpKind.ModConsumable && tag != ConsumableWalTag && tag != WorldContentWalTag)
                        throw new InvalidDataException("Invalid consumable WAL tag.");
                    if (record.OpKind == (ushort)WalOpKind.DiceEscrow && tag != DiceEscrowWalTag && tag != LegacyDiceEscrowWalTag)
                        throw new InvalidDataException("Invalid dice escrow WAL tag.");
                    switch (tag)
                    {
                        case 1:
                        {
                            Guid fromId = new Guid(br.ReadBytes(16));
                            Guid toId = new Guid(br.ReadBytes(16));
                            int cur = br.ReadInt32();
                            int amt = br.ReadInt32();
                            ApplyWalletTransfer(fromId, toId, cur, amt, record.OperationId);
                            break;
                        }
                        case 2:
                        {
                            Guid buyerId = new Guid(br.ReadBytes(16));
                            int portId = br.ReadInt32();
                            string merchant = br.ReadString();
                            int slotKey = br.ReadInt32();
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            uint itemId = br.ReadUInt32();
                            int prefab = br.ReadInt32();
                            Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyShopBuy(buyerId, portId, merchant, slotKey, price, cur, itemId, prefab, pos, record.OperationId);
                            break;
                        }
                        case 3:
                        {
                            Guid buyerId = new Guid(br.ReadBytes(16));
                            int portId = br.ReadInt32();
                            int berth = br.ReadInt32();
                            Guid vesId = new Guid(br.ReadBytes(16));
                            ushort boatIdx = br.ReadUInt16();
                            int prefab = br.ReadInt32();
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            Vector3 pos = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyBoatPurchase(buyerId, portId, berth, vesId, boatIdx, prefab, price, cur, pos, record.OperationId);
                            break;
                        }
                        case 4:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid vid = new Guid(br.ReadBytes(16));
                            int cost = br.ReadInt32();
                            int cur = br.ReadInt32();
                            uint gen = br.ReadUInt32();
                            int pLen = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 4 parts");
                            int[] parts = new int[pLen];
                            for (int i = 0; i < pLen; i++) parts[i] = br.ReadInt32();
                            int cLen = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 4 colors");
                            int[] colors = new int[cLen];
                            for (int i = 0; i < cLen; i++) colors[i] = br.ReadInt32();
                            ApplyShipyardRefit(pid, vid, cost, cur, gen, parts, colors, record.OperationId);
                            break;
                        }
                        case 5:
                        {
                            Guid sellerId = new Guid(br.ReadBytes(16));
                            br.ReadInt32(); // portId
                            int cur = br.ReadInt32();
                            int payout = br.ReadInt32();
                            int count = ReadCheckedWalCount(br, ms, 4096, 4, "WAL case 5 items");
                            uint[] ids = new uint[count];
                            for (int i = 0; i < count; i++) ids[i] = br.ReadUInt32();
                            ApplyTradeSale(sellerId, cur, payout, ids, record.OperationId);
                            break;
                        }
                        case 6:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid cid = new Guid(br.ReadBytes(16));
                            Guid contractId = new Guid(br.ReadBytes(16));
                            int origin = br.ReadInt32();
                            int dest = br.ReadInt32();
                            int prefab = br.ReadInt32();
                            int cnt = ReadCheckedWalCount(br, ms, 1024, 4, "WAL case 6 cargo");
                            int price = br.ReadInt32();
                            int cur = br.ReadInt32();
                            int due = br.ReadInt32();
                            Vector3 dock = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            uint[] ids = new uint[cnt];
                            for (int i = 0; i < cnt; i++) ids[i] = br.ReadUInt32();
                            ApplyMissionAccept(pid, cid, contractId, origin, dest, prefab, cnt, price, cur, due, dock, ids, record.OperationId);
                            break;
                        }
                        case 7:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            Guid cid = new Guid(br.ReadBytes(16));
                            uint cargoId = br.ReadUInt32();
                            ApplyMissionDeliver(pid, cid, cargoId, record.OperationId);
                            break;
                        }
                        case 8:
                        {
                            br.ReadBytes(16);
                            int cCount = ReadCheckedWalCount(br, ms, 512, 4, "WAL case 8 consumed");
                            uint[] consumed = new uint[cCount];
                            for (int i = 0; i < cCount; i++) consumed[i] = br.ReadUInt32();
                            int nCount = ReadCheckedWalCount(br, ms, 512, 8, "WAL case 8 new");
                            uint[] newIds = new uint[nCount];
                            int[] prefabs = new int[nCount];
                            for (int i = 0; i < nCount; i++)
                            {
                                newIds[i] = br.ReadUInt32();
                                prefabs[i] = br.ReadInt32();
                            }
                            Vector3 spawn = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ApplyCompoundItemOp(consumed, newIds, prefabs, spawn, record.OperationId);
                            break;
                        }
                        case ItemTradeFacts:
                        case ItemTradeCartFacts:
                            ReplayItemTrade(br, record, recordsCartOwner: tag == ItemTradeCartFacts);
                            break;
                        case 9:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            int cur = br.ReadInt32();
                            int delta = br.ReadInt32();
                            byte targetMode = ms.Position < ms.Length ? br.ReadByte() : (byte)0;
                            bool allowDebt = ms.Position < ms.Length && br.ReadBoolean();
                            ApplyBalanceDelta(pid, cur, delta, record.OperationId, targetMode, allowDebt);
                            break;
                        }
                        case 10:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            string pName = br.ReadString();
                            string pAvatar = br.ReadString();
                            bool sharedTreasury = ms.Position < ms.Length && br.ReadBoolean();
                            bool deferStarter = ms.Position < ms.Length && br.ReadBoolean();
                            Guid explicitCrewId = (ms.Position + 16 <= ms.Length) ? new Guid(br.ReadBytes(16)) : Guid.Empty;
                            _db.GetOrCreatePlayerWithOptions(pid, pName, pAvatar, sharedTreasury, deferStarter, explicitCrewId);
                            AdvanceOp(record.OperationId);
                            break;
                        }
                        case 11:
                        {
                            if (record.Facts.Length >= 2 &&
                                (record.Facts[1] == (byte)CrewMutationSubOp.ItemCommittedCartV1 ||
                                 record.Facts[1] == (byte)CrewMutationSubOp.ResetPlayerCartV1) &&
                                kind != WalOpKind.CrewMutation)
                                throw new InvalidDataException("Invalid cart WAL operation kind.");
                            // New workbench facts may not ride a legacy operation kind.
                            if(record.Facts.Length >= 2 && ((record.Facts[1] >= 60 && record.Facts[1] <= 62) || record.Facts[1] == 65 || record.Facts[1] == 66) && record.OpKind != (ushort)WalOpKind.CrewMutation)
                                throw new InvalidDataException("Invalid admin workbench WAL operation kind.");
                            ReplayCrewMutation(br, ms, record.OperationId,record.PlayerId,record.UtcMs);
                            break;
                        }
                        case ManagedCarrierWalTag:
                        {
                            ReplayManagedCarrier(br, record);
                            break;
                        }
                        case CargoCheckoutWalTag:
                        {
                            ReplayCargoCheckout(br, record);
                            break;
                        }
                        case ConsumableWalTag:
                        {
                            ReplayConsumable(br, record);
                            break;
                        }
                        case WorldContentWalTag:
                        {
                            ReplayConsumable(br, record, worldContent: true);
                            break;
                        }
                        case LegacyDiceEscrowWalTag:
                        case DiceEscrowWalTag:
                        {
                            ReplayDiceEscrow(br, record, tag);
                            break;
                        }
                        case 12:
                        {
                            ReplayCrewMissionMutation(br, record.OperationId);
                            break;
                        }
                        case NativeShipyardFacts:
                        case DurablePaidShipyardFacts:
                        {
                            ReplayNativeShipyard(br, record, tag == DurablePaidShipyardFacts);
                            break;
                        }
                        case NativeOnsenFactsV1:
                        {
                            ReplayNativeOnsenPurchase(record, br);
                            break;
                        }
                        case CanonicalAcceptFactsV1:
                        case CanonicalAcceptOfficeFactsV1:
                        {
                            if (kind != WalOpKind.MissionAccept)
                                throw new InvalidDataException("Invalid canonical mission WAL kind.");
                            ReadCanonicalMissionAcceptance(br, record.PlayerId, tag == CanonicalAcceptOfficeFactsV1);
                            AdvanceOp(record.OperationId);
                            break;
                        }
                        default:
                            throw new InvalidDataException("A world operation uses an unsupported facts format.");
                    }
                    if (strictTransferReplay && ms.Position != ms.Length)
                        throw new InvalidDataException("A world operation contains unconsumed facts.");
                }
                }
                finally
                {
                    _replayingWal = false;
                }
            }
        }

        private static int ReadCheckedWalCount(BinaryReader br, Stream stream, int maxCount, int elemBytes, string context)
            => WalFactsCodec.ReadCheckedCount(br, stream, maxCount, elemBytes, context);

        private static bool IsFiniteFloat(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal bool TryGetExternalCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg cached)
            => TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out cached);

        internal bool TryGetExternalCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs,
            out OperationReceiptMsg cached, out ushort opKind)
        {
            lock (_txLock)
                return WalTx.TryGetCachedReceiptLocked(playerId, requestGuid, nowUtcMs, out cached, out opKind);
        }

        internal OperationReceiptMsg CommitExternalWalTransaction(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            return CommitAndReceipt(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);
        }

        internal void AdvanceExternalOp(ulong opId) => AdvanceOp(opId);

        private OperationReceiptMsg CommitAndReceipt(
            WalOpKind kind,
            Guid playerId,
            Guid requestGuid,
            long nowUtcMs,
            byte[] facts,
            byte[] resultPayload,
            Action<ulong> applyAction)
        {
            return WalTx.CommitAndReceiptLocked(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);
        }

        private bool TryGetCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg msg)
        {
            return WalTx.TryGetCachedReceiptLocked(playerId, requestGuid, nowUtcMs, out msg);
        }

        private OperationReceiptMsg RejectedReceipt(Guid requestGuid, OperationReceiptStatus status, string message)
        {
            return new OperationReceiptMsg
            {
                OperationId = 0UL,
                ClientRequestGuid = requestGuid,
                Status = (byte)status,
                DomainRevision = _db.DomainRevision,
                ResultPayload = Encoding.UTF8.GetBytes(message ?? ""),
            };
        }

        private void ApplyWalletTransfer(Guid fromId, Guid toId, int currency, int amount, ulong opId)
        {
            if (_db.Players.TryGetValue(fromId, out PlayerRecord s) &&
                _db.Players.TryGetValue(toId, out PlayerRecord r))
            {
                int[] sw = ResolveActiveWallet(s, out _);
                int[] rw = ResolveActiveWallet(r, out _);
                if (!ReferenceEquals(sw, rw) && currency >= 0 && currency < 4)
                {
                    sw[currency] = Math.Max(0, SaturatingAdd(sw[currency], -amount));
                    rw[currency] = SaturatingAdd(rw[currency], amount);
                }
            }
            AdvanceOp(opId);
        }

        private static int SaturatingAdd(int a, int b) => WalFactsCodec.SaturatingAdd(a, b);

        private void ApplyBalanceDelta(Guid playerId, int currencyIndex, int deltaAmount, ulong opId, byte targetMode = 0, bool allowDebt = false)
        {
            if (currencyIndex >= 0 && currencyIndex < 4 && _db.Players.TryGetValue(playerId, out PlayerRecord p))
            {
                int[] target = TryResolveExplicitWalletTarget(p, targetMode);
                if (target != null && currencyIndex < target.Length)
                {
                    int sum = SaturatingAdd(target[currencyIndex], deltaAmount);
                    target[currencyIndex] = allowDebt ? sum : Math.Max(0, sum);
                }
            }
            AdvanceOp(opId);
        }

        // ------------------------------------------------------------------
        // Crews, Spawn Allocation, Personal Reserve & Crew Mission WAL Ops
        // ------------------------------------------------------------------

        private enum CrewMutationSubOp : byte
        {
            CompleteInitialSpawn = 1,
            CreateOrRename = 2,
            JoinCrew = 3,
            LeaveToSolo = 4,
            PromoteLeader = 5,
            SetSharedTreasury = 6,
            DepositToTreasury = 7,
            AssignVesselToCrew = 8,
            TeleportPlayerToVessel = 9,
            ReconcileSingleCrewPlayer = 10,
            RegisterSceneVessel = 11,
            DemoteGlobalSingleCrew = 12,
            ResetPlayer = 13,
            SyncPlayerReputation = 14,
            ClaimStarterSet = 15,
            PurchaseHouse = 16,
            SellVessel = 17,
            RenameVessel = 18,
            WithdrawFromTreasury = 19,
            ApplyCrewReputation = 20,
            PurchaseCloneVessel = 21,
            ApplyVesselRefit = 22,
            TransferVesselToCrew = 23,
            UnlockOnsen = 24,
            ClaimStarterBoat = 25,
            StoreIdleStarterVessel = 26,
            RestoreStoredVessel = 27,
            CreditMissionReward = 28,
            TeamPolicy = 29,
            TeamApplication = 30,
            ItemAccess = 31,
            JoinAndCancel = 32,
            LeaveAndDisband = 33,
            VesselAccess = 34,
            AdminVessel = 35,
            PluginAdjustTreasury = 36,
            PluginCreateContract = 37,
            PluginCompleteContract = 38,
            PluginSpawnVessel = 39,
            PluginItemMutation = 40,
            AdminItemMove = 41,
            AdminItemDelete = 42,
            AdminVesselPurge = 43,
            AdminHouse = 44,
            AdminPlayerEvacuate = 45,
            AdminPlayerPurge = 46,
            AdminVesselTransfer = 47,
            AdminReceipt = 48,
            ClaimPendingVanillaOwnerImport = 49,
            PreparedMissionDelivery = 50,
            BoundMissionCargo = 51,
            OfflineMissionDays = 52,
            GrantStarterItems = 53,
            EnsureHostCrew = 54,
            FormerLeaderDespawn = 55,
            WorldContentStarterBelt = 56,
            ItemCommitted = 57,
            GrantCoopGuideBelt = 58,
            CompleteInitialSpawnWithLegacyCharacter = 59,
            AdminSpawnBatch = 60,
            AdminNativeVesselSpawn = 61,
            AdminQuarantine = 62,
            AdminPlayerVesselMove = 65,
            ReplaceHeraldScroll = 63,
            AdminWallet = 64, // legacy replay only, before a physical downgrade fence existed
            AdminWalletFenced = 66, // 65 reserved for player + vessel movement
            AdminVesselV2 = 67,
            AdminPlayerEvacuateToVessel = 68,
            AdminVesselAccess = 69,
            AdminItemTrash = 70,
            AdminItemRestore = 71,
            AdminItemTrashEmpty = 72,
            AdminMissionChange = 73,
            AdminRescueBundle = 74,
            ItemCommittedCartV1 = 75,
            ResetPlayerCartV1 = 76,
        }

        private void AdvanceOp(ulong opId)
        {
            _db.LastOperationId = opId;
            _db.DomainRevision++;
        }

        private void NotifyCommittedCrewEconomyOp(
            ulong opId,
            WalOpKind opKind,
            Guid playerId,
            int portId,
            long amountOrDelta,
            int currencyIndex,
            ushort targetBoatIndex,
            long nowUtcMs)
        {
            if (PluginHooks == null || opId == 0UL)
                return;

            string playerName = "";
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord pr) && pr != null)
                playerName = SanitizePlayerName(pr.Name);

            PluginHooks.NotifyAfterEconomyOpCommitted(new EconomyOpCommittedContext
            {
                OperationId = opId,
                UtcMs = nowUtcMs,
                OpKind = opKind,
                PlayerId = playerId,
                PlayerName = playerName,
                PortId = portId,
                AmountOrDelta = amountOrDelta,
                CurrencyIndex = currencyIndex,
                ItemCount = 0,
                TargetBoatIndex = targetBoatIndex,
                SourcePluginGuid = AmbientPluginGuid ?? "",
            });
        }

        private void NotifyCommittedEconomyOp(
            OperationReceiptMsg receipt,
            WalOpKind opKind,
            Guid playerId,
            int portId,
            long amountOrDelta,
            int currencyIndex,
            int itemCount,
            ushort targetBoatIndex,
            long nowUtcMs)
        {
            if (PluginHooks == null || receipt == null || receipt.Status != (byte)OperationReceiptStatus.Applied)
                return;

            string playerName = "";
            if (playerId != Guid.Empty && _db.Players.TryGetValue(playerId, out PlayerRecord pr) && pr != null)
                playerName = SanitizePlayerName(pr.Name);

            PluginHooks.NotifyAfterEconomyOpCommitted(new EconomyOpCommittedContext
            {
                OperationId = receipt.OperationId,
                UtcMs = nowUtcMs,
                OpKind = opKind,
                PlayerId = playerId,
                PlayerName = playerName,
                PortId = portId,
                AmountOrDelta = amountOrDelta,
                CurrencyIndex = currencyIndex,
                ItemCount = itemCount,
                TargetBoatIndex = targetBoatIndex,
                SourcePluginGuid = AmbientPluginGuid ?? "",
            });
        }

        private static string SanitizePlayerName(string raw) => WalFactsCodec.SanitizePlayerName(raw);

        private static string SanitizeVesselName(string raw) => WalFactsCodec.SanitizeVesselName(raw);

        private static ShopShelfState FindShelf(PortMarketRecord port, string merchantKey, int slotKey)
        {
            for (int i = 0; i < port.Shelves.Count; i++)
            {
                ShopShelfState s = port.Shelves[i];
                if (s.SlotKey == slotKey && string.Equals(s.MerchantKey, merchantKey ?? "", StringComparison.Ordinal))
                    return s;
            }
            return null;
        }

        private static BoatListingRecord FindBoatListing(PortMarketRecord port, int berthKey)
        {
            for (int i = 0; i < port.BoatListings.Count; i++)
            {
                if (port.BoatListings[i].BerthKey == berthKey)
                    return port.BoatListings[i];
            }
            return null;
        }

        private uint PeekNextItemId()
        {
            uint candidate = _db.NextItemId == 0 ? 1u : _db.NextItemId;
            while (_db.Items.ContainsKey(candidate) || candidate == 0) candidate++;
            return candidate;
        }

        private uint[] PeekNextItemIds(int count)
        {
            var result = new uint[count];
            uint candidate = _db.NextItemId == 0 ? 1u : _db.NextItemId;
            for (int i = 0; i < count; i++)
            {
                while (_db.Items.ContainsKey(candidate) || candidate == 0) candidate++;
                result[i] = candidate++;
            }
            return result;
        }

        public bool HasOrphanedImportedAssets()
        {
            lock (_txLock)
            {
                return HasOrphanedImportedAssetsLocked();
            }
        }

        private bool HasOrphanedImportedAssetsLocked()
        {
            foreach (var v in _db.Vessels.Values)
            {
                if (v != null && !v.AdminStored && (v.OwnerCrewId == Guid.Empty || !_db.Crews.ContainsKey(v.OwnerCrewId)))
                    return true;
            }
            foreach (var kv in _db.OwnedHouses)
            {
                if (kv.Value == Guid.Empty || !_db.Crews.ContainsKey(kv.Value))
                    return true;
            }
            return false;
        }

        private static byte[] EncodeFacts(Action<BinaryWriter> write) => WalFactsCodec.EncodeFacts(write);
    }
}
