using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;

// The author sample's paid actions when the world, the author's own code, the origin or the disk do not cooperate.
internal static partial class Program
{
    private static readonly Vector3 TradeShore = new Vector3(2f, 0f, 2f);

    private static void InTradeWorld(string tempRoot, string name, Action<TradeWorld, Func<Trader>> body, Dictionary<string, string> disk = null)
    {
        ClientIdentity who = IdentityCrypto.GenerateIdentity();
        Vector3 origin = Bridge.Origin;
        disk = disk ?? new Dictionary<string, string>();
        Trader now = null;
        uint sid = 20;
        using (var world = new TradeWorld(tempRoot, name))
            try
            {
                body(world, () =>
                {
                    // A closed game: the connection and everything in memory are gone, the saved notes are not.
                    if (now != null) { now.Game.Connected = false; now.Game.Dispose(); world.Host.OnPeerDisconnected(sid, "closed"); }
                    now = world.Join(++sid, who, TradeShore, disk);
                    world.Host.Database.Players[who.PlayerId].Currencies[0] = 1000;
                    return now;
                });
            }
            finally { now?.Game.Dispose(); Bridge.Origin = origin; }
    }

    private static int MarkRequests(TradeWorld w) => w.Host.Database.Sidecars.Where(s => s.Key.StartsWith("mod_ops_v1_")).Sum(s => s.Value.Length);

    private static void TestModApiV5AuthorMarkPaused(string tempRoot) => InTradeWorld(tempRoot, "v5-author-paused", (w, start) =>
    {
        Trader a = start();
        w.Host.EnvironmentService.SetPaused(true);
        a.Run(600);
        Assert(!a.Actions.Ready && a.Game.Operations is SailwindCoop.ModApi.ModWorldOperationsClient { UnresolvedCount: 1 }, "A pause leaves one open request");
        Assert(a.Game.Offers < 20, "It is repeated ever more rarely: " + a.Game.Offers);
        w.Host.EnvironmentService.SetPaused(false);
        a.Run(130);
        Assert(a.Actions.Ready, "The world is marked after the pause");
        Assert(a.Actions.TryBuyPlace("harbour-house", 0, 500, a.Game.Player, out _), "Buying works");
        a.Run(2);
        Assert(w.Money(a) == 500 && a.Done.Single().Status == 0, "One charge");
    });

    private static void TestModApiV5AuthorMarkDenied(string tempRoot) => InTradeWorld(tempRoot, "v5-author-denied", (w, start) =>
    {
        Trader a = start();
        int before = MarkRequests(w);
        using (w.Host.Economy.RegisterModWorldRecipe(a.Game.ModId, 1, terms => null)) // The server's own rule refuses everything.
            a.Run(600);
        int once = MarkRequests(w) - before;
        Assert(once > 0 && once < 400 && a.Game.Offers == 1 && !a.Actions.Ready, "One refusal is recorded: " + once + " bytes, " + a.Game.Offers + " offers");
        int asked = a.Game.Questions;
        a.Run(200);
        Assert(a.Game.Offers == 1 && a.Game.Questions == asked && a.Actions.Unfinished == 0, "A refusal is final for this session");
    });

    private static void TestModApiV5AuthorHandler(string tempRoot) => InTradeWorld(tempRoot, "v5-author-handler", (w, start) =>
    {
        Trader a = start();
        a.Run(8);
        w.Give(920, a.Game.Player, TradeShore);
        a.Handler = () => throw new InvalidOperationException("The author's own code fails");
        Assert(a.Actions.TryExchange(920, 80, 82, null, TradeShore, out Guid id), "An exchange");
        a.Run(400);
        Assert(a.Actions.Unfinished == 1 && a.Done.Count > 1 && a.Done.Count < 15 && a.Game.Faults == a.Done.Count, "The result is kept and offered again, not every tick: " + a.Done.Count);
        uint[] made = a.Done[0].Created;
        Assert(made.Length == 2 && a.Done.All(d => d.Id == id && d.Status <= 1 && d.Created.SequenceEqual(made)) && w.Gone(920), "Each time it is the same result");

        // The game is closed before the author's code succeeds.
        Trader b = start();
        b.Run(40);
        Assert(b.Done.Count == 1 && b.Done[0].Id == id && b.Done[0].Created.SequenceEqual(made) && b.Actions.Unfinished == 0, "The next game brings the same two items");
        b.Run(100);
        Trader c = start();
        c.Run(60);
        Assert(b.Done.Count == 1 && c.Done.Count == 0 && c.Actions.Unfinished == 0, "Then it is finished");
    });

