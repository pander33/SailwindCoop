using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using Mono.Cecil;

internal static partial class Program
{
    private static void TestHostThisGamePrefabRequirements(string root)
    {
        // 1. Cecil boundary verification: capture on main thread before unload,
        // staging runs without Unity, and ReapplyHostThisGamePrefabApproval is preserved.
        using (var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var main = dll.MainModule;
            bool Calls(MethodDefinition m, string name) => m.HasBody && m.Body.Instructions
                .Any(i => i.Operand is MethodReference c && c.Name == name);
            bool CallsType(MethodDefinition m, string typeName) => m.HasBody && m.Body.Instructions
                .Any(i => i.Operand is MethodReference c && c.DeclaringType.Name == typeName);
            MethodDefinition Find(TypeDefinition t, string n) => t.Methods.Single(m => m.Name == n);

            var run = main.GetType("SailwindCoop.Runtime.CoopBehaviour").NestedTypes.Single(t => t.Name == "SoloHostRun");
            var beforeUnload = Find(run, "BeforeUnload");
            var start = Find(run, "Start");
            Assert(Calls(beforeUnload, "CaptureHostThisGamePrefabApproval") &&
                Calls(beforeUnload, "CaptureLive") &&
                Calls(start, "ReapplyHostThisGamePrefabApproval") &&
                Calls(start, "RequireHostThisGameNativePrefabs"),
                "BeforeUnload must capture live prefab snapshot alongside approval and Start must preserve reapply check");

            var snapshotType = main.GetType("SailwindCoop.Sync.HostThisGamePrefabSnapshot");
            var captureLive = Find(snapshotType, "CaptureLive");
            Assert(Calls(captureLive, "Scan") &&
                Calls(captureLive, "CollectLocalCapabilities") &&
                Calls(captureLive, "ImportedLegacyRequirements"),
                "CaptureLive must sample scanner groups, capabilities and live legacy requirements before unload");

            var exporter = main.GetType("SailwindCoop.Sync.WorldPackExporter");
            var stageCore = Find(exporter, "StageVerifiedPrivateSoloCore");
            Assert(!CallsType(stageCore, "ClientPrefabScanner") &&
                !CallsType(stageCore, "DedicatedModCapabilities") &&
                !CallsType(stageCore, "PrefabsDirectory") &&
                Calls(stageCore, "Plan") &&
                Calls(stageCore, "ApplyToGenesis"),
                "StageVerifiedPrivateSoloCore must plan and apply requirements without touching Unity");

            var prepared = main.GetType("SailwindCoop.Sync.PreparedSoloWorldImport");
            Assert(Calls(Find(prepared, "PrepareCore"), "RequireMatches"),
                "PrepareCore must verify the captured prefab snapshot against source digest and launch attempt");
        }

        // 2. End-to-end detached staging without Unity.
        WithVanillaSaveTypes((plugin, save) =>
        {
            const string contentGuid = "com.pander33.sailwind.heraldchat.content";
            const string contentKey = "herald-scroll";
            const string contentMarker = "sailwind.world-content.starter-belt." + contentGuid + "." + contentKey;
            const int contentSlot = 24640;

            const string ordinaryGuid = "example.hostthisgame.fishing";
            const string ordinaryVersion = "1.4.2";
            const int ordinarySavedSlot = 43060, ordinarySiblingSlot = 43061, aliasSlot = 43069;

            const string apiGuid = "example.hostthisgame.api";
            const string apiRegisteredVersion = "2.1";
            const string apiPluginVersion = "2.1.0";
            const string apiMapSpec = apiGuid + "@native-map-v1:0000cafe:" + apiRegisteredVersion;
            const int apiSavedSlot = 43070, apiSiblingSlot = 43071;

            const string kemyGuid = "com.larsonlogistics.sailwind.navsuite";
            const string kemyVersion = "1.0.0";
            const int kemySlot = 830;

            const string unusedGuid = "example.hostthisgame.unused";
            const int unusedSlot = 43095;
            const int anonymousSlot = 43099;

            var groupType = plugin.GetType("SailwindCoop.Net.ClientPrefabGroup", true);
            var capType = plugin.GetType("SailwindCoop.Net.ModCapabilityEntry", true);
            var poseType = plugin.GetType("SailwindCoop.Sync.HostThisGameSourcePose", true);
            var snapshotType = plugin.GetType("SailwindCoop.Sync.HostThisGamePrefabSnapshot", true);
            var planType = plugin.GetType("SailwindCoop.WorldServer.HostedPrefabRequirementPlan", true);
            var packType = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true);
            var configType = plugin.GetType("SailwindCoop.WorldServer.ServerConfig", true);
            var catalogType = plugin.GetType("SailwindCoop.WorldServer.WorldContentCatalog", true);
            var itemCatalogType = plugin.GetType("SailwindCoop.WorldServer.ItemCatalogService", true);
            var authorityType = plugin.GetType("SailwindCoop.WorldServer.WorldPrefabAuthority", true);
            var preparedType = plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true);
            var builderType = plugin.GetType("SailwindCoop.Sync.PrefabInventoryBuilder", true);

            object MakeGroup(string owner, string name, string sample, ulong digest, params ushort[] ids)
            {
                var g = Activator.CreateInstance(groupType);
                groupType.GetField("OwnerGuid").SetValue(g, owner);
                groupType.GetField("OwnerName").SetValue(g, name);
                groupType.GetField("SampleItemName").SetValue(g, sample);
                groupType.GetField("CatalogDigest").SetValue(g, digest);
                groupType.GetField("PrefabIndices").SetValue(g, ids);
                return g;
            }
            Array MakeGroupArray(params object[] items)
            {
                var arr = Array.CreateInstance(groupType, items.Length);
                for (int i = 0; i < items.Length; i++) arr.SetValue(items[i], i);
                return arr;
            }
            object MakeCap(string guid, string version)
            {
                var c = Activator.CreateInstance(capType);
                capType.GetField("Guid").SetValue(c, guid);
                capType.GetField("Version").SetValue(c, version);
                return c;
            }
            Array MakeCapArray(params object[] items)
            {
                var arr = Array.CreateInstance(capType, items.Length);
                for (int i = 0; i < items.Length; i++) arr.SetValue(items[i], i);
                return arr;
            }

            var objectsField = save.GetField("savedObjects");
            var rowType = objectsField.FieldType.GetGenericArguments()[0];
            var prefabsField = save.GetField("savedPrefabs");
            var prefabType = prefabsField.FieldType.GetGenericArguments()[0];
            var vecType = rowType.GetField("position").FieldType;
            var rotType = rowType.GetField("rotation").FieldType;
            object IdentityRot() => Activator.CreateInstance(rotType, 0f, 0f, 0f, 1f);

            object MakeSceneRow(int scene, bool owned, float x, float y, float z)
            {
                var row = FormatterServices.GetUninitializedObject(rowType);
                rowType.GetField("sceneIndex").SetValue(row, scene);
                rowType.GetField("extraSetting").SetValue(row, owned);
                rowType.GetField("position").SetValue(row, Activator.CreateInstance(vecType, x, y, z));
                rowType.GetField("rotation").SetValue(row, IdentityRot());
                if (owned)
                {
                    var cust = rowType.GetField("customization");
                    cust.SetValue(row, FormatterServices.GetUninitializedObject(cust.FieldType));
                }
                return row;
            }

            object MakeItem(int instanceId, int prefabId, int beltSlot = -1, int crateId = 0, int parentObj = 20)
            {
                var item = FormatterServices.GetUninitializedObject(prefabType);
                prefabType.GetField("instanceId").SetValue(item, instanceId);
                prefabType.GetField("prefabIndex").SetValue(item, prefabId);
                prefabType.GetField("inventorySlot").SetValue(item, beltSlot);
                prefabType.GetField("crateId").SetValue(item, crateId);
                prefabType.GetField("itemParentObject").SetValue(item, beltSlot >= 0 ? 0 : parentObj);
                prefabType.GetField("itemMissionIndex").SetValue(item, -1);
                prefabType.GetField("itemHealth").SetValue(item, 0.8f);
                prefabType.GetField("itemAmount").SetValue(item, 1f);
                prefabType.GetField("position").SetValue(item, Activator.CreateInstance(vecType, 0f, 0f, 0f));
                prefabType.GetField("rotation").SetValue(item, IdentityRot());
                return item;
            }

            object BuildSave(M5SoloFixture f, bool includeContent, params object[] items)
            {
                object native;
                using (var s = File.OpenRead(f.Primary)) native = new BinaryFormatter().Deserialize(s);
                var objs = (IList)Activator.CreateInstance(objectsField.FieldType);
                objs.Add(MakeSceneRow(0, false, -12005f, 7f, 8000f));
                objs.Add(MakeSceneRow(20, true, -12000f, 4f, 8000f));
                objectsField.SetValue(native, objs);
                var list = (IList)Activator.CreateInstance(prefabsField.FieldType);
                foreach (var it in items) list.Add(it);
                prefabsField.SetValue(native, list);
                var modData = (Dictionary<string, string>)save.GetField("modData").GetValue(native);
                if (includeContent) modData[contentMarker] = contentSlot.ToString();
                else modData.Remove(contentMarker);
                using (var output = File.Create(f.Primary)) new BinaryFormatter().Serialize(output, native);
                f.Initial[f.Primary] = File.ReadAllBytes(f.Primary);
                return native;
            }

            var author = new HostContentCatalogFixture(plugin);
            byte[] contentCatalogBytes = author.Build(author.Package(contentGuid, "1.0.0", 2,
                new[] { Tuple.Create(contentKey, contentSlot, contentSlot, 1) }, 1099841776u, 1099705193u));
            var defaultItems = itemCatalogType.GetProperty("Default", M5SoloStatic).GetValue(null);
            object parsedCatalog = catalogType.GetMethod("Parse", M5SoloStatic).Invoke(null, new object[] { contentCatalogBytes, defaultItems });

            var fromPose = poseType.GetMethod("FromSavedPose", AnyMember);
            var poseVecType = fromPose.GetParameters()[3].ParameterType;
            var poseRotType = fromPose.GetParameters()[4].ParameterType;
            object ZeroPoseVec() => Activator.CreateInstance(poseVecType, 0f, 0f, 0f);
            object IdentityPoseRot() => Activator.CreateInstance(poseRotType, 0f, 0f, 0f, 1f);
            var createSnapshot = snapshotType.GetMethod("Create", AnyMember);
            var prepareHost = preparedType.GetMethod("PrepareHostThisGame", M5SoloStatic);
            var preparePlain = preparedType.GetMethod("PrepareForEmbeddedWithCatalog", M5SoloStatic);
            var planMethod = planType.GetMethod("Plan", AnyMember);
            var publishLive = packType.GetMethod("PublishVerifiedLiveWorldPack", M5SoloStatic);

            // Verify canonical alias detection from HEAD: alias 43069 pointing to canonical 43060 is excluded.
            var aliasCheck = builderType.GetMethod("IsCanonicalAlias", AnyMember).MakeGenericMethod(typeof(object));
            var dirSlots = new object[aliasSlot + 1];
            var sharedTemplate = new object();
            dirSlots[ordinarySavedSlot] = sharedTemplate;
            dirSlots[aliasSlot] = sharedTemplate;
            Assert((bool)aliasCheck.Invoke(null, new object[] { dirSlots, aliasSlot, ordinarySavedSlot }) &&
                !(bool)aliasCheck.Invoke(null, new object[] { dirSlots, ordinarySavedSlot, ordinarySavedSlot }),
                "HEAD canonical alias rule must identify alias slot without dropping canonical slot");

            using var shortRoot = new ShortHostContentRoot();
            var f = new M5SoloFixture(plugin, save, Path.Combine(shortRoot.Path, "main"));
            string ownerRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(ownerRoot);

            var nativeSave = BuildSave(f, includeContent: true,
                MakeItem(723, 30, beltSlot: -1, crateId: 0),                      // vanilla crate on deck
                MakeItem(724, ordinarySavedSlot, beltSlot: 1, crateId: 0),        // ordinary mod on belt
                MakeItem(725, apiSavedSlot, beltSlot: -1, crateId: 723),          // qualified API mod inside crate
                MakeItem(726, kemySlot, beltSlot: -1, crateId: 0),                // Kemy on deck
                MakeItem(727, contentSlot, beltSlot: 3, crateId: 0));             // World Content on belt

            string digest = BitConverter.ToString(M5HashBytes(f.Initial[f.Primary])).Replace("-", "");
            Guid attempt = Guid.NewGuid();
            var gOrdinary = MakeGroup(ordinaryGuid, "Fishing", "Rod", 0x11112222UL, ordinarySavedSlot, ordinarySiblingSlot);
            var gApi = MakeGroup(apiGuid, "Native API", "API Item", 0x33334444UL, apiSavedSlot, apiSiblingSlot);
            var gKemy = MakeGroup(kemyGuid, "Kemy Nav", "Inclinometer", 0x55556666UL, 830, 831, 832);
            var gContent = MakeGroup(contentGuid, "Herald", "Scroll", 0x77778888UL, contentSlot);
            var gUnused = MakeGroup(unusedGuid, "Unused", "Unused", 0x99990000UL, unusedSlot);

            var groups = MakeGroupArray(gOrdinary, gApi, gKemy, gContent, gUnused);
            var caps = MakeCapArray(
                MakeCap(ordinaryGuid, ordinaryVersion),
                MakeCap(apiGuid, apiPluginVersion),
                MakeCap(kemyGuid, kemyVersion),
                MakeCap(contentGuid, "1.0.0"),
                MakeCap(unusedGuid, "3.0.0"));
            var legacy = new[] { apiMapSpec };

            object pose = fromPose.Invoke(null, new object[] { nativeSave, digest, 0,
                ZeroPoseVec(), IdentityPoseRot() });
            object captured = createSnapshot.Invoke(null, new object[] { nativeSave, digest, attempt, groups, caps, legacy });
            poseType.GetProperty("Prefabs", AnyMember).SetValue(pose, captured);

            // Mutate caller arrays after capture to prove snapshot immutability.
            ((ushort[])groupType.GetField("PrefabIndices").GetValue(gOrdinary))[0] = 9999;
            capType.GetField("Version").SetValue(caps.GetValue(0), "0.0.0");
            legacy[0] = "corrupted";

            M5SoloDeliveryFixture cut;
            using (var pending = (IDisposable)prepareHost.Invoke(null, new object[] {
                Path.GetDirectoryName(f.Primary), f.Primary, M5SoloFixture.Slot, f.ConfigPath,
                M5SoloFixture.ProfileSlot, f.Owner, f.StageRoot, "Hosted Prefabs", ownerRoot,
                (Func<bool>)(() => true), contentCatalogBytes, pose, attempt }))
            {
                var preview = f.Preview(pending);
                cut = new M5SoloDeliveryFixture(f.Stage(pending), ownerRoot,
                    (Guid)M5SoloField(preview, "WorldId"),
                    (string)M5SoloField(preview, "SourceDigest"),
                    (string)M5SoloField(preview, "SourcePathPin"));
            }

            // Inspect staged server.config.json, v1 sidecar, and authority before any client.
            string cfgPath = Path.Combine(cut.Stage, "server.config.json");
            byte[] stagedCfgBytes = File.ReadAllBytes(cfgPath);
            var cfgArgs = new object[] { cfgPath, null, null };
            Assert((bool)configType.GetMethod("TryLoadReadOnlyFromFile", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, cfgArgs), "staged HostThisGame config must load cleanly");
            var reqs = (List<string>)configType.GetField("RequiredModGuids").GetValue(cfgArgs[1]);
            Assert(reqs.Count == 3 &&
                reqs.Contains(ordinaryGuid + "@" + ordinaryVersion, StringComparer.OrdinalIgnoreCase) &&
                reqs.Contains(apiMapSpec, StringComparer.OrdinalIgnoreCase) &&
                reqs.Contains(kemyGuid + "@" + kemyVersion, StringComparer.OrdinalIgnoreCase) &&
                !reqs.Contains(apiGuid + "@" + apiPluginVersion, StringComparer.OrdinalIgnoreCase) &&
                !reqs.Contains(kemyGuid, StringComparer.OrdinalIgnoreCase) &&
                !reqs.Any(r => r.StartsWith(unusedGuid, StringComparison.OrdinalIgnoreCase)) &&
                !reqs.Any(r => r.StartsWith(contentGuid, StringComparison.OrdinalIgnoreCase)),
                "staged RequiredModGuids must hold exact ordinary, qualified API (without DLL duplicate), and Kemy specs only");

            object stagedDb = f.Read(cut.Stage)[1];
            var stagedSidecars = (IDictionary)M5SoloField(stagedDb, "Sidecars");
            Assert(stagedSidecars.Contains("world:allowed_prefabs:v1") &&
                File.Exists(Path.Combine(cut.Stage, "generations", "000001", "sidecars", "world.allowed-prefabs-v1.bin")),
                "genesis must materialize world:allowed_prefabs:v1");
            var authority = Activator.CreateInstance(authorityType, AnyMember, null,
                new object[] { stagedDb, cfgArgs[1], defaultItems, parsedCatalog, null, null }, null);
            var isAllowed = authorityType.GetMethod("IsAllowed", AnyMember);
            Assert((bool)authorityType.GetProperty("IsCatalogComplete", AnyMember).GetValue(authority) &&
                (bool)isAllowed.Invoke(authority, new object[] { ordinarySavedSlot }) &&
                (bool)isAllowed.Invoke(authority, new object[] { ordinarySiblingSlot }) &&
                (bool)isAllowed.Invoke(authority, new object[] { apiSavedSlot }) &&
                (bool)isAllowed.Invoke(authority, new object[] { apiSiblingSlot }) &&
                (bool)isAllowed.Invoke(authority, new object[] { 830 }) &&
                (bool)isAllowed.Invoke(authority, new object[] { 832 }) &&
                (bool)isAllowed.Invoke(authority, new object[] { contentSlot }) &&
                !(bool)isAllowed.Invoke(authority, new object[] { aliasSlot }) &&
                !(bool)isAllowed.Invoke(authority, new object[] { unusedSlot }),
                "seeded v1 catalog must admit full named groups and World Content without alias or unused slots");

            // Deliver and activate without modifying server.config.json.
            using (var del = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(del) == "Delivered", "deliver hosted prefabs");
            using (var act = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, act) == "Activated", "activate hosted prefabs");
            Assert(File.ReadAllBytes(Path.Combine(cut.Destination, "server.config.json")).SequenceEqual(stagedCfgBytes),
                "activation must preserve exact staged server.config.json");

