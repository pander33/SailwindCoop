#nullable enable
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SailwindCoop.Runtime;
using SailwindCoop.Tools.EmbeddedOwnerQa;

internal static partial class Program
{
    // One closed test suite, not a command-line executable/path selector.
    // The independently pinned inputs can only be this already-running inert
    // apphost, its managed payload and its two known SDK manifests.
    private sealed class StagedToolFixture : IDisposable
    {
        private const string Stem = "SailwindCoop.EmbeddedQaSupervisorSmoke";
        internal const string ExtraProbe = "unapproved-synthetic-probe.txt";
        private const string Manifest = "approved-tool-inputs.json";
        private const long MaximumToolFile = 64 * 1024 * 1024;
        private static readonly string[] Names = { Stem + ".exe", Stem + ".dll", Stem + ".deps.json", Stem + ".runtimeconfig.json" };

        private readonly List<SafeFileHandle> _directories = new();
        private readonly List<FileStream> _source = new();
        private readonly Dictionary<string, SafeFileHandle> _created = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SafeFileHandle> _directoryPins = new(StringComparer.OrdinalIgnoreCase);
        private readonly string[] _pins = new string[Names.Length];
        private readonly string _root, _sourceRoot;
        private readonly Guid _run;
        private SafeFileHandle? _runDirectory, _ownerDirectory, _guestDirectory;
        private int _activeChildren;
        private byte[] _approved = Array.Empty<byte>();
        private string _manifestSeal = "";
        private bool _disposed, _verified;

        private StagedToolFixture(string root, Guid run, string sourceRoot) { _root = root; _run = run; _sourceRoot = sourceRoot; }
        internal string RunDirectory => _root;
        internal string A => Path.Combine(_root, "clientA");
        internal string B => Path.Combine(_root, "clientB");
        internal string ManifestPath => Path.Combine(_root, Manifest);
        internal string ImageA => Path.Combine(A, Names[0]);
        internal string ImageB => Path.Combine(B, Names[0]);
        internal string PayloadB => Path.Combine(B, Names[1]);

        internal static bool AreReviewedPins(IReadOnlyList<string> reviewed) =>
            reviewed.Count == Names.Length && reviewed.All(EmbeddedQaObservationContext.IsNonzeroHex32);

