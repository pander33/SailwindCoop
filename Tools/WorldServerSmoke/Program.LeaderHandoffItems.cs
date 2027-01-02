using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestFormerLeaderItems(string root)
    {
        var cfg = new ServerConfig
        {
            WorldId = "former-leader-items", Port = 0, UseRealStarterWorld = true, CheckpointIntervalSeconds = 3600,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };
        var dir = Path.Combine(root, cfg.WorldId);
        SpawnSelectMsg Pick(SpawnOptionsMsg menu)
        {
            var o = menu.Options.First(x => x.Kind == 0 && x.Region == 0);
            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = o.Region, VesselId = o.VesselId };
        }
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(wire.Start("127.0.0.1", 0, 16), "UDP bind");
            int port = wire.BoundPort;
            string diagnostics = Path.Combine(root, "former-leader-log", "diagnostics.jsonl");
            using var host = new WorldServerHost(dir, wire, cfg) { Diagnostics = new WorldEventHistory(diagnostics, null) };
            using var a = new TestUdpClient();
            using var b = new TestUdpClient();
            JoinInteractiveClient(host, port, cfg, a, "Alpha", Pick);
            JoinInteractiveClient(host, port, cfg, b, "Bravo", Pick, a);
            PumpUntilAll(() => host.PlayingCount == 2, 5000, host, a, b);
            ActiveBubble Bubble() => host.Clusterer.CurrentBubbles.Values.Single();
            var former = a.AssignedNetId == Bubble().LeaderNetId ? a : b;
            var leader = former == a ? b : a;
            ushort boat = Bubble().SimulatedBoatIndices.First();
            Assert(host.Sessions.TryGetByNetId(former.AssignedNetId, out var formerSession), "former leader session");

            SpawnObjectMsg Item(int id) => new SpawnObjectMsg
            {
                Kind = (byte)NetObjKind.Item, InstanceId = id, PrefabIndex = 55, Revision = 1,
                Frame = CoordFrame.Boat, BoatIndex = boat, Pos = new Vector3(1, 2, 0),
                Rot = Quaternion.identity, Sold = true, Health = 81, Amount = 1
            };
            SpawnObjectMsg[] Seen(TestUdpClient peer, int id) => peer.ReceivedAll.OfType<SpawnObjectMsg>().Where(x => x.InstanceId == id).ToArray();

            // Record an existing deck before the demotion. These rows are in the checkpoint,
            // while late removals below must survive an abrupt stop through the WAL alone.
            ItemStateMsg Move(int id, float x, uint rev = 2) => new ItemStateMsg
            {
                InstanceId = id, PrefabIndex = 55, Revision = rev, Frame = CoordFrame.Boat,
                BoatIndex = boat, Pos = new Vector3(x, 2, 0), Rot = Quaternion.identity,
                Sold = true, Health = 81, Amount = 1, Tick = 100 + rev
            };
            DespawnObjectMsg Remove(int id) => new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id };
            for (int id = 4199; id <= 4209; id++) former.Send(Item(id));
            PumpUntilAll(() => host.Database.Items.ContainsKey(4209), 5000, host, a, b);
            former.Send(Move(4201, 2, 1));
            PumpUntilAll(() => host.Database.Items[4201].LastLoosePose.SampleTick == 101, 5000, host, a, b);
            host.WriteEmbeddedCheckpoint();
            ulong checkpointOp = host.Database.LastOperationId;

            // Two heartbeats and then silence: the server replaces this leader without waiting.
            formerSession.LeaderLink.RecordHeartbeat(1);
            formerSession.LeaderLink.RecordHeartbeat(2);
            PumpUntilAll(() => Bubble().LeaderNetId == leader.AssignedNetId, 10000, host, a, b);

            // The former leader has not seen its demotion yet, and the deck is changing hands.
            Assert(host.Handovers.HasActiveHandover(boat), "the deck is still being handed over");
            former.Send(Remove(4200));
            var paidSale = Remove(4209);
            var pendingSale = Remove(4199);
            paidSale.WalletTrade = pendingSale.WalletTrade = true;
            former.Send(paidSale);
            former.Send(pendingSale);
            int beforeSale = DurableMoney(host, formerSession.PlayerId);
            former.Send(new WalletDeltaMsg { Seq = 1, Delta = new[] { 5, 0, 0, 0 },
                Sale = true, TradeId = Guid.NewGuid(), TradeItems = new uint[] { 4209 } });
            var obsolete = Move(4201, 99, 1); obsolete.Tick = 1; former.Send(obsolete);
            former.Send(Move(4201, 4));
            // The same item's second message must be ignored, even when re-ordered.
            former.Send(Move(4201, 9));
            former.Send(Remove(4200));
            former.Send(Move(4200, 8));
            var late = Item(4100);
            former.Send(late);
            former.Send(late);
            // The contents arrive before their crate, and one more item is gone again before the deck is free.
            var inside = Item(4090);
            inside.CrateId = 4091;
            former.Send(inside);
            former.Send(Item(4091));
            former.Send(Item(4092));
            former.Send(Item(4093));
            former.Send(Move(4093, 5));
            former.Send(new ItemRequestMsg { Action = ItemAction.Consume, InstanceId = 4092, PrefabIndex = 55 });
            former.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 4093 });
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(host.Handovers.HasActiveHandover(boat) && !host.Database.Items.ContainsKey(4100) &&
                host.Database.Items[4200].Placement == ItemPlacementKind.VesselDeck && host.Database.Items[4201].ItemRevision == 1,
                "no spawn, removal or move on a frozen deck");
            foreach (ushort index in Bubble().SimulatedBoatIndices) host.Handovers.CancelBoat(index); // these clients never confirm it
            PumpUntilAll(() => Seen(leader, 4100).Length > 0, 5000, host, a, b);
            PumpUntilAll(() => host.Database.Items[4200].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[4201].ItemRevision == 2, 5000, host, a, b);
            Assert(host.Database.Items[4200].LifecycleRevision == 2 &&
                host.Database.Items[4201].LocalPos != host.Database.Items[4202].LocalPos,
                "the late removal and first move commit once");
            host.TickDiagnostics(host.ClockMs + WorldServerHost.RemovalVerdictMs + 6000L);
            var removed = HistoryRows(diagnostics).Single(r => (string)r["kind"] == "item_removed" && Convert.ToInt64(r["itemId"]) == 4200);
            Assert(SimpleJson.GetString(removed, "leader", "") == formerSession.PlayerName, "the log names the player who removed the item, not the new leader");
            PumpUntilAll(() => leader.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == 4200) &&
                former.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == 4200) &&
                former.ReceivedAll.OfType<ItemStateMsg>().Any(x => x.InstanceId == 4201 && x.Pos.x == 4), 5000, host, a, b);
            Assert(leader.ReceivedAll.OfType<DespawnObjectMsg>().Count(x => x.InstanceId == 4200) == 1 &&
                former.ReceivedAll.OfType<DespawnObjectMsg>().Count(x => x.InstanceId == 4200) == 1,
                "the replacement sees the durable removal exactly once");
            Assert(host.Database.TryGetVesselByBoatIndex(boat, out var deck), "known boat");
            WorldPortCatalog.ConvertHullLocalToBodyLocal(deck.PrefabIndex, new Vector3(4, 2, 0), Quaternion.identity, out var expected, out _);
            PumpUntilAll(() => Seen(leader, 4201).Any(x => x.IsSnapshot && x.Revision == 2), 5000, host, a, b);
            Assert(Seen(leader, 4201).Any(x => x.IsSnapshot && x.Revision == 2 && x.Pos.Equals(expected)) &&
                host.Database.Items[4201].LocalPos.Equals(expected),
                "the replacement receives the first accepted move, not the reordered one");

            leader.Send(Move(4202, 11, 1));
            leader.Send(Move(4203, 12, 1));
            var hand = Move(4204, 13); hand.HolderNetId = leader.AssignedNetId;
            leader.Send(hand);
            leader.Send(Remove(4208));
            WorldPortCatalog.ConvertHullLocalToBodyLocal(deck.PrefabIndex, new Vector3(11, 2, 0), Quaternion.identity, out var newer1, out _);
            WorldPortCatalog.ConvertHullLocalToBodyLocal(deck.PrefabIndex, new Vector3(12, 2, 0), Quaternion.identity, out var newer2, out _);
            PumpUntilAll(() => host.Database.Items[4202].LocalPos.Equals(newer1) &&
                host.Database.Items[4203].LocalPos.Equals(newer2) && host.Database.Items[4204].Placement == ItemPlacementKind.PlayerHand &&
                host.Database.Items[4208].Placement == ItemPlacementKind.Tombstone,
                5000, host, a, b);
            former.Send(Remove(4202)); former.Send(Move(4203, 88, 3));
            former.Send(Remove(4204)); former.Send(Move(4204, 90, 3));
            former.Send(Remove(4208)); former.Send(Move(4208, 99, 3));
            former.Send(Item(4210)); former.Send(Move(4210, 15)); former.Send(Remove(4210));
            PumpAllClients(host, new[] { a, b }, 50);
            Assert(host.Database.Items[4202].Placement == ItemPlacementKind.VesselDeck &&
                host.Database.Items[4202].LocalPos.Equals(newer1) && host.Database.Items[4203].LocalPos.Equals(newer2) &&
                host.Database.Items[4203].ItemRevision == 1 && host.Database.Items[4204].Placement == ItemPlacementKind.PlayerHand,
                "new leader's change and hand custody win");
            Assert(host.Database.Items[4208].Placement == ItemPlacementKind.Tombstone && host.Database.Items[4208].LifecycleRevision == 2 &&
                !Seen(leader, 4208).Any(x => x.Revision > 1), "a removal by the replacement cannot be replayed or resurrected");
            Assert(host.Database.Items[4210].Placement == ItemPlacementKind.Tombstone,
                "a burst spawn, move and removal ends with deletion");
            late.Health = 15;
            former.Send(late);
            PumpAllClients(host, new[] { a, b }, 30);
            var row = host.Database.Items[4100];
            Assert(row.Placement == ItemPlacementKind.VesselDeck && row.Health == 81, "the item is created once with its first state");
            Assert(Seen(leader, 4100).Length == 1 && Seen(leader, 4100)[0].IsSnapshot && Seen(leader, 4100)[0].IsBaselineItem,
                "the new leader learns the item once, in the form a leader accepts");
            Assert(Seen(former, 4100).Length == 0, "the creator already has the item");
            Assert(formerSession.CartProjectionItems?.Contains(4100u) == true,
                "accepted late item records its creator as holder of a prior native projection");
            Assert(host.Database.Items.TryGetValue(4090, out var content) && content.ParentItemId == 4091 && content.Placement == ItemPlacementKind.Container,
                "the contents wait for their crate");
            int Heard(int id) => leader.ReceivedAll.FindIndex(x => x is SpawnObjectMsg s && s.InstanceId == id);
            Assert(Heard(4091) >= 0 && Heard(4091) < Heard(4090), "the new leader hears about the crate first");
            Assert(!host.Database.Items.ContainsKey(4092) && !host.Database.Items.ContainsKey(4093), "an item removed while it waited must not appear");

            var held = Item(4101);
            held.HolderNetId = former.AssignedNetId;
            former.Send(held);
            PumpUntilAll(() => Seen(leader, 4101).Length > 0, 5000, host, a, b);
            Assert(host.Database.Items[4101].Placement == ItemPlacementKind.PlayerHand && Seen(leader, 4101).Length == 1 &&
                PublicHandSnapshot.IsSnapshot(Seen(leader, 4101)[0]) && Seen(leader, 4101)[0].HolderNetId == former.AssignedNetId,
                "an item in the creator's hand stays there");

            var own = Item(4102);
            own.AuthorRequester = leader.AssignedNetId;
            own.AuthorRequestId = 7;
            former.Send(own);
            PumpUntilAll(() => former.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == 4102), 5000, host, a, b);
            Assert(!host.Database.Items.ContainsKey(4102) && Seen(leader, 4102).Length == 0,
                "the new leader publishes its own item, the copy made for it is withdrawn");

            var manifest = Item(4103);
            manifest.IsSnapshot = true;
            former.Send(manifest);
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(!host.Database.Items.ContainsKey(4103), "a late manifest cannot create an item");

            Assert(host.Database.LastOperationId > checkpointOp, "late removal must append durable WAL");
            Assert(formerSession.LastWalletDeltaSeq == 1 && DurableMoney(host, formerSession.PlayerId) == beforeSale + 5,
                "a former leader's delayed sale must settle with the matching payment");
            // Preserve the original restart coverage, then prove two real WAL
            // deletes (one item not present in the checkpoint) after the cut.
            host.WriteEmbeddedCheckpoint();
            former.Send(Remove(4207));
            former.Send(Item(4211)); former.Send(Move(4211, 21)); former.Send(Remove(4211));
            PumpUntilAll(() => host.Database.Items[4207].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items.TryGetValue(4211, out var fresh) && fresh.Placement == ItemPlacementKind.Tombstone, 5000, host, a, b);

            // Move the real server logic clock past grace, keeping the cut's
            // session identity unmodified. No automatic checkpoint during this test.
            long lost = formerSession.LostLeaderAtMs;
            host.Tick(host.ClockMs + 11000L);
            Assert(host.CurrentLogicMsExternal() - lost > 10000 && !formerSession.Routing.IsBubbleLeader,
                "grace has elapsed without another leadership lease");
            former.Send(Remove(4205)); former.Send(Move(4206, 90)); former.Send(Item(4104));
            PumpAllClients(host, new[] { a, b }, 30);
            Assert(!host.Database.Items.ContainsKey(4104), "an ordinary member still cannot create items");
            Assert(host.Database.Items[4205].Placement == ItemPlacementKind.VesselDeck && host.Database.Items[4206].ItemRevision == 1,
                "late moves and despawns expire as well");
            host.SimulateCrashDispose();
        }
        using var reload = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(reload.Database.Items[4209].Placement == ItemPlacementKind.Tombstone &&
            reload.Database.Items[4199].Placement == ItemPlacementKind.VesselDeck,
            "only a paid former-leader sale can survive the checkpoint");
        Assert(reload.ReplayedWalRecords >= 2 && reload.Database.Items[4207].Placement == ItemPlacementKind.Tombstone &&
            reload.Database.Items[4211].Placement == ItemPlacementKind.Tombstone && reload.Database.NextItemId > 4211, "late deletion of known and never-checkpointed rows replays after abrupt stop");
        Assert(reload.Database.Items.TryGetValue(4100, out var kept) && kept.Placement == ItemPlacementKind.VesselDeck,
            "the item survives a restart");
    }
    private static void TestFormerLeaderMergedScope(string root)
    {
        var cfg = new ServerConfig { WorldId = "t16-merged-scope", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice };
        using var wire = new LiteNetLibWorldTransport(10, 10000);
        Assert(wire.Start("127.0.0.1", 0, 16), "UDP bind");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        using var a = new TestUdpClient(); using var b = new TestUdpClient();
        JoinInteractiveClient(host, wire.BoundPort, cfg, a, "Near", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
        JoinInteractiveClient(host, wire.BoundPort, cfg, b, "Away", _ => new SpawnSelectMsg { Kind = 0, Region = 0 }, a);
        PumpUntilAll(() => host.PlayingCount == 2, 5000, host, a, b);
        var awayBoat = host.Database.Vessels.Values.First(v => v.BoatIndex == WorldDatabase.FirstClonedBoatIndex);
        Vector3 home = awayBoat.RealPos;
        void MoveAwayPlayer(Vector3 pos)
        {
            awayBoat.RealPos = pos;
            b.Send(new PlayerStateMsg { NetId = b.AssignedNetId, Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity });
            PumpUntilAll(() => (host.Database.Players[b.Identity.PlayerId].SupportPos - pos).sqrMagnitude < 1f, 5000, host, a, b);
        }
        MoveAwayPlayer(home + new Vector3(15000, 0, 0));
        long clock = Math.Max(host.ClockMs, 20000L);
        host.Tick(clock); host.Tick(clock + 11000L);
        PumpUntilAll(() => host.ActiveBubbleCount == 2, 5000, host, a, b);
        ActiveBubble Scope(TestUdpClient p) => host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(p.AssignedNetId));
        Assert(Scope(a).LeaderNetId == a.AssignedNetId && Scope(b).LeaderNetId == b.AssignedNetId, "separate leaders");
        ushort ab = Scope(a).SimulatedBoatIndices.First(); ushort bb = Scope(b).SimulatedBoatIndices.First();
        Assert(ab != bb && !Scope(a).SimulatedBoatIndices.Contains(bb) && !Scope(b).SimulatedBoatIndices.Contains(ab), "disjoint old deck authority");
        foreach (var group in host.Clusterer.CurrentBubbles.Values)
            foreach (ushort boat in group.SimulatedBoatIndices) host.Handovers.CancelBoat(boat);
        SpawnObjectMsg Item(int id, ushort boat) => new SpawnObjectMsg { Kind = (byte)NetObjKind.Item,
            InstanceId = id, PrefabIndex = 55, Revision = 1, Sold = true, Amount = 1, Health = 81,
            Frame = CoordFrame.Boat, BoatIndex = boat, Pos = new Vector3(1, 2, 0), Rot = Quaternion.identity };
        a.Send(Item(4300, ab)); b.Send(Item(4301, bb));
        PumpUntilAll(() => host.Database.Items.ContainsKey(4300) && host.Database.Items.ContainsKey(4301), 5000, host, a, b);
        MoveAwayPlayer(home);
        PumpUntilAll(() => host.ActiveBubbleCount == 1, 5000, host, a, b);
        var leader = Scope(a).LeaderNetId == a.AssignedNetId ? a : b;
        var former = leader == a ? b : a;
        int ownId = former == a ? 4300 : 4301, foreignId = former == a ? 4301 : 4300;
        ushort ownBoat = former == a ? ab : bb, foreignBoat = former == a ? bb : ab;
        Assert(Scope(leader).SimulatedBoatIndices.Contains(ownBoat) && Scope(leader).SimulatedBoatIndices.Contains(foreignBoat) &&
            host.Handovers.HasActiveHandover(ownBoat), "merged bubble and frozen previous deck");
        DespawnObjectMsg Remove(int id) => new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id };
        former.Send(Remove(foreignId));
        former.Send(new ItemStateMsg { InstanceId = foreignId, PrefabIndex = 55, Revision = 2, Sold = true, Amount = 1, Health = 81,
            Frame = CoordFrame.Boat, BoatIndex = foreignBoat, Pos = new Vector3(9, 2, 0), Rot = Quaternion.identity });
        former.Send(new ItemStateMsg { InstanceId = ownId, PrefabIndex = 55, Revision = 2, Sold = true, Amount = 1, Health = 81,
            Frame = CoordFrame.Boat, BoatIndex = foreignBoat, Pos = new Vector3(10, 2, 0), Rot = Quaternion.identity });
        former.Send(Remove(ownId));
        PumpAllClients(host, new[] { a, b }, 30);
        Assert(host.Database.Items[(uint)ownId].Placement == ItemPlacementKind.VesselDeck && host.Handovers.HasActiveHandover(ownBoat),
            "late removal is retained across the frozen assignment");
        former.Peer.Disconnect();
        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, a, b);
        foreach (var group in host.Clusterer.CurrentBubbles.Values)
            foreach (ushort boat in group.SimulatedBoatIndices) host.Handovers.CancelBoat(boat);
        PumpUntilAll(() => host.Database.Items[(uint)ownId].Placement == ItemPlacementKind.Tombstone &&
            leader.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == ownId), 5000, host, a, b);
        Assert(host.Database.Items[(uint)foreignId].Placement == ItemPlacementKind.VesselDeck &&
            host.Database.Items[(uint)foreignId].ItemRevision == 1 &&
            !leader.ReceivedAll.OfType<DespawnObjectMsg>().Any(x => x.InstanceId == foreignId),
            "merging cannot grant the former leader write access to another deck; queued own deletion survives disconnect");
    }
    private static void TestFormerLeaderRepeatedLease(string root, bool confirmed, bool finalTestOnly = false)
    {
        var cfg = new ServerConfig { WorldId = finalTestOnly ? "t16-exact-final" : "t16-repeat-" + confirmed, Port = 0, UseRealStarterWorld = false,
            RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var identityA = IdentityCrypto.GenerateIdentity();
        WorldClientSession Join(uint sid, ClientIdentity identity = null)
        {
            var key = ScopedBegin(host, cfg, wire, sid, Vector3.zero, ship, reuseIdentity: identity);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            var session = host.Sessions.ById[sid];
            Assert(session.Stage == PeerJoinStage.Playing, "scoped admission complete");
            return session;
        }
        var a = Join(80, identityA); var b = Join(81); var c = Join(82);
        long sample = 10000;
        void Elect(WorldClientSession next)
        {
            foreach (var session in host.Sessions.ById.Values)
                session.ScopedLeaseBackoffUntilMs = ReferenceEquals(session, next) ? 0 : long.MaxValue;
            host.Tick(host.ClockMs + 300);
            host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
            Assert(host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == next.NetId, "forced eligible leader " + next.NetId);
        }
        ScopedLease Prepare(WorldClientSession next, bool grant, DeckItemPoseDto[] finalItems = null, Action afterFinal = null)
        {
            Assert(host.Handovers.TryGetActive(ship.BoatIndex, out var pending), "real scoped handover pending");
            if (pending.Stage == HandoverStage.FreezeSent && pending.OldLeaderNetId != 0)
            {
                Assert(host.Sessions.TryGetByNetId(pending.OldLeaderNetId, out var source), "real source session");
                ScopedSend(host, source.SessionId, new VesselHandoverSnapshotMsg { HandoverId = pending.HandoverId,
                    NewEpoch = pending.NewEpoch, BoatIndex = ship.BoatIndex, Generation = ship.Generation,
                    Tick = sample += 1000, RealPos = ship.RealPos, Rot = ship.Rot,
                    RopeLengths = ship.RopeLengths, Moorings = ship.Moorings.ToArray(),
                    LiveItems = finalItems ?? Array.Empty<DeckItemPoseDto>() });
            }
            if (pending.Stage == HandoverStage.FreezeSent && pending.OldLeaderNetId == 0)
                host.Tick(host.ClockMs + cfg.HandoverTimeoutMs + 1);
            var prepare = ScopedSent(wire, next.SessionId, ScopedAuthorityOp.LeasePrepare).Last(e =>
                ScopedAuthorityWire.TryLease(e, out var l) && l.Boat == ship.BoatIndex && l.Epoch == next.Routing.BubbleEpoch);
            Assert(ScopedAuthorityWire.TryLease(prepare, out var lease), "real current LeasePrepare");
            afterFinal?.Invoke();
            if (grant)
            {
                ScopedSend(host, next.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
                Assert(host.CanPublishScopedVessel(next, ship.BoatIndex), "real exact scoped lease committed");
            }
            return lease;
        }
        ItemRecord Deck(int id) => new ItemRecord { ItemId = (uint)id, PrefabIndex = 55, IsSold = true,
            Placement = ItemPlacementKind.VesselDeck, VesselId = ship.VesselId,
            LocalPos = new Vector3(1, 2, 0), LocalRot = Quaternion.identity, Amount = 1, Health = 81 };
        ItemStateMsg Move(int id, float x) => new ItemStateMsg { InstanceId = id, PrefabIndex = 55, Revision = 1,
            Frame = CoordFrame.Boat, BoatIndex = ship.BoatIndex, Pos = new Vector3(x, 2, 0), Rot = Quaternion.identity,
            Sold = true, Amount = 1, Health = 81, Tick = ++sample };
        DespawnObjectMsg Remove(int id) => new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = id };
        for (int id = 4400; id <= 4403; id++) host.Database.Items[(uint)id] = Deck(id);
        var shore = Deck(4404); shore.Placement = ItemPlacementKind.WorldShore; shore.VesselId = Guid.Empty;
        shore.LocalPos = ship.RealPos; host.Database.Items[4404] = shore;
        var shoreMove = shore.Clone(); shoreMove.ItemId = 4405; host.Database.Items[4405] = shoreMove;
        if (finalTestOnly)
            for (int id = 4420; id <= 4424; id++) host.Database.Items[(uint)id] = Deck(id);
        Elect(a); var aFirst = Prepare(a, true);
        Elect(b);
        if (finalTestOnly)
        {
            // A's exact final overlay moves the same deck rows before B receives
            // authority. It is not a newer observation from B. Keep a removal
            // received while frozen and a move received after Final, but not a
            // stale move which would undo a later Final pose or B's write.
            var deckIds = Enumerable.Range(4420, 5).Select(id => new DeckItemPoseDto { ItemId = (uint)id,
                PrefabIndex = 55, ItemRevision = 1, LocalPos = new Vector3(25, 2, 0), LocalRot = Quaternion.identity }).ToArray();
            ScopedSend(host, a.SessionId, Remove(4420));
            ScopedSend(host, a.SessionId, Move(4422, 66));
            ScopedSend(host, a.SessionId, Remove(4423));
            var tiedOlder = Move(4424, 67); tiedOlder.Tick = sample + 1000;
            ScopedSend(host, a.SessionId, tiedOlder);
            Assert(host.Database.Items[4420].Placement == ItemPlacementKind.VesselDeck && host.Handovers.HasActiveHandover(ship.BoatIndex),
                "awaiting handover before applying queued changes");
            Prepare(b, true, deckIds, () =>
            {
                var tiedNewer = Move(4421, 26); tiedNewer.Tick = sample - 1;
                ScopedSend(host, a.SessionId, tiedNewer);
            });
            Assert(host.Database.Items[4420].LocalPos.Equals(deckIds[0].LocalPos) &&
                host.Database.Items[4421].LocalPos.Equals(deckIds[1].LocalPos), "real Final committed to canonical deck before late queue settles");
            ScopedSend(host, b.SessionId, Move(4423, 27));
            host.Tick(host.ClockMs + 1);
            WorldPortCatalog.ConvertHullLocalToBodyLocal(ship.PrefabIndex, new Vector3(26, 2, 0), Quaternion.identity, out var latestFormer, out _);
            WorldPortCatalog.ConvertHullLocalToBodyLocal(ship.PrefabIndex, new Vector3(27, 2, 0), Quaternion.identity, out var latestNew, out _);
            Assert(host.Database.Items[4420].Placement == ItemPlacementKind.Tombstone,
                "the old leader's own committed Final may not discard an otherwise valid late removal");
            Assert(host.Database.Items[4421].LocalPos.Equals(latestFormer), "a newer late move after Final survives pending handover");
            Assert(host.Database.Items[4422].LocalPos.Equals(deckIds[2].LocalPos) &&
                host.Database.Items[4424].LocalPos.Equals(deckIds[4].LocalPos),
                "an older late move, even at the same tick before Final, may not undo the exact Final");
            Assert(host.Database.Items[4423].Placement == ItemPlacementKind.VesselDeck && host.Database.Items[4423].LocalPos.Equals(latestNew),
                "the new leader still wins after its first accepted same-revision movement");
            return;
        }
        Prepare(b, true);
        ScopedSend(host, b.SessionId, Move(4400, 11)); ScopedSend(host, b.SessionId, Move(4401, 12));
        ScopedSend(host, b.SessionId, Move(4402, 13)); ScopedSend(host, b.SessionId, Move(4403, 14));
        var changed = host.Database.Items[4401].LocalPos;
        var changedOther = host.Database.Items[4403].LocalPos;
        Assert(!changed.Equals(new Vector3(1, 2, 0)), "B really moved the old item at the same revision");
        Elect(a); var aAgain = Prepare(a, false);
        Assert(!aAgain.Equals(aFirst), "distinct generation of the leader lease");
        // Neither the old proof nor the right body on the wrong ordered lane
        // is the new queue barrier. A packet already in the first queue arrives
        // before any genuine LeaseReady from the second tenure.
        ScopedSend(host, a.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, aFirst));
        ScopedSend(host, a.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, aAgain), PeerExt.BulkStateChannel);
        ScopedSend(host, a.SessionId, Remove(4400)); ScopedSend(host, a.SessionId, Move(4401, 77));
        Assert(!host.CanPublishScopedVessel(a, ship.BoatIndex) && host.Database.Items[4400].Placement == ItemPlacementKind.VesselDeck &&
            host.Database.Items[4401].LocalPos.Equals(changed), "old/wrong-lane readiness cannot allow old in-flight actions while preparing");
        if (confirmed)
        {
            ScopedSend(host, a.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, aAgain));
            Assert(host.CanPublishScopedVessel(a, ship.BoatIndex), "A acknowledged the exact new lease on Interactive");
        }
        Elect(c); Prepare(c, true);
        // Without confirmed readiness, these can still be first-tenure
        // packets. With readiness, a new reliable packet cannot precede it.
        ScopedSend(host, a.SessionId, Remove(4400)); ScopedSend(host, a.SessionId, Move(4401, 88));
        ScopedSend(host, a.SessionId, Remove(4402)); ScopedSend(host, a.SessionId, Move(4403, 89));
        ScopedSend(host, a.SessionId, Remove(4404));
        var oldShoreMove = Move(4405, 96); oldShoreMove.Frame = CoordFrame.World; oldShoreMove.BoatIndex = ushort.MaxValue;
        ScopedSend(host, a.SessionId, oldShoreMove);
        Assert(host.Database.Items[4400].Placement == (confirmed ? ItemPlacementKind.Tombstone : ItemPlacementKind.VesselDeck) &&
            host.Database.Items[4402].Placement == (confirmed ? ItemPlacementKind.Tombstone : ItemPlacementKind.VesselDeck) &&
            host.Database.Items[4401].LocalPos.Equals(changed) != confirmed &&
            host.Database.Items[4403].LocalPos.Equals(changedOther) != confirmed &&
            host.Database.Items[4404].Placement == ItemPlacementKind.WorldShore &&
            host.Database.Items[4405].LocalPos.Equals(shore.LocalPos),
            "repeat-cut mutations require the exact newer Interactive lease barrier, including shore without proof");
        if (confirmed) return;

        // Reconnecting creates a fresh transport session. Packets to the old
        // connection cannot touch the new one; its first tenure still works.
        host.OnPeerDisconnected(a.SessionId, "repeat test reconnect");
        var again = Join(83, identityA);
        Elect(again); Prepare(again, true);
        host.Database.Items[4410] = Deck(4410); host.Database.Items[4411] = Deck(4411);
        Elect(c); Prepare(c, true);
        ScopedSend(host, a.SessionId, Remove(4410)); ScopedSend(host, a.SessionId, Move(4411, 70));
        Assert(host.Database.Items[4410].Placement == ItemPlacementKind.VesselDeck &&
            host.Database.Items[4411].LocalPos.Equals(new Vector3(1, 2, 0)), "old connection cannot alter the fresh session's cut");
        ScopedSend(host, again.SessionId, Remove(4410)); ScopedSend(host, again.SessionId, Move(4411, 90));
        Assert(host.Database.Items[4410].Placement == ItemPlacementKind.Tombstone &&
            !host.Database.Items[4411].LocalPos.Equals(new Vector3(1, 2, 0)), "fresh connection's first proven departed lease is independent");
    }
}
