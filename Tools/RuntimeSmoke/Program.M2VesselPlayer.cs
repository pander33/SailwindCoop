using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2VesselPlayerDependencies()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var awake = module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var boat = module.GetType("SailwindCoop.Sync.BoatSync");
        var player = module.GetType("SailwindCoop.Sync.PlayerSync");

        static bool Calls(MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i => i.Operand is MethodReference called &&
                called.DeclaringType.Name == type && called.Name == name);
        static bool Stores(MethodDefinition method, string field) =>
            method.HasBody && method.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                i.Operand is FieldReference target && target.Name == field);

        var boatCtor = boat.Methods.Single(m => m.IsConstructor && m.IsPublic);
        var playerCtor = player.Methods.Single(m => m.IsConstructor && m.IsPublic);
        var boatOptional = boat.Methods.Single(m => m.IsConstructor && m.IsAssembly);
        Assert(boatCtor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(
                new[] { "NetClock", "NetRegistry" }) &&
            Stores(boatOptional, "_clock") && Stores(boatOptional, "_registry") &&
            playerCtor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" }) &&
            Stores(playerCtor, "_clock"),
            "boat/player constructors must receive and retain their actual session dependencies");
        Assert(awake.Body.Instructions.Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
                i.Operand is MethodReference member && (member.DeclaringType.Name == "BoatSync" ||
                    member.DeclaringType.Name == "PlayerSync")).Select(i => (MethodReference)i.Operand)
                .SelectMany(ctor => ctor.Parameters).Select(arg => arg.ParameterType.Name)
                .SequenceEqual(new[] { "NetClock", "NetClock", "NetRegistry" }) &&
            Calls(awake, "CoopBehaviour", "get_SessionRegistry") &&
            awake.Body.Instructions.Count(i => i.Operand is MethodReference m &&
                m.DeclaringType.Name == "CoopBehaviour" && m.Name == "get_SessionClock") >= 3,
            "the live composition supplies the shared session clock and registry");
        static System.Collections.Generic.IEnumerable<MethodDefinition> MethodsIncludingNested(TypeDefinition type)
        {
            foreach (var method in type.Methods) yield return method;
            foreach (var nested in type.NestedTypes)
                foreach (var method in MethodsIncludingNested(nested)) yield return method;
        }

        Assert(!MethodsIncludingNested(boat).Concat(MethodsIncludingNested(player)).Any(m =>
                Calls(m, "CoopNet", "get_Clock") || Calls(m, "CoopNet", "get_Registry") ||
                m.HasBody && m.Body.Instructions.Any(i => i.Operand is FieldReference field &&
                    field.DeclaringType.FullName == "SailwindCoop.Net.CoopNet" &&
                    (field.Name == "Clock" || field.Name == "Registry"))),
            "boat and player sync, including generated methods, must not look up clock/registry through the legacy transport");

        Assert(Calls(boat.Methods.Single(m => m.Name == "RefreshHostBoats"), "NetRegistry", "AllocateId") &&
            Calls(boat.Methods.Single(m => m.Name == "EnsureClientBoat"), "NetRegistry", "Register"),
            "registered boat identity still flows through the shared registry on both sides");
        var sender = player.Methods.Single(m => m.Name == "SendLocalPose");
        var receiver = player.Methods.Single(m => m.Name == "OnPlayerState");
        var ingress = player.Methods.Single(m => m.Name == "CanAcceptRemotePose");
        Assert(Calls(sender, "PlayerSync", "CanSendLocalPose") &&
            Calls(sender, "SessionGateway", "LocalNetId") && Calls(sender, "DedicatedClientSession", "Send") &&
            Calls(sender, "SessionGateway", "IsDedicatedKnownVessel") &&
            Calls(receiver, "PlayerSync", "CanAcceptRemotePose") && Calls(ingress, "SessionGateway", "LocalNetId") &&
            Calls(ingress, "SessionGateway", "IsFromServer") && Calls(ingress, "BubbleClientController", "HasMember") &&
            Calls(boat.Methods.Single(m => m.Name == "get_ClassicHost"), "SessionGateway", "get_IsDedicatedActive") &&
            Calls(boat.Methods.Single(m => m.Name == "get_ClassicGuest"), "SessionGateway", "get_IsDedicatedActive"),
            "pose identity, sending and acceptance use the current WorldServer and its bubble");
        Assert(player.Fields.All(field => field.FieldType.Name != "CoopNet") &&
            MethodsIncludingNested(player).All(m => m.ReturnType.Name != "CoopNet" &&
                m.Parameters.All(q => q.ParameterType.Name != "CoopNet") &&
                (!m.HasBody || m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
                    member.DeclaringType?.Name != "CoopNet"))),
            "player pose composition, sampling and presentation cannot retain the Classic transport");

        var controls = module.GetType("SailwindCoop.Sync.ControlsSync");
        var damage = module.GetType("SailwindCoop.Sync.BoatDamageSync");
        var pump = module.GetType("SailwindCoop.Sync.BilgePumpSync");
        foreach (var sync in new[] { controls, damage })
        {
            var ctor = sync.Methods.Single(m => m.IsConstructor && m.IsPublic);
            var childCtor = sync.Methods.Single(m => m.IsConstructor && m.IsPrivate && !m.IsStatic);
            Assert(ctor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" }) &&
                childCtor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(
                    new[] { "NetClock", "Transform", "UInt16" }) &&
                Stores(ctor, "_clock") && Stores(childCtor, "_clock") &&
                awake.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
                    i.Operand is MethodReference called && called.DeclaringType.FullName == sync.FullName &&
                    called.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock" })),
                "control/damage manager and hull contexts require the shared clock, never CoopNet");
            Assert(MethodsIncludingNested(sync).Any(m => m.HasBody &&
                    m.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj &&
                        i.Operand is MethodReference called && called.DeclaringType.FullName == sync.FullName &&
                        called.Parameters.Count == 3) &&
                    m.Body.Instructions.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldfld &&
                        i.Operand is FieldReference field && field.DeclaringType.FullName == sync.FullName &&
                        field.Name == "_clock")),
                "the production hull context factory passes its exact manager clock");
            var tick = sync.Methods.Single(m => m.Name == "Tick");
            Assert(Calls(tick, "SessionGateway", "IsConnected") &&
                Calls(tick, "SessionGateway", "SimulatesBoat"),
                "loading and vessel ownership keep using the WorldServer session gate");
        }

        Assert(pump.Methods.Single(m => m.IsConstructor && !m.IsStatic).Parameters.Count == 0 &&
            new[] { controls, damage, pump }.All(type =>
                type.Fields.All(field => field.FieldType.FullName != "SailwindCoop.Net.CoopNet") &&
                MethodsIncludingNested(type).All(m =>
                    m.Parameters.All(p => p.ParameterType.FullName != "SailwindCoop.Net.CoopNet") &&
                    (!m.HasBody || m.Body.Instructions.All(i => !(i.Operand is MemberReference member) ||
                        member.DeclaringType?.FullName != "SailwindCoop.Net.CoopNet")))),
            "control, damage and pump sync have no legacy transport dependency, even in generated code");

        VerifyM2NpcClockDependencies(module, awake);
        WithRuntimeAssembly(VerifyM2VesselPlayerNoTransport);
    }

    private static void VerifyM2VesselPlayerNoTransport(System.Reflection.Assembly asm)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var clock = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true));
        var registry = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetRegistry", true));
        var boatType = asm.GetType("SailwindCoop.Sync.BoatSync", true);
        var playerType = asm.GetType("SailwindCoop.Sync.PlayerSync", true);
        var boat = Activator.CreateInstance(boatType, clock, registry);
        var player = Activator.CreateInstance(playerType, clock);
        foreach (string name in new[] { "ControlsSync", "BoatDamageSync" })
        {
            var type = asm.GetType("SailwindCoop.Sync." + name, true);
            var singleton = type.GetProperty("Instance");
            var previous = singleton.GetValue(null);
            try
            {
                var sync = Activator.CreateInstance(type, clock);
                Assert(ReferenceEquals(type.GetField("_clock", Hidden).GetValue(sync), clock) &&
                    ReferenceEquals(singleton.GetValue(null), sync),
                    name + " production manager can be constructed with just the shared clock");
            }
            finally { singleton.SetValue(null, previous); }
        }
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var instance = coopType.GetProperty("Instance");
        var oldInstance = instance.GetValue(null);
        var world = FormatterServices.GetUninitializedObject(coopType);
        var context = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var session = Activator.CreateInstance(sessionType, context, boat, null, clock);
        coopType.GetProperty("Dedicated").SetValue(world, session);
        var state = sessionType.GetProperty("State");
        var assignedId = sessionType.GetProperty("AssignedNetId");
        var committed = sessionType.GetField("_joinCommitted", Hidden);
        var projecting = sessionType.GetField("_projectingScopedJoin", Hidden);
        var peerField = sessionType.GetField("_serverPeer", Hidden);
        var connectionState = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
        object ConnectedPeer()
        {
            var result = FormatterServices.GetUninitializedObject(peerField.FieldType);
            peerField.FieldType.GetFields(Hidden | BindingFlags.Public).Single(f => f.FieldType == connectionState)
                .SetValue(result, Enum.Parse(connectionState, "Connected"));
            return result;
        }
        var peer = ConnectedPeer();
        var replacement = ConnectedPeer();
        var outbound = playerType.GetMethod("CanSendLocalPose", BindingFlags.Static | BindingFlags.NonPublic);
        var inbound = playerType.GetMethod("CanAcceptRemotePose", Hidden);
        var localId = asm.GetType("SailwindCoop.Sync.SessionGateway", true).GetMethod("LocalNetId");
        var bubbles = sessionType.GetProperty("Bubbles").GetValue(session);
        var bubbleAssign = bubbles.GetType().GetMethod("OnBubbleAssign");
        var bubbleMsgType = asm.GetType("SailwindCoop.Net.BubbleAssignMsg", true);
        bool Receives(uint id, object from) => (bool)inbound.Invoke(player, new[] { (object)id, from });
        void Roster(uint epoch, params uint[] memberIds)
        {
            var msg = Activator.CreateInstance(bubbleMsgType);
            bubbleMsgType.GetField("BubbleId").SetValue(msg, 5u);
            bubbleMsgType.GetField("BubbleEpoch").SetValue(msg, epoch);
            bubbleMsgType.GetField("LeaderNetId").SetValue(msg, 77u);
            bubbleMsgType.GetField("MemberNetIds").SetValue(msg, memberIds);
            Assert((bool)bubbleAssign.Invoke(bubbles, new[] { msg, (object)77u, true }),
                "WorldServer roster installed in the actual player session");
        }
        try
        {
            void CheckPose(string cut, string clientState, bool published = false,
                bool receivingSnapshot = false, bool connected = false, bool maySend = false)
            {
                bool solo = cut == "Solo";
                instance.SetValue(null, solo ? null : world);
                state.SetValue(session, Enum.Parse(state.PropertyType, clientState));
                committed.SetValue(session, published);
                projecting.SetValue(session, receivingSnapshot);
                peerField.SetValue(session, connected ? peer : null);
                Assert((bool)boatType.GetProperty("SessionConnected", Hidden).GetValue(boat) ==
                    (clientState == "Playing" && published) &&
                    !(bool)boatType.GetProperty("ClassicHost", Hidden).GetValue(boat) &&
                    !(bool)boatType.GetProperty("ClassicGuest", Hidden).GetValue(boat) &&
                    (int)boatType.GetProperty("BoatCount").GetValue(boat) == 0,
                    "no legacy role, link or vessel authority without a client assignment at " + cut);
                uint expectedId = clientState == "Playing" || clientState == "WaitingCatchUp" ? 77u : 0u;
                assignedId.SetValue(session, expectedId);
                Assert((bool)outbound.Invoke(null, new[] { solo ? null : session }) == maySend &&
                    (uint)localId.Invoke(null, null) == expectedId &&
                    (int)playerType.GetProperty("RemoteCount").GetValue(player) == 0,
                    "the pose route only sends for the published, connected WorldServer session at " + cut);
            }
            CheckPose("Solo", "Idle");
            CheckPose("Connecting", "Connecting");
            CheckPose("Fetching", "LoadingBootstrap", connected: true);
            CheckPose("Catch-up", "WaitingCatchUp", connected: true);
            CheckPose("Provisional Playing", "Playing", receivingSnapshot: true, connected: true);
            CheckPose("Published Playing", "Playing", published: true, connected: true, maySend: true);
            Roster(4, 77, 88);
            Assert(!Receives(0, peer) && !Receives(77, peer) && !Receives(89, peer) &&
                Receives(88, peer) && !Receives(88, replacement), "only a remote actor in the current roster is rendered");
            Roster(5, 77, 89);
            Assert(!Receives(88, peer) && Receives(89, peer), "roster departure must beat a late pose");
            peerField.SetValue(session, replacement);
            Assert(!Receives(89, peer) && Receives(89, replacement), "a replaced peer cannot drive the current avatar");
            CheckPose("Lost current peer", "Playing", published: true);
            Assert(!Receives(89, replacement), "the retained world is not a receive route");
            CheckPose("Reconnect", "Connecting", connected: true);
            CheckPose("Failed", "Failed");
            CheckPose("Idle", "Idle");
            CheckPose("Solo", "Idle");
        }
        finally { instance.SetValue(null, oldInstance); }
    }
}
