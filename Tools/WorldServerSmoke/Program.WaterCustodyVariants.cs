using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;
using static SailwindCoop.Net.NativeWaterProjection;

internal static partial class Program
{
    private enum WaterStep { Pour, Stow, Withdraw, Throw, Pickup }

    private static void RunWaterCustodyVariants(string root)
    {
        foreach (bool guest in new[] { false, true })
        {
            string who = guest ? "guest" : "leader";
            Test("Water custody replicas: " + who + " acts without waiting, both clients converge",
                () => TestWaterReplicas(root, guest, pumpEachStep: false, delayMs: 0, marketLate: false, loseAcks: false));
            Test("Water custody replicas: " + who + " at 40 ms per step",
                () => TestWaterReplicas(root, guest, pumpEachStep: true, delayMs: 40, marketLate: false, loseAcks: false));
            Test("Water custody replicas: " + who + ", receipts arrive after every move and first ACKs are lost",
                () => TestWaterReplicas(root, guest, pumpEachStep: true, delayMs: 40, marketLate: true, loseAcks: true));
            Test("Water custody replicas: bottle thrown by " + who + " and caught by the other player before the receipt",
                () => TestWaterReplicas(root, guest, pumpEachStep: true, delayMs: 0, marketLate: true, loseAcks: true, otherCatches: true));
            foreach (WaterStep step in Enum.GetValues(typeof(WaterStep)))
                foreach (bool saved in new[] { false, true })
                    Test("Water custody restart after " + step + " by " + who + (saved ? ", checkpointed" : ", journal only"),
                        () => TestWaterRestart(root, guest, step, saved));
        }
        Test("Water custody on a moving deck across a change of simulator", () => TestWaterDeckLeaderChange(root));
    }

    // What one game client knows about one container. Ordering runs through the shipped gate and receipt
    // witness; only the Unity object behind them is replaced by fields.
    private sealed class WaterReplica
    {
        internal uint Id, Holder, Revision = 1, AckActor, AckRequest;
        internal int Prefab, Slot = -1;
        internal float Water;
        internal ushort Boat = ushort.MaxValue;
        internal Vector3 Pos;
        internal readonly ItemStateGate Gate = new ItemStateGate();
        internal ReceiptWitness Witness;
        internal (float, uint, int, ushort) Sent;
        internal (float, uint, int, ushort) Semantic => (Water, Holder, Slot, Boat);

        internal void Project(uint revision, float water)
        {
            var choice = Witness.Select(Gate.Version, revision, Water == water, placementPending: false);
            if (choice == ReceiptProjection.Apply)
            {
                Water = water;
                var next = Gate.CaptureSnapshot();
                next.Revision = Math.Max(next.Revision, revision);
                next.HaveState = true;
                Gate.Commit(next);
                Revision = Math.Max(Revision, revision);
            }
            Witness.ObserveReceipt(revision);
        }
    }

    private sealed class WaterClient
    {
        internal readonly WorldServerHost Host;
        internal readonly CapturingTransport Wire;
        internal readonly WorldClientSession Session;
        internal readonly Dictionary<uint, WaterReplica> Items = new Dictionary<uint, WaterReplica>();
        internal readonly List<ItemStateMsg> Authored = new List<ItemStateMsg>();
        private readonly List<CapturingTransport.CapturedPacket> _inbox = new List<CapturingTransport.CapturedPacket>();
        private readonly ObserverInbox _observed = new ObserverInbox();
        private int _cursor;
        private uint _request = 50;
        internal bool LoseAcks;

        internal WaterClient(WorldServerHost host, CapturingTransport wire, WorldClientSession session)
        { Host = host; Wire = wire; Session = session; _cursor = wire.Sent.Count; }

        internal bool Simulates => Session.Routing.IsBubbleLeader;
        internal Scope Scope
        {
            get
            {
                var b = Host.Clusterer.CurrentBubbles[Session.Routing.BubbleId];
                return new Scope(Host.Database.WorldEpoch, b.BubbleId, b.BubbleEpoch, b.LeaderNetId);
            }
        }

