#nullable enable
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static int RunStagedChild(string[] args)
    {
        if (args.Length != 8 || !TryReadChildArgs(args, out var assigned, out var mode) ||
            !long.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out long inputToken) ||
            !long.TryParse(args[7], NumberStyles.None, CultureInfo.InvariantCulture, out long outputToken) ||
            inputToken <= 0 || outputToken <= 0 || inputToken == outputToken) return 2;
        if (!IsExactStagedChildImage(assigned)) return 12;
        try
        {
            // Numbers locate ends already inherited by this inert fixture; no
            // pipe is opened by name. Nothing reads or writes standard I/O.
            using var input = new AnonymousPipeClientStream(PipeDirection.In, args[6]);
            using var output = new AnonymousPipeClientStream(PipeDirection.Out, args[7]);
            return RunSyntheticObservation(input, output, assigned, mode);
        }
        catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidOperationException ||
            e is UnauthorizedAccessException || e is OperationCanceledException) { return 9; }
    }

    private static bool IsExactStagedChildImage(EmbeddedQaObservationContext context)
    {
        const string stem = "SailwindCoop.EmbeddedQaSupervisorSmoke";
        string role = context.Role == EmbeddedQaObservationRole.OwnerA ? "clientA" : "clientB";
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var parent = Directory.GetParent(directory);
        return parent?.Parent?.Name == "SailwindCoop.StagedObservationQA" && parent.Name == context.Run.ToString("N") &&
            Path.GetFileName(directory) == role && string.Equals(Directory.GetCurrentDirectory(), directory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Environment.ProcessPath, Path.Combine(directory, stem + ".exe"), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(typeof(Program).Assembly.Location, Path.Combine(directory, stem + ".dll"), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task RunStagedCases(string[] reviewed)
    {
        if (!Environment.Is64BitProcess) throw new InvalidOperationException("The private tool stage requires a Windows x64 apphost.");
        var wrong = (string[])reviewed.Clone();
        // Keep a valid hex pin and change only the expected bytes; no altered
        // executable or launch attempt is needed to exercise source refusal.
        wrong[0] = (wrong[0][0] == '1' ? "2" : "1") + wrong[0][1..];
        ExpectRefused(() => { using var bad = StagedToolFixture.Create(wrong); },
            "An altered independent apphost pin is refused before stage creation or child execution");
        string retiredRun;
        using (var fixture = StagedToolFixture.Create(reviewed))
        using (var stage = fixture.Verify())
        {
            retiredRun = fixture.RunDirectory;
            AssertSharingRefused(fixture.ImageA);
            AssertSharingRefused(fixture.PayloadB);
            Console.WriteLine("PASS Both exact staged roles deny input writes while retained");
            using var owner = StagedProcess.Start(stage.Owner, Simulation.Normal);
            using var guest = StagedProcess.Start(stage.Guest, Simulation.Normal);
            Check(RefusesUnconfirmedExit(stage.Dispose) && RefusesUnconfirmedExit(fixture.Dispose) &&
                Directory.Exists(fixture.A) && File.Exists(fixture.ManifestPath),
                "Both lease and stage refuse cleanup while exact staged children are still retained");
            Check(await ObserveOwnedPair(owner, guest, stage.Owner.Context, stage.Guest.Context, NormalDeadline) == Result.Observed,
                "Distinct sealed apphosts complete one operation on dedicated inherited handles");
            ExpectRefused(() => { using var other = StagedProcess.Start(stage.Guest, Simulation.Normal); },
                "An already spent exact staged role cannot launch again");
        }
        Check(!Directory.Exists(retiredRun), "Confirmed process exit retires the exact created stage directory");
        using (var fixture = StagedToolFixture.Create(reviewed))
        {
            Check(fixture.RefusesCleanupAtReservedUnownedLeaf(), "A reserved basename the stage did not create is never adopted or deleted");
            Check(fixture.RefusesUnrelatedCreationDuringCleanup(), "Cleanup cannot vouch for a regular staged file with another creation handle");
        }
        RejectStage("Modified per-run manifest is refused before launch", f => File.AppendAllText(f.ManifestPath, " "));
        using (var anotherRun = StagedToolFixture.Create(reviewed))
            RejectStage("Even the genuine manifest from another tool run is refused",
                f => f.CopyOtherRunManifest(anotherRun));
        RejectStage("A different payload with the approved filename is refused before launch",
            f => File.WriteAllText(f.PayloadB, "inert tamper fixture, never executed"));
        RejectStage("Unexpected file in either fixed role is refused before launch", f => f.AddOwnedProbe());
        using (var fixture = StagedToolFixture.Create(reviewed))
            fixture.WithKnownSyntheticLink(() => ExpectRefused(() => { using var stage = fixture.Verify(); },
                "Same bytes through two hard-linked staged names are refused"));
        await CheckChild(Simulation.LeaseLostAfterReply, Result.Refused, NormalDeadline,
            "Lease retired inside the exact staged child cannot finish");
        await CheckChild(Simulation.StaleGeneration, Result.Refused, NormalDeadline,
            "Previous generation on a valid inherited channel is refused");
        await CheckChild(Simulation.Stall, Result.Deadline, TimeSpan.FromSeconds(1),
            "Only the exact timed-out staged child is reaped");
        Console.WriteLine("Sealed staged observation tool: 16 passed, 0 failed (inert fixture only).");

        static bool RefusesUnconfirmedExit(Action dispose)
        {
            try { dispose(); }
            catch (InvalidOperationException e) when (e.Message.StartsWith("Staged child exit is unconfirmed;", StringComparison.Ordinal))
            { return true; }
            return false;
        }

        static void AssertSharingRefused(string file)
        {
            try { using var write = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.Read); }
            catch (IOException e) when ((e.HResult & 0xFFFF) == 32) { return; }
            throw new InvalidOperationException("A verified staged file incorrectly permits writes.");
        }

        void RejectStage(string label, Action<StagedToolFixture> change)
        {
            using var fixture = StagedToolFixture.Create(reviewed);
            change(fixture);
            ExpectRefused(() => { using var stage = fixture.Verify(); }, label);
        }

        async Task CheckChild(Simulation mode, Result expected, TimeSpan time, string label)
        {
            using var fixture = StagedToolFixture.Create(reviewed);
            using var stage = fixture.Verify();
            using var owner = StagedProcess.Start(stage.Owner, Simulation.Normal);
            using var guest = StagedProcess.Start(stage.Guest, mode);
            Check(await ObserveOwnedPair(owner, guest, stage.Owner.Context, stage.Guest.Context, time) == expected, label);
        }

        static void ExpectRefused(Action action, string label)
        {
            try { action(); }
            catch (InvalidDataException) { Check(true, label); return; }
            Check(false, label);
        }

        static void Check(bool success, string label)
        {
            if (!success) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr reserved);
}
