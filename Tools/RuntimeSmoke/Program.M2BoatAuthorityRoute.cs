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
        var activity = typeCode.Methods.Single(m => m.Name == "AnyActorNear");
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == target);
        Assert(Calls(activity, "IsBubbleLeader") && Calls(activity, "IsP2PHost") &&
            Calls(activity, "TransformPoint") && Calls(activity, "RealToLocal") &&
            activity.Body.Instructions.Any(i => i.Operand is float seconds && seconds == 5f),
            "authority, world/deck projection, and five-second pose validity must stay intact");
        Assert(Calls(typeCode.Methods.Single(m => m.Name == "Record"), "ResolvePoseActor"),
            "the real pose path must use the exact WorldServer route helper");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            Type coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            Type sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            Type boatType = assembly.GetType("SailwindCoop.Sync.BoatAuthority", true);
            Type classicType = assembly.GetType("SailwindCoop.Net.CoopNet", true);
            Type peerType = Type.GetType("LiteNetLib.NetPeer, LiteNetLib", true);
            var active = boatType.GetProperty("Instance");
            object previous = active.GetValue(null);
            object runtime = FormatterServices.GetUninitializedObject(coopType);
            object authority = Activator.CreateInstance(assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            object dedicated = Activator.CreateInstance(sessionType, authority, null, null, null);
            object currentPeer = FormatterServices.GetUninitializedObject(peerType);
            object previousPeer = FormatterServices.GetUninitializedObject(peerType);
            object classic = FormatterServices.GetUninitializedObject(classicType);
            var classicSessions = classicType.GetField("_sessions", hidden);
            var entries = (IDictionary)Activator.CreateInstance(classicSessions.FieldType);
            Type classicSessionType = classicSessions.FieldType.GetGenericArguments()[1];
            object actorSession = FormatterServices.GetUninitializedObject(classicSessionType);
            classicSessionType.GetField("HandshakeDone").SetValue(actorSession, true);
            classicSessionType.GetField("PlayerNetId").SetValue(actorSession, 42u);
            object peerId = peerType.GetProperty("Id")?.GetValue(currentPeer) ?? peerType.GetField("Id").GetValue(currentPeer);
            entries.Add(peerId, actorSession);
            classicSessions.SetValue(classic, entries);
            var resolve = boatType.GetMethod("ResolvePoseActor", hidden);
            uint Actor(object consumer, object peer, uint id) =>
                (uint)resolve.Invoke(consumer, new[] { runtime, peer, (object)id });
            void Phase(string name)
            {
                var state = sessionType.GetProperty("State");
                state.GetSetMethod(true).Invoke(dedicated, new object[] { Enum.Parse(state.PropertyType, name) });
            }
            void SetDedicated(object value) => coopType.GetProperty("Dedicated").GetSetMethod(true).Invoke(runtime, new[] { value });

            try
            {
                object production = Activator.CreateInstance(boatType, nonPublic: true);
                object withClassic = Activator.CreateInstance(boatType, classic);
                Assert(Actor(production, currentPeer, 42) == 0 && Actor(withClassic, currentPeer, 42) == 42 &&
                    Actor(withClassic, currentPeer, 41) == 0,
                    "only an explicit Classic peer mapping can feed the optional legacy route");
                SetDedicated(dedicated);
                sessionType.GetField("_serverPeer", hidden).SetValue(dedicated, currentPeer);
                foreach (string phase in new[] { "CheckingMods", "LoadingBootstrap", "WaitingCatchUp", "WaitingLiveGrant" })
                {
                    Phase(phase);
                    Assert(Actor(withClassic, currentPeer, 42) == 0,
                        "an assigned peer may not become a classic fallback during WorldServer join: " + phase);
                }

                Phase("Playing");
                sessionType.GetProperty("SupportsScopedAuthorityV1", hidden).SetValue(dedicated, true);
                Assert(Actor(withClassic, currentPeer, 42) == 0, "provisional Playing cannot observe a live pose");
                sessionType.GetField("_joinCommitted", hidden).SetValue(dedicated, true);
                Assert(Actor(production, currentPeer, 42) == 0, "commit without a scoped live grant cannot observe a live pose");
                sessionType.GetField("_scopedLiveReceived", hidden).SetValue(dedicated, true);
                Assert(Actor(production, currentPeer, 42) == 42 && Actor(production, previousPeer, 42) == 0 &&
                    Actor(production, currentPeer, 0) == 0 && Actor(production, null, 42) == 0,
                    "only a nonzero pose actor from the exact selected peer may be observed while playing");
                sessionType.GetField("_serverPeer", hidden).SetValue(dedicated, previousPeer);
                Assert(Actor(withClassic, currentPeer, 42) == 0 && Actor(production, previousPeer, 42) == 42,
                    "changing the current route retires the previous callback without falling back to Classic");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", hidden).SetValue(runtime, true);
                Assert(Actor(withClassic, currentPeer, 42) == 0,
                    "a detached failed WorldServer copy may not consume legacy poses");
            }
            finally { active.GetSetMethod(true).Invoke(null, new[] { previous }); }
        });
    }
}