            // 3. Anonymous local group: allowed in ordinary Embedded (not promoted to trusted),
            // marked non-portable, and blocked on portable pack export.
            var fAnon = new M5SoloFixture(plugin, save, Path.Combine(shortRoot.Path, "anon"));
            string anonOwnerRoot = Path.Combine(fAnon.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(anonOwnerRoot);
            var anonSave = BuildSave(fAnon, includeContent: false,
                MakeItem(801, ordinarySavedSlot, beltSlot: 1),
                MakeItem(802, anonymousSlot, beltSlot: -1));
            string anonDigest = BitConverter.ToString(M5HashBytes(fAnon.Initial[fAnon.Primary])).Replace("-", "");
            Guid anonAttempt = Guid.NewGuid();
            var anonGroups = MakeGroupArray(
                MakeGroup(ordinaryGuid, "Fishing", "Rod", 0x11112222UL, ordinarySavedSlot, ordinarySiblingSlot),
                MakeGroup("", "Unknown", "Mystery", 0xaaaa1111UL, anonymousSlot));
            var anonCaps = MakeCapArray(MakeCap(ordinaryGuid, ordinaryVersion));

            object anonPlan = planMethod.Invoke(null, new object[] {
                new[] { ordinarySavedSlot, anonymousSlot }, anonGroups, anonCaps, Array.Empty<string>(), null, true });
            Assert(!(bool)planType.GetProperty("IsPortable", AnyMember).GetValue(anonPlan) &&
                (bool)planType.GetProperty("HasAnonymousLocalSlots", AnyMember).GetValue(anonPlan) &&
                ((ushort[])planType.GetField("AnonymousSlots", AnyMember).GetValue(anonPlan)).SequenceEqual(new ushort[] { anonymousSlot }) &&
                ((Array)planType.GetField("SeedGroups", AnyMember).GetValue(anonPlan)).Length == 1,
                "anonymous local slots must mark plan non-portable and stay out of trusted SeedGroups");

            object anonPose = fromPose.Invoke(null, new object[] { anonSave, anonDigest, 0,
                ZeroPoseVec(), IdentityPoseRot() });
            poseType.GetProperty("Prefabs", AnyMember).SetValue(anonPose,
                createSnapshot.Invoke(null, new object[] { anonSave, anonDigest, anonAttempt, anonGroups, anonCaps, Array.Empty<string>() }));
            string anonStage;
            using (var pending = (IDisposable)prepareHost.Invoke(null, new object[] {
                Path.GetDirectoryName(fAnon.Primary), fAnon.Primary, M5SoloFixture.Slot, fAnon.ConfigPath,
                M5SoloFixture.ProfileSlot, fAnon.Owner, fAnon.StageRoot, "Embedded Anon", anonOwnerRoot,
                (Func<bool>)(() => true), null, anonPose, anonAttempt }))
            {
                anonStage = fAnon.Stage(pending);
            }
            var anonCfgArgs = new object[] { Path.Combine(anonStage, "server.config.json"), null, null };
            Assert((bool)configType.GetMethod("TryLoadReadOnlyFromFile", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, anonCfgArgs), "anonymous Embedded config loads");
            var anonReqs = (List<string>)configType.GetField("RequiredModGuids").GetValue(anonCfgArgs[1]);
            object anonDb = fAnon.Read(anonStage)[1];
            var anonAuth = Activator.CreateInstance(authorityType, AnyMember, null,
                new object[] { anonDb, anonCfgArgs[1], defaultItems, null, null, null }, null);
            Assert(anonReqs.SequenceEqual(new[] { ordinaryGuid + "@" + ordinaryVersion }, StringComparer.OrdinalIgnoreCase) &&
                (bool)isAllowed.Invoke(anonAuth, new object[] { ordinarySavedSlot }) &&
                !(bool)isAllowed.Invoke(anonAuth, new object[] { anonymousSlot }),
                "ordinary Embedded staging keeps anonymous slots local without promoting them to trusted requirements or v1 sidecar");

            string blockedPackDest = Path.Combine(shortRoot.Path, "BlockedAnonPack");
            M5SoloRefuses(() => publishLive.Invoke(null, new object[] {
                fAnon.Initial[fAnon.Primary], blockedPackDest, "Anon Pack", (Func<bool>)(() => true),
                anonGroups, anonCaps, Array.Empty<string>() }), "Cannot identify");
            Assert(!Directory.Exists(blockedPackDest), "portable pack export must block anonymous local slots");

            // 4. Failure cases before reserve: alias slot in save, duplicate/wire violations,
            // replaced source digest, mismatched attempt, and sidecar budget exhaustion.
            var fErr = new M5SoloFixture(plugin, save, Path.Combine(shortRoot.Path, "err"));
            string errOwnerRoot = Path.Combine(fErr.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(errOwnerRoot);

            // 4a. Excluded canonical alias slot saved in SaveContainer fails before reserve.
            var aliasSave = BuildSave(fErr, includeContent: false, MakeItem(810, aliasSlot, beltSlot: 1));
            string aliasDigest = BitConverter.ToString(M5HashBytes(fErr.Initial[fErr.Primary])).Replace("-", "");
            Guid aliasAttempt = Guid.NewGuid();
            var canonicalOnlyGroups = MakeGroupArray(MakeGroup(ordinaryGuid, "Fishing", "Rod", 0x11112222UL, ordinarySavedSlot));
            object aliasPose = fromPose.Invoke(null, new object[] { aliasSave, aliasDigest, 0,
                ZeroPoseVec(), IdentityPoseRot() });
            poseType.GetProperty("Prefabs", AnyMember).SetValue(aliasPose,
                createSnapshot.Invoke(null, new object[] { aliasSave, aliasDigest, aliasAttempt, canonicalOnlyGroups, anonCaps, Array.Empty<string>() }));
            using (var pending = (IDisposable)prepareHost.Invoke(null, new object[] {
                Path.GetDirectoryName(fErr.Primary), fErr.Primary, M5SoloFixture.Slot, fErr.ConfigPath,
                M5SoloFixture.ProfileSlot, fErr.Owner, fErr.StageRoot, "Alias Fail", errOwnerRoot,
                (Func<bool>)(() => true), null, aliasPose, aliasAttempt }))
            {
                M5SoloRefuses(() => fErr.Stage(pending), "Unknown item prefab #" + aliasSlot);
            }
            Assert(!Directory.EnumerateFileSystemEntries(fErr.StageRoot).Any(), "excluded alias failure must abort before reserve");

            // 4b. Duplicate owner / duplicate slot / wire limit / duplicate legacy map fail before reserve.
            M5SoloRefuses(() => planMethod.Invoke(null, new object[] {
                new[] { ordinarySavedSlot },
                MakeGroupArray(
                    MakeGroup(ordinaryGuid, "A", "A", 1UL, ordinarySavedSlot),
                    MakeGroup(ordinaryGuid.ToUpperInvariant(), "B", "B", 2UL, ordinarySiblingSlot)),
                anonCaps, Array.Empty<string>(), null, true }), "Invalid prefab group");
            M5SoloRefuses(() => planMethod.Invoke(null, new object[] {
                new[] { ordinarySavedSlot },
                MakeGroupArray(
                    MakeGroup(ordinaryGuid, "A", "A", 1UL, ordinarySavedSlot),
                    MakeGroup("example.other", "B", "B", 2UL, ordinarySavedSlot)),
                MakeCapArray(MakeCap(ordinaryGuid, ordinaryVersion), MakeCap("example.other", "1.0")),
                Array.Empty<string>(), null, true }), "duplicate prefab slot");
            M5SoloRefuses(() => planMethod.Invoke(null, new object[] {
                new[] { apiSavedSlot },
                MakeGroupArray(MakeGroup(apiGuid, "API", "Item", 1UL, apiSavedSlot)),
                MakeCapArray(MakeCap(apiGuid, apiPluginVersion)),
                new[] { apiMapSpec, apiMapSpec }, null, true }), "Invalid native item catalog requirement");

            // 4c. Replaced source digest and mismatched launch attempt fail before reserve.
            var validErrSave = BuildSave(fErr, includeContent: false, MakeItem(811, ordinarySavedSlot, beltSlot: 1));
            string validErrDigest = BitConverter.ToString(M5HashBytes(fErr.Initial[fErr.Primary])).Replace("-", "");
            Guid errAttempt = Guid.NewGuid();
            object errPose = fromPose.Invoke(null, new object[] { validErrSave, validErrDigest, 0,
                ZeroPoseVec(), IdentityPoseRot() });
            poseType.GetProperty("Prefabs", AnyMember).SetValue(errPose,
                createSnapshot.Invoke(null, new object[] { validErrSave, new string('B', 64), errAttempt, canonicalOnlyGroups, anonCaps, Array.Empty<string>() }));
            M5SoloRefuses(() => prepareHost.Invoke(null, new object[] {
                Path.GetDirectoryName(fErr.Primary), fErr.Primary, M5SoloFixture.Slot, fErr.ConfigPath,
                M5SoloFixture.ProfileSlot, fErr.Owner, fErr.StageRoot, "Bad Digest", errOwnerRoot,
                (Func<bool>)(() => true), null, errPose, errAttempt }), "changed after local item mod requirements");
            Assert(!Directory.EnumerateFileSystemEntries(fErr.StageRoot).Any(), "replaced source digest must abort before reserve");

            poseType.GetProperty("Prefabs", AnyMember).SetValue(errPose,
                createSnapshot.Invoke(null, new object[] { validErrSave, validErrDigest, errAttempt, canonicalOnlyGroups, anonCaps, Array.Empty<string>() }));
            M5SoloRefuses(() => prepareHost.Invoke(null, new object[] {
                Path.GetDirectoryName(fErr.Primary), fErr.Primary, M5SoloFixture.Slot, fErr.ConfigPath,
                M5SoloFixture.ProfileSlot, fErr.Owner, fErr.StageRoot, "Wrong Attempt", errOwnerRoot,
                (Func<bool>)(() => true), null, errPose, Guid.NewGuid() }), "do not belong to this host attempt");
            Assert(!Directory.EnumerateFileSystemEntries(fErr.StageRoot).Any(), "mismatched launch attempt must abort before reserve");

            // 4d. Sidecar budget exhaustion fails before reserve (no stage directory, no generation 1).
            var hookProp = packType.GetProperty("BeforeHostPrefabCatalogSaveForTest", AnyMember);
            var dbType = plugin.GetType("SailwindCoop.WorldServer.WorldDatabase", true);
            var cpType = plugin.GetType("SailwindCoop.WorldServer.CheckpointWriter", true);
            var hasRoom = cpType.GetMethod("HasSidecarRoom", AnyMember);
            var dbParam = Expression.Parameter(dbType, "db");
            var filler = new SidecarFiller(dbType.GetField("Sidecars"), hasRoom);
            var fillDelegate = Expression.Lambda(hookProp.PropertyType,
                Expression.Call(Expression.Constant(filler), typeof(SidecarFiller).GetMethod(nameof(SidecarFiller.Fill), AnyMember), dbParam),
                dbParam).Compile();
            hookProp.SetValue(null, fillDelegate);
            try
            {
                using var pending = (IDisposable)prepareHost.Invoke(null, new object[] {
                    Path.GetDirectoryName(fErr.Primary), fErr.Primary, M5SoloFixture.Slot, fErr.ConfigPath,
                    M5SoloFixture.ProfileSlot, fErr.Owner, fErr.StageRoot, "Full Sidecars", errOwnerRoot,
                    (Func<bool>)(() => true), null, errPose, errAttempt });
                M5SoloRefuses(() => fErr.Stage(pending), "Not enough checkpoint space");
            }
            finally { hookProp.SetValue(null, null); }
            Assert(!Directory.EnumerateFileSystemEntries(fErr.StageRoot).Any(),
                "sidecar budget exhaustion must abort before reserving stage or writing generation 1");

            // 5. Ordinary private-file import (PrepareForEmbeddedWithCatalog without sourcePose) is unchanged.
            var fPlain = new M5SoloFixture(plugin, save, Path.Combine(shortRoot.Path, "plain"));
            string plainOwnerRoot = Path.Combine(fPlain.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(plainOwnerRoot);
            BuildSave(fPlain, includeContent: true,
                MakeItem(820, kemySlot, beltSlot: -1),
                MakeItem(821, contentSlot, beltSlot: 3));
            string plainStage;
            using (var plain = (IDisposable)preparePlain.Invoke(null, new object[] {
                Path.GetDirectoryName(fPlain.Primary), fPlain.Primary, M5SoloFixture.Slot, fPlain.ConfigPath,
                M5SoloFixture.ProfileSlot, fPlain.Owner, fPlain.StageRoot, "Plain File Import", plainOwnerRoot,
                (Func<bool>)(() => true), contentCatalogBytes }))
            {
                plainStage = fPlain.Stage(plain);
            }
            var plainCfgArgs = new object[] { Path.Combine(plainStage, "server.config.json"), null, null };
            Assert((bool)configType.GetMethod("TryLoadReadOnlyFromFile", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, plainCfgArgs), "plain private-file import config loads");
            var plainReqs = (List<string>)configType.GetField("RequiredModGuids").GetValue(plainCfgArgs[1]);
            object plainDb = fPlain.Read(plainStage)[1];
            Assert(plainReqs.SequenceEqual(new[] { kemyGuid }, StringComparer.OrdinalIgnoreCase) &&
                !((IDictionary)M5SoloField(plainDb, "Sidecars")).Contains("world:allowed_prefabs:v1"),
                "plain private-file import keeps bare Kemy requirement and does not synthesize live v1 catalog");

            // Plain private-file import still refuses unknown third-party item prefabs before reserve.
            var fPlainBad = new M5SoloFixture(plugin, save, Path.Combine(shortRoot.Path, "plain-bad"));
            string plainBadOwnerRoot = Path.Combine(fPlainBad.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(plainBadOwnerRoot);
            BuildSave(fPlainBad, includeContent: false, MakeItem(822, ordinarySavedSlot, beltSlot: 1));
            using (var plainBad = (IDisposable)preparePlain.Invoke(null, new object[] {
                Path.GetDirectoryName(fPlainBad.Primary), fPlainBad.Primary, M5SoloFixture.Slot, fPlainBad.ConfigPath,
                M5SoloFixture.ProfileSlot, fPlainBad.Owner, fPlainBad.StageRoot, "Plain Bad", plainBadOwnerRoot,
                (Func<bool>)(() => true), null }))
            {
                M5SoloRefuses(() => fPlainBad.Stage(plainBad), "Unknown item prefab #" + ordinarySavedSlot);
            }
            Assert(!Directory.EnumerateFileSystemEntries(fPlainBad.StageRoot).Any(),
                "plain private-file import must still refuse unknown item prefabs before reserve");
        });
    }

    private sealed class SidecarFiller
    {
        private readonly FieldInfo _sidecars;
        private readonly MethodInfo _hasRoom;
        internal SidecarFiller(FieldInfo sidecars, MethodInfo hasRoom) { _sidecars = sidecars; _hasRoom = hasRoom; }
        internal void Fill(object db)
        {
            var dict = (IDictionary)_sidecars.GetValue(db);
            int i = 0;
            while ((bool)_hasRoom.Invoke(null, new object[] { db, 1 }))
                dict["smoke:fill-" + i++] = Array.Empty<byte>();
        }
    }
}
