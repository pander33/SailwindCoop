using System;
using System.Collections.Generic;
using System.Linq;
using OpenWorldSample;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    // The world operation half of a sample player: the real client over the real wire, with packets the test can lose.
    private partial class SamplePlayer : IModWorldOperationPort
    {
        private readonly ModWorldOperationsClient _operations;
        internal bool LoseRequests, LoseReplies;
        internal int Faults, Questions;
        internal int Offers; // Requests that reached the server and may change something.
        internal readonly Dictionary<uint, uint> Stale = new Dictionary<uint, uint>(); // What this game still believes about an item.

        public IModWorldOperations Operations => _operations;
        double IModWorldOperationPort.Now => _now;
        bool IModWorldOperationPort.TryGetRoute(bool forWrite, out ModWorldOperationRoute route)
        {
            route = new ModWorldOperationRoute(this, 1, Sid, _host.Database.WorldId, _host.Database.WorldEpoch, Player, 0, Net, _bubble, _epoch);
            return Connected && !Inactive;
        }
        uint? IModWorldOperationPort.ObserveItemRevision(ModWorldOperationRoute route, uint item) => Stale.TryGetValue(item, out uint old) ? old :
            _host.Database.Items.TryGetValue(item, out ItemRecord r) && r.Placement != ItemPlacementKind.Tombstone ? r.ItemRevision : (uint?)null;
        Vector3 IModWorldOperationPort.ToRealShore(ModWorldOperationRoute route, Vector3 local) => SailwindCoop.ModBridge.CoopModBridge.ToRealPos(local);
        double? IModWorldOperationPort.ReadSharedGameHours(ModWorldOperationRoute route) => Hours;
        bool IModWorldOperationPort.TrySend(ModWorldOperationRoute route, bool statusOnly, byte[] payload)
        {
            if (LoseRequests) return true;
            if (statusOnly) Questions++; else Offers++;
            SendModWireMsg(_host, Sid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToWorldServer, PeerNetId = Net, ModId = ModId,
                BubbleEpoch = statusOnly ? 0u : _epoch, MessageId = Wire.RequestId, Payload = payload });
            return true;
        }

        private void ReadOperation(ModPacketReliableMsg packet)
        {
            if (LoseReplies || packet.MessageId != Wire.ResponseId) return;
            Assert(Wire.TryRead(packet.Payload, out Wire.Reply reply), "The reply decodes");
            ((IModWorldOperationPort)this).TryGetRoute(false, out var route);
            _operations.Observe(route, reply);
        }

        private void TickOperations()
        {
            var callbacks = new List<Action>();
            _operations.Collect(false, callbacks);
            foreach (Action run in callbacks)
                try { run(); } catch (InvalidOperationException) { Faults++; } // Co-op logs a failing author callback and goes on.
        }

        internal byte[] GlobalState(ushort key) => _cache.TryGetValue(ModStateKeyRef.Global() + "/" + key, out ModStateDeltaEntry e) ? e.Value : null;
    }

    /// <summary>One started game with the author sample's paid actions. What it saved outlives it.</summary>
    private sealed class Trader
    {
        internal readonly SamplePlayer Game;
        internal readonly SavedWorldActions Actions;
        internal readonly List<(Guid Id, byte Status, uint[] Created, string Error)> Done = new List<(Guid, byte, uint[], string)>();
        internal int SavesLeft = int.MaxValue; // How many more notes the disk accepts.
        internal Action Handler = () => { };

        internal Trader(SamplePlayer game, Dictionary<string, string> disk) : this(game,
            world => disk.TryGetValue(world + "/" + game.Player, out string text) ? text : null,
            (world, text) => { disk[world + "/" + game.Player] = text; return true; }) { }

        internal Trader(SamplePlayer game, Func<Guid, string> load, Func<Guid, string, bool> save)
        {
            Game = game;
            Actions = new SavedWorldActions(game.Name, 1, 6.0, () => game.GlobalState(SavedWorldActions.WorldMark), load,
                (world, text) => SavesLeft-- > 0 && save(world, text),
                (id, status, created, error) => { Done.Add((id, status, created, error)); Handler(); }, game.VesselId);
        }

        internal void Run(int seconds) { for (int i = 0; i < seconds; i++) { Actions.Tick(1f); Game.Pump(1); } }
    }

    private sealed class TradeWorld : IDisposable
    {
        internal readonly ModApiSmokeTransport T = new ModApiSmokeTransport();
        internal readonly WorldServerHost Host;
        private readonly ModRegistrationRecord _mod = V5ScopeMod();
        private long _now = 500000L;

        internal TradeWorld(string tempRoot, string name)
        {
            _mod.Flags |= Wire.RegistrationFlag;
            Host = V5Host(tempRoot, T, null, new ServerConfig { WorldId = name, WorldName = name, Port = 0, UseRealStarterWorld = false, ShareMods = false,
                DurableCommandWorld = true, DurableNativeConsumptionV1 = true, CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds = 600 });
        }

        internal Trader Join(uint sid, ClientIdentity who, Vector3 at, Dictionary<string, string> disk, double hours = 30)
        {
            PlayerRecord p = Host.Database.GetOrCreatePlayer(who.PlayerId, "Sailor" + sid, "");
            p.SupportKind = SupportAnchorKind.Shore; p.SupportPos = at;
            uint net = AuthenticateModClient(Host, T, sid, who, "Sailor" + sid, new[] { _mod }, out bool rejected, null, gameVersion: "1.0.5",
                coreFeatures: HelloExtClientFeatures.NativeConsumptionV1, nativeDomains: NativeDomainContract.Meals);
            Assert(net != 0 && !rejected, "Player admitted: " + string.Join(";", T.Disconnects.Select(d => d.Detail)));
            SendModWireMsg(Host, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity });
            Step();
            var trader = new Trader(new SamplePlayer(Host, T, sid, net, who.PlayerId, _mod.ModId, hours), disk);
            trader.Game.Pump(1);
            return trader;
        }

        internal void Step(int seconds = 1) { for (int i = 0; i < seconds * 4; i++) Host.StepClustering(_now += 250L, forceRun: true); }
        internal int Money(Trader who) => Host.Economy.ResolveActiveWallet(Host.Database.Players[who.Game.Player], out _)[0];
        internal void Give(uint id, Guid holder, Vector3 at) => Host.Database.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = 89, LocalPos = at, LastConfirmedPos = at,
            Placement = holder == Guid.Empty ? ItemPlacementKind.WorldShore : ItemPlacementKind.PlayerHand, HolderPlayerId = holder };
        internal bool Gone(uint id) => Host.Database.Items[id].Placement == ItemPlacementKind.Tombstone;
        internal int Items => Host.Database.Items.Values.Count(i => i.Placement != ItemPlacementKind.Tombstone);
        internal Guid Owner(string place) => Host.ModApi.TryGetScene(place, _mod.ModId, SavedWorldActions.HouseOwner, out byte[] v, out _) ? new Guid(v.Skip(9).ToArray()) : Guid.Empty;
        internal bool HasTimer(uint item) => Host.ModApi.TryGetItem(item, _mod.ModId, 1, out byte[] v, out _) && BitConverter.ToDouble(v, 9) == 6.0;
        public void Dispose() => Host.Dispose();
    }

    // The sample's paid actions on the real server: a place and an exchange, rivals, refusals, lost messages, a closed
    // game and a crash of the server. Players stand in different archipelagos unless they fight for one item.
    private static void TestModApiV5AuthorActions(string tempRoot)
    {
        const string name = "v5-author-actions";
        const byte applied = 0, rejected = 2, conflict = 3;
        const uint last = 912;
        ClientIdentity idA = IdentityCrypto.GenerateIdentity(), idB = IdentityCrypto.GenerateIdentity();
        Vector3 west = new Vector3(2f, 0f, 2f), east = new Vector3(50000f, 0f, 0f);
        var disk = new Dictionary<string, string>();
        var games = new List<Trader>();
        bool NothingSaved(Trader t) => t.Actions.Unfinished == 0 && disk.Where(f => f.Key.EndsWith("/" + t.Game.Player)).All(f => f.Value.Length == 0);
        Trader Enter(TradeWorld w, uint sid, ClientIdentity who, Vector3 at, double hours)
        {
            Trader t = w.Join(sid, who, at, disk, hours);
            games.Add(t);
            t.Run(8);
            return t;
        }

        Guid lostBuy, lostSwap, unsent;
        uint[] made;
        var world = new TradeWorld(tempRoot, name);
        ushort boat = world.Host.Database.Vessels.Values.First().BoatIndex;
        try
        {
            Trader a = Enter(world, 10, idA, west, 30), b = Enter(world, 11, idB, east, 30);
            Assert(a.Actions.Ready && b.Actions.Ready && a.Game.GlobalState(SavedWorldActions.WorldMark).SequenceEqual(b.Game.GlobalState(SavedWorldActions.WorldMark)),
                "Both groups agree on one mark of this world");
            world.Host.Database.Players[idA.PlayerId].Currencies[0] = 1000; world.Host.Database.Players[idB.PlayerId].Currencies[0] = 1000;
            const uint compass = 910, loose = 911;
            world.Give(compass, idA.PlayerId, west); world.Give(loose, Guid.Empty, west); world.Give(last, idA.PlayerId, west);
            world.Host.WriteEmbeddedCheckpoint();

            // Success, and a rival who is far away and has not heard of it.
            Assert(a.Actions.TryBuyPlace("harbour-house", 0, 500, idA.PlayerId, out Guid first) && b.Actions.TryBuyPlace("harbour-house", 0, 500, idB.PlayerId, out _),
                "Both offer to buy one house");
            Assert(a.Actions.Unfinished == 1 && !NothingSaved(a), "The purchase is saved while its outcome is unknown");
            a.Run(1); b.Run(1);
            Assert(a.Done.Single().Id == first && a.Done[0].Status == applied && b.Done.Single().Status == conflict, "One buyer wins: " + b.Done[0].Error);
            Assert(world.Money(a) == 500 && world.Money(b) == 1000 && world.Owner("harbour-house") == idA.PlayerId && NothingSaved(a) && NothingSaved(b),
                "One charge, one owner, and nothing is left to finish");

            // Not enough money.
            Assert(b.Actions.TryBuyPlace("mill", 0, 1001, idB.PlayerId, out _), "An expensive place is offered");
            b.Run(1);
            Assert(b.Done.Last().Status == rejected && world.Money(b) == 1000 && world.Owner("mill") == Guid.Empty && NothingSaved(b), "A refusal changes nothing: " + b.Done.Last().Error);

            // An exchange, an input that is gone, and a rival who still sees it.
            int before = world.Items;
            WorldClientSession hands = world.Host.Sessions.ById[10];
            hands.PublicHands = new List<PublicHandSample> { new PublicHandSample { State = new ItemStateMsg { InstanceId = (int)compass } } };
            int beforeMissingTarget = a.Game.Offers;
            Assert(!a.Actions.TryExchange(compass, 80, 82, ushort.MaxValue, west, out _) && a.Game.Offers == beforeMissingTarget && NothingSaved(a),
                "An unresolved vessel has no paid offer or saved intent");
            Assert(a.Actions.TryExchange(compass, 80, 82, boat, new Vector3(1f, 0f, 1f), out _), "One item is offered for two");
            a.Run(1);
            var swap = a.Done.Last();
            Assert(swap.Status == applied && swap.Created.Length == 2 && world.Gone(compass) && world.Items == before + 1 && swap.Created.All(world.HasTimer) &&
                swap.Created.All(i => world.Host.Database.Items[i].Placement == ItemPlacementKind.VesselDeck), "One item becomes two with their timers: " + swap.Error);
            Assert(hands.PublicHands.Count == 0, "The consumed item is no longer shown in the hand to arriving players");
            Assert(!a.Actions.TryExchange(compass, 80, 82, boat, west, out _) && !a.Actions.TryExchange(99999, 80, 82, boat, west, out _) && NothingSaved(a),
                "A missing item is not even offered");
            a.Game.Stale[compass] = 1;
            Assert(a.Actions.TryExchange(compass, 80, 82, boat, west, out _), "This game has not heard that the item is gone");
            a.Run(1);
            Assert(a.Done.Last().Status == conflict && world.Items == before + 1, "The server refuses a missing item: " + a.Done.Last().Error);

            // Two players beside one loose item.
            SendModWireMsg(world.Host, 11, new PlayerStateMsg { NetId = b.Game.Net, Frame = CoordFrame.World, Pos = west, Rot = Quaternion.identity });
            world.Step(12); a.Run(1); b.Run(1);
            uint chosen = world.Host.ModAuthorityFor(new ModStateKey { Scope = ModStateScope.Item, ModId = a.Game.ModId, EntityUInt = loose });
            Trader near = chosen == a.Game.Net ? a : b, rival = near == a ? b : a;
            Assert(near.Game.Net == chosen, "One of them answers for the loose item: " + chosen + " of " + a.Game.Net + "/" + b.Game.Net);
            before = world.Items;
            near.Game.Stale[loose] = rival.Game.Stale[loose] = 1;
            Assert(near.Actions.TryExchange(loose, 80, 82, null, new Vector3(3f, 0f, 3f), out _) && rival.Actions.TryExchange(loose, 80, 82, null, west, out _), "Both offer it");
            near.Run(1); rival.Run(1);
            Assert(near.Done.Last().Status == applied && rival.Done.Last().Status == conflict && world.Items == before + 1 && world.Gone(loose),
                "One item is exchanged once: " + near.Done.Last().Error + "/" + rival.Done.Last().Error);
            Vector3 ashore = world.Host.Database.Items[near.Done.Last().Created[0]].LocalPos;
            Assert(ashore.x == 103f && ashore.z == 3f, "A shore position is stored independently of the floating origin");

            // The disk refuses the note: nothing is sent.
            int offers = a.Game.Offers;
            a.SavesLeft = 0;
            Assert(!a.Actions.TryBuyPlace("inn", 0, 100, idA.PlayerId, out _) && a.Game.Offers == offers && a.Actions.Unfinished == 0, "No note, no purchase");
            a.SavesLeft = int.MaxValue;

            // The answer is lost, but the game keeps running: the same action is asked about, never paid twice.
            a.Game.LoseReplies = true;
            Assert(a.Actions.TryBuyPlace("inn", 0, 100, idA.PlayerId, out Guid inn), "A purchase whose answer is lost");
            a.Run(1);
            Assert(world.Money(a) == 400 && a.Actions.Unfinished == 1, "The server has it, the player does not know");
            a.Game.Hours = 31;
            a.Run(75); // The offer, the question and the repeat all stay without an answer.
            Assert(a.Game.Offers == offers + 2 && world.Money(a) == 400, "The repeat is the same offer: " + a.Game.Offers);
            a.Game.LoseReplies = false;
            a.Run(75);
            Assert(a.Done.Last().Id == inn && a.Done.Last().Status == applied && world.Money(a) == 400 && NothingSaved(a), "One charge under the first ID");

            // Three actions are open when the server and both games stop: two were applied, one never arrived.
            a.Game.LoseReplies = true;
            Assert(a.Actions.TryBuyPlace("tower", 0, 150, idA.PlayerId, out lostBuy) & a.Actions.TryExchange(last, 80, 82, boat, west, out lostSwap), "Two answers are lost");
            Guid originalVessel = a.Game.VesselId(boat);
            Assert(originalVessel != Guid.Empty && disk.Values.SelectMany(text => text.Split('\n')).Any(line => line.StartsWith(lostSwap.ToString("N") + "|swap|") && line.EndsWith("|" + originalVessel.ToString("N"))), "The pending exchange persists its real vessel GUID");
            a.Game.LoseRequests = true;
            Assert(a.Actions.TryBuyPlace("barn", 0, 50, idA.PlayerId, out unsent), "One request is lost");
            Assert(world.Money(a) == 250 && world.Owner("barn") == Guid.Empty && world.Gone(last), "The server applied two of them");
            made = world.Host.Database.Items.Values.Where(i => i.Placement == ItemPlacementKind.VesselDeck).Select(i => i.ItemId).OrderByDescending(i => i).Take(2).Reverse().ToArray();
        }
        finally { world.Host.SimulateCrashDispose(); foreach (Trader t in games) t.Game.Dispose(); games.Clear(); }

        using (var again = new TradeWorld(tempRoot, name))
        {
            try
            {
                Trader a = again.Join(12, idA, west, disk, 40);
                games.Add(a);
                int items = again.Items;
                a.Game.LoseReplies = true; // Not even the first question is answered, so everything is offered again.
                a.Run(70);
                Assert(a.Actions.Unfinished == 3 && a.Game.Offers >= 3, "The new game knows all three saved actions: " + a.Actions.Unfinished + "/" + a.Game.Offers);
                Assert(again.Money(a) == 200 && again.Owner("barn") == idA.PlayerId && again.Items == items, "Only the action that never arrived is applied now");
                a.Game.LoseReplies = false;
                a.Run(75);
                var done = a.Done.ToDictionary(d => d.Id);
                Assert(done.Count == 3 && a.Done.Count == 3 && done.Values.All(d => d.Status == applied) && NothingSaved(a), "Each saved action ends once: " + string.Join(";", a.Done));
                Assert(done.ContainsKey(lostBuy) && done.ContainsKey(unsent) && done[lostSwap].Created.SequenceEqual(made), "The exchange brings the two IDs it created before the crash");
                Assert(again.Money(a) == 200 && again.Owner("tower") == idA.PlayerId && again.Owner("harbour-house") == idA.PlayerId, "One charge and one owner for each place");
                Assert(!a.Actions.TryExchange(last, 80, 82, boat, west, out _) && again.Items == items, "The exchanged item stays gone");
            }
            finally { foreach (Trader t in games) t.Game.Dispose(); games.Clear(); }
        }

        // The same player in another world: what is unfinished here is not finished there.
        var kept = disk.Keys.Single(k => k.EndsWith("/" + idA.PlayerId));
        disk[kept] = Guid.NewGuid().ToString("N") + "|buy|0|500|" + idA.PlayerId.ToString("N") + "|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("harbour-house")) + "\n";
        using (var other = new TradeWorld(tempRoot, name + "-other"))
        {
            Trader a = Enter(other, 13, idA, west, 30);
            other.Host.Database.Players[idA.PlayerId].Currencies[0] = 1000;
            a.Run(20);
            Assert(a.Actions.Ready && a.Actions.Unfinished == 0 && other.Money(a) == 1000 && other.Owner("harbour-house") == Guid.Empty, "A saved purchase stays in its world");
            a.Game.Dispose();
        }
    }
}
