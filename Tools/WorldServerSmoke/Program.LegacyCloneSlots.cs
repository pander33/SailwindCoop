using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Clones made before 10000 must leave the range that ship mods use, with every saved link.
    private static void TestLegacyCloneSlotsMove(string root)
    {
        string world = Path.Combine(root, "legacy-clone-slots");
        var cfg = new ServerConfig { WorldId = "legacy-clone-slots", Port = 0, ShareMods = false, PauseWhenEmpty = false };
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), rented = Guid.NewGuid(), moddedAtThousands = Guid.NewGuid(),
            modded = Guid.NewGuid(), player = Guid.NewGuid();

        byte[] Compat(Action<BinaryWriter> body)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(0x534D4331u);
            body(w);
            w.Flush();
            return ms.ToArray();
        }

        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            void Add(Guid id, ushort boat, int prefab)
            {
                db.Vessels.Add(id, new VesselRecord { VesselId = id, BoatIndex = boat, PrefabIndex = prefab,
                    RealPos = new UnityEngine.Vector3(boat, 0f, 0f), Rot = UnityEngine.Quaternion.identity });
                db.VesselByBoatIndex.Add(boat, id);
            }
            Add(first, 1000, 10);
            Add(second, 1010, 40);
            Add(rented, 1020, 20);
            Add(moddedAtThousands, 1500, 1500); // a ship mod's own hull, not a clone
            Add(modded, 305, 305);
            db.Vessels[first].Moorings.Add(new MooringLinkDto { MooringIndex = 0, IsVesselTarget = true, TargetBoatIndex = 1010, IsActive = true });
            db.Vessels[modded].Moorings.Add(new MooringLinkDto { MooringIndex = 0, IsVesselTarget = true, TargetBoatIndex = 1000, IsActive = true });
            db.Players.Add(player, new PlayerRecord { PlayerId = player, Name = "Aboard", SupportKind = SupportAnchorKind.Vessel,
                SupportVesselId = second, SupportBoatIndex = 1010 });

            db.Sidecars[ServerModCompatCoordinator.SidecarSailPaint] = Compat(w =>
            {
                w.Write(5);
                w.Write("boat:1000"); w.Write("red");
                w.Write("1010/1/1020/0"); w.Write("sun"); // boat/mast/sail prefab/number: only the first one is a ship
                w.Write("305/1/1010/0"); w.Write("star");
                w.Write("boat:305"); w.Write("blue");
                w.Write("sail:21000"); w.Write("green");
            });
            db.Sidecars[ServerModCompatCoordinator.SidecarHooksHangMore] = Compat(w =>
            {
                w.Write(1);
                w.Write((byte)HookAttachmentKind.Anchor); w.Write(true); w.Write((ushort)1010);
                w.Write(77); w.Write(0); w.Write(0); w.Write(0);
            });
            var lease = new RentalLease
            {
                Payer = player, Crew = Guid.NewGuid(), Vessel = rented, Boat = 1020, Revision = 2, Day = 1, Change = RentalChange.Return,
                Terms = new RentalTariff124
                {
                    Scene = 20, Port = 0, Berth = 0, Currency = 0, Price = 16000, Deposit = 3200, Daily = 800, FxDay = 1,
                    GoldRate = 1, HomeRate = 1, EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest,
                    GameDigest = CargoPriceGridProvider.GameAssemblyDigest, SettingsDigest = new string('c', 64),
                },
            };
            db.Sidecars[lease.Key] = lease.Encode();
            host.WriteEmbeddedCheckpoint();
            Assert(host.TryFinalizeShutdown(out string error), "stop the old world: " + error);
        }

        // A nailed wall fixture stores its hull's slot in the item row.
        var walls = new WorldDatabase { WorldId = "legacy-clone-walls" };
        var hull = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 1000, PrefabIndex = 10 };
        walls.Vessels.Add(hull.VesselId, hull);
        walls.VesselByBoatIndex.Add(1000, hull.VesselId);
        walls.Items.Add(5, new ItemRecord { ItemId = 5, VesselId = hull.VesselId,
            NativeWall = new NativeWallMountMark(default, hull.VesselId, 1, 5, 12, 1, 1000, 10) });
        // Imported items can name their boat only inside the scene key. 1500 is a mod's own hull, 1010 is no ship here.
        walls.Vessels.Add(moddedAtThousands, new VesselRecord { VesselId = moddedAtThousands, BoatIndex = 1500, PrefabIndex = 1500 });
        walls.VesselByBoatIndex.Add(1500, moddedAtThousands);
        walls.Items.Add(6, new ItemRecord { ItemId = 6, SceneKey = "parent:1000;inv:1000", LastConfirmedSceneKey = "Port_2;parent:1000" });
        walls.Items.Add(7, new ItemRecord { ItemId = 7, SceneKey = "parent:1500", LastConfirmedSceneKey = "parent:1010" });
        LegacyCloneSlots.Move(walls);
        Assert(walls.Items[5].NativeWall.Value.Boat == 10000, "a wall fixture follows its ship");
        Assert(walls.Items[6].SceneKey == "parent:10000;inv:1000" && walls.Items[6].LastConfirmedSceneKey == "Port_2;parent:10000",
            "an item placed on a ship through its scene key follows the ship: " + walls.Items[6].SceneKey + " " + walls.Items[6].LastConfirmedSceneKey);
        Assert(walls.Items[7].SceneKey == "parent:1500" && walls.Items[7].LastConfirmedSceneKey == "parent:1010",
            "other parents keep their number");

        Dictionary<Guid, ushort> moved;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            moved = db.Vessels.Values.ToDictionary(v => v.VesselId, v => v.BoatIndex);
            Assert(moved[first] == 10000 && moved[second] == 10010 && moved[rented] == 10020,
                "old clones move to new blocks in their old order: " + moved[first] + "/" + moved[second] + "/" + moved[rented]);
            Assert(moved[modded] == 305 && moved[moddedAtThousands] == 1500, "a mod's own hull keeps its slot");
            Assert(db.VesselByBoatIndex.Count == db.Vessels.Count &&
                   db.Vessels.Values.All(v => db.VesselByBoatIndex[v.BoatIndex] == v.VesselId), "index map follows the vessels");
            Assert(db.Vessels[first].Moorings[0].TargetBoatIndex == 10010 && db.Vessels[modded].Moorings[0].TargetBoatIndex == 10000,
                "moorings follow the target ship");
            Assert(db.Players[player].SupportBoatIndex == 10010, "a player stays aboard the same ship");
            var paint = db.Sidecars[ServerModCompatCoordinator.SidecarSailPaint];
            var keys = new List<string>();
            using (var r = new BinaryReader(new MemoryStream(paint), Encoding.UTF8))
            {
                r.ReadUInt32();
                for (int n = r.ReadInt32(); n > 0; n--) { keys.Add(r.ReadString()); r.ReadString(); }
            }
            Assert(keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(new[] { "10010/1/1020/0", "305/1/1010/0", "boat:10000", "boat:305", "sail:21000" }),
                "paint follows the ship: " + string.Join(",", keys));
            var hooks = db.Sidecars[ServerModCompatCoordinator.SidecarHooksHangMore];
            Assert(BitConverter.ToUInt16(hooks, 4 + 4 + 1 + 1) == 10010, "a hook follows its ship");
            var row = RentalLease.Decode(db.Sidecars.Single(p => p.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal)).Value);
            Assert(row.Boat == 10020 && row.Vessel == rented, "a rental record follows its ship");
            Assert(Directory.GetDirectories(root, "legacy-clone-slots.before-clone-slots-*").Length == 1,
                "the world is copied before ships are renumbered");
            Assert(host.TryFinalizeShutdown(out string error), "stop the moved world: " + error);
        }

        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(host.Database.Vessels.Values.All(v => moved[v.VesselId] == v.BoatIndex), "the move is saved and happens once");
            Assert(Directory.GetDirectories(root, "legacy-clone-slots.before-clone-slots-*").Length == 1, "no second copy");
            Assert(host.TryFinalizeShutdown(out string error), "stop again: " + error);
        }

        // A server that fails after the copy starts again and again: an unchanged world is copied once.
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest), "read the stopped world");
        string[] Copies() => Directory.GetDirectories(root, "legacy-clone-slots.before-repeat-*");
        WorldStorageService.BackupBeforeUpgrade(world, manifest, "repeat");
        WorldStorageService.BackupBeforeUpgrade(world, manifest, "repeat");
        Assert(Copies().Length == 1, "a repeated start copied an unchanged world again");
        string damaged = Path.Combine(Copies()[0], "current.manifest");
        File.WriteAllText(damaged, "damaged");
        File.Delete(damaged + ".bak");
        WorldStorageService.BackupBeforeUpgrade(world, manifest, "repeat");
        Assert(Copies().Length == 2, "a damaged copy was taken for a good one");

        // With every block taken the clone stays put, and a start that moves nothing makes no copy.
        string full = Path.Combine(root, "legacy-clone-full");
        var fullCfg = new ServerConfig { WorldId = "legacy-clone-full", Port = 0, ShareMods = false, PauseWhenEmpty = false };
        using (var host = new WorldServerHost(full, new NullTransport(), fullCfg))
        {
            var db = host.Database;
            void Add(ushort boat)
            {
                var id = Guid.NewGuid();
                db.Vessels.Add(id, new VesselRecord { VesselId = id, BoatIndex = boat, PrefabIndex = 10 });
                db.VesselByBoatIndex.Add(boat, id);
            }
            Add(1000);
            for (ushort slot; (slot = db.AllocateClonedBoatIndex()) != 0;) Add(slot);
            host.WriteEmbeddedCheckpoint();
            Assert(host.TryFinalizeShutdown(out string error), "stop the full world: " + error);
        }
        using (var host = new WorldServerHost(full, new NullTransport(), fullCfg))
        {
            Assert(host.Database.VesselByBoatIndex.ContainsKey(1000), "a clone without a free block keeps its slot");
            Assert(Directory.GetDirectories(root, "legacy-clone-full.before-clone-slots-*").Length == 0, "no copy when nothing can move");
            Assert(host.TryFinalizeShutdown(out string error), "stop the full world again: " + error);
        }
    }
}
