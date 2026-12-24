using System.Linq;
using SailwindCoop.Sync;

internal static partial class Program
{
    // A purchase is paid for only once the server has the item, so a crash cannot keep the money alone.
    private static void TestHeldDebits()
    {
        var held = new HeldDebits();
        var wallet = new[] { 58, 10, 0, 0 }; // after the game has taken 1 and 3
        bool fishWaits = true, leaderWaits = true;
        held.Add(0, 1, 100, () => fishWaits);
        held.Add(1, 3, 5, () => leaderWaits);

        Assert(held.Including(wallet, 1).SequenceEqual(new[] { 59, 13, 0, 0 }), "an unconfirmed payment is not sent yet");
        Assert(wallet.SequenceEqual(new[] { 58, 10, 0, 0 }), "the wallet itself is not changed");
        fishWaits = false;
        Assert(held.Including(wallet, 2).SequenceEqual(new[] { 58, 13, 0, 0 }), "a confirmed item is paid for");
        fishWaits = true;
        Assert(held.Including(wallet, 3)[0] == 58, "a released payment is not held again");
        Assert(held.Including(wallet, 5).SequenceEqual(wallet), "no payment is held past its deadline");

        held.Add(0, 7, 100, () => true);
        held.Clear();
        Assert(held.Including(wallet, 1).SequenceEqual(wallet), "a new session holds nothing");
        held.Add(9, 1, 100, () => true);
        held.Add(0, -4, 100, () => true);
        Assert(held.Including(wallet, 1).SequenceEqual(wallet), "only a real debit in a real currency is held");
    }
}
