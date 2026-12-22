using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace SailwindCoop.WorldServer
{
    // NTFS output selected by the operator. Pin every named ancestor before
    // preview, and keep it through the final move. The selected directory's
    // stable volume + file identity binds a second process to the same parent.
    internal sealed class StoppedWorldPackOutputParent : IDisposable
    {
        private readonly List<SafeFileHandle> _held = new List<SafeFileHandle>();
        internal string Identity { get; private set; }
        internal string DirectoryPath { get; private set; }
        internal bool IsHeld => _held.Count != 0;

        private StoppedWorldPackOutputParent() { }

        internal static StoppedWorldPackOutputParent Open(string exact) => Open(exact, createMissing: false);

        // Only a confirmed ordinary New may create absent parent segments. Each
        // existing predecessor is pinned before resolving the next single leaf.
        internal static StoppedWorldPackOutputParent OpenForNewRoot(string exact) => Open(exact, createMissing: true);

        private static StoppedWorldPackOutputParent Open(string exact, bool createMissing)
        {
            if (!StoppedWorldPackProof.SupportsActivationVolume(exact) ||
                !string.Equals(Path.GetFullPath(exact), exact, EmbeddedLocalOwnerPin.PathComparison))
                throw new InvalidDataException("A literal fixed local NTFS output directory is required.");
            var chain = new Stack<string>();
            for (var dir = new DirectoryInfo(exact); dir.Parent != null; dir = dir.Parent)
                chain.Push(dir.FullName);
            if (chain.Count == 0) throw new InvalidDataException("Select a named output directory, not the volume root.");
            var pin = new StoppedWorldPackOutputParent { DirectoryPath = exact };
            try
            {
                while (chain.Count != 0)
                {
                    string part = chain.Pop();
                    if (createMissing && !Directory.Exists(part)) Directory.CreateDirectory(part);
                    pin._held.Add(WindowsRegularReadHandle.PinOrdinaryDirectory(part, out string id));
                    pin.Identity = id;
                }
                return pin;
            }
            catch { pin.Dispose(); throw; }
        }

        internal void CreateAndPinWorld(Guid world)
        {
            if (!IsHeld || world == Guid.Empty) throw new InvalidOperationException("The selected world root is not held.");
            _held.Add(WindowsRegularReadHandle.CreatePinnedWorld(_held[_held.Count - 1], world));
        }

        internal void RequireHeldWorld(string path)
        {
            if (!IsHeld || !string.Equals(Path.GetDirectoryName(path), DirectoryPath, EmbeddedLocalOwnerPin.PathComparison) ||
                !WindowsRegularReadHandle.MatchesHeldDirectory(_held[_held.Count - 1], path))
                throw new InvalidDataException("The published world directory is no longer the selected physical directory.");
        }

        public void Dispose()
        {
            for (int i = _held.Count - 1; i >= 0; --i) _held[i].Dispose();
            _held.Clear();
        }
    }
}