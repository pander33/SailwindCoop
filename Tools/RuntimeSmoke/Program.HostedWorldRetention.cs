using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    // T12: real embedded worlds, created and stopped by the ordinary host.
    private static void RunHostedWorldRetentionTests(string root)
    {
        Test("HostThisGame T12: a slot keeps three hosted worlds and never one it needs", () => WithVanillaSaveTypes((asm, save) =>
        {
            using var shortRoot = new ShortHostContentRoot();
            var f = new M5SoloFixture(asm, save, shortRoot.Path);
            var api = new SlotLinkApi(asm);
            var type = asm.GetType("SailwindCoop.Runtime.HostedWorldRetention", true);
            string worlds = Path.Combine(f.ConfigPath, "SailwindCoop", "embedded-worlds");
            Directory.CreateDirectory(worlds);
            const int slot = 4, profile = 2;
            string Folder(Guid id) => Path.Combine(worlds, id.ToString("N"));
            string Removing(Guid id) => Path.Combine(worlds, ".owned-removing-" + id.ToString("N"));
            string Journal(Guid id) => (string)asm.GetType("SailwindCoop.Runtime.OwnerPersonalJournal", true).GetMethod("PathFor", AnyMember)
                .Invoke(null, new object[] { f.ConfigPath, slot, profile, id });
            Guid NewWorld(string key = null)
            {
                object owned = f.Core("EmbeddedOwnedWorld").GetMethod("SelectNew", M5SoloStatic).Invoke(null, new object[] { worlds, key ?? f.Key });
                object selection = f.Core("PlayableWorldSelection").GetMethod("ForOwnedWorld", M5SoloStatic).Invoke(null, new[] { owned });
                string dir = (string)owned.GetType().GetProperty("WorldDirectory", M5SoloInstance).GetValue(owned);
                object prepared = f.Core("PlayableWorldStartup").GetMethod("PrepareEmbedded", M5SoloStatic).Invoke(null, new[] { dir, selection });
                using (var host = M5SoloOpenOrdinaryOwner(f, prepared)) M5SoloFinalizeOwner(host);
                return Guid.ParseExact(Path.GetFileName(dir), "N");
            }
            string digest = new string('a', 64);
            void Hosted(Guid world, bool writtenBack)
            {
                object link = api.Read(f.ConfigPath, slot, profile) ?? api.New(slot, profile);
                api.Call(link, "Begin", world, digest);
                if (writtenBack) { api.Call(link, "MarkPublishing", digest); api.Call(link, "MarkPublished"); }
                else api.Call(link, "Abandon");
                api.Call(link, "Write", f.ConfigPath);
                File.WriteAllText(Journal(world), "journal");
                File.WriteAllText(Journal(world) + ".bak", "previous cut");
            }
            void Run() => type.GetMethod("Run", AnyMember).Invoke(null, new object[] { f.ConfigPath, slot, profile, worlds, f.Key });
            List<Guid> Known() => api.Field<List<Guid>>(api.Read(f.ConfigPath, slot, profile), "CreatedWorlds");

            // Plays in a world the way the ordinary world list does: this slot's link does not hear of it.
            void PlayFromList(Guid id)
            {
                object owned = f.Core("EmbeddedOwnedWorld").GetMethod("SelectCurrent", M5SoloStatic).Invoke(null, new object[] { worlds, id, f.Key });
                object selection = f.Core("PlayableWorldSelection").GetMethod("ForOwnedWorld", M5SoloStatic).Invoke(null, new[] { owned });
                object prepared = f.Core("PlayableWorldStartup").GetMethod("PrepareEmbedded", M5SoloStatic).Invoke(null, new[] { Folder(id), selection });
                using (var host = M5SoloOpenOrdinaryOwner(f, prepared)) M5SoloFinalizeOwner(host);
            }

            Run(); // no link yet
            var unrelated = NewWorld(); // from the ordinary world list
            var ids = Enumerable.Range(0, 5).Select(_ => NewWorld()).ToArray();
            for (int i = 0; i < 5; i++)
            {
                Hosted(ids[i], writtenBack: i == 0); // only the first was ever written back
                Run();
            }
            Assert(ids.All(id => Directory.Exists(Folder(id)) && File.Exists(Journal(id))),
                "the source of the friends and worlds which no save holds stay: " + string.Join(",", ids.Select(id => Directory.Exists(Folder(id)))));

            // The next written-back game frees the old source. It is running, damaged, open or half removed.
            Guid played = NewWorld();
            Hosted(played, writtenBack: true);
            using (File.Open(Path.Combine(Folder(ids[0]), "world.lock"), FileMode.Open, FileAccess.Read, FileShare.None)) Run();
            Assert(Directory.Exists(Folder(ids[0])), "a running world stays");
            string pointer = Path.Combine(Folder(ids[0]), "current.manifest");
            byte[] manifest = File.ReadAllBytes(pointer);
            DateTime written = File.GetLastWriteTimeUtc(pointer);
            File.WriteAllText(pointer, "{}");
            Run();
            Assert(Directory.Exists(Folder(ids[0])), "a world which cannot be identified stays");
            File.WriteAllBytes(pointer, manifest);
            File.SetLastWriteTimeUtc(pointer, written);
            using (File.Open(pointer, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) Run();
            Assert(Directory.Exists(Folder(ids[0])) && File.ReadAllBytes(pointer).SequenceEqual(manifest), "an open file stops the removal before anything is deleted");
            Directory.Move(Folder(ids[0]), Removing(ids[0]));
            File.Delete(Path.Combine(Removing(ids[0]), "current.manifest"));
            // The world can be removed while a scanner holds the journal's backup.
            // The next traversal must retry the remaining owner files, not forget the world first.
            using (File.Open(Journal(ids[0]) + ".bak", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Run();
                Assert(!Directory.Exists(Removing(ids[0])) && File.Exists(Journal(ids[0]) + ".bak"),
                    "only journal cleanup stays pending");
            }
            Run();
            Assert(!Directory.Exists(Removing(ids[0])) && !File.Exists(Journal(ids[0])) && !File.Exists(Journal(ids[0]) + ".bak"), "an interrupted removal is finished");
            Run();
            Assert(!Known().Contains(ids[0]) && Known().Contains(ids[1]), "a removed world is forgotten at the next stop");

            // Three more games: a world played from the list and a foreign one stay, an untouched one goes.
            PlayFromList(played);
            string foreignKey = Path.Combine(f.Root, "foreign.key");
            f.MakeIdentity(foreignKey);
            Guid foreign = NewWorld(foreignKey), untouched = NewWorld();
            foreach (Guid id in new[] { foreign, untouched, NewWorld(), NewWorld(), NewWorld() }) { Hosted(id, writtenBack: true); Run(); }
            Assert(Directory.Exists(Folder(played)) && File.Exists(Journal(played)), "a world played from the ordinary list was removed");
            Assert(Directory.Exists(Folder(foreign)), "a world of another owner stays");
            Assert(!Directory.Exists(Folder(untouched)) && !File.Exists(Journal(untouched)) &&
                Directory.GetFiles(Path.GetDirectoryName(Journal(untouched)), "*" + untouched.ToString("N") + "*").Length == 0, "an old world whose progress is in the save goes");
            Assert(Known().Skip(Known().Count - 3).All(id => Directory.Exists(Folder(id))), "the newest three stay");
            Assert(Directory.Exists(Folder(unrelated)), "a world of the ordinary list is never touched");

            object last = api.Read(f.ConfigPath, slot, profile);
            Guid needed = api.Field<Guid>(last, "WrittenBackWorldId");
            bool refused = false;
            try { api.Call(last, "Forget", new[] { needed }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { refused = true; }
            Assert(refused && Known().Contains(needed), "a needed world was forgotten");
        }));

        Test("HostThisGame T12: compiled start, stop and question", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            TypeDefinition Type(string name) => plugin.MainModule.GetType("SailwindCoop.Runtime." + name);
            var coop = Type("CoopBehaviour");
            var run = coop.NestedTypes.Single(t => t.Name == "SoloHostRun");
            Assert(UiCalls(UiMethod(run, "PrepareCarryover"), "get_WrittenBackWorld"), "only a written-back world is a source of friends");
            var start = UiMethod(coop, "TryStartContinueStandardEmbeddedOwnerWithAudience");
            Assert(UiCallIndex(start, "MatchesListing") < UiCallIndex(start, "set_Carryover") &&
                UiCallIndex(start, "set_Carryover") < UiCallIndex(start, "TryPrepareStandardEmbeddedOwner"), "the source reaches the selected world before it opens");
            var stop = UiMethod(Type("EmbeddedHostController"), "TryStopPublishedOwner");
            Assert(UiCallIndex(stop, "TryRunMenuStop") < UiMethodIndexOfRetention(stop), "old worlds are removed only after the stop");
            var menu = Type("GameMenuUI");
            Assert(UiCalls(UiMethod(menu, "Refresh"), "CarryoverPage") && UiCalls(UiMethod(menu, "Back"), "BackFromCarryoverQuestion") &&
                UiCalls(UiMethod(Type("CoopMenuUI"), "DrawSession"), "DrawCarryoverQuestion"), "the question has a title page and a fallback");
        });
    }

    private static int UiMethodIndexOfRetention(MethodDefinition method) => method.Body.Instructions.IndexOf(method.Body.Instructions.Single(i =>
        i.Operand is MethodReference m && m.Name == "Start" && m.DeclaringType.Name == "HostedWorldRetention"));
}
