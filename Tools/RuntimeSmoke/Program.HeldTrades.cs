using System.Linq;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestHeldTrades()
    {
        var held = new HeldTrades<object>();
        var first = new object();
        var second = new object();
        int[] wallet = { 58, 10, 0, 0 };
        held.Add(new[] { -3, 0, 0, 0 }, false, true, 10, new[] { first }, new uint[] { 0 });
        held.Add(new[] { 1, 0, 0, 0 }, true, true, 10, new[] { first, second, first }, new uint[] { 0, 902, 0 });
        Assert(held.WithoutPending(wallet).SequenceEqual(new[] { 60, 10, 0, 0 }) && wallet[0] == 58,
            "a purchase and resale in one frame must not become a single payment");
        held.Bind(second, 999);
        Assert(!held.Take(1, out _, out _), "another object cannot confirm the purchase");
        held.Bind(first, 901);
        held.Bind(first, 999);
        Assert(held.Take(2, out var buy, out bool expired) && !expired && !buy.Sale && buy.Shared &&
            buy.Ids.Single() == 901, "buyer awaits the exact host id");
        Assert(held.Take(2, out var sale, out expired) && !expired && sale.Sale &&
            sale.Ids.SequenceEqual(new uint[] { 901, 902 }) && sale.Id != buy.Id, "sale keeps all and only its own items");
        held.Add(new[] { -1 }, false, false, 5, new[] { first }, new uint[] { 0 });
        Assert(held.Take(5, out _, out expired) && expired, "unresolved purchases expire explicitly");
        held.Add(new[] { -7, 0, 0, 0 }, false, false, 10, new[] { first }, new uint[] { 0 });
        held.Add(new[] { -3, 0, 0, 0 }, false, true, 10, new[] { second }, new uint[] { 0 });
        Assert(held.WithoutPending(wallet, false).SequenceEqual(new[] { 65, 10, 0, 0 }) &&
            held.WithoutPending(wallet, true).SequenceEqual(new[] { 61, 10, 0, 0 }),
            "shared and personal pending trades stay isolated across wallet mode flips");
        held.Clear();
        Assert(held.WithoutPending(wallet).SequenceEqual(wallet), "no payment crosses a session boundary");
    }
}
