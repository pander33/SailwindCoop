using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const string NativeOnsenDoorsKey = "world_onsen";
        internal const string NativeOnsenAuditKey = "world_onsen_paid_v1";
        // CrewMutation is a required, previously known WAL kind. Earlier readers
        // reject an unknown leading facts tag. Do not use a new optional kind
        // or an unknown sub-op under the old crew facts tag (11).
        private const byte NativeOnsenFactsV1 = 20;
        private const int MaxOnsenDoors = 64;

        private sealed class PaidOnsenFacts
        {
            internal Guid Request, Treasury;
            internal ulong Epoch;
            internal int Before, Price;
            internal byte Currency, Site;

            internal void Write(BinaryWriter w)
            {
                w.Write(Epoch);
                w.Write(Request.ToByteArray());
                w.Write(Treasury.ToByteArray());
                w.Write(Site);
                w.Write(Currency);
                w.Write(Price);
                w.Write(Before);
            }

            internal static PaidOnsenFacts Read(BinaryReader br)
            {
                var facts = new PaidOnsenFacts
                {
                    Epoch = br.ReadUInt64(), Request = new Guid(br.ReadBytes(16)), Treasury = new Guid(br.ReadBytes(16)),
                    Site = br.ReadByte(), Currency = br.ReadByte(), Price = br.ReadInt32(), Before = br.ReadInt32(),
                };
                if (facts.Epoch == 0 || facts.Request == Guid.Empty || facts.Site != NativeOnsen104.Site ||
                    facts.Currency != NativeOnsen104.Currency || facts.Price != NativeOnsen104.Price ||
                    facts.Before < facts.Price || br.BaseStream.Position != br.BaseStream.Length)
                    throw new InvalidDataException("Invalid native onsen payment facts.");
                return facts;
            }
        }

        private sealed class PaidOnsenAudit
        {
            internal Guid Payer;
            internal ulong Operation;
            internal long Utc;
            internal PaidOnsenFacts Facts;
        }

        private HashSet<string> ReadNativeOnsenDoors()
        {
            var doors = new HashSet<string>(StringComparer.Ordinal);
            if (!_db.Sidecars.TryGetValue(NativeOnsenDoorsKey, out var raw)) return doors;
            if (raw == null || raw.Length < sizeof(int)) throw new InvalidDataException("Missing onsen entrance sidecar bytes.");
            using var br = new BinaryReader(new MemoryStream(raw, false), Encoding.UTF8);
            int count = br.ReadInt32();
            if (count < 0 || count > MaxOnsenDoors) throw new InvalidDataException("Invalid onsen door count.");
            for (int i = 0; i < count; i++)
            {
                string path = br.ReadString();
                if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || !doors.Add(path))
                    throw new InvalidDataException("Invalid or duplicate onsen door.");
            }
            if (br.BaseStream.Position != br.BaseStream.Length) throw new InvalidDataException("Unexpected onsen sidecar trailer.");
            return doors;
        }

        private PaidOnsenAudit ReadPaidOnsenAudit(HashSet<string> doors)
        {
            if (!_db.Sidecars.TryGetValue(NativeOnsenAuditKey, out var raw)) return null;
            if (raw == null || raw.Length != 82) throw new InvalidDataException("Invalid onsen payment history size.");
            using var br = new BinaryReader(new MemoryStream(raw, false), Encoding.UTF8);
            var paid = new PaidOnsenAudit
            {
                Operation = br.ReadUInt64(), Payer = new Guid(br.ReadBytes(16)), Utc = br.ReadInt64(), Facts = PaidOnsenFacts.Read(br),
            };
            if (paid.Operation == 0 || paid.Operation > _db.LastOperationId || paid.Payer == Guid.Empty ||
                paid.Utc <= 0 || paid.Facts.Epoch != _db.WorldEpoch || !doors.Contains(NativeOnsen104.SitePath))
                throw new InvalidDataException("Onsen payment history does not match the saved entrance.");
            return paid;
        }

        internal void ValidateNativeOnsenState()
        {
            ReadPaidOnsenAudit(ReadNativeOnsenDoors());
        }

        internal OnsenBuyReply BuyNativeOnsen(Guid player, OnsenBuyIntent request, bool inReach, long now, out bool opened)
        {
            opened = false;
            lock (_txLock)
            {
                if (request.Epoch != _db.WorldEpoch) return new OnsenBuyReply(request, OnsenBuyStatus.StaleWorld);
                if (request.Id == Guid.Empty || request.Site != NativeOnsen104.Site || WalTx.IsReadOnly ||
                    !_db.Players.TryGetValue(player, out var actor))
                    return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);

                var doors = ReadNativeOnsenDoors();
                if (TryExistingOnsenPurchase(player, request, doors, out var reply)) return reply;
                if (!inReach || doors.Count >= MaxOnsenDoors) return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);
                if (PluginHooks != null)
                {
                    var verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        PlayerId = player, ActorNetId = actor.CurrentNetId, OpKind = WalOpKind.CrewMutation,
                        CurrencyIndex = NativeOnsen104.Currency, TotalCostOrDelta = -NativeOnsen104.Price,
                    });
                    if (verdict.IsDenied) return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);
                    doors = ReadNativeOnsenDoors();
                    if (TryExistingOnsenPurchase(player, request, doors, out reply)) return reply;
                    if (doors.Count >= MaxOnsenDoors || !_db.Players.TryGetValue(player, out actor))
                        return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);
                }
                // Refuse to re-use an ID already attributed to another operation.
                if (_receipts.TryGet(player, request.Id, now, out _))
                    return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);
                int[] wallet = ResolveActiveWallet(actor, out var treasury);
                if (wallet == null || wallet.Length != 4 || (treasury != null && !treasury.MemberPlayerIds.Contains(player)))
                    return new OnsenBuyReply(request, OnsenBuyStatus.Unavailable);
                if (wallet[NativeOnsen104.Currency] < NativeOnsen104.Price)
                    return new OnsenBuyReply(request, OnsenBuyStatus.Insufficient);

                var facts = new PaidOnsenFacts
                {
                    Request = request.Id, Epoch = request.Epoch, Site = request.Site, Currency = NativeOnsen104.Currency,
                    Price = NativeOnsen104.Price, Treasury = treasury?.CrewId ?? Guid.Empty, Before = wallet[NativeOnsen104.Currency],
                };
                var receipt = CommitAndReceipt(WalOpKind.CrewMutation, player, request.Id, now,
                    EncodeFacts(w => { w.Write(NativeOnsenFactsV1); facts.Write(w); }), Array.Empty<byte>(),
                    op => ApplyNativeOnsenPurchase(player, op, now, facts, doors));
                opened = true;
                NotifyCommittedEconomyOp(receipt, WalOpKind.CrewMutation, player, -1,
                    -facts.Price, facts.Currency, 0, 0, now);
                return new OnsenBuyReply(request, OnsenBuyStatus.Paid, receipt.OperationId, facts.Price, facts.Currency);
            }
        }

        private bool TryExistingOnsenPurchase(Guid player, OnsenBuyIntent request, HashSet<string> doors, out OnsenBuyReply reply)
        {
            var paid = ReadPaidOnsenAudit(doors);
            if (paid != null && paid.Payer == player && paid.Facts.Request == request.Id)
            {
                reply = new OnsenBuyReply(request, OnsenBuyStatus.Paid, paid.Operation, paid.Facts.Price, paid.Facts.Currency);
                return true;
            }
            reply = new OnsenBuyReply(request, OnsenBuyStatus.AlreadyOpen);
            return doors.Contains(NativeOnsen104.SitePath);
        }

        private void ReplayNativeOnsenPurchase(WalRecord record, BinaryReader br)
        {
            if (record.OpKind != (ushort)WalOpKind.CrewMutation)
                throw new InvalidDataException("Invalid native onsen payment WAL kind.");
            var facts = PaidOnsenFacts.Read(br);
            if (record.ClientRequestGuid != facts.Request)
                throw new InvalidDataException("Native onsen payment request does not match its facts.");
            ApplyNativeOnsenPurchase(record.PlayerId, record.OperationId, record.UtcMs, facts, ReadNativeOnsenDoors());
        }

        private void ApplyNativeOnsenPurchase(Guid player, ulong op, long utc, PaidOnsenFacts facts, HashSet<string> doors)
        {
            if (utc <= 0 || facts.Epoch != _db.WorldEpoch || !_db.Players.TryGetValue(player, out var actor) ||
                _db.Sidecars.ContainsKey(NativeOnsenAuditKey) || doors.Count >= MaxOnsenDoors || !doors.Add(NativeOnsen104.SitePath))
                throw new InvalidDataException("Invalid native onsen payment transition.");
            var wallet = actor.Currencies;
            // Replay targets the recorded wallet, never today's sharing policy.
            if (facts.Treasury != Guid.Empty)
            {
                if (!_db.Crews.TryGetValue(facts.Treasury, out var crew) || actor.CrewId != crew.CrewId ||
                    !crew.MemberPlayerIds.Contains(player))
                    throw new InvalidDataException("Native onsen payment treasury is missing its payer.");
                wallet = crew.Treasury;
            }
            if (wallet == null || wallet.Length != 4 || wallet[facts.Currency] != facts.Before)
                throw new InvalidDataException("Native onsen payment balance does not match its preimage.");

            var ordered = new List<string>(doors);
            ordered.Sort(StringComparer.Ordinal);
            byte[] updatedDoors = EncodeFacts(w =>
            {
                w.Write(ordered.Count);
                foreach (string door in ordered) w.Write(door);
            });
            byte[] audit = EncodeFacts(w =>
            {
                w.Write(op);
                w.Write(player.ToByteArray());
                w.Write(utc);
                facts.Write(w);
            });
            wallet[facts.Currency] = facts.Before - facts.Price;
            _db.Sidecars[NativeOnsenDoorsKey] = updatedDoors;
            _db.Sidecars[NativeOnsenAuditKey] = audit;
            AdvanceOp(op);
        }
    }
}
