using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Sync
{
    // This local file is only a durable status lookup. Only the server can
    // approve a charge or issue an item placement.
    internal sealed class CarrierIntent
    {
        private const int Version = 1, WireSize = 94;
        private readonly string _path;
        private readonly Guid _world, _player;
        private readonly ulong _epoch;
        private bool _preserveBackup;

        internal sealed class Selection
        {
            internal Guid Request, Quote;
            internal uint Item, Revision;
            internal int Port, Fee;
            internal byte Currency;
            internal bool Withdraw;
        }
        internal Selection Pending { get; private set; }

        private CarrierIntent(string path, Guid world, Guid player, ulong epoch)
        {
            _path = path; _world = world; _player = player; _epoch = epoch;
        }

        internal static CarrierIntent Open(string folder, int slot, Guid world, Guid player, ulong epoch)
        {
            if (slot < 0 || world == Guid.Empty || player == Guid.Empty || epoch == 0)
                throw new ArgumentException("Carrier intent requires a verified world epoch and player.");
            string path = Path.Combine(folder, "SailwindCoop-CarrierIntents",
                slot.ToString(System.Globalization.CultureInfo.InvariantCulture), player.ToString("N"), world.ToString("N") + ".dat");
            var intent = new CarrierIntent(path, world, player, epoch);
            if (!File.Exists(path) && !File.Exists(path + ".bak")) return intent;
            AtomicSaveFile.Read(path, stream =>
            {
                using (var rd = new BinaryReader(stream))
                {
                    if (stream.Length != WireSize || rd.ReadInt32() != Version || ReadGuid(rd) != world ||
                        ReadGuid(rd) != player || rd.ReadUInt64() != epoch)
                        throw new InvalidDataException("Mismatched or truncated carrier intent.");
                    var selection = new Selection
                    {
                        Request = ReadGuid(rd), Quote = ReadGuid(rd), Item = rd.ReadUInt32(), Revision = rd.ReadUInt32(),
                        Port = rd.ReadInt32(), Fee = rd.ReadInt32(), Currency = rd.ReadByte()
                    };
                    byte mode = rd.ReadByte();
                    if (mode > 1 || (selection.Request == Guid.Empty ? !Empty(selection, mode) : !Valid(selection)))
                        throw new InvalidDataException("Invalid carrier intent.");
                    selection.Withdraw = mode == 1;
                    intent.Pending = selection.Request == Guid.Empty ? null : selection;
                    return true;
                }
            }, out intent._preserveBackup);
            if (intent._preserveBackup && intent.Pending == null)
                throw new InvalidDataException("An older empty carrier intent cannot prove the last move was settled.");
            return intent;
        }

        private static bool Valid(Selection s) => s.Request != Guid.Empty && s.Quote != Guid.Empty &&
            s.Item > 0 && s.Item <= int.MaxValue && s.Revision > 0 && s.Port >= 0 && s.Fee >= 0 && s.Currency <= 3;

        private static bool Empty(Selection s, byte mode) => s.Quote == Guid.Empty && s.Item == 0 && s.Revision == 0 &&
            s.Port == 0 && s.Fee == 0 && s.Currency == 0 && mode == 0;

        private static Guid ReadGuid(BinaryReader rd) => new Guid(rd.ReadBytes(16));

        internal bool Record(Selection selection)
        {
            if (Pending != null || selection == null || !Valid(selection)) return false;
            Save(selection);
            return true;
        }

        internal bool Resolve(Guid request)
        {
            if (Pending == null || Pending.Request != request) return false;
            Save(null);
            return true;
        }

        private void Save(Selection selection)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var write = selection ?? new Selection();
            AtomicSaveFile.Write(_path, stream =>
            {
                using (var wr = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    wr.Write(Version); wr.Write(_world.ToByteArray()); wr.Write(_player.ToByteArray()); wr.Write(_epoch);
                    wr.Write(write.Request.ToByteArray()); wr.Write(write.Quote.ToByteArray());
                    wr.Write(write.Item); wr.Write(write.Revision); wr.Write(write.Port); wr.Write(write.Fee);
                    wr.Write(write.Currency); wr.Write((byte)(write.Withdraw ? 1 : 0));
                }
            }, _preserveBackup);
            _preserveBackup = false;
            Pending = selection;
        }
    }
}
