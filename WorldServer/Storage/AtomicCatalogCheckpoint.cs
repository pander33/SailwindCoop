using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    // A generation names one selected pack and all other revisions still needed by
    // its facts. These are storage dependencies, not runtime provider authorization.
    // No production profile selects the layout or authors this sidecar yet.
    internal sealed class AtomicCatalogCheckpoint
    {
        internal const string SidecarKey = "atomic-catalog-closure-v1";
        internal const int MaxReferences = 16;
        private const byte Version = 1;
        private const int HeaderBytes = 1 + 4 + 1;
        private const int PinBytes = 64;
        private const int RowBytes = 4 + PinBytes;

        internal readonly struct PackRef
        {
            internal readonly int Revision;
            internal readonly string Pin;
            internal PackRef(int revision, string pin) { Revision = revision; Pin = pin; }
            internal string RelativePath => AtomicCatalogPackStore.RelativePackPath(Revision);
        }

        internal int SelectedRevision { get; }
        internal IReadOnlyList<PackRef> References { get; }

        private AtomicCatalogCheckpoint(int selected, PackRef[] references)
        {
            SelectedRevision = selected;
            References = Array.AsReadOnly(references);
        }

        internal static bool IsRequired(DurableWorldFeatures features) =>
            (features & DurableWorldFeatures.AtomicCatalogClosureV1) != 0;

        private static void Validate(int selected, PackRef[] rows)
        {
            int previous = 0;
            bool found = false;
            foreach (var row in rows)
            {
                if (row.Revision <= previous || !AtomicCatalogManifestV1.ValidPin(row.Pin))
                    throw new InvalidDataException("Invalid checkpoint atomic catalog reference order or pin.");
                previous = row.Revision;
                found |= row.Revision == selected;
            }
            if (!found) throw new InvalidDataException("The selected atomic catalog revision is not in the checkpoint references.");
        }

        // Encodes a detached draft. Selection requires the normal checkpoint writer;
        // this method stages no file, activates no feature and mutates no world.
        internal static byte[] Encode(int selected, params PackRef[] references)
        {
            if (references == null || references.Length == 0 || references.Length > MaxReferences)
                throw new InvalidDataException("Invalid checkpoint atomic catalog reference count.");
            var rows = (PackRef[])references.Clone();
            Array.Sort(rows, (a, b) => a.Revision.CompareTo(b.Revision));
            Validate(selected, rows);
            using var stream = new MemoryStream(HeaderBytes + rows.Length * RowBytes);
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write(Version);
                writer.Write(selected);
                writer.Write((byte)rows.Length);
                foreach (var row in rows)
                {
                    writer.Write(row.Revision);
                    writer.Write(Encoding.ASCII.GetBytes(row.Pin));
                }
            }
            return stream.ToArray();
        }

        internal static AtomicCatalogCheckpoint Read(DurableWorldFeatures features, IReadOnlyDictionary<string, byte[]> sidecars)
        {
            bool exists = sidecars.TryGetValue(SidecarKey, out byte[] encoded);
            if (!IsRequired(features))
            {
                if (exists) throw new InvalidDataException("Atomic catalog references require their checkpoint reader feature.");
                return null;
            }
            if (!exists || encoded == null || encoded.Length < HeaderBytes ||
                encoded.Length > HeaderBytes + MaxReferences * RowBytes)
                throw new InvalidDataException("Missing or invalid checkpoint atomic catalog references.");

            using var reader = new BinaryReader(new MemoryStream(encoded, writable: false), Encoding.ASCII);
            if (reader.ReadByte() != Version) throw new InvalidDataException("Unsupported checkpoint atomic catalog reference schema.");
            int selected = reader.ReadInt32();
            int count = reader.ReadByte();
            if (count == 0 || count > MaxReferences || encoded.Length != HeaderBytes + count * RowBytes)
                throw new InvalidDataException("Invalid checkpoint atomic catalog reference count.");
            var rows = new PackRef[count];
            for (int i = 0; i < count; ++i)
                rows[i] = new PackRef(reader.ReadInt32(), Encoding.ASCII.GetString(reader.ReadBytes(PinBytes)));
            Validate(selected, rows);
            return new AtomicCatalogCheckpoint(selected, rows);
        }

        internal static byte[] ReadVerifiedPack(string worldDir, PackRef reference)
        {
            try { return AtomicCatalogPackStore.ReadVerifiedBytes(worldDir, reference.Revision, reference.Pin); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                throw new InvalidDataException("Cannot verify checkpoint atomic catalog " + reference.RelativePath + ": " + ex.Message, ex);
            }
        }

        internal static AtomicCatalogCheckpoint VerifyPacks(string worldDir, WorldDatabase db)
        {
            var selection = Read(db.RequiredDurableFeatures, db.Sidecars);
            if (selection != null)
                foreach (var reference in selection.References)
                    ReadVerifiedPack(worldDir, reference);
            return selection;
        }
    }
}
