#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SailwindCoop.Runtime;
using ObservationFrame = SailwindCoop.Runtime.EmbeddedQaObservationFrame;

// Closed smoke executable. Children can only run its bounded synthetic role,
// never an arbitrary path, real QA profile, game, shell command or listener.
internal static partial class Program
{
    private enum Simulation
    {
        Normal, NoLease, LeaseLostAfterReply, StaleGeneration, WrongProcessId,
        DuplicateFrame, ShortFrame, Stall, ExitsAfterReply, WrongReplyRole,
    }

    private enum Result { Observed, Refused, Deadline }


    private static long _generation = 100;
    private static readonly Guid Run = new("944b2b08-73eb-4ecd-a6e7-9e61fab4cad2");
    private static readonly string ReviewedSyntheticManifest = new('a', 64);
    private static readonly TimeSpan NormalDeadline = TimeSpan.FromSeconds(5);

    private static async Task<int> Main(string[] args)
    {
        // This child mode has only an exit code and its nominated pipes.
        // Leave console logging solely to the fixture supervisor.
        if (args.Length != 0 && args[0] == "--staged-observation-child")
        {
            try { return OperatingSystem.IsWindows() ? RunStagedChild(args) : 2; }
            catch (Exception) { return 9; }
        }
        try
        {
            if (!OperatingSystem.IsWindows()) return 2;
            if (args.Length != 0 && args[0] == "--synthetic-child") return RunChild(args);

            if (args is ["--endpoint-smoke"]) { RunEndpointMemoryCases(); return 0; }
            if (args.Length != 0 && args[0] == "--staged-smoke")
            {
                if (args.Length != 5 || !StagedToolFixture.AreReviewedPins(args[1..])) return 2;
                await RunStagedCases(args[1..]);
                return 0;
            }
            if (args is not ["--smoke"]) return 2;
            await RunCases();
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Closed QA supervisor failed: " + e.GetType().Name + ": " + e.Message);
            return 1;
        }
    }

    private static EmbeddedQaObservationContext Pin(EmbeddedQaObservationRole role, int slot,
        Guid? run = null, string? digest = null)
    {
        if (!EmbeddedQaObservationContext.TryCreate(role, run ?? Run, digest ?? ReviewedSyntheticManifest, slot, out var pin))
            throw new InvalidOperationException("Bad synthetic stage pin.");
        return pin;
    }

    private static async Task RunCases()
    {
        var a = Pin(EmbeddedQaObservationRole.OwnerA, 0);
        var b = Pin(EmbeddedQaObservationRole.GuestB, 2);
        await Check("Two separately owned child pipes, same reviewed fixture stage", b, Simulation.Normal, Result.Observed);
        await Check("A child cannot reply on behalf of selected role B", a, Simulation.Normal, Result.Refused);
        await Check("A different pinned run is not this B", Pin(b.Role, b.Slot, Guid.NewGuid()), Simulation.Normal, Result.Refused);
        await Check("A different reviewed manifest is not this B", Pin(b.Role, b.Slot, digest: new string('b', 64)),
            Simulation.Normal, Result.Refused);
        await Check("Another slot cannot stand in for selected B", Pin(b.Role, b.Slot + 1), Simulation.Normal, Result.Refused);
        await Check("No live B producer", b, Simulation.NoLease, Result.Refused);
        await Check("B lease lost after bytes were sent", b, Simulation.LeaseLostAfterReply, Result.Refused);
        await Check("Prior observation cannot satisfy the current generation", b, Simulation.StaleGeneration, Result.Refused);
        await Check("A child-claimed PID cannot substitute for the retained Process", b, Simulation.WrongProcessId, Result.Refused);
        await Check("Correct child process cannot send a different role in a metadata frame", b, Simulation.WrongReplyRole,
            Result.Refused);
        await Check("A second reply is not accepted", b, Simulation.DuplicateFrame, Result.Refused);
        await Check("Truncated metadata is not accepted", b, Simulation.ShortFrame, Result.Refused);
        await Check("Process exited without supervisor release", b, Simulation.ExitsAfterReply, Result.Refused);
        await Check("A stalled child is bounded and reaped", b, Simulation.Stall, Result.Deadline, TimeSpan.FromSeconds(1));
        Console.WriteLine("Inherited QA supervisor pipes: 14 passed, 0 failed (synthetic only).");

        async Task Check(string name, EmbeddedQaObservationContext launchB, Simulation mode, Result expected,
            TimeSpan? deadline = null)
        {
            var verdict = await ObservePair(a, b, launchB, mode, deadline ?? NormalDeadline);
            if (verdict != expected)
                throw new InvalidOperationException(name + ": expected " + expected + ", got " + verdict);
            Console.WriteLine("PASS " + name);
        }
    }

    private static async Task<Result> ObservePair(EmbeddedQaObservationContext a,
        EmbeddedQaObservationContext b, EmbeddedQaObservationContext launchB, Simulation mode, TimeSpan timeout)
    {
        if (a.Role != EmbeddedQaObservationRole.OwnerA || b.Role != EmbeddedQaObservationRole.GuestB ||
            !a.HasSameStage(b)) return Result.Refused;
        using var owner = Child.Start(a, Simulation.Normal);
        using var guest = Child.Start(launchB, mode);
        return await ObserveOwnedPair(owner, guest, a, b, timeout);
    }

