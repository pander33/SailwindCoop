namespace SailwindCoop.Net
{
    // One open trade book. Direct query replies and pushed snapshots can arrive
    // on different channels. A matching request ID never overrides a newer push.
    internal sealed class CargoMarketView
    {
        private uint _serial, _pending;
        private MarketGoodsDto[] _rows;
        internal int Port { get; private set; } = -1;
        internal uint Revision { get; private set; }
        internal bool Loaded => _rows != null;

        internal void Close()
        {
            Port = -1;
            _pending = Revision = 0;
            _rows = null;
        }

        internal MarketQueryMsg Query(int port)
        {
            if (Port != port) { Close(); Port = port; }
            if (++_serial == 0) ++_serial;
            _pending = _serial;
            return new MarketQueryMsg { PortId = port, RequestId = _pending, LastKnownPortRevision = Revision };
        }

        internal bool Apply(MarketSnapshotMsg message)
        {
            if (Port < 0 || message == null || message.PortId != Port ||
                (message.RequestId != 0 && message.RequestId != _pending) ||
                message.PortRevision < Revision || message.Goods == null ||
                message.Goods.Length > MarketSnapshotMsg.MaxGoods ||
                (message.PortRevision == 0 && (message.Goods.Length != 0 || message.RequestId == 0))) return false;
            var rows = new MarketGoodsDto[MarketSnapshotMsg.MaxGoods];
            foreach (var row in message.Goods)
            {
                if (row == null || row.GoodId <= 0 || row.GoodId >= rows.Length || rows[row.GoodId] != null ||
                    !(row.Supply >= -1000000f && row.Supply <= 1000000f) ||
                    !(row.CurrentPrice >= 0f && row.CurrentPrice <= 100000000f &&
                      row.CurrentPrice == (int)row.CurrentPrice || row.CurrentPrice == MarketGoodsDto.UnavailablePrice))
                    return false;
                rows[row.GoodId] = row;
            }
            if (message.RequestId != 0) _pending = 0;
            _rows = rows;
            Revision = message.PortRevision;
            return true;
        }

        internal MarketGoodsDto Find(int good) =>
            _rows != null && good > 0 && good < _rows.Length ? _rows[good] : null;
    }
}
