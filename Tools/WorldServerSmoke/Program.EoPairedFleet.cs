using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEoPairedFleet(string root)
    {
        string digest = new string('a', 64);
        const ModFeatures shared = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul;
        const ModFeatures native = shared | ModFeatures.EoMarketContinuation124 | ModFeatures.EoTraderFleet124;
        var cfg = new ServerConfig { WorldId = "eo-paired-fleet", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        cfg.RequiredModGuids.Add("DogEggz.EconomyOverhaul@1.2.4");
        string world = Path.Combine(root, "eo-paired-fleet");
        var transport = new ModApiSmokeTransport();
        var old = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, EoMarketSettings = digest, ModFeatures = native };
        var next = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 52, NetId = 3,
            BubbleId = 2, BubbleEpoch = 2, EoMarketSettings = digest, ModFeatures = native };
        var legacy = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 53, NetId = 4,
            BubbleId = 3, BubbleEpoch = 4, ModFeatures = shared };
        var peers = new[] { old, next, legacy };
        // Observations are synthetic fixtures; the real producer is the elected
        // installed EO assembly. The server must never recalculate these values.
        EconomyStateMsg Make(ulong rev, int day, int id, float stock) => new EconomyStateMsg
        {
            MarketRevision = rev,
            FxDay = day, HasFx = true, HasDemand = true,
            Rates = new[] { 1d, 2d, 3d, day + .5d }, Basis = new[] { 1d, 2d, 3d, day + .25d },
            Smooth = new[] { 1d, 2d, 3d, day + .375d }, Closes = new[] { 1d, 2d, 3d, 4d },
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 0f, stock }, Bonus = 10f } },
            Events = new[] { new MarketEvent { Id = id, Demand = 0, Producer = 1, Good = 1, StartDay = day, Amount = 2f, Added = 1f } },
            NativeContinuation = new EoMarketContinuation
            {
                SettingsSha256 = digest, NextEventId = id + 2, PickedGoods = new[] { 1, 4 }, PickedPorts = new[] { 0, 1 },
                Heard = new[] { id - 1, id }, NpcPressure = new[] { 0d, day + .125d, -6d, 0d },
                Clocks = new[] { new EoMarketContinuation.Clock { Port = 0, Production = day + .25d,
                    Warehouse = day + .5d, Pending = 2, Slot = 1, Blocked = true } },
            },
        };
        EconomyStateMsg Read(WorldServerHost host, ModFeatures features) => host.ModCompat.BuildBaselineMessages(features)
            .Select(x => x.Message).OfType<EconomyStateMsg>().Single();
        EconomyStateMsg Roundtrip(EconomyStateMsg msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            var wire = writer.CopyData();
            var malformed = new EconomyStateMsg();
            bool failed = false;
            try { malformed.Deserialize(new NetDataReader(wire[..^1])); }
            catch (Exception ex) when (ex is InvalidDataException || ex is IndexOutOfRangeException || ex is ArgumentOutOfRangeException) { failed = true; }
            Assert(failed, "truncated negotiated native continuation is rejected");
            var decoded = new EconomyStateMsg();
            decoded.Deserialize(new NetDataReader(wire));
            return decoded;
        }

        EoTraderFleetMsg Grant(WorldServerHost host, ModCompatSenderContext writer)
        {
            host.ModCompat.SetPrimaryEconomyLeader(writer.NetId);
            host.ModCompat.SendEoFleetGrant(transport, writer);
            return transport.Sent.Where(x => x.SessionId == writer.SessionId)
                .Select(x => x.Msg).OfType<EoTraderFleetMsg>().Last(x => x.Stage == EoTraderFleetMsg.Phase.Seed);
        }
        EconomyStateMsg Pair(Guid lease, ulong sequence, ulong revision, double traffic)
        {
            var msg = Make(revision, 20, 101, (float)traffic);
            var fleet = new EoTraderFleetState
            {
                TrafficTime = traffic, NextBook = 3,
                Books = new[] { new EoTraderFleetState.Book { Id = 2, Port = 0, Day = 19, Seen = 1, Buy = new[] { 4 }, Sell = new[] { 5 } } },
                Reports = new[] { new EoTraderFleetState.Report { Port = 0, Day = 20, Supply = new[] { 2.5f } } },
                Ports = new[] { new EoTraderFleetState.PortHistory
                {
                    Port = 0, Incoming = new[] { 0 }, Released = new[] { 2 },
                    Book = new[] { new EoTraderFleetState.Entry { Snapshot = 2, Seen = 1, Group = "fixture" } },
                    Last = new EoTraderFleetState.Departure { BoatId = 4, Destination = 1, Goods = new[] { 1, 0 } }
                } },
                Boats = new[] { new EoTraderFleetState.Boat
                {
                    Id = 4, Home = 0, Origin = 0, Destination = 1, Lane = 2, Group = "fixture",
                    Trip = 100, Remaining = 100 - traffic, Speed = 4, Network = new[] { 0, 1 },
                    Reports = new[] { 0 }, Books = new[] { 2 }, Known = new[] { 101 }, Goods = new[] { 1, 0 }
                } }
            };
            msg.NativeFleet = new EoTraderFleetMsg { Stage = EoTraderFleetMsg.Phase.Publish, Lease = lease,
                Sequence = sequence, Data = fleet.Encode() };
            return Roundtrip(msg);
        }

        Guid oldLease;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            const uint storedId = 900001;
            host.Database.Items[storedId] = new ItemRecord
            {
                ItemId = storedId, PrefabIndex = 53, Placement = ItemPlacementKind.WorldShore,
                SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 100),
                CargoStorageLastCountedDay = host.Database.GameDay,
            };
            host.WriteEmbeddedCheckpoint();
            host.Database.GameDay = 20;
            var grant = Grant(host, old);
            oldLease = grant.Lease;
            Assert(grant.Data.Length == 0 && oldLease != Guid.Empty, "first eligible writer gets only a fresh lease");
            var offer = Pair(oldLease, 1, 0, 12.5);
            Assert(!host.ModCompat.HandleModMessage(offer.NativeFleet, old, transport, peers) &&
                !host.ModCompat.HandleModMessage(Make(0, 20, 101, 100), old, transport, peers) &&
                !host.ModCompat.HandleModMessage(offer, next, transport, peers),
                "standalone routes, unpaired stock and wrong writer rejected");
            var detached = Pair(oldLease, 1, 0, 13);
            detached.NativeContinuation.Clocks[0].Port = 5;
            Assert(!host.ModCompat.HandleModMessage(detached, old, transport, peers), "port history cannot detach from native clocks");
            var broken = Pair(oldLease, 1, 0, 14);
            broken.NativeFleet.Data = new byte[] { 1, 2, 3 };
            Assert(!host.ModCompat.HandleModMessage(broken, old, transport, peers) && !host.ModCompat.HasPairedFleet,
                "undecodable route cannot activate paired state");
            ulong priorOperation = host.Database.LastOperationId;
            host.ModCompat.PairedMarketJournal = null;
            Assert(!host.ModCompat.HandleModMessage(offer, old, transport, peers) &&
                !host.ModCompat.HasPairedFleet && host.Database.LastOperationId == priorOperation &&
                !transport.Sent.Any(x => x.Msg is EoTraderFleetMsg m && m.Stage == EoTraderFleetMsg.Phase.View),
                "missing WAL cannot acknowledge or apply either half of the observation");
            host.ModCompat.PairedMarketJournal = new PairedMarketWal(host.WalTx);
            Assert(host.ModCompat.HandleModMessage(offer, old, transport, peers) &&
                host.Database.LastOperationId == priorOperation + 1,
                "leased native observation accepted only as a durable record");
            var view = transport.Sent.Where(x => x.SessionId == next.SessionId).Select(x => x.Msg).OfType<EoTraderFleetMsg>().Single();
            Assert(view.Stage == EoTraderFleetMsg.Phase.View && view.Lease != oldLease &&
                transport.Sent.All(x => !(x.Msg is EconomyStateMsg state) || state.NativeFleet == null) &&
                !transport.Sent.Any(x => x.SessionId == legacy.SessionId && x.Msg is EoTraderFleetMsg),
                "writers are private; only negotiated observers get global route views");
            Assert(!host.ModCompat.HandleModMessage(Pair(oldLease, 1, 1, 16), old, transport, peers) &&
                !host.ModCompat.HandleModMessage(Pair(oldLease, 2, 1, 10), old, transport, peers) &&
                !host.ModCompat.HandleModMessage(Pair(oldLease, 2, 0, 17), old, transport, peers) &&
                Read(host, native).Ports[0].Supply[1] == 12.5f, "sequence, traffic and revision rollback affect neither half");
            var recovery = transport.Sent.TakeLast(4).ToArray();
            Assert(recovery.All(x => x.SessionId == old.SessionId && x.Channel == PeerExt.MarketChannel &&
                x.Method == LiteNetLib.DeliveryMethod.ReliableOrdered) &&
                recovery[0].Msg is WorldAdminEnvelopeMsg revoke && revoke.Payload[0] == 0 &&
                recovery[1].Msg is EconomyStateMsg baseline && baseline.NativeContinuation != null &&
                baseline.MarketRevision == 1 && baseline.Ports[0].Supply[1] == 12.5f &&
                recovery[2].Msg is WorldAdminEnvelopeMsg regrant && regrant.Payload[0] != 0 &&
                recovery[3].Msg is EoTraderFleetMsg seed && seed.Stage == EoTraderFleetMsg.Phase.Seed &&
                seed.Lease != oldLease && seed.Data.SequenceEqual(view.Data) &&
                !host.ModCompat.HandleModMessage(Pair(oldLease, 3, 1, 21), old, transport, peers),
                "CAS rejection orders revoke, stock/FX, pressure and matching routes; old lease cannot continue");
            int sentBeforeMissing = transport.Sent.Count;
            Assert(!host.ModCompat.HandleModMessage(new EconomyDeltaMsg
            {
                Seq = 17, Changes = new[] { new MarketChange { Port = 0, Good = 1, Delta = -1 },
                    new MarketChange { Port = 1, Good = 1, Delta = -1 } },
                Cargo = new[] { 1d },
            }, next, transport, peers), "mixed delta cannot be partially accepted at an unloaded port");
            var missing = transport.Sent.Skip(sentBeforeMissing).ToArray();
            Assert(Read(host, native).MarketRevision == 1 && Read(host, native).Ports[0].Supply[1] == 12.5f &&
                missing.Length == 2 && missing[0].SessionId == next.SessionId &&
                missing[0].Msg is GameplayNoticeMsg m && m.Detail.Contains("not recorded") &&
                missing[1].SessionId == next.SessionId && missing[1].Msg is EconomyStateMsg correction && correction.AckSeq == 17,
                "refusal leaves all stock unchanged and explicitly rejects the acknowledged overlay");
            // Stage the exact market half of checkout; real payment remains disabled.
            var challenge = host.ModCompat.CaptureNativeMarketQuoteBasis(1, 0, 1, 2);
            var stock = host.ModCompat.PrepareNativeMarketStock(challenge, old);
            var marketKey = ServerModCompatCoordinator.SidecarMarket;
            byte[] basis = (byte[])host.Database.Sidecars[marketKey].Clone();
            Assert(stock != null && host.ModCompat.CaptureNativeMarketQuoteBasis(0, 0, 1, 2) == null &&
                host.ModCompat.CaptureNativeMarketQuoteBasis(1, 0, 1, 13) == null &&
                host.ModCompat.PrepareNativeMarketStock(challenge, next) == null,
                "stock preparation checks quote revision, available stock and certified issuer");
            host.Database.GameDay++;
            Assert(host.ModCompat.PrepareNativeMarketStock(challenge, old) == null, "pending terms expire on the server's new day");
            host.Database.GameDay--;
            old.EoMarketSettings = new string('b', 64);
            Assert(host.ModCompat.PrepareNativeMarketStock(challenge, old) == null, "pending terms reject changed settings");
            old.EoMarketSettings = digest;
            var facts = ServerModCompatCoordinator.NativeMarketStockFacts.Decode(stock.Encode());
            var replay = new WorldDatabase { WorldEpoch = host.Database.WorldEpoch };
            replay.Sidecars[marketKey] = (byte[])basis.Clone();
            Assert(facts.TryStage(replay, out var replacement) && replay.Sidecars[marketKey].SequenceEqual(basis) &&
                Read(host, native).Ports[0].Supply[1] == 12.5f, "preparation and replay validation do not mutate stock");
            replay.WorldEpoch++;
            Assert(!facts.TryStage(replay, out _), "stock facts cannot cross world epochs");
            replay.WorldEpoch--;
            replay.Sidecars[marketKey][basis.Length - 1] ^= 1;
            Assert(!facts.TryStage(replay, out _), "same revision with different paired data cannot be spent");
            replay.Sidecars[marketKey] = replacement;
            Assert(!facts.TryStage(replay, out _), "an operation cannot subtract its stock twice");
            var after = new ServerModCompatCoordinator(replay, cfg).BuildBaselineMessages(native).Select(x => x.Message).ToArray();
            var newMarket = after.OfType<EconomyStateMsg>().Single();
            Assert(newMarket.MarketRevision == 2 && newMarket.Ports[0].Supply[1] == 10.5f &&
                newMarket.NativeContinuation.SettingsSha256 == digest && newMarket.NativeContinuation.NpcPressure[1] == 20.125d &&
                after.OfType<EoTraderFleetMsg>().Single().Data.SequenceEqual(view.Data),
                "recovery sees the reduced stock without changing native FX queues, clock settings or the fleet");
            host.ModCompat.SetPrimaryEconomyLeader(next.NetId);
            host.ModCompat.SetPrimaryEconomyLeader(old.NetId);
            Assert(host.ModCompat.PrepareNativeMarketStock(challenge, old) == null,
                "even the same returning issuer cannot use quotes from a previous lease");
            Assert(host.ExecuteAdminCommand("debug time -24") == WorldServerHost.NativeMarketRewindError &&
                host.Database.GameDay == 20,
                "operator day rewind is refused while the native market is active");
            // The previous checkpoint predates this observation and its FX day.
            // Recovery must replay the acknowledged pair, not rerun an NPC arrival.
            host.SimulateCrashDispose();
        }
        var offline = PortableWorldTransfer.ReadSnapshot(world, cfg);
        Assert(offline.Database.GameDay == 20 && offline.Database.Items[900001].DaysInStorage == 19,
            "offline replay advances the authoritative calendar and stored-item ages with the FX day");
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            Assert(host.ReplayedWalRecords > 0 && host.Database.GameDay == 20 &&
                host.Database.Items[900001].DaysInStorage == 19,
                "accepted paired snapshot and its calendar survived without a checkpoint");
            var abandoned = Grant(host, next);
            int afterFirstGrant = transport.Sent.Count;
            Assert(host.ModCompat.HandleModMessage(new EoTraderFleetMsg(), next, transport, peers),
                "an elected simulator can request rebase after an in-session world reload");
            var refresh = transport.Sent.Skip(afterFirstGrant).ToArray();
            Assert(refresh.Length == 4 && refresh.All(x => x.SessionId == next.SessionId && x.Channel == PeerExt.MarketChannel &&
                x.Method == LiteNetLib.DeliveryMethod.ReliableOrdered) &&
                refresh[0].Msg is WorldAdminEnvelopeMsg revoke && revoke.Payload[0] == 0 &&
                refresh[1].Msg is EconomyStateMsg market && market.NativeContinuation?.SettingsSha256 == digest &&
                    market.MarketRevision == 1 && market.Ports[0].Supply[1] == 12.5f &&
                refresh[2].Msg is WorldAdminEnvelopeMsg regrant && regrant.Payload[0] != 0 &&
                refresh[3].Msg is EoTraderFleetMsg seed && seed.Stage == EoTraderFleetMsg.Phase.Seed &&
                    seed.Lease != abandoned.Lease && seed.Data.SequenceEqual(abandoned.Data),
                "in-session reload rebases stock and routes together and revokes the abandoned lease");
            var grant = (EoTraderFleetMsg)refresh[3].Msg;
            var restored = EoTraderFleetState.Decode(grant.Data);
            var boat = restored.Boats.Single();
            Assert(grant.Lease != oldLease && restored.TrafficTime == 12.5 && boat.Remaining == 87.5 &&
                restored.Reports[boat.Reports.Single()].Supply[0] == 2.5f && boat.Books[0] == restored.Books[0].Id &&
                restored.Ports.Single().Incoming.Single() == boat.Reports.Single() &&
                restored.Ports.Single().Last.BoatId == boat.Id && restored.Ports[0].Book[0].Snapshot == boat.Books[0] &&
                Read(host, native).MarketRevision == 1 && Read(host, native).Ports[0].Supply[1] == 12.5f,
                "restart restores clock/route/book/report with market and rotates the lease");
            var baseline = host.ModCompat.BuildBaselineMessages(native).Select(x => x.Message).OfType<EoTraderFleetMsg>().Single();
            Assert(baseline.Stage == EoTraderFleetMsg.Phase.View && baseline.Data.SequenceEqual(grant.Data),
                "late join gets canonical routes but never writer authority");
            Assert(!host.ModCompat.HandleModMessage(Pair(oldLease, 2, 1, 20), next, transport, peers) &&
                host.ModCompat.HandleModMessage(Pair(grant.Lease, 1, 1, 20), next, transport, peers),
                "only fresh writer can advance after restart");
            var corrupted = new WorldDatabase();
            corrupted.Sidecars[ServerModCompatCoordinator.SidecarMarket] =
                host.Database.Sidecars[ServerModCompatCoordinator.SidecarMarket][..^1];
            var rejected = new ServerModCompatCoordinator(corrupted, cfg);
            rejected.SetPrimaryEconomyLeader(next.NetId);
            Assert(!rejected.BuildBaselineMessages(native).Any(x => x.Message is EconomyStateMsg || x.Message is EoTraderFleetMsg) &&
                !rejected.HandleModMessage(Make(0, 20, 101, 34), next, transport, peers), "truncated checkpoint never admits partial stock or reseed");
        }
    }
}
