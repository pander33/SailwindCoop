using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class NativeShipyard104
    {
        internal const string GameVersion = "1.0.4";
        internal const float PortRadius = 450f;
        private static readonly float[] PaintMultipliers = { 0.8f, 1f, 0.4f, 0.6f, 0.5f };

        // 1.0.4, Steam 27491577: active level24 SaveableObject/PurchasableBoat
        // and BoatDamage/BoatCustomColors on the same hull. Slot bits follow
        // BoatCustomColors.ApplyColor. Unsurveyed, duplicate and mod hulls are omitted.
        private static bool TryHull(int prefab, out int basePrice, out float capacity, out int paintSlots)
        {
            switch (prefab)
            {
                case 10: basePrice = 42; capacity = 120; paintSlots = 27; return true;
                case 20: basePrice = 75; capacity = 500; paintSlots = 27; return true;
                case 40: basePrice = 50; capacity = 140; paintSlots = 31; return true;
                case 50: basePrice = 110; capacity = 600; paintSlots = 23; return true;
                case 80: basePrice = 88; capacity = 400; paintSlots = 31; return true;
                case 90: basePrice = 44; capacity = 110; paintSlots = 27; return true;
                default: basePrice = paintSlots = 0; capacity = 0; return false;
            }
        }

        internal static bool TryPrice(VesselRecord vessel, ShipyardOrderWire.Order order, double rate, out int cost)
        {
            cost = 0;
            if (vessel == null || order == null || !string.IsNullOrEmpty(vessel.ModRig) ||
                !TryHull(vessel.PrefabIndex, out int basePrice, out float capacity, out int slots) ||
                !ShipyardOrderWire.ValidColors(order.Colors) || !(rate > 0) || rate > 64 ||
                (vessel.HullColors.Length != 0 && !ShipyardOrderWire.ValidColors(vessel.HullColors))) return false;

            // Shipyard.UpdateOrder: native single-precision products and separate ties-to-even
            // rounding per line. This service admits one atomic order per preview, including its fee.
            int fee = Round(basePrice * 3.5f);
            float fxFee = fee * (float)rate;
            int quoted = Round(fxFee);
            bool changed = false;
            for (int i = 0; i < order.Colors.Length; ++i)
            {
                int old = vessel.HullColors.Length == 0 ? -1 : vessel.HullColors[i];
                if (order.Colors[i] == old) continue;
                if ((slots & (1 << i)) == 0) return false;
                changed = true;
                quoted += Round(fxFee * 1.43f * PaintMultipliers[i]);
            }
            if (order.Repair)
            {
                if (!(vessel.HullDamage >= 0f && vessel.HullDamage <= 1f)) return false;
                changed |= vessel.HullDamage != 0f || vessel.WaterLevel > 0f;
                quoted += Round(fxFee * vessel.HullDamage * capacity * 0.1f);
            }
            if (!changed || quoted <= 0) return false;
            cost = quoted;
            return true;
        }

        private static int Round(float value) => (int)Math.Round(value, MidpointRounding.ToEven);
    }

    public sealed partial class EconomyEngine
    {
        // A new strictly validated facts format under the existing ShipyardRefit kind.
        // Old readers stop recovery on the unknown tag rather than record a paid order
        // without applying it. Legacy tag 4 and legacy crew-mutation refs stay readable.
        private const byte NativeShipyardFacts = 21;
        private const byte DurablePaidShipyardFacts = 22;

        internal sealed class NativeShipyardTerms
        {
            internal uint Session, Bubble, BubbleEpoch, Generation;
            internal ushort Boat;
            internal Guid Player, Crew, Treasury, Vessel, Request;
            internal int Port, Currency, Cost;
            internal bool Repair;
            internal float DamageAtQuote;
            internal int[] Colors;
        }

        internal bool CanCommitNativeShipyard(NativeShipyardTerms terms)
        {
            if (!_db.Players.TryGetValue(terms.Player, out var actor) || actor.CrewId != terms.Crew ||
                !_db.Vessels.TryGetValue(terms.Vessel, out var vessel) || vessel.IsStored ||
                vessel.BoatIndex != terms.Boat || vessel.Generation != terms.Generation || vessel.Generation == uint.MaxValue ||
                vessel.OwnerCrewId == Guid.Empty || vessel.OwnerCrewId != actor.CrewId || !vessel.AllowsControls(actor.PlayerId) ||
                RentalWal.IsLeased(_db, vessel.VesselId) || BlocksNativeSocketVessel(vessel.VesselId) ||
                (terms.Repair && !vessel.HullDamage.Equals(terms.DamageAtQuote))) return false;

            var wallet = ResolveActiveWallet(actor, out var treasury);
            return (treasury?.CrewId ?? Guid.Empty) == terms.Treasury && wallet[terms.Currency] >= terms.Cost;
        }

        internal OperationReceiptMsg CommitNativeShipyard(NativeShipyardTerms plan, long now,
            Func<bool> scopeStillValid = null, Action<OperationReceiptMsg> applied = null)
        {
            lock (_txLock)
            {
                if (TryGetCachedReceipt(plan.Player, plan.Request, now, out var cached)) return cached;
                bool writesPaidMarker = _db.RequiresPaidVesselService;
                if (writesPaidMarker && (_wal?.CanWriteDurableFeature(DurableWorldFeatures.PaidVesselServiceV1) != true ||
                    plan.Request == Guid.Empty || plan.Cost <= 0 || (uint)plan.Currency >= 4u ||
                    !ShipyardOrderWire.ValidColors(plan.Colors)))
                    return RejectedReceipt(plan.Request, OperationReceiptStatus.Conflict, "The paid vessel cut could not be verified. Nothing was charged.");
                if (!CanCommitNativeShipyard(plan) || scopeStillValid?.Invoke() == false)
                    return RejectedReceipt(plan.Request, OperationReceiptStatus.Conflict, "The shipyard order changed. Nothing was charged.");
                if (PluginHooks != null)
                {
                    var verdict = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        OpKind = WalOpKind.ShipyardRefit, PlayerId = plan.Player,
                        ActorNetId = _db.Players[plan.Player].CurrentNetId, PortId = plan.Port,
                        TotalCostOrDelta = -plan.Cost, CurrencyIndex = plan.Currency, TargetBoatIndex = plan.Boat,
                    });
                    if (verdict.IsDenied)
                        return RejectedReceipt(plan.Request, OperationReceiptStatus.Rejected, verdict.Reason);
                    if (!CanCommitNativeShipyard(plan) || scopeStillValid?.Invoke() == false)
                        return RejectedReceipt(plan.Request, OperationReceiptStatus.Conflict, "The shipyard order changed. Nothing was charged.");
                }

                if (writesPaidMarker && !PaidVesselServiceSnapshot.CanRecord(_db, _db.Vessels[plan.Vessel]))
                    return RejectedReceipt(plan.Request, OperationReceiptStatus.Conflict, "The paid vessel cut could not be verified. Nothing was charged.");

                byte[] projection = EncodeFacts(w =>
                {
                    w.Write(plan.Boat); w.Write(plan.Generation + 1u); w.Write((byte)plan.Currency);
                    w.Write(plan.Cost); w.Write(plan.Repair);
                    foreach (int color in plan.Colors) w.Write(color);
                });
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(writesPaidMarker ? DurablePaidShipyardFacts : NativeShipyardFacts); w.Write(plan.Vessel.ToByteArray());
                    w.Write(plan.Treasury.ToByteArray()); w.Write(projection);
                });
                var receipt = CommitAndReceipt(WalOpKind.ShipyardRefit, plan.Player, plan.Request, now, facts, projection,
                    op => ApplyNativeShipyard(plan.Player, plan.Vessel, plan.Treasury, projection, op, writesPaidMarker));
                applied?.Invoke(receipt); // writer lock still held, and before notifying mods
                NotifyCommittedEconomyOp(receipt, WalOpKind.ShipyardRefit, plan.Player, plan.Port,
                    -plan.Cost, plan.Currency, 0, plan.Boat, now);
                return receipt;
            }
        }

        internal static bool TryReadNativeShipyardProjection(byte[] payload, out ShipyardOrderWire.Reply result)
        {
            result = null;
            if (payload?.Length != 32) return false;
            using var ms = new MemoryStream(payload, false);
            using var br = new BinaryReader(ms);
            var row = new ShipyardOrderWire.Reply { Boat = br.ReadUInt16(), Generation = br.ReadUInt32(),
                Currency = br.ReadByte(), Cost = br.ReadInt32(), Repair = br.ReadBoolean(), Colors = new int[RefitBody.HullColorSlots] };
            for (int i = 0; i < row.Colors.Length; ++i) row.Colors[i] = br.ReadInt32();
            if (row.Boat == 0 || row.Boat == ushort.MaxValue || row.Generation <= 1 || row.Cost <= 0 || row.Currency >= 4 ||
                !ShipyardOrderWire.ValidColors(row.Colors)) return false;
            result = row;
            return true;
        }

        private void ReplayNativeShipyard(BinaryReader br, WalRecord record, bool writesPaidMarker)
        {
            if (record.OpKind != (ushort)WalOpKind.ShipyardRefit || record.Facts.Length != 65 ||
                writesPaidMarker != _db.RequiresPaidVesselService)
                throw new InvalidDataException("Native shipyard WAL facts do not match the required vessel service layout.");
            Guid vessel = new Guid(br.ReadBytes(16)), treasury = new Guid(br.ReadBytes(16));
            byte[] projection = br.ReadBytes(32);
            if (writesPaidMarker && (record.ClientRequestGuid == Guid.Empty || record.Receipt == null ||
                !System.Linq.Enumerable.SequenceEqual(projection, record.Receipt)))
                throw new InvalidDataException("The paid vessel receipt does not match the committed service.");
            ApplyNativeShipyard(record.PlayerId, vessel, treasury, projection, record.OperationId, writesPaidMarker);
        }

        private void ApplyNativeShipyard(Guid actor, Guid vesselId, Guid treasury, byte[] payload, ulong operation, bool writesPaidMarker)
        {
            if (!TryReadNativeShipyardProjection(payload, out var row) ||
                !_db.Players.TryGetValue(actor, out var buyer) ||
                !_db.Vessels.TryGetValue(vesselId, out var vessel) || vessel.IsStored ||
                vessel.BoatIndex != row.Boat || vessel.Generation != row.Generation - 1u ||
                writesPaidMarker && (operation <= _db.LastOperationId ||
                    !PaidVesselServiceSnapshot.CanRecord(_db, vessel)))
                throw new InvalidDataException("Native shipyard projection no longer matches the durable world.");

            int[] wallet = treasury == Guid.Empty ? buyer.Currencies :
                _db.Crews.TryGetValue(treasury, out var crew) ? crew.Treasury : null;
            if (wallet == null || wallet.Length <= row.Currency || wallet[row.Currency] < row.Cost)
                throw new InvalidDataException("Native shipyard projection cannot debit the recorded wallet.");

            wallet[row.Currency] -= row.Cost;
            vessel.HullColors = row.Colors;
            vessel.Generation = row.Generation;
            if (row.Repair)
            {
                vessel.HullDamage = 0f;
                vessel.WaterLevel = 0f;
            }
            if (writesPaidMarker)
            {
                // Both the wallet and this service marker become visible at this single writer cut.
                vessel.LastPaidServiceOp = operation;
                vessel.LastPaidServiceGeneration = row.Generation;
            }
            // Paint and damage do not change the rope layout. Real rig changes clear it separately.
            AdvanceOp(operation);
        }
    }
}