        internal void Send(INetMessage msg) => ScopedSend(Host, Session.SessionId, msg, PeerExt.InteractiveChannel);

        internal void Pour(uint source, uint target, uint operation)
        {
            var from = Items[source]; var into = Items[target];
            var intent = new NativeWaterCommitWire.Intent(Scope, Session.NetId, operation, source, from.Prefab, target, into.Prefab);
            Send(NativeWaterCommitWire.Pack(intent));
            if (Simulates) Propose(intent);
        }

        private void Propose(NativeWaterCommitWire.Intent intent)
        {
            var from = Items[intent.Source]; var into = Items[intent.Target];
            Send(NativeWaterCommitWire.Pack(new Proposal(intent.Authority, intent.Actor, intent.Operation,
                new Endpoint(from.Id, from.Prefab, from.Revision, from.Water),
                new Endpoint(into.Id, into.Prefab, into.Revision, into.Water), 5, .8f)));
        }

        internal void Move(uint id, ItemAction action, int slot = -1, ushort boat = ushort.MaxValue, Vector3? pos = null)
        {
            var row = Items[id];
            Place(row, action, slot, Session.NetId, boat, pos ?? row.Pos);
            if (Simulates) { Publish(row, force: true); return; }
            row.Gate.Begin(++_request);
            Send(new ItemRequestMsg { Action = action, InstanceId = (int)id, PrefabIndex = row.Prefab, InventorySlot = slot,
                RequestId = _request, KnownRevision = row.Gate.Version, Sold = true, Amount = 1, Health = row.Water,
                Frame = boat == ushort.MaxValue ? CoordFrame.World : CoordFrame.Boat, BoatIndex = boat,
                Pos = row.Pos, Rot = Quaternion.identity });
        }

        private static void Place(WaterReplica row, ItemAction action, int slot, uint actor, ushort boat, Vector3 pos)
        {
            row.Holder = action == ItemAction.Drop ? 0 : actor;
            row.Slot = action == ItemAction.Inventory ? slot : -1;
            row.Boat = boat;
            row.Pos = pos;
        }

        internal void Publish(WaterReplica row, bool force = false)
        {
            if (row.Sent.Equals(row.Semantic) && !force) return;
            if (!row.Sent.Equals(row.Semantic)) row.Revision++;
            row.Sent = row.Semantic;
            bool kettle = row.Prefab >= 382;
            var state = new ItemStateMsg { InstanceId = (int)row.Id, PrefabIndex = row.Prefab, Revision = row.Revision,
                HolderNetId = row.Holder, InventorySlot = row.Slot, Sold = true, Amount = kettle ? 0 : 1, Health = kettle ? 0 : row.Water,
                Requester = row.AckActor, RequestId = row.AckRequest,
                Frame = row.Boat == ushort.MaxValue ? CoordFrame.World : CoordFrame.Boat, BoatIndex = row.Boat,
                Pos = row.Pos, Rot = Quaternion.identity };
            if (kettle)
                state.Details = new ItemDetails { RecipeKind = 2, Water = row.Water, HasCookable = true, CookHeat = .8f };
            Authored.Add(state);
            Send(state);
        }

        // Deliver what the transport handed over, in order per lane. "market: false" keeps that lane in flight.
        internal bool Pump(bool market = true)
        {
            for (; _cursor < Wire.Sent.Count; _cursor++)
                if (Wire.Sent[_cursor].SessionId == Session.SessionId) _inbox.Add(Wire.Sent[_cursor]);
            var ready = _inbox.Where(p => market || p.Channel != PeerExt.MarketChannel).ToArray();
            _inbox.RemoveAll(p => market || p.Channel != PeerExt.MarketChannel);
            foreach (var packet in ready) Receive(packet.Msg);
            return ready.Length != 0;
        }

