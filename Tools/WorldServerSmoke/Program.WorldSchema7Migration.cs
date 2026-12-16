using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestWorldSchema7Migration()
    {
        WorldDatabase seed = WorldDatabase.CreateDefault("migration");
        VesselRecord vessel = seed.Vessels.Values.First();
        var cargo = new ItemRecord { ItemId = 100, PrefabIndex = 5, MissionIndex = 2 };
        Guid owner = Guid.Parse("da358933-efa7-48aa-aa12-b67601724242");
        PlayerRecord player = seed.GetOrCreatePlayer(owner, "Legacy", "");
        player.LastVisitedPort = 3;
        player.Reputation[7] = 77;
        player.BeltItemIds[1] = 81;
        seed.Crews[player.CrewId].SavedMissions.Add(new SailwindCoop.Net.MissionEntry { MissionIndex = 2, GoodCount = 3 });

        byte[] LegacyWorld(int version, bool trailer)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(0x57535430u + (uint)version);
            writer.Write(version);
            writer.Write(seed.WorldId);
            writer.Write(30L);
            writer.Write(2);
            writer.Write(13f);
            writer.Write(4UL);
            writer.Write(3u);
            writer.Write(101u);
            writer.Write((ushort)18);
            writer.Write(1);
            WorldDatabase.WriteVessel(writer, vessel, version);
            if (version >= 6)
            {
                writer.Write((byte)0);
                writer.Write("");
                writer.Write("");
            }
            writer.Write(1);
            WorldDatabase.WriteItem(writer, cargo, version);
            writer.Write(0);
            if (trailer)
            {
                writer.Write(1);
                writer.Write(vessel.VesselId.ToByteArray());
                writer.Write(1234L);
            }
            return stream.ToArray();
        }

        for (int version = 1; version <= 6; version++)
        {
            var upgraded = new WorldDatabase();
            upgraded.LoadWorldState(LegacyWorld(version, false));
            Assert(upgraded.SchemaVersion == 7 && upgraded.WorldEpoch == 1 && upgraded.TimeOfDay == 13f &&
                   upgraded.Items[100].IsSold && upgraded.Items[100].DaysInStorage == 0 &&
                   upgraded.Items[100].MissionIndex == (version >= 5 ? 2 : -1),
                "Legacy WST" + version + " lost fields or did not use compatibility defaults");
        }

        var db = new WorldDatabase();
        db.LoadWorldState(LegacyWorld(6, true));
        Assert(db.Vessels[vessel.VesselId].LastManualRestoreUtcMs == 1234L, "Legacy WST6 restore metadata lost");
        var profiles = seed.SerializeProfiles(Array.Empty<OperationReceiptRecord>());
        Assert(BitConverter.ToUInt32(profiles, 0) == 0x50524F35u, "Profiles must remain PRO5");
        db.LoadProfiles(profiles);
        Assert(db.Players[owner].LastVisitedPort == 3 && db.Players[owner].Reputation[7] == 77 &&
               db.Players[owner].BeltItemIds[1] == 81 && db.Crews[player.CrewId].SavedMissions.Single().GoodCount == 3,
            "PRO5 owner or crew fields lost");

        db.WorldEpoch = 5;
        db.Items[100].IsSold = false;
        db.Items[100].DaysInStorage = 9;
        var snapshot = db.CloneSnapshot();
        var raw = snapshot.SerializeWorldState();
        var restored = new WorldDatabase();
        restored.LoadWorldState(raw);
        Assert(BitConverter.ToUInt32(raw, 0) == 0x57535437u &&
               restored.WorldEpoch == 5 && restored.Vessels[vessel.VesselId].LastManualRestoreUtcMs == 1234L &&
               !restored.Items[100].IsSold && restored.Items[100].DaysInStorage == 9,
            "WST7 checkpoint lost new or previously optional metadata");
        var bootstrap = JoinBootstrapCodec.Decode(restored.BuildJoinBootstrapRaw(Guid.Empty, 4L, true));
        Assert(bootstrap.SchemaVersion == 7 && bootstrap.WorldEpoch == 5 &&
               !bootstrap.Items.Single().IsSold && bootstrap.Items.Single().DaysInStorage == 9,
            "Current world bootstrap did not preserve WST7 metadata");
        try
        {
            restored.LoadWorldState(raw.Take(raw.Length - 1).ToArray());
            Assert(false, "Truncated WST7 epoch must not be accepted");
        }
        catch (EndOfStreamException) { }
    }
}
