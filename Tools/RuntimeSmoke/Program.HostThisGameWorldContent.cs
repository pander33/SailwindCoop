using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using Mono.Cecil;

internal static partial class Program
{
    private sealed class ShortHostContentRoot : IDisposable
    {
        internal readonly string Path;
        internal ShortHostContentRoot()
        {
            string temp = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            Path = System.IO.Path.Combine(temp, "hc-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Assert(System.IO.Path.GetDirectoryName(Path) == temp && !Directory.Exists(Path), "unsafe test root");
            Directory.CreateDirectory(Path);
        }
        public void Dispose() => Directory.Delete(Path, true);
    }

    // A real native SaveContainer with the installed Herald starter contract, not the player's save.
    private static void RunHostThisGameWorldContentTests(string root)
    {
        Test("HostThisGame: exact Solo pose maps imported hull and survives cold title synthesis", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                using var shortRoot = new ShortHostContentRoot();
                var f = new M5SoloFixture(plugin, save, shortRoot.Path);
                object source;
                using (var stream = File.OpenRead(f.Primary)) source = new BinaryFormatter().Deserialize(stream);
                var objects = save.GetField("savedObjects");
                var rows = (IList)Activator.CreateInstance(objects.FieldType);
                var rowType = objects.FieldType.GetGenericArguments()[0];
                object Row(int scene, bool owned, float x, float y, float z, float qy, float qw)
                {
                    var row = FormatterServices.GetUninitializedObject(rowType);
                    rowType.GetField("sceneIndex").SetValue(row, scene);
                    rowType.GetField("extraSetting").SetValue(row, owned);
                    rowType.GetField("position").SetValue(row, Activator.CreateInstance(rowType.GetField("position").FieldType, x, y, z));
                    rowType.GetField("rotation").SetValue(row, Activator.CreateInstance(rowType.GetField("rotation").FieldType, 0f, qy, 0f, qw));
                    if (owned)
                    {
                        var customization = rowType.GetField("customization");
                        customization.SetValue(row, FormatterServices.GetUninitializedObject(customization.FieldType));
                    }
                    return row;
                }
                const float s = .70710678f;
                rows.Add(Row(0, false, -12005f, 7f, 8000f, s, -s));
                rows.Add(Row(20, true, -12000f, 4f, 8000f, 1f, 0f));
                objects.SetValue(source, rows);
                string homeVendor=Environment.GetEnvironmentVariable("SAILWIND_PLAYERHOME_VENDOR_DLL");
                object floor=null;
                if (!string.IsNullOrEmpty(homeVendor))
                {
                    var pf=save.GetField("savedPrefabs"); var pp=(IList)Activator.CreateInstance(pf.FieldType);
                    var t=pf.FieldType.GetGenericArguments()[0]; floor=FormatterServices.GetUninitializedObject(t);
                    void Field(string n, object v)=>t.GetField(n).SetValue(floor,v);
                    Field("instanceId",7133); Field("prefabIndex",89); Field("itemHealth",.625f); Field("itemAmount",3f);
                    Field("inventorySlot",-1); Field("itemParentObject",0); Field("itemMissionIndex",-1); Field("isSold",true);
                    Field("position",Activator.CreateInstance(t.GetField("position").FieldType,200f,3f,100f));
                    Field("rotation",Activator.CreateInstance(t.GetField("rotation").FieldType,0f,0f,0f,1f));
                    pp.Add(floor); pf.SetValue(source,pp);
                }
                using (var output = File.Create(f.Primary)) new BinaryFormatter().Serialize(output, source);
                f.Initial[f.Primary] = File.ReadAllBytes(f.Primary);
                string ownerRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
                Directory.CreateDirectory(ownerRoot);
                string digest = BitConverter.ToString(M5HashBytes(f.Initial[f.Primary])).Replace("-", "");
                var poseType = plugin.GetType("SailwindCoop.Sync.HostThisGameSourcePose", true);
                var from = poseType.GetMethod("FromSavedPose", AnyMember);
                var vt = from.GetParameters()[3].ParameterType;
                var qt = from.GetParameters()[4].ParameterType;
                object offset = Activator.CreateInstance(vt, 1f, 0f, 2f);
                object rot = Activator.CreateInstance(qt, 0f, s, 0f, s);
                object Pose(int vessel, string hash = null) => from.Invoke(null, new object[] { source, hash ?? digest, vessel, offset, rot });
                void Near(object pos, float x, float y, float z)
                {
                    Assert(Math.Abs((float)M5SoloField(pos, "x") - x) < .02f &&
                        Math.Abs((float)M5SoloField(pos, "y") - y) < .02f &&
                        Math.Abs((float)M5SoloField(pos, "z") - z) < .02f, "owner pose component mismatch");
                }
                var shore = Pose(0);
                Near(M5SoloField(shore, "Position"), -12005f, 7f, 8000f); // swimmer or pier near the same hull remains world-space
                var pose = Pose(20);
                Near(M5SoloField(pose, "Position"), 2f, 3f, 4f);
                rows.Add(Row(20, true, -12001f, 4f, 8000f, 1f, 0f));
                M5SoloRefuses(() => Pose(20), "ambiguous");
                rows.RemoveAt(2);
                var prepare = plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true).GetMethod("PrepareHostThisGame", M5SoloStatic);
                Assert(prepare.GetParameters().Length == 13, "A confirmed fresh retry must carry its own world-attempt nonce, separate from the unchanged save digest.");
                Guid attempt = Guid.NewGuid();
                IDisposable Prepare(object approval, Guid? nonce = null, byte[] catalog = null) => (IDisposable)prepare.Invoke(null, new object[] {
                    Path.GetDirectoryName(f.Primary), f.Primary, M5SoloFixture.Slot, f.ConfigPath,
                    M5SoloFixture.ProfileSlot, f.Owner, f.StageRoot, "Exact host pose", ownerRoot,
                    (Func<bool>)(() => true), catalog, approval, nonce ?? attempt });
                M5SoloRefuses(() => Prepare(Pose(20, new string('A', 64))), "slot changed");
                Assert(!Directory.EnumerateFileSystemEntries(f.StageRoot).Any(), "invalid pose approval reserved a stage");
                M5SoloDeliveryFixture Stage(Guid nonce, byte[] catalog = null)
                {
                    using var approved = Prepare(pose, nonce, catalog);
                    var preview = f.Preview(approved);
                    return new M5SoloDeliveryFixture(f.Stage(approved), ownerRoot,
                        (Guid)M5SoloField(preview, "WorldId"), (string)M5SoloField(preview, "SourceDigest"),
                        (string)M5SoloField(preview, "SourcePathPin"));
                }
                void Activate(M5SoloDeliveryFixture cut, bool retire = false)
                {
                    using (var delivery = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(delivery) == "Delivered", "fresh attempt delivery");
                    using (var activation = M5SoloPrepareActivation(f, cut))
                    {
                        Assert(M5SoloActivate(f, activation) == "Activated", "fresh attempt activation");
                        string parent = Path.GetDirectoryName(cut.Stage), left = Path.Combine(parent, ".solo-completed-" + Guid.NewGuid().ToString("N")),
                            foreign = Path.Combine(parent, ".solo-completed-notes");
                        if (retire)
                        {
                            Directory.CreateDirectory(Path.Combine(left, "part")); File.WriteAllText(Path.Combine(left, "part", "rest"), "x");
                            Directory.CreateDirectory(foreign);
                        }
                        if(retire) Assert((bool)activation.GetType().GetMethod("TryRetireCompletedHostStage",AnyMember).Invoke(activation,null) &&
                            !Directory.Exists(cut.Stage) && Directory.Exists(cut.Destination), "verified fresh stage alone is retired");
                        if (retire)
                        {
                            Assert(!Directory.Exists(left) && Directory.Exists(foreign), "an interrupted cleanup is finished, other names stay");
                            Directory.Delete(foreign);
                        }
                    }
                }
                var first = Stage(attempt, T08CatalogStorageJson); Activate(first, retire:true);
                var firstImage = M5SoloSnapshot(first.Destination);
                // With the optional genuine vendor DLL, the second run exercises the actual T08
                // private stage -> delivered -> activated path with the extra required layout bits.
                const string houseId="tavern@32220_-5702";
                if (!string.IsNullOrEmpty(homeVendor))
                {
                    var vendor=Assembly.LoadFrom(Path.GetFullPath(homeVendor));
                    var house=Activator.CreateInstance(vendor.GetType("PlayerHome.SaveData",true));
                    ((IList)house.GetType().GetField("ownedIds").GetValue(house)).Add(houseId);
                    var warehouse=Activator.CreateInstance(vendor.GetType("PlayerHome.Warehouse",true));
                    warehouse.GetType().GetField("homeId").SetValue(warehouse,houseId);
                    var item=Activator.CreateInstance(vendor.GetType("PlayerHome.StoredItem",true));
                    item.GetType().GetField("prefab").SetValue(item,"test crate");
                    using (var stream=new MemoryStream()) {
                        new BinaryFormatter().Serialize(stream,floor);
                        item.GetType().GetField("blob").SetValue(item,Convert.ToBase64String(stream.ToArray()));
                    }
                    ((IList)warehouse.GetType().GetField("items").GetValue(warehouse)).Add(item);
                    ((IList)house.GetType().GetField("warehouses").GetValue(house)).Add(warehouse);
                    string dir=Path.Combine(Path.GetDirectoryName(f.Primary),"slot"+M5SoloFixture.Slot);
                    Directory.CreateDirectory(dir);
                    string file=Path.Combine(dir,"com.yourname.playerhome.save");
                    using (var stream=File.Create(file)) new BinaryFormatter().Serialize(stream,house);
                    f.Initial[file]=File.ReadAllBytes(file);
                    var pin=plugin.GetType("SailwindCoop.Sync.PlayerHomeSoloPin",true).GetMethod("CaptureNative",AnyMember)
                        .Invoke(null,new object[]{f.Primary,M5SoloFixture.Slot,house,vendor,source});
                    pose.GetType().GetProperty("Home",AnyMember).SetValue(pose,pin);
                }
                Guid retry = Guid.NewGuid(); var second = Stage(retry, T08CatalogStorageJson);
                Assert(first.World != second.World && first.Digest == second.Digest && string.Equals(first.Digest, digest, StringComparison.OrdinalIgnoreCase) &&
                    first.Destination != second.Destination, "same digest silently continued the old imported world");
                string receiptPath = Path.Combine(second.Stage, ".world-pack-solo-import");
                byte[] receipt = File.ReadAllBytes(receiptPath);
                var fields = Encoding.ASCII.GetString(receipt).Split('\n');
                Assert(fields.Length == 16 && fields[0] == "SWSO4" && fields[14] == retry.ToString("N") &&
                    fields[13] == BitConverter.ToString(M5HashBytes(T08CatalogStorageJson)).Replace("-", ""), "fresh attempt identity or catalog absent from exact receipt");
                fields[14] = attempt.ToString("N"); File.WriteAllText(receiptPath, string.Join("\n", fields), Encoding.ASCII);
                M5SoloRefuses(() => { using var denied = M5SoloPrepareActivation(f, second); }, "not bound to this exact slot");
                File.WriteAllBytes(receiptPath, receipt); Activate(second);
                Assert(M5SoloSameFiles(first.Destination, firstImage), "second attempt modified the previous activated world");
                f.Core("EmbeddedOwnedWorld").GetMethod("SelectCurrent", M5SoloStatic).Invoke(null, new object[] { ownerRoot, first.World, f.Key });
                f.Core("EmbeddedOwnedWorld").GetMethod("SelectCurrent", M5SoloStatic).Invoke(null, new object[] { ownerRoot, second.World, f.Key });
                var scan = plugin.GetType("SailwindCoop.Runtime.HostPreviewSoloImport", true).GetMethod("RequireNoPendingReceipt", M5SoloStatic);
                var interrupted = Stage(Guid.NewGuid()); // no catalog; deliberately do not deliver or activate
                var interruptedImage = M5SoloSnapshot(interrupted.Stage);
                var noCatalog = File.ReadAllText(Path.Combine(interrupted.Stage, ".world-pack-solo-import"), Encoding.ASCII).Split('\n');
                Assert(noCatalog[0] == "SWSO4" && noCatalog[13] == "-", "canonical missing catalog sentinel");
                // Model the retained evidence left by earlier successful host attempts. Preflight
                // checks only the receipt and fence; no historic world snapshot is needed here.
                var derive=f.Core("SoloActiveProof").GetMethod("DeriveHostAttemptWorldId",AnyMember);
                var pinPath=f.Core("StoppedWorldPackProof").GetMethod("PathPin",AnyMember);
                string Pin(string path)=>(string)pinPath.Invoke(null,new object[]{path});
                for(int i=0;i<257;i++)
                {
                    var history=(string[])noCatalog.Clone(); Guid nonce=Guid.NewGuid();
                    Guid id=(Guid)derive.Invoke(null,new object[]{M5SoloFixture.Slot,f.Owner,history[10].ToLowerInvariant(),nonce});
                    history[4]=id.ToString("N");history[14]=nonce.ToString("N");
                    string stage=Path.Combine(f.StageRoot,".world-pack-stage-"+id.ToString("N")), dest=Path.Combine(ownerRoot,id.ToString("N"));
                    history[7]=Pin(stage);history[9]=Pin(dest);Directory.CreateDirectory(stage);Directory.CreateDirectory(dest);
                    string proof=string.Join("\n",history);
                    File.WriteAllText(Path.Combine(stage,".world-pack-solo-import"),proof,Encoding.ASCII);
                    File.WriteAllText(Path.Combine(dest,".world-pack-activated"),proof,Encoding.ASCII);
                    const string fence=".world-pack-staged";
                    File.Copy(Path.Combine(interrupted.Stage,fence),Path.Combine(stage,fence));
                    File.Copy(Path.Combine(interrupted.Stage,fence),Path.Combine(dest,fence));
                }
                scan.Invoke(null, new object[] { f.StageRoot, ownerRoot, f.Primary, f.Key, M5SoloFixture.Slot, M5SoloFixture.ProfileSlot, f.Owner });
                Assert(M5SoloSameFiles(interrupted.Stage, interruptedImage), "new confirmation rewrote interrupted T08 evidence");
                object state = f.Read(second.Stage)[1];
                if (!string.IsNullOrEmpty(homeVendor)) Assert((bool)f.Core("PlayerHomeDeeds").GetMethod("MatchesSoloTitles",AnyMember)
                    .Invoke(null,new object[]{state,f.Owner,new[]{houseId}}), "genuine native deed and owner survived actual hosted genesis/delivery/activation");
                var readResume = f.Core("VanillaOwnerImport").GetMethod("TryReadHostResume", M5SoloStatic);
                var args = new object[] { state, f.Owner, null };
                Assert((bool)readResume.Invoke(null, args), "staged owner-only support was not recovered");
                object owner = args[2];
                Assert(!(bool)readResume.Invoke(null, new object[] { state, Guid.NewGuid(), null }), "guest obtained private host pose");
                Near(M5SoloField(owner, "SupportPos"), 2f, 3f, 4f);
                var vessels = (IDictionary)M5SoloField(state, "Vessels");
                Guid vesselId = (Guid)M5SoloField(owner, "SupportVesselId");
                Assert(vesselId != Guid.Empty && vessels.Contains(vesselId) &&
                    (ushort)M5SoloField(owner, "SupportBoatIndex") == 20, "owner pose not bound to the exact imported GUID");
                // Model the committed server bootstrap. No native scene, cache or registry exists here.
                owner.GetType().GetField("HasCompletedInitialSpawn").SetValue(owner, true);
                var boot = Activator.CreateInstance(f.Core("JoinBootstrapData"));
                boot.GetType().GetField("Player").SetValue(boot, owner);
                ((IList)boot.GetType().GetField("Vessels").GetValue(boot)).Add(vessels[vesselId]);
                var target = FormatterServices.GetUninitializedObject(save);
                var newRows = (IList)Activator.CreateInstance(objects.FieldType);
                newRows.Add(Row(0, false, 1f, 2f, 3f, 0f, 1f));
                objects.SetValue(target, newRows);
                poseType.GetMethod("ApplyToSynthesized", AnyMember).Invoke(pose, new object[] { target, boot });
                Near(rowType.GetField("position").GetValue(newRows[0]), -12005f, 7f, 8000f);
                var writtenRotation = rowType.GetField("rotation").GetValue(newRows[0]);
                float dot = (float)M5SoloField(writtenRotation, "y") * s - (float)M5SoloField(writtenRotation, "w") * s;
                Assert(Math.Abs(dot) > .9999f, "cold title reconstruction did not preserve saved rotation");
                owner.GetType().GetField("SupportPos").SetValue(owner, Activator.CreateInstance(vt, 2f, 8f, 4f));
                M5SoloRefuses(() => poseType.GetMethod("ApplyToSynthesized", AnyMember).Invoke(pose, new object[] { target, boot }),
                    "server did not commit");
                f.AssertOriginals();
            }));
        Test("HostThisGame: exact co-op owner actor cannot be silently replaced between consent and delayed import", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                var f = new M5SoloFixture(plugin, save, Path.Combine(root, "owner-pin"));
                var pinType = plugin.GetType("SailwindCoop.Runtime.HostThisGameOwnerPin");
                Assert(pinType != null, "T08 must pin the actual co-op identity or explicit vacancy at consent");
                object Capture(int profile) => Activator.CreateInstance(pinType, AnyMember, null,
                    new object[] { f.ConfigPath, Path.GetDirectoryName(f.Primary), profile }, null);
                void Current(object pin) => pinType.GetMethod("RequireCurrent", AnyMember).Invoke(pin, null);
                void Promote(object pin, string path, Guid actor, string publicKey) => pinType.GetMethod("AcceptCreated", AnyMember)
                    .Invoke(pin, new object[] { path, actor, publicKey });
                var present = Capture(M5SoloFixture.ProfileSlot);
                Current(present);
                var otherPath = Path.Combine(Path.GetDirectoryName(f.Key), "fixture-replacement.key");
                Guid other = f.MakeIdentity(otherPath);
                object key = f.Core("EmbeddedLocalOwnerPin").GetMethod("ReadExactPrimary", M5SoloStatic)
                    .Invoke(null, new object[] { otherPath });
                string publicKey = (string)key.GetType().GetProperty("PublicKey", M5SoloInstance).GetValue(key);
                File.Copy(otherPath, f.Key, overwrite: true);
                M5SoloRefuses(() => Current(present), "identity changed");
                M5SoloRefuses(() => Promote(present, f.Key, other, publicKey), "identity changed");
                File.WriteAllBytes(f.Key, f.Initial[f.Key]);
                Current(present);
                // The exact same selected profile index/root stays vacant until our own successful initializer.
                int vacantSlot = M5SoloFixture.ProfileSlot + 1;
                string vacantPath = Path.Combine(Path.GetDirectoryName(f.Key), "coop_identity." + vacantSlot + ".key");
                string staleCharacter = Path.Combine(Path.GetDirectoryName(f.Primary), "coop_profile." + vacantSlot + ".dat");
                byte[] stale = { 12, 14, 81 };
                File.WriteAllBytes(staleCharacter, stale);
                M5SoloRefuses(() => Capture(vacantSlot), "requires recovery");
                Assert(File.ReadAllBytes(staleCharacter).SequenceEqual(stale), "vacant-owner preflight changed existing character evidence");
                File.Delete(staleCharacter);
                string display = Path.Combine(Path.GetDirectoryName(f.Key), "player-identity." + vacantSlot + ".txt");
                File.WriteAllText(display, Guid.NewGuid().ToString("N"));
                var vacant = Capture(vacantSlot);
                Current(vacant); // a lone canonical display identity is not a co-op actor
                File.WriteAllBytes(staleCharacter, stale);
                M5SoloRefuses(() => Current(vacant), "requires recovery");
                File.Delete(staleCharacter);
                Current(vacant);
                File.Copy(otherPath, vacantPath);
                M5SoloRefuses(() => Current(vacant), "identity changed");
                M5SoloRefuses(() => Promote(vacant, otherPath, other, publicKey), "identity changed");
                M5SoloRefuses(() => Promote(vacant, vacantPath, Guid.NewGuid(), publicKey), "identity changed");
                // Model the exclusively created profile result returned by FirstProfile to Poll.
                Promote(vacant, vacantPath, other, publicKey);
                Current(vacant);
                M5SoloRefuses(() => Promote(vacant, vacantPath, other, publicKey), "identity changed");
                File.Delete(vacantPath);
                string backup = vacantPath + ".bak";
                File.Copy(otherPath, backup);
                M5SoloRefuses(() => Capture(vacantSlot), "identity");
                Assert(!Directory.EnumerateFileSystemEntries(f.StageRoot).Any(), "identity validation reserved an import");
                f.AssertOriginals();
            }));
        Test("HostThisGame: only the owned FirstProfile completion can promote a captured vacant owner", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var main = dll.MainModule;
            var flow = main.GetType("SailwindCoop.Runtime.HostPreviewSoloImport");
            var run = main.GetType("SailwindCoop.Runtime.CoopBehaviour").NestedTypes.Single(t => t.Name == "SoloHostRun");
            bool Calls(MethodDefinition m, string n) => m.HasBody && m.Body.Instructions
                .Any(i => i.Operand is MethodReference c && c.Name == n);
            var promotion = main.GetTypes().SelectMany(t => t.Methods).Where(m => Calls(m, "AcceptCreated") &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference c &&
                    c.DeclaringType.Name == "HostThisGameOwnerPin" && c.Name == "AcceptCreated")).ToArray();
            Assert(promotion.Length == 1 && promotion[0].DeclaringType == flow && promotion[0].Name == "Poll" &&
                Calls(promotion[0], "ConfirmOnMainThread"), "vacancy promoted without exact exclusive profile creation");
            Assert(flow.NestedTypes.Single(t => t.Name == "Source").Methods.Any(m => m.Name == "FromMenu" &&
                Calls(m, "RequireObserved")) &&
                Calls(run.Methods.Single(m => m.Name == "Current"), "RequireOwnerMatches") &&
                Calls(run.Methods.Single(m => m.Name == "Start"), "RequireCurrent"),
                "owner pin must cover consent, save/departure, delayed Inspect and the final launch");
        });
        Test("HostThisGame catalog: only explicit T08 consent acquires catalog authority, with recheck before saving and owner start", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var main = dll.MainModule;
            var selection = main.GetType("SailwindCoop.Runtime.HostThisGameSelection");
            var coop = main.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var run = coop.NestedTypes.Single(t => t.Name == "SoloHostRun");
            var importer = main.GetType("SailwindCoop.Runtime.HostPreviewSoloImport");
            var source = importer.NestedTypes.Single(t => t.Name == "Source");
            bool Calls(MethodDefinition m, string name) => m.HasBody && m.Body.Instructions
                .Any(i => i.Operand is MethodReference c && c.Name == name);
            MethodDefinition Find(TypeDefinition t, string n) => t.Methods.Single(m => m.Name == n);
            Assert(selection.Methods.Any(m => m.IsConstructor && Calls(m, "CaptureHostThisGameCatalog")) &&
                Calls(Find(run, "Current"), "RequireCatalogMatches") &&
                Calls(Find(run, "Start"), "RequireHostThisGameCatalogCurrent"),
                "catalog policy must be captured on explicit loaded-scene consent, checked before save/unload and rechecked for owner start");
            Assert(Calls(Find(run, "BeforeUnload"), "RequireHostThisGameNativePrefabs") &&
                Calls(Find(run, "BeforeUnload"), "CaptureHostThisGamePrefabApproval") &&
                Calls(Find(run, "Start"), "ReapplyHostThisGamePrefabApproval") &&
                Calls(Find(run, "Start"), "RequireHostThisGameNativePrefabs"),
                "capture exact surviving native prefab templates before closing the Solo scene, rebind only those, and verify before the owner start");
            Assert(Calls(Find(source, "Advance"), "PrepareHostThisGame") &&
                Calls(Find(source, "Advance"), "PrepareForEmbeddedWithCatalog") &&
                Calls(Find(source, "Advance"), "PrepareForEmbedded") &&
                !Calls(Find(importer, "Dispatch"), "CaptureHostThisGameCatalog"),
                "only T08 selects catalog-aware import; workers cannot observe mutable Unity catalog declarations");
            Assert(main.GetTypes().SelectMany(t => t.Methods).Where(m => Calls(m, "CaptureHostThisGameCatalog") &&
                m.DeclaringType.Namespace == "SailwindCoop.Runtime").All(m => m.DeclaringType == selection ||
                    m.DeclaringType == run && m.Name == "RequireCatalogMatches"), "catalog authoring escaped explicit confirmation/save path");
        });
        Test("HostThisGame catalog: malformed starter identity, custody and fields fail before stage reservation", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                const int starter = 24640;
                const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
                const string mark = "sailwind.world-content.starter-belt." + guid + "." + key;
                var author = new HostContentCatalogFixture(plugin);
                byte[] catalog = author.Build(author.Package(guid, "1.0.0", 2,
                    new[] { Tuple.Create(key, starter, starter, 1) }, 1099841776u, 1099705193u));
                var prepare = plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true)
                    .GetMethod("PrepareForEmbeddedWithCatalog", M5SoloStatic);
                Assert(prepare != null, "Catalog-aware private Solo transfer is not implemented");
                FieldInfo prefabs = save.GetField("savedPrefabs");
                var prefab = prefabs.FieldType.GetGenericArguments()[0];
                void Set(object row, string n, object v) => prefab.GetField(n).SetValue(row, v);
                object Item(int instance, int id, int slot, int crate = 0)
                {
                    var item = FormatterServices.GetUninitializedObject(prefab);
                    Set(item, "instanceId", instance); Set(item, "prefabIndex", id); Set(item, "inventorySlot", slot);
                    Set(item, "crateId", crate); Set(item, "itemMissionIndex", -1);
                    Set(item, "itemHealth", .75f); Set(item, "itemAmount", 1f);
                    Set(item, "rotation", Activator.CreateInstance(prefab.GetField("rotation").FieldType, 0f, 0f, 0f, 1f));
                    return item;
                }
                int index = 0;
                foreach (string fault in new[] { "duplicate id", "duplicate belt starter first", "duplicate belt vanilla first",
                    "out of range belt", "negative slot", "belt with crate parent", "belt with object parent",
                    "NaN health", "NaN amount", "NaN extra", "overflow rotation",
                    "missing crate", "duplicate crate", "skipped crate parent", "unknown mod item" })
                {
                    var f = new M5SoloFixture(plugin, save, Path.Combine(root, "bad" + index++));
                    object native;
                    using (var input = File.OpenRead(f.Primary)) native = new BinaryFormatter().Deserialize(input);
                    ((Dictionary<string, string>)save.GetField("modData").GetValue(native))[mark] = "24640";
                    var list = (IList)Activator.CreateInstance(prefabs.FieldType);
                    var mainItem = Item(701, starter, 2);
                    list.Add(mainItem);
                    switch (fault)
                    {
                        case "unknown mod item": list.Add(Item(702, 43052, -1)); break;
                        case "duplicate id": list.Add(Item(701, 5, 1)); break;
                        case "duplicate belt starter first": list.Add(Item(702, 5, 2)); break;
                        case "duplicate belt vanilla first": list.Insert(0, Item(702, 5, 2)); break;
                        case "out of range belt": Set(mainItem, "inventorySlot", 99); break;
                        case "negative slot": Set(mainItem, "inventorySlot", -2); break;
                        case "belt with crate parent": Set(mainItem, "crateId", 800); list.Add(Item(800, 5, -1)); break;
                        case "belt with object parent": Set(mainItem, "itemParentObject", 200); break;
                        case "overflow rotation":
                            Set(mainItem, "rotation", Activator.CreateInstance(prefab.GetField("rotation").FieldType,
                                float.MaxValue, float.MaxValue, 0f, 1f)); break;
                        case "NaN health": Set(mainItem, "itemHealth", float.NaN); break;
                        case "NaN amount": Set(mainItem, "itemAmount", float.NaN); break;
                        case "NaN extra": Set(mainItem, "extraValue0", float.NaN); break;
                        case "missing crate": Set(mainItem, "crateId", 800); Set(mainItem, "inventorySlot", -1); break;
                        case "duplicate crate":
                            Set(mainItem, "crateId", 800); Set(mainItem, "inventorySlot", -1);
                            list.Add(Item(800, 5, -1)); list.Add(Item(800, 5, -1)); break;
                        case "skipped crate parent":
                            Set(mainItem, "crateId", 800); Set(mainItem, "inventorySlot", -1);
                            list.Add(Item(802, 5, 1)); list.Add(Item(800, 5, 1)); break;
                    }
                    prefabs.SetValue(native, list);
                    using (var output = File.Create(f.Primary)) new BinaryFormatter().Serialize(output, native);
                    f.Initial[f.Primary] = File.ReadAllBytes(f.Primary);
                    string ownedRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
                    Directory.CreateDirectory(ownedRoot);
                    using var pending = (IDisposable)prepare.Invoke(null, new object[] {
                        Path.GetDirectoryName(f.Primary), f.Primary, M5SoloFixture.Slot, f.ConfigPath, M5SoloFixture.ProfileSlot,
                        f.Owner, f.StageRoot, "Malformed content fixture", ownedRoot, (Func<bool>)(() => true), catalog });
                    M5SoloRefuses(() => f.Stage(pending), fault == "unknown mod item" ? "Unknown item prefab #43052" : "World Content");
                    Assert(!Directory.EnumerateFileSystemEntries(f.StageRoot).Any() &&
                        !Directory.EnumerateFileSystemEntries(ownedRoot).Any(), fault + " reserved a malformed world");
                    f.AssertOriginals();
                }
            }));
        Test("HostThisGame catalog: explicitly verified starter survives native stage, delivery, activation and ordinary owner open", () =>
            WithVanillaSaveTypes((plugin, save) =>
            {
                const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
                const string marker = "sailwind.world-content.starter-belt." + guid + "." + key;
                const int prefabId = 24640, itemId = 721, otherPrefab = 24646, otherId = 722;
                const int hullScene = 20, crateId = 723, cratePrefab = 30;
                // The offline private import has a numeric map for Navigation Tools. Other
                // third-party slots require a verified live owner or an explicit catalog.
                int[] ordinaryModPrefabs = { 830, 831, 832, 830 };
                const string otherGuid = "com.example.sailwind.tools", otherKey = "other-tool";
                const string otherMarker = "sailwind.world-content.starter-belt." + otherGuid + "." + otherKey;
                // The long-stage budget has its own synthetic regression; this fixture exercises ordinary
                // PRO6 startup/backup whose independent path policy needs a shorter root.
                using var shortRoot = new ShortHostContentRoot();
                var f = new M5SoloFixture(plugin, save, shortRoot.Path);
                object solo;
                using (var original = File.OpenRead(f.Primary)) solo = new BinaryFormatter().Deserialize(original);
                var modData = (Dictionary<string, string>)save.GetField("modData").GetValue(solo);
                modData[marker] = prefabId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                modData[otherMarker] = otherPrefab.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var prefabs = save.GetField("savedPrefabs");
                var items = (IList)Activator.CreateInstance(prefabs.FieldType);
                var prefab = prefabs.FieldType.GetGenericArguments()[0];
                var scroll = FormatterServices.GetUninitializedObject(prefab);
                void Value(string name, object value) => prefab.GetField(name).SetValue(scroll, value);
                Value("instanceId", itemId); Value("prefabIndex", prefabId); Value("inventorySlot", 3);
                Value("itemMissionIndex", -1); Value("itemAmount", 1f); Value("itemHealth", 0.73f);
                Value("extraValue0", 0.23f);
                Type rotation = prefab.GetField("rotation").FieldType;
                Value("rotation", Activator.CreateInstance(rotation, 0f, 0f, 0f, 1f));
                items.Add(scroll);
                var other = FormatterServices.GetUninitializedObject(prefab);
                void Other(string name, object value) => prefab.GetField(name).SetValue(other, value);
                Other("instanceId", otherId); Other("prefabIndex", otherPrefab); Other("inventorySlot", -1);
                Other("crateId", crateId); Other("itemParentObject", hullScene);
                Other("itemMissionIndex", -1); Other("itemAmount", 1f); Other("itemHealth", 0.55f);
                Other("extraValue0", 0.78f); Other("rotation", Activator.CreateInstance(rotation, 0f, 0f, 0f, 1f));
                items.Add(other);
                var crate = FormatterServices.GetUninitializedObject(prefab);
                void Crate(string name, object value) => prefab.GetField(name).SetValue(crate, value);
                Crate("instanceId", crateId); Crate("prefabIndex", cratePrefab); Crate("inventorySlot", -1);
                Crate("itemParentObject", hullScene); Crate("itemMissionIndex", -1);
                Crate("itemAmount", 1f); Crate("itemHealth", .81f); Crate("rotation", Activator.CreateInstance(rotation, 0f, 0f, 0f, 1f));
                items.Add(crate);
                for (int i = 0; i < ordinaryModPrefabs.Length; i++)
                {
                    var legacy = FormatterServices.GetUninitializedObject(prefab);
                    void Field(string name, object value) => prefab.GetField(name).SetValue(legacy, value);
                    Field("instanceId", 730 + i); Field("prefabIndex", ordinaryModPrefabs[i]); Field("inventorySlot", -1);
                    Field("itemParentObject", hullScene); Field("crateId", (i % 2 == 0) ? crateId : 0);
                    Field("itemMissionIndex", -1); Field("itemAmount", (float)(i + 1));
                    Field("itemHealth", .9f - .05f * i); Field("extraValue0", .11f * (i + 1));
                    Field("rotation", Activator.CreateInstance(rotation, 0f, 0f, 0f, 1f));
                    items.Add(legacy);
                }
                prefabs.SetValue(solo, items);

                var objects = save.GetField("savedObjects");
                var ships = (IList)Activator.CreateInstance(objects.FieldType);
                var sceneObject = objects.FieldType.GetGenericArguments()[0];
                var hull = FormatterServices.GetUninitializedObject(sceneObject);
                sceneObject.GetField("sceneIndex").SetValue(hull, hullScene);
                sceneObject.GetField("extraSetting").SetValue(hull, true);
                var customization = sceneObject.GetField("customization");
                customization.SetValue(hull, FormatterServices.GetUninitializedObject(customization.FieldType));
                sceneObject.GetField("position").SetValue(hull, Activator.CreateInstance(sceneObject.GetField("position").FieldType, 100f, 0f, 200f));
                sceneObject.GetField("rotation").SetValue(hull, Activator.CreateInstance(rotation, 0f, 0f, 0f, 1f));
                ships.Add(hull); objects.SetValue(solo, ships);
                using (var output = File.Create(f.Primary)) new BinaryFormatter().Serialize(output, solo);
                f.Initial[f.Primary] = File.ReadAllBytes(f.Primary);
                string ownerRoot = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
                Directory.CreateDirectory(ownerRoot);
                using (var raw = f.PrepareForEmbedded(ownerRoot))
                    M5SoloRefuses(() => f.Stage(raw), "Catalog-aware Solo transfer is not supported");
                Assert(!Directory.EnumerateFileSystemEntries(f.StageRoot).Any(), "unverified import reserved a stage");
                f.AssertOriginals();

                var author = new HostContentCatalogFixture(plugin);
                byte[] catalog = author.Build(
                    author.Package(guid, "1.0.0", 2, new[] { Tuple.Create(key, prefabId, prefabId, 1) }, 1099841776u, 1099705193u),
                    author.Package(otherGuid, "2.0.0", 1, new[] { Tuple.Create(otherKey, otherPrefab, otherPrefab, 1) }));
                var prepare = plugin.GetType("SailwindCoop.Sync.PreparedSoloWorldImport", true)
                    .GetMethod("PrepareForEmbeddedWithCatalog", M5SoloStatic);
                Assert(prepare != null, "Catalog-aware private Solo transfer is not implemented");
                M5SoloDeliveryFixture cut;
                using (var verified = (IDisposable)prepare.Invoke(null, new object[] {
                    Path.GetDirectoryName(f.Primary), f.Primary, M5SoloFixture.Slot, f.ConfigPath, M5SoloFixture.ProfileSlot,
                    f.Owner, f.StageRoot, "Verified Herald fixture", ownerRoot, (Func<bool>)(() => true), catalog }))
                {
                    var intent = f.Preview(verified);
                    cut = new M5SoloDeliveryFixture(f.Stage(verified), ownerRoot, (Guid)M5SoloField(intent, "WorldId"),
                        (string)M5SoloField(intent, "SourceDigest"), (string)M5SoloField(intent, "SourcePathPin"));
                }
                byte[] digest = M5HashBytes(catalog);
                uint ModId(string g) => (uint)plugin.GetType("SailwindCoop.Net.ModIdHasher", true)
                    .GetMethod("ComputeModId").Invoke(null, new object[] { g });
                string Entitlement(string g, string k) => "world.content.v1.starter-belt." +
                    ModId(g).ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + "." + k + "." + f.Owner.ToString("N");
                string entitlement = Entitlement(guid, key), otherEntitlement = Entitlement(otherGuid, otherKey);
                string catalogLeaf = "world-content.v1.json";
                object st = f.Read(cut.Stage)[1];
                void CheckContent(object state)
                {
                    var sidecars = (IDictionary)M5SoloField(state, "Sidecars");
                    Assert(sidecars.Contains("world.content.v1.sha256") &&
                        ((byte[])sidecars["world.content.v1.sha256"]).SequenceEqual(digest), "catalog pin not in durable world");
                    foreach (string receipt in new[] { entitlement, otherEntitlement })
                        Assert(sidecars.Contains(receipt) && (byte[])sidecars[receipt] != null &&
                            BitConverter.ToUInt32((byte[])sidecars[receipt], 0) == 0,
                            "the bound Solo owner's already-used starter entitlement was not migrated: " + receipt);
                    var item = ((IDictionary)M5SoloField(state, "Items"))[(uint)itemId];
                    Assert(item != null && (int)M5SoloField(item, "PrefabIndex") == prefabId &&
                        Math.Abs((float)M5SoloField(item, "Health") - 0.73f) < 0.00001f &&
                        (float)M5SoloField(item, "Amount") == 1f &&
                        Math.Abs(((float[])M5SoloField(item, "ExtraValues"))[0] - 0.23f) < 0.00001f &&
                        (byte)M5SoloField(item, "SlotKey") == 3, "import lost or recreated the saved item fields or slot");
                    var second = ((IDictionary)M5SoloField(state, "Items"))[(uint)otherId];
                    object aboardCrate = ((IDictionary)M5SoloField(state, "Items"))[(uint)crateId];
                    Assert(second != null && (int)M5SoloField(second, "PrefabIndex") == otherPrefab &&
                        Math.Abs((float)M5SoloField(second, "Health") - .55f) < .00001f &&
                        Math.Abs(((float[])M5SoloField(second, "ExtraValues"))[0] - .78f) < .00001f &&
                        M5SoloField(second, "Placement").ToString() == "Container" &&
                        (uint)M5SoloField(second, "ParentItemId") == crateId && aboardCrate != null &&
                        M5SoloField(aboardCrate, "Placement").ToString() == "VesselDeck" &&
                        (Guid)M5SoloField(aboardCrate, "VesselId") != Guid.Empty &&
                        (Guid)M5SoloField(second, "VesselId") == (Guid)M5SoloField(aboardCrate, "VesselId"),
                        "a different registered mod's saved starter or its deck crate custody was not preserved");
                    for (int i = 0; i < ordinaryModPrefabs.Length; i++)
                    {
                        object mod = ((IDictionary)M5SoloField(state, "Items"))[(uint)(730 + i)];
                        Assert(mod != null && (int)M5SoloField(mod, "PrefabIndex") == ordinaryModPrefabs[i] &&
                            (float)M5SoloField(mod, "Amount") == i + 1 &&
                            Math.Abs((float)M5SoloField(mod, "Health") - (.9f - .05f * i)) < .00001f &&
                            Math.Abs(((float[])M5SoloField(mod, "ExtraValues"))[0] - .11f * (i + 1)) < .00001f &&
                            M5SoloField(mod, "Placement").ToString() == (i % 2 == 0 ? "Container" : "VesselDeck") &&
                            (uint)M5SoloField(mod, "ParentItemId") == (i % 2 == 0 ? (uint)crateId : 0u) &&
                            (Guid)M5SoloField(mod, "VesselId") == (Guid)M5SoloField(aboardCrate, "VesselId"),
                            "legacy mod item numeric state or aboard custody lost: " + ordinaryModPrefabs[i]);
                    }
                }
                CheckContent(st);
                Assert(File.ReadAllText(Path.Combine(cut.Stage, "server.config.json")).Contains("\"com.larsonlogistics.sailwind.navsuite\""),
                    "the transferred 830 item must persist its owner as a requirement before launching the server");
                Assert(File.ReadAllBytes(Path.Combine(cut.Stage, catalogLeaf)).SequenceEqual(catalog), "stage discarded exact catalog bytes");
                using (var next = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(next) == "Delivered", "catalogued delivery");
                using (var next = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, next) == "Activated", "catalogued activation");
                Assert(File.ReadAllBytes(Path.Combine(cut.Destination, catalogLeaf)).SequenceEqual(catalog), "delivery changed or omitted catalog");

                // Delivery and activation are deliberately detached. T08 must still prove that the exact
                // original slot will be the write-back target before Begin/listening on this imported world.
                var bindingType = plugin.GetType("SailwindCoop.Runtime.HostThisGameLink", true);
                object binding = Activator.CreateInstance(bindingType, AnyMember, null, new object[] {
                    f.ConfigPath, M5SoloFixture.Slot + 1, M5SoloFixture.ProfileSlot, f.Primary }, null);
                bool called = false;
                void StartImported() => bindingType.GetMethod("Start", AnyMember)
                    .Invoke(binding, new object[] { cut.World, cut.Digest.ToUpperInvariant(), (Func<bool>)(() => { called = true; return true; }) });
                string linkDir = Path.Combine(f.ConfigPath, "SailwindCoop", "host-links");
                var replacement = new byte[] { 70, 5, 14, 89 };
                File.WriteAllBytes(f.Primary, replacement);
                M5SoloRefuses(StartImported, "changed");
                Assert(!called && !Directory.Exists(linkDir) && File.ReadAllBytes(f.Primary).SequenceEqual(replacement),
                    "an external replacement after activation was reused/overwritten or its old import began hosting");
                File.Delete(f.Primary);
                M5SoloRefuses(StartImported, "primary");
                Assert(!called && !Directory.Exists(linkDir) && !File.Exists(f.Primary), "deleted slot produced a listener or marker");
                File.WriteAllBytes(f.Primary, f.Initial[f.Primary]);
                object Database(IDisposable host) => host.GetType().GetProperty("Database", M5SoloInstance).GetValue(host);
                object Economy(IDisposable host) => host.GetType().GetProperty("Economy", M5SoloInstance).GetValue(host);
                void AssertNoSecondGrant(IDisposable host)
                {
                    object live = Database(host);
                    CheckContent(live);
                    var item = ((IDictionary)M5SoloField(live, "Items"))[(uint)itemId];
                    var player = ((IDictionary)M5SoloField(live, "Players"))[f.Owner];
                    Assert(player != null && ((uint[])M5SoloField(player, "BeltItemIds"))[3] == itemId &&
                        (Guid)M5SoloField(item, "OwnerPlayerId") == f.Owner && (Guid)M5SoloField(item, "HolderPlayerId") == f.Owner,
                        "the exact private-claim reducer did not restore the scroll's custody and belt slot");
                    object activeCatalog = M5SoloField(host, "_worldContent");
                    Assert(activeCatalog != null, "ordinary owner opened without catalog negotiation authority");
                    object economy = Economy(host);
                    foreach (int id in new[] { prefabId, otherPrefab })
                    {
                        object product = ((IDictionary)M5SoloField(activeCatalog, "Prefabs"))[id];
                        Assert(economy.GetType().GetMethod("GrantWorldContentStarterBelt", M5SoloInstance)
                            .Invoke(economy, new object[] { f.Owner, activeCatalog, product, 2000L }) == null,
                            "admitted owner minted a duplicate starter despite the migrated ledger");
                        Assert(((IDictionary)M5SoloField(live, "Items")).Values.Cast<object>()
                            .Count(i => (int)M5SoloField(i, "PrefabIndex") == id) == 1, "starter count changed");
                    }
                }

                byte[] exported;
                using (var host = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
                {
                    object live = Database(host);
                    CheckContent(live);
                    object player = live.GetType().GetMethod("GetOrCreatePlayerWithOptions")
                        .Invoke(live, new object[] { f.Owner, "Owner", "", false, true, Guid.Empty });
                    player.GetType().GetField("HasCompletedInitialSpawn").SetValue(player, true);
                    object economy = Economy(host);
                    Assert((bool)economy.GetType().GetMethod("TryCompletePendingVanillaOwnerImport", M5SoloInstance)
                        .Invoke(economy, new object[] { f.Owner, 1000L }), "the canonical private recipient could not claim the imported Solo state");
                    AssertNoSecondGrant(host);
                    M5SoloFinalizeOwner(host);
                }
                using (var reopened = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
                {
                    AssertNoSecondGrant(reopened);
                    // Use the detached production T05 projection, with the exact catalog carried by the stopped world.
                    object view = f.Core("OwnerExportView").GetMethod("Create", M5SoloStatic)
                        .Invoke(null, new[] { Database(reopened), (object)f.Owner });
                    var pack = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true);
                    exported = (byte[])pack.GetMethod("BuildHostedSaveWithCatalog", M5SoloStatic).Invoke(null, new object[] {
                        view, f.Owner, File.ReadAllBytes(Path.Combine(cut.Destination, "template.save")), f.Initial[f.Primary], null,
                        M5SoloField(reopened, "_worldContent") });
                    using var exportedSave = new MemoryStream(exported, false);
                    object returned = new BinaryFormatter().Deserialize(exportedSave);
                    var returnedModData = (Dictionary<string, string>)save.GetField("modData").GetValue(returned);
                    Assert(returnedModData[marker] == "24640" && returnedModData[otherMarker] == "24646",
                        "write-back dropped the persistent starter entitlement");
                    var returnedItems = ((IEnumerable)prefabs.GetValue(returned)).Cast<object>()
                        .Where(x => (int)prefab.GetField("prefabIndex").GetValue(x) == prefabId).ToArray();
                    Assert(returnedItems.Length == 1 && (int)prefab.GetField("inventorySlot").GetValue(returnedItems[0]) == 3 &&
                        Math.Abs((float)prefab.GetField("itemHealth").GetValue(returnedItems[0]) - .73f) < .00001f,
                        "write-back lost or duplicated the owned scroll");
                    var otherReturned = ((IEnumerable)prefabs.GetValue(returned)).Cast<object>()
                        .Where(x => (int)prefab.GetField("prefabIndex").GetValue(x) == otherPrefab).ToArray();
                    var crateReturned = ((IEnumerable)prefabs.GetValue(returned)).Cast<object>()
                        .Single(x => (int)prefab.GetField("instanceId").GetValue(x) == crateId);
                    Assert(otherReturned.Length == 1 && (int)prefab.GetField("instanceId").GetValue(otherReturned[0]) == otherId &&
                        (int)prefab.GetField("crateId").GetValue(otherReturned[0]) == crateId &&
                        (int)prefab.GetField("itemParentObject").GetValue(crateReturned) == hullScene &&
                        Math.Abs((float)prefab.GetField("itemHealth").GetValue(otherReturned[0]) - .55f) < .00001f &&
                        Math.Abs((float)prefab.GetField("extraValue0").GetValue(otherReturned[0]) - .78f) < .00001f,
                        "write-back lost or duplicated another mod's item or detached it from its deck crate");
                    for (int i = 0; i < ordinaryModPrefabs.Length; i++)
                    {
                        int id = 730 + i;
                        var rows = ((IEnumerable)prefabs.GetValue(returned)).Cast<object>()
                            .Where(x => (int)prefab.GetField("instanceId").GetValue(x) == id).ToArray();
                        Assert(rows.Length == 1 && (int)prefab.GetField("prefabIndex").GetValue(rows[0]) == ordinaryModPrefabs[i] &&
                            (float)prefab.GetField("itemAmount").GetValue(rows[0]) == i + 1 &&
                            Math.Abs((float)prefab.GetField("itemHealth").GetValue(rows[0]) - (.9f - .05f * i)) < .00001f &&
                            Math.Abs((float)prefab.GetField("extraValue0").GetValue(rows[0]) - .11f * (i + 1)) < .00001f &&
                            (int)prefab.GetField("crateId").GetValue(rows[0]) == (i % 2 == 0 ? crateId : 0) &&
                            (int)prefab.GetField("itemParentObject").GetValue(rows[0]) == hullScene,
                            "legacy mod item changed in native export: " + ordinaryModPrefabs[i]);
                    }
                }

                // Rehost a separate synthetic copy of the returned slot. Retain the original intact.
                int nextSlot = M5SoloFixture.Slot + 1;
                string newPrimary = Path.Combine(Path.GetDirectoryName(f.Primary), "slot" + nextSlot + ".save");
                File.WriteAllBytes(newPrimary, exported);
                using (var nextRun = (IDisposable)prepare.Invoke(null, new object[] {
                    Path.GetDirectoryName(newPrimary), newPrimary, nextSlot, f.ConfigPath, M5SoloFixture.ProfileSlot,
                    f.Owner, f.StageRoot, "Verified returned fixture", ownerRoot, (Func<bool>)(() => true), catalog }))
                {
                    string nextStage = f.Stage(nextRun);
                    object successor = f.Read(nextStage)[1];
                    CheckContent(successor);
                    Assert(((IDictionary)M5SoloField(successor, "Sidecars")).Contains(entitlement) &&
                        ((IDictionary)M5SoloField(successor, "Sidecars")).Contains(otherEntitlement) &&
                        ((IDictionary)M5SoloField(successor, "Items")).Values.Cast<object>()
                        .Count(i => (int)M5SoloField(i, "PrefabIndex") == prefabId) == 1 &&
                        ((IDictionary)M5SoloField(successor, "Items")).Values.Cast<object>()
                        .Count(i => (int)M5SoloField(i, "PrefabIndex") == otherPrefab) == 1 &&
                        File.ReadAllBytes(newPrimary).SequenceEqual(exported), "rehost discarded the grant entitlement or duplicated the scroll");
                }
                f.AssertOriginals();
            }));
    }
}
