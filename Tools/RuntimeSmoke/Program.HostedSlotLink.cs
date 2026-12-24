using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // Exercise the product assembly, including its real JSON parser and atomic writer.
    private sealed class SlotLinkApi
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance;
        private readonly Type _type;
        internal SlotLinkApi(Assembly assembly) { _type = assembly.GetType("SailwindCoop.Runtime.HostedSlotLink", true); }
        internal Func<string[]> CaptureWarnings()
        {
            var loggerType = _type.Assembly.GetType("SailwindCoop.Runtime.CoopLog", true);
            object log = Activator.CreateInstance(loggerType, new object[] { null, false });
            _type.Assembly.GetType("SailwindCoop.Plugin", true).GetProperty("Logger", Members | BindingFlags.DeclaredOnly)
                .SetValue(null, log);
            return () => (string[])loggerType.GetMethod("RecentSnapshot").Invoke(log, null);
        }
        internal object New(int slot, int profile) => Activator.CreateInstance(_type, Members, null, new object[] { slot, profile }, null);
        internal object Call(object link, string member, params object[] args) => _type.GetMethod(member, Members).Invoke(link, args);
        internal object Read(string root, int slot, int profile) => Call(null, "Read", root, slot, profile);
        internal T Field<T>(object link, string name) => (T)_type.GetField(name, Members).GetValue(link);
    }

    private static void RunHostedSlotLinkTests(string root)
    {
        void Case(string name, Action<SlotLinkApi, string> action) => Test("HostThisGame T09: " + name,
            () => WithRuntimeAssembly(asm => action(new SlotLinkApi(asm), Path.Combine(root, Guid.NewGuid().ToString("N")))));

        string source = new string('a', 64), published = new string('b', 64), other = new string('c', 64);
        Case("restore decisions and publishing crash", (api, config) =>
        {
            Guid world = Guid.NewGuid();
            Assert(api.Read(config, 1, 0) == null, "missing link");
            object link = api.New(1, 0);
            void Decide(string digest, string expected) =>
                Assert(api.Call(link, "Decide", (object)digest).ToString() == expected, "expected " + expected);
            void Pending()
            {
                Decide(source.ToUpperInvariant(), "OfferRestore");
                Decide(other, "OfferRestoreDiverged");
                Decide(null, "OfferRestoreDiverged");
            }
            api.Call(link, "Begin", world, source);
            Pending();
            Assert(!(bool)api.Call(link, "CompleteIfPublished", source), "an open link cannot be completed");
            api.Call(link, "Write", config);
            link = api.Read(config, 1, 0);
            api.Call(link, "MarkPublishing", published);
            api.Call(link, "Write", config);
            link = api.Read(config, 1, 0);
            Pending();
            Decide(published, "None");
            Assert(!(bool)api.Call(link, "CompleteIfPublished", source), "old bytes did not finish the publication");
            Assert((bool)api.Call(link, "CompleteIfPublished", published.ToUpperInvariant()), "finished write must close the link");
            Assert(!(bool)api.Call(link, "CompleteIfPublished", published), "completion must not repeat");
            api.Call(link, "Write", config);
            link = api.Read(config, 1, 0);
            Assert(api.Field<object>(link, "State").ToString() == "Closed" &&
                api.Field<Guid>(link, "WrittenBackWorldId") == world, "closed after a crash");
            foreach (string digest in new[] { source, published, other, null }) Decide(digest, "None");

            // A write can legitimately publish the same bytes it imported.
            api.Call(link, "Begin", Guid.NewGuid(), source);
            api.Call(link, "MarkPublishing", source);
            Decide(source, "None");
            api.Call(link, "Abandon");
            foreach (string digest in new[] { source, published, other, null }) Decide(digest, "None");
        });

        Case("persistent fields and creation order", (api, config) =>
        {
            Guid first = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
            object link = api.New(2, 1);
            api.Call(link, "Begin", first, source);
            api.Call(link, "MarkPublishing", published);
            api.Call(link, "MarkPublished");
            api.Call(link, "Begin", second, published);
            api.Call(link, "MarkPublishing", other);
            api.Call(link, "Write", config);
            link = api.Read(config, 2, 1);
            Assert(api.Field<Guid>(link, "WorldId") == second && api.Field<Guid>(link, "WrittenBackWorldId") == first &&
                api.Field<string>(link, "SourceDigest") == published && api.Field<string>(link, "PublishedDigest") == other &&
                api.Field<object>(link, "State").ToString() == "Publishing" &&
                api.Field<List<Guid>>(link, "CreatedWorlds").SequenceEqual(new[] { first, second }), "complete round trip");
            api.Call(link, "Abandon");
            api.Call(link, "Write", config);
            link = api.Read(config, 2, 1);
            Assert(api.Field<object>(link, "State").ToString() == "Abandoned", "abandon persisted");
            api.Call(link, "Begin", third, source);
            api.Call(link, "Write", config);
            link = api.Read(config, 2, 1);
            Assert(api.Field<object>(link, "State").ToString() == "Open" && api.Field<Guid>(link, "WrittenBackWorldId") == first &&
                api.Field<List<Guid>>(link, "CreatedWorlds").SequenceEqual(new[] { first, second, third }), "retain last confirmed world and ordered history");
        });

        Case("slot and profile isolation, foreign and torn files", (api, config) =>
        {
            string dir = Path.Combine(config, "SailwindCoop", "host-links");
            string PathFor(int slot, int profile) => Path.Combine(dir, "slot" + slot + "-p" + profile + ".json");
            var worlds = new Dictionary<string, Guid>();
            foreach (int slot in new[] { 1, 6 })
            foreach (int profile in new[] { 0, 3 })
            {
                object link = api.New(slot, profile);
                var id = Guid.NewGuid();
                worlds.Add(PathFor(slot, profile), id);
                api.Call(link, "Begin", id, source);
                api.Call(link, "Write", config);
            }
            foreach (int slot in new[] { 1, 6 })
            foreach (int profile in new[] { 0, 3 })
                Assert(api.Field<Guid>(api.Read(config, slot, profile), "WorldId") == worlds[PathFor(slot, profile)], "slot/profile collision");
            string target = PathFor(3, 0);
            var warnings = api.CaptureWarnings();
            string wrongScope = File.ReadAllText(PathFor(1, 3));
            string ambiguous = File.ReadAllText(PathFor(1, 0)).Replace("\"slot\": 1", "\"slot\": 1, \"Slot\": 3");
            Assert(ambiguous.Contains("\"Slot\": 3"), "duplicate-scope fixture");
            foreach (string invalid in new[] { "", "{", "{\"foreign\":true}", wrongScope, ambiguous })
            {
                File.WriteAllText(target, invalid);
                Assert(api.Read(config, 3, 0) == null && !File.Exists(target), "foreign or torn link accepted/retained");
            }
            Assert(warnings().Count(line => line.Contains("slot3-p0.json")) == 5, "every rejected link must be logged");
            Assert(Directory.GetFiles(dir, "slot3-p0.json*.bad").Length == 5, "keep every quarantined file, without overwriting earlier evidence");
        });

        Case("retry a failed slot publication with fresh bytes", (api, config) =>
        {
            object link = api.New(4, 2);
            Guid world = Guid.NewGuid();
            api.Call(link, "Begin", world, source);
            api.Call(link, "MarkPublishing", published);
            api.Call(link, "Write", config);
            // The slot replacement failed; the same session remained open and advanced.
            link = api.Read(config, 4, 2);
            void CannotRestage()
            {
                bool refused = false;
                try { api.Call(link, "MarkPublishing", other); }
                catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { refused = true; }
                Assert(refused && api.Field<string>(link, "PublishedDigest") == published,
                    "an uncertain or finished replacement cannot be silently overwritten");
            }
            CannotRestage();
            Assert(!(bool)api.Call(link, "CompleteIfPublished", other), "a diverged slot is not a confirmed write");
            CannotRestage();
            Assert(!(bool)api.Call(link, "CompleteIfPublished", source), "the prior write did not happen");
            api.Call(link, "MarkPublishing", other);
            api.Call(link, "Write", config);
            link = api.Read(config, 4, 2);
            Assert(!(bool)api.Call(link, "CompleteIfPublished", published) &&
                (bool)api.Call(link, "CompleteIfPublished", other), "only the retry's exact replacement can complete recovery");
            bool closedRefused = false;
            try { api.Call(link, "MarkPublishing", source); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { closedRefused = true; }
            Assert(closedRefused, "finished publication cannot be restaged");
            Assert(api.Field<Guid>(link, "WrittenBackWorldId") == world &&
                api.Field<List<Guid>>(link, "CreatedWorlds").SequenceEqual(new[] { world }), "retry must not create another hosted world");
        });

        Case("stale readers cannot replace a successor or its history", (api, config) =>
        {
            Guid first = Guid.NewGuid(), second = Guid.NewGuid();
            object link = api.New(5, 0);
            api.Call(link, "Begin", first, source);
            api.Call(link, "MarkPublishing", published);
            api.Call(link, "Write", config);
            object stale = api.Read(config, 5, 0), current = api.Read(config, 5, 0);
            api.Call(current, "Begin", second, other);
            api.Call(current, "Write", config);
            string path = Path.Combine(config, "SailwindCoop", "host-links", "slot5-p0.json");
            byte[] successor = File.ReadAllBytes(path);
            api.Call(stale, "MarkPublished");
            bool refused = false;
            try { api.Call(stale, "Write", config); }
            catch (TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is InvalidOperationException) { refused = true; }
            Assert(refused && File.ReadAllBytes(path).SequenceEqual(successor), "a stale close replaced a newer world");
            object read = api.Read(config, 5, 0);
            Assert(api.Field<Guid>(read, "WorldId") == second &&
                api.Field<List<Guid>>(read, "CreatedWorlds").SequenceEqual(new[] { first, second }), "successor history retained");
            // Compare exact bytes, not just decoded state.
            File.AppendAllText(path, " ");
            api.Call(read, "Abandon");
            refused = false;
            try { api.Call(read, "Write", config); }
            catch (TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is InvalidOperationException) { refused = true; }
            Assert(refused && File.ReadAllText(path).EndsWith(" "), "changed predecessor bytes accepted");
        });

        Case("independent new writers cannot replace an existing link", (api, config) =>
        {
            object a = api.New(6, 0), b = api.New(6, 0);
            Guid first = Guid.NewGuid();
            api.Call(a, "Begin", first, source);
            api.Call(b, "Begin", Guid.NewGuid(), other);
            api.Call(a, "Write", config);
            bool refused = false;
            try { api.Call(b, "Write", config); }
            catch (TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is InvalidOperationException) { refused = true; }
            Assert(refused && api.Field<Guid>(api.Read(config, 6, 0), "WorldId") == first, "new writer replaced a predecessor");
            api.Call(a, "MarkPublishing", published);
            api.Call(a, "Write", config);
            Assert(api.Field<object>(api.Read(config, 6, 0), "State").ToString() == "Publishing", "successful write did not advance expectation");
        });

        Case("locked replacement preserves the previous file", (api, config) =>
        {
            object link = api.New(1, 1);
            api.Call(link, "Begin", Guid.NewGuid(), source);
            api.Call(link, "Write", config);
            string path = Path.Combine(config, "SailwindCoop", "host-links", "slot1-p1.json");
            byte[] old = File.ReadAllBytes(path);
            api.Call(link, "MarkPublishing", published);
            bool failed = false;
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { api.Call(link, "Write", config); }
                catch (TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is UnauthorizedAccessException) { failed = true; }
            }
            Assert(failed && File.ReadAllBytes(path).SequenceEqual(old), "an unsuccessful replacement altered its predecessor");
            Assert(!Directory.GetFiles(Path.GetDirectoryName(path), "*.tmp").Any(), "failed write left a temporary");
            Assert(api.Field<object>(api.Read(config, 1, 1), "State").ToString() == "Open", "old link unreadable after failure");
            api.Call(link, "Write", config);
            Assert(api.Field<object>(api.Read(config, 1, 1), "State").ToString() == "Publishing", "same predecessor can retry after lock failure");
        });
    }
}
