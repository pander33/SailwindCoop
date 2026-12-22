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
            Check(read.Contains("get_Socket") && read.Contains("get_Manager") && read.Contains("get_MyId") &&
                !listener.Methods.Where(m => m.HasBody).SelectMany(Calls).Any(n => n == "CreateRelaySocket" || n == "Close" || n == "EnsureReady"),
                "borrow the actual SDK manager and account, never start or close it");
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

        test("M6 typed inbound review lives only in the private Co-op title page and cannot dial", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var game = dll.MainModule.Types.Single(t => t.Name == "GameMenuUI");
            var link = dll.MainModule.Types.Single(t => t.Name == "SteamLink");
            bool preview = IsPreview(dll);
            string[] viewMethods = { "OpenRelayJoinPreview", "RefreshRelayJoinPreview", "RelayJoinPreview" };
            Check(viewMethods.All(name => game.Methods.Any(m => m.Name == name) == preview) &&
                link.Methods.Any(m => m.Name == "TryReviewRelayInvite") == preview, "inbound join review is not present in public assemblies");
            if (!preview) return;
            var open = Find(game, viewMethods[0]);
            var refresh = Find(game, viewMethods[1]);
            var draw = Find(game, viewMethods[2]);
            var scope = Find(game, "IsRelayJoinPreviewScopeCurrent");
            var openInbox = Find(link, "OpenRelayInvitePreviewWindow");
            Check(Calls(open).Contains("CanUseRelayJoinPreview") && Calls(open).Contains("ReadActiveOwnerLease") &&
                Calls(open).Contains("OpenRelayInvitePreviewWindow") && Calls(openInbox).Contains("OpenDisplayOnly") &&
                Calls(scope).Contains("IsActiveOwnerLease") && Calls(scope).Contains("get_ClientProfileRevision") &&
                Calls(scope).Contains("get_unscaledTime") && Calls(scope).Contains("CanUseRelayJoinPreview") &&
                Calls(refresh).Contains("IsCurrentRelayInviteReview") &&
                Calls(refresh).Contains("TryReviewRelayInvite") && Calls(Find(game, "JoinList")).Contains("RelayJoinPreview"),
                "only an explicit menu action may stage the verified invite; read all context again before displaying it");
            foreach (string method in new[] { "Back", "ResetPageState", "ShowPage", "OpenSettings" })
                Check(Calls(Find(game, method)).Contains("CloseRelayJoinPreview"), "leave discards the active review: " + method);
            var methods = new[] { open, openInbox, scope, refresh, draw, Find(link, "TryReviewRelayInvite") };
            Check(methods.SelectMany(Calls).All(name => name != "EnsureReady" && name != "RequestWorldJoin" &&
                name != "TryBeginEmbeddedRelaySession" && name != "StartDedicatedClientSession" &&
                name != "JoinUniversal" && name != "TrySendRelayInvite"),
                "no connection, startup, outgoing invite or raw address action comes from the displayed route");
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
