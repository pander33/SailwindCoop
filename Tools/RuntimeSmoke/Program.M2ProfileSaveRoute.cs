using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2ProfileSaveRoute()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coopCode = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var saveConstructor = coopCode.Methods.Single(m => m.Name == "Awake").Body.Instructions
            .Select(i => i.Operand as MethodReference)
            .Single(m => m?.Name == ".ctor" && m.DeclaringType.Name == "SaveTransferSync");
        Assert(saveConstructor.Parameters.Count == 0, "production must not attach retired save wire transport");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            Type sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            Type slotType = assembly.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
            Type transferType = assembly.GetType("SailwindCoop.Sync.SaveTransferSync", true);
            Type gameType = Type.GetType("GameState, Assembly-CSharp", true);
            object coop = FormatterServices.GetUninitializedObject(coopType);
            object dedicated = FormatterServices.GetUninitializedObject(sessionType);
            object transfer = Activator.CreateInstance(transferType, nonPublic: true);
            // Exercise the binary-compatible public overload as well as the actual application instance.
            // No peer or transport is initialized: an old consumer cannot restart Classic with this object.
            object netStub = FormatterServices.GetUninitializedObject(assembly.GetType("SailwindCoop.Net.CoopNet", true));
            object legacyConsumer = Activator.CreateInstance(transferType, new[] { netStub });
            var loading = gameType.GetField("currentlyLoading", statics);
            var playing = gameType.GetField("playing", statics);
            var resetRecovery = slotType.GetField("_activeResetRequiresRecovery", statics);
            object beforeLoading = loading.GetValue(null), beforePlaying = playing.GetValue(null),
                beforeRecovery = resetRecovery.GetValue(null);
            bool Manage() => (bool)coopType.GetProperty("CanManageClientProfile").GetValue(coop);
            bool SoloFiles() => (bool)coopType.GetProperty("CanUseSoloWorldFiles", hidden).GetValue(coop);
            string PacketRole() => (string)coopType.GetProperty("PacketDiagnosticRole", hidden).GetValue(coop);
            void Flag(string name, bool on) => coopType.GetField(name, hidden).SetValue(coop, on);
            void Phase(string name)
            {
                var state = sessionType.GetProperty("State");
                state.GetSetMethod(true).Invoke(dedicated, new object[] { Enum.Parse(state.PropertyType, name) });
            }
            var nativeSlot = Type.GetType("SaveSlots, Assembly-CSharp", true).GetField("currentSlot", statics);
            object originalSlot = nativeSlot.GetValue(null);
            void Invoke(string name, params object[] args)
            {
                MethodInfo method = transferType.GetMethod(name);
                method.Invoke(transfer, args);
                if (name != "Reset") method.Invoke(legacyConsumer, args);
            }

            try
            {
                resetRecovery.SetValue(null, false);
                loading.SetValue(null, false);
                playing.SetValue(null, false);
                Assert(Manage() && !SoloFiles() && PacketRole() == "None", "title can choose a client without a transport");
                playing.SetValue(null, true);
                Assert(Manage() && SoloFiles(), "stable Solo preserves both availability rules");

                coopType.GetProperty("Dedicated").GetSetMethod(true).Invoke(coop, new[] { dedicated });
                Phase("CheckingMods");
                Assert(!Manage() && !SoloFiles() && PacketRole() == "WorldServerClient",
                    "staging a Dedicated session holds the profile and identifies the actual packet route");
                Phase("Playing");
                Assert(!Manage(), "the active server session owns the current profile");
                Phase("Failed");
                Flag("_inHostWorldCopy", true);
                Flag("_loadedDedicatedWorldCopy", true);
                Flag("_dedicatedSlotSaved", true);
                Assert(Manage() && !SoloFiles() && PacketRole() == "None",
                    "a stable detached host copy permits profile selection without allowing its world to be saved as Solo");

                Flag("_fastReconnectFallbackPending", true);
                Assert(!Manage(), "an authorized reconnect fallback holds the profile");
                Flag("_fastReconnectFallbackPending", false);
                Flag("_waitingForOwnSave", true);
                Assert(!Manage(), "pending save holds the profile");
                Flag("_waitingForOwnSave", false);
                resetRecovery.SetValue(null, true);
                Assert(!Manage(), "profile reset recovery cannot be bypassed without a transport");
                resetRecovery.SetValue(null, false);
                loading.SetValue(null, true);
                Assert(!Manage(), "native staging is not a stable detached scene");

                var bootstrapType = assembly.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
                object bootstrap = FormatterServices.GetUninitializedObject(bootstrapType);
                sessionType.GetField("<Bootstrap>k__BackingField", hidden).SetValue(dedicated, bootstrap);
                bootstrapType.GetProperty("StagedLoadPath", hidden).GetSetMethod(true).Invoke(bootstrap, new object[] { "pending-dedicated-test" });
                coopType.GetProperty("SaveTransfer").GetSetMethod(true).Invoke(coop, new[] { transfer });
                Flag("_loadingDedicatedStagedWorld", true);
                nativeSlot.SetValue(null, 6);
                string Stage() => (string)coopType.GetMethod("GetDedicatedStagedLoadPath", hidden).Invoke(coop, null);
                Assert(Stage() == "pending-dedicated-test", "the WorldServer stage is held by the current client");
                int callbacks = 0;
                foreach (object receiver in new[] { transfer, legacyConsumer })
                {
                    transferType.GetEvent("OnSaveLoaded").AddEventHandler(receiver, (Action<bool>)(_ => callbacks++));
                    transferType.GetField("OnFastResumeCompleted").SetValue(receiver, (Action)(() => callbacks++));
                    transferType.GetField("OnFastReconnectFallbackRequired").SetValue(receiver, (Action)(() => callbacks++));
                    transferType.GetField("CanCompleteFastResume").SetValue(receiver, (Func<bool>)(() => { callbacks++; return true; }));
                }
                object Packet(string entry, string field, object value)
                {
                    var p = Activator.CreateInstance(transferType.GetMethod(entry).GetParameters()[0].ParameterType);
                    p.GetType().GetField(field).SetValue(p, value);
                    return p;
                }
                Invoke("OnBegin", Packet("OnBegin", "RawBytes", -1));
                Invoke("OnBegin", Packet("OnBegin", "ChunkCount", 1));
                Invoke("OnChunk", Packet("OnChunk", "Data", new byte[] { 1 }));
                Invoke("OnEnd", Packet("OnEnd", "Ok", true));
                Invoke("Reset");
                Assert(callbacks == 0 && !(bool)transferType.GetProperty("Receiving").GetValue(transfer) &&
                    !(bool)transferType.GetProperty("Failed").GetValue(transfer) && (float)transferType.GetProperty("Progress").GetValue(transfer) == 0f &&
                    Stage() == "pending-dedicated-test" && (int)nativeSlot.GetValue(null) == 6,
                    "reserved data, reconnect markers and a reset cannot promote a session or change its native slot/WorldServer stage");
                loading.SetValue(null, false);
                Invoke("Reset");
                Assert(Stage() == "pending-dedicated-test", "the retired receiver cannot release a WorldServer stage after native load either");
                Flag("_loadingDedicatedStagedWorld", false);
                coopType.GetField("_dedicatedSavedPrevSlot", hidden).SetValue(coop, 2);
                coopType.GetMethod("RestoreDedicatedSlotState", hidden).Invoke(coop, null);
                Assert(Stage() == null && (int)nativeSlot.GetValue(null) == 2, "real WorldServer teardown releases its own slot");
                Flag("_inHostWorldCopy", false);
                Flag("_loadedDedicatedWorldCopy", false);
                Flag("_dedicatedSlotSaved", false);
                Assert(Manage() && SoloFiles(), "once the detached world unloads, the profile and Solo capability return");
            }
            finally
            {
                nativeSlot.SetValue(null, originalSlot);
                loading.SetValue(null, beforeLoading);
                playing.SetValue(null, beforePlaying);
                resetRecovery.SetValue(null, beforeRecovery);
            }
        });
    }
}
