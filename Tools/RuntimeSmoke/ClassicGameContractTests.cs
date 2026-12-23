using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static readonly Guid Checked104 = new Guid("29728ed1-14bb-4b0b-b0e3-692350a8edfd");
    private static readonly Guid Checked105 = new Guid("2327da23-1c21-44fb-81e4-e9fab92b4c69");
    private static readonly Guid Checked106 = new Guid("13f021ee-fed6-4005-b1a5-d0f7dbe59990");

    private static void RunClassicNativeTests()
    {
        Test("Classic Settings swap keeps usable pause controls on failure", VerifyNativeSettingsPageToggle);
        Test("Classic title Co-op binds the native Settings quit template", VerifyStableTitleMenuLayout);
        Test("Classic shipyard resets only the edited host anchor", VerifyStableAnchorShipyard);
        Test("Classic unrelated anchors skip the stock shipyard log and keep physics", VerifyAnchorShipyardBranch);
        Test("Classic shipyard transpiler accepts the original game body from the installed Harmony", VerifyInstalledHarmonyAnchorBranch);
        Test("Classic guest visual throw does not claim the host's mooring", VerifyStableGuestMooring);
        Test("Classic native behaviour matches installed game IL; drift fails closed", VerifyClassicNativeContracts);
        Test("Classic compatible patches negotiate actual native capabilities, not a version string", VerifyClassicJoinPolicy);
        Test("Classic dock snapshots preserve slot order, holes, repeated references and fail before save staging", VerifyClassicDockLayout);
    }

    private static void VerifyClassicStartupNotice()
    {
        const string fault = "TypeLoadException: source reason\nstack";
        foreach (string game in new[] { "1.0.3", "1.0.3f1", "1.0.3.0", "v1.0.3", "1.0.4", "1.0.5", "1.0.9f1" })
        {
            string message = StartupText.Describe(game, fault);
            Assert(message.Contains("(" + game + ")") && message.Contains("source reason") &&
                !message.Contains("stack") && !message.Contains("Update"), game + " must keep the actual startup fault");
        }
        Assert(StartupText.Describe("1.1.0", fault).Contains("Update Sailwind Co-op") &&
            StartupText.Describe("1.0.2", fault).Contains("Update the game"), "unsupported release guidance");
        foreach (string invalid in new[] { "1.0.5broken", "1.0.5beta", "1.0.5.0.1", "dev", null })
            Assert(StartupText.Describe(invalid, fault).Contains("Check that your game and mod versions match"), "unknown version");
    }

    private static void VerifyClassicJoinPolicy()
    {
        var old = ClassicMooringSchema.LiveField;
        var current = ClassicMooringSchema.SavedField;
        var length = ClassicMooringSchema.SavedLength;
        var missing = ClassicMooringSchema.None;
        byte[] layout = ClassicMooringLayout.Fingerprint(new[] { "dock A", "dock B", "dock A" }, (w,d) => w.Write(d));
        byte[] swapped = ClassicMooringLayout.Fingerprint(new[] { "dock B", "dock A", "dock A" }, (w,d) => w.Write(d));
        string Check(string host, string guest, ClassicMooringSchema local, ClassicMooringSchema remote, bool legacy = false)
            => ClassicGameCompatibility.CheckHello(host, guest, local, remote, legacy, layout, layout);
        Assert(ClassicGameCompatibility.CheckHello("1.0.5", "1.0.6", current, current, false, layout, swapped) != null &&
            ClassicGameCompatibility.CheckHello("1.0.5", "1.0.5", current, current, false, layout, null) != null,
            "a data-only dock reorder or an unavailable table is refused independently of the labelled build");
        Assert(Check("1.0.5", "1.0.6", current, current) == null && Check("1.0.6", "1.0.5", current, current) == null &&
            Check("1.0.5", "1.0.5", current, current) == null, "same behaviour across maintenance patches");
        Assert(Check("1.0.4", "1.0.5", old, current) != null && Check("1.0.5", "1.0.4", current, old) != null &&
            Check("1.0.5", "1.0.5", old, current) != null, "different native behaviour never joins even if labels match");
        Assert(Check("1.0.6", "1.0.6", length, length) == null && Check("1.0.6", "1.0.7", length, length) == null &&
            Check("1.0.5", "1.0.6", current, length) != null && Check("1.0.6", "1.0.5", length, current) != null &&
            Check("1.0.4", "1.0.6", old, length) != null && Check("1.0.6", "1.0.6", length, missing) != null &&
            Check("1.0.6", "1.0.7", length, ClassicMooringSchema.Unsupported) != null &&
            !ClassicGameCompatibility.Known(ClassicMooringSchema.Unsupported),
            "builds that restore the saved rope length join only each other");
        Assert(Check("1.0.3", "1.0.3", old, missing, true) == null && Check("1.0.3", "1.0.3", old, missing) != null &&
            Check("1.0.3", "1.0.4", old, missing, true) != null && Check("1.0.5", "1.0.5", current, missing) != null &&
            Check("1.0.5", "1.0.5", missing, current) != null, "unmarked peer accepted only on released vanilla 1.0.3");
        Assert(ClassicGameCompatibility.CheckPeer(old, missing, true, layout, null) == null &&
            ClassicGameCompatibility.CheckPeer(current, missing, false, layout, null) != null &&
            ClassicGameCompatibility.CheckPeer(current, (ClassicMooringSchema)254, false, layout, layout) != null, "host ACK also needs agreement");
        foreach (var other in new[] { "1.0.2", "1.1.0", "2.0.0", "dev", "1.0.5beta", null })
            Assert(Check("1.0.5", other, current, current) != null && Check(other, "1.0.5", current, current) != null, "invalid family: " + other);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var net = plugin.MainModule.Types.Single(t => t.Name == "CoopNet");
        var poll = net.Methods.Single(m => m.Name == "PollEvents").Body.Instructions.ToList();
        int received = poll.FindIndex(i => i.Operand is MethodReference c && c.DeclaringType.Name == "NetManager" && c.Name == "PollEvents");
        Assert(received >= 0 && received < poll.FindIndex(i => i.Operand is MethodReference c && c.Name == "TickHandshake"),
            "an unanswered Hello ends the join, after the answers already received are handled");
        var hello = net.Methods.Single(m => m.Name == "ValidateHello").Body.Instructions.ToList();
        var wire = hello.FindIndex(i => i.Operand is FieldReference f && f.Name == "ProtocolVersion");
        var check = hello.FindIndex(i => i.Operand is MethodReference c && c.Name == "CheckHello");
        Assert(wire >= 0 && wire < check && CallsStable103(net.Methods.Single(m => m.Name == "HandleHelloAck"), "CheckPeer"),
            "wire version is still checked first; both endpoints then verify their native contracts");
    }

    private sealed class Dock { internal readonly string Site; public Dock(string name) { Site = name; } }
    private static void VerifyClassicDockLayout()
    {
        byte[] Key(params Dock[] slots) => ClassicMooringLayout.Fingerprint(slots, (w,d) => w.Write(d.Site));
        Dock a = new Dock("A"), b = new Dock("B"), copy = new Dock("A"), otherB = new Dock("B");
        var expected = Key(a, null, b, a);
        Assert(ClassicMooringLayout.Matches(expected, Key(copy, null, otherB, copy)), "local instance IDs do not change the witness");
        Assert(!ClassicMooringLayout.Matches(expected, Key(b, null, a, a)) && !ClassicMooringLayout.Matches(expected, Key(a, b, null, a)) &&
            !ClassicMooringLayout.Matches(expected, Key(a, null, b, copy)) && !ClassicMooringLayout.Matches(expected, Key(a, null, b)),
            "order, holes, alias identity, and count are significant");
        ExpectFailure(() => Key()); ExpectFailure(() => Key(new Dock[2])); ExpectFailure(() => Key(new Dock[ClassicMooringLayout.MaxSlots + 1]));
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var proj = plugin.MainModule.Types.Single(t => t.Name == "SaveTransferSync").Methods.Single(m => m.Name == "TryApplyVerifiedWorld");
        var il = proj.Body.Instructions.ToList();
        var check = il.FindIndex(i => i.Operand is MethodReference c && c.Name == "SnapshotMooringsMatch");
        var load = il.FindIndex(i => i.Operand is MethodReference c && c.Name == "ApplyHostSave");
        Assert(check >= 0 && check < load, "the current guest registry is verified before slot staging");
        var loader = proj.DeclaringType.NestedTypes.Single(t => t.Name.StartsWith("<LoadRoutine>")).Methods.Single(m => m.Name == "MoveNext");
        var loading = loader.Body.Instructions.ToList();
        var lastCheck = loading.FindIndex(i => i.Operand is MethodReference c && c.Name == "SnapshotMooringsMatch");
        var staged = loading.FindIndex(i => i.Operand is MethodReference c && c.Name == "BeginGuestLoad");
        Assert(lastCheck >= 0 && lastCheck < staged && staged < loading.FindIndex(i => i.Operand is MethodReference c && c.Name == "ButtonClick"),
            "after waiting for the menu, recheck before applying mod world state or starting native load");
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var send = coop.NestedTypes.Single(t => t.Name.StartsWith("<StreamSaveToClientInner>")).Methods.Single(m => m.Name == "MoveNext");
        var host = send.Body.Instructions.ToList();
        bool Call(Instruction i, string name) => i.Operand is MethodReference c && c.Name == name;
        int pre = host.FindIndex(i => Call(i, "RejectChangedMooringTable")), after = host.FindLastIndex(i => Call(i, "RejectChangedMooringTable"));
        int preparing = host.FindIndex(i => Call(i, "TryPrepareWorldCompatibility")), held = host.FindIndex(i => Call(i, "Hold"));
        Assert(pre >= 0 && pre < preparing && preparing < after && after < held && held < host.FindIndex(i => Call(i, "SendSaveTo")),
            "the host rechecks after asynchronous packing and before pause/send");
    }

    private static void VerifyClassicNativeContracts()
    {
        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var m = game.MainModule;
        var schema = ClassicNativeContract.SaveSchema(m);
        Assert(ClassicGameCompatibility.Known(schema), "unrecognized native mooring save layout in " + m.Mvid);
        if (m.Mvid == Checked105) Assert(schema == ClassicMooringSchema.SavedField, "1.0.5 reads the saved record and serializes the spring");
        if (m.Mvid == Checked106) Assert(schema == ClassicMooringSchema.SavedLength, "1.0.6 also restores the saved rope length");
        if (m.Mvid == Stable103Module || m.Mvid == Checked104)
            Assert(schema == ClassicMooringSchema.LiveField, "older builds read the instance field");
        Assert(ClassicNativeContract.Shipyard(m) && ClassicNativeContract.RopeThrow(m), "observed native game stock anchors/throw tail");
        var body = m.GetType("PickupableBoatMooringRope").NestedTypes.Single(t => t.Name.StartsWith("<ThrowRopeSequence>"))
            .Methods.Single(i => i.Name == "MoveNext").Body;
        var move = body.Instructions;
        var collider = move.Single(i => i.Operand is MethodReference c && c.FullName == "System.Void UnityEngine.Collider::set_enabled(System.Boolean)" &&
            i.Previous.OpCode == OpCodes.Ldc_I4_1);
        // A compiler can switch from ldloc.1 to ldloc.s without changing the owner of the collider.
        var getCollider = collider.Previous.Previous;
        var actorLoad = getCollider.Previous;
        var owner = body.Variables.Single(v => v.VariableType.FullName == "PickupableBoatMooringRope");
        actorLoad.OpCode = OpCodes.Ldloc_S;
        actorLoad.Operand = owner;
        Assert(ClassicNativeContract.RopeThrow(m), "a semantically identical receiver load does not disable a patch");
        collider.Previous.OpCode = OpCodes.Ldc_I4_0;
        Assert(!ClassicNativeContract.RopeThrow(m) && ClassicNativeContract.Shipyard(m), "changed throw contract fails independently");
        var threshold = m.GetType("Anchor").Methods.Single(x => x.Name == "ExtraFixedUpdate").Body.Instructions.Single(
            i => i.OpCode == OpCodes.Ldc_R4 && Equals(i.Operand, 0.01f) && i.Next.Next.OpCode == OpCodes.Ldstr);
        threshold.Operand = 5f;
        Assert(!ClassicNativeContract.Shipyard(m), "different yard threshold isn't treated as qualified");
        var list = m.GetType("SaveableObject").Methods.Single(x => x.Name == "Load").Body.Instructions;
        var index = list.Single(i => i.Operand is FieldReference f && f.FullName == "GPButtonDockMooring[] Moorings::moorings");
        if (schema == ClassicMooringSchema.SavedLength)
        {
            foreach (string name in new[] { "LoadLength", "ForceMoorToClosest" })
            {
                var restore = list.Single(i => i.Operand is MethodReference c && c.Name == name);
                restore.OpCode = OpCodes.Nop;
                Assert(ClassicNativeContract.SaveSchema(m) == ClassicMooringSchema.None, "a changed " + name + " step is not taken for an older layout");
                restore.OpCode = OpCodes.Callvirt;
                Assert(ClassicNativeContract.SaveSchema(m) == schema, name + " restored");
            }
        }
        index.Next.Next.Next.OpCode = OpCodes.Nop;
        Assert(ClassicNativeContract.SaveSchema(m) == ClassicMooringSchema.None, "unknown native save decoder cannot advertise a contract");
    }
}
