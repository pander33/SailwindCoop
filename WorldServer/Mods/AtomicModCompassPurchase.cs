using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ModStateStore
    {
        // Closed A11 single-site effect. The opt-in Status bridge below does not
        // register a route, advertise a feature or select a production reducer.
        // Changes a real native wallet, shore item and shelf stock and one
        // existing mod-owned counter in the SAME AtomicIntent Applied frame.
        internal sealed class AtomicModCompassPurchase : IAtomicBoundRequestDomain
        {
            internal const ushort Domain = 4;
            internal const string Owner = "examples.sailwind.servercompanion";
            internal const ushort Schema = 1, Counter = 23, Site = 355;
            internal const int Prefab = 80;
            private const string GameBuild = "1.0.5";
            private static readonly uint Mod = ModIdHasher.ComputeModId(Owner);
            private static readonly byte[] Identity = CommandIdentity();
            private static readonly byte[] NativeRequest = AtomicCompassShelf104.Request(Site);
            private readonly ModStateStore store;
            public ushort Kind => Domain;

            internal AtomicModCompassPurchase(ModStateStore store) { this.store = store ?? throw new ArgumentNullException(nameof(store)); }

            // The common host must provide its own exact same-turn proof from
            // ResolveScopedAtomicShelf. These values never come from the mod's
            // command. No callbacks run while committing or replaying effects.
            internal readonly struct ShelfWitness
            {
                internal readonly Guid Actor, Route;
                internal readonly ulong Cut;
                internal readonly NativeShelfOffer Offer;
                internal ShelfWitness(Guid actor, Guid route, ulong cut, NativeShelfOffer offer)
                { Actor = actor; Route = route; Cut = cut; Offer = offer; }
            }

            internal readonly struct Receipt
            {
                internal readonly NativeShelfCheckoutWire.Projection Native;
                internal readonly uint ModCount, ModRevision;
                internal Receipt(NativeShelfCheckoutWire.Projection native, uint count, uint revision)
                { Native = native; ModCount = count; ModRevision = revision; }
            }

            internal enum Action { Status, Prepare, Confirm, Cancel }

            private static byte[] CommandIdentity()
            {
                using var buffer = new MemoryStream(); using var writer = new BinaryWriter(buffer, Encoding.ASCII);
                writer.Write((byte)1); writer.Write(Owner); writer.Write(Schema); writer.Write(Counter); writer.Write(Site);
                return buffer.ToArray();
            }

            // Price is an echo of player intent, not the server's charge input.
            // Fixed schema permits just this product/quantity and no state key,
            // item placement, wallet, modifier, or authority supplied by a mod.
            internal static byte[] Request(int expectedDebit)
            {
                using var buffer = new MemoryStream(); using var writer = new BinaryWriter(buffer);
                writer.Write(Identity); writer.Write(expectedDebit); return buffer.ToArray();
            }

            private static bool TryRequest(byte[] request, out int debit)
            {
                debit = 0;
                if (request?.Length != Identity.Length + 4) return false;
                for (int i = 0; i != Identity.Length; ++i) if (request[i] != Identity[i]) return false;
                uint price = AtomicModCounterContract.ReadUInt(request, Identity.Length);
                if (price == 0 || price > int.MaxValue) return false;
                debit = (int)price; return true;
            }

            // Bounded versioned inner body reuses native terms / receipt bytes.
            private static byte[] Pack(byte[] native, uint count, uint revision)
            {
                using var buffer = new MemoryStream(); using var writer = new BinaryWriter(buffer);
                writer.Write((byte)1); AtomicIntentWire.WriteBytes(writer, native);
                writer.Write(count); writer.Write(revision); return buffer.ToArray();
            }

            private static bool TryUnpack(byte[] body, int nativeLimit, out byte[] native, out uint count, out uint revision)
            {
                native = null; count = revision = 0;
                if (body == null || body.Length < 12 || body.Length > nativeLimit + 11 || body[0] != 1) return false;
                int len = body[1] | body[2] << 8;
                if (len == 0 || body.Length != len + 11) return false;
                count = AtomicModCounterContract.ReadUInt(body, len + 3);
                revision = AtomicModCounterContract.ReadUInt(body, len + 7);
                if (revision == 0) return false;
                native = new byte[len]; Buffer.BlockCopy(body, 3, native, 0, len);
                return true;
            }

            internal static bool TryReceipt(byte[] body, out Receipt receipt)
            {
                receipt = default;
                if (!TryUnpack(body, 128, out var raw, out var count, out var rev) || count == 0 ||
                    !NativeShelfCheckoutWire.TryProjection(raw, out var native) || native.Site != Site ||
                    native.PrefabIndex != Prefab || native.ItemId == 0 || native.Currency != 0) return false;
                receipt = new Receipt(native, count, rev); return true;
            }

            private static AtomicIntentReply Refused() => new AtomicIntentReply { Status = AtomicIntentStatus.Refused };

            private static byte[] CopyCanonicalRequest(byte[] command, out int debit)
            {
                debit = 0;
                if (command?.Length != Identity.Length + 4) return null;
                var detached = AtomicIntentCodec.Copy(command);
                return TryRequest(detached, out debit) ? detached : null;
            }

            // Common bound coordinator lookup. Deliberately never use the legacy V2 receipt
            // cache, the live merchant, an action ticket or a second durable journal.
            private static AtomicIntentReply ReadBoundResult(WalTransactionService tx, Guid actor, AtomicIntentKey key,
                Guid route, long now, byte[] request, int debit, bool readOnlyStatus)
            {
                var seen = tx.AtomicIntents.GetBoundStatus(actor, key, route, now, Domain, request, readOnlyStatus);
                if (seen.Status == AtomicIntentStatus.Applied &&
                    (!TryReceipt(seen.Result, out var paid) || paid.Native.Debit != debit))
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Unavailable };
                return seen;
            }

            // Internal author recovery input, not a second file format. Restore only from the
            // full recorded handle. A Status frame's empty body never supplies this command.
            internal sealed class ReceiptLookupV1
            {
                internal readonly W.Key Key;
                internal readonly int Debit;
                private readonly byte[] command;
                private ReceiptLookupV1(W.Key key, byte[] command, int debit)
                { Key = key; this.command = command; Debit = debit; }

                internal static ReceiptLookupV1 Restore(ushort version, W.Key key, byte[] originalCommand)
                {
                    if (version != ReceiptReaderV1.Version || !key.Stream.Valid || key.Sequence == 0 || key.Id == Guid.Empty)
                        return null;
                    var immutable = CopyCanonicalRequest(originalCommand, out int debit);
                    return immutable == null ? null : new ReceiptLookupV1(key, immutable, debit);
                }

                internal byte[] CopyCommand() => AtomicIntentCodec.Copy(command);
            }

            // Optional host composition descriptor for V1 receipt recovery only. It is not
            // durable replay selection, a public capability, a native witness, or an authorization
            // to open/cancel/settle any operation. Normal replay still registers no A11 reducer.
            internal sealed class ReceiptReaderV1
            {
                internal const ushort Version = 1;
                private readonly AtomicModCompassPurchase selected;
                private readonly WalTransactionService writer;
                private readonly SessionRegistry sessions;
                private readonly WorldClientSession peer;
                private readonly Guid route, run;
                private readonly W.Scope scope;

                private ReceiptReaderV1(AtomicModCompassPurchase selected, WalTransactionService writer,
                    SessionRegistry sessions, WorldClientSession peer, Guid route, Guid run, W.Scope scope)
                {
                    this.selected = selected; this.writer = writer; this.sessions = sessions; this.peer = peer;
                    this.route = route; this.run = run; this.scope = scope;
                }

                internal static bool TryResolve(ModStateStore expectedStore, WalTransactionService writer,
                    SessionRegistry sessions, WorldClientSession peer, Guid receivedRoute, out ReceiptReaderV1 reader)
                {
                    reader = null;
                    if (expectedStore == null || writer == null || peer == null || receivedRoute == Guid.Empty) return false;
                    lock (writer.SyncRoot)
                    {
                        try
                        {
                            var current = writer.AtomicIntents?.ResolveRegisteredBoundDomain<AtomicModCompassPurchase>(
                                Domain, peer.PlayerId, receivedRoute);
                            if (current == null || !ReferenceEquals(current.store, expectedStore) ||
                                !current.TryReadReceiptScope(writer, sessions, peer, receivedRoute, out var scope, out var run)) return false;
                            reader = new ReceiptReaderV1(current, writer, sessions, peer, receivedRoute, run, scope);
                            return true;
                        }
                        catch (Exception e) when (ReceiptReadUnavailable(e)) { return false; }
                    }
                }

                // Both the exact reader and the recorded command are local to the already
                // vetted request. The original captured route and scope can never be refreshed
                // by the descriptor; a new authenticated receive requires a new one.
                internal bool TryReadStatus(W.Frame status, ReceiptLookupV1 original, long now, out W.Frame reply)
                {
                    reply = null;
                    if (status?.Type != W.Tag.Status || status.Run != run || original == null ||
                        !status.K.Equals(original.Key) || !scope.SameActorWorld(status.K.Stream)) return false;
                    lock (writer.SyncRoot)
                    {
                        try
                        {
                            if (!IsCurrent()) return false;
                            // Preserve the requested lineage for a zero-cut WrongLineage response;
                            // a recovered receipt must not be relabelled onto current history.
                            var key = new AtomicIntentKey(scope.World, scope.Epoch, status.K.Stream.Lineage,
                                scope.Actor, status.K.Sequence, status.K.Id);
                            var result = ReadBoundResult(writer, scope.Actor, key, route, now, original.CopyCommand(),
                                original.Debit, readOnlyStatus: true);
                            return IsCurrent() && AtomicIntentWireAdapter.TryMap(run, route, peer.CurrentAtomicIntentRoute(),
                                scope, status, result, out reply);
                        }
                        catch (Exception e) when (ReceiptReadUnavailable(e))
                        {
                            reply = null;
                            return false;
                        }
                    }
                }

                private bool IsCurrent() =>
                    selected.TryReadReceiptScope(writer, sessions, peer, route, out var seen, out var currentRun) &&
                    seen.Equals(scope) && currentRun == run &&
                    ReferenceEquals(selected, writer.AtomicIntents.ResolveRegisteredBoundDomain<AtomicModCompassPurchase>(
                        Domain, scope.Actor, route));
            }

            private static bool ReceiptReadUnavailable(Exception e) =>
                e is IOException || e is InvalidDataException || e is InvalidOperationException;

            // Both reader creation and use run on the serialized host event loop under
            // the existing transaction lock. The coordinator still authenticates its own
            // actor/profile binding before returning a committed row.
            private bool TryReadReceiptScope(WalTransactionService tx, SessionRegistry sessions, WorldClientSession peer,
                Guid receivedRoute, out W.Scope scope, out Guid run)
            {
                scope = default;
                run = Guid.Empty;
                if (!store.TryGetAtomicModRoute(tx, this, sessions, peer, Mod, Owner, Schema, out var route) ||
                    route != receivedRoute) return false;

                var db = tx.Database;
                const DurableWorldFeatures required = DurableWorldFeatures.ScopedAuthorityV1 | DurableWorldFeatures.AtomicIntentV1;
                if (!ReferenceEquals(db, store._db) || !db.IsDurableCommandWorld ||
                    (db.RequiredDurableFeatures & required) != required || !Guid.TryParse(db.WorldId, out var world)) return false;

                scope = new W.Scope(world, db.WorldEpoch, AtomicIntentWal.ReadLineage(db), peer.PlayerId);
                run = peer.ScopedJoin.Run;
                return scope.Valid && run != Guid.Empty;
            }

            internal AtomicIntentReply Handle(WalTransactionService tx, SessionRegistry sessions, WorldClientSession peer,
                AtomicIntentKey key, byte[] command, Action action, long now, long utc, AtomicInstalledCatalogV1 installed = null,
                ShelfWitness witness = default, Guid ticket = default, byte[] echoedTerms = null)
            {
                if (tx == null || action < Action.Status || action > Action.Cancel) return Refused();
                byte[] request = CopyCanonicalRequest(command, out int debit);
                if (request == null) return Refused();
                // Opening/settling a new offer must share its host observation's
                // writer turn. Status and exact terminal replay need no live merchant.
                bool observingUnderWriter = System.Threading.Monitor.IsEntered(tx.SyncRoot);
                lock (tx.SyncRoot)
                {
                    if (!store.TryGetAtomicModRoute(tx, this, sessions, peer, Mod, Owner, Schema, out var route)) return Refused();
                    Guid actor = peer.PlayerId;
                    var writer = tx.AtomicIntents;
                    var seen = ReadBoundResult(tx, actor, key, route, now, request, debit, readOnlyStatus: action == Action.Status);
                    if (action == Action.Status || seen.Status != AtomicIntentStatus.Pending && seen.Status != AtomicIntentStatus.PendingNoLiveTicket &&
                        seen.Status != AtomicIntentStatus.NotOpenAtCut) return seen;
                    if (action == Action.Cancel)
                        return seen.Status == AtomicIntentStatus.NotOpenAtCut ? seen : writer.CancelOrGetResult(actor, key, route, utc);

                    if (action == Action.Prepare && seen.Status != AtomicIntentStatus.NotOpenAtCut)
                        return writer.Prepare(actor, key, route, now, utc, NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L,
                            Domain, request, seen.Cut, null);
                    if (action == Action.Confirm && seen.Status != AtomicIntentStatus.Pending) return seen;
                    if (!observingUnderWriter) return Refused();

                    bool authorized = writer.HasCapacityForIntentAndEffects(key, NewEffectSidecars(tx.Database)) &&
                        witness.Actor == actor && witness.Route == route && witness.Cut == seen.Cut &&
                        witness.Offer?.Site == Site && witness.Offer.Prefab == Prefab && witness.Offer.Currency == 0 &&
                        witness.Offer.Debit == debit && installed?.Manifest.GameBuild == GameBuild && ReferenceEquals(store._economy?.WalTx, tx);
                    uint highWater = 0;
                    byte[] terms = authorized ? Quote(key, installed, witness.Offer, utc, out highWater) : null;
                    if (action == Action.Prepare)
                        return terms == null ? Refused() : writer.Prepare(actor, key, route, now, utc,
                            NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L, Domain, request, seen.Cut, terms);

                    AtomicCommitPlan plan = null;
                    if (terms != null && AtomicIntentCodec.Same(terms, seen.Terms) &&
                        AtomicIntentCodec.Same(seen.Terms, echoedTerms))
                    {
                        ReadTerms(seen.Terms, debit, out var native, out uint before, out _);
                        var nativePlan = store._economy.PlanAtomicCompassShelf(key, NativeRequest, native, installed, witness.Offer, utc);
                        if (nativePlan != null)
                            plan = new AtomicCommitPlan(nativePlan.Facts, Pack(nativePlan.Result, checked(before + 1), checked(highWater + 1)));
                    }
                    return writer.Confirm(actor, key, route, ticket, echoedTerms, now, utc, seen.Cut, plan);
                }
            }

            private static int NewEffectSidecars(WorldDatabase db) =>
                NativeShelfCheckoutWal.NewStockSidecars(db, Site) + (db.Sidecars.ContainsKey(SidecarKey) ? 0 : 1);

            private byte[] Quote(AtomicIntentKey key, AtomicInstalledCatalogV1 installed, NativeShelfOffer current, long utc, out uint highWater)
            {
                if (!store.TryReadModCounter(Mod, Schema, key.Actor, Counter, out uint before, out uint revision, out highWater) ||
                    before == uint.MaxValue || highWater == uint.MaxValue) return null;
                var native = store._economy.QuoteAtomicCompassShelf(key, Site, installed, current, utc);
                return native == null ? null : Pack(native, before, revision);
            }

            private static void ReadTerms(byte[] terms, int debit, out byte[] native, out uint count, out uint rev)
            {
                if (!TryUnpack(terms, 512, out native, out count, out rev) || count == uint.MaxValue) throw AtomicIntentCodec.Bad();
                var shelf = AtomicCompassShelf104.Terms.Read(native).Offer;
                if (shelf.Site != Site || shelf.Prefab != Prefab || shelf.Currency != 0 || shelf.Debit != debit)
                    throw AtomicIntentCodec.Bad();
            }

            // The compiled-only author presenter uses the same bounded decoder
            // as the reducer, without gaining access to a writer or a shelf witness.
            internal static bool MatchesQuotedTerms(byte[] terms, int expectedDebit)
            {
                if (expectedDebit <= 0) return false;
                try { ReadTerms(terms, expectedDebit, out _, out _, out _); return true; }
                catch (InvalidDataException) { return false; }
            }

            public void ValidateRequest(byte[] request) { if (!TryRequest(request, out _)) throw AtomicIntentCodec.Bad(); }

            public void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms)
            {
                if (!key.Valid || !TryRequest(request, out var debit)) throw AtomicIntentCodec.Bad();
                ReadTerms(terms, debit, out _, out _, out _);
            }

            private NativeShelfCheckoutWal.Facts Stage(WorldDatabase db, AtomicIntentKey key, ulong op, long utc,
                byte[] request, byte[] terms, byte[] facts, byte[] result, out int[] wallet, out PreparedOp mod)
            {
                if (!ReferenceEquals(db, store._db) || !CheckpointWriter.HasSidecarRoom(db, NewEffectSidecars(db)) ||
                    !TryRequest(request, out var debit) || !TryReceipt(result, out var after) ||
                    after.Native.Debit != debit) throw AtomicIntentCodec.Bad();
                ReadTerms(terms, debit, out var nativeTerms, out var before, out var beforeRev);
                if (after.ModCount != before + 1) throw AtomicIntentCodec.Bad();
                // Both after-images validate against the exact preceding cut before either is applied.
                var shelf = AtomicCompassShelfReducer.ValidateEffect(db, key, op, utc, NativeRequest, nativeTerms,
                    facts, NativeShelfCheckoutWire.EncodeProjection(after.Native), out wallet);
                mod = store.StageExistingModCounter(Mod, Schema, key.Actor, Counter, before, beforeRev, after.ModCount, after.ModRevision);
                return shelf;
            }

            public void Validate(WorldDatabase db, AtomicIntentKey key, ulong op, long utc,
                byte[] request, byte[] terms, byte[] facts, byte[] result) =>
                Stage(db, key, op, utc, request, terms, facts, result, out _, out _);

            public void Apply(WorldDatabase db, AtomicIntentKey key, ulong op, long utc,
                byte[] request, byte[] terms, byte[] facts, byte[] result)
            {
                var shelf = Stage(db, key, op, utc, request, terms, facts, result, out var wallet, out var mod);
                bool materializeModSidecar = !db.Sidecars.ContainsKey(SidecarKey);
                byte[] stock = shelf.EncodeStock();
                // This executes under the same WAL writer lock, never as a public
                // mod callback or post-commit grant. A failed apply fences that
                // writer until replay; the receipt exists only with both effects.
                NativeShelfCheckoutWal.Apply(db, shelf, wallet, stock);
                store.ApplyExactRevisionLocked(mod.Key, mod.SchemaVersion, mod.Visibility, mod.WritePolicy, mod.Persistent,
                    mod.Delete, true, mod.Value, utc, mod.NewRevision);
                // Consume the reserved SMA1 slot on first use; a competing writer
                // cannot occupy it before the next checkpoint. Subsequent saves
                // still serialize the current store through the ordinary path.
                if (materializeModSidecar) store.SaveToSidecar(db);
            }
        }
    }
}
