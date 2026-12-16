using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCanonicalCargoAge(string temp)
    {
        string world = Path.Combine(temp, "cargo-age");
        var cfg = new ServerConfig { WorldId = "cargo-age", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var first = IdentityCrypto.GenerateIdentity();
        var second = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        uint imported, fresh, composite, malformed;
        int rewindDay;
        using (var host = new WorldServerHost(world, tx, cfg))
        {
            Vector3 at = host.Database.DefaultSpawnPos;
            imported = host.Database.AllocateItemId();
            host.Database.Items[imported] = new ItemRecord { ItemId = imported,
                PrefabIndex = 53, LocalPos = at, LastConfirmedPos = at, SceneKey = "inv:101", DaysInStorage = 6 };
            composite = host.Database.AllocateItemId();
            malformed = host.Database.AllocateItemId();
            host.Database.Items[composite] = new ItemRecord { ItemId = composite, PrefabIndex = 53,
                LocalPos = at, LastConfirmedPos = at, SceneKey = "parent:201;inv:100", DaysInStorage = 4 };
            host.Database.Items[malformed] = new ItemRecord { ItemId = malformed, PrefabIndex = 53,
                LocalPos = at, LastConfirmedPos = at, SceneKey = "inv:100junk", DaysInStorage = 3 };
            uint a = AuthenticateModClient(host, tx, 80, first, "Storage Observer", null, out bool rejected,
                coreFeatures: HelloExtClientFeatures.CargoStorageAge);
            Assert(!rejected && tx.Sent.Any(s=>s.SessionId==80 && s.Msg is HelloExtAckMsg m && m.Mode==1 &&
                (m.ServerFlags & (uint)HelloExtServerFlags.CargoStorageAge)!=0), "age negotiation is optional and succeeds");
            uint b = AuthenticateModClient(host, tx, 81, second, "Legacy Observer", null, out rejected);
            Assert(!rejected && !tx.Sent.Any(s=>s.SessionId==81 && s.Msg is CargoStorageAgeMsg),
                "legacy clients can join without extension packets");
            SendModWireMsg(host, 80, new PlayerStateMsg { NetId = a, Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity });
            SendModWireMsg(host, 81, new PlayerStateMsg { NetId = b, Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(a) && x.MemberNetIds.Contains(b));
            uint leader = bubble.LeaderNetId == a ? 80u : 81u;
            fresh = host.Database.AllocateItemId();
            SendModWireMsg(host, leader, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)fresh,
                PrefabIndex = 53, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = at,
                Rot = Quaternion.identity, Sold = true, Amount = 1, Health = 100, MissionIndex = -1,
                CargoPort = -1, InventorySlot = -1 });
            var item = host.Database.Items[fresh];
            void Store(int cart, uint revision) => SendModWireMsg(host, leader, new ItemStateMsg
            {
                InstanceId = (int)fresh, PrefabIndex = item.PrefabIndex, Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue, Pos = at, Rot = Quaternion.identity,
                Revision = revision, Sold = true, Amount = 1, Health = 100, CargoPort = cart, InventorySlot = -1
            });
            bool SawAge(uint id, int age, int carrier) => tx.Sent.Any(s=>s.SessionId==80 &&
                s.Msg is CargoStorageAgeMsg batch && batch.Rows.Any(r=>r.ItemId==(int)id && r.Days==age && r.Carrier==carrier));

            Store(1, 2);
            Assert(item.DaysInStorage == 0 && SawAge(fresh, 0, 1), "only the accepted deposit starts a zero age");
            tx.Sent.Clear();
            int previous = host.Database.GameDay;
            host.Database.TimeOfDay = 23.99999f;
            host.Tick(host.ClockMs + 501L);
            Assert(host.Database.GameDay == previous + 1 && item.DaysInStorage == 1 &&
                host.Database.Items[imported].DaysInStorage == 7 &&
                SawAge(imported, 7, 1) && SawAge(fresh, 1, 1), "one world midnight projects both imported and new deposits");
            Assert(host.Database.Items[composite].DaysInStorage == 4 &&
                host.Database.Items[malformed].DaysInStorage == 3 &&
                !tx.Sent.Any(s=>s.Msg is CargoStorageAgeMsg age &&
                    age.Rows.Any(r=>r.ItemId==(int)composite || r.ItemId==(int)malformed)),
                "composite and partial inv metadata cannot accrue or publish carrier age");

            Store(1, 2);
            Store(1, 3); // an unrelated later pose/revision of the same stored item
            Assert(item.DaysInStorage == 1 && item.CargoStorageStayRevision == 2,
                "same carrier and later pose revisions do not restart/restamp storage");
            var bootstrap = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(first.PlayerId, 512L, true));
            Assert(bootstrap.Items.Single(i=>i.ItemId==fresh).DaysInStorage == 1 &&
                bootstrap.Items.Single(i=>i.ItemId==imported).DaysInStorage == 7,
                "cold native save gets exactly the warm projected age");
            Assert(bootstrap.Items.Single(i=>i.ItemId==composite).DaysInStorage == 4 &&
                bootstrap.Items.Single(i=>i.ItemId==malformed).DaysInStorage == 3,
                "cold transfer retains existing age without interpreting noncanonical metadata as a new deposit");

            SendModWireMsg(host, 80, new CargoStorageAgeMsg { Rows = new[] { new CargoStorageAgeMsg.Row
            { ItemId = (int)fresh, PrefabIndex = 53, Carrier = 1, Days = 1000, Revision = 2 } } });
            Assert(item.DaysInStorage == 1, "age is read-only on the wire");
            Store(-1, 4);
            Assert(item.DaysInStorage == 0 && SawAge(fresh, 0, -1), "confirmed withdrawal resets the native-age projection");
            Store(2, 5);
            Assert(item.DaysInStorage == 0 && item.CargoStorageStayRevision == 5 && SawAge(fresh, 0, 2), "a new deposit at another carrier has its own aging");

            host.ExecuteAdminCommand("debug time 48");
            Assert(item.DaysInStorage == 2 && host.Database.Items[imported].DaysInStorage == 9,
                "forward date adjustment counts crossed midnights");
            host.ExecuteAdminCommand("debug time -48");
            rewindDay = host.Database.GameDay;
            Assert(item.DaysInStorage == 2 && host.Database.Items[imported].DaysInStorage == 9,
                "backward rebase never reduces accrued days");
            host.WriteEmbeddedCheckpoint();
        }
        using (var restored = new WorldServerHost(world, new ModApiSmokeTransport(), cfg))
        {
            var item = restored.Database.Items[fresh];
            var prior = restored.Database.Items[imported];
            Assert(restored.Database.GameDay == rewindDay && item.DaysInStorage == 2 && prior.DaysInStorage == 9,
                "stored ages persisted through host restart");
            Assert(restored.Database.Items[composite].DaysInStorage == 4 &&
                restored.Database.Items[malformed].DaysInStorage == 3,
                "noncanonical legacy data and its age survive checkpoint restart untouched");
            restored.ExecuteAdminCommand("debug time 48");
            Assert(item.DaysInStorage == 2 && prior.DaysInStorage == 9,
                "previously billed calendar days do not count twice after restart");
            restored.ExecuteAdminCommand("debug time 24");
            Assert(item.DaysInStorage == 3 && prior.DaysInStorage == 10, "new calendar day increments once");
            prior.DaysInStorage = int.MaxValue;
            restored.ExecuteAdminCommand("debug time 24");
            Assert(prior.DaysInStorage == int.MaxValue, "storage age saturates instead of wrapping");
        }
    }
}
