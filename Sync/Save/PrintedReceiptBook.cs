using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Private local display state, never evidence of a sale. Native exposes twelve ordered receipts.
    // The single draft/id pair is only for the existing one-at-a-time confirmed cargo checkout.
    internal sealed class PrintedReceiptBook
    {
        internal const int Capacity = 12;
        private const int Magic = 0x31524353, MaxRows = 256, MaxString = 1024, MaxFile = 131072;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string _path, _world;
        private readonly Guid _player;
        private readonly int _slot;
        private readonly ulong _epoch;
        private TradeReceipt[] _rows = new TradeReceipt[Capacity];
        private TradeReceipt _draft;
        private Guid _last;
        private bool _preserveBackup, _dirty, _provisionalSeed;
        // A temporary read error is not proof that the primary is corrupt. Keep native events
        // only in memory until the latest valid base can be read; never publish an empty book as that base.
        private bool _awaitingRead, _pendingDraftRetired;
        private TradeReceipt[] _pendingSeed;
        private readonly List<TradeReceipt> _pendingPrints = new List<TradeReceipt>(Capacity);
        internal bool IsLoaded => !_awaitingRead;

        private PrintedReceiptBook(string path, int slot, string world, ulong epoch, Guid player)
        { _path = path; _slot = slot; _world = world; _epoch = epoch; _player = player; }
        internal bool Matches(int slot, string world, ulong epoch, Guid player) =>
            _slot == slot && _epoch == epoch && _player == player && string.Equals(_world, world, StringComparison.Ordinal);
        internal TradeReceipt[] Rows => CopyRows(_rows);
        internal TradeReceipt Draft => Copy(_draft);
        internal bool HasDraft => _draft != null;
        internal bool HasState { get; private set; }

        internal static PrintedReceiptBook Open(string directory, int slot, string world, ulong epoch, Guid player)
        {
            if (string.IsNullOrEmpty(directory) || slot < 0 || string.IsNullOrWhiteSpace(world) ||
                Utf8.GetByteCount(world) > MaxString || epoch == 0 || player == Guid.Empty)
                throw new ArgumentException("Missing authenticated receipt scope.");
            // Preserve exact ordinal WorldId (including distinct textual aliases), never use it as a file name.
            using (var sha = SHA256.Create())
            {
                string identity = player.ToString("N") + ":" + epoch.ToString(CultureInfo.InvariantCulture) + ":" + world;
                string key = BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(identity)), 0, 16).Replace("-", "");
                string path = Path.Combine(directory, "SailwindCoop-Receipts",
                    slot.ToString(CultureInfo.InvariantCulture) + "-" + key + ".dat");
                var book = new PrintedReceiptBook(path, slot, world, epoch, player);
                book._awaitingRead = !book.TryLoadLatest();
                return book;
            }
        }

        private enum ReadResult { Missing, Invalid, Unavailable, Loaded }

        private ReadResult ReadFile(string path)
        {
            // File.Exists hides access errors. A sharing violation (or other unavailable
            // file) must never be treated like a missing/invalid primary or selected over its backup.
            FileStream stream;
            try { stream = File.OpenRead(path); }
            catch (FileNotFoundException) { return ReadResult.Missing; }
            catch (DirectoryNotFoundException) { return ReadResult.Missing; }
            catch (IOException) { return ReadResult.Unavailable; }
            catch (UnauthorizedAccessException) { return ReadResult.Unavailable; }
            using (stream)
            {
                try { Read(stream); return ReadResult.Loaded; }
                catch (InvalidDataException) { return ReadResult.Invalid; }
                catch (EndOfStreamException) { return ReadResult.Invalid; }
                catch (ArgumentException) { return ReadResult.Invalid; }
                catch (IOException) { return ReadResult.Unavailable; }
                catch (UnauthorizedAccessException) { return ReadResult.Unavailable; }
            }
        }

        private bool TryLoadLatest()
        {
            ReadResult primary = ReadFile(_path);
            if (primary == ReadResult.Unavailable) return false;
            if (primary == ReadResult.Loaded)
            {
                HasState = true;
                _preserveBackup = false;
                return true;
            }
            // Only confirmed invalid/missing bytes justify recovery from the previous snapshot.
            ReadResult backup = ReadFile(_path + ".bak");
            if (backup == ReadResult.Unavailable) return false;
            if (backup == ReadResult.Loaded)
            {
                HasState = _preserveBackup = true;
                return true;
            }
            if (primary == ReadResult.Missing && backup == ReadResult.Missing) return true;
            throw new InvalidDataException("Receipt store and backup are invalid or missing.");
        }

        private void ResolvePendingRead()
        {
            if (!_awaitingRead) return;
            if (!TryLoadLatest()) throw new IOException("Local receipt store is temporarily unavailable; pending prints are not saved yet.");
            _awaitingRead = false;
            if (!HasState && _pendingSeed != null)
            {
                _rows = _pendingSeed;
                HasState = _dirty = true;
            }
            _pendingSeed = null;
            // Queue in chronological order; trim the oldest events because the native list is
            // twelve entries. These are distinct print events, even when their values are identical.
            foreach (var row in _pendingPrints) AppendPrint(row);
            _pendingPrints.Clear();
            if (_pendingDraftRetired) _draft = null;
            _pendingDraftRetired = false;
        }

        internal void Seed(TradeReceipt[] scopedImport)
        {
            if (HasState || scopedImport == null || !scopedImport.Take(Capacity).Any(r => r != null && r.day >= 0)) return;
            if (_awaitingRead)
            {
                // The imported save is permitted only as a first seed, never a replacement
                // for a durable book that happens to be temporarily unavailable.
                _pendingSeed = CopyRows(scopedImport);
                _provisionalSeed = true;
                return;
            }
            _rows = CopyRows(scopedImport);
            HasState = _dirty = _provisionalSeed = true;
        }

        // Failed provisional joins cannot seed a later Start new. Already-published native events
        // get one last I/O retry without looking at the departing Unity scene.
        internal void Depart()
        {
            if (_provisionalSeed)
            {
                _rows = new TradeReceipt[Capacity];
                _pendingSeed = null;
                HasState = _dirty = _provisionalSeed = false;
            }
            else SaveSeed();
        }

        // The native book is twelve slots. A modded or imported book can be wider; never truncate
        // its authenticated source / UI buffer, and do not adopt those extra positions into this cache.
        internal TradeReceipt[] OverlayRows(TradeReceipt[] current)
        {
            if (_awaitingRead) return current;
            var rows = Rows;
            if (current == null || current.Length <= Capacity) return rows;
            var wider = (TradeReceipt[])current.Clone();
            Array.Copy(rows, wider, Capacity);
            return wider;
        }

        internal void RestoreCold(SaveContainer container)
        { if (HasState && container != null) container.tradeReceipts = OverlayRows(container.tradeReceipts); }

        // Called only for an explicitly bound first import, a print, a tracked draft change, or a retry
        // of a failed write. A blank/partially loaded Unity list can never replace an existing snapshot.
        internal void SaveSeed()
        {
            _provisionalSeed = false;
            ResolvePendingRead();
            if (!_dirty) return;
            Write(_rows, _draft, _last);
            _dirty = false;
        }

        internal void Printed(TradeReceipt printed, bool fromCurrentDraft)
        {
            if (printed == null) return;
            var row = Copy(printed);
            if (_awaitingRead)
            {
                if (_pendingPrints.Count == Capacity) _pendingPrints.RemoveAt(0);
                _pendingPrints.Add(row);
                _pendingDraftRetired |= fromCurrentDraft;
            }
            else
            {
                AppendPrint(row);
                if (fromCurrentDraft) _draft = null;
            }
            SaveSeed(); // If I/O fails, retain the native event in memory for the next event/teardown.
        }

        private void AppendPrint(TradeReceipt row)
        {
            Array.Copy(_rows, 0, _rows, 1, Capacity - 1);
            _rows[0] = row;
            HasState = _dirty = true;
        }

        internal void TrackDraft(TradeReceipt current)
        {
            // Ordinary unprinted native drafts remain ephemeral. Only maintain one already projected draft.
            if (_draft == null) return;
            var next = current != null && current.day >= 0 ? Copy(current) : null;
            if (Same(_draft, next)) { SaveSeed(); return; }
            _draft = next;
            _dirty = true;
            SaveSeed();
        }

        private static bool Same(TradeReceipt a, TradeReceipt b) => ReferenceEquals(a,b) || a != null && b != null &&
            a.portName == b.portName && a.day == b.day && a.goods.SequenceEqual(b.goods) &&
            a.tradeAmounts.SequenceEqual(b.tradeAmounts) && a.tradeTotals.SequenceEqual(b.tradeTotals) &&
            a.tradeCurrencies.SequenceEqual(b.tradeCurrencies);

        internal bool Project(Guid request, TradeReceipt nativeDraft,
            Func<TradeReceipt[], TradeReceipt, TradeReceipt> project, out bool draftChanged)
        {
            draftChanged = false;
            if (request == Guid.Empty || project == null) throw new ArgumentException("Missing confirmed receipt identity.");
            if (_awaitingRead) SaveSeed(); // Must establish the prior cursor before deciding that this receipt is new.
            if (_last == request) { SaveSeed(); return false; }
            var rows = Rows;
            var original = nativeDraft != null && nativeDraft.day >= 0 ? Copy(nativeDraft) : null;
            var draft = project(rows, Copy(original));
            if (draft != null && draft.day < 0) draft = null;
            draftChanged = !Same(original, draft);
            // Printing an independent off-port receipt must not make the unrelated native draft durable.
            if (!draftChanged && !HasDraft) draft = null;
            // Do not advance the replay marker or publish a row if its contents could not be committed.
            rows = CopyRows(rows); draft = Copy(draft);
            Write(rows, draft, request);
            _rows = rows; _draft = draft; _last = request;
            HasState = true; _dirty = false;
            return true;
        }

        private static TradeReceipt[] CopyRows(TradeReceipt[] source)
        {
            var result = new TradeReceipt[Capacity];
            for (int i = 0; i < Math.Min(Capacity, source.Length); i++) result[i] = Copy(source[i]);
            return result;
        }
        private static TradeReceipt Copy(TradeReceipt row)
        {
            if (row == null) return null;
            int width = Math.Max(Capacity, Math.Max(Math.Max(row.goods?.Length ?? 0, row.tradeAmounts?.Length ?? 0),
                Math.Max(row.tradeTotals?.Length ?? 0, row.tradeCurrencies?.Length ?? 0)));
            if (width > MaxRows || Utf8.GetByteCount(row.portName ?? "") > MaxString)
                throw new InvalidDataException("Trade receipt exceeds local display limits.");
            int[] CopyColumn(int[] source) { var copy = new int[width]; if (source != null) Array.Copy(source, copy, source.Length); return copy; }
            return new TradeReceipt { day = row.day, portName = row.portName ?? "", goods = CopyColumn(row.goods),
                tradeAmounts = CopyColumn(row.tradeAmounts), tradeTotals = CopyColumn(row.tradeTotals), tradeCurrencies = CopyColumn(row.tradeCurrencies) };
        }

        private static byte[] ReadBytes(BinaryReader r, int count)
        {
            byte[] data = r.ReadBytes(count);
            if (data.Length != count) throw new EndOfStreamException();
            return data;
        }
        private static void PutText(BinaryWriter w, string value)
        { byte[] bytes = Utf8.GetBytes(value); if (bytes.Length > MaxString) throw new InvalidDataException(); w.Write((ushort)bytes.Length); w.Write(bytes); }
        private static string GetText(BinaryReader r)
        { int n = r.ReadUInt16(); if (n > MaxString) throw new InvalidDataException(); return Utf8.GetString(ReadBytes(r,n)); }

        private static void PutRow(BinaryWriter w, TradeReceipt row)
        {
            w.Write((byte)(row != null ? 1 : 0));
            if (row == null) return;
            w.Write(row.day); PutText(w, row.portName ?? "");
            w.Write((ushort)row.goods.Length);
            for (int i=0; i<row.goods.Length; i++)
            { w.Write(row.goods[i]); w.Write(row.tradeAmounts[i]); w.Write(row.tradeTotals[i]); w.Write(row.tradeCurrencies[i]); }
        }
        private static TradeReceipt GetRow(BinaryReader r)
        {
            int present=r.ReadByte();
            if (present==0) return null;
            if (present!=1) throw new InvalidDataException();
            int day=r.ReadInt32(); string port=GetText(r); int width=r.ReadUInt16();
            if (width<Capacity || width>MaxRows) throw new InvalidDataException();
            var row=new TradeReceipt { day=day, portName=port, goods=new int[width], tradeAmounts=new int[width],
                tradeTotals=new int[width], tradeCurrencies=new int[width] };
            for(int i=0;i<width;i++)
            { row.goods[i]=r.ReadInt32(); row.tradeAmounts[i]=r.ReadInt32(); row.tradeTotals[i]=r.ReadInt32(); row.tradeCurrencies[i]=r.ReadInt32(); }
            return row;
        }

        private void Write(TradeReceipt[] rows, TradeReceipt draft, Guid last)
        {
            using (var body=new MemoryStream())
            using (var w=new BinaryWriter(body,Utf8,true))
            {
                w.Write(Magic); w.Write(_slot); PutText(w,_world); w.Write(_epoch); w.Write(_player.ToByteArray());
                w.Write(last.ToByteArray()); foreach(var row in rows) PutRow(w,row); PutRow(w,draft); w.Flush();
                var bytes=body.ToArray(); uint crc=Crc32.Compute(bytes);
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                AtomicSaveFile.Write(_path, s => { using(var output=new BinaryWriter(s,Utf8,true)) { output.Write(crc); output.Write(bytes); } }, _preserveBackup);
            }
            _preserveBackup=false;
        }

        private void Read(Stream stream)
        {
            if (stream.Length<4 || stream.Length>MaxFile) throw new InvalidDataException("Invalid receipt file size.");
            using (var wrapper=new BinaryReader(stream,Utf8,true))
            {
                uint crc=wrapper.ReadUInt32(); byte[] bytes=ReadBytes(wrapper,(int)stream.Length-4);
                if (crc!=Crc32.Compute(bytes)) throw new InvalidDataException("Invalid receipt checksum.");
                using(var body=new MemoryStream(bytes,false))
                using(var r=new BinaryReader(body,Utf8))
                {
                    if (r.ReadInt32()!=Magic || !Matches(r.ReadInt32(),GetText(r),r.ReadUInt64(),new Guid(ReadBytes(r,16))))
                        throw new InvalidDataException("Receipt scope mismatch.");
                    var id=new Guid(ReadBytes(r,16)); var rows=new TradeReceipt[Capacity];
                    for(int i=0;i<rows.Length;i++) rows[i]=GetRow(r);
                    var draft=GetRow(r);
                    if(body.Position!=body.Length || draft!=null && (draft.day<0 || id==Guid.Empty)) throw new InvalidDataException();
                    _rows=rows; _draft=draft; _last=id;
                }
            }
        }
    }
}
