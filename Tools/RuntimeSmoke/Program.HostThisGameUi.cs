using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    // These checks exercise the installed edition's compiled menu wiring, not a Unity scene.
    // The visibility truth table and exact stage messages also run the linked pure model.
    private static void RunHostThisGameUiTests()
    {
        const string label = "Host this game";
        const string prompt = "Your game will be saved and reloaded for co-op. Save and stop writes your progress back to this save; the old one is kept as a backup.";

        Test("HostThisGame T08 UI: visibility policy hides feature, title and co-op, in every slot", () =>
        {
            bool before = HostThisGameFlow.Offered;
            try
            {
                foreach (bool offered in new[] { false, true })
                foreach (bool playing in new[] { false, true })
                foreach (bool coop in new[] { false, true })
                for (int slot = -1; slot <= 7; ++slot)
                {
                    HostThisGameFlow.Offered = offered;
                    var conditions = new HostThisGameFlow.Conditions {
                        Playing = playing, Coop = coop, Slot = slot, Profile = true, CanSave = true, QuestCount = 0
                    };
                    // Native indices 0..5 are the player's slots 1..6. Index 6 belongs to co-op.
                    bool show = offered && playing && !coop && slot >= 0 && slot <= 5;
                    Assert(conditions.Visible == show, $"Wrong visibility: offered={offered}, playing={playing}, co-op={coop}, slot={slot}");
                    conditions.Bed = true;
                    Assert(conditions.Visible == show && !string.IsNullOrEmpty(conditions.Refusal),
                        "An otherwise visible solo game in bed must have a refusal rather than an actionable button");
                }
            }
            finally { HostThisGameFlow.Offered = before; }
        });

        void WithMenuIL(string title, Action<ModuleDefinition, TypeDefinition, TypeDefinition> body)
        {
            Test("HostThisGame T08 UI (compiled wiring): " + title, () =>
            {
                using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var module = plugin.MainModule;
                var window = module.GetType("SailwindCoop.Runtime.CoopMenuUI");
                var game = module.GetType("SailwindCoop.Runtime.GameMenuUI");
                Assert(window != null && game != null, "Both menu implementations must be compiled");
                body(module, window, game);
            });
        }

        WithMenuIL("version label stays immediately left of Teleport to boat without overlapping its button", (module, window, game) =>
        {
            float Constant(string name) => (float)game.Fields.Single(f => f.Name == name).Constant;
            float buttonX = Constant("TeleportFooterX"), buttonWidth = Constant("TeleportFooterWidth");
            float versionRight = Constant("VersionFooterRightX"), gap = Constant("VersionFooterGap");
            Assert(gap >= 0.02f && Math.Abs(versionRight + gap - (buttonX - buttonWidth / 2f)) < 0.001f &&
                   buttonX + buttonWidth / 2f <= 0.91f && versionRight > 0.3f,
                "the compact pair must fit on the right of centered Back, with version's right edge before Teleport's left edge");
            var layout = UiMethod(game, "LayoutVersionFooter");
            var show = UiMethod(game, "Show");
            Assert(UiCalls(show, layout.Name) && UiField(show, "_footerTeleport", Code.Ldfld) &&
                   UiCalls(layout, "set_anchor") &&
                   UiCalls(layout, "set_localPosition") && UiCalls(layout, "set_localScale"),
                "the actual menu refresh must right-anchor the text when Teleport is present and restore its normal position when absent");
        });

        WithMenuIL("both menu buttons are inside the shared visibility gate", (module, window, game) =>
        {
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var snapshot = UiMethod(window, "SnapshotHostPreview");
            var f8 = UiMethod(window, "DrawSessionOffline");
            var native = UiMethod(game, "JoinList");
            Assert(UiCalls(UiMethod(coop, "get_IsHostThisGameVisible"), "get_Visible") &&
                UiCalls(UiMethod(coop, "CanHostThisGame"), "ObserveSoloHost") &&
                UiCalls(UiMethod(coop, "CanHostThisGame"), "get_Refusal"),
                "Unity adapter must consume the tested visibility and refusal policy");
            Assert(UiCalls(snapshot, "get_IsHostThisGameVisible") && UiCalls(snapshot, "set_ViewHostThisGameVisible") &&
                UiCalls(snapshot, "CanHostThisGame") && UiCalls(snapshot, "set_ViewCanHostThisGame") &&
                UiCalls(snapshot, "set_ViewHostThisGameReason"),
                "Menu snapshot must project live visibility, enablement and refusal");
            foreach (var draw in new[] { f8, native })
            {
                Assert(UiGuardSkipsText(draw, "get_ViewHostThisGameVisible", label),
                    draw.FullName + " renders Host this game outside the visibility gate");
                Assert(UiCalls(draw, "get_ViewCanHostThisGame") && UiCalls(draw, "get_ViewHostThisGameReason"),
                    draw.FullName + " must disable the action and explain a refusal");
            }
            Assert(UiCalls(UiMethod(window, "DrawSession"), "DrawSessionOffline") &&
                UiCalls(UiMethod(game, "Refresh"), "JoinList"), "The normal pause and F8 pages must reach their button");
        });

        WithMenuIL("one shared confirmation is captured only when opened and consumed before launch", (module, window, game) =>
        {
            var open = UiMethod(window, "OpenHostThisGameConfirmation");
            var confirm = UiMethod(window, "ConfirmHostThisGame");
            var close = UiMethod(window, "CloseHostThisGameConfirmation");
            var f8Prompt = UiMethod(window, "DrawHostThisGameConfirmation");
            var nativePrompt = UiMethod(game, "HostThisGameConfirmation");
            var uiMethods = UiMethods(window).Concat(UiMethods(game)).ToArray();
            Assert(UiCalls(UiMethod(window, "DrawSessionOffline"), open.Name) &&
                UiMethods(game).Any(m => UiCalls(m, open.Name)),
                "Both entry buttons must open the shared confirmation");
            Assert(UiCalls(open, "get_IsHostThisGameVisible") && UiCalls(open, "CaptureHostThisGameOptions") &&
                UiField(open, "_hostThisGameConfirmation", Code.Stfld),
                "Opening the confirmation must capture the selected game exactly once");
            Assert(uiMethods.Where(m => UiCalls(m, "CaptureHostThisGameOptions")).SequenceEqual(new[] { open }) &&
                uiMethods.Where(m => UiCalls(m, "TryHostThisGame")).SequenceEqual(new[] { confirm }),
                "Only the shared opening action may capture, and only the confirmation may start the flow");
            // Roslyn lowers ReferenceEquals for these object references to BEQ.
            // Verify that only equality can reach Close/launch; null or a stale object
            // returns false, and Close consumes the exact field before launch.
            var sequence = confirm.Body.Instructions;
            var stored = sequence.Single(i => i.OpCode.Code == Code.Ldfld &&
                i.Operand is FieldReference f && f.Name == "_hostThisGameConfirmation");
            var branch = stored.Next;
            var refuse = branch.Next;
            Assert(stored.Previous.OpCode.Code == Code.Ldarg_0 &&
                stored.Previous.Previous.OpCode.Code == Code.Ldarg_1 &&
                sequence[0].OpCode.Code == Code.Ldarg_1 &&
                (sequence[1].OpCode.Code == Code.Brfalse || sequence[1].OpCode.Code == Code.Brfalse_S) &&
                ReferenceEquals(sequence[1].Operand, refuse) &&
                (branch.OpCode.Code == Code.Beq || branch.OpCode.Code == Code.Beq_S) &&
                refuse.OpCode.Code == Code.Ldc_I4_0 && refuse.Next.OpCode.Code == Code.Ret &&
                ReferenceEquals(branch.Operand, refuse.Next.Next) &&
                UiCalls(confirm, close.Name) &&
                UiCallIndex(confirm, close.Name) < UiCallIndex(confirm, "TryHostThisGame") &&
                close.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
                    i.Operand is FieldReference f && f.Name == "_hostThisGameConfirmation" &&
                    i.Previous.OpCode.Code == Code.Ldnull),
                "A copied or already consumed/stale confirmation must not launch again");
            Assert(UiText(f8Prompt, prompt) && UiCalls(f8Prompt, "ToggleGuestStartMode") &&
                UiCalls(nativePrompt, "ParchmentDetails") && UiCalls(nativePrompt, "BuildHostThisGameRows") &&
                UiCalls(f8Prompt, confirm.Name) &&
                UiMethods(game).Any(m => UiCalls(m, confirm.Name)),
                "Both surfaces must render the host settings/guest-start controls and reach the same guarded action");
            Assert(UiCalls(UiMethod(window, "DrawSession"), f8Prompt.Name) &&
                UiCalls(UiMethod(game, "Refresh"), nativePrompt.Name) &&
                UiCalls(UiMethod(window, "CloseHostSetup"), close.Name),
                "Prompt is not reachable or may survive closing the menu");
        });

        WithMenuIL("stage texts are exact and visible through both menus", (module, window, game) =>
        {
            var flow = module.GetType("SailwindCoop.Runtime.HostThisGameFlow");
            var strings = UiMethods(flow).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Where(i => i.OpCode.Code == Code.Ldstr).Select(i => (string)i.Operand).ToArray();
            foreach (string stage in new[] { "Saving your game...", "Returning to the title...", "Preparing the hosted world...", "Starting..." })
                Assert(strings.Contains(stage), "Missing exact stage text: " + stage);
            Assert(UiCalls(UiMethod(window, "SnapshotHostPreview"), "get_HostThisGameStatus") &&
                UiCalls(UiMethod(window, "DrawSession"), "get_ViewHostThisGameStatus") &&
                UiCalls(UiMethod(window, "DrawSessionOffline"), "get_ViewHostThisGameStatus") &&
                UiCalls(UiMethod(game, "Refresh"), "get_ViewHostThisGameStatus") &&
                UiCalls(UiMethod(game, "JoinList"), "get_ViewHostThisGameStatus"),
                "Both menus must display flow status in the transition and idle/title views");
            Assert(UiCalls(UiMethod(window, "OpenRelayJoin"), "CancelHostThisGameForTitleAction"),
                "Explicit title action must cancel automated import");
        });

        WithMenuIL("accepted native LoadGame and StartNewGame notify T08 without intercepting the load", (module, window, game) =>
        {
            var apply = UiMethod(game, "Apply");
            var hook = UiMethod(game, "AfterNativeTitleLoad");
            Assert(UiText(apply, "LoadGame") && UiText(apply, "StartNewGame") &&
                UiMethods(game).Any(m => UiText(m, hook.Name) && UiCalls(m, "Patch")),
                "Bind the two actual native title transition methods, not slot or region selectors");
            Assert(hook.ReturnType.MetadataType == MetadataType.Void &&
                hook.Parameters.Count == 1 && hook.Parameters[0].Name == "__runOriginal" &&
                hook.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean &&
                hook.HasBody && hook.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Catch) &&
                UiCalls(hook, "CancelHostThisGameForNativeLoad") && UiCalls(hook, "Report"),
                "A notification must be a non-intercepting, exception-contained postfix");
            var il = hook.Body.Instructions;
            // A suppressed original must return before even calling the cancellation hook.
            Assert(il[0].OpCode.Code == Code.Ldarg_0 &&
                (il[1].OpCode.Code == Code.Brtrue || il[1].OpCode.Code == Code.Brtrue_S) &&
                il[2].OpCode.Code == Code.Ret &&
                il[1].Operand is Instruction accepted && il.IndexOf(accepted) > 2 &&
                il.IndexOf(accepted) <= UiCallIndex(hook, "CancelHostThisGameForNativeLoad"),
                "Rejecting/suppressing the native action must not cancel T08");
            Assert(UiMethods(game).Where(m => UiCalls(m, "CancelHostThisGameForNativeLoad")).SequenceEqual(new[] { hook }),
                "Looking at the native menus alone must not cancel T08");
        });

        WithMenuIL("automatic join attention is native, never an F8 window launch", (module, window, game) =>
        {
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            // Every top-level automatic route includes the old spawn-picker trigger, error,
            // reconnect, Steam and mod attention paths. F8 remains an explicit key action.
            foreach (string route in new[] { "TickJoinFlow", "ReportFailedReconnectAttempt",
                "FailJoinAttempt", "HandleDedicatedDisconnected", "RequestWorldJoin", "TryRecoverLostOwner" })
                Assert(UiCalls(UiMethod(coop, route), "RequestNativeJoinPresentation"), route + " must request native presentation");
            // File transfer exists only in Full. Use the actual compiled edition constant,
            // not which binary the smoke driver was told to load or whether the method happens to exist.
            string edition = (string)module.GetType("SailwindCoop.Plugin").Fields.Single(f => f.Name == "Edition").Constant;
            var restart = UiMethod(coop, "RestartPending");
            if (edition == "Full")
                Assert(UiCalls(restart, "get_RestartRequired") && UiCalls(restart, "RequestNativeJoinPresentation"),
                    "Full mod restart refusal must request native presentation");
            else
                Assert(edition == "Thunderstore" && restart.Body.Instructions.Count == 2 &&
                    restart.Body.Instructions[0].OpCode.Code == Code.Ldc_I4_0 &&
                    restart.Body.Instructions[1].OpCode.Code == Code.Ret,
                    "Thunderstore has no mod-file restart refusal or presentation path");
            var methods = UiMethods(coop).Where(m => m.HasBody).ToArray();
            Assert(!methods.Any(m => m.Body.Instructions.Any(i => UiIsCall(i, "set_Visible") &&
                i.Operand is MethodReference called && called.DeclaringType.Name == "CoopMenuUI" &&
                i.Previous?.OpCode.Code == Code.Ldc_I4_1)), "A runtime path still opens F8 automatically");
            Assert(UiMethods(coop).Any(m => UiCalls(m, "Toggle")), "The explicit F8 toggle was lost");
            Assert(UiCalls(UiMethod(coop, "RequestNativeJoinPresentation"), "RequestJoinPresentation") &&
                UiCalls(UiMethod(game, "Tick"), "TickJoinPresentation"), "Native request must be consumed by the actual game menu tick");
            var consume = UiMethod(game, "TickJoinPresentation");
            Assert(UiCalls(consume, "IsNativeTitleReady") && UiCalls(consume, "OpenTitle") &&
                UiCalls(consume, "OpenWorldFromPauseMenu") && UiCalls(consume, "ShowManualFallback"),
                "Native attention must wait for actual title readiness, support world menus and have an explicit fallback hint");
        });

        WithMenuIL("hosting progress does not reuse F8 or invalidate the native title gate", (module, window, game) =>
        {
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var draw = UiMethod(coop, "DrawHostThisGameTransition");
            Assert(UiCalls(UiMethod(coop, "OnGUI"), draw.Name) && UiCalls(draw, "get_HostThisGameStage") &&
                UiCalls(draw, "Label") && UiCalls(draw, "get_HostTransitionFont") &&
                UiCalls(draw, "TryCancelHostThisGamePresentation"),
                "The actual GUI must draw a native-font status caption and retain scoped safe cancellation");
            Assert(!UiCalls(draw, "DrawTexture") && !UiCalls(draw, "Box"),
                "The native title/loading scene is the backdrop: no custom opaque screen or panel may cover it");
            Assert(!UiCalls(draw, "set_Visible") && !UiCalls(draw, "SetActive") && !UiCalls(draw, "DisableStartMenu"),
                "Drawing progress must not open F8 or manipulate the underlying native scene");
            Assert(UiCalls(UiMethod(game, "TickJoinPresentation"), "get_HostThisGameTransitionVisible"),
                "Automated native Co-op page may not disable the idle title while T08 owns the transition");
        });
        WithMenuIL("native handoff preserves confirmations and leaves title recovery usable", (module, window, game) =>
        {
            var coop = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var tick = UiMethod(game, "TickJoinPresentation");
            Assert(UiCallIndex(tick, "get_HostThisGameTransitionVisible") < UiCallIndex(tick, "OpenTitle") &&
                UiCallIndex(tick, "get_JoinPresentationSceneStable") < UiCallIndex(tick, "OpenTitle") &&
                UiCallIndex(tick, "IsNativeTitleReady") < UiCallIndex(tick, "OpenTitle"),
                "Neither an internal host reload nor a borrowed-scene cleanup may open the native page prematurely");
            Assert(UiField(tick, "_presentingJoinPage", Code.Stfld) &&
                UiField(UiMethod(game, "ClosePage"), "_presentingJoinPage", Code.Ldfld) &&
                UiCallIndex(tick, "get_ManualFallbackOverOtherWorldCursor") < UiCallIndex(tick, "OpenWorldFromPauseMenu"),
                "A pending save-and-join confirmation must survive its native handoff, and an unrelated world UI retains manual fallback");
            Assert(UiCalls(UiMethod(game, "Back"), "DismissHostThisGameFailurePresentation") &&
                UiCalls(UiMethod(coop, "DismissHostThisGameFailurePresentation"), "CancelHostThisGameForTitleAction") &&
                UiCalls(UiMethod(coop, "DismissHostThisGameFailurePresentation"), "ClearNativeJoinPresentation"),
                "A terminal host failure must not trap the title's Co-op page on the error");
            Assert(UiCalls(UiMethod(game, "TakeMenuKey"), "get_HostThisGameTransitionVisible") &&
                UiCalls(UiMethod(game, "HandleMenuButtonClick"), "get_HostThisGameTransitionVisible") &&
                UiCalls(UiMethod(game, "KeyPrefix"), "get_HostThisGameTransitionVisible") &&
                UiCalls(UiMethod(game, "PrimaryVerticalPrefix"), "get_HostThisGameTransitionVisible"),
                "Concealed native title/escape inputs must not activate behind the neutral loading screen");
            var menuTick = UiMethod(game, "Tick");
            Assert(menuTick.Body.Instructions.Count(i => UiIsCall(i, "get_HostThisGameTransitionVisible")) >= 2 &&
                menuTick.Body.Instructions.Last(i => UiIsCall(i, "get_HostThisGameTransitionVisible")).Offset <
                menuTick.Body.Instructions.First(i => UiIsCall(i, "ReadPasscodeTyping")).Offset,
                "Raw page inputs must be gated after native lifecycle upkeep");
            var hide = UiMethod(window, "HideForNativeJoinPresentation");
            var setVisible = UiMethod(window, "SetVisible");
            Assert(UiCalls(tick, hide.Name) && UiCalls(hide, setVisible.Name) && UiCalls(setVisible, "CancelWorldJoin") &&
                setVisible.Parameters.Count == 2 && setVisible.Parameters[1].Name == "transferringJoinPresentation",
                "Native transfer must not cancel the pending save-and-join confirmation when hiding a manual F8 window");
            Assert(UiMethod(coop, "FinishNativeJoinPresentation").Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Catch),
                "A cosmetic native menu failure must not abort the canonical live publication or guest admission");
        });
        WithMenuIL("left-behind notice is captured once per confirmation, never in repaint", (module, window, game) =>
        {
            var capture = UiMethod(window, "CaptureHostedSlotNotice");
            var hostCommand = UiMethod(window, "HostCommand");
            var openExit = UiMethod(game, "OpenMainMenuExitPrompt");
            var uiMethods = UiMethods(window).Concat(UiMethods(game)).ToArray();
            Assert(UiCalls(capture, "get_SlotTarget") &&
                UiCallIndex(capture, "get_SlotTarget") < UiCallIndex(capture, "TryCountHostedSlotLeftBehind") &&
                capture.Body.Instructions.Count(i => UiIsCall(i, "TryCountHostedSlotLeftBehind")) == 1,
                "Notice must use only one scoped, read-only count and only for a SlotTarget");
            Assert(uiMethods.Where(m => UiCalls(m, "TryCountHostedSlotLeftBehind")).SequenceEqual(new[] { capture }),
                "Neither Draw nor refresh/snapshot may count the world");
            var openings = uiMethods.Where(m => UiCalls(m, capture.Name)).ToArray();
            Assert(openings.Length == 2 && openings.Contains(hostCommand) && openings.Contains(openExit) &&
                hostCommand.Body.Instructions.Count(i => UiIsCall(i, capture.Name)) == 1 &&
                openExit.Body.Instructions.Count(i => UiIsCall(i, capture.Name)) == 1,
                "Only opening either stop confirmation may compute the notice");
            Assert(UiField(hostCommand, "_previewStopNotice", Code.Stfld) &&
                UiField(openExit, "_mainMenuHostedSlotNotice", Code.Stfld) &&
                UiCalls(UiMethod(window, "DrawHostControls"), "get_PreviewStopNotice") &&
                UiCalls(UiMethod(game, "HostControls"), "get_PreviewStopNotice") &&
                UiField(UiMethod(game, "RefreshMainMenuExitPrompt"), "_mainMenuHostedSlotNotice", Code.Ldfld),
                "Render must use the notice cached when the page opened");
            Assert(UiText(capture, " boats and ") &&
                UiText(capture, " items stay in this world. Hosting this solo save again creates a new world."),
                "Missing the exact player-facing left-behind text");
        });
    }

    private static MethodDefinition UiMethod(TypeDefinition type, string name) =>
        type.Methods.Single(m => m.Name == name);

    private static IEnumerable<MethodDefinition> UiMethods(TypeDefinition type) =>
        type.Methods.Concat(type.NestedTypes.SelectMany(UiMethods));

    private static bool UiIsCall(Instruction instruction, string name) =>
        (instruction.OpCode.Code == Code.Call || instruction.OpCode.Code == Code.Callvirt) &&
        instruction.Operand is MethodReference called && called.Name == name;

    private static bool UiCalls(MethodDefinition method, string name) =>
        method.HasBody && method.Body.Instructions.Any(i => UiIsCall(i, name));

    private static int UiCallIndex(MethodDefinition method, string name) =>
        method.Body.Instructions.IndexOf(method.Body.Instructions.First(i => UiIsCall(i, name)));

    private static bool UiText(MethodDefinition method, string value) =>
        method.HasBody && method.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldstr && Equals(i.Operand, value));

    private static bool UiField(MethodDefinition method, string name, Code code) =>
        method.HasBody && method.Body.Instructions.Any(i => i.OpCode.Code == code && i.Operand is FieldReference f && f.Name == name);

    // In the release IL the visibility property's false branch jumps over the label
    // and button construction. This deliberately checks a guarded block, not just
    // the presence of a getter and a label somewhere in the same method.
    private static bool UiGuardSkipsText(MethodDefinition method, string getter, string text)
    {
        var instructions = method.Body.Instructions;
        int label = instructions.IndexOf(instructions.Single(i => i.OpCode.Code == Code.Ldstr && Equals(i.Operand, text)));
        int guard = UiCallIndex(method, getter);
        if (guard < 0 || guard >= label) return false;
        var branch = instructions[guard].Next;
        return branch != null && (branch.OpCode.Code == Code.Brfalse || branch.OpCode.Code == Code.Brfalse_S) &&
            branch.Operand is Instruction skip && instructions.IndexOf(skip) > label;
    }
}
