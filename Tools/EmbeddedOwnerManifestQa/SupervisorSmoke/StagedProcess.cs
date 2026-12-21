#nullable enable
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    // Native launcher only for a sealed inert StageRole. The returned process
    // handle, not a received PID, owns lifetime and termination. Only the two
    // nominated anonymous pipe ends are inherited; no standard I/O is passed.
    private sealed class StagedProcess : IOwnedProcess
    {
        private const uint WaitExit = 0, WaitTimeout = 258;
        private const uint ExtendedSuspendedNoWindow = 0x00080000 | 0x00000400 | 0x00000004 | 0x08000000;
        private const int HandleList = 0x00020002;
        private readonly SafeProcessHandle _self;
        private readonly StagedToolFixture.StagedRole _role;

        private StagedProcess(SafeProcessHandle self, StagedToolFixture.StagedRole role)
        { _self = self; _role = role; Pid = checked((int)GetProcessId(self)); }

        public int Pid { get; }
        public bool StillOwned => Pid > 0 && !_self.IsClosed && !_self.IsInvalid &&
            WaitForSingleObject(_self, 0) == WaitTimeout && _role.IsHeld();

        internal static Child Start(StagedToolFixture.StagedRole role, Simulation mode)
        {
            if (!role.IsHeld() || !role.TrySpend()) throw new InvalidDataException("Staged role is not retained or was already spent.");
            var request = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            AnonymousPipeServerStream? response = null;
            StagedProcess? launched = null;
            try
            {
                response = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                launched = Launch(role, request.ClientSafePipeHandle, response.ClientSafePipeHandle, mode);
                request.DisposeLocalCopyOfClientHandle();
                response.DisposeLocalCopyOfClientHandle();
                return new Child(role.Context, launched, request, response);
            }
            catch
            {
                try { launched?.Dispose(); }
                finally
                {
                    // After exposing ClientSafePipeHandle .NET requires this
                    // explicit local-end cleanup even when launch failed.
                    request.DisposeLocalCopyOfClientHandle();
                    response?.DisposeLocalCopyOfClientHandle();
                    request.Dispose();
                    response?.Dispose();
                }
                throw;
            }
        }

        private static StagedProcess Launch(StagedToolFixture.StagedRole role, SafePipeHandle input, SafePipeHandle output,
            Simulation mode)
        {
            nuint size = 0;
            if (InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size) || size == 0 || size > 4096 ||
                Marshal.GetLastWin32Error() != 122) throw new InvalidOperationException("Unsupported Windows handle-list contract.");
            IntPtr attributes = Marshal.AllocHGlobal(checked((int)size));
            IntPtr handles = IntPtr.Zero;
            bool initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) ThrowWin32();
                initialized = true;
                handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
                var inbound = input.DangerousGetHandle();
                var outbound = output.DangerousGetHandle();
                if (input.IsInvalid || output.IsInvalid || inbound == outbound)
                    throw new InvalidOperationException("Expected two distinct inherited anonymous pipe ends.");
                Marshal.WriteIntPtr(handles, 0, inbound);
                Marshal.WriteIntPtr(handles, IntPtr.Size, outbound);
                if (!UpdateProcThreadAttribute(attributes, 0, (nuint)HandleList, handles,
                    (nuint)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero)) ThrowWin32();
                var command = new StringBuilder("\"" + role.Image + "\" --staged-observation-child " +
                    FormattableString.Invariant($"{(byte)role.Context.Role} {role.Context.Run:N} {role.Context.ManifestSha256} {role.Context.Slot} {mode} {inbound.ToInt64()} {outbound.ToInt64()}"));
                var startup = new StartupEx { Input = new Startup { Size = Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
                if (!role.IsHeld()) throw new IOException("Staged role was lost before creating the child.");
                IntPtr environment = Marshal.StringToHGlobalUni(ChildEnvironment(role.Directory));
                ProcessInfo info;
                try
                {
                    if (!CreateProcessW(role.Image, command, IntPtr.Zero, IntPtr.Zero, true, ExtendedSuspendedNoWindow,
                        environment, role.Directory, ref startup, out info)) ThrowWin32();
                }
                finally { Marshal.FreeHGlobal(environment); }
                GC.KeepAlive(input);
                GC.KeepAlive(output);
                using var thread = new SafeWaitHandle(info.Thread, ownsHandle: true);
                var process = new SafeProcessHandle(info.Process, ownsHandle: true);
                bool registered = false;
                try
                {
                    role.RegisterChild();
                    registered = true;
                    var launched = new StagedProcess(process, role);
                    var path = new StringBuilder(32768);
                    uint length = (uint)path.Capacity;
                    if (!QueryFullProcessImageNameW(process, 0, path, ref length) ||
                        !string.Equals(path.ToString(), role.Image, StringComparison.OrdinalIgnoreCase) || !launched.StillOwned)
                        throw new IOException("The suspended child is not the exact sealed tool image.");
                    if (ResumeThread(thread) != 1) ThrowWin32();
                    return launched;
                }
                catch
                {
                    try { Reap(process); if (registered) role.ConfirmExit(); }
                    finally { process.Dispose(); }
                    throw;
                }
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(attributes);
                if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
                Marshal.FreeHGlobal(attributes);
            }
        }

        // No inherited startup hooks, plugin paths, profiler settings, role
        // variables, or environment-derived account metadata.
        private static string ChildEnvironment(string scratch)
        {
            string windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
            string dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            if (!Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory()).StartsWith(dotnet + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The private tool requires the fixed installed Windows .NET runtime.");
            return string.Join('\0', new[] { "DOTNET_ROOT=" + dotnet, "PATH=" + Environment.SystemDirectory,
                "SystemRoot=" + windows, "TEMP=" + scratch, "TMP=" + scratch, "windir=" + windows }) + "\0\0";
        }

        public async Task<bool> WaitCleanExit(CancellationToken deadline)
        {
            while (true)
            {
                deadline.ThrowIfCancellationRequested();
                uint wait = WaitForSingleObject(_self, 0);
                if (wait == WaitExit) return GetExitCodeProcess(_self, out uint exit) && exit == 0 && _role.IsHeld();
                if (wait != WaitTimeout) return false;
                await Task.Delay(15, deadline);
            }
        }

        public void Dispose()
        {
            try { Reap(_self); _role.ConfirmExit(); }
            finally { _self.Dispose(); }
        }

        private static void Reap(SafeProcessHandle process)
        {
            if (WaitForSingleObject(process, 0) != WaitExit)
            {
                bool terminated = TerminateProcess(process, 1);
                int error = terminated ? 0 : Marshal.GetLastWin32Error();
                // A failed termination also races a child already exiting.
                // Trust only its signaled handle, not the terminate result.
                if (WaitForSingleObject(process, 2000) != WaitExit)
                {
                    if (!terminated) throw new Win32Exception(error);
                    throw new InvalidOperationException("The exact inert staged child did not exit.");
                }
            }

        }

        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private static void ThrowWin32() => throw new Win32Exception(Marshal.GetLastWin32Error());

        [StructLayout(LayoutKind.Sequential)]
        private struct Startup
        {
            internal int Size;
            internal IntPtr Reserved, Desktop, Title;
            internal uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            internal ushort Show, ReservedSize;
            internal IntPtr ReservedData, StdIn, StdOut, StdErr;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupEx { internal Startup Input; internal IntPtr Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint bytes);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint bytes,
            IntPtr previous, IntPtr size);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(string application, [In, Out] StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment,
            string directory, ref StartupEx startup, out ProcessInfo process);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] StringBuilder path,
            ref uint length);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetProcessId(SafeProcessHandle process);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint ResumeThread(SafeWaitHandle thread);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    }
}
