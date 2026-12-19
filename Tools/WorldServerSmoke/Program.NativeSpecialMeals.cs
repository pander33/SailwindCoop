using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestStrangeMushroomLostResult(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "lost-mushroom-result");
        WorldServerHost Open() => new WorldServerHost(world, new NullTransport(), cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);
        var mushroom = HeldConsume(12108, 48, actor, 1, 3f);
        using (var host = Open())
        {
            var player = host.Database.GetOrCreatePlayer(actor, "Mushroom", "");
            player.TobaccoGreen = 4;
            player.TobaccoBlack = 8;
            host.Database.Items[mushroom.ItemId] = mushroom;
            Assert(host.WriteEmbeddedCheckpoint() != null, "before the player's use");
            var request = EatDrink(NativeEatDrinkKind.StrangeMushroom, host.Database.WorldEpoch, 21, 0, 1, mushroom);
            var store = new NativeConsumptionWal(host.WalTx);
            Assert(store.TryCommit(actor, request, mushroom, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                out _, out _, out _, out _), "commit even though the result will not get to the player");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
        {
            var player = host.Database.Players[actor];
            Assert(host.ReplayedWalRecords > 0 && host.Database.Items[mushroom.ItemId].Placement == ItemPlacementKind.Tombstone &&
                player.Food == 49 && player.Protein == 52 && player.Vitamins == 53,
                "the ordinary meal effects survive independently of result delivery");
            // Vanilla saves these accumulated meters, not the live PlayerTobacco queue.
            Assert(player.TobaccoGreen == 4 && player.TobaccoBlack == 8,
                "recovering cannot apply a whole dose again after a partially observed live result");
        }
    }

    private static void TestNativeSpecialMeals(string tempRoot)
    {
        Guid actor = Guid.NewGuid();
        var mushroom = HeldConsume(12101, 48, actor, .875f, 3f);
        var req = EatDrink(NativeEatDrinkKind.StrangeMushroom, 1, 21, 0, 1, mushroom);
        Assert(NativeConsumptionRules.TrySettle(req, actor, mushroom, out var gone, out var meal) &&
            gone.Placement == ItemPlacementKind.Tombstone && Math.Abs(meal.Food - 48.46f) < .001f &&
            meal.Protein == 52 && meal.Vitamins == 53 && NativeConsumptionRules.StrangeDose(mushroom.Amount) == 34.5f &&
            NativeConsumptionRules.StrangeDose(.5f) == 0 && NativeConsumptionRules.StrangeDose(1.75f) == 69,
            "mushroom cooking controls both food and exact native gradual dose");
        var energy = HeldConsume(12102, 96, actor, 0, 0);
        var sleep = HeldConsume(12103, 97, actor, 0, 0);
        var random = HeldConsume(12104, 98, actor, 0, 0);
        NativeConsumptionWire.Request Drink(ItemRecord item) => EatDrink(NativeEatDrinkKind.Elixir, 1, 21, 0, 1, item);
        Assert(NativeConsumptionRules.TrySettle(Drink(energy), actor, energy, out gone, out meal) &&
            meal.Sleep == 90 && meal.Water == 50 && meal.Food == 55 && gone.Placement == ItemPlacementKind.Tombstone &&
            NativeConsumptionRules.TrySettle(Drink(sleep), actor, sleep, out _, out meal) &&
            meal.Sleep == 0 && meal.Water == 50 && meal.Food == 73,
            "original energy and sleep bottles are sold zero-health single-use items");
        float[] f = { 40, 40, 100, 0, 40, 40, 40 }, w = { 40, 40, 100, 40, 40, 40, 40 },
            s = { 100, 0, 40, 40, 40, 40, 40 }, a = { 0, 0, 0, 0, 50, 0, 0 };
        for (byte roll = 1; roll <= 7; roll++)
        {
            Assert(NativeConsumptionRules.TrySettle(Drink(random), actor, random, out gone, out meal, roll) &&
                meal.Food == f[roll - 1] && meal.Water == w[roll - 1] && meal.Sleep == s[roll - 1] && meal.Alcohol == a[roll - 1],
                "random roll " + roll + " applies base hydration after native outcome");
            var row = NativeConsumptionWal.Project(1, 1, gone);
            byte[] receipt = NativeConsumptionWire.EncodeResult(Drink(random), NativeConsumptionWire.Outcome.Applied, row, meal, roll).Payload;
            Assert(NativeConsumptionWire.TryResult(receipt, out _, out _, out _, out _, out _) &&
                !NativeConsumptionWire.TryResult(receipt.Take(receipt.Length - 1).ToArray(), out _, out _, out _, out _, out _),
                "random actor receipt must contain its recorded roll");
            var live = NativeConsumptionWire.EncodeItem(row, liveRainbow: roll == 7).Payload;
            Assert(NativeConsumptionWire.TryItem(live, out _) && NativeConsumptionWire.HasLiveRainbow(live) == (roll == 7),
                "only a live public rainbow projection carries the world visual");
        }
        Assert(!NativeConsumptionRules.TrySettle(Drink(random), actor, random, out _, out _, 8) &&
            !NativeConsumptionRules.TrySettle(Drink(energy), actor, energy, out _, out _, 1) &&
            !NativeConsumptionRules.TrySettle(Drink(random), Guid.NewGuid(), random, out _, out _, 5),
            "invalid roll, type and custody fail closed");
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, ShareMods = false };
        string world = Path.Combine(tempRoot, "special-native-" + cfg.WorldId);
        WorldServerHost Open() => new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            offlineMaintenanceMode: false, standardStandaloneWorlds: true);
        using (var host = Open())
        {
            host.Database.GetOrCreatePlayer(actor, "Tester", "");
            host.Database.Items[random.ItemId] = random;
            Assert(host.WriteEmbeddedCheckpoint() != null, "before special consume");
            var store = new NativeConsumptionWal(host.WalTx, () => 6);
            var input = EatDrink(NativeEatDrinkKind.Elixir, host.Database.WorldEpoch, 21, 0, 1, random);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(store.TryCommit(actor, input, random, now, out _, out _, out _, out var reply) && reply[reply.Length - 1] == 6 &&
                host.Receipts.TryGet(actor, input.Id, now, out var cached) && NativeConsumptionWal.TryRecall(cached, input, out var recalled) &&
                reply.SequenceEqual(recalled) && !store.TryCommit(actor, input, random, now, out _, out _, out _, out _),
                "the server picks once and cached bytes preserve the exact outcome");
            host.SimulateCrashDispose();
        }
        using (var host = Open())
            Assert(host.ReplayedWalRecords > 0 && host.Database.Items[random.ItemId].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Players[actor].Water == 40, "WAL replay validates the selected roll without running another random draw");
    }
}
