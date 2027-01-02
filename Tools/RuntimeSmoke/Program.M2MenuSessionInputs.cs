using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2MenuSessionInputs()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            TypeDefinition Find(string name) => plugin.MainModule.Types.Single(type => type.Name == name);
            MethodDefinition Method(string type, string name) => Find(type).Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string type, string name) => m.Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.DeclaringType.Name == type && call.Name == name);

            foreach (var t in new[] { Find("CoopMenuUI"), Find("GameMenuUI"), Find("DebugPanel") })
            {
                Assert(t.Fields.All(f => f.FieldType.Name != "CoopNet"), t.Name + " stores a Classic transport");
                foreach (var m in t.Methods.Where(m => m.HasBody))
                    Assert(!Calls(m, "CoopBehaviour", "get_Net") && !m.Body.Instructions.Any(i =>
                            i.Operand is MethodReference call && call.DeclaringType.Name == "CoopNet"),
                        m.FullName + " accesses an unavailable Classic transport");
            }

            var snapshot = Method("CoopMenuUI", "Snapshot");
            Assert(Calls(snapshot, "CoopBehaviour", "get_FastReconnectFallbackPending") &&
                Calls(snapshot, "CoopBehaviour", "get_LeavingWorld") &&
                Calls(snapshot, "DedicatedClientSession", "get_LatestCrewRoster") &&
                Calls(snapshot, "DedicatedClientSession", "get_AssignedNetId") &&
                Calls(snapshot, "DedicatedClientSession", "get_LastDisconnectReason"),
                "F8 menu follows the active session, reconnect and server roster");
            var selection = Method("CoopMenuUI", "MatchesSoloFileSelection");
            Assert(Calls(selection, "CoopBehaviour", "get_CanUseSoloWorldFiles") &&
                Calls(selection, "CoopSettingsLogic", "IsDedicatedCoopSlot") &&
                Calls(selection, "LocalInstanceSlot", "get_CurrentSlot") &&
                Calls(selection, "CoopBehaviour", "get_ClientProfileRevision") &&
                Calls(Method("CoopBehaviour", "get_CanUseSoloWorldFiles"), "CoopBehaviour", "get_CanTickSoloScene"),
                "a disconnected WorldServer copy must not offer Solo world files");
            var export = Method("CoopMenuUI", "ExportCurrentSoloWorldPack").Body.Instructions.ToList();
            int Before(string name) => export.FindIndex(i => i.Operand is MethodReference call && call.Name == name);
            int afterRead = export.FindLastIndex(i =>
                i.Operand is MethodReference call && call.Name == "MatchesSoloFileSelection");
            int open = Before("OpenPinnedWorldRead"), publish = Before("PublishLiveWorldPack");
            Assert(Before("MatchesSoloFileSelection") >= 0 && Before("MatchesSoloFileSelection") < open &&
                open < afterRead && afterRead < publish && Before("ReadHostSaveBytes") < 0 &&
                Calls(Method("SavePatches", "OpenPinnedWorldRead"), "SavePatches", "ResolveSlotSavePath"),
                "the selected save must be pinned and reverified both before reading and before publication");
            var transfer = Method("CoopMenuUI", "DrawWorldTransfer");
            Assert(Calls(transfer, "CoopMenuUI", "MatchesSoloFileSelection") &&
                Calls(transfer, "PortableTransferAuthoring", "Preview") &&
                Calls(transfer, "PortableTransferAuthoring", "Publish") &&
                Calls(Method("CoopMenuUI", "ExistingTransferIdentity"), "DedicatedClientSession", "TryGetCurrentSlotPlayerId"),
                "transfer shares the live selection guard while retaining exact owner checks");
            var portable = Method("PortableTransferAuthoring", "PublishVerifiedCopy").Body.Instructions.ToList();
            int publishGuard = portable.FindIndex(i => i.Operand is MethodReference call && call.Name == "Invoke" &&
                call.DeclaringType.FullName.Contains("System.Boolean"));
            Assert(Calls(Method("PortableTransferAuthoring", "Publish"), "PortableTransferAuthoring", "PublishVerifiedCopy") &&
                !Calls(Method("PortableTransferAuthoring", "Publish"), "PortableTransferAuthoring", "PublishNewFile") &&
                publishGuard > portable.FindIndex(i => i.Operand is MethodReference call && call.Name == "VerifyNativeCopy") &&
                publishGuard < portable.FindIndex(i => i.Operand is MethodReference call && call.Name == "PublishNewFile"),
                "portable transfer rechecks the selection after reading and verifying, before staging");
            var nativePromotion = Method("PortableTransferAuthoring", "PublishNewFile").Body.Instructions.ToList();
            int finalGuard = nativePromotion.FindIndex(i => i.Operand is MethodReference call && call.Name == "Invoke");
            Assert(finalGuard > nativePromotion.FindIndex(i => i.Operand is MethodReference call && call.Name == "Flush") &&
                finalGuard < nativePromotion.FindIndex(i => i.Operand is MethodReference call && call.Name == "Move"),
                "portable transfer must also recheck immediately before the final visible move");
            Assert(Calls(Method("CoopMenuUI", "ToggleAccepting"), "EmbeddedHostController", "SetAcceptingClients") &&
                Calls(Method("GameMenuUI", "RefreshPausePage"), "CoopBehaviour", "get_IsDedicatedPlaying") &&
                Calls(Method("DebugPanel", "SnapshotPanelState"), "NetClock", "get_RttMs"),
                "only Embedded holds the access controls and diagnostics use the session clock");
            var endTarget = Method("GameMenuUI", "HasCurrentEndSessionTarget");
            var end = Method("GameMenuUI", "ConfirmEndSession").Body.Instructions.ToList();
            int targetCheck = end.FindIndex(i => i.Operand is MethodReference call && call.Name == "HasCurrentEndSessionTarget");
            int endAction = end.FindIndex(i => i.Operand is MethodReference call && call.Name == "EndSession");
            Assert(targetCheck >= 0 && targetCheck < endAction &&
                Calls(endTarget, "EmbeddedHostController", "get_Host") &&
                Calls(endTarget, "DedicatedClientSession", "get_JoinTicket") &&
                Calls(endTarget, "DedicatedClientSession", "get_SessionId") &&
                Calls(endTarget, "DedicatedClientSession", "get_IsConnected"),
                "an end-session confirmation cannot stop a replacement host or disconnect a new join attempt");
            Assert(!Calls(Method("EmbeddedHostController", "StartNewOrFromCurrentSave"),
                "EmbeddedHostController", "TryPrepareCanonicalStart"),
                "a UI migration must not enable public hosting");
        }
    }
}
