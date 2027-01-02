using System;
using System.IO;
using System.Linq;

namespace SailwindCoop.WorldServer
{
    // Single-player slot*.save -> the genesis of a new playable world, without the game.
    // Carries the same state as the client's Export World Pack; guests still
    // receive the neutral template, never the source bytes.
    internal sealed class RawSaveWorldImport
    {
        private readonly byte[] _save;
        internal string FleetWarning { get; private set; }

        private RawSaveWorldImport(byte[] save) => _save = save;

        // Fails before any config, marker or world file exists.
        internal static RawSaveWorldImport Read(string path)
        {
            if (!File.Exists(path)) throw new InvalidDataException("Save file not found: '" + path + "'.");
            if (new FileInfo(path).Length > VanillaSaveImporter.MaxSaveBytes)
                throw new InvalidDataException("Save file exceeds maximum allowed size.");
            var import = new RawSaveWorldImport(File.ReadAllBytes(path));
            import.CreateWorld(Guid.NewGuid().ToString("N"));
            return import;
        }

        internal WorldDatabase CreateWorld(string worldId)
        {
            if (!VanillaSaveImporter.TryImportToDatabase(_save, worldId, out var db, out var parsed, out string error))
                throw new InvalidDataException("The save cannot be imported: " + error);
            if (!parsed.HasReadableForageBaseline)
                throw new InvalidDataException("The source save contains an unreadable forage baseline. No world was imported.");
            ShipyardRigGeneration.RequireRawRepresentable(db, parsed);
            FleetWarning = parsed.FleetWarning;
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            db.WorldEpoch = 1UL;
            VittlesNativeSave.Seed(db,parsed.ModData,VittlesNativeSave.Index(parsed.Prefabs.Where(p=>p!=null).Select(p=>new System.Collections.Generic.KeyValuePair<int,int>(p.InstanceId,p.PrefabIndex))));
            // Newcomers start at the regional dock, not where the source player stood.
            var starter = WorldDatabase.CreateStarterWorld(worldId, db.StartRegion);
            db.DefaultSpawnPos = starter.DefaultSpawnPos;
            db.DefaultSpawnRot = starter.DefaultSpawnRot;
            Array.Clear(db.ImportedPlayerCurrency, 0, db.ImportedPlayerCurrency.Length);
            db.ImportedCurrencyClaimed = true;

            var escrow = new CrewRecord
            {
                CrewId = Guid.NewGuid(), Name = "Pending import", JoinPolicy = CrewJoinPolicy.InviteOnly, IsExplicitTeam = true,
            };
            db.Crews.Clear(); // Only the importer's placeholder house crew can exist here.
            db.Crews.Add(escrow.CrewId, escrow);
            foreach (var vessel in db.Vessels.Values)
            {
                vessel.OwnerCrewId = escrow.CrewId;
                vessel.OriginalOwnerPlayerId = escrow.CrewId;
                vessel.PrivateControls = true;
                escrow.OwnedVesselIds.Add(vessel.VesselId);
            }
            foreach (ushort house in new System.Collections.Generic.List<ushort>(db.OwnedHouses.Keys))
                db.OwnedHouses[house] = escrow.CrewId;
            VanillaOwnerImport.OpenToFirstOwner(db, escrow.CrewId);
            ServerModCompatCoordinator.SeedVanillaMarket(db, parsed.NativeSupply);
            WorldServerHost.SeedForageIntoEphemeralSidecar(db, parsed.ItemSpawnerCooldowns);
            db.PersistSpawnSidecar();
            db.PersistHousesSidecar();
            return db;
        }
    }
}
