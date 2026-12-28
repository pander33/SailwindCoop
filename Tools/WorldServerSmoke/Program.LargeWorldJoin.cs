using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestLargeWorldJoin()
    {
        var db = new WorldDatabase { WorldId = "large-fleet" };
        var viewer = db.GetOrCreatePlayer(Guid.NewGuid(), "Viewer", "");
        var other = db.GetOrCreatePlayer(Guid.NewGuid(), "Other", "");
        const int active = 4097;
        for (int i = 0; i <= active; i++)
        {
            var boat = new VesselRecord
            {
                VesselId = Guid.NewGuid(), OwnerCrewId = viewer.CrewId, PrefabIndex = 10,
                BoatIndex = (ushort)(WorldDatabase.FirstClonedBoatIndex + i * WorldDatabase.ClonedBoatIndexStride),
                IsStored = i == active
            };
            db.Vessels.Add(boat.VesselId, boat);
            db.VesselByBoatIndex.Add(boat.BoatIndex, boat.VesselId);
            db.Crews[viewer.CrewId].OwnedVesselIds.Add(boat.VesselId);
        }
        for (int i = 0; i < 1025; i++)
        {
            ushort scene = (ushort)(ushort.MaxValue - i);
            var buyer = i % 2 == 0 ? viewer : other;
            db.OwnedHouses.Add(scene, buyer.CrewId);
            db.OwnedHouseOriginalBuyers.Add(scene, buyer.PlayerId);
        }
        var restored = new WorldDatabase();
        restored.LoadWorldState(db.SerializeWorldState());
        restored.LoadProfiles(db.SerializeProfiles(Array.Empty<OperationReceiptRecord>()));
        Assert(restored.Vessels.Count == active + 1 && restored.OwnedHouses.Count == 1025 &&
            db.OwnedHouseOriginalBuyers.All(x => restored.OwnedHouseOriginalBuyers[x.Key] == x.Value),
            "checkpoint lost stored ship or house buyers");

        var packed = restored.BuildJoinBootstrapCompressed(viewer.PlayerId, 17, out int size, out uint crc);
        const int chunk = 8192;
        var transport = new CapturingTransport();
        WorldServerHost.SendBootstrapChunks(transport, 7, packed, chunk, (packed.Length + chunk - 1) / chunk);
        var received = transport.Sent.SelectMany(x => ((JoinBootstrapChunkMsg)x.Msg).Data).ToArray();
        var raw = received.Length == size ? received : SaveCompression.Unpack(received, size);
        Assert(transport.Sent.Count > 1 && Crc32.Compute(raw) == crc, "large join chunks changed the snapshot");
        var join = JoinBootstrapCodec.Decode(raw);
        Assert(join.Vessels.Count == active && join.Vessels.All(v => !v.IsStored && v.OwnerCrewId == viewer.CrewId &&
            db.VesselByBoatIndex[v.BoatIndex] == v.VesselId) && join.Vessels.Select(v => v.BoatIndex).Distinct().Count() == active,
            "large fleet lost a vessel, index or owner");
        Assert(join.AllPurchasedHouses.SequenceEqual(db.OwnedHouses.Keys.OrderBy(x => x)) &&
            join.AllPurchasedHouseCrewIds.SequenceEqual(join.AllPurchasedHouses.Select(h => db.OwnedHouses[h])) &&
            join.PlayerCrewHouses.SequenceEqual(join.AllPurchasedHouses.Where(h => db.OwnedHouses[h] == viewer.CrewId)),
            "global and crew house lists must keep their owner mapping");
    }

    private static void TestHouseSnapshotBounds()
    {
        void Reject(Action action, string reason)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception(reason);
        }

        var empty = JoinBootstrapCodec.Encode(new JoinBootstrapData());
        // Empty V7 tail contains five int counts and the epoch.
        int fleetOffset = empty.Length - 5 * sizeof(int) - sizeof(ulong);
        foreach (int count in new[] { -1, 4097, WorldDatabase.MaxVesselRecords + 1, int.MaxValue })
        {
            BitConverter.GetBytes(count).CopyTo(empty, fleetOffset);
            Reject(() => JoinBootstrapCodec.Decode(empty), "accepted impossible vessel count");
        }

        var owner = Guid.NewGuid();
        var scenes = Enumerable.Range(1, ushort.MaxValue).Select(i => (ushort)i).ToArray();
        var owners = Enumerable.Repeat(owner, scenes.Length).ToArray();
        var data = new JoinBootstrapData { AllPurchasedHouses = scenes, AllPurchasedHouseCrewIds = owners,
            Player = new PlayerRecord { CrewId = owner }, PlayerCrewHouses = scenes };
        var raw = JoinBootstrapCodec.Encode(data);
        var full = JoinBootstrapCodec.Decode(raw);
        Assert(full.PlayerCrewHouses.SequenceEqual(scenes) && full.AllPurchasedHouseCrewIds.SequenceEqual(owners),
            "maximum house bootstrap lost rows");
        int ownerCount = raw.Length - sizeof(ulong) - owners.Length * 16 - sizeof(int);
        BitConverter.GetBytes(64).CopyTo(raw, ownerCount);
        Reject(() => JoinBootstrapCodec.Decode(raw), "partial bootstrap owner list accepted");
        data.AllPurchasedHouseCrewIds = new[] { owner };
        Reject(() => JoinBootstrapCodec.Encode(data), "partial bootstrap owner list silently written");

        var live = new VesselLifecycleStateMsg { Kind = VesselLifecycleStateMsg.KindHouseOwnershipSync,
            HouseSceneIndices = scenes, HouseOwnerCrewIds = owners };
        byte[] frame = Protocol.Write(live).CopyData();
        VesselLifecycleStateMsg Read(int length) => Protocol.ReadBody(MsgType.VesselLifecycleState,
            new NetDataReader(frame, 1, length)) as VesselLifecycleStateMsg;
        var snapshot = Read(frame.Length);
        Assert(frame.Length <= VesselLifecycleStateMsg.MaxWireBytes && snapshot.HouseSceneIndices.SequenceEqual(scenes) &&
            snapshot.HouseOwnerCrewIds.SequenceEqual(owners), "maximum live house snapshot lost rows");
        Assert(Read(frame.Length - 18) == null, "truncated house packet accepted");
        int last = frame.Length - 1 - 18;
        BitConverter.GetBytes((ushort)1).CopyTo(frame, last);
        Assert(Read(frame.Length) == null, "duplicate house scene accepted");
        live.HouseOwnerCrewIds = Array.Empty<Guid>();
        Reject(() => Protocol.Write(live), "mismatched live house rows accepted");

        var legacy = new WorldDatabase();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((byte)1);
        writer.Write(1025);
        for (int i = 1; i <= 1025; i++) { writer.Write((ushort)i); writer.Write(owner.ToByteArray()); }
        legacy.Sidecars["world_houses"] = buffer.ToArray();
        legacy.RestoreHousesSidecar();
        Assert(legacy.OwnedHouses.Count == 1025 && legacy.OwnedHouses[1025] == owner, "V1 sidecar lost houses");
        var ownerless = buffer.ToArray();
        Array.Clear(ownerless, 5 + sizeof(ushort), 16);
        legacy.Sidecars["world_houses"] = ownerless;
        legacy.RestoreHousesSidecar();
        Assert(legacy.OwnedHouses.Count == 1024 && !legacy.OwnedHouses.ContainsKey(1), "ownerless legacy row was not skipped");
        // Damage must not stop the world from opening: the loader would fall back to an older checkpoint.
        Assert(legacy.HousesSidecarProblem == "", "a readable house list was reported as damaged");
        legacy.Sidecars["world_houses"] = buffer.ToArray().Take(5 + 18 * 1000 + 7).ToArray();
        legacy.RestoreHousesSidecar();
        Assert(legacy.OwnedHouses.Count == 1000 && legacy.HousesSidecarProblem != "", "truncated house list lost its readable rows");
        legacy.Sidecars["world_houses"] = new byte[] { 9 };
        legacy.RestoreHousesSidecar();
        Assert(legacy.OwnedHouses.Count == 0 && legacy.HousesSidecarProblem != "", "unreadable house list was not reported");
        legacy.OwnedHouses[7] = owner;
        legacy.OwnedHouses[8] = Guid.Empty;
        legacy.PersistHousesSidecar();
        legacy.RestoreHousesSidecar();
        Assert(legacy.OwnedHouses.Count == 1 && legacy.OwnedHouses[7] == owner, "an ownerless house stopped the save");
    }

    private static void TestLargeHousePurchaseUdp(string root)
    {
        var cfg = new ServerConfig { WorldId = "large-house-udp", Port = 0, UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice, ShareMods = false };
        using var transport = new LiteNetLibWorldTransport(10, 10000);
        Assert(transport.Start("127.0.0.1", 0, 4), "bind house UDP transport");
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), transport, cfg);
        using var client = new TestUdpClient();
        using var second = new TestUdpClient();
        using var third = new TestUdpClient();
        var all = new[] { client, second, third };
        JoinInteractiveClient(host, transport.BoundPort, cfg, client, "Buyer",
            _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
        JoinInteractiveClient(host, transport.BoundPort, cfg, second, "Second",
            _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, client);
        JoinInteractiveClient(host, transport.BoundPort, cfg, third, "Third",
            _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, client, second);
        PumpUntilAll(() => host.PlayingCount == 3, 5000, host, all);
        var buyer = host.Database.Players[client.Identity.PlayerId];
        buyer.Currencies[3] = 25000;
        for (int i = 0; i < 8192; i++)
            host.Database.OwnedHouses.Add((ushort)(ushort.MaxValue - i), buyer.CrewId);
        long prepared = transport.GetTraffic(MsgType.VesselLifecycleState).FramesPrepared;
        client.Send(new VesselPurchaseOrHouseRequestMsg { SceneIndex = 202, ClientRequestId = 502, ExpectedPrice = 8000 });
        bool HasHouses(TestUdpClient c) => c.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync);
        PumpUntilAll(() => all.All(HasHouses), 10000, host, all);
        var update = client.ReceivedLifecycles.Single(m => m.RequestId == 502);
        Assert(update.Succeeded && update.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync &&
            update.BoatIndex == 202 && update.OwnerCrewId == buyer.CrewId &&
            update.HouseSceneIndices.Length == 8193 && update.HouseSceneIndices.Contains(ushort.MaxValue) &&
            update.HouseSceneIndices.Contains((ushort)202) && update.HouseOwnerCrewIds.All(x => x == buyer.CrewId),
            "large reliable purchase did not publish the entire house map: " + update.ErrorReason);
        foreach (var watcher in new[] { second, third })
        {
            var seen = watcher.ReceivedLifecycles.Single(m => m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync);
            Assert(seen.Succeeded && seen.RequestId == 0 && seen.BoatIndex == 202 && seen.OwnerCrewId == buyer.CrewId &&
                seen.HouseSceneIndices.SequenceEqual(update.HouseSceneIndices) &&
                seen.HouseOwnerCrewIds.SequenceEqual(update.HouseOwnerCrewIds), "observer received a different house map");
        }
        Assert(transport.GetTraffic(MsgType.VesselLifecycleState).FramesPrepared - prepared == 2,
            "house map must be serialized once for the buyer and once for all observers");
    }
}
