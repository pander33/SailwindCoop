using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestCombinedVanillaTradeAdmission(string root)
    {
        var config = ServerConfig.FromJson("{\"VanillaWarehouseCheckout\":true,\"VanillaShelfReservations\":true}");
        config.WorldId = "combined-vanilla-trade";
        config.Port = 0;
        config.UseRealStarterWorld = false;
        config.ShareMods = false;
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), tx, config);
        var warehouse = HelloExtClientFeatures.VanillaWarehouseCheckout;
        var shelf = HelloExtClientFeatures.VanillaShelfReservations;
        AuthenticateModClient(host, tx, 151, IdentityCrypto.GenerateIdentity(), "Warehouse only", null, out bool noShelf,
            gameVersion: "1.0.2", coreFeatures: warehouse);
        AuthenticateModClient(host, tx, 152, IdentityCrypto.GenerateIdentity(), "Shelf only", null, out bool noWarehouse,
            gameVersion: "1.0.2", coreFeatures: shelf);
        AuthenticateModClient(host, tx, 154, IdentityCrypto.GenerateIdentity(), "Warehouse 1.0.3, unqualified shelves", null,
            out bool unqualifiedShelf, gameVersion: "1.0.3", coreFeatures: shelf | warehouse);
        Assert(noShelf && noWarehouse && unqualifiedShelf,
            "both requested native hooks and independently qualified scenes are required before admission");
        AuthenticateModClient(host, tx, 153, IdentityCrypto.GenerateIdentity(), "Both", null, out bool denied,
            gameVersion: "1.0.2", coreFeatures: shelf | warehouse);
        uint flags = (uint)(HelloExtServerFlags.VanillaShelfReservations | HelloExtServerFlags.VanillaWarehouseCheckout);
        var acks = tx.Sent.Where(p => p.SessionId == 153).Select(p => p.Msg).OfType<HelloExtAckMsg>().ToArray();
        Assert(!denied && acks.Any(a => a.Mode == 0 && (a.ServerFlags & flags) == flags) &&
            acks.Any(a => a.Mode != 0 && (a.ServerFlags & flags) == flags), "combined offer and final admission retain both flags");
    }

    private static void TestNativeShelfReservations(string root)
    {
        var config = new ServerConfig { WorldId = "physical-shelves", Port = 0, UseRealStarterWorld = false,
            ShareMods = false, VanillaShelfReservations = true };
        Assert(ServerConfig.FromJson(config.ToJson()).VanillaShelfReservations &&
            !ServerConfig.FromJson("{}").VanillaShelfReservations, "shelf guard is opt-in");
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var pipe = new ModApiSmokeTransport();
        string dir = Path.Combine(root, config.WorldId);
        using var host = new WorldServerHost(dir, pipe, config);
        var pos = new Vector3(28411.245f, 1.023f, -70724.297f);
        var below = new Vector3(28411.243f, 1.002f, -70724.297f);
        Assert(VanillaShelfSites.Resolve(119, pos, out var firstSlot, out _) &&
            VanillaShelfSites.Resolve(119, below, out var secondSlot, out _) && firstSlot != secondSlot &&
            !VanillaShelfSites.Resolve(119, new Vector3(pos.x, 1.0125f, pos.z), out _, out _),
            "survey differentiates 2.1 cm stacked spawners without matching the gap");
        using (var reader = new StreamReader(typeof(WorldServerHost).Assembly.GetManifestResourceStream(
            "SailwindCoop.WorldServer.Data.vanilla-shelves.csv")))
        {
            string row;
            int index = 0;
            while ((row = reader.ReadLine()) != null)
            {
                var fields = row.Split(',');
                float At(int i) => float.Parse(fields[i], System.Globalization.CultureInfo.InvariantCulture);
                Assert(VanillaShelfSites.Resolve(int.Parse(fields[2]), new Vector3(At(3), At(4), At(5)), out var slot, out _) &&
                    slot == ++index, "survey must resolve each exact scene slot");
            }
            Assert(index == 2660, "native spawner count");
        }

        AuthenticateModClient(host, pipe, 89, IdentityCrypto.GenerateIdentity(), "Old", null, out bool rejected);
        Assert(rejected, "explicit reservation worlds must reject unguarded purchases");
        AuthenticateModClient(host, pipe, 88, IdentityCrypto.GenerateIdentity(), "EO", null, out rejected,
            capabilities: new[] { new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
                Version = "1.2.4", FeatureFlags = (ulong)(ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets) } },
            gameVersion: "1.0.2", coreFeatures: HelloExtClientFeatures.VanillaShelfReservations);
        Assert(rejected, "cannot promise vanilla shelf protection to a different merchant adapter");
        host.Database.AddStarterVessel(10, pos);
        uint Join(uint sid, ClientIdentity identity)
        {
            var player = host.Database.GetOrCreatePlayer(identity.PlayerId, "Buyer", "");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = pos;
            uint netId = AuthenticateModClient(host, pipe, sid, identity, "Buyer", null, out bool denied,
                gameVersion: "1.0.2", coreFeatures: HelloExtClientFeatures.VanillaShelfReservations);
            Assert(!denied && pipe.Sent.Count(p => p.SessionId == sid && p.Msg is HelloExtAckMsg ack &&
                (ack.ServerFlags & (uint)HelloExtServerFlags.VanillaShelfReservations) != 0) == 2, "shelf negotiated");
            SendModWireMsg(host, sid, new PlayerStateMsg { NetId = netId, Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity });
            return netId;
        }
        uint first = Join(90, a);
        Join(91, b);
        host.Tick(host.ClockMs + 500L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first));
        var op = host.Database.LastOperationId;
        var count = host.Database.Items.Count;

        ShopResultMsg Request(uint sid, int seq, Vector3 place, ShopKind kind = ShopKind.ReserveShelf, bool stale = false)
        {
            pipe.Sent.Clear();
            VanillaShelfSites.Resolve(119, place, out var slot, out _);
            SendModWireMsg(host, sid, new ShopRequestMsg { Kind = kind, InstanceId = seq, KeeperIndex = slot,
                RealPos = place, PrefabIndex = 119, ShelfBubble = bubble.BubbleId,
                ShelfEpoch = bubble.BubbleEpoch + (stale ? 1u : 0u), ShelfLeader = bubble.LeaderNetId });
            return pipe.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<ShopResultMsg>().SingleOrDefault();
        }
        Assert(Request(90, 1, pos, stale: true)?.Ok == false && Request(90, 2, Vector3.zero)?.Ok == false,
            "server refuses stale epochs and unsurveyed shelves");
        Assert(Request(91, 1, new Vector3(26013.4316f, 2.158f, -70981.7504f))?.Ok == false,
            "a legitimate slot at a distant merchant does not qualify");
        Assert(Request(90, 3, pos)?.Ok == true && Request(90, 3, pos) == null &&
            Request(91, 2, pos)?.Ok == false, "only one buyer gets a pre-debit grant");
        Request(91, 3, pos, ShopKind.ReleaseShelf);
        SendModWireMsg(host, 91, new ShopTakenMsg { PrefabIndex = 119, Pos = pos });
        Assert(!pipe.Sent.Any(p => p.Msg is ShopTakenMsg) && Request(91, 3, pos)?.Ok == false,
            "a different actor cannot release or confirm another buyer's lock via legacy notice");
        Assert(Request(91, 4, below)?.Ok == true, "second shelf is independent");
        Request(91, 4, below, ShopKind.ConfirmShelf);
        Assert(pipe.Sent.Count(p => p.Msg is ShopTakenMsg s && s.RemainingMs == ShopTakenMsg.RespawnMs) == 2,
            "confirmed checkout echoes the same cooldown to buyer and observer");
        Request(90, 3, pos, ShopKind.ReleaseShelf);
        Assert(Request(91, 5, pos)?.Ok == true, "cancelled native buy releases the slot");
        Request(90, 3, pos, ShopKind.ConfirmShelf);
        Assert(!pipe.Sent.Any(p => p.Msg is ShopTakenMsg), "late confirmation cannot consume the replacement lease");
        Request(91, 5, pos, ShopKind.ConfirmShelf);
        Request(91, 5, pos, ShopKind.ConfirmShelf);
        Assert(!pipe.Sent.Any(p => p.Msg is ShopTakenMsg) && Request(90, 4, pos)?.Ok == false &&
            Request(90, 5, below)?.Ok == false && host.Database.LastOperationId == op && host.Database.Items.Count == count,
            "duplicate confirmation is inert and no lease can grant an item or debit");
        host.ExecuteAdminCommand("save");
        host.SimulateCrashDispose();
        using var restart = new WorldServerHost(dir, new NullTransport(), config);
        var sidecar = restart.Database.Sidecars["world_ephemeral"];
        Assert(BitConverter.ToInt32(sidecar, 4) == 2, "both neighbouring confirmed cooldowns survive checkpoint recovery");
    }
}
