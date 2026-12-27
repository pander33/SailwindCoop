using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Sync;

/// <summary>EO 1.3.3: the council and the developed ports inside the office snapshot.</summary>
internal static class CouncilTests
{
    internal static bool On;

    internal static void Run()
    {
        EconomyOverhaulCompat.UseCouncilWorld();
        CouncilWorld.State = new CouncilWorld { office = Host() };
        CouncilWorld.Markets = new Dictionary<int, MarketFixture>
        {
            [3] = new MarketFixture { developed = 2, kept = 12.5f, bonus = 40f },
            [9] = new MarketFixture { bonus = 5f },
        };
        byte[] snapshot = EconomyOverhaulCompat.ReadOffice();

        // The member of the crew has neither the council nor the developed port.
        CouncilWorld.State = new CouncilWorld();
        CouncilWorld.Markets = new Dictionary<int, MarketFixture> { [9] = new MarketFixture { developed = 1, kept = 3f } };
        CouncilFixture.Refreshed.Clear();
        // A bonus can arrive before the port's level: the local limit must not cut it for good.
        EconomyOverhaulCompat.ReceiveBonus(3, 40f);
        Check(CouncilWorld.Markets[3].bonus == 40f && CouncilWorld.Markets[3].Cap == 10f, "an early bonus was cut to the local limit");
        Apply(snapshot);
        var council = CouncilWorld.State.office.council;
        Check(council.Length == 2 && council[1] == null && council[0].region == 1 && council[0].saleBy == "Reeve" &&
            council[0].owed.SequenceEqual(new[] { 7, 0 }) && council[0].once.SequenceEqual(new[] { 0.5, -2 }) &&
            council[0].cuts.Length == 0 && council[0].since == null, "council fields");
        var members = council[0].members;
        Check(members.Length == 2 && members[0] == null && members[1].name == 4 && members[1].share == 0.25f && members[1].terms &&
            members[1].debt == 1e-300 && members[1].period == 0 && members[1].ports == "", "council members, and zero over a non-zero default");
        Check(CouncilWorld.Markets[3].developed == 2 && CouncilWorld.Markets[3].kept == 12.5f && CouncilWorld.Markets[3].Cap == 40f,
            "the developed port must reach its capacity");
        Check(CouncilWorld.Markets[9].developed == 0 && CouncilWorld.Markets[9].kept == 0f, "a port the host did not develop kept its level");
        Check(CouncilFixture.Refreshed.SequenceEqual(new[] { 0, 1 }), "EO must recalculate the council's influence");
        Check(EconomyOverhaulCompat.ReadOffice().SequenceEqual(snapshot), "the next authority publishes the same state");

        // A damaged council or port leaves everything as it was.
        foreach (Action<CouncilOffice> damage in new Action<CouncilOffice>[]
        {
            o => o.coopCouncil = new[] { 9, 1, 2, 3 }, o => o.coopCouncil = new[] { 8, 1, 0 }, o => o.coopCouncil = new[] { -4 },
            o => o.coopPortGrowth = new[] { 3, 1 }, o => o.coopPortGrowth = new[] { 3, -1, 0 },
            o => o.coopPortGrowth = new[] { 3, 1, BitConverter.SingleToInt32Bits(float.NaN) }, o => o.coopPortGrowth = new[] { 5, 1, 0, 5, 1, 0 },
        })
        {
            byte[] bad = Forge(damage);
            var office = CouncilWorld.State.office;
            Program.RejectedPacket = null;
            EconomyOverhaulCompat.WriteOffice(bad);
            Check(Program.RejectedPacket is FormatException && ReferenceEquals(CouncilWorld.State.office.council, council) &&
                office.treasury[0] == 1 && CouncilWorld.Markets[3].developed == 2, "a damaged council or port was applied");
        }

        // The last council is dismissed, then the office itself is gone.
        var host = Host();
        host.council = null;
        var mirrored = CouncilWorld.State.office;
        CouncilWorld.State.office = host;
        byte[] without = EconomyOverhaulCompat.ReadOffice();
        CouncilWorld.State.office = mirrored;
        CouncilFixture.Refreshed.Clear();
        Apply(without);
        Check(CouncilWorld.State.office.council == null && CouncilFixture.Refreshed.SequenceEqual(new[] { 0, 1 }),
            "a dismissed council must lose its influence");
        Apply(Array.Empty<byte>());
        Check(CouncilWorld.State.office == null && CouncilWorld.Markets[3].developed == 0 && CouncilWorld.Markets[3].Cap == 10f, "cleared office");
        Console.WriteLine("Office council: members, port growth, early bonus, damaged data and dismissal passed");
    }

