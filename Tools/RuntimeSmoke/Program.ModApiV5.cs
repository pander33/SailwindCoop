using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

internal static partial class Program
{
    private static void RunModApiV5Tests()
    {
        Test("Mod API v5 F8: effective world policy and self-sync owner are separate from registration requirements", VerifyModApiV5DiagnosticOwnership);
        Test("Mod API v5 F8: binding diagnostics count real queued and sent writes without reading private state", VerifyModApiV5DiagnosticBindings);
        Test("Mod API v5 F8: recent outcomes and queue counts are private to the admitted session", VerifyModApiV5DiagnosticPrivacy);
        Test("Mod API v5 F8: item ownership is sampled by the regular scope tick, never by opening the UI", VerifyModApiV5DiagnosticItemSample);
        Test("Mod API v5: the Embedded host's own mods become the world's requirements", VerifyModApiV5HostRequirements);
        Test("World Content admission: no catalog omits only marked packages from 105 and synthesized host requirements", VerifyNoCatalogContentOffer);
        Test("World Content admission: persisted no-catalog Embedded operator requirements must not be waived", VerifyNoCatalogStoredRequirements);
        Test("Mod API v5: a built-in adapter yields to a self-synchronizing or inactive mod", VerifyModApiV5AdapterYield);
        Test("Player Home: failed native Harmony installation revokes an existing deed registration", VerifyPlayerHomePatchAdmission);
        Test("Mod API v5: one player is responsible for world, place, vessel and item state", VerifyModApiV5Scopes);
        Test("Mod API v5: held Galley item authority follows the live session grant", VerifyModApiGalleyGrant);
        Test("Mod API v5: scope delivery rechecks the next key after a mod callback", () => VerifyModScopeDelivery(false));
        Test("Mod API v5: scope delivery stops when a callback replaces the session", () => VerifyModScopeDelivery(true));
        Test("Mod API v5: a state binding saves, catches up and gives way to the server", VerifyModApiV5Binding);
        Test("Mod API: vessel state survives index changes without crossing identities", VerifyVesselMirrorIdentity);
        Test("Mod API: vessel binding keeps persistent identity and reprojects replacement bodies", VerifyVesselBindingIdentity);
        Test("Mod API: binding callback cut rejects apply after ordinary rebind", VerifyOrdinaryBindingRebind);
        Test("Mod API: binding callback cut discards an entire retired session batch", VerifyBindingBatchTeardown);
        Test("Mod API: binding callback cut follows the vessel body, not just its slot and GUID", VerifyBindingBodyReplacement);
        Test("Mod API: binding callback cut rechecks the native body before finishing Apply", VerifyBindingBodyProjection);
        Test("Mod API: binding callback cut records the body that first reported dirty state", VerifyBindingFirstBodyChange);
        Test("Mod API v5: a registered mod's bindings follow the session", VerifyModApiV5BindingWiring);
        Test("Mod compatibility SDK: accepted RPC and pending cancellation survive teardown exactly once", VerifySdkRpcTerminal);
        Test("Mod compatibility SDK: teardown inside Tick cancels undispatched RPC work", VerifySdkRpcTickClose);
        Test("Mod API: stale bubble assignments cannot roll back peer membership", VerifyBubblePeerEpoch);
        Test("Mod API: discovery resolves remote player identity without an avatar until directory removal", VerifyModEntityDiscovery);
        Test("Mod API: body watches track copies, template changes, moves and local reloads", VerifyVesselBodyChanges);
        Test("Mod API: body watches isolate faults, self-disposal and teardown inside callbacks", VerifyVesselBodyCallbacks);
        RunModApiV5WorldOperationsClientTests();
    }

