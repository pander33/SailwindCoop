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