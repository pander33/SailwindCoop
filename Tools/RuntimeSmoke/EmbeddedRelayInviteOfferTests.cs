using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;

internal static class EmbeddedRelayInviteOfferTests
{
    private const ulong Owner = 76561198000001002UL, Other = 76561198000001003UL;

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static EmbeddedRelayInviteOffers.Listener Listener(ulong account, int port)
    {
        Check(EmbeddedSteamRelayTarget.TryCreate(account, port, out var target), "valid test listener");
        return new EmbeddedRelayInviteOffers.Listener(target);
    }

    // Exercise the real transport lease, not a second owner gate. Invite preparation must
    // never register a guest or open a socket, even though the carrier is staged.
    private sealed class OwnerRoute
    {
        internal readonly EmbeddedRelayLifetime Lifetime = new EmbeddedRelayLifetime();
        internal readonly EmbeddedRelayLifetime.Attempt Attempt;
        internal EmbeddedRelayLifetime.OwnerPermit Permit;
        internal bool Open = true, Playing = true;

        internal OwnerRoute()
        {
            Check(Lifetime.TryStage(new object(), () => true, () => Open,
                () => new EmbeddedRelayAdapter(() => throw new Exception("invite opened a UDP port"), () => 0), out Attempt),
                "stage route without opening a socket");
        }

        internal void Publish(long generation) => Check(Lifetime.TryConfirmPublishedOwner(Attempt, generation, () => Playing,
            out Permit), "publish exact owner generation");

        internal EmbeddedRelayInviteOffers.Offer Offer(EmbeddedRelayInviteOffers offers,
            Func<EmbeddedRelayInviteOffers.Listener> exactListener)
        {
            Check(offers.TryOpen(Lifetime, Permit, exactListener, Owner, out var offer), "open current owner picker");
            return offer;
        }
    }

