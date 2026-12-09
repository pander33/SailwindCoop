using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static (int ExitCode, string StdOut, string StdErr) RunServerCliProcess(string arguments)
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "SailwindCoop.Server.dll");
        Assert(File.Exists(serverDll), "Expected SailwindCoop.Server.dll next to test assembly: " + serverDll);

        var psi = new ProcessStartInfo("dotnet", "\"" + serverDll + "\" " + arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using (var proc = Process.Start(psi))
        {
            Assert(proc != null, "Failed to start SailwindCoop.Server subprocess.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(15000), "SailwindCoop.Server CLI timed out: " + arguments);
            return (proc.ExitCode, stdout, stderr);
        }
    }

    private static void TestPanelV2OfflineResetAndWorldInspect(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "panel-v2-wave1-cli");
        string worldDir = Path.Combine(root, "world");
        string cfgPath = Path.Combine(root, "server.config.json");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "panel-v2-offline-world",
            WorldName = "Panel V2 Offline Harbor",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        cfg.Save(cfgPath);

        string aliceIdHex;
        string alicePubHex;
        string bobIdHex;
        long initialGeneration;

        using (var t = new LiteNetLibWorldTransport(8, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "wave1 smoke bind failed");
            int port = t.BoundPort;

            using (var host = new WorldServerHost(worldDir, t, cfg))
            using (var cAlice = new TestUdpClient())
            using (var cBob = new TestUdpClient())
            {
                JoinInteractiveClient(host, port, cfg, cAlice, "Alice",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                JoinInteractiveClient(host, port, cfg, cBob, "Bob",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cAlice);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cAlice, cBob);

                aliceIdHex = cAlice.Identity.PlayerId.ToString("N");
                alicePubHex = IdentityCrypto.ToHex(cAlice.Identity.PublicKey);
                bobIdHex = cBob.Identity.PlayerId.ToString("N");

                host.DrainAndSave();
                initialGeneration = host.Checkpoints.CurrentGeneration;
            }
        }

        // 1. Read-only --inspect-world-json must not mutate any files or create logs/lock
        string[] filesBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        var mtimesBefore = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        for (int i = 0; i < filesBefore.Length; i++)
            mtimesBefore[filesBefore[i]] = File.GetLastWriteTimeUtc(filesBefore[i]);

        var inspectRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
        Assert(inspectRes.ExitCode == 0,
            "--inspect-world-json failed exit=" + inspectRes.ExitCode + " stderr=" + inspectRes.StdErr);
        using (JsonDocument doc = JsonDocument.Parse(inspectRes.StdOut))
        {
            JsonElement inspectRoot = doc.RootElement;
            Assert(inspectRoot.TryGetProperty("valid", out JsonElement vProp) && vProp.GetBoolean(),
                "Expected valid=true from --inspect-world-json");
            Assert(inspectRoot.TryGetProperty("state", out JsonElement sProp) &&
                   string.Equals(sProp.GetString(), "stopped", StringComparison.Ordinal),
                "Expected state=stopped");
            Assert(inspectRoot.TryGetProperty("onlineCount", out JsonElement oProp) && oProp.GetInt32() == 0,
                "Expected onlineCount=0 in offline inspect");
        }
        Assert(inspectRes.StdOut.IndexOf(aliceIdHex, StringComparison.OrdinalIgnoreCase) >= 0, "Missing Alice in offline inspect");
        Assert(inspectRes.StdOut.IndexOf(bobIdHex, StringComparison.OrdinalIgnoreCase) >= 0, "Missing Bob in offline inspect");

        string[] filesAfter = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert(filesAfter.Length == filesBefore.Length,
            "--inspect-world-json created/removed files: before=" + filesBefore.Length + " after=" + filesAfter.Length);
        for (int i = 0; i < filesAfter.Length; i++)
            Assert(mtimesBefore.TryGetValue(filesAfter[i], out DateTime prevUtc) &&
                   File.GetLastWriteTimeUtc(filesAfter[i]) == prevUtc,
                "--inspect-world-json modified file timestamp: " + filesAfter[i]);

        // 2. Empty folder must return non-zero (2) and leave no files behind
        string emptyDir = Path.Combine(tempRoot, "panel-v2-empty-inspect");
        Directory.CreateDirectory(emptyDir);
        var emptyRes = RunServerCliProcess("--inspect-world-json \"" + emptyDir + "\" --no-pause");
        Assert(emptyRes.ExitCode == 2, "Expected exit code 2 for empty inspect dir, got " + emptyRes.ExitCode);
        Assert(Directory.GetFileSystemEntries(emptyDir).Length == 0, "Empty inspect dir must remain empty");

        // 3. Offline --reset-player via PubKeyHex succeeds and writes a new checkpoint generation
        var resetRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --reset-player \"" + alicePubHex + "\" --no-pause");
        Assert(resetRes.ExitCode == 0,
            "Offline --reset-player failed exit=" + resetRes.ExitCode + " stderr=" + resetRes.StdErr + " stdout=" + resetRes.StdOut);
        using (JsonDocument rDoc = JsonDocument.Parse(resetRes.StdOut))
        {
            JsonElement rRoot = rDoc.RootElement;
            Assert(rRoot.TryGetProperty("ok", out JsonElement okProp) && okProp.GetBoolean(),
                "Expected ok=true from --reset-player");
            Assert(rRoot.TryGetProperty("generation", out JsonElement gProp) && gProp.GetInt64() > initialGeneration,
                "Expected generation increment after offline reset-player");
        }

        var inspectAfterReset = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
        Assert(inspectAfterReset.ExitCode == 0, "Post-reset inspect failed");
        Assert(inspectAfterReset.StdOut.IndexOf(aliceIdHex, StringComparison.OrdinalIgnoreCase) < 0,
            "Alice must be removed after offline --reset-player");
        Assert(inspectAfterReset.StdOut.IndexOf(bobIdHex, StringComparison.OrdinalIgnoreCase) >= 0,
            "Bob must remain intact after Alice offline --reset-player");

        // 4. Unknown PlayerId returns exit 2
        var missingRes = RunServerCliProcess(
            "--config \"" + cfgPath + "\" --reset-player \"" + Guid.NewGuid().ToString("N") + "\" --no-pause");
        Assert(missingRes.ExitCode == 2, "Expected exit code 2 for missing player reset, got " + missingRes.ExitCode);

        // 5. While world.lock is held, --reset-player must return exit 3, while --inspect-world-json still succeeds (exit 0)
        using (var lockHolder = new CheckpointWriter(worldDir))
        {
            lockHolder.AcquireWorldLock();
            var lockedReset = RunServerCliProcess(
                "--config \"" + cfgPath + "\" --reset-player \"" + bobIdHex + "\" --no-pause");
            Assert(lockedReset.ExitCode == 3, "Expected exit code 3 while world.lock held, got " + lockedReset.ExitCode);

            var concurrentInspect = RunServerCliProcess(
                "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
            Assert(concurrentInspect.ExitCode == 0,
                "Expected read-only --inspect-world-json to succeed while world.lock is held, got exit " + concurrentInspect.ExitCode);
        }

        // 6. Corrupt --config JSON must return exit 2 instead of falling back to .bak or solo_teams
        string badCfgPath = Path.Combine(tempRoot, "corrupt.config.json");
        File.WriteAllText(badCfgPath, "{ invalid json");
        File.Copy(cfgPath, badCfgPath + ".bak", overwrite: true);
        var badInspect = RunServerCliProcess("--config \"" + badCfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
        Assert(badInspect.ExitCode == 2, "Expected exit 2 for corrupt inspect config even with .bak, got " + badInspect.ExitCode);
        var badReset = RunServerCliProcess("--config \"" + badCfgPath + "\" --reset-player \"" + bobIdHex + "\" --no-pause");
        Assert(badReset.ExitCode == 2, "Expected exit 2 for corrupt reset config even with .bak, got " + badReset.ExitCode);
    }

    private sealed class Wave2PluginAlc : AssemblyLoadContext
    {
        public Wave2PluginAlc() : base(isCollectible: true) { }
        protected override Assembly Load(AssemblyName assemblyName) => null;
    }

    private sealed class Wave2MockWorld : ISailwindServerContext, ISailwindServerCrewRegistrar, ISailwindServerWorldView, IServerModStateAccessor
    {
        private readonly string _dataDir;
        public ISailwindServerCrewObserver RegisteredCrewObserver { get; private set; }
        public long CurrentServerTick { get; set; } = 100;
        public int GameDay { get; set; } = 5;
        public float TimeOfDay { get; set; } = 12.0f;
        public string WorldId { get; set; } = "wave2-test-world";
        public IServerModStateAccessor State => this;
        public ISailwindServerWorldView World => this;

        public bool ThrowMissingMethodOnGetItems { get; set; }
        public ulong EconomyRevision { get; set; } = 1;
        public bool IsPaused { get; set; }
        public int StartRegion { get; set; }
        public bool IsSingleCrewMode { get; set; }
        public List<VesselWorldSnapshot> Vessels { get; } = new List<VesselWorldSnapshot>();
        public List<PlayerWorldSnapshot> Players { get; } = new List<PlayerWorldSnapshot>();
        public List<BubbleWorldSnapshot> Bubbles { get; } = new List<BubbleWorldSnapshot>();
        public List<ItemWorldSnapshot> Items { get; } = new List<ItemWorldSnapshot>();
        public Dictionary<Guid, Guid> VesselOwners { get; } = new Dictionary<Guid, Guid>();
        public EconomyWorldSnapshot Economy { get; set; } = new EconomyWorldSnapshot { EconomyRevision = 1 };
        public List<string> Warnings { get; } = new List<string>();

        public Wave2MockWorld(string dataDir)
        {
            _dataDir = dataDir;
            Directory.CreateDirectory(dataDir);
        }

        public string GetPluginDataDirectory() => _dataDir;
        public IReadOnlyList<VesselWorldSnapshot> GetVessels() => Vessels;
        public IReadOnlyList<PlayerWorldSnapshot> GetPlayers(bool includeOffline = true) => Players;
        public IReadOnlyList<BubbleWorldSnapshot> GetActiveBubbles() => Bubbles;
        public EconomyWorldSnapshot GetEconomySnapshot() => Economy;
        public IReadOnlyList<ItemWorldSnapshot> GetItems(bool includeTombstones = false)
        {
            if (ThrowMissingMethodOnGetItems)
                throw new MissingMethodException("Method not found: ISailwindServerWorldView.GetItems");
            return Items;
        }
        public bool TryGetItem(uint itemId, out ItemWorldSnapshot item) { item = null; return false; }
        public IReadOnlyList<ItemWorldSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f) => Array.Empty<ItemWorldSnapshot>();
        public void RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler) { }
        public void RegisterCrewObserver(ISailwindServerCrewObserver observer) => RegisteredCrewObserver = observer;
        public void SendModPacketToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true) { }
        public void BroadcastModPacket(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u) { }
        public IReadOnlyList<PeerSessionSnapshot> GetOnlinePeers() => Array.Empty<PeerSessionSnapshot>();
        public bool TryGetPeerByNetId(uint netId, out PeerSessionSnapshot peer) { peer = null; return false; }
        public bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId) => VesselOwners.TryGetValue(vesselId, out crewId);
        public bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId) => false;
        public void KickPeer(uint netId, string reason) { }
        public void BanPlayer(Guid playerId, string reason) { }
        public void LogInfo(string message) { }
        public void LogWarning(string message) => Warnings.Add(message ?? "");
        public bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryWriteState(uint modId, ModStateScope scope, ushort keyId, Guid entityGuid, uint entityUInt, string sceneKey, byte[] value, ModVisibility visibility, ModWritePolicy writePolicy, bool persistent, bool delete, out uint newRevision) { newRevision = 0; return false; }
    }

    private static string BuildWorldMapPluginForWave2Smoke(string tempRoot)
    {
        string repoRoot = null;
        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        while (probe != null)
        {
            if (File.Exists(Path.Combine(probe.FullName, "ServerPlugins", "WorldMap", "SailwindWorldMap.ServerPlugin.csproj")))
            {
                repoRoot = probe.FullName;
                break;
            }
            probe = probe.Parent;
        }
        Assert(!string.IsNullOrEmpty(repoRoot), "Could not locate SailwindWorldMap.ServerPlugin.csproj");

        string outDir = Path.Combine(tempRoot, "wave2-plugin-out");
        Directory.CreateDirectory(outDir);
        string dllPath = Path.Combine(outDir, "SailwindWorldMap.ServerPlugin.dll");
        string csproj = Path.Combine(repoRoot, "ServerPlugins", "WorldMap", "SailwindWorldMap.ServerPlugin.csproj");

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add(csproj);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-p:SailwindServerDllPath=" + typeof(WorldServerHost).Assembly.Location);
        psi.ArgumentList.Add("-p:OutDir=" + outDir.Replace('\\', '/') + "/");
        psi.ArgumentList.Add("-p:SkipServerBinCopy=true");
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("q");

        using (var proc = Process.Start(psi))
        {
            string so = proc.StandardOutput.ReadToEnd();
            string se = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(60000) && proc.ExitCode == 0, "Failed building WorldMapPlugin: " + so + "\n" + se);
        }
        Assert(File.Exists(dllPath), "Missing built WorldMapPlugin dll at " + dllPath);
        return dllPath;
    }

    private static void TestPanelV2WorldMapV3CargoTracksAndAbiFallback(string tempRoot)
    {
        string pluginDll = BuildWorldMapPluginForWave2Smoke(tempRoot);
        var alc = new Wave2PluginAlc();
        try
        {
            Assembly pluginAsm = alc.LoadFromAssemblyPath(pluginDll);
            Type pluginType = pluginAsm.GetType("SailwindWorldMap.ServerPlugin.WorldMapServerPlugin");
            Assert(pluginType != null, "WorldMapServerPlugin type not found");

            // 1. Verify API v3 cargo aggregation (8-hop crate walk, cycle protection, belt/hand exclusion, contract tags) + tracks + crew events
            string dataDir = Path.Combine(tempRoot, "wave2-map-data");
            var world = new Wave2MockWorld(dataDir);
            Guid vessel1 = Guid.NewGuid();
            Guid vessel2 = Guid.NewGuid();
            Guid crew1 = Guid.NewGuid();
            Guid player1 = Guid.NewGuid();

            world.VesselOwners[vessel1] = crew1;
            world.Vessels.Add(new VesselWorldSnapshot { VesselId = vessel1, BoatIndex = 1, HullName = "Dhow", X = 0f, Z = 0f });
            world.Vessels.Add(new VesselWorldSnapshot { VesselId = vessel2, BoatIndex = 2, HullName = "Cog", X = 500f, Z = 500f });
            world.Players.Add(new PlayerWorldSnapshot { PlayerId = player1, Name = "Sinbad" });
            world.Economy = new EconomyWorldSnapshot
            {
                EconomyRevision = 10,
                Crews = new[] { new CrewWorldSnapshot { CrewId = crew1, Name = "Red Sails", MemberCount = 1, OwnedVesselIds = new[] { vessel1 } } },
                ActiveContracts = new[]
                {
                    new ContractWorldSnapshot
                    {
                        ContractId = Guid.NewGuid(),
                        OriginPortId = 0,
                        DestinationPortId = 1,
                        GoodPrefabIndex = 20,
                        GoodCount = 1,
                        CrewId = crew1,
                        CargoItemIds = new uint[] { 11u },
                    }
                },
            };

            // Deck crate + contract gem item inside
            world.Items.Add(new ItemWorldSnapshot { ItemId = 10, PrefabIndex = 500, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel1, BoatIndex = 1 });
            world.Items.Add(new ItemWorldSnapshot { ItemId = 11, PrefabIndex = 20, Placement = ItemPlacementKind.Container, ParentItemId = 10 });
            // Chain depth exactly 8 -> included; chain depth 9 -> excluded
            world.Items.Add(new ItemWorldSnapshot { ItemId = 100, PrefabIndex = 500, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel1, BoatIndex = 1 });
            for (uint d = 1; d <= 8; d++)
            {
                world.Items.Add(new ItemWorldSnapshot { ItemId = 100u + d, PrefabIndex = 28, Placement = ItemPlacementKind.Container, ParentItemId = 100u + d - 1u });
            }
            world.Items.Add(new ItemWorldSnapshot { ItemId = 109, PrefabIndex = 29, Placement = ItemPlacementKind.Container, ParentItemId = 108 }); // depth 9 -> ignored
            // Cycle items -> must safely terminate without throwing/looping
            world.Items.Add(new ItemWorldSnapshot { ItemId = 200, PrefabIndex = 21, Placement = ItemPlacementKind.Container, ParentItemId = 201 });
            world.Items.Add(new ItemWorldSnapshot { ItemId = 201, PrefabIndex = 21, Placement = ItemPlacementKind.Container, ParentItemId = 200 });
            // Personal inventory items -> must never be exported
            world.Items.Add(new ItemWorldSnapshot { ItemId = 300, PrefabIndex = 22, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = player1 });
            world.Items.Add(new ItemWorldSnapshot { ItemId = 301, PrefabIndex = 23, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = player1 });
            world.Items.Add(new ItemWorldSnapshot { ItemId = 302, PrefabIndex = 10, Placement = ItemPlacementKind.Container, ParentItemId = 301 });
            // Simulate live WorldServerHost.BuildItemSnapshot: container in player's hand standing on vessel1 carries HolderPlayerId=player1 and VesselId=vessel1
            world.Items.Add(new ItemWorldSnapshot { ItemId = 303, PrefabIndex = 12, Placement = ItemPlacementKind.Container, ParentItemId = 301, VesselId = vessel1, BoatIndex = 1, HolderPlayerId = player1 });

            // Verify exported API metadata contains zero API v3 types on public types/interfaces
            foreach (Type exportedType in pluginType.Assembly.GetExportedTypes())
            {
                foreach (Type iface in exportedType.GetInterfaces())
                {
                    Assert(iface != typeof(ISailwindServerCrewObserver) && iface != typeof(ISailwindServerCrewRegistrar),
                        "Exported plugin type must not directly implement API v3 interface: " + iface.Name);
                }
            }

            var plugin = (ISailwindServerPlugin)Activator.CreateInstance(pluginType);
            Assert(plugin.TargetServerPluginApiVersion == 2, "Must stay on TargetServerPluginApiVersion=2 for backwards compat");
            plugin.Initialize(world);

            Assert(world.RegisteredCrewObserver != null, "Plugin must register crew observer via ISailwindServerCrewRegistrar");
            world.RegisteredCrewObserver.OnPlayerCrewChanged(new PlayerCrewChangedContext
            {
                PlayerId = player1,
                PreviousCrewId = Guid.Empty,
                NewCrewId = crew1,
                Reason = "join",
            });
            // Verify pre-captured names survive reset_player even when live lookup is gone
            world.RegisteredCrewObserver.OnPlayerCrewChanged(new PlayerCrewChangedContext
            {
                PlayerId = Guid.NewGuid(),
                PlayerName = "DepartedSailor",
                PreviousCrewId = crew1,
                PreviousCrewName = "Red Sails",
                NewCrewId = Guid.Empty,
                NewCrewName = "",
                Reason = "reset_player",
            });

            // Trigger adaptive tracking via active viewer lease
            File.WriteAllText(Path.Combine(dataDir, "viewer.lease"), "active");

            // Jitter < 120m must NOT record a second point
            world.Vessels[0].X = 60f;
            plugin.OnServerTick(101, 2.5);

            // Real movement >= 120m records point 2 (seg = 0)
            world.Vessels[0].X = 280f;
            plugin.OnServerTick(102, 2.5);

            // Teleport > 8000m records point 3 with segBreak = 1, and vessel2 removed -> pruned from tracks.json
            world.Vessels[0].X = 12500f;
            world.Vessels.RemoveAt(1);
            plugin.OnServerTick(103, 5.5);

            // Flush via console & shutdown
            var flushCmd = new AdminCommandContext { Command = "worldmap", Arguments = "flush" };
            Assert(plugin.OnConsoleOrAdminCommand(flushCmd), "Expected worldmap flush command to succeed");
            plugin.Shutdown();

            string ecoJson = File.ReadAllText(Path.Combine(dataDir, "economy.json"));
            using (JsonDocument ecoDoc = JsonDocument.Parse(ecoJson))
            {
                JsonElement root = ecoDoc.RootElement;
                Assert(root.GetProperty("schemaVersion").GetInt32() == 2, "Expected economy schemaVersion 2");
                JsonElement cargoMap = root.GetProperty("vesselCargo");
                JsonElement v1Cargo = cargoMap.GetProperty(vessel1.ToString("N"));
                Assert(v1Cargo.GetProperty("contractCount").GetInt32() == 1, "Expected 1 contract item (Gems)");
                // Items inside v1: #10 (500), #11 (20), #100 (500), #101..#108 (28 x8) = 11 items total (#109 depth 9 & belt/hand/cycle excluded)
                Assert(v1Cargo.GetProperty("totalItems").GetInt32() == 11,
                    "Expected 11 valid vessel cargo items, got " + v1Cargo.GetProperty("totalItems").GetInt32());

                string groupsRaw = v1Cargo.GetProperty("groups").GetRawText();
                Assert(groupsRaw.IndexOf("Gems", StringComparison.Ordinal) >= 0, "Expected contract Gems in groups");
                Assert(groupsRaw.IndexOf("Gold", StringComparison.Ordinal) < 0, "PlayerBelt Gold leaked into vesselCargo");
                Assert(groupsRaw.IndexOf("Copper", StringComparison.Ordinal) < 0, "PlayerHand Copper leaked into vesselCargo");
                Assert(groupsRaw.IndexOf("Generic Goods", StringComparison.Ordinal) < 0, "Depth-9 item should stop at max depth 8");
                Assert(groupsRaw.IndexOf("\"prefabIndex\":21", StringComparison.Ordinal) < 0, "Cyclic parent chain leaked");

                JsonElement crewEvents = root.GetProperty("recentCrewEvents");
                Assert(crewEvents.GetArrayLength() == 2, "Expected 2 crew events, got " + crewEvents.GetArrayLength());
                Assert(crewEvents[0].GetProperty("playerName").GetString() == "Sinbad", "Expected playerName Sinbad");
                Assert(crewEvents[0].GetProperty("newCrewName").GetString() == "Red Sails", "Expected newCrewName Red Sails");
                Assert(crewEvents[1].GetProperty("playerName").GetString() == "DepartedSailor", "Expected pre-captured reset playerName");
                Assert(crewEvents[1].GetProperty("oldCrewName").GetString() == "Red Sails", "Expected pre-captured reset oldCrewName");
                Assert(groupsRaw.IndexOf("\"prefabIndex\":12", StringComparison.Ordinal) < 0, "Belt/hand container item with VesselId leaked into vesselCargo");
            }

            string tracksJson = File.ReadAllText(Path.Combine(dataDir, "tracks.json"));
            using (JsonDocument trkDoc = JsonDocument.Parse(tracksJson))
            {
                JsonElement tRoot = trkDoc.RootElement;
                Assert(tRoot.GetProperty("worldId").GetString() == "wave2-test-world", "Expected matching worldId in tracks.json");
                JsonElement vTracks = tRoot.GetProperty("vessels");
                Assert(vTracks.TryGetProperty(vessel1.ToString("N"), out JsonElement v1Track), "Expected vessel1 track");
                Assert(!vTracks.TryGetProperty(vessel2.ToString("N"), out _), "Expected deleted vessel2 pruned from tracks");
                JsonElement pts = v1Track.GetProperty("points");
                Assert(pts.GetArrayLength() == 3, "Expected 3 track points (initial + 280m + teleport), got " + pts.GetArrayLength());
                Assert(pts[1][4].GetInt32() == 0, "Expected normal segment seg=0");
                Assert(pts[2][4].GetInt32() == 1, "Expected teleport >8000m segmentBreak seg=1");
            }

            // Test MaxTrackedVessels slot recycling and non-finite TimeOfDay resilience
            string pruneDataDir = Path.Combine(tempRoot, "wave2-tracks-prune");
            var pruneWorld = new Wave2MockWorld(pruneDataDir);
            for (int k = 1; k <= 64; k++)
            {
                pruneWorld.Vessels.Add(new VesselWorldSnapshot { VesselId = Guid.NewGuid(), BoatIndex = (ushort)k, HullName = "Boat" + k, X = k * 1000f, Z = 0f });
            }
            var prunePlugin = (ISailwindServerPlugin)Activator.CreateInstance(pluginType);
            prunePlugin.Initialize(pruneWorld);
            pruneWorld.Vessels.RemoveAt(0);
            Guid boat65 = Guid.NewGuid();
            pruneWorld.Vessels.Add(new VesselWorldSnapshot { VesselId = boat65, BoatIndex = 65, HullName = "Boat65", X = 99999f, Z = 0f });
            pruneWorld.TimeOfDay = float.NaN;
            File.WriteAllText(Path.Combine(pruneDataDir, "viewer.lease"), "active");
            prunePlugin.OnServerTick(10, 35.0);
            prunePlugin.Shutdown();
            string pruneTracks = File.ReadAllText(Path.Combine(pruneDataDir, "tracks.json"));
            Assert(pruneTracks.IndexOf(boat65.ToString("N"), StringComparison.OrdinalIgnoreCase) >= 0,
                "Expected newly spawned vessel #65 to recycle freed track slot when old vessel removed");

            // 2. Verify API v2 ABI compatibility fallback when GetItems throws MissingMethodException
            string v2DataDir = Path.Combine(tempRoot, "wave2-v2compat-data");
            var v2World = new Wave2MockWorld(v2DataDir) { ThrowMissingMethodOnGetItems = true };
            v2World.Vessels.Add(new VesselWorldSnapshot { VesselId = Guid.NewGuid(), BoatIndex = 1, HullName = "Dhow" });
            var v2Plugin = (ISailwindServerPlugin)Activator.CreateInstance(pluginType);
            v2Plugin.Initialize(v2World);
            v2World.EconomyRevision = 2;
            File.WriteAllText(Path.Combine(v2DataDir, "viewer.lease"), "active");
            v2Plugin.OnServerTick(1, 6.0);
            v2Plugin.Shutdown();

            Assert(v2World.Warnings.Count >= 1, "Expected one-time API v2 GetItems fallback warning");
            Assert(File.Exists(Path.Combine(v2DataDir, "positions.json")), "positions.json should still emit cleanly on API v2");
            Assert(File.Exists(Path.Combine(v2DataDir, "economy.json")), "economy.json should still emit cleanly on API v2");
        }
        finally
        {
            alc.Unload();
        }
    }
}
