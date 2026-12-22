using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static class EmbeddedRelayInvitePreviewTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static bool IsPreview(AssemblyDefinition dll) =>
        dll.CustomAttributes.Any(a => a.AttributeType.Name == "AssemblyConfigurationAttribute" &&
            a.ConstructorArguments.Count == 1 && (string)a.ConstructorArguments[0].Value == "HostPreview");
    private static TypeDefinition Controller(ModuleDefinition module) => module.Types.Single(t => t.Name == "EmbeddedHostController");
    private static MethodDefinition Find(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
    private static string[] Calls(MethodDefinition m) => m.Body.Instructions.Select(i => i.Operand as MethodReference)
        .Where(c => c != null).Select(c => c.Name).ToArray();

    internal static void Run(Action<string, Action> test)
    {
        test("M6 Steam invitation views are private HostPreview only and never enable public Host", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var module = dll.MainModule;
            bool preview = IsPreview(dll);
            foreach (string type in new[] { "HostPreviewRelayInvitePicker", "FacepunchRelayBoundInviteListener" })
                Check(module.Types.Any(t => t.Name == type) == preview, "wrong distribution boundary: " + type);
            var gateway = module.Types.Single(t => t.Name == "EmbeddedHostActionGateway");
            Check(Find(gateway, "get_PublicHostMenuEnabled").Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_0) &&
                gateway.Methods.Any(m => m.Name == "TrySendRelayInvitePreview") == preview, "public Host never gains the preview action");
        });

        test("M6 HostPreview retires exact offers on lock, owner loss, listener replacement and menu exit without opening a socket", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var module = dll.MainModule;
            var host = Controller(module);
            if (!IsPreview(dll))
            {
                Check(!host.Methods.Any(m => m.Name == "AttachBoundRelayInvitePreview" || m.Name == "TrySendRelayInvitePreview"),
                    "release build has no preview listener handoff");
                return;
            }
            var listener = module.Types.Single(t => t.Name == "FacepunchRelayBoundInviteListener");
            var read = Calls(Find(listener, "ReadBoundToken"));
            var owner = module.Types.Single(t => t.Name == "RelayHostListener");
            var proof = Calls(Find(owner, "get_Current"));
            Check(read.Contains("Invoke") && proof.Contains("get_Alive") && proof.Contains("get_Account") &&
                Calls(Find(owner, "Poll")).Contains("TryRetain") && Calls(Find(owner, "Dispose")).Contains("Retire") &&
                !listener.Methods.Where(m => m.HasBody).SelectMany(Calls).Any(n => n == "Listen" || n == "Close" || n == "CloseListen" || n == "EnsureReady"),
                "the token asks its real listener for the live Steam session and account, and never starts or closes it");
            var attach = Calls(Find(host, "AttachBoundRelayInvitePreview"));
            Check(attach.Contains("HasVerifiedPublishedCanonicalOwner") && attach.Contains("TryGetActiveRelayPermit") &&
                attach.Contains("BelongsTo") && attach.Contains("ReadBoundToken") && attach.Contains("RetireRelayInvitePreview"),
                "the actual bind must agree with the exact current published owner");
            var lockCalls = Calls(Find(host, "TrySetCanonicalSessionLocked"));
            int close = Array.IndexOf(lockCalls, "CloseRelayInvitePreviewOffer");
            Check(close >= 0 && close < Array.IndexOf(lockCalls, "TrySetSessionLocked"),
                "lock revokes the exact offer even when immediately followed by unlock");
            foreach (string method in new[] { "TryConfirmPublishedOwnerRelay", "WithdrawSteamRelayOwner", "RetireSteamRelay", "WithdrawBoundRelayInvitePreview" })
                Check(Calls(Find(host, method)).Contains("RetireRelayInvitePreview"), "owner/listener generation edge: " + method);
            Check(Calls(Find(host, "TryBeginMenuStopScope")).Contains("CloseRelayInvitePreviewOffer"), "stopping closes the picker before drain");
            var menu = module.Types.Single(t => t.Name == "CoopMenuUI");
            var game = module.Types.Single(t => t.Name == "GameMenuUI");
            Check(Calls(Find(menu, "DrawHostControls")).Contains("DrawPreviewRelayInvites") &&
                Calls(Find(game, "HostControls")).Contains("BuildPreviewRelayInvites") &&
                Calls(Find(game, "HostControls")).Contains("PaginateEntries") &&
                Calls(Find(menu, "CloseHostSetup")).Contains("ClosePreviewRelayInvites") &&
                Calls(Find(game, "ShowPage")).Contains("CloseHostSetup") &&
                Calls(Find(game, "OpenSettings")).Contains("CloseHostSetup") &&
                Calls(Find(game, "OpenCrewSubPage")).Contains("CloseHostSetup"),
                "both preview surfaces share one bounded picker and discard it on departure");
            var open = Calls(Find(host, "TryOpenRelayInvitePreview"));
            Check(open.Contains("TryOpenRelayInviteOffer") && open.Contains("GetInviteFriends") && !open.Contains("TrySendRelayInvite"),
                "opening/reading the picker does not send anything");
            Check(Calls(Find(host, "TrySendRelayInvitePreview")).Contains("IsRelayInvitePreviewCurrent") &&
                Calls(Find(host, "TrySendRelayInvitePreview")).Contains("TrySendRelayInvite"), "the confirmed button alone can send the selected offer");
        });

        test("M5 and M6 HostPreview retire the other page's actions when changing flows", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var module = dll.MainModule;
            bool preview = IsPreview(dll);
            Check(module.Types.Any(t => t.Name == "HostPreviewSoloImport") == preview, "wrong Solo distribution boundary");
            if (!preview) return;
            var menu = module.Types.Single(t => t.Name == "CoopMenuUI");
            var close = Calls(Find(menu, "CloseHostSetup"));
            Check(close.Contains("ClosePreviewRelayInvites") && close.Contains("CloseSoloImport") &&
                Calls(Find(menu, "CloseSoloImport")).Contains("Close") &&
                Calls(Find(menu, "OpenHostSetup")).Contains("CloseHostSetup"),
                "close the exact Steam offer and the detached import scope on host setup departure");
            var confirm = Find(menu, "ConfirmSoloImport");
            int current = Array.IndexOf(Calls(confirm), "get_Current");
            Check(Calls(Find(menu, "OpenSoloImport")).Contains("ClosePreviewRelayInvites") &&
                current >= 0 && current < Array.IndexOf(Calls(confirm), "Confirm") &&
                !Calls(confirm).Contains("StartHostPreview"),
                "opening Solo clears Steam and only the rendered page can confirm an import");

            var host = Controller(module);
            var canOpen = Find(host, "CanOpenRelayInvitePreview");
            var read = Calls(Find(host, "ReadRelayInvitePreviewToken"));
            Check(Calls(canOpen).SequenceEqual(new[] { "ReadRelayInvitePreviewToken" }) &&
                Array.IndexOf(read, "RelayInviteBindingCurrent") >= 0 &&
                Array.IndexOf(read, "RelayInviteBindingCurrent") < Array.IndexOf(read, "ReadBoundToken"),
                "the invite button requires a live native binding before reading its token");
            foreach (string method in new[] { "SnapshotRelayInvitePreview", "OpenPreviewRelayInvites", "SendPreviewRelayInvite" })
                Check(Find(menu, method).Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_previewSetup"),
                    "no Steam picker work while Solo setup owns the menu: " + method);
        });

        test("M6 both closed menus share one invitation review and only its Join button can dial", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var module = dll.MainModule;
            var game = module.Types.Single(t => t.Name == "GameMenuUI");
            var window = module.Types.Single(t => t.Name == "CoopMenuUI");
            var coop = module.Types.Single(t => t.Name == "CoopBehaviour");
            var link = module.Types.Single(t => t.Name == "SteamLink");
            bool preview = IsPreview(dll);
            string[] viewMethods = { "OpenRelayJoinPreview", "RefreshRelayJoinPreview", "RelayJoinPreview" };
            string[] sharedMethods = { "OpenRelayJoin", "RefreshRelayJoin", "ConfirmRelayJoin", "DrawRelayJoin" };
            Check(viewMethods.All(name => game.Methods.Any(m => m.Name == name) == preview) &&
                sharedMethods.All(name => window.Methods.Any(m => m.Name == name) == preview) &&
                coop.Methods.Any(m => m.Name == "ConfirmPrivateRelayJoin") == preview &&
                link.Methods.Any(m => m.Name == "TryReviewRelayInvite" || m.Name == "TryConfirmReviewedRelayInvite") == preview,
                "inbound join review is not present in public assemblies");
            if (!preview) return;

            // Lambdas of a menu method are compiled into helper types of the same class.
            MethodDefinition[] Everything(TypeDefinition type) => type.Methods.Where(m => m.HasBody)
                .Concat(type.NestedTypes.SelectMany(Everything)).ToArray();
            string[] Callers(string name) => module.Types.SelectMany(Everything).Where(m => Calls(m).Contains(name))
                .Select(m => m.DeclaringType.FullName.Split('/')[0].Split('.').Last()).Distinct().OrderBy(n => n).ToArray();
            Check(Callers("ConfirmRelayJoin").SequenceEqual(new[] { "CoopMenuUI", "GameMenuUI" }) &&
                Callers("ConfirmPrivateRelayJoin").SequenceEqual(new[] { "CoopMenuUI" }) &&
                Callers("TryConfirmReviewedRelayInvite").SequenceEqual(new[] { "CoopBehaviour" }) &&
                Callers("StartPrivateRelayDial").SequenceEqual(new[] { "CoopBehaviour" }), "one action behind both Join buttons");
            var bind = Calls(Find(module.Types.Single(t => t.Name == "EmbeddedHostController").NestedTypes
                .Single(t => t.Name == "StandardOwnerPreparation"), "TryBind"));
            Check(Array.IndexOf(bind, "TryStageSteamRelay") >= 0 &&
                Array.IndexOf(bind, "TryStageSteamRelay") < Array.IndexOf(bind, "TryOpenPrivateRelayListener"),
                "a start for Steam friends opens the listener after the UDP bind, or fails");
            Check(Calls(Find(module.Types.Single(t => t.Name == "EmbeddedHostController"), "TickRealtime")).FirstOrDefault() == "PollPrivateRelayDeparture",
                "the listen socket of a stopped world is still closed in time, also when nothing is hosted");
            Check(Callers("get_PreviewHostText").SequenceEqual(new[] { "CoopMenuUI", "GameMenuUI" }) &&
                Calls(Find(window, "get_PreviewHostText")).Contains("get_SteamRelayNote"),
                "both host views say when Steam Relay is lost while the world runs on");
            var confirm = Calls(Find(coop, "ConfirmPrivateRelayJoin"));
            Check(Array.IndexOf(confirm, "get_CanConfirmPrivateRelayJoin") >= 0 &&
                Array.IndexOf(confirm, "get_CanConfirmPrivateRelayJoin") < Array.IndexOf(confirm, "TryConfirmReviewedRelayInvite") &&
                Array.IndexOf(confirm, "TryConfirmReviewedRelayInvite") < Array.IndexOf(confirm, "TryStartPrivateRelay"),
                "a running join is respected before the invitation is consumed, and the invitation before anything starts");
            var allowed = Calls(Find(coop, "get_CanConfirmPrivateRelayJoin"));
            Check(allowed.Contains("get_IsActive") && allowed.Contains("get_HasPendingWorldJoin") && allowed.Contains("IsActiveOwnerLease"),
                "a current UDP join is never replaced");

            var open = Find(window, "OpenRelayJoin");
            var refresh = Find(window, "RefreshRelayJoin");
            var scope = Find(window, "IsRelayJoinScopeCurrent");
            var openInbox = Find(link, "OpenRelayInvitePreviewWindow");
            Check(Calls(Find(game, viewMethods[0])).Contains("CanUseRelayJoinPreview") && Calls(open).Contains("ReadActiveOwnerLease") &&
                Calls(open).Contains("OpenRelayInvitePreviewWindow") && Calls(openInbox).Contains("OpenDisplayOnly") &&
                Calls(scope).Contains("IsActiveOwnerLease") && Calls(scope).Contains("get_ClientProfileRevision") &&
                Calls(scope).Contains("get_unscaledTime") && Calls(scope).Contains("Invoke") &&
                Calls(refresh).Contains("IsCurrentRelayInviteReview") && Calls(refresh).Contains("TryReviewRelayInvite") &&
                Calls(Find(game, "JoinList")).Contains("RelayJoinPreview") && Calls(Find(window, "DrawSessionOffline")).Contains("DrawRelayJoin"),
                "only an explicit menu action may stage the verified invite; read all context again before displaying it");
            foreach (string method in new[] { "Back", "ResetPageState", "ShowPage", "OpenSettings" })
                Check(Calls(Find(game, method)).Contains("CloseRelayJoinPreview"), "leave discards the active review: " + method);
            Check(Calls(Find(window, "SetVisible")).Contains("CloseRelayJoin") && Calls(Find(window, "OpenHostSetup")).Contains("CloseRelayJoin"),
                "leaving the F8 window discards its review");
            var passive = new[] { Find(game, viewMethods[0]), Find(game, viewMethods[1]), open, openInbox, scope, refresh,
                Find(window, "RelayJoinText"), Find(link, "TryReviewRelayInvite") };
            Check(passive.SelectMany(Calls).All(name => name != "EnsureReady" && name != "RequestWorldJoin" && name != "ConfirmRelayJoin" &&
                name != "ConfirmPrivateRelayJoin" && name != "TryBeginEmbeddedRelaySession" && name != "StartDedicatedClientSession" &&
                name != "JoinUniversal" && name != "TrySendRelayInvite"),
                "receiving and showing an invitation connects nothing");
        });

        test("M6 a confirmed invitation is consumed once and a stale review confirms nothing", () =>
        {
            Program.WithRuntimeAssembly(asm =>
            {
                const BindingFlags all = Instance | BindingFlags.Static;
                const ulong me = 76561198000001001UL, friend = 76561198000001002UL;
                var type = asm.GetType("SailwindCoop.Net.EmbeddedRelayInvitations", true);
                var confirm = type.GetMethod("TryConfirm", all);
                if (confirm == null) return; // Public build, covered above.
                object inbox = Activator.CreateInstance(type, true);
                object Call(string name, params object[] args) => type.GetMethod(name, all).Invoke(inbox, args);
                object[] parsed = { SailwindCoop.Net.SteamJoinLink.FormatEmbeddedRelay(friend, 0), null };
                asm.GetType("SailwindCoop.Net.SteamJoinLink", true).GetMethods(all)
                    .Single(m => m.Name == "TryParseTarget" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(string) && m.IsStatic).Invoke(null, parsed);
                object Review()
                {
                    object window = Call("OpenDisplayOnly", me, (Func<bool>)(() => true));
                    object none = Activator.CreateInstance(parsed[1].GetType());
                    Check((bool)Call("Capture", me, friend, parsed[1], none), "accepted in Steam");
                    object[] shown = { window, me, null };
                    Check((bool)type.GetMethod("TryReview", all).Invoke(inbox, shown), "on screen");
                    return shown[2];
                }
                bool Confirm(object review, ulong account)
                {
                    object[] args = { review, account, null };
                    bool ok = (bool)confirm.Invoke(inbox, args);
                    Check(!ok || (ulong)args[2].GetType().GetField("Account", all).GetValue(args[2]) == friend, "the shown account");
                    return ok;
                }
                object first = Review();
                Check(Confirm(first, me) && !Confirm(first, me), "one click, one join");
                object older = Review();
                object newer = Review();
                Check(!Confirm(older, me) && Confirm(newer, me), "only the review on screen");
                Check(!Confirm(Review(), friend), "another signed-in account");
                object superseded = Review();
                Call("DiscardPending");
                Check(!Confirm(superseded, me), "a Dedicated invitation took over");
            });
        });

        test("M6 HostPreview friend pages use a stable explicit recipient with sanitized text", () =>
        {
            // This preview model is managed data only; it needs no Steam, Unity instance or repo/game lookup.
            var asm = Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));
            var type = asm.GetType("SailwindCoop.Runtime.HostPreviewRelayInvitePicker");
            if (type == null) return; // Covered by the exact distribution test above.
            var friend = asm.GetType("SailwindCoop.Net.SteamInviteFriend", true);
            var rows = Array.CreateInstance(friend, 4);
            for (int i = 0; i < rows.Length; ++i)
                rows.SetValue(Activator.CreateInstance(friend, Instance, null,
                    new object[] { 76561198000001000UL + (ulong)i, "<Mate>\n\u202e" + i }, null), i);
            var view = Activator.CreateInstance(type, Instance, null, new object[] { null, null, null, rows, 0, -1 }, null);
            object Call(object item, string name, int argument) => type.GetMethod(name, Instance).Invoke(item, new object[] { argument });
            Check(ReferenceEquals(view, Call(view, "Select", 3)) && ReferenceEquals(view, Call(view, "Move", -1)),
                "an unseen row and out-of-range page cannot be selected");
            var secondPage = Call(view, "Move", 1);
            var selected = Call(secondPage, "Select", 3);
            string msg = (string)type.GetProperty("Message", Instance).GetValue(selected);
            Check(msg.Contains("Mate3") && msg.Contains("76561198000001003") && !msg.Contains("<") && !msg.Contains("\u202e") &&
                ReferenceEquals(selected, Call(selected, "Move", -1)), "the confirmation retains its exact recipient independent of redraw");
        });
    }
}