    internal static void Run(Action<string, Action> test)
    {
        test("M6 outgoing invite requires the published owner, matching Steam account and exact listening target", () =>
        {
            var owner = new OwnerRoute();
            var offers = new EmbeddedRelayInviteOffers();
            int reads = 0;
            var listener = Listener(Owner, 42);
            EmbeddedRelayInviteOffers.Listener Listen() { reads++; return listener; }
            Check(!offers.TryOpen(owner.Lifetime, owner.Permit, Listen, Owner, out _) && reads == 0, "staging is not publication");
            owner.Publish(1);
            Check(!offers.TryOpen(owner.Lifetime, owner.Permit, Listen, 0, out _) && reads == 0, "no Steam account without an explicit valid session");
            Check(!offers.TryOpen(owner.Lifetime, owner.Permit, Listen, Other, out _) && !offers.HasOpen, "cannot invite to another Steam account");
            Check(!offers.TryOpen(owner.Lifetime, owner.Permit, () => default, Owner, out _), "cannot invite to a non-listening Relay");
            var selected = owner.Offer(offers, Listen);
            Check(offers.TryTake(selected, Owner, out var connect) && connect == SteamJoinLink.FormatEmbeddedRelay(Owner, 42) &&
                SteamJoinLink.TryParseTarget(connect, out var parsed) && parsed.Kind == JoinLinkTargetKind.EmbeddedRelay &&
                parsed.Host == null && parsed.Port == 42 && parsed.HostSteamId == Owner, "only the real route, never UDP, disk or credentials");
            Check(!offers.HasOpen && !offers.TryTake(selected, Owner, out _), "one explicit send can consume the offer at most once");
        });

        test("M6 outgoing offer does not revive after lock, close, account change or shutdown", () =>
        {
            var owner = new OwnerRoute(); owner.Publish(1);
            var offers = new EmbeddedRelayInviteOffers();
            var listener = Listener(Owner, 0);
            EmbeddedRelayInviteOffers.Listener Listen() => listener;
            var old = owner.Offer(offers, Listen);
            owner.Open = false;
            Check(!offers.TryTake(old, Owner, out _), "lock rejects even a deferred click");
            owner.Open = true;
            Check(!offers.TryTake(old, Owner, out _), "unlock cannot replay a refused choice");
            old = owner.Offer(offers, Listen);
            owner.Open = false;
            offers.Close(old); // Exact lifecycle edge handed to the owner shell.
            owner.Open = true;
            Check(!offers.TryTake(old, Owner, out _), "lock/unlock between clicks still revokes the old picker");
            var current = owner.Offer(offers, Listen);
            offers.Close(old);
            Check(!offers.TryTake(old, Other, out _) && offers.CanSelect(current), "old cancellation/click leaves new picker alone");
            offers.ObserveAccount(Other);
            Check(!offers.TryTake(current, Owner, out _), "relogin does not revive a choice in the old Steam session");
            current = owner.Offer(offers, Listen);
            offers.Reset();
            Check(!offers.TryTake(current, Owner, out _), "shutdown clears the pending outgoing invitation");
        });

        test("M6 outgoing offer rechecks the exact owner generation, listener and world before the native call", () =>
        {
            var owner = new OwnerRoute(); owner.Publish(1);
            var offers = new EmbeddedRelayInviteOffers();
            var listener = Listener(Owner, 17);
            EmbeddedRelayInviteOffers.Listener Listen() => listener;
            var old = owner.Offer(offers, Listen);
            owner.Publish(2);
            Check(!offers.TryTake(old, Owner, out _), "same world and listener do not revive the old owner permit");
            var current = owner.Offer(offers, Listen);
            listener = Listener(Owner, 18);
            Check(!offers.TryTake(current, Owner, out _), "listener relocation cannot change the approved route");
            current = owner.Offer(offers, Listen);
            listener = Listener(Owner, 18);
            Check(!offers.TryTake(current, Owner, out _), "reusing the same port on another listener cannot validate an old exact lease");
            current = owner.Offer(offers, Listen);
            Check(owner.Lifetime.Stop(owner.Attempt) && !offers.TryTake(current, Owner, out _), "stop rejects the old window even before its UI closes");
            var replacement = new OwnerRoute(); replacement.Publish(1);
            var afterStop = replacement.Offer(offers, Listen);
            offers.Close(current);
            Check(offers.TryTake(afterStop, Owner, out _), "old world events cannot retire the new world offer");
        });

        test("M6 outgoing offer fails closed if a listener probe cancels, locks or becomes unavailable", () =>
        {
            var owner = new OwnerRoute(); owner.Publish(1);
            var offers = new EmbeddedRelayInviteOffers();
            var listener = Listener(Owner, 17);
            Check(!offers.TryOpen(owner.Lifetime, owner.Permit, () => { offers.Reset(); return listener; }, Owner, out _),
                "shutdown inside the initial listener observation cannot publish a replacement");
            EmbeddedRelayInviteOffers.Offer current = null;
            current = owner.Offer(offers, () => { offers.Close(current); return listener; });
            Check(!offers.TryTake(current, Owner, out _), "cancellation inside the final listener observation wins");
            current = owner.Offer(offers, () => { if (offers.HasOpen) owner.Open = false; return listener; });
            Check(!offers.TryTake(current, Owner, out _), "access is observed after the listener probe");
            owner.Open = true;
            current = owner.Offer(offers, () => offers.HasOpen ? throw new InvalidOperationException("Steam disconnected") : listener);
            Check(!offers.TryTake(current, Owner, out _) && !offers.HasOpen, "optional SDK observation failure does not retry or publish");
        });

        test("M6 outgoing invite and Dedicated UDP share one explicit Facepunch friend send, without presence or Runtime hookup", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var native = dll.MainModule.Types.Single(t => t.Name == "SteamNative");
            var facade = dll.MainModule.Types.Single(t => t.Name == "SteamLink");
            string[] Calls(MethodDefinition method) => method.Body.Instructions.Select(i => i.Operand as MethodReference)
                .Where(m => m != null).Select(m => m.DeclaringType.Name + "." + m.Name).ToArray();
            var send = Calls(native.Methods.Single(m => m.Name == "SendDedicatedInvite"));
            int offer = Array.IndexOf(send, "SteamLink.TryTakeRelayInviteOffer"),
                friend = Array.IndexOf(send, "Friend.get_IsFriend"), nativeSend = Array.IndexOf(send, "Friend.InviteToGame");
            Check(send.Contains("SteamJoinLink.TryParseTarget") && offer >= 0 && friend > offer && nativeSend > friend &&
                send.Count(c => c == "Friend.InviteToGame") == 1, "typed offer or UDP link, current friend, one shared native call");
            Check(Array.LastIndexOf(send, "SteamClient.get_SteamId") > friend &&
                Array.LastIndexOf(send, "SteamClient.get_SteamId") < nativeSend, "recheck the Relay account immediately before sending");
            Check(Calls(facade.Methods.Single(m => m.Name == "SendDedicatedInviteCore")).Contains("SteamNative.SendDedicatedInvite"),
                "use the same guarded outbound Steamworks boundary for both invite types");
            Check(Calls(facade.Methods.Single(m => m.Name == "TrySendRelayInvite")).Contains("EmbeddedRelayInviteOffers.Close"),
                "retire the selected offer even if native SDK send is unavailable or ambiguous");
            var relevant = facade.Methods.Where(m => m.HasBody && m.Name.EndsWith("RelayInviteOffer", StringComparison.Ordinal))
                .SelectMany(Calls).Concat(send);
            Check(!relevant.Any(c => c.Contains("RichPresence") || c.EndsWith(".EnsureReady", StringComparison.Ordinal)),
                "the picker never starts Steam or publishes presence");
            var callers = dll.MainModule.Types.Where(t => t.Namespace == "SailwindCoop.Runtime")
                .SelectMany(t => t.Methods).Where(m => m.HasBody && Calls(m).Contains("SteamLink.TrySendRelayInvite")).ToArray();
            bool preview = dll.MainModule.Types.Any(t => t.Name == "HostPreviewRelayInvitePicker");
            Check(preview ? callers.Length == 1 && callers[0].Name == "TrySendRelayInvitePreview" : callers.Length == 0,
                "no release caller: the only private caller acts on a confirmed HostPreview selection");
        });
    }
}
