using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCargoAgeRouteEntry(string root)
    {
        var cfg = new ServerConfig { WorldId = "cargo-age-routing", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        Vector3 at = host.Database.DefaultSpawnPos;

        uint Store(float offset)
        {
            uint itemId = host.Database.AllocateItemId();
            Vector3 pier = at + new Vector3(offset, 0, 0);
            host.Database.Items[itemId] = new ItemRecord
            {
                ItemId = itemId, PrefabIndex = 53, LocalPos = pier, LastConfirmedPos = pier,
                SceneKey = "inv:101", DaysInStorage = 1
            };
            return itemId;
        }
        // More than one packet, and a different port with the same native
        // carrier metadata: routing must use the actual item anchor.
        uint[] east = Enumerable.Range(0, 53).Select(_ => Store(4550)).ToArray();
        uint west = Store(-4700);
        uint cargo = east[0];
        var persona = IdentityCrypto.GenerateIdentity();
        uint sid = 80;
        uint client = AuthenticateModClient(host, tx, sid, persona, "Sailor", null, out bool reject,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge);
        Assert(!reject, "join");
        var boot = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(persona.PlayerId, 512L, true));
        Assert(boot.Items.Single(x => x.ItemId == cargo).DaysInStorage == 1, "cold bootstrap starts with the first free day");

        long time = host.ClockMs;
        int n = 0;
        float offset = 0;
        void Pose(float position)
        {
            offset = position;
            SendModWireMsg(host, sid, new PlayerStateMsg
            {
                NetId = client, Frame = CoordFrame.World, Pos = at + new Vector3(position, 0, 0),
                Rot = Quaternion.identity, Tick = ++n
            });
            host.Tick(time += 500L);
        }
        void Sail(float target)
        {
            while (Math.Abs(target - offset) > 5f) Pose(offset + Math.Sign(target - offset) * 5f);
            Pose(target);
            Pose(target);
            Pose(target);
        }
        void Wait() { for (int i = 0; i < 10; i++) Pose(offset); }
        CargoStorageAgeMsg.Row[] Delivered(uint recipient, uint item) => tx.Sent
            .Where(x => x.SessionId == recipient && x.Msg is CargoStorageAgeMsg)
            .SelectMany(x => ((CargoStorageAgeMsg)x.Msg).Rows).Where(r => r.ItemId == (int)item).ToArray();
        void ExpectOneEast(int age)
        {
            Assert(east.All(id => Delivered(sid, id).Length == 1 && Delivered(sid, id)[0].Days == age),
                "each east store row must arrive once with canonical age " + age);
        }
        void Midnight()
        {
            host.Database.TimeOfDay = 23.99999f;
            Pose(offset);
        }

        Wait();
        uint bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(client)).BubbleId;
        tx.Sent.Clear();
        Midnight();
        Assert(Delivered(sid, cargo).Length == 0 && Delivered(sid, west).Length == 0 &&
            host.Database.Items[cargo].DaysInStorage == 2, "outside both storage audiences at day rollover");

        tx.Sent.Clear();
        Sail(4550);
        Wait();
        Assert(host.Database.Players[persona.PlayerId].SupportPos.x == at.x + 4550 &&
            host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(client)).BubbleId == bubble,
            "reached the port while retaining the same bubble");
        ExpectOneEast(2);
        Assert(Delivered(sid, west).Length == 0, "another port with the same carrier slot is not in this audience");

        // Jitter across the prewarm boundary must not resend unchanged age.
        tx.Sent.Clear();
        Sail(40);
        Sail(55);
        Sail(40);
        Sail(55);
        Assert(Delivered(sid, cargo).Length == 0, "no churn at the storage audience boundary");

        // Outside entry radius but inside retained audience. A missed midnight
        // must still replace the retained row, not suppress the newer age.
        Sail(0);
        tx.Sent.Clear();
        Midnight();
        Assert(Delivered(sid, cargo).Length == 0, "outside the true radius at the next midnight");
        Sail(100);
        Wait();
        ExpectOneEast(3);

        // A genuine departure retires the routing cursor's previous audience.
        // On return the current age is sent even if the calendar stayed still.
        tx.Sent.Clear();
        Sail(-300);
        Assert(Delivered(sid, west).Length == 1 && Delivered(sid, west)[0].Days == 3,
            "enter the other port without disturbing the east store");
        Assert(Delivered(sid, cargo).Length == 0, "no east age replay while leaving");
        tx.Sent.Clear();
        Sail(100);
        Wait();
        ExpectOneEast(3);
        Assert(Delivered(sid, west).Length == 0, "no west replay while returning east");

        // The ordinary calendar broadcast also updates the route projection.
        tx.Sent.Clear();
        Midnight();
        Wait();
        ExpectOneEast(4);

        // Reconnect must create a fresh audience even for exactly the same
        // profile, location and day, then avoid duplicate periodic replay.
        host.OnPeerDisconnected(sid, "rejoin control");
        tx.Sent.Clear();
        sid++;
        client = AuthenticateModClient(host, tx, sid, persona, "Sailor", null, out reject,
            coreFeatures: HelloExtClientFeatures.CargoStorageAge);
        Assert(!reject && Delivered(sid, cargo).Any(row => row.Days == 4), "rejoin forces current age baseline");
        tx.Sent.Clear();
        Wait();
        Assert(Delivered(sid, cargo).Length == 0, "no periodic echo after reconnect bootstrap");

        uint legacy = sid + 1;
        AuthenticateModClient(host, tx, legacy, IdentityCrypto.GenerateIdentity(), "Legacy client", null, out reject);
        Assert(!reject, "legacy admission still works");
        Wait();
        Midnight();
        Wait();
        Assert(!tx.Sent.Any(x => x.SessionId == legacy && x.Msg is CargoStorageAgeMsg),
            "legacy client receives no extension rows");
    }

    private static void TestCargoAgeRouteRefresh(string root)
    {
        var cfg = new ServerConfig { WorldId = "cargo-age-refresh", Port = 0, RequireScopedAuthorityV1 = true, ShareMods = false };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(5000);
        Vector3 at = new Vector3(20, 0, 20);
        uint item = host.Database.AllocateItemId();
        host.Database.Items[item] = new ItemRecord
        {
            ItemId = item, PrefabIndex = 53, LocalPos = at, LastConfirmedPos = at,
            SceneKey = "inv:101", DaysInStorage = 1
        };
        var key = ScopedBegin(host, cfg, wire, 82, at,
            extraFeatures: HelloExtClientFeatures.CargoStorageAge);
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);
        // Existing refresh helper proves the new snapshot equals the canonical
        // world. Change the private journal to force the real refresh path.
        var session = host.Sessions.ById[key.Session];
        Assert(host.Economy.SyncPlayerReputation(session.PlayerId, new[] { 33, 12, 0, 0 }, 5001), "private journal movement");
        host.Database.TimeOfDay = 23.99999f;
        host.Tick(5500);
        int before = wire.Sent.Count;
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, key.Session, key, fence, out _, out _);
        var rows = wire.Sent.Skip(before).Where(x => x.SessionId == key.Session).Select(x => x.Msg)
            .OfType<CargoStorageAgeMsg>().SelectMany(x => x.Rows).Where(x => x.ItemId == (int)item).ToArray();
        Assert(rows.Any(r => r.Days == host.Database.Items[item].DaysInStorage), "refresh re-forces current carrier age");
        before = wire.Sent.Count;
        for (long t = 6500; t <= 12500; t += 1000) host.Tick(t);
        Assert(!wire.Sent.Skip(before).Any(x => x.SessionId == key.Session && x.Msg is CargoStorageAgeMsg age &&
            age.Rows.Any(r => r.ItemId == (int)item)), "route pump does not echo the refresh age");
    }
}