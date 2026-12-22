using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenWorldSample;
using SailwindCoop.ModBridge;

internal static partial class Program
{
    private static SavedActionsFile TradeFile(string folder, Guid player, List<string> warnings) =>
        new SavedActionsFile(folder, "examples.sailwind.openworld", player, warnings.Add);

    private static void TestModApiV5AuthorFile(string tempRoot)
    {
        string folder = Path.Combine(tempRoot, "v5-author-file");
        Directory.CreateDirectory(folder);
        var warnings = new List<string>();
        Guid player = Guid.NewGuid(), world = Guid.NewGuid();
        SavedActionsFile file = TradeFile(folder, player, warnings);
        string path = file.PathFor(world), next = path + ".tmp", previous = path + ".bak";

        Assert(file.Load(world) == null && file.Save(world, "one\n") && file.Load(world) == "one\n" && file.Save(world, "two\n") && file.Load(world) == "two\n", "Notes are replaced");
        Assert(TradeFile(folder, Guid.NewGuid(), warnings).Load(world) == null && file.Load(Guid.NewGuid()) == null, "Another player or world has its own file");

        // The game closed while a note was being written. That note was never reported as saved, so nothing was sent for it.
        File.WriteAllText(next, "half a no");
        Assert(file.Load(world) == "two\n" && file.Save(world, "three\n") && file.Load(world) == "three\n", "An unfinished note is ignored and overwritten");
        Assert(file.Save(world, "") && file.Load(world) == null, "Nothing is left when nothing is unfinished");
        File.WriteAllText(next, "half a no");
        Assert(file.Load(world) == null, "Also without an earlier note");

        // The old file cannot be replaced.
        Assert(file.Save(world, "four\n") && warnings.Count == 0, "A new note");
        if (File.Exists(previous)) File.Delete(previous);
        Directory.CreateDirectory(previous);
        bool replaced = file.Save(world, "five\n");
        Assert(!replaced && warnings.Count == 1 && file.Load(world) == "four\n", "A failed replace is reported and keeps the old note: " + replaced + "/" + warnings.Count);
        Directory.Delete(previous);

        // Windows can fail between its two renames: then only the previous file is left under its other name.
        File.Move(path, previous);
        Assert(file.Load(world) == "four\n", "The previous note is found after a replace that stopped half-way");
        Assert(file.Save(world, "six\n") && file.Load(world) == "six\n" && file.Save(world, "") && file.Load(world) == null, "And it does not come back later");

        Assert(!TradeFile(folder + "\0", player, warnings).Save(world, "x\n") && warnings.Count == 2, "Every failure means not saved, never an exception");
    }

    private static void TestModApiV5AuthorDamagedFile(string tempRoot) => InTradeWorld(tempRoot, "v5-author-damaged", (w, start) =>
    {
        string folder = Path.Combine(tempRoot, "v5-author-damaged-notes");
        Directory.CreateDirectory(folder);
        var warnings = new List<string>();
        Trader first = start();
        first.Run(8);
        var world = new Guid(first.Game.GlobalState(SavedWorldActions.WorldMark));
        SavedActionsFile file = TradeFile(folder, first.Game.Player, warnings);
        Trader Open(string text)
        {
            if (text != null) File.WriteAllText(file.PathFor(world), text);
            return new Trader(first.Game, file.Load, file.Save);
        }

        // One good purchase whose request is lost, as the sample itself writes it.
        first.Game.LoseRequests = true;
        Trader a = Open(null);
        a.Run(1);
        Assert(a.Actions.TryBuyPlace("harbour-house", 0, 500, a.Game.Player, out Guid id), "A purchase is saved");
        string good = file.Load(world);
        first.Game.LoseRequests = false;
        foreach (string bad in new[] { "", "garbage", good + "garbage\n", good + good.Replace("buy", "sell"), good.Substring(0, good.Length - 9), good.TrimEnd('\n') })
        {
            Trader b = Open(bad);
            int refused = 0;
            for (int i = 0; i < 3; i++) try { b.Actions.Tick(1f); } catch (FormatException) { refused++; }
            Assert(refused == 3 && !b.Actions.Ready && b.Actions.Unfinished == 0 && !b.Actions.TryBuyPlace("mill", 0, 1, b.Game.Player, out _),
                "A damaged file turns buying off: " + bad);
            Assert(File.ReadAllText(file.PathFor(world)) == bad && w.Money(b) == 1000, "It is kept as it was, and nothing in it runs");
        }
        Trader c = Open(good);
        CoopModBridge.QueriesClosed = true; // The route is not ready yet: no question goes out, so none is waited for longer.
        try { c.Run(40); } finally { CoopModBridge.QueriesClosed = false; }
        int asked = CoopModBridge.QueriesAsked;
        c.Run(7);
        Assert(CoopModBridge.QueriesAsked > asked, "A question that could not be sent does not lengthen the pause");
        c.Run(70);
        Assert(c.Done.Single().Id == id && c.Done[0].Status == 0 && w.Money(c) == 500 && !File.Exists(file.PathFor(world)) && warnings.Count == 0, "The repaired file is finished as usual");
    });
}
