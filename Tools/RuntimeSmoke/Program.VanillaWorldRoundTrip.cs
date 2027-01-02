using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;

internal static partial class Program
{
    // Call the same controller entry point as the 3D pause menu, with an unbound
    // transport and temporary owner slot. No Steam session, Unity scene or user save.
    private static void VerifyEmbeddedMenuSlotPublication(Assembly plugin, Type save, string root, byte[] original)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type Core(string name) => plugin.GetType("SailwindCoop.WorldServer." + name, true);
        var controllerType = plugin.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
        string world = Path.Combine(root, "embedded-menu-world");
        string path = Path.Combine(root, "embedded-menu-slot.save");
        byte[] backup = new byte[] { 70, 65, 75, 69 };
        File.WriteAllBytes(path, original);
        File.WriteAllBytes(path + ".bak", backup);
        object transport = Activator.CreateInstance(Core("LiteNetLibWorldTransport"), 15, 45000, 0);
        object config = Activator.CreateInstance(Core("ServerConfig"));
        config.GetType().GetField("WorldId").SetValue(config, "embedded-menu-publication");
        var hostType = Core("WorldServerHost");
        using (var host = (IDisposable)Activator.CreateInstance(hostType, world, transport, config))
        {
            object controller = Activator.CreateInstance(controllerType);
            void Set(string field, object value) => controllerType.GetField(field, instance).SetValue(controller, value);
            Guid owner = Guid.NewGuid();
            Set("_host", host);
            Set("_transport", transport);
            Set("_running", true);
            Set("_ownerPlayerId", owner);
            controllerType.GetProperty("SourceSavePath", instance).SetValue(controller, path);
            hostType.GetProperty("EmbeddedOwnerPlayerId", instance).SetValue(host, owner);
            // Do not schedule an unrelated empty-bubble recluster in the synthetic world.
            hostType.GetField("_lastClusterTickMs", instance).SetValue(host, 1000000000L);
            object db = hostType.GetProperty("Database").GetValue(host);
            var add = db.GetType().GetMethod("AddStarterVessel");
            object vessel = add.Invoke(db, new object[] { 101, Activator.CreateInstance(add.GetParameters()[1].ParameterType) });
            FieldInfo sim = vessel.GetType().GetField("SimState");
            sim.SetValue(vessel, Enum.Parse(sim.FieldType, "Simulated"));
            object cp = hostType.GetProperty("Checkpoints").GetValue(host);
            var hook = cp.GetType().GetProperty("BeforeCurrentManifestPublishForTest", instance);
            int writes = 0;
            hook.SetValue(cp, (Action)(() =>
            {
                if (++writes == 2) throw new IOException("injected menu parked checkpoint failure");
            }));
            MethodInfo exit = controllerType.GetMethod("TrySaveAndStopForMainMenu", instance);
            object[] args = { null, true, false, null };
            Assert(!(bool)exit.Invoke(controller, args) && ((string)args[3]).Contains("injected menu parked checkpoint failure") &&
                writes == 2 && (bool)controllerType.GetProperty("IsRunning").GetValue(controller) &&
                sim.GetValue(vessel).ToString() == "Simulated" && File.ReadAllBytes(path).SequenceEqual(original) &&
                File.ReadAllBytes(path + ".bak").SequenceEqual(backup) &&
                Directory.GetFiles(root, "embedded-menu-slot.save.*.tmp").Length == 0,
                "menu failure must preserve the real vanilla slot, backup, live vessel and host: " + args[3]);
            hook.SetValue(cp, null);
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert(!(bool)exit.Invoke(controller, args) && ((string)args[3]).Contains(path) &&
                        (bool)controllerType.GetProperty("IsRunning").GetValue(controller) &&
                        sim.GetValue(vessel).ToString() == "Simulated" && File.ReadAllBytes(path).SequenceEqual(original) &&
                        File.ReadAllBytes(path + ".bak").SequenceEqual(backup) &&
                        Directory.GetFiles(root, "embedded-menu-slot.save.*.tmp").Length == 0,
                        "a locked real slot must keep the menu retryable without publishing or disconnecting: " + args[3]);
                }
            }
            Assert((bool)exit.Invoke(controller, args) && !(bool)controllerType.GetProperty("IsRunning").GetValue(controller) &&
                File.ReadAllBytes(path + ".bak").SequenceEqual(original) &&
                !File.ReadAllBytes(path).SequenceEqual(original), "menu retry did not publish the real slot: " + args[3]);
            using (var stream = File.OpenRead(path))
                Assert(save.IsInstanceOfType(new BinaryFormatter().Deserialize(stream)), "menu published an unreadable vanilla save");
        }
    }

    private static void WithVanillaSaveTypes(Action<Assembly, Type> verify)
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string repo = FindRepoRoot();
        string game = repo != null ? ResolveGameRootDir(repo) :
            typeof(Program).Assembly.GetCustomAttributes(typeof(AssemblyMetadataAttribute), false).Cast<AssemblyMetadataAttribute>()
                .Single(a => a.Key == "GameDir").Value;
        string[] dependencies =
        {
            Path.GetDirectoryName(pluginPath), Path.Combine(game, "Sailwind_Data", "Managed"), Path.Combine(game, "BepInEx", "core"),
        };
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            return dependencies.Select(dir => Path.Combine(dir, name)).Where(File.Exists).Select(Assembly.LoadFrom).FirstOrDefault();
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly plugin = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type save = Assembly.Load("Assembly-CSharp").GetType("SaveContainer", true);
            verify(plugin, save);
        }
        finally { AppDomain.CurrentDomain.AssemblyResolve -= resolver; }
    }

    private static void VerifyQuarantineNativeExportFence(Assembly plugin, object imported, byte[] template, string root)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        Type World(string name) => plugin.GetType("SailwindCoop.WorldServer." + name, true);
        object New(Type type) => Activator.CreateInstance(type, true);
        void Set(object obj, string name, object value) => obj.GetType().GetField(name, all).SetValue(obj, value);
        object Invoke(Type type, string name, object target, params object[] args) => type.GetMethod(name, all).Invoke(target, args);
        var dbType = imported.GetType();
        object db = dbType.GetMethod("CloneSnapshot", all).Invoke(imported, null);
        Type vault = World("AdminQuarantineVault"), ledger = World("AdminSpawnLedger"), item = World("ItemRecord");
        Type flags = World("DurableWorldFeatures");
        object required = Enum.Parse(flags, "AdminWorkbenchV1, AdminQuarantineV1");
        Invoke(dbType, "InitializeDurableCommandWorld", db, required);
        Guid actor = Guid.NewGuid(), run = Guid.NewGuid(), origin = Guid.NewGuid(), missing = Guid.NewGuid();
        var player = Invoke(dbType, "GetOrCreatePlayer", db, actor, "Admin fixture", "", false);
        Set(player, "HasCompletedInitialSpawn", true);
        uint id = (uint)Invoke(dbType, "AllocateItemId", db);
        var sidecars = (Dictionary<string, byte[]>)dbType.GetField("Sidecars").GetValue(db);
        var originReceipt = New(ledger.GetNestedType("Receipt", all));
        Set(originReceipt, "Actor", actor); Set(originReceipt, "RunId", run); Set(originReceipt, "OperationId", origin);
        Set(originReceipt, "Fingerprint", new byte[32]); Set(originReceipt, "Ids", new[]{id});
        sidecars[(string)ledger.GetField("Key", all).GetValue(null)] = (byte[])Invoke(ledger, "Append", null, Invoke(ledger, "Read", null, db), originReceipt);
        var source = New(item); Set(source, "ItemId", id); Set(source, "PrefabIndex", 166);
        Set(source, "OwnerPlayerId", actor); Set(source, "AccessMode", Enum.Parse(World("ItemAccessMode"), "Personal"));
        Set(source, "LastConfirmedKind", Enum.Parse(World("SupportAnchorKind"), "Shore"));
        var plan = New(vault.GetNestedType("Plan", all));
        Set(plan, "Source", source); Set(plan, "Actor", actor); Set(plan, "Origin", origin);
        Set(plan, "World", dbType.GetField("WorldId").GetValue(db)); Set(plan, "Epoch", dbType.GetField("WorldEpoch").GetValue(db));
        var receipt = New(vault.GetNestedType("Receipt", all));
        Set(receipt, "Plan", plan); Set(receipt, "Run", run);
        Set(receipt, "Op", Invoke(plugin.GetType("SailwindCoop.Net.AdminWorkbenchWire", true), "NewOperationId", null, run));
        string key = (string)vault.GetField("Key", all).GetValue(null);
        sidecars[key] = (byte[])Invoke(vault, "Append", null, db, Invoke(vault, "Read", null, db), receipt);
        var items = (System.Collections.IDictionary)dbType.GetField("Items").GetValue(db);
        items[id] = Invoke(vault, "ResultRow", null, plan);
        Invoke(vault, "Validate", null, db);
        Assert((bool)Invoke(vault, "Active", null, db), "valid active quarantine fixture");
        byte[] archived = (byte[])sidecars[key].Clone();
        object reserved = items[id];
        Type pack = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true);

        // Default and absent owner previously used the raw full-world projection instead
        // of OwnerExportView. Both publicly usable export routes must refuse before staging.
        string dir = Path.Combine(root, "vault-native-export");
        Directory.CreateDirectory(dir);
        string existing = Path.Combine(dir, "save");
        File.WriteAllBytes(existing, template);
        string fresh = Path.Combine(dir, "missing-save");
        // A certified LAB cannot escape even if its vault is empty. Force the actual
        // persisted feature marker on a detached fixture; no directory-only hint.
        object lab = dbType.GetMethod("CloneSnapshot", all).Invoke(db, null);
        var labSidecars = (Dictionary<string, byte[]>)dbType.GetField("Sidecars").GetValue(lab);
        labSidecars.Remove(key);
        labSidecars.Remove((string)ledger.GetField("Key", all).GetValue(null));
        ((System.Collections.IDictionary)dbType.GetField("Items").GetValue(lab)).Remove(id);
        var labRequired = World("DedicatedWorldProfile").GetField("RequiredFeatures", all).GetValue(null);
        ulong bits = Convert.ToUInt64(labRequired) | Convert.ToUInt64(Enum.Parse(flags, "AdminLabV1"));
        Invoke(dbType, "InitializeDurableCommandWorld", lab, Enum.ToObject(flags, bits));
        Assert(!(bool)Invoke(vault, "Active", null, lab), "LAB with empty vault fixture");
        foreach (var candidate in new[]{db, lab})
        foreach (var owner in new[]{Guid.Empty, missing, actor})
            foreach (var method in new[]{"ExportDatabaseToSave", "StageDatabaseToSave"})
                foreach (var target in new[]{existing, fresh})
                {
                    bool blocked = false;
                    try
                    {
                        object result = Invoke(pack, method, null, candidate, target, template, owner, true, null);
                        (result as IDisposable)?.Dispose();
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException failure &&
                        (ReferenceEquals(candidate, db) ? failure.Message.Contains("quarantined items") : failure.Message.Contains("Disposable LAB worlds")))
                    { blocked = true; }
                    Assert(blocked, method + " bypassed " + (ReferenceEquals(candidate, db) ? "active quarantine" : "certified LAB") + " for " + owner + " / " + Path.GetFileName(target));
                    Assert(File.ReadAllBytes(existing).SequenceEqual(template) && !File.Exists(fresh) &&
                        Directory.GetFileSystemEntries(dir).SequenceEqual(new[]{existing}), "refused export changed the target or staging/backup files");
                    Assert(sidecars[key].SequenceEqual(archived) && ReferenceEquals(items[id], reserved) &&
                        (bool)Invoke(vault, "Active", null, db), "refused native export changed source vault");
                }
    }

    private static void VerifyVanillaWorldExportRoundTrip(string tempRoot)
    {
        WithVanillaSaveTypes((plugin, save) =>
        {
            FieldInfo modField = save.GetField("modData"), fxField = save.GetField("currencyRates");
            object MakeSave(Dictionary<string, string> data, float[] rates)
            {
                object result = FormatterServices.GetUninitializedObject(save);
                save.GetField("day").SetValue(result, 9);
                save.GetField("gameVersion").SetValue(result, 1);
                save.GetField("time").SetValue(result, 8f);
                modField.SetValue(result, data);
                fxField.SetValue(result, rates);
                return result;
            }
            byte[] Bytes(object container)
            {
                using (var stream = new MemoryStream())
                {
                    new BinaryFormatter().Serialize(stream, container);
                    return stream.ToArray();
                }
            }
            object ReadSave(string path)
            {
                using (var stream = File.OpenRead(path))
                    return new BinaryFormatter().Deserialize(stream);
            }

            const string privateKey = "unknown-mod.\u8239";
            var initialFx = new[] { 1.25f, 2f, 4f, 5f };
            var updatedFx = new[] { 1.5f, 3f, 2f, 4f };
            var data = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [privateKey] = "\u0441\u043E\u0445\u0440\u0430\u043D\u0435\u043D\u043E",
                ["live-wins"] = "stale-source",
                ["disk-wins"] = "stale-source",
                ["null-value"] = null,
                ["SailwindCoop.LiveHostSession"] = "stale-session",
                ["SailwindCoop.DiceJournal"] = "stale-dice",
                ["SEboatSails.1000"] = "stale-clone",
                ["vendor.hung.721"] = "old-hung", ["other.721"] = "opaque",
            };
            const string cells = "com.raddude.climate.PressureCells", systems = "com.raddude.climate.PressureSystems";
            data[cells] = "1|2|3|4|5|6|7|8|9\n";
            data[systems] = "1|2|3\n";
            data[cells + ".private"] = "must never be shared";
            var source = MakeSave(data, initialFx);
            save.GetField("playerCurrency").SetValue(source, new[] { 777, 5, 0, 0 });
            string[] vitalFields = { "food", "water", "sleep", "vitamins", "protein", "alcohol" };
            float[] originalVitals = { 71f, 62f, 84f, 53f, 79f, 0.3f };
            for (int i = 0; i < vitalFields.Length; i++)
                save.GetField(vitalFields[i]).SetValue(source, originalVitals[i]);
            FieldInfo logs = save.GetField("dayLogs");
            Type sheet = logs.FieldType.GetElementType();
            Array originalDayLogs = Array.CreateInstance(sheet, 21);
            originalDayLogs.SetValue(FormatterServices.GetUninitializedObject(sheet), 0);
            logs.SetValue(source, originalDayLogs);
            save.GetField("lastVisitedPort").SetValue(source, 17);

            FieldInfo templateObjects = save.GetField("savedObjects");
            var sourceObjects = (System.Collections.IList)Activator.CreateInstance(templateObjects.FieldType);
            Type nativeEntry = templateObjects.FieldType.GetGenericArguments()[0];
            Type model = plugin.GetType("SailwindCoop.WorldServer.VesselRecord", true);
            Type positionType = model.GetField("RealPos").FieldType;
            Type rotationType = model.GetField("Rot").FieldType;
            object sourcePos = Activator.CreateInstance(positionType, 100f, 12f, -23f);
            object sourceRot = rotationType.GetProperty("identity").GetValue(null);
            object ObjectEntry(int scene, object rig) => Activator.CreateInstance(nativeEntry, sourcePos, sourceRot, sourceRot,
                scene, false, 0f, 0f, 0f, null, null, rig);
            sourceObjects.Add(ObjectEntry(0, null));
            object worldRig = FormatterServices.GetUninitializedObject(nativeEntry.GetField("customization").FieldType);
            sourceObjects.Add(ObjectEntry(20, worldRig));
            templateObjects.SetValue(source, sourceObjects);
            FieldInfo missionField = save.GetField("savedMissions");
            Type missionType = missionField.FieldType.GetElementType();
            Array originalJournal = Array.CreateInstance(missionType, 5);
            originalJournal.SetValue(Activator.CreateInstance(missionType, 2, 0, 1, 5, 6, 250, 0.1f, 20f, 1, 17), 2);
            missionField.SetValue(source, originalJournal);
            FieldInfo stockField = save.GetField("marketsSupply");
            stockField.SetValue(source, new[] { new[] { 1f, 2f }, new[] { 7f } });
            FieldInfo prefabs = save.GetField("savedPrefabs");
            var nativeBelt = (System.Collections.IList)Activator.CreateInstance(prefabs.FieldType);
            Type prefab = prefabs.FieldType.GetGenericArguments()[0];
            object item = FormatterServices.GetUninitializedObject(prefab);
            prefab.GetField("instanceId").SetValue(item, 721);
            prefab.GetField("prefabIndex").SetValue(item, 5);
            prefab.GetField("inventorySlot").SetValue(item, 1);
            prefab.GetField("itemMissionIndex").SetValue(item, 2);
            prefab.GetField("daysInStorage").SetValue(item, 6);
            nativeBelt.Add(item);
            prefabs.SetValue(source, nativeBelt);
            byte[] bytes = Bytes(source);
            VerifyEmbeddedMenuSlotPublication(plugin, save, tempRoot, bytes);
            VerifyRawSaveParity(plugin, bytes, tempRoot, "synthetic");
            VerifyMooredSaveImport(plugin, save, tempRoot, Bytes);
            var importer = plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true)
                .GetMethod("TryImportToDatabase");
            var import = new object[] { bytes, "roundtrip", null, null, null };
            Assert((bool)importer.Invoke(null, import), "Headless NRBF import failed for a synthetic save");
            VerifyQuarantineNativeExportFence(plugin, import[2], bytes, tempRoot);
            Type db = import[2].GetType();
            var exportState = plugin.GetType("SailwindCoop.WorldServer.VanillaExportState", true);
            var read = exportState.GetMethod("ReadModData", BindingFlags.Static | BindingFlags.NonPublic);
            var headlessData = (Dictionary<string, string>)read.Invoke(null, new[] { import[2] });
            Assert(headlessData.Count == data.Count && headlessData[privateKey] == data[privateKey] &&
                headlessData["null-value"] == null, "Headless NRBF import lost the dictionary");
            object parsed = import[3];
            var parsedJournal = (System.Collections.IList)parsed.GetType().GetField("SavedMissions").GetValue(parsed);
            Assert(parsedJournal.Count == 1, "Headless NRBF import did not stage the native mission");
            var headlessItems = (System.Collections.IDictionary)db.GetField("Items").GetValue(import[2]);
            object stagedBelt = headlessItems[721u];
            Assert(stagedBelt != null && (Guid)stagedBelt.GetType().GetField("HolderPlayerId").GetValue(stagedBelt) == Guid.Empty,
                "Headless import did not keep the belt private pending the designated owner");

            string worldDir = Path.Combine(tempRoot, "embedded-fx-moddata");
            Guid player = Guid.Parse("81319b08-165f-4ecf-8f0f-410494e5ed77");
            Type pack = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true);
            var publish = pack.GetMethod("PublishNewWorldPack", BindingFlags.Static | BindingFlags.NonPublic);
            string preferred = Path.Combine(tempRoot, "WorldServerPack");
            string first = (string)publish.Invoke(null, new object[] { bytes, preferred, "Fresh Export", (Func<bool>)(() => true) });
            Assert(first == preferred, "First pack should use the preferred available destination");
            string oldMarker = Path.Combine(first, "owner-notes.txt");
            File.WriteAllText(oldMarker, "Leave earlier exports alone");
            byte[] oldTemplate = File.ReadAllBytes(Path.Combine(first, "template.save"));
            byte[] oldManifest = File.ReadAllBytes(Path.Combine(first, "current.manifest"));
            string second = (string)publish.Invoke(null, new object[] { bytes, preferred, "Fresh Export", (Func<bool>)(() => true) });
            bool refused = false;
            try
            {
                pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null, new[] { source, bytes, first, "Do not replace", (object)player });
            }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException)
            {
                refused = true;
            }
            Assert(refused, "Direct export into an existing checkpoint must fail before modifying the pack");
            Assert(first != second && Path.GetDirectoryName(second) == tempRoot &&
                   oldTemplate.SequenceEqual(File.ReadAllBytes(Path.Combine(first, "template.save"))) &&
                   oldManifest.SequenceEqual(File.ReadAllBytes(Path.Combine(first, "current.manifest"))) &&
                   File.Exists(oldMarker) && !File.Exists(Path.Combine(second, "owner-notes.txt")) &&
                   !File.Exists(Path.Combine(second, "previous.manifest")),
                "Repeated F8 export must leave the previous pack untouched and outside the fresh package");
            Type readerType = plugin.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
            object ReadPack(string path)
            {
                var outArgs = new object[] { path, null, null, null };
                Assert((bool)readerType.GetMethod("TryLoadLatestValidReadOnly").Invoke(null, outArgs), "Exported pack is not standalone");
                return outArgs[1];
            }
            object firstState = ReadPack(first), secondState = ReadPack(second);
            foreach (object verifiedPack in new[] { firstState, secondState })
                Assert(Convert.ToUInt16(db.GetProperty("RequiredDurableFeatures").GetValue(verifiedPack)) == 3056,
                    "Fresh trusted F8 export must be playable in the same profile as a new Dedicated world");
            Assert((string)db.GetField("WorldId").GetValue(firstState) != (string)db.GetField("WorldId").GetValue(secondState) &&
                   (ulong)db.GetField("WorldEpoch").GetValue(firstState) == 1UL &&
                   (ulong)db.GetField("WorldEpoch").GetValue(secondState) == 1UL,
                "Distinct packages must have distinct world IDs and their own initial epoch");
            // Exercise the same export converter used by F8 with the approved live
            // inventory handoff. A real custom slot must survive generation one.
            var groupType = plugin.GetType("SailwindCoop.Net.ClientPrefabGroup", true);
            var capabilityType = plugin.GetType("SailwindCoop.Net.ModCapabilityEntry", true);
            object modGroup = Activator.CreateInstance(groupType), modCapability = Activator.CreateInstance(capabilityType);
            groupType.GetField("OwnerGuid").SetValue(modGroup, "example.worldpack.radio");
            groupType.GetField("OwnerName").SetValue(modGroup, "Radio");
            groupType.GetField("SampleItemName").SetValue(modGroup, "Radio");
            groupType.GetField("CatalogDigest").SetValue(modGroup, 123UL);
            groupType.GetField("PrefabIndices").SetValue(modGroup, new ushort[] { 43052 });
            capabilityType.GetField("Guid").SetValue(modCapability, "example.worldpack.radio");
            capabilityType.GetField("Version").SetValue(modCapability, "1.0");
            var liveGroups = Array.CreateInstance(groupType, 1);
            liveGroups.SetValue(modGroup, 0);
            var liveCaps = Array.CreateInstance(capabilityType, 1);
            liveCaps.SetValue(modCapability, 0);
            prefab.GetField("prefabIndex").SetValue(item, 43052);
            byte[] moddedBytes = Bytes(source);
            prefab.GetField("prefabIndex").SetValue(item, 5);
            var publishLive = pack.GetMethod("PublishVerifiedLiveWorldPack", BindingFlags.Static | BindingFlags.NonPublic);
            string moddedDestination = Path.Combine(tempRoot, "ApprovedModdedPack");
            string moddedPack = (string)publishLive.Invoke(null, new object[] { moddedBytes, moddedDestination, "Modded Export",
                (Func<bool>)(() => true), liveGroups, liveCaps, Array.Empty<string>() });
            var moddedState = ReadPack(moddedPack);
            var moddedItems = (System.Collections.IDictionary)db.GetField("Items").GetValue(moddedState);
            var preserved = moddedItems[721u];
            Assert(preserved != null && (int)preserved.GetType().GetField("PrefabIndex").GetValue(preserved) == 43052 &&
                File.ReadAllText(Path.Combine(moddedPack, "server.config.json")).Contains("example.worldpack.radio@1.0") &&
                ((System.Collections.IDictionary)db.GetField("Sidecars").GetValue(moddedState)).Contains("world:allowed_prefabs:v1"),
                "modded F8 export must keep the original item and the approved mapping");
            string absentDestination = Path.Combine(tempRoot, "MissingModdedPack");
            bool missingOwnerRejected = false;
            try
            {
                publishLive.Invoke(null, new object[] { moddedBytes, absentDestination, "Missing Owner",
                    (Func<bool>)(() => true), liveGroups, Array.CreateInstance(capabilityType, 0), Array.Empty<string>() });
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { missingOwnerRejected = true; }
            Assert(missingOwnerRejected && !Directory.Exists(absentDestination), "missing owner must refuse before publishing");
            // Mods may register native item maps under a different GUID than
            // their loaded BepInEx component. Preserve the proven API identity.
            const string apiOwner = "example.worldpack.radio.api";
            const string pluginOwner = "example.worldpack.radio.plugin";
            const string mapSpec = apiOwner + "@native-map-v1:0000cafe:2.1";
            groupType.GetField("OwnerGuid").SetValue(modGroup, apiOwner);
            capabilityType.GetField("Guid").SetValue(modCapability, pluginOwner);
            string qualifiedDestination = Path.Combine(tempRoot, "QualifiedNativePack");
            var qualifiedPack = (string)publishLive.Invoke(null, new object[] { moddedBytes, qualifiedDestination, "Native Map",
                (Func<bool>)(() => true), liveGroups, liveCaps, new[] { mapSpec } });
            var qualifiedState = ReadPack(qualifiedPack);
            string qualifiedConfig = Path.Combine(qualifiedPack, "server.config.json");
            var config = plugin.GetType("SailwindCoop.WorldServer.ServerConfig", true);
            var configArgs = new object[] { qualifiedConfig, null, null };
            Assert((bool)config.GetMethod("TryLoadReadOnlyFromFile", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, configArgs), "qualified exported configuration reopens");
            var requirements = (List<string>)config.GetField("RequiredModGuids").GetValue(configArgs[1]);
            Assert(requirements.Contains(mapSpec) && !requirements.Any(r => r.StartsWith(pluginOwner + "@", StringComparison.Ordinal)),
                "native-map requirement must retain API GUID, fingerprint and registered version");
            var qualifiedItems = (System.Collections.IDictionary)db.GetField("Items").GetValue(qualifiedState);
            var qualifiedItem = qualifiedItems[721u];
            var authorityType = plugin.GetType("SailwindCoop.WorldServer.WorldPrefabAuthority", true);
            const BindingFlags authorityMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var authority = Activator.CreateInstance(authorityType, authorityMembers, null,
                new object[] { qualifiedState, configArgs[1], null, null, null, null }, null);
            Assert(qualifiedItem != null && (int)qualifiedItem.GetType().GetField("PrefabIndex").GetValue(qualifiedItem) == 43052 &&
                (bool)authorityType.GetProperty("IsCatalogComplete", authorityMembers).GetValue(authority) &&
                (bool)authorityType.GetMethod("IsAllowed", authorityMembers).Invoke(authority, new object[] { 43052 }),
                "cold catalog reopen retains the modded item and its proven mapping");
            // ModRegistrationSpec permits an empty version. The nonzero native
            // fingerprint remains the exact proof for a versionless API owner.
            string versionlessMapSpec = apiOwner + "@native-map-v1:0000cafe:";
            string versionlessPack = (string)publishLive.Invoke(null, new object[] { moddedBytes, Path.Combine(tempRoot, "VersionlessNativePack"),
                "Versionless Map", (Func<bool>)(() => true), liveGroups, liveCaps, new[] { versionlessMapSpec } });
            var versionlessState = ReadPack(versionlessPack);
            configArgs = new object[] { Path.Combine(versionlessPack, "server.config.json"), null, null };
            Assert((bool)config.GetMethod("TryLoadReadOnlyFromFile", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, configArgs) && ((List<string>)config.GetField("RequiredModGuids").GetValue(configArgs[1])).Contains(versionlessMapSpec),
                "optional API version is kept exactly in the qualified requirement");
            var versionlessAuthority = Activator.CreateInstance(authorityType, authorityMembers, null,
                new object[] { versionlessState, configArgs[1], null, null, null, null }, null);
            Assert((bool)authorityType.GetProperty("IsCatalogComplete", authorityMembers).GetValue(versionlessAuthority) &&
                (bool)authorityType.GetMethod("IsAllowed", authorityMembers).Invoke(versionlessAuthority, new object[] { 43052 }),
                "cold catalog reopen still proves a versionless API native mapping");
            string racedDestination = Path.Combine(tempRoot, "GuardedWorldServerPack");
            int promotionChecks = 0;
            bool approveFirstThenRefuseRetry()
            {
                promotionChecks++;
                if (promotionChecks != 1) return false;
                Assert(Directory.GetDirectories(tempRoot, ".GuardedWorldServerPack-staging-*").Length == 1,
                    "Approval must see a real verified stage before trying the first promote");
                Directory.CreateDirectory(racedDestination);
                File.WriteAllText(Path.Combine(racedDestination, "external.txt"), "Do not touch");
                return true; // Simulate another exporter winning the preferred destination just before Move.
            }
            bool staleRefused = false;
            try
            {
                publish.Invoke(null, new object[] { bytes, racedDestination, "Stale Export", (Func<bool>)approveFirstThenRefuseRetry });
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { staleRefused = true; }
            Assert(staleRefused && promotionChecks == 2 &&
                   Directory.GetDirectories(tempRoot, "GuardedWorldServerPack-*").Length == 0 &&
                   Directory.GetDirectories(tempRoot, ".GuardedWorldServerPack-staging-*").Length == 0 &&
                   File.ReadAllText(Path.Combine(racedDestination, "external.txt")) == "Do not touch" &&
                   !File.Exists(Path.Combine(racedDestination, "current.manifest")),
                "A refused retry must not publish the validated stage or touch the competing destination");
            var pending = (System.Collections.IDictionary)db.GetField("Sidecars").GetValue(secondState);
            var pendingBelt = (System.Collections.IDictionary)db.GetField("Items").GetValue(secondState);
            Assert(pending.Contains("vanilla_owner") && pendingBelt.Contains(721u) &&
                   !((System.Collections.IDictionary)db.GetField("Players").GetValue(secondState)).Contains(player) &&
                   ((int[])db.GetField("ImportedPlayerCurrency").GetValue(secondState)).All(r => r == 0) &&
                   ((int[])db.GetField("ImportedPlayerReputation").GetValue(secondState)).All(r => r == 0) &&
                   (bool)db.GetField("ImportedCurrencyClaimed").GetValue(secondState) &&
                   !sourcePos.Equals(db.GetField("DefaultSpawnPos").GetValue(secondState)),
                "A UUID-free F8 export must not share the owner's balance, reputation or exact spawn position");
            var authoredVessels = (System.Collections.IDictionary)db.GetField("Vessels").GetValue(secondState);
            foreach (object v in authoredVessels.Values)
                Assert((Guid)model.GetField("OwnerCrewId").GetValue(v) != Guid.Empty &&
                    (bool)model.GetField("PrivateControls").GetValue(v), "Imported vessels must await the designated owner");
            pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null, new[] { source, bytes, worldDir, "Roundtrip", (object)player });
            string template = Path.Combine(worldDir, "template.save");
            object neutral = ReadSave(template);
            var initialPressure = (Dictionary<string, string>)modField.GetValue(neutral);
            Assert(initialPressure.TryGetValue(cells, out string firstCell) && firstCell == data[cells] &&
                initialPressure[systems] == data[systems] && !initialPressure.ContainsKey(cells + ".private"),
                "C08: native Climate must see exact pressure fields before first Playing, never namespace lookalikes");
            Assert(!((Dictionary<string, string>)modField.GetValue(neutral)).ContainsKey(privateKey),
                "Guest template exposes unknown imported mod data");
            Assert(vitalFields.Select(f => (float)save.GetField(f).GetValue(neutral))
                    .SequenceEqual(new[] { 100f, 100f, 100f, 100f, 100f, 0f }) &&
                ((Array)logs.GetValue(neutral)).Length == 21 && ((Array)logs.GetValue(neutral)).GetValue(0) == null &&
                ((System.Collections.IList)templateObjects.GetValue(neutral)).Cast<object>()
                    .Select(x => (int)nativeEntry.GetField("sceneIndex").GetValue(x)).SequenceEqual(new[] { 20 }) &&
                (int)save.GetField("lastVisitedPort").GetValue(neutral) == -1 &&
                (int)save.GetField("day").GetValue(neutral) == 9 && (float)save.GetField("time").GetValue(neutral) == 8f,
                "Guest template must remove the source profile and preserve the world clock and non-player scene baseline");
            Type checkpoint = plugin.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
            object loaded;
            using (var reader = (IDisposable)Activator.CreateInstance(checkpoint, worldDir))
            {
                var load = new object[3];
                Assert((bool)checkpoint.GetMethod("TryLoadLatestValid").Invoke(reader, load), "Embedded checkpoint failed to reopen");
                loaded = load[0];
            }
            // A real native round-trip from the stored imported slot after a day
            // change without Climate installed, including a checkpoint reopen.
            object dormant = db.GetMethod("CloneSnapshot").Invoke(loaded, null);
            int formerDay=(int)db.GetField("GameDay").GetValue(dormant);
            var compatType=plugin.GetType("SailwindCoop.WorldServer.ServerModCompatCoordinator",true);
            var cfgType=plugin.GetType("SailwindCoop.WorldServer.ServerConfig",true);
            object dormantCompat=Activator.CreateInstance(compatType,dormant,Activator.CreateInstance(cfgType));
            db.GetField("GameDay").SetValue(dormant,formerDay+1);
            compatType.GetMethod("OnClimateCalendarChanged",BindingFlags.Instance|BindingFlags.NonPublic)
                .Invoke(dormantCompat,new object[]{formerDay});
            using(var reader=(IDisposable)Activator.CreateInstance(checkpoint,worldDir))
            {
                checkpoint.GetMethod("AcquireWorldLock").Invoke(reader,null);
                var write=checkpoint.GetMethod("WriteCheckpoint");
                var receipts=Array.CreateInstance(plugin.GetType("SailwindCoop.WorldServer.OperationReceiptRecord",true),0);
                write.Invoke(reader,new object[]{dormant,receipts});
                var load=new object[3];
                Assert((bool)checkpoint.GetMethod("TryLoadLatestValid").Invoke(reader,load),"PM02 checkpoint must reopen");
                dormant=load[0];
            }
            string dormantPath=Path.Combine(tempRoot,"pm02-dormant.save");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null,new[]{dormant,dormantPath,File.ReadAllBytes(template),(object)player,false,null});
            var dormantData=(Dictionary<string,string>)modField.GetValue(ReadSave(dormantPath));
            Assert(dormantData[cells]==data[cells] && dormantData[systems]==data[systems] &&
                dormantData[privateKey]==data[privateKey] && dormantData[cells+".private"]==data[cells+".private"],
                "PM02: inactive Climate fields and opaque values survive the exact native round-trip");
            FieldInfo currency = db.GetField("CurrencyRates");
            object fx = currency.GetValue(loaded);
            FieldInfo rates = fx.GetType().GetField("Rates");
            Assert(((double[])rates.GetValue(fx)).SequenceEqual(initialFx.Select(f => (double)f)), "Embedded import lost FX rates");
            rates.SetValue(fx, updatedFx.Select(f => (double)f).ToArray());

            string vanilla = Path.Combine(tempRoot, "fx-moddata-roundtrip.save");
            string legacyFxPath = Path.Combine(tempRoot, "fx-legacy-default.save");
            object legacyDb = db.GetMethod("CreateDefault").Invoke(null, new object[] { "legacy-fx-default" });
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { legacyDb, legacyFxPath, bytes, (object)player, false, null });
            Assert(((float[])fxField.GetValue(ReadSave(legacyFxPath))).SequenceEqual(initialFx),
                "A pre-provenance day-one default must not replace the original legacy template rates");

            string sourcedDefaultPath = Path.Combine(tempRoot, "fx-imported-default.save");
            var authoredDefaultFx = new[] { 1f, 0.25f, 0.5f, 2f };
            object dayOneVanilla = MakeSave(data, authoredDefaultFx);
            save.GetField("day").SetValue(dayOneVanilla, 1);
            var defaultImport = new object[] { Bytes(dayOneVanilla), "explicit-default-fx", null, null, null };
            Assert((bool)importer.Invoke(null, defaultImport), "Explicit default rate import failed");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { defaultImport[2], sourcedDefaultPath, bytes, (object)player, false, null });
            Assert(((float[])fxField.GetValue(ReadSave(sourcedDefaultPath))).SequenceEqual(authoredDefaultFx),
                "Deliberately imported day-one default rates must still be authoritative");
            string legacy = Path.Combine(tempRoot, "fx-moddata-legacy-template.save");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { loaded, legacy, bytes, (object)player, false, null });
            var legacyData = (Dictionary<string, string>)modField.GetValue(ReadSave(legacy));
            Assert(!legacyData.ContainsKey("SailwindCoop.LiveHostSession") && legacyData[privateKey] == data[privateKey],
                "Legacy raw templates must drop the stale live-host identity on export");

            string offline = Path.Combine(tempRoot, "fx-moddata-offline-roundtrip.save");
            bool directExportRefused = false;
            try { pack.GetMethod("ExportWorldDirectoryToSave").Invoke(null, new object[] { worldDir, offline }); }
            catch (TargetInvocationException ex) when (ex.InnerException is NotSupportedException)
            { directExportRefused = true; }
            Assert(directExportRefused && !File.Exists(offline),
                "Direct export must not mutate the source or guess the recipient's private state");
            File.WriteAllBytes(vanilla, Bytes(MakeSave(new Dictionary<string, string>
            {
                ["disk-wins"] = "disk", ["live-wins"] = "disk",
            }, initialFx)));

            // The old neutral template may contain original public geometry. Cold
            // rejoin must never reload it; the server's current baseline owns it.
            const BindingFlags allCompat = BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            var hammockAdapter=plugin.GetType("SailwindCoop.Sync.HangingHammocksCompat",true);
            var adapterReady=hammockAdapter.GetField("_adapterReady",allCompat);
            var adapterPrefix=hammockAdapter.GetField("_keyPrefix",allCompat);
            var beforeReady=adapterReady.GetValue(null); var beforePrefix=adapterPrefix.GetValue(null);
            try
            {
                adapterReady.SetValue(null,true); adapterPrefix.SetValue(null,"vendor.hung.");
                // A new imported hung geometry is seeded server-side, never in the immutable template.
                // A real pre-HAM1 checkpoint stored only SMC1 item details. Exercise the
                // final native save writer, not a second hand-written projection.
                object oldDb=db.GetMethod("CreateDefault").Invoke(null,new object[]{"legacy-hammock"});
                var itemType=plugin.GetType("SailwindCoop.WorldServer.ItemRecord",true);
                var oldItems=(System.Collections.IDictionary)db.GetField("Items").GetValue(oldDb);
                var oldData=new Dictionary<string,string>{{"vendor.hung.117","stale-original"},
                    {"vendor.hung.118","other-prefab-original"},{"vendor.hung.119","absent-original"},{"other.117","opaque"}};
                var oldSource=MakeSave(oldData,initialFx);
                var oldPrefabs=(System.Collections.IList)Activator.CreateInstance(prefabs.FieldType);
                foreach(int id in new[]{117,118,119})
                {
                    var current=Activator.CreateInstance(itemType);
                    itemType.GetField("ItemId").SetValue(current,(uint)id);
                    itemType.GetField("PrefabIndex").SetValue(current,100);
                    oldItems[(uint)id]=current;
                    var native=FormatterServices.GetUninitializedObject(prefab);
                    prefab.GetField("instanceId").SetValue(native,id);
                    prefab.GetField("prefabIndex").SetValue(native,id==118 ? 99 : 100);
                    prefab.GetField("inventorySlot").SetValue(native,-1);
                    oldPrefabs.Add(native);
                }
                prefabs.SetValue(oldSource,oldPrefabs);
                var sidecars=(Dictionary<string,byte[]>)db.GetField("Sidecars").GetValue(oldDb);
                using(var oldStream=new MemoryStream())
                using(var oldWriter=new BinaryWriter(oldStream))
                {
                    oldWriter.Write(0x534D4331u); oldWriter.Write(2);
                    foreach(uint id in new uint[]{117,118})
                    { oldWriter.Write(id); oldWriter.Write("accepted-legacy-geometry"); oldWriter.Write((byte)0); }
                    sidecars["compat:itemdetails"]=oldStream.ToArray();
                }
                byte[] originalWorld=Bytes(oldSource);
                string actualPath=Path.Combine(tempRoot,"pm03-legacy-native.save");
                pack.GetMethod("ExportDatabaseToSave").Invoke(null,new object[]{oldDb,actualPath,originalWorld,Guid.Empty,false,null});
                var written=(Dictionary<string,string>)modField.GetValue(ReadSave(actualPath));
                Assert(written["vendor.hung.117"]=="accepted-legacy-geometry" &&
                    written["vendor.hung.118"]=="other-prefab-original" && written["vendor.hung.119"]=="absent-original" &&
                    written["other.117"]=="opaque","PM03: real native export must adopt exact old geometry only, not a reused template ID or unknown key");
                // A different independently preserved native slot vetoes the same ID
                // even if the historical template and generated output now agree.
                prefab.GetField("prefabIndex").SetValue(oldPrefabs[0],101);
                File.WriteAllBytes(actualPath,Bytes(oldSource));
                pack.GetMethod("ExportDatabaseToSave").Invoke(null,new object[]{oldDb,actualPath,originalWorld,Guid.NewGuid(),false,null});
                var conflict=(Dictionary<string,string>)modField.GetValue(ReadSave(actualPath));
                Assert(conflict["vendor.hung.117"]=="stale-original","PM03: conflicting disk identity vetoes the legacy update");

                var oldCoordinator=plugin.GetType("SailwindCoop.WorldServer.ServerModCompatCoordinator",true);
                var oldConfig=Activator.CreateInstance(plugin.GetType("SailwindCoop.WorldServer.ServerConfig",true));
                var oldCompat=Activator.CreateInstance(oldCoordinator,oldDb,oldConfig);
                foreach(uint id in new uint[]{117,118})
                {
                    var doomed=oldItems[id];
                    var placement=doomed.GetType().GetField("Placement");
                    placement.SetValue(doomed,Enum.Parse(placement.FieldType,"Tombstone"));
                    oldCoordinator.GetMethod("RemoveCompatItemDetails",allCompat).Invoke(oldCompat,new object[]{id});
                }
                oldDb=db.GetMethod("CloneSnapshot").Invoke(oldDb,null);
                File.WriteAllBytes(actualPath,Bytes(oldSource));
                pack.GetMethod("ExportDatabaseToSave").Invoke(null,new object[]{oldDb,actualPath,originalWorld,Guid.NewGuid(),false,null});
                var conflictingDespawn=(Dictionary<string,string>)modField.GetValue(ReadSave(actualPath));
                Assert(conflictingDespawn.TryGetValue("vendor.hung.118",out string otherPrefab) && otherPrefab=="other-prefab-original" &&
                    conflictingDespawn.TryGetValue("vendor.hung.117",out string otherDisk) && otherDisk=="stale-original",
                    "PM03: canonical despawn must not erase a conflicting original template or disk prefab");
                // Remove the disk contradiction for the matching native identity only.
                prefab.GetField("prefabIndex").SetValue(oldPrefabs[0],100);
                File.WriteAllBytes(actualPath,Bytes(oldSource));
                pack.GetMethod("ExportDatabaseToSave").Invoke(null,new object[]{oldDb,actualPath,originalWorld,Guid.NewGuid(),false,null});
                var matchingDespawn=(Dictionary<string,string>)modField.GetValue(ReadSave(actualPath));
                Assert(!matchingDespawn.ContainsKey("vendor.hung.117") && matchingDespawn["vendor.hung.118"]=="other-prefab-original",
                    "PM03: exact observed despawn must still publish the explicit erasure");
                // Once the last old row disappears, HAM2 still needs the source identity.
                ((Dictionary<string,byte[]>)db.GetField("Sidecars").GetValue(oldDb)).Remove("compat:itemdetails");
                File.WriteAllBytes(actualPath,Bytes(oldSource));
                pack.GetMethod("ExportDatabaseToSave").Invoke(null,new object[]{oldDb,actualPath,originalWorld,Guid.NewGuid(),false,null});
                var ham2Only=(Dictionary<string,string>)modField.GetValue(ReadSave(actualPath));
                Assert(!ham2Only.ContainsKey("vendor.hung.117") && ham2Only["vendor.hung.118"]=="other-prefab-original",
                    "PM03: HAM2 without SMC1 must retain the source identity veto");
                var templateBuilder=pack.GetMethod("BuildNeutralTemplateBytes",allCompat);
                // Simulate the former world-space item row in a cached old template; the authoritative bootstrap now puts it in belt slot 1.
                prefab.GetField("inventorySlot").SetValue(item,-1);
                byte[] staleTemplate;
                try { staleTemplate=Bytes(source); } finally { prefab.GetField("inventorySlot").SetValue(item,1); }
                var pristine=(byte[])templateBuilder.Invoke(null,new object[]{staleTemplate,source,false});
                using(var pristineStream=new MemoryStream(pristine))
                {
                    var pristineSave=new BinaryFormatter().Deserialize(pristineStream);
                    Assert(!((Dictionary<string,string>)modField.GetValue(pristineSave)).ContainsKey("vendor.hung.721"),"C09: new template does not embed historical managed geometry");
                }
                var raw=(byte[])db.GetMethod("BuildJoinBootstrapRaw").Invoke(loaded,new object[]{player,1L,false});
                var decoded=plugin.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec",true).GetMethod("Decode").Invoke(null,new object[]{raw});
                // Old world row still carries its hung key, plus unrelated opaque data.
                var synth=plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer",true);
                var cold=synth.GetMethods(allCompat).Single(x=>x.Name=="SynthesizeSaveContainer" && x.GetParameters().Length==2).Invoke(null,new object[]{staleTemplate,decoded});
                var beltRow=((System.Collections.IList)prefabs.GetValue(cold)).Cast<object>().Single(x=>(int)prefab.GetField("instanceId").GetValue(x)==721);
                Assert((int)prefab.GetField("inventorySlot").GetValue(beltRow)==1,"old world row reconstructed as current owner belt");
                var coldData=(Dictionary<string,string>)modField.GetValue(cold);
                Assert(!coldData.ContainsKey("vendor.hung.721") && coldData["other.721"]=="opaque",
                    "C09: rejoining belt/container must not resurrect stale native template state");
            }
            finally { adapterReady.SetValue(null,beforeReady);adapterPrefix.SetValue(null,beforePrefix); }
            var ledger = plugin.GetType("SailwindCoop.WorldServer.HammockSaveLedger",true);
            ledger.GetMethod("CaptureNativePrefix",allCompat).Invoke(null,new object[]{loaded,"vendor.hung."});
            var coordinator = plugin.GetType("SailwindCoop.WorldServer.ServerModCompatCoordinator",true);
            var compatConfig = Activator.CreateInstance(plugin.GetType("SailwindCoop.WorldServer.ServerConfig",true));
            var compat = Activator.CreateInstance(coordinator,loaded,compatConfig);
            var detail = Activator.CreateInstance(plugin.GetType("SailwindCoop.Net.ItemDetails",true));
            detail.GetType().GetField("Hammock").SetValue(detail,"");
            coordinator.GetMethod("RecordCompatItemDetails",allCompat).Invoke(compat,new object[]{721u,detail});
            loaded = db.GetMethod("CloneSnapshot").Invoke(loaded,null);
            // Old native disk source + no live overlay after coordinator/session restart.
            string stoppedPath = Path.Combine(tempRoot,"hammock-restart-native.save");
            File.WriteAllBytes(stoppedPath,bytes);
            pack.GetMethod("ExportDatabaseToSave").Invoke(null,new[]{loaded,stoppedPath,File.ReadAllBytes(template),(object)player,false,null});
            var resumed = (Dictionary<string,string>)modField.GetValue(ReadSave(stoppedPath));
            Assert(!resumed.ContainsKey("vendor.hung.721") && resumed["other.721"]=="opaque","C09: actual null-overlay native writeback after restart retains exact erasure");
            Type overlay = plugin.GetType("SailwindCoop.Sync.LiveSceneExportOverlay", true);
            object live = Activator.CreateInstance(overlay);
            overlay.GetField("ModData").SetValue(live, new Dictionary<string, string> { ["live-wins"] = "live", [cells] = "stale-live-native", [systems] = "stale-live-native" });
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { loaded, vanilla, File.ReadAllBytes(template), (object)player, false, live });
            object exported = ReadSave(vanilla);
            var output = (Dictionary<string, string>)modField.GetValue(exported);
            Assert(output[cells].Trim() == data[cells].Trim() && output[systems].Trim() == data[systems].Trim(), "C08: native pressure survives writeback");
            Assert(output[privateKey] == data[privateKey] && output["disk-wins"] == "disk" &&
                output["live-wins"] == "live" && output["null-value"] == null &&
                !output.ContainsKey("SailwindCoop.LiveHostSession") && !output.ContainsKey("SEboatSails.1000") &&
                output["SailwindCoop.DiceJournal"] != "stale-dice", "Restore precedence or session-key filtering failed");
            Assert(((float[])fxField.GetValue(exported)).SequenceEqual(updatedFx), "Export did not use authoritative FX rates");
            Assert(vitalFields.Select(f => (float)save.GetField(f).GetValue(exported)).SequenceEqual(originalVitals) &&
                ((System.Collections.IList)templateObjects.GetValue(exported)).Cast<object>()
                    .Any(x => (int)nativeEntry.GetField("sceneIndex").GetValue(x) == 0),
                "Owner export must restore profile condition and a valid fresh scene-0 record");
            var saved = ((System.Collections.IList)prefabs.GetValue(exported)).Cast<object>()
                .Single(x => (int)prefab.GetField("instanceId").GetValue(x) == 721);
            Assert((int)prefab.GetField("inventorySlot").GetValue(saved) == 1 &&
                   !(bool)prefab.GetField("isSold").GetValue(saved) &&
                   (int)prefab.GetField("daysInStorage").GetValue(saved) == 6 &&
                   (int)prefab.GetField("itemMissionIndex").GetValue(saved) == 2 &&
                   (int)missionType.GetField("goodCount").GetValue(((Array)missionField.GetValue(exported)).GetValue(2)) == 6,
                "Roundtrip did not retain the belt slot, sold/storage fields and active mission");

            // The identical mission may have reused this belt crate's old slot. Native
            // saves have no freight generation: detach its label, not its identity or pose.
            var fence = plugin.GetType("SailwindCoop.WorldServer.LegacyMissionCargoFence", true);
            fence.GetMethod("Record", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { loaded, new uint[] { 721 } });
            string detachedPath = Path.Combine(tempRoot, "retired-freight.save");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { loaded, detachedPath, File.ReadAllBytes(template), (object)player, false, live });
            var detachedSave = ReadSave(detachedPath);
            var detached = ((System.Collections.IList)prefabs.GetValue(detachedSave)).Cast<object>()
                .Single(x => (int)prefab.GetField("instanceId").GetValue(x) == 721);
            Assert((int)prefab.GetField("itemMissionIndex").GetValue(detached) == -1 &&
                   (int)prefab.GetField("inventorySlot").GetValue(detached) == 1 &&
                   prefab.GetField("position").GetValue(detached).Equals(prefab.GetField("position").GetValue(saved)) &&
                   (int)missionType.GetField("goodCount").GetValue(((Array)missionField.GetValue(detachedSave)).GetValue(2)) == 6,
                "A full owner export must preserve the crate, belt position and new journal without rebinding retired freight");

            Type marketType = plugin.GetType("SailwindCoop.Net.EconomyStateMsg", true);
            Type portType = plugin.GetType("SailwindCoop.Net.MarketPort", true);
            object snapshot = Activator.CreateInstance(marketType);
            marketType.GetField("VanillaStock").SetValue(snapshot, true);
            marketType.GetField("HasFx").SetValue(snapshot, true);
            marketType.GetField("FxDay").SetValue(snapshot, 10);
            var marketFx = new[] { 3d, 6d, 1d, 2d };
            marketType.GetField("Rates").SetValue(snapshot, marketFx);
            object port = Activator.CreateInstance(portType);
            portType.GetField("Port").SetValue(port, (short)0);
            portType.GetField("Supply").SetValue(port, new[] { 2.5f, 6f });
            Array ports = Array.CreateInstance(portType, 1);
            ports.SetValue(port, 0);
            marketType.GetField("Ports").SetValue(snapshot, ports);
            var wire = new LiteNetLib.Utils.NetDataWriter();
            marketType.GetMethod("WriteState", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(snapshot, new object[] { wire });
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x534D4331u); // Existing SMC1 market checkpoint envelope
                writer.Write(wire.Length);
                writer.Write(wire.Data, 0, wire.Length);
                ((System.Collections.IDictionary)db.GetField("Sidecars").GetValue(loaded))["compat:market"] = stream.ToArray();
            }
            string marketSave = Path.Combine(tempRoot, "market-roundtrip.save");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { loaded, marketSave, File.ReadAllBytes(template), (object)player, false, null });
            object marketExport = ReadSave(marketSave);
            float[][] stock = (float[][])stockField.GetValue(marketExport);
            Assert(stock[0].SequenceEqual(new[] { 2.5f, 6f }) && stock[1].SequenceEqual(new[] { 7f }) &&
                   ((float[])fxField.GetValue(marketExport)).SequenceEqual(marketFx.Select(f => (float)f)),
                "Export did not apply the current vanilla market without changing unaffected markets");
            import = new object[] { File.ReadAllBytes(vanilla), "reimport", null, null, null };
            Assert((bool)importer.Invoke(null, import) &&
                ((Dictionary<string, string>)read.Invoke(null, new[] { import[2] }))[privateKey] == data[privateKey] &&
                ((double[])rates.GetValue(currency.GetValue(import[2]))).SequenceEqual(updatedFx.Select(f => (double)f)),
                "Import -> checkpoint -> modified export -> import did not preserve the resulting state");

            // Supply already-verified native scene IDs to the pure writer. The
            // runtime lookup itself is Unity-only and does not run in this test.
            object anchorSave = MakeSave(data, initialFx);
            FieldInfo objects = save.GetField("savedObjects");
            var list = (System.Collections.IList)Activator.CreateInstance(objects.FieldType);
            Type nativeObject = objects.FieldType.GetGenericArguments()[0];
            object hull = FormatterServices.GetUninitializedObject(nativeObject);
            nativeObject.GetField("sceneIndex").SetValue(hull, 10);
            nativeObject.GetField("extraSetting").SetValue(hull, true);
            FieldInfo customization = nativeObject.GetField("customization");
            customization.SetValue(hull, FormatterServices.GetUninitializedObject(customization.FieldType));
            list.Add(hull);
            objects.SetValue(anchorSave, list);
            Type vesselType = plugin.GetType("SailwindCoop.WorldServer.VesselRecord", true);
            object vessel = Activator.CreateInstance(vesselType);
            vesselType.GetField("AnchorSet").SetValue(vessel, true);
            vesselType.GetField("AnchorLength").SetValue(vessel, 0.6f);
            Type vector = vesselType.GetField("RealPos").FieldType;
            Type quaternion = vesselType.GetField("Rot").FieldType;
            object identity = quaternion.GetProperty("identity").GetValue(null);
            var add = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true)
                .GetMethod("TryAddVanillaBoatAttachment", BindingFlags.Static | BindingFlags.NonPublic);
            bool Attachment(int idx, bool anchor, float x, int slot = 0, float length = 0f) =>
                (bool)add.Invoke(null, new[] { anchorSave, vessel, (object)10, idx, Activator.CreateInstance(vector, x, 0f, 0f), identity, anchor, slot, length });
            Assert(!Attachment(25, true, 0f) && !Attachment(19, true, 200f) &&
                   Attachment(11, false, 8f, 1, 4.25f) && !Attachment(11, false, 8f) &&
                   Attachment(12, false, 6f, 37, 5.5f) && Attachment(13, false, 3f) && Attachment(19, true, 0f),
                "Boat attachments must use bounded unique native scene records near the corresponding hull");
            import = new object[] { Bytes(anchorSave), "reimport-attachments", null, null, null };
            Assert((bool)importer.Invoke(null, import), "Native attachment records could not be re-imported");
            void CheckRopes(object state, params ushort[] expectedHulls)
            {
                var ships = ((System.Collections.IDictionary)db.GetField("Vessels").GetValue(state)).Values.Cast<object>().ToArray();
                var indices = ships.Select(s => (ushort)vesselType.GetField("BoatIndex").GetValue(s)).OrderBy(v => v).ToArray();
                Assert(indices.SequenceEqual(expectedHulls.Length == 0 ? new ushort[] { 10 } : expectedHulls),
                    "Wrong imported hulls: " + string.Join(",", indices));
                object ship = ships.Single(s => (ushort)vesselType.GetField("BoatIndex").GetValue(s) == 10);
                var links = (System.Collections.IList)vesselType.GetField("Moorings").GetValue(ship);
                Assert((bool)vesselType.GetField("AnchorSet").GetValue(ship) &&
                    (float)vesselType.GetField("AnchorLength").GetValue(ship) == 0.6f && links.Count == 3,
                    "Dock slot 1 became an anchor or a rope disappeared.");
                void CheckLink(int index, float x, float length)
                {
                    object link = links[index];
                    object Field(string name) => link.GetType().GetField(name).GetValue(link);
                    Assert((byte)Field("MooringIndex") == index && (int)Field("TargetDockId") == 0 &&
                        (float)vector.GetField("x").GetValue(Field("TargetRealPos")) == x &&
                        (float)Field("SpringLength") == length, "Native dock position or linear length lost.");
                }
                CheckLink(0, 8f, 4.25f);
                CheckLink(1, 6f, 5.5f);
                CheckLink(2, 3f, 3f * 1.05f); // native slot zero does not restore an explicit length
            }
            CheckRopes(import[2]);
            string moored = Path.Combine(tempRoot, "moored-106");
            pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null,
                new[] { anchorSave, Bytes(anchorSave), moored, "Moored", (object)player });
            CheckRopes(ReadPack(moored));

            // Both paths must agree on native hulls before assigning the rope and anchor records.
            // A factory hull has no customization, even when another owned boat does.
            customization.SetValue(hull, null);
            void AddEntry(int scene, object rig, bool owned)
            {
                object entry = ObjectEntry(scene, rig);
                nativeObject.GetField("extraSetting").SetValue(entry, owned);
                list.Insert(0, entry);
            }
            AddEntry(812, null, false); // an unrelated unowned scene prop is not a hull
            AddEntry(30, null, false); // a catalogue listing alone does not grant ownership
            foreach (int count in new[] { 1, 3 })
            {
                if (count == 3)
                {
                    AddEntry(20, worldRig, true);
                    AddEntry(611, worldRig, true); // a custom rig remains a hull outside the vanilla catalogue
                }
                ushort[] expected = count == 1 ? new ushort[] { 10 } : new ushort[] { 10, 20, 611 };
                byte[] fleetSave = Bytes(anchorSave);
                import = new object[] { fleetSave, "reimport-factory-" + count, null, null, null };
                Assert((bool)importer.Invoke(null, import), "Headless factory fleet could not be imported.");
                CheckRopes(import[2], expected);
                string target = Path.Combine(tempRoot, "moored-106-factory-" + count);
                pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null,
                    new[] { anchorSave, fleetSave, target, "Factory", (object)player });
                CheckRopes(ReadPack(target), expected);
            }

            // The fifth offset is not a stock mooring, even beside a real native hull: it is left out.
            AddEntry(15, null, true);
            object[] fifth = { Bytes(anchorSave), "fifth-mooring", null, null, null };
            Assert((bool)importer.Invoke(null, fifth), "An unknown object beside a native hull stopped the import: " + fifth[4]);
            CheckRopes(fifth[2], new ushort[] { 10, 20, 611 });
            list.RemoveAt(0);

            // An old nonzero dock slot with no saved length is a rope, never an anchor.
            object firstRope = list.Cast<object>().Single(o => (int)nativeObject.GetField("sceneIndex").GetValue(o) == 11);
            nativeObject.GetField("extraValue1").SetValue(firstRope, 0f);
            object[] legacyRope = { Bytes(anchorSave), "legacy-dock-one", null, null, null };
            Assert((bool)importer.Invoke(null, legacyRope), "Old dock 1 without a saved length was refused.");
            var legacyHulls = ((System.Collections.IDictionary)db.GetField("Vessels").GetValue(legacyRope[2])).Values.Cast<object>();
            object dhow = legacyHulls.Single(v => (ushort)vesselType.GetField("BoatIndex").GetValue(v) == 10);
            var moorings = (System.Collections.IList)vesselType.GetField("Moorings").GetValue(dhow);
            Assert(moorings.Count == 3 && (float)vesselType.GetField("AnchorLength").GetValue(dhow) == 0.6f &&
                (float)moorings[0].GetType().GetField("SpringLength").GetValue(moorings[0]) == 8f * 1.05f,
                "Nonzero legacy dock was assigned to the anchor or lost its geometry fallback.");

            // extraSetting on a factory hull from an unregistered content mod looks like an active scene
            // prop. Its cargo proves the ship; without cargo it is left out. It never stops the import.
            object uncertain = MakeSave(data, initialFx);
            var untypedRows = (System.Collections.IList)Activator.CreateInstance(objects.FieldType);
            object unknownHull = ObjectEntry(611, null);
            nativeObject.GetField("extraSetting").SetValue(unknownHull, true);
            untypedRows.Add(ObjectEntry(30, null)); // unowned stock hull, no customized vessel
            untypedRows.Add(unknownHull);
            object house = ObjectEntry(201, null);
            nativeObject.GetField("extraSetting").SetValue(house, true);
            untypedRows.Add(house);
            untypedRows.Add(ObjectEntry(812, null)); // unrelated dock / shore parent
            object normalStorm = ObjectEntry(252, null); // stock WanderingStorm does not own anything
            untypedRows.Add(normalStorm);
            foreach (int i in new[] { 31, 100, 112, 121, 253, 254 })
            {
                object active = ObjectEntry(i, null); // unowned Dhow's rope, active NPCs and wandering storms
                nativeObject.GetField("extraSetting").SetValue(active, true);
                untypedRows.Add(active);
            }
            objects.SetValue(uncertain, untypedRows);
            object Cargo(int id, int parent)
            {
                object placed = FormatterServices.GetUninitializedObject(prefab);
                prefab.GetField("instanceId").SetValue(placed, id);
                prefab.GetField("prefabIndex").SetValue(placed, 5);
                prefab.GetField("itemMissionIndex").SetValue(placed, -1);
                prefab.GetField("inventorySlot").SetValue(placed, -1);
                prefab.GetField("itemParentObject").SetValue(placed, parent);
                return placed;
            }
            var cargo = (System.Collections.IList)Activator.CreateInstance(prefabs.FieldType);
            cargo.Add(Cargo(7402, 201));
            cargo.Add(Cargo(7403, 812));
            prefabs.SetValue(uncertain, cargo);
            Type catalogType = plugin.GetType("SailwindCoop.WorldServer.VesselCatalogService", true);
            object catalogue = catalogType.GetProperty("Default").GetValue(null);
            var register = catalogType.GetMethod("RegisterOrOverride");
            void Register(int scene) => register.Invoke(catalogue, new[] { Activator.CreateInstance(register.GetParameters()[0].ParameterType,
                scene, "Author test vessel", 0, false, false, false, 0, 0, 0.5f, 18f) });
            Register(610);
            object neighbor = ObjectEntry(610, null);
            untypedRows.Insert(0, neighbor);
            foreach (bool parentOwned in new[] { false, true })
            foreach (bool cargoOnUnknown in new[] { true, false })
            {
                nativeObject.GetField("extraSetting").SetValue(neighbor, parentOwned);
                if (cargoOnUnknown) cargo.Add(Cargo(7401, 611));
                else cargo.RemoveAt(cargo.Count - 1);
                byte[] originalFleet = Bytes(uncertain);
                string caseName = "untyped-611-" + (parentOwned ? "owned-" : "unowned-") + (cargoOnUnknown ? "loaded" : "empty");
                void CheckUntyped(object state, string mode)
                {
                    var ids = (System.Collections.IDictionary)db.GetField("VesselByBoatIndex").GetValue(state);
                    Assert(ids.Contains((ushort)611) == cargoOnUnknown && ids.Contains((ushort)610) == parentOwned &&
                        ids.Count == (cargoOnUnknown ? 1 : 0) + (parentOwned ? 1 : 0), mode + " imported wrong hulls (" + caseName + ").");
                    if (!cargoOnUnknown) return;
                    object box = ((System.Collections.IDictionary)db.GetField("Items").GetValue(state))[7401u];
                    Assert((Guid)box.GetType().GetField("VesselId").GetValue(box) == (Guid)ids[(ushort)611],
                        mode + " put the cargo of an unlisted ship on shore.");
                }
                object[] attempt = { originalFleet, caseName, null, null, null };
                Assert((bool)importer.Invoke(null, attempt), "NRBF importer refused an unlisted ship (" + caseName + "): " + attempt[4]);
                CheckUntyped(attempt[2], "NRBF importer");
                string direct = Path.Combine(tempRoot, caseName + "-direct"), fresh = Path.Combine(tempRoot, caseName + "-fresh");
                pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null,
                    new[] { uncertain, originalFleet, direct, caseName, (object)player });
                CheckUntyped(ReadPack(direct), "Direct export");
                publish.Invoke(null, new object[] { originalFleet, fresh, caseName, (Func<bool>)(() => true) });
                CheckUntyped(ReadPack(fresh), "World Pack");
                Assert(Bytes(uncertain).SequenceEqual(originalFleet), "The import changed the source save.");
            }

            // An author-registered factory boat needs no customization payload.
            // A house or unrelated dock with items is not itself a vessel.
            Register(611);
            untypedRows.Remove(neighbor);
            cargo.Add(Cargo(7401, 611));
            byte[] fleet = Bytes(uncertain);
            void CheckRegistered(object state)
            {
                var ids = (System.Collections.IDictionary)db.GetField("VesselByBoatIndex").GetValue(state);
                var items = (System.Collections.IDictionary)db.GetField("Items").GetValue(state);
                Assert(ids.Count == 1 && ids.Contains((ushort)611), "Registered factory hull was lost or a shore parent became a hull.");
                object box = items[7401u];
                Type itemType = box.GetType();
                Assert(itemType.GetField("Placement").GetValue(box).ToString() == "VesselDeck" &&
                    (Guid)itemType.GetField("VesselId").GetValue(box) == (Guid)ids[(ushort)611] &&
                    itemType.GetField("Placement").GetValue(items[7402u]).ToString() == "WorldShore" &&
                    itemType.GetField("Placement").GetValue(items[7403u]).ToString() == "WorldShore",
                    "Cargo custody changed on a registered hull, house or dock.");
            }
            object[] known = { fleet, "registered-factory", null, null, null };
            Assert((bool)importer.Invoke(null, known), "Registered factory hull refused by NRBF importer: " + known[4]);
            CheckRegistered(known[2]);
            string registeredTarget = Path.Combine(tempRoot, "registered-factory");
            pack.GetMethod("ExportSaveContainerToWorldDirectory").Invoke(null,
                new[] { uncertain, fleet, registeredTarget, "Registered factory", (object)player });
            CheckRegistered(ReadPack(registeredTarget));

            nativeObject.GetField("extraSetting").SetValue(normalStorm, true);
            foreach (bool catalogueOverride in new[] { false, true })
            foreach (bool haveCargo in new[] { false, true })
            {
                if (catalogueOverride) Register(252); // even an explicit price/name is not per-row proof
                if (haveCargo) cargo.Add(Cargo(7404, 252));
                object[] shared252 = { Bytes(uncertain), "legacy-hull-or-storm", null, null, null };
                Assert((bool)importer.Invoke(null, shared252), "An active wandering storm stopped the import: " + shared252[4]);
                Assert(((System.Collections.IDictionary)db.GetField("VesselByBoatIndex").GetValue(shared252[2])).Contains((ushort)252) == haveCargo,
                    "Scene 252 is a Cutter only when it carries cargo or a rig.");
                if (haveCargo) cargo.RemoveAt(cargo.Count - 1);
            }

            // An actual native customization record does distinguish a mod's hull at a reserved scene ID.
            nativeObject.GetField("customization").SetValue(normalStorm, worldRig);
            object[] explicitHull = { Bytes(uncertain), "typed-legacy-hull", null, null, null };
            Assert((bool)importer.Invoke(null, explicitHull) &&
                ((System.Collections.IDictionary)db.GetField("VesselByBoatIndex").GetValue(explicitHull[2])).Contains((ushort)252),
                "A positively typed owned hull was lost because its index is shared with stock scenery.");

            Register(11);
            object[] pricedRope = { Bytes(anchorSave), "catalogue-vs-real-rope", null, null, null };
            Assert((bool)importer.Invoke(null, pricedRope), "A catalogue entry on a rope slot stopped the import: " + pricedRope[4]);
            var pricedIds = (System.Collections.IDictionary)db.GetField("VesselByBoatIndex").GetValue(pricedRope[2]);
            Assert(!pricedIds.Contains((ushort)11) && pricedIds.Contains((ushort)10),
                "A catalogue-only hull identity silently promoted a real native Dhow mooring.");
        });
    }
}