        internal static StagedToolFixture Create(IReadOnlyList<string> reviewed)
        {
            if (!AreReviewedPins(reviewed)) throw new InvalidDataException("Expected four independently reviewed tool pins.");
            string root = Path.GetFullPath(AppContext.BaseDirectory);
            if (!string.Equals(typeof(Program).Assembly.Location, Path.Combine(root, Names[1]), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Environment.ProcessPath, Path.Combine(root, Names[0]), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Run the exact built inert apphost directly.");
            string temp = Path.GetFullPath(Path.GetTempPath());
            var heldTemp = new List<SafeFileHandle>();
            try
            {
                HoldDirectories(temp, heldTemp);
                string parent = Path.Combine(temp, "SailwindCoop.StagedObservationQA");
                Guid run = Guid.NewGuid();
                string runRoot = Path.Combine(parent, run.ToString("N"));
                var fixture = new StagedToolFixture(runRoot, run, root);
                try
                {
                    fixture._directories.AddRange(heldTemp);
                    heldTemp.Clear();
                    fixture.Stage(reviewed, parent);
                    return fixture;
                }
                catch { fixture.Dispose(); throw; }
            }
            finally { foreach (var dir in heldTemp) dir.Dispose(); }
        }

        private void Stage(IReadOnlyList<string> reviewed, string parent)
        {
            HoldDirectories(_sourceRoot, _directories);
            for (int i = 0; i < Names.Length; i++)
            {
                var source = OpenFile(Path.Combine(_sourceRoot, Names[i]), MaximumToolFile);
                _source.Add(source);
                _pins[i] = Digest(source);
                if (!string.Equals(_pins[i], reviewed[i], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The fixed inert tool input does not match its independently reviewed pin: " + Names[i]);
            }

            // No output directory, copy or launch can be reached before all
            // four fixed source files match the separately supplied pins.
            Directory.CreateDirectory(parent);
            var parentDirectory = OpenDirectory(parent);
            _directories.Add(parentDirectory);
            _runDirectory = CreateAndPinDirectory(parentDirectory, _root);
            _ownerDirectory = CreateAndPinDirectory(_runDirectory, A);
            _guestDirectory = CreateAndPinDirectory(_runDirectory, B);

            for (int i = 0; i < Names.Length; i++)
            {
                var source = _source[i];
                foreach (string role in new[] { A, B })
                {
                    source.Position = 0;
                    using var target = CreateOwnedFile(Path.Combine(role, Names[i]));
                    source.CopyTo(target);
                }
            }

            // This seal is computed from held, independently known tool inputs
            // and the selected role/run layout, not adopted from any input file.
            _approved = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 1,
                run = _run.ToString("N"),
                roles = new[] { new { directory = "clientA", role = 1, slot = 0 }, new { directory = "clientB", role = 2, slot = 2 } },
                files = Names.Select((name, i) => new { name, sha256 = _pins[i] }).ToArray(),
            });
            _manifestSeal = HexHash(_approved);
            using var manifest = CreateOwnedFile(ManifestPath);
            manifest.Write(_approved);
        }

        internal StagedToolLease Verify()
        {
            if (_disposed || _verified) throw new InvalidOperationException("The private tool stage has already been consumed.");
            var held = new List<FileStream>(1 + 2 * Names.Length);
            try
            {
                var manifest = OpenFile(ManifestPath, 4096);
                held.Add(manifest);
                RequireCreatedFile(manifest);
                var actual = new byte[checked((int)manifest.Length)];
                manifest.ReadExactly(actual);
                if (HexHash(actual) != _manifestSeal || !actual.AsSpan().SequenceEqual(_approved))
                    throw new InvalidDataException("Staged tool run manifest does not match the retained seal.");
                foreach (string role in new[] { A, B })
                {
                    CheckInventory(role);
                    for (int i = 0; i < Names.Length; i++)
                    {
                        var input = OpenFile(Path.Combine(role, Names[i]), MaximumToolFile);
                        held.Add(input);
                        RequireCreatedFile(input);
                        if (Digest(input) != _pins[i])
                            throw new InvalidDataException("Staged tool file differs from its known self-apphost input.");
                    }
                    CheckInventory(role);
                }
                _verified = true;
                return new StagedToolLease(this, held);
            }
            catch { foreach (var file in held) file.Dispose(); throw; }
        }

        internal sealed class StagedToolLease : IDisposable
        {
            private readonly StagedToolFixture _fixture;
            private readonly List<FileStream> _held;
            private bool _closed;
            internal readonly StagedRole Owner, Guest;

            internal StagedToolLease(StagedToolFixture fixture, List<FileStream> held)
            {
                _fixture = fixture;
                _held = held;
                Owner = new StagedRole(this, fixture.A, MakeContext(EmbeddedQaObservationRole.OwnerA, 0));
                Guest = new StagedRole(this, fixture.B, MakeContext(EmbeddedQaObservationRole.GuestB, 2));
            }

            private EmbeddedQaObservationContext MakeContext(EmbeddedQaObservationRole role, int slot)
            {
                if (!EmbeddedQaObservationContext.TryCreate(role, _fixture._run, _fixture._manifestSeal, slot, out var context))
                    throw new InvalidDataException("Bad sealed tool stage.");
                return context;
            }

            internal bool IsHeld(StagedRole role)
            {
                if (_closed || _fixture._disposed || (!ReferenceEquals(role, Owner) && !ReferenceEquals(role, Guest))) return false;
                try
                {
                    if (_fixture._directories.Any(d => d.IsClosed || d.IsInvalid) ||
                        _fixture._directoryPins.Values.Any(d => d.IsClosed || d.IsInvalid)) return false;
                    StagedInputHandle.RequireNamedDirectory(_fixture._runDirectory, _fixture._root);
                    StagedInputHandle.RequireNamedDirectory(_fixture._ownerDirectory, Owner.Directory);
                    StagedInputHandle.RequireNamedDirectory(_fixture._guestDirectory, Guest.Directory);
                    CheckInventory(Owner.Directory);
                    CheckInventory(Guest.Directory);
                    foreach (var file in _fixture._source.Concat(_held))
                        StagedInputHandle.RequireSingleNamedFile(file.SafeFileHandle, file.Name);
                    return true;
                }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException ||
                    e is ObjectDisposedException) { return false; }
            }

            internal void RegisterChild() => Interlocked.Increment(ref _fixture._activeChildren);
            internal void ConfirmExit() => Interlocked.Decrement(ref _fixture._activeChildren);

            public void Dispose()
            {
                if (_closed) return;
                _fixture.RequireChildrenExited();
                _closed = true;
                foreach (var file in _held) file.Dispose();
            }
        }

        internal sealed class StagedRole(StagedToolLease owner, string directory, EmbeddedQaObservationContext context)
        {
            internal string Directory { get; } = directory;
            internal string Image => Path.Combine(Directory, Names[0]);
            internal EmbeddedQaObservationContext Context { get; } = context;
            private int _spent, _active;
            internal bool IsHeld() => owner.IsHeld(this);
            internal bool TrySpend() => Interlocked.CompareExchange(ref _spent, 1, 0) == 0;
            internal void RegisterChild()
            {
                if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
                    throw new InvalidOperationException("Staged role already has a retained process.");
                owner.RegisterChild();
            }
            internal void ConfirmExit()
            {
                if (Interlocked.Exchange(ref _active, 0) != 0) owner.ConfirmExit();
            }
        }

        private static void CheckInventory(string role)
        {
            var names = Directory.EnumerateFileSystemEntries(role).Take(Names.Length + 1)
                .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
            if (!names.SequenceEqual(Names.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                throw new InvalidDataException("Unexpected file in staged inert tool role.");
        }

        private static FileStream OpenFile(string path, long maximum)
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Staged tool file alias or wrong path kind.");
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                StagedInputHandle.RequireSingleNamedFile(file.SafeFileHandle, path);
                if (file.Length < 1L || file.Length > maximum) throw new InvalidDataException("Invalid bounded staged file size.");
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        private static string HexHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        private static string Digest(FileStream file)
        {
            file.Position = 0;
            return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        }

        private static void HoldDirectories(string path, List<SafeFileHandle> held)
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string root = Path.GetPathRoot(path) ?? "";
            if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new InvalidDataException("A fixed local path is required for the tool stage.");
            var chain = new Stack<string>();
            for (var entry = new DirectoryInfo(path); entry.Parent != null; entry = entry.Parent) chain.Push(entry.FullName);
            while (chain.TryPop(out string? directory)) HoldDirectory(directory, held);
        }

        private static void HoldDirectory(string path, List<SafeFileHandle> held) => held.Add(OpenDirectory(path));


        private static SafeFileHandle OpenDirectory(string path)
        {
            // No delete share along the exact path; separate required app/file
            // leases prevent replacement and writes. No stream content here.
            var directory = CreateFileW(path, 0x81, FileShare.Read | FileShare.Write, IntPtr.Zero,
                FileMode.Open, 0x02000000 | 0x00200000, IntPtr.Zero);
            try
            {
                StagedInputHandle.RequireNamedDirectory(directory, path);
                return directory;
            }
            catch { directory.Dispose(); throw; }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
            IntPtr attributes, FileMode disposition, uint flags, IntPtr template);

        private void RequireChildrenExited()
        {
            if (Volatile.Read(ref _activeChildren) != 0)
                throw new InvalidOperationException("Staged child exit is unconfirmed; leaving the exact inputs and directory intact.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            RequireChildrenExited();
            _disposed = true;
            try
            {
                if (_runDirectory != null) RetireCreatedStage();
            }
            finally
            {
                _guestDirectory?.Dispose();
                _ownerDirectory?.Dispose();
                _runDirectory?.Dispose();
                foreach (var pin in _directoryPins.Values) pin.Dispose();
                foreach (var leaf in _created.Values) leaf.Dispose();
                foreach (var source in _source) source.Dispose();
                foreach (var directory in _directories) directory.Dispose();
            }
        }

        private SafeFileHandle CreateAndPinDirectory(SafeFileHandle parent, string path)
        {
            var created = StagedFileCustody.CreateDirectory(parent, path);
            try
            {
                _directoryPins.Add(path, StagedFileCustody.PinDirectory(created, path));
                return created;
            }
            catch { created.Dispose(); throw; }
        }

        private FileStream CreateOwnedFile(string path)
        {
            // Never record a pre-existing leaf, even when it has a fixed name.
            var created = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                _created.Add(path, StagedFileCustody.RetainNewFile(created));
                return created;
            }
            catch { created.Dispose(); throw; }
        }

        private void RequireCreatedFile(FileStream input)
        {
            if (!_created.TryGetValue(input.Name, out var created))
                throw new InvalidDataException("Staged input was not created by this run.");
            StagedInputHandle.RequireSingleNamedFile(created, input.Name);
            StagedFileCustody.RequireSameFile(created, input.SafeFileHandle);
        }

        private void RetireCreatedStage()
        {
            RequireChildrenExited();
            CheckCleanupInventory();
            var deletions = new List<SafeFileHandle>(_created.Count);
            try
            {
                // Prove all owned leaves before deleting any. Each proof and
                // the later disposition target the same open Windows handle.
                foreach (var (path, created) in _created)
                {
                    StagedInputHandle.RequireSingleNamedFile(created, path);
                    deletions.Add(StagedFileCustody.OpenFileForRetirement(path, created));
                }
                CheckCleanupInventory();
                foreach (var delete in deletions) StagedFileCustody.MarkForRetirement(delete);
            }
            finally { foreach (var delete in deletions) delete.Dispose(); }

            foreach (var created in _created.Values) created.Dispose();
            _created.Clear();
            RetireDirectory(_guestDirectory, B);
            RetireDirectory(_ownerDirectory, A);
            RetireDirectory(_runDirectory, _root);
        }

        private void CheckCleanupInventory()
        {
            CheckDirectory(_runDirectory, _root,
                (_ownerDirectory == null ? Array.Empty<string>() : new[] { A })
                    .Concat(_guestDirectory == null ? Array.Empty<string>() : new[] { B }));
            if (_ownerDirectory != null) CheckDirectory(_ownerDirectory, A, Array.Empty<string>());
            if (_guestDirectory != null) CheckDirectory(_guestDirectory, B, Array.Empty<string>());

            void CheckDirectory(SafeFileHandle? held, string path, IEnumerable<string> subdirs)
            {
                StagedInputHandle.RequireNamedDirectory(held, path);
                var expected = new HashSet<string>(subdirs.Concat(_created.Keys.Where(file =>
                    string.Equals(Path.GetDirectoryName(file), path, StringComparison.OrdinalIgnoreCase))),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var actual in Directory.EnumerateFileSystemEntries(path).Take(expected.Count + 1))
                    if (!expected.Remove(actual))
                        throw new InvalidDataException("Unowned entry in the tool stage; leaving the fixture intact.");
                if (expected.Count != 0)
                    throw new InvalidDataException("Tracked entry missing from the tool stage; leaving the fixture intact.");
            }
        }

        private void RetireDirectory(SafeFileHandle? held, string path)
        {
            if (held == null) return;
            _directoryPins[path].Dispose();
            // The original creation handle stays live across the reopen.
            StagedFileCustody.RetireDirectory(held, path);
            held.Dispose();
        }

        // Test-only mutations. Each deliberate leaf still has explicit
        // synthetic ownership during cleanup; never adopt test collisions.
        internal void AddOwnedProbe()
        {
            using var file = CreateOwnedFile(Path.Combine(A, ExtraProbe));
            file.WriteByte(1);
        }

        internal void CopyOtherRunManifest(StagedToolFixture other)
        {
            using var source = OpenFile(other.ManifestPath, 4096);
            other.RequireCreatedFile(source);
            using var target = new FileStream(ManifestPath, FileMode.Truncate, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }

        internal void WithKnownSyntheticLink(Action check)
        {
            RemoveCreatedTestLeaf(ImageB);
            if (!CreateHardLinkW(ImageB, ImageA, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            try { check(); }
            finally
            {
                var original = _created[ImageA];
                StagedInputHandle.RequireNamedFile(original, ImageA, 2);
                using var link = StagedFileCustody.OpenFileForRetirement(ImageB, original, 2);
                StagedFileCustody.UnlinkKnownSyntheticTestEntry(link);
            }
        }

        internal bool RefusesUnrelatedCreationDuringCleanup()
        {
            try { using var wronglyProved = StagedFileCustody.OpenFileForRetirement(ImageA, _created[ManifestPath]); }
            catch (InvalidDataException e) when (e.Message == "Opened file does not match the retained creation object.")
            { return true; }
            return false;
        }

        internal bool RefusesCleanupAtReservedUnownedLeaf()
        {
            RemoveCreatedTestLeaf(PayloadB);
            SafeFileHandle createdByTest;
            using (var probe = new FileStream(PayloadB, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                createdByTest = StagedFileCustody.RetainNewFile(probe);
                probe.WriteByte(42);
            }
            using (createdByTest)
            {
                try
                {
                    try { using var wronglyAdopted = CreateOwnedFile(PayloadB); }
                    catch (IOException e) when ((e.HResult & 0xFFFF) is 80 or 183)
                    {
                        try { RetireCreatedStage(); }
                        catch (InvalidDataException)
                        {
                            using var surviving = OpenFile(PayloadB, 1);
                            StagedFileCustody.RequireSameFile(createdByTest, surviving.SafeFileHandle);
                            return surviving.ReadByte() == 42 && Directory.Exists(A);
                        }
                    }
                    return false;
                }
                finally
                {
                    using var delete = StagedFileCustody.OpenFileForRetirement(PayloadB, createdByTest);
                    StagedFileCustody.MarkForRetirement(delete);
                }
            }
        }

        private void RemoveCreatedTestLeaf(string path)
        {
            var created = _created[path];
            StagedInputHandle.RequireSingleNamedFile(created, path);
            using var delete = StagedFileCustody.OpenFileForRetirement(path, created);
            StagedFileCustody.MarkForRetirement(delete);
            _created.Remove(path);
            created.Dispose();
        }
    }
}
