using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2CompatibilityRoutes()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var tarpIl = module.MainModule.Types.Single(t => t.Name == "TentandPlankCompat");
        var economyIl = module.MainModule.Types.Single(t => t.Name == "EconomyOverhaulCompat");
        MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition m, string owner, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference r &&
            r.DeclaringType.Name == owner && r.Name == name);
        var pump = Find(tarpIl, "PumpTarps");
        var queueIl = module.MainModule.Types.Single(t => t.Name == "TarpMutationQueue");
        var next = Find(queueIl, "Next");
        Assert(Calls(pump, "TentandPlankCompat", "CanPublishTarpSnapshot") &&
            Calls(pump, "TentandPlankCompat", "BuildPayload") &&
            Calls(pump, "TarpMutationQueue", "Next") && Calls(pump, "TentandPlankCompat", "ApplyPayload") &&
            Calls(pump, "TarpMutationQueue", "ConfirmApplied") &&
            Calls(next, "TarpSnapshotShape", "MarkSeed") &&
            Calls(next, "TarpSnapshotShape", "MarkMutations") &&
            Calls(next, "TarpStateMsg", "Fits") && Calls(pump, "SessionGateway", "SendMod") &&
            !Calls(pump, "TentandPlankCompat", "get_Net") && !Calls(next, "TentandPlankCompat", "get_Net"),
            "tarps retain their payload, wire bound and feature route through the witnessed mutation queue without a Classic socket");
        var names = Find(economyIl, "Apply").Body.Instructions.Select(i => i.Operand as string).ToList();
        int execute = names.FindIndex(name => name == "Execute");
        Assert(execute > 0 && names[execute - 1] == "BulkTrade" && names.Skip(execute).Where(name => name != null).Skip(1).Take(2)
            .SequenceEqual(new[] { "TradeBegin", "TradeEnd" }), "Economy Overhaul trades still pass through the server session's guards");
        foreach (string capture in new[] { "CaptureCarrierFeeReference", "CaptureNativeQuoteReference" })
        {
            var method = Find(economyIl, capture);
            Assert(Calls(method, "CoopBehaviour", "get_CanUseSoloWorldFiles") &&
                !Calls(method, "CoopBehaviour", "get_Net"), capture + " gates opt-in reference work on genuine Solo");
        }

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags staticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name) => asm.GetType("SailwindCoop.Runtime." + name, true);
            Type Sync(string name) => asm.GetType("SailwindCoop.Sync." + name, true);
            var root = Runtime("CoopBehaviour");
            var rootInstance = root.GetProperty("Instance");
            var previousRoot = rootInstance.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(root);
            var authType = Sync("CoopSessionContext");
            var auth = Activator.CreateInstance(authType);
            var sessionType = Runtime("DedicatedClientSession");
            var session = Activator.CreateInstance(sessionType, auth, null, null, null);
            root.GetProperty("Authority").SetValue(coop, auth);
            root.GetProperty("Dedicated").SetValue(coop, session);
            var game = Type.GetType("GameState, Assembly-CSharp", true);
            var playing = game.GetField("playing", staticAny);
            var loading = game.GetField("currentlyLoading", staticAny);
            object previousPlaying = playing.GetValue(null), previousLoading = loading.GetValue(null);
            var tarp = Sync("TentandPlankCompat");
            var enabled = tarp.GetProperty("SyncEnabled", staticAny);
            var snapshots = tarp.GetProperty("TarpSyncEnabled", staticAny);
            object previousEnabled = enabled.GetValue(null), previousSnapshots = snapshots.GetValue(null);
            var publish = tarp.GetMethod("CanPublishTarpSnapshot", staticAny);
            var features = sessionType.GetProperty("EffectiveModFeatures");
            var current = sessionType.GetProperty("State");
            var peerField = sessionType.GetField("_serverPeer", hidden);
            object peer = FormatterServices.GetUninitializedObject(peerField.FieldType);
            Type conn = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
            var connectionState = peerField.FieldType.GetFields(hidden | BindingFlags.Public).Single(f => f.FieldType == conn);
            bool Writable() => (bool)publish.Invoke(null, null);
            bool Solo() => (bool)root.GetProperty("CanUseSoloWorldFiles", hidden).GetValue(coop);
            void State(string state) => current.SetValue(session, Enum.Parse(current.PropertyType, state));
            void SetFeature(string name) => features.SetValue(session, Enum.Parse(features.PropertyType, name));
            void Assign(bool assigned) => authType.GetField("_hasBubbleAssignment", hidden).SetValue(auth, assigned);
            void Lead(bool leader)
            {
                authType.GetField("_localNetId", hidden).SetValue(auth, 17u);
                authType.GetField("_leaderNetId", hidden).SetValue(auth, leader ? 17u : 18u);
            }
            void Peer(bool connected) => peerField.SetValue(session, connected ? peer : null);
            void MarkPublished(bool published) => sessionType.GetField("_joinCommitted", hidden).SetValue(session, published);

            try
            {
                rootInstance.SetValue(null, coop);
                playing.SetValue(null, true);
                loading.SetValue(null, false);
                enabled.SetValue(null, true);
                snapshots.SetValue(null, true);
                connectionState.SetValue(peer, Enum.Parse(conn, "Connected"));
                State("Idle");
                Assert(Solo() && !Writable(), "stable Solo with no Classic socket can capture but cannot publish tarps");

                Peer(true);
                Assign(true);
                Lead(false);
                SetFeature("TentandPlank");
                State("WaitingCatchUp");
                Assert(!Solo() && !Writable(), "catch-up allows existing remote state, not outbound tarp write or Solo file capture");
                State("Playing");
                Assert(!Writable(), "provisional Playing has no published WorldServer session");
                MarkPublished(true);
                Assert(Writable(), "admitted writable follower may publish the negotiated tarp feature without Classic");
                Lead(true);
                Assert(Writable(), "the admitted leader must still broadcast native edits and authoritative tarp reconciliation");
                Assign(false);
                Assert(!Writable(), "lack of current bubble membership forbids tarp publication");
                Assign(true);
                SetFeature("None");
                Assert(!Writable(), "unnegotiated tarp feature cannot be sent");
                SetFeature("TentandPlank");
                Peer(false);
                Assert(!Writable(), "disconnected WorldServer peer cannot publish tarps");
                State("Idle");
                var copy = root.GetField("_loadedDedicatedWorldCopy", hidden);
                copy.SetValue(coop, true);
                Assert(!Solo() && !Writable(), "retained Dedicated copy cannot publish or capture a Solo reference");
            }
            finally
            {
                snapshots.SetValue(null, previousSnapshots);
                enabled.SetValue(null, previousEnabled);
                rootInstance.SetValue(null, previousRoot);
                playing.SetValue(null, previousPlaying);
                loading.SetValue(null, previousLoading);
            }
        });
    }
}
