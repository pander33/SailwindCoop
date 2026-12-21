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
            void SetTransfer(string name, object value) => transferType.GetField(name, hidden).SetValue(transfer, value);
            object GetTransfer(string name) => transferType.GetField(name, hidden).GetValue(transfer);
            void Invoke(string name, params object[] args) => transferType.GetMethod(name).Invoke(transfer, args);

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

                SetTransfer("_hostLoadSlot", 6);
                SetTransfer("_loadPending", true);
                SetTransfer("_stagedLoadPath", "pending-test-only");
                SetTransfer("_receivedChunks", 2);
                SetTransfer("_routineGen", 4);
                SetTransfer("_loadEpoch", 10);
                SetTransfer("_receiving", true);
                SetTransfer("_expectedChunks", 3);
                var heldAssembly = new byte[3];
                SetTransfer("_assembled", heldAssembly);
                object Packet(string entry, string count, object value)
                {
                    Type packetType = transferType.GetMethod(entry).GetParameters()[0].ParameterType;
                    object packet = Activator.CreateInstance(packetType);
                    packetType.GetField(count).SetValue(packet, value);
                    return packet;
                }
                object begin = Packet("OnBegin", "TotalBytes", 1);
                begin.GetType().GetField("ChunkCount").SetValue(begin, 1);
                Invoke("TickSend");
                Invoke("OnBegin", begin);
                Invoke("OnChunk", Packet("OnChunk", "Data", new byte[] { 1 }));
                Invoke("OnEnd", Packet("OnEnd", "Ok", true));
                Assert((int)GetTransfer("_receivedChunks") == 2 && (int)GetTransfer("_expectedChunks") == 3 &&
                    (bool)GetTransfer("_receiving") && object.ReferenceEquals(GetTransfer("_assembled"), heldAssembly) &&
                    heldAssembly[0] == 0 && !(bool)transferType.GetProperty("Failed").GetValue(transfer),
                    "detached save state must not accept Classic traffic, even for non-null snapshots");
                Invoke("Reset");
                Assert((int)GetTransfer("_receivedChunks") == 0 && (int)GetTransfer("_loadEpoch") == 11 &&
                    (int)GetTransfer("_hostLoadSlot") == 6 && (int)GetTransfer("_routineGen") == 4 &&
                    (bool)GetTransfer("_loadPending") && (string)GetTransfer("_stagedLoadPath") == "pending-test-only",
                    "network reset invalidates transfer work but may not release the active native load");

                loading.SetValue(null, false);
                Invoke("Reset");
                Assert((int)GetTransfer("_hostLoadSlot") == -1 && !(bool)GetTransfer("_loadPending") &&
                    GetTransfer("_stagedLoadPath") == null && (int)GetTransfer("_routineGen") == 5,
                    "after the native load completes, reset clears the retired slot bookkeeping");
                Flag("_inHostWorldCopy", false);
                Flag("_loadedDedicatedWorldCopy", false);
                Flag("_dedicatedSlotSaved", false);
                Assert(Manage() && SoloFiles(), "once the detached world unloads, the profile and Solo capability return");
            }
            finally
            {
                loading.SetValue(null, beforeLoading);
                playing.SetValue(null, beforePlaying);
                resetRecovery.SetValue(null, beforeRecovery);
            }
        });
    }
}