        private void Receive(INetMessage msg)
        {
            if (msg is RelayStampedEnvelopeMsg relay && relay.InnerMsgType == MsgType.ItemRequest)
            {
                var ask = (ItemRequestMsg)Protocol.ReadBody(MsgType.ItemRequest, new NetDataReader(relay.InnerPayload));
                if (!Simulates || !Items.TryGetValue((uint)ask.InstanceId, out var row)) return;
                if (row.Holder != 0 && row.Holder != relay.TrueSenderNetId) return;
                Place(row, ask.Action, ask.InventorySlot, relay.TrueSenderNetId, ask.BoatIndex, ask.Pos);
                row.AckActor = relay.TrueSenderNetId;
                row.AckRequest = ask.RequestId;
                Publish(row, force: true);
            }
            else if (msg is SpawnObjectMsg spawn)
                Assert(!IsContainer(spawn.PrefabIndex) || Items.ContainsKey((uint)spawn.InstanceId), "no second copy of a container is announced");
            else if (msg is ItemStateMsg state && Items.TryGetValue((uint)state.InstanceId, out var known))
            {
                Assert(state.Health != 5 || known.Prefab != 40 || Host.Database.Items[known.Id].Health == 5, "no relayed state restores poured water");
                if (Simulates || !known.Gate.Receive(state.Revision, state.SampleTick, state.Requester, state.RequestId,
                        Session.NetId, out _, out _)) return;
                known.Holder = state.HolderNetId;
                known.Slot = state.InventorySlot;
                known.Boat = state.Frame == CoordFrame.Boat ? state.BoatIndex : ushort.MaxValue;
                known.Pos = state.Pos;
                known.Water = state.Details?.RecipeKind == 2 ? state.Details.Water : state.Health;
                known.Revision = Math.Max(known.Revision, state.Revision);
                known.Witness.ObserveScalars(state.Revision);
                known.Sent = known.Semantic;
            }
            else if (msg is WorldAdminEnvelopeMsg env) ReceiveWater(env);
        }

        private static bool IsContainer(int prefab) => prefab == 40 || prefab == 382;

        private void ReceiveWater(WorldAdminEnvelopeMsg env)
        {
            var scope = Scope;
            if (NativeWaterCommitWire.TryIntent(env, out var intent) && intent.Authority.Matches(scope) && Simulates) Propose(intent);
            else if (NativeWaterCommitWire.TryDetached(env, out var part) && part.Authority.Matches(scope))
            {
                if (!Simulates) _observed.Enqueue(part);
                else
                {
                    Apply(part);
                    if (!LoseAcks) Send(env);
                    Publish(Items[part.After.Instance]);
                }
            }
            else if (NativeWaterCommitWire.TryCommit(env, out var pair) && pair.Intent.Authority.Matches(scope))
            {
                if (!Simulates) _observed.Enqueue(pair);
                else
                {
                    Items[pair.Source.Instance].Project(pair.Source.Revision, pair.Source.Water);
                    Items[pair.Target.Instance].Project(pair.Target.Revision, pair.Target.Water);
                    if (!LoseAcks) Send(env);
                    Publish(Items[pair.Source.Instance]);
                    Publish(Items[pair.Target.Instance]);
                }
            }
            _observed.Drain(scope, Apply);
        }

        private bool Apply(NativeWaterCommitWire.Detached part)
        {
            Items[part.After.Instance].Project(part.After.Revision, part.After.Water);
            return true;
        }
    }

    private sealed class WaterCrew : IDisposable
    {
        internal WorldServerHost Host;
        internal CapturingTransport Wire;
        internal WaterClient Leader, Peer;
        internal uint Source, Target;
        internal int ItemCount;
        internal string World;
        internal ServerConfig Config;
        internal WaterClient[] Clients => new[] { Leader, Peer };
        internal ItemRecord Bottle => Host.Database.Items[Source];
        internal ItemRecord Kettle => Host.Database.Items[Target];
        public void Dispose() => Host.Dispose();

        internal void Settle(bool market = true)
        {
            for (int i = 0; i < 32; i++)
                if (!(Leader.Pump(market) | Peer.Pump(market))) return;
            throw new Exception("water clients never became quiet");
        }

        internal void Retry() { Host.Tick(Host.CurrentLogicMsExternal() + 1600); Settle(); }

