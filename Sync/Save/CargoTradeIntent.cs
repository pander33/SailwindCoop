using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Sync
{
    // One outstanding confirmed operation per authenticated player and world epoch.
    // The local record never authorizes gameplay; it is only a durable status lookup.
    internal sealed class CargoTradeIntent
    {
        private const int Version = 1;
        private readonly string _path;
        private readonly Guid _scope, _player;
        private readonly ulong _epoch;
        private bool _preserveBackup;

        internal Guid RequestId { get; private set; }
        internal Guid QuoteId { get; private set; }
        internal int NetCost { get; private set; }
        internal bool Pending => RequestId != Guid.Empty;

        private CargoTradeIntent(string path, Guid scope, Guid player, ulong epoch)
        {
            _path = path;
            _scope = scope;
            _player = player;
            _epoch = epoch;
        }

        internal static CargoTradeIntent Open(string directory, int slot, Guid scope, Guid player, ulong epoch)
        {
            if (slot < 0 || scope == Guid.Empty || player == Guid.Empty || epoch == 0)
                throw new ArgumentException("Cargo intent requires a verified player, world epoch and slot.");
            string path = Path.Combine(directory, "SailwindCoop-CargoIntents",
                slot.ToString(System.Globalization.CultureInfo.InvariantCulture), player.ToString("N"), scope.ToString("N") + ".dat");
            var intent = new CargoTradeIntent(path, scope, player, epoch);
            if (!File.Exists(path) && !File.Exists(path + ".bak")) return intent;
            AtomicSaveFile.Read(path, stream =>
            {
                using (var rd = new BinaryReader(stream))
                {
                    if (stream.Length != 80 || rd.ReadInt32() != Version || ReadGuid(rd) != scope ||
                        ReadGuid(rd) != player || rd.ReadUInt64() != epoch)
                        throw new InvalidDataException("Cargo intent belongs to a different player or world epoch.");
                    var request = ReadGuid(rd);
                    var quote = ReadGuid(rd);
                    int cost = rd.ReadInt32();
                    if ((request == Guid.Empty) != (quote == Guid.Empty) || (request == Guid.Empty && cost != 0))
                        throw new InvalidDataException("Invalid cargo trade intent.");
                    intent.RequestId = request;
                    intent.QuoteId = quote;
                    intent.NetCost = cost;
                    return true;
                }
            }, out intent._preserveBackup);
            if (intent._preserveBackup && !intent.Pending)
                throw new InvalidDataException("An older empty cargo intent cannot prove the last checkout was settled.");
            return intent;
        }

        private static Guid ReadGuid(BinaryReader rd) => new Guid(rd.ReadBytes(16));

        internal bool Record(Guid request, Guid quote, int cost)
        {
            if (Pending || request == Guid.Empty || quote == Guid.Empty) return false;
            Save(request, quote, cost);
            return true;
        }

        internal bool Resolve(Guid request)
        {
            if (!Pending || RequestId != request) return false;
            Save(Guid.Empty, Guid.Empty, 0);
            return true;
        }

        private void Save(Guid request, Guid quote, int cost)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            AtomicSaveFile.Write(_path, stream =>
            {
                using (var wr = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    wr.Write(Version);
                    wr.Write(_scope.ToByteArray());
                    wr.Write(_player.ToByteArray());
                    wr.Write(_epoch);
                    wr.Write(request.ToByteArray());
                    wr.Write(quote.ToByteArray());
                    wr.Write(cost);
                }
            }, _preserveBackup);
            _preserveBackup = false;
            RequestId = request;
            QuoteId = quote;
            NetCost = cost;
        }
    }
}
