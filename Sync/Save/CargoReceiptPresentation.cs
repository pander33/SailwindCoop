using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // A broken cosmetic store must not strand a financially settled transaction. Three
    // attempts on normal status ticks; duplicate replies in one tick do not spend retries.
    internal sealed class CargoReceiptRetry
    {
        private Guid _request;
        private int _attempts;
        private float _next;

        internal bool Complete(Guid request, float now, Func<bool> store, out bool unsaved)
        {
            unsaved = false;
            if (request != _request) { _request = request; _attempts = 0; _next = 0f; }
            if (_attempts >= 3) { unsaved = true; return true; }
            if (_attempts != 0 && now < _next) return false;
            if (store()) return true;
            _next = now + 2.5f; // server status is queried every 3 s
            unsaved = ++_attempts >= 3;
            return unsaved;
        }
    }

    // Only the original, displayable single-good trade. The authenticated request/quote/cost
    // and scope are stored by the surrounding intent. No wallet, price or item changes here.
    internal sealed class CargoReceiptTerms
    {
        private const int MaxUnits = 20, MaxNameBytes = 512;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal readonly int Port, Day, Good, Quantity, Currency;
        internal readonly string PortName;
        private readonly uint[] _sales;

        private CargoReceiptTerms(int port, string name, int day, int good, int quantity, int currency, uint[] sales)
        {
            Port = port; PortName = name; Day = day; Good = good; Quantity = quantity; Currency = currency;
            _sales = (uint[])sales.Clone();
        }

        internal static CargoReceiptTerms Create(int port, string name, int day, int good, int quantity,
            int currency, int netCost, uint[] sales)
        {
            if (port < 0 || string.IsNullOrWhiteSpace(name) || name.Length > MaxNameBytes ||
                Utf8.GetByteCount(name) > MaxNameBytes || day < 0 || good <= 0 ||
                quantity == 0 || quantity < -MaxUnits || quantity > MaxUnits || currency < 0 || currency > 3 ||
                sales == null || sales.Length != (quantity < 0 ? -quantity : 0) || !DistinctCargo(sales)) return null;
            var result = new CargoReceiptTerms(port, name, day, good, quantity, currency, sales);
            return result.ValidCost(netCost) ? result : null;
        }

        internal bool ValidCost(int cost) => cost != int.MinValue && (Quantity > 0 ? cost >= 0 : cost <= 0);

        private static bool DistinctCargo(uint[] ids)
        {
            for (int i = 0; i < ids.Length; i++)
                if (ids[i] == 0 || Array.IndexOf(ids, ids[i], 0, i) >= 0) return false;
            return true;
        }

        internal bool Matches(uint[] granted, uint[] sold)
        {
            if (granted == null || sold == null || granted.Length != (Quantity > 0 ? Quantity : 0) ||
                sold.Length != _sales.Length || !DistinctCargo(granted) || !DistinctCargo(sold)) return false;
            foreach (uint id in _sales)
                if (Array.IndexOf(sold, id) < 0) return false;
            return true;
        }

        internal void Write(BinaryWriter wr)
        {
            using (var buffer = new MemoryStream())
            using (var row = new BinaryWriter(buffer, Utf8, true))
            {
                byte[] name = Utf8.GetBytes(PortName);
                row.Write(Port); row.Write(Day); row.Write(Good); row.Write(Quantity); row.Write((byte)Currency);
                row.Write((ushort)name.Length); row.Write(name);
                foreach (uint id in _sales) row.Write(id);
                row.Flush();
                var bytes = buffer.ToArray();
                wr.Write((ushort)bytes.Length); wr.Write(bytes); wr.Write(Crc32.Compute(bytes));
            }
        }

        internal static CargoReceiptTerms Read(BinaryReader reader, int cost)
        {
            int size = reader.ReadUInt16();
            if (size == 0 || size > 19 + MaxNameBytes + MaxUnits * 4) throw new InvalidDataException("Invalid receipt length.");
            byte[] body = reader.ReadBytes(size);
            if (body.Length != size || reader.ReadUInt32() != Crc32.Compute(body)) throw new InvalidDataException("Damaged receipt terms.");
            using (var row = new BinaryReader(new MemoryStream(body, false)))
            {
                var result = ReadBody(row, cost);
                if (row.BaseStream.Position != size) throw new InvalidDataException("Unexpected receipt terms.");
                return result;
            }
        }

        private static CargoReceiptTerms ReadBody(BinaryReader rd, int cost)
        {
            int port = rd.ReadInt32(), day = rd.ReadInt32(), good = rd.ReadInt32(), quantity = rd.ReadInt32();
            int currency = rd.ReadByte(), length = rd.ReadUInt16();
            if (length == 0 || length > MaxNameBytes || quantity < -MaxUnits || quantity > MaxUnits)
                throw new InvalidDataException("Invalid receipt terms.");
            byte[] bytes = rd.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            var sales = new uint[quantity < 0 ? -quantity : 0];
            for (int i = 0; i < sales.Length; i++) sales[i] = rd.ReadUInt32();
            return Create(port, Utf8.GetString(bytes), day, good, quantity, currency, cost, sales) ??
                throw new InvalidDataException("Invalid receipt terms.");
        }
    }
}
