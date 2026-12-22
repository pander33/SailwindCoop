using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2WorldInteractions()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var types = module.MainModule.Types;
        var awake = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        foreach (var name in new[] { "DirtSync", "HouseDoorSync", "BoatTeleport" })
        {
            var ctor = (MethodReference)awake.Body.Instructions.Single(i => i.OpCode.Code == Code.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == name).Operand;
            Assert(ctor.Parameters.Select(p => p.ParameterType.Name)
                .SequenceEqual(name == "BoatTeleport" ? new[] { "PlayerSync" } : Array.Empty<string>()),
                name + " production construction must not depend on Classic transport");
        }

        var doors = types.Single(t => t.Name == "HouseDoorSync");
        var dispatch = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "OnGameMessage");
        Assert(!doors.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            !doors.Methods.Any(m => m.Name == "SendBaseline" || m.Name == "Resync" || m.Name == "get_ClassicHost" ||
                m.IsConstructor && m.Parameters.Count != 0) &&
            dispatch.Body.Instructions.Where(i => i.Operand is MethodReference m && m.DeclaringType.Name == "HouseDoorSync")
                .Select(i => ((MethodReference)i.Operand).Name).SequenceEqual(new[] { "OnHouseDoor" }),
            "The live WorldServer delivery remains, without Classic door baselines or transport dependencies");
        var dirt = types.Single(t => t.Name == "DirtSync");
        var ready = dirt.Methods.Single(m => m.Name == "get_WorldReady");
        Assert(ready.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "get_Connected") &&
            new[] { "playing", "currentlyLoading" }.All(name => ready.Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == name)) &&
            !dirt.Fields.Any(f => f.FieldType.Name == "CoopNet"),
            "dirt samples only connected, loaded gameplay without a legacy readiness carrier");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = coopType.GetProperty("Instance");
            var previous = active.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var clientType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var auth = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            var client = Activator.CreateInstance(clientType, auth, null, null, null);
            coopType.GetProperty("Dedicated").SetValue(coop, client);
            var state = clientType.GetProperty("State");
            void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
            var peerField = clientType.GetField("_serverPeer", hidden);
            var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
            var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
            peerField.SetValue(client, current);
            var doorType = asm.GetType("SailwindCoop.Sync.HouseDoorSync", true);
            var doorInstance = doorType.GetProperty("Instance");
            var previousDoor = doorInstance.GetValue(null);
            var pickFence = asm.GetType("SailwindCoop.Sync.BoatTeleport", true)
                .GetMethod("IsWorldServerDeckUnavailable", BindingFlags.Static | BindingFlags.NonPublic);
            bool Denied(bool assignment) => (bool)pickFence.Invoke(null, new object[] { coop, assignment });
            try
            {
                active.SetValue(null, coop);
                var door = Activator.CreateInstance(doorType);
                var targets = (IDictionary)doorType.GetField("_targets", hidden).GetValue(door);
                var msgType = asm.GetType("SailwindCoop.Net.HouseDoorMsg", true);
                var msg = Activator.CreateInstance(msgType);
                msgType.GetField("Door").SetValue(msg, (ushort)9);
                msgType.GetField("Open").SetValue(msg, true);
                void Apply(object peer) => doorType.GetMethod("OnHouseDoor").Invoke(door, new[] { msg, peer });

                Phase("LoadingBootstrap");
                Apply(current);
                Assert(targets.Count == 0 && Denied(false), "world loading cannot replay a door or choose a Solo deck");
                Phase("WaitingCatchUp");
                Apply(stale);
                Apply(null);
                Assert(targets.Count == 0, "the current dedicated catch-up route rejects replaced or absent peers");
                Apply(current);
                Assert(targets.Count == 1 && (bool)targets[(ushort)9] && !Denied(true),
                    "current catch-up baseline remains authoritative and assigned bubble deck is eligible");
                msgType.GetField("Open").SetValue(msg, false);
                Apply(stale);
                Assert((bool)targets[(ushort)9], "Detached traffic cannot overwrite an accepted target");
                Phase("Playing");
                Apply(current);
                Assert((bool)targets[(ushort)9], "A provisional Playing state is not a published route");
                clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
                Apply(current);
                Assert(targets.Count == 1 && !(bool)targets[(ushort)9],
                    "An absolute closed target replaces the prior open target after catch-up");
                doorType.GetMethod("Clear").Invoke(door, null);
                Assert(targets.Count == 0, "Session teardown discards all door targets");

                Phase("Failed");
                var copy = coopType.GetField("_loadedDedicatedWorldCopy", hidden);
                copy.SetValue(coop, true);
                Apply(current);
                Assert(targets.Count == 0 && Denied(true) && Denied(false),
                    "a retained replica cannot accept stale door state or use a retained or Solo deck");
                copy.SetValue(coop, false);
                Assert(!Denied(false), "a genuine offline/Solo scene keeps its local deck selection");
            }
            finally
            {
                doorInstance.SetValue(null, previousDoor);
                active.SetValue(null, previous);
            }
        });
    }
}
