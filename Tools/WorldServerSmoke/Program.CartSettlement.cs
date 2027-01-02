using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPrivateCartSaleRollbackAudience(string root)
    {
        using var w = new CartWorld(root, "cart-sale-return");
        var host = w.Host;
        var db = host.Database;
        var owner = w.M;
        var neighbor = w.B;
        const long now = 1000;
        WalletDeltaMsg Sell(ItemRecord row)
        {
            ScopedSend(host, w.A.SessionId, new DespawnObjectMsg
                { Kind = (byte)NetObjKind.Item, WalletTrade = true, InstanceId = (int)row.ItemId });
            Assert(row.Placement == ItemPlacementKind.Tombstone && row.BeforeSale != null, "sale captured preimage");
            w.Wire.Sent.Clear();
            return new WalletDeltaMsg { Seq = 1, Sale = true, TradeId = Guid.NewGuid(),
                TradeItems = new[] { row.ItemId }, Delta = new[] { 5, 0, 0, 0 } };
        }
        void RefuseNeighbor(ItemRecord row, WalletDeltaMsg payment)
        {
            Assert(host.TryCompleteTrade(neighbor, payment, now, out bool paid, out _) && !paid,
                "same-bubble neighbor cannot claim cart proceeds");
            host.RetireRejectedSale(neighbor, payment, now);
            Assert(ReferenceEquals(db.Items[row.ItemId], row) && row.BeforeSale != null && w.Wire.Sent.Count == 0,
                "neighbor cannot trigger rollback");
        }
        void Expire() => typeof(WorldServerHost).GetMethod("SweepExpiredTradeEvidence",
            BindingFlags.NonPublic | BindingFlags.Instance).Invoke(host, new object[] { long.MaxValue });
        int Spawns(ItemRecord row) => w.Wire.Sent.Count(p => p.SessionId == owner.SessionId &&
            p.Msg is SpawnObjectMsg sp && sp.InstanceId == row.ItemId && sp.IsSnapshot && sp.IsBaselineItem);
        void Private(ItemRecord row)
        {
            Assert(!w.Wire.Sent.Any(p => p.SessionId != owner.SessionId &&
                (p.Msg is SpawnObjectMsg sp && sp.InstanceId == row.ItemId ||
                 p.Msg is ItemOwnershipMsg own && own.ItemId == row.ItemId)), "no foreign spawn or ownership");
            Assert(neighbor.EvictedLiveItems?.Contains(row.ItemId) != true, "rollback alone does not mark a neighbor for revival");
        }

        foreach (var policy in new[] { ItemOwnershipPolicy.Open, ItemOwnershipPolicy.CoopProtected, ItemOwnershipPolicy.StrictPersonal })
        foreach (bool nested in new[] { false, true })
        foreach (bool crew in new[] { false, true })
        {
            host.Economy.OwnershipPolicy = policy;
            var cart = w.Add(cart: owner.PlayerId);
            var row = nested ? w.Add(w.Add(cart)) : cart;
            if (nested) row.LocalPos = new Vector3(8000, 1, 9000); // local, outside the shore audience
            if (crew) ItemAccessPolicyEngine.SetAccess(row, ItemAccessMode.Crew, db.Players[owner.PlayerId].CrewId);
            var payment = Sell(row);
            RefuseNeighbor(row, payment);
            // The leader may still have the neutral replica of the enclosing crate.
            if (nested) (w.A.CartProjectionItems ??= new HashSet<uint>()).Add(cart.ItemId);
            if (crew) Expire();
            else host.RetireRejectedSale(owner, payment, now);
            host.RetireRejectedSale(owner, payment, now);
            var restored = db.Items[row.ItemId];
            Assert(restored.BeforeSale == null && restored.ItemRevision == 2 &&
                CargoCarrierOwnership.ResolveCartRoot(db, restored)?.CargoCarrierOwnerPlayerId == owner.PlayerId &&
                Spawns(row) == 1, "one private return at cart support " + policy + " " + nested + " " + crew);
            if (nested) Assert(w.Wire.Sent.Any(p => p.SessionId == w.A.SessionId && p.Msg is DespawnObjectMsg d &&
                d.InstanceId == cart.ItemId), "confirmed neutral leader replica revoked");
            Private(row);
        }
        foreach (int change in new[] { 0, 1, 2 })
        {
            var parent = w.Add(cart: owner.PlayerId);
            var row = w.Add(parent);
            var payment = Sell(row);
            var before = row.BeforeSale;
            if (change == 0) db.Items.Remove(parent.ItemId);
            if (change == 1) parent.CargoCarrierOwnerPlayerId = neighbor.PlayerId;
            if (change == 2) { parent.SceneKey = ""; parent.CargoCarrierOwnerPlayerId = Guid.Empty; }
            RefuseNeighbor(row, payment);
            Expire();
            Assert(ReferenceEquals(db.Items[row.ItemId], row) && ReferenceEquals(row.BeforeSale, before) &&
                row.TombstoneReason == "TradeReturnPending" && Spawns(row) == 0, "private chain lost, exact preimage retained");
            Private(row);
        }

        var distant = w.Add(cart: owner.PlayerId);
        var rejected = Sell(distant);
        owner.Routing.RealPos = w.At + new Vector3(3100, 0, 0);
        host.RetireRejectedSale(owner, rejected, now);
        Assert(Spawns(distant) == 0 && owner.EvictedLiveItems.Contains(distant.ItemId), "far owner awaits baseline");
        owner.Routing.RealPos = w.At;
        host.StepClustering(host.CurrentLogicMsExternal() + 300, forceRun: true);
        Assert(Spawns(distant) == 1 && !owner.EvictedLiveItems.Contains(distant.ItemId), "owner revived once on return");
        Private(distant);

        var sold = w.Add(cart: owner.PlayerId);
        var accepted = Sell(sold);
        int balance = DurableMoney(host, owner.PlayerId);
        for (int i = 0; i < 2; i++)
            Assert(host.TryCompleteTrade(owner, accepted, now, out bool applied, out _) && applied, "owner receipt replay");
        Assert(DurableMoney(host, owner.PlayerId) == balance + 5 && sold.BeforeSale == null && Spawns(sold) == 0,
            "one credit without a rollback");
        var paidCut = host.CaptureVanillaExportSnapshot(false);
        Assert(paidCut.Items[sold.ItemId].Placement == ItemPlacementKind.Tombstone && paidCut.Items[sold.ItemId].BeforeSale == null,
            "paid sale is not resurrected by the committed export cut");
    }

    private static void TestPrivateCartSaleSnapshotRecovery(string root)
    {
        // 0 retains normal nesting; 1 loses the parent, 2 changes cart custody,
        // 3 moves the former support to public shore. All begin as real marked sales.
        foreach (int change in new[] { 0, 1, 2, 3 })
        {
            string name = "cart-return-cut-" + change;
            using var w = new CartWorld(root, name);
            var host = w.Host;
            var db = host.Database;
            Guid owner = w.M.PlayerId, neighbor = w.B.PlayerId;
            var cart = w.Add(cart: owner);
            var parent = w.Add(cart);
            var item = w.Add(parent);
            item.LocalPos = new Vector3(1, 2, 3); // container local, never a world shore pose
            item.LastConfirmedPos = w.At + new Vector3(30, 0, 0);
            var beforeId = item.ItemId;
            ScopedSend(host, w.A.SessionId, new DespawnObjectMsg
                { Kind = (byte)NetObjKind.Item, WalletTrade = true, InstanceId = (int)beforeId });
            Assert(item.Placement == ItemPlacementKind.Tombstone && item.BeforeSale != null, "marked nested sale has server preimage");
            if (change == 1) db.Items.Remove(parent.ItemId);
            if (change == 2) cart.CargoCarrierOwnerPlayerId = neighbor;
            if (change == 3) { cart.SceneKey = ""; cart.CargoCarrierOwnerPlayerId = Guid.Empty; }
            if (change != 0)
            {
                typeof(WorldServerHost).GetMethod("SweepExpiredTradeEvidence", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(host, new object[] { long.MaxValue });
                Assert(item.TombstoneReason == "TradeReturnPending" && item.BeforeSale != null,
                    "live rollback remains pending on invalid original support");
            }
            void Check(WorldDatabase cut)
            {
                Assert(cut.Items.TryGetValue(beforeId, out var saved) && saved.Placement != ItemPlacementKind.Tombstone &&
                    saved.BeforeSale == null && saved.Amount == item.BeforeSale.Amount && saved.Health == item.BeforeSale.Health,
                    "committed cut restores exactly one unpaid sale item");
                var actualRoot = CargoCarrierOwnership.ResolveCartRoot(cut, saved);
                Assert(actualRoot != null && actualRoot.CargoCarrierOwnerPlayerId == owner &&
                    WorldServerHost.CargoCarrierIndex(actualRoot) == 1 &&
                    CargoCarrierOwnership.IsVisibleTo(cut, saved, owner) && !CargoCarrierOwnership.IsVisibleTo(cut, saved, neighbor),
                    "committed cut retains original private owner and port even after support changes " + change);
                if (change == 0) Assert(saved.ParentItemId == parent.ItemId, "valid original nesting remains unchanged");
                else Assert(saved.ParentItemId == 0 && saved.Placement == ItemPlacementKind.WorldShore &&
                    saved.LocalPos == w.At && saved.SceneKey == "inv:101", "unsafe support recovers only into the captured private cart");
            }
            // Actual Solo export capture, then owner-specific filtering of the same cut.
            var export = host.CaptureVanillaExportSnapshot(shuttingDown: false);
            Check(export);
            Assert(OwnerExportView.Create(export, neighbor).LeftItems.Contains(beforeId), "another player's Solo view cannot export private return");
            Assert(OwnerExportView.Create(export, owner).Database.Items.ContainsKey(beforeId), "owner's Solo view retains private return");
            Assert(host.WriteEmbeddedCheckpoint() != null, "actual checkpoint captures committed return");
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(Path.Combine(root, name), out var reopened, out _, out _), "read current checkpoint");
            Check(reopened);
            Assert(ReferenceEquals(db.Items[beforeId], item) && item.BeforeSale != null, "export/checkpoint never mutates live speculative row");
        }
        // Missing original identity is not a license to invent a different owner or
        // write a public return. Also prove that a new sale refuses an unproved anchor.
        using (var w = new CartWorld(root, "cart-return-owner-lost"))
        {
            var host = w.Host; var db = host.Database;
            Guid owner = w.M.PlayerId;
            var cart = w.Add(cart: owner); var item = w.Add(cart);
            var badAnchor = cart.Clone(); badAnchor.LocalPos = badAnchor.LastConfirmedPos = Vector3.zero;
            Assert(!CargoCarrierOwnership.CapturePrivateSaleReturn(db, badAnchor, item.Clone()), "no invented return anchor");
            ScopedSend(host, w.A.SessionId, new DespawnObjectMsg
                { Kind = (byte)NetObjKind.Item, WalletTrade = true, InstanceId = (int)item.ItemId });
            Assert(item.BeforeSale != null, "valid private preimage captured");
            var recordedOwner = db.Players[owner];
            db.Players.Remove(owner);
            try
            {
                bool refused = false;
                try { host.CaptureVanillaExportSnapshot(false); }
                catch (InvalidDataException) { refused = true; }
                Assert(refused && item.BeforeSale != null && item.Placement == ItemPlacementKind.Tombstone,
                    "owner loss refuses the cut, keeping the live preimage for recovery");
            }
            finally { db.Players[owner] = recordedOwner; }
        }
    }

    private static void TestPrivateCartSaleSnapshotOrderingAndPayment(string root)
    {
        foreach (bool changeOwner in new[] { false, true })
        using (var w = new CartWorld(root, "cart-return-order-" + changeOwner))
        {
            var host = w.Host; var db = host.Database;
            Guid first = w.M.PlayerId, second = w.B.PlayerId;
            var cart = w.Add(cart: first);
            // Deliberately allocate the child before its parent. A snapshot's
            // dictionary order must not decide which private custody survives.
            var child = w.Add(); var parent = w.Add(cart);
            child.Placement = ItemPlacementKind.Container; child.ParentItemId = parent.ItemId;
            void Mark(ItemRecord row) => ScopedSend(host, w.A.SessionId, new DespawnObjectMsg
                { Kind = (byte)NetObjKind.Item, WalletTrade = true, InstanceId = (int)row.ItemId });
            Mark(child);
            if (changeOwner) cart.CargoCarrierOwnerPlayerId = second;
            Mark(parent);
            cart.CargoCarrierOwnerPlayerId = first;
            Assert(child.BeforeSale != null && parent.BeforeSale != null, "both private sale preimages are pending");
            var cut = host.CaptureVanillaExportSnapshot(false);
            var savedChild = cut.Items[child.ItemId]; var savedParent = cut.Items[parent.ItemId];
            Assert(CargoCarrierOwnership.ResolveCartRoot(cut, savedChild)?.CargoCarrierOwnerPlayerId == first &&
                CargoCarrierOwnership.ResolveCartRoot(cut, savedParent)?.CargoCarrierOwnerPlayerId == (changeOwner ? second : first) &&
                (changeOwner ? savedChild.ParentItemId == 0 && savedParent.ParentItemId == 0 :
                    savedChild.ParentItemId == parent.ItemId && savedParent.ParentItemId == cart.ItemId),
                "later recovery of the parent cannot expose the earlier child to another cart owner");
        }
        string name = "cart-return-paid-after-cut";
        using (var w = new CartWorld(root, name))
        {
            var host = w.Host; var db = host.Database;
            var owner = w.M; var row = w.Add(w.Add(cart: owner.PlayerId));
            ScopedSend(host, w.A.SessionId, new DespawnObjectMsg
                { Kind = (byte)NetObjKind.Item, WalletTrade = true, InstanceId = (int)row.ItemId });
            Assert(row.BeforeSale != null, "private sale remains speculative before checkpoint");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint during speculative sale");
            string dir = Path.Combine(root, name);
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out var saved, out _, out _) &&
                saved.Items[row.ItemId].Placement != ItemPlacementKind.Tombstone,
                "checkpoint restores the still-unpaid private item");
            int balance = DurableMoney(host, owner.PlayerId);
            var payment = new WalletDeltaMsg { Seq = 1, Sale = true, TradeId = Guid.NewGuid(),
                TradeItems = new[] { row.ItemId }, Delta = new[] { 5, 0, 0, 0 } };
            for (int retry = 0; retry < 2; retry++)
                Assert(host.TryCompleteTrade(owner, payment, 1000, out bool applied, out _) && applied, "payment and retry after checkpoint");
            Assert(DurableMoney(host, owner.PlayerId) == balance + 5, "only one payment");
            var engine = new EconomyEngine(saved, new ReceiptCache(), false, true);
            foreach (var record in WalJournal.ScanReadOnlyForTransfer(dir, saved.LastOperationId)) engine.ApplyWalReplay(record);
            Assert(saved.Items[row.ItemId].Placement == ItemPlacementKind.Tombstone && saved.Items[row.ItemId].BeforeSale == null,
                "later WAL payment removes the checkpoint's returned private item exactly once");
        }
    }

    private static void TestLifecycleCartProjectionRoutes(string root)
    {
        var cfg = new ServerConfig { WorldId = "cart-lifecycle", Port = 0, ShareMods = false,
            UseRealStarterWorld = false, CatchUpMaxPendingDeltas = 64 };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var db = host.Database;
        var dock = new Vector3(-43635, 3, -44085);
        WorldClientSession Join(uint sid, bool loading = false, Action waiting = null)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = db.GetOrCreatePlayer(id.PlayerId, "Observer " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = dock + new Vector3(3100, 0, 0);
            player.HasCompletedInitialSpawn = true;
            AuthenticateModClient(host, wire, sid, id, player.Name, null, out bool rejected,
                beforeCatchUpAck: waiting, finishScopedBootstrap: loading ? (Action)(() => { }) : null);
            Assert(!rejected, "lifecycle observer admitted");
            return host.Sessions.ById[sid];
        }
        ItemRecord Deck(VesselRecord vessel)
        {
            var item = new ItemRecord { ItemId = db.AllocateItemId(), PrefabIndex = 53, ItemRevision = 1,
                Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId, LocalRot = Quaternion.identity,
                IsSold = true, Health = 100, Amount = 1 };
            db.Items.Add(item.ItemId, item);
            return item;
        }
        bool Knows(WorldClientSession peer, ItemRecord item) => peer.CartProjectionItems?.Contains(item.ItemId) == true;
        bool Carries(INetMessage msg, ItemRecord item) => msg is VesselLifecycleStateMsg m &&
            m.Manifest?.DeckItems?.Any(d => d.ItemId == item.ItemId) == true;
        VesselLifecycleStateMsg Direct(WorldClientSession peer, ItemRecord item) =>
            (VesselLifecycleStateMsg)wire.Sent.Single(p => p.SessionId == peer.SessionId &&
                p.Channel == PeerExt.InteractiveChannel && p.Method == LiteNetLib.DeliveryMethod.ReliableOrdered &&
                Carries(p.Msg, item)).Msg;
        bool Queued(WorldClientSession peer, ItemRecord item) => peer.CatchUpQueue.Any(p =>
            p.Key == PeerExt.InteractiveChannel && Carries(p.Value, item));

        var buyer = Join(80);
        var overflow = Join(81, loading: true);
        var loading = Join(82, loading: true);
        host.OnPeerConnected(83, "203.0.113.83:5000");
        var pending = host.Sessions.ById[83];
        Join(84, waiting: () =>
        {
            var waiting = host.Sessions.ById[84];
            var vessel = db.AddStarterVessel(10, dock);
            var restored = Deck(vessel);
            while (overflow.CatchUpQueue.Count < 64)
                overflow.CatchUpQueue.Enqueue(new KeyValuePair<byte, INetMessage>(PeerExt.InteractiveChannel, new ItemStateMsg()));
            typeof(WorldServerHost).GetMethod("NotifyAdminVessel", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(host, new object[] { vessel, new List<uint> { restored.ItemId }, "restore", -1 });
            Assert(Direct(buyer, restored).ErrorReason == "restored" && Direct(waiting, restored).ErrorReason == "restored" &&
                Queued(loading, restored), "admin restore reaches live, pre-ACK and loading peers");
            Assert(Knows(buyer, restored) && Knows(waiting, restored) && Knows(loading, restored),
                "restore without ownership records all actual recipients");
            Assert(!host.Sessions.ById.ContainsKey(overflow.SessionId) && !Knows(overflow, restored) &&
                !Knows(pending, restored), "no projection on overflow or before bootstrap");

            var starter = Deck(vessel);
            typeof(WorldServerHost).GetMethod("BroadcastStarterVesselSpawn", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(host, new object[] { vessel, buyer.SessionId });
            Assert(Direct(waiting, starter).ErrorReason == VesselLifecycleStateMsg.InitialStarterSpawn &&
                Knows(waiting, starter) && Queued(loading, starter) && Knows(loading, starter) &&
                !Knows(buyer, starter) && !wire.Sent.Any(p => p.SessionId == buyer.SessionId && Carries(p.Msg, starter)),
                "starter skips the bootstrap recipient");

            // Seed a real purchase between commit and publication. Stock clones have empty decks.
            ItemRecord purchase = null;
            using var seed = host.Events.Subscribe<SailwindCoop.Server.Contracts.EconomyOpCommittedEvent>(e =>
            {
                if (db.TryGetVesselByBoatIndex(e.TargetBoatIndex, out var clone)) purchase = Deck(clone);
            });
            host.Economy.ResolveActiveWallet(db.Players[buyer.PlayerId], out _)[3] = 5000;
            SendModWireMsg(host, buyer.SessionId, new VesselPurchaseOrHouseRequestMsg
                { SceneIndex = 20, SpawnPos = dock, SpawnRot = Quaternion.identity, ClientRequestId = 701 });
            Assert(purchase != null && Direct(buyer, purchase).RequestId == 701 && Direct(waiting, purchase).RequestId == 0 &&
                Knows(buyer, purchase) && Knows(waiting, purchase) && !Queued(loading, purchase) && !Knows(loading, purchase),
                "purchase preserves the buyer request and excludes loading peers");

            var dead = Deck(vessel);
            var snapshot = host.BuildVesselManifestExternal(vessel);
            dead.Placement = ItemPlacementKind.Tombstone;
            host.PublishItemUpdateExternal(new VesselLifecycleStateMsg { Manifest = snapshot });
            Assert(!Knows(buyer, dead) && !Knows(loading, dead), "obsolete manifest cannot prove a tombstone");
        });

        using var scoped = new CartWorld(root, "cart-lifecycle-scoped");
        ScopedBegin(scoped.Host, scoped.Host.Config, scoped.Wire, 90, scoped.At);
        var slow = scoped.Host.Sessions.ById[90];
        slow.ScopedQueueBytes = ScopedAuthorityWire.MaxQueuedBytes;
        var row = scoped.Add();
        var notice = new VesselLifecycleStateMsg { Manifest = new VesselManifestDto { VesselId = Guid.NewGuid(),
            BoatIndex = 10, PrefabIndex = 10, DeckItems = new[] { new ItemManifestDto { ItemId = row.ItemId, PrefabIndex = 29 } } } };
        scoped.Host.PublishItemUpdateExternal(notice);
        scoped.Host.PublishItemUpdateExternal(notice);
        Assert(slow.ScopedResnapshotSent && !Queued(slow, row) && !Knows(slow, row),
            "rejected queue writes before and after resnapshot do not count as delivery");
    }

    private static void TestManagedDepositEvictsManifestCopies(string root)
    {
        var cfg = new ServerConfig { WorldId = "cart-paid-eviction", Port = 0, ShareMods = false,
            AuthoritativeCargoCarrierFees = true, UseRealStarterWorld = false, CatchUpMaxPendingDeltas = 64 };
        var world = Path.Combine(root, cfg.WorldId);
        Directory.CreateDirectory(world);
        WriteCarrierBackupFixture(world);
        var at = new Vector3(-43635, 3, -44085);
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        var db = host.Database;
        void Move(WorldClientSession peer, float distance) => SendModWireMsg(host, peer.SessionId, new PlayerStateMsg
            { NetId = peer.NetId, Frame = CoordFrame.World, Pos = at + new Vector3(distance, 0, 0), Rot = Quaternion.identity });
        WorldClientSession Join(uint sid, float distance, bool loading = false, Action waiting = null)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var player = db.GetOrCreatePlayer(id.PlayerId, "Paid cart " + sid, "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = at + new Vector3(distance, 0, 0);
            AuthenticateModClient(host, wire, sid, id, player.Name, null, out bool rejected, gameVersion: "1.0.2",
                coreFeatures: HelloExtClientFeatures.AuthoritativeCargoCarrierFees | HelloExtClientFeatures.CargoStorageAge,
                carrierGame: CargoPriceGridProvider.GameAssemblyDigest, beforeCatchUpAck: waiting,
                finishScopedBootstrap: loading ? (Action)(() => { }) : null);
            Assert(!rejected, "managed observer admitted");
            var peer = host.Sessions.ById[sid];
            if (!loading) Move(peer, distance);
            return peer;
        }
        var owner = Join(70, 0);
        var near = Join(71, 100);
        var former = Join(72, 0);
        host.Tick(host.ClockMs + 500);
        var item = new ItemRecord { ItemId = db.AllocateItemId(), PrefabIndex = 53, LocalPos = at, LastConfirmedPos = at,
            LocalRot = Quaternion.identity, IsSold = true, Health = 100, Amount = 1, ItemRevision = 1 };
        db.Items.Add(item.ItemId, item);
        // The linked hull's lifecycle was the former observer's only copy.
        // By checkout time the item has been unloaded on shore.
        var hull = db.AddStarterVessel(10, at);
        item.Placement = ItemPlacementKind.VesselDeck;
        item.VesselId = hull.VesselId;
        host.PublishItemUpdateExternal(new VesselLifecycleStateMsg
        {
            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone, ErrorReason = "admin-moorings",
            BoatIndex = hull.BoatIndex, VesselId = hull.VesselId, Manifest = host.BuildVesselManifestExternal(hull)
        });
        Assert(former.CartProjectionItems?.Contains(item.ItemId) == true, "admin-moorings recorded before departure");
        item.Placement = ItemPlacementKind.WorldShore;
        item.VesselId = Guid.Empty;
        var unseen = Join(73, 3100);
        var childOnly = Join(74, 3100);
        var boot = Join(75, -1600);
        var loading = Join(76, 100, loading: true);
        var overflow = Join(77, 100, loading: true);
        Assert(boot.CartProjectionItems.Contains(item.ItemId) && loading.CartProjectionItems.Contains(item.ItemId),
            "bootstrap audience includes distant and still loading peers");
        void Manifest(WorldClientSession peer, params uint[] ids)
        {
            var manifest = new VesselManifestDto { VesselId = Guid.NewGuid(), BoatIndex = 10, PrefabIndex = 10,
                DeckItems = ids.Select(id => new ItemManifestDto { ItemId = id, PrefabIndex = 53 }).ToArray() };
            var send = typeof(WorldServerHost).GetMethod("SendPrewarmManifestChunks", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert((bool)send.Invoke(host, new object[] { peer, false, 0u, 0, 0, new List<VesselManifestDto> { manifest },
                null, null, 1000L, false, null }) && ids.All(id => peer.CartProjectionItems.Contains(id)), "prewarm recorded");
        }
        Assert(former.Routing.BubbleId == owner.Routing.BubbleId, "manifest peer initially in bubble");
        former.Routing.RealPos = at + new Vector3(3100, 0, 0);
        long now = host.CurrentLogicMsExternal();
        host.StepClustering(now + 100, forceRun: true);
        // Merging with the distant group starts a fresh hold for its new pairs.
        host.StepClustering(now + 300, forceRun: true);
        host.StepClustering(now + BubbleClusterer.SplitHoldMs + 500, forceRun: true);
        Assert(former.Routing.BubbleId != owner.Routing.BubbleId && near.Routing.BubbleId == owner.Routing.BubbleId,
            "former manifest peer has left the bubble " + string.Join(", ", host.Sessions.ById.Values.Select(p =>
                p.SessionId + "/" + p.Routing.BubbleId + "/" + (p.Routing.RealPos - at).x)));
        former.SupportsAuthoritativeCargoCarrierFees = false;
        host.Economy.ResolveActiveWallet(db.Players[owner.PlayerId], out _)[0] = 100;
        CarrierCommitMsg Quote(bool withdraw)
        {
            var request = new CarrierQuoteRequestMsg { RequestId = Guid.NewGuid(), WorldEpoch = db.WorldEpoch,
                ItemId = item.ItemId, ItemRevision = db.Items[item.ItemId].ItemRevision, PortId = 5, Withdraw = withdraw };
            SendModWireMsg(host, 70, request);
            var quote = wire.Sent.Select(p => p.Msg).OfType<CarrierQuoteMsg>().Last();
            Assert(quote.Code == CargoTxCode.Ok, "managed quote accepted");
            return new CarrierCommitMsg { RequestId = request.RequestId, QuoteId = quote.QuoteId, WorldEpoch = db.WorldEpoch };
        }
        int[] Removed(uint sid) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
            .OfType<DespawnObjectMsg>().Select(d => d.InstanceId).ToArray();
        var store = Quote(false);
        Join(78, 100, waiting: () =>
        {
            while (overflow.CatchUpQueue.Count < 64)
                overflow.CatchUpQueue.Enqueue(new KeyValuePair<byte, INetMessage>(PeerExt.InteractiveChannel, new ItemStateMsg()));
            wire.Sent.Clear();
            SendModWireMsg(host, 70, store);
            foreach (uint sid in new uint[] { 71, 72, 75, 78 })
                Assert(Removed(sid).SequenceEqual(new[] { (int)item.ItemId }), "one paid revocation for " + sid);
            Assert(loading.CatchUpQueue.Count(p => p.Value is DespawnObjectMsg d && d.InstanceId == item.ItemId) == 1 &&
                !host.Sessions.ById.ContainsKey(overflow.SessionId), "queued revocation survives another peer overflowing");
            Assert(Removed(70).Length == 0 && Removed(unseen.SessionId).Length == 0 &&
                wire.Sent.Any(p => p.SessionId == 70 && p.Msg is CarrierPlacementMsg) &&
                wire.Sent.Any(p => p.SessionId == 70 && p.Msg is CargoStorageAgeMsg) &&
                wire.Sent.Any(p => p.SessionId == 70 && p.Msg is ItemOwnershipMsg), "owner projection and no unknown remote removal");
        });
        var receipt = wire.Sent.Select(p => p.Msg).OfType<CarrierReceiptMsg>().Single();
        wire.Sent.Clear();
        var status = new CarrierStatusMsg { RequestId = store.RequestId, WorldEpoch = store.WorldEpoch };
        SendModWireMsg(host, 70, status);
        SendModWireMsg(host, 70, store);
        Assert(!wire.Sent.Any(p => p.Msg is DespawnObjectMsg), "status and duplicate do not evict");

        // Checkout refuses nonempty crates. Exercise the publisher separately with
        // a child attached to the committed row, without relaxing that economy rule.
        var child = item.Clone();
        child.ItemId = db.AllocateItemId(); child.Placement = ItemPlacementKind.Container;
        child.ParentItemId = item.ItemId; child.SceneKey = ""; child.CargoCarrierOwnerPlayerId = Guid.Empty;
        db.Items.Add(child.ItemId, child);
        Manifest(former, item.ItemId, child.ItemId);
        Manifest(childOnly, child.ItemId);
        wire.Sent.Clear();
        void PublishReceipt() => typeof(WorldServerHost).GetMethod("PublishManagedCarrierPlacement", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(host, new object[] { receipt, owner, true });
        PublishReceipt();
        Assert(Removed(72).SequenceEqual(new[] { (int)child.ItemId, (int)item.ItemId }) &&
            Removed(74).SequenceEqual(new[] { (int)child.ItemId }), "children first, independent delivery witnesses");
        db.Items.Remove(child.ItemId);
        var withdraw = Quote(true);
        wire.Sent.Clear();
        SendModWireMsg(host, 70, withdraw);
        Assert(wire.Sent.Any(p => p.SessionId == 71 && p.Msg is CarrierPlacementMsg placement &&
            placement.Item.HolderNetId == owner.NetId) && !wire.Sent.Any(p => p.Msg is DespawnObjectMsg), "hand keeps radius delivery");
        wire.Sent.Clear();
        SendModWireMsg(host, 70, status);
        PublishReceipt();
        Assert(!wire.Sent.Any(p => p.Msg is DespawnObjectMsg || p.Msg is CarrierPlacementMsg), "stale status has no projection");
    }
}
