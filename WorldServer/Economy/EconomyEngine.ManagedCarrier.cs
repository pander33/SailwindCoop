using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const byte ManagedCarrierWalTag = 18, ManagedCarrierFactsVersion = 1;
        private const int CarrierReceiptShardBytes = 65536, CarrierQuoteLifetimeMs = 15000;
        private sealed class ManagedCarrierPlan
        {
            internal CarrierQuoteRequestMsg Request;
            internal ItemRecord Item;
            internal Vector3 Anchor;
            internal byte Currency;
            internal int Fee, Balance, Day, Age;
            internal uint SessionId;
            internal uint StayRevision, Lifecycle;
            internal Guid Treasury, Quote;
            internal long Until;
        }
        private readonly Dictionary<Guid, ManagedCarrierPlan> _carrierQuotes = new Dictionary<Guid, ManagedCarrierPlan>();

        internal CarrierQuoteMsg QuoteManagedCarrier(CargoCarrierFeeCatalog catalog, Guid actor, uint session,
            Vector3 at, CarrierQuoteRequestMsg request, long now, Func<ItemRecord, bool> inScope)
        {
            lock (_txLock)
            {
                CarrierQuoteMsg Fail(CargoTxCode code, string detail) =>
                    new CarrierQuoteMsg { RequestId = request.RequestId, Code = code, Detail = detail };
                if (TryReadManagedCarrierReceipt(actor, request.RequestId, out _, out _))
                    return Fail(CargoTxCode.Conflict, "This carrier movement was already committed.");
                if (!TryPlanManagedCarrier(catalog, actor, at, request, inScope, out var plan, out var code, out var detail))
                    return Fail(code, detail);
                // Keep one live quote per authenticated actor. Session replacement
                // can read committed status but cannot redeem an old live quote.
                if (_carrierQuotes.Count >= 256 && !_carrierQuotes.ContainsKey(actor))
                {
                    var expired = new List<Guid>();
                    foreach (var row in _carrierQuotes) if (now >= row.Value.Until) expired.Add(row.Key);
                    foreach (var id in expired) _carrierQuotes.Remove(id);
                    if (_carrierQuotes.Count >= 256) return Fail(CargoTxCode.Busy, "Carrier quotes are busy.");
                }
                plan.SessionId = session;
                plan.Quote = Guid.NewGuid();
                plan.Until = now + CarrierQuoteLifetimeMs;
                _carrierQuotes[actor] = plan;
                return new CarrierQuoteMsg { RequestId = request.RequestId, QuoteId = plan.Quote, Code = CargoTxCode.Ok,
                    Fee = plan.Fee, Currency = plan.Currency };
            }
        }

        internal CarrierReceiptMsg ManagedCarrierStatus(Guid actor, ulong epoch, Guid request, long now)
        {
            lock (_txLock)
            {
                if (epoch != _db.WorldEpoch || actor == Guid.Empty || request == Guid.Empty)
                    return CarrierFailure(epoch, request, CargoTxCode.Conflict, "This carrier movement belongs to a different world.");
                if (TryReadManagedCarrierReceipt(actor, request, out _, out var receipt)) return receipt;
                if (_carrierQuotes.TryGetValue(actor, out var quoted) && quoted.Request.RequestId == request && now < quoted.Until)
                    return CarrierFailure(epoch, request, CargoTxCode.Busy, "The carrier quote is still open.");
                return CarrierFailure(epoch, request, CargoTxCode.NotFound, "No committed carrier movement for this confirmation.");
            }
        }

        internal CarrierReceiptMsg CommitManagedCarrier(CargoCarrierFeeCatalog catalog, Guid actor, uint session,
            Vector3 at, CarrierCommitMsg commit, long now, Func<ItemRecord, bool> inScope, out bool applied)
        {
            lock (_txLock)
            {
                applied = false;
                CarrierReceiptMsg Fail(CargoTxCode code, string detail) => CarrierFailure(commit.WorldEpoch, commit.RequestId, code, detail);
                if (actor == Guid.Empty || commit.RequestId == Guid.Empty || commit.QuoteId == Guid.Empty)
                    return Fail(CargoTxCode.Invalid, "Invalid carrier confirmation.");
                if (commit.WorldEpoch != _db.WorldEpoch)
                    return Fail(CargoTxCode.Conflict, "This carrier movement belongs to a different world.");
                if (TryReadManagedCarrierReceipt(actor, commit.RequestId, out Guid old, out var prior))
                    return old == commit.QuoteId ? prior : Fail(CargoTxCode.Conflict, "This carrier request is already in use.");
                if (catalog == null || WalTx.IsReadOnly)
                    return Fail(CargoTxCode.Disabled, "Managed carrier fees are unavailable.");
                if (!_carrierQuotes.TryGetValue(actor, out var quoted) || quoted.SessionId != session ||
                    quoted.Request.RequestId != commit.RequestId || quoted.Quote != commit.QuoteId || now >= quoted.Until)
                    return Fail(CargoTxCode.StaleQuote, "The carrier quote expired; request a new quote.");
                _carrierQuotes.Remove(actor);
                if (!TryPlanManagedCarrier(catalog, actor, at, quoted.Request, inScope, out var plan, out var code, out var detail))
                    return Fail(code, detail);
                if (plan.Day != quoted.Day || plan.Age != quoted.Age || plan.StayRevision != quoted.StayRevision ||
                    plan.Lifecycle != quoted.Lifecycle || plan.Fee != quoted.Fee || plan.Currency != quoted.Currency ||
                    plan.Treasury != quoted.Treasury || plan.Balance != quoted.Balance)
                    return Fail(CargoTxCode.StaleQuote, "The cargo, storage age, or wallet changed; request a new quote.");

                var placed = plan.Item.Clone();
                placed.LifecycleRevision++;
                placed.ItemRevision++;
                placed.LocalPos = plan.Request.Withdraw ? at : plan.Anchor;
                placed.LocalRot = Quaternion.identity;
                placed.LastConfirmedKind = SupportAnchorKind.Shore;
                placed.LastConfirmedVesselId = Guid.Empty;
                placed.LastConfirmedPos = placed.LocalPos;
                placed.LastConfirmedRot = placed.LocalRot;
                placed.ParentItemId = 0;
                placed.VesselId = Guid.Empty;
                placed.SlotKey = 0;
                placed.LastTickUtcMs = now;
                placed.DaysInStorage = 0;
                placed.CargoStorageLastCountedDay = plan.Request.Withdraw ? 0 : Math.Max(1, _db.GameDay);
                placed.CargoStorageStayRevision = placed.ItemRevision;
                placed.CargoCarrierOwnerPlayerId = plan.Request.Withdraw ? Guid.Empty : actor;
                placed.HolderPlayerId = plan.Request.Withdraw ? actor : Guid.Empty;
                placed.Placement = plan.Request.Withdraw ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore;
                placed.SceneKey = plan.Request.Withdraw ? "" : VanillaSaveImporter.EncodeItemMetadataKey(0, 100 + plan.Request.PortId);
                placed.LastConfirmedSceneKey = placed.SceneKey;
                placed.LastLoosePose = default;

                var result = new CarrierReceiptMsg
                {
                    WorldEpoch = _db.WorldEpoch, RequestId = commit.RequestId, Code = CargoTxCode.Ok,
                    OperationId = Math.Max(_db.LastOperationId, _wal.LastOperationId) + 1,
                    ItemId = placed.ItemId, ItemRevision = placed.ItemRevision, Fee = plan.Fee, Currency = plan.Currency,
                };
                var writer = new NetDataWriter();
                result.Serialize(writer);
                byte[] payload = writer.CopyData();
                if (!TryBuildCarrierReceiptIndex(actor, commit.QuoteId, commit.RequestId, payload, out string shard, out byte[] index))
                    return Fail(CargoTxCode.Busy, "Carrier receipt storage is full; contact the operator.");
                int balanceAfter = plan.Balance - plan.Fee;
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(ManagedCarrierWalTag); w.Write(ManagedCarrierFactsVersion);
                    w.Write(commit.QuoteId.ToByteArray()); w.Write(plan.Treasury.ToByteArray()); w.Write(balanceAfter);
                    w.Write(plan.Request.PortId); w.Write(plan.Request.Withdraw);
                    WorldDatabase.WriteItem(w, placed, 7);
                    w.Write(placed.CargoStorageLastCountedDay); w.Write(placed.CargoStorageStayRevision);
                    w.Write((byte)placed.ExtraValues.Length);
                    foreach (float f in placed.ExtraValues) w.Write(f);
                });
                CommitAndReceipt(WalOpKind.ManagedCarrier, actor, commit.RequestId, now, facts, payload,
                    op => ApplyManagedCarrier(op, actor, plan.Treasury, plan.Currency, balanceAfter, placed, shard, index));
                applied = true;
                return result;
            }
        }

        private bool TryPlanManagedCarrier(CargoCarrierFeeCatalog catalog, Guid actor, Vector3 at,
            CarrierQuoteRequestMsg request, Func<ItemRecord, bool> inScope,
            out ManagedCarrierPlan plan, out CargoTxCode code, out string detail)
        {
            plan = null; code = CargoTxCode.Rejected;
            if (catalog == null || WalTx.IsReadOnly)
            { code = CargoTxCode.Disabled; detail = "Managed carrier fees are unavailable."; return false; }
            if (actor == Guid.Empty || request.RequestId == Guid.Empty || request.WorldEpoch != _db.WorldEpoch ||
                request.ItemId == 0 || request.ItemId > int.MaxValue || request.ItemRevision == 0)
            { code = CargoTxCode.Invalid; detail = "Invalid carrier item or world."; return false; }
            if (request.PortId < 0 || request.PortId > CarrierQuoteRequestMsg.MaxCarrierId ||
                !catalog.TryCarrier(request.PortId, out var carrier) || !IsFiniteVec3(at) ||
                (at - carrier.Position).sqrMagnitude > carrier.Reach * carrier.Reach)
            { detail = "Move closer to the managed carrier."; return false; }
            if (!_db.Players.TryGetValue(actor, out var player) ||
                !_db.Items.TryGetValue(request.ItemId, out var item) || !(inScope?.Invoke(item) ?? false) ||
                item.ItemRevision == uint.MaxValue || item.LifecycleRevision == uint.MaxValue ||
                !item.IsSold || item.MissionIndex >= 0 || item.Nailed || item.ParentItemId != 0 ||
                // Carrier movement neither sells nor changes economic ownership.
                // Keep source custody below, independently of the sale policy.
                IsCargoCreditCollateral(item.ItemId) ||
                !catalog.IsEligible(request.PortId, item, request.Withdraw) || item.ExtraValues == null || item.ExtraValues.Length < 5 ||
                item.ExtraValues.Length > 64 || !AreCarrierExtrasFinite(item.ExtraValues))
            { detail = "Cargo changed, is unverified, or is not accessible to this player."; return false; }
            if (item.ItemRevision != request.ItemRevision)
            { code = CargoTxCode.StaleQuote; detail = "The cargo moved or changed; request a new quote."; return false; }

            int storedAt = WorldServerHost.CargoCarrierIndex(item);
            if (request.Withdraw)
            {
                if (storedAt != request.PortId)
                { detail = "This item is not in the selected carrier."; return false; }
                if (!CargoCarrierOwnership.CanWithdraw(item, actor))
                { detail = "This item is stored in another player's cart."; return false; }
            }
            else
            {
                if (!CargoCarrierOwnership.CanStore(_db, OwnershipPolicy, player, item))
                { detail = "Cannot store another player's protected item in your personal cart."; return false; }
                bool hand = item.Placement == ItemPlacementKind.PlayerHand && item.HolderPlayerId == actor;
                // The native Store UI points at a loose sold item while the
                // pointer is empty. Do not require held cargo, and never trust
                // a client-supplied target/source pose.
                bool loose = item.Placement == ItemPlacementKind.WorldShore && item.HolderPlayerId == Guid.Empty &&
                    item.VesselId == Guid.Empty && string.IsNullOrEmpty(item.SceneKey) && IsFiniteVec3(item.LocalPos) &&
                    (item.LocalPos - at).sqrMagnitude <= 12f * 12f &&
                    (item.LocalPos - carrier.Position).sqrMagnitude <= carrier.Reach * carrier.Reach;
                if (!hand && !loose)
                { detail = "Select a nearby loose item or your currently held cargo."; return false; }
            }
            foreach (var candidate in _db.Items.Values)
            {
                if (candidate == null || candidate.Placement == ItemPlacementKind.Tombstone) continue;
                if (candidate.ParentItemId == item.ItemId)
                { detail = "A nonempty container cannot use the managed carrier."; return false; }
                if (request.Withdraw && candidate.Placement == ItemPlacementKind.PlayerHand && candidate.HolderPlayerId == actor)
                { detail = "Free your hand before withdrawing cargo."; return false; }
            }
            foreach (var contract in _db.Contracts.Values)
                if (!contract.Completed && contract.CargoItemIds.Contains(item.ItemId))
                { detail = "Contract cargo cannot use the managed carrier."; return false; }

            int age = request.Withdraw ? item.DaysInStorage : 0;
            if (!catalog.TryQuote(request.PortId, item.PrefabIndex, age, request.Withdraw, out byte currency, out int fee) ||
                currency > 3 || fee < 0)
            { detail = "No verified fee for this cargo or storage age."; return false; }
            var wallet = ResolveActiveWallet(player, out var crew);
            if (wallet == null || wallet.Length <= currency || wallet[currency] < fee)
            { detail = "Insufficient funds for this carrier movement."; return false; }
            plan = new ManagedCarrierPlan { Request = request, Item = item, Anchor = carrier.Position,
                Fee = fee, Currency = currency, Balance = wallet[currency], Treasury = crew?.CrewId ?? Guid.Empty,
                Day = _db.GameDay, Age = age, StayRevision = item.CargoStorageStayRevision, Lifecycle = item.LifecycleRevision };
            code = CargoTxCode.Ok; detail = "";
            return true;
        }

        private static bool AreCarrierExtrasFinite(float[] values)
        {
            foreach (float f in values)
                if (float.IsNaN(f) || float.IsInfinity(f)) return false;
            return true;
        }

        private static CarrierReceiptMsg CarrierFailure(ulong epoch, Guid request, CargoTxCode code, string why) =>
            new CarrierReceiptMsg { WorldEpoch = epoch, RequestId = request, Code = code, Detail = why };

        private static string ManagedCarrierShard(Guid request) =>
            "carrier.v1.receipt." + request.ToByteArray()[0].ToString("x2", CultureInfo.InvariantCulture);

        private bool TryReadManagedCarrierReceipt(Guid actor, Guid request, out Guid quote, out CarrierReceiptMsg receipt)
        {
            quote = default; receipt = null;
            if (!_db.Sidecars.TryGetValue(ManagedCarrierShard(request), out var bytes)) return false;
            using (var rd = new BinaryReader(new MemoryStream(bytes, false)))
            {
                while (rd.BaseStream.Position < rd.BaseStream.Length)
                {
                    Guid owner = new Guid(rd.ReadBytes(16)), token = new Guid(rd.ReadBytes(16));
                    int len = rd.ReadUInt16();
                    if (len < 48 || len > 1024 || len > rd.BaseStream.Length - rd.BaseStream.Position)
                        throw new InvalidDataException("Invalid managed carrier receipt index.");
                    if (owner != actor) { rd.BaseStream.Seek(len, SeekOrigin.Current); continue; }
                    var row = new CarrierReceiptMsg();
                    row.Deserialize(new NetDataReader(rd.ReadBytes(len)));
                    if (row.RequestId != request || row.WorldEpoch != _db.WorldEpoch) continue;
                    quote = token; receipt = row; return true;
                }
            }
            return false;
        }

        private bool TryBuildCarrierReceiptIndex(Guid actor, Guid quote, Guid request, byte[] payload, out string shard, out byte[] updated)
        {
            shard = ManagedCarrierShard(request);
            updated = null;
            _db.Sidecars.TryGetValue(shard, out var old);
            if ((old?.Length ?? 0) + payload.Length + 34 > CarrierReceiptShardBytes) return false;
            updated = EncodeFacts(w =>
            {
                if (old != null) w.Write(old);
                w.Write(actor.ToByteArray()); w.Write(quote.ToByteArray()); w.Write((ushort)payload.Length); w.Write(payload);
            });
            return true;
        }

        private void ApplyManagedCarrier(ulong op, Guid actor, Guid treasury, byte currency, int after,
            ItemRecord item, string shard, byte[] index)
        {
            var wallet = treasury == Guid.Empty ? _db.Players[actor].Currencies : _db.Crews[treasury].Treasury;
            if (wallet == null || currency >= wallet.Length || after < 0)
                throw new InvalidDataException("Invalid managed carrier wallet target.");
            wallet[currency] = after;
            _db.Items[item.ItemId] = item;
            if (_db.NextItemId <= item.ItemId) _db.NextItemId = item.ItemId + 1;
            _db.Sidecars[shard] = index;
            AdvanceOp(op);
        }

        private void ReplayManagedCarrier(BinaryReader r, WalRecord entry)
        {
            if (entry.OpKind != (ushort)WalOpKind.ManagedCarrier || r.ReadByte() != ManagedCarrierFactsVersion)
                throw new InvalidDataException("Invalid managed carrier operation format.");
            var quote = new Guid(r.ReadBytes(16));
            var treasury = new Guid(r.ReadBytes(16));
            int after = r.ReadInt32(), port = r.ReadInt32();
            bool withdraw = r.ReadBoolean();
            var item = WorldDatabase.ReadItem(r, 7);
            item.CargoStorageLastCountedDay = r.ReadInt32();
            item.CargoStorageStayRevision = r.ReadUInt32();
            item.CargoCarrierOwnerPlayerId = withdraw ? Guid.Empty : entry.PlayerId;
            int len = r.ReadByte();
            if (len < 5 || len > 64) throw new InvalidDataException("Invalid managed carrier extras.");
            item.ExtraValues = new float[len];
            for (int i = 0; i < len; i++) item.ExtraValues[i] = r.ReadSingle();
            var receipt = new CarrierReceiptMsg();
            receipt.Deserialize(new NetDataReader(entry.Receipt));
            if (r.BaseStream.Position != r.BaseStream.Length || quote == Guid.Empty || entry.PlayerId == Guid.Empty ||
                receipt.Code != CargoTxCode.Ok || receipt.RequestId != entry.ClientRequestGuid || receipt.RequestId == Guid.Empty ||
                receipt.WorldEpoch != _db.WorldEpoch || receipt.OperationId != entry.OperationId ||
                receipt.ItemId == 0 || receipt.ItemId > int.MaxValue || receipt.ItemId != item.ItemId ||
                receipt.ItemRevision != item.ItemRevision || item.ItemRevision == 0 || item.CargoStorageStayRevision != item.ItemRevision ||
                item.DaysInStorage != 0 || !AreCarrierExtrasFinite(item.ExtraValues) || !IsFiniteVec3(item.LocalPos) ||
                port < 0 || port > CarrierQuoteRequestMsg.MaxCarrierId || (withdraw
                    ? item.Placement != ItemPlacementKind.PlayerHand || item.HolderPlayerId != entry.PlayerId ||
                      !string.IsNullOrEmpty(item.SceneKey) || item.CargoStorageLastCountedDay != 0
                    : WorldServerHost.CargoCarrierIndex(item) != port || item.CargoStorageLastCountedDay <= 0))
                throw new InvalidDataException("Invalid managed carrier transaction.");
            if (!TryBuildCarrierReceiptIndex(entry.PlayerId, quote, receipt.RequestId, entry.Receipt, out string shard, out byte[] index))
                throw new InvalidDataException("Managed carrier receipt index exhausted during replay.");
            ApplyManagedCarrier(entry.OperationId, entry.PlayerId, treasury, receipt.Currency, after, item, shard, index);
        }
    }
}
