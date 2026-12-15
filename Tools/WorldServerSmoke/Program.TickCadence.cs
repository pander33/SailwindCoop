using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // --tick-cadence [--wall]: offline timing only. No listener or save is opened.
    private static int RunTickCadence(bool wall)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        int milliseconds = (int)(WorldClockStateMsg.SecondsPerGameHour * 1000);
        const long frequency = 1000;
        foreach (int rate in new[] { 20, 30, 60 })
        {
            int oldStep = 1000 / rate;
            var dedicated = new FixedTickCadence(frequency, rate, 0, immediate: true);
            var embedded = new FixedTickCadence(frequency, rate, 0, immediate: false);
            Assert(dedicated.IsDue(0) && !dedicated.CompleteDedicatedTick(0), "Dedicated startup tick");
            Assert(embedded.TakeEmbeddedTicks(0) == 0, "Embedded startup waits");
            long countD = 0, countE = 0;
            for (int t = 1; t <= milliseconds; t++)
            {
                if (dedicated.IsDue(t))
                {
                    Assert(!dedicated.CompleteDedicatedTick(t), "unloaded timeline did not drop debt");
                    countD++;
                }
                countE += embedded.TakeEmbeddedTicks(t);
            }
            Assert(countD == (long)rate * milliseconds / 1000 && countE == countD, "virtual cadence");
            int oldCount = milliseconds / oldStep;
            Console.WriteLine($"virtual {rate} TPS / {milliseconds / 1000}s: before {oldCount}, dedicated after {countD}, embedded after {countE} ticks; "
                + $"nominal game-hour wall time before {oldStep * rate * (milliseconds / 1000) / 1000d:F3}s, after {milliseconds / 1000d:F3}s");
        }

        // At 30 TPS the first due millisecond is 34; exact arithmetic maintains
        // the every-third boundary even when the wake-up is millisecond based.
        var fractional = new FixedTickCadence(frequency, 30, 0, immediate: false);
        Assert(!fractional.IsDue(33) && fractional.IsDue(34), "fractional edge");
        Assert(fractional.WaitMilliseconds(0) == 2 &&
            fractional.WaitMilliseconds(33) == 1 && fractional.WaitMilliseconds(40) == 1, "bounded poll wait");
        Assert(Math.Abs(fractional.LatenessMs(34) - 2d / 3d) < .00001, "fractional late sample");

        var dedicatedSlow = new FixedTickCadence(frequency, 20, 0, immediate: true);
        Assert(dedicatedSlow.CompleteDedicatedTick(128), "dedicated drops whole debt on slow tick");
        Assert(!dedicatedSlow.IsDue(177) && dedicatedSlow.IsDue(178), "dedicated waits a fresh period");
        var embeddedSlow = new FixedTickCadence(frequency, 60, 0, immediate: false);
        Assert(embeddedSlow.TakeEmbeddedTicks(212) == 5 && embeddedSlow.TakeEmbeddedTicks(212) == 0,
            "embedded caps catch-up with no follow-on burst");
        Assert(embeddedSlow.TakeEmbeddedTicks(216) == 0 && embeddedSlow.TakeEmbeddedTicks(217) == 1,
            "embedded preserves subtick remainder");
        Assert(embeddedSlow.TakeEmbeddedTicks(100) == 1 && embeddedSlow.TakeEmbeddedTicks(100) == 0,
            "embedded backward reset emits one initial tick");
        var restarted = new FixedTickCadence(frequency, 60, 100, immediate: false);
        Assert(restarted.TakeEmbeddedTicks(100) == 0, "fresh instance after stop/restart has no debt");
        Assert(new FixedTickCadence(frequency, 0, 0, false).PeriodMs == 1000d &&
            new FixedTickCadence(frequency, 500, 0, false).PeriodMs == 1000d / 60, "1–60 rate clamp");
        Console.WriteLine("PASS cadence, clamping, fractional deadlines, bounded wait, overload and restart");
        if (wall)
        {
            Console.WriteLine("Offline Stopwatch / existing 1–2 ms wait; 5 s per version/rate, no game-world work");
            foreach (int rate in new[] { 20, 30, 60 })
            {
                if (rate == 30)
                {
                    MeasureTickCadenceWall(rate, fractional: true);
                    MeasureTickCadenceWall(rate, fractional: false);
                }
                else
                {
                    MeasureTickCadenceWall(rate, fractional: false);
                    MeasureTickCadenceWall(rate, fractional: true);
                }
            }
        }
        return 0;
    }

    private static void MeasureTickCadenceWall(int rate, bool fractional)
    {
        using (var poll = new ManualResetEventSlim(false))
        {
            const int sampleMs = 5000;
            int integerStep = 1000 / rate;
            var clock = Stopwatch.StartNew();
            var cadence = new FixedTickCadence(Stopwatch.Frequency, rate, 0, immediate: true);
            long oldDeadline = 0;
            int ticks = 0, resets = 0;
            double maxLate = 0;
            while (clock.ElapsedTicks * 1000L < sampleMs * Stopwatch.Frequency)
            {
                if (fractional)
                {
                    long now = clock.ElapsedTicks;
                    if (cadence.IsDue(now))
                    {
                        maxLate = Math.Max(maxLate, cadence.LatenessMs(now));
                        ++ticks;
                        if (cadence.CompleteDedicatedTick(clock.ElapsedTicks)) ++resets;
                    }
                    poll.Wait(cadence.WaitMilliseconds(clock.ElapsedTicks));
                }
                else
                {
                    long now = clock.ElapsedMilliseconds;
                    if (now >= oldDeadline)
                    {
                        maxLate = Math.Max(maxLate, now - oldDeadline);
                        ++ticks;
                        oldDeadline += integerStep;
                        long after = clock.ElapsedMilliseconds;
                        if (oldDeadline <= after)
                        {
                            oldDeadline = after + integerStep;
                            ++resets;
                        }
                    }
                    poll.Wait((int)Math.Max(1L, Math.Min(2L, oldDeadline - clock.ElapsedMilliseconds)));
                }
            }
            Console.WriteLine($"wall {rate} TPS {(fractional ? "after" : "before")}: {ticks} ticks in {clock.Elapsed.TotalSeconds:F4}s incl. startup, "
                + $"maxLate={maxLate:F3}ms, resets={resets}");
        }
    }
}
