using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static byte[] BuildSyntheticBepInPluginDll(string guid, string name, string version, int minPadBytes)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(
            0,
            metadata.GetOrAddString("SyntheticMod.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()),
            default(GuidHandle),
            default(GuidHandle));
        metadata.AddAssembly(
            metadata.GetOrAddString("SyntheticMod"),
            new Version(1, 0, 0, 0),
            default(StringHandle),
            default(BlobHandle),
            0,
            AssemblyHashAlgorithm.None);

        AssemblyReferenceHandle corlibRef = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(4, 0, 0, 0),
            default(StringHandle),
            metadata.GetOrAddBlob(new byte[] { 0xB7, 0x7A, 0x5C, 0x56, 0x19, 0x34, 0xE0, 0x89 }),
            0,
            default(BlobHandle));

        AssemblyReferenceHandle bepinRef = metadata.AddAssemblyReference(
            metadata.GetOrAddString("BepInEx"),
            new Version(5, 4, 23, 0),
            default(StringHandle),
            default(BlobHandle),
            0,
            default(BlobHandle));

        TypeReferenceHandle objRef = metadata.AddTypeReference(
            corlibRef,
            metadata.GetOrAddString("System"),
            metadata.GetOrAddString("Object"));

        TypeReferenceHandle pluginAttrRef = metadata.AddTypeReference(
            bepinRef,
            metadata.GetOrAddString("BepInEx"),
            metadata.GetOrAddString("BepInPlugin"));

        var pluginCtorSig = new BlobBuilder();
        new BlobEncoder(pluginCtorSig)
            .MethodSignature(isInstanceMethod: true)
            .Parameters(3, returnType => returnType.Void(), p =>
            {
                p.AddParameter().Type().String();
                p.AddParameter().Type().String();
                p.AddParameter().Type().String();
            });

        MemberReferenceHandle pluginCtor = metadata.AddMemberReference(
            pluginAttrRef,
            metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(pluginCtorSig));

        TypeDefinitionHandle pluginType = metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Class,
            metadata.GetOrAddString("SyntheticMod"),
            metadata.GetOrAddString("TestPlugin"),
            objRef,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        var pluginBlob = new BlobBuilder();
        pluginBlob.WriteUInt16(0x0001);
        pluginBlob.WriteSerializedString(guid);
        pluginBlob.WriteSerializedString(name);
        pluginBlob.WriteSerializedString(version);
        pluginBlob.WriteUInt16(0);
        metadata.AddCustomAttribute(pluginType, pluginCtor, metadata.GetOrAddBlob(pluginBlob));

        var ilStream = new BlobBuilder();
        if (minPadBytes > 0)
        {
            var pad = new byte[minPadBytes];
            for (int i = 0; i < pad.Length; i++)
                pad[i] = (byte)((i * 31 + 7) & 0xFF);
            ilStream.WriteBytes(pad);
        }

        var peBuilder = new ManagedPEBuilder(
            PEHeaderBuilder.CreateLibraryHeader(),
            new MetadataRootBuilder(metadata),
            ilStream);

        var peBlob = new BlobBuilder();
        peBuilder.Serialize(peBlob);
        return peBlob.ToArray();
    }

    private static void WritePanelInstalledMod(
        string installedRoot,
        string id,
        string name,
        string version,
        bool enabled,
        bool enforceRequired,
        string relDllPath,
        byte[] dllBytes,
        string extraRelPath = null,
        byte[] extraBytes = null)
    {
        string modDir = Path.Combine(installedRoot, id);
        string payloadDir = Path.Combine(modDir, "payload");
        Directory.CreateDirectory(payloadDir);

        string fullDll = Path.Combine(payloadDir, relDllPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullDll));
        File.WriteAllBytes(fullDll, dllBytes);

        if (!string.IsNullOrEmpty(extraRelPath) && extraBytes != null)
        {
            string fullExtra = Path.Combine(payloadDir, extraRelPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullExtra));
            File.WriteAllBytes(fullExtra, extraBytes);
        }

        string manifestJson = "{\n" +
            "  \"Id\": \"" + id + "\",\n" +
            "  \"Name\": \"" + name + "\",\n" +
            "  \"Version\": \"" + version + "\",\n" +
            "  \"Enabled\": " + (enabled ? "true" : "false") + ",\n" +
            "  \"EnforceRequiredGuid\": " + (enforceRequired ? "true" : "false") + "\n" +
            "}\n";
        File.WriteAllText(Path.Combine(modDir, "manifest.json"), manifestJson, new UTF8Encoding(false));
    }

    private static void StepModShareUdp(WorldServerHost host, params TestUdpClient[] clients)
    {
        host.Tick(host.ClockMs);
        for (int i = 0; i < clients.Length; i++)
            clients[i]?.Net.PollEvents();
    }

    private static bool WaitModShareUdp(
        int timeoutMs,
        Func<bool> predicate,
        WorldServerHost host,
        params TestUdpClient[] clients)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            StepModShareUdp(host, clients);
            if (predicate()) return true;
            Thread.Sleep(5);
        }
        return predicate();
    }

    private static string ExtractDedicatedBlockingProblem(ModManifestMsg manifest)
    {
        if (manifest == null || manifest.Settings == null) return "";
        var parts = new string[DedicatedManifestMeta.MaxProblemParts];
        for (int i = 0; i < manifest.Settings.Length; i++)
        {
            ModSetting s = manifest.Settings[i];
            if (!string.Equals(s.Guid, DedicatedManifestMeta.MetaGuid, StringComparison.Ordinal) ||
                !string.Equals(s.Section, DedicatedManifestMeta.Section, StringComparison.Ordinal))
                continue;
            for (int p = 0; p < DedicatedManifestMeta.MaxProblemParts; p++)
            {
                if (string.Equals(s.Key, DedicatedManifestMeta.BlockingProblemKeyPrefix + p, StringComparison.Ordinal))
                    parts[p] = s.Value ?? "";
            }
        }
        var sb = new StringBuilder();
        for (int p = 0; p < parts.Length; p++)
        {
            if (!string.IsNullOrEmpty(parts[p]))
                sb.Append(parts[p]);
        }
        return sb.ToString();
    }

    private static void TestLargeModFolderAndSlowDownload(string tempRoot)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        string root = Directory.CreateDirectory(Path.Combine(tempRoot, "large-mod-folder")).FullName;
        for (int i = 0; i < 4200; i++) File.WriteAllBytes(Path.Combine(root, i.ToString("D4") + ".txt"), new byte[] { 1 });
        var stamp = typeof(ServerModSharing).GetMethod("ComputeDirectoryStamp", any);
        string Stamp() => (string)stamp.Invoke(null, new object[] { root });
        string before = Stamp();
        Assert(before == Stamp(), "an unchanged folder keeps its stamp");
        File.WriteAllBytes(Path.Combine(root, "4199.txt"), new byte[] { 1, 2 });
        Assert(before != Stamp(), "an update past the first 4096 files must refresh the catalog");

        var cfg = new ServerConfig { WorldId = "slow-download", Port = 0, UseRealStarterWorld = false };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg);
        var sessions = (IDictionary<uint, WorldClientSession>)typeof(WorldServerHost).GetField("_sessionsById", any).GetValue(host);
        var check = typeof(WorldServerHost).GetMethod("CheckLoadingDeadlines", any);
        bool Dropped(uint sid, long progressMs)
        {
            host.OnPeerConnected(sid, "localhost");
            var session = sessions[sid];
            session.Stage = PeerJoinStage.CheckingMods;
            session.ModCheckEnteredMs = 1000L;
            session.ModCheckLastProgressMs = progressMs;
            check.Invoke(host, new object[] { 2000000L });
            return wire.Disconnects.Any(d => d.SessionId == sid);
        }
        Assert(!Dropped(1, 1999000L), "a download that still moves must not be cut after 15 minutes");
        Assert(Dropped(2, 1960000L), "an idle mod check still ends after 15 minutes");
    }

    private static void TestPagedModOffer(string tempRoot)
    {
        const int count = 300;
        var plugins = new List<LoadedPlugin>();
        string root = Directory.CreateDirectory(Path.Combine(tempRoot, "many-plugins")).FullName;
        for (int i = 0; i < count; i++)
        {
            string guid = "example." + i.ToString("D3");
            string path = Path.Combine(root, guid + ".dll");
            File.WriteAllText(path, guid, new UTF8Encoding(false));
            plugins.Add(new LoadedPlugin { Guid = guid, Location = path, Version = "2.0.0", Name = guid });
        }

        var cfg = new ServerConfig { WorldId = "paged-offer", ServerModVersion = "0.20.1", ShareMods = true,
            RequiredModGuids = new List<string> { "example.299" } };
        using var wire = new LiteNetLibWorldTransport(10, 10000);
        Assert(wire.Start("127.0.0.1", 0, 4), "Paged mod server bind failed");
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg);
        host.ModSharing.ConfigureExplicitHostPlugins(root, () => plugins, null, () => true);
        using var guest = new TestUdpClient { AuthRequestedMode = 1 | HelloExtMsg.ModeFlagModCheck };
        guest.Connect(wire.BoundPort, cfg.WorldId, "PageGuest");
        Assert(WaitModShareUdp(3000, () => guest.Peer?.ConnectionState == ConnectionState.Connected, host, guest),
            "Paged guest connect failed");
        guest.SendHello(cfg.WorldId, "PageGuest", host.Checkpoints.TemplateSha256,
            capabilities: plugins.Select(p => new ModCapabilityEntry { Guid = p.Guid, Version = "1.0.0" }).ToArray());
        Assert(WaitModShareUdp(5000, () => guest.ReceivedAll.OfType<ModManifestMsg>().Any(p => p.Last), host, guest),
            "Missing final mod page");
        var pages = guest.ReceivedAll.OfType<ModManifestMsg>().ToArray();
        var receiver = new ModManifestReceiver();
        ModManifestMsg offer = null;
        Assert(pages.Length > 1 && !new ModManifestReceiver().Accept(pages[1], out _), "Do not accept a missing first page");
        foreach (var page in pages)
            Assert(receiver.Accept(page, out offer) && (offer != null) == page.Last, "Compare only a complete catalog");
        Assert(offer.FilesOffered && offer.Mods.Select(m => m.Plugins.Single().Guid).SequenceEqual(plugins.Select(p => p.Guid)) &&
            string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(offer)) && guest.AssignedNetId == 0,
            "All 300 entries and the required final GUID must survive the handshake");
        var repeated = new ModManifestReceiver();
        Assert(repeated.Accept(pages[0], out _) && !repeated.Accept(pages[0], out _), "Reject repeated pages");
        guest.Send(new ModFileRequestMsg { Mod = count - 1, File = 0, TransferId = 1 });
        Assert(WaitModShareUdp(3000, () => guest.ReceivedAll.OfType<ModFileEndMsg>().Any() && guest.ReceivedAll.OfType<ModFileChunkMsg>().Any(), host, guest) &&
            guest.ReceivedAll.OfType<ModFileEndMsg>().Single().Ok &&
            guest.ReceivedAll.OfType<ModFileEndMsg>().Single().TransferId == 1 &&
            guest.ReceivedAll.OfType<ModFileEndMsg>().Single().TotalChunks == 1 &&
            Encoding.UTF8.GetString(guest.ReceivedAll.OfType<ModFileChunkMsg>().Single().Data) == "example.299",
            "File requests use the full catalog index, including beyond 255");
        guest.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Different = count });
        Assert(WaitModShareUdp(3000, () => guest.AssignedNetId >= 2u, host, guest), "Optional version differences must not block admission");
    }

    private static void TestDedicatedModSharingAndLiveUdpDownload(string tempRoot)
    {
        string panelDataDir = Path.Combine(tempRoot, "dedicated-mod-sharing");
        string serverDir = Path.Combine(panelDataDir, "server");
        string worldDir = Path.Combine(serverDir, "world");
        string installedRoot = Path.Combine(panelDataDir, "mods", "installed");
        string configPath = Path.Combine(serverDir, "server.config.json");
        Directory.CreateDirectory(serverDir);
        Directory.CreateDirectory(installedRoot);

        var vanilla = new ServerConfig { WorldId = "release-only", ServerModVersion = "0.19.9", ShareMods = false };
        using (var wire = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(wire.Start("127.0.0.1", 0, 4), "Version-only server bind failed");
            using var emptyHost = new WorldServerHost(Path.Combine(tempRoot, "release-only"), wire, vanilla);
            emptyHost.ModSharing.ConfigureExplicitHostPlugins(installedRoot, () => new List<LoadedPlugin>(), null, () => false);
            using var guest = new TestUdpClient { AuthRequestedMode = 1 | HelloExtMsg.ModeFlagModCheck };
            guest.Connect(wire.BoundPort, vanilla.WorldId, "VersionGuest");
            Assert(WaitModShareUdp(2500, () => guest.Peer?.ConnectionState == ConnectionState.Connected, emptyHost, guest),
                "Version-only guest connect failed");
            guest.SendHello(vanilla.WorldId, "VersionGuest", emptyHost.Checkpoints.TemplateSha256);
            Assert(WaitModShareUdp(3000, () => guest.ReceivedAll.OfType<ModManifestMsg>().Any(), emptyHost, guest),
                "Empty server must still offer its Co-op release");
            var offer = guest.ReceivedAll.OfType<ModManifestMsg>().Last();
            Assert(offer.Mods.Length == 0 && !offer.FilesOffered && string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(offer)) &&
                ModCatalog.SettingValue(offer.Settings, DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.CoopVersionKey) == "0.19.9", "Release-only offer is advisory");
            guest.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            Assert(WaitModShareUdp(3000, () => guest.AssignedNetId >= 2u, emptyHost, guest), "Guest may skip release switch");
        }

        using var embeddedSharing = new ServerModSharing(new ServerConfig(), worldDir);
        Func<List<ModSetting>> readSimulationSettings = () => new List<ModSetting>
        {
            new ModSetting { Guid = "com.test.simulation", Section = "Weather", Key = "Storms", Value = "True" },
        };
        embeddedSharing.ConfigureExplicitHostPlugins(installedRoot, null, null, null, readSimulationSettings);
        var embeddedSettings = embeddedSharing.BuildManifestSettings("Embedded Bay", "");
        Assert(embeddedSettings.Any(s => s.Guid == DedicatedManifestMeta.MetaGuid && s.Value == "Embedded Bay") &&
               embeddedSettings.Any(s => s.Guid == "com.test.simulation" && s.Key == "Storms" && s.Value == "True"),
            "Embedded discovery settings must include simulation preferences alongside the server name");

        byte[] flaresDll = BuildSyntheticBepInPluginDll("com.pander33.signalflares", "Signal Flares", "1.0.0", 75000);
        byte[] flaresAsset = Encoding.UTF8.GetBytes("flare-shader-bundle-v1");
        byte[] fireworksDll = BuildSyntheticBepInPluginDll("com.pander33.fireworks", "New Year Fireworks", "1.0.0", 4096);
        byte[] disabledDll = BuildSyntheticBepInPluginDll("com.test.disabled", "Disabled Mod", "1.0.0", 512);
        byte[] coopDll = BuildSyntheticBepInPluginDll("com.sailwind.coop", "Sailwind Co-op", "0.13.0", 512);

        WritePanelInstalledMod(
            installedRoot,
            "pander33-signalflares",
            "Signal Flares",
            "1.0.0",
            enabled: true,
            enforceRequired: true,
            relDllPath: "SailwindSignalFlares/SailwindSignalFlares.dll",
            dllBytes: flaresDll,
            extraRelPath: "SailwindSignalFlares/flare.bundle",
            extraBytes: flaresAsset);

        WritePanelInstalledMod(
            installedRoot,
            "pander33-newyearfireworks",
            "New Year Fireworks",
            "1.0.0",
            enabled: true,
            enforceRequired: false,
            relDllPath: "plugins/SailwindNewYearFireworks/SailwindNewYearFireworks.dll",
            dllBytes: fireworksDll);

        WritePanelInstalledMod(
            installedRoot,
            "test-disabled",
            "Disabled Mod",
            "1.0.0",
            enabled: false,
            enforceRequired: true,
            relDllPath: "plugins/DisabledMod/DisabledMod.dll",
            dllBytes: disabledDll);

        WritePanelInstalledMod(
            installedRoot,
            "sailwindcoop-official",
            "Sailwind Co-op",
            "0.13.0",
            enabled: true,
            enforceRequired: false,
            relDllPath: "BepInEx/plugins/SailwindCoop/SailwindCoop.dll",
            dllBytes: coopDll);

        var cfg = new ServerConfig
        {
            ConfigFilePath = configPath,
            WorldId = "modshare-world",
            WorldName = "Harbour ModShare",
            ServerModVersion = "0.20.1",
            WorldDirectory = "world",
            Port = 0,
            ShareMods = true,
            ClientModsDirectory = "", // Must auto-resolve ../mods/installed relative to server.config.json
            PinFirstClientMods = true,
            // Older panel configurations could require the core itself, which clients omit from capabilities.
            RequiredModGuids = new List<string> { "com.pander33.signalflares", "com.sailwind.coop@0.13.0", "BepInEx=5.4.23" },
        };
        File.WriteAllText(configPath, cfg.ToJson(), new UTF8Encoding(false));

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "UDP server bind failed");
            int port = transport.BoundPort;
            Assert(port > 0, "Expected bound UDP port");

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            {
                string statusJson = host.ExecuteAdminCommand("panel-snapshot");
                Assert(statusJson.IndexOf("\"shareMods\": true", StringComparison.Ordinal) >= 0,
                    "Expected shareMods: true in panel status JSON, got: " + statusJson);

                // 1. Full client missing required Signal Flares enters CheckingMods, receives ModManifestMsg, downloads files over FileTransferChannel
                string clientGameDir = Path.Combine(panelDataDir, "client-game");
                string clientPluginsDir = Path.Combine(clientGameDir, "BepInEx", "plugins");
                string clientStagingDir = Path.Combine(clientGameDir, "BepInEx", "cache", "coop-mod-stage");
                Directory.CreateDirectory(clientPluginsDir);

                using (var c1 = new TestUdpClient { AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck) })
                {
                    c1.Connect(port, cfg.WorldId, "Downloader");
                    Assert(WaitModShareUdp(2500, () => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected, host, c1),
                        "Client 1 UDP connect failed");
                    c1.SendHello(cfg.WorldId, "Downloader", host.Checkpoints.TemplateSha256);

                    Assert(WaitModShareUdp(3000, () => c1.ReceivedAll.Any(m => m is ModManifestMsg), host, c1),
                        "Expected ModManifestMsg during CheckingMods");

                    Assert(c1.AssignedNetId == 0u, "Client in CheckingMods must not receive AssignedNetId before Proceed");
                    Assert(!c1.ReceivedAll.Any(m => m is RejectMsg), "Client in CheckingMods must not be rejected before mod prompt");
                    Assert(host.ModCompat.GetPinnedCapabilities().Length == 0,
                        "PinFirstClientMods must NOT prematurely pin an incomplete mod set during CheckingMods");

                    var manifest = (ModManifestMsg)c1.ReceivedAll.Last(m => m is ModManifestMsg);
                    Assert(ModCatalog.SettingValue(manifest.Settings, DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section,
                        DedicatedManifestMeta.CoopVersionKey) == "0.20.1", "Offer the server release, never the panel's stale Co-op DLL");
                    Assert(manifest.FilesOffered, "Expected FilesOffered == true when ShareMods is enabled");
                    Assert(manifest.Mods.Length == 2, "Expected 2 offered mods (disabled & sailwindcoop excluded), got " + manifest.Mods.Length);
                    Assert(manifest.Mods.Any(m =>
                            m.Plugins.Any(p => p.Guid == "com.pander33.signalflares" && p.Name == "Signal Flares" && p.Version == "1.0.0") &&
                            m.Files.Length == 2),
                        "Expected Signal Flares with PE metadata and 2 payload files");
                    Assert(manifest.Mods.Any(m =>
                            m.Plugins.Any(p => p.Guid == "com.pander33.fireworks" && p.Name == "New Year Fireworks" && p.Version == "1.0.0") &&
                            m.Files.Length == 1),
                        "Expected New Year Fireworks with PE metadata and 1 payload file");

                    string problem = ExtractDedicatedBlockingProblem(manifest);
                    Assert(problem.IndexOf("Signal Flares", StringComparison.Ordinal) >= 0 &&
                           problem.IndexOf("com.pander33.signalflares", StringComparison.Ordinal) >= 0,
                        "Expected enriched blocking problem mentioning Signal Flares, got: " + problem);

                    // Strict CheckingMods packet gate: gameplay query must be dropped
                    c1.Send(new MarketQueryMsg { PortId = 0 });
                    for (int i = 0; i < 6; i++) StepModShareUdp(host, c1);
                    Assert(c1.ReceivedMarkets.Count == 0, "Gameplay packets must be blocked in CheckingMods stage");

                    // Stream all mod files via real pipelined, compressed, multi-lane ModDownload over UDP
                    var wanted = new List<KeyValuePair<int, ModEntry>>();
                    for (int i = 0; i < manifest.Mods.Length; i++)
                        wanted.Add(new KeyValuePair<int, ModEntry>(i, manifest.Mods[i]));

                    using (var dl = new ModDownload(clientStagingDir, clientPluginsDir, wanted))
                    {
                        int initialRequests = 0;
                        while (dl.TryNext(out ushort nextMod, out ushort nextFile, out ushort nextTid))
                        {
                            c1.Send(new ModFileRequestMsg { Mod = nextMod, File = nextFile, TransferId = nextTid });
                            initialRequests++;
                        }
                        Assert(initialRequests == 3, "Expected all 3 mod files pipelined upfront, got " + initialRequests);

                        int processedMsgs = 0;
                        var chunkChannels = new HashSet<byte>();
                        var sw = Stopwatch.StartNew();
                        while (!dl.IsComplete && sw.ElapsedMilliseconds < 8000)
                        {
                            StepModShareUdp(host, c1);
                            while (processedMsgs < c1.ReceivedChannelMessages.Count)
                            {
                                var entry = c1.ReceivedChannelMessages[processedMsgs++];
                                bool fileDone = false;
                                if (entry.Msg is ModFileChunkMsg chunk)
                                {
                                    Assert(entry.Channel < PeerExt.ChannelCount,
                                        "ModFileChunkMsg traveled on invalid channel " + entry.Channel);
                                    chunkChannels.Add(entry.Channel);
                                    fileDone = dl.OnChunk(chunk.Mod, chunk.File, chunk.TransferId, chunk.Encoding, chunk.Index, chunk.Data);
                                }
                                else if (entry.Msg is ModFileEndMsg end)
                                {
                                    Assert(entry.Channel == PeerExt.FileTransferChannel,
                                        "ModFileEndMsg must travel on FileTransferChannel, got " + entry.Channel);
                                    fileDone = dl.OnEnd(end.Mod, end.File, end.TransferId, end.Ok, end.Encoding, end.TotalChunks);
                                }
                                if (fileDone)
                                {
                                    while (dl.TryNext(out ushort nextMod, out ushort nextFile, out ushort nextTid))
                                        c1.Send(new ModFileRequestMsg { Mod = nextMod, File = nextFile, TransferId = nextTid });
                                }
                            }
                            Thread.Sleep(2);
                        }

                        Assert(dl.IsComplete, "Expected all mod files to finish downloading over UDP");
                        Assert(chunkChannels.Count > 1, "Expected direct UDP mod chunks to stripe across multiple lanes, got " + chunkChannels.Count);
                        Assert(dl.WireBytesReceived < dl.TotalBytes,
                            "Expected adaptive Deflate compression on synthetic DLLs, got wire=" + dl.WireBytesReceived + " total=" + dl.TotalBytes);
                        List<string> installedNames = dl.Commit("dedicated-smoke");
                        Assert(installedNames.Count == 2, "Expected 2 installed mod folders, got " + installedNames.Count);
                    }

                    string installedFlaresDll = Path.Combine(clientPluginsDir, "SailwindSignalFlares", "SailwindSignalFlares.dll");
                    string installedFlaresAsset = Path.Combine(clientPluginsDir, "SailwindSignalFlares", "flare.bundle");
                    string installedFireworksDll = Path.Combine(clientPluginsDir, "SailwindNewYearFireworks", "SailwindNewYearFireworks.dll");
                    Assert(File.Exists(installedFlaresDll) && File.ReadAllBytes(installedFlaresDll).SequenceEqual(flaresDll),
                        "Downloaded SignalFlares.dll bytes mismatch");
                    Assert(File.Exists(installedFlaresAsset) && File.ReadAllBytes(installedFlaresAsset).SequenceEqual(flaresAsset),
                        "Downloaded flare.bundle bytes mismatch");
                    Assert(File.Exists(installedFireworksDll) && File.ReadAllBytes(installedFireworksDll).SequenceEqual(fireworksDll),
                        "Downloaded SailwindNewYearFireworks.dll bytes mismatch");

                    // Client closes prompt to restart game
                    c1.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Abort });
                    Assert(WaitModShareUdp(2000, () => c1.WasDisconnected, host, c1),
                        "Expected disconnect after ModSyncResult(Abort)");
                }

                // 2. Tampered client attempting Proceed while still missing required mod is authoritatively rejected
                using (var cTamper = new TestUdpClient { AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck) })
                {
                    cTamper.Connect(port, cfg.WorldId, "Tamper");
                    Assert(WaitModShareUdp(2500, () => cTamper.Peer != null && cTamper.Peer.ConnectionState == ConnectionState.Connected, host, cTamper),
                        "Tamper client connect failed");
                    cTamper.SendHello(cfg.WorldId, "Tamper", host.Checkpoints.TemplateSha256);
                    Assert(WaitModShareUdp(3000, () => cTamper.ReceivedAll.Any(m => m is ModManifestMsg), host, cTamper),
                        "Tamper client expected ModManifestMsg");

                    cTamper.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                    Assert(WaitModShareUdp(2500, () => cTamper.ReceivedAll.Any(m => m is RejectMsg) || cTamper.WasDisconnected, host, cTamper),
                        "Tamper client must be rejected on Proceed without required mod");
                    Assert(cTamper.LastRejectReason == RejectReason.ModVersionMismatch,
                        "Expected ModVersionMismatch on tamper Proceed, got " + cTamper.LastRejectReason);
                }

                // 3. Rejoining client WITH required Signal Flares (but without optional Fireworks) can click "Join anyway" (Proceed) and completes join
                using (var cRejoin = new TestUdpClient { AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck) })
                {
                    cRejoin.Connect(port, cfg.WorldId, "Downloader");
                    Assert(WaitModShareUdp(2500, () => cRejoin.Peer != null && cRejoin.Peer.ConnectionState == ConnectionState.Connected, host, cRejoin),
                        "Rejoin client connect failed");
                    cRejoin.SendHello(
                        cfg.WorldId,
                        "Downloader",
                        host.Checkpoints.TemplateSha256,
                        autoCacheBypass: true,
                        capabilities: new[]
                        {
                            new ModCapabilityEntry { Guid = "com.pander33.signalflares", Version = "1.0.0" },
                        });

                    Assert(WaitModShareUdp(3000, () => cRejoin.ReceivedAll.Any(m => m is ModManifestMsg), host, cRejoin),
                        "Rejoin client expected ModManifestMsg");
                    var rejoinManifest = (ModManifestMsg)cRejoin.ReceivedAll.Last(m => m is ModManifestMsg);
                    Assert(string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(rejoinManifest)),
                        "Optional Fireworks must not emit blocking RequiredProblem");

                    cRejoin.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                    Assert(WaitModShareUdp(3000, () => cRejoin.AssignedNetId >= 2u, host, cRejoin),
                        "Rejoin client should receive HelloExtAck(Mode=1) after Proceed");
                    Assert(host.ModCompat.GetPinnedCapabilities().Any(p => p.Guid == "com.pander33.signalflares"),
                        "PinFirstClientMods should commit pins only upon Proceed");
                }

                // 4. Live reload-mods picks up flat client_mods/ directory and ShareMods=false without restarting WorldServerHost
                string flatModsDir = Path.Combine(panelDataDir, "flat_client_mods");
                string extraModDir = Path.Combine(flatModsDir, "ExtraFlagMod");
                Directory.CreateDirectory(extraModDir);
                File.WriteAllBytes(
                    Path.Combine(extraModDir, "ExtraFlagMod.dll"),
                    BuildSyntheticBepInPluginDll("com.test.extraflag", "Extra Flag Mod", "2.1.0", 1024));

                cfg.ShareMods = false;
                cfg.PinFirstClientMods = false;
                cfg.RequiredModGuids = new List<string>();
                cfg.ClientModsDirectory = flatModsDir;
                File.WriteAllText(configPath, cfg.ToJson(), new UTF8Encoding(false));

                string reloadOut = host.ExecuteAdminCommand("reload-mods");
                Assert(reloadOut.IndexOf("shareMods=false", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Expected reload-mods output to confirm shareMods=false, got: " + reloadOut);
                Assert(host.ExecuteAdminCommand("panel-snapshot").IndexOf("\"shareMods\": false", StringComparison.Ordinal) >= 0,
                    "Expected shareMods: false in panel status JSON after reload-mods");

                using (var cNoShare = new TestUdpClient { AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck) })
                {
                    cNoShare.Connect(port, cfg.WorldId, "NoShareGuest");
                    Assert(WaitModShareUdp(2500, () => cNoShare.Peer != null && cNoShare.Peer.ConnectionState == ConnectionState.Connected, host, cNoShare),
                        "NoShareGuest connect failed");
                    cNoShare.SendHello(
                        cfg.WorldId,
                        "NoShareGuest",
                        host.Checkpoints.TemplateSha256,
                        capabilities: new[]
                        {
                            new ModCapabilityEntry { Guid = "com.pander33.signalflares", Version = "1.0.0" },
                        });

                    Assert(WaitModShareUdp(3000, () => cNoShare.ReceivedAll.Any(m => m is ModManifestMsg), host, cNoShare),
                        "NoShareGuest expected ModManifestMsg");
                    var flatManifest = (ModManifestMsg)cNoShare.ReceivedAll.Last(m => m is ModManifestMsg);
                    Assert(!flatManifest.FilesOffered, "Expected FilesOffered == false when ShareMods is false");
                    Assert(flatManifest.Mods.Length == 1 &&
                           flatManifest.Mods[0].Plugins.Any(p => p.Guid == "com.test.extraflag"),
                        "Expected flat client_mods discovery after reload-mods");

                    // File request while ShareMods=false must return ModFileEndMsg(Ok=false)
                    cNoShare.Send(new ModFileRequestMsg { Mod = 0, File = 0 });
                    Assert(WaitModShareUdp(2000, () => cNoShare.ReceivedAll.Any(m => m is ModFileEndMsg), host, cNoShare),
                        "Expected ModFileEndMsg refusal when ShareMods=false");
                    var refused = (ModFileEndMsg)cNoShare.ReceivedAll.Last(m => m is ModFileEndMsg);
                    Assert(!refused.Ok, "Expected ModFileEndMsg.Ok == false when ShareMods=false");

                    cNoShare.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                    Assert(WaitModShareUdp(3000, () => cNoShare.AssignedNetId >= 2u, host, cNoShare),
                        "NoShareGuest should join cleanly via Proceed");
                }

                // 5. Legacy RequestedMode=1 client (Thunderstore / older client) bypasses ModManifestMsg and gets immediate RejectMsg when required mod missing
                cfg.RequiredModGuids = new List<string> { "com.test.extraflag" };
                File.WriteAllText(configPath, cfg.ToJson(), new UTF8Encoding(false));
                host.ExecuteAdminCommand("reload-mods");

                using (var cLegacy = new TestUdpClient { AuthRequestedMode = 1 })
                {
                    cLegacy.Connect(port, cfg.WorldId, "LegacyThunderstore");
                    Assert(WaitModShareUdp(2500, () => cLegacy.Peer != null && cLegacy.Peer.ConnectionState == ConnectionState.Connected, host, cLegacy),
                        "Legacy client connect failed");
                    cLegacy.SendHello(
                        cfg.WorldId,
                        "LegacyThunderstore",
                        host.Checkpoints.TemplateSha256,
                        capabilities: new[]
                        {
                            new ModCapabilityEntry { Guid = "com.pander33.signalflares", Version = "1.0.0" },
                        });

                    Assert(WaitModShareUdp(2500, () => cLegacy.ReceivedAll.Any(m => m is RejectMsg) || cLegacy.WasDisconnected, host, cLegacy),
                        "Legacy client missing required mod must be rejected immediately");
                    Assert(!cLegacy.ReceivedAll.Any(m => m is ModManifestMsg),
                        "Legacy RequestedMode=1 client must NOT receive ModManifestMsg");
                    Assert(cLegacy.LastRejectReason == RejectReason.ModVersionMismatch,
                        "Expected ModVersionMismatch for legacy client, got " + cLegacy.LastRejectReason);
                }

                // 6. ServerModSharing pipeline cancel/retry quota preservation, duplicate TransferId & queue limit, and raw-byte tick cap.
                string capRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "modshare-cap")).FullName;
                string capModDir = Directory.CreateDirectory(Path.Combine(capRoot, "CapMod")).FullName;
                byte[] hugeCompressible = new byte[5 * 1024 * 1024]; // 5 MB highly compressible -> exceeds 2 MB/tick raw budget
                for (int i = 0; i < hugeCompressible.Length; i++) hugeCompressible[i] = (byte)(i & 0x07);
                File.WriteAllBytes(Path.Combine(capModDir, "CapMod.dll"), BuildSyntheticBepInPluginDll("com.test.capmod", "CapMod", "1.0.0", 2048));
                File.WriteAllBytes(Path.Combine(capModDir, "huge.bin"), hugeCompressible);

                var capCfg = new ServerConfig { WorldId = "cap-test", ShareMods = true, ClientModsDirectory = capRoot };
                var capWire = new ModApiSmokeTransport();
                using var capHost = new WorldServerHost(Path.Combine(tempRoot, "cap-world"), capWire, capCfg);
                var capSessions = (IDictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                    .GetField("_sessionsById", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(capHost);
                capHost.OnPeerConnected(10u, "127.0.0.1:9999");
                var capSess = capSessions[10u];
                capSess.Stage = PeerJoinStage.CheckingMods;
                capSess.OfferedModCatalog = capHost.ModSharing.GetCatalogSnapshot(1000L);
                Assert(capSess.OfferedModCatalog.Items.Length == 1 && capSess.OfferedModCatalog.Items[0].Entry.Files.Length == 2,
                    "Expected CapMod catalog with 2 files");
                ushort hugeIdx = (ushort)Array.FindIndex(capSess.OfferedModCatalog.Items[0].Entry.Files, f => f.Path == "huge.bin");

                // Enqueue 1 active + 1 queued huge file, then cancel before queued starts -> queued bytes must not leak quota!
                capHost.ModSharing.OnFileRequest(capSess, new ModFileRequestMsg { Mod = 0, File = hugeIdx, TransferId = 1 }, capWire, 1000L);
                capHost.ModSharing.OnFileRequest(capSess, new ModFileRequestMsg { Mod = 0, File = hugeIdx, TransferId = 2 }, capWire, 1000L);
                // Duplicate TransferId must be refused immediately.
                int sentBeforeDup = capWire.Sent.Count;
                capHost.ModSharing.OnFileRequest(capSess, new ModFileRequestMsg { Mod = 0, File = hugeIdx, TransferId = 2 }, capWire, 1000L);
                Assert(capWire.Sent.Skip(sentBeforeDup).Any(p => p.Message is ModFileEndMsg e && e.TransferId == 2 && !e.Ok),
                    "Duplicate TransferId must be refused");
                // One PumpUploads tick must honor MaxRawBytesPerTick and NOT finish the entire 5 MB file in one tick.
                int sentBeforeTick = capWire.Sent.Count;
                capHost.ModSharing.PumpUploads(capSessions, capWire, 1050L);
                Assert(!capWire.Sent.Skip(sentBeforeTick).Any(p => p.Message is ModFileEndMsg e && e.TransferId == 1 && e.Ok),
                    "5 MB compressible file must span multiple ticks under MaxRawBytesPerTick");
                // Cancel before transfer 2 ever opens: quota should reflect only transfer 1, allowing retry of transfer 3!
                capHost.ModSharing.OnFileRequest(capSess, new ModFileRequestMsg { Mod = ServerModSharing.CancelIndex, File = ServerModSharing.CancelIndex, TransferId = 0 }, capWire, 1100L);
                Assert(capSess.ModSyncFileRequests == 1 && capSess.ModSyncBytesSent == hugeCompressible.Length,
                    "Cancelled unstarted queued request must not leak quota (reqs=" + capSess.ModSyncFileRequests + ", bytes=" + capSess.ModSyncBytesSent + ")");
                int sentBeforeRetry = capWire.Sent.Count;
                capHost.ModSharing.OnFileRequest(capSess, new ModFileRequestMsg { Mod = 0, File = hugeIdx, TransferId = 3 }, capWire, 1150L);
                Assert(!capWire.Sent.Skip(sentBeforeRetry).Any(p => p.Message is ModFileEndMsg e && e.TransferId == 3 && !e.Ok),
                    "Retry after cancel must succeed within session quota");
                for (int t = 0; t < 20; t++) capHost.ModSharing.PumpUploads(capSessions, capWire, 1200L + t * 50L);
                Assert(capWire.Sent.Any(p => p.Message is ModFileEndMsg e && e.TransferId == 3 && e.Ok),
                    "Retried 5 MB file must complete across multiple ticks");
            }
        }
    }
}
