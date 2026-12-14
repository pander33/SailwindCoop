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
        }

        internal EconomyEngine(WorldDatabase db, ReceiptCache receipts, bool isSingleCrewMode, bool readOnlyMode)
        {
            if (!readOnlyMode)
                throw new ArgumentException("Use public constructor when WAL writer is active.", nameof(readOnlyMode));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _wal = null;
            _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
            IsSingleCrewMode = isSingleCrewMode;
        }

        public int[] ResolveActiveWallet(PlayerRecord player, out CrewRecord sharedCrew)
        {
            sharedCrew = null;
            if (player == null) return null;
            if (_db.Crews.TryGetValue(player.CrewId, out CrewRecord crew) && crew != null &&
                ((!_replayingWal && IsSingleCrewMode && crew.IsGlobalSingleCrew) || (crew.UseSharedTreasury &&
                 (crew.IsGlobalSingleCrew || crew.IsExplicitTeam || crew.MemberPlayerIds.Count > 1))))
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
                if (record.Facts == null || record.Facts.Length == 0)
                {
                    _db.LastOperationId = record.OperationId;
                    _db.DomainRevision++;
                    return;
                }

                _replayingWal = true;
                try
                {
                using (var ms = new MemoryStream(record.Facts, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte tag = br.ReadByte();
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
                        case 9:
                        {
                            Guid pid = new Guid(br.ReadBytes(16));
                            int cur = br.ReadInt32();
                            int delta = br.ReadInt32();
                            byte targetMode = ms.Position < ms.Length ? br.ReadByte() : (byte)0;
                            ApplyBalanceDelta(pid, cur, delta, record.OperationId, targetMode);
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
                            ReplayCrewMutation(br, ms, record.OperationId);
                            break;
                        }
                        case 12:
                        {
                            ReplayCrewMissionMutation(br, record.OperationId);
                            break;
                        }
                    }
                }
                }
                finally
                {
                    _replayingWal = false;
                }
            }
        }

        private static int ReadCheckedWalCount(BinaryReader br, Stream stream, int maxCount, int elemBytes, string context)
        {
            if (stream.Length - stream.Position < sizeof(int))
                throw new InvalidDataException("Truncated " + context + " count.");
            int count = br.ReadInt32();
            long remaining = stream.Length - stream.Position;
            if (count < 0 || count > maxCount || (long)count * elemBytes > remaining)
                throw new InvalidDataException(context + " count out of bounds: " + count);
            return count;
        }

        private static bool IsFiniteFloat(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        internal bool TryGetExternalCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg cached)
            => TryGetCachedReceipt(playerId, requestGuid, nowUtcMs, out cached);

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
            if (WalTx != null)
                return WalTx.CommitAndReceiptLocked(kind, playerId, requestGuid, nowUtcMs, facts, resultPayload, applyAction);

            ulong nextOpId = Math.Max(_wal.LastOperationId, _db.LastOperationId) + 1;
            uint nextRev = _db.DomainRevision + 1;

            var walRec = new WalRecord
            {
                OperationId = nextOpId,
                OpKind = (ushort)kind,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                UtcMs = nowUtcMs,
                Facts = facts,
                Receipt = resultPayload ?? Array.Empty<byte>(),
            };
            _wal.Append(walRec);

            applyAction(nextOpId);

            var receiptRec = new OperationReceiptRecord
            {
                OperationId = nextOpId,
                PlayerId = playerId,
                ClientRequestGuid = requestGuid,
                OpKind = (ushort)kind,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = nextRev,
                UtcMs = nowUtcMs,
                ResultPayload = resultPayload ?? Array.Empty<byte>(),
            };
            _receipts.Add(receiptRec);

            return new OperationReceiptMsg
            {
                OperationId = receiptRec.OperationId,
                ClientRequestGuid = receiptRec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.Applied,
                DomainRevision = receiptRec.DomainRevision,
                ResultPayload = receiptRec.ResultPayload,
            };
        }

        private bool TryGetCachedReceipt(Guid playerId, Guid requestGuid, long nowUtcMs, out OperationReceiptMsg msg)
        {
            if (WalTx != null)
                return WalTx.TryGetCachedReceiptLocked(playerId, requestGuid, nowUtcMs, out msg);

            msg = null;
            if (!_receipts.TryGet(playerId, requestGuid, nowUtcMs, out OperationReceiptRecord rec))
                return false;
            msg = new OperationReceiptMsg
            {
                OperationId = rec.OperationId,
                ClientRequestGuid = rec.ClientRequestGuid,
                Status = (byte)OperationReceiptStatus.DuplicateCached,
                DomainRevision = rec.DomainRevision,
                ResultPayload = rec.ResultPayload ?? Array.Empty<byte>(),
            };
            return true;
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

        private static int SaturatingAdd(int a, int b)
        {
            long sum = (long)a + b;
            if (sum > int.MaxValue) return int.MaxValue;
            if (sum < int.MinValue) return int.MinValue;
            return (int)sum;
        }

        private void ApplyBalanceDelta(Guid playerId, int currencyIndex, int deltaAmount, ulong opId, byte targetMode = 0)
        {
            if (currencyIndex >= 0 && currencyIndex < 4 && _db.Players.TryGetValue(playerId, out PlayerRecord p))
            {
                int[] target = TryResolveExplicitWalletTarget(p, targetMode);
                if (target != null && currencyIndex < target.Length)
                    target[currencyIndex] = Math.Max(0, SaturatingAdd(target[currencyIndex], deltaAmount));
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

        private static string SanitizePlayerName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch >= 0x20 && ch != 0x7F)
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length <= 64 ? cleaned : cleaned.Substring(0, 64);
        }

        private static string SanitizeVesselName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (!char.IsControl(ch) && ch != '\u2028' && ch != '\u2029')
                    sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length <= VesselManifestDto.MaxCustomNameChars)
                return cleaned;
            int cut = VesselManifestDto.MaxCustomNameChars;
            if (char.IsHighSurrogate(cleaned[cut - 1]))
                cut--;
            return cleaned.Substring(0, cut);
        }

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

        private ushort PeekNextBoatIndex()
        {
            ushort candidate = _db.NextBoatIndex;
            if (candidate == 0 || candidate >= WorldDatabase.FirstClonedBoatIndex || candidate == ushort.MaxValue)
                candidate = 1;
            int attempts = 0;
            while (attempts < WorldDatabase.FirstClonedBoatIndex)
            {
                bool reserved = candidate == 0 ||
                                candidate >= WorldDatabase.FirstClonedBoatIndex ||
                                candidate == ushort.MaxValue ||
                                _db.VesselByBoatIndex.ContainsKey(candidate) ||
                                WorldPortCatalog.IsHouseSceneIndex(candidate) ||
                                WorldPortCatalog.IsPurchasableShipSceneIndex(candidate);
                if (!reserved)
                    return candidate;
                candidate++;
                if (candidate == 0 || candidate >= WorldDatabase.FirstClonedBoatIndex || candidate == ushort.MaxValue)
                    candidate = 1;
                attempts++;
            }
            return 0;
        }

        private static byte[] EncodeFacts(Action<BinaryWriter> write)
        {
            using (var ms = new MemoryStream(128))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                write(bw);
                return ms.ToArray();
            }
        }
    }
}
