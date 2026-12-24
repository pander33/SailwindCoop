using System;
using System.IO;
using System.Linq;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static ServerCliOptions RawImportOptions(string dir, string save) => new ServerCliOptions
    {
        BaseDir = dir, WorldArg = dir, ImportSaveArg = save, BindOverride = "127.0.0.1", SmokeBoot = true, NoPause = true,
    };

    private static void TestRawSaveImportCli(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "raw-save-import");
        Directory.CreateDirectory(root);
        string save = Path.Combine(root, "slot1.save");
        byte[] source = BuildSyntheticNrbfSave(day: 7, timeOfDay: 14.5f, boatSceneIndex: 40);
        File.WriteAllBytes(save, source);

        string world = Path.Combine(root, "world");
        Assert(DedicatedServerApp.Run(RawImportOptions(world, save), "0.20.0") == 0, "--import-save creates a new world");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var db, out _, out var manifest),
            "the imported world has a verified checkpoint");
        DedicatedWorldProfile.RequirePlayableCheckpoint(db, manifest);
        var vessel = db.Vessels.Values.Single();
        var escrow = db.Crews.Values.Single();
        Assert(db.GameDay == 7 && !db.IsNewWorld && vessel.PrefabIndex == 40 && vessel.PrivateControls &&
            vessel.OwnerCrewId == escrow.CrewId && vessel.OriginalOwnerPlayerId == escrow.CrewId &&
            escrow.OwnedVesselIds.Single() == vessel.VesselId && escrow.MemberPlayerIds.Count == 0 && !escrow.IsGlobalSingleCrew,
            "calendar and ship are carried over, the ship waits for its owner in a closed crew");
        Assert(db.ImportedCurrencyClaimed && db.ImportedPlayerCurrency.All(c => c == 0) &&
            VanillaOwnerImport.HasPending(db) && db.Items.ContainsKey(1002) && db.Items[1001].HolderPlayerId == Guid.Empty,
            "personal state is private until claimed and world items are present");
        Assert(File.ReadAllBytes(save).SequenceEqual(source), "the source save is never changed");
        string text = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(world, "template.save")));
        Assert(text.StartsWith("SW_NEUTRAL_TEMPLATE", StringComparison.Ordinal), "guests never receive the raw save as a template");

        Assert(DedicatedServerApp.Run(RawImportOptions(world, null), "0.20.0") == 0, "the imported world starts normally afterwards");
        byte[] current = File.ReadAllBytes(Path.Combine(world, "current.manifest"));
        Assert(DedicatedServerApp.Run(RawImportOptions(world, save), "0.20.0") != 0 &&
            File.ReadAllBytes(Path.Combine(world, "current.manifest")).SequenceEqual(current),
            "an import never replaces an existing world");

        string broken = Path.Combine(root, "broken.save");
        var bad = source.Take(200).ToArray();
        File.WriteAllBytes(broken, bad);
        string empty = Path.Combine(root, "never-created");
        Assert(DedicatedServerApp.Run(RawImportOptions(empty, broken), "0.20.0") != 0 && !Directory.Exists(empty),
            "a damaged save fails before anything is written");
        Assert(DedicatedServerApp.Run(RawImportOptions(empty, Path.Combine(root, "missing.save")), "0.20.0") != 0 &&
            !Directory.Exists(empty), "a missing save fails before anything is written");
    }

    private static void TestRawSaveImportClaim(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "raw-save-claim");
        Directory.CreateDirectory(root);
        string save = Path.Combine(root, "slot1.save");
        File.WriteAllBytes(save, BuildSyntheticNrbfSave(day: 7, timeOfDay: 14.5f, boatSceneIndex: 40));
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();

        void Join(WorldServerHost host, Guid id)
        {
            host.Database.GetOrCreatePlayerWithOptions(id, "Skipper", "", false, true);
            Assert(host.Economy.CompleteInitialPlayerSpawn(id, 0, 0, Guid.Empty, 10, out _, out _,
                preserveExistingWorldSpawn: true, claimPrivateImport: host.MayClaimPrivateImport(id, "")), "first spawn");
        }

        WorldServerHost Open(string name, string import, Action<ServerConfig> edit = null)
        {
            string dir = Path.Combine(root, name);
            var startup = PlayableWorldStartup.PrepareDedicated(Path.Combine(dir, "server.config.json"), dir, dir, true, import);
            edit?.Invoke(startup.Config);
            return startup.Open(new NullTransport());
        }

        using (var host = Open("no-operators", save))
        {
            Assert(host.MayClaimPrivateImport(first, "") && !host.MayClaimPrivateImport(Guid.Empty, ""),
                "without operators the first player is the owner");
            Join(host, first);
            var ship = host.Database.Vessels.Values.Single(v => v.PrefabIndex == 40);
            Assert(ship.OwnerCrewId == host.Database.Players[first].CrewId && !ship.PrivateControls &&
                host.Database.Players[first].BeltItemIds[0] == 1001 && !host.MayClaimPrivateImport(second, ""),
                "the first player receives ship and belt, nobody can claim them again");
            Join(host, second);
            Assert(ship.OwnerCrewId == host.Database.Players[first].CrewId, "a later player gets nothing from the import");
        }
        using (var host = Open("no-operators", null))
            Assert(host.Database.Vessels.Values.Single(v => v.PrefabIndex == 40).OwnerCrewId == host.Database.Players[first].CrewId &&
                !VanillaOwnerImport.HasPending(host.Database), "the claim survives a restart");

        using (var host = Open("operator", save, c => c.AdminIds.Add(second.ToString("N"))))
        {
            Assert(!host.MayClaimPrivateImport(first, "") && host.MayClaimPrivateImport(second, ""),
                "with operators only an operator receives the import");
            Join(host, first);
            Assert(host.Database.Vessels.Values.Single(v => v.PrefabIndex == 40).PrivateControls, "a guest does not take the ship");
            Join(host, second);
            Assert(host.Database.Vessels.Values.Single(v => v.PrefabIndex == 40).OwnerCrewId ==
                host.Database.Players[second].CrewId, "the operator receives the ship after a guest joined");
        }

        using (var host = Open("explicit", save, c => { c.ImportOwnerPlayerId = first; c.AdminIds.Add(second.ToString("N")); }))
            Assert(host.MayClaimPrivateImport(first, "") && !host.MayClaimPrivateImport(second, ""),
                "a configured owner takes precedence over the automatic rule");

        // Worlds and packs made before the automatic rule keep waiting for their configured owner.
        using (var host = Open("older-pack", null))
        {
            VanillaOwnerImport.Capture(host.Database, new PlayerRecord(), Array.Empty<SailwindCoop.Net.MissionEntry>(), privateWallet: true);
            Assert(!host.MayClaimPrivateImport(first, ""), "an older pending import is not opened by an update");
        }
    }
}
