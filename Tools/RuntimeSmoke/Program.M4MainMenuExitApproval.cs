using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyMainMenuExitApproval()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var main = plugin.MainModule;
        var coopCode = main.GetType("SailwindCoop.Runtime.CoopBehaviour");
        var menu = main.GetType("SailwindCoop.Runtime.GameMenuUI");
        MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);

        var capture = Find(coopCode, "CaptureMainMenuExitScope");
        foreach (string field in new[] { "GetActiveScene", "get_handle", "get_CurrentSlot", "get_ClientProfileRevision",
            "get_LocalProfileGuid", "get_JoinTicket", "get_SessionId", "get_AssignedNetId", "get_State", "get_Host" })
            Assert(Calls(capture, field), "actual scene/session approval must record " + field);
        Assert(capture.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentSlot" && f.DeclaringType.Name == "SaveSlots"),
            "actual approval must bind native save slot");
        Assert(Calls(Find(menu, "OpenMainMenuExitPrompt"), "CaptureMainMenuExitApproval") &&
            Calls(Find(menu, "ConfirmMainMenuExit"), "TryReturnToMainMenu") &&
            Calls(Find(coopCode, "ReturnToTitleFromHostCopy"), "CaptureMainMenuExitApproval"),
            "native prompting carries its frozen approval, and F8's immediate action also takes an exact approval");
        var tryReturn = Find(coopCode, "TryReturnToMainMenu");
        Assert(CallIndex(tryReturn, "IsCurrentMainMenuExitApproval") >= 0 &&
            CallIndex(tryReturn, "IsCurrentMainMenuExitApproval") < CallIndex(tryReturn, "StartCoroutine"),
            "stale confirmation must not enqueue a leave");
        var exit = Iterator(coopCode, "ReturnToMainMenu");
        int validate = CallIndex(exit, "CanContinueApprovedMainMenuExit");
        Assert(validate >= 0 && new[] { "SaveLocalWorldForMainMenu", "TrySaveAndStopForMainMenu",
            "TryPreserveClassicGuestProfile", "LeaveWorld" }.All(name => CallIndex(exit, name) > validate),
            "after yielding, a stale approval must not initiate any save or leave path");
        var native = Iterator(coopCode, "SaveLocalWorldForMainMenu");
        Assert(CallIndex(native, "CanContinueApprovedMainMenuExit") >= 0 &&
            CallIndex(native, "CanContinueApprovedMainMenuExit") < CallIndex(native, "BeginOwnSaveHold") &&
            CallIndex(native, "BeginOwnSaveHold") < CallIndex(native, "StartMenuWorldSave"),
            "nested save enumerator rechecks before acquiring native control or starting a write");
        var gate = Find(coopCode, "CanContinueApprovedMainMenuExit");
        var reject = Find(coopCode, "RejectMainMenuExitApproval");
        var stoppedApproval = Find(coopCode, "IsCurrentMainMenuExitApproval");
        Assert(Calls(stoppedApproval, "get_RetainsHostedWorld") && Calls(stoppedApproval, "Matches") &&
            CallIndex(stoppedApproval, "MatchesReleasedOwner") > CallIndex(stoppedApproval, "get_RetainsHostedWorld") &&
            stoppedApproval.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_ownerJoin") &&
            !Calls(Find(coopCode, "TrySaveOwnerForMenu"), "ForgetOwnerJoin") &&
            Calls(Find(coopCode, "TeardownSession"), "ForgetOwnerJoin") &&
            CallIndex(gate, "LeaveFailedEmbeddedWorld") > CallIndex(gate, "IsCurrentMainMenuExitApproval") &&
            !Calls(reject, "LeaveFailedEmbeddedWorld"),
            "only a matching stopped owner scene can force no-save unload; its routing marker stays until real teardown");
        Assert(Calls(gate, "IsCurrentMainMenuExitApproval") && Calls(gate, "MainMenuExitBlocked") &&
            Calls(gate, "RejectMainMenuExitApproval") && !Calls(reject, "AbortLeaveWorld") &&
            !Calls(reject, "Cancel") && !Calls(reject, "ReturnToSolo"),
            "stale approval failure belongs to the prompt, not replacement session teardown");
        Assert(Calls(native, "CanWriteMainMenuNativeSave") &&
            native.DeclaringType.Methods.Any(m => m.HasBody && Calls(m, "EndOwnSaveHold")) &&
            Calls(native, "RejectMainMenuExitApproval"), "the old save continuation cannot restore a replacement's hold");
        var save = main.Types.Single(t => t.Name == "SavePatches");
        var write = Find(save, "WriteWorld");
        int durableGuard = CallIndex(write, "EnsureWriteAllowed");
        Assert(durableGuard >= 0 && durableGuard < CallIndex(write, "StripDynamicClonesFromSaveContainer") &&
            durableGuard < CallIndex(write, "WriteWorld"),
            "the exact native save iterator guards its approval before any save hooks or disk writes");
        Assert(Find(save, "FinishSave").Body.Instructions.Count(i => i.Operand is MethodReference call &&
            call.Name == "OwnsSlotRecovery") == 2, "stale save finalization cannot mark or clear another world slot recovery");
        var finish = Find(save, "FinishSave");
        var begin = Find(save, "BeginSaveStep");
        Assert(Calls(Find(save, "BindSaveIterator"), "Bind") && Calls(begin, "OwnsSlotRecovery") &&
            Calls(begin, "Start") && CallIndex(finish, "Retire") >= 0 &&
            CallIndex(finish, "Retire") < CallIndex(finish, "SetValue") &&
            !Calls(finish, "GetValue"),
            "only the retired exact iterator supplies the manager whose native busy can be released");

        var embedded = main.GetType("SailwindCoop.Runtime.EmbeddedHostController");
        var embeddedStop = Find(embedded, "TrySaveAndStopForMainMenu");
        var failure = Find(coopCode, "HandleEmbeddedMenuFailure");
        var recovery = Find(coopCode, "LeaveFailedEmbeddedWorld");
        var borrowedExit = Find(coopCode, "LeaveTerminatedBorrowedWorld");
        Assert(Calls(exit, "HandleEmbeddedMenuFailure") && Calls(failure, "get_RecoveryRequired") &&
            Calls(failure, "LeaveFailedEmbeddedWorld") && Calls(failure, "get_RetainsHostedWorld") && Calls(failure, "AbortLeaveWorld") &&
            Calls(Find(coopCode, "Update"), "LeaveFailedEmbeddedWorld") &&
            Calls(recovery, "LeaveTerminatedBorrowedWorld") && Calls(borrowedExit, "CommitBoundMainMenuDeparture") && Calls(borrowedExit, "TeardownSession") &&
            !Calls(borrowedExit, "AbortLeaveWorld") && !Calls(borrowedExit, "StartMenuWorldSave") &&
            Calls(Find(embedded, "TickRealtime"), "StopFailedHost"),
            "terminal recovery must leave the borrowed scene without another save, including between frames");
        var stopTransaction = Find(embedded, "TryRunMenuStop");
        var writeStop = embedded.NestedTypes.SelectMany(t => t.Methods).Concat(embedded.Methods)
            .Single(m => m.Name.StartsWith("<TrySaveAndStopForMainMenu>g__WriteStop|", StringComparison.Ordinal));
        var releaseHost = embedded.NestedTypes.SelectMany(t => t.Methods).Concat(embedded.Methods)
            .Single(m => m.Name.StartsWith("<TrySaveAndStopForMainMenu>g__ReleaseHost|", StringComparison.Ordinal));
        int flush = CallIndex(writeStop, "FlushNetworkForCheckpoint");
        int drain = CallIndex(writeStop, "TrySaveAndDrainEmbeddedForMenu");
        Assert(Calls(embeddedStop, "TryRunMenuStop") && flush >= 0 && drain > flush &&
            Calls(releaseHost, "StopNow") && !Calls(Find(embedded, "StopNow"), "PollNetworkOnce") &&
            Calls(Find(embedded, "FlushNetworkForCheckpoint"), "PollNetworkOnce") &&
            Calls(stopTransaction, "TryBeginMenuStopScope") && Calls(stopTransaction, "EndMenuStopScope") &&
            Calls(stopTransaction, "TryPrepare") && Calls(stopTransaction, "RequiresRecovery"),
            "the ordinary stop samples only within the common preparation, recovery and release transaction");
        Assert(Calls(Find(embedded, "BuildLanHostInfo"), "get_PreparingStop") &&
            Calls(Find(embedded, "BuildLanHostInfo"), "get_IsDraining") &&
            !Calls(Find(embedded, "EndMenuStopScope"), "SetSessionLocked"),
            "a temporary stop withdraws discovery without changing the prior operator lock");
        var finalSample = Find(embedded, "FlushNetworkForCheckpoint");
        int direct = CallIndex(finalSample, "ApplyDirectEmbeddedClientFlush");
        var sampleIl = finalSample.Body.Instructions.ToList();
        var apply = direct < 0 ? null : sampleIl[direct].Operand as MethodReference;
        Assert(CallIndex(finalSample, "get_SessionId") >= 0 &&
            CallIndex(finalSample, "get_SessionId") < CallIndex(finalSample, "TryCaptureEmbeddedOwnerCheckpoint") &&
            CallIndex(finalSample, "TryCaptureEmbeddedOwnerCheckpoint") < direct &&
            apply?.Parameters.Count == 5 && apply.Parameters[3].ParameterType.FullName == "System.UInt64" &&
            apply.Parameters[4].ParameterType.FullName == "SailwindCoop.WorldServer.EmbeddedWallDeckRetention[]" &&
            direct + 1 < sampleIl.Count && sampleIl[direct + 1].OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
            !Calls(finalSample, "FlushToServerNow") && !Calls(finalSample, "GetEmbeddedClientFlushCounters"),
            "the exact captured state and bound session require a successful direct result, not a resubmitted UDP packet or any heartbeat");
        var move = exit.Body.Instructions.ToList();
        int commitFence = move.FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
            i.Operand is FieldReference field && field.Name == "_mainMenuExitCommitted");
        Assert(commitFence > CallIndex(exit, "TrySaveAndStopForMainMenu") &&
            commitFence < CallIndex(exit, "LeaveWorld") &&
            Find(coopCode, "Update").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_mainMenuExitCommitted"),
            "the client poll fence is activated synchronously after approved Embedded stop and before the next coroutine");
        var leave = Iterator(coopCode, "LeaveWorld");
        int busy = CallIndex(leave, "HostSaveBusy"), departure = CallIndex(leave, "CommitBoundMainMenuDeparture");
        int stillOurs = CallIndex(leave, "CanContinueApprovedMainMenuExit");
        Assert(busy >= 0 && stillOurs > busy && departure > stillOurs && CallIndex(leave, "PrepareToLeaveWorld") > departure,
            "after waiting for saves, revalidate before changing reconnect, Steam targets or unloading a world");
        var holdFailedTitle = Find(coopCode, "HoldFailedEmbeddedTitle");
        var departureFailed = leave.Body.Instructions.Select(i => i.Operand as MethodReference)
            .First(c => c?.Name.StartsWith("<LeaveWorld>g__DepartureFailed|", StringComparison.Ordinal) == true).Resolve();
        var titleFenceFields = holdFailedTitle.Body.Instructions.Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld)
            .Select(i => ((FieldReference)i.Operand).Name).ToArray();
        Assert(leave.Body.Instructions.Count(i => i.Operand is MethodReference called &&
            called.FullName == departureFailed.FullName) == 4,
            "all failed departure branches use the closed-scene boundary rather than resuming Solo");
        var deferredTitle = Iterator(coopCode, "FinishDeferredEmbeddedTitle");
        var joinFlow = Find(coopCode, "TickJoinFlow");
        Assert(Calls(departureFailed, "OwnsMainMenuExit") && Calls(departureFailed, "get_JoinTicket") &&
            Calls(departureFailed, "get_RetainsHostedWorld") && Calls(departureFailed, "HoldFailedEmbeddedTitle") &&
            Calls(joinFlow, "TryReloadStoppedEmbeddedTitle") && Calls(joinFlow, "HoldFailedEmbeddedTitle") &&
            CallIndex(deferredTitle, "WaitForFreshNativeTitle") >= 0 &&
            CallIndex(deferredTitle, "IsExpectedStoppedEmbeddedTitle") > CallIndex(deferredTitle, "WaitForFreshNativeTitle") &&
            CallIndex(deferredTitle, "FinishStoppedEmbeddedTitle") > CallIndex(deferredTitle, "IsExpectedStoppedEmbeddedTitle") &&
            CallIndex(leave, "FinishStoppedEmbeddedTitle") > CallIndex(leave, "WaitForFreshNativeTitle") &&
            titleFenceFields.Contains("_discardDedicatedWorldOnLoadEnd") && titleFenceFields.Contains("_mainMenuExitCommitted") &&
            !Calls(holdFailedTitle, "AbortLeaveWorld") && !Calls(holdFailedTitle, "ReturnToSolo"),
            "a failed title load of a stopped Embedded owner keeps the borrowed save and poll fences");

        WithRuntimeAssembly(assembly =>
        {
            Type Runtime(string s) => assembly.GetType("SailwindCoop.Runtime." + s, true);
            object StandIn(Type t) => FormatterServices.GetUninitializedObject(t);
            var approval = Runtime("MainMenuExitApproval");
            var mode = Runtime("MainMenuExitMode");
            var session = Runtime("DedicatedClientSession");
            var stage = Runtime("DedicatedClientState");
            var controller = Runtime("EmbeddedHostController");
            var host = assembly.GetType("SailwindCoop.WorldServer.WorldServerHost", true);
            var classic = assembly.GetType("SailwindCoop.Net.CoopNet", true);
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var make = approval.GetConstructors(hidden).Single();
            var matches = approval.GetMethod("Matches", hidden);
            object[] source = { Enum.Parse(mode, "EmbeddedHost"), 300, 6, 1, 21, "profile-1", 19,
                StandIn(session), 70L, 108UL, 9u, Enum.Parse(stage, "Playing"), StandIn(controller), StandIn(host), null };
            object Create(object[] args) => make.Invoke(args);
            var confirmed = Create(source);
            bool Matches(object value, bool stopped = false) => (bool)matches.Invoke(confirmed, new[] { value, stopped });

            Assert(Matches(Create(source)) && !Matches(null), "a distinct snapshot must match exactly the original approval");
            object[] stoppedScope = (object[])source.Clone();
            stoppedScope[13] = null;
            Assert(!Matches(Create(stoppedScope)) && Matches(Create(stoppedScope), stopped: true) &&
                !Matches(Create(source), stopped: true),
                "only approved Embedded stop can lose the exact host during departure");
            stoppedScope[8] = 71L;
            Assert(!Matches(Create(stoppedScope), stopped: true),
                "same controller and stopped host cannot authorize leaving a replacement client attempt");

            var ownerLink = Runtime("EmbeddedHostController").GetNestedType("PrivateQaOwnerLink", BindingFlags.NonPublic);
            if (ownerLink != null)
            {
                object originalLink = StandIn(ownerLink);
                var published = (object[])source.Clone();
                published[13] = originalLink;
                var approvedOwner = Create(published);
                var retired = approval.GetMethod("MatchesReleasedOwner", hidden);
                bool Released(object[] values, object link) =>
                    (bool)retired.Invoke(approvedOwner, new[] { Create(values), link });
                var lost = (object[])published.Clone();
                lost[9] = 0UL; lost[10] = 0u; lost[11] = Enum.Parse(stage, "Idle");
                Assert(Released(published, originalLink) && Released(lost, originalLink) &&
                    !(bool)matches.Invoke(approvedOwner, new object[] { Create(lost), false }),
                    "loss of only the stopped owner's physical peer allows departure, never an active save");
                lost[11] = Enum.Parse(stage, "Failed");
                Assert(Released(lost, originalLink), "a fully detached failed client may leave that exact scene");
                for (int i = 1; i <= 8; ++i)
                {
                    var switched = (object[])lost.Clone();
                    switched[i] = i switch
                    {
                        1 or 2 or 3 or 4 or 6 => (int)switched[i] + 1,
                        5 => "different-profile",
                        7 => StandIn(session),
                        8 => 71L,
                        _ => throw new InvalidOperationException(),
                    };
                    Assert(!Released(switched, originalLink), "a stopped owner cannot leave a replacement scene, profile or attempt");
                }
                lost[10] = 10u;
                Assert(!Released(lost, originalLink), "a partial actor detach is not a released route");
                lost[10] = 0u;
                Assert(!Released(lost, StandIn(ownerLink)), "same slot and ticket do not make a different owner link current");
            }

            var trackerType = assembly.GetType("SailwindCoop.Sync.NativeSaveBusyOwners", true);
            var tracker = Activator.CreateInstance(trackerType, nonPublic: true);
            void Bind(object iterator, object manager) => trackerType.GetMethod("Bind", hidden)
                .Invoke(tracker, new[] { iterator, manager });
            bool Start(object iterator) => (bool)trackerType.GetMethod("Start", hidden)
                .Invoke(tracker, new[] { iterator });
            object Retire(object iterator) => trackerType.GetMethod("Retire", hidden)
                .Invoke(tracker, new[] { iterator });

            var reusedManager = new object();
            var unrelatedManager = new object();
            var old = new object();
            var delayed = new object();
            var replacementSave = new object();
            var unrelatedSave = new object();
            Bind(old, reusedManager);
            Bind(delayed, reusedManager);
            Assert(Start(old), "old save initially owns its native manager");
            Bind(replacementSave, reusedManager);
            Bind(unrelatedSave, unrelatedManager);
            Assert(Start(replacementSave) && Start(unrelatedSave), "two distinct managers own independent saves");
            Assert(!Start(old) && !Start(delayed) && Retire(old) == null && Retire(delayed) == null,
                "old completion and delayed first step cannot release or overwrite newer same-manager busy");
            Assert(ReferenceEquals(Retire(replacementSave), reusedManager) && !Start(delayed) &&
                !Start(replacementSave) && Retire(old) == null &&
                ReferenceEquals(Retire(unrelatedSave), unrelatedManager),
                "only each manager's exact iterator retires it; an older iterator stays retired even after the newer one finishes");

            // No host or socket is needed to exercise callback re-entry: a forced
            // Stop/Dispose must wait for the active menu writer to relinquish its scope.
            var ownerController = (IDisposable)Activator.CreateInstance(controller);
            var beginStop = controller.GetMethod("TryBeginMenuStopScope", hidden);
            var endStop = controller.GetMethod("EndMenuStopScope", hidden);
            bool Begin() => (bool)beginStop.Invoke(ownerController, null);
            bool StillOwned() => (bool)controller.GetProperty("MenuStopStillOwned", hidden).GetValue(ownerController);
            void ForceStop() => controller.GetMethod("Stop").Invoke(ownerController, null);
            Assert(Begin() && StillOwned() && !Begin(), "only one menu exit may own a stop");
            ForceStop();
            Assert(!StillOwned() && !Begin(), "reentrant Stop revokes consent without starting another writer");
            endStop.Invoke(ownerController, null);
            Assert(Begin(), "a completed Stop does not dispose the controller");
            ownerController.Dispose();
            ForceStop();
            Assert(!StillOwned() && !Begin(), "a second Stop cannot replace a pending Dispose");
            endStop.Invoke(ownerController, null);
            ownerController.Dispose();
            ForceStop();
            Assert(!Begin(), "Dispose remains terminal across duplicate Quit/Destroy callbacks");
            VerifySharedEmbeddedMenuStop(assembly);
            VerifyRetiredNativeMenuIteratorCallbacks(assembly);

            var stillCurrent = Create(source);
            var menuTicket = assembly.GetType("SailwindCoop.Sync.SavePatches+MenuWorldSave", true);
            var issue = menuTicket.GetConstructors(hidden).Single();
            var ensure = menuTicket.GetMethod("EnsureWriteAllowed", hidden);
            var ticket = issue.Invoke(new object[] { 6, (Func<bool>)(() => Matches(stillCurrent)) });
            ensure.Invoke(ticket, new object[] { 6 });
            object[] changedScene = (object[])source.Clone();
            changedScene[1] = 301; // slot and profile remain the same
            stillCurrent = Create(changedScene);
            bool refused = false;
            try { ensure.Invoke(ticket, new object[] { 6 }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { refused = true; }
            var ownsRecovery = menuTicket.GetMethod("OwnsSlotRecovery", hidden);
            Assert(refused && !(bool)ownsRecovery.Invoke(ticket, new object[] { 6 }),
                "a replaced scene on the same numeric slot refuses both native write and stale recovery changes");

            var pause = Runtime("GameMenuPause");
            const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
            var holdFlag = pause.GetField("_savingOwnWorld", privateStatic);
            var holdOwner = pause.GetField("_ownSaveHoldOwner", privateStatic);
            var release = pause.GetMethod("ReleaseOwnSaveHold", privateStatic);
            var priorFlag = holdFlag.GetValue(null);
            var priorOwner = holdOwner.GetValue(null);
            try
            {
                var replacement = Create(changedScene);
                holdFlag.SetValue(null, true);
                holdOwner.SetValue(null, replacement);
                Assert(!(bool)release.Invoke(null, new[] { confirmed }) &&
                    (bool)holdFlag.GetValue(null) && ReferenceEquals(replacement, holdOwner.GetValue(null)),
                    "an old coroutine cannot release the replacement menu hold");
                Assert((bool)release.Invoke(null, new[] { replacement }) &&
                    !(bool)holdFlag.GetValue(null) && holdOwner.GetValue(null) == null,
                    "the exact hold owner can release its own movement hold once");
            }
            finally
            {
                holdFlag.SetValue(null, priorFlag);
                holdOwner.SetValue(null, priorOwner);
            }

            object[] alternatives = { Enum.Parse(mode, "DedicatedGuest"), 301, 5, 2, 22, "profile-2", 20,
                StandIn(session), 71L, 109UL, 10u, Enum.Parse(stage, "Failed"), StandIn(controller), StandIn(host), StandIn(classic) };
            for (int i = 0; i < alternatives.Length; ++i)
            {
                object[] changed = (object[])source.Clone();
                changed[i] = alternatives[i];
                Assert(!Matches(Create(changed)), "same-looking prompt cannot transfer its approval when " +
                    make.GetParameters()[i].Name + " changes");
            }
        });
    }
    private static void VerifyRetiredNativeMenuIteratorCallbacks(Assembly assembly)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
        var save = assembly.GetType("SailwindCoop.Sync.SavePatches", true);
        var menuTicket = save.GetNestedType("MenuWorldSave", BindingFlags.NonPublic);
        var issue = menuTicket.GetConstructors(members).Single();
        var bind = save.GetMethod("BindSaveIterator", statics);
        var begin = save.GetMethod("BeginSaveStep", statics);
        var finish = save.GetMethod("FinishSave", statics);
        var next = save.GetField("_nextMenuWorldSave", statics);
        var recovery = (System.Collections.Generic.HashSet<int>)save.GetField("FailedSlots", statics).GetValue(null);
        var cargoCheckpointIterator = save.GetField("_cargoCheckpointIterator", statics);
        var saveSlots = Type.GetType("SaveSlots, Assembly-CSharp", true);
        int slot = (int)saveSlots.GetField("currentSlot", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        var nativeManager = Type.GetType("SaveLoadManager, Assembly-CSharp", true);
        var manager = FormatterServices.GetUninitializedObject(nativeManager);
        var originalPending = next.GetValue(null);
        var originalCargo = cargoCheckpointIterator.GetValue(null);
        bool originalFailed = recovery.Contains(slot);
        var failureField = menuTicket.GetField("Failure", members);
        var finishedField = menuTicket.GetField("Finished", members);

        try
        {
            void Drive(bool cancelBeforeFirst)
            {
                bool allowed = !cancelBeforeFirst;
                object ticket = issue.Invoke(new object[] { slot, (Func<bool>)(() => allowed) });
                var iterator = new[] { "managed stand-in, never calls Unity" }.GetEnumerator();
                next.SetValue(null, ticket);
                bind.Invoke(null, new object[] { manager, iterator });

                object[] FirstStep() => new object[] { iterator, true, null };
                var step = FirstStep();
                bool mayRun = (bool)begin.Invoke(null, step);
                Assert(mayRun == !cancelBeforeFirst, "the real save prefix must refuse the cancelled first step");
                if (!mayRun) Assert(!(bool)step[1], "the cancelled step must not report another yield");
                var end = new object[] { iterator, false, null, step[2] };
                Assert(finish.Invoke(null, end) == null && (bool)finishedField.GetValue(ticket),
                    "the actual finalizer retires the exact first completion");
                string failure = (string)failureField.GetValue(ticket);
                Assert(string.IsNullOrEmpty(failure) == !cancelBeforeFirst, "the first terminal result is recorded exactly");

                // Turn the old authorization back on to show it is the closed
                // native iterator, not just the transient scope, that is refused.
                allowed = true;
                recovery.Add(slot); // stand-in for a replacement world's recovery marker
                step = FirstStep();
                Assert(!(bool)begin.Invoke(null, step) && !(bool)step[1],
                    "late duplicate of the actual native iterator never falls through as ordinary SaveGame");
                end = new object[] { iterator, false, new InvalidOperationException("stale callback"), step[2] };
                Assert(finish.Invoke(null, end) == null && (bool)finishedField.GetValue(ticket) &&
                    (string)failureField.GetValue(ticket) == failure && recovery.Contains(slot),
                    "duplicate finalization cannot replace the original result or touch replacement slot recovery");
            }

            Drive(cancelBeforeFirst: true);
            Drive(cancelBeforeFirst: false);

            // Bind two ordinary native iterators on the actual same manager.
            // A delayed cargo iterator must clear only its own strong marker.
            var oldCargo = new[] { "old cargo" }.GetEnumerator();
            var newCargo = new[] { "replacement cargo" }.GetEnumerator();
            bind.Invoke(null, new object[] { manager, oldCargo });
            bind.Invoke(null, new object[] { manager, newCargo });
            var accepted = new object[] { newCargo, true, null };
            Assert((bool)begin.Invoke(null, accepted), "replacement cargo iterator owns the reused manager");
            void RetryOldCargo()
            {
                var oldStep = new object[] { oldCargo, true, null };
                Assert(!(bool)begin.Invoke(null, oldStep) && !(bool)oldStep[1],
                    "superseded ordinary cargo cannot enter native MoveNext");
                var oldEnd = new object[] { oldCargo, false, new InvalidOperationException("stale cargo callback"), oldStep[2] };
                Assert(finish.Invoke(null, oldEnd) == null && recovery.Contains(slot),
                    "stale cargo finalization cannot touch replacement slot recovery");
            }
            cargoCheckpointIterator.SetValue(null, oldCargo);
            RetryOldCargo();
            Assert(cargoCheckpointIterator.GetValue(null) == null,
                "a retired exact cargo checkpoint releases its own strong reference");
            cargoCheckpointIterator.SetValue(null, newCargo);
            RetryOldCargo();
            Assert(ReferenceEquals(cargoCheckpointIterator.GetValue(null), newCargo),
                "a retired cargo callback cannot clear the replacement checkpoint reference");
            Assert(finish.Invoke(null, new object[] { newCargo, false, null, accepted[2] }) == null,
                "the ordinary replacement still completes its own save");
        }
        finally
        {
            next.SetValue(null, originalPending);
            cargoCheckpointIterator.SetValue(null, originalCargo);
            if (originalFailed) recovery.Add(slot);
            else recovery.Remove(slot);
        }
    }

}
