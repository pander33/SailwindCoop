using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal enum CargoDeliveryRoute : byte { Warehouse, HiredCarrier }

    // One result of the native placement solver, in persistent coordinates (not floating-origin local space).
    // New item IDs are deliberately absent: only the server assigns them at commit.
    internal readonly struct WarehouseUnitPose
    {
        internal readonly int Ordinal, Good;
        internal readonly Vector3 Real;
        internal readonly Quaternion Rotation;
        internal WarehouseUnitPose(int ordinal, int good, Vector3 real, Quaternion rotation)
        { Ordinal = ordinal; Good = good; Real = real; Rotation = rotation; }
    }

    // A transient attachment to one ordinary financial quote. No client input route is advertised
    // until the external book supplies a real read-only observation and a post-confirmation recheck.
    internal sealed class WarehouseDelivery
    {
        private readonly WorldClientSession _source, _buyer;
        private readonly Guid _actor, _request;
        private readonly bool _borrow;
        private readonly byte _currency;
        private readonly CargoTradeCatalog.Port _port;
        private readonly WarehouseUnitPose[] _rows;
        private readonly Func<bool> _scope;
        private readonly long _created;
        private long? _quoted, _rechecked;
        private Guid _quotedId;

        internal WarehouseDelivery(WorldClientSession source, WorldClientSession buyer, CargoTradeQuoteRequestMsg request, CargoTradeCatalog.Port port,
            WarehouseUnitPose[] rows, long created, Func<bool> scope)
        { _source = source; _buyer = buyer; _actor = buyer.PlayerId; _request = request.RequestId; _borrow = request.Borrow; _currency = request.Currency; _port = port; _rows = (WarehouseUnitPose[])rows.Clone(); _created = created; _scope = scope; }

        internal bool Covers(Guid actor, CargoTradeQuoteRequestMsg request, CargoTradeCatalog.Port port, long now) =>
            _actor == actor && request.RequestId == _request && request.Borrow == _borrow && request.Currency == _currency &&
            request.PortId == _port.Id && ReferenceEquals(port, _port) &&
            request.PayoffItemId == 0 && request.Sales?.Length == 0 && request.Buys?.Length == 1 &&
            request.Buys[0].Quantity == _rows.Length && request.Buys[0].Good == _rows[0].Good &&
            now >= _created && now - _created <= 30000 && _scope();

        internal bool ForBuyer(WorldClientSession buyer) => ReferenceEquals(buyer, _buyer) && _buyer.PlayerId == _actor;

        internal void Quoted(Guid quoteId, long now) { _quotedId = quoteId; _quoted = now; _rechecked = null; }

        internal bool Confirm(WorldClientSession sender, Guid requestId, Guid quoteId, WarehouseUnitPose[] current, long now)
        {
            // A re-quote can reuse the request and poses. Its delayed predecessor neither arms nor revokes this quote.
            if (!ReferenceEquals(sender, _source) || requestId != _request || quoteId == Guid.Empty || quoteId != _quotedId) return false;
            _rechecked = null;
            if (!_quoted.HasValue || now < _quoted.Value || now < _created || now - _created > 30000 || !_scope() ||
                current == null || current.Length != _rows.Length) return false;
            for (int i = 0; i < current.Length; i++)
            {
                var a = _rows[i]; var b = current[i];
                if (b.Ordinal != a.Ordinal || b.Good != a.Good || !a.Real.Equals(b.Real) || !a.Rotation.Equals(b.Rotation)) return false;
            }
            _rechecked = now;
            return true;
        }

        internal bool Fresh(Guid quoteId, Guid actor, CargoTradeQuoteRequestMsg request, CargoTradeCatalog.Port port, long now) =>
            quoteId == _quotedId && _rechecked.HasValue && now >= _rechecked.Value && now - _rechecked.Value <= 1500 && Covers(actor, request, port, now);
        internal WarehouseUnitPose At(int index) => _rows[index];
    }

    public sealed partial class WorldServerHost
    {
        private readonly struct WarehouseOccupant
        {
            private readonly uint _revision, _lifecycle;
            private readonly Vector3 _position;
            private readonly Quaternion _rotation;
            internal WarehouseOccupant(ItemRecord item)
            { _revision = item.ItemRevision; _lifecycle = item.LifecycleRevision; _position = item.LocalPos; _rotation = item.LocalRot; }
            internal bool Matches(ItemRecord current) => _revision == current.ItemRevision && _lifecycle == current.LifecycleRevision &&
                _position.Equals(current.LocalPos) && _rotation.Equals(current.LocalRot);
        }

        internal CargoTradeQuoteMsg QuoteSurveyedWarehouse(WorldClientSession buyer, WarehouseDelivery delivery,
            CargoTradeQuoteRequestMsg request, long now) =>
            delivery == null || buyer == null || request == null || !delivery.ForBuyer(buyer)
                ? new CargoTradeQuoteMsg { RequestId = request?.RequestId ?? Guid.Empty, Code = CargoTxCode.Rejected,
                    Detail = CargoTxWire.BulkPlacementRefusal }
                : Economy.QuoteCargo(IsPaused ? null : _cargoTradeCatalog, buyer.PlayerId, buyer.Routing.RealPos,
                    request, now, ModCompat, (buyer.ModFeatures & ModFeatures.CargoUnitReceiptV1) != 0, delivery);

        // Reserved for a future qualified native book producer, not a way to turn naked positions
        // in a regular purchase packet into authority. The caller passes authenticated session objects.
        internal WarehouseDelivery QualifyWarehouseDelivery(WorldClientSession source, WorldClientSession buyer,
            ulong world, uint bubbleId, uint epoch, CargoTradeQuoteRequestMsg request, CargoDeliveryRoute route,
            WarehouseUnitPose[] rows, long now)
        {
            if (source == null || buyer == null || request == null || world == 0 || Database.WorldEpoch != world ||
                request.RequestId == Guid.Empty || buyer.PlayerId == Guid.Empty || route != CargoDeliveryRoute.Warehouse ||
                request.PayoffItemId != 0 || request.Buys?.Length != 1 || request.Sales?.Length != 0 || rows == null ||
                rows.Length < 2 || rows.Length > CargoTxWire.NativeLimit || request.Buys[0].Quantity != rows.Length ||
                _cargoTradeCatalog == null || !_cargoTradeCatalog.Ports.TryGetValue(request.PortId, out var port) ||
                !port.Goods.TryGetValue(request.Buys[0].Good, out var good) || !good.CanBuy) return null;
            uint sourceSubscription = source.SubscriptionId, buyerSubscription = buyer.SubscriptionId;
            var sourceJoin = source.ScopedJoin; var buyerJoin = buyer.ScopedJoin;
            uint sourcePose = source.PlayerPoseEpoch, buyerPose = buyer.PlayerPoseEpoch;
            uint sourceSession = source.SessionId, buyerSession = buyer.SessionId;
            Guid sourcePlayer = source.PlayerId, buyerPlayer = buyer.PlayerId;
            bool Scope() => Database.WorldEpoch == world && source.Stage == PeerJoinStage.Playing && buyer.Stage == PeerJoinStage.Playing &&
                !source.IsRelocating && !buyer.IsRelocating && source.PlayerPoseEpoch == sourcePose && buyer.PlayerPoseEpoch == buyerPose &&
                source.PlayerId == sourcePlayer && buyer.PlayerId == buyerPlayer && source.SessionId == sourceSession && buyer.SessionId == buyerSession &&
                source.ScopedJoin.Equals(sourceJoin) && buyer.ScopedJoin.Equals(buyerJoin) &&
                _sessionsByNetId.TryGetValue(source.NetId, out var s) && ReferenceEquals(s, source) &&
                _sessionsByNetId.TryGetValue(buyer.NetId, out var b) && ReferenceEquals(b, buyer) &&
                source.SubscriptionId == sourceSubscription && buyer.SubscriptionId == buyerSubscription &&
                source.Routing.BubbleId == bubbleId && buyer.Routing.BubbleId == bubbleId &&
                source.Routing.BubbleEpoch == epoch && buyer.Routing.BubbleEpoch == epoch &&
                Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) && bubble.BubbleEpoch == epoch &&
                bubble.LeaderNetId == source.NetId && bubble.MemberNetIds.Contains(buyer.NetId) && bubble.MemberNetIds.Contains(source.NetId);
            if (!Scope()) return null;
            bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i]; var q = r.Rotation;
                float norm = q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w;
                if (r.Ordinal != i || r.Good != good.Id || !Finite(r.Real.x) || !Finite(r.Real.y) || !Finite(r.Real.z) ||
                    !Finite(norm) || Math.Abs(norm - 1f) > .001f || !port.ContainsSaleCargo(r.Real)) return null;
                for (int j = 0; j < i; j++) if ((r.Real - rows[j].Real).sqrMagnitude < .000001f) return null;
            }
            // Bind observed warehouse membership and canonical poses, not the global DB operation ID:
            // a sale in another bubble must not invalidate this physical checkout.
            bool InWarehouse(ItemRecord item) => item != null && item.Placement == ItemPlacementKind.WorldShore &&
                !HasNonWorldSceneMetadata(item.SceneKey) && port.ContainsSaleCargo(item.LocalPos);
            var occupants = new Dictionary<uint,WarehouseOccupant>();
            foreach (var item in Database.Items.Values)
                if (InWarehouse(item)) occupants[item.ItemId] = new WarehouseOccupant(item);
            bool Unchanged()
            {
                if (!Scope()) return false;
                int count = 0;
                foreach (var item in Database.Items.Values)
                {
                    if (!InWarehouse(item)) continue;
                    count++;
                    if (!occupants.TryGetValue(item.ItemId, out var old) || !old.Matches(item)) return false;
                }
                return count == occupants.Count;
            }
            return new WarehouseDelivery(source, buyer, request, port, rows, now, Unchanged);
        }
    }
}
