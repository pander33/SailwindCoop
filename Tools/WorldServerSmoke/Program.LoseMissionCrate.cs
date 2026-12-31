using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // For the check in the game: there is no honest way to lose a crate on purpose. Only for a copy of a stopped world.
    private static int LoseMissionCrate(string world)
    {
        if (!File.Exists(Path.Combine(world, "current.manifest"))) { Console.Error.WriteLine("No world in " + world); return 2; }
        using (var writer = new CheckpointWriter(world))
        {
            try { writer.AcquireWorldLock(); }
            catch (IOException) { Console.Error.WriteLine("The world is in use: " + world); return 2; }
            using (var host = new WorldServerHost(world, new NullTransport(), new ServerConfig(), writer, offlineMaintenanceMode: true, standardStandaloneWorlds: true))
            {
                var db = host.Database;
                foreach (var crew in db.Crews.Values)
                    foreach (var mission in crew.SavedMissions.Where(m => m.PostalKind == 0 && m.ModFlags == 0))
                    {
                        var crate = MissionCargo.MissionCrates(db, crew, mission).FirstOrDefault();
                        if (crate == null) continue;
                        crate.Placement = ItemPlacementKind.Tombstone;
                        crate.TombstoneReason = "Lost";
                        crate.HolderPlayerId = Guid.Empty;
                        crate.ItemRevision++;
                        crate.LifecycleRevision++;
                        host.ExecuteAdminCommand("save");
                        Console.WriteLine("Lost crate " + crate.ItemId + " of mission " + crew.CrewId.ToString("N") + ":" + mission.MissionIndex + " (" + crew.Name + ")");
                        return 0;
                    }
            }
        }
        Console.Error.WriteLine("No mission of the game with a crate.");
        return 1;
    }
}
