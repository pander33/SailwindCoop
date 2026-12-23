using System;
using System.Diagnostics;
using System.Threading;

internal static partial class Program
{
    private static void TestWindowsTimerPeriod()
    {
        if (!OperatingSystem.IsWindows()) return;
        using (var timer = SailwindCoop.Server.WindowsTimerPeriod.Request())
        {
            Assert(timer != null, "Windows accepts the 1 ms timer");
            var waits = new double[40];
            using var signal = new ManualResetEventSlim();
            for (int i = 0; i < waits.Length; i++)
            {
                long from = Stopwatch.GetTimestamp();
                signal.Wait(1);
                waits[i] = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
            }
            Array.Sort(waits);
            Assert(waits[waits.Length / 2] < 6, "a 1 ms wait of the server loop took " + waits[waits.Length / 2] + " ms");
        }
    }
}
