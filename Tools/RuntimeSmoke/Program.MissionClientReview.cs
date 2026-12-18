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
            var receipt = Find("MissionSync", "ReceiveCanonicalMissionAcceptReceipt");
            Assert(Calls(receipt, "TryReadAccepted") && Calls(receipt, "RefreshOpenPortBoard") && !Calls(receipt, "SpawnGoods"),
                "receipt updates the visible native board, never spawns another batch");
            var board = Find("MissionPatches", "RefreshOpenPortBoard");
            Assert(Calls(board, "GetPort") && Calls(board, "DisplayMissions") && Calls(board, "GetMissions"),
                "redraw uses the open port, page and tab, not the personal mission book");
        }
    }
}
