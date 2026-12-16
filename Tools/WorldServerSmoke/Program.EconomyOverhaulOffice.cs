using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedEconomyOverhaulOfficeClear(string tempRoot)
    {
        const ModFeatures feature = ModFeatures.EconomyOverhaul;
        var cfg = new ServerConfig { WorldId = "eo-office-clear", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var world = Path.Combine(tempRoot, "eo-office-clear");
        var transport = new ModApiSmokeTransport();
        var old = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, ModFeatures = feature };
        var next = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 52, NetId = 3,
            BubbleId = 2, BubbleEpoch = 2, ModFeatures = feature };
        var noMod = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = false, SessionId = 53, NetId = 4,
            BubbleId = 2, BubbleEpoch = 2, ModFeatures = ModFeatures.None };
        var peers = new[] { old, next, noMod };
        var w = new NetDataWriter();
        w.Put((byte)1); // office v1
        w.Put((byte)1); // one field
        w.Put("treasury");
        w.Put((byte)1); // int array
        w.Put(3);
        w.Put(130);
        w.Put(0);
        w.Put(0);
        var treasury = w.CopyData();
        var liveState = new OfficeStateMsg { Data = treasury };
        string key = ServerModCompatCoordinator.SidecarOfficeState;

        OfficeStateMsg[] Baseline(ServerModCompatCoordinator compat, ModFeatures features) =>
            compat.BuildBaselineMessages(features).Select(x => x.Message).OfType<OfficeStateMsg>().ToArray();

        void AssertLateClear(ServerModCompatCoordinator compat)
        {
            transport.Sent.Clear();
            compat.SendBaselineSidecars(transport, next.SessionId, next.ModFeatures, next.BubbleId);
            compat.SendBaselineSidecars(transport, noMod.SessionId, noMod.ModFeatures, noMod.BubbleId);
            var packets = transport.Sent.Where(p => p.Msg is OfficeStateMsg).ToArray();
            Assert(packets.Length == 1 && packets[0].SessionId == next.SessionId &&
                packets[0].Method == DeliveryMethod.ReliableOrdered && ((OfficeStateMsg)packets[0].Msg).Data.Length == 0,
                "The pending authority must receive an explicit ordered clear before entering its world");
        }

        using (var host = new WorldServerHost(world, transport, cfg))
        {
            Assert(Baseline(host.ModCompat, feature).Length == 0 && !host.Database.Sidecars.ContainsKey(key),
                "A new world has no office snapshot, not an explicit clear");
            host.ModCompat.SetPrimaryEconomyLeader(old.NetId);
            Assert(host.ModCompat.HandleModMessage(liveState, old, transport, peers),
                "The elected office authority can publish");
            Assert(Baseline(host.ModCompat, feature).Single().Data.SequenceEqual(treasury) &&
                Baseline(host.ModCompat, ModFeatures.None).Length == 0, "Only EO peers get office balances");

            // Existing (pre-fix format) sidecars with a serialized office remain readable.
            var legacy = host.Database.CloneSnapshot();
            Assert(Baseline(new ServerModCompatCoordinator(legacy, cfg), feature).Single().Data.SequenceEqual(treasury),
                "A nonempty legacy office record retains its bytes");

            var blob = legacy.Sidecars[key];
            legacy.Sidecars[key] = blob.Take(blob.Length - 1).ToArray();
            Assert(Baseline(new ServerModCompatCoordinator(legacy, cfg), feature).Length == 0,
                "A truncated legacy body is not a valid partial or empty office");
            legacy.Sidecars[key] = blob.Concat(new byte[] { 0 }).ToArray();
            Assert(Baseline(new ServerModCompatCoordinator(legacy, cfg), feature).Length == 0,
                "A legacy record must contain exactly its declared body");

            transport.Sent.Clear();
            Assert(host.ModCompat.HandleModMessage(new OfficeStateMsg { Data = Array.Empty<byte>() }, old, transport, peers),
                "The current authority can clear the office");
            var liveClears = transport.Sent.Where(p => p.Msg is OfficeStateMsg).ToArray();
            Assert(liveClears.Length == 1 && liveClears[0].SessionId == next.SessionId &&
                ((OfficeStateMsg)liveClears[0].Msg).Data.Length == 0, "Only an EO peer receives the live clear");
            AssertLateClear(host.ModCompat);
            host.WriteEmbeddedCheckpoint();
        }
        using (var restored = new WorldServerHost(world, transport, cfg))
        {
            AssertLateClear(restored.ModCompat);
            restored.ModCompat.SetPrimaryEconomyLeader(next.NetId);
            Assert(!restored.ModCompat.HandleModMessage(liveState, old, transport, peers),
                "The previous office authority cannot restore the cleared treasury");
            AssertLateClear(restored.ModCompat);
            Assert(restored.ModCompat.HandleModMessage(liveState, next, transport, peers) &&
                Baseline(restored.ModCompat, feature).Single().Data.SequenceEqual(treasury),
                "The new authority may publish an actual office after inheriting the cleared state");
        }
    }
}
