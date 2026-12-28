using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // T12: the guests join the new world while it opens. Both worlds are real folders of the embedded worlds root.
    private static void RunGuestCarryoverStartTests(string root)
    {
        Test("HostThisGame T12: the previous world is read without changing it", () => TestCarrySourceRead(Path.Combine(root, "cs-read")));
        Test("HostThisGame T12: operations after the last checkpoint are read too", () => TestCarrySourceWal(Path.Combine(root, "cs-wal")));
        Test("HostThisGame T12: services see the guests and they are durable before the socket", () => TestCarryStart(Path.Combine(root, "cs-start")));
        Test("HostThisGame T12: a failed or interrupted start writes nothing", () => TestCarryStartFails(Path.Combine(root, "cs-fail")));
        Test("HostThisGame T12: three hosted games in a row keep everyone's things", () => TestCarryFullCircle(Path.Combine(root, "cs-circle")));
        Test("HostThisGame T12: purchases in a world opened again from the world list", () => TestCarryLaterPurchase(Path.Combine(root, "cs-later")));
        Test("HostThisGame T12: a large world", () => TestCarryLarge(Path.Combine(root, "cs-large")));
    }

    private sealed class CarryDisk
    {
        internal readonly string Worlds, Key;
        internal readonly ClientIdentity Owner;
        private readonly string _config, _configId;

        internal CarryDisk(string root)
        {
            Worlds = Path.Combine(root, "worlds");
            Key = Path.Combine(root, "owner.key");
            Directory.CreateDirectory(root);
            Owner = IdentityCrypto.LoadOrCreateKeyFile(Key);
            var seed = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "seed"), Key);
            using (var host = M4PrepareOwned(seed).Open(new NullTransport())) Assert(host.TryFinalizeShutdown(out _), "seed");
            _config = File.ReadAllText(Path.Combine(seed.WorldDirectory, "server.config.json"));
            _configId = seed.WorldId;
        }

        internal Guid Write(WorldDatabase db)
        {
            string dir = Path.Combine(Worlds, db.WorldId);
            using (var writer = new CheckpointWriter(dir))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
                writer.EnsureTemplate();
                Assert(writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>()) != null, "fixture checkpoint");
            }
            File.WriteAllText(Path.Combine(dir, "server.config.json"), _config.Replace(_configId, db.WorldId));
            Directory.CreateDirectory(Path.Combine(dir, "operations"));
            return Guid.ParseExact(db.WorldId, "N");
        }

        internal string Folder(Guid world) => Path.Combine(Worlds, world.ToString("N"));
        internal HostedCarryoverSource Read(Guid world) => HostedCarryoverSource.Read(Worlds, world, Key);

        internal WorldServerHost Open(Guid world, HostedCarryoverSource source, IWorldServerTransport transport = null)
        {
            var selection = PlayableWorldSelection.ForOwnedWorld(EmbeddedOwnedWorld.SelectCurrent(Worlds, world, Key));
            selection.Carryover = source;
            return PlayableWorldStartup.PrepareEmbedded(Folder(world), selection).Open(transport ?? new NullTransport());
        }

        internal WorldDatabase Load(Guid world)
        {
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(Folder(world), out var db, out _, out _), "checkpoint loads");
            db.RestoreHousesSidecar();
            return db;
        }
    }

    private static void TestCarrySourceRead(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        var fresh = NextCarryGenesis(disk.Owner, c.Old);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh);
        var before = M4FileSnapshot(disk.Folder(old));
        var freshBefore = M4FileSnapshot(disk.Folder(next));
        var source = disk.Read(old);
        Assert(source.WorldId == old && source.Generation == 1, "source facts");
        var report = source.Try(disk.Folder(next));
        Assert(report.Players == 3 && report.Vessels == 4 && report.Told.Count == 3, "trial " + report.Players + "/" + report.Vessels + "/" + report.Told.Count);
        Assert(source.Try(disk.Folder(next)).Items == report.Items, "a trial changes neither world, so it can be repeated");
        Assert(M4SameFiles(disk.Folder(old), before) && M4SameFiles(disk.Folder(next), freshBefore), "both folders are byte-identical");
        Assert(source.Try(disk.Folder(old)) == null, "a played world takes no guests");

        void Refuses(string reason, Action action)
        {
            try { action(); }
            catch (Exception e) when (e is InvalidDataException || e is IOException)
            {
                Assert(e.Message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0, "unexpected reason: " + e.Message);
                return;
            }
            throw new Exception("not refused: " + reason);
        }
        string foreign = Path.Combine(root, "foreign.key");
        IdentityCrypto.LoadOrCreateKeyFile(foreign);
        Refuses("", () => HostedCarryoverSource.Read(disk.Worlds, old, foreign));
        Refuses("no longer on this computer", () => disk.Read(Guid.NewGuid()));
        using (File.Open(Path.Combine(disk.Folder(old), "world.lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            Refuses("", () => disk.Read(old)); // it is running
        string state = Directory.GetFiles(disk.Folder(old), "world-state.bin", SearchOption.AllDirectories).Single();
        byte[] bytes = File.ReadAllBytes(state);
        File.WriteAllBytes(state, bytes.Take(bytes.Length / 2).ToArray());
        Refuses("Cannot verify current world checkpoint", () => disk.Read(old));
        File.WriteAllBytes(state, bytes);
        Assert(M4SameFiles(disk.Folder(old), before) && disk.Read(old).Generation == 1, "refusals change nothing");
    }

    private static void TestCarrySourceWal(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        var fresh = NextCarryGenesis(disk.Owner, c.Old);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh);
        Guid first = c.First.PlayerId;
        var host = disk.Open(old, null);
        host.Economy.ApplyWalletDeltaExplicit(first, Guid.NewGuid(), 0, 25, false, 1000L);
        int money = host.Database.Players[first].Currencies[0];
        host.SimulateCrashDispose();
        Assert(money == 95 && disk.Load(old).Players[first].Currencies[0] == 70, "the money is only in the journal: " + money);
        using var opened = disk.Open(next, disk.Read(old));
        Assert(opened.Database.Players[first].Currencies[0] == 95, "the journal was not read");
    }

    private sealed class CarryTransport : IWorldServerTransport
    {
        internal readonly List<string> Notices = new List<string>();
        public void SendToPeer(uint id, byte channel, DeliveryMethod method, INetMessage msg)
        { if (msg is GameplayNoticeMsg n) Notices.Add(id + ":" + n.Kind + ":" + n.Detail); }
        public void SendRawEnvelope(uint id, byte channel, DeliveryMethod method, uint bubble, uint epoch, uint sender, MsgType type, ArraySegment<byte> payload) { }
        public void SendRawDirect(uint id, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload) { }
        public void DisconnectPeer(uint id, RejectReason reason, string detail) { }
    }

    private static void TestCarryStart(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        c.Old.OwnedHouses[41] = c.HostCrew.CrewId;
        void Slot(WorldDatabase db)
        {
            db.OwnedHouses[7] = VanillaOwnerImport.PendingAssetCrew(db);
            db.PersistHousesSidecar();
        }
        var fresh = NextCarryGenesis(disk.Owner, c.Old, Slot);
        var alone = NextCarryGenesis(disk.Owner, c.Old, Slot);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh), without = disk.Write(alone);
        ushort[] houses = disk.Load(next).OwnedHouses.Keys.OrderBy(h => h).ToArray();
        Assert(houses.Contains((ushort)7), "fixture house");
        Guid first = c.First.PlayerId, owner = c.Owner.PlayerId;

        using (var host = disk.Open(without, null))
            Assert(host.Database.Players.Count == 0 && !HostedGuestCarryover.TryReadMark(host.Database, out _), "without a source nothing changes");

        var transport = new CarryTransport();
        var opened = disk.Open(next, disk.Read(old), transport);
        Assert(opened.Economy != null && opened.Database.Players.Count == 3 && opened.Database.Vessels.ContainsKey(c.FirstBoat.VesselId) &&
            opened.Database.Crews.Values.Any(crew => crew.CrewId == c.SoloCrew.CrewId), "the running world has the guests");
        Assert(houses.All(opened.Database.OwnedHouses.ContainsKey), "the owner's houses from the slot were lost: " + string.Join(",", opened.Database.OwnedHouses.Keys));
        RequireNoDanglingReferences(opened.Database);
        opened.TellCarriedGuest(first, 5u);
        opened.TellCarriedGuest(first, 5u);
        opened.TellCarriedGuest(owner, 6u);
        Assert(transport.Notices.SequenceEqual(new[] { "5:ActionUnavailable:Your boats and items from the last session are here." }),
            "notices: " + string.Join("|", transport.Notices));
        opened.SimulateCrashDispose(); // before the owner joined

        var saved = disk.Load(next);
        Assert(HostedGuestCarryover.TryReadMark(saved, out var mark) && mark.SourceWorld == old && saved.Players.Count == 3 && houses.All(saved.OwnedHouses.ContainsKey),
            "the result was not durable before the socket");
        int items = saved.Items.Count;
        using (var again = disk.Open(next, disk.Read(old)))
        {
            Assert(again.Database.Players.Count == 3 && again.Database.Items.Count == items, "a second start with the same source does nothing");
            JoinCarryOwner(again.Economy, again.Database, owner);
            var crew = again.Database.Crews[again.Database.Players[owner].CrewId];
            Assert(crew.MemberPlayerIds.Contains(first) && crew.MemberPlayerIds.Contains(c.Second.PlayerId) && crew.LeaderPlayerId == owner, "friends are in the host crew");
            Assert(houses.All(h => again.Database.OwnedHouses[h] == crew.CrewId), "houses belong to the host crew");
            Assert(again.TryFinalizeShutdown(out string error), "stop: " + error);
        }
    }

    private static void TestCarryStartFails(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        var fresh = NextCarryGenesis(disk.Owner, c.Old);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh);
        var source = disk.Read(old);
        string pointer = Path.Combine(disk.Folder(next), "current.manifest");
        byte[] before = File.ReadAllBytes(pointer);

        // Its host crew belongs to somebody else: Apply refuses, here in the trial and there under the lock.
        var stranger = CreateCarryWorld(disk.Owner);
        NextCarryGenesis(disk.Owner, stranger.Old);
        HostCrewRecord.Record(stranger.Old, stranger.First.PlayerId, stranger.HostCrew.CrewId);
        var wrong = disk.Read(disk.Write(stranger.Old));
        CarryRefuses(() => wrong.Try(disk.Folder(next)), "belongs to another player");
        CarryRefuses(() => { using var host = disk.Open(next, wrong); }, "belongs to another player");
        Assert(File.ReadAllBytes(pointer).SequenceEqual(before) && disk.Load(next).Players.Count == 0, "a refused start changed the world");

        using (var host = disk.Open(next, source)) Assert(host.Database.Players.Count == 3, "the same world still starts with the right source");
    }

    private static void TestCarryFullCircle(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        Guid owner = c.Owner.PlayerId, first = c.First.PlayerId;
        var world = c.Old;
        Guid previous = Guid.Empty;
        string Things(WorldDatabase db) => string.Join(";", db.Players.Values.OrderBy(p => p.PlayerId).Select(p => p.Name + "=" + string.Join(",", p.Currencies))) + "/" +
            string.Join(",", db.Items.Values.Where(i => i.Placement != ItemPlacementKind.Tombstone).Select(i => i.PrefabIndex).OrderBy(i => i)) + "/" +
            string.Join(",", db.Vessels.Values.Select(v => v.CustomName).OrderBy(n => n, StringComparer.Ordinal));
        string expected = null;
        for (int round = 1; round <= 3; round++)
        {
            var next = NextCarryGenesis(disk.Owner, world); // stop, solo sailing, host again
            if (previous == Guid.Empty) previous = disk.Write(world);
            else using (var writer = new CheckpointWriter(disk.Folder(previous)))
            {
                writer.AcquireWorldLock();
                Assert(writer.WriteCheckpoint(world, Array.Empty<OperationReceiptRecord>()) != null, "final checkpoint with the list");
            }
            Guid id = disk.Write(next);
            using (var host = disk.Open(id, disk.Read(previous)))
            {
                JoinCarryOwner(host.Economy, host.Database, owner);
                RequireNoDanglingReferences(host.Database);
                Assert(host.Database.Players[first].Currencies[0] == 70, "guest money in round " + round);
                Assert(host.TryFinalizeShutdown(out string error), "stop: " + error);
            }
            world = disk.Load(id);
            expected = expected ?? Things(world);
            Assert(Things(world) == expected, "round " + round + ":\n" + Things(world) + "\nexpected\n" + expected);
            previous = id;
        }
    }

    private static void TestCarryLaterPurchase(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        c.First.Currencies[3] = 5000;
        var fresh = NextCarryGenesis(disk.Owner, c.Old);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh), first = c.First.PlayerId, boat;
        using (var host = disk.Open(old, null)) // from the ordinary world list
        {
            Assert(host.Economy.PurchaseCloneVessel(first, 20, 10500, 3000, new VesselSpawnPlan(new Vector3(700f, 0f, 700f), Quaternion.identity, true, 10f, false,
                false, -1, default), 1000L, out var bought, out string error), "purchase: " + error);
            boat = bought.VesselId;
            var item = AddTestItem(host.Database, host.Database.AllocateItemId(), 222, ItemPlacementKind.VesselDeck, vesselId: c.Slot.VesselId);
            host.Economy.AssignPurchase(item, first, false);
            Assert(host.TryFinalizeShutdown(out error), "stop: " + error);
        }
        using (var host = disk.Open(next, disk.Read(old)))
        {
            Assert(host.Database.Players[first].Currencies[3] == 2000, "the money was spent");
            Assert(host.Database.Vessels.TryGetValue(boat, out var carried) && carried.OriginalOwnerPlayerId == first, "the bought boat was lost");
            Assert(host.Database.Items.Values.Count(i => i.PrefabIndex == 222) == 1, "the bought thing was lost");
            JoinCarryOwner(host.Economy, host.Database, c.Owner.PlayerId);
            RequireNoDanglingReferences(host.Database);
            Assert(host.TryFinalizeShutdown(out string error), "stop: " + error);
        }
        // The next ordinary Save and stop knows both, so they come exactly once again.
        var world = disk.Load(next);
        var third = NextCarryGenesis(disk.Owner, world);
        HostedGuestCarryover.Apply(third, world, 2, c.Owner.PlayerId);
        Assert(third.Vessels.ContainsKey(boat) && third.Items.Values.Count(i => i.PrefabIndex == 222) == 1, "third world");
    }

    private static void TestCarryLarge(string root)
    {
        var disk = new CarryDisk(root);
        var c = CreateCarryWorld(disk.Owner);
        for (uint i = 0; i < 20000; i++)
            AddTestItem(c.Old, 1000 + i, 5, ItemPlacementKind.VesselDeck, ItemAccessMode.Personal, c.First.PlayerId, vesselId: c.FirstBoat.VesselId);
        var fresh = NextCarryGenesis(disk.Owner, c.Old);
        Guid old = disk.Write(c.Old), next = disk.Write(fresh);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var source = disk.Read(old);
        long read = watch.ElapsedMilliseconds;
        var report = source.Try(disk.Folder(next));
        long tried = watch.ElapsedMilliseconds;
        using (var host = disk.Open(next, source)) Assert(host.Database.Items.Count > 20000 && report.Items > 20000, "items");
        Console.WriteLine("  carry-over of " + report.Items + " items: read " + read + " ms, trial " + (tried - read) + " ms, whole start " +
            (watch.ElapsedMilliseconds - tried) + " ms");
    }
}
