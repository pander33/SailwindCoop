using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    // Executes the shipping projector, but creates no controller, Unity scene,
    // host, transport or checkpoint. Evidence is intentionally supplied as values.
    private static void VerifyEmbeddedHostStatusProjection()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags visible = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = assembly.GetType("SailwindCoop.Runtime.EmbeddedHostStatus", true);
            var coreType = type.GetNestedType("Core", BindingFlags.NonPublic);
            var ownerType = type.GetNestedType("Owner", BindingFlags.NonPublic);
            object Project(string core, string owner, int port, int playing = 0, int peers = 0, long generation = 0,
                bool paused = false) => Activator.CreateInstance(type, visible, null, new object[]
                {
                    Enum.Parse(coreType, core), Enum.Parse(ownerType, owner), port, playing, peers, generation, paused, true,
                }, null);
            string Stage(object view) => type.GetProperty("Stage", visible).GetValue(view).ToString();
            string Summary(object view) => (string)type.GetProperty("SummaryText", visible).GetValue(view);
            bool DisplaysPort(object view) => Summary(view).Contains("UDP port");

            var stopped = Project("Closed", "PublishedRoute", 49001, 1, 1, 999);
            var starting = Project("Retained", "NotPublished", 0);
            var connecting = Project("Retained", "NotPublished", 49152, 1, 2, 31);
            Assert(Stage(stopped) == "Stopped" && !DisplaysPort(stopped) && !Summary(stopped).Contains("999") &&
                Stage(starting) == "Starting" && !DisplaysPort(starting) &&
                Stage(connecting) == "Connecting" && Summary(connecting).Contains("Waiting for the owner's world"),
                "an unopened world, old sample or listening port is not a running owner session");

            var running = Project("Retained", "PublishedRoute", 49158, 1, 2, 43, paused: true);
            Assert(Stage(running) == "Running" && Summary(running).Contains("Loopback UDP port 49158. Playing: 1. Connected: 2.") &&
                Summary(running).Contains("Checkpoint generation 43.") && Summary(running).Contains("World paused.") &&
                Stage(Project("Retained", "PublishedRoute", 49158, 0, 1)) == "Connecting" &&
                Stage(Project("Retained", "PublishedRoute", 70000, 1, 1)) == "Starting",
                "running requires a confirmed owner plus current, consistent live server facts");

            var lost = Project("Retained", "LostPublishedRoute", 49152, 1, 1, 43);
            Assert(Stage(lost) == "RecoveringOwner" && Summary(lost).Contains("no longer confirmed") &&
                !Summary(lost).Contains("automatically"), "a lost published owner is not a pending new join or an automatic retry");
            Assert(Stage(Project("PreparingStop", "PublishedRoute", 49152, 1, 1)) == "PreparingStop" &&
                Stage(Project("Draining", "LostPublishedRoute", 49152, 1, 1)) == "Draining",
                "shutdown states override stale owner or transport data");
            var terminal = Project("RecoveryRequired", "PublishedRoute", 49152, 1, 1, 6543, paused: true);
            Assert(Stage(terminal) == "RecoveryRequired" && !DisplaysPort(terminal) &&
                !Summary(terminal).Contains("6543") && !Summary(terminal).Contains("paused") &&
                Summary(terminal).Contains("game log"), "an uncertain stop cannot look live or confirm an unverified generation");

            object ProjectFull(string core, string owner, int port, int playing, int peers, bool shopsOpenAtNight) =>
                Activator.CreateInstance(type, visible, null, new object[]
                {
                    Enum.Parse(coreType, core), Enum.Parse(ownerType, owner), port, playing, peers, 1L,
                    false, false, true, false, shopsOpenAtNight,
                }, null);
            bool NightShops(object view) => (bool)type.GetProperty("ShopsOpenAtNight", visible).GetValue(view);
            Assert(NightShops(ProjectFull("Retained", "PublishedRoute", 49158, 1, 1, true)) &&
                !NightShops(ProjectFull("Retained", "PublishedRoute", 49158, 1, 1, false)) &&
                !NightShops(ProjectFull("Closed", "PublishedRoute", 49158, 1, 1, true)) &&
                !NightShops(ProjectFull("RecoveryRequired", "PublishedRoute", 49158, 1, 1, true)),
                "EmbeddedHostStatus must expose ShopsOpenAtNight only while the host is available");
        });
    }

    private static void VerifyEmbeddedStatusQaAudience()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var qa = assembly.GetType("SailwindCoop.Runtime.IsolatedUnityQa", true);
            var marker = qa.GetProperty("HasVerifiedOwnerRun", hidden);
            if (marker == null)
            {
                Assert(!(bool)qa.GetProperty("FixtureBuild", hidden).GetValue(null),
                    "the public artifacts have no private-host presentation marker");
                return;
            }

            var configure = qa.GetMethod("TryConfigure", hidden);
            var runId = qa.GetProperty("VerifiedRunId", hidden);
            const string env = "SAILWIND_COOP_UNITY_QA_RUN";
            const string company = "Raw Lion Workshop";
            string prior = Environment.GetEnvironmentVariable(env);
            string run = Guid.NewGuid().ToString("N");
            string root = Path.Combine(Path.GetTempPath(), "SailwindCoop.UnityQA", run);
            string owner = Path.Combine(root, "clientA");
            string guest = Path.Combine(root, "clientB");
            bool HasOwnerView() => (bool)marker.GetValue(null);
            bool Select(string home, string copy, string checkedCompany = company)
            {
                string product = "SailwindCoopUnityQA_" + run + "_" + copy;
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", company, product);
                return (bool)configure.Invoke(null, new object[] { home, Path.Combine(home, "Sailwind_Data"),
                    Path.Combine(home, "BepInEx", "config"), saves, checkedCompany, product });
            }
            try
            {
                Assert(!HasOwnerView() && !Directory.Exists(root), "an unverified copy has no owner view");
                Directory.CreateDirectory(owner);
                Directory.CreateDirectory(guest);
                Environment.SetEnvironmentVariable(env, run);
                Assert(Select(owner, "A") && HasOwnerView(), "only ordinary verification of the private A layout enables its status");
                Assert(Select(guest, "B") && (string)runId.GetValue(null) == run && !HasOwnerView(),
                    "a verified guest in the same run never inherits the owner display");
                Assert(Select(owner, "A") && HasOwnerView() && !Select(owner, "A", "not the game company") && !HasOwnerView(),
                    "an unverified reconfiguration cannot retain old private data");
            }
            finally
            {
                Environment.SetEnvironmentVariable(env, prior);
                if (Directory.Exists(guest)) Directory.Delete(guest);
                if (Directory.Exists(owner)) Directory.Delete(owner);
                if (Directory.Exists(root)) Directory.Delete(root);
            }
        });
    }

    private static void VerifyPrivateEmbeddedStatusReadOnlyWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        TypeDefinition Type(string name) => module.GetType("SailwindCoop.Runtime." + name);
        MethodDefinition Method(string type, string name) => Type(type).Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition method, string target) => method.Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);

        var snapshot = Method("CoopBehaviour", "ReadEmbeddedHostStatus");
        var panel = Method("DebugOverlay", "RefreshSnapshot");
        var adminPanel = Method("DebugPanel", "SnapshotPanelState");
        Assert(!Calls(adminPanel, "ReadEmbeddedHostStatus"), "the admin-only test panel is not a private status surface");
        var privateRead = Type("EmbeddedHostController").Methods.SingleOrDefault(m => m.Name == "ReadPrivateOwnerStatus");
        Assert(Calls(snapshot, "ReadLocalOwnerStatus"), "the presentation does not replace the ordinary local owner shell");
        if (privateRead == null)
        {
            Assert(!Calls(panel, "ReadEmbeddedHostStatus"), "the public artifacts have no private-host QA panel hook");
            return;
        }

        Assert(Calls(panel, "get_HasVerifiedOwnerRun") && Calls(panel, "ReadEmbeddedHostStatus") &&
            !Calls(panel, "get_CanUseDebugTools") && !Calls(panel, "get_ViewerIsAdmin") &&
            Calls(panel, "get_SummaryText") && Calls(snapshot, "get_HasVerifiedOwnerRun") && Calls(snapshot, "get_EmbeddedOwnerPlaying") &&
            Calls(snapshot, "ReadPrivateOwnerStatus") && Calls(privateRead, "IsCurrentOwnerPreparation") &&
            Calls(privateRead, "IsPrivateUnityQaOfferLinkObservable") && Calls(privateRead, "TryReadPrivateQaOwnerRoute") &&
            Calls(privateRead, "MatchesUnityQaOrdinaryPublishedServerRoute"),
            "the private panel uses the actual published scene and exact ordinary client/server owner pair");

        string[] actions = { "CanAdvanceOwnerAttempt", "TryReadPrivateUnityQaRoutePair", "TryStartPrivateOwnerSession",
            "TryStartPreparedOwner", "TryConnectEmbeddedOwner", "TryPrepareCanonicalStart", "TryOpen", "TryPollPrivateUnityQaOrdinary",
            "TryCancelOwnerPreparation", "Send", "Connect", "Stop", "Dispose", "WriteEmbeddedCheckpoint" };
        Assert(new[] { snapshot, privateRead, Method("EmbeddedHostController", "ReadLocalOwnerStatus") }
                .All(m => !actions.Any(action => Calls(m, action))),
            "observing the panel never advances a deadline, opens, pumps, sends, saves or retires a world");
    }
}
