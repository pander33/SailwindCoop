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
            Calls(remote, "ForagePatches", "CancelDeferred") &&
            Calls(remote, "ForagePatches", "SetReady") &&
            Calls(remote, "ForagePatches", "SetCooldown") &&
            Calls(remote, "ForagePatches", "RemoveSpawned"),
            "Only the current server's take reaches cooldown/removal hooks, and Cooldown=0 uses SetReady without removing spawned items");
        var patches = plugin.MainModule.Types.Single(t => t.Name == "ForagePatches");
        Assert(Calls(patches.Methods.Single(m => m.Name == "PreFloatingUpdate"), "ForageSync", "get_CanRunFloatingSpawner") &&
            Calls(patches.Methods.Single(m => m.Name == "PostLoadGame"), "ForageSync", "AfterSaveLoaded") &&
            Calls(Find("AfterSaveLoaded"), "ForagePatches", "SetReady"),
            "Floating spawn ownership uses bubble-leader routing and AfterSaveLoaded uses SetReady for zero cooldowns");
        var synth = plugin.MainModule.Types.Single(t => t.Name == "ClientBootstrapSynthesizer");
        var exporter = plugin.MainModule.Types.Single(t => t.Name == "WorldPackExporter");
        Assert(Calls(synth.Methods.Single(m => m.Name == "SynthesizeSaveContainerCore"), "ClientBootstrapSynthesizer", "SanitizeItemSpawnerCooldowns") &&
            Calls(exporter.Methods.Single(m => m.Name == "BuildNeutralTemplateBytes"), "ClientBootstrapSynthesizer", "SanitizeItemSpawnerCooldowns"),
            "Both neutral template export and cold join sanitize stale itemSpawnerCooldowns instead of leaving -999f or null");
        WithRuntimeAssembly(VerifyForageSessionProof);
    }

    private static void VerifyForageNativeExport(string tempRoot)
    {
        WithVanillaSaveTypes((plugin, save) =>
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var dbType = plugin.GetType("SailwindCoop.WorldServer.WorldDatabase", true);
            var pack = plugin.GetType("SailwindCoop.Sync.WorldPackExporter", true);
            var host = plugin.GetType("SailwindCoop.WorldServer.WorldServerHost", true);
            var synth = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            var cooldown = save.GetField("itemSpawnerCooldowns");
            var source = FormatterServices.GetUninitializedObject(save);
            save.GetField("modData").SetValue(source, new System.Collections.Generic.Dictionary<string, string>());
            save.GetField("day").SetValue(source, 10);
            save.GetField("time").SetValue(source, 12f);
            save.GetField("gameVersion").SetValue(source, 1);
            var initial = new[] { -999f, 30f, -5f, 2f, 0f };
            cooldown.SetValue(source, initial);
            var db = dbType.GetMethod("CreateDefault").Invoke(null, new object[] { "forage-export" });
            dbType.GetField("GameDay").SetValue(db, 10);
            dbType.GetField("TimeOfDay").SetValue(db, 12f);
            host.GetMethod("SeedForageIntoEphemeralSidecar", all).Invoke(null, new[] { db, (object)initial });
            // Use the sanitized neutral template that today's import creates.
            synth.GetMethod("SanitizeItemSpawnerCooldowns", all).Invoke(null, new[] { source });
            byte[] template;
            using (var stream = new System.IO.MemoryStream())
            {
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(stream, source);
                template = stream.ToArray();
            }
            dbType.GetField("GameDay").SetValue(db, 11);
            string path = System.IO.Path.Combine(tempRoot, "forage-export-fresh.save");
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { db, path, template, (object)Guid.Empty, false, null });
            using (var stream = System.IO.File.OpenRead(path))
            {
                var native = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                var actual = (float[])cooldown.GetValue(native);
                Assert(actual.SequenceEqual(new[] { -999f, 6f, -5f, 0f, 0f }),
                    "Export into an empty slot must restore the world sidecar's remaining active and permanent timers, preserve unused slots and clear expired state: " +
                    string.Join(",", actual));
            }
            // Existing player disk fallback must not override newer world state.
            cooldown.SetValue(source, new[] { -999f, 100f, -5f, 100f, -999f });
            using (var stream = System.IO.File.Create(path))
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(stream, source);
            pack.GetMethod("ExportDatabaseToSave").Invoke(null, new[] { db, path, template, (object)Guid.NewGuid(), false, null });
            using (var stream = System.IO.File.OpenRead(path))
            {
                var native = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                Assert(((float[])cooldown.GetValue(native)).SequenceEqual(new[] { -999f, 6f, -5f, 0f, 0f }),
                    "A stale disk overlay cannot resurrect a collected spot or replace a server timer");
            }
        });
    }
    private static void VerifyForageSessionProof(Assembly asm)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var active = coopType.GetProperty("Instance");
        var previous = active.GetValue(null);
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var clientType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var authType = asm.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        var auth = Activator.CreateInstance(authType);
        var client = Activator.CreateInstance(clientType, auth, null, null, null);
        coopType.GetProperty("Authority").SetValue(coop, auth);
        coopType.GetProperty("Dedicated").SetValue(coop, client);
        var phase = clientType.GetProperty("State");
        void Phase(string name) => phase.SetValue(client, Enum.Parse(phase.PropertyType, name));
        var peerField = clientType.GetField("_serverPeer", hidden);
        var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var connStateField = peerField.FieldType.GetField("_connectionState", hidden);
        Assert(connStateField != null, "NetPeer._connectionState must be resolvable to test bubble-leader floating ownership");
        connStateField.SetValue(current, Enum.Parse(connStateField.FieldType, "Connected"));
        peerField.SetValue(client, current);
        var type = asm.GetType("SailwindCoop.Sync.ForageSync", true);
        var instance = type.GetProperty("Instance");
        var previousForage = instance.GetValue(null);
        var canFloatProp = type.GetProperty("CanRunFloatingSpawner", hidden);
        bool CanFloat(object f) => (bool)canFloatProp.GetValue(f);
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

            Phase("Idle");
            Assert(CanFloat(forage), "Solo play runs RandomFloatingItemSpawner");
            Phase("LoadingBootstrap");
            Assert(!Accept(current, msg), "World construction cannot accept a take before catch-up");
            Assert(!CanFloat(forage), "LoadingBootstrap suppresses RandomFloatingItemSpawner");
            Phase("WaitingCatchUp");
            Assert(!CanFloat(forage), "WaitingCatchUp suppresses RandomFloatingItemSpawner");
            Assert(!Accept(stale, msg) && !Accept(null, msg) && !Accept(current, null) && recorded.Count == 0,
                "A replaced connection, absent connection or absent take cannot touch cooldowns");
            Assert(Accept(current, msg) && recorded.Count == 0,
                "The exact catch-up peer can project a cooldown without changing retained live replay state");
            Phase("Playing");
            msgType.GetField("Cooldown").SetValue(msg, -999f);
            Assert(!Accept(current, msg) && recorded.Count == 0, "A provisional Playing state cannot replace the target");
            Assert(!CanFloat(forage), "Provisional Playing state without committed bubble leader suppresses floating spawns");
            clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
            Assert(Accept(current, msg) && (float)recorded[5] == -999f, "Published WorldServer updates the same spot");
            Assert(!CanFloat(forage), "Playing without bubble assignment suppresses floating spawns");
            authType.GetField("_hasBubbleAssignment", hidden).SetValue(auth, true);
            authType.GetField("_localNetId", hidden).SetValue(auth, 2u);
            authType.GetField("_leaderNetId", hidden).SetValue(auth, 3u);
            Assert(!CanFloat(forage), "Bubble member suppresses RandomFloatingItemSpawner");
            authType.GetField("_leaderNetId", hidden).SetValue(auth, 2u);
            Assert(CanFloat(forage), "Bubble leader runs RandomFloatingItemSpawner on Dedicated and Embedded");
            type.GetMethod("Clear").Invoke(forage, null);
            Phase("Failed");
            Assert(!Accept(current, msg) && recorded.Count == 0, "Disconnected sessions discard inherited cooldown targets");
            Assert(CanFloat(forage), "Failed/disconnected session restores local floating spawner");

            // Verify SanitizeItemSpawnerCooldowns clears active/secret/NaN markers while keeping unused (-5f) slots.
            var synthType = asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
            var sanitize = synthType.GetMethod("SanitizeItemSpawnerCooldowns", BindingFlags.Static | BindingFlags.NonPublic);
            var saveContainerType = sanitize.GetParameters()[0].ParameterType;
            var sc = FormatterServices.GetUninitializedObject(saveContainerType);
            var cdField = saveContainerType.GetField("itemSpawnerCooldowns");
            var original = new[] { 0f, -5f, 0.06f, 24f, -999f, float.NaN, float.PositiveInfinity };
            cdField.SetValue(sc, original);
            sanitize.Invoke(null, new[] { sc });
            var cleaned = (float[])cdField.GetValue(sc);
            Assert(cleaned != null && !ReferenceEquals(cleaned, original) &&
                cleaned[0] == 0f && cleaned[1] == -5f && cleaned[2] == 0f &&
                cleaned[3] == 0f && cleaned[4] == 0f && cleaned[5] == 0f && cleaned[6] == 0f &&
                original[4] == -999f,
                "SanitizeItemSpawnerCooldowns must clone, preserve unused -5f slots, and zero active/secret/non-finite entries");
        }
        finally
        {
            instance.SetValue(null, previousForage);
            active.SetValue(null, previous);
        }
    }
}