    private static async Task<Result> ObserveOwnedPair(Child owner, Child guest,
        EmbeddedQaObservationContext a, EmbeddedQaObservationContext b, TimeSpan timeout)
    {
        if (a.Role != EmbeddedQaObservationRole.OwnerA || b.Role != EmbeddedQaObservationRole.GuestB ||
            !a.HasSameStage(b) || owner.Pid == guest.Pid) return Result.Refused;
        long generation = Interlocked.Increment(ref _generation);
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            var cuts = await Task.WhenAll(owner.Read(a, generation, deadline.Token), guest.Read(b, generation, deadline.Token))
                .WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!owner.StillOwned(a) || !guest.StillOwned(b) || cuts[0].Player == cuts[1].Player ||
                cuts[0].PublicKey == cuts[1].PublicKey) return Result.Refused;

            // Both children wait on their own inherited input for an explicit
            // completion signal then EOF, and recheck the same local source.
            // Clean exits describe a past observation, not reusable live grants.
            await Task.WhenAll(owner.FinishObservation(deadline.Token), guest.FinishObservation(deadline.Token))
                .WaitAsync(deadline.Token);
            var complete = await Task.WhenAll(owner.ConfirmExit(deadline.Token), guest.ConfirmExit(deadline.Token))
                .WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return complete.All(x => x) ? Result.Observed : Result.Refused;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return Result.Deadline; }
        catch (IOException) { return Result.Refused; }
    }

    private interface IOwnedProcess : IDisposable
    {
        int Pid { get; }
        bool StillOwned { get; }
        Task<bool> WaitCleanExit(CancellationToken deadline);
    }

    private sealed class Child : IDisposable
    {
        private readonly EmbeddedQaObservationContext _assigned;
        private readonly IOwnedProcess _process;
        private readonly Stream _request, _reply;
        private bool _spent;

        internal Child(EmbeddedQaObservationContext assigned, IOwnedProcess process, Stream request, Stream reply)
        { _assigned = assigned; _process = process; _request = request; _reply = reply; }

        internal int Pid => _process.Pid;

        internal static Child Start(EmbeddedQaObservationContext assigned, Simulation mode)
        {
            // Fixed self-apphost only. Redirection is inherited anonymously by
            // the created process, with no named endpoint or later PID attach.
            string app = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
            if (!string.Equals(Path.GetFullPath(app), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Use the built Windows smoke executable directly.");
            var start = new ProcessStartInfo(app)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (string value in new[] { "--synthetic-child", ((byte)assigned.Role).ToString(CultureInfo.InvariantCulture),
                assigned.Run.ToString("N"), assigned.ManifestSha256, assigned.Slot.ToString(CultureInfo.InvariantCulture), mode.ToString() })
                start.ArgumentList.Add(value);
            var p = Process.Start(start) ?? throw new InvalidOperationException("Synthetic QA child did not start.");
            try { return new Child(assigned, new RedirectedProcess(p), p.StandardInput.BaseStream, p.StandardOutput.BaseStream); }
            catch { try { RedirectedProcess.Reap(p); } finally { p.Dispose(); } throw; }
        }

        internal bool StillOwned(EmbeddedQaObservationContext expected) => _assigned.Matches(expected) && _process.StillOwned;

        internal async Task<EmbeddedQaPublicObservation> Read(EmbeddedQaObservationContext expected,
            long generation, CancellationToken deadline)
        {
            if (_spent || !StillOwned(expected)) throw new IOException("Wrong or unavailable role process.");
            _spent = true;
            await _request.WriteAsync(ObservationFrame.Request(expected, generation), deadline);
            await _request.FlushAsync(deadline);
            var frame = new byte[ObservationFrame.ReplyBytes];
            await _reply.ReadExactlyAsync(frame, deadline);
            if (!StillOwned(expected) || !ObservationFrame.TryReadReply(frame, expected, generation, Pid, out var snapshot))
                throw new IOException("Wrong observation context, generation or process.");
            return snapshot;
        }

        internal async Task FinishObservation(CancellationToken deadline)
        {
            if (!StillOwned(_assigned)) throw new IOException("Observation role already lost.");
            await _request.WriteAsync(new byte[] { ObservationFrame.ObservationComplete }, deadline);
            await _request.FlushAsync(deadline);
            _request.Dispose();
        }

        internal async Task<bool> ConfirmExit(CancellationToken deadline)
        {
            var extra = new byte[1];
            if (await _reply.ReadAsync(extra, deadline) != 0) return false;
            return await _process.WaitCleanExit(deadline);
        }

        public void Dispose()
        {
            try { _request.Dispose(); }
            finally
            {
                try { _process.Dispose(); }
                finally { _reply.Dispose(); }
            }
        }
    }

    // Existing standard-pipe smoke keeps its same process ownership contract.
    private sealed class RedirectedProcess : IOwnedProcess
    {
        private readonly Process _process;
        private readonly SafeProcessHandle _handle;

        internal RedirectedProcess(Process started)
        { _process = started; _handle = started.SafeHandle; Pid = started.Id; }

        public int Pid { get; }
        private bool SameHandle => !_handle.IsInvalid && !_handle.IsClosed && ReferenceEquals(_handle, _process.SafeHandle) &&
            _process.Id == Pid;
        public bool StillOwned => SameHandle && !_process.HasExited;

        public async Task<bool> WaitCleanExit(CancellationToken deadline)
        {
            await _process.WaitForExitAsync(deadline);
            return SameHandle && _process.ExitCode == 0;
        }

        public void Dispose()
        {
            try { Reap(_process); }
            finally { _process.Dispose(); }
        }

        internal static void Reap(Process p)
        {
            if (p.HasExited) return;
            try { p.Kill(); } catch (InvalidOperationException) when (p.HasExited) { }
            if (!p.WaitForExit(2000))
                throw new InvalidOperationException("The exact synthetic QA child did not exit.");
        }
    }

    private static int RunChild(string[] args)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected || args.Length != 6 ||
            !TryReadChildArgs(args, out var assigned, out var mode)) return 2;
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        return RunSyntheticObservation(input, output, assigned, mode);
    }

    private static bool TryReadChildArgs(string[] args, out EmbeddedQaObservationContext assigned, out Simulation mode)
    {
        assigned = default;
        mode = default;
        return args.Length >= 6 && byte.TryParse(args[1], out byte role) &&
            Guid.TryParseExact(args[2], "N", out var run) &&
            int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out int slot) &&
            Enum.TryParse(args[5], out mode) && Enum.IsDefined(mode) &&
            EmbeddedQaObservationContext.TryCreate((EmbeddedQaObservationRole)role, run, args[3], slot, out assigned);
    }

    private static int RunSyntheticObservation(Stream input, Stream output, EmbeddedQaObservationContext assigned, Simulation mode)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var request = new byte[ObservationFrame.RequestBytes];
        // This synthetic apphost controls its own thread; it alone performs
        // inherited I/O. The linked endpoint sees only completed bounded
        // buffers, matching the unwired game's control-thread contract.
        input.ReadExactlyAsync(request, lifetime.Token).AsTask().WaitAsync(lifetime.Token).GetAwaiter().GetResult();
        var channel = new SyntheticInheritedObservationChannel(assigned) { Request = new MemoryStream(request, false) };
        bool current = mode != Simulation.NoLease;
        var player = assigned.Role == EmbeddedQaObservationRole.OwnerA
            ? new Guid("2441a861-3c45-47f3-88f6-34f0e5c72eec") : new Guid("1b757146-cbe1-44db-b2bd-c526808cf6ca");
        if (!EmbeddedQaPublicObservation.TryCreate(assigned, player,
            new string(assigned.Role == EmbeddedQaObservationRole.OwnerA ? '1' : '2', 64), out var local)) return 4;
        using var source = EmbeddedQaSupervisorObservationSource.CreateSynthetic(local, () => current);
        if (!EmbeddedQaInheritedObservationEndpoint.TryAttachSynthetic(channel, source, out var endpoint) ||
            endpoint.PumpOnceOnControlThread() != EmbeddedQaEndpointStep.ReplyStaged) return 5;
        if (mode == Simulation.Stall) { Thread.Sleep(TimeSpan.FromSeconds(4)); return 6; }
        var response = channel.Reply;
        if (mode == Simulation.StaleGeneration)
        {
            if (!ObservationFrame.TryReadRequest(request, out _, out long generation)) return 6;
            response = ObservationFrame.Reply(local, generation - 1, Environment.ProcessId);
        }
        if (mode == Simulation.WrongProcessId) Array.Fill(response, (byte)0xFF, 64, 4);
        if (mode == Simulation.WrongReplyRole) response[3] = (byte)EmbeddedQaObservationRole.OwnerA;
        output.WriteAsync(response.AsMemory(0, mode == Simulation.ShortFrame ? response.Length - 1 : response.Length), lifetime.Token)
            .AsTask().WaitAsync(lifetime.Token).GetAwaiter().GetResult();
        if (mode == Simulation.DuplicateFrame)
            output.WriteAsync(response.AsMemory(), lifetime.Token).AsTask().WaitAsync(lifetime.Token).GetAwaiter().GetResult();
        output.FlushAsync(lifetime.Token).WaitAsync(lifetime.Token).GetAwaiter().GetResult();
        if (mode is Simulation.ShortFrame or Simulation.ExitsAfterReply) return 7;
        if (mode == Simulation.LeaseLostAfterReply) current = false;

        var completion = new byte[1];
        int received = input.ReadAsync(completion.AsMemory(), lifetime.Token)
            .AsTask().WaitAsync(lifetime.Token).GetAwaiter().GetResult();
        channel.CleanEof = input.ReadAsync(new byte[1].AsMemory(), lifetime.Token)
            .AsTask().WaitAsync(lifetime.Token).GetAwaiter().GetResult() == 0;
        channel.Completion = new MemoryStream(completion, 0, received, writable: false);
        return endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Observed ? 0 : 8;
    }
}
