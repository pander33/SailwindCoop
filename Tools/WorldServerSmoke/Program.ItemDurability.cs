using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Money is journaled at once, so what it paid for must be too. Everything else waits for the checkpoint
    // together with what it came from or went into: otherwise a crash doubles or loses it.
    private static void TestItemsSurviveCrash(string root)
    {
        TestCheckpointBetweenTradeLegs(root);
        TestPurchasesSurviveCrash(root);
        TestSalesSurviveCrash(root, moneyFirst: false);
        TestSalesSurviveCrash(root, moneyFirst: true);
        TestGroupedTrade(root, false);
        TestGroupedTrade(root, true);
        TestImmediateResale(root);
        TestResaleBeforeBuyerPayment(root, false);
        TestResaleBeforeBuyerPayment(root, true);
        TestCommittedSnapshotAndRejection(root);
        TestTradeRevisionConflict(root);
        foreach (bool owned in new[] { false, true })
            foreach (int order in new[] { 0, 1, 2 })
                TestIndependentRemoval(root, owned, order);
    }

    private static void TestTradeEvidenceSaturation(string root)
    {
        CrashDurabilityWorld(root, "trade-evidence-cap", w =>
        {
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            ItemRecord pending = w.Host.Database.Items[4300];
            Assert(pending.UnpaidPurchase, "the native spawn precedes the debit");
            var observe = typeof(WorldServerHost).GetMethod("ObserveTradeItem",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var bubble = w.Host.Clusterer.CurrentBubbles.Values.Single();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // The first unresolved purchase is older than a full burst of ordinary observations.
            for (uint id = 10000; id < 12048; ++id)
            {
                w.Host.Database.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 55,
                    Placement = ItemPlacementKind.Tombstone, LifecycleRevision = 2 };
                observe.Invoke(w.Host, new object[] { bubble, id, true, now, null });
            }
            w.Pay(w.Follower, 1, -2, 4300);
            Assert(!pending.UnpaidPurchase && pending.Placement == ItemPlacementKind.VesselDeck,
                "disposable sale observations cannot evict an outstanding purchase");
        }, h => Assert(h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck,
            "a paid purchase under pressure survives the checkpoint"));
    }

    private static void TestAllPendingTradeEvidenceCap(string root)
    {
        CrashDurabilityWorld(root, "trade-evidence-all-pending", w =>
        {
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            var pending = w.Host.Database.Items[4300];
            // Capture the same visibility set populated by SendPreparedJoinBootstrap.
            // A loading client can already have this live provisional purchase in
            // its immutable cut, even though its bubble route is not assigned yet.
            var visible = new HashSet<uint>();
            var joinCut = JoinBootstrapCodec.Decode(w.Host.Database.BuildJoinBootstrapRaw(w.FollowerId, w.Host.Database.ServerTick,
                false, false, visible));
            Assert(visible.Contains(4300) && joinCut.Items.Any(i => i.ItemId == 4300), "real join bootstrap includes the live unpaid item");
            var loading = new WorldClientSession { SessionId = 99999, Stage = PeerJoinStage.LoadingBootstrap, ScopedJoinItems = visible };
            w.Host.SessionsByIdInternal.Add(loading.SessionId, loading);
            var observe = typeof(WorldServerHost).GetMethod("ObserveTradeItem",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var evidence = (System.Collections.IList)typeof(WorldServerHost).GetField("_tradeItems",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(w.Host);
            var bubble = w.Host.Clusterer.CurrentBubbles.Values.Single();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (uint id = 10000; id < 12048; ++id)
            {
                w.Host.Database.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 55,
                    Placement = ItemPlacementKind.WorldShore, UnpaidPurchase = true };
                observe.Invoke(w.Host, new object[] { bubble, id, false, now, null });
            }
            Assert(evidence.Count == 2048 && !pending.UnpaidPurchase &&
                pending.Placement == ItemPlacementKind.Tombstone && pending.TombstoneReason == "TradeRejected",
                "a completely full pending set retires its oldest unpaid purchase, not just its evidence");
            Assert(loading.CatchUpQueue.Any(q => q.Key == PeerExt.InteractiveChannel &&
                q.Value is DespawnObjectMsg d && d.InstanceId == 4300),
                "corrective removal is queued behind the exact loading client's bootstrap cut");
            w.Host.SessionsByIdInternal.Remove(loading.SessionId);
            w.Wait(() => w.Follower.ReceivedAll.OfType<DespawnObjectMsg>().Any(s => s.InstanceId == 4300));
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "the buyer is current");
            int balance = DurableMoney(w.Host, w.FollowerId);
            var delayed = new WalletDeltaMsg { Seq = 1, Delta = new[] { -2, 0, 0, 0 }, TradeId = Guid.NewGuid(),
                TradeItems = new uint[] { 4300 }, Sale = false };
            Assert(!w.Host.TryCompleteTrade(session, delayed, now, out bool applied, out _) &&
                !applied && DurableMoney(w.Host, w.FollowerId) == balance,
                "the retired purchase cannot later debit a wallet or reappear");
        }, _ => { });
    }

    private static void TestSaleReturnAndLateRejectedReceipt(string root)
    {
        Guid seller = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "trade-retry-after-return", w =>
        {
            seller = w.FollowerId;
            balance = DurableMoney(w.Host, seller);
            w.Spawn(4300, w.Follower, purchased: true);
            var row = w.Host.Database.Items[4300];
            // A native sale of a held object must not force a new object back
            // into a possibly occupied hand. Its last confirmed deck is known.
            row.Placement = ItemPlacementKind.PlayerHand;
            row.HolderPlayerId = seller;
            row.LastConfirmedKind = SupportAnchorKind.Vessel;
            row.LastConfirmedVesselId = row.VesselId;
            row.LastConfirmedPos = row.LocalPos;
            row.LastConfirmedRot = row.LocalRot;
            w.Remove(4300, trade: true);
            WalletDeltaMsg rejected;
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind == (ushort)WalOpKind.WalletDelta)
                    ev.Verdict = PluginHookVerdict.Deny("test refused held sale");
            }))
            {
                rejected = w.SendTrade(w.Follower, 1, 5, 4300);
                w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 1));
            }
            var restored = w.Host.Database.Items[4300];
            Assert(restored.Placement == ItemPlacementKind.VesselDeck && restored.HolderPlayerId == Guid.Empty &&
                restored.VesselId == row.LastConfirmedVesselId && restored.LocalPos.Equals(row.LastConfirmedPos),
                "refused sale of a held item returns to its known deck rather than a stale hand");
            w.Wait(() => w.Follower.ReceivedAll.OfType<SpawnObjectMsg>().Any(s =>
                s.InstanceId == 4300 && s.IsSnapshot && s.IsBaselineItem && s.Revision == restored.ItemRevision));
            w.Remove(4300, trade: true);
            rejected.Seq = 2;
            w.Follower.Send(rejected);
            w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 2));
            Assert(w.Gone(4300) && w.Host.Database.Items[4300].BeforeSale != null &&
                DurableMoney(w.Host, seller) == balance,
                "a previously rejected receipt does not restore or credit another sale of the same identity");
            var paid = w.SendTrade(w.Follower, 3, 5, 4300);
            w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 3));
            Assert(DurableMoney(w.Host, seller) == balance + 5 && w.Host.Database.Items[4300].BeforeSale == null,
                "a fresh sale may commit once");
            paid.Seq = 4;
            w.Follower.Send(paid);
            w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 4));
            Assert(DurableMoney(w.Host, seller) == balance + 5 && w.Gone(4300), "repeated paid receipt never duplicates proceeds or restores its cargo");
        }, h => Assert(DurableMoney(h, seller) == balance + 5 && h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
            "a newly committed sale persists once after a refused one"));
    }

    private static void TestSaleReturnWithoutSupportKeepsEvidence(string root)
    {
        CrashDurabilityWorld(root, "trade-return-missing-support", w =>
        {
            w.Spawn(4300, w.Follower, purchased: true);
            w.Remove(4300, trade: true);
            var row = w.Host.Database.Items[4300];
            // Model a no-longer-resolvable vessel in the preimage. Never invent
            // a new player's hand or a coordinate for the returned item.
            row.BeforeSale.VesselId = Guid.NewGuid();
            row.BeforeSale.LastConfirmedKind = SupportAnchorKind.Vessel;
            row.BeforeSale.LastConfirmedVesselId = row.BeforeSale.VesselId;
            var exact = row.BeforeSale;
            int balance = DurableMoney(w.Host, w.FollowerId);
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind == (ushort)WalOpKind.WalletDelta)
                    ev.Verdict = PluginHookVerdict.Deny("test refused sale without support");
            }))
            {
                w.SendTrade(w.Follower, 1, 5, 4300);
                w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 1));
            }
            Assert(ReferenceEquals(w.Host.Database.Items[4300], row) && row.Placement == ItemPlacementKind.Tombstone &&
                row.TombstoneReason == "TradeReturnPending" && ReferenceEquals(row.BeforeSale, exact) &&
                DurableMoney(w.Host, w.FollowerId) == balance,
                "without confirmed support the precise preimage is retained for recovery, not credited or misplaced");
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "the seller is current");
            var late = new WalletDeltaMsg { Seq = 2, Delta = new[] { 5, 0, 0, 0 }, TradeId = Guid.NewGuid(),
                TradeItems = new uint[] { 4300 }, Sale = true };
            Assert(!w.Host.TryCompleteTrade(session, late, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool paid, out _) &&
                !paid && DurableMoney(w.Host, w.FollowerId) == balance, "retained recovery evidence is not a new sale");
        }, _ => { });
    }

    private static void TestRejectedSaleRestoresLiveItem(string root)
    {
        foreach (bool expire in new[] { false, true })
        {
            Guid seller = Guid.Empty;
            int balance = 0;
            CrashDurabilityWorld(root, "trade-restore-live-" + expire, w =>
            {
                seller = w.FollowerId;
                balance = DurableMoney(w.Host, seller);
                w.Spawn(4300, w.Follower, purchased: true, amount: 0.8f);
                var original = w.Host.Database.Items[4300].Clone();
                w.Remove(4300, trade: true);
                var gone = w.Host.Database.Items[4300];
                Assert(gone.BeforeSale != null, "sale still awaits its wallet commit");
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (expire)
                {
                    var observe = typeof(WorldServerHost).GetMethod("ObserveTradeItem",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    w.Host.Database.Items[9900] = new ItemRecord { ItemId = 9900, PrefabIndex = 55,
                        Placement = ItemPlacementKind.Tombstone };
                    observe.Invoke(w.Host, new object[] { w.Host.Clusterer.CurrentBubbles.Values.Single(),
                        9900u, true, now + 31000, null });
                }
                else
                {
                    using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                    {
                        if (ev.OpKind == (ushort)WalOpKind.WalletDelta)
                            ev.Verdict = PluginHookVerdict.Deny("test refused sale");
                    }))
                    {
                        w.SendTrade(w.Follower, 1, 5, 4300);
                        w.Wait(() => w.Follower.ReceivedWallets.Any(s => s.AckSeq == 1));
                    }
                }
                var restored = w.Host.Database.Items[4300];
                Assert(restored.BeforeSale == null && restored.Placement == original.Placement &&
                    restored.OwnerPlayerId == original.OwnerPlayerId && restored.OwnerCrewId == original.OwnerCrewId &&
                    restored.AccessMode == original.AccessMode && restored.Amount == original.Amount &&
                    restored.Health == original.Health && restored.VesselId == original.VesselId &&
                    restored.LocalPos.Equals(original.LocalPos) && restored.LifecycleRevision > gone.LifecycleRevision &&
                    restored.ItemRevision > gone.ItemRevision && DurableMoney(w.Host, seller) == balance,
                    "an unpaid sale restores the original item and ownership in the live world");
                w.Wait(() => w.Follower.ReceivedAll.OfType<SpawnObjectMsg>().Any(s =>
                    s.InstanceId == 4300 && s.IsSnapshot && s.IsBaselineItem && s.Revision == restored.ItemRevision));
                w.Checkpoint();
            }, h => Assert(h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck &&
                DurableMoney(h, seller) == balance, "rolled-back sale persists with no proceeds"));
        }
    }

    private static void TestGuestSaleExactProof(string root, bool wrongWorld)
    {
        Guid seller = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "guest-sale-exact-proof-" + wrongWorld, w =>
        {
            seller = w.FollowerId;
            balance = DurableMoney(w.Host, seller);
            int otherBalance = DurableMoney(w.Host, w.LeaderId);
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "guest seller session");
            session.EffectiveModApis = new[] { new NegotiatedModApiEntry
            {
                ModId = VirtualCrewPayrollWire.Mod, NegotiatedFlags = VirtualCrewPayrollWire.Flag | VirtualCrewPayrollWire.GuestSaleFlag
            }};
            w.Spawn(4300, w.Follower, purchased: true);
            var order = new TradePurchaseMsg
            {
                World = TradeWorldIdentity.DeriveDedicated(w.Host.Database.WorldId, w.Host.Database.WorldEpoch),
                Trade = Guid.NewGuid(), BetterTradeBook = true,
                Sales = new[] { new TradeSaleLine { Instance = 4300, Prefab = 55 } },
                PersonalWallet = new[] { 10, 0, 0, 0 }
            }.ForWalletBackedSale(new uint[] { 4300 });
            w.Follower.Send(order);
            w.Wait(() => w.Leader.StampedEnvelopes.Any(e => e.InnerMsgType == MsgType.TradePurchase));
            w.Remove(4300); // a legacy simulator has no explicit sale marker, but the server knows the negotiated batch
            var provisional = w.Host.Database.Items[4300];
            Assert(provisional.BeforeSale != null, "exact server-owned guest sale preimage");
            WalletDeltaMsg Pay(TestUdpClient source, uint seq, Guid batch)
            {
                var msg = new WalletDeltaMsg { Seq = seq, TradeId = batch, Sale = true, Delta = new[] { 10, 0, 0, 0 },
                    TradeItems = new uint[] { 4300 } };
                source.Send(msg);
                w.Wait(() => source.ReceivedWallets.Any(wallet => wallet.AckSeq == seq));
                return msg;
            }
            if (wrongWorld)
            {
                Guid oldWorld = Guid.NewGuid();
                int receipts = w.Follower.StampedEnvelopes.Count(e => e.InnerMsgType == MsgType.TradeSaleReceipt);
                w.Leader.Send(new TradeSaleReceiptMsg { World = oldWorld, Sale = order.Trade, CargoStatus = CargoTradeReceipt.Rejected });
                w.Wait(() => w.Follower.StampedEnvelopes.Count(e => e.InnerMsgType == MsgType.TradeSaleReceipt) > receipts ||
                    w.Follower.ReceivedAll.OfType<TradeSaleReceiptMsg>().Any(r => r.World == oldWorld && r.Sale == order.Trade));
                Assert(ReferenceEquals(provisional, w.Host.Database.Items[4300]) && provisional.BeforeSale != null,
                    "an exact batch in a foreign world cannot undo the current provisional sale");
            }
            else
            {
                Pay(w.Leader, 1, order.Trade);
                Assert(DurableMoney(w.Host, w.LeaderId) == otherBalance && ReferenceEquals(provisional, w.Host.Database.Items[4300]) &&
                    provisional.BeforeSale != null, "even an immediate receipt must name the exact seller");
                using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                {
                    if (ev.OpKind == (ushort)WalOpKind.WalletDelta) ev.Verdict = PluginHookVerdict.Deny("wrong batch");
                }))
                    Pay(w.Follower, 1, Guid.NewGuid());
                Assert(DurableMoney(w.Host, seller) == balance && ReferenceEquals(provisional, w.Host.Database.Items[4300]) &&
                    provisional.BeforeSale != null, "a refusal of an unrelated trade ID must not undo the exact guest batch");
            }
            Pay(w.Follower, 2, order.Trade);
            Assert(DurableMoney(w.Host, seller) == balance + 10 && provisional.BeforeSale == null &&
                w.Gone(4300), "the exact current batch can still commit once");
        }, h => Assert(DurableMoney(h, seller) == balance + 10 && h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
            "only the right wallet and sold cargo persisted"));
    }

    private static void TestOrdinaryTradeOwner(string root)
    {
        Guid buyer = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "ordinary-trade-owner", w =>
        {
            buyer = w.FollowerId;
            balance = DurableMoney(w.Host, buyer);
            int bystander = DurableMoney(w.Host, w.LeaderId);
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            var pending = w.Host.Database.Items[4300];
            Assert(pending.OwnerPlayerId == buyer && pending.UnpaidPurchase &&
                w.Host.Economy.OwnershipPolicy != ItemOwnershipPolicy.Open, "marked personal purchase");
            w.SendTrade(w.Leader, 1, -2, 4300);
            w.Wait(() => w.Leader.ReceivedWallets.Any(wallet => wallet.AckSeq == 1));
            Assert(pending.UnpaidPurchase && DurableMoney(w.Host, w.LeaderId) == bystander,
                "a same-bubble bystander cannot settle a different player's marked purchase");
            w.Pay(w.Follower, 1, -2, 4300);
            Assert(!pending.UnpaidPurchase && DurableMoney(w.Host, buyer) == balance - 2, "buyer still settles");
            w.Remove(4300, trade: true);
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind == (ushort)WalOpKind.WalletDelta) ev.Verdict = PluginHookVerdict.Deny("not this sale");
            }))
            {
                w.SendTrade(w.Leader, 2, 5, 4300);
                w.Wait(() => w.Leader.ReceivedWallets.Any(wallet => wallet.AckSeq == 2));
            }
            Assert(ReferenceEquals(pending, w.Host.Database.Items[4300]) && pending.BeforeSale != null &&
                w.Gone(4300) && DurableMoney(w.Host, w.LeaderId) == bystander,
                "a rejected credit from outside protected ownership cannot undo the legitimate seller's provisional removal");
            w.Pay(w.Follower, 2, 5, 4300);
            Assert(pending.BeforeSale == null && DurableMoney(w.Host, buyer) == balance + 3, "legitimate sale still commits");
        }, h => Assert(DurableMoney(h, buyer) == balance + 3 && h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
            "the correct wallet legs replay"));
    }

    private static void TestTradeOwnershipMutationFence(string root)
    {
        Guid buyer = Guid.Empty, recipient = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "trade-ownership-fence", w =>
        {
            buyer = w.FollowerId;
            recipient = w.LeaderId;
            balance = DurableMoney(w.Host, buyer);
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            var pending = w.Host.Database.Items[4300];
            Assert(pending.OwnerPlayerId == buyer && pending.UnpaidPurchase, "marked buyer");
            int attempts = 0;
            using (w.Host.Events.Subscribe<CrewActionValidatingEvent>(ev =>
            {
                if (ev.ActionKind == (byte)CrewActionKind.SetItemAccess && ev.PlayerId == buyer) attempts++;
            }))
            {
                void Give()
                {
                    w.Follower.Send(new CrewActionRequestMsg { Action = CrewActionKind.SetItemAccess,
                        TargetItemId = 4300, CurrencyRegion = (byte)ItemAccessMode.Personal, TargetPlayerId = recipient });
                }
                ulong head = w.Host.Database.LastOperationId;
                Give();
                w.Wait(() => attempts == 1);
                Assert(pending.UnpaidPurchase && pending.OwnerPlayerId == buyer && w.Host.Database.LastOperationId == head,
                    "an actual ownership request cannot publish a WAL mutation before the buyer's settlement");
                w.Pay(w.Follower, 1, -2, 4300);
                Give();
                w.Wait(() => attempts == 2 && pending.OwnerPlayerId == recipient);
                Assert(!pending.UnpaidPurchase && pending.Placement != ItemPlacementKind.Tombstone,
                    "normal ownership transfer remains available immediately after debit");
                w.Checkpoint();
            }
        }, h => Assert(DurableMoney(h, buyer) == balance - 2 && h.Database.Items[4300].OwnerPlayerId == recipient,
            "the paid purchase and following transfer both survive reopening"));
    }

    private static void TestTradePluginOwnershipMutationFence(string root)
    {
        Guid buyer = Guid.Empty, recipient = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "trade-plugin-ownership-fence", w =>
        {
            buyer = w.FollowerId;
            recipient = w.LeaderId;
            balance = DurableMoney(w.Host, buyer);
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Spawn(4301, w.Follower, purchased: true, trade: true);
            var pending = w.Host.Database.Items[4300];
            ulong head = w.Host.Database.LastOperationId;
            bool owner = w.Host.ItemService.SetItemOwner(4300, recipient, Guid.Empty, ItemAccessMode.Personal, out _);
            bool despawn = w.Host.ItemService.DespawnItem(4301, out _);
            Assert(!owner && !despawn && pending.OwnerPlayerId == buyer && pending.UnpaidPurchase &&
                !w.Gone(4301) && w.Host.Database.LastOperationId == head,
                $"durable plugin mutations cannot consume or reassign a pending purchase (owner={owner}, despawn={despawn})");
            w.Pay(w.Follower, 1, -4, 4300, 4301);
            Assert(w.Host.ItemService.SetItemOwner(4300, recipient, Guid.Empty, ItemAccessMode.Personal, out _) &&
                w.Host.ItemService.DespawnItem(4301, out _) && w.Gone(4301),
                "ordinary paid sources remain supported by existing plugin API");
        }, h => Assert(DurableMoney(h, buyer) == balance - 4 && h.Database.Items[4300].OwnerPlayerId == recipient &&
            h.Database.Items[4301].Placement == ItemPlacementKind.Tombstone, "normal WAL mutation and replay remain valid"));
    }
    private static void TestTradeRetirementReentrancy(string root)
    {
        Guid buyer = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "trade-retirement-reentrant", w =>
        {
            buyer = w.FollowerId;
            balance = DurableMoney(w.Host, buyer);
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Remove(4300, trade: true);
            var pending = w.Host.Database.Items[4300];
            Assert(pending.UnpaidPurchase && pending.BeforeSale != null, "crossed purchase/sale legs");
            var sweep = typeof(WorldServerHost).GetMethod("SweepExpiredTradeEvidence",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            bool hookRan = false;
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind != (ushort)WalOpKind.WalletDelta || hookRan) return;
                hookRan = true;
                // Simulate expiration during a nested callback. The buy was admitted
                // before this clock cut; the reciprocal sale must not replace its row.
                sweep.Invoke(w.Host, new object[] { DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 31000 });
            }))
            {
                w.SendTrade(w.Follower, 1, -2, 4300);
                w.Wait(() => w.Follower.ReceivedWallets.Any(wallet => wallet.AckSeq == 1));
            }
            Assert(hookRan && ReferenceEquals(pending, w.Host.Database.Items[4300]) &&
                !pending.UnpaidPurchase && pending.BeforeSale != null && DurableMoney(w.Host, buyer) == balance - 2,
                "expiry did not replace the identity while its reciprocal buy evidence was busy");
            w.Pay(w.Follower, 2, 5, 4300);
            Assert(pending.BeforeSale == null && DurableMoney(w.Host, buyer) == balance + 3, "the later sale settles once");
        }, h => Assert(DurableMoney(h, buyer) == balance + 3 && h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
            "both exact legs replay"));
    }

    private static void TestGuestCrewSaleAfterReconnect(string root)
    {
        Guid captain = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "guest-sale-reconnect", w =>
        {
            captain = w.FollowerId;
            balance = DurableMoney(w.Host, captain);
            var first = w.Follower;
            var leader = w.Leader;
            void Enable(TestUdpClient client)
            {
                Assert(w.Host.Sessions.TryGetByNetId(client.AssignedNetId, out var session),"sale session");
                session.EffectiveModApis = new[] { new NegotiatedModApiEntry {
                    ModId = VirtualCrewPayrollWire.Mod, NegotiatedFlags = VirtualCrewPayrollWire.Flag | VirtualCrewPayrollWire.GuestSaleFlag } };
            }
            TradePurchaseMsg Order() => new TradePurchaseMsg
            {
                World = TradeWorldIdentity.DeriveDedicated(w.Host.Database.WorldId,w.Host.Database.WorldEpoch),
                Trade = Guid.NewGuid(), BetterTradeBook = true,
                Sales = new[] { new TradeSaleLine { Instance = 4300, Prefab = 55 } },
                PersonalWallet = new[] {10,0,0,0}
            }.ForWalletBackedSale(new uint[]{4300});
            Enable(first);
            w.Spawn(4300, first, purchased:true);
            uint beforeRevision = w.Host.Database.Items[4300].LifecycleRevision;
            uint bubbleId = leader.BubbleId, epoch = leader.BubbleEpoch;
            first.Send(Order());
            w.Wait(()=>leader.StampedEnvelopes.Any(e=>e.InnerMsgType==MsgType.TradePurchase));

            // The seller leaves before the simulator removed this crate. The
            // original request never completed, and the same captain returns.
            first.Net.Stop();
            PumpUntilAll(()=>w.Host.PlayingCount==1,5000,w.Host,leader);
            using var returning = new TestUdpClient(first.Identity);
            JoinReturningClient(w.Host, ((LiteNetLibWorldTransport)w.Host.TransportInternal).BoundPort,
                w.Host.Config, returning, "Returning captain", leader);
            PumpUntilAll(()=>w.Host.PlayingCount==2 && returning.BubbleId==bubbleId,5000,w.Host,leader,returning);
            Assert(leader.BubbleId==bubbleId && leader.BubbleEpoch==epoch && leader.LeaderNetId==leader.AssignedNetId,
                "fixture must retain the original leader and epoch");
            Assert(w.Host.Database.Items[4300].LifecycleRevision==beforeRevision && !w.Gone(4300),
                "sale did not despawn before disconnect");
            w.Attach(w.Host,leader,returning);
            Assert(w.FollowerId==captain,"returning player must be the same captain");
            Enable(returning);
            int relays = leader.StampedEnvelopes.Count(e=>e.InnerMsgType==MsgType.TradePurchase);
            var retry = Order();
            returning.Send(retry);
            w.Wait(()=>leader.StampedEnvelopes.Count(e=>e.InnerMsgType==MsgType.TradePurchase)>relays ||
                returning.ReceivedAll.OfType<TradeSaleReceiptMsg>().Any(r=>r.Sale==retry.Trade && r.CargoStatus==CargoTradeReceipt.Rejected));
            Assert(leader.StampedEnvelopes.Count(e=>e.InnerMsgType==MsgType.TradePurchase)==relays+1,
                "abandoned sale still blocks a normal order after rejoin");
            w.Remove(4300);
            returning.Send(new WalletDeltaMsg { Seq=1, Delta=new[]{10,0,0,0}, Sale=true,
                TradeId=retry.Trade, TradeItems=new uint[]{4300} });
            w.Wait(()=>returning.ReceivedWallets.Any(s=>s.AckSeq==1));
            Assert(DurableMoney(w.Host,captain)==balance+10,"returning captain's sale is credited");
        }, h=>Assert(h.Database.Items[4300].Placement==ItemPlacementKind.Tombstone &&
            DurableMoney(h,captain)==balance+10,"returning captain's sale survives restart"));
    }

    private static void TestGuestCrewSaleCheckpoint(string root)
    {
        Guid captain = Guid.Empty;
        int balance = 0;
        foreach (int outcome in new[] { 0, 1, 2, 3, 4, 5, 6 })
        {
            bool paid = outcome == 1 || outcome == 5, qualified = outcome != 3 && outcome != 6, cancelled = outcome == 4;
            CrashDurabilityWorld(root, "guest-crew-sale-" + outcome, w =>
            {
                captain = w.FollowerId;
                balance = DurableMoney(w.Host, captain);
                Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "guest seller session");
                session.EffectiveModApis = qualified ? new[] { new NegotiatedModApiEntry {
                    ModId = VirtualCrewPayrollWire.Mod, NegotiatedFlags = VirtualCrewPayrollWire.Flag | VirtualCrewPayrollWire.GuestSaleFlag } } :
                    Array.Empty<NegotiatedModApiEntry>();
                w.Spawn(4300, w.Follower, purchased:true);
                var order = new TradePurchaseMsg
                {
                    World = TradeWorldIdentity.DeriveDedicated(w.Host.Database.WorldId, w.Host.Database.WorldEpoch),
                    Trade = Guid.NewGuid(), BetterTradeBook = true,
                    Sales = new[] { new TradeSaleLine { Instance = 4300, Prefab = 55 } },
                    PersonalWallet = new[] { 10, 0, 0, 0 }
                };
                // The actual relay must strip the new marker, so the legacy leader receives
                // ordinary bytes exactly as it did for an unmarked batch.
                var oldPayload = new LiteNetLib.Utils.NetDataWriter();
                order.Serialize(oldPayload);
                if (qualified)
                {
                    if (outcome == 0)
                    {
                        // An old listing for a missing crate gets an ordinary terminal
                        // refusal, without poisoning the next independent sale.
                        var gone = order.ForWalletBackedSale(new uint[] { 4301 });
                        gone.Trade = Guid.NewGuid(); w.Follower.Send(gone);
                        w.Wait(()=>w.Follower.ReceivedAll.OfType<TradeSaleReceiptMsg>().Any(r=>r.World==gone.World &&
                            r.Sale==gone.Trade && r.CargoStatus==CargoTradeReceipt.Rejected));
                        Assert(w.Follower.ReceivedChannelMessages.Any(p=>p.Type==MsgType.TradeSaleReceipt &&
                            p.Channel==PeerExt.ChannelFor(MsgType.TradeSaleReceipt)),"refusal used a different channel than normal receipts");
                        Assert(!w.Leader.StampedEnvelopes.Any(e=>e.InnerMsgType==MsgType.TradePurchase),"missing crate forwarded");
                    }
                    // A resale before its purchase grant arrived may still have the
                    // native author in the journal. Only its final ID goes to the leader.
                    order.Sales[0].Author = Guid.NewGuid(); order.Sales[0].Instance = 0;
                    order = order.ForWalletBackedSale(new uint[] { 4300 });
                }
                w.Follower.Send(order);
                w.Wait(()=>w.Leader.StampedEnvelopes.Any(e=>e.InnerMsgType==MsgType.TradePurchase));
                var relayed = w.Leader.StampedEnvelopes.First(e=>e.InnerMsgType==MsgType.TradePurchase);
                Assert(relayed.InnerPayload.SequenceEqual(oldPayload.CopyData()), "legacy simulator received a changed trade format");
                if (cancelled)
                {
                    w.Leader.Send(new TradeSaleReceiptMsg { World=order.World, Sale=order.Trade, CargoStatus=CargoTradeReceipt.Rejected });
                    w.Wait(()=>w.Follower.StampedEnvelopes.Any(e=>e.InnerMsgType==MsgType.TradeSaleReceipt) ||
                        w.Follower.ReceivedAll.OfType<TradeSaleReceiptMsg>().Any(r=>r.Sale==order.Trade));
                }
                w.Remove(4300); // after a cancellation this is an unrelated ordinary despawn
                w.Checkpoint();
                if(outcome == 5 || outcome == 6)
                {
                    // Advance only the managed settlement clock, not the live server process.
                    long delayed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 31000;
                    var payment = new WalletDeltaMsg { Seq=1, Delta=new[]{10,0,0,0}, Sale=true,
                        TradeId=order.Trade, TradeItems=new uint[]{4300} };
                    bool terminal = w.Host.TryCompleteTrade(session,payment,delayed,out bool confirmed,out _);
                    if(qualified)
                    {
                        Assert(terminal && confirmed,"same-session guest sale lost its exact evidence before delayed payment");
                        Assert(w.Host.TryCompleteTrade(session,payment,delayed,out confirmed,out _) && confirmed &&
                            DurableMoney(w.Host,captain)==balance+10,"late payment counted twice or was lost");
                    }
                    else Assert(!terminal && !confirmed && DurableMoney(w.Host,captain)==balance,
                        "ordinary sale without negotiated context changed its 30 second lifetime");
                }
                else if(paid)
                {
                    var payment = new WalletDeltaMsg { Seq = 1, Delta = new[] { 10, 0, 0, 0 }, Sale = true,
                        TradeId = order.Trade, TradeItems = new uint[] { 4300 } };
                    w.Follower.Send(payment);
                    w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==1));
                    int replies = w.Follower.ReceivedWallets.Count(s=>s.AckSeq==1);
                    w.Follower.Send(payment);
                    w.Wait(()=>w.Follower.ReceivedWallets.Count(s=>s.AckSeq==1)>replies);
                    Assert(DurableMoney(w.Host,captain)==balance+10,"repeated confirmation did not credit again");
                }
                else if (outcome == 2)
                {
                    using(w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                    {
                        if (ev.OpKind == (ushort)WalOpKind.WalletDelta) ev.Verdict=PluginHookVerdict.Deny("ordinary policy refused payment");
                    }))
                    {
                        w.Follower.Send(new WalletDeltaMsg { Seq = 1, Delta = new[] { 10, 0, 0, 0 }, Sale = true,
                            TradeId = order.Trade, TradeItems = new uint[] { 4300 } });
                        w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==1));
                    }
                }
            }, h =>
            {
                Assert(DurableMoney(h,captain)==balance+(paid?10:0), "sale proceeds must be durable exactly once");
                Assert((h.Database.Items[4300].Placement==ItemPlacementKind.Tombstone)==(paid || !qualified || cancelled),
                    "an unconfirmed guest sale must restore its item after restart");
            },reopen:true);
        }
    }

    private static void TestNativeCrewBookReceipts(string root)
    {
        Guid captain=Guid.Empty,confirmed=Guid.Empty,denied=Guid.Empty;int start=0;
        CrashDurabilityWorld(root,"crew-book-receipts",w=>{
            captain=w.FollowerId;start=DurableMoney(w.Host,captain);
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId,out var session),"captain session");
            session.EffectiveModApis=new[]{new NegotiatedModApiEntry{ModId=VirtualCrewPayrollWire.Mod,NegotiatedFlags=VirtualCrewPayrollWire.Flag}};
            w.Spawn(4300,w.Follower,purchased:true,trade:true);
            var paid=w.SendTrade(w.Follower,1,-2,4300);confirmed=paid.TradeId;
            w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==1) &&
                w.Follower.ReceivedReceipts.Any(r=>r.ClientRequestGuid==confirmed));
            var proof=w.Follower.ReceivedReceipts.Single(r=>r.ClientRequestGuid==confirmed);
            Assert(proof.OperationId!=0 && proof.Status==(byte)OperationReceiptStatus.DuplicateCached &&
                DurableMoney(w.Host,captain)==start-2, "balance backed by an actual committed ledger row");
            Assert(!w.Leader.ReceivedReceipts.Any(r=>r.ClientRequestGuid==confirmed),"receipt crossed owner");
            // The next ordinary purchase is declined because the captain has
            // insufficient funds; the existing balance and ledger remain authoritative.
            w.Spawn(4301,w.Follower,purchased:true,trade:true);
            int price=DurableMoney(w.Host,captain)+1;
            var bad=w.SendTrade(w.Follower,2,-price,4301);denied=bad.TradeId;
            w.Wait(()=>w.Follower.ReceivedWallets.Any(s=>s.AckSeq==2));
            Assert(!w.Follower.ReceivedReceipts.Any(r=>r.ClientRequestGuid==denied)&&DurableMoney(w.Host,captain)==start-2,
                "a refused payment received its own positive proof");
        },h=>{
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.TryGetExternalCachedReceipt(captain,confirmed,now,out _,out ushort kind)&&kind==(ushort)WalOpKind.WalletDelta &&
                !h.Economy.TryGetExternalCachedReceipt(captain,denied,now,out _) &&
                DurableMoney(h,captain)==start-2,"proof did not survive replay or false receipt was persisted");
        });
    }

    private static void TestCheckpointBetweenTradeLegs(string root)
    {
        Guid actor = Guid.Empty;
        int balance = 0;
        CrashDurabilityWorld(root, "checkpoint-between-trade-legs", w =>
        {
            actor = w.FollowerId;
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Pay(w.Follower, 1, -2, 4300);
            w.Spawn(4301, w.Follower, purchased: true);
            w.Checkpoint();
            balance = DurableMoney(w.Host, actor);
            w.Remove(4300, trade: true);
            w.Remove(4301);
            w.Spawn(4302, w.Follower, purchased: true, trade: true);
            w.Spawn(4303, w.Follower, purchased: true);
            w.Spawn(4304, w.Follower, beltSlot: 2, trade: true);
            w.Checkpoint();
            Assert(w.Gone(4300) && w.Has(4302), "checkpoint leaves the live projection intact");
        }, h =>
        {
            Assert(DurableMoney(h, actor) == balance &&
                h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck &&
                !h.Database.Items.ContainsKey(4302), "checkpoint must preserve unpaid sale and omit unpaid purchase");
            Assert(!h.Database.Items.ContainsKey(4304) && h.Database.Players[actor].BeltItemIds[2] == 0,
                "a pending purchase cannot leave a dangling belt slot");
            Assert(h.Database.Items[4301].Placement == ItemPlacementKind.Tombstone &&
                h.Database.Items[4303].Placement == ItemPlacementKind.VesselDeck, "independent changes survive checkpoint");
        }, reopen: true);
    }

    private static void TestTradeRevisionConflict(string root)
    {
        Guid player = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, "trade-revision", w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Spawn(4300, w.Follower);
            w.Checkpoint();
            w.Remove(4300, trade: true);
            var row = w.Host.Database.Items[4300];
            uint revision = row.LifecycleRevision;
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "seller");
            WalletDeltaMsg message;
            using (w.Host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind == (ushort)WalOpKind.WalletDelta) row.LifecycleRevision++;
            }))
            {
                message = w.SendTrade(w.Follower, 1, 5, 4300);
                w.Wait(() => session.LastWalletDeltaSeq == 1);
            }
            Assert(row.LifecycleRevision == revision + 1 && DurableMoney(w.Host, player) == before,
                "nested revision change rejects the trade");
            row.LifecycleRevision = revision;
            message.Seq = 2;
            w.Follower.Send(message);
            w.Wait(() => session.LastWalletDeltaSeq == 2);
            Assert(DurableMoney(w.Host, player) == before, "retry cannot reverse an acknowledged rejection");
            w.Checkpoint();
        }, h => Assert(DurableMoney(h, player) == before &&
            h.Database.Items[4300].Placement == ItemPlacementKind.VesselDeck, "rejected trade has no WAL effects"));
    }

    private static void TestGroupedTrade(string root, bool complete)
    {
        Guid player = Guid.Empty;
        WalletDeltaMsg trade = null;
        int before = 0;
        CrashDurabilityWorld(root, "group-trade-" + complete, w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Spawn(4300, w.Follower, purchased: true);
            w.Spawn(4301, w.Follower, purchased: true);
            w.Checkpoint();
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "seller");
            trade = w.SendTrade(w.Follower, 1, 7, 4300, 4301);
            trade.Seq = 2;
            w.Follower.Send(trade);
            w.Follower.Send(new WalletDeltaMsg { Seq = 3, Delta = new[] { -1, 0, 0, 0 } });
            w.Wait(() => session.LastQueuedWalletSeq == 3);
            w.Checkpoint();
            w.Remove(4300, trade: true);
            w.Checkpoint();
            Assert(session.LastWalletDeltaSeq == 0 && DurableMoney(w.Host, player) == before,
                "partial sale blocks duplicate and later ordinary debit");
            if (!complete) return;
            w.Remove(4301, trade: true);
            w.Wait(() => session.LastWalletDeltaSeq == 3);
            Assert(DurableMoney(w.Host, player) == before + 6, "group credited once");
        }, h =>
        {
            foreach (uint id in new uint[] { 4300, 4301 })
                Assert((h.Database.Items[id].Placement == ItemPlacementKind.Tombstone) == complete,
                    "group recovered atomically");
            Assert(DurableMoney(h, player) == before + (complete ? 6 : 0), "group balance");
            ulong cut = h.Database.LastOperationId;
            var fresh = new WorldClientSession { PlayerId = player };
            bool resolved = h.TryCompleteTrade(fresh, trade, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool applied, out _);
            Assert(resolved == complete && applied == complete && h.Database.LastOperationId == cut &&
                DurableMoney(h, player) == before + (complete ? 6 : 0), "only committed keys survive restart");
        }, reopen: true);
    }

    private static void TestImmediateResale(string root)
    {
        Guid player = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, "immediate-resale", w =>
        {
            player = w.FollowerId;
            before = DurableMoney(w.Host, player);
            w.Checkpoint();
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Remove(4300, trade: true);
            w.Checkpoint();
            w.SendTrade(w.Follower, 1, -2, 4300);
            w.Wait(() => DurableMoney(w.Host, player) == before - 2);
            w.Checkpoint();
            w.SendTrade(w.Follower, 2, 5, 4300);
            Assert(w.Host.Sessions.TryGetByNetId(w.Follower.AssignedNetId, out var session), "buyer");
            w.Wait(() => session.LastWalletDeltaSeq == 2);
            Assert(DurableMoney(w.Host, player) == before + 3, "resale must retain purchase debit");
        }, h => Assert(DurableMoney(h, player) == before + 3 &&
            h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone, "resale replay"), reopen: true);
    }

    private static void TestResaleBeforeBuyerPayment(string root, bool paid)
    {
        Guid buyer = Guid.Empty, seller = Guid.Empty;
        int buyerBefore = 0, sellerBefore = 0;
        CrashDurabilityWorld(root, "resale-before-payment-" + paid, w =>
        {
            buyer = w.FollowerId;
            seller = w.LeaderId;
            buyerBefore = DurableMoney(w.Host, buyer);
            sellerBefore = DurableMoney(w.Host, seller);
            w.Checkpoint();
            w.Spawn(4300, w.Follower, purchased: true, trade: true);
            w.Remove(4300, trade: true);
            Assert(w.Host.Sessions.TryGetByNetId(w.Leader.AssignedNetId, out var session), "seller session");
            w.SendTrade(w.Leader, 1, 5, 4300);
            w.Wait(() => session.LastQueuedWalletSeq == 1);
            Assert(session.LastWalletDeltaSeq == 0 && DurableMoney(w.Host, seller) == sellerBefore,
                "a second player cannot receive sale proceeds before the purchase commits");
            w.Checkpoint();
            if (!paid) return;
            w.Pay(w.Follower, 1, -2, 4300);
            w.Wait(() => session.LastWalletDeltaSeq == 1);
        }, h =>
        {
            Assert(DurableMoney(h, buyer) == buyerBefore - (paid ? 2 : 0) &&
                DurableMoney(h, seller) == sellerBefore + (paid ? 5 : 0), "both wallets recover in purchase order");
            Assert(paid ? h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone :
                !h.Database.Items.ContainsKey(4300), "no resale of an unpaid item after restart");
        }, reopen: true, ownershipPolicy: ItemOwnershipPolicy.Open);
    }

    private static void TestIndependentRemoval(string root, bool owned, int order)
    {
        Guid seller = Guid.Empty;
        int before = 0;
        CrashDurabilityWorld(root, $"independent-sale-{owned}-{order}", w =>
        {
            seller = w.FollowerId;
            w.Spawn(4300, w.Follower, purchased: owned);
            w.Spawn(4307, w.Leader, purchased: owned);
            if (owned)
                Assert(w.Host.Database.Items[4300].OwnerPlayerId == seller &&
                    w.Host.Database.Items[4307].OwnerPlayerId == w.LeaderId, "different owners");
            before = DurableMoney(w.Host, seller);
            w.Checkpoint();
            if (order == 1) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Remove(4307); // ingredient consumed locally, not sold
            Assert(DurableMoney(w.Host, seller) == before, "unrelated consumption cannot release payment");
            if (order != 0) w.Remove(4300);
            if (order == 2) w.SendTrade(w.Follower, 1, 5, 4300);
            if (order != 0) w.Wait(() => DurableMoney(w.Host, seller) == before + 5);
        }, h =>
        {
            Assert(h.Database.Items[4307].Placement == ItemPlacementKind.VesselDeck,
                $"sale must not journal unrelated consumption (owned={owned}, order={order})");
            Assert((h.Database.Items[4300].Placement == ItemPlacementKind.Tombstone) == (order != 0) &&
                DurableMoney(h, seller) == before + (order == 0 ? 0 : 5), "exact payment and sold item");
        }, reopen: true);
    }

    private sealed class DurabilityWorld
    {
        internal WorldServerHost Host;
        internal TestUdpClient Leader, Follower;
        internal Guid LeaderId, FollowerId;
        internal ushort Boat;
        private TestUdpClient[] _clients;

        internal void Attach(WorldServerHost host, TestUdpClient a, TestUdpClient b)
        {
            Host = host;
            _clients = new[] { a, b };
            ActiveBubble bubble = host.Clusterer.CurrentBubbles.Values.Single();
            Leader = a.AssignedNetId == bubble.LeaderNetId ? a : b;
            Follower = Leader == a ? b : a;
            Boat = bubble.SimulatedBoatIndices.First();
            Assert(host.Sessions.TryGetByNetId(Follower.AssignedNetId, out var follower), "follower session");
            Assert(host.Sessions.TryGetByNetId(Leader.AssignedNetId, out var leader), "leader session");
            FollowerId = follower.PlayerId;
            LeaderId = leader.PlayerId;
        }

        internal void Wait(Func<bool> done) => PumpUntilAll(done, 5000, Host, _clients[0], _clients[1]);
        internal bool Has(int id) => Host.Database.Items.ContainsKey((uint)id);
        internal bool Gone(int id) => Host.Database.Items[(uint)id].Placement == ItemPlacementKind.Tombstone;

        internal void Spawn(int id, TestUdpClient author, bool purchased = false, int crate = 0, float amount = 1, int beltSlot = -1, bool trade = false, int cargoPort = -1)
        {
            Leader.Send(new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = cargoPort >= 0 ? CoordFrame.World : CoordFrame.Boat, BoatIndex = cargoPort >= 0 ? ushort.MaxValue : Boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = amount, CrateId = crate, Purchased = purchased, WalletTrade = trade,
                InventorySlot = beltSlot, CargoPort = cargoPort, HolderNetId = beltSlot < 0 ? 0u : author.AssignedNetId,
                AuthorRequester = author == Leader ? 0u : author.AssignedNetId, AuthorRequestId = author == Leader ? 0u : (uint)id
            });
            Wait(() => Has(id));
        }

        internal void Remove(int id, bool trade = false)
        {
            Leader.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id, WalletTrade = trade });
            Wait(() => Gone(id));
        }

        internal WalletDeltaMsg SendTrade(TestUdpClient client, uint seq, int amount, params uint[] ids)
        {
            var message = new WalletDeltaMsg
            {
                Seq = seq, Delta = new[] { amount, 0, 0, 0 }, Sale = amount > 0,
                TradeId = Guid.NewGuid(), TradeItems = ids
            };
            client.Send(message);
            return message;
        }

        internal void Pay(TestUdpClient client, uint seq, int amount, params uint[] ids)
        {
            Guid player = client == Leader ? LeaderId : FollowerId;
            int before = DurableMoney(Host, player);
            SendTrade(client, seq, amount, ids);
            Wait(() => DurableMoney(Host, player) == before + amount);
        }

        internal void Checkpoint()
        {
            Assert(Host.TryBeginPeriodicCheckpoint(), "checkpoint starts");
            Host.Storage.CompletePeriodicCheckpoint();
        }
    }

    private static int DurableMoney(WorldServerHost host, Guid player) =>
        host.Economy.ResolveActiveWallet(host.Database.Players[player], out _)[0];

    // Plays until the server dies, then opens the same world again.
    private static void CrashDurabilityWorld(string root, string name, Action<DurabilityWorld> play,
        Action<WorldServerHost> check, bool reopen = false, ItemOwnershipPolicy ownershipPolicy = ItemOwnershipPolicy.CoopProtected, bool sharedWallet = false)
    {
        var cfg = new ServerConfig
        {
            WorldId = name, Port = 0, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600,
            CrewMode = sharedWallet ? ServerConfig.CrewModeSingleCrew : ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
            ItemOwnershipPolicy = ownershipPolicy
        };
        var dir = Path.Combine(root, name);
        SpawnSelectMsg Pick(SpawnOptionsMsg menu)
        {
            var o = menu.Options.First(x => x.Kind == 0 && x.Region == 0);
            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = o.Region, VesselId = o.VesselId };
        }
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(wire.Start("127.0.0.1", 0, 16), "UDP bind");
            int port = wire.BoundPort;
            using var host = new WorldServerHost(dir, wire, cfg);
            using var a = new TestUdpClient();
            using var b = new TestUdpClient();
            JoinInteractiveClient(host, port, cfg, a, "Alpha", Pick);
            JoinInteractiveClient(host, port, cfg, b, "Bravo", Pick, a);
            PumpUntilAll(() => host.PlayingCount == 2, 5000, host, a, b);
            var world = new DurabilityWorld();
            world.Attach(host, a, b);
            play(world);
            host.SimulateCrashDispose();
        }
        using (var reload = new WorldServerHost(dir, new NullTransport(), cfg))
            check(reload);
        if (reopen)
        {
            using var next = new WorldServerHost(dir, new NullTransport(), cfg);
            check(next);
        }
    }

    private static void TestBeltReplacement(string root)
    {
        Guid buyer = Guid.Empty;
        void Check(WorldServerHost host)
        {
            var db = host.Database;
            var items = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(buyer, 0)).Items;
            bool Occupies(ItemRecord i) => i.Placement == ItemPlacementKind.PlayerBelt &&
                i.HolderPlayerId == buyer && i.SlotKey == 2;
            Assert(db.Players[buyer].BeltItemIds[2] == 4302 && db.Items.Values.Single(Occupies).ItemId == 4302 &&
                items.Single(Occupies).ItemId == 4302, "one consistent belt occupant in storage and bootstrap");
            var old = db.Items[4301];
            Assert(old.HolderPlayerId == Guid.Empty &&
                (old.Placement == ItemPlacementKind.VesselDeck || old.Placement == ItemPlacementKind.WorldShore) &&
                items.Single(i => i.ItemId == 4301).Placement == old.Placement, "previous item survives off the belt");
        }
        CrashDurabilityWorld(root, "belt-replace", w =>
        {
            buyer = w.FollowerId;
            w.Spawn(4301, w.Follower, beltSlot: 2);
            w.Pay(w.Follower, 1, -1, 4301);
            w.Checkpoint();
            void Move(uint revision, uint holder, ItemPlacementKind placement)
            {
                w.Leader.Send(new ItemStateMsg
                {
                    InstanceId = 4301, PrefabIndex = 55, Revision = revision, HolderNetId = holder,
                    Requester = w.Follower.AssignedNetId, RequestId = 4303 + revision,
                    Frame = CoordFrame.Boat, BoatIndex = w.Boat, Pos = new Vector3(1, 2, 0),
                    Rot = Quaternion.identity, InventorySlot = -1, Sold = true, Health = 81, Amount = 1, Tick = 100
                });
                w.Wait(() => w.Host.Database.Items[4301].Placement == placement);
            }
            w.Host.Database.Items[4301].IsSold = false; // imported unsold, then bought in the session
            Move(2, w.Follower.AssignedNetId, ItemPlacementKind.PlayerHand);
            Assert(w.Host.Database.Items[4301].IsSold, "a bought item is unsold again after a rejoin");
            Move(3, 0, ItemPlacementKind.VesselDeck);
            w.Spawn(4302, w.Follower, beltSlot: 2);
            w.Pay(w.Follower, 2, -1, 4302);
            Check(w.Host);
        }, Check, reopen: true);
    }

    private static void CheckWalletSwitch(WorldServerHost host, Guid actor, Func<bool> tryTrade)
    {
        var player = host.Database.Players[actor];
        var crew = host.Database.Crews[player.CrewId];
        bool wasTeam = crew.IsExplicitTeam, wasShared = crew.UseSharedTreasury;
        int personal = player.Currencies[3], treasury = crew.Treasury[3];
        ulong before = host.Database.LastOperationId;
        bool switched = false;
        try
        {
            // Both accounts can cover the price. Only the identity of the account changes.
            crew.Treasury[3] = personal;
            using var hook = host.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (ev.OpKind != (ushort)WalOpKind.BoatPurchase) return;
                crew.IsExplicitTeam = crew.UseSharedTreasury = true;
                switched = host.Economy.ResolveActiveWallet(player, out _) == crew.Treasury;
            });
            Assert(!tryTrade() && switched && host.Database.LastOperationId == before &&
                player.Currencies[3] == personal && crew.Treasury[3] == personal,
                "changing from a personal wallet to the treasury must cancel the trade before WAL");
        }
        finally
        {
            crew.Treasury[3] = treasury;
            crew.IsExplicitTeam = wasTeam;
            crew.UseSharedTreasury = wasShared;
        }
    }

    private static void TestSoldClonePaint(string root, bool checkpointWhileVacant = false)
    {
        Guid sold = Guid.Empty, kept = Guid.Empty, stored = Guid.Empty, replacement = Guid.Empty;
        string soldSail = null, keptSail = null, storedSail = null;
        string Prefix(Guid id) => "vessel:" + id.ToString("N");
        string[] Parts = { " hull", " cabin", " trim" };
        void Check(WorldServerHost host)
        {
            var paint = host.ModCompat.BuildBaselineMessages(ModFeatures.BoatColors)
                .Select(x => x.Message).OfType<BoatColorStateMsg>().ToDictionary(x => x.Key);
            Assert(!host.Database.Vessels.ContainsKey(sold) && host.Database.Vessels.ContainsKey(kept),
                "only the sold clone should be gone");
            Assert(host.Database.Vessels[stored].IsStored, "stored hull must not be deleted");
            if (replacement != Guid.Empty) Assert(host.Database.Vessels[replacement].BoatIndex == 10030, "replacement used the sold slot");
            foreach (string part in Parts)
            {
                Assert(!paint.ContainsKey(Prefix(sold) + part), "sold clone's color survives: " + part);
                Assert(paint[Prefix(kept) + part].G == 1, "same-model survivor must keep its own color");
                Assert(paint[Prefix(stored) + part].B == 1, "stored hull must retain color for restoration");
            }
            Assert(paint["BOAT dhow small (10) hull"].R == 0.25f, "stock paint must be untouched");
            using var sidecar = new BinaryReader(new MemoryStream(
                host.Database.Sidecars[ServerModCompatCoordinator.SidecarBoatColors]));
            sidecar.ReadUInt32();
            var persisted = new HashSet<string>();
            int count = sidecar.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                persisted.Add(sidecar.ReadString());
                for (int c = 0; c < 4; c++) sidecar.ReadSingle();
            }
            Assert(persisted.SetEquals(paint.Keys), "the persisted paint sidecar must match the baseline");
            var sails = host.ModCompat.BuildBaselineMessages(ModFeatures.SailCustomization | ModFeatures.SailDamage)
                .Select(x => x.Message).ToArray();
            var emblems = sails.OfType<SailPaintMsg>().Where(m => !m.BaselineEnd).Select(m => m.Key).ToArray();
            var damage = sails.OfType<SailDamageMsg>().SelectMany(m => m.Entries).Select(e => e.Key).ToArray();
            Assert(!emblems.Contains(soldSail) && emblems.Contains(keptSail) && emblems.Contains(storedSail), "sale retires only that hull's emblems");
            Assert(!damage.Contains(soldSail) && !damage.Contains(soldSail.Replace(':', '/')) &&
                damage.Contains(keptSail) && damage.Contains(storedSail), "sale retires only that hull's sail damage");
        }
        CrashDurabilityWorld(root, checkpointWhileVacant ? "vacant-sail-checkpoint" : "sold-clone-paint", w =>
        {
            var h = w.Host;
            var seller = w.FollowerId;
            var money = h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _);
            money[3] = 10000;
            var port = WorldPortCatalog.Ports.First();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10030, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var a, out var error), "sold clone purchase: " + error);
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10040, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var b, out error), "kept clone purchase: " + error);
            sold = a.VesselId;
            kept = b.VesselId;
            var starter = h.Database.Vessels.Values.First(v => v.IsStarterVessel &&
                !v.HasLeftStarterHarbour && !v.IsStored && v.OwnerCrewId != Guid.Empty);
            stored = starter.VesselId;
            Assert(h.Economy.StoreIdleStarterVessel(stored, now + 1, out _), "fixture store");
            var sender = new ModCompatSenderContext { SessionId = 1, NetId = 2,
                PlayerId = seller, IsPlaying = true, ModFeatures = ModFeatures.BoatColors };
            void Paint(string key, float r, float g, float blue)
            {
                Assert(h.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = key, R = r, G = g, B = blue, A = 1 },
                    sender, null, null), "fixture paint");
            }
            foreach (string part in Parts)
            {
                Paint(Prefix(sold) + part, 1, 0, 0);
                Paint(Prefix(kept) + part, 0, 1, 0);
                Paint(Prefix(stored) + part, 0, 0, 1);
            }
            Paint("BOAT dhow small (10) hull", 0.25f, 0, 0);
            soldSail = a.BoatIndex + ":0:233:0";
            keptSail = b.BoatIndex + ":0:233:0";
            storedSail = starter.BoatIndex + ":0:233:0";
            sender.IsBubbleLeader = true;
            sender.BubbleId = 1;
            sender.ModFeatures |= ModFeatures.SailCustomization | ModFeatures.SailDamage;
            foreach (string key in new[] { soldSail, keptSail, storedSail })
            {
                Assert(h.ModCompat.HandleModMessage(new SailPaintMsg { Key = key, Paint = "e:sun" }, sender, null, null), "fixture sail emblem");
                Assert(h.ModCompat.HandleModMessage(new SailDamageMsg { Entries = new[] { new SailDamageEntry
                    { Key = key, Values = new[] { 0.5f, 0f, 0f, 0f, 0f, 0f } } } }, sender, null, null), "fixture sail damage");
            }
            // A repair may have been forwarded, but not acknowledged, before the sale.
            var former = new ModCompatSenderContext { SessionId = 3, NetId = 4, IsPlaying = true,
                BubbleId = 1, BubbleEpoch = 1, ModFeatures = sender.ModFeatures };
            SailDamageEntry Row(string key) => new SailDamageEntry { Key = key, Values = new[] { 0.75f, 0f, 0f, 0f, 0f, 0f } };
            h.ModCompat.HandleModMessage(new SailDamageMsg { Entries = new[] { Row(soldSail) } }, former, null, null);
            w.Checkpoint();
            w.Follower.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel,
                TargetBoatIndex = a.BoatIndex, TargetVesselId = sold });
            w.Wait(() => w.Follower.ReceivedLifecycles.Any(m =>
                m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.VesselId == sold && m.Succeeded));
            Assert(!h.ModCompat.HandleModMessage(new BoatColorStateMsg { Key = Prefix(sold) + " hull", R = 1, A = 1 },
                sender, null, null), "late paint cannot recreate the palette of a sold hull");
            Check(h);
            // A crewmate submitted these before the sale; delivery is after the slot is vacant.
            // Other ships' entries in the same sampling tick must still reach observers.
            var peer = new ModCompatSenderContext { SessionId = 2, NetId = 3, IsPlaying = true,
                BubbleId = 1, BubbleEpoch = 1, ModFeatures = sender.ModFeatures };
            sender.BubbleEpoch = 1;
            var peers = new[] { sender, peer, former };
            var wire = new CapturingTransport { CaptureEnvelopePayload = true };
            var gone = Row(soldSail.Replace(':', '/'));
            var sibling = Row(keptSail);
            var locker = Row(storedSail);
            var unknown = Row("10030:legacy:key");
            var liveKeys = new[] { sibling.Key, locker.Key, unknown.Key };
            var batch = new SailDamageMsg { Entries = new[] { gone, sibling, locker, unknown } };
            h.ModCompat.HandleModMessage(new SailPaintMsg { Key = soldSail, Paint = "e:moon" }, peer, wire, peers);
            Assert(wire.Sent.Count == 0, "delayed emblem for a vacant clone slot must not be forwarded");
            Assert(h.ModCompat.HandleModMessage(batch, peer, wire, peers), "mixed repair");
            var envelope = wire.Sent.Select(p => p.Msg).OfType<RelayStampedEnvelopeMsg>().Single();
            var forwarded = new SailDamageMsg();
            forwarded.Deserialize(new LiteNetLib.Utils.NetDataReader(envelope.InnerPayload));
            Assert(forwarded.Entries.Select(e => e.Key).SequenceEqual(liveKeys), "only existing and legacy repairs reach the leader");
            wire.Sent.Clear();
            h.ModCompat.HandleModMessage(new SailDamageMsg { RepairAck = true, Entries = batch.Entries }, sender, wire, peers);
            Assert(wire.Sent.Any(p => p.SessionId == peer.SessionId && p.Msg is SailDamageMsg ack &&
                ack.RepairAck && ack.Entries.Select(e => e.Key).SequenceEqual(liveKeys)), "mixed repair ack keeps its original recipient");
            h.ModCompat.HandleModMessage(batch, sender, null, peers); // publish the actual state after repair
            var latest = h.ModCompat.BuildBaselineMessages(ModFeatures.SailDamage).Select(p => p.Message)
                .OfType<SailDamageMsg>().SelectMany(m => m.Entries).ToDictionary(e => e.Key);
            Assert(!latest.ContainsKey(gone.Key) && liveKeys.All(k => latest[k].Values[0] == 0.75f),
                "a delayed damage batch cannot restore the sold entry or lose a valid sibling, stored or unparsed key");
            Check(h);
            if (checkpointWhileVacant) w.Checkpoint();
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, a.BoatIndex, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now + 2, out var c, out error), "reuse sold clone slot: " + error);
            replacement = c.VesselId;
            Assert(replacement != sold, "new vessel identity");
            Check(h);
            // Once the slot really is occupied again, do not blacklist it. The native
            // key can be identical to one on the old hull.
            wire.Sent.Clear();
            var freshRepair = new[] { Row(soldSail) };
            h.ModCompat.HandleModMessage(new SailDamageMsg { Entries = freshRepair }, peer, wire, peers);
            h.ModCompat.HandleModMessage(new SailDamageMsg { Entries = freshRepair, RepairAck = true }, sender, wire, peers);
            Assert(wire.Sent.Single(p => p.Msg is SailDamageMsg m && m.RepairAck).SessionId == peer.SessionId,
                "old repair on the sold hull must not claim the new sailor's acknowledgement");
            h.ModCompat.HandleModMessage(new SailPaintMsg { Key = soldSail, Paint = "e:star" }, sender, null, null);
            h.ModCompat.HandleModMessage(new SailDamageMsg { Entries = new[] { Row(soldSail) } }, sender, null, null);
            var active = h.ModCompat.BuildBaselineMessages(ModFeatures.SailCustomization | ModFeatures.SailDamage).Select(p => p.Message).ToArray();
            Assert(active.OfType<SailPaintMsg>().Any(m => m.Key == soldSail && m.Paint == "e:star") &&
                active.OfType<SailDamageMsg>().SelectMany(m => m.Entries).Any(e => e.Key == soldSail && e.Values[0] == 0.75f),
                "ordinary updates work for the new hull in the reused slot");
        }, Check, reopen: true);
    }

    private static void TestNestedSale(string root)
    {
        Guid seller = Guid.Empty;
        int expected = 0;
        CrashDurabilityWorld(root, "nested-sale", w =>
        {
            var h = w.Host;
            seller = w.FollowerId;
            var money = h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _);
            money[3] = 2500;
            var port = WorldPortCatalog.Ports.First();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(h.Economy.PurchaseCloneVessel(seller, 10, 10030, 2500, new Vector3(port.X, 0, port.Z),
                Quaternion.identity, now, out var vessel, out var error), "fixture purchase: " + error);
            w.Checkpoint();
            ulong before = h.Database.LastOperationId;
            bool inside = false, nested = false;
            bool Sell(out int refund) => h.Economy.SellCrewVessel(seller, vessel.VesselId, 10030,
                null, null, now + 1, out _, out refund, out _);
            CheckWalletSwitch(h, seller, () => Sell(out _));
            using var hook = h.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
            {
                if (inside || ev.OpKind != (ushort)WalOpKind.BoatPurchase) return;
                inside = true;
                nested = Sell(out expected);
            });
            bool outer = Sell(out int extra);
            Assert(nested && expected > 0 && !outer && extra == 0 && money[3] == expected &&
                h.Database.LastOperationId == before + 1,
                $"one sale only, nested={nested} outer={outer} refund={expected} actual={money[3]}");
        }, h => Assert(!h.Database.VesselByBoatIndex.ContainsKey(10030) &&
            h.Economy.ResolveActiveWallet(h.Database.Players[seller], out _)[3] == expected,
            "only one refund after replay"));
    }

    private static void TestPurchaseAfterPolicy(string root)
    {
        foreach (bool house in new[] { true, false })
        foreach (bool sufficient in new[] { false, true })
        {
            Guid buyer = Guid.Empty;
            void Check(WorldServerHost h)
            {
                var db = h.Database;
                bool owned = house ? db.OwnedHouses.ContainsKey(203) : db.VesselByBoatIndex.ContainsKey(10030);
                Assert(owned == sufficient && h.Economy.ResolveActiveWallet(db.Players[buyer], out _)[3] ==
                    (sufficient ? 0 : 99), "only successful purchases debit the price and transfer property");
            }
            CrashDurabilityWorld(root, "buy-policy-" + house + sufficient, w =>
            {
                var h = w.Host;
                buyer = w.FollowerId;
                h.Economy.ResolveActiveWallet(h.Database.Players[buyer], out _)[3] = sufficient ? 101 : 100;
                w.Checkpoint();
                ulong before = h.Database.LastOperationId;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                bool Buy() => house ? h.Economy.PurchaseExclusiveHouse(buyer, 203, 100, now, out _) :
                    h.Economy.PurchaseCloneVessel(buyer, 10, 10030, 100, new Vector3(130, 0, 180),
                        Quaternion.identity, now, out _, out _);
                CheckWalletSwitch(h, buyer, Buy);
                using var hook = h.Events.Subscribe<EconomyOpValidatingEvent>(ev =>
                {
                    if (ev.OpKind == (ushort)WalOpKind.BoatPurchase) h.EconomyService.AdjustWallet(buyer, 3, -1);
                });
                bool ok = Buy();
                Assert(ok == sufficient && h.Database.LastOperationId == before + (sufficient ? 2UL : 1UL),
                    "the policy debit always commits, the purchase only with sufficient remaining funds");
                Check(h);
            }, Check);
        }
    }

    private static void TestCommittedCartWalBeforeCheckpoint(string root)
    {
        const long now = 1800000000000;
        string dir = Path.Combine(root, "committed-cart");
        var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DurableWorldFeatures.None);
        Guid player = Guid.NewGuid(), depositor = Guid.NewGuid();
        var actor = db.GetOrCreatePlayerWithOptions(player, "Buyer", "", false, true);
        actor.Currencies[0] = 100;
        db.GetOrCreatePlayerWithOptions(depositor, "Guest", "", false, true);
        ItemRecord Row(uint id, ItemAccessMode mode = ItemAccessMode.Public) => new ItemRecord
        {
            ItemId = id, PrefabIndex = 55, Placement = ItemPlacementKind.WorldShore, SceneKey = "inv:101",
            LocalPos = new Vector3(1, 2, 3), LocalRot = Quaternion.identity, AccessMode = mode,
            OwnerPlayerId = mode == ItemAccessMode.Personal ? player : Guid.Empty,
            OwnerCrewId = mode == ItemAccessMode.Crew ? actor.CrewId : Guid.Empty,
            CargoCarrierOwnerPlayerId = mode == ItemAccessMode.Personal ? Guid.Empty : depositor,
        };
        void Check(WorldDatabase state, bool checkpoint = false)
        {
            Assert(state.Items[4300].CargoCarrierOwnerPlayerId == depositor &&
                state.Items[4301].CargoCarrierOwnerPlayerId == depositor, "public and crew cart depositor");
            // CCO1 stores only non-empty IDs. Its legacy Personal migration still runs on checkpoint load.
            Assert(state.Items[4302].CargoCarrierOwnerPlayerId == (checkpoint ? player : Guid.Empty),
                "explicit empty owner overrides inference during WAL replay");
            Assert(state.Items[4303].CargoCarrierOwnerPlayerId == Guid.Empty, "ordinary row has no stale cart owner");
            Assert(state.Items[4304].CargoCarrierOwnerPlayerId == depositor && state.Players[player].Currencies[0] == 98,
                "trade tag 25 still records its depositor and debit");
        }
        using (var cp = new CheckpointWriter(dir))
        {
            cp.AcquireWorldLock();
            cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
            cp.EnsureTemplate();
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            using var wal = new WalJournal(dir);
            wal.OpenAndScan(0, out _);
            wal.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0, () => db.RequiredDurableFeatures);
            var engine = new EconomyEngine(db, wal, new ReceiptCache());
            engine.CommitItem(Row(4300), now);
            engine.CommitItem(Row(4301, ItemAccessMode.Crew), now);
            engine.CommitItem(Row(4302, ItemAccessMode.Personal), now);
            var ordinary = Row(4303);
            ordinary.SceneKey = "";
            engine.CommitItem(ordinary, now);
            var paid = db.Items[4304] = Row(4304);
            Assert(engine.CommitItemTrade(player, new WalletDeltaMsg
            {
                TradeId = Guid.NewGuid(), Delta = new[] { -2 }, TradeItems = new[] { paid.ItemId },
            }, new[] { paid }, new[] { paid }, now, () => true), "cart trade committed");
        } // flushed journal only, no final checkpoint

        string previous = Environment.GetEnvironmentVariable("SAILWIND_CART_BASELINE_DLL");
        if (!string.IsNullOrWhiteSpace(previous))
            CheckPreviousCartReader(Path.GetFullPath(previous), dir);
        var cut = PortableWorldTransfer.ReadSnapshot(dir, new ServerConfig { WorldId = db.WorldId });
        Check(cut.Database);
        Check(db);
        Assert(cut.ThroughOperationId == 5 && cut.Manifest.LastOperationId == 0, "strict transfer recovered all five facts");
        using (var cp = new CheckpointWriter(dir))
        {
            cp.AcquireWorldLock();
            Assert(cp.TryLoadLatestValid(out var cold, out _, out _), "original cart checkpoint");
            using var wal = new WalJournal(dir);
            wal.OpenAndScan(cold.LastOperationId, out var records);
            var engine = new EconomyEngine(cold, wal, new ReceiptCache());
            Assert(records.Count == 5 && records.Take(3).All(r => r.Facts[0] == 11 && r.Facts[1] == 75) &&
                records[3].Facts[1] == 57 && records[4].Facts[0] == 25, "distinct cart, ordinary and trade formats");
            var facts = records[0].Facts;
            void Reject(byte[] invalid, WalOpKind kind = WalOpKind.CrewMutation)
            {
                uint next = cold.NextItemId;
                var revision = cold.DomainRevision;
                try { engine.ApplyWalReplay(new WalRecord { OperationId = 1, OpKind = (ushort)kind, Facts = invalid }); }
                catch (InvalidDataException)
                {
                    Assert(cold.LastOperationId == 0 && cold.DomainRevision == revision && cold.NextItemId == next &&
                        !cold.Items.ContainsKey(4300) && !cold.Items.ContainsKey(4303), "refusal precedes reducer");
                    return;
                }
                throw new Exception("accepted invalid committed cart facts");
            }
            Reject(facts.Take(facts.Length - 1).ToArray());
            Reject(facts.Append((byte)0).ToArray());
            Reject(new byte[] { 11, 255 });
            Reject(facts, WalOpKind.WalletDelta);
            var offCart = records[3].Facts.Concat(new byte[16]).ToArray();
            offCart[1] = 75;
            Reject(offCart);
            foreach (var record in records) engine.ApplyWalReplay(record);
            Check(cold);
            Assert(cold.LastOperationId == 5, "normal recovery reached the transfer watermark");
            cp.WriteCheckpoint(cold, Array.Empty<OperationReceiptRecord>());
            Assert(cp.TryLoadLatestValid(out var reopened, out _, out _), "second cart checkpoint");
            Check(reopened, checkpoint: true);

            // Historical 57 had no owner suffix. Only Personal can be migrated.
            foreach (var record in records.Take(3))
            {
                var legacy = record.Facts.Take(record.Facts.Length - 16).ToArray();
                legacy[1] = 57;
                engine.ApplyWalReplay(new WalRecord { OperationId = cold.LastOperationId + 1,
                    OpKind = (ushort)WalOpKind.CrewMutation, Facts = legacy });
            }
            Assert(cold.Items[4300].CargoCarrierOwnerPlayerId == Guid.Empty &&
                cold.Items[4301].CargoCarrierOwnerPlayerId == Guid.Empty &&
                cold.Items[4302].CargoCarrierOwnerPlayerId == player, "legacy 57 migration");
        }
        foreach (bool legacy in new[] { false, true })
        {
            string path = Path.Combine(root, "closed-cart-" + legacy);
            var closed = legacy ? WorldDatabase.CreateDefault("") : db.CloneSnapshot();
            closed.LastOperationId = 0;
            using (var wal = new WalJournal(path))
            {
                wal.OpenAndScan(0, out _);
                wal.BindDurableCommandGate(() => legacy, () => closed.RequiredDurableFeatures);
                bool refused = false;
                try { new EconomyEngine(closed, wal, new ReceiptCache()).CommitItem(Row(4310), now); }
                catch (InvalidOperationException) { refused = true; }
                Assert(refused && closed.LastOperationId == 0 && wal.LastOperationId == 0 && !closed.Items.ContainsKey(4310),
                    "legacy layout or closed gate refuses before append");
            }
            Assert(WalJournal.ScanReadOnlyForTransfer(path, 0).Count == 0, "no rejected frame on disk");
        }
    }

    // Load the pre-75 server and let its own checkpoint, WAL and economy readers process a copied cut.
    private static void CheckPreviousCartReader(string binary, string source)
    {
        string copy = source + "-old-reader";
        CopyLayoutDirectory(source, copy);
        var context = new OldServerContext(binary);
        try
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var assembly = context.LoadFromAssemblyPath(binary);
            Type Old(Type type) => assembly.GetType(type.FullName, true);
            object[] args = { copy, null, null, null };
            Assert((bool)Old(typeof(CheckpointWriter)).GetMethod("TryLoadCurrentValidReadOnly", flags).Invoke(null, args),
                "previous reader accepts the WST8 checkpoint");
            object db = args[1];
            var watermark = db.GetType().GetField(nameof(WorldDatabase.LastOperationId));
            var records = (System.Collections.IList)Old(typeof(WalJournal)).GetMethod("ScanReadOnlyForTransfer", flags)
                .Invoke(null, new object[] { copy, 0UL, false });
            Assert(records.Count == 5 && (ulong)watermark.GetValue(db) == 0, "previous scanner sees the same WAL cut");
            object cache = Activator.CreateInstance(Old(typeof(ReceiptCache)), 16384, 24);
            var engine = Activator.CreateInstance(Old(typeof(EconomyEngine)), BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object[] { db, cache, false, true }, null);
            try { engine.GetType().GetMethod(nameof(EconomyEngine.ApplyWalReplay)).Invoke(engine, new[] { records[0] }); }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException error &&
                error.Message.Contains("unsupported facts format"))
            {
                Assert((ulong)watermark.GetValue(db) == 0, "previous reader must not advance past unknown facts");
                Console.WriteLine("Previous server refused cart sub-op 75 at watermark 0");
                return;
            }
            throw new Exception("Previous server accepted committed cart facts");
        }
        finally { context.Unload(); }
    }

    private static void TestPaidCartTradeCrash(string root, bool shared)
    {
        Guid buyer = Guid.Empty, observer = Guid.Empty, crewId = Guid.Empty;
        int paidBalance = 0;
        void Check(WorldServerHost host)
        {
            var db = host.Database;
            var cart = db.Items[4300];
            Assert(WorldServerHost.CargoCarrierIndex(cart) == 1 && cart.CargoCarrierOwnerPlayerId == buyer,
                "the paid cart still belongs to the exact depositor after replay");
            Assert(shared ? cart.AccessMode == ItemAccessMode.Crew && cart.OwnerCrewId == crewId :
                cart.AccessMode == ItemAccessMode.Personal && cart.OwnerPlayerId == buyer,
                "cargo access and personal cart ownership are separate facts");
            Assert(db.Items[4301].Placement == ItemPlacementKind.VesselDeck &&
                db.Items[4301].CargoCarrierOwnerPlayerId == Guid.Empty && DurableMoney(host, buyer) == paidBalance,
                "ordinary purchased item and debit survive with no cart owner");
            var mine = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(buyer, 0)).Items;
            var theirs = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(observer, 0)).Items;
            Assert(mine.Any(i => i.ItemId == 4300) && !theirs.Any(i => i.ItemId == 4300),
                "cold bootstrap only projects the buyer's private cart");
        }
        CrashDurabilityWorld(root, "paid-cart-replay-" + shared, w =>
        {
            buyer = w.FollowerId;
            observer = w.LeaderId;
            crewId = w.Host.Database.Players[buyer].CrewId;
            var wallet = w.Host.Economy.ResolveActiveWallet(w.Host.Database.Players[buyer], out var treasury);
            Assert((treasury != null) == shared, "fixture uses the selected wallet");
            if (shared) Assert(w.Host.Database.Players[observer].CrewId == crewId, "observer is in the same crew");
            wallet[0] = 100;
            w.Checkpoint();
            w.Spawn(4300, w.Follower, purchased: true, trade: true, cargoPort: 1);
            w.Spawn(4301, w.Follower, purchased: true, trade: true);
            uint seq = shared ? 0x80000001u : 1u;
            w.Pay(w.Follower, seq, -3, 4300, 4301);
            paidBalance = 97;
            Check(w.Host);
            // No checkpoint after the successful ordinary purchase; it must survive in the WAL alone.
        }, Check, reopen: true, sharedWallet: shared);
    }

    private static void TestLegacyPaidCartTradeReplay(string root)
    {
        Guid buyer = Guid.Empty, crewId = Guid.Empty;
        CrashDurabilityWorld(root, "legacy-paid-cart-replay", w =>
        {
            buyer = w.FollowerId;
            crewId = w.Host.Database.Players[buyer].CrewId;
            w.Host.Economy.ResolveActiveWallet(w.Host.Database.Players[buyer], out _)[0] = 100;
            w.Checkpoint();
            ItemRecord Row(uint id, ItemAccessMode access) => new ItemRecord
            {
                ItemId = id, PrefabIndex = 55, IsSold = true, Amount = 1, Health = 81,
                Placement = ItemPlacementKind.WorldShore, SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 101),
                LocalPos = new Vector3(1, 2, 0), LocalRot = Quaternion.identity, AccessMode = access,
                OwnerPlayerId = access == ItemAccessMode.Personal ? buyer : Guid.Empty,
                OwnerCrewId = access == ItemAccessMode.Crew ? crewId : Guid.Empty,
            };
            using var storage = new MemoryStream();
            using (var writer = new BinaryWriter(storage, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((byte)23); // Existing v7 item-trade body contains no separate cart owner.
                writer.Write((byte)1); // Personal wallet.
                writer.Write(false);   // Purchase.
                writer.Write(-2); writer.Write(0); writer.Write(0); writer.Write(0);
                writer.Write(2);
                WorldDatabase.WriteItem(writer, Row(4300, ItemAccessMode.Personal), 7);
                WorldDatabase.WriteItem(writer, Row(4301, ItemAccessMode.Crew), 7);
            }
            w.Host.Wal.Append(new WalRecord
            {
                OperationId = w.Host.Database.LastOperationId + 1, OpKind = (ushort)WalOpKind.WalletDelta,
                PlayerId = buyer, ClientRequestGuid = Guid.NewGuid(), UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Facts = storage.ToArray(),
            });
        }, host =>
        {
            Assert(host.Database.Items[4300].CargoCarrierOwnerPlayerId == buyer &&
                host.Database.Items[4301].CargoCarrierOwnerPlayerId == Guid.Empty && DurableMoney(host, buyer) == 98,
                "legacy personal owner remains recoverable; a legacy crew row has no proof of its depositor");
        }, reopen: true);
    }
    private static void TestPurchasesSurviveCrash(string root)
    {
        Guid buyer = Guid.Empty;
        int money = 0;
        CrashDurabilityWorld(root, "durable-buy", w =>
        {
            buyer = w.FollowerId;
            w.Spawn(4305, w.Leader, amount: 12); // a full crate
            w.Spawn(4307, w.Leader);             // an ingredient
            w.Pay(w.Leader, 1, -1, 4305, 4307);
            w.Checkpoint();

            // The crate is opened: its amount changes and its contents appear. The ingredient goes into a pot.
            w.Leader.Send(new ItemStateMsg
            {
                InstanceId = 4305, PrefabIndex = 55, Revision = 2, Frame = CoordFrame.Boat, BoatIndex = w.Boat,
                Pos = new Vector3(1, 2, 0), Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 0, Tick = 100
            });
            w.Wait(() => w.Host.Database.Items[4305].Amount == 0);
            w.Spawn(4306, w.Leader, crate: 4305);
            w.Remove(4307);

            w.Spawn(4301, w.Follower, purchased: true);
            w.Spawn(4302, w.Follower); // food has no owner
            w.Spawn(4303, w.Follower, beltSlot: 2); // on the belt before it is paid for
            Assert(w.Host.Database.Items[4303].Placement == ItemPlacementKind.PlayerBelt, "the item is on the belt");
            w.Pay(w.Follower, 1, -1, 4301, 4302, 4303);
            int before = DurableMoney(w.Host, buyer);
            w.SendTrade(w.Follower, 2, -1, 4304);
            w.Spawn(4304, w.Follower); // the payment went ahead of the item
            w.Wait(() => DurableMoney(w.Host, buyer) == before - 1);
            money = DurableMoney(w.Host, buyer);
        }, host =>
        {
            var items = host.Database.Items;
            var wrong = new List<string>();
            void Check(bool ok, string what) { if (!ok) wrong.Add(what); }
            Check(DurableMoney(host, buyer) == money, "the payment survives");
            Check(items.TryGetValue(4301, out var bought) && bought.PrefabIndex == 55 && bought.OwnerPlayerId == buyer &&
                bought.Placement == ItemPlacementKind.VesselDeck, "a paid item is still there and still the buyer's");
            Check(items.TryGetValue(4302, out var food) && food.AccessMode == ItemAccessMode.Public, "paid food survives too");
            Check(items.TryGetValue(4303, out var belt) && belt.Placement == ItemPlacementKind.PlayerBelt &&
                belt.HolderPlayerId == buyer && host.Database.Players[buyer].BeltItemIds[2] == 4303,
                "a paid item on the belt comes back in its slot");
            Check(items.ContainsKey(4304), "an item that arrives after its payment survives");
            Check(items[4305].Amount == 12 && !items.ContainsKey(4306),
                "a crash gives back a full crate without a second copy of its contents");
            Check(items[4307].Placement != ItemPlacementKind.Tombstone, "an ingredient comes back with the pot it went into");
            Check(host.Database.NextItemId > 4304, "journaled ids are never issued again");
            Assert(wrong.Count == 0, "broken after the crash: " + string.Join("; ", wrong));
        });
    }

    private static void TestSalesSurviveCrash(string root, bool moneyFirst)
    {
        Guid seller = Guid.Empty;
        int money = 0;
        CrashDurabilityWorld(root, moneyFirst ? "durable-sell-money" : "durable-sell-item", w =>
        {
            seller = w.FollowerId;
            w.Spawn(4300, w.Leader);
            w.Checkpoint();
            int before = DurableMoney(w.Host, seller);
            if (moneyFirst) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Remove(4300, trade: true);
            w.Checkpoint();
            if (!moneyFirst) w.SendTrade(w.Follower, 1, 5, 4300);
            w.Wait(() => DurableMoney(w.Host, seller) == before + 5);
            money = DurableMoney(w.Host, seller);
        }, host =>
        {
            Assert(DurableMoney(host, seller) == money, "the price survives");
            Assert(host.Database.Items[4300].Placement == ItemPlacementKind.Tombstone,
                "a sold item does not come back next to its price");
        });
    }

    private static void TestCommittedSnapshotAndRejection(string root)
    {
        var db = new WorldDatabase();
        var offlineId = Guid.NewGuid();
        var offline = new PlayerRecord { PlayerId = offlineId, Name = "Offline", CurrentNetId = 0 };
        offline.BeltItemIds[1] = 6001;
        db.Players[offlineId] = offline;

        // 1. Unpaid purchase hook + child lantern hanging on it + belt slot pointing to unpaid item.
        var hook = new ItemRecord
        {
            ItemId = 6001, PrefabIndex = 90, Placement = ItemPlacementKind.VesselDeck,
            IsSold = true, UnpaidPurchase = true,
        };
        var lantern = new ItemRecord
        {
            ItemId = 6002, PrefabIndex = 91, Placement = ItemPlacementKind.Fixture,
            ParentItemId = 6001, NativeSocket = NativeSocketKind.VanillaLamp,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = new Vector3(10, 2, 10), IsSold = true,
        };
        // 2. Unpaid sale whose BeforeSale was in an offline player's hand.
        var beforeHand = new ItemRecord
        {
            ItemId = 6003, PrefabIndex = 55, Placement = ItemPlacementKind.PlayerHand,
            HolderPlayerId = offlineId, LastConfirmedKind = SupportAnchorKind.Shore,
            LastConfirmedPos = new Vector3(12, 2, 12), IsSold = true,
        };
        var soldTombstone = new ItemRecord
        {
            ItemId = 6003, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            BeforeSale = beforeHand, IsSold = true,
        };
        db.Items[6001] = hook;
        db.Items[6002] = lantern;
        db.Items[6003] = soldTombstone;

        // 3. BeforeSale with tombstone parent or deleted vessel is safely detached in CloneCommittedSnapshot.
        var deadParent = new ItemRecord { ItemId = 6004, PrefabIndex = 90, Placement = ItemPlacementKind.Tombstone, IsSold = true };
        var beforeDeletedVessel = new ItemRecord
        {
            ItemId = 6005, PrefabIndex = 55, Placement = ItemPlacementKind.VesselDeck,
            VesselId = Guid.NewGuid(), ParentItemId = 6004,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = new Vector3(14, 2, 14), IsSold = true,
        };
        db.Items[6004] = deadParent;
        db.Items[6005] = new ItemRecord
        {
            ItemId = 6005, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            BeforeSale = beforeDeletedVessel, IsSold = true,
        };

        var committed = db.CloneCommittedSnapshot();
        Assert(!committed.Items.ContainsKey(6001), "CloneCommittedSnapshot omits unpaid purchase");
        Assert(committed.Players[offlineId].BeltItemIds[1] == 0u, "CloneCommittedSnapshot clears unpaid belt slot");
        Assert(committed.Items.TryGetValue(6002, out var child) && child.ParentItemId == 0 &&
            child.NativeSocket == NativeSocketKind.None && child.Placement == ItemPlacementKind.WorldShore,
            "CloneCommittedSnapshot detaches children of omitted unpaid parents");
        Assert(committed.Items.TryGetValue(6003, out var restored) && restored.Placement == ItemPlacementKind.WorldShore &&
            restored.HolderPlayerId == Guid.Empty && restored.BeforeSale == null,
            "CloneCommittedSnapshot restores BeforeSale and releases offline PlayerHand");
        Assert(committed.Items.TryGetValue(6005, out var detached) && detached.ParentItemId == 0 &&
            detached.Placement == ItemPlacementKind.WorldShore && detached.VesselId == Guid.Empty,
            "CloneCommittedSnapshot detaches BeforeSale from tombstoned parents and missing vessels");

        // 4. Terminal buy rejection checks eligibility, clears BeforeSale, and blocks free-money resale.
        using var host = new WorldServerHost(Path.Combine(root, "retire-unpaid"), new CapturingTransport(),
            new ServerConfig { WorldId = "retire-unpaid", Port = 0 });
        var buyerId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        var buyerSess = new WorldClientSession { SessionId = 1, NetId = 2, PlayerId = buyerId, Stage = PeerJoinStage.Playing };
        buyerSess.Routing.BubbleId = 1;
        var strangerSess = new WorldClientSession { SessionId = 2, NetId = 3, PlayerId = strangerId, Stage = PeerJoinStage.Playing };
        strangerSess.Routing.BubbleId = 2;
        host.Database.Players[buyerId] = new PlayerRecord { PlayerId = buyerId, Name = "Buyer", CurrentNetId = 2 };
        host.Database.Players[strangerId] = new PlayerRecord { PlayerId = strangerId, Name = "Stranger", CurrentNetId = 3 };
        var unpaidBeforeSale = new ItemRecord
        {
            ItemId = 7001, PrefabIndex = 55, Placement = ItemPlacementKind.WorldShore,
            OwnerPlayerId = buyerId, IsSold = true, UnpaidPurchase = true, LifecycleRevision = 1,
        };
        var unpaidRow = new ItemRecord
        {
            ItemId = 7001, PrefabIndex = 55, Placement = ItemPlacementKind.Tombstone,
            OwnerPlayerId = buyerId, IsSold = true, UnpaidPurchase = true, BeforeSale = unpaidBeforeSale, LifecycleRevision = 2,
        };
        host.Database.Items[7001] = unpaidRow;
        var bubble = new ActiveBubble { BubbleId = 1, BubbleEpoch = 1, LeaderNetId = 2 };
        bubble.MemberNetIds.Add(2);
        var observe = typeof(WorldServerHost).GetMethod("ObserveTradeItem",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        observe.Invoke(host, new object[] { bubble, 7001u, false, nowMs, null });
        observe.Invoke(host, new object[] { bubble, 7001u, true, nowMs, null });
        var fakePayment = new WalletDeltaMsg
        {
            Seq = 1, Delta = new[] { -5, 0, 0, 0 }, TradeId = Guid.NewGuid(), TradeItems = new uint[] { 7001 }, Sale = false,
        };
        host.RetireRejectedUnpaidPurchase(strangerSess, fakePayment, nowMs);
        Assert(unpaidRow.UnpaidPurchase && unpaidRow.BeforeSale != null,
            "An ineligible stranger cannot retire another player's unpaid purchase");
        host.RetireRejectedUnpaidPurchase(buyerSess, fakePayment, nowMs);
        Assert(!unpaidRow.UnpaidPurchase && unpaidRow.BeforeSale == null,
            "RetireRejectedUnpaidPurchase clears UnpaidPurchase and BeforeSale for the eligible buyer");
        var saleAttempt = new WalletDeltaMsg
        {
            Seq = 2, Delta = new[] { 5, 0, 0, 0 }, TradeId = Guid.NewGuid(), TradeItems = new uint[] { 7001 }, Sale = true,
        };
        Assert(!host.TryCompleteTrade(buyerSess, saleAttempt, nowMs, out bool saleApplied, out _) && !saleApplied,
            "Sale evidence is purged on buy retirement so rapid resale cannot mint free money");
    }
}