    private static CouncilOffice Host() => new CouncilOffice
    {
        treasuryRegions = 1, treasury = new[] { 1, 2 }, earned = new[] { 3, 4 },
        council = new[]
        {
            new CouncilRow
            {
                region = 1, saleBy = "Reeve", owed = new[] { 7, 0 }, once = new[] { 0.5, -2 }, cuts = new int[0],
                members = new[] { null, new TraderFixture { name = 4, share = 0.25f, terms = true, debt = 1e-300, period = 0, ports = "" } },
            },
            null,
        },
    };

    // The adapter also writes ordinary int arrays, so a forged one replaces the real field by name.
    private static byte[] Forge(Action<CouncilOffice> damage)
    {
        var fake = new CouncilOffice { treasuryRegions = 1, treasury = new[] { 99, 99 }, earned = new[] { 9, 9 } };
        damage(fake);
        var w = new LiteNetLib.Utils.NetDataWriter();
        w.Put((byte)1); w.Put((byte)2);
        void Ints(string name, int[] values) { w.Put(name); w.Put((byte)1); w.Put(values.Length); foreach (int v in values) w.Put(v); }
        Ints("treasury", fake.treasury);
        if (fake.coopCouncil != null) Ints("coopCouncil", fake.coopCouncil); else Ints("coopPortGrowth", fake.coopPortGrowth);
        return w.CopyData();
    }

    private static void Apply(byte[] data)
    {
        Program.RejectedPacket = null;
        bool ok = EconomyOverhaulCompat.WriteOffice(data);
        if (!ok || Program.RejectedPacket != null) throw new Exception("council snapshot refused", Program.RejectedPacket);
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new Exception(description);
    }
}

public sealed class CouncilOffice
{
    public int treasuryRegions;
    public int[] treasury, earned;
    public CouncilRow[] council;
    internal int[] coopCouncil, coopPortGrowth;
}

public sealed class CouncilRow
{
    public int region;
    public string saleBy;
    public TraderFixture[] members;
    public double[] once;
    public int[] owed, since, cuts;
}

public sealed class TraderFixture
{
    public int name, period = -1;
    public float share;
    public bool terms;
    public double debt;
    public string ports;
}

public sealed class CouncilWorld
{
    public static CouncilWorld State = new CouncilWorld();
    public static bool Ready = true;
    public static Dictionary<int, MarketFixture> Markets = new Dictionary<int, MarketFixture>();
    public CouncilOffice office;
    public static MarketFixture MarketData(int port) =>
        Markets.TryGetValue(port, out var market) ? market : Markets[port] = new MarketFixture();
}

// EO's rule in small: a level raises the limit of the bonus, and Award cuts the stored bonus to it.
public sealed class MarketFixture
{
    public int developed;
    public float kept, bonus, Cap;
    public float Limit => 10f + 20f * developed;
}

public static class EconomyFixture
{
    public static void Award(int port, float amount)
    {
        var market = CouncilWorld.MarketData(port);
        market.bonus = Math.Min(market.Limit, market.bonus + amount);
        market.Cap = Math.Min(market.Limit, market.bonus);
    }
}

public static class CouncilFixture
{
    public static readonly List<int> Refreshed = new List<int>();
    public static void Refresh(int region) => Refreshed.Add(region);
}
