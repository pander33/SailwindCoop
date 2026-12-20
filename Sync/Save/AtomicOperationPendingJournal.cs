using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Runtime;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.Sync
{
    // One slot/actor/world/epoch file intentionally spans restores. A new lineage cannot make
    // an old unresolved purchase disappear by selecting another filename.
    internal sealed class AtomicOperationPendingJournal
    {
        internal enum Stage : byte { Clear, Preparing, Recovered, ConfirmRecorded, CancelRecorded, ArchivedNeedsSnapshot }
        internal sealed class State
        {
            internal W.Scope Stream;
            internal W.Key K;
            internal ulong Cut, Closed, ArchiveCut;
            internal Stage Phase;
            internal ushort Kind;
            internal byte[] Command = Array.Empty<byte>(), Terms = Array.Empty<byte>();
            internal bool Pending => Phase != Stage.Clear;

            internal static State Clear(W.Scope stream, ulong cut, ulong closed) =>
                new State { Stream = stream, Cut = cut, Closed = closed };
            internal bool Valid()
            {
                if (!Stream.Valid || Phase > Stage.ArchivedNeedsSnapshot || Command == null || Terms == null ||
                    Command.Length > W.MaxRequest || Terms.Length > W.MaxTerms) return false;
                if (!Pending) return Kind == 0 && Command.Length == 0 && Terms.Length == 0 && ArchiveCut == 0;
                if (!K.Stream.Equals(Stream) || K.Id == Guid.Empty || K.Sequence == 0 || Kind == 0 || Command.Length == 0) return false;
                if (Phase == Stage.ArchivedNeedsSnapshot) return K.Sequence <= Closed && ArchiveCut > 0 && ArchiveCut <= Cut;
                if (ArchiveCut != 0 || (Phase == Stage.ConfirmRecorded && Terms.Length == 0)) return false;
                // The fence can overtake our pending sequence without revealing this exact key's result.
                return K.Sequence <= Closed || K.Sequence - 1 == Closed;
            }
        }

        const uint Magic = 0x314A4F41; // AOJ1
        const int MaxFile = W.MaxRequest + W.MaxTerms + 200;
        readonly string file;
        readonly int slot;
        readonly W.Scope owner;
        readonly Func<Func<int, bool>, bool> withLease;

        internal AtomicOperationPendingJournal(string profileDirectory, int activeSlot, W.Scope stream,
            Func<Func<int, bool>, bool> slotLease = null)
        {
            if (string.IsNullOrWhiteSpace(profileDirectory) || activeSlot < 0 || activeSlot >= 64 || !stream.Valid)
                throw new ArgumentException("Invalid atomic journal profile.");
            slot = activeSlot; owner = stream; withLease = slotLease ?? LocalInstanceSlot.WithActiveLease;
            file = Path.Combine(Path.GetFullPath(profileDirectory), "atomic-v1",
                slot.ToString(System.Globalization.CultureInfo.InvariantCulture), FileKey(stream, false) + ".pending");
        }

        // Fixed-length, case-insensitive-safe names avoid exceeding net46 path limits when staging/archiving.
        static string FileKey(W.Scope stream, bool includeLineage)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                writer.Write(stream.World.ToByteArray()); writer.Write(stream.Epoch); writer.Write(stream.Actor.ToByteArray());
                if (includeLineage) writer.Write(stream.Lineage.ToByteArray());
                return BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-", "");
            }
        }

        bool WithFileLock(Func<bool> operation)
        {
            try
            {
                return withLease(held =>
                {
                    if (held != slot) return false;
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    using (new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        return operation();
                    }
                });
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException ||
                e is ArgumentException || e is OverflowException) { return false; }
        }

        State Load(string path)
        {
            using (var input = File.OpenRead(path))
            {
                var state = Read(input);
                if (!state.Stream.SameActorWorld(owner)) throw new InvalidDataException("Atomic journal profile mismatch.");
                return state;
            }
        }

        bool Locked(Func<State, bool> operation) => WithFileLock(() =>
        {
            State old;
            try { old = Load(file); }
            catch (FileNotFoundException)
            {
                // A missing active file with a last-good backup is a recovery incident, not a clean new profile.
                try { using (File.OpenRead(file + ".bak")) return false; }
                catch (FileNotFoundException) { old = null; }
            }
            return operation(old);
        });

        internal bool TryRead(out State current)
        {
            State found = null;
            bool ok = Locked(old => { found = old; return true; });
            current = found; return ok;
        }

        // Re-read and compare under an exclusive file lock. Null return refuses the transition.
        internal bool Change(Func<State, State> transition) => Locked(old =>
        {
            ulong previousCut = old?.Cut ?? 0, previousClosed = old?.Closed ?? 0;
            var previousStream = old?.Stream ?? owner;
            var next = transition(old);
            if (next == null || !next.Valid() || !next.Stream.Equals(owner)) return false;
            if (old != null && (!previousStream.Equals(next.Stream) || next.Cut < previousCut || next.Closed < previousClosed)) return false;
            Persist(old, next); return true;
        });

        // Archive the exact local action/consent bytes before replacing its phase. A rotating
        // .bak is not an archive, and a closed sequence is not a receipt for this operation.
        internal bool RecordArchived(W.Frame reply) => Change(old =>
        {
            if (reply == null || reply.Type != W.Tag.Archived || old == null || !old.Pending ||
                !old.K.Equals(reply.K) || !old.Stream.Equals(owner) || old.Cut > reply.Cut || old.Closed > reply.LastClosed)
                return null;
            if (old.Phase != Stage.ArchivedNeedsSnapshot)
            {
                byte[] evidence;
                using (var mem = new MemoryStream()) { Write(mem, old); evidence = mem.ToArray(); }
                if (!PreserveEvidence(evidence, ".archived-unknown")) return null;
                old.ArchiveCut = reply.Cut;
            }
            old.Cut = reply.Cut; old.Closed = reply.LastClosed; old.Phase = Stage.ArchivedNeedsSnapshot;
            return old;
        });

        void Persist(State old, State next)
        {
            if (old == null) AtomicSaveFile.WriteNew(file, s => Write(s, next));
            else AtomicSaveFile.Write(file, s => Write(s, next)); // Rotate only the validated prior record.
        }

        // Recovery never uses a backup as proof of the actor head. No known key means the user may
        // adopt an actual server Open, not infer the result of a vanished purchase from an empty head.
        internal bool TryReviewBackup(out State backup)
        {
            State found = null;
            bool valid = WithFileLock(() =>
            {
                if (!NeedsRepair(out _)) return false;
                try { found = Load(file + ".bak"); }
                catch (FileNotFoundException) { }
                return true;
            });
            backup = found; return valid;
        }

        bool NeedsRepair(out bool primaryExists)
        {
            primaryExists = true;
            try { Load(file); return false; }
            catch (FileNotFoundException)
            {
                primaryExists = false;
                // With no evidence here, authenticated Head is handled by the normal lost-device path.
                try { using (File.OpenRead(file + ".bak")) return true; }
                catch (FileNotFoundException) { return false; }
            }
            catch (Exception e) when (e is EndOfStreamException || e is InvalidDataException) { return true; }
        }

        internal bool RecoverReviewed(W.Key displayed, W.Frame verifiedHead) => WithFileLock(() =>
        {
            if (verifiedHead == null || verifiedHead.Type != W.Tag.Head || !verifiedHead.K.Stream.Equals(owner) ||
                !displayed.Stream.Equals(owner) || displayed.Id == Guid.Empty || displayed.Sequence == 0 ||
                !NeedsRepair(out bool primaryExists)) return false;
            State backup;
            try { backup = Load(file + ".bak"); } catch (FileNotFoundException) { backup = null; }
            if (backup != null && (!backup.Stream.Equals(owner) || backup.Cut > verifiedHead.Cut || backup.Closed > verifiedHead.LastClosed))
                return false;
            State next;
            if (backup != null && backup.Pending)
            {
                if (!backup.K.Equals(displayed)) return false;
                if (displayed.Sequence > verifiedHead.LastClosed &&
                    (displayed.Sequence != verifiedHead.LastClosed + 1 ||
                    (verifiedHead.Handle != Guid.Empty && (verifiedHead.Handle != displayed.Id || verifiedHead.Kind != backup.Kind ||
                        !verifiedHead.BodyEquals(backup.Command))))) return false;
                next = backup; next.Cut = verifiedHead.Cut; next.Closed = verifiedHead.LastClosed;
                // A compacted receipt still needs a post-archive scoped snapshot, not another confirmation prompt.
                if (next.Phase != Stage.ArchivedNeedsSnapshot) next.Phase = Stage.Recovered;
            }
            else
            {
                if (verifiedHead.Handle != displayed.Id || verifiedHead.LastClosed == ulong.MaxValue ||
                    verifiedHead.LastClosed + 1 != displayed.Sequence) return false;
                next = new State { Stream = owner, K = displayed, Kind = verifiedHead.Kind, Command = verifiedHead.CopyBody(),
                    Phase = Stage.Recovered, Cut = verifiedHead.Cut, Closed = verifiedHead.LastClosed };
            }
            return next.Valid() && PublishRepair(next, primaryExists);
        });

        bool PublishRepair(State next, bool primaryExists)
        {
            if (primaryExists)
            {
                // Preserve bounded damaged evidence before replacing it. An I/O error leaves the active file alone.
                byte[] evidence;
                using (var input = File.OpenRead(file))
                {
                    if (input.Length > MaxFile) return false;
                    using (var reader = new BinaryReader(input)) evidence = reader.ReadBytes(checked((int)input.Length));
                }
                if (!PreserveEvidence(evidence, ".damaged-history")) return false;
                AtomicSaveFile.Write(file, s => Write(s, next), preserveBackup: true);
            }
            else AtomicSaveFile.WriteNew(file, s => Write(s, next));
            return true;
        }

        // Content addressing makes an interrupted archive+primary replacement safe to retry.
        // Never overwrite conflicting evidence, even when the name already exists.
        bool PreserveEvidence(byte[] evidence, string suffix)
        {
            string id;
            using (var sha = SHA256.Create()) id = BitConverter.ToString(sha.ComputeHash(evidence)).Replace("-", "");
            string path = Path.Combine(Path.GetDirectoryName(file), id + suffix);
            try
            {
                using (var existing = File.OpenRead(path))
                {
                    if (existing.Length != evidence.Length) return false;
                    foreach (var b in evidence) if (existing.ReadByte() != b) return false;
                }
            }
            catch (FileNotFoundException) { AtomicSaveFile.WriteNew(path, s => s.Write(evidence, 0, evidence.Length)); }
            return true;
        }

        // Must be called only after verified restore provenance, new head, scoped snapshot and explicit UI consent.
        // On interruption the private archive and/or OLD active file survive. An existing archive must match byte for byte.
        internal bool ArchiveOld(W.Scope destination, W.Key displayedOld, ulong newCut, ulong newClosed) => WithFileLock(() =>
        {
            bool damaged = NeedsRepair(out bool primaryExists);
            // No valid primary: only the exact old pending shown from a validated backup is eligible.
            State old = Load(damaged ? file + ".bak" : file);
            if ((damaged && !old.Pending) || !destination.Equals(owner) || !old.Stream.SameActorWorld(destination) ||
                old.Stream.Lineage == destination.Lineage || !old.Stream.Equals(displayedOld.Stream) || (old.Pending ? !old.K.Equals(displayedOld) : (displayedOld.Id != Guid.Empty || displayedOld.Sequence != 0))) return false;
            string archive = Path.Combine(Path.GetDirectoryName(file), FileKey(old.Stream, true) + ".previous-history-unknown");
            byte[] historical;
            using (var mem = new MemoryStream()) { Write(mem, old); historical = mem.ToArray(); }
            try
            {
                using (var input = File.OpenRead(archive))
                {
                    if (input.Length != historical.Length) return false;
                    foreach (byte value in historical) if (input.ReadByte() != value) return false;
                }
            }
            catch (FileNotFoundException) { AtomicSaveFile.WriteNew(archive, s => s.Write(historical, 0, historical.Length)); }
            var clean = State.Clear(destination, newCut, newClosed);
            if (damaged) return PublishRepair(clean, primaryExists);
            Persist(old, clean); return true;
        });

        static void Write(Stream stream, State state)
        {
            using (var w = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                w.Write(Magic); w.Write((byte)2); w.Write((byte)state.Phase);
                W.WriteKey(w, state.Pending ? state.K : new W.Key(state.Stream, 0, Guid.Empty));
                w.Write(state.Cut); w.Write(state.Closed); w.Write(state.ArchiveCut); w.Write(state.Kind);
                W.WriteBytes(w, state.Command); W.WriteBytes(w, state.Terms);
            }
        }
        static State Read(Stream stream)
        {
            if (stream.Length > MaxFile) throw new InvalidDataException("Atomic journal too large.");
            using (var r = new BinaryReader(stream, Encoding.UTF8, true))
            {
                if (r.ReadUInt32() != Magic || r.ReadByte() != 2) throw new InvalidDataException("Unknown atomic journal version.");
                var phase = (Stage)r.ReadByte(); var k = W.ReadKey(r);
                var state = new State { Stream = k.Stream, K = k, Phase = phase, Cut = r.ReadUInt64(), Closed = r.ReadUInt64(),
                    ArchiveCut = r.ReadUInt64(), Kind = r.ReadUInt16(), Command = W.ReadBytes(r, W.MaxRequest), Terms = W.ReadBytes(r, W.MaxTerms) };
                if (stream.Position != stream.Length || !state.Valid() ||
                    (!state.Pending && (k.Id != Guid.Empty || k.Sequence != 0))) throw new InvalidDataException("Invalid atomic journal.");
                return state;
            }
        }
    }
}
