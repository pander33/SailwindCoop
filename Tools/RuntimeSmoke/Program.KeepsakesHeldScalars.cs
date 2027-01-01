using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    internal static void RunKeepsakesHeldScalarTests(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Keepsakes held jar and cube publish native amount changes with exact local hand", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var compat = dll.MainModule.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat");
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            MethodDefinition Find(string name) => compat.Methods.SingleOrDefault(m => m.Name == name);
            assert(Find("BeforeJarHeldAction") != null && Find("BeforeCubeHeldAction") != null && Find("AfterHeldScalarAction") != null,
                "Vendor jar catch/release and cube colour changes have no dedicated held-state capture; follower changes can be erased");
            assert(Calls(Find("Init"), "BindHeldScalarActions") && Calls(Find("ApplyPatches"), "PatchHeldScalarActions"), "Qualified vendor methods must actually be bound and patched");
            assert(Calls(Find("BeforeHeldScalarAction"), "get_LocalHeldItem") && Calls(Find("BeforeHeldScalarAction"), "ShouldAllowHeldScalarAction"),
                "Local input must not run on a remotely held projection or synthetic replay");
            assert(Calls(Find("AfterHeldScalarAction"), "NotifyItemStateChanged") && Calls(Find("AfterHeldScalarAction"), "ShouldPublishHeldScalarAction"),
                "The actual changed native amount must enter the existing reliable State request/leader publication");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat", true);
                const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var allow = type.GetMethod("ShouldAllowHeldScalarAction", f);
                var publish = type.GetMethod("ShouldPublishHeldScalarAction", f);
                bool Allow(bool session, bool actualHand, bool suppressed) => (bool)allow.Invoke(null, new object[] { session, actualHand, suppressed });
                bool Publish(bool captured, bool actualHand, float before, float after) => (bool)publish.Invoke(null, new object[] { captured, actualHand, before, after });
                assert(Allow(false, false, false) && Allow(true, true, false), "Solo and actual local held native actions must keep working");
                assert(!Allow(true, false, false) && !Allow(true, true, true), "Remote input and suppressed replays must not mutate jar/cube");
                assert(Publish(true, true, 0, 219) && Publish(true, true, 219, 0) && Publish(true, true, 6, 0), "Capture/release and cube wrap must publish exact changed values");
                assert(!Publish(true, true, 219, 219) && !Publish(true, false, 0, 219) && !Publish(false, true, 0, 219), "No unmodified, remote or uncaptured state must be sent");
            });
        });
        test("Keepsakes cube preserves unsold purchase and real pointed colour input", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var compat = dll.MainModule.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat");
            var cube = compat.Methods.Single(m => m.Name == "BeforeCubeHeldAction");
            var il = cube.Body.Instructions.ToList();
            int sold = il.FindIndex(i => i.Operand is FieldReference f && f.FullName == "System.Boolean ShipItem::sold");
            int common = il.FindIndex(i => i.Operand is MethodReference m && m.Name == "BeforeHeldScalarAction");
            assert(sold >= 0 && sold < common, "Unsold vendor cube alt must retain the native shop purchase before the sold colour guard");
            var pointed = compat.Methods.SingleOrDefault(m => m.Name == "ExactPointedCubeInput");
            assert(pointed != null && pointed.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "GetPointedAtItem") &&
                pointed.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "HeldByRemotePlayer"),
                "Pointed loose cube input must prove the real local ray and reject a remote hand");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat", true);
                const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var allow = type.GetMethod("ShouldAllowCubeScalarAction", f);
                assert(allow != null, "Missing sold cube action policy");
                bool Allow(bool sold, bool session, bool hand, bool pointedInput, bool suppressed) =>
                    (bool)allow.Invoke(null, new object[] { sold, session, hand, pointedInput, suppressed });
                assert(Allow(false, true, false, false, false), "Unsold empty-hand shop purchase must remain native");
                assert(Allow(true, false, false, false, false) && Allow(true, true, true, false, false) && Allow(true, true, false, true, false),
                    "Solo, held and actual pointed loose cube colour controls must work");
                assert(!Allow(true, true, false, false, false) && !Allow(true, true, false, true, true),
                    "Remote or suppressed projected colour change must not execute");
            });
        });
        test("Keepsakes irreversible jar action waits for confirmed shared pickup only", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var compat = dll.MainModule.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat");
            var itemSync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var jar = compat.Methods.Single(m => m.Name == "BeforeJarHeldAction");
            assert(jar.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "HasConfirmedKeepsakeHand"),
                "Optimistic local pickup alone can release a full jar before its shared custody is confirmed");
            var nested = itemSync.NestedTypes.Single(t => t.Name == "ItemEntry");
            assert(nested.Fields.Any(f => f.Name == "ConfirmedLocalHand" && f.FieldType.MetadataType == MetadataType.Boolean), "A current applied custody proof is required, not the pose cache or pending State");
            bool Stores(MethodDefinition m) => m.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == "ConfirmedLocalHand");
            assert(Stores(itemSync.Methods.Single(m => m.Name == "NotifyPickup")) && Stores(itemSync.Methods.Single(m => m.Name == "SetHolder")), "New pickup and holder change must retire the previous proof");
            var apply = itemSync.Methods.Single(m => m.Name == "TryApplyItemState");
            var il = apply.Body.Instructions.ToList();
            int proof = il.FindLastIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == "ConfirmedLocalHand");
            int commit = il.FindLastIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "ItemStateGate" && m.Name == "Commit");
            assert(commit >= 0 && proof > commit, "Only successful authoritative state application may record the local hand proof");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.ItemSync", true);
                var policy = type.GetMethod("KeepsakeJarCustodyAccepted", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                bool Ready(bool follower, bool shared, bool tracked, bool confirmed, bool localHolder) =>
                    (bool)policy.Invoke(null, new object[] { follower, shared, tracked, confirmed, localHolder });
                assert(Ready(false, true, true, false, false) && Ready(true, false, false, false, false), "Leader authority and truly private local items are unaffected");
                assert(!Ready(true, true, true, false, true) && !Ready(true, true, false, false, true), "Optimistic shared pickup or missing tracked identity is not proof");
                assert(Ready(true, true, true, true, true), "A confirmed shared hand remains usable during chained scalar reports");
                assert(!Ready(true, true, true, true, false), "A changed holder cannot inherit old confirmation");
            });
        });
        test("Keepsakes custody proof expires with authority and handover scopes", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            MethodDefinition Find(string name) => sync.Methods.Single(m => m.Name == name);
            bool Clears(MethodDefinition m) => m.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == "ConfirmedLocalHand");
            bool Calls(MethodDefinition m,string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);
            assert(Clears(Find("OnBubbleAuthorityChanged")) && Clears(Find("OnVesselTransition")), "Same holder cannot retain proof across bubble or vessel demotion");
            assert(Calls(Find("PrepareInPlaceRejoin"), "ClearDeckRecovery") && Clears(Find("ClearDeckRecovery")), "Reconnect must invalidate all previous live hand proofs");
            assert(Clears(Find("OnKeepsakeHandRouteChanged")) && Calls(Find("OnKeepsakeHandRouteChanged"),"IsQualifiedJar"), "Same-role route changes must retire old authority and reassert only qualified jar custody");
            assert(dll.MainModule.Types.SelectMany(t=>t.Methods).Concat(dll.MainModule.Types.SelectMany(t=>t.NestedTypes).SelectMany(t=>t.Methods)).Any(m=>m.HasBody && Calls(m,"OnKeepsakeHandRouteChanged")), "Accepted bubble assignments must wire the route reset");
            var hand = Find("HasConfirmedKeepsakeHand");
            assert(Calls(hand,"DeckAuthorityHeld") && hand.Body.Instructions.Any(i=>i.Operand is FieldReference f && f.Name=="_localClaimed"), "Frozen shared deck must refuse jar mutation; private authoring hand remains local");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.ItemSync", true);
                var policy = type.GetMethod("KeepsakeJarCustodyAccepted", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                bool Ready(bool follower, bool shared, bool tracked, bool confirmed, bool localHolder) => (bool)policy.Invoke(null, new object[] { follower, shared, tracked, confirmed, localHolder });
                assert(!Ready(true,true,true,false,true) && Ready(true,true,true,true,true), "Same-holder reconnect/demotion needs fresh proof, then ordinary chained use is accepted");
                assert(Ready(false,true,true,false,true), "Promotion to leader uses local authority without old follower proof");
            });
        });
        test("Keepsakes held scalar reliable gate preserves new input and applies latest authority", () =>
        {
            var gate = new ItemStateGate();
            const uint local = 17;
            assert(gate.Receive(7, 1, 0, 0, local, out _, out _), "baseline");
            gate.Begin(9);
            assert(!gate.Receive(8, 2, 0, 0, local, out _, out _), "old host echo must not erase the first catch");
            gate.Begin(10);
            assert(!gate.Receive(8, 3, local, 9, local, out _, out _), "ack of a prior native click must not overwrite subsequent input");
            assert(gate.Receive(9, 4, local, 10, local, out _, out _), "latest authoritative response, including a refusal, must reconcile");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Net.ItemRequestMsg", true);
                var amountField = type.GetField("Amount");
                foreach (float amount in new[] { 0f, 219f, 16777215f, 6f })
                {
                    var msg = Activator.CreateInstance(type);
                    var action = type.GetField("Action");
                    action.SetValue(msg, Enum.Parse(action.FieldType, "State"));
                    amountField.SetValue(msg, amount);
                    type.GetField("InstanceId").SetValue(msg, 123);
                    type.GetField("PrefabIndex").SetValue(msg, 23555);
                    var writer = new NetDataWriter();
                    type.GetMethod("Serialize").Invoke(msg, new object[] { writer });
                    var decoded = Activator.CreateInstance(type);
                    type.GetMethod("Deserialize").Invoke(decoded, new object[] { new NetDataReader(writer.CopyData()) });
                    assert(((float)amountField.GetValue(decoded)).Equals(amount), "Jars use exact 24-bit single precision values on the existing wire");
                }
            });
        });
        test("Keepsakes remote release visuals stay cosmetic and bounded", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var compat = dll.MainModule.GetType("SailwindCoop.Sync.SailorsKeepsakesCompat");
            var fx = dll.MainModule.GetType("SailwindCoop.Sync.KeepsakesFireflyVisual");
            assert(fx != null, "Released fireflies currently have no observer-only projection");
            MethodDefinition Find(TypeDefinition t, string n) => t.Methods.Single(m => m.Name == n);
            bool Calls(MethodDefinition m, string n) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == n);
            assert(Calls(Find(compat, "OnRemote"), "TryShowRemoteFireflies") && Calls(Find(compat, "TryShowRemoteFireflies"), "IsServerPushInDedicated"), "Observer effect must accept only server-originated live release");
            assert(Calls(Find(compat, "Tick"), "Tick") && Calls(Find(compat, "Reset"), "Clear"), "Transient effect must expire and reset with the session");
            assert(fx.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).All(i => !(i.Operand is MethodReference c) || (c.Name != "Soltar" && c.Name != "Crear" && c.Name != "AtraparApuntada" && c.Name != "Instantiate")), "Observer must never create a native catchable swarm or instantiate a gameplay prefab");
            var added = fx.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as GenericInstanceMethod).Where(m => m != null && m.Name == "AddComponent")
                .Select(m => m.GenericArguments[0].FullName).Distinct().OrderBy(n => n).ToArray();
            assert(added.SequenceEqual(new[] { "UnityEngine.Light", "UnityEngine.MeshFilter", "UnityEngine.MeshRenderer" }), "Observer creates only optical components, no colliders, native catchable or saveable objects");
            assert(dll.MainModule.Types.SelectMany(t => t.Methods).Where(m => m.HasBody)
                .Count(m => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == "get_FireflyVisualReady")) >= 3,
                "Observer capability readiness must feed both feature negotiation paths and live receive gate");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.KeepsakesFireflyVisual", true);
                const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var decode = type.GetMethod("TryDecodePacked", f);
                var colors = new int[8];
                object[] Decode(int packed) { var args = new object[] { packed, colors, 0 }; return (bool)decode.Invoke(null, args) ? args : null; }
                assert(Decode(1 | 7 << 3) is object[] two && (int)two[2] == 2 && colors[0] == 0 && colors[1] == 6, "Exact released color order");
                assert(Decode(16777215) is object[] eight && (int)eight[2] == 8 && colors.All(c => c == 6), "All eight maximum packed colors");
                assert(Decode(0) == null && Decode(1 | 1 << 6) == null && Decode(16777216) == null && Decode(-1) == null, "Reject empty, noncontiguous or out-of-range payloads");
                var lifetime = type.GetMethod("StillVisible", f);
                bool Visible(float elapsed, float distanceSq, float night) => (bool)lifetime.Invoke(null, new object[] { elapsed, distanceSq, night });
                assert(Visible(59.99f, 44f * 44f, 1f) && !Visible(60f, 0f, 1f) && !Visible(1f, 46f * 46f, 1f) && !Visible(1f, 0f, .29f), "Observer cannot outlive or out-range native swarm");
            });
        });
        test("Keepsakes anchored observer releases never rebind a reused vessel slot", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var fx = dll.MainModule.GetType("SailwindCoop.Sync.KeepsakesFireflyVisual");
            MethodDefinition Find(string n) => fx.Methods.SingleOrDefault(m => m.Name == n);
            bool Calls(MethodDefinition m, string n) => m != null && m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == n);
            assert(Calls(Find("TryShow"), "ResolveLiveHull") && Calls(Find("Tick"), "StillBoundToHull"),
                "Observer effects are fixed in the world even for a server-stamped active moving hull");
            var retained = Find("StillBoundToHull");
            // Roslyn may lower ReferenceEquals to a reference equality/branch instruction.
            bool comparesReference = Calls(retained, "ReferenceEquals") || retained.Body.Instructions.Any(i =>
                i.OpCode.Code == Mono.Cecil.Cil.Code.Ceq || i.OpCode.Code == Mono.Cecil.Cil.Code.Beq || i.OpCode.Code == Mono.Cecil.Cil.Code.Beq_S ||
                i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un || i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un_S);
            assert(Calls(Find("ResolveLiveHull"), "TryGetKnownVesselState") && Calls(Find("ResolveLiveHull"), "FindByIndex") &&
                Calls(Find("ResolveLiveHull"), "ValidAnchorIdentity") && Calls(retained, "ResolveLiveHull") && comparesReference &&
                retained.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldfld && i.Operand is FieldReference field && field.Name == "Hull"),
                "Resolve only exact current generation and manifest, and compare the retained live body rather than rebinding a reused index");
            // A replacement may reuse both the numeric slot and generation 1. The
            // already-bound effect must compare both persistent vessel and live Transform.
            assert(retained.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldfld &&
                    i.Operand is FieldReference field && field.Name == "Vessel") &&
                retained.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == "op_Equality" && c.DeclaringType.FullName == "System.Guid"),
                "Same-slot, same-generation replacement with a different persistent vessel ID must retire the old effect");
            assert(Calls(Find("Tick"), "RemoveAt") && !Calls(Find("Tick"), "SetParent") &&
                !retained.Body.Instructions.Concat(Find("Tick").Body.Instructions).Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                    i.Operand is FieldReference field && (field.Name == "Hull" || field.Name == "Vessel" || field.Name == "Boat" || field.Name == "Generation")),
                "A changed live hull or persistent vessel must destroy the group, not rebind its numeric slot");
            Program.WithRuntimeAssembly(asm =>
            {
                var type = asm.GetType("SailwindCoop.Sync.KeepsakesFireflyVisual", true);
                const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                var peerExt = asm.GetType("SailwindCoop.Net.PeerExt", true);
                var msgType = asm.GetType("SailwindCoop.Net.MsgType", true);
                var channelFor = peerExt.GetMethod("ChannelFor", new[] { msgType, typeof(bool) });
                byte Lane(string kind) => (byte)channelFor.Invoke(null, new object[] { Enum.Parse(msgType, kind), false });
                assert(Lane("KeepsakeState") == Lane("VesselLifecycleState") && Lane("KeepsakeState") == 0,
                    "Firefly release and replacement lifecycle must share the same reliable interactive lane");
                var gate = type.GetMethod("ValidAnchorIdentity", f);
                bool Valid(ushort boat,uint wire,uint manifest,uint current,bool active,bool live,bool fenced)
                    => (bool)gate.Invoke(null,new object[]{ boat,wire,manifest,current,active,live,fenced });
                assert(Valid(2000,9,9,9,true,true,false), "Exact active hull supports a moving effect");
                assert(!Valid(2000,9,8,9,true,true,false) && !Valid(2000,9,9,10,true,true,false), "Prior or replacement generation cannot bind");
                assert(!Valid(65535,0,9,9,true,true,false) && !Valid(0,9,9,9,true,true,false) &&
                    !Valid(2000,9,9,9,false,true,false) && !Valid(2000,9,9,9,true,false,false) && !Valid(2000,9,9,9,true,true,true),
                    "World sentinel, invalid ID, unloaded, inactive or staged projection fall back to real-space");
            });
        });
        string vendor = Environment.GetEnvironmentVariable("SAILWIND_KEEPSAKES131_PLUGIN");
        if (string.IsNullOrEmpty(vendor)) { Console.WriteLine("SKIP Keepsakes 1.3.1 released IL: set SAILWIND_KEEPSAKES131_PLUGIN"); return; }
        test("Keepsakes 1.3.1 released vendor jar and cube IL contract", () =>
        {
            assert(File.Exists(vendor), "Expected released Keepsakes DLL");
            using var dll = AssemblyDefinition.ReadAssembly(vendor);
            var jar = dll.MainModule.GetType("AdornosMod.LuciernagasTarro");
            var item = dll.MainModule.GetType("AdornosMod.AdornoItem");
            var cube = dll.MainModule.GetType("AdornosMod.CuboFlotante");
            var plugin = dll.MainModule.GetType("AdornosMod.Plugin");
            assert(jar != null && cube != null && item != null && plugin != null, "Missing released vendor types");
            var metadata = plugin.CustomAttributes.Single(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
            assert((string)metadata.ConstructorArguments[2].Value == "1.3.1", "Only the qualified released version is the fixture");
            assert(jar.Fields.Single(f => f.Name == "item").FieldType.FullName == "ShipItem", "Jar must expose its exact native ShipItem");
            assert(jar.Fields.Any(f => f.Name == "bola" && f.IsStatic && f.FieldType.FullName == "UnityEngine.Mesh") &&
                jar.Fields.Any(f => f.Name == "mats" && f.IsStatic && f.FieldType.FullName == "UnityEngine.Material[]") &&
                jar.Fields.Any(f => f.Name == "Colores" && f.IsStatic && f.FieldType.FullName == "UnityEngine.Color[]"),
                "Released visual assets are exact shared static fields, not native catchable objects");
            MethodDefinition Method(TypeDefinition t, string n) => t.Methods.Single(m => m.Name == n && m.Parameters.Count == 0);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);
            assert(Calls(Method(jar, "Atrapar"), "Escribir") && Calls(Method(jar, "Soltar"), "Escribir"), "Both actual vendor jar actions must update packed amount");
            assert(Calls(Method(jar, "Update"), "Soltar") && Calls(Method(jar, "Update"), "GetKeyDown"), "R release accesses local input through Update");
            var alt = Method(item, "OnAltActivate");
            assert(Calls(alt, "Atrapar") && alt.Body.Instructions.Any(i => i.Operand is FieldReference f && f.FullName == "System.Single ShipItem::amount" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld),
                "Vendor override must include the actual cube scalar write and jar delegation");
        });
    }
}