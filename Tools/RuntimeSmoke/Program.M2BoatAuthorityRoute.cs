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
                Set("SessionId", 120UL); Set("WorldEpoch", 5UL);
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
                void Grant(uint epoch) => authorityType.GetMethod("RecordActivatedScopedLease", hidden).Invoke(authority, new[]
                    { Activator.CreateInstance(leaseType, hidden, null, new object[] { Guid.NewGuid(), vessel, 1u, 3u, epoch, 1u }, null) });
                Assert(!Begin(currentPeer), "A published connection without an assigned leader has no activity cache");
                Assign(2); RequireLease();
                Assert(Begin(currentPeer) && !Use(vessel), "An assigned leader may sample poses, but a pending vessel lease cannot consume them");
                Grant(2);
                poses.Add(42u, Activator.CreateInstance(poseType));
                Assert(Use(vessel) && !Use(20) && !Use(ushort.MaxValue), "Only the activated vessel may use these hints");
                Assign(3); Grant(3);
                Assert(!Use(vessel), "A new bubble epoch invalidates the old pose cache even if vessel simulation has resumed");
                Assert(Begin(currentPeer) && Use(vessel) && poses.Count == 0, "The new exact cut clears the previous pose set");
                poses.Add(42u, Activator.CreateInstance(poseType));

                Peer(previousPeer);
                Assert(Actor(currentPeer, 42) == 0 && Actor(previousPeer, 42) == 42 && !Use(vessel) && !Begin(currentPeer),
                    "A peer replacement invalidates the observed poses immediately");
                Assert(Begin(previousPeer) && poses.Count == 0, "The newly selected peer starts with no previously observed activity");
                beginJoin.Invoke(join, Array.Empty<object>());
                Assert(!Use(vessel), "Even reused session and peer identifiers cannot keep poses across join attempts");
                Assign(4, leader: 8);
                Assert(!Begin(previousPeer) && !Use(vessel), "A follower cannot read or record activity for another simulator");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", hidden).SetValue(runtime, true);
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
