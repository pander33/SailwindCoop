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

    private static void TestDedicatedOfflineResetConfig(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "dedicated-offline-reset-cli");
        string world = Path.Combine(root, "current");
        string cfgPath = Path.Combine(root, "server.config.json");
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), WorldDirectory = "current" };
        Guid selected = Guid.NewGuid(), preserved = Guid.NewGuid();
        using (var udp = new LiteNetLibWorldTransport(10, 10000))
        using (var host = new WorldServerHost(world, udp, cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true))
        {
            host.Database.GetOrCreatePlayer(selected, "Reset me", "npc:auto");
            host.Database.GetOrCreatePlayer(preserved, "Keep me", "npc:auto");
            host.DrainAndSave();
        }

        string ConfigFor(string route) => "{\"WorldId\":\"" + cfg.WorldId + "\",\"WorldDirectory\":\"" + route +
            "\",\"MissionTimerMode\":\"retired\"}";
        File.WriteAllText(cfgPath, ConfigFor("missing"));
        // Marker selection must use the explicit world, not the config's stale route.
        var reset = RunServerCliProcess("--config \"" + cfgPath + "\" --world \"" + world +
            "\" --reset-player " + selected.ToString("N") + " --no-pause");
        Assert(reset.ExitCode == 0, "Dedicated reset failed: " + reset.StdErr);

        var inspect = RunServerCliProcess("--config \"" + cfgPath + "\" --inspect-world-json \"" + world + "\" --no-pause");
        Assert(inspect.ExitCode == 0 && !inspect.StdOut.Contains(selected.ToString("N")) &&
            inspect.StdOut.Contains(preserved.ToString("N")),
            "the explicitly selected Dedicated world must remove only the requested player");
        Assert(File.ReadAllText(cfgPath) == ConfigFor("missing") && !Directory.Exists(Path.Combine(root, "missing")),
            "offline reset must not rewrite the operator route or initialize another world");

        // Test the same condition with config-relative implicit routing.
        File.WriteAllText(cfgPath, ConfigFor("current"));
        reset = RunServerCliProcess("--config \"" + cfgPath + "\" --reset-player " + preserved.ToString("N") + " --no-pause");
        Assert(reset.ExitCode == 0 && File.ReadAllText(cfgPath) == ConfigFor("current"),
            "implicit Dedicated route must ignore removed timer values without rewriting the config: " + reset.StdErr);
    }

    private sealed class Wave2PluginAlc : AssemblyLoadContext
    {
        public Wave2PluginAlc() : base(isCollectible: true) { }
        protected override Assembly Load(AssemblyName assemblyName) => null;
    }

    private sealed class Wave2MockWorld :
        SailwindCoop.Server.Contracts.IPluginContext,
        SailwindCoop.Server.Contracts.IWorldQueryService,
        SailwindCoop.Server.Contracts.IModStateService,
        SailwindCoop.Server.Contracts.IPluginStorageService,
        SailwindCoop.Server.Contracts.IModNetworkService,
        SailwindCoop.Server.Contracts.ICommandRegistry,
        SailwindCoop.Server.Contracts.IPanelExtensionContract,
        SailwindCoop.Server.Contracts.ISchedulerContract,
        SailwindCoop.Server.Contracts.IServerEventBus,
        SailwindCoop.Server.Contracts.IPluginLogger
    {
        private readonly string _dataDir;
        public Action<SailwindCoop.Server.Contracts.PlayerCrewChangedEvent> CrewHandler { get; private set; }
        public Func<string, string, string> WorldMapCommand { get; private set; }
        public Action ScheduledTick { get; private set; }

        public SailwindCoop.Server.Contracts.PluginMetadata Metadata { get; } = new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.sailwind.worldmap",
            DisplayName = "WorldMap Mock",
            Version = "2.3.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.All,
        };
        public SailwindCoop.Server.Contracts.PluginPermission GrantedPermissions => SailwindCoop.Server.Contracts.PluginPermission.All;
        public bool HasPermission(SailwindCoop.Server.Contracts.PluginPermission p) => true;
        public SailwindCoop.Server.Contracts.IPluginLogger Logger => this;
        public SailwindCoop.Server.Contracts.IServerEventBus Events => this;
        public SailwindCoop.Server.Contracts.IPluginServiceRegistry Services => null;
        public SailwindCoop.Server.Contracts.IWorldQueryService World => this;
        public SailwindCoop.Server.Contracts.IPortCatalogContract Ports => null;
        public SailwindCoop.Server.Contracts.IEconomyMutationService EconomyOps => null;
        SailwindCoop.Server.Contracts.IEconomyMutationService SailwindCoop.Server.Contracts.IPluginContext.Economy => null;
        SailwindCoop.Server.Contracts.IItemMutationService SailwindCoop.Server.Contracts.IPluginContext.Items => null;
        SailwindCoop.Server.Contracts.IVesselMutationService SailwindCoop.Server.Contracts.IPluginContext.Vessels => null;
        public SailwindCoop.Server.Contracts.IWorldControlService Control => null;
        public SailwindCoop.Server.Contracts.IModerationService Moderation => null;
        public SailwindCoop.Server.Contracts.IModNetworkService ModNet => this;
        public SailwindCoop.Server.Contracts.IModStateService State => this;
        public SailwindCoop.Server.Contracts.ICommandRegistry Commands => this;
        public SailwindCoop.Server.Contracts.IPanelExtensionContract Panel => this;
        public SailwindCoop.Server.Contracts.ISchedulerContract Scheduler => this;
        public SailwindCoop.Server.Contracts.IPluginStorageService Storage => this;
        public SailwindCoop.Server.Contracts.Atomics.IAtomicCatalogRegistrarV1 AtomicCatalog => null;

        public long CurrentServerTick { get; set; } = 100;
        public int GameDay { get; set; } = 5;
        public float TimeOfDay { get; set; } = 12.0f;
        public string WorldId { get; set; } = "wave2-test-world";

        public bool ThrowMissingMethodOnGetItems { get; set; }
        public ulong EconomyRevision { get; set; } = 1;
        public bool IsPaused { get; set; }
        public int StartRegion { get; set; }
        public bool IsSingleCrewMode { get; set; }
        public List<SailwindCoop.Server.Contracts.VesselSnapshot> Vessels { get; } = new List<SailwindCoop.Server.Contracts.VesselSnapshot>();
        public List<SailwindCoop.Server.Contracts.PlayerSnapshot> Players { get; } = new List<SailwindCoop.Server.Contracts.PlayerSnapshot>();
        public List<SailwindCoop.Server.Contracts.BubbleSnapshot> Bubbles { get; } = new List<SailwindCoop.Server.Contracts.BubbleSnapshot>();
        public List<SailwindCoop.Server.Contracts.ItemSnapshot> Items { get; } = new List<SailwindCoop.Server.Contracts.ItemSnapshot>();
        public Dictionary<Guid, Guid> VesselOwners { get; } = new Dictionary<Guid, Guid>();
        public SailwindCoop.Server.Contracts.EconomySnapshot Economy { get; set; } = new SailwindCoop.Server.Contracts.EconomySnapshot { EconomyRevision = 1 };
        public List<string> Warnings { get; } = new List<string>();

        public Wave2MockWorld(string dataDir)
        {
            _dataDir = dataDir;
            Directory.CreateDirectory(dataDir);
        }

        public string GetDataDirectory() => _dataDir;
        public bool TryReadSidecar(string key, out byte[] payload) { payload = null; return false; }
        public void WriteSidecar(string key, byte[] payload) { }
        public Dictionary<string, object> LoadJsonConfig(string fileName) => new Dictionary<string, object>();
        public void SaveJsonConfig(string fileName, Dictionary<string, object> data) { }
        public void RegisterRpcHandler(string modGuid, ushort schemaVersion, ushort requestMessageId, Func<SailwindCoop.Server.Contracts.PeerSnapshot, byte[], byte[]> handler) { }
        public void SendRpcRequest(uint targetNetId, uint modId, ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs = 5000L) { }
        public bool HasCompatibleClient(uint peerNetId, uint modId, ushort minSchemaVersion = 1) => false;
        public IReadOnlyList<SailwindCoop.Server.Contracts.VesselSnapshot> GetVessels() => Vessels;
        public IReadOnlyList<SailwindCoop.Server.Contracts.PlayerSnapshot> GetPlayers(bool includeOffline = true) => Players;
        public IReadOnlyList<SailwindCoop.Server.Contracts.BubbleSnapshot> GetActiveBubbles() => Bubbles;
        public SailwindCoop.Server.Contracts.EconomySnapshot GetEconomySnapshot() => Economy;
        public IReadOnlyList<SailwindCoop.Server.Contracts.ItemSnapshot> GetItems(bool includeTombstones = false)
        {
            if (ThrowMissingMethodOnGetItems)
                throw new MissingMethodException("Method not found: IWorldQueryService.GetItems");
            return Items;
        }
        public bool TryGetItem(uint itemId, out SailwindCoop.Server.Contracts.ItemSnapshot item) { item = null; return false; }
        public IReadOnlyList<SailwindCoop.Server.Contracts.ItemSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f) => Array.Empty<SailwindCoop.Server.Contracts.ItemSnapshot>();
        public uint ComputeModId(string modGuid) => ModIdHasher.ComputeModId(modGuid);
        public void RegisterEndpoint(string modGuid, ushort schemaVersion, SailwindCoop.Server.Contracts.IServerModEndpointV4 handler) { }
        public void SendToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true) { }
        public void Broadcast(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u) { }
        public IReadOnlyList<SailwindCoop.Server.Contracts.PeerSnapshot> GetOnlinePeers() => Array.Empty<SailwindCoop.Server.Contracts.PeerSnapshot>();
        public bool TryGetPeerByNetId(uint netId, out SailwindCoop.Server.Contracts.PeerSnapshot peer) { peer = null; return false; }
        public bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId) => VesselOwners.TryGetValue(vesselId, out crewId);
        public bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId) => false;
        public void Info(string message) { }
        public void Warning(string message) => Warnings.Add(message ?? "");
        public void Error(string message) => Warnings.Add(message ?? "");
        public bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision) { value = null; revision = 0; return false; }
        public IReadOnlyList<SailwindCoop.Server.Contracts.ModStateKeySnapshot> EnumerateKeys(uint modId, SailwindCoop.Server.Contracts.ContractModStateScope? scope = null) => Array.Empty<SailwindCoop.Server.Contracts.ModStateKeySnapshot>();
        public bool SubmitTransaction(uint modId, IReadOnlyList<SailwindCoop.Server.Contracts.ModStateWriteOpSpec> ops, out uint[] newRevisions, out string error) { newRevisions = Array.Empty<uint>(); error = "Not supported in mock"; return false; }
        public bool TryWriteState(uint modId, SailwindCoop.Server.Contracts.ContractModStateScope scope, ushort keyId, Guid entityGuid, uint entityUInt, string sceneKey, byte[] value, SailwindCoop.Server.Contracts.ContractModVisibility visibility, SailwindCoop.Server.Contracts.ContractModWritePolicy writePolicy, bool persistent, bool delete, out uint newRevision) { newRevision = 0; return false; }
        public void RegisterCommand(string name, Func<string, string, string> execute, string usage = "", string description = "", params string[] aliases) { if (name == "worldmap") WorldMapCommand = execute; }
        public void RegisterStatusContributor(string sectionKey, Func<Dictionary<string, object>> buildSection) { }
        public void RegisterRpcAction(string actionName, Func<Dictionary<string, object>, Dictionary<string, object>> handler) { }
        public IDisposable RunAfter(long delayMs, Action callback) => new DummyDisp();
        public IDisposable RunEvery(long intervalMs, Action callback) { ScheduledTick = callback; return new DummyDisp(); }
        public IDisposable RunEvery(long intervalMs, Action<double> callbackWithDeltaSeconds) { ScheduledTick = () => callbackWithDeltaSeconds?.Invoke(intervalMs / 1000.0); return new DummyDisp(); }
        public bool EnqueueMainThread(Action callback) { callback?.Invoke(); return true; }
        public IDisposable Subscribe<TEvent>(Action<TEvent> handler, SailwindCoop.Server.Contracts.ContractEventPriority priority = SailwindCoop.Server.Contracts.ContractEventPriority.Normal)
        {
            if (handler is Action<SailwindCoop.Server.Contracts.PlayerCrewChangedEvent> ch) CrewHandler = ch;
            return new DummyDisp();
        }
        private sealed class DummyDisp : IDisposable { public void Dispose() { } }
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
        psi.ArgumentList.Add("-p:SailwindServerContractsDllPath=" + typeof(SailwindCoop.Server.Contracts.IServerPlugin).Assembly.Location);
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
            // Verify migrated v4 plugin has zero references to SailwindCoop.Server or LiteNetLib
            foreach (AssemblyName refAsm in pluginAsm.GetReferencedAssemblies())
            {
                Assert(!string.Equals(refAsm.Name, "SailwindCoop.Server", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(refAsm.Name, "LiteNetLib", StringComparison.OrdinalIgnoreCase),
                    "Migrated v4 WorldMapServerPlugin must only reference SailwindCoop.Server.Contracts, found: " + refAsm.Name);
            }

            Type pluginType = pluginAsm.GetType("SailwindWorldMap.ServerPlugin.WorldMapServerPlugin");
            Assert(pluginType != null, "WorldMapServerPlugin type not found");
            MethodInfo tickMethod = pluginType.GetMethod("OnServerTick", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert(tickMethod != null, "WorldMapServerPlugin.OnServerTick helper not found");

            // 1. Verify v4 cargo aggregation (8-hop crate walk, cycle protection, belt/hand exclusion, contract tags) + tracks + crew events
            string dataDir = Path.Combine(tempRoot, "wave2-map-data");
            var world = new Wave2MockWorld(dataDir);
            Guid vessel1 = Guid.NewGuid();
            Guid vessel2 = Guid.NewGuid();
            Guid crew1 = Guid.NewGuid();
            Guid player1 = Guid.NewGuid();

            world.VesselOwners[vessel1] = crew1;
            world.Vessels.Add(new SailwindCoop.Server.Contracts.VesselSnapshot { VesselId = vessel1, BoatIndex = 1, HullName = "Dhow", X = 0f, Z = 0f });
            world.Vessels.Add(new SailwindCoop.Server.Contracts.VesselSnapshot { VesselId = vessel2, BoatIndex = 2, HullName = "Cog", X = 500f, Z = 500f });
            world.Players.Add(new SailwindCoop.Server.Contracts.PlayerSnapshot { PlayerId = player1, Name = "Sinbad" });
            world.Economy = new SailwindCoop.Server.Contracts.EconomySnapshot
            {
                EconomyRevision = 10,
                Crews = new[] { new SailwindCoop.Server.Contracts.CrewSnapshot { CrewId = crew1, Name = "Red Sails", MemberCount = 1, OwnedVesselIds = new[] { vessel1 } } },
                ActiveContracts = new[]
                {
                    new SailwindCoop.Server.Contracts.ContractSnapshot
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
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 10, PrefabIndex = 500, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.VesselDeck, VesselId = vessel1, BoatIndex = 1 });
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 11, PrefabIndex = 20, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 10 });
            // Chain depth exactly 8 -> included; chain depth 9 -> excluded
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 100, PrefabIndex = 500, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.VesselDeck, VesselId = vessel1, BoatIndex = 1 });
            for (uint d = 1; d <= 8; d++)
            {
                world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 100u + d, PrefabIndex = 28, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 100u + d - 1u });
            }
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 109, PrefabIndex = 29, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 108 }); // depth 9 -> ignored
            // Cycle items -> must safely terminate without throwing/looping
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 200, PrefabIndex = 21, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 201 });
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 201, PrefabIndex = 21, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 200 });
            // Personal inventory items -> must never be exported
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 300, PrefabIndex = 22, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.PlayerBelt, HolderPlayerId = player1 });
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 301, PrefabIndex = 23, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.PlayerHand, HolderPlayerId = player1 });
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 302, PrefabIndex = 10, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 301 });
            world.Items.Add(new SailwindCoop.Server.Contracts.ItemSnapshot { ItemId = 303, PrefabIndex = 12, Placement = SailwindCoop.Server.Contracts.ContractItemPlacementKind.Container, ParentItemId = 301, VesselId = vessel1, BoatIndex = 1, HolderPlayerId = player1 });

            var plugin = (SailwindCoop.Server.Contracts.IServerPlugin)Activator.CreateInstance(pluginType);
            Assert(plugin.Metadata.ApiVersion == 1, "WorldMapServerPlugin must target API v1");
            plugin.OnLoad(world);
            plugin.OnStart(world);

            Assert(world.CrewHandler != null, "Plugin must subscribe to PlayerCrewChangedEvent on EventBus");
            world.CrewHandler(new SailwindCoop.Server.Contracts.PlayerCrewChangedEvent
            {
                PlayerId = player1,
                PreviousCrewId = Guid.Empty,
                NewCrewId = crew1,
                Reason = "join",
            });
            world.CrewHandler(new SailwindCoop.Server.Contracts.PlayerCrewChangedEvent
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
            tickMethod.Invoke(plugin, new object[] { 101L, 2.5 });

            // Real movement >= 120m records point 2 (seg = 0)
            world.Vessels[0].X = 280f;
            tickMethod.Invoke(plugin, new object[] { 102L, 2.5 });

            // Teleport > 8000m records point 3 with segBreak = 1, and vessel2 removed -> pruned from tracks.json
            world.Vessels[0].X = 12500f;
            world.Vessels.RemoveAt(1);
            tickMethod.Invoke(plugin, new object[] { 103L, 5.5 });

            // Flush via registered command & stop
            Assert(world.WorldMapCommand != null && world.WorldMapCommand("worldmap", "flush").Contains("flushed"), "Expected worldmap flush command to succeed");
            plugin.OnStop();

            string ecoJson = File.ReadAllText(Path.Combine(dataDir, "economy.json"));
            using (JsonDocument ecoDoc = JsonDocument.Parse(ecoJson))
            {
                JsonElement root = ecoDoc.RootElement;
                Assert(root.GetProperty("schemaVersion").GetInt32() == 2, "Expected economy schemaVersion 2");
                JsonElement cargoMap = root.GetProperty("vesselCargo");
                JsonElement v1Cargo = cargoMap.GetProperty(vessel1.ToString("N"));
                Assert(v1Cargo.GetProperty("contractCount").GetInt32() == 1, "Expected 1 contract item (Gems)");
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
                pruneWorld.Vessels.Add(new SailwindCoop.Server.Contracts.VesselSnapshot { VesselId = Guid.NewGuid(), BoatIndex = (ushort)k, HullName = "Boat" + k, X = k * 1000f, Z = 0f });
            }
            var prunePlugin = (SailwindCoop.Server.Contracts.IServerPlugin)Activator.CreateInstance(pluginType);
            prunePlugin.OnLoad(pruneWorld);
            prunePlugin.OnStart(pruneWorld);
            pruneWorld.Vessels.RemoveAt(0);
            Guid boat65 = Guid.NewGuid();
            pruneWorld.Vessels.Add(new SailwindCoop.Server.Contracts.VesselSnapshot { VesselId = boat65, BoatIndex = 65, HullName = "Boat65", X = 99999f, Z = 0f });
            pruneWorld.TimeOfDay = float.NaN;
            File.WriteAllText(Path.Combine(pruneDataDir, "viewer.lease"), "active");
            tickMethod.Invoke(prunePlugin, new object[] { 10L, 35.0 });
            prunePlugin.OnStop();
            string pruneTracks = File.ReadAllText(Path.Combine(pruneDataDir, "tracks.json"));
            Assert(pruneTracks.IndexOf(boat65.ToString("N"), StringComparison.OrdinalIgnoreCase) >= 0,
                "Expected newly spawned vessel #65 to recycle freed track slot when old vessel removed");

            // 2. Verify graceful fallback when GetItems throws MissingMethodException
            string v2DataDir = Path.Combine(tempRoot, "wave2-v2compat-data");
            var v2World = new Wave2MockWorld(v2DataDir) { ThrowMissingMethodOnGetItems = true };
            v2World.Vessels.Add(new SailwindCoop.Server.Contracts.VesselSnapshot { VesselId = Guid.NewGuid(), BoatIndex = 1, HullName = "Dhow" });
            var v2Plugin = (SailwindCoop.Server.Contracts.IServerPlugin)Activator.CreateInstance(pluginType);
            v2Plugin.OnLoad(v2World);
            v2Plugin.OnStart(v2World);
            v2World.EconomyRevision = 2;
            File.WriteAllText(Path.Combine(v2DataDir, "viewer.lease"), "active");
            tickMethod.Invoke(v2Plugin, new object[] { 1L, 6.0 });
            v2Plugin.OnStop();

            Assert(v2World.Warnings.Count >= 1, "Expected one-time GetItems fallback warning");
            Assert(File.Exists(Path.Combine(v2DataDir, "positions.json")), "positions.json should still emit cleanly on fallback");
            Assert(File.Exists(Path.Combine(v2DataDir, "economy.json")), "economy.json should still emit cleanly on fallback");
        }
        finally
        {
            alc.Unload();
        }
    }
}
