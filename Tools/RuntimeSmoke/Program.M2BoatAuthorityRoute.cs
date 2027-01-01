using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2BoatAuthorityRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var awake = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        Assert(awake.Body.Instructions.Select(i => i.Operand as MethodReference).Any(m =>
            m?.Name == ".ctor" && m.DeclaringType.Name == "BoatAuthority" && m.Parameters.Count == 0),
            "production boat activity must not keep the Classic transport");
        var typeCode = plugin.MainModule.Types.Single(t => t.Name == "BoatAuthority");
        MethodDefinition Find(string name) => typeCode.Methods.Single(m => m.Name == name);
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == target);
        var patches = plugin.MainModule.Types.Single(t => t.Name == "BoatActivityPatches");
        MethodDefinition Hook(string name) => patches.Methods.Single(m => m.Name == name);
        var massHook = Hook("PostBoatMassUpdate");
        var body = Hook("CanAuthorBodyPhysics");
        var dist = Hook("PostDistanceCheck");
        var distanceGrant = dist.Body.Instructions.Single(i => (i.Operand as MethodReference)?.Name == "CanAuthorBodyPhysics");
        var locator = plugin.MainModule.Types.Single(t => t.Name == "BoatLocator").Methods.Single(m => m.Name == "TryGetSameSaveableRoot");
        Assert(Calls(Hook("PreSetHidden"), "ShouldKeepHorizonAwake") &&
            Calls(Hook("WantsHullVisible"), "WakingForJoin") && Calls(Hook("WantsHullVisible"), "DrivesRemoteBoat") &&
            Calls(Hook("WantsHullVisible"), "Drives") && !Calls(dist, "ShouldKeepHorizonAwake") &&
            !Calls(dist, "WantsHullVisible") && dist.Parameters[1].Name == "___rigidbody" &&
            distanceGrant.Previous.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_1 &&
            distanceGrant.Next.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
            Calls(massHook, "get_isKinematic") && Calls(massHook, "CanAuthorBodyPhysics") && Calls(massHook, "Invoke") &&
            Calls(body, "TryGetSameSaveableRoot") && Calls(body, "FindByIndex") && Calls(body, "DrivesBody") &&
            Calls(body, "IsChildOf") && body.Body.Instructions.Count(i => (i.Operand as MethodReference)?.Name == "FindBody") == 2 &&
            Calls(body, "Suspended") && Calls(body, "Include") && Calls(body, "get_Granted") &&
            Calls(locator, "TryGetVesselRoot") && locator.Body.Instructions.Count(i =>
                i.Operand is FieldReference f && f.Name == "Saveable") == 2,
            "SetHidden alone accepts a visual wake; DistanceCheck and extra mass must require the same whole native body and prove aliases, drives and refits");

        // Verify the installed game contract without running Unity. A flag that looks visual controls
        // the cached Rigidbody, so a change to the native implementation needs a fresh review.
        using (var game = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(ResolveGameRootDir(FindRepoRoot()),
            "Sailwind_Data", "Managed", "Assembly-CSharp.dll")))
        {
            var horizon = game.MainModule.Types.Single(t => t.Name == "BoatHorizon");
            var update = horizon.Methods.Single(m => m.Name == "Update").Body.Instructions
                .Select(i => (i.Operand as MethodReference)?.Name).ToList();
            var kinematic = horizon.Methods.Single(m => m.Name == "UpdateKinematic");
            Assert(update.IndexOf("DistanceCheck") >= 0 && update.IndexOf("UpdateKinematic") > update.IndexOf("DistanceCheck") &&
                horizon.Methods.Single(m => m.Name == "Awake").Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                    i.Operand is FieldReference f && f.Name == "rigidbody" && f.FieldType.Name == "Rigidbody") &&
                kinematic.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "closeToPlayer") &&
                kinematic.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "rigidbody") && Calls(kinematic, "set_isKinematic") &&
                Calls(game.MainModule.Types.Single(t => t.Name == "BoatHorizonPerformanceSwitcher").Methods.Single(m => m.Name == "SetHidden"), "SetActive"),
                "native radius changes physics after DistanceCheck; SetHidden only controls activation");
            var boatMass = game.MainModule.Types.Single(t => t.Name == "BoatMass");
            var boatMassTick = boatMass.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.Parameters.Count == 0)
                ?? boatMass.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 0);
            var applyIl = Hook("Apply").Body.Instructions;
            var boatMassLookups = new System.Collections.Generic.List<string>();
            for (int i = 0; i < applyIl.Count; i++)
            {
                if (applyIl[i].OpCode.Code != Mono.Cecil.Cil.Code.Ldtoken ||
                    !(applyIl[i].Operand is TypeReference tr) || tr.Name != "BoatMass") continue;
                for (int j = i + 1; j < applyIl.Count; j++)
                {
                    if (applyIl[j].OpCode.Code == Mono.Cecil.Cil.Code.Ldtoken &&
                        applyIl[j].Operand is TypeReference next && next.FullName != "System.String") break;
                    if (applyIl[j].OpCode.Code == Mono.Cecil.Cil.Code.Ldstr)
                        boatMassLookups.Add((string)applyIl[j].Operand);
                    if (applyIl[j].Operand is MethodReference mr && (mr.Name == "Install" || mr.Name == "InstallAny")) break;
                }
            }
            Assert(boatMassTick != null && boatMassLookups.Contains(boatMassTick.Name),
                "BoatActivityPatches.Apply must look up the installed BoatMass tick method: " + (boatMassTick?.Name ?? "<missing>"));
        }
        var npcType = plugin.MainModule.Types.Single(t => t.Name == "NpcBoatPatches");
        var npc = npcType.Methods.Single(m => m.Name == "PostDistanceCheck");
        var isNpc = npcType.Methods.Single(m => m.Name == "IsNativeNpcHorizon");
        var rebuildNpc = npcType.Methods.Single(m => m.Name == "RebuildNpcHorizonCache");
        var updateVis = npcType.Methods.Single(m => m.Name == "UpdateNpcHorizonVisibility");
        var resetExt = npcType.Methods.Single(m => m.Name == "ResetRemoteExtensions");
        var resetIl = resetExt.Body.Instructions.ToList();
        int resetRevalidateIdx = resetIl.FindIndex(i => (i.Operand as MethodReference)?.Name == "IsNativeNpcHorizon");
        int resetReleaseIdx = resetIl.FindIndex(i => (i.Operand as MethodReference)?.Name == "ShouldReleaseRemoteExtension");
        int resetKinIdx = resetIl.FindIndex(i => (i.Operand as MethodReference)?.Name == "set_isKinematic");
        var preSetHidden = Hook("PreSetHidden");
        var preSetIl = preSetHidden.Body.Instructions.ToList();
        int updateVisIdx = preSetIl.FindIndex(i => (i.Operand as MethodReference)?.Name == "UpdateNpcHorizonVisibility");
        int awakeIdx = preSetIl.FindIndex(i => (i.Operand as MethodReference)?.Name == "ShouldKeepHorizonAwake");
        int firstNewStateReadIdx = preSetIl.FindIndex(i =>
            (i.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_1 ||
             (i.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg || i.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_S) &&
             i.Operand is ParameterDefinition p && p.Index == 1) &&
            i.Next != null && (i.Next.OpCode.Code == Mono.Cecil.Cil.Code.Ldind_U1 || i.Next.OpCode.Code == Mono.Cecil.Cil.Code.Ldind_I1));
        bool ChecksComponentInParent(MethodDefinition method, string typeName) =>
            method.Body.Instructions.Select(i => i.Operand).OfType<GenericInstanceMethod>().Any(m =>
                m.Name == "GetComponentInParent" && m.GenericArguments.Any(a => a.Name == typeName));
        Assert(Calls(npc, "IsNativeNpcHorizon") && Calls(npc, "CrewNearNpc") &&
            npc.Body.Instructions.Single(i => (i.Operand as MethodReference)?.Name == "CrewNearNpc").Next.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
            Calls(isNpc, "TryNetworkBoats") && Calls(isNpc, "RebuildNpcHorizonCache") && Calls(isNpc, "NpcSlotsChanged") &&
            Calls(rebuildNpc, "ClassifyNativeNpcHorizon") && Calls(rebuildNpc, "IndexOf") &&
            Calls(rebuildNpc, "FindAllBoats") && Calls(rebuildNpc, "FindBody") &&
            ChecksComponentInParent(rebuildNpc, "PurchasableBoat") &&
            updateVisIdx >= 0 && awakeIdx > updateVisIdx && firstNewStateReadIdx > updateVisIdx &&
            Calls(updateVis, "IsNativeNpcHorizon") && Calls(updateVis, "EvaluateHorizonSwitcher") &&
            Calls(updateVis, "ResetRemoteExtensions") && !Calls(updateVis, "Remove") &&
            resetRevalidateIdx >= 0 && resetReleaseIdx > resetRevalidateIdx && resetKinIdx > resetReleaseIdx,
            "NPC distance postfix, SetHidden hook and reset cleanup must revalidate native NPC classification, exclude shared-body BoatLocator/PurchasableBoat vessels, run before any newState branch, and retain remote-extension tracking until confirmed release");
        Assert(!patches.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand as MethodReference).Any(m => m?.DeclaringType.Name == "CoopNet" || m?.Name == "get_Net"),
            "none of the native horizon or mass hooks may use a Classic carrier");
        var activity = Find("AnyActorNear");
        Assert(!typeCode.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            typeCode.Methods.Single(m => m.IsConstructor && !m.IsStatic).Parameters.Count == 0 &&
            Calls(activity, "CanUseActivity") && Calls(Find("CanUseActivity"), "SimulatesBoat") &&
            Calls(activity, "TransformPoint") && Calls(activity, "RealToLocal") &&
            activity.Body.Instructions.Any(i => i.Operand is float seconds && seconds == 5f),
            "current vessel lease, world/deck projection, and five-second pose validity must stay intact");
        Assert(Calls(Find("Record"), "ResolvePoseActor") && Calls(Find("Record"), "TryStartActivityCut"),
            "the real pose path must use the exact WorldServer route and cut");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            Type coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            Type sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            Type boatType = assembly.GetType("SailwindCoop.Sync.BoatAuthority", true);
            Type authorityType = assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            Type peerType = Type.GetType("LiteNetLib.NetPeer, LiteNetLib", true);
            var active = boatType.GetProperty("Instance");
            object previous = active.GetValue(null);
            var coop = coopType.GetProperty("Instance");
            object previousCoop = coop.GetValue(null);
            object runtime = FormatterServices.GetUninitializedObject(coopType);
            object authority = Activator.CreateInstance(authorityType);
            object dedicated = Activator.CreateInstance(sessionType, authority, null, null, null);
            object currentPeer = FormatterServices.GetUninitializedObject(peerType);
            object previousPeer = FormatterServices.GetUninitializedObject(peerType);
            Type connection = peerType.GetProperty("ConnectionState").PropertyType;
            var live = peerType.GetFields(hidden | BindingFlags.Public).Single(f => f.FieldType == connection);
            foreach (var peer in new[] { currentPeer, previousPeer })
                live.SetValue(peer, Enum.Parse(connection, "Connected"));
            var resolve = boatType.GetMethod("ResolvePoseActor", BindingFlags.Static | BindingFlags.NonPublic);
            uint Actor(object peer, uint id) => (uint)resolve.Invoke(null, new[] { runtime, peer, (object)id });
            void Phase(string name)
            {
                var state = sessionType.GetProperty("State");
                state.GetSetMethod(true).Invoke(dedicated, new[] { Enum.Parse(state.PropertyType, name) });
            }
            void Set(string name, object value) => sessionType.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .GetSetMethod(true).Invoke(dedicated, new[] { value });
            void Peer(object peer) => sessionType.GetField("_serverPeer", hidden).SetValue(dedicated, peer);
            void Flag(string name, bool on) => sessionType.GetField(name, hidden).SetValue(dedicated, on);

            try
            {
                coop.GetSetMethod(true).Invoke(null, new[] { runtime });
                var production = Activator.CreateInstance(boatType, nonPublic: true);
                bool Begin(object peer) =>
                    (bool)boatType.GetMethod("TryStartActivityCut", hidden).Invoke(production, new[] { runtime, peer });
                bool Use(ushort vessel) =>
                    (bool)boatType.GetMethod("CanUseActivity", hidden).Invoke(production, new object[] { vessel });
                var hooks = assembly.GetType("SailwindCoop.Sync.BoatActivityPatches", true);
                const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
                bool Mass(ushort id) => (bool)hooks.GetMethod("CanAuthorHullPhysics", stat).Invoke(null, new object[] { runtime, id });
                bool Visible(ushort id) => (bool)hooks.GetMethod("WantsHullVisible", stat).Invoke(null, new object[] { runtime, id, null });
                Assert(!Mass(19) && !Visible(19), "Solo must not acquire a co-op mass or horizon override");
                var npcPatches = assembly.GetType("SailwindCoop.Sync.NpcBoatPatches", true);
                var npcRange = npcPatches.GetMethod("CrewNearNpc", stat);
                var vector = npcRange.GetParameters()[1].ParameterType;
                object At(float x) => Activator.CreateInstance(vector, x, 0f, 0f);
                var sailors = (IList)Activator.CreateInstance(npcRange.GetParameters()[2].ParameterType);
                sailors.Add(At(10f));
                bool WakeNpc(bool flag, float x) => (bool)npcRange.Invoke(null, new object[] { flag, At(x), sailors });
                Assert(!WakeNpc(false, 10f) && WakeNpc(true, 10f) && WakeNpc(true, 1010f) && !WakeNpc(true, 1010.1f),
                    "a nearby remote sailor within 1000m wakes a true NPC, never an ordinary hull; 1000.1m wakes neither");

                // Behavioral tests for NPC classification, 1000-3000m & >3000m switcher wake,
                // leadership release, fresh-pose gating, origin compensation, and follower horizon refresh.
                var classify = npcPatches.GetMethod("ClassifyNativeNpcHorizon", stat);
                bool Classify(bool reg, bool purch, bool player, bool sharedBody) =>
                    (bool)classify.Invoke(null, new object[] { reg, purch, player, sharedBody });
                Assert(Classify(true, false, false, false) && !Classify(false, false, false, false) &&
                    !Classify(true, true, false, false) && !Classify(true, false, true, false) &&
                    !Classify(true, false, false, true) && !Classify(true, true, true, true),
                    "only registered native NPC hulls that are neither purchasable nor registered player vessels or shared player bodies qualify");

                var evalSwitcher = npcPatches.GetMethod("EvaluateHorizonSwitcher", stat);
                bool Eval(bool leader, bool isNpcFlag, bool close, bool wasExt, float npcX, IList list, bool curVis, out bool nextVis, out bool clearCd)
                {
                    var args = new object[] { leader, isNpcFlag, close, wasExt, At(npcX), list, curVis, false, false };
                    bool ch = (bool)evalSwitcher.Invoke(null, args);
                    nextVis = (bool)args[7];
                    clearCd = (bool)args[8];
                    return ch;
                }
                var emptySailors = (IList)Activator.CreateInstance(npcRange.GetParameters()[2].ParameterType);
                // Leader at 1500m (curVis=true, close=false), remote at 500m (x=10 vs npcX=510): must clear cooldown immediately.
                bool midChanged = Eval(true, true, false, false, 510f, sailors, true, out bool midVis, out bool midCd);
                Assert(midChanged && midVis && midCd,
                    "1000-3000m NPC with nearby remote must clear its 10-20s native cooldown immediately");
                // Leader at 3500m (curVis=false, close=false), remote at 500m: must activate and clear cooldown.
                bool farChanged = Eval(true, true, false, false, 510f, sailors, false, out bool farVis, out bool farCd);
                Assert(farChanged && farVis && farCd,
                    ">3000m NPC with nearby remote must activate and clear cooldown");
                // Boundary 1000.0m vs 1000.1m.
                Eval(true, true, false, false, 1010f, sailors, false, out bool exactVis, out bool exactCd);
                Eval(true, true, false, false, 1010.1f, sailors, false, out bool pastVis, out bool pastCd);
                Assert(exactVis && exactCd && !pastVis && !pastCd,
                    "NPC switcher boundary must match exact 1000m activation radius");
                // Non-leader (follower/disconnected/provisional) never extends.
                bool folChanged = Eval(false, true, false, false, 510f, sailors, false, out bool folVis, out bool folCd);
                Assert(!folChanged && !folVis && !folCd,
                    "non-leader must never extend NPC visibility or cooldown");
                // Last nearby remote leaves while previously remote-extended: clear cooldown so native DistanceCheck freezes it.
                bool leftFarChanged = Eval(true, true, true, true, 510f, emptySailors, false, out bool leftFarVis, out bool leftFarCd);
                bool leftMidChanged = Eval(true, true, true, true, 510f, emptySailors, true, out bool leftMidVis, out bool leftMidCd);
                Assert(leftFarChanged && !leftFarVis && leftFarCd &&
                    leftMidChanged && leftMidVis && leftMidCd,
                    "leaving remote player must expire prior remote extension cleanly in both distance bands");

                var releaseExt = npcPatches.GetMethod("ShouldReleaseRemoteExtension", stat);
                Assert((bool)releaseExt.Invoke(null, new object[] { true, false, false }) &&
                    !(bool)releaseExt.Invoke(null, new object[] { false, false, false }) &&
                    !(bool)releaseExt.Invoke(null, new object[] { true, true, false }) &&
                    !(bool)releaseExt.Invoke(null, new object[] { true, false, true }),
                    "authority loss releases only revalidated non-local native NPC extensions without touching player vessels or genuine local proximity");

                var playerSyncType = assembly.GetType("SailwindCoop.Sync.PlayerSync", true);
                var freshPose = playerSyncType.GetMethod("IsFreshRemotePose", stat);
                bool Fresh(bool hasSample, bool waiting, int frame, float now, float stateAt, float appliedAt, float x) =>
                    (bool)freshPose.Invoke(null, new object[] { hasSample, waiting, frame, now, stateAt, appliedAt, 5f, At(x) });
                Assert(Fresh(true, false, 10, 100f, 96f, 96f, 10f) &&
                    !Fresh(true, true, 10, 100f, 99f, 99f, 10f) &&
                    !Fresh(true, false, -1, 100f, 99f, 99f, 10f) &&
                    !Fresh(false, false, 10, 100f, 99f, 99f, 10f) &&
                    !Fresh(true, false, 10, 100f, 94.9f, 99f, 10f) &&
                    !Fresh(true, false, 10, 100f, 99.9f, 94.9f, 10f) &&
                    !Fresh(true, false, 10, 100f, 99f, float.NegativeInfinity, 10f) &&
                    !Fresh(true, false, 10, 100f, 99f, 99f, float.NaN),
                    "only resolved, finite remote poses with both fresh receipt and fresh application within 5 seconds may activate distant NPC boats");
                var compensate = playerSyncType.GetMethod("CompensateOriginShift", stat);
                object shifted = compensate.Invoke(null, new object[] { At(100f), At(50f), At(250f), true });
                object unshifted = compensate.Invoke(null, new object[] { At(100f), At(50f), At(250f), false });
                Assert(Math.Abs((float)vector.GetField("x").GetValue(shifted) - 300f) < 0.001f &&
                    Math.Abs((float)vector.GetField("x").GetValue(unshifted) - 100f) < 0.001f,
                    "origin shift compensation must adjust remote position by (currentZeroLocal - placedZeroLocal) when CoordSpace is ready");

                var followerRefresh = assembly.GetType("SailwindCoop.Sync.NpcBoatSync", true).GetMethod("ShouldRefreshFollowerHorizon", stat);
                bool Refresh(bool applied, bool active, float prevX, float newX, bool hasObs, float obsX) =>
                    (bool)followerRefresh.Invoke(null, new object[] { applied, active, At(prevX), At(newX), hasObs, At(obsX), 3000f });
                Assert(Refresh(false, true, 0f, 0f, true, 0f) &&
                    Refresh(true, true, 0f, 300f, true, 0f) &&
                    Refresh(true, false, 900f, 905f, true, 0f) &&
                    !Refresh(true, true, 900f, 905f, true, 0f) &&
                    !Refresh(true, false, 3500f, 3505f, true, 0f),
                    "follower refreshes horizon cooldown on initial placement, large jump, or inactive boat entering visibility range");
                var coverageType = hooks.GetNestedType("BodyCoverage", BindingFlags.NonPublic);
                object[] Hull(ushort id, ushort sharedRoot = ushort.MaxValue, bool hullRefit = false, bool rootRefit = false) =>
                    new object[] { runtime, id, sharedRoot, hullRefit, rootRefit };
                bool Body(params object[][] rows)
                {
                    var coverage = Activator.CreateInstance(coverageType);
                    foreach (var row in rows) coverageType.GetMethod("Include", hidden).Invoke(coverage, row);
                    return (bool)coverageType.GetProperty("Granted", hidden).GetValue(coverage);
                }
                var poses = (IDictionary)boatType.GetField("_poses", hidden).GetValue(production);
                var poseType = boatType.GetNestedType("Pose", BindingFlags.NonPublic);
                Assert(Actor(currentPeer, 42) == 0 && !Begin(currentPeer), "Solo observations cannot feed the WorldServer cache");
                coopType.GetProperty("Dedicated").GetSetMethod(true).Invoke(runtime, new[] { dedicated });
                coopType.GetProperty("Authority").GetSetMethod(true).Invoke(runtime, new[] { authority });
                Peer(currentPeer);
                // Use the ordinary attempt reducer with a deterministic clock in the managed fixture.
                var joinType = assembly.GetType("SailwindCoop.Runtime.DedicatedJoinAttempt", true);
                var join = Activator.CreateInstance(joinType, hidden, null, new object[] { (Func<double>)(() => 100) }, null);
                sessionType.GetField("_joinAttempt", hidden).SetValue(dedicated, join);
                var beginJoin = joinType.GetMethod("Begin", hidden);
                object ticket = beginJoin.Invoke(join, Array.Empty<object>());
                Set("AssignedNetId", 7u); Set("SessionId", 120UL); Set("WorldEpoch", 5UL);
                foreach (string phase in new[] { "CheckingMods", "LoadingBootstrap", "WaitingCatchUp", "WaitingLiveGrant" })
                {
                    Phase(phase);
                    Assert(Actor(currentPeer, 42) == 0 && !Begin(currentPeer),
                        "a provisional connection may not feed boat activity: " + phase);
                }

                Phase("Playing");
                Set("SupportsScopedAuthorityV1", true);
                Assert(Actor(currentPeer, 42) == 0, "provisional Playing cannot observe a live pose");
                Flag("_joinCommitted", true);
                Assert(Actor(currentPeer, 42) == 0, "commit without a scoped live grant cannot observe a live pose");
                object Attempt(string method, params object[] args) => joinType.GetMethod(method, hidden).Invoke(join, args);
                Assert((bool)Attempt("TryRequestScene") && (bool)Attempt("SceneLoaded", ticket) &&
                    (bool)Attempt("TryApplyCatchUp", ticket, null, null) && (bool)Attempt("RequestLiveGrant", ticket) &&
                    (bool)Attempt("AcceptLiveGrant", ticket), "Ordinary scoped attempt proceeds from scene to live grant");
                var outcome = assembly.GetType("SailwindCoop.Runtime.DedicatedJoinOutcome", true);
                Assert(Attempt("End", ticket, Enum.Parse(outcome, "Ready"), "") != null, "Publish the admitted attempt before reuse");
                Flag("_scopedLiveReceived", true);
                Assert(Actor(currentPeer, 42) == 42 && Actor(previousPeer, 42) == 0 &&
                    Actor(currentPeer, 0) == 0 && Actor(null, 42) == 0,
                    "only a nonzero pose actor from the exact selected peer may be observed while playing");

                const ushort vessel = 19;
                var assign = authorityType.GetMethod("ApplyBubbleAssign");
                void Assign(uint epoch, uint leader = 7) => assign.Invoke(authority, new object[]
                    { 3u, epoch, leader, 7u, new[] { vessel }, Array.Empty<ushort>(), true });
                void RequireLease() => authorityType.GetMethod("ConfigureScopedLeases", hidden)
                    .Invoke(authority, new object[] { true, new[] { vessel } });
                var leaseType = assembly.GetType("SailwindCoop.Sync.LocalScopedVesselLease", true);
                var vesselId = Guid.NewGuid();
                var manifestType = assembly.GetType("SailwindCoop.Net.VesselManifestDto", true);
                var bubbles = sessionType.GetProperty("Bubbles").GetValue(dedicated);
                void PublishManifest(Guid uuid, uint generation, ushort index = vessel)
                {
                    var value = Activator.CreateInstance(manifestType);
                    manifestType.GetField("VesselId").SetValue(value, uuid);
                    manifestType.GetField("BoatIndex").SetValue(value, index);
                    manifestType.GetField("Generation").SetValue(value, generation);
                    bubbles.GetType().GetMethod("RegisterPurchasedVessel").Invoke(bubbles, new object[] { value, false });
                }
                uint grantGeneration = 1u;
                void Grant(uint epoch) => authorityType.GetMethod("RecordActivatedScopedLease", hidden).Invoke(authority, new[]
                    { Activator.CreateInstance(leaseType, hidden, null, new object[] { vesselId, vessel, grantGeneration, 3u, epoch, 1u }, null) });
                bool ObservesGeneration(uint expected)
                {
                    var args = new object[] { vessel, null };
                    if (!(bool)bubbles.GetType().GetMethod("TryGetKnownVesselState", hidden).Invoke(bubbles, args))
                        return false;
                    var bookType = assembly.GetType("SailwindCoop.Net.BoatGenerationBook", true);
                    var book = bookType.GetField("Session").GetValue(null);
                    return (uint)manifestType.GetField("Generation").GetValue(args[1]) == expected &&
                        (uint)bookType.GetMethod("Get").Invoke(book, new object[] { vessel }) == expected;
                }
                Assert(!Begin(currentPeer), "A published connection without an assigned leader has no activity cache");
                Assign(2); RequireLease();
                Assert(Begin(currentPeer) && !Use(vessel), "An assigned leader may sample poses, but a pending vessel lease cannot consume them");
                PublishManifest(vesselId, 1);
                var teleportType = assembly.GetType("SailwindCoop.Sync.BoatTeleport", true);
                var teleport = Activator.CreateInstance(teleportType, new object[] { null });
                coopType.GetProperty("Teleport").GetSetMethod(true).Invoke(runtime, new[] { teleport });
                teleportType.GetField("_targetPending", hidden).SetValue(teleport, true);
                teleportType.GetField("_targetBoatIndex", hidden).SetValue(teleport, vessel);
                teleportType.GetField("_crewJoinVessel", hidden).SetValue(teleport, vesselId);
                Assert(Visible(vessel) && !Visible(20) && !Mass(vessel) && !Body(Hull(vessel)), "a pending teleport on a hull without a driver or lease can activate SetHidden but not extend physics distance");
                PublishManifest(Guid.NewGuid(), 1);
                Assert(!Visible(vessel) && !Mass(vessel), "an earlier teleport must not wake a replacement vessel at the same slot");
                PublishManifest(vesselId, 1);
                Grant(2);
                Assert(Mass(vessel) && !Mass(20) && !Mass(ushort.MaxValue), "only the current granted hull allows an extra mass update");
                const ushort sub = (1 << 8) | vessel;
                Assert(!Body() && Body(Hull(vessel), Hull(sub, vessel)) &&
                    !Body(Hull(sub), Hull(vessel)) &&
                    !Body(Hull(vessel), Hull(sub, vessel, hullRefit: true)) &&
                    !Body(Hull(sub, vessel, rootRefit: true), Hull(vessel)),
                    "a proven same-body geometric hull uses its root lease; a missing root or either suspended refit denies the entire body");
                // A server assignment can arrive on the control lane before the first manifest or pose.
                var msgType = assembly.GetType("SailwindCoop.Net.BubbleAssignMsg", true);
                bubbles.GetType().GetProperty("ScopedAuthorityEnabled", hidden).SetValue(bubbles, true);
                var protocol = assembly.GetType("SailwindCoop.Net.Protocol", true);
                byte[] WorldAssignPacket(ushort[] sim, ushort[] slaved, ushort[] pendingBoats, uint epoch)
                {
                    var msg = Activator.CreateInstance(msgType);
                    msgType.GetField("BubbleId").SetValue(msg, 3u);
                    msgType.GetField("BubbleEpoch").SetValue(msg, epoch);
                    msgType.GetField("LeaderNetId").SetValue(msg, 7u);
                    msgType.GetField("SimulatedBoatIndices").SetValue(msg, sim);
                    msgType.GetField("SlavedBoatIndices").SetValue(msg, slaved);
                    msgType.GetField("PendingHandoverBoatIndices").SetValue(msg, pendingBoats);
                    var writer = (LiteNetLib.Utils.NetDataWriter)protocol.GetMethod("Write").Invoke(null, new[] { msg });
                    return writer.CopyData();
                }
                bool WorldAssign(ushort[] sim, ushort[] slaved, ushort[] pendingBoats, uint epoch = 2)
                {
                    var reader = new LiteNetLib.Utils.NetDataReader(WorldAssignPacket(sim, slaved, pendingBoats, epoch));
                    object kind = Enum.ToObject(assembly.GetType("SailwindCoop.Net.MsgType", true), reader.GetByte());
                    var msg = protocol.GetMethod("ReadBody").Invoke(null, new[] { kind, (object)reader });
                    Assert(msg?.GetType() == msgType && reader.EndOfData, "assignment is a complete wire-valid packet");
                    return (bool)bubbles.GetType().GetMethod("OnBubbleAssign").Invoke(bubbles, new object[] { msg, 7u, true });
                }
                bool Independent(ushort boat) => (bool)bubbles.GetType().GetMethod("IsIndependentWorldVesselIndex", hidden)
                    .Invoke(bubbles, new object[] { boat });
                const ushort promoted = (2 << 8) | vessel, following = (3 << 8) | vessel, pendingOnly = (4 << 8) | vessel;
                // Native Unity time is not hosted by this managed smoke. Seed only incidental timing state,
                // never a lease, manifest, assignment or server-evidence bit.
                ((System.Collections.Generic.HashSet<ushort>)bubbles.GetType().GetField("_freshColdWakeupBoats", hidden).GetValue(bubbles)).Remove(vessel);
                var fixtureTimes = (IDictionary)bubbles.GetType().GetField("_pendingHandoverReleaseAt", hidden).GetValue(bubbles);
                fixtureTimes[promoted] = 0f; fixtureTimes[pendingOnly] = 0f;
                var explicitlyMentioned = new[] { promoted, following, pendingOnly };
                bool DeniedInBothOrders(ushort index) => !Body(Hull(vessel), Hull(index, vessel)) &&
                    !Body(Hull(index, vessel), Hull(vessel));
                Assert(WorldAssign(new[] { vessel, promoted, pendingOnly }, new[] { following }, new[] { promoted }) &&
                    Mass(vessel) && explicitlyMentioned.All(DeniedInBothOrders),
                    "before any individual manifest or driven body, assigned pending/slaved/withdrawn indices cannot borrow a root lease in either order");
                Assert(WorldAssign(new[] { vessel }, Array.Empty<ushort>(), Array.Empty<ushort>()) &&
                    explicitlyMentioned.All(DeniedInBothOrders) && Body(Hull(sub, vessel), Hull(vessel)),
                    "withdrawn WorldServer indices stay independent until teardown; untouched geometry stays covered");
                Assert(!WorldAssign(new[] { vessel }, new[] { sub }, Array.Empty<ushort>(), epoch: 1) &&
                    Body(Hull(sub, vessel), Hull(vessel)), "a stale rejected assignment must not poison a legitimate geometric alias");
                bubbles.GetType().GetMethod("Clear").Invoke(bubbles, null);
                PublishManifest(vesselId, 1); Assign(2); RequireLease(); Grant(2);
                // Even an index with the shape of a synthetic sub-hull owns its grant if the WorldServer registered it.
                var secondId = Guid.NewGuid();
                PublishManifest(secondId, 1, sub);
                assign.Invoke(authority, new object[] { 3u, 2u, 7u, 7u, new[] { vessel, sub }, Array.Empty<ushort>(), true });
                Assert(!Body(Hull(vessel), Hull(sub, vessel)) &&
                    !Body(Hull(sub, vessel), Hull(vessel)), "one valid boat cannot authorize another in either order");
                authorityType.GetMethod("RecordActivatedScopedLease", hidden).Invoke(authority, new[] {
                    Activator.CreateInstance(leaseType, hidden, null, new object[] { secondId, sub, 1u, 3u, 2u, 2u }, null) });
                Assert(Body(Hull(sub, vessel), Hull(vessel)), "two independent valid leases permit their shared body");
                authorityType.GetMethod("ConfigureScopedLeases", hidden).Invoke(authority, new object[] { true, new[] { sub } });
                Assert(!Body(Hull(vessel), Hull(sub, vessel)), "second hull revocation closes the whole native body");
                bubbles.GetType().GetMethod("RemoveVessel").Invoke(bubbles, new object[] { sub });
                Assert(DeniedInBothOrders(sub), "removing an independently registered vessel cannot authorize its old slot through the root");
                Assign(2);
                Flag("_scopedLiveReceived", false);
                Assert(!Mass(vessel) && !Visible(vessel), "cached lease and pending teleport cannot run during provisional Playing");
                Flag("_scopedLiveReceived", true);
                Set("AssignedNetId", 8u);
                Assert(!Mass(vessel) && !Visible(vessel), "an earlier actor's assignment cannot drive this connection");
                Set("AssignedNetId", 7u);
                var pending = (IDictionary)bubbles.GetType().GetField("_pendingHandoverReleaseAt", hidden).GetValue(bubbles);
                pending.Add(vessel, 0f);
                Assert(!Mass(vessel) && !Body(Hull(vessel)) && Visible(vessel), "a handover may keep visuals while physics distance and mass still wait");
                pending.Clear();
                PublishManifest(Guid.NewGuid(), 1);
                Assert(!Mass(vessel), "reusing a boat slot at the same generation does not transfer its lease");
                PublishManifest(vesselId, 2);
                Assert(!Mass(vessel), "a changed hull generation requires a new lease");
                PublishManifest(vesselId, 1); // The delayed snapshot of this SAME vessel cannot roll it back.
                Assert(ObservesGeneration(2) && !Mass(vessel), "stale manifest cannot revive the superseded lease");
                grantGeneration = 2;
                RequireLease();
                Assert(!Mass(vessel) && Visible(vessel), "lease revocation immediately stops mass without removing an explicit visual wake");
                Grant(2);
                Peer(null);
                Assert(!Mass(vessel) && !Visible(vessel), "a lost server connection stops both overrides immediately");
                Peer(currentPeer);
                poses.Add(42u, Activator.CreateInstance(poseType));
                Assert(Use(vessel) && !Use(20) && !Use(ushort.MaxValue), "Only the activated vessel may use these hints");
                Assign(3); Grant(3);
                Assert(!Use(vessel), "A new bubble epoch invalidates the old pose cache even if vessel simulation has resumed");
                Assert(Begin(currentPeer) && Use(vessel) && poses.Count == 0, "The new exact cut clears the previous pose set");
                poses.Add(42u, Activator.CreateInstance(poseType));

                // Keep one genuine, now-withdrawn assignment from this join for the ticket-replacement check.
                ((System.Collections.Generic.HashSet<ushort>)bubbles.GetType().GetField("_freshColdWakeupBoats", hidden).GetValue(bubbles)).Remove(vessel);
                Assert(WorldAssign(new[] { vessel }, new[] { following }, null, epoch: 3) &&
                    WorldAssign(new[] { vessel }, Array.Empty<ushort>(), null, epoch: 3) &&
                    Mass(vessel) && DeniedInBothOrders(following), "a withdrawn slot is independently fenced on this join");
                Peer(previousPeer);
                Assert(Actor(currentPeer, 42) == 0 && Actor(previousPeer, 42) == 42 && !Use(vessel) && !Begin(currentPeer),
                    "A peer replacement invalidates the observed poses immediately");
                Assert(Begin(previousPeer) && poses.Count == 0, "The newly selected peer starts with no previously observed activity");
                Assert(Independent(following), "changing only the peer cannot forget the current join's retired slots");
                beginJoin.Invoke(join, Array.Empty<object>());
                Assert(!Use(vessel) && !Independent(following),
                    "a new ticket invalidates old activity and retired-slot evidence, even before module teardown");
                Assign(4, leader: 8);
                Assert(!Begin(previousPeer) && !Use(vessel), "A follower cannot read or record activity for another simulator");
                Assert(Visible(vessel) && !Mass(vessel), "followers may use the explicit wake but may not run physical mass");
                // Also verify ordinary module teardown clears independently of ticket rollover.
                bubbles.GetType().GetMethod("RemoveVessel").Invoke(bubbles, new object[] { pendingOnly });
                Assert(Independent(pendingOnly), "an authoritative removal before a manifest is itself evidence");
                var module = Activator.CreateInstance(assembly.GetType("SailwindCoop.Runtime.BubblesDedicatedModule", true), new[] { dedicated });
                module.GetType().GetMethod("OnTeardown").Invoke(module, null);
                Assert(!Independent(pendingOnly), "normal Bubbles module teardown drops negative evidence");
                authorityType.GetMethod("Reset").Invoke(authority, null);
                // The old layout evidence is gone after authoritative join teardown.
                grantGeneration = 1;
                PublishManifest(vesselId, 1);
                Assert(ObservesGeneration(1), "fresh join may admit the authoritative generation again");
                Assign(5); RequireLease(); Grant(5);
                // Send a wire-valid same-epoch assignment from the previous peer into the real receive callback.
                // AutoRecycle leaves the unread position observable; no network manager is ever started.
                var listener = (LiteNetLib.INetEventListener)dedicated;
                var net = new LiteNetLib.NetManager(listener) { AutoRecycle = true };
                var packet = (LiteNetLib.NetPacketReader)Activator.CreateInstance(typeof(LiteNetLib.NetPacketReader), hidden,
                    null, new object[] { net, null }, null);
                var bytes = WorldAssignPacket(new[] { vessel }, new[] { pendingOnly }, null, 5);
                packet.SetSource(bytes);
                listener.OnNetworkReceive((LiteNetLib.NetPeer)currentPeer, packet, 0, LiteNetLib.DeliveryMethod.ReliableOrdered);
                Assert(packet.AvailableBytes == bytes.Length && !Independent(pendingOnly) &&
                    Body(Hull(vessel), Hull(pendingOnly, vessel)),
                    "the retired peer cannot poison an unmentioned geometric alias after rejoin, even with matching world/bubble epoch");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", hidden).SetValue(runtime, true);
                Assert(!Mass(vessel) && !Visible(vessel), "detached WorldServer scenes cannot keep an earlier override");
                Assert(Actor(previousPeer, 42) == 0 && !Begin(previousPeer) && !Use(vessel),
                    "A detached failed WorldServer copy cannot consume scene activity");
            }
            finally
            {
                coop.GetSetMethod(true).Invoke(null, new[] { previousCoop });
                active.GetSetMethod(true).Invoke(null, new[] { previous });
            }
        });
    }
}
