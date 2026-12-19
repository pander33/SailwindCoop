using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One unresolved purchase per exact local player, world and epoch. The
    // file authorizes status lookup only, never submission of a new purchase.
    internal static class NativeShelfPurchaseJournal
    {
        private const uint Format = 0x31534A4Eu; // NJS1
        private const int Bytes = 38;

        internal readonly struct Pending
        {
            internal readonly Guid Id;
            internal readonly ushort Site;
            internal readonly uint Revision;
            internal readonly int Prefab, Currency, Debit;

            internal Pending(Guid id, ushort site, uint revision, int prefab, int currency, int debit)
            { Id = id; Site = site; Revision = revision; Prefab = prefab; Currency = currency; Debit = debit; }

            internal bool Valid => Id != Guid.Empty && Site != 0 && Revision < NativeShelfCheckoutWire.StatusRevision &&
                NativeShelfCheckoutWire.ValidTerms(Prefab, Currency, Debit);

            internal bool SameTicket(Pending other) => Valid && other.Valid && Id == other.Id &&
                Site == other.Site && Revision == other.Revision && Prefab == other.Prefab &&
                Currency == other.Currency && Debit == other.Debit;

            internal bool Matches(NativeShelfCheckoutWire.Projection projection) => Valid &&
                projection.Site == Site && projection.PrefabIndex == Prefab && projection.Currency == Currency &&
                projection.Debit == Debit && projection.ItemId != 0 && projection.Revision == Revision + 1u;
        }

        internal static IDisposable Lock(string path) =>
            new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        internal static Pending Read(string path)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var r = new BinaryReader(f);
                if (f.Length != Bytes || r.ReadUInt32() != Format)
                    throw new InvalidDataException("Invalid shelf purchase ticket.");
                var result = new Pending(new Guid(r.ReadBytes(16)), r.ReadUInt16(), r.ReadUInt32(), r.ReadInt32(),
                    r.ReadInt32(), r.ReadInt32());
                if (!result.Valid) throw new InvalidDataException("Invalid shelf purchase terms.");
                return result;
            }
            catch (FileNotFoundException) { return default; }
        }

        // Caller holds the same lease used by WriteNew. Preserve unresolved
        // evidence in a non-active file; never overwrite another checkout.
        internal static string ArchiveUnknown(string path, Pending value)
        {
            if (!value.SameTicket(Read(path)))
                throw new IOException("The shelf purchase ticket changed before archival.");
            string archive = path + ".unconfirmed-" + value.Id.ToString("N");
            File.Move(path, archive);
            return archive;
        }

        internal static void WriteNew(string path, Pending value)
        {
            if (!value.Valid) throw new ArgumentException("Invalid shelf purchase ticket.", nameof(value));
            AtomicSaveFile.WriteNew(path, stream =>
            {
                using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                w.Write(Format); w.Write(value.Id.ToByteArray()); w.Write(value.Site); w.Write(value.Revision);
                w.Write(value.Prefab); w.Write(value.Currency); w.Write(value.Debit);
            });
        }
    }
}
