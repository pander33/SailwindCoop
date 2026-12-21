using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyEmbeddedQaSecondClientBlockProjection()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags visible = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var diagnostic = assembly.GetType("SailwindCoop.Runtime.EmbeddedQaSecondClientReadiness");
            if (diagnostic == null)
            {
                Assert(assembly.GetType("SailwindCoop.Runtime.EmbeddedQaSecondClientBlock") == null,
                    "an edition without private owner diagnostics cannot publish a second-client decision");
                return;
            }
            var status = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostStatus", true);
            var core = status.GetNestedType("Core", BindingFlags.NonPublic);
            var owner = status.GetNestedType("Owner", BindingFlags.NonPublic);
            object View(string shell, string publication, int playing, int connected, bool loopback = true) =>
                Activator.CreateInstance(status, visible, null, new object[]
                {
                    Enum.Parse(core, shell), Enum.Parse(owner, publication), 49152, playing, connected, 2L, false, loopback,
                }, null);
            string Block(object view) => diagnostic.GetMethod("GetBlock", hidden).Invoke(null, new[] { view }).ToString();
            string StatusNote(object view) => (string)diagnostic.GetMethod("StatusNote", hidden).Invoke(null, new[] { view });

            var pending = View("Retained", "NotPublished", 1, 1);
            var published = View("Retained", "PublishedRoute", 1, 1);
            var ordinary = View("Retained", "PublishedRoute", 1, 1, loopback: false);
            var unexpected = View("Retained", "PublishedRoute", 1, 2);
            Assert(Block(pending) == "OwnerNotPublished" && StatusNote(pending).Contains("blocked") &&
                Block(published) == "OwnerOnlyAdmission" &&
                StatusNote(published).Contains("blocked") && StatusNote(published).Contains("Only the owner can join") &&
                Block(ordinary) == "NotPrivateOwnerStatus" && StatusNote(ordinary) == "" &&
                Block(unexpected) == "UnexpectedPeerState",
                "one published owner is a diagnostic fact, never evidence of a second admission");
            foreach (string phase in new[] { "Closed", "PreparingStop", "Draining", "RecoveryRequired" })
                Assert(Block(View(phase, "PublishedRoute", 1, 1)) == "OwnerNotPublished",
                    "a stale owner observation cannot survive " + phase);
            Assert(Block(View("Retained", "LostPublishedRoute", 1, 1)) == "OwnerNotPublished",
                "a lost owner route cannot make any second-client claim");
        });
    }

    private static void VerifyEmbeddedQaSecondClientStatusBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition RuntimeType(string name) => module.GetType("SailwindCoop.Runtime." + name);
        TypeDefinition ServerType(string name) => module.GetType("SailwindCoop.WorldServer." + name);
        MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);

        var overlayType = RuntimeType("DebugOverlay");
        var overlay = Method(overlayType, "RefreshSnapshot");
        var diagnostic = RuntimeType("EmbeddedQaSecondClientReadiness");
        var block = RuntimeType("EmbeddedQaSecondClientBlock");
        if (diagnostic == null)
        {
            Assert(block == null && !Calls(overlay, "StatusNote"), "the shipping assemblies do not have the QA diagnostic");
            return;
        }

        var coop = RuntimeType("CoopBehaviour");
        var gui = Method(coop, "OnGUI");
        var draw = Method(overlayType, "Draw");
        var snapshot = Method(coop, "ReadEmbeddedHostStatus");
        var ownerStatus = Method(RuntimeType("EmbeddedHostController"), "ReadPrivateOwnerStatus");
        Assert(gui.Body.Instructions.Any(i => i.Operand is MethodReference call &&
            call.Name == "Draw" && call.DeclaringType.FullName == overlayType.FullName) &&
            Calls(draw, "RefreshSnapshot") && draw.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld &&
                i.Operand is FieldReference field && field.Name == "_viewPrivateEmbeddedStatus"),
            "the existing Show Status overlay actually renders this verified private snapshot");
        Assert(block != null && !diagnostic.IsPublic && Calls(overlay, "StatusNote") &&
            Calls(overlay, "get_HasVerifiedOwnerRun") && Calls(overlay, "ReadEmbeddedHostStatus") &&
            Calls(snapshot, "ReadPrivateOwnerStatus") && Calls(snapshot, "get_PrivateOwnerPlaying") &&
            Calls(ownerStatus, "TryReadPrivateQaOwnerRoute") && Calls(ownerStatus, "MatchesUnityQaOrdinaryPublishedServerRoute"),
            "only the verified owner display uses the actual published scene and matched server/client route");
        var actions = new[] { "TryReadPrivateUnityQaRoutePair", "CanAdvancePrivateUnityQaOrdinary", "TryPrepareUnityQaAccess",
            "GrantAdmin", "AddWhitelist", "RemoveWhitelist", "TryBindUnityQaOrdinaryLoopback", "Start", "Connect", "Stop", "Send" };
        Assert(new[] { overlay, snapshot, ownerStatus, Method(diagnostic, "StatusNote"), Method(diagnostic, "GetBlock") }
            .All(method => !actions.Any(action => Calls(method, action))),
            "the note never advances the deadline, opens a route, or grants access");

        var bind = Method(ServerType("LiteNetLibWorldTransport"), "TryBindUnityQaOrdinaryLoopback");
        var start = ServerType("EmbeddedStartCandidates");
        var policy = Method(start, "HasExistingOrdinaryQaPolicy");
        var ownerPair = Method(start, "MatchesUnityQaOrdinaryPublishedServerRoute");
        Assert(bind.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
            i.Operand is FieldReference field && field.Name == "_maxClients" && i.Previous?.OpCode == OpCodes.Ldc_I4_1) &&
            Calls(policy, "HasExclusiveExistingQaAcl") && Calls(ownerPair, "HasExclusiveExistingQaAcl"),
            "current private transport and startup/runtime ACL are still owner-only; this diagnostic did not widen either gate");
    }
}
