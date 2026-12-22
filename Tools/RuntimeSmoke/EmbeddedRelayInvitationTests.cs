using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;

internal static class EmbeddedRelayInvitationTests
{
    private const ulong Recipient = 76561198000001001UL, Owner = 76561198000001002UL, Other = 76561198000001003UL;

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static JoinLinkTarget Relay(ulong owner, int port)
    {
        if (!SteamJoinLink.TryParseTarget(SteamJoinLink.FormatEmbeddedRelay(owner, port), out var parsed))
            throw new Exception("test setup could not parse real warm invite");
        return parsed;
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M6 warm Relay invite binds its recipient and originating account and hands off exactly once", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var link = Relay(Owner, 0);
            Check(!inbox.Capture(Recipient, Owner, link) && inbox.Open(0) == null, "not armed without a logged-in recipient");
            var window = inbox.Open(Recipient);
            Check(!inbox.TryTake(window, Recipient, out _) && inbox.IsWaiting, "poll before a selection leaves the window open");
            Check(inbox.Capture(Recipient, Owner, link), "origin matches the link");
            Check(!inbox.Capture(Recipient, Other, link) && !inbox.Capture(Recipient, Recipient, Relay(Recipient, 42)),
                "forwarded or self invites are not an owner's invitation");
            Check(inbox.TryTake(window, Recipient, out var selected) && selected.Account == Owner && selected.VirtualPort == 0,
                "only the valid owner and virtual port are handed off");
            Check(!inbox.IsWaiting && !inbox.TryTake(window, Recipient, out _) && !inbox.Capture(Recipient, Owner, link),
                "taking a route neither rearms nor replays it");
        });
        test("M6 latest accepted invitation wins, normal UDP supersedes without consuming a later Relay invite", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var w = inbox.Open(Recipient);
            Check(inbox.Capture(Recipient, Owner, Relay(Owner, 2)) && inbox.Capture(Recipient, Other, Relay(Other, 65535)),
                "two accepted overlay choices");
            Check(inbox.TryTake(w, Recipient, out var newest) && newest.Account == Other && newest.VirtualPort == 65535,
                "only the last selection is returned");
            w = inbox.Open(Recipient);
            Check(inbox.Capture(Recipient, Owner, Relay(Owner, 2)), "new offer");
            inbox.DiscardPending();
            Check(!inbox.TryTake(w, Recipient, out _) && inbox.IsWaiting, "a subsequent accepted UDP invite supersedes Relay");
            Check(SteamJoinLink.TryParseTarget(SteamJoinLink.FormatServer("play.example", 7777), out var udp) &&
                !inbox.Capture(Recipient, Owner, udp), "UDP is not a Relay destination");
            Check(inbox.Capture(Recipient, Owner, Relay(Owner, 12)) && inbox.TryTake(w, Recipient, out var next) &&
                next.VirtualPort == 12, "a later valid Relay choice can supersede UDP");
        });
        test("M6 menu replacement, cancellation, account loss and shutdown retire just their own invitation", () =>
        {
            var inbox = new EmbeddedRelayInvitations();
            var old = inbox.Open(Recipient);
            var link = Relay(Owner, 12);
            Check(inbox.Capture(Recipient, Owner, link), "initial offer");
            var replacement = inbox.Open(Recipient);
            inbox.Close(old);
            Check(!inbox.TryTake(old, Other, out _) && !inbox.TryTake(replacement, Recipient, out _) && inbox.IsWaiting,
                "stale take/cancel cannot reveal or close the replacement");
            Check(inbox.Capture(Recipient, Owner, link), "replacement offer");
            Check(!inbox.ObserveAccount(0) && !inbox.TryTake(replacement, Recipient, out _), "logout invalidates the consent even after relogin");
            replacement = inbox.Open(Recipient);
            Check(inbox.Capture(Recipient, Owner, link) && !inbox.TryTake(replacement, Other, out _) && !inbox.IsWaiting,
                "changing accounts while waiting discards the route");
            var last = inbox.Open(Other);
            Check(inbox.Capture(Other, Owner, link), "different account may wait in its own new scope");
            inbox.Close(last);
            Check(!inbox.TryTake(last, Other, out _), "cancellation discards the selection");
            last = inbox.Open(Other);
            Check(inbox.Capture(Other, Owner, link), "pending before shutdown");
            inbox.Reset();
            Check(!inbox.IsWaiting && !inbox.TryTake(last, Other, out _), "shutdown discards all pending state");
        });
        test("M6 shipped Steam callback routes Relay and UDP separately without dialing, hosting or starting Steam", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string name, string method) => dll.MainModule.Types.Single(t => t.Name == name)
                .Methods.Single(m => m.Name == method);
            bool Calls(MethodDefinition m, string type, string method) => m.Body.Instructions.Any(i =>
                i.Operand is MethodReference called && called.DeclaringType.Name == type && called.Name == method);
            var callback = Find("SteamNative", "OnJoinRequested");
            Check(Calls(Find("SteamNative", "Init"), "SteamFriends", "add_OnGameRichPresenceJoinRequested") &&
                Calls(callback, "SteamJoinLink", "TryParseTarget") && Calls(callback, "SteamLink", "CaptureRelayInvite") &&
                Calls(callback, "SteamLink", "SupersedeRelayInvite"), "existing native callback routes accepted choices");
            Check(Calls(Find("SteamLink", "Tick"), "EmbeddedRelayInvitations", "ObserveAccount") &&
                Calls(Find("SteamLink", "Shutdown"), "EmbeddedRelayInvitations", "Reset"), "logout and shutdown revoke the window");
            foreach (var m in new[] { callback, Find("SteamLink", "OpenRelayInviteWindow"), Find("SteamLink", "CaptureRelayInvite"),
                Find("SteamLink", "TryTakeRelayInvite") })
                Check(!m.Body.Instructions.Any(i => i.Operand is MethodReference called && (called.Name == "EnsureReady" ||
                    called.Name.StartsWith("Connect", StringComparison.Ordinal) || called.Name.StartsWith("StartHost", StringComparison.Ordinal))),
                    "only supplies a typed destination: " + m.Name);
        });
    }
}
