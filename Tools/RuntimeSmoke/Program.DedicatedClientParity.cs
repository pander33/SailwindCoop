using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyDedicatedClientParity()
    {
        uint visualLayout = CrestPhaseMath.VisualLayoutFingerprint(new[] { 1f, 4f }, new[] { -30f, 18f }, 2);
        Assert(visualLayout != 0u &&
               visualLayout != CrestPhaseMath.VisualLayoutFingerprint(new[] { 4f, 1f }, new[] { -30f, 18f }, 2) &&
               visualLayout != CrestPhaseMath.VisualLayoutFingerprint(new[] { 1f, 4f }, new[] { -40f, 18f }, 2) &&
               CrestPhaseMath.VisualLayoutFingerprint(new[] { 1f }, new[] { 0f, 18f }, 2) == 0u,
            "Crest visual compatibility must preserve wave set basis and component order");
        Assert(CrestPhaseMath.HasCompletePrewarmPhaseLayout(126, 126, missingBoundary: false),
            "complete wind and inertia phase coverage must permit alignment");
        Assert(!CrestPhaseMath.HasCompletePrewarmPhaseLayout(84, 126, missingBoundary: false) &&
               !CrestPhaseMath.HasCompletePrewarmPhaseLayout(84, 84, missingBoundary: true),
            "one missing wave set must block convergence even when all other phase slices match");
        Assert(HorizonVisualPolicy.IsNewer(4, 101, 4, 100) &&
               !HorizonVisualPolicy.IsNewer(4, 100, 4, 100) &&
               !HorizonVisualPolicy.IsNewer(4, 99, 4, 100) &&
               !HorizonVisualPolicy.IsNewer(3, 900, 4, 100) &&
               HorizonVisualPolicy.IsNewer(5, 1, 4, 100) &&
               HorizonVisualPolicy.IsNewer(1, 1, uint.MaxValue, 100),
            "horizon freshness must order generations, ticks and wrap");
        Assert(HorizonVisualPolicy.Prediction(-1f) == 0f &&
               HorizonVisualPolicy.Prediction(70f) == 1.5f &&
               HorizonVisualPolicy.Opacity(7.9f) == 1f &&
               HorizonVisualPolicy.Opacity(10f) == .5f &&
               HorizonVisualPolicy.Opacity(12f) == 0f && HorizonVisualPolicy.Retired(12f),
            "horizon extrapolation must freeze before the stale fade and retirement");
        Assert(HorizonVisualPolicy.MaxVisible < HorizonVisualPolicy.MaxTracked &&
               HorizonVisualPolicy.MaxTracked < HorizonVisualPolicy.MaxFences,
            "presentation, memory and stale-fence budgets must stay bounded");
        float stable = 0f;
        bool Settled(float dt, float phases, float weight, float clock)
            => CrestPhaseMath.PrewarmConverged(ref stable, dt, phases, weight, clock);
        Assert(!Settled(3f, 0, 0, 0), "one frame cannot complete prewarm");
        Assert(!Settled(0.1f, 0.1f, 0, 0) && stable == 0f, "phase excursion must reset convergence");
        Assert(!Settled(0.1f, 0, 0.02f, 0) && !Settled(0.1f, 0, 0, -0.5f),
            "wind weight and clock must settle too");
        Assert(!Settled(0.1f, float.NaN, 0, 0) && stable == 0f, "missing phases are not convergence");
        for (int i = 0; i < 7; i++)
            Assert(!Settled(0.1f, 0.005f, 0.001f, 0.01f), "prewarm cleared too soon");
        Assert(Settled(0.1f, 0.005f, 0.001f, 0.01f), "stable waves must end prewarm");

        WithRuntimeAssembly(asm =>
        {
            var roster = asm.GetType("SailwindCoop.Net.CrewRosterStateMsg", true);
            var menu = asm.GetType("SailwindCoop.Runtime.GameCoopSettingsUI", true);
            var label = menu.GetMethod("DedicatedWalletLabel", BindingFlags.Static | BindingFlags.NonPublic);
            string Wallet(object data) => (string)label.Invoke(null, new[] { data });
            object crew = Activator.CreateInstance(roster);
            Assert(Wallet(null) == "Waiting for crew", "a pending roster must not inherit Classic wallet settings");
            roster.GetField("UseSharedTreasury").SetValue(crew, true);
            roster.GetField("IsSoloCrew").SetValue(crew, true);
            Assert(Wallet(crew) == "Personal wallet", "ordinary solo players use their personal wallet");
            roster.GetField("CrewMode").SetValue(crew, (byte)1);
            Assert(Wallet(crew) == "Crew treasury", "single_crew mode must show the shared treasury even when alone");
            roster.GetField("UseSharedTreasury").SetValue(crew, false);
            Assert(Wallet(crew) == "Personal wallet", "disabled treasury must not appear shared");

            var context = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            var controller = asm.GetType("SailwindCoop.Sync.BubbleClientController", true);
            var client = asm.GetType("SailwindCoop.Sync.VesselHandoverClient", true);
            var commitType = asm.GetType("SailwindCoop.Net.VesselHandoverCommitMsg", true);
            object authority = Activator.CreateInstance(context);
            const ushort boat = 17;
            context.GetMethod("ApplyBubbleAssign").Invoke(authority,
                new object[] { 1u, 3u, 7u, 7u, new[] { boat }, Array.Empty<ushort>(), true });
            object bubbles = Activator.CreateInstance(controller, authority, null);
            object handovers = Activator.CreateInstance(client, authority, null, bubbles);
            var pending = (Dictionary<ushort, float>)controller.GetField("_pendingHandoverReleaseAt",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(bubbles);
            pending.Add(boat, 1f);
            object commit = Activator.CreateInstance(commitType);
            commitType.GetField("BoatIndex").SetValue(commit, boat);
            void Commit(uint epoch)
            {
                commitType.GetField("NewEpoch").SetValue(commit, epoch);
                client.GetMethod("OnCommit").Invoke(handovers, new[] { commit });
            }
            Commit(2u);
            Assert(pending.ContainsKey(boat), "an earlier commit cleared the current fallback");
            Commit(3u);
            Assert(pending.ContainsKey(boat), "an unsolicited commit without a staged claim released the authoring fence");
            pending.Clear();

            // No Unity scene is required: a superseded layout must be dropped before
            // checking any native scene readiness or trying to close a shipyard.
            var bookType = asm.GetType("SailwindCoop.Net.BoatGenerationBook", true);
            object book = bookType.GetField("Session").GetValue(null);
            var receive = client.GetMethod("OnSnapshot");
            var snapshotType = receive.GetParameters()[0].ParameterType;
            var sender = receive.GetParameters()[1].ParameterType;
            var parameters = sender.GetMethod("Invoke").GetParameters()
                .Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            Delegate send = Expression.Lambda(sender, Expression.Empty(), parameters).Compile();
            bool Awaiting() => (bool)client.GetMethod("IsHandoverAwaitingSnapshot").Invoke(handovers, new object[] { boat });
            void Queue(uint generation)
            {
                object snap = Activator.CreateInstance(snapshotType);
                snapshotType.GetField("BoatIndex").SetValue(snap, boat);
                snapshotType.GetField("NewEpoch").SetValue(snap, 3u);
                snapshotType.GetField("Generation").SetValue(snap, generation);
                receive.Invoke(handovers, new object[] { snap, send });
            }
            foreach (uint generation in new[] { 4u, 0u })
            {
                bookType.GetMethod("Set").Invoke(book, new object[] { boat, 4u });
                Queue(3u);
                Assert(!Awaiting(), "stale layout entered the takeover queue");
                Queue(generation);
                Assert(Awaiting(), "current or unversioned snapshot was discarded before a refit");
                bookType.GetMethod("Next").Invoke(book, new object[] { boat });
                client.GetMethod("Tick").Invoke(handovers, new object[] { 0.1f, 100L });
                Assert(!Awaiting(), "queued handover survived a newer refit layout");
            }
        });

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            string[] Calls(string type, string method) => plugin.MainModule.Types
                .Single(t => t.FullName == "SailwindCoop.Sync." + type).Methods.Single(m => m.Name == method)
                .Body.Instructions.Select(i => i.Operand as MethodReference).Where(m => m != null)
                .Select(m => m.Name).ToArray();
            var handoverTick = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VesselHandoverClient")
                .Methods.Single(m => m.Name == "TickInWorld").Body.Instructions.ToList();
            int advance = handoverTick.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                i.Operand is FieldReference field && field.Name == "WaitElapsed");
            int close = handoverTick.FindIndex(i => i.Operand is MethodReference call && call.Name == "CloseForHandover");
            Assert(advance >= 0 && advance < close,
                "a suspended shipyard must consume the same timeout budget as a missing hull");
            Assert(Calls("VesselHandoverClient", "OnFreeze").Contains("CaptureHandoverDeckItems") &&
                   Calls("VesselHandoverClient", "ApplyTakeover").Contains("ApplyHandoverDeckItems"),
                "both ends of a handover must transfer deck poses");
            Assert(!Calls("ItemSync", "ApplyHandoverDeckItems").Contains("ReconcileColdWakeupDeckItems"),
                "a sparse live-pose overlay must not replace the deck manifest");
            Assert(Calls("FarBoatRenderer", "Tick").Contains("HoldStaleGhost") &&
                   !Calls("FarBoatRenderer", "HoldStaleGhost").Contains("RestorePhysics"),
                "a stale horizon packet must not return physics to a distant ghost");
            var proxy = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.HorizonVisualProxy");
            var proxyCalls = proxy.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as MethodReference).Where(m => m != null).ToArray();
            Assert(Calls("FarBoatRenderer", "Tick").Contains("Tick") &&
                   Calls("FarBoatRenderer", "OnAssignment").Contains("OnAssignment") &&
                   proxyCalls.All(m => m.DeclaringType.Name != "Rigidbody" &&
                       m.DeclaringType.Name != "DynamicBoatCloneManager" &&
                       m.DeclaringType.Name != "SaveableObject" &&
                       m.DeclaringType.Name != "ShipItem" && m.DeclaringType.Name != "Light"),
                "opt-in horizon rendering must never manipulate real boats, items, or physical lighting");
            Assert(Calls("CrestPhaseSlewer", "Tick").Contains("PrewarmConverged") &&
                   Calls("CrestPhaseSlewer", "Tick").Contains("Clear"),
                "Crest must leave prewarm after sustained convergence");
        }
    }
}
