using System;
using System.Runtime.InteropServices;

namespace SailwindCoop.Server
{
    /// <summary>
    /// Asks Windows for a 1 ms timer while the server loop runs. The default step is about 15 ms, so the
    /// loop's 1-2 ms waits would otherwise poll the network only once per step. Other systems need nothing.
    /// </summary>
    internal sealed class WindowsTimerPeriod : IDisposable
    {
        private const int ProcessPowerThrottling = 4;
        private const uint IgnoreTimerResolution = 4;

        private bool _active = true;

        /// <summary>Null when the system needs no request or refuses it: the loop then only polls less often.</summary>
        internal static WindowsTimerPeriod Request()
        {
            if (!OperatingSystem.IsWindows()) return null;
            // Windows 11 ignores the request of a process whose window is hidden or minimized unless it opts out.
            // Older versions do not know the flag and do not need it, so the result does not matter.
            var keep = new PowerThrottling { Version = 1, ControlMask = IgnoreTimerResolution, StateMask = 0 };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref keep, Marshal.SizeOf<PowerThrottling>());
            return timeBeginPeriod(1) == 0 ? new WindowsTimerPeriod() : null;
        }

        public void Dispose()
        {
            if (!_active) return;
            _active = false;
            timeEndPeriod(1);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottling
        {
            public uint Version, ControlMask, StateMask;
        }

        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind,
            ref PowerThrottling value, int bytes);
    }
}