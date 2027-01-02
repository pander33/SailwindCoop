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
                Index(canonicalAccept, "IsSpecialMail") >= 0 &&
                Index(canonicalAccept, "IsSpecialMail") < Index(canonicalAccept, "get_HasOpen") &&
                !canonicalAccept.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "PostalExpansionCompat" && mr.Name == "get_SyncEnabled") &&
                !beginFreight.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "PostalExpansionCompat" && mr.Name == "get_SyncEnabled"),
                "ordinary cargo and ordinary mail stay on canonical/bound freight when Postal Expansion is enabled; special mail returns before open-request tracking");
            var guestBoard = Find("PostalExpansionCompat", "get_GuestBoard");
            var beforeDropOff = Find("PostalExpansionCompat", "BeforeDropOff");
            var beforeLetter = Find("PostalExpansionCompat", "BeforeLetterDelivery");
            var isSpecialMail = Find("PostalExpansionCompat", "IsSpecialMail");
            var ignoreDeadline = Find("MissionPatches", "IgnoreDeadline");
            var onAuth = Find("PostalExpansionCompat", "OnAuthorityChanged");
            var onReplaced = Find("PostalExpansionCompat", "OnLeaderReplaced");
            var onCrew = Find("PostalExpansionCompat", "OnCrewRosterChanged");
            var resetPostal = Find("PostalExpansionCompat", "Reset");
            Assert(Calls(guestBoard, "IsLeaderInSameCrew") &&
                Calls(beforeDropOff, "get_PostalSessionActive") && Calls(beforeLetter, "get_PostalSessionActive") &&
                beforeDropOff.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_dropOffWait") &&
                beforeDropOff.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_closedNotice") &&
                resetPostal.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastCrewRosterGuestBoard") &&
                Calls(isSpecialMail, "IsUnclassifiedPostalMailPrefab") && Calls(isSpecialMail, "TryDescribe") &&
                Calls(ignoreDeadline, "IsSpecialMail") &&
                Calls(onAuth, "RefreshBoardForCurrentRole") && Calls(onReplaced, "RefreshBoardForCurrentRole") &&
                Calls(onCrew, "RefreshBoardForCurrentRole") &&
                WithNested(asm.MainModule.Types.Single(t => t.Name == "CoopBehaviour")).SelectMany(t => t.Methods)
                    .Any(m => m.HasBody && Calls(m, "OnCrewRosterChanged")),
                "foreign-crew bubble members keep their own Postal board, authority/crew changes refresh the open board, drop-offs back off refusals until exit/reset, and broken reflection shields mail prefabs");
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
                Calls(board, "IsSpecialMail") &&
                Calls(board, "TryBuildOwnBoardPage") && Calls(board, "UpdateBoardPageMeta") &&
                Calls(board, "ApplyOwnBoardPage") && Calls(board, "RefreshGuestBoard") &&
                Calls(Find("MissionPatches", "SyncPersonalMissionButtons"), quietBoard.Name) &&
                !Calls(quietBoard, "DisplayMissions") && !Calls(quietBoard, "ResetPage") &&
                projection.Body.Instructions[Index(projection, "RefreshOpenPortBoard") - 2].OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1,
                "the passive branch shares the quiet in-place renderer; only a personal receipt can use native redraw and close matching offer details");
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
            const System.Reflection.BindingFlags anyInstance = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var entryType = asm.GetType("SailwindCoop.Net.MissionEntry", true);
            var reqType = asm.GetType("SailwindCoop.Net.CanonicalMissionAcceptRequest", true);
            var trackerType = asm.GetType("SailwindCoop.Sync.CanonicalMissionAccepts`1", true).MakeGenericType(typeof(object));
            object MakeEntry(byte postalKind, string letterId = "")
            {
                object e = System.Activator.CreateInstance(entryType);
                entryType.GetField("OriginPort", anyInstance).SetValue(e, 0);
                entryType.GetField("DestinationPort", anyInstance).SetValue(e, 31);
                entryType.GetField("GoodPrefabIndex", anyInstance).SetValue(e, 221);
                entryType.GetField("GoodCount", anyInstance).SetValue(e, 1);
                entryType.GetField("PostalKind", anyInstance).SetValue(e, postalKind);
                entryType.GetField("PostalLetterId", anyInstance).SetValue(e, letterId);
                return e;
            }
            var sameRoute = trackerType.GetMethod("SameRoute", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            object plainMail = MakeEntry(0), expressMail = MakeEntry(5), letterA = MakeEntry(3, "a"), letterB = MakeEntry(3, "b");
            Assert((bool)sameRoute.Invoke(null, new[] { plainMail, MakeEntry(0) }) &&
                !(bool)sameRoute.Invoke(null, new[] { plainMail, expressMail }) &&
                !(bool)sameRoute.Invoke(null, new[] { plainMail, letterA }) &&
                !(bool)sameRoute.Invoke(null, new[] { letterA, letterB }),
                "shared prefab 221 mail routes keep ordinary mail distinct from special mail and distinct letters");
            object tracker = System.Activator.CreateInstance(trackerType);
            object req = System.Activator.CreateInstance(reqType);
            reqType.GetField("RequestId", anyInstance).SetValue(req, System.Guid.NewGuid());
            reqType.GetField("Offer", anyInstance).SetValue(req, plainMail);
            var journal = System.Array.CreateInstance(entryType, 1);
            journal.SetValue(expressMail, 0);
            var start = trackerType.GetMethod("StartOrRetry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(tracker, new object[] { req, new object(), journal, 1f });
            Assert(start.ToString() == "Ready" &&
                !(bool)trackerType.GetMethod("Tracks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    .Invoke(tracker, new object[] { expressMail }),
                "active special mail on the same route does not block ordinary mail canonical accept or collide with Tracks()");
            var postalType = asm.GetType("SailwindCoop.Sync.PostalExpansionCompat", true);
            const System.Reflection.BindingFlags hiddenStatic = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var lastGuest = postalType.GetField("_lastCrewRosterGuestBoard", hiddenStatic);
            lastGuest.SetValue(null, true);
            postalType.GetMethod("Reset", hiddenStatic).Invoke(null, null);
            Assert(lastGuest.GetValue(null) == null, "Reset clears cached GuestBoard crew-roster state across sessions");
            postalType.GetMethod("OnCrewRosterChanged", hiddenStatic).Invoke(null, null);
            Assert(lastGuest.GetValue(null) == null, "OnCrewRosterChanged does not poison cached GuestBoard state during bootstrap (!PlayingCoop)");
        });
    }
}
