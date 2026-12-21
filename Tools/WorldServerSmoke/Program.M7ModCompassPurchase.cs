using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;
using Client = SailwindCoop.Runtime.AtomicCheckoutClient;
using J = SailwindCoop.Sync.AtomicOperationPendingJournal;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    static void RunM7ModCompassPurchase(string root)
    {
        Test("M7 A11: one real wallet debit, one native item and one mod revision across duplicate Confirm and both restarts",
            () => M7CompassLostReply(root));
        Test("M7 A11: insufficient funds or wrong witness refuses before write, concurrent mod-state drift cancels the whole purchase",
            () => M7CompassNoPartialEffect(root));
        Test("M7 A11: exact checkpoint capacity, atomic first allocation, denial on drift and pinned flush/reopen", () => M7CompassCapacity(root));
        Test("M7 A11: derived mushroom, cargo-calendar and EO checkpoint rows are reserved", () => M7CompassDerivedCapacity(root));
        Test("M7 A11: an already-written legacy tail replays beyond the newer allocation cap and can close its open row", () => M7CompassLegacyTail(root));
        Test("M7 A11: malformed composite receipt fails before WAL or either after-image", () => M7CompassFailedPreflight(root));
    }

    sealed class M7CompassFixture : IDisposable
    {
        internal readonly WorldDatabase Db;
        internal readonly ReceiptCache Cache = new ReceiptCache();
        internal readonly WalJournal Log;
        internal readonly EconomyEngine Economy;
        internal readonly ModStateStore State;
        internal readonly Ex Purchase;
        internal readonly WalTransactionService Tx;
        internal readonly SessionRegistry Sessions = new SessionRegistry(new NullTransport());
        internal readonly WorldClientSession Player, Other;
        internal readonly AtomicInstalledCatalogV1 Catalog;
        internal readonly uint Mod = ModIdHasher.ComputeModId(Ex.Owner);
        internal const int Price = 26;
        internal const long At = 6500;

        internal M7CompassFixture(string path, WorldDatabase db, Guid buyer, Guid other)
        {
            Db = db;
            Log = new WalJournal(path);
            Log.OpenAndScan(Db.LastOperationId, out var frames);
            Log.BindDurableCommandGate(() => true, () => Db.RequiredDurableFeatures);
            Economy = new EconomyEngine(Db, Log, Cache);
            State = new ModStateStore(Db, Economy, Log, Cache);
            Purchase = new Ex(State);
            Tx = WalTransactionService.CreateReplayRouter(Db, Log, Cache, Economy, State, false, Purchase);
            Tx.ReplayAll(frames);
            Player = Admit(buyer, 1, 2);
            Other = Admit(other, 2, 3);

            var reg = CatalogRegistry();
            var selected = AtomicCatalogCheckpoint.VerifyPacks(path, Db);
            Catalog = selected == null ? AtomicInstalledCatalogV1.Bind(reg, 1, reg.Freeze().Pin) :
                AtomicInstalledCatalogV1.Bind(reg, selected.SelectedRevision,
                    selected.References.Single(row => row.Revision == selected.SelectedRevision).Pin);
        }

        private static AtomicCatalogRegistryV1 CatalogRegistry()
        {
            var reg = new AtomicCatalogRegistryV1("1.0.5", 1, new AtomicProviderDependency("vanilla", 1));
            AtomicCompassShelf104.RegisterVerified(reg, "1.0.5", NativeCompassShelfBindings104.ContractPin);
            return reg;
        }

        internal static string StageFixtureCatalog(string path, WorldDatabase db)
        {
            // Caller owns this private fixture's stopped-world lock.
            var manifest = CatalogRegistry().Freeze();
            AtomicCatalogPackStore.Stage(path, manifest);
            db.Sidecars.Add(AtomicCatalogCheckpoint.SidecarKey, AtomicCatalogCheckpoint.Encode(manifest.Revision,
                new AtomicCatalogCheckpoint.PackRef(manifest.Revision, manifest.Pin)));
            return manifest.Pin;
        }

        private WorldClientSession Admit(Guid actor, uint session, uint net)
        {
            var peer = new WorldClientSession { PlayerId = actor, NetId = net, SessionId = session, SubscriptionId = 1,
                Stage = PeerJoinStage.Playing, ScopedGrantSent = true,
                ModApis = new[] { new ModRegistrationRecord { ModGuid = Ex.Owner, ModId = Mod, SchemaVersion = Ex.Schema } },
                EffectiveModApis = new[] { new NegotiatedModApiEntry { ModId = Mod, SchemaVersion = Ex.Schema, NegotiatedFlags = 1 } },
                ScopedJoin = new ScopedJoinKey(Guid.NewGuid(), session, 1, Db.WorldEpoch, 0, Db.LastOperationId, Db.DomainRevision) };
            peer.Routing.BubbleId = 1; peer.Routing.BubbleEpoch = 1;
            Sessions.ById.Add(session, peer); Sessions.ByNetId.Add(net, peer); Sessions.OnlineByPlayerId.Add(actor, session);
            Assert(Tx.AtomicIntents.BindAuthenticatedRoute(actor, peer.IssueAtomicIntentRoute()), "test admission at common actor registry");
            return peer;
        }

        internal W.Scope Scope => new W.Scope(Guid.Parse(Db.WorldId), Db.WorldEpoch, AtomicIntentWal.ReadLineage(Db), Player.PlayerId);
        internal AtomicIntentKey From(W.Key key) => new AtomicIntentKey(key.Stream.World, key.Stream.Epoch,
            key.Stream.Lineage, key.Stream.Actor, key.Sequence, key.Id);
        internal W.Frame Project(W.Frame ask, AtomicIntentReply result)
        {
            Guid route = Player.CurrentAtomicIntentRoute();
            Assert(AtomicIntentWireAdapter.TryMap(Player.ScopedJoin.Run, route, route, Scope, ask, result, out var raw) &&
                W.TryDecode(W.Encode(raw), false, out _), "private W frame of the exact authorized receipt");
            return raw;
        }
        internal Client OpenLocalJournal(string directory, Func<Func<int, bool>, bool> slotLease = null)
        {
            Guid route = Player.CurrentAtomicIntentRoute(); var scope = Scope; Guid run = Player.ScopedJoin.Run;
            var client = new Client(new J(directory, 0, scope, slotLease ?? (f => f(0))), scope, run,
                () => Player.CurrentAtomicIntentRoute() == route, monotonicMilliseconds: () => 100);
            var ask = client.GetHead();
            var head = Tx.AtomicIntents.GetHead(Player.PlayerId, From(ask.K), route);
            Assert(client.Observe(Project(ask, head)) == Client.Notice.HeadReady &&
                client.ScopeResynced(scope, run, Db.LastOperationId) != Client.Notice.Ignored, "existing verified checkout and slot journal");
            return client;
        }

        internal AtomicIntentKey Key(ulong seq = 1) => new AtomicIntentKey(Guid.Parse(Db.WorldId), Db.WorldEpoch,
            AtomicIntentWal.ReadLineage(Db), Player.PlayerId, seq, Guid.NewGuid());

        // Rehearse the host's immutable audited merchant offer without launching
        // a transport. Position/access live acceptance remains a separate gate.
        internal NativeShelfOffer NativeOffer()
        {
            Assert(NativeCompassShelfBindings104.TryGet(Ex.Site, out var row) &&
                VanillaShelfSites.TryGet(Ex.Site, out _, out _), "verified Neverdin shelf");
            VanillaShelfSites.TryGet(Ex.Site, out _, out var pos);
            var offer = row.Resolve(pos, Db.Players[Player.PlayerId].Reputation[row.Currency], (float)Db.CurrencyRates.Rates[row.Currency]);
            Assert(offer.Debit == Price && offer.Prefab == Ex.Prefab && offer.Currency == 0 && offer.DayOnly, "audited installed item and vanilla price inputs");
            return offer;
        }
        internal AtomicIntentReply Call(AtomicIntentKey key, Ex.Action action, int price = Price,
            AtomicIntentReply quote = null, WorldClientSession peer = null, Guid? witnessRoute = null, long utc = At)
        {
            peer ??= Player;
            // Host must acquire offer, route and cut together. Test uses that same seam.
            lock (Tx.SyncRoot)
            {
                bool economic = action == Ex.Action.Prepare || action == Ex.Action.Confirm;
                var witness = economic ? new Ex.ShelfWitness(peer.PlayerId, witnessRoute ?? peer.CurrentAtomicIntentRoute(),
                    Db.LastOperationId, NativeOffer()) : default;
                return Purchase.Handle(Tx, Sessions, peer, key, Ex.Request(price), action, 100, utc,
                    economic ? Catalog : null, witness, quote?.Ticket ?? Guid.Empty, quote?.Terms);
            }
        }

        internal uint SetCounter(uint count, ushort key = Ex.Counter)
        {
            var value = new[] { unchecked((byte)count), unchecked((byte)(count >> 8)),
                unchecked((byte)(count >> 16)), unchecked((byte)(count >> 24)) };
            Assert(State.TrySubmitServerTransaction(Mod, new[] { new ServerStateWriteOp
            {
                Scope = ModStateScope.Player, EntityGuid = Player.PlayerId, KeyId = key, Value = value,
                Visibility = ModVisibility.OwnerOnly, WritePolicy = ModWritePolicy.ServerPluginOnly, Persistent = true,
            } }, out uint[] revisions, out _), "persist a private counter through the existing mod CAS/WAL service");
            return revisions[0];
        }

        internal uint Counter(out uint revision)
        {
            Assert(State.TryGetPlayer(Player.PlayerId, Mod, Ex.Counter, out var value, out revision), "read the actual owner's mod state");
            return AtomicModCounterContract.ReadUInt(value, 0);
        }

        internal void Checkpoint(CheckpointWriter cp)
        {
            var copy = Db.CloneSnapshot();
            State.SaveToSidecar(copy);
            cp.WriteAdminBaseline(copy, Cache.Snapshot());
        }

        public void Dispose() => Log.Dispose();
    }

    static WorldDatabase M7CompassWorld(int balance, out Guid buyer, out Guid other, DurableWorldFeatures features = DurableWorldFeatures.None)
    {
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(features == DurableWorldFeatures.None ? IntentFixture.Features : features);
        buyer = Guid.NewGuid(); other = Guid.NewGuid();
        db.GetOrCreatePlayer(buyer, "QA buyer", "").Currencies[0] = balance;
        db.GetOrCreatePlayer(other, "QA other", "").Currencies[0] = 100;
        db.CurrencyRates.Rates[0] = .22; // recorded 1.0.5 rate used by the upstream T5 smoke
        return db;
    }

    static void M7CompassLostReply(string root)
    {
        string path = NewIntentPath(root), local = Path.Combine(path, "private-client-slot");
        var db = M7CompassWorld(100, out var buyer, out var other, CatalogClosureFeatures);
        using var cp = new CheckpointWriter(path);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures); cp.EnsureTemplate();
        string pin = M7CompassFixture.StageFixtureCatalog(path, db);
        AtomicIntentKey k; ulong operation; byte[] receipt; uint purchasedItem, modRevision;
        using (var s = new M7CompassFixture(path, db, buyer, other))
        {
            // Genesis predates both the state key's seed WAL and the first materialized SMA1 sidecar.
            cp.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            s.SetCounter(7);
            var client = s.OpenLocalJournal(local);
            var prepare = client.Prepare(Ex.Domain, Ex.Request(M7CompassFixture.Price));
            Assert(prepare != null, "journal before canonical Prepare");
            k = s.From(prepare.K);
            var q = s.Call(k, Ex.Action.Prepare);
            Assert(q.Status == AtomicIntentStatus.Quoted &&
                s.Call(k, Ex.Action.Prepare, price: M7CompassFixture.Price + 1).Status == AtomicIntentStatus.Conflict,
                "same K cannot quote different parameters");
            var noOfferRead = s.Call(k, Ex.Action.Status);
            Assert(noOfferRead.Status == AtomicIntentStatus.Pending && noOfferRead.Ticket == Guid.Empty && db.Items.Count == 0,
                "read-only status does not issue a ticket or effect");
            var typedQuote = s.Project(prepare, q);
            Assert(client.Observe(typedQuote) == Client.Notice.Quoted, "the fixture shows the exact composite quote");
            var confirm = client.ConfirmExplicit(typedQuote.K, typedQuote.CopyBody());
            Assert(confirm != null && confirm.Handle == q.Ticket && confirm.BodyEquals(q.Terms) &&
                client.TryReadCurrentJournal(out var persisted) && persisted.Phase == J.Stage.ConfirmRecorded,
                "the exact confirmed purchase remains in the real client slot after lost reply");
            ulong cut = db.LastOperationId;
            var a = Task.Run(() => s.Call(k, Ex.Action.Confirm, quote: q));
            var b = Task.Run(() => s.Call(k, Ex.Action.Confirm, quote: q));
            Task.WaitAll(a, b);
            var paid = a.Result; // discard both responses for purposes of recovery
            Assert(paid.Status == AtomicIntentStatus.Applied && b.Result.Status == AtomicIntentStatus.Applied &&
                paid.OperationId == cut + 1 && paid.OperationId == b.Result.OperationId && paid.Result.SequenceEqual(b.Result.Result),
                "two confirmations yield the same one committed WAL operation");
            Assert(Ex.TryReceipt(paid.Result, out var r), "composite receipt");
            operation = paid.OperationId; receipt = paid.Result; purchasedItem = r.Native.ItemId; modRevision = r.ModRevision;
            AssertM7CompassPaid(s, k, operation, purchasedItem, modRevision, receipt, readStatus: false);
            var wrongWorld = new AtomicIntentKey(Guid.NewGuid(), k.WorldEpoch, k.Lineage, k.Actor, k.Sequence, k.IntentId);
            Assert(s.Call(k, Ex.Action.Status, peer: s.Other).Status == AtomicIntentStatus.Refused &&
                s.Call(wrongWorld, Ex.Action.Status).Status == AtomicIntentStatus.WrongLineage &&
                s.Call(k, Ex.Action.Confirm, price: M7CompassFixture.Price + 1, quote: q).Status == AtomicIntentStatus.Conflict,
                "private receipt not replayed for another actor, world or changed price");
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var genesis, out _, out _) &&
            genesis.LastOperationId == 0 && genesis.Items.Count == 0 && genesis.Players[buyer].Currencies[0] == 100 &&
            !genesis.Sidecars.ContainsKey(ModStateStore.SidecarKey),
            "first recovery comes from WAL before the real effect and before the first SMA1 materialization");
        using (var recovered = new M7CompassFixture(path, genesis, buyer, other))
        {
            AssertM7CompassPaid(recovered, k, operation, purchasedItem, modRevision, receipt, readStatus: true);
            Assert(recovered.Db.Sidecars.ContainsKey(ModStateStore.SidecarKey), "WAL replay materializes the reserved mod slot exactly once");
            var rejoin = recovered.OpenLocalJournal(local);
            var prior = new W.Key(recovered.Scope, k.Sequence, k.IntentId);
            Assert(rejoin.Prepare(Ex.Domain, Ex.Request(M7CompassFixture.Price)) == null &&
                rejoin.TryReadCurrentJournal(out var unresolved) && unresolved.K.Equals(prior) && unresolved.Phase == J.Stage.ConfirmRecorded,
                "reconnect does not turn unresolved exact consent into a new purchase");
            var status = rejoin.StatusExact(prior, Ex.Domain, Ex.Request(M7CompassFixture.Price));
            Assert(status?.Type == W.Tag.Status, "read-only recovery of the original key");
            var typedReceipt = RequireM7CompassStatus(recovered, status, Ex.Request(M7CompassFixture.Price));
            Assert(typedReceipt.Operation == operation && typedReceipt.BodyEquals(receipt) &&
                rejoin.Observe(typedReceipt) == Client.Notice.Applied && rejoin.TryReadCurrentJournal(out var resolved) && !resolved.Pending,
                "the one authoritative receipt resolves only the matching saved client intent");
            recovered.Checkpoint(cp);
            Assert(recovered.SetCounter(99, key: Ex.Counter + 1) > modRevision && recovered.Log.LastOperationId == operation + 1,
                "append unrelated mod WAL after checkpoint: don't mistake current high-water for original version");
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var checkpoint, out _, out _) &&
            checkpoint.LastOperationId == operation && checkpoint.Items.ContainsKey(purchasedItem),
            "second recovery starts from checkpoint including the one purchase");
        bool disabled = false;
        try
        {
            // No standard router may silently read a world that requires this private reducer.
            WalTransactionService.CreateStandardReplayRouter(checkpoint.CloneSnapshot(), null, new ReceiptCache(), null, null, readOnlyMode: true);
        }
        catch (InvalidDataException) { disabled = true; }
        Assert(disabled, "normal replay registry never activates or skips the private A11 domain");
        using var later = new M7CompassFixture(path, checkpoint, buyer, other);
        Assert(later.Db.LastOperationId == operation + 1 && later.Catalog.Manifest.Pin == pin,
            "new checkpoint plus uncovered WAL replayed under the same retained catalog pin");
        AssertM7CompassPaid(later, k, operation, purchasedItem, modRevision, receipt, readStatus: true);
        var historical = new W.Frame(W.Tag.Status, later.Player.ScopedJoin.Run,
            new W.Key(later.Scope, k.Sequence, k.IntentId));
        var exact = RequireM7CompassStatus(later, historical, Ex.Request(M7CompassFixture.Price));
        Assert(exact.Type == W.Tag.Applied && exact.Operation == operation && exact.BodyEquals(receipt) && exact.Cut == operation + 1,
            "selected route recovers the original result, not a new order, after checkpoint plus unrelated WAL");
        Assert(later.Call(k, Ex.Action.Status, price: M7CompassFixture.Price + 1).Status == AtomicIntentStatus.Conflict,
            "closed request binding survived checkpoint and late WAL");
    }

    static void AssertM7CompassPaid(M7CompassFixture s, AtomicIntentKey key, ulong operation, uint itemId,
        uint modRevision, byte[] result, bool readStatus)
    {
        ulong cut = s.Db.LastOperationId;
        Assert(Ex.TryReceipt(result, out var r) && r.Native.ItemId == itemId && r.Native.Balance == 100 - M7CompassFixture.Price &&
            r.ModCount == 8 && r.ModRevision == modRevision, "actual wallet balance and version appear in the proof");
        var offer = s.NativeOffer(); var stock = NativeShelfCheckoutWal.ReadStock(s.Db, Ex.Site);
        Assert(s.Db.Items.Count == 1 && s.Db.Items.TryGetValue(itemId, out var item) &&
            item.ItemId == itemId && item.PrefabIndex == Ex.Prefab && item.IsSold && item.Placement == ItemPlacementKind.WorldShore &&
            item.OwnerPlayerId == s.Player.PlayerId && item.OwnerCrewId == Guid.Empty && s.Db.NextItemId == itemId + 1 &&
            item.LocalPos.Equals(offer.Anchor) && item.LocalRot.Equals(offer.Rotation) &&
            s.Db.Players[s.Player.PlayerId].Currencies[0] == 100 - M7CompassFixture.Price &&
            s.Db.Players[s.Other.PlayerId].Currencies[0] == 100 && s.Counter(out uint observedRev) == 8 && observedRev == modRevision &&
            stock.Revision == 1 && stock.ReadyUtcMs == r.Native.RestockUnixMs &&
            !s.Cache.Snapshot().Any(x => x.ClientRequestGuid == key.IntentId),
            "real wallet, native identity and owner-only mod state commit once, not via a receipt cache");
        if (!readStatus) return;
        var seen = s.Call(key, Ex.Action.Status);
        Assert(seen.Status == AtomicIntentStatus.Applied && seen.OperationId == operation &&
            seen.Result.SequenceEqual(result) && s.Db.LastOperationId == cut && s.Log.LastOperationId == cut,
            "status after lost reply is exact immutable evidence, never a new purchase");
    }

    static void M7CompassNoPartialEffect(string root)
    {
        var db = M7CompassWorld(5, out var buyer, out var other);
        using (var poor = new M7CompassFixture(NewIntentPath(root), db, buyer, other))
        {
            uint rev = poor.SetCounter(7); ulong cut = db.LastOperationId;
            Assert(poor.Call(poor.Key(), Ex.Action.Prepare).Status == AtomicIntentStatus.Refused && db.LastOperationId == cut &&
                db.Items.Count == 0 && db.Players[buyer].Currencies[0] == 5 && poor.Counter(out uint after) == 7 && after == rev,
                "insufficient native wallet refuses the operation before any write");
        }

        db = M7CompassWorld(100, out buyer, out other);
        using var s = new M7CompassFixture(NewIntentPath(root), db, buyer, other);
        var key = s.Key(); s.SetCounter(7); ulong beforeOpen = db.LastOperationId;
        var oldWitness = new Ex.ShelfWitness(buyer, s.Player.CurrentAtomicIntentRoute(), beforeOpen, s.NativeOffer());
        Assert(s.Purchase.Handle(s.Tx, s.Sessions, s.Player, key, Ex.Request(M7CompassFixture.Price), Ex.Action.Prepare,
            100, M7CompassFixture.At, s.Catalog, oldWitness).Status == AtomicIntentStatus.Refused &&
            db.LastOperationId == beforeOpen, "offer outside its host writer turn cannot open the purchase");
        Assert(s.Call(key, Ex.Action.Prepare, witnessRoute: Guid.NewGuid()).Status == AtomicIntentStatus.Refused &&
            db.LastOperationId == beforeOpen, "stale offer route is not checkout authority");
        var quote = s.Call(key, Ex.Action.Prepare);
        Assert(quote.Status == AtomicIntentStatus.Quoted, "native terms and current mod revision are pinned");
        // Even a same-value write changes the CAS revision, not just the value.
        uint driftRev = s.SetCounter(7);
        var failed = s.Call(key, Ex.Action.Confirm, quote: quote);
        Assert(failed.Status == AtomicIntentStatus.NoEffect && failed.Reason == AtomicNoEffect.Requote &&
            s.Call(key, Ex.Action.Status).Status == AtomicIntentStatus.NoEffect && db.Items.Count == 0 &&
            NativeShelfCheckoutWal.ReadStock(db, Ex.Site).Revision == 0 && db.Players[buyer].Currencies[0] == 100 &&
            s.Counter(out uint observed) == 7 && observed == driftRev, "CAS drift cannot buy or roll back the newer mod row");
    }

    static void M7CompassCapacity(string root)
    {
        int limit = CheckpointWriter.MaxSidecarEntries;
        static void Fill(WorldDatabase db, int free)
        {
            db.PersistSpawnSidecar(); db.PersistHousesSidecar();
            for (int i = db.Sidecars.Count; i < CheckpointWriter.MaxSidecarEntries - free; ++i)
                db.Sidecars.Add("a11-capacity-test-" + i, Array.Empty<byte>());
        }

        // All three keys are absent. First verify clean rejection when only two
        // fit, including no intent Open and no silent counter creation.
        var db = M7CompassWorld(100, out var buyer, out var other);
        using (var noRoom = new M7CompassFixture(NewIntentPath(root), db, buyer, other))
        {
            Assert(noRoom.Call(noRoom.Key(), Ex.Action.Prepare).Status == AtomicIntentStatus.Refused && db.LastOperationId == 0,
                "no purchase initializes an unregistered private counter");
            uint revision = noRoom.SetCounter(7); Fill(db, 2);
            ulong cut = db.LastOperationId;
            Assert(noRoom.Call(noRoom.Key(), Ex.Action.Prepare).Status == AtomicIntentStatus.Refused &&
                db.LastOperationId == cut && db.Items.Count == 0 && db.Players[buyer].Currencies[0] == 100 &&
                !db.Sidecars.ContainsKey(ModStateStore.SidecarKey) && StockRevision(db) == 0 &&
                noRoom.Counter(out uint after) == 7 && after == revision, "too little room fails before durable Open or any effect");
        }

        db = M7CompassWorld(100, out buyer, out other);
        using (var drift = new M7CompassFixture(NewIntentPath(root), db, buyer, other))
        {
            uint revision = drift.SetCounter(7); Fill(db, 3);
            var k = drift.Key(); var quote = drift.Call(k, Ex.Action.Prepare);
            Assert(quote.Status == AtomicIntentStatus.Quoted && db.Sidecars.Count == limit - 2, "first Open allocates only its actor row");
            db.Sidecars.Add("a11-remaining-capacity-consumed", Array.Empty<byte>());
            var closed = drift.Call(k, Ex.Action.Confirm, quote: quote);
            Assert(closed.Status == AtomicIntentStatus.NoEffect && closed.Reason == AtomicNoEffect.Requote &&
                drift.Call(k, Ex.Action.Status).Status == AtomicIntentStatus.NoEffect && db.Items.Count == 0 &&
                db.Players[buyer].Currencies[0] == 100 && drift.Counter(out uint after) == 7 && after == revision,
                "capacity lost after quoting resolves the request, with no debit, item, or mod revision");
        }

        string path = NewIntentPath(root);
        db = M7CompassWorld(100, out buyer, out other, CatalogClosureFeatures);
        using var cp = new CheckpointWriter(path);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures); cp.EnsureTemplate();
        string pin = M7CompassFixture.StageFixtureCatalog(path, db);
        cp.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        AtomicIntentKey last; ulong paidThrough; uint exactModRev; byte[] receipt;
        using (var s = new M7CompassFixture(path, db, buyer, other))
        {
            s.SetCounter(7); Fill(db, 3);
            var first = s.Key(); var q = s.Call(first, Ex.Action.Prepare);
            Assert(q.Status == AtomicIntentStatus.Quoted && db.Sidecars.Count == limit - 2 &&
                !db.Sidecars.ContainsKey(ModStateStore.SidecarKey) && StockRevision(db) == 0,
                "first quote fits all three missing checkpoint keys, without writing stock or ModState yet");
            Assert(s.Call(first, Ex.Action.Confirm, quote: q).Status == AtomicIntentStatus.Applied &&
                db.Sidecars.Count == limit && db.Sidecars.ContainsKey(ModStateStore.SidecarKey) && StockRevision(db) == 1,
                "first Applied consumes the preflighted stock and ModState slots, not a second transaction");
            last = s.Key(2);
            long later = M7CompassFixture.At + NativeShelfCheckoutWal.CooldownMs + 1;
            var restocked = s.Call(last, Ex.Action.Prepare, utc: later);
            var paid = s.Call(last, Ex.Action.Confirm, quote: restocked, utc: later);
            uint counterAfter = s.Counter(out exactModRev);
            Assert(restocked.Status == AtomicIntentStatus.Quoted && paid.Status == AtomicIntentStatus.Applied &&
                db.Sidecars.Count == limit && db.Items.Count == 2 && StockRevision(db) == 2 &&
                db.Players[buyer].Currencies[0] == 100 - 2 * M7CompassFixture.Price && counterAfter == 9,
                "next legitimate purchase reuses all three keys even at exact checkpoint capacity");
            paidThrough = paid.OperationId; receipt = paid.Result;
            var snapshot = db.CloneSnapshot(); s.State.SaveToSidecar(snapshot);
            cp.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var reopened, out _, out _) &&
            reopened.LastOperationId == paidThrough && reopened.Sidecars.Count == limit,
            "flushed checkpoint at the exact same bound is readable");
        using var recovered = new M7CompassFixture(path, reopened, buyer, other);
        var status = recovered.Call(last, Ex.Action.Status);
        Assert(recovered.Catalog.Manifest.Pin == pin && status.Status == AtomicIntentStatus.Applied &&
            status.OperationId == paidThrough && status.Result.SequenceEqual(receipt) && recovered.Counter(out uint revisionAfter) == 9 &&
            revisionAfter == exactModRev, "under the same verified catalog pin the original purchase result and mod revision survive");

        static uint StockRevision(WorldDatabase world) => NativeShelfCheckoutWal.ReadStock(world, Ex.Site).Revision;
    }

    static void M7CompassDerivedCapacity(string root)
    {
        var db = M7CompassWorld(100, out var buyer, out var other, IntentFixture.Features |
            DurableWorldFeatures.NativeConsumptionV1 | DurableWorldFeatures.CompleteNativeConsumptionV1 |
            DurableWorldFeatures.StrangeMushroomDeliveryV1);
        var cargo = new ItemRecord { ItemId = 999, PrefabIndex = Ex.Prefab, Placement = ItemPlacementKind.WorldShore,
            SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100), CargoStorageLastCountedDay = 1,
            ExtraValues = new EoCargoCondition(75f, 0f, 0, 0f).Append(new float[5]) };
        db.Items.Add(cargo.ItemId, cargo);
        db.PersistSpawnSidecar(); db.PersistHousesSidecar();
        using var s = new M7CompassFixture(NewIntentPath(root), db, buyer, other);
        s.SetCounter(7); ulong cut = db.LastOperationId;
        db.SetMushroomDose(buyer, new NativeMushroomDose(cut, 0, 1));
        Assert(!db.Sidecars.ContainsKey(CargoStorageCalendar.SidecarKey) && !db.Sidecars.ContainsKey(EoCargoConditions.SidecarKey) &&
            db.MissingCheckpointMaterializations() == 3, "three live state sections need distinct new keys at serialization");
        for (int i = db.Sidecars.Count; i < CheckpointWriter.MaxSidecarEntries - 5; ++i)
            db.Sidecars.Add("a11-derived-limit-test-" + i, Array.Empty<byte>());
        Assert(s.Call(s.Key(), Ex.Action.Prepare).Status == AtomicIntentStatus.Refused && db.LastOperationId == cut &&
            db.Players[buyer].Currencies[0] == 100 && db.Items.Count == 1 && s.Counter(out _) == 7 && db.ReadMushroomDose(buyer).IsActive,
            "five raw slots are not six when three must remain for checkpoint materialization");
    }

    static void M7CompassLegacyTail(string root)
    {
        var baseline = M7CompassWorld(100, out var buyer, out var other);
        baseline.PersistSpawnSidecar(); baseline.PersistHousesSidecar();
        int limit = CheckpointWriter.MaxSidecarEntries;
        for (int i = baseline.Sidecars.Count; i < limit; ++i)
            baseline.Sidecars.Add("a11-legacy-limit-" + i, Array.Empty<byte>());
        var planning = baseline.CloneSnapshot();
        // Precompute identical factual native terms in a disposable copy with
        // room; old live writers did not apply the packed-sidecar allocation cap.
        planning.Sidecars.Remove("a11-legacy-limit-" + (limit - 1));
        AtomicIntentKey paid, pending;
        byte[] issued, request = AtomicCompassShelf104.Request(Ex.Site);
        AtomicCommitPlan plan;
        using (var oldPlan = new M7CompassFixture(NewIntentPath(root), planning, buyer, other))
        {
            paid = oldPlan.Key();
            pending = new AtomicIntentKey(paid.WorldId, paid.WorldEpoch, paid.Lineage, other, 1, Guid.NewGuid());
            var offer = oldPlan.NativeOffer();
            issued = oldPlan.Economy.QuoteAtomicCompassShelf(paid, Ex.Site, oldPlan.Catalog, offer, M7CompassFixture.At);
            plan = oldPlan.Economy.PlanAtomicCompassShelf(paid, request, issued, oldPlan.Catalog, offer, M7CompassFixture.At);
            Assert(issued != null && plan != null, "valid atomic shelf facts under historical allocation");
        }
        string path = NewIntentPath(root);
        Directory.CreateDirectory(path);
        using (var legacy = new WalJournal(path))
        {
            legacy.OpenAndScan(0, out _);
            legacy.BindDurableCommandGate(() => true, () => baseline.RequiredDurableFeatures);
            void Record(AtomicIntentFrame frame, byte[] result) => legacy.Append(new WalRecord
            {
                OpKind = (ushort)WalOpKind.AtomicIntentV1, PlayerId = frame.Key.Actor, ClientRequestGuid = frame.Key.IntentId,
                UtcMs = M7CompassFixture.At, Facts = AtomicIntentCodec.Frame(frame), Receipt = result,
            });
            Record(new AtomicIntentFrame { Frame = AtomicFrame.Open, Key = paid, Kind = AtomicCompassShelf104.Kind,
                Request = request, Terms = issued }, Array.Empty<byte>());
            Record(new AtomicIntentFrame { Frame = AtomicFrame.Applied, Key = paid, Kind = AtomicCompassShelf104.Kind,
                Facts = plan.Facts }, plan.Result);
            Record(new AtomicIntentFrame { Frame = AtomicFrame.Open, Key = pending, Kind = 37,
                Request = new byte[] { 4 }, Terms = new byte[] { 7 } }, Array.Empty<byte>());
        }
        using var reopen = new WalJournal(path);
        reopen.OpenAndScan(0, out var frames);
        reopen.BindDurableCommandGate(() => true, () => baseline.RequiredDurableFeatures);
        var tx = WalTransactionService.CreateReplayRouter(baseline, reopen, new ReceiptCache(), null, null, false, new IntentFixtureDomain());
        Assert(tx.ReplayAll(frames) == 3 && baseline.Sidecars.Count == limit + 3 && baseline.Items.Count == 1 &&
            baseline.Players[buyer].Currencies[0] == 100 - M7CompassFixture.Price,
            "replay of old Open and Stock records is not a new allocation and cannot discard a funded purchase");
        Guid route = Guid.NewGuid(), otherRoute = Guid.NewGuid();
        Assert(tx.AtomicIntents.BindAuthenticatedRoute(buyer, route) && tx.AtomicIntents.BindAuthenticatedRoute(other, otherRoute), "readmitted actors");
        var result = tx.AtomicIntents.GetStatus(buyer, paid, route, 100);
        var retired = tx.AtomicIntents.CancelOrGetResult(other, pending, otherRoute, M7CompassFixture.At + 1);
        Assert(result.Status == AtomicIntentStatus.Applied && result.OperationId == 2 && result.Result.SequenceEqual(plan.Result) &&
            retired.Status == AtomicIntentStatus.NoEffect && retired.OperationId == 4 && baseline.Sidecars.Count == limit + 3,
            "read of original receipt and zero-allocation cancellation remain possible in recovered over-cap state");
    }

    static void M7CompassFailedPreflight(string root)
    {
        var db = M7CompassWorld(100, out var buyer, out var other);
        using var s = new M7CompassFixture(NewIntentPath(root), db, buyer, other);
        uint revision = s.SetCounter(7);
        var k = s.Key(); var q = s.Call(k, Ex.Action.Prepare);
        Assert(q.Status == AtomicIntentStatus.Quoted, "existing composite Open");
        var native = s.Economy.QuoteAtomicCompassShelf(k, Ex.Site, s.Catalog, s.NativeOffer(), M7CompassFixture.At);
        var plan = s.Economy.PlanAtomicCompassShelf(k, AtomicCompassShelf104.Request(Ex.Site), native, s.Catalog, s.NativeOffer(), M7CompassFixture.At);
        using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes);
        writer.Write((byte)1); AtomicIntentWire.WriteBytes(writer, plan.Result);
        writer.Write(9u); writer.Write(revision + 1); // inconsistent with the exact quoted before value of 7
        ulong cut = db.LastOperationId;
        bool rejected = false;
        try
        {
            s.Tx.AtomicIntents.Confirm(buyer, k, s.Player.CurrentAtomicIntentRoute(), q.Ticket, q.Terms, 100, M7CompassFixture.At, cut,
                new AtomicCommitPlan(plan.Facts, bytes.ToArray()));
        }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected && db.LastOperationId == cut && s.Log.LastOperationId == cut &&
            db.Items.Count == 0 && db.Players[buyer].Currencies[0] == 100 &&
            s.Counter(out var observed) == 7 && observed == revision && s.Call(k, Ex.Action.Status).Status == AtomicIntentStatus.Pending,
            "inconsistent composite result never reaches WAL, stock, mod state, item or wallet");
    }
}
