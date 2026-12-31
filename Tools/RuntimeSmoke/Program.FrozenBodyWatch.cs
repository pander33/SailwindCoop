using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestFrozenBodyWatch()
    {
        var watch = new FrozenBodyWatch();
        bool Due(bool frozen, float now, out bool ended, out float seconds, float limit = FrozenBodyWatch.Limit) =>
            watch.Observe(frozen, now, limit, out ended, out seconds);

        // Four samples a second, as the frames of a slow computer.
        int Lines(float from, float to, float limit = FrozenBodyWatch.Limit)
        {
            int lines = 0;
            for (float now = from; now <= to; now += .25f) if (Due(true, now, out _, out _, limit)) lines++;
            return lines;
        }

        Assert(!Due(false, 0, out _, out _) && Lines(1, 2.75f) == 0, "a short hold is normal");
        Assert(!Due(false, 3, out _, out _), "and its end is not worth a line");
        Assert(Lines(10, 11.75f) == 0 && Due(true, 12, out bool ended, out float seconds) && !ended && seconds == 2f, "a long one is reported");
        Assert(Lines(12.25f, 100) == 0, "only once");
        Assert(Due(false, 100.25f, out ended, out seconds) && ended && seconds == 90.25f, "its end names the whole duration");
        Assert(Lines(101, 104) == 1, "the next freeze is reported again");
        watch = default;
        Assert(Lines(0, 5.75f, FrozenBodyWatch.DockLimit) == 0 && Lines(6, 7, FrozenBodyWatch.DockLimit) == 1, "a dock retry gets more time");
        watch = default;
        Assert(Lines(0, 1) == 0 && Lines(300, 300.25f) == 0, "a pause or a loading screen between samples is not a freeze");
    }
}
