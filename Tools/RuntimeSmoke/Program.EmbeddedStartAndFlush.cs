using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using SailwindCoop.Sync;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyEmbeddedStartAndFlush(string temp)
    {
        WithRuntimeAssembly(asm =>
        {
            var controller = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            object embedded = Activator.CreateInstance(controller);
            BindingFlags internalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            string absent = Path.Combine(temp, "embedded-missing-forced-source");
            bool beforeStartCalled = false;
            Action beforeStart = () => beforeStartCalled = true;
            object[] args = { 0, false, "local-fixture", null, absent, true, true, false, false, beforeStart, null };
            bool started = (bool)controller.GetMethod("StartNewOrFromCurrentSaveCore", internalInstance).Invoke(embedded, args);
            Assert(!started && !beforeStartCalled && !Directory.Exists(absent) &&
                ((string)controller.GetProperty("LastError").GetValue(embedded)).Contains("single-player save"),
                "missing forced source must leave session teardown and world creation untouched");

            var parse = controller.GetMethod("TryParseForcedExportSnapshot", BindingFlags.Static | BindingFlags.NonPublic);
            var saveType = parse.GetParameters()[1].ParameterType.GetElementType();
            object save = FormatterServices.GetUninitializedObject(saveType);
            saveType.GetField("day").SetValue(save, 27);
            byte[] valid;
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, save);
                valid = stream.ToArray();
            }

            byte[] truncated = valid.Take(valid.Length - 1).ToArray();
            string fastHeaderFixture = Path.Combine(temp, "typed-forced-export-truncated.save");
            File.WriteAllBytes(fastHeaderFixture, truncated);
            Assert(AtomicSaveFile.LooksLikeValidSaveFile(fastHeaderFixture),
                "ordinary interrupted save fixture must pass the lightweight header check");
            object[] bad = { truncated, null };
            object[] good = { valid, null };
            Assert(!(bool)parse.Invoke(null, bad) && bad[1] == null,
                "a valid header with a truncated save must fail typed preflight");
            Assert((bool)parse.Invoke(null, good) && (int)saveType.GetField("day").GetValue(good[1]) == 27,
                "the same complete payload must provide the typed snapshot that will be exported");

            var behaviour = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var confirm = behaviour.GetMethod("ConfirmEmbeddedFallbackSave", BindingFlags.Static | BindingFlags.NonPublic);
            string persisted = Path.Combine(temp, "completed-embedded-fallback.save");
            File.WriteAllBytes(persisted, valid);
            bool Confirm(string path, int current, bool failed = false)
                => (bool)confirm.Invoke(null, new object[] { path, 12, current, failed });
            Assert(Confirm(persisted, 13), "a completed synchronous export must not wait for a native busy flag");
            Assert(!Confirm(persisted, 12) && !Confirm(persisted, 13, failed: true) && !Confirm(absent, 13),
                "hosted-only escrow, a failed export, and a missing slot must not authorize rehost");
        });

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == type).Methods.Single(m => m.Name == name);
            MethodReference[] Calls(MethodDefinition m) => m.Body.Instructions
                .Select(i => i.Operand as MethodReference).Where(i => i != null).ToArray();
            const string embeddedType = "SailwindCoop.Runtime.EmbeddedHostController";
            var start = Calls(Find(embeddedType, "StartNewOrFromCurrentSaveCore"));
            int validate = Array.FindIndex(start, c => c.Name == "TryParseForcedExportSnapshot");
            Assert(validate > Array.FindIndex(start, c => c.Name == "ReadAllBytes") &&
                Array.FindIndex(start, c => c.Name == "Invoke" && c.DeclaringType.FullName == "System.Action") > validate &&
                Array.FindIndex(start, c => c.Name == "Stop" && c.DeclaringType.FullName == embeddedType) > validate &&
                Array.FindIndex(start, c => c.Name == "PreflightSave") > validate &&
                Array.FindIndex(start, c => c.Name == "ExportSaveContainerToWorldDirectoryAtEpoch") > validate,
                "forced export must decode its pinned bytes before teardown/config, then reuse the same typed payload");
            Assert(Array.FindIndex(start, c => c.Name == "VerifySlotChoice") > Array.FindIndex(start, c => c.Name == "AcquireWorldLock") &&
                Array.FindIndex(start, c => c.Name == "VerifySlotChoice") < Array.FindIndex(start, c => c.Name == "Install"),
                "hosted slot choice must be rechecked under lock before replacing world artifacts");
            string[] flush = Calls(Find(embeddedType, "FlushNetworkAndWriteCheckpoint")).Select(c => c.Name).ToArray();
            Assert(flush.Contains("WriteEmbeddedCheckpoint") && !flush.Contains("WriteCheckpoint"),
                "manual embedded checkpoint must not bypass sidecars");

            var join = Find(embeddedType, "ConnectLocalOwner");
            var connect = join.Body.Instructions.ToList();
            int Call(string name) => connect.FindIndex(i => i.Operand is MethodReference call && call.Name == name);
            int Field(string type, string name) => connect.FindIndex(i => i.Operand is FieldReference field &&
                field.Name == name && field.DeclaringType.FullName == type);
            int loopback = Field("System.Net.IPAddress", "Loopback");
            int endpoint = Call("get_BoundPort");
            int owner = Call("HasEmbeddedOwner");
            int serverConfig = Call("get_Config");
            int passcode = Field("SailwindCoop.WorldServer.ServerConfig", "Passcode");
            int clientConnect = connect.FindIndex(i => i.Operand is MethodReference call && call.Name == "Connect" &&
                call.DeclaringType.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            Assert(endpoint >= 0 && Call("get_IsRunning") > endpoint && owner > Call("get_IsRunning") &&
                loopback > owner && serverConfig > loopback && passcode > serverConfig && clientConnect > passcode,
                "embedded host passcode must be sourced from the running host and sent only to its bound loopback endpoint");
            const string behaviour = "SailwindCoop.Runtime.CoopBehaviour";
            Assert(!Calls(Find(behaviour, "StartEmbeddedBubbleHostSession")).Any(c => c.Name == "TeardownSession"),
                "the public rehost command must not tear down the current session before typed preflight");
            var behaviourType = plugin.MainModule.Types.Single(t => t.FullName == behaviour);
            var rehost = behaviourType.NestedTypes.Single(t => t.Name.StartsWith("<SaveAndStartEmbeddedBubbleHost>",
                StringComparison.Ordinal)).Methods.Single(m => m.Name == "MoveNext");
            string[] saveCalls = Calls(rehost).Select(c => c.Name).ToArray();
            Assert(Array.IndexOf(saveCalls, "get_EmbeddedFallbackSaveSeq") >= 0 &&
                Array.IndexOf(saveCalls, "get_EmbeddedFallbackSaveSeq") < Array.IndexOf(saveCalls, "SaveGame") &&
                Array.IndexOf(saveCalls, "ConfirmEmbeddedFallbackSave") > Array.IndexOf(saveCalls, "SaveGame") &&
                Array.IndexOf(saveCalls, "ConfirmEmbeddedFallbackSave") < Array.IndexOf(saveCalls, "HostSaveBusy"),
                "capture the completion sequence before saving and verify fallback before waiting for native I/O");
            Assert(Calls(Find(behaviour, "StartEmbeddedBubbleHostCore")).Any(c => c.Name == "ConnectLocalOwner") &&
                !Calls(Find(behaviour, "StartDedicatedClientSessionCore")).Any(c => c.Name == "ConnectLocalOwner"),
                "remote Dedicated join must never use the embedded owner credential");
        }
    }
}
