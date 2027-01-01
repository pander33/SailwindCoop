using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

// Exercise the shipped adapter with real cache files, without installing the painting mod or starting Unity.
internal static class CustomPaintingsCacheTests
{
    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Custom Paintings cache: hot entry limit does not discard frame assets needed on late join", () =>
            WithCache(c =>
            {
                var old = c.Save(1); c.Queue(old);
                object latest = null;
                for (int id = 2; id <= 160; id++) latest = c.Save(id);
                var cold = c.Resolve(old);
                assert(c.SameBytes(cold, old) && !ReferenceEquals(cold, old), "history was not evicted from RAM or artwork was lost");
                assert(c.QueuedBytes().SequenceEqual(c.Bytes(old)) && c.SameBytes(c.Resolve(latest), latest), "queued bytes or latest frame were lost");
            }));
        test("Custom Paintings cache: source stamps survive byte eviction without retaining old byte arrays", () =>
            WithCache(c =>
            {
                var first = c.Save(1, 512 * 1024);
                c.RememberSource(first);
                var stamped = c.PreparedSource(c.PathOf(first));
                assert(ReferenceEquals(stamped, first), "source stamp did not resolve its hot image");
                for (int id = 2; id <= 80; id++) c.Save(id, 512 * 1024);
                var cold = c.PreparedSource(c.PathOf(first));
                assert(c.SameBytes(cold, stamped) && !ReferenceEquals(cold, stamped), "source stamp retained stale bytes or could not reload the cold image");
                assert(ReferenceEquals(cold, c.Resolve(first)), "freshly loaded image was not reused");
            }));
        test("Custom Paintings cache: readmission never erases art in other saves or later packets of a cold baseline", () =>
            WithCache(c =>
            {
                var early = c.Save(1); var later = c.Save(2);
                // Old users have flat canonical files. No current metadata is available for the other slot or later packet.
                foreach (var image in new[] { early, later })
                {
                    if (string.Equals(c.PathOf(image), c.LegacyPath(image), StringComparison.OrdinalIgnoreCase)) continue;
                    File.Copy(c.PathOf(image), c.LegacyPath(image), true);
                    File.Delete(c.PathOf(image)); // this fixture now has exactly the old, flat asset
                }
                c.Old(c.LegacyPath(early)); c.Old(c.LegacyPath(later));
                string foreignTemp = c.LegacyPath(early) + ".tmp";
                File.WriteAllText(foreignTemp, "another process may still be writing this");
                for (int id = 3; id <= 160; id++)
                {
                    var bytes = c.SavePayload(id);
                    File.WriteAllBytes(Path.Combine(c.DirectoryPath, c.Hex(bytes) + ".png"), bytes);
                }
                c.ResetSession();
                assert(c.SameBytes(c.Resolve(early), early), "first picture missing during catch-up");
                assert(File.Exists(c.LegacyPath(later)) && c.SameBytes(c.Resolve(later), later), "reading the first frame erased unannounced or foreign artwork");
                assert(File.ReadAllText(foreignTemp) == "another process may still be writing this", "another writer's temporary file was deleted");
            }));
        test("Custom Paintings cache: noncanonical and renamed legacy source remains retrievable by its actual hash", () =>
            WithCache(c =>
            {
                byte[] original = c.SavePayload(180), changed = c.SavePayload(181);
                Directory.CreateDirectory(c.DirectoryPath);
                string wrongName = Path.Combine(c.DirectoryPath, c.Hex(changed) + ".png");
                File.WriteAllBytes(wrongName, original);
                var advertised = c.Prepare(wrongName);
                assert(advertised != null && !string.Equals(wrongName, c.PathOf(advertised), StringComparison.OrdinalIgnoreCase),
                    "published the selected path instead of a content-addressed asset");
                c.ResetSession();
                assert(c.SameBytes(c.Resolve(advertised), advertised), "active source could not be served after cold eviction");
                var other = c.Save(181); c.ResetSession();
                assert(File.ReadAllBytes(wrongName).SequenceEqual(original) && c.SameBytes(c.Resolve(other), other),
                    "filling the expected hash clobbered an unrelated edited legacy file or served the wrong bytes");
                var hot = c.Save(182);
                File.WriteAllBytes(c.PathOf(hot), changed);
                c.Old(c.PathOf(hot));
                var safe = c.Resolve(hot);
                assert(c.SameBytes(safe, hot) && File.ReadAllBytes(c.PathOf(safe)).SequenceEqual(c.Bytes(hot)) &&
                    File.ReadAllBytes(c.PathOf(hot)).SequenceEqual(changed),
                    "a warm hit supplied an edited visual path or overwrote the edited file");
            }));
        test("Custom Paintings cache: independent clients may publish the same bytes without touching each other's work", () =>
            WithCache(first => Program.WithRuntimeAssembly(dll =>
            {
                var second = new Fixture(dll);
                Directory.CreateDirectory(first.DirectoryPath);
                using (var barrier = new System.Threading.Barrier(2))
                {
                    Action<Fixture> publish = f =>
                    {
                        for (int id = 1; id <= 12; id++)
                        {
                            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("independent writer stalled");
                            var result = f.Save(id, 128 * 1024);
                            if (result == null || !File.ReadAllBytes(f.PathOf(result)).SequenceEqual(f.Bytes(result)))
                                throw new Exception("incomplete or misidentified content");
                        }
                    };
                    System.Threading.Tasks.Task.WaitAll(System.Threading.Tasks.Task.Run(() => publish(first)),
                        System.Threading.Tasks.Task.Run(() => publish(second)));
                }
                assert(Directory.GetFiles(first.DirectoryPath, "*.png", SearchOption.AllDirectories).Length == 12 &&
                    Directory.GetFiles(first.DirectoryPath, "*.tmp", SearchOption.AllDirectories).Length == 0,
                    "duplicate final assets or leaked operation-owned staging files");
            })));
    }

    private static void WithCache(Action<Fixture> run)
    {
        Program.WithRuntimeAssembly(dll =>
        {
            string temp = new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd(Path.DirectorySeparatorChar);
            string root = Path.GetFullPath(Path.Combine(temp, "coop-paint-cache-" + Guid.NewGuid().ToString("N")));
            if (!String.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase))
                throw new Exception("fixture refused to create or remove a directory outside Temp");
            var cachePath = typeof(BepInEx.Paths).GetProperty("CachePath");
            var set = cachePath.GetSetMethod(true);
            var prior = cachePath.GetValue(null, null);
            try
            {
                set.Invoke(null, new object[] { root });
                Directory.CreateDirectory(root);
                var fixture = new Fixture(dll);
                string expected = Path.GetFullPath(Path.Combine(root, "SailwindCoop", "Paintings"));
                if (!String.Equals(expected, Path.GetFullPath(fixture.DirectoryPath), StringComparison.OrdinalIgnoreCase))
                    throw new Exception("fixture refused to use a non-temporary cache");

                run(fixture);
            }
            finally
            {

                set.Invoke(null, new[] { prior });
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        });
    }

    private sealed class Fixture
    {
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        private readonly Type compat;
        private readonly object png;
        internal Fixture(Assembly dll)
        {
            compat = dll.GetType("SailwindCoop.Sync.CustomPaintingsCompat", true);
            png = Enum.Parse(dll.GetType("SailwindCoop.Net.PaintingImageFormat", true), "Png");
        }
        private object Call(string method, params object[] args) => compat.GetMethod(method, Static).Invoke(null, args);
        internal string DirectoryPath => (string)compat.GetProperty("CacheDir", Static).GetValue(null, null);
        internal byte[] SavePayload(int id, int length = 32)
        {
            var bytes = new byte[length]; BitConverter.GetBytes(id).CopyTo(bytes, 0); return bytes;
        }
        internal string Hex(byte[] bytes) => (string)Call("HashToHex", Call("ComputeSha256", bytes));
        internal object Save(int id, int length = 32)
        {
            var bytes = SavePayload(id, length);
            var hash = (byte[])Call("ComputeSha256", bytes);
            return Call("SaveBytesToCache", hash, Call("HashToHex", hash), png, bytes);
        }
        private object Value(object item, string field) => item.GetType().GetField(field).GetValue(item);
        internal byte[] Bytes(object image) => (byte[])Value(image, "Bytes");
        internal string PathOf(object image) => (string)Value(image, "CachePath");
        internal string LegacyPath(object image) => Path.Combine(DirectoryPath, (string)Value(image, "Hex") + ".png");
        internal void Old(string path) => File.SetLastWriteTimeUtc(path, new DateTime(2002, 1, 1));
        internal object Resolve(object image)
        {
            object[] args = { Value(image,"Hash"), Value(image,"Hex"), png, null };
            return (bool)Call("TryResolveCachedImage", args) ? args[3] : null;
        }
        internal void RememberSource(object image) =>
            Call("RememberSource", PathOf(image), new FileInfo(PathOf(image)), image);
        internal object PreparedSource(string path)
        {
            object[] args = { path, new FileInfo(path), null };
            return (bool)Call("TryGetPreparedSource", args) ? args[2] : null;
        }
        internal bool SameBytes(object first, object second) => first != null && second != null && Bytes(first).SequenceEqual(Bytes(second));
        internal object Prepare(string path)
        {
            object[] args = { path, null };
            return (bool)Call("TryPrepareLocalImage", args) ? args[1] : null;
        }
        internal void Queue(object image) => Call("EnqueueOutboundImage", null, image);
        internal byte[] QueuedBytes() => (byte[])Value(((IList)compat.GetField("OutboundTransfers", Static).GetValue(null))[0], "Bytes");
        internal void ResetSession() => compat.GetMethod("Reset", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
    }
}