        internal void AssertServer(string stage)
        {
            Assert(Host.Database.Items.Count == ItemCount && Bottle.Health == 0 && Kettle.Health == 5 &&
                Host.Database.Players.Values.Sum(p => p.BeltItemIds.Count(id => id == Source)) ==
                    (Bottle.Placement == ItemPlacementKind.PlayerBelt ? 1 : 0),
                $"{stage}: one bottle of 0 and one kettle of 5 (got {Bottle.Health}/{Kettle.Health}, {Bottle.Placement}@{Bottle.ItemRevision})");
        }

        internal void AssertConverged(string stage, uint holder, int slot)
        {
            AssertServer(stage);
            uint saved = Bottle.HolderPlayerId == Guid.Empty ? 0 :
                Clients.Single(c => c.Session.PlayerId == Bottle.HolderPlayerId).Session.NetId;
            Assert(saved == holder && (slot >= 0 ? Bottle.Placement == ItemPlacementKind.PlayerBelt && Bottle.SlotKey == slot :
                Bottle.Placement == (holder != 0 ? ItemPlacementKind.PlayerHand : ItemPlacementKind.WorldShore)),
                $"{stage}: server custody (got {Bottle.Placement} holder={saved} slot={Bottle.SlotKey})");
            foreach (var c in Clients)
            {
                var b = c.Items[Source]; var k = c.Items[Target];
                Assert(c.Items.Count == 2 && b.Water == 0 && k.Water == 5 && b.Holder == holder && b.Slot == slot,
                    $"{stage}: client {(c.Simulates ? "simulator" : "follower")} sees {b.Water}/{k.Water} holder={b.Holder} slot={b.Slot}");
            }
        }
    }