    private static void TestModApiV5AuthorOrigin(string tempRoot) => InTradeWorld(tempRoot, "v5-author-origin", (w, start) =>
    {
        Trader a = start();
        a.Run(8);
        Bridge.Origin = new Vector3(1000f, 0f, 0f);
        w.Give(930, a.Game.Player, TradeShore); w.Give(931, a.Game.Player, TradeShore);
        var shore = new Vector3(500.3f, 2.1f, 7.7f);

        // The request is lost, and the origin moves before the repeat.
        a.Game.LoseRequests = true;
        Assert(a.Actions.TryExchange(930, 80, 82, null, shore, out _), "An exchange that is lost");
        a.Run(5);
        Bridge.Origin = new Vector3(6000.7f, 0f, 0f);
        a.Game.LoseRequests = false;
        a.Run(120);
        Assert(a.Actions.Unfinished == 0 && a.Done.Single().Status == 0 && w.Gone(930), "The repeat goes out from the new origin");
        float x = w.Host.Database.Items[a.Done[0].Created[0]].LocalPos.x;
        Assert(Math.Abs(x - 1500.3f) < 0.01f, "At the first place: " + x);

        // The same in a new game process, once lost on the way there and once on the way back.
        w.Give(932, a.Game.Player, TradeShore);
        a.Game.LoseReplies = true;
        Assert(a.Actions.TryExchange(931, 80, 82, null, shore, out Guid arrived), "An exchange whose answer is lost");
        a.Game.LoseRequests = true;
        Assert(a.Actions.TryExchange(932, 80, 82, null, shore, out Guid lost), "And one that never arrives");
        Trader b = start();
        Bridge.Origin = new Vector3(-31234.9f, 0f, 0f);
        int items = w.Items;
        b.Game.LoseReplies = true;
        b.Run(35);
        Bridge.Origin = new Vector3(777.1f, 0f, 0f);
        b.Run(60);
        b.Game.LoseReplies = false;
        b.Run(150);
        Assert(b.Actions.Unfinished == 0 && b.Done.Count == 2 && b.Done.All(d => d.Status <= 1) && b.Done.Select(d => d.Id).OrderBy(i => i).SequenceEqual(new[] { arrived, lost }.OrderBy(i => i)),
            "Both are finished by the new game: " + string.Join(";", b.Done));
        Assert(w.Items == items + 1 && w.Gone(931) && w.Gone(932), "Each exchange happened once");
    });

    private static void TestModApiV5AuthorNotStarted(string tempRoot) => InTradeWorld(tempRoot, "v5-author-notstarted", (w, start) =>
    {
        Trader a = start();
        a.Run(8);
        Assert(!a.Actions.TryExchange(99999, 80, 82, null, TradeShore, out Guid none) && none == Guid.Empty && a.Actions.Unfinished == 0, "An exchange that cannot be sent is not started");
        a.SavesLeft = 1; // The note is written, but cannot be taken back.
        bool started = a.Actions.TryExchange(99999, 80, 82, null, TradeShore, out Guid id);
        Assert(started && id != Guid.Empty && a.Actions.Unfinished == 1, "A note that stays on the disk may still run, so it counts as started");
        a.SavesLeft = int.MaxValue;
        a.Run(100);
        Assert(a.Done.Count == 1 && a.Done[0].Id == id && a.Done[0].Status == 3 && a.Actions.Unfinished == 0, "Its outcome is reported like any other: " + string.Join(";", a.Done));
    });
}
