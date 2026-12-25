using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunNativeTitleMenuTests()
    {
        Test("Settings Quit Game template resolves the native root and only exact known paths", VerifySettingsQuitTemplate);
        Test("title click opens the native Co-op page and keeps F8 independent", VerifyNativeTitleEntryWiring);
        Test("Return to Main Menu is opt-in and directly above native Quit", VerifyOptionalReturnToMenuRow);
        Test("Main menu exit waits for confirmed saves and protects borrowed slots", VerifySafeReturnToMenuRouting);
        Test("Main menu exit approval cannot transfer to another scene, profile or session", VerifyMainMenuExitApproval);
        Test("An exact authoritative server drain owns only the current published borrowed scene", VerifyDedicatedServerDrainDeparture);
        Test("Solo, retained WorldServer guests and Embedded owners use distinct exit authorities", VerifyWorldServerExitModes);
        Test("WorldServer departure uses the server character and preserves local profile files", VerifyWorldServerExitAuthorityWiring);
        Test("Archived mod callbacks and native autosave cannot capture a failed or detached WorldServer scene", VerifyBorrowedProfileCallbacks);
        Test("A failed borrowed reload never exposes Solo until the exact fresh native title is confirmed", VerifyDiscardedGuestTitleHandoff);
        Test("Disconnected profile switches keep their lease on failure and never copy the borrowed character", VerifyClientProfileSelection);
        Test("Incomplete archived native capture cannot replace a persisted character or backup", VerifyIncompleteClassicProfileCapture);
        Test("Confirmed Reset Start archives owned files, or rolls back and never rotates identity", VerifyClassicSlotReset);
        Test("Both audio menus report only a ready noise filter and use the worker mic defaults", VerifyVoiceMenuDefaults);
        Test("Main menu exit reloads a different initialized native menu", VerifyTitleReloadReadiness);
        Test("Native boot clears manual and transient flags without using a Continue distance sentinel", VerifyNativeBootTransients);
        Test("3D Co-op menu visuals, native sliders/checkboxes, night light, cycle arrows and side panel", VerifyNative3DMenuPolishAndSidePanel);
    }

    private static void VerifyOptionalReturnToMenuRow()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var bridge = assembly.MainModule.GetType("SailwindCoop.Api.ReturnToTitleIntegration");
        var enable = bridge?.Methods.SingleOrDefault(m => m.Name == "Enable");
        Assert(enable != null && bridge.IsPublic && enable.IsPublic && enable.IsStatic &&
            enable.Parameters.Count == 0 && enable.ReturnType.MetadataType == MetadataType.Boolean,
            "Standalone add-on must find the stable opt-in bridge");
        Assert(!bridge.Methods.Any(m => m.Name == ".cctor"), "the bridge must start disabled");

        var menu = assembly.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        var rows = menu.Methods.Single(m => m.Name == "RefreshPausePage").Body.Instructions.ToList();
        string[] labels = rows.Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand)
            .Where(s => s == "Resume" || s == "Co-op" || s == "Settings" ||
                s == "Return to Main Menu" || s == "Quit Game").ToArray();
        Assert(labels.SequenceEqual(new[] { "Resume", "Co-op", "Settings", "Return to Main Menu", "Quit Game" }) &&
            (int)menu.Fields.Single(f => f.Name == "PauseRows").Constant >= 6,
            "hosts must retain every action, with Return directly above Quit");
        int gate = rows.FindIndex(i => i.Operand is MethodReference m && m.Name == "get_Enabled" &&
            m.DeclaringType == bridge);
        int row = rows.FindIndex(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Return to Main Menu");
        int quit = rows.FindIndex(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Quit Game");
        Assert(gate >= 0 && row > gate && quit > row &&
            rows.Skip(gate + 1).Take(row - gate - 1).Any(i => i.OpCode.FlowControl == FlowControl.Cond_Branch &&
                i.Operand is Instruction target && rows.IndexOf(target) > row && rows.IndexOf(target) <= quit),
            "without the add-on only the new row is skipped");
        Assert(Calls(menu.Methods.Single(m => m.Name == "RefreshMainMenuExitPrompt"), "get_ReturningToMainMenu") &&
            Calls(menu.Methods.Single(m => m.Name == "ConfirmMainMenuExit"), "TryReturnToMainMenu"),
            "the native prompt confirms the selected action and suppresses input while leaving");
    }

    private static void VerifySafeReturnToMenuRouting()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = assembly.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var route = coop.Methods.Single(m => m.Name == "get_CurrentMainMenuExitMode");
        Assert(Calls(route, "get_IsBubbleHosting") && Calls(route, "get_HasDedicatedSceneOrTransition") &&
            !Calls(route, "get_IsBubbleLeader") && !Calls(route, "get_ViewerIsAdmin"),
            "remote admins / physics leaders are guests, not embedded hosts");

        var exit = Iterator(coop, "ReturnToMainMenu");
        int leave = CallIndex(exit, "LeaveWorld");
        foreach (string save in new[] { "SaveLocalWorldForMainMenu", "TrySaveAndStopForMainMenu", "TrySaveOwnerForMenu" })
            Assert(CallIndex(exit, save) >= 0 && CallIndex(exit, save) < leave, save + " must precede scene teardown");
        Assert(Calls(coop.Methods.Single(m => m.Name == "MainMenuExitBlocked"), "HostSaveBusy") &&
            !Calls(exit, "SaveGame"), "in-progress saves are refused and guests do not enter vanilla SaveGame");
        var leaveWorld = Iterator(coop, "LeaveWorld");
        Assert(CallIndex(leaveWorld, "HostSaveBusy") >= 0 &&
            CallIndex(leaveWorld, "HostSaveBusy") < CallIndex(leaveWorld, "PrepareToLeaveWorld"),
            "the save fence must be before session teardown");
        var prep = coop.Methods.Single(m => m.Name == "PrepareToLeaveWorld");
        Assert(Calls(prep, "RestoreDedicatedSlotState"), "Dedicated borrowed slots must be restored");

        var patches = assembly.MainModule.Types.Single(t => t.Name == "SavePatches");
        var saveWrite = patches.Methods.Single(m => m.Name == "WriteWorld");
        int atomicWrite = CallIndex(saveWrite, "WriteWorld");
        int marked = saveWrite.Body.Instructions.ToList().FindIndex(i => i.OpCode == OpCodes.Stfld &&
            i.Operand is FieldReference field && field.Name == "Written");
        Assert(atomicWrite >= 0 && marked > atomicWrite &&
            Calls(patches.Methods.Single(m => m.Name == "BindSaveIterator"), "Add") &&
            Calls(patches.Methods.Single(m => m.Name == "FinishSave"), "Remove") &&
            Calls(patches.Methods.Single(m => m.Name == "PreSaveGame"), "get_ReturningToMainMenu"),
            "only the exact atomic save iterator can authorize exit; no autosaves during exit");
        var nativeSave = Iterator(coop, "SaveLocalWorldForMainMenu");
        Assert(Calls(nativeSave, "get_MainMenuNativeSaveCommitted") &&
            Calls(coop.Methods.Single(m => m.Name == "Update"), "get_MainMenuNativeSaveCommitted"),
            "use the same save confirmation in the exit flow and to fence post-save Classic writes");
        var committed = coop.Methods.Single(m => m.Name == "get_MainMenuNativeSaveCommitted");
        foreach (string check in new[] { "Finished", "Written", "Failure", "Slot" })
            Assert(committed.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld &&
                i.Operand is FieldReference field && field.Name == check && field.DeclaringType.Name == "MenuWorldSave"),
                "native save completion must check " + check);
    }

    private static void VerifyWorldServerExitModes()
    {
        WithRuntimeAssembly(assembly =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var type = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            object coop = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            var mode = type.GetProperty("CurrentMainMenuExitMode", Hidden);
            string Current() => mode.GetValue(coop).ToString();
            Assert(Current() == "Solo", "a genuine Solo scene uses the native save path");
            foreach (string flag in new[] { "_inHostWorldCopy", "_sessionIsDedicated", "_loadedDedicatedWorldCopy",
                "_loadingDedicatedStagedWorld", "_dedicatedSlotSaved", "_discardDedicatedWorldOnLoadEnd" })
            {
                var field = type.GetField(flag, Hidden);
                field.SetValue(coop, true);
                Assert(Current() == "DedicatedGuest", flag + " must never authorize a Solo save or a local character capture");
                field.SetValue(coop, false);
                Assert(Current() == "Solo", "clearing the last borrowed flag retires its custody");
            }
            var owner = type.GetField("_ownerJoin", Hidden);
            var link = owner.FieldType.DeclaringType.GetNestedType("StandardOwnerLink", System.Reflection.BindingFlags.NonPublic) ??
                owner.FieldType.DeclaringType.GetNestedType("PrivateQaOwnerLink", System.Reflection.BindingFlags.NonPublic);
            if (link != null)
            {
                type.GetField("_inHostWorldCopy", Hidden).SetValue(coop, true);
                owner.SetValue(coop, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(link));
                Assert(Current() == "EmbeddedHost", "an owner retains the checked-stop authority on a borrowed scene");
                owner.SetValue(coop, null);
                Assert(Current() == "DedicatedGuest", "loss of the owner link cannot grant the Solo save authority");
            }
        });
    }

    private static void VerifyWorldServerExitAuthorityWiring()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = assembly.MainModule;
        var coop = module.Types.Single(t => t.Name == "CoopBehaviour");
        var session = module.Types.Single(t => t.Name == "DedicatedClientSession");
        MethodDefinition Find(string name) => coop.Methods.Single(m => m.Name == name);
        var reachable = coop.Methods.Concat(coop.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody).ToArray();
        Assert(!reachable.Any(m => m.Body.Instructions.Any(i => i.Operand is MethodReference c &&
            (c.DeclaringType == coop && c.Name == "set_Net" ||
             c.DeclaringType.Name == "CoopNet" && c.Name == ".ctor" && i.OpCode == OpCodes.Newobj))) &&
            !Calls(Find("StartHostSession"), "StartHost") && Calls(Find("StartClientSession"), "StartDedicatedClientSession"),
            "production cannot create a Classic route or admit a Classic host or guest");
        Assert(!reachable.Any(m => m.Body.Instructions.Any(i => i.Operand is MethodReference c &&
            c.DeclaringType.Name == "CoopProfile" && (c.Name == "SaveFromGame" || c.Name == "SaveCompleteFromGame"))) &&
            !Calls(Find("get_CurrentMainMenuExitMode"), "get_Net") &&
            Calls(Find("BeginWorldJoin"), "get_CurrentMainMenuExitMode") &&
            Calls(Find("ReturnToTitleFromHostCopy"), "TryReturnToMainMenu"),
            "neither departure nor switching worlds captures a server-owned character into a local file");
        var stop = session.Methods.Single(m => m.Name == "Stop");
        var stopCore = session.Methods.Single(m => m.Name == "StopCore");
        Assert(Calls(Find("OnApplicationQuit"), "Stop") && Calls(Find("TeardownSession"), "Stop") &&
            Calls(Find("TeardownSession"), "MarkHostWorldDisconnected") &&
            Calls(stop, "StopCore") && Calls(stopCore, "CaptureCharacterState") && Calls(stopCore, "Disconnect") &&
            Calls(Find("HandleDedicatedDisconnected"), "MarkHostWorldDisconnected") &&
            Calls(Find("get_ClientJoined"), "get_IsDedicatedPlaying") && !Calls(Find("TickJoinFlow"), "get_ClientJoined"),
            "canonical guest departure, disconnect and ready completion remain on the existing WorldServer route");
    }

    private static void VerifyBorrowedProfileCallbacks()
    {
        WithRuntimeAssembly(assembly =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var type = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = type.GetProperty("Instance");
            var playing = Type.GetType("GameState, Assembly-CSharp", true).GetField("playing", Statics);
            var loading = playing.DeclaringType.GetField("currentlyLoading", Statics);
            object old = active.GetValue(null), wasPlaying = playing.GetValue(null), wasLoading = loading.GetValue(null);
            var owner = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            var allowed = type.GetProperty("CanUseSoloWorldFiles", Hidden);
            var profile = assembly.GetType("SailwindCoop.Sync.CoopProfile", true);
            var save = profile.GetMethod("SaveFromGame", Statics);
            var patches = assembly.GetType("SailwindCoop.Sync.SavePatches", true);
            var guest = patches.GetMethod("GuestConnected", Statics);
            var preSave = patches.GetMethod("PreSaveGame", Statics);
            var route = type.GetProperty("Dedicated");
            var session = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(route.PropertyType);
            var state = route.PropertyType.GetProperty("State");
            try
            {
                active.SetValue(null, owner); playing.SetValue(null, true); loading.SetValue(null, false);
                Assert((bool)allowed.GetValue(owner) && !(bool)guest.Invoke(null, null), "genuine Solo still owns its vanilla slot");
                state.SetValue(session, Enum.Parse(state.PropertyType, "Failed"));
                route.SetValue(owner, session);
                var retained = type.GetField("_inHostWorldCopy", Hidden);
                retained.SetValue(owner, true);
                void Protected(string stage) => Assert(!(bool)allowed.GetValue(owner) && (bool)guest.Invoke(null, null) &&
                    !(bool)save.Invoke(null, null) && !(bool)preSave.Invoke(null, null),
                    stage + ": both the real native prefix and public legacy mod callback must refuse local capture");
                Protected("failed join");
                route.SetValue(owner, null);
                Protected("disconnected scene with all route data released");
                retained.SetValue(owner, false);
                var staged = type.GetField("_loadingDedicatedStagedWorld", Hidden);
                staged.SetValue(owner, true);
                Protected("replacement guest staging before Playing");
                staged.SetValue(owner, false);
                Assert((bool)allowed.GetValue(owner) && !(bool)guest.Invoke(null, null), "a real new Solo scene is not suppressed");
                active.SetValue(null, null);
                Assert(!(bool)save.Invoke(null, null), "an old callback after complete plugin teardown cannot prove Solo ownership");
            }
            finally
            {
                active.SetValue(null, old); playing.SetValue(null, wasPlaying); loading.SetValue(null, wasLoading);
            }
        });
    }

    private static void VerifyDiscardedGuestTitleHandoff()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var root = module.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var tick = root.Methods.Single(m => m.Name == "TickJoinFlow");
        bool StartsVerifier = tick.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldftn)
            .Select(i => (i.Operand as MethodReference)?.Resolve()).Any(m => m?.HasBody == true && Calls(m, "FinishDeferredBorrowedTitle"));
        Assert(!Calls(tick, "ReloadGameScenes") && Calls(tick, "BeginBorrowedTitleReturn") &&
            Calls(tick, "TryRunBorrowedTitleReload") && StartsVerifier,
            "ordinary failed/cancelled guest cleanup must not clear ownership and call an unguarded native reload");
        var pre = module.MainModule.Types.Single(t => t.Name == "SavePatches").Methods.Single(m => m.Name == "PreSaveGame");
        Assert(CallIndex(pre, "get_BorrowedTitleHoldsSaves") >= 0 &&
            CallIndex(pre, "get_BorrowedTitleHoldsSaves") < CallIndex(pre, "PrepareEmbeddedBubbleWorldForVanillaSave"),
            "an uncertain title return blocks even an older owner handle from taking the native save path");
        var leave = Iterator(root, "LeaveWorld");
        Assert(CallIndex(leave, "BeginBorrowedTitleReturn") >= 0 && CallIndex(leave, "BeginBorrowedTitleReturn") < CallIndex(leave, "PrepareToLeaveWorld") &&
            Calls(leave, "TryRunBorrowedTitleReload") && CallIndex(leave, "FinishBorrowedTitle") > CallIndex(leave, "WaitForFreshNativeTitle"),
            "manual server guest departure pins that same fence before teardown and until a new title");

        WithRuntimeAssembly(assembly => WithPluginLog(assembly, new List<string>(), () =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var type = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = type.GetProperty("Instance");
            var playing = Type.GetType("GameState, Assembly-CSharp", true).GetField("playing", Statics);
            var loading = playing.DeclaringType.GetField("currentlyLoading", Statics);
            object old = active.GetValue(null), wasPlaying = playing.GetValue(null), wasLoading = loading.GetValue(null);
            var rootInstance = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            var allowed = type.GetProperty("CanUseSoloWorldFiles", Hidden);
            var save = assembly.GetType("SailwindCoop.Sync.CoopProfile", true).GetMethod("SaveFromGame", Statics);
            var preSave = assembly.GetType("SailwindCoop.Sync.SavePatches", true).GetMethod("PreSaveGame", Statics);
            var begin = type.GetMethod("BeginBorrowedTitleReturn", Hidden);
            var run = type.GetMethod("TryRunBorrowedTitleReload", Hidden);
            var finish = type.GetMethod("FinishBorrowedTitle", Hidden);
            var pending = type.GetField("_discardDedicatedWorldOnLoadEnd", Hidden);
            var note = type.GetProperty("LastNotice", Statics);
            object oldNote = note.GetValue(null);
            void Blocked() => Assert((bool)pending.GetValue(rootInstance) && !(bool)allowed.GetValue(rootInstance) &&
                !(bool)preSave.Invoke(null, null) && !(bool)save.Invoke(null, null),
                "native autosave and an old mod callback must not write the borrowed world or character");
            try
            {
                active.SetValue(null, rootInstance); playing.SetValue(null, true); loading.SetValue(null, false);
                pending.SetValue(rootInstance, true);
                object first = begin.Invoke(rootInstance, null);
                int calls = 0;
                var fail = new Action(() => { calls++; throw new InvalidOperationException("injected native reset failure"); });
                Assert(!(bool)run.Invoke(rootInstance, new object[] { first, fail }) && calls == 1 && (bool)playing.GetValue(null),
                    "a real reload callback failed before the former world stopped playing");
                Blocked(); Blocked();
                finish.Invoke(rootInstance, new[] { first });
                Blocked(); // completion after a failed reload cannot release even its own old token
                object next = begin.Invoke(rootInstance, null);
                var accepted = new Action(() => { calls++; });
                Assert(!(bool)run.Invoke(rootInstance, new object[] { first, accepted }) && calls == 1,
                    "an earlier attempt cannot start reloading the replacement scene");
                Assert((bool)run.Invoke(rootInstance, new object[] { next, accepted }) && calls == 2,
                    "accepting a reload request is not yet a new title");
                finish.Invoke(rootInstance, new[] { first });
                Blocked(); Blocked();
                playing.SetValue(null, false);
                finish.Invoke(rootInstance, new[] { next }); // actual caller waits for a new ready native title
                Assert(!(bool)allowed.GetValue(rootInstance), "the title itself is not a Solo world");
                playing.SetValue(null, true);
                Assert((bool)allowed.GetValue(rootInstance) && (bool)preSave.Invoke(null, null),
                    "a genuinely new Solo game regains the native save path");
            }
            finally
            {
                active.SetValue(null, old); playing.SetValue(null, wasPlaying); loading.SetValue(null, wasLoading);
                note.SetValue(null, oldNote);
            }
        }));
    }

    private static void VerifyClientProfileSelection()
    {
        foreach (int action in new[] { -1, 1, 0 }) // previous, next, New Client
        {
            string dir = Path.Combine(Path.GetTempPath(), "sailwind-profile-switch-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            LocalInstanceSlot.Lease lease = null;
            try
            {
                const int owner = 2;
                Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(dir, owner, out lease, out _), "lease owning slot");
                var original = lease;
                string path = Path.Combine(dir, LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", owner));
                File.WriteAllBytes(path, new byte[] { 10 });
                File.WriteAllBytes(path + ".bak", new byte[] { 7 });
                var events = new List<string>();
                bool refuse = true;
                void Flush()
                {
                    Assert(ReferenceEquals(lease, original) && lease.HasLock && lease.Slot == owner,
                        "the old slot's avatar flush must run under its original lease");
                    events.Add("flush");
                }
                bool Select(out int slot, out string error)
                {
                    events.Add("select");
                    if (refuse) { slot = -1; error = "target is occupied"; return false; }
                    if (action == 0)
                        return LocalInstanceSlot.TrySwitchToFreshSlotInDirectory(dir, dir, dir, 5, ref lease,
                            out slot, out _, out error);
                    return LocalInstanceSlot.TryCycleSlotInDirectory(dir, action, 5, ref lease, out slot, out error);
                }
                bool Change(bool canManage) => ClientProfileSelection.TryChangeSelection(canManage, Flush, Select, out _, out _);
                bool Unchanged() => File.ReadAllBytes(path).SequenceEqual(new byte[] { 10 }) &&
                    File.ReadAllBytes(path + ".bak").SequenceEqual(new byte[] { 7 });
                Assert(!Change(false) && events.Count == 0 && Unchanged(), "busy selection does not touch the slot");
                Assert(!Change(true) && ReferenceEquals(lease, original) && lease.HasLock && Unchanged() &&
                    events.SequenceEqual(new[] { "flush", "select" }), "a refused switch does not invalidate the current identity");
                refuse = false;
                Assert(Change(true) && lease.Slot != owner && Unchanged() &&
                    events.SequenceEqual(new[] { "flush", "select", "flush", "select" }) && !File.Exists(Path.Combine(dir,
                    LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", lease.Slot))),
                    "a fresh or existing slot never imports a stale server character");
            }
            finally
            {
                lease?.Dispose();
                foreach (string file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
            }
        }

        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = assembly.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var ui = assembly.MainModule.Types.Single(t => t.Name == "CoopMenuUI");
        MethodDefinition Find(string name) => coop.Methods.Single(m => m.Name == name);
        var change = Find("TryChangeClientProfile");
        Assert(CallIndex(change, "TryChangeSelection") >= 0 &&
            CallIndex(change, "ApplyActiveClientSlotChanged") > CallIndex(change, "TryChangeSelection") &&
            Calls(change, "FlushPending"), "slot binding is changed only after the selected slot is committed");
        foreach (string handler in new[] { "TryCycleClientProfile", "TrySwitchToNewClientProfile" })
            Assert(ui.Methods.Any(m => m.HasBody && Calls(m, handler)) && Calls(Find(handler), "TryChangeClientProfile"),
                "both F8 handlers use the same local selection coordinator: " + handler);
    }

    private static void VerifyIncompleteClassicProfileCapture()
    {
        WithRuntimeAssembly(assembly =>
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var profile = assembly.GetType("SailwindCoop.Sync.CoopProfile", throwOnError: true);
            var captureBelt = profile.GetMethod("CapturePersonalBelt", Hidden);
            var validateBelt = profile.GetMethod("ValidateBeltRecord", Hidden);
            var persist = profile.GetMethod("WriteCapturedProfile", Hidden);
            var inject = profile.GetMethod("InjectPersonalBelt", Hidden);
            var captureType = persist.GetParameters()[2].ParameterType;
            var containerType = captureType.GetGenericArguments()[0];
            var itemType = validateBelt.GetParameters()[0].ParameterType;
            var itemListType = typeof(List<>).MakeGenericType(itemType);
            object Item(int id, int slot)
            {
                object p = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(itemType);
                itemType.GetField("prefabIndex").SetValue(p, 162);
                itemType.GetField("inventorySlot").SetValue(p, slot);
                itemType.GetField("instanceId").SetValue(p, id);
                return p;
            }
            object Container(int gold, params object[] belt)
            {
                object c = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(containerType);
                containerType.GetField("playerCurrency").SetValue(c, new[] { gold, 0, 0, 0 });
                if (belt != null)
                {
                    var items = (System.Collections.IList)Activator.CreateInstance(itemListType);
                    foreach (var p in belt) items.Add(p);
                    containerType.GetField("savedPrefabs").SetValue(c, items);
                }
                return c;
            }
            string path = Path.Combine(Path.GetTempPath(), "coop-strict-capture-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                void Save(Func<object> capture)
                {
                    var body = System.Linq.Expressions.Expression.Convert(
                        System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(capture)), containerType);
                    var callback = System.Linq.Expressions.Expression.Lambda(captureType, body).Compile();
                    persist.Invoke(null, new object[] { path, false, callback });
                }

                Save(() => Container(10, Item(7, 0)));
                Save(() => Container(75, Item(42, 2)));
                byte[] original = File.ReadAllBytes(path);
                byte[] backup = File.ReadAllBytes(path + ".bak");
                bool TryStrictSave(Action capture)
                {
                    try { Save(() => { capture(); return Container(0); }); return true; }
                    catch (System.Reflection.TargetInvocationException e) when (IsCaptureError(e)) { return false; }
                }

                foreach (Action failure in new Action[]
                {
                    () => captureBelt.Invoke(null, new object[] { null }),  // no native belt loaded
                    () => captureBelt.Invoke(null, new object[] { Array.CreateInstance(captureBelt.GetParameters()[0].ParameterType.GetElementType(), 4) }),
                    () => validateBelt.Invoke(null, new object[] { null, 2, 162, new HashSet<int>() }),  // occupied slot without prepared data
                    () => validateBelt.Invoke(null, new[] { Item(42, 1), (object)2, 162, new HashSet<int>() }), // bad slot
                    () => validateBelt.Invoke(null, new[] { Item(42, 2), (object)2, 162, new HashSet<int> { 42 } }) // duplicate
                })
                {
                    Assert(!TryStrictSave(failure),
                        "incomplete archived capture must refuse the write");
                    Assert(File.ReadAllBytes(path).SequenceEqual(original) && File.ReadAllBytes(path + ".bak").SequenceEqual(backup),
                        "primary with an equipped item and independent backup must not rotate on capture failure");
                }

                // A legacy auto-save callback can still update the wallet when belt data is unavailable.
                Save(() => Container(76, null));
                object persisted;
                using (var stream = File.OpenRead(path))
                    persisted = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                var beltRows = (System.Collections.IList)containerType.GetField("savedPrefabs").GetValue(persisted);
                Assert(beltRows.Count == 1 && (int)itemType.GetField("inventorySlot").GetValue(beltRows[0]) == 2 &&
                    ((int[])containerType.GetField("playerCurrency").GetValue(persisted))[0] == 76,
                    "best effort may save the wallet but must retain the previously confirmed equipped item");

                Save(() => Container(76)); // a genuinely empty belt is a valid archived save
                using (var stream = File.OpenRead(path))
                    persisted = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                Assert(((System.Collections.IList)containerType.GetField("savedPrefabs").GetValue(persisted)).Count == 0,
                    "an intentionally emptied belt must not resurrect old items");

                object transferred = Item(17, 2);
                // The old max+1000 allocation would overflow here and turn a restored item into an invalid belt row.
                Assert((int)inject.Invoke(null, new[] { Container(0, transferred), Container(0, Item(int.MaxValue, -1), Item(1, -1)) }) == 1 &&
                    (int)itemType.GetField("instanceId").GetValue(transferred) == 2, "belt import must allocate a free positive id");

                using var cecil = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var profileType = cecil.MainModule.Types.Single(t => t.Name == "CoopProfile");
                var strictCore = profileType.Methods.Single(m => m.Name == "SaveFromGameCore");
                Assert(Calls(strictCore, "WithActiveLease"), "a numeric slot without the acquired lease must not save");
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".bak");
            }
        });

        bool IsCaptureError(Exception error)
        {
            while (error is System.Reflection.TargetInvocationException) error = error.InnerException;
            return error is InvalidDataException;
        }
    }

    private static void VerifyClassicSlotReset()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sailwind-profile-reset-" + Guid.NewGuid().ToString("N"));
        string cfg = Path.Combine(dir, "cfg"), save = Path.Combine(dir, "save"), locks = Path.Combine(dir, "leases");
        Directory.CreateDirectory(cfg);
        Directory.CreateDirectory(save);
        LocalInstanceSlot.Lease lease = null;
        try
        {
            const int slot = 2;
            Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(locks, slot, out lease, out _), "lease the selected profile");
            string profile = Path.Combine(save, "coop_profile.2.dat");
            string backup = profile + ".bak";
            string cart = profile + ".lan-cart.key";
            string classic = Path.Combine(cfg, "player-identity.2.txt");
            string ded = Path.Combine(cfg, "coop_identity.2.key");
            string solo = Path.Combine(save, "slot2.save");
            string otherProfile = Path.Combine(save, "coop_profile.12.dat");
            var owned = new[] { profile, backup, cart, classic, ded };
            foreach (string file in owned.Concat(new[] { solo, otherProfile })) File.WriteAllText(file, Path.GetFileName(file));
            string otherEmpty = Path.Combine(cfg, ".coop-reset-unrelated-empty");
            Directory.CreateDirectory(otherEmpty);
            var attempted = new HashSet<string>();
            int moved = 0;
            void FailAtIdentity(string from, string to)
            {
                if (from == classic) throw new IOException("injected final identity lock");
                if (!from.Contains(".coop-reset-")) attempted.Add(Path.GetDirectoryName(to));
                File.Move(from, to);
                moved++;
            }
            Assert(!SlotCharacterReset.TryArchive(lease, cfg, save, out int archived, out bool blocked, out string error, FailAtIdentity) &&
                archived == 0 && !blocked && moved >= 2 && error.Contains("injected final identity lock") &&
                owned.All(p => File.ReadAllText(p) == Path.GetFileName(p)) && !SlotCharacterReset.HasPendingMarker(lease.LockPath),
                "late failure must restore both identities, progress and independent backups, without claiming reset");
            Assert(attempted.Count == 2 && attempted.All(p => !Directory.Exists(p)) && Directory.Exists(otherEmpty),
                "complete rollback removes its own empty directories in both roots, not another empty archive");

            string unrelatedNote = null;
            void FailWithUnrelatedContents(string from, string to)
            {
                if (from == classic)
                {
                    unrelatedNote = Path.Combine(Path.GetDirectoryName(to), "unrelated.txt");
                    File.WriteAllText(unrelatedNote, "leave me");
                    throw new IOException("injected failure with unrelated contents");
                }
                File.Move(from, to);
            }
            Assert(!SlotCharacterReset.TryArchive(lease, cfg, save, out archived, out blocked, out error, FailWithUnrelatedContents) &&
                !blocked && archived == 0 && unrelatedNote != null && File.ReadAllText(unrelatedNote) == "leave me" &&
                owned.All(p => File.ReadAllText(p) == Path.GetFileName(p)),
                "nonempty cleanup must leave unrelated bytes and must not turn a completed rollback into a failed one");

            Assert(SlotCharacterReset.TryArchive(lease, cfg, save, out archived, out blocked, out error) &&
                archived == owned.Length && !blocked && owned.All(p => !File.Exists(p)),
                "confirmed reset must remove exactly the owned artifacts from active lookup: " + error);
            foreach (string file in owned)
            {
                string archivedPath = Directory.EnumerateDirectories(Path.GetDirectoryName(file), ".coop-reset-*")
                    .Select(root => Path.Combine(root, Path.GetFileName(file))).Single(File.Exists);
                Assert(File.ReadAllText(archivedPath) == Path.GetFileName(file), "archived original bytes must be recoverable");
            }
            Assert(File.Exists(solo) && File.Exists(otherProfile), "never touch the vanilla world or a neighboring slot");

            foreach (string file in owned) File.WriteAllText(file, "second");
            var displaced = new Dictionary<string, string>();
            void FailAndStallRollback(string from, string to)
            {
                if (from == classic || to == cart)
                    throw new IOException("injected unrecoverable move");
                if (!from.Contains(".coop-reset-")) displaced.Add(from, to);
                File.Move(from, to);
            }
            Assert(!SlotCharacterReset.TryArchive(lease, cfg, save, out archived, out blocked, out error, FailAndStallRollback) &&
                archived == 0 && blocked && SlotCharacterReset.HasPendingMarker(lease.LockPath),
                "an uncompleted rollback must leave a durable slot fence");
            Assert(File.ReadAllText(classic) == "second" && File.ReadAllText(ded) == "second" &&
                Directory.Exists(Path.GetDirectoryName(displaced[ded])) &&
                new[] { profile, backup, cart }.All(original =>
                    !File.Exists(original) && File.ReadAllText(displaced[original]) == "second"),
                "partial rollback must leave both its archived data and its empty archive directory for recovery");
            lease.Dispose();
            Assert(!LocalInstanceSlot.TryAcquireSpecificInDirectory(locks, slot, out var reopened, out string conflict) &&
                reopened == null && conflict.Contains("unfinished"), "a second process cannot create a new identity in a partly reset slot");
            Assert(LocalInstanceSlot.TryAcquireSpecificInDirectory(locks, slot + 1, out var unrelated, out _),
                "interrupted reset must not block other slots");
            unrelated.Dispose();

            using var cecil = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var coop = cecil.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var ui = cecil.MainModule.Types.Single(t => t.Name == "CoopMenuUI");
            var reset = coop.Methods.Single(m => m.Name == "TryResetCurrentClientProfile");
            var instructions = reset.Body.Instructions.ToList();
            int attempt = CallIndex(reset, "TryResetActiveSlotCharacterFiles");
            int apply = CallIndex(reset, "ApplyActiveClientSlotChanged");
            Assert(attempt >= 0 && apply > attempt && instructions.Skip(attempt + 1).Take(apply - attempt - 1)
                .Any(i => i.OpCode == OpCodes.Ret) && ui.Methods.Any(m => m.HasBody && Calls(m, "TryResetCurrentClientProfile")),
                "failed Confirm Reset UI may never reach the identity/profile reload");
        }
        finally
        {
            lease?.Dispose();
            // The test owns this unique temp directory; never point cleanup at game saves.
            string resolved = Path.GetFullPath(dir);
            if (string.Equals(Directory.GetParent(resolved).FullName, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase) && (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(resolved, recursive: true);
        }
    }

    private static void VerifyVoiceMenuDefaults()
    {
        Assert(CoopSettingsLogic.FormatNoiseFilter(true, false) == "ON (Gate)" &&
               CoopSettingsLogic.FormatNoiseFilter(true, true) == "ON (RNNoise)" &&
               CoopSettingsLogic.FormatNoiseFilter(false, true) == "OFF", "report the available filter, not an assumed native one");
        var mics = new[] { "Desk", "Headset" };
        Assert(CoopSettingsLogic.NextInputDevice(mics, "", 1) == "Desk" && CoopSettingsLogic.NextInputDevice(mics, "Headset", 1) == "" &&
               CoopSettingsLogic.NextInputDevice(mics, "", -1) == "Headset" && CoopSettingsLogic.NextInputDevice(mics, "Unplugged", 1) == "Desk" &&
               CoopSettingsLogic.NextInputDevice(null, "Desk", 1) == "", "both menus walk through the default and every microphone");
        Assert(CoopSettingsLogic.FormatLevel(0.5f) == "[||||||||||..........]" && CoopSettingsLogic.FormatLevel(float.NaN).Length == 22 &&
               CoopSettingsLogic.FormatLevel(9f).IndexOf('.') < 0, "the microphone level keeps its width");
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var settings = assembly.MainModule.Types.Single(t => t.Name == "GameCoopSettingsUI");
        var destroy = settings.Methods.Single(m => m.Name == "Destroy").Body.Instructions;
        Assert(Calls(settings.Methods.Single(m => m.Name == "ClosePage"), "SetMicTest") &&
            Calls(settings.Methods.Single(m => m.Name == "SelectTab"), "SetMicTest"), "the microphone test ends with its page");
        foreach (var name in new[] { "_voiceNoiseBtn", "_voiceNoiseText", "_voiceDeviceBtn", "_voiceRows" })
            Assert(destroy.Any(i => i.OpCode == OpCodes.Stfld && i.Previous.OpCode == OpCodes.Ldnull &&
                i.Operand is FieldReference field && field.Name == name), "release native noise row on teardown: " + name);
        var overlay = assembly.MainModule.Types.Single(t => t.Name == "CoopMenuUI");
        Assert(settings.Methods.Any(m => m.HasBody && Calls(m, "FormatNoiseFilter")) &&
               overlay.Methods.Any(m => m.HasBody && Calls(m, "FormatNoiseFilter")), "both menus must share the filter label");
        foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            Assert(SailwindCoop.Voice.VoiceWorker.EffectiveMicGain(invalid) == 1.5f, "invalid mic gains use the same default");
        Assert(SailwindCoop.Voice.VoiceWorker.EffectiveMicGain(1.0f) == 1.0f &&
            SailwindCoop.Voice.VoiceWorker.EffectiveMicGain(0f) == 0.1f &&
            SailwindCoop.Voice.VoiceWorker.EffectiveMicGain(5.0f) == 4f, "retain valid custom gain and existing limits");
    }

    private static void VerifyTitleReloadReadiness()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = assembly.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var reload = coop.Methods.Single(m => m.Name == "ReloadGameScenes");
        var reset = reload.Body.Instructions.ToList();
        int loadScene = CallIndex(reload, "LoadScene");
        foreach (string fieldName in new[] { "readyToSave", "activeSlotsCount" })
        {
            int index = reset.FindIndex(i => i.OpCode == OpCodes.Stsfld &&
                i.Operand is FieldReference field && field.Name == fieldName);
            Assert(index >= 0 && index < loadScene, fieldName + " must be reset before initializing the new title scene");
        }
        var boot = coop.Methods.Single(m => m.Name == "ResetNativeBootSceneState");
        Assert(CallIndex(reload, "add_sceneLoaded") >= 0 && CallIndex(reload, "add_sceneLoaded") < loadScene &&
            Calls(boot, "get_buildIndex") && Calls(boot, "remove_sceneLoaded"),
            "wait until the old ocean is unloaded, then reset only on the native boot scene");
        Assert(boot.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference field &&
            field.Name == "rigidbodySafetyMonitors") && Calls(boot, "RemoveAll") && !Calls(boot, "Clear"),
            "drop destroyed native monitors without removing live objects");
        void CheckBootReset(string owner, string name, OpCode value)
        {
            var store = boot.Body.Instructions.Single(i => i.OpCode == OpCodes.Stsfld &&
                i.Operand is FieldReference field && field.DeclaringType.Name == owner && field.Name == name);
            Assert(store.Previous.OpCode == value &&
                (value != OpCodes.Ldc_R4 || Equals(store.Previous.Operand, 0f)),
                "clear the previous voyage before New Game: " + name);
        }
        CheckBootReset("GameState", "day", OpCodes.Ldc_I4_0);
        CheckBootReset("GameState", "playerKnownPrices", OpCodes.Ldnull);
        CheckBootReset("GameState", "modData", OpCodes.Newobj);
        CheckBootReset("PlayerNeeds", "alcohol", OpCodes.Ldc_R4);
        CheckBootReset("WeatherStorms", "totemAttraction", OpCodes.Ldc_R4);
        foreach (string fieldName in new[] { "embarked", "timeSinceEmbark", "loadingCargoMode", "islands" })
            Assert(boot.Body.Instructions.Any(i => i.OpCode == OpCodes.Stsfld &&
                i.Operand is FieldReference field && field.Name == fieldName), "reset stale native " + fieldName);
        var exit = Iterator(coop, "LeaveWorld");
        var wait = Iterator(coop, "WaitForFreshNativeTitle");
        int reloadCall = CallIndex(exit, "ReloadGameScenes");
        int waitCall = CallIndex(exit, "WaitForFreshNativeTitle");
        int readyCall = CallIndex(wait, "IsNativeTitleReady");
        Assert(reloadCall >= 0 && reloadCall < waitCall && readyCall > 0 &&
            wait.Body.Instructions.Take(readyCall).Any(i =>
                i.Operand is FieldReference f && f.Name == "prior" &&
                (i.Next.OpCode == OpCodes.Beq || i.Next.OpCode == OpCodes.Beq_S || i.Next.OpCode == OpCodes.Ceq ||
                 i.Next.Operand is MethodReference comparison && comparison.Name == "ReferenceEquals")),
            "wait for a different StartMenu after the reload");
        var menu = assembly.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        var ready = menu.Methods.Single(m => m.Name == "IsNativeTitleReady");
        Assert(Calls(ready, "get_activeInHierarchy") && Calls(ready, "IsMenuAnimating"), "mere object existence is not title readiness");
    }

    private static void VerifyNativeBootTransients()
    {
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var nativeState = native.MainModule.GetType("GameState");
        string[] fields = { "hasReadManual", "droppedManual", "justStarted2", "rainIntensity", "playerGroundedDuration", "distanceToLand" };
        var nativeCtor = nativeState.Methods.Single(m => m.Name == ".cctor");
        Assert(fields.All(name => nativeState.Fields.Any(f => f.IsStatic && f.Name == name && f.RVA == 0)) &&
            !nativeCtor.Body.Instructions.Any(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f && fields.Contains(f.Name)),
            "cold boot relies on CLR zero values, not the native Continue distance sentinel");
        var load = native.MainModule.GetType("SaveLoadManager").Methods.Single(m => m.Name == "LoadGame" && m.Parameters.Count == 1);
        Assert(load.Body.Instructions.Any(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f && f.Name == "distanceToLand" &&
            i.Previous.OpCode == OpCodes.Ldc_R4 && Equals(i.Previous.Operand, 999999f)),
            "Continue sets a far-distance sentinel later; do not install it at initial boot");
        var loader = native.MainModule.GetType("LoadingScene");
        bool SwitchesScene(MethodDefinition m) => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference call &&
            call.DeclaringType.Name == "SceneManager" && call.Name.StartsWith("LoadScene", StringComparison.Ordinal));
        Assert(SwitchesScene(loader.Methods.Single(m => m.Name == "Start")) &&
            !loader.Methods.Any(m => (m.Name == "Awake" || m.Name == "OnEnable") && SwitchesScene(m)),
            "native LoadingScene.Start, not pre-sceneLoaded callbacks, creates the ocean");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var boot = coop.Methods.Single(m => m.Name == "ResetNativeBootSceneState");
        var transients = coop.Methods.Single(m => m.Name == "ResetNativeBootTransients");
        Assert(CallIndex(boot, "get_buildIndex") >= 0 &&
            CallIndex(boot, "get_buildIndex") < CallIndex(boot, "remove_sceneLoaded") &&
            CallIndex(boot, "remove_sceneLoaded") < CallIndex(boot, transients.Name) &&
            Calls(boot, transients.Name), "the one-shot native boot callback must own the transient reset");
        var prelude = boot.Body.Instructions.Take(CallIndex(boot, "remove_sceneLoaded"));
        Assert(prelude.Any(i => i.OpCode == OpCodes.Ldarg_1) &&
            prelude.Any(i => i.OpCode == OpCodes.Ret) &&
            prelude.Count(i => i.OpCode.FlowControl == FlowControl.Cond_Branch) >= 2 &&
            !transients.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "justGotOutOfBed"),
            "only a single-mode boot may clear state; no hard link to 1.0.4-only justGotOutOfBed");

        // Execute just the managed state writes using the real GameState for this fixture.
        // SceneManager and the Unity menu itself cannot run in this .NET test process.
        WithRuntimeAssembly(runtime =>
        {
            var game = System.Reflection.Assembly.Load("Assembly-CSharp").GetType("GameState", throwOnError: true);
            var method = runtime.GetType("SailwindCoop.Runtime.CoopBehaviour", throwOnError: true).GetMethod(transients.Name,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var fieldsToSet = fields.Concat(new[] { "justGotOutOfBed" })
                .Select(name => game.GetField(name))
                .Where(field => field != null).ToArray();
            Assert(fieldsToSet.Length == fields.Length + (nativeState.Fields.Any(f => f.Name == "justGotOutOfBed") ? 1 : 0),
                "use the requested native assembly's optional wake flag");
            object[] original = fieldsToSet.Select(field => field.GetValue(null)).ToArray();
            try
            {
                foreach (var field in fieldsToSet)
                    field.SetValue(null, field.FieldType == typeof(bool) ? (object)true : 4800f);
                method.Invoke(null, new object[0]);
                foreach (var field in fieldsToSet)
                    Assert(Equals(field.GetValue(null), field.FieldType == typeof(bool) ? (object)false : 0f),
                        "boot must not retain this previous-voyage field: " + field.Name);
            }
            finally
            {
                for (int i = 0; i < fieldsToSet.Length; i++) fieldsToSet[i].SetValue(null, original[i]);
            }
        });
    }

    private static MethodDefinition Iterator(TypeDefinition owner, string name) =>
        owner.NestedTypes.Single(t => t.Name.StartsWith("<" + name + ">d__", StringComparison.Ordinal))
            .Methods.Single(m => m.Name == "MoveNext");

    private static int CallIndex(MethodDefinition body, string name) =>
        body.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference call && call.Name == name);

    private static bool Calls(MethodDefinition body, string name) => CallIndex(body, name) >= 0;

    private sealed class QuitTemplate
    {
        internal bool InSettings = true;
        internal int NativeButtons = 1;
        internal bool HasLabel = true;
    }

    private static void VerifySettingsQuitTemplate()
    {
        const string nested = "_panel mid/button quit";
        const string direct = "button quit";
        var current = new QuitTemplate();
        var legacy = new QuitTemplate();
        var elsewhere = new QuitTemplate { InSettings = false };
        var malformed = new QuitTemplate { NativeButtons = 0 };
        var wholePanel = new QuitTemplate { NativeButtons = 3 };
        var noLabel = new QuitTemplate { HasLabel = false };
        var hierarchy = new Dictionary<string, QuitTemplate>
        {
            { nested, current }, { direct, legacy }, { "_panel right/button quit", new QuitTemplate() }
        };
        QuitTemplate Find(string path) => hierarchy.TryGetValue(path, out QuitTemplate button) ? button : null;
        bool IsUsable(QuitTemplate button) => button != null && button.InSettings && button.NativeButtons == 1 && button.HasLabel;

        var serialized = new QuitTemplate();
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(serialized,
                path => throw new InvalidOperationException("valid serialized root must not query names"), IsUsable), serialized),
            "the valid native reference survives a settings hierarchy change");
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(elsewhere, Find, IsUsable), current),
            "a confirmation-page reference cannot replace today's nested Quit Game button");
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(null, Find, IsUsable), current) &&
            ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(wholePanel, Find, IsUsable), current),
            "1.0.3 with no usable field finds the exact nested control, never copies a whole settings panel");
        hierarchy[nested] = malformed;
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(noLabel, Find, IsUsable), legacy),
            "a malformed modern control can fall back to the working legacy direct control");
        hierarchy.Remove(direct);
        Assert(NativeMenuTemplate.ResolveSettingsQuit(null, Find, IsUsable) == null,
            "unsupported layout keeps F8 instead of scanning for arbitrary alternative Quit buttons");
    }

    private static void VerifyNativeTitleEntryWiring()
    {
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var startMenu = native.MainModule.Types.Single(t => t.Name == "StartMenu");
        Assert(startMenu.Fields.Any(f => f.Name == "quitButtonInSettings" && !f.IsStatic &&
                   f.FieldType.FullName == "UnityEngine.GameObject"),
            "stock StartMenu serialized Quit Game root is not the expected object");

        var pointerUpdate = native.MainModule.Types.Single(t => t.Name == "MouseButtonPointer")
            .Methods.Single(m => m.Name == "LateUpdate");
        Assert(pointerUpdate.Body.Instructions.Any(i => i.OpCode == OpCodes.Callvirt &&
            i.Operand is MethodReference click && click.Name == "OnActivate" && click.DeclaringType.Name == "GoPointerButton" &&
            click.Parameters.Count == 0), "stock title pointer must dispatch clicks to the virtual button action");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coopButton = plugin.MainModule.Types.Single(t => t.Name == "CoopMenuButton");
        var activate = coopButton.Methods.Single(m => m.Name == "OnActivate");
        Assert(coopButton.BaseType.Name == "GoPointerButton" && activate.IsVirtual && !activate.IsNewSlot,
            "the Co-op control must receive the native title pointer's click");
        var menu = plugin.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        var wire = menu.Methods.Single(m => m.Name == "Build").Body.Instructions.ToList();
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
        bool Literal(MethodDefinition method, string text) =>
            method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == text);
        int resolve = wire.FindIndex(i => i.Operand is MethodReference call && call.Name == "ResolveSettingsQuitTemplate");
        int copy = wire.FindIndex(i => i.Operand is MethodReference call && call.Name == "Copy");
        int reject = wire.FindIndex(i => i.OpCode == OpCodes.Ret && i.Previous?.OpCode == OpCodes.Ldc_I4_0);
        Assert(resolve >= 0 && copy > reject && reject > resolve &&
            wire.Take(reject).Skip(resolve + 1).Any(i => i.OpCode.FlowControl == FlowControl.Cond_Branch &&
                i.Operand is Instruction target && wire.IndexOf(target) > reject && wire.IndexOf(target) < copy) &&
            Calls(menu.Methods.Single(m => m.Name == "BindMenu"), "Build") &&
            Calls(menu.Methods.Single(m => m.Name == "ResolveSettingsQuitTemplate"), "ResolveSettingsQuit"),
            "the production bind validates the template before cloning title controls");
        Assert(wire.Take(copy).Any(i => i.OpCode == OpCodes.Ldftn &&
                i.Operand is MethodReference callback && callback.Name == "OpenTitle") &&
            wire.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Co-op") &&
            Calls(menu.Methods.Single(m => m.Name == "Build"), "PlaceTitleEntry"),
            "the actual title entry is labeled Co-op and activates OpenTitle");
        var clone = menu.Methods.Single(m => m.Name == "Copy").Body.Instructions.ToList();
        int swap = clone.FindIndex(i => i.Operand is MethodReference call && call.Name == "Swap");
        int reparent = clone.FindIndex(i => i.Operand is MethodReference call && call.Name == "SetParent");
        Assert(swap >= 0 && reparent > swap && Calls(menu.Methods.Single(m => m.Name == "Swap"), "DestroyImmediate"),
            "clones replace the stock action under the inactive kit before exposing the new control");
        var openTitle = menu.Methods.Single(m => m.Name == "OpenTitle");
        Assert(Literal(openTitle, "DisableStartMenu") && Calls(openTitle, "ShowPage"),
            "clicking the title entry opens its page rather than toggling F8");
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var update = coop.Methods.Single(m => m.Name == "Update").Body.Instructions.ToList();
        int f8 = update.FindIndex(i => i.Operand is MethodReference call && call.Name == "Toggle" &&
            call.DeclaringType.Name == "CoopMenuUI");
        int tick = update.FindIndex(i => i.Operand is MethodReference call && call.Name == "Tick" &&
            call.DeclaringType.Name == "GameMenuUI");
        Assert(f8 >= 0 && tick > f8, "window hotkey must not depend on the title Co-op menu binding");
    }

    private static void VerifyNative3DMenuPolishAndSidePanel()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = assembly.MainModule;
        var menu = module.Types.Single(t => t.Name == "GameMenuUI");
        var settings = module.Types.Single(t => t.Name == "GameCoopSettingsUI");
        var button = module.Types.Single(t => t.Name == "CoopMenuButton");
        var visuals = module.Types.Single(t => t.Name == "GameMenuVisuals");

        Assert(button.Methods.Any(m => m.Name == "OnActivateHit" && m.IsVirtual && !m.IsNewSlot) &&
            button.Methods.Any(m => m.Name == "ExtraLateUpdate" && m.IsVirtual && !m.IsNewSlot),
            "CoopMenuButton must override OnActivateHit (sliders) and ExtraLateUpdate (hover-only red outline)");
        Assert(Calls(menu.Methods.Single(m => m.Name == "Apply"), "TypeByName") &&
            menu.Methods.Any(m => m.Name == "AfterUINightLightUpdate"),
            "GameMenuUI.Apply must hook native UINightLight.Update");
        Assert(Calls(menu.Methods.Single(m => m.Name == "Build"), "BuildSidePanel") &&
            Calls(menu.Methods.Single(m => m.Name == "Refresh"), "UpdateSidePanel") &&
            Calls(menu.Methods.Single(m => m.Name == "Destroy"), "DestroySidePanel") &&
            Calls(menu.Methods.Single(m => m.Name == "Forget"), "DestroySidePanel"),
            "GameMenuUI must build, refresh and clean up the native 2-panel side wing");
        bool callsStepCycle = menu.NestedTypes.SelectMany(t => t.Methods)
            .Any(m => m.HasBody && Calls(m, "StepRowCycle"));
        Assert(menu.Methods.Any(m => m.Name == "StepRowCycle") && callsStepCycle &&
            Calls(menu.Methods.Single(m => m.Name == "Show"), "UpdateStatusLine"),
            "GameMenuUI must wire cycle arrows and the dedicated status/hover line");

        var settingsResolve = settings.Methods.Single(m => m.Name == "ResolveTabMaterials");
        Assert(settingsResolve.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gm && gm.GenericArguments.Any(a => a.Name == "GPButtonSettingsCheckbo")) &&
            settingsResolve.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gm && gm.GenericArguments.Any(a => a.Name == "GPButtonSliderVolume")),
            "GameCoopSettingsUI must resolve native Sailwind checkbox and volume slider templates");
        Assert(Calls(settings.Methods.Single(m => m.Name == "SetAudioFromHit"), "EvaluateSliderHit") &&
            Calls(settings.Methods.Single(m => m.Name == "RefreshStepRows"), "FormatSliderBar") &&
            Calls(settings.Methods.Single(m => m.Name == "RefreshGeneral"), "RefreshCheckbox") &&
            Calls(settings.Methods.Single(m => m.Name == "RefreshAudio"), "RefreshCheckbox") &&
            settings.Methods.Single(m => m.Name == "Destroy").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_dividerMat"),
            "GameCoopSettingsUI must use native sliders, checkboxes and release divider materials");

        // Exercise pure math & HostPreviewSetup reverse-cycling directly.
        WithRuntimeAssembly(asm =>
        {
            const System.Reflection.BindingFlags stat = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            const System.Reflection.BindingFlags inst = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var visType = asm.GetType(visuals.FullName, true);
            var evalSlider = visType.GetMethod("EvaluateSliderHit", stat);
            var fmtBar = visType.GetMethod("FormatSliderBar", stat);
            var classify = visType.GetMethod("ClassifyStatusColor", stat);

            float left = (float)evalSlider.Invoke(null, new object[] { -0.5f, 0f, 1f, 0.05f });
            float mid = (float)evalSlider.Invoke(null, new object[] { 0f, 0f, 1f, 0.05f });
            float right = (float)evalSlider.Invoke(null, new object[] { 0.5f, 0f, 1f, 0.05f });
            float nan = (float)evalSlider.Invoke(null, new object[] { float.NaN, 0.2f, 3f, 0.1f });
            Assert(Math.Abs(left - 0f) < 0.001f && Math.Abs(mid - 0.5f) < 0.001f &&
                Math.Abs(right - 1f) < 0.001f && Math.Abs(nan - 0.2f) < 0.001f,
                "EvaluateSliderHit must clamp edges, center accurately, and guard NaN");

            string bar0 = (string)fmtBar.Invoke(null, new object[] { 0f, 0f, 1f, 10, '|', '.' });
            string bar50 = (string)fmtBar.Invoke(null, new object[] { 0.5f, 0f, 1f, 10, '|', '.' });
            string bar100 = (string)fmtBar.Invoke(null, new object[] { 1f, 0f, 1f, 10, '|', '.' });
            Assert(bar0 == ".........." && bar50 == "|||||....." && bar100 == "||||||||||",
                "FormatSliderBar must match filled/empty segments");

            object warnCol = visType.GetField("WarnInkColor", stat).GetValue(null);
            object goodCol = visType.GetField("GoodInkColor", stat).GetValue(null);
            object accentCol = visType.GetField("AccentInkColor", stat).GetValue(null);
            Assert(Equals(classify.Invoke(null, new object[] { "Connection error" }), warnCol) &&
                Equals(classify.Invoke(null, new object[] { "Server address copied" }), goodCol) &&
                Equals(classify.Invoke(null, new object[] { "Connecting..." }), accentCol),
                "ClassifyStatusColor must map error, success and info messages");

            var setupType = asm.GetType("SailwindCoop.Runtime.HostPreviewSetup", false);
            if (setupType != null)
            {
                var worldType = asm.GetType("SailwindCoop.WorldServer.EmbeddedOwnedWorldSummary", true);
                var worlds = Array.CreateInstance(worldType, 1);
                Guid id = Guid.NewGuid();
                worlds.SetValue(Activator.CreateInstance(worldType, inst, null,
                    new object[] { id, id.ToString("N"), "TestWorld", 1L, 1, 12f, true, false, true, "", "" }, null), 0);
                object setup = Activator.CreateInstance(setupType, inst, null, new object[] { worlds, null, 1, 7777 }, null);

                setupType.GetField("Passcode", inst).SetValue(setup, "abc");
                setupType.GetMethod("PrevWorld", inst).Invoke(setup, null);
                Assert((int)setupType.GetProperty("WorldIndex", inst).GetValue(setup) == 1 &&
                    (string)setupType.GetField("Passcode", inst).GetValue(setup) == "",
                    "PrevWorld wraps cleanly and clears passcode");
                setupType.GetMethod("PrevAccess", inst).Invoke(setup, null);
                Assert(setupType.GetProperty("Access", inst).GetValue(setup).Equals("Steam friends") &&
                    !(bool)setupType.GetField("Advertise", inst).GetValue(setup),
                    "PrevAccess steps backwards and clears LAN advertisement consent");
                setupType.GetMethod("PrevLimit", inst).Invoke(setup, null);
                Assert((int)setupType.GetField("Limit", inst).GetValue(setup) == 2, "PrevLimit steps 4 -> 2");
                setupType.GetMethod("PrevLimit", inst).Invoke(setup, null);
                Assert((int)setupType.GetField("Limit", inst).GetValue(setup) == 16, "PrevLimit wraps 2 -> 16");
            }
        });
    }
}
