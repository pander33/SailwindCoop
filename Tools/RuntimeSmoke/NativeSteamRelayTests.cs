using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

// The Relay listener and dial of the built HostPreview plugin. Steam is a fake behind the plugin's own
// IRelaySockets boundary; the world side is a real LiteNetLib server on a temporary loopback port.
internal static class NativeSteamRelayTests
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const ulong Host = 76561198000010000UL, Ann = 76561198000010001UL, Bob = 76561198000010002UL;

    private const string Farewell = "Server draining"; // DisconnectMsg.WorldServerDrainReason

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    internal static void Run(Action<string, Action> test, Action<Action<Assembly>> withRuntimeAssembly)
    {
        void Preview(string name, Action<Assembly> body) => test(name, () => withRuntimeAssembly(asm =>
        {
            Check(asm.GetType("SailwindCoop.Net.IRelaySockets") != null, "this build has no Steam Relay for Host");
            body(asm);
        }));

        Preview("M6 native Relay admits only friends of the published owner and gives every guest its own route", asm =>
        {
            using var rig = new Rig(asm);
            Check(rig.OpenListener() && !rig.Advertising, "an unpublished owner is not advertised");
            var early = rig.Dial(Ann);
            rig.Tick();
            Check(early.State == "Ended" && early.Peer.Stamp > 0 && early.Peer.Closes == 1 && rig.Server.ConnectedPeersCount == 0, "a caller before publication is stamped and closed once");
            rig.PublishOwner();
            Check(rig.Advertising, "published owner");
            rig.Steam.Friends.Remove(Bob);
            rig.Steam.Friends.Add(Host);
            var stranger = rig.Dial(Bob);
            var self = rig.Dial(Host);
            rig.Tick();
            Check(stranger.State == "Ended" && self.State == "Ended", "a stranger and the owner's own account are refused");
            rig.Steam.Friends.Add(Bob);

            using var ann = new Guest(rig, Ann);
            using var bob = new Guest(rig, Bob);
            rig.Wait(() => ann.Connected && bob.Connected && rig.Server.ConnectedPeersCount == 2, "two guests");
            ann.Say("ann"); bob.Say("bob");
            rig.Wait(() => ann.Heard.Contains("ann") && bob.Heard.Contains("bob"), "echo");
            Check(!ann.Heard.Contains("bob") && !bob.Heard.Contains("ann") && ann.WorldPort != bob.WorldPort, "separate routes");

            rig.WithdrawOwner();
            Check(!rig.Advertising, "no invitation without the owner");
            var late = rig.Dial(76561198000010003UL);
            ann.Say("still here");
            rig.Wait(() => ann.Heard.Contains("still here"), "playing guests outlive an owner reconnect");
            Check(late.State == "Ended", "no new guest while the owner is away");
            rig.PublishOwner();
            Check(rig.Advertising, "a new owner generation");
        });

        Preview("M6 native Relay keeps a new join apart from the delayed close and datagrams of the old one", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var first = new Guest(rig, Ann);
            rig.Wait(() => first.Connected, "first join");
            // The client is gone, but Steam has not told the host yet.
            first.Freeze();
            using var second = new Guest(rig, Ann);
            rig.Wait(() => second.Connected, "second join");
            Check(second.WorldPort != first.WorldPort, "a new route for a new connection");
            Check(first.End.Peer.Closes == 1, "the replaced connection is closed once");
            rig.Steam.Hint(first.End.Peer.Id);
            first.End.SendRaw(new byte[] { 1, 2, 3 });
            second.Say("after");
            rig.Wait(() => second.Heard.Contains("after"), "the old close does not reach the new route");

            // Steam may give the number of an ended connection to the next caller.
            uint old = second.End.Peer.Id;
            second.End.Break(dead: true);
            rig.Steam.NextHostHandle = old;
            using var third = new Guest(rig, Bob);
            rig.Wait(() => third.Connected, "a reused number is a new connection");
            Check(third.End.Peer.Id == old, "test setup reuses the number");
            rig.Steam.Hint(old);
            third.Say("mine");
            rig.Wait(() => third.Heard.Contains("mine"), "traffic after reuse");

            // An older handshake that completes late does not replace a newer route.
            rig.Steam.HoldConnect = true;
            var slow = rig.Dial(Ann);
            rig.Tick();
            var fast = rig.Dial(Ann);
            rig.Tick();
            Check(slow.State == "Ended", "the newer knock replaces the pending one");
            rig.Steam.HoldConnect = false;
            rig.Steam.Complete(fast);
            rig.Tick();
            Check(fast.State == "Connected", "newest join wins");
        });

        Preview("M6 native Relay Stop cannot close a recycled dial handle before its next poll", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner(); rig.Steam.HoldConnect = true;
            using var client = new Client(rig, Ann);
            Check(client.Start(), "first native dial");
            End old = client.End;
            old.Break(dead: true);
            End successor = rig.Steam.ReuseForeign(old.Id, old.Node, old.Account, old.Remote, 0, old.Stamp + 1000);
            client.Stop();
            Check(client.Node.Disposed && successor.Closes == 0 && successor.State == "Connected",
                "Stop must not close a reused ID even when the local and remote accounts still match");
            successor.Break(dead: true);
            Check(client.Start(), "a fresh dial works after the stale cleanup");
            client.Stop();
            Check(client.End.Closes == 1, "normal Stop still closes exactly its own dial");
        });
        foreach (bool direct in new[] { false, true })
        Preview("M6 native Relay " + (direct ? "Dispose" : "CloseGuests") + " leaves another listener's recycled handle untouched", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner(); rig.Steam.HoldConnect = true;
            End stale = rig.Dial(Ann); End normal = rig.Dial(Bob);
            rig.Tick();
            Check(stale.Peer.Stamp > 0 && normal.Peer.Stamp > 0, "both guest connection stamps installed");
            End previous = stale.Peer;
            stale.Break(dead: true);
            var successor = rig.Steam.ReuseForeign(previous.Id, null, Host, Ann, 0xBEEF, previous.Stamp + 1000);
            if (direct) rig.DisposeListenerOnly();
            else rig.Stop();
            Check(successor.Closes == 0 && successor.State == "Connected", "old cleanup closed the foreign listener's handle");
            Check(normal.Peer.Closes == 1, "the still-owned connection is closed once");
            successor.Break(dead: true);
        });

        Preview("M6 native Relay releases a failed stamp whose native handle is already invalid", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            using var client = new Client(rig, Ann);
            rig.Steam.RefuseStamp = true;
            Check(!client.Start() && client.Node.Disposed && client.End.Released && client.End.Closes == 0, "an invalid dial handle requires no additional native close");
            End refused = rig.Dial(Bob);
            rig.Tick();
            Check(refused.Peer.Released && refused.Peer.Closes == 0 && refused.State == "Ended", "an invalid guest handle requires no additional native close");
        });
        Preview("M6 native Relay failed stamping never closes a newly unclaimed address", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            using var client = new Client(rig, Ann);
            rig.Steam.RefuseStamp = true;
            End successor = null;
            rig.Steam.BeforeFailedStamp = old =>
            {
                old.Break(dead: true);
                successor = rig.Steam.ReuseForeign(old.Id, old.Node, old.Account, Bob, 0, old.Stamp);
            };
            Check(!client.Start() && successor != null && successor.Closes == 0 && successor.State == "Connected",
                "a failed outgoing stamp must not close a different remote account even without a new stamp");
            successor.Break(dead: true);

            rig.Steam.BeforeFailedStamp = old =>
            {
                old.Break(dead: true);
                successor = rig.Steam.ReuseForeign(old.Id, null, Host, old.Remote, 0xBEEF, old.Stamp);
            };
            rig.Dial(Bob); rig.Tick();
            Check(successor.Listen == 0xBEEF && successor.Closes == 0 && successor.State == "Connected",
                "a failed listener stamp must not close a different native listener");
            successor.Break(dead: true);
            rig.Steam.BeforeFailedStamp = null;
        });

        Preview("M6 native Relay failed stamping never closes an identical unclaimed replacement", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            using var client = new Client(rig, Ann);
            rig.Steam.RefuseStamp = true;
            End successor = null;
            rig.Steam.BeforeFailedStamp = old =>
            {
                old.Break(dead: true);
                successor = rig.Steam.ReuseForeign(old.Id, old.Node, old.Account, old.Remote, old.Listen, old.Stamp);
            };
            Check(!client.Start(), "native stamp refused");
            bool dialUntouched = successor.Closes == 0 && successor.State == "Connected";
            successor.Break(dead: true);
            rig.Dial(Bob); rig.Tick();
            bool listenerUntouched = successor.Closes == 0 && successor.State == "Connected";
            successor.Break(dead: true);
            Check(dialUntouched && listenerUntouched, "the same native handle, account, listen and unclaimed stamp cannot prove the connection's generation");
        });

        Preview("M6 native Relay marks a freshly returned dial before polling its info", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            using var client = new Client(rig, Ann);
            rig.Steam.HideUnstampedDialInfo = true;
            Check(client.Start() && client.End.Stamp > 0, "the native dial result is the ownership proof; initial info lookup must not strand it");
            client.Stop();
            Check(client.End.Closes == 1, "the new stamped dial is still cleaned up normally");
        });

        Preview("M6 native Relay revalidates the successfully stamped caller before accepting it", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            End successor = null;
            rig.Steam.AfterStamp = old =>
            {
                if (old.Listen == 0) return;
                old.Break(dead: true);
                successor = rig.Steam.ReuseForeign(old.Id, old.Node, old.Account, old.Remote, old.Listen, old.Stamp + 1000);
                successor.State = "Connecting";
            };
            rig.Dial(Bob); rig.Tick();
            bool untouched = successor != null && !successor.Accepted && successor.Closes == 0 && successor.State == "Connecting";
            successor?.Break(dead: true);
            Check(untouched, "a positive return from SetData does not entitle us to accept a different generation");
        });

        foreach (bool overflow in new[] { false, true })
        Preview("M6 native Relay R2 closes its rejected stamped caller on " + (overflow ? "overflow callback" : "main pump"), asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            if (overflow)
                for (int i = 0; i < 256; ++i) rig.Dial(76561198000030000UL + (ulong)i);
            rig.Steam.AfterStamp = old =>
            {
                if (old.Listen != 0) old.Remote = Bob; // same native end and stamp, changed identity observation
            };
            var caller = rig.Dial(Ann);
            if (!overflow) rig.Tick();
            rig.Steam.AfterStamp = null;
            bool closed = caller.Peer.Stamp > 0 && !caller.Peer.Accepted &&
                caller.Peer.Closes == 1 && caller.State == "Ended";
            if (!closed) caller.Break(dead: true); // don't leave the red fixture open at shutdown
            rig.Steam.Hint(caller.Peer.Id);
            rig.Tick();
            Check(closed && caller.Peer.Closes == 1, "an owned but rejected caller was stranded or closed twice");
        });

        Preview("M6 native Relay R2 releases an exact stamp after a failed verification read", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            rig.Steam.AfterStamp = old => { if (old.Listen != 0) old.HideNextInfo = true; };
            var caller = rig.Dial(Ann);
            rig.Tick();
            rig.Steam.AfterStamp = null;
            bool closed = caller.Peer.Stamp > 0 && !caller.Peer.Accepted &&
                caller.Peer.Closes == 1 && caller.State == "Ended";
            if (!closed) caller.Break(dead: true);
            Check(closed, "a failed verification must retry exact ownership once before giving up cleanup");
        });

        Preview("M6 native Relay R2 verifies the claimed generation after the permission callback", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            var caller = rig.Dial(Ann);
            End successor = null;
            rig.Steam.AfterFriend = account =>
            {
                if (account != Ann || caller.Peer.Stamp <= 0) return;
                rig.Steam.AfterFriend = null;
                var previous = caller.Peer;
                previous.Break(dead: true);
                successor = rig.Steam.ReuseForeign(previous.Id, previous.Node, previous.Account,
                    previous.Remote, previous.Listen, -1);
                successor.State = "Connecting";
            };
            rig.Tick();
            bool untouched = successor != null && !successor.Accepted && successor.Closes == 0 &&
                successor.Stamp == -1 && successor.State == "Connecting";
            successor?.Break(dead: true);
            Check(untouched, "a generation recycled by permission work must not be accepted or closed");
        });

        Preview("M6 native Relay ignores an already stamped successor without claiming or closing it", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener(); rig.PublishOwner();
            var successor = rig.Dial(Ann);
            successor.Peer.Stamp = long.MaxValue;
            rig.Tick();
            Check(successor.Peer.Closes == 0 && successor.Peer.Stamp == long.MaxValue && !successor.Peer.Accepted,
                "a foreign positive stamp is not our refused unclaimed guest");
            successor.Break(dead: true);
        });

        Preview("M6 native Relay applies a lost friendship before the route and before WorldServer admission", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            rig.Steam.HoldConnect = true;
            var pending = rig.Dial(Ann);
            rig.Tick();
            Check(pending.State == "Connecting" && pending.Peer.Accepted, "accepted handshake");
            rig.Steam.Friends.Remove(Ann);
            rig.Steam.Complete(pending);
            rig.Tick();
            Check(pending.State == "Ended" && rig.Server.ConnectedPeersCount == 0, "no route after the friendship ended");

            rig.Steam.HoldConnect = false;
            rig.Steam.Friends.Add(Ann);
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "routed");
            Func<bool> allowed = rig.AdmissionLease(guest.WorldPort);
            Check(allowed != null && allowed(), "the current route is a valid source");
            rig.Steam.Friends.Remove(Ann);
            Check(!allowed(), "the lease that WorldServer rechecks before admission follows the friendship");
            guest.Say("playing");
            rig.Wait(() => guest.Heard.Contains("playing"), "the carrier itself does not cut a connected player");
            rig.Steam.Friends.Add(Ann);
            guest.End.Break(dead: false);
            rig.Wait(() => guest.End.Peer.Closes == 1, "closed");
            Check(!allowed() && rig.AdmissionLease(guest.WorldPort) == null, "an ended route is no longer a source");
        });

        Preview("M6 native Relay bounds routes and callback floods and closes what it refuses", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            var ends = new List<End>();
            for (int i = 0; i < 249; ++i)
            {
                ulong account = 76561198000020000UL + (ulong)i;
                rig.Steam.Friends.Add(account);
                ends.Add(rig.Dial(account));
            }
            rig.Tick(); rig.Tick();
            Check(ends.All(e => e.State == "Connected"), "249 routes");
            var extra = rig.Dial(Ann);
            rig.Tick();
            Check(extra.State == "Ended" && ends.All(e => e.State == "Connected"), "the 250th guest is refused and nobody is dropped");
            var again = rig.Dial(ends[5].Account);
            rig.Tick(); rig.Tick();
            Check(again.State == "Connected" && ends[5].State == "Ended", "a full listener still lets its guest reconnect");
            ends[5] = again;

            // More callers than the hint queue holds, from Steam's own thread, before the next frame.
            var flood = new List<End>();
            var pump = new Thread(() => { for (int i = 0; i < 400; ++i) flood.Add(rig.Dial(76561198000030000UL + (ulong)i)); });
            pump.Start(); pump.Join();
            Check(flood.Count(e => e.State == "Ended") >= 100, "callers over the bound are closed at once");
            rig.Tick();
            Check(flood.All(e => e.State == "Ended"), "every refused caller is closed");
            Check(ends.All(e => e.State == "Connected"), "a flood does not touch the guests");
        });

        Preview("M6 native Relay refuses a new route without a free port and keeps the old one", asm =>
        {
            using var rig = new Rig(asm, portLimit: 1);
            rig.OpenListener();
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "first route");
            var second = rig.Dial(Ann);
            rig.Tick(); rig.Tick();
            Check(second.State == "Ended" && second.Peer.Closes == 1, "no port, no route");
            guest.Say("kept");
            rig.Wait(() => guest.Heard.Contains("kept"), "the old route survives");
        });

        Preview("M6 native Relay survives refused sends and ends only on the connection state", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "join");
            foreach (string refusal in new[] { "Dropped", "ConnectionLost" })
            {
                int before = rig.Steam.Refused;
                rig.Steam.SendResult = refusal;
                guest.Say(refusal);
                rig.Wait(() => rig.Steam.Refused >= before + 3, "refused sends");
                rig.Steam.SendResult = "Sent";
                rig.Wait(() => guest.Heard.Contains(refusal), "LiteNetLib resends after " + refusal);
            }
            Check(guest.End.State == "Connected" && guest.End.Peer.Closes == 0, "the route stayed");
        });

        Preview("M6 native Relay handles Steam loss before and after the bind without stopping the world", asm =>
        {
            using (var rig = new Rig(asm))
            {
                rig.SteamMissing = true;
                Check(!rig.OpenListener() && rig.Note.Length > 0 && rig.WorldAlive, "no Steam client");
            }
            using (var rig = new Rig(asm))
            {
                rig.Steam.RefuseListen = true;
                Check(!rig.OpenListener() && rig.WorldAlive, "Steam refused the listen socket");
            }
            using (var rig = new Rig(asm))
            {
                rig.Steam.DieInListen = true;
                Check(!rig.OpenListener() && rig.WorldAlive, "Steam ended while the socket was opened");
            }
            using (var rig = new Rig(asm))
            {
                rig.OpenListener();
                rig.PublishOwner();
                using var guest = new Guest(rig, Ann);
                rig.Wait(() => guest.Connected, "join");
                rig.Steam.SignedIn = false;
                Check(!rig.Advertising, "signed out: no invitations");
                var refused = rig.Dial(Bob);
                guest.Say("offline");
                rig.Wait(() => guest.Heard.Contains("offline"), "a temporary sign-out keeps the guests");
                Check(refused.State == "Ended", "signed out: no new guests");
                rig.Steam.SignedIn = true;
                Check(rig.Advertising, "signed in again");
                using var bob = new Guest(rig, Bob);
                rig.Wait(() => bob.Connected, "new guests again");

                rig.Steam.Alive = false; // Every native handle is already gone with the client.
                rig.Tick();
                Check(!rig.Advertising && rig.Note.Length > 0 && rig.WorldAlive, "Steam ended: the world goes on");
                Check(guest.End.Peer.Closes == 0 && rig.Steam.HostNode.Disposed, "nothing is closed in a dead session");
                rig.Tick();
            }
        });

        foreach (bool menu in new[] { true, false })
        Preview("M6 native Relay " + (menu ? "Save and stop" : "a stop without the owner") +
            " delivers the server's farewell, closes only its own handles once and can repeat", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "join");
            rig.Steam.HoldConnect = true;
            var pending = rig.Dial(Bob);
            rig.Tick();
            var foreign = rig.Steam.Foreign(); // For example another mod's connection in the same process.
            rig.Steam.Hint(foreign.Id);
            rig.Tick();
            guest.Say("too late");
            Thread.Sleep(50);
            guest.Tick();
            rig.Steam.LoseUnreliable = true; // Only reliable data survives a close with linger.
            if (menu)
            {
                rig.DrainWorld();
                Check(!rig.Advertising, "a drained world is not advertised");
                var late = rig.Dial(76561198000010002UL);
                rig.PumpHost();
                Check(!rig.WorldHeard.Contains("too late"), "a drained world receives nothing");
                Check(late.State == "Ended" || !late.Peer.Accepted, "and nobody new");
            }
            rig.PollListener(); // The guest's words are in the host's queue when the world stops.
            rig.Stop();
            Thread.Sleep(50);
            rig.Server.PollEvents();
            Check(!rig.WorldHeard.Contains("too late"), "the departure carries nothing into the world");
            Check(guest.End.Peer.Closes == 1 && pending.Peer.Closes == 1 && foreign.Closes == 0, "own connections, once");
            Check(rig.Steam.HostNode.ListenCloses == 0 && !rig.HasWorld, "the world is gone; the listen socket waits for the last data");
            var knock = rig.Dial(Bob);
            rig.Steam.Hint(guest.End.Peer.Id); // Late callbacks after Stop.
            rig.Retire();
            rig.Frame();
            Check(knock.State == "Ended", "a departing listener accepts nobody");
            guest.WaitFarewell(Farewell);
            rig.Depart();
            Check(rig.Steam.HostNode.ListenCloses == 1 && rig.Steam.HostNode.Disposed, "then it closes, once");
            rig.Frame();
        });

        // The final save blocks the main thread, so everything sent meanwhile waits in the route's socket.
        foreach (bool reliable in new[] { false, true })
        Preview("M6 native Relay farewell survives a backlog of " + (reliable ? "repeated" : "plain") + " packets", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "join");
            foreach (var peer in rig.Server.ConnectedPeerList.ToArray())
                for (int i = 0; i < (reliable ? 40 : 300); i++)
                    peer.Send(new byte[900], reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            Thread.Sleep(reliable ? 1500 : 150); // The repeats of a long save outgrow a 1 MB socket.
            rig.DrainWorld();
            rig.Stop();
            guest.WaitFarewell(Farewell);
        });

        Preview("M6 native Relay gives the farewell a short, bounded time when the game closes", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "join");
            rig.DrainWorld();
            // Steam's own thread keeps sending while the game closes. This one stands in for it.
            var carried = new List<byte[]>();
            bool closed = false;
            var network = new Thread(() =>
            {
                while (!Volatile.Read(ref closed))
                {
                    Thread.Sleep(50);
                    lock (rig.Steam.Gate) while (guest.End.In.Count > 0) carried.Add(guest.End.In.Dequeue());
                }
            });
            network.Start();
            var clock = Stopwatch.StartNew();
            try { rig.Quit(); }
            finally { Volatile.Write(ref closed, true); network.Join(); }
            Check(clock.ElapsedMilliseconds < 2000, "the game does not hang on exit: " + clock.ElapsedMilliseconds);
            Check(rig.Steam.HostNode.ListenCloses == 1 && rig.Steam.HostNode.Disposed, "nothing stays open");
            lock (rig.Steam.Gate) foreach (var data in carried) guest.End.In.Enqueue(data);
            guest.WaitFarewell(Farewell);
        });

        Preview("M6 native Relay lets the next world listen while the last one still departs", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using (var guest = new Guest(rig, Ann))
            {
                rig.Wait(() => guest.Connected, "join");
                rig.Stop();
                var first = rig.Steam.HostNode;
                rig.Prepare();
                Check(rig.OpenListener() && first.Disposed && first.ListenCloses == 1 && !rig.Steam.HostNode.Disposed, "one listener at a time");
            }
            rig.PublishOwner();
            using var again = new Guest(rig, Ann);
            rig.Wait(() => again.Connected, "join the next world");
            rig.Frame();
            Check(!rig.Steam.HostNode.Disposed && rig.Advertising, "the old departure does not touch the new listener");
        });

        Preview("M6 native Relay note belongs to one world and follows the Steam sign-in", asm =>
        {
            using var rig = new Rig(asm);
            rig.SteamMissing = true;
            Check(!rig.OpenListener() && rig.Note.Length > 0, "failed start");
            rig.Stop();
            Check(rig.Note.Length > 0, "the reason stays until the next start");
            rig.SteamMissing = false;
            rig.Prepare();
            Check(rig.Note == "", "a new world starts without the old note");
            Check(rig.OpenListener(), "listen");
            rig.PublishOwner();
            using var guest = new Guest(rig, Ann);
            rig.Wait(() => guest.Connected, "join");
            Check(rig.Note == "", "nothing to report");
            rig.Steam.SignedIn = false;
            rig.Tick();
            Check(rig.Note.Contains("offline"), "Steam closed or signed out: " + rig.Note);
            guest.Say("stay");
            rig.Wait(() => guest.Heard.Contains("stay"), "guests stay");
            rig.Steam.SignedIn = true;
            rig.Tick();
            Check(rig.Note == "", "signed in again");
        });

        Preview("M6 native Relay guest shows the server's reason after Save and stop and does not reconnect", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var client = new Client(rig, Ann);
            Check(client.Start(), "dial");
            rig.Wait(() => { client.Pump(); return client.Bound && rig.Server.ConnectedPeersCount == 1; }, "join");
            client.EnterWorld();
            // The guest's game does not run a frame meanwhile, for example because it loads a scene.
            foreach (var peer in rig.Server.ConnectedPeerList.ToArray())
                for (int i = 0; i < 1000; i++) peer.Send(new byte[600], DeliveryMethod.Unreliable);
            Thread.Sleep(150);
            for (int i = 0; i < 100; i++) rig.Tick(); // Ordinary traffic that the guest has not read yet.
            rig.DrainWorld();
            rig.Stop();
            var clock = Stopwatch.StartNew();
            while (client.State == "Playing" && clock.ElapsedMilliseconds < 8000) { rig.Frame(); client.Pump(); client.PollNet(); Thread.Sleep(2); }
            Check(client.Reason == Farewell, "reason: " + client.Reason + " / " + client.Error);
            Check(client.Relay == null && !client.KeepLoss() && client.End.Closes == 1, "no route is kept for a reconnect");
            Check(!(bool)asm.GetType("SailwindCoop.Runtime.AutoReconnectController", true).GetMethod("ShouldAutoReconnect", All)
                .Invoke(null, new object[] { true, true, false, false, client.Reason, client.Error }), "no automatic reconnect");
        });

        Preview("M6 native Relay guest dials once, reports every failure and closes its handle on every path", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using (var client = new Client(rig, Ann))
            {
                rig.SteamMissing = true;
                Check(!client.Start() && client.Failures == 1, "no Steam client: one ordinary failure");
                rig.SteamMissing = false;
                rig.Steam.RefuseDial = true;
                Check(!client.Start() && client.Failures == 2, "refused dial");
                rig.Steam.RefuseDial = false;
                Check(!client.Start(recipient: Bob) && client.Failures == 3, "another account is signed in");

                rig.Steam.HoldConnect = true;
                Check(client.Start() && !client.Bound, "waiting for Steam");
                client.End.Break(dead: false);
                client.Pump();
                Check(client.Failures == 4 && client.End.Closes == 1, "Steam lost before the bind");
                Check(client.Start(), "dial");
                client.Node.Alive = false;
                client.Pump();
                Check(client.Failures == 5 && client.Node.Disposed, "Steam client ended before the bind");
                Check(client.Start(), "dial");
                client.SetConnectTimeout(0);
                client.Pump();
                Check(client.Failures == 6 && client.End.Closes == 1, "an unanswered dial ends");
                rig.Steam.HoldConnect = false;
                rig.Steam.AnswerAs = Bob;
                Check(client.Start(), "dial");
                rig.Tick(); client.Pump();
                Check(client.Failures == 7 && !client.Bound && client.End.Closes == 1, "another account answered");
                rig.Steam.AnswerAs = 0;

                Check(client.Start(), "dial");
                rig.Wait(() => { client.Pump(); return client.Bound && rig.Server.ConnectedPeersCount == 1; }, "carried to the world");
                rig.Steam.LoseUnreliable = true; // Only reliable data survives a close with linger.
                client.Stop();
                client.Stop();
                Check(client.End.Closes == 1 && client.Node.Disposed, "Stop closes once");
                rig.Wait(() => rig.Server.ConnectedPeersCount == 0 && rig.LastDisconnect == DisconnectReason.RemoteConnectionClose,
                    "the guest's farewell reaches the world before its connection closes");
                Check(client.Failures == 7, "Stop is not a failure");
            }
        });

        Preview("M6 native Relay reconnect reuses the lost route once and Stop forgets it", asm =>
        {
            using var rig = new Rig(asm);
            rig.OpenListener();
            rig.PublishOwner();
            using var client = new Client(rig, Ann);
            Check(client.Start(), "dial");
            rig.Wait(() => { client.Pump(); return client.Bound && rig.Server.ConnectedPeersCount == 1; }, "join");
            object relay = client.Relay;
            int port = client.Port;
            End lost = client.End;
            client.End.Break(dead: false);
            client.Pump();
            Check(client.Bound, "the host's last words still pass the local tunnel");
            rig.Wait(() => { client.Pump(); return !client.Bound; }, "loss");
            Check(client.Failures == 1, "one loss");
            Check(client.KeepLoss() && ReferenceEquals(client.Relay, relay), "the teardown before a reconnect keeps the lost route");
            Check(client.Start(), "reconnect");
            Check(ReferenceEquals(client.Relay, relay), "existing reconnect");
            rig.Wait(() => { client.Pump(); return client.Bound; }, "bound again");
            Check(client.Port != port && !ReferenceEquals(client.End, lost) && lost.Closes == 1, "a fresh connection and local port");
            client.Stop();
            Check(client.Relay == null && !client.KeepLoss(), "Stop forgets the route");
        });

        Preview("M6 native Relay read batch releases every record once when a delivery stops or throws", asm =>
        {
            var drain = asm.GetType("SailwindCoop.Net.PreviewRelayReadBatch", true).GetMethod("Drain", All);
            var log = new List<string>();
            Func<int, bool> wanted = i => i != 1;
            Action<int, bool> dispatch = (i, deliver) => { log.Add(i + (deliver ? "+" : "-")); if (i == 2) throw new Exception("consumer"); };
            drain.Invoke(null, new object[] { 5, wanted, dispatch });
            Check(string.Join(" ", log) == "0+ 1- 2+ 3- 4-", string.Join(" ", log));
        });

        Preview("M6 native Relay SDK bindings match the shipped Facepunch build without starting Steam", asm =>
        {
            var wrapper = asm.GetType("SailwindCoop.Net.FacepunchRelaySockets", true).GetNestedType("Wrapper", All);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(wrapper.TypeHandle);
            foreach (var field in wrapper.GetFields(All).Where(f => !f.FieldType.IsValueType))
                Check(field.GetValue(null) != null, "missing SDK member " + field.Name);
            var setData = (MethodInfo)wrapper.GetField("SetData", All).GetValue(null);
            Check(setData.Name == "SetConnectionUserData" && setData.ReturnType == typeof(bool), "stamping preserves the native success/failure result");
            Check((int)wrapper.GetField("StampOffset", All).GetValue(null) > 0, "message layout");
            Check(((Func<object>)wrapper.GetField("Current", All).GetValue(null))() == null, "Steam is not running in this check");
        });
    }

    // ---- Fake Steam -------------------------------------------------------------------------------

    private sealed class End
    {
        internal Fabric Steam;
        internal Node Node;
        internal uint Id, Listen;
        internal ulong Account, Remote; // Account: who holds this end.
        internal string State = "Connecting";
        internal long Stamp = -1;
        internal bool Accepted, Released, HideNextInfo;
        internal int Closes;
        internal End Peer;
        internal readonly Queue<byte[]> In = new Queue<byte[]>();

        internal void SendRaw(byte[] data) { lock (Steam.Gate) if (State == "Connected" && Peer.State == "Connected") Peer.In.Enqueue(data); }

        // Dead: Steam has already dropped the host's handle. Otherwise both sides see an ended connection.
        internal void Break(bool dead)
        {
            lock (Steam.Gate)
            {
                foreach (var side in new[] { this, Peer })
                {
                    side.State = "Ended";
                    if (!dead) continue;
                    side.Released = true;
                    Steam.Ends.Remove(side.Id);
                }
            }
            Steam.Hint(Peer.Id);
        }
    }

    private sealed class Fabric
    {
        internal readonly object Gate = new object();
        internal readonly HashSet<ulong> Friends = new HashSet<ulong> { Ann, Bob };
        internal readonly Dictionary<uint, End> Ends = new Dictionary<uint, End>();
        internal readonly List<string> Faults = new List<string>();
        internal bool Alive = true, SignedIn = true, HoldConnect, RefuseListen, DieInListen, RefuseDial, RefuseStamp;
        internal Action<End> BeforeFailedStamp, AfterStamp;
        internal Action<ulong> AfterFriend;
        internal bool HideUnstampedDialInfo;
        internal string SendResult = "Sent";
        internal bool LoseUnreliable;
        internal Node Listening;
        internal ulong AnswerAs;
        internal int Refused;
        internal uint NextHostHandle;
        internal Node HostNode;
        private uint _next = 100;

        internal void Fault(string text) { lock (Gate) Faults.Add(text); }

        private uint Take(uint preferred) => preferred != 0 && !Ends.ContainsKey(preferred) ? preferred : ++_next;

        internal End Connect(ulong caller, Node callerNode)
        {
            End near, far;
            lock (Gate)
            {
                near = new End { Steam = this, Node = callerNode, Account = caller, Remote = AnswerAs != 0 ? AnswerAs : Host };
                far = new End { Steam = this, Node = HostNode, Account = Host, Remote = caller, Peer = near, Listen = HostNode?.Socket ?? 0 };
                near.Peer = far;
                near.Id = Take(0); Ends[near.Id] = near;
                far.Id = Take(NextHostHandle); NextHostHandle = 0; Ends[far.Id] = far;
                if (far.Listen == 0) { near.State = far.State = "Ended"; Ends.Remove(far.Id); return near; }
            }
            Hint(far.Id);
            return near;
        }

        // A handle may have been recycled before the retired carrier polls its native status.
        internal End ReuseForeign(uint id, Node node, ulong account, ulong remote, uint listen, long stamp)
        {
            var end = new End { Steam = this, Id = id, Node = node, Listen = listen, Account = account,
                Remote = remote, State = "Connected", Stamp = stamp };
            end.Peer = end;
            lock (Gate) { Check(!Ends.ContainsKey(id), "old handle has been released"); Ends[id] = end; }
            return end;
        }
        internal End Foreign()
        {
            var end = new End { Steam = this, Listen = 0xBEEF, State = "Connected", Remote = Bob };
            end.Peer = end;
            lock (Gate) { end.Id = Take(0); Ends[end.Id] = end; }
            return end;
        }

        internal void Complete(End near) { lock (Gate) if (near.Peer.Accepted && near.State == "Connecting") near.State = near.Peer.State = "Connected"; }
        internal void Hint(uint id) => HostNode?.OnChange?.Invoke(id);
    }

    // One IRelaySockets instance. A proxy, because the interface is internal to the plugin.
    private sealed class Node : RealProxy
    {
        private readonly Fabric _steam;
        private readonly ulong _account;
        private readonly Type _info;
        internal readonly List<End> Own = new List<End>(), Lingering = new List<End>();
        internal bool Alive = true, Disposed;
        internal uint Socket;
        internal int ListenCloses;
        internal Action<uint> OnChange;

        internal Node(Assembly asm, Fabric steam, ulong account) : base(asm.GetType("SailwindCoop.Net.IRelaySockets", true))
        {
            _steam = steam;
            _account = account;
            _info = asm.GetType("SailwindCoop.Net.RelayLinkInfo", true);
        }

        private bool Live => Alive && !Disposed && (_account != Host || _steam.Alive);

        private End Mine(object handle, string call)
        {
            lock (_steam.Gate)
            {
                if (_steam.Ends.TryGetValue((uint)handle, out var end) && (end.Node == this || (end.Account == _account && end.Node == null))) return end;
                _steam.Fault(call + " on a handle that is not ours: " + handle);
                return null;
            }
        }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            var a = call.Args;
            try { return new ReturnMessage(Do(call.MethodName, a, ((MethodInfo)call.MethodBase).ReturnType), a, a.Length, call.LogicalCallContext, call); }
            catch (Exception e) { return new ReturnMessage(e, call); }
        }

        private object Do(string name, object[] a, Type result)
        {
            if (Disposed && name != "Dispose" && name != "get_Alive") _steam.Fault(name + " after Dispose");
            switch (name)
            {
                case "get_Alive": return Live;
                case "get_Account": return Live && (_account != Host || _steam.SignedIn) ? _account : 0UL;
                case "IsFriend":
                    bool friend = Live && _steam.Friends.Contains((ulong)a[0]);
                    _steam.AfterFriend?.Invoke((ulong)a[0]);
                    return friend;
                case "Listen":
                    if (_steam.RefuseListen) return 0u;
                    OnChange = (Action<uint>)a[1];
                    Socket = 7;
                    _steam.HostNode = this;
                    if (_steam.Listening != null) _steam.Fault("two listeners on one port");
                    _steam.Listening = this;
                    if (_steam.DieInListen) _steam.Alive = false;
                    return Socket;
                case "Dial":
                    if (_steam.RefuseDial) return 0u;
                    var dialed = _steam.Connect(_account, this);
                    Own.Add(dialed);
                    return dialed.Id;
                case "TryInfo":
                    object info = Activator.CreateInstance(_info);
                    bool known;
                    lock (_steam.Gate)
                    {
                        known = Live && _steam.Ends.TryGetValue((uint)a[0], out var seen) && !seen.Released &&
                            !(_steam.HideUnstampedDialInfo && seen.Listen == 0 && seen.Stamp <= 0);
                        if (known)
                        {
                            _steam.Ends.TryGetValue((uint)a[0], out seen);
                            if (seen.HideNextInfo)
                            {
                                seen.HideNextInfo = false;
                                a[1] = info;
                                return false;
                            }
                            _info.GetField("Link", All).SetValue(info, Enum.Parse(_info.GetField("Link", All).FieldType, seen.State));
                            _info.GetField("Account", All).SetValue(info, seen.Remote);
                            _info.GetField("Listen", All).SetValue(info, seen.Listen);
                            _info.GetField("Stamp", All).SetValue(info, seen.Stamp);
                        }
                    }
                    a[1] = info;
                    return known;
                case "TryStamp":
                    var stamped = Mine(a[0], name);
                    if (_steam.RefuseStamp)
                    {
                        if (_steam.BeforeFailedStamp != null) _steam.BeforeFailedStamp(stamped);
                        else stamped?.Break(dead: true); // Native SetConnectionUserData returns false for invalid handles.
                        return false;
                    }
                    if (stamped == null) return false;
                    stamped.Stamp = (long)a[1];
                    _steam.AfterStamp?.Invoke(stamped);
                    return true;
                case "Accept":
                    var accepted = Mine(a[0], name);
                    if (accepted == null || accepted.State != "Connecting") return false;
                    accepted.Accepted = true;
                    if (!_steam.HoldConnect) _steam.Complete(accepted.Peer);
                    return true;
                case "Send":
                    var from = Mine(a[0], name);
                    string outcome = from?.State != "Connected" ? "ConnectionLost" : _steam.SendResult;
                    if (outcome == "Sent" && _steam.LoseUnreliable && !(a.Length > 3 && (bool)a[3])) { }
                    else if (outcome == "Sent") { var copy = new byte[(int)a[2]]; Buffer.BlockCopy((byte[])a[1], 0, copy, 0, copy.Length); from.SendRaw(copy); }
                    else _steam.Refused++;
                    return Enum.Parse(result, outcome);
                case "Receive":
                    var to = Mine(a[0], name);
                    if (to == null) return -1;
                    int taken = 0;
                    for (; taken < 8; ++taken)
                    {
                        byte[] data;
                        lock (_steam.Gate) { if (to.In.Count == 0) break; data = to.In.Dequeue(); }
                        if (to.Stamp != (long)a[1]) continue;
                        IntPtr native = Marshal.AllocHGlobal(data.Length);
                        try { Marshal.Copy(data, 0, native, data.Length); ((Delegate)a[2]).DynamicInvoke(native, data.Length); }
                        finally { Marshal.FreeHGlobal(native); }
                    }
                    return taken;
                case "Close":
                    if (!Live) return null; // Like the SDK adapter: the client that owned the handles is gone.
                    var closed = Mine(a[0], name);
                    if (closed == null) return null;
                    lock (_steam.Gate)
                    {
                        closed.Closes++;
                        if (closed.Listen != 0) Lingering.Add(closed);
                        closed.Released = true;
                        closed.State = "Ended";
                        _steam.Ends.Remove(closed.Id);
                        if (closed.Peer.State != "Ended") closed.Peer.State = "Ended";
                    }
                    return null;
                case "CloseListen":
                    if (!Live) return null;
                    if ((uint)a[0] != Socket) _steam.Fault("closed another listener");
                    ListenCloses++;
                    if (_steam.Listening == this) _steam.Listening = null;
                    lock (_steam.Gate)
                    {
                        // "All the connections that were accepted on the listen socket are closed ungracefully."
                        foreach (var end in Lingering) end.Peer.In.Clear();
                        foreach (var end in _steam.Ends.Values.Where(e => e.Listen == Socket).ToArray())
                        {
                            if (end.Stamp > 0) _steam.Fault("a guest was still open when its listener closed");
                            end.State = end.Peer.State = "Ended"; end.Released = true; _steam.Ends.Remove(end.Id);
                        }
                    }
                    return null;
                case "Dispose":
                    if (Disposed) _steam.Fault("disposed twice");
                    if (Live)
                    {
                        if (Socket != 0 && ListenCloses != 1) _steam.Fault("listener closed " + ListenCloses + " times");
                        foreach (var end in Own) if (!end.Released) _steam.Fault("dial handle leaked");
                    }
                    Disposed = true;
                    return null;
                default: throw new NotSupportedException(name);
            }
        }
    }

    // ---- Real host controller, real loopback UDP ----------------------------------------------------

    internal static void VerifyMixedEverLive(Assembly asm)
    {
        using var rig = new Rig(asm, mixed: true);
        Check(!rig.ClassifyLocal(30022), "staged mixed listener must refuse unknown loopback");
        Check(rig.OpenStandardMixedListener(), "native mixed listener opened");
        rig.PublishOwner();
        Check(rig.Advertising && !rig.ClassifyLocal(30022), "live listener must refuse unknown loopback");
        using var guest = new Guest(rig, Ann);
        rig.Wait(() => guest.Connected && rig.Server.ConnectedPeersCount == 1, "one real relay route");
        int retiredPort = guest.WorldPort;
        Check(retiredPort > 0 && rig.ClassifyLocal(retiredPort, relay: true), "known route is classified as relay");
        rig.Steam.Alive = false;
        rig.Tick();
        Check(!rig.Advertising && !rig.OpenStandardMixedListener() && !rig.ClassifyLocal(30022) && !rig.ClassifyLocal(retiredPort),
            "loss of an ever-live listener must not allow unknown or retired loopback routes through direct admission");
    }

    private sealed class Rig : IDisposable
    {
        internal readonly Assembly Asm;
        internal readonly Fabric Steam = new Fabric();
        internal readonly NetManager Server;
        internal readonly List<Guest> Guests = new List<Guest>();
        internal readonly Dictionary<string, int> Sources = new Dictionary<string, int>(); // What the world sees.
        internal bool SteamMissing;
        internal ulong Opening = Host;
        internal Node LastNode;
        internal DisconnectReason? LastDisconnect;
        private readonly string _temp = Path.Combine(Path.GetTempPath(), "m6n-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        private readonly IDisposable _profile;
        private readonly Type _type;
        private readonly object _host;
        private readonly EmbeddedRelayIntegrationTests.SeededWorld _world;
        private readonly int _portLimit;
        private readonly bool _mixed;
        private object _ticket, _admission;
        internal readonly List<string> WorldHeard = new List<string>();
        private readonly FieldInfo _open;
        private readonly object _realOpen;
        private object _link;
        private long _join;
        private bool _ownerCurrent;

        internal Rig(Assembly asm, int portLimit = int.MaxValue, bool mixed = false)
        {
            Asm = asm;
            Directory.CreateDirectory(_temp);
            _type = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true);
            _open = asm.GetType("SailwindCoop.Net.RelaySockets", true).GetField("Open", All);
            _realOpen = _open.GetValue(null);

            var events = new EventBasedNetListener();
            Server = new NetManager(events) { IPv6Enabled = false, UpdateTime = 5, ChannelsCount = 4 };
            events.ConnectionRequestEvent += r => { if (r.Data.TryGetString(out string key)) Sources[key] = r.RemoteEndPoint.Port; r.Accept(); };
            events.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                byte[] data = reader.GetRemainingBytes();
                if (new NetDataReader(data).TryGetString(out string text)) WorldHeard.Add(text);
                peer.Send(data, DeliveryMethod.ReliableOrdered);
                reader.Recycle();
            };
            events.PeerDisconnectedEvent += (peer, why) => LastDisconnect = why.Reason;
            Check(Server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "world socket");

            var iface = asm.GetType("SailwindCoop.Net.IRelaySockets", true);
            Func<object> next = () => SteamMissing ? null : (LastNode = new Node(asm, Steam, Opening)).GetTransparentProxy();
            _open.SetValue(null, Expression.Lambda(typeof(Func<>).MakeGenericType(iface),
                Expression.Convert(Expression.Invoke(Expression.Constant(next)), iface)).Compile());

            _world = EmbeddedRelayIntegrationTests.SeedOwnedWorld(asm, _temp, 3);
            _portLimit = portLimit;
            _mixed = mixed;
            _host = Activator.CreateInstance(_type);
            Prepare();
            var slots = asm.GetType("SailwindCoop.Runtime.LocalInstanceSlot", true);
            slots.GetMethod("InitializeFromCommandLine", All).Invoke(null,
                new object[] { Array.Empty<string>(), Path.Combine(_temp, "locks"), _temp, _temp, null });
            _profile = (IDisposable)slots.GetMethod("ReadActiveOwnerLease", All).Invoke(null, null);
            Check(_profile != null, "isolated relay test profile");
        }

        // Open, bind and stage the world. Again after Stop, like the next Host of the same process.
        internal void Prepare()
        {
            var asm = Asm;
            var world = _world;
            int portLimit = _portLimit;
            _link = null;
            object[] prepare = { world.Directory, world.Select(), null };
            Check((bool)Call("TryPrepareCanonicalCandidate", prepare) && (bool)Call("TryOpenCanonicalCandidate", prepare[2]), "open world");
            _ticket = prepare[2];
            object candidates = _type.GetField("_startCandidates", All).GetValue(_host);
            object[] bind = _mixed ? new object[] { _ticket, world.OwnerId, world.OwnerPublicKey, 0, false, "T07", 0, null }
                : new object[] { _ticket, world.OwnerId, world.OwnerPublicKey, 0, null };
            Check((bool)candidates.GetType().GetMethod(_mixed ? "TryBindOwnerLanWithGuests" : "TryBindOwnerLoopbackWithLocalGuests", All)
                .Invoke(candidates, bind), "UDP bind");
            _admission = bind[bind.Length - 1];

            // The carrier leads to the echo server, so the check needs no signed world join.
            var adapterType = asm.GetType("SailwindCoop.Net.EmbeddedRelayAdapter", true);
            var portType = asm.GetType("SailwindCoop.Net.EmbeddedRelayWorldPort", true);
            var portFace = asm.GetType("SailwindCoop.Net.IEmbeddedWorldDatagrams", true);
            int opened = 0;
            object buffer = adapterType.GetField("WorldReceiveBuffer", All).GetValue(null);
            Func<object> openPort = () => ++opened > portLimit ? null : Activator.CreateInstance(portType, All, null, new object[] { Server.LocalPort, buffer }, null);
            var clock = Stopwatch.StartNew();
            Func<object> create = () => Activator.CreateInstance(adapterType, All, null, new object[] {
                Expression.Lambda(typeof(Func<>).MakeGenericType(portFace), Expression.Convert(Expression.Invoke(Expression.Constant(openPort)), portFace)).Compile(),
                (Func<long>)(() => clock.ElapsedMilliseconds) }, null);
            var endpoint = Expression.Parameter(typeof(IPEndPoint));
            var factory = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(IPEndPoint), adapterType),
                Expression.Convert(Expression.Invoke(Expression.Constant(create)), adapterType), endpoint).Compile();
            var bindingType = adapterType.GetNestedType("Binding", All);
            var binding = Expression.Parameter(bindingType);
            Func<ulong, bool> friend = Steam.Friends.Contains;
            var policy = Expression.Lambda(typeof(Func<,>).MakeGenericType(bindingType, typeof(bool)),
                Expression.Invoke(Expression.Constant(friend), Expression.Field(binding, "Account")), binding).Compile();
            Check((bool)Call("TryStageSteamRelay", _ticket, (int)bind[bind.Length - 2], _admission, !_mixed, factory, policy), "stage");
        }

        internal object Call(string name, params object[] args)
        {
            try { return _type.GetMethod(name, All).Invoke(_host, args); }
            catch (TargetInvocationException e) { throw new Exception(name + ": " + e.InnerException, e.InnerException); }
        }

        internal bool OpenListener() { Opening = Host; return (bool)Call("TryOpenPrivateRelayListener", _ticket); }
        internal bool OpenStandardMixedListener()
        {
            Opening = Host;
            var finish = _type.GetMethod("TryStartStandardRelayListener", All);
            var wanted = Enum.Parse(_type.GetNestedType("StandardOwnerAudience", All), "DirectAndSteamFriends");
            var open = Delegate.CreateDelegate(finish.GetParameters().Last().ParameterType, _host, _type.GetMethod("TryOpenPrivateRelayListener", All));
            return (bool)finish.Invoke(_host, new object[] { wanted, _ticket, open });
        }
        internal bool ClassifyLocal(int port, bool? relay = null)
        {
            var classifier = (Delegate)_admission.GetType().GetField("_guestClassifier", All).GetValue(_admission);
            object[] args = { IPAddress.Loopback, port, null };
            return (bool)classifier.DynamicInvoke(args) && (!relay.HasValue || (bool)args[2].GetType().GetField("IsRelay", All).GetValue(args[2]) == relay.Value);
        }
        internal bool Advertising => (bool)_type.GetProperty("SteamRelayActive", All).GetValue(_host);
        internal string Note => (string)_type.GetProperty("SteamRelayNote", All).GetValue(_host);
        internal bool WorldAlive => (bool)_type.GetProperty("HasStagedSteamRelay", All).GetValue(_host) &&
            !(bool)_type.GetProperty("RecoveryRequired", All).GetValue(_host);

        internal void PublishOwner()
        {
            var preparation = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(_type.GetNestedType("StandardOwnerPreparation", All));
            _type.GetNestedType("OwnerPreparation", All).GetField("Candidate", All).SetValue(preparation, _ticket);
            var ctor = _type.GetNestedType("StandardOwnerLink", All).GetConstructors(All).Single();
            _link = ctor.Invoke(new[] { preparation, null, 1, (object)++_join });
            _type.GetNestedType("OwnerLink", All).GetField("Published", All).SetValue(_link, true);
            _type.GetField("_activeOwnerLink", All).SetValue(_host, _link);
            _type.GetField("_ownerPreparation", All).SetValue(_host, preparation);
            _ownerCurrent = true;
            Check((bool)Call("TryConfirmPublishedOwnerRelay", _link, (Func<bool>)(() => _ownerCurrent)), "publish the owner");
        }

        internal void WithdrawOwner() => Check((bool)Call("WithdrawSteamRelayOwner", _link), "withdraw");
        internal void Retire() => Call("RetireSteamRelay", _ticket);
        internal void PumpHost() { Call("PumpSteamRelayToWorld", _link); Server.PollEvents(); }
        // TickRealtime itself reads Unity's clock. That it runs this first is checked on the compiled code.
        internal void Frame() => _type.GetMethod("PollPrivateRelayDeparture", All)?.Invoke(_host, null);
        internal bool HasWorld => (bool)Candidates.GetType().GetProperty("HasCandidate", All).GetValue(Candidates);
        private object Candidates => _type.GetField("_startCandidates", All).GetValue(_host);
        private object World => Candidates.GetType().GetField("_host", All).GetValue(Candidates);

        // The real final save of the real world. The echo server stands in for its peers and says the same.
        internal void DrainWorld()
        {
            object stop = Candidates.GetType().GetMethod("GetMenuStopTarget", All).Invoke(Candidates, new[] { _ticket });
            object[] args = { true, null, null };
            object world = World;
            Check((bool)stop.GetType().GetMethod("TryPrepare", All).Invoke(stop, null) &&
                (bool)world.GetType().GetMethod("TrySaveAndDrainForMenu", All).Invoke(world, args), "final save: " + args[2]);
            SayFarewell();
            _drained = true;
        }

        private bool _drained;

        private void SayFarewell()
        {
            var type = Asm.GetType("SailwindCoop.Net.DisconnectMsg", true);
            object message = Activator.CreateInstance(type);
            type.GetField("Reason", All).SetValue(message, Farewell);
            var write = Asm.GetType("SailwindCoop.Net.Protocol", true).GetMethods(All)
                .Single(m => m.Name == "Write" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsInstanceOfType(message));
            var writer = (NetDataWriter)write.Invoke(null, new[] { message });
            foreach (var peer in Server.ConnectedPeerList.ToArray()) peer.Disconnect(writer);
        }

        // The controller's own release. A world that is not drained yet saves and drains inside it.
        internal void Stop()
        {
            if (!_drained)
            {
                object events = World.GetType().GetProperty("Events", All)?.GetValue(World) ?? World.GetType().GetField("Events", All).GetValue(World);
                var written = Asm.GetType("SailwindCoop.Server.Contracts.CheckpointWrittenEvent", true);
                var arg = Expression.Parameter(written);
                var handler = Expression.Lambda(typeof(Action<>).MakeGenericType(written),
                    Expression.Invoke(Expression.Constant((Action)SayFarewell)), arg).Compile();
                var subscribe = events.GetType().GetMethods(All).Single(m => m.Name == "Subscribe" && m.GetParameters().Length == 4).MakeGenericMethod(written);
                subscribe.Invoke(events, new object[] { handler, Enum.ToObject(subscribe.GetParameters()[1].ParameterType, 0), null, null });
            }
            _drained = false;
            Check((bool)Call("TryCancelCanonicalCandidate", _ticket), "release the world");
        }

        internal void Quit() => ((IDisposable)_host).Dispose();

        internal void Depart()
        {
            var clock = Stopwatch.StartNew();
            while (!Steam.HostNode.Disposed && clock.ElapsedMilliseconds < 8000) { Frame(); Thread.Sleep(5); }
        }

        // What WorldServer asks about the source of a new connection.
        internal Func<bool> AdmissionLease(int port)
        {
            var classify = (Delegate)_admission.GetType().GetField("_guestClassifier", All).GetValue(_admission);
            object[] args = { IPAddress.Loopback, port, null };
            return (bool)classify.DynamicInvoke(args) ? (Func<bool>)args[2].GetType().GetField("StillAllowed", All).GetValue(args[2]) : null;
        }

        internal End Dial(ulong account) => Steam.Connect(account, null);

        internal void Tick()
        {
            if (_link != null)
            {
                Call("PumpSteamRelayToWorld", _link);
                Server.PollEvents();
                Call("FlushSteamRelayToGuests", _link);
            }
            else PollListener();
            foreach (var guest in Guests) guest.Tick();
        }

        internal void DisposeListenerOnly()
        {
            var field = _type.GetField("_nativeRelayListener", All);
            var listener = (IDisposable)field.GetValue(_host);
            field.SetValue(_host, null);
            listener.Dispose();
        }
        internal void PollListener()
        {
            object listener = _type.GetField("_nativeRelayListener", All).GetValue(_host);
            listener?.GetType().GetMethod("Poll", All).Invoke(listener, null);
        }

        internal void Wait(Func<bool> done, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                Check(clock.ElapsedMilliseconds < 8000, "timed out: " + what);
                Tick();
                Thread.Sleep(2);
            }
        }

        public void Dispose()
        {
            try
            {
                if (HasWorld) Stop();
                ((IDisposable)_host).Dispose();
                Check(Steam.HostNode?.Disposed != false, "the controller leaves no listener behind");
                Check(Steam.Faults.Count == 0, "Steam misuse: " + string.Join("; ", Steam.Faults.Distinct()));
            }
            finally
            {
                _open.SetValue(null, _realOpen);
                _profile.Dispose();
                Server.Stop();
                Directory.Delete(_temp, true);
            }
        }
    }

    // A remote player's machine: a real LiteNetLib client behind the shared guest carrier.
    private sealed class Guest : IDisposable
    {
        internal readonly End End;
        internal readonly List<string> Heard = new List<string>();
        private readonly Rig _rig;
        private readonly NetManager _net;
        private readonly EmbeddedRelayClient _relay = EmbeddedRelayClient.ForBoundLocalClient();
        private readonly EmbeddedRelayClient.Attempt _attempt;
        private readonly object _lifetime = new object();
        private EmbeddedRelayClient.Binding _binding;
        private NetPeer _peer;
        private bool _frozen;
        private string _farewell;

        internal bool Connected => _peer?.ConnectionState == ConnectionState.Connected;
        internal int WorldPort => _rig.Sources[_key];
        private readonly string _key = Guid.NewGuid().ToString("N");

        internal Guest(Rig rig, ulong account)
        {
            _rig = rig;
            var events = new EventBasedNetListener();
            events.NetworkReceiveEvent += (p, reader, c, m) => { Heard.Add(reader.GetString()); reader.Recycle(); };
            events.PeerDisconnectedEvent += (p, why) => {
                if (why.AdditionalData.EndOfData) { _farewell = why.Reason.ToString(); return; }
                why.AdditionalData.GetByte(); // The message type.
                _farewell = why.AdditionalData.GetString();
            };
            _net = new NetManager(events) { IPv6Enabled = false, UpdateTime = 5, ChannelsCount = 4 };
            Check(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "guest socket");
            Check(EmbeddedSteamRelayTarget.TryCreate(Host, 0, out var target) && _relay.TryBegin(target,
                new IPEndPoint(IPAddress.Loopback, _net.LocalPort), null, () => _net.IsRunning, (a, b) => { }, out _attempt), "guest attempt");
            End = rig.Dial(account);
            rig.Guests.Add(this);
        }

        internal void Freeze() => _frozen = true;

        internal void Say(string text)
        {
            var writer = new NetDataWriter();
            writer.Put(text);
            _peer.Send(writer, DeliveryMethod.ReliableOrdered);
        }

        internal void Tick()
        {
            if (_frozen) return;
            if (_binding == null && End.State == "Connected")
            {
                Check(_relay.TryBind(_attempt, _lifetime, End.Id, Host, () => true, (data, length) =>
                {
                    var copy = new byte[length];
                    Buffer.BlockCopy(data, 0, copy, 0, length);
                    End.SendRaw(copy);
                    return EmbeddedRelaySendResult.Sent;
                }, out _binding) && _relay.TryGetLoopbackEndpoint(_binding, out var endpoint), "guest tunnel");
                _relay.TryGetLoopbackEndpoint(_binding, out endpoint);
                _peer = _net.Connect(endpoint, _key);
            }
            while (_binding != null)
            {
                byte[] data;
                lock (_rig.Steam.Gate) { if (End.In.Count == 0) break; data = End.In.Dequeue(); }
                var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                try { _relay.FromSteam(_binding, _lifetime, End.Id, pin.AddrOfPinnedObject(), data.Length); }
                finally { pin.Free(); }
            }
            if (_binding != null) _relay.Pump(_binding);
            _net.PollEvents();
        }

        internal void WaitFarewell(string expected)
        {
            var clock = Stopwatch.StartNew();
            while (_farewell == null && clock.ElapsedMilliseconds < 3000) { Tick(); Thread.Sleep(2); }
            Check(_farewell == expected, "farewell: " + (_farewell ?? "none"));
        }

        public void Dispose() { _rig.Guests.Remove(this); _relay.Stop(_attempt); _net.Stop(); }
    }

    // The plugin's own DedicatedClientSession. Its handshake needs Unity, so only the carrier is driven.
    private sealed class Client : IDisposable
    {
        private readonly Rig _rig;
        private readonly ulong _account;
        private readonly Type _type;
        private readonly object _session, _target;
        private readonly FieldInfo _loading;
        private readonly bool _wasLoading;
        internal Node Node { get; private set; }
        internal int Failures { get; private set; }
        internal End End => Node.Own.Single();

        internal Client(Rig rig, ulong account)
        {
            _rig = rig;
            _account = account;
            _type = rig.Asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            // While the game loads, Stop leaves the staged save file alone. Without this it asks Unity for its path.
            _loading = Assembly.Load("Assembly-CSharp").GetType("GameState", true).GetField("currentlyLoading", All);
            _wasLoading = (bool)_loading.GetValue(null);
            _loading.SetValue(null, true);
            _session = Activator.CreateInstance(_type, Activator.CreateInstance(rig.Asm.GetType("SailwindCoop.Sync.CoopSessionContext", true)), null, null, null);
            Set("_identity", rig.Asm.GetType("SailwindCoop.WorldServer.IdentityCrypto", true).GetMethod("GenerateIdentity", All).Invoke(null, null));
            Func<double> now = () => 0;
            Set("_joinAttempt", Activator.CreateInstance(rig.Asm.GetType("SailwindCoop.Runtime.DedicatedJoinAttempt", true), All, null, new object[] { now }, null));
            object[] target = { Host, 0, null };
            rig.Asm.GetType("SailwindCoop.Net.EmbeddedSteamRelayTarget", true).GetMethod("TryCreate", All).Invoke(null, target);
            _target = target[2];
            var finished = _type.GetField("OnJoinFinished", All);
            var result = finished.FieldType.GetGenericArguments()[0];
            var arg = Expression.Parameter(result);
            Action<string> record = outcome => { if (outcome == "Failed" || outcome == "TimedOut") Failures++; };
            finished.SetValue(_session, Expression.Lambda(finished.FieldType, Expression.Invoke(Expression.Constant(record),
                Expression.Call(Expression.PropertyOrField(arg, "Outcome"), typeof(object).GetMethod("ToString"))), arg).Compile());
        }

        private object Get(string field) => _type.GetField(field, All).GetValue(_session);
        private void Set(string field, object value) => _type.GetField(field, All).SetValue(_session, value);
        private object Call(string name, params object[] args)
        {
            try { return _type.GetMethod(name, All).Invoke(_session, args); }
            catch (TargetInvocationException e) { throw new Exception(name + ": " + e.InnerException, e.InnerException); }
        }

        internal bool Bound => Get("_embeddedRelayBinding") != null;
        internal object Relay => Get("_embeddedRelayClient");
        internal int Port => (int)_type.GetProperty("Port", All).GetValue(_session);

        internal bool Start(ulong recipient = 0)
        {
            _rig.Opening = _account;
            _rig.LastNode = null;
            bool started = (bool)Call("StartPrivateRelayDial", _target, recipient == 0 ? _account : recipient, "Ann", "npc:auto", 0, "");
            Node = _rig.LastNode;
            Check(started || Node == null || Node.Disposed, "a failed start releases Steam");
            return started;
        }

        internal void SetConnectTimeout(long ms)
        {
            object dial = Get("_privateRelayDial");
            dial.GetType().GetField("ConnectTimeoutMs", All).SetValue(dial, ms);
        }

        internal void Pump() => Call("PumpEmbeddedRelay");
        internal string State => _type.GetProperty("State", All).GetValue(_session).ToString();
        internal string Reason => (string)_type.GetProperty("LastDisconnectReason", All).GetValue(_session);
        internal string Error => (string)_type.GetProperty("LastError", All).GetValue(_session);

        // The signed handshake asks Unity for the game version. It is covered by the WorldServer checks.
        internal void EnterWorld()
        {
            var state = _type.GetProperty("State", All);
            state.SetValue(_session, Enum.Parse(state.PropertyType, "Playing"));
            // Take the "connected" event out of the queue. In this state its handler starts no login.
            _rig.Wait(() =>
            {
                Pump();
                PollNet();
                return ((NetManager)Get("_net"))?.FirstPeer?.ConnectionState == ConnectionState.Connected;
            }, "the guest's client connects");
        }

        internal void PollNet() => ((NetManager)Get("_net"))?.PollEvents();
        internal void Stop() => Call("Stop", "test", false, false);
        internal bool KeepLoss() => (bool)Call("StopKeepingPrivateRelayLoss", "dedicated-disconnected", true, false);
        public void Dispose()
        {
            try { Call("Dispose"); }
            finally { _loading.SetValue(null, _wasLoading); }
            Check(Node == null || Node.Disposed, "the session releases Steam");
        }
    }
}
