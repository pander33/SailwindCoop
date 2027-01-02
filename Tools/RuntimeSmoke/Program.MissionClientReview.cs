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
            var instructions = projection.Body.Instructions.ToList();
            int officeMode = instructions.FindIndex(i => i.Operand is FieldReference f && f.Name == "AtomicOffice");
            int accept = Index(projection, "AcceptMission"), demand = Index(projection, "ReduceDemand");
            Assert(officeMode >= 0 && officeMode < accept && instructions.Skip(officeMode).Take(accept - officeMode)
                .Any(i => i.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
                    i.Operand is Mono.Cecil.Cil.Instruction target && instructions.IndexOf(target) > accept &&
                    instructions.IndexOf(target) <= demand),
                "a verified atomic office receipt skips the native office debit but still applies native destination demand");
            Assert(Calls(Find("MissionSync", "TryRequestCanonicalMissionAccept"), "get_SupportsAtomicMissionOffice"),
                "only a negotiated server can receive the atomic office intent");
            var canonicalAccept = Find("MissionSync", "TryRequestCanonicalMissionAccept");
            var beginFreight = Find("MissionSync", "BeginFreight");
            var canPrepare = Find("MissionSync", "CanPrepareFreightRoute");
            Assert(Calls(canonicalAccept, "CanPrepareFreightRoute") && Calls(beginFreight, "CanPrepareFreightRoute") &&
                Calls(canPrepare, "IsSpecialMail") &&
                !canonicalAccept.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "PostalExpansionCompat" && mr.Name == "get_SyncEnabled") &&
                !beginFreight.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "PostalExpansionCompat" && mr.Name == "get_SyncEnabled"),
                "ordinary cargo and ordinary mail stay on canonical/bound freight when Postal Expansion is enabled; only special mail is excluded");
            var guestBoard = Find("PostalExpansionCompat", "get_GuestBoard");
            var beforeDropOff = Find("PostalExpansionCompat", "BeforeDropOff");
            var beforeLetter = Find("PostalExpansionCompat", "BeforeLetterDelivery");
            var isSpecialMail = Find("PostalExpansionCompat", "IsSpecialMail");
            Assert(Calls(guestBoard, "IsLeaderInSameCrew") &&
                Calls(beforeDropOff, "get_PostalSessionActive") && Calls(beforeLetter, "get_PostalSessionActive") &&
                Calls(isSpecialMail, "IsUnclassifiedPostalMailPrefab"),
                "foreign-crew bubble members keep their own Postal board while letter drop-offs still reach server refusal and broken reflection shields mail prefabs");
            var board = Find("MissionPatches", "RefreshOpenPortBoard");
            var quietBoard = Find("MissionPatches", "SyncMissionButtons");
            var repaint = Find("MarketSync", "PaintOffices");
            Assert(Calls(repaint, "get_SupportsAtomicMissionOffice") && Calls(repaint, "OfficeGoodsDiffer") &&
                Calls(repaint, "OpenPortBoardOrigin") && Index(repaint, "RefreshOpenPortBoard") > Index(repaint, "LoadData") &&
                Index(repaint, "RefreshOpenPortBoard") > Index(repaint, "SetValue") &&
                !Calls(repaint, "DisplayMissions") && !Calls(repaint, "ResetPage") && !Calls(repaint, "PlayWritingSound"),
                "an authoritative changed office repaints the currently open board quietly after applying its goods");
            Assert(board.ReturnType.MetadataType == MetadataType.Boolean && Calls(board, "GetPort") &&
                Calls(board, "DisplayMissions") && Calls(board, "GetMissions") && Calls(board, quietBoard.Name) &&
                Calls(board, "TryBuildOwnBoardPage") && Calls(board, "UpdateBoardPageMeta") &&
                Calls(board, "ApplyOwnBoardPage") && Calls(board, "RefreshGuestBoard") &&
                Calls(Find("MissionPatches", "SyncPersonalMissionButtons"), quietBoard.Name) &&
                !Calls(quietBoard, "DisplayMissions") && !Calls(quietBoard, "ResetPage") &&
                projection.Body.Instructions[Index(projection, "RefreshOpenPortBoard") - 2].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1,
                "the passive branch shares the quiet in-place renderer; only a personal receipt can use native redraw and close offer details");
        }
        WithRuntimeAssembly(asm =>
        {
            var differ = asm.GetType("SailwindCoop.Sync.MarketSync", true)
                .GetMethod("OfficeGoodsDiffer", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool Changed(int[] before, int[] after) => (bool)differ.Invoke(null, new object[] { before, after });
            Assert(!Changed(new[] { 1, 0, 3 }, new[] { 1, 0, 3 }) &&
                Changed(new[] { 1, 0, 3 }, new[] { 0, 0, 3 }) && Changed(null, new[] { 1 }),
                "repaint only refreshes when visible office contents differ, not on equal replacement arrays");
            var unclassifiedMail = asm.GetType("SailwindCoop.Sync.PostalExpansionCompat", true)
                .GetMethod("IsUnclassifiedPostalMailPrefab", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool MailPrefab(int prefab) => (bool)unclassifiedMail.Invoke(null, new object[] { prefab });
            Assert(MailPrefab(221) && MailPrefab(238) && MailPrefab(239) &&
                !MailPrefab(0) && !MailPrefab(26) && !MailPrefab(55),
                "unclassified Postal Expansion fallback guards mail prefabs without blocking ordinary cargo");
        });
    }
}