    private static WaterCrew StartWaterCrew(string root, string key, bool guestActor, bool aboard = false)
    {
        var crew = new WaterCrew { Config = new ServerConfig { WorldId = key, Port = 0, RequireScopedAuthorityV1 = true,
            AtomicNativeWater = true, DurableCommandWorld = true, CheckpointIntervalSeconds = 600 } };
        ItemStateGate.Expired = id => Console.WriteLine("water replica abandoned request " + id);
        crew.World = Path.Combine(root, key);
        var wire = crew.Wire = new CapturingTransport { CaptureEnvelopePayload = true };
        var host = crew.Host = new WorldServerHost(crew.World, wire, crew.Config);
        var ship = aboard ? host.Database.AddStarterVessel(101, new Vector3(20, 0, 20)) : null;
        var spot = ship?.RealPos ?? host.Database.DefaultSpawnPos;
        WorldClientSession Join(uint sid)
        {
            var join = ScopedBegin(host, crew.Config, wire, sid, spot, ship, extraFeatures: HelloExtClientFeatures.ScopedItemStreamsV1);
            ScopedSceneReady(host, join);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, join)));
            return host.Sessions.ById[sid];
        }
        var a = Join(61); var b = Join(62);
        host.Tick(host.ClockMs + 500);
        Assert(a.Routing.BubbleId == b.Routing.BubbleId && a.Routing.IsBubbleLeader != b.Routing.IsBubbleLeader, "one crew, one simulator");
        crew.Leader = new WaterClient(host, wire, a.Routing.IsBubbleLeader ? a : b);
        crew.Peer = new WaterClient(host, wire, a.Routing.IsBubbleLeader ? b : a);
        var actor = (guestActor ? crew.Peer : crew.Leader).Session;
        crew.Source = host.Database.AllocateItemId();
        crew.Target = host.Database.AllocateItemId();
        host.Database.Items[crew.Source] = new ItemRecord { ItemId = crew.Source, PrefabIndex = 40, Health = 5, Amount = 1,
            Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor.PlayerId, LocalPos = spot,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = spot };
        host.Database.Items[crew.Target] = new ItemRecord { ItemId = crew.Target, PrefabIndex = 382, Health = 0,
            Placement = ship == null ? ItemPlacementKind.WorldShore : ItemPlacementKind.VesselDeck,
            VesselId = ship?.VesselId ?? Guid.Empty, LocalPos = ship == null ? spot : new Vector3(1, 2, 3) };
        crew.ItemCount = host.Database.Items.Count;
        foreach (var client in crew.Clients)
        {
            client.Items[crew.Source] = new WaterReplica { Id = crew.Source, Prefab = 40, Water = 5, Holder = actor.NetId, Pos = spot };
            client.Items[crew.Target] = new WaterReplica { Id = crew.Target, Prefab = 382, Water = 0, Pos = spot };
            foreach (var row in client.Items.Values)
            {
                row.Sent = row.Semantic;
                // An earlier guest action is still echoed by the simulator's snapshots of this item.
                if (client == crew.Leader && !guestActor && row.Prefab == 40)
                { row.AckActor = crew.Peer.Session.NetId; row.AckRequest = 9; }
            }
        }
        return crew;
    }

    private static void RunWaterSteps(WaterCrew crew, bool guestActor, WaterStep last, Action<WaterStep> after)
    {
        var actor = guestActor ? crew.Peer : crew.Leader;
        for (var step = WaterStep.Pour; step <= last; step++)
        {
            switch (step)
            {
                case WaterStep.Pour: actor.Pour(crew.Source, crew.Target, 73); break;
                case WaterStep.Stow: actor.Move(crew.Source, ItemAction.Inventory, 2); break;
                case WaterStep.Withdraw: actor.Move(crew.Source, ItemAction.Inventory); break;
                case WaterStep.Throw: actor.Move(crew.Source, ItemAction.Drop, pos: actor.Items[crew.Source].Pos + new Vector3(3, 1, 0)); break;
                case WaterStep.Pickup: actor.Move(crew.Source, ItemAction.Pickup); break;
            }
            after(step);
        }
    }

    private static void TestWaterReplicas(string root, bool guestActor, bool pumpEachStep, int delayMs, bool marketLate, bool loseAcks,
        bool otherCatches = false)
    {
        string key = $"water-replicas-{guestActor}-{pumpEachStep}-{delayMs}-{marketLate}-{otherCatches}";
        using var crew = StartWaterCrew(root, key, guestActor);
        var actor = guestActor ? crew.Peer : crew.Leader;
        var other = guestActor ? crew.Leader : crew.Peer;
        crew.Leader.LoseAcks = loseAcks;
        ulong before = crew.Host.Database.LastOperationId;
        RunWaterSteps(crew, guestActor, otherCatches ? WaterStep.Throw : WaterStep.Pickup, step =>
        {
            if (delayMs != 0) crew.Host.Tick(crew.Host.CurrentLogicMsExternal() + delayMs);
            if (pumpEachStep) crew.Settle(market: !marketLate);
            if (pumpEachStep) crew.AssertServer(step.ToString());
        });
        if (otherCatches)
        {
            other.Move(crew.Source, ItemAction.Pickup);
            crew.Settle(market: false);
            crew.AssertServer("caught by the other player before the receipt");
        }
        crew.Settle();
        crew.Retry(); // the simulator's echo of the withdrawn cut is lost once when loseAcks is set
        crew.Leader.LoseAcks = false;
        crew.Retry();
        crew.Retry();
        uint holder = (otherCatches ? other : actor).Session.NetId;
        crew.AssertConverged("settled", holder, -1);
        Assert(crew.Host.Database.LastOperationId == before + 1, "exactly one durable pour");

        // Everything the simulator ever said about these items, once more and out of time.
        foreach (var stale in crew.Leader.Authored.Take(crew.Leader.Authored.Count - 1).ToArray())
            if (stale.Revision < crew.Host.Database.Items[(uint)stale.InstanceId].ItemRevision)
                crew.Leader.Send(stale);
        crew.Settle();
        crew.AssertConverged("after stale replay", holder, -1);

        int quiet = crew.Wire.Sent.Count;
        crew.Retry();
        Assert(!crew.Wire.Sent.Skip(quiet).Any(p => p.Msg is WorldAdminEnvelopeMsg e &&
            (NativeWaterCommitWire.TryCommit(e, out _) || NativeWaterCommitWire.TryDetached(e, out _))), "observed receipts stop repeating");
        // The next ordinary change of the same bottle is not held by a leftover fence.
        actor = otherCatches ? other : actor;
        actor.Move(crew.Source, ItemAction.Inventory, 3);
        crew.Settle();
        crew.AssertConverged("later stow", holder, 3);
    }

    private static void TestWaterRestart(string root, bool guestActor, WaterStep last, bool saved)
    {
        Guid owner;
        string world;
        ServerConfig cfg;
        uint source, target;
        Guid[] players;
        int count;
        using (var crew = StartWaterCrew(root, $"water-restart-{guestActor}-{last}-{saved}", guestActor))
        {
            Assert(crew.Host.WriteEmbeddedCheckpoint() != null, "the full bottle is on disk before the pour");
            RunWaterSteps(crew, guestActor, last, _ => crew.Settle(market: false));
            crew.AssertServer(last.ToString());
            if (saved) Assert(crew.Host.WriteEmbeddedCheckpoint() != null, "checkpoint after " + last);
            (world, cfg, source, target, count) = (crew.World, crew.Config, crew.Source, crew.Target, crew.ItemCount);
            owner = (guestActor ? crew.Peer : crew.Leader).Session.PlayerId;
            players = crew.Clients.Select(c => c.Session.PlayerId).ToArray();
            crew.Host.SimulateCrashDispose();
        }
        using var reopened = new WorldServerHost(world, new CapturingTransport(), cfg);
        var db = reopened.Database;
        bool belted = saved && last == WaterStep.Stow;
        var bottle = db.Items[source];
        Assert(db.Items.Count == count && bottle.Health == 0 && db.Items[target].Health == 5 &&
            bottle.Placement == (belted ? ItemPlacementKind.PlayerBelt : ItemPlacementKind.WorldShore) &&
            db.Players.Values.Sum(p => p.BeltItemIds.Count(id => id == source)) == (belted ? 1 : 0) &&
            (!belted || db.Players[owner].BeltItemIds[2] == source),
            $"restart keeps one empty bottle in one place (got {bottle.Health}/{db.Items[target].Health} {bottle.Placement})");
        foreach (var player in players)
        {
            var cut = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(player, db.ServerTick)).Items;
            Assert(cut.Count(i => i.ItemId == source) == (belted && player != owner ? 0 : 1) &&
                cut.Count(i => i.ItemId == target) == 1 && cut.Where(i => i.ItemId == source).All(i => i.Health == 0) &&
                cut.Single(i => i.ItemId == target).Health == 5, "each returning client loads the same ids and volumes");
        }
    }

    private static void TestWaterDeckLeaderChange(string root)
    {
        using var crew = StartWaterCrew(root, "water-moving-deck", guestActor: true, aboard: true);
        var host = crew.Host; var wire = crew.Wire;
        var ship = host.Database.Vessels[crew.Kettle.VesselId];
        uint generation = ship.Generation;
        var kettleLocal = crew.Kettle.LocalPos;
        ScopedLease Grant(WaterClient client, uint after)
        {
            // A deck row added after an offer retires it; the server answers with a newer one.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                foreach (var offer in ScopedSent(wire, client.Session.SessionId, ScopedAuthorityOp.LeasePrepare).Reverse())
                {
                    if (!ScopedAuthorityWire.TryLease(offer, out var lease) || lease.Boat != ship.BoatIndex || lease.Transfer <= after) continue;
                    ScopedSend(host, client.Session.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
                    if (host.CanPublishScopedVessel(client.Session, ship.BoatIndex)) return lease;
                    break;
                }
                host.Tick(host.CurrentLogicMsExternal() + 600);
            }
            throw new Exception("simulator never received the hull lease");
        }
        foreach (var client in crew.Clients) client.Items[crew.Target].Boat = ship.BoatIndex;
        var first = Grant(crew.Leader, 0);
        var former = crew.Leader; var actor = crew.Peer;
        actor.Pour(crew.Source, crew.Target, 73);
        actor.Move(crew.Source, ItemAction.Inventory, 2);
        crew.Settle(market: false);
        crew.AssertServer("poured and stowed under the first lease");
        actor.Move(crew.Source, ItemAction.Inventory);
        crew.Settle(market: false);
        Assert(crew.Bottle.Placement == ItemPlacementKind.PlayerHand && crew.Bottle.ItemRevision == 3, "withdrawn, receipts still in flight");

        // The previous simulator stays connected but can no longer lead.
        former.Session.ScopedLeaseBackoffUntilMs = long.MaxValue;
        host.StepClustering(host.CurrentLogicMsExternal() + 100, forceRun: true);
        Assert(actor.Simulates && !former.Simulates && actor.Session.Routing.BubbleEpoch != first.Epoch, "the pouring guest now leads");
        crew.Leader = actor; crew.Peer = former;
        ItemStateMsg Deck(uint revision, float water, Vector3 local) => new ItemStateMsg { InstanceId = (int)crew.Source, PrefabIndex = 40,
            Revision = revision, InventorySlot = -1, Sold = true, Amount = 1, Health = water,
            Frame = CoordFrame.Boat, BoatIndex = ship.BoatIndex, Pos = local, Rot = Quaternion.identity };
        var local = new Vector3(2, 1, -4);
        former.Send(Deck(4, 5, local)); // delayed packet of the retired lease
        Assert(crew.Bottle.Placement == ItemPlacementKind.PlayerHand && crew.Bottle.ItemRevision == 3, "a retired simulator cannot drop the bottle");
        actor.Send(Deck(4, 5, local)); // the hull, parent of this pose, has not been handed over yet
        Assert(crew.Bottle.Placement == ItemPlacementKind.PlayerHand && crew.Bottle.ItemRevision == 3 && crew.Kettle.LocalPos == kettleLocal,
            "no deck placement before its hull is ready");

        var freeze = wire.Sent.Where(p => p.SessionId == former.Session.SessionId).Select(p => p.Msg)
            .OfType<VesselHandoverFreezeMsg>().Last(f => f.BoatIndices.Contains(ship.BoatIndex));
        var moved = ship.RealPos + new Vector3(140, 0, 35);
        former.Send(new VesselHandoverSnapshotMsg { HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch, Generation = generation,
            BoatIndex = ship.BoatIndex, Tick = 20000, RealPos = moved, Rot = new Quaternion(0, .7071068f, 0, .7071068f), LinearVel = new Vector3(4, 0, 0),
            LiveItems = new[] { new DeckItemPoseDto { ItemId = crew.Source, PrefabIndex = 40, ItemRevision = 9, LocalPos = local } } });
        Grant(actor, first.Transfer);
        Assert(ship.RealPos == moved && ship.Generation == generation && crew.Bottle.Placement == ItemPlacementKind.PlayerHand &&
            crew.Bottle.HolderPlayerId == actor.Session.PlayerId && crew.Kettle.LocalPos == kettleLocal,
            "the moving hull changed hands without taking the bottle out of the hand");

        crew.Settle(); // old-scope receipts arrive now and must not be applied or acknowledged
        crew.Retry();
        crew.Retry();
        crew.AssertConverged("new simulator", actor.Session.NetId, -1);
        former.Send(Deck(40, 5, local + Vector3.one));
        actor.Move(crew.Source, ItemAction.Drop, boat: ship.BoatIndex, pos: local);
        crew.Settle();
        crew.AssertServer("dropped on the deck");
        WorldPortCatalog.ConvertHullLocalToBodyLocal(ship.PrefabIndex, local, Quaternion.identity, out var body, out _);
        var seen = former.Items[crew.Source];
        Assert(crew.Bottle.Placement == ItemPlacementKind.VesselDeck && crew.Bottle.VesselId == ship.VesselId && crew.Bottle.LocalPos == body &&
            crew.Bottle.ItemRevision == actor.Items[crew.Source].Revision && seen.Revision == crew.Bottle.ItemRevision &&
            seen.Pos == local && seen.Boat == ship.BoatIndex && seen.Holder == 0 && seen.Slot == -1 && seen.Water == 0 &&
            ship.Generation == generation && ship.RealPos == moved,
            "id, hull, slot, revision and hull-local pose agree at one cut");
    }
}
