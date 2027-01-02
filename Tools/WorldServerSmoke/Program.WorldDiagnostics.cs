using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    private static void TestWorldDiagnostics(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "diagnostics", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        string file = Path.Combine(tempRoot, "diagnostics-log", "diagnostics.jsonl");
        var tx = new ModApiSmokeTransport();
        var host = new WorldServerHost(Path.Combine(tempRoot, "diagnostics"), tx, cfg) { Diagnostics = new WorldEventHistory(file, null) };
        try
        {
            uint net = AuthenticateModClient(host, tx, 80, IdentityCrypto.GenerateIdentity(), "Ann", null, out bool rejected);
            Assert(!rejected && WorldPortCatalog.TryGetPort(0, out _), "leader joined");
            WorldPortCatalog.TryGetPort(0, out var port);
            var db = host.Database;
            var ship = db.Vessels.Values.First(v => !v.IsStored);
            ship.RealPos = new Vector3(port.X, 0, port.Z);
            var shore = new Vector3(port.X, 2, port.Z);
            SendModWireMsg(host, 80, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
            for (int i = 0; i < 4; i++) host.Tick(host.ClockMs + 500L);
            Assert(host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == net && b.SimulatedBoatIndices.Contains(ship.BoatIndex)), "active leader of the ship");

            uint Add(int prefab, float x)
            {
                uint id = db.AllocateItemId();
                db.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = prefab, Placement = ItemPlacementKind.WorldShore,
                    LocalPos = shore + new Vector3(x, 0, 0), Health = 100, Amount = 1 };
                return id;
            }
            uint sold = Add(15, 1), lost = Add(16, 2), old = Add(17, 3), cargo = Add(18, 4), delivered = Add(18, 5), stays = Add(19, 6), spare = Add(20, 7), pile = Add(20, 7);
            db.Items[cargo].MissionIndex = db.Items[delivered].MissionIndex = 0;
            foreach (uint id in new[] { sold, lost, old, cargo, delivered, pile })
                SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)id, WalletTrade = id == sold });
            Assert(db.Items[lost].Placement == ItemPlacementKind.Tombstone, "the leader removed the items");
            uint copy = Add(17, 3);
            db.Items[delivered].TombstoneReason = "MissionDeliver";
            SendModWireMsg(host, 80, new WalletDeltaMsg { Seq = 1, Delta = new[] { 5, 0, 0, 0 }, Sale = true, TradeId = Guid.NewGuid(), TradeItems = new[] { sold } });
            host.TickDiagnostics(host.ClockMs + 6000L);

            Row[] Removed() => HistoryRows(file).Where(r => (string)r["kind"] == "item_removed").ToArray();
            string Cause(uint id) => SimpleJson.GetString(Removed().Single(r => Convert.ToInt64(r["itemId"]) == id), "cause", "");
            Assert(Removed().Length == 1 && Cause(sold) == "sold" && SimpleJson.GetString(Removed()[0], "name", "") == "Ann",
                "a paid sale is written at once, everything else waits for a possible payment");
            host.TickDiagnostics(host.ClockMs + WorldServerHost.RemovalVerdictMs + 6000L);
            Assert(Removed().Length == 6 && Cause(lost) == "unknown" && Cause(cargo) == "mission_cargo" && Cause(delivered) == "MissionDeliver",
                "every removal gets one cause, and an unexplained one says so");
            var replaced = Removed().Single(r => Convert.ToInt64(r["itemId"]) == old);
            Assert(Cause(old) == "replaced" && Convert.ToInt64(replaced["newItemId"]) == copy && SimpleJson.GetString(replaced, "leader", "") == "Ann",
                "an item that came back under another number names it and the leader");
            Assert(Cause(pile) == "duplicate" && Convert.ToInt64(Removed().Single(r => Convert.ToInt64(r["itemId"]) == pile)["otherItemId"]) == spare,
                "an equal item that was there before is not a replacement");
            Assert(Removed().All(r => Convert.ToInt64(r["itemId"]) != stays), "a live item is not reported");

            var leaders = HistoryRows(file).Where(r => (string)r["kind"] == "boat_leader" && Convert.ToInt32(r["boat"]) == ship.BoatIndex).ToArray();
            Assert(leaders.Length == 1 && SimpleJson.GetString(leaders[0], "to", "") == "Ann (NetId=" + net + ")", "a ship reports its leader once, not on every tick");

            // The same item disappears, comes back and is sold, all inside one payment window.
            uint twice = Add(16, 30);
            void Remove(bool sale) => SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)twice, WalletTrade = sale });
            Remove(false);
            db.Items[twice].Placement = ItemPlacementKind.WorldShore;
            db.Items[twice].TombstoneReason = "";
            Remove(true);
            SendModWireMsg(host, 80, new WalletDeltaMsg { Seq = 2, Delta = new[] { 5, 0, 0, 0 }, Sale = true, TradeId = Guid.NewGuid(), TradeItems = new[] { twice } });
            host.TickDiagnostics(host.ClockMs + 2 * WorldServerHost.RemovalVerdictMs);
            Assert(Removed().Where(r => Convert.ToInt64(r["itemId"]) == twice).Select(r => (string)r["cause"]).SequenceEqual(new[] { "returned", "sold" }),
                "each removal of one item keeps its own cause");

            // Operation results correlate with despawns in either arrival order, while failed ops and real sales keep precedence.
            uint sliced = Add(37, 40), soupFood = Add(49, 41), soupPot = Add(156, 41.5f), failedOp = Add(41, 42), soldWithOp = Add(44, 43);
            // 1) Operation before despawn -> food_sliced
            SendModWireMsg(host, 80, new ItemOperationResultMsg
            {
                OperationId = 701, Actor = net, Status = ItemOperationBody.Applied,
                Consumed = new[] { (int)sliced },
                Created = new[] { new CreatedItemState { LocalId = 1, State = new ItemStateMsg { PrefabIndex = 357 } } },
            });
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)sliced });
            // 2) Despawn before operation -> soup_ingredient
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)soupFood });
            SendModWireMsg(host, 80, new ItemOperationResultMsg
            {
                OperationId = 702, Actor = net, Status = ItemOperationBody.Applied,
                Consumed = new[] { (int)soupFood },
                Changed = new[] { new ItemStateMsg { InstanceId = (int)soupPot, PrefabIndex = 156 } },
            });
            // 3) Failed operation (PartialFault) must not hide unknown
            SendModWireMsg(host, 80, new ItemOperationResultMsg
            {
                OperationId = 703, Actor = net, Status = ItemOperationBody.PartialFault,
                Consumed = new[] { (int)failedOp },
            });
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)failedOp });
            // 4) Sale still wins over operation_consumed
            SendModWireMsg(host, 80, new ItemOperationResultMsg
            {
                OperationId = 704, Actor = net, Status = ItemOperationBody.Applied,
                Consumed = new[] { (int)soldWithOp },
            });
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)soldWithOp, WalletTrade = true });
            SendModWireMsg(host, 80, new WalletDeltaMsg { Seq = 3, Delta = new[] { 5, 0, 0, 0 }, Sale = true, TradeId = Guid.NewGuid(), TradeItems = new[] { soldWithOp } });

            // 5) Returning item sliced inside the previous removal's verdict window keeps operation evidence for the second removal
            uint revivedSlice = Add(37, 44);
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)revivedSlice });
            db.Items[revivedSlice].Placement = ItemPlacementKind.WorldShore;
            db.Items[revivedSlice].TombstoneReason = "";
            SendModWireMsg(host, 80, new ItemOperationResultMsg
            {
                OperationId = 705, Actor = net, Status = ItemOperationBody.Applied,
                Consumed = new[] { (int)revivedSlice },
                Created = new[] { new CreatedItemState { LocalId = 2, State = new ItemStateMsg { PrefabIndex = 357 } } },
            });
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)revivedSlice });

            host.TickDiagnostics(host.ClockMs + 3 * WorldServerHost.RemovalVerdictMs);
            Assert(Cause(sliced) == "food_sliced", "operation before despawn classifies food_sliced, got " + Cause(sliced));
            Assert(Cause(soupFood) == "soup_ingredient", "despawn before operation classifies soup_ingredient, got " + Cause(soupFood));
            Assert(Cause(failedOp) == "unknown", "failed operation must not classify removal, got " + Cause(failedOp));
            Assert(Cause(soldWithOp) == "sold", "paid sale keeps priority over operation evidence, got " + Cause(soldWithOp));
            Assert(Removed().Where(r => Convert.ToInt64(r["itemId"]) == revivedSlice).Select(r => (string)r["cause"]).SequenceEqual(new[] { "returned", "food_sliced" }),
                "operation evidence for a revived item attaches to the second removal, not the stale returned one");
            var slicedRow = Removed().Single(r => Convert.ToInt64(r["itemId"]) == sliced);
            var createdPrefabs = slicedRow.TryGetValue("createdPrefabs", out object rawPrefabs) && rawPrefabs is System.Collections.IEnumerable seq
                ? seq.Cast<object>().Select(Convert.ToInt32).ToArray() : Array.Empty<int>();
            Assert(Convert.ToUInt32(slicedRow["opId"]) == 701u && SimpleJson.GetString(slicedRow, "actor", "") == "Ann" &&
                Convert.ToInt64(slicedRow["removedUtcMs"]) > 0 && createdPrefabs.SequenceEqual(new[] { 357 }),
                "correlated operation row includes opId, actor, removedUtcMs and createdPrefabs");

            // WaitingSpawnChoice deadline distinguishes active spawn selection from queued deferred initial spawn.
            var timeoutLogs = new System.Collections.Generic.List<string>();
            host.LogSink = msg => timeoutLogs.Add(msg);
            var idleSession = new WorldClientSession
            {
                SessionId = 81, NetId = 81, PlayerId = Guid.NewGuid(), PlayerName = "Deciding",
                Stage = PeerJoinStage.WaitingSpawnChoice, ConnectedAtMs = host.ClockMs, SpawnChoiceStartedMs = host.ClockMs,
            };
            var queuedSpawnSession = new WorldClientSession
            {
                SessionId = 82, NetId = 82, PlayerId = Guid.NewGuid(), PlayerName = "Queued",
                Stage = PeerJoinStage.WaitingSpawnChoice, ConnectedAtMs = host.ClockMs, SpawnChoiceStartedMs = host.ClockMs,
                DeferredInitialSpawn = new ScopedInitialSpawn(null, 1UL),
            };
            var modCheckSession = new WorldClientSession
            {
                SessionId = 83, NetId = 0, PendingAuthPlayerId = db.Players.Keys.First(), PendingAuthPlayerName = "Ann",
                Stage = PeerJoinStage.CheckingMods, ConnectedAtMs = host.ClockMs, ModCheckEnteredMs = host.ClockMs,
                ModCheckLastProgressMs = host.ClockMs,
            };
            host.Sessions.ById.Add(idleSession.SessionId, idleSession);
            host.Sessions.ById.Add(queuedSpawnSession.SessionId, queuedSpawnSession);
            host.Sessions.ById.Add(modCheckSession.SessionId, modCheckSession);
            host.Tick(host.ClockMs + 305_000L);
            Assert(!host.Sessions.TryGetBySessionId(81, out _) && !host.Sessions.TryGetBySessionId(82, out _) &&
                !host.Sessions.TryGetBySessionId(83, out _),
                "idle, queued spawn-choice and stalled mod-check peers were disconnected after deadline");
            Assert(timeoutLogs.Any(l => l.Contains("[JoinTimeout]") && l.Contains("player=\"Deciding\"") &&
                l.Contains("stage=WaitingSpawnChoice") && l.Contains("reason=spawn-choice-timeout") &&
                l.Contains("deferredSpawn=False") && l.Contains("template=0/")),
                "structured JoinTimeout log distinguishes spawn-choice-timeout and template progress");
            Assert(timeoutLogs.Any(l => l.Contains("[JoinTimeout]") && l.Contains("player=\"Queued\"") &&
                l.Contains("stage=WaitingSpawnChoice") && l.Contains("reason=bootstrap-queue-timeout") &&
                l.Contains("deferredSpawn=True")),
                "structured JoinTimeout log reports deferred initial spawn queue as bootstrap-queue-timeout");
            Assert(timeoutLogs.Any(l => l.Contains("[JoinTimeout]") && l.Contains("player=\"Ann\"") &&
                l.Contains("stage=CheckingMods") && l.Contains("reason=mod-check-timeout") &&
                l.Contains("initialSpawn=True")),
                "structured JoinTimeout log uses EffectivePlayerName and EffectivePlayerId during CheckingMods");

            uint last = Add(16, 20);
            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)last });
            host.OnPeerDisconnected(80, "left");
            for (int i = 0; i < 4; i++) host.Tick(host.ClockMs + 5000L * (i + 1));
            host.Dispose();
            var ends = HistoryRows(file).Where(r => (string)r["kind"] == "boat_leader" && Convert.ToInt32(r["boat"]) == ship.BoatIndex).ToArray();
            Assert(ends.Length == 2 && SimpleJson.GetString(ends[1], "to", "?") == "" && SimpleJson.GetString(ends[1], "from", "").StartsWith("Ann "),
                "a ship nobody simulates any more says so");
            Assert(Removed().Length == 15 && Cause(last) == "unknown", "a stopping server writes what still waits");
        }
        finally { host.SimulateCrashDispose(); }
    }
}