    private static void VerifyModEntityDiscovery() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        object handle = V5Register(asm, "com.smoke.discovery");
        object entities = handle.GetType().GetProperty("Entities").GetValue(handle);
        Type discovery = asm.GetType("SailwindCoop.ModApi.IModEntityDiscovery", true);
        Assert(discovery.IsInstanceOfType(entities), "The entity service must offer discovery");
        MethodInfo resolve = discovery.GetMethod("TryGetPlayerId");
        Guid player = Guid.NewGuid();
        Type delta = asm.GetType("SailwindCoop.Net.ModStateDeltaEntry", true);
        object entry = Activator.CreateInstance(delta);
        delta.GetField("ModId").SetValue(entry, asm.GetType("SailwindCoop.Net.ModIdHasher", true)
            .GetField("SystemPeerDirectoryModId").GetValue(null));
        delta.GetField("EntityUInt").SetValue(entry, 7u);
        delta.GetField("EntityGuid").SetValue(entry, player);
        MethodInfo apply = runtime.GetMethod("ApplyDeltaEntryLocked", V5Static);
        apply.Invoke(null, new object[] { entry, true, false });
        object[] args = { 7u, Guid.Empty };
        Assert(!(bool)resolve.Invoke(entities, args), "A baseline must not publish peers before catch-up");
        runtime.GetMethod("OnDedicatedCatchUpComplete", V5Static)
            .Invoke(null, new object[] { "world", 2u, Guid.NewGuid(), null });
        Assert((bool)resolve.Invoke(entities, args) && (Guid)args[1] == player, "The real directory GUID must be returned");
        FieldInfo flags = delta.GetField("DeltaFlags");
        flags.SetValue(entry, Enum.Parse(flags.FieldType, "Deleted"));
        apply.Invoke(null, new object[] { entry, false, false });
        Assert(!(bool)resolve.Invoke(entities, args) && (Guid)args[1] == Guid.Empty, "A removed player's GUID leaked");
        runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "test" });
    });

    private static void VerifyBubblePeerEpoch() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        object handle = V5Register(asm, "com.smoke.bubble.epoch");
        var seen = new List<string>();
        handle.GetType().GetEvent("PeerJoinedBubble").AddEventHandler(handle, (Action<uint>)(id => seen.Add("+" + id)));
        handle.GetType().GetEvent("PeerLeftBubble").AddEventHandler(handle, (Action<uint>)(id => seen.Add("-" + id)));
        void Assign(uint epoch, uint peer) => runtime.GetMethod("OnDedicatedBubbleStateChanged", V5Static)
            .Invoke(null, new object[] { 7u, epoch, 2u, true, new uint[] { 2u, peer }, 2u, "test" });
        void Tick() => runtime.GetMethod("Tick", V5Static).Invoke(null, new object[] { 0.016f });
        void Close() => runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "test" });
        void Start() => runtime.GetMethod("OnDedicatedCatchUpComplete", V5Static)
            .Invoke(null, new object[] { "test", 2u, Guid.NewGuid(), null });

        Assign(5, 3);
        Start();
        Assign(4, 9);
        Assign(5, 4);
        Tick();
        Assert(string.Join(",", seen) == "-3,+4", "Only the equal-epoch roster change should fire");
        Assign(6, 8);
        Close();
        Assign(1, 5);
        Start();
        Assign(1, 6);
        Tick();
        Assert(string.Join(",", seen) == "-3,+4,-5,+6", "Reconnect must reset epochs and discard queued peer events");
        Close();
    });

    private const BindingFlags V5Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags V5Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Patched classes in Sync/Compat that keep running when their mod synchronizes itself, and why that is safe.
    private static readonly Dictionary<string, string> V5UngatedAdapters = new Dictionary<string, string>
    {
        { "HelmVRCompat", "feeds hand input to the core helm channel" },
        { "MooringLineFixCompat", "keeps the mod's local cache away from core mooring sync" },
        { "NandCommandCompat", "checks admin permission for a cheat console" },
        { "NandFixesCompat", "protects core physics and UI callbacks without owning any mod state" },
        { "VoyageRecorderCompat", "gives the personal log a stable world id" },
        { "ShatteredSeasCompat", "loads and verifies the bundle of a copied world" },
        { "ScrambledSeasCompat", "compares world generation settings at join" },
        { "ShipShuffleCompat", "compares world generation settings at join" },
        { "TerraIncognitaCompat", "compares world generation settings at join" },
        { "BetterFishingShopMeshPatch", "local mesh repair" },
        { "KemyShopMeshPatch", "local mesh repair" },
    };

    // A new adapter must stand down for a mod that owns its synchronization: through its Ready switch or a direct check.
    internal static void AssertAdaptersYieldToSelfSyncedMods(string dllPath, string repoRoot)
    {
        var names = new HashSet<string>(Directory.GetFiles(Path.Combine(repoRoot, "Sync", "Compat"), "*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"^    (?:[a-z]+ )*class (\w+)", RegexOptions.Multiline).Cast<Match>())
            .Select(match => match.Groups[1].Value));
        var patched = new List<string>();
        var ungated = new List<string>();
        using (var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(dllPath))
            foreach (var type in asm.MainModule.Types.Where(t => t.Namespace == "SailwindCoop.Sync" && names.Contains(t.Name)))
            {
                var family = V5WithNested(type).ToArray();
                var calls = family.SelectMany(t => t.Methods).Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<Mono.Cecil.MemberReference>()
                    .Where(r => r.DeclaringType != null).ToArray();
                bool patches = family.Any(t => t.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPatch")) ||
                    calls.Any(r => r.DeclaringType.FullName == "HarmonyLib.Harmony" && (r.Name == "Patch" || r.Name == "PatchAll"));
                if (!patches) continue;
                patched.Add(type.Name);
                if (!calls.Any(r => r.DeclaringType.Name == "ModSyncOwnership")) ungated.Add(type.Name);
            }
        Assert(patched.Count > 40, "The adapter rule found only " + patched.Count + " patched classes in Sync/Compat");
        string[] missing = ungated.Where(name => !V5UngatedAdapters.ContainsKey(name)).ToArray();
        Assert(missing.Length == 0, "Adapters that never ask ModSyncOwnership.AdapterMayRun: " + string.Join(", ", missing));
        string[] stale = V5UngatedAdapters.Keys.Where(name => !ungated.Contains(name)).ToArray();
        Assert(stale.Length == 0, "Remove from V5UngatedAdapters: " + string.Join(", ", stale));
    }

    private static IEnumerable<Mono.Cecil.TypeDefinition> V5WithNested(Mono.Cecil.TypeDefinition type) =>
        new[] { type }.Concat(type.NestedTypes.SelectMany(V5WithNested));

    private static object V5New(Type type, params object[] fields)
    {
        object value = Activator.CreateInstance(type);
        for (int i = 0; i < fields.Length; i += 2) // name, value
        {
            FieldInfo target = type.GetField((string)fields[i], V5Instance);
            target.SetValue(value, target.FieldType.IsEnum ? Enum.ToObject(target.FieldType, fields[i + 1]) : fields[i + 1]);
        }
        return value;
    }

    private static Array V5Array(Type type, params object[] values)
    {
        Array array = Array.CreateInstance(type, values.Length);
        values.CopyTo(array, 0);
        return array;
    }

    private static void VerifyModApiV5HostRequirements() => WithRuntimeAssembly(asm =>
    {
        Type capType = asm.GetType("SailwindCoop.Net.ModCapabilityEntry", true);
        Type regType = asm.GetType("SailwindCoop.Net.ModRegistrationRecord", true);
        MethodInfo build = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true).GetMethod("BuildHostRequiredMods", V5Static);
        Assert(build != null, "BuildHostRequiredMods is missing");
        object Cap(string guid, string version) => V5New(capType, "Guid", guid, "Version", version);
        object Reg(string guid, byte policy, string version = "9.9.9") =>
            V5New(regType, "ModGuid", guid, "ModVersion", version, "Requirement", policy);

        string[] result = ((IEnumerable)build.Invoke(null, new object[]
        {
            V5Array(capType, Cap("com.smoke.symmetric", "1.2.0"), Cap("com.smoke.optional", "1.0.0"), Cap("com.smoke.critical", "2.0.0"),
                Cap("com.raddude.climate", "3.0.0"), Cap("com.skeptic043.sailwind.voyagerecorder", "1.0.0"), Cap("com.smoke.unregistered", "1.0.0"),
                Cap("DogEggz.EconomyOverhaul", "1.3.3")),
            V5Array(regType, Reg("com.smoke.symmetric", 1), Reg("com.smoke.optional", 0), Reg("com.smoke.critical", 2),
                Reg("com.raddude.climate", 2), Reg("com.skeptic043.sailwind.voyagerecorder", 2), Reg("com.smoke.other-guid", 2)), true,
        })).Cast<string>().ToArray();

        Assert(result.Contains("com.smoke.symmetric@1.2.0") && result.Contains("com.smoke.critical@2.0.0"),
            "Registered shared mods are required with the plugin version: " + string.Join(", ", result));
        Assert(result.Count(r => r.StartsWith("com.raddude.climate")) == 1, "A mod known both ways is listed once");
        Assert(result.Contains("DogEggz.EconomyOverhaul@1.3.3"), "Embedded requires the host's exact EO build");
        Assert(result.Contains("com.smoke.other-guid@9.9.9"), "A registration that differs from the plugin GUID keeps its own version");
        Assert(!result.Any(r => r.Contains("optional") || r.Contains("voyagerecorder") || r.Contains("unregistered")),
            "Optional, purely local and unregistered mods are not required: " + string.Join(", ", result));
    });

    private static void VerifyNoCatalogContentOffer()
    {
        WithRuntimeAssembly(asm =>
        {
            Type row = asm.GetType("SailwindCoop.Net.ModRegistrationRecord", true);
            Type cap = asm.GetType("SailwindCoop.Net.ModCapabilityEntry", true);
            Type admission = asm.GetType("SailwindCoop.Net.NativeContentAdmission", true);
            MethodInfo select = admission.GetMethod("SelectRegistrationsForWorldContent", V5Static);
            var host = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            MethodInfo requirements = host.GetMethod("BuildHostRequiredMods", V5Static, null,
                new[] { cap.MakeArrayType(), row.MakeArrayType(), typeof(bool) }, null);
            const string baseGuid = "com.pander33.sailwind.heraldchat";
            const string mirror = baseGuid + ".page-view";
            const string package = baseGuid + ".content";
            const string flares = "com.pander33.sailwind.signalflares";
            object Reg(string guid, byte policy, uint flags) =>
                V5New(row, "ModGuid", guid, "ModVersion", "1.0.0", "Requirement", policy, "Flags", flags);
            Array installed = V5Array(row, Reg(baseGuid,0,0), Reg(mirror,0,0), Reg(package,2,0x10080u),
                Reg(flares,2,0x18000u), Reg("fixture.exact.map",2,0x14000u));
            Array caps = V5Array(cap, V5New(cap,"Guid",baseGuid,"Version","0.1.4"), V5New(cap,"Guid",flares,"Version","1.1.0"));
            string GuidOf(object r) => (string)row.GetField("ModGuid").GetValue(r);
            Assert(select != null && requirements != null, "client offer and host requirement policy must both accept server catalog availability");
            foreach (bool hasCatalog in new[]{ false, true })
            {
                var offered = (Array)select.Invoke(null, new object[]{ installed, hasCatalog });
                var expected = installed.Cast<object>().Where(r=>hasCatalog || GuidOf(r) != package);
                Assert(offered.Cast<object>().SequenceEqual(expected), "only marked World Content omitted for absent catalog; legacy proof ignored");
                var names = ((IEnumerable)requirements.Invoke(null,new object[]{ caps,installed,hasCatalog })).Cast<string>().ToArray();
                Assert(names.Contains(package+"@1.0.0") == hasCatalog && names.Contains(flares+"@1.1.0") &&
                    names.Contains("fixture.exact.map@1.0.0") && !names.Any(s=>s.StartsWith(baseGuid) && s!=package+"@1.0.0"),
                    "host synthesized requirements must follow the catalog, keep other required mods and leave optional base/mirror optional");
            }
            Assert(installed.Length == 5 && (uint)row.GetField("Flags").GetValue(installed.GetValue(2)) == 0x10080u,
                "selection does not mutate registrations used to stage a content catalog");
        });
        using var module = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var client = module.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
        var mode0 = client.Methods.Single(m=>m.Name=="HandleHelloExtAck");
        var hostType = module.MainModule.GetType("SailwindCoop.Runtime.EmbeddedHostController");
        bool Calls(Mono.Cecil.MethodDefinition m,string name) =>
            m.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.MethodReference r && r.Name==name);
        Assert(Calls(mode0,"SelectRegistrationsForWorldContent") && Calls(mode0,"OfferCatalog") &&
            Calls(hostType.Methods.Single(m=>m.Name=="BuildHostRequiredMods"),"SelectRegistrationsForWorldContent") &&
            Calls(hostType.Methods.Single(m=>m.Name=="PrepareServerConfig"),"Exists"),
            "actual 105 path uses selection; host uses on-disk catalog presence");
    }

    private static void VerifyNoCatalogStoredRequirements() => WithRuntimeAssembly(asm =>
    {
        const string known = "com.pander33.sailwind.heraldchat.content@1.0.0";
        const string installed = "fixture.explicit.package";
        const string explicitSpec = installed+"@0.9.9";
        const string dormant = "fixture.fresh.package";
        var configType = asm.GetType("SailwindCoop.WorldServer.ServerConfig", true);
        var host = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
        var specType = asm.GetType("SailwindCoop.ModApi.ModRegistrationSpec", true);
        var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        var content = (IDictionary)runtime.GetField("ContentMods", V5Static).GetValue(null);
        void RegisterPackage(string guid,bool mark = true)
        {
            object spec = Activator.CreateInstance(specType);
            specType.GetProperty("ModGuid").SetValue(spec,guid);
            specType.GetProperty("ModVersion").SetValue(spec,"1.0.0");
            var policy = specType.GetProperty("Requirement");
            policy.SetValue(spec,Enum.Parse(policy.PropertyType,"WorldCritical"));
            specType.GetProperty("ConfigFingerprint").SetValue(spec,1u);
            object handle = runtime.GetMethod("RegisterMod",V5Static).Invoke(null,new[]{spec});
            if (!mark) return;
            uint id=(uint)handle.GetType().GetProperty("ModId").GetValue(handle);
            var packageType=runtime.GetNestedType("ContentPackage",BindingFlags.NonPublic);
            var package=Activator.CreateInstance(packageType,true);
            packageType.GetField("Handle",V5Instance).SetValue(package,handle);
            content.Add(id,package); // A declaration, not a loaded Unity template.
        }
        RegisterPackage(installed);
        RegisterPackage(dormant);
        RegisterPackage("fixture.ordinary",false);
        var field=configType.GetField("RequiredModGuids",V5Instance);
        var prepare=host.GetMethod("PrepareServerConfig",V5Static);
        var save=configType.GetMethod("Save",new[]{typeof(string)});
        List<string> Names(object cfg) => ((IEnumerable)field.GetValue(cfg)).Cast<string>().ToList();
        string root=Path.Combine(Path.GetTempPath(),"coop-no-catalog-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            object Prepare(string directory, object overridden=null,bool freshSeed=false) =>
                prepare.Invoke(null,new object[]{directory,7777,"fixture",overridden,null,freshSeed,false});
            object Fresh() => Activator.CreateInstance(configType);
            void Write(string directory,object cfg)
            {
                Directory.CreateDirectory(directory);
                save.Invoke(cfg,new object[]{Path.Combine(directory,"server.config.json")});
            }
            string fresh=Path.Combine(root,"fresh");
            var newConfig=Prepare(fresh);
            Assert(!Names(newConfig).Any(s=>s.StartsWith(installed)||s.StartsWith(dormant)),
                "no-catalog preparation cannot create a new content requirement");
            string existing=Path.Combine(root,"existing");
            var previous=Fresh();
            field.SetValue(previous,new List<string>{known,explicitSpec,"fixture.ordinary@0.9.9"});
            Write(existing,previous);
            object prepared=null;
            var warnings=new List<string>();
            WithPluginLog(asm,warnings,()=>prepared=Prepare(existing));
            Assert(warnings.Any(s=>s.Contains(known)&&s.Contains("server.config.json")) &&
                warnings.Any(s=>s.Contains(explicitSpec)&&s.Contains("retained")), "explain retained no-catalog requirements and explicit operator resolution");
            Assert(Names(prepared).Contains(known) && Names(prepared).Contains(explicitSpec) &&
                Names(prepared).Contains("fixture.ordinary@1.0.0") && !Names(prepared).Contains("fixture.ordinary@0.9.9") && !Names(prepared).Contains(installed+"@1.0.0") && !Names(prepared).Any(s=>s.StartsWith(dormant)),
                "loaded explicit or historically ambiguous content requirement cannot be silently waived or reversioned");
            Write(existing,prepared);
            Assert(Names(Prepare(existing)).Contains(explicitSpec) && Names(Prepare(existing)).Contains(known),
                "saving and rereading server.config.json retains exact operator requirements");
            Assert(Names(Prepare(existing,freshSeed:true)).Contains(explicitSpec), "operator requirement also survives a first start from an existing config");
            Assert(Names(Prepare(existing,previous)).SequenceEqual(Names(previous)),
                "explicit override config is untouched");
        }
        finally { Directory.Delete(root,true); }
    });

    private static void VerifyPlayerHomePatchAdmission() => WithRuntimeAssembly(asm =>
    {
        Type adapter=asm.GetType("SailwindCoop.Sync.PlayerHomeCompat",true);
        Type deed=asm.GetType("SailwindCoop.Net.PlayerHomeDeed",true);
        Type runtime=asm.GetType("SailwindCoop.ModApi.ModApiRuntime",true);
        var flag=(uint)deed.GetField("Flag",V5Static).GetRawConstantValue();
        var guid=(string)deed.GetField("Adapter",V5Static).GetRawConstantValue();
        bool Advertised()
        {
            foreach(object row in (Array)runtime.GetMethod("BuildHandshakeRecords",V5Static).Invoke(null,null))
                if((string)row.GetType().GetField("ModGuid").GetValue(row)==guid)
                    return ((uint)row.GetType().GetField("Flags").GetValue(row)&flag)!=0;
            return false;
        }
        // The real startup registers the adapter after static reflection resolves, before Harmony
        // has patched its native guards. Re-create that exact live registration, then trigger
        // the actual ApplyPatches catch using a Harmony instance with no resolved patch target.
        var plugin=asm.GetType("SailwindCoop.Plugin",true);
        var logType=asm.GetType("SailwindCoop.Runtime.CoopLog",true);
        plugin.GetProperty("Logger",V5Static).SetValue(null,Activator.CreateInstance(logType,new object[]{null,false}));
        var enabled=adapter.GetField("_syncEnabled",V5Static);
        enabled.SetValue(null,true);
        adapter.GetMethod("RegisterDeeds",V5Static).Invoke(null,null);
        Assert(adapter.GetField("_deeds",V5Static).GetValue(null)!=null,"actual SDK handle exists");
        Assert(!Advertised(),"reflection and registration without installed guards are not proof");
        var patchesReady=adapter.GetField("_patchesReady",V5Static);
        patchesReady.SetValue(null,true); // Simulate an already successful installation before its next attempt.
        Assert(Advertised(),"a fully installed adapter retains its actual handshake capability");

        var install=adapter.GetMethod("ApplyPatches",V5Static);
        var harmony=Activator.CreateInstance(install.GetParameters()[0].ParameterType,new object[]{"smoke.playerhome"});
        install.Invoke(null,new[]{harmony});
        Assert(!(bool)enabled.GetValue(null)&&!(bool)patchesReady.GetValue(null),"real catch disabled the broken native adapter");
        Assert(!Advertised(),"BuildHandshakeRecords cannot advertise an adapter whose purchase and storage hooks did not install");
    });

    private static void VerifyModApiV5AdapterYield() => WithRuntimeAssembly(asm =>
    {
        const string colors = "com.nandbrew.boatcolors";
        const string other = "com.smoke.v5other";
        Type ownership = asm.GetType("SailwindCoop.ModApi.ModSyncOwnership");
        Assert(ownership != null, "ModSyncOwnership is missing");
        Type specType = asm.GetType("SailwindCoop.ModApi.ModRegistrationSpec", true);
        Type statusType = asm.GetType("SailwindCoop.Net.ModWorldStatus", true);
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        bool MayRun(string guid) => (bool)ownership.GetMethod("AdapterMayRun", V5Static).Invoke(null, new object[] { guid });
        string StatusOf(string guid) => ownership.GetMethod("StatusOf", V5Static).Invoke(null, new object[] { guid }).ToString();
        void Register(string guid, bool self, uint flags = 0u)
        {
            object spec = Activator.CreateInstance(specType);
            specType.GetProperty("ModGuid").SetValue(spec, guid);
            specType.GetProperty("ModVersion").SetValue(spec, "1.0.0");
            specType.GetProperty("Flags").SetValue(spec, flags);
            specType.GetProperty("SynchronizesItself").SetValue(spec, self);
            runtime.GetMethod("RegisterMod", V5Static).Invoke(null, new[] { spec });
        }
        void SetStatus(string guid, string status)
        {
            Type rowType = typeof(System.Collections.Generic.KeyValuePair<,>).MakeGenericType(typeof(string), statusType);
            ownership.GetMethod("SetStatuses", V5Static).Invoke(null, new object[]
                { V5Array(rowType, Activator.CreateInstance(rowType, guid, Enum.Parse(statusType, status))) });
        }
        void Reset() => ownership.GetMethod("Reset", V5Static).Invoke(null, null);
        uint WireFlags(string guid)
        {
            foreach (object row in (Array)runtime.GetMethod("BuildHandshakeRecords", V5Static).Invoke(null, null))
                if ((string)row.GetType().GetField("ModGuid").GetValue(row) == guid) return (uint)row.GetType().GetField("Flags").GetValue(row);
            throw new Exception("Not registered: " + guid);
        }
        ulong Advertised(string guid)
        {
            MethodInfo build = asm.GetType("SailwindCoop.Sync.DedicatedModCapabilities", true).GetMethod("FromGuids", V5Static);
            var rows = (Array)build.Invoke(null, new object[] { new[] { guid }, null, null });
            return (ulong)rows.GetValue(0).GetType().GetField("FeatureFlags").GetValue(rows.GetValue(0));
        }
        PropertyInfo adapter = asm.GetType("SailwindCoop.Sync.BoatColorsCompat", true).GetProperty("SyncEnabled", V5Static);
        adapter.SetValue(null, true);

        Assert(MayRun(colors) && StatusOf(colors) == "Optional" && (bool)adapter.GetValue(null), "An unregistered mod keeps its adapter");
        Register(colors, self: false, flags: 0x5C701u); // try to forge native-map, stock and Kemy proofs on a plain hotkey row
        Assert(MayRun(colors) && (bool)adapter.GetValue(null) && Advertised(colors) != 0UL,
            "A mod registered only for hotkeys or menus keeps its adapter");
        uint worldOperations = (uint)asm.GetType("SailwindCoop.Net.ModWorldOperationWire", true)
            .GetField("RegistrationFlag", V5Static).GetRawConstantValue();
        Assert(WireFlags(colors) == (0x401u | worldOperations), "Neither the marker nor the reserved 0x100 can be set through Flags");

        Register(colors, self: true, flags: 1u);
        Assert(!MayRun(colors) && !MayRun(colors.ToUpperInvariant()) && !(bool)adapter.GetValue(null), "The adapter yields to the mod");
        Assert(WireFlags(colors) == (0x601u | worldOperations) && Advertised(colors) == 0UL, "The server learns it and no adapter feature is offered");

        SetStatus(other, "Inactive");
        Assert(!MayRun(other) && StatusOf(other) == "Inactive", "An inactive mod has no adapter");
        SetStatus(other, "Required");
        Assert(MayRun(other) && StatusOf(other) == "Required", "A new list replaces the earlier one");
        SetStatus(other, "Inactive");
        Reset();
        Assert(MayRun(other) && StatusOf(other) == "Optional", "The status ends with the session");
        Assert(!MayRun(colors), "The mod still synchronizes itself in the next session");
    });
}
