using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyMissionClientReview()
    {
        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) => asm.MainModule.Types.Single(t => t.Name == type)
                .Methods.Single(m => m.Name == name);
            int Index(MethodDefinition m, string call) => m.Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference mr && mr.Name == call);
            bool Calls(MethodDefinition m, string call) => Index(m, call) >= 0;
            var registry = asm.MainModule.Types.Single(t => t.Name == "ItemSync").Methods.Single(m => m.Name == "RefreshItems" &&
                m.Parameters.Count == 1 && m.Parameters[0].ParameterType.Name == "RefreshBuffers");
            Assert(Calls(registry, "HasMissionAttribution") && Calls(registry, "RefreshMissionBinding"),
                "first scan or cache unpack must reproject even when the journal has already arrived");
            Assert(Calls(Find("ItemOwnership", "RefreshMissionBindings"), "RefreshLegacyMissionBindings") &&
                Calls(Find("ItemOwnership", "RefreshMissionBindings"), "RefreshMissionBinding"),
                "a later journal also catches legacy advertised live objects, not just ownership rows");
            var sync = Find("MissionSync", "OnCrewMissionState");
            Assert(Index(sync, "IsServerPushInDedicated") >= 0 && Index(sync, "ObserveCanonicalMissionJournal") > Index(sync, "ApplyFreightProjection") &&
                sync.Body.Instructions.Take(Index(sync, "ObserveCanonicalMissionJournal")).Any(i =>
                    i.Operand is FieldReference f && f.Name == "_journalRevision"),
                "accept fence reflects only the guarded server journal");
            Assert(Calls(Find("MissionSync", "Clear"), "ClearCanonicalMissionState"), "clean old requests on in-process session reuse");
            var journal = Find("MissionSync", "ObserveCanonicalMissionJournal");
            var redraw = Find("MissionSync", "RedrawAcceptedOfferFromCrewJournal");
            int redrawCall = Index(redraw, "RefreshOpenPortBoard");
            Assert(Calls(journal, "ObserveJournal") && journal.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                mr.Name == redraw.Name) && Index(redraw, "PrepareSaveData") >= 0 &&
                redrawCall > Index(redraw, "PrepareSaveData") &&
                redraw.Body.Instructions[redrawCall - 2].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0 &&
                !Calls(redraw, "AcceptMission") && !Calls(redraw, "ReduceDemand") &&
                !Calls(redraw, "ShowNotification") && !Calls(redraw, "SpawnGoods") && !Calls(redraw, "Send"),
                "a verified current native mirror may redraw crew offers but cannot project the local receipt's effects");
            var receipt = Find("MissionSync", "ReceiveCanonicalMissionAcceptReceipt");
            var projection = Find("MissionSync", "ProjectCanonicalMissionReceipt");
            Assert(Calls(receipt, "TryReadAccepted") && Calls(receipt, "Confirm") && Calls(receipt, "ProjectConfirmed") &&
                !Calls(receipt, "AcceptMission") && !Calls(receipt, "ReduceDemand") &&
                Calls(projection, "RefreshOpenPortBoard") && !Calls(projection, "SpawnGoods") &&
                Index(projection, "AcceptMission") < Index(projection, "ReduceDemand") &&
                projection.Body.Instructions.Any(i => i.Operand is MethodReference ctor &&
                    ctor.Name == ".ctor" && ctor.DeclaringType.Name == "SaveMissionData") &&
                projection.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                    f.Name == "GoodCount" && f.DeclaringType.Name == "MissionEntry") &&
                !projection.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                    f.Name == "goodCount" && f.DeclaringType.Name == "Mission"),
                "Only a journal-confirmed receipt debits native markets, using the immutable grant rather than the refreshed board quantity.");
            var board = Find("MissionPatches", "RefreshOpenPortBoard");
            var quietBoard = Find("MissionPatches", "SyncMissionButtons");
            Assert(board.ReturnType.MetadataType == MetadataType.Boolean && Calls(board, "GetPort") &&
                Calls(board, "DisplayMissions") && Calls(board, "GetMissions") && Calls(board, quietBoard.Name) &&
                Calls(Find("MissionPatches", "SyncPersonalMissionButtons"), quietBoard.Name) &&
                !Calls(quietBoard, "DisplayMissions") && !Calls(quietBoard, "ResetPage") &&
                projection.Body.Instructions[Index(projection, "RefreshOpenPortBoard") - 2].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1,
                "the passive branch shares the quiet in-place renderer; only a personal receipt can use native redraw and close offer details");
        }
    }
}
