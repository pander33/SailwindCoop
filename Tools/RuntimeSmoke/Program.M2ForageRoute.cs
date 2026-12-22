using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ForageRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "ForageSync");
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var awake = coop.Methods.Single(m => m.Name == "Awake");
        var ctor = awake.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(m => m.DeclaringType.FullName == type.FullName && m.Name == ".ctor");
        MethodDefinition Find(string name) => type.Methods.Single(m => m.Name == name);
        static bool Calls(MethodDefinition method, string owner, string name) =>
            method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Any(m => m.DeclaringType.Name == owner && m.Name == name);
        var dispatch = coop.Methods.Single(m => m.Name == "OnGameMessage");
        Assert(ctor.Parameters.Count == 0 &&
            !type.Fields.Any(f => f.FieldType.Name == "CoopNet" || f.Name == "_hostTakenSpots") &&
            !type.Methods.Any(m => m.Name == "SendBaseline" || m.Name == "get_CanUseClassicHost" ||
                m.IsConstructor && m.Parameters.Count != 0) &&
            Calls(dispatch, "ForageSync", "OnForageTaken") && !Calls(dispatch, "ForageSync", "SendBaseline"),
            "The live Forage route must not carry a Classic host or baseline");
        var local = Find("OnLocalTaken");
        Assert(Calls(local, "SessionGateway", "Send") &&
            Calls(local, "ItemSync", "NotifyFirstNativeCoconutPickup") &&
            Calls(local, "ItemSync", "NotifyClientAuthored"),
            "normal withdrawal still publishes the original authoring/cooldown callbacks");
        var remote = Find("OnForageTaken");
        Assert(Calls(remote, "ForageSync", "RecordServerTake") &&
            Calls(Find("RecordServerTake"), "SessionGateway", "IsFromServer") &&
            Calls(remote, "CoopBehaviour", "get_PacketDiagnosticRole") &&
            Calls(remote, "ForagePatches", "SetCooldown") &&
            Calls(remote, "ForagePatches", "RemoveSpawned"),
            "Only the current server's take reaches the existing local cooldown and removal hooks");
        var patches = plugin.MainModule.Types.Single(t => t.Name == "ForagePatches");
        Assert(Calls(patches.Methods.Single(m => m.Name == "PreFloatingUpdate"), "ForageSync", "get_IsGuest") &&
            Calls(patches.Methods.Single(m => m.Name == "PostLoadGame"), "ForageSync", "AfterSaveLoaded"),
            "Floating spawn ownership and reapplication after native save load are unchanged");
        WithRuntimeAssembly(VerifyForageSessionProof);
    }

    private static void VerifyForageSessionProof(Assembly asm)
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
        var phase = clientType.GetProperty("State");
        void Phase(string name) => phase.SetValue(client, Enum.Parse(phase.PropertyType, name));
        var peerField = clientType.GetField("_serverPeer", hidden);
        var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
        peerField.SetValue(client, current);
        var type = asm.GetType("SailwindCoop.Sync.ForageSync", true);
        var instance = type.GetProperty("Instance");
        var previousForage = instance.GetValue(null);
        try
        {
            active.SetValue(null, coop);
            var forage = Activator.CreateInstance(type, true);
            var recorded = (IDictionary)type.GetField("_receivedTakes", hidden).GetValue(forage);
            var msgType = asm.GetType("SailwindCoop.Net.ForageTakenMsg", true);
            var msg = Activator.CreateInstance(msgType);
            msgType.GetField("Spawner").SetValue(msg, 5);
            msgType.GetField("Cooldown").SetValue(msg, 36f);
            var accept = type.GetMethod("RecordServerTake", hidden);
            bool Accept(object peer, object message) => (bool)accept.Invoke(forage, new[] { message, peer });

            Phase("LoadingBootstrap");
            Assert(!Accept(current, msg), "World construction cannot accept a take before catch-up");
            Phase("WaitingCatchUp");
            Assert(!Accept(stale, msg) && !Accept(null, msg) && !Accept(current, null) && recorded.Count == 0,
                "A replaced connection, absent connection or absent take cannot touch cooldowns");
            Assert(Accept(current, msg) && recorded.Count == 0,
                "The exact catch-up peer can project a cooldown without changing retained live replay state");
            Phase("Playing");
            msgType.GetField("Cooldown").SetValue(msg, -999f);
            Assert(!Accept(current, msg) && recorded.Count == 0, "A provisional Playing state cannot replace the target");
            clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
            Assert(Accept(current, msg) && (float)recorded[5] == -999f, "Published WorldServer updates the same spot");
            type.GetMethod("Clear").Invoke(forage, null);
            Phase("Failed");
            Assert(!Accept(current, msg) && recorded.Count == 0, "Disconnected sessions discard inherited cooldown targets");
        }
        finally
        {
            instance.SetValue(null, previousForage);
            active.SetValue(null, previous);
        }
    }
}