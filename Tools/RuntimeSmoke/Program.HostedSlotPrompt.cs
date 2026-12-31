using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Threading;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    // T10: a slot whose hosted game was not written back. The world, the link and the slot are real files.
    private static void RunHostedSlotPromptTests(string root)
    {
        void Case(string name, Action body) => Test("HostThisGame T10: " + name, body);
        object Rebase(object link, object argument) => link.GetType().GetMethods(AnyMember)
            .Single(m => m.Name == "Rebase" && m.GetParameters()[0].ParameterType == argument.GetType()).Invoke(link, new[] { argument });
        T Throws<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (TargetInvocationException e) when (e.InnerException is T inner) { return inner; }
            throw new Exception("expected " + typeof(T).Name);
        }

        Case("Rebase keeps the world, takes the new source and can be undone after a reload", () => WithRuntimeAssembly(asm =>
        {
            var api = new SlotLinkApi(asm);
            string config = Path.Combine(root, Guid.NewGuid().ToString("N"));
            string source = new string('a', 64), published = new string('b', 64), changed = new string('c', 64);
            Guid world = Guid.NewGuid();
            Throws<InvalidOperationException>(() => Rebase(api.New(1, 0), changed));
            object link = api.New(1, 0);
            api.Call(link, "Begin", world, source);
            api.Call(link, "MarkPublishing", published);
            Throws<ArgumentException>(() => Rebase(link, "short"));
            object prior = Rebase(link, changed);
            Assert(api.Field<Guid>(link, "WorldId") == world && api.Field<string>(link, "SourceDigest") == changed &&
                api.Field<string>(link, "PublishedDigest") == "" && api.Field<object>(link, "State").ToString() == "Open", "rebased fields");
            api.Call(link, "Write", config);
            link = api.Read(config, 1, 0);
            Assert(api.Call(link, "Decide", changed).ToString() == "OfferRestore", "the present slot is now the source");
            Rebase(link, prior);
            api.Call(link, "Write", config);
            link = api.Read(config, 1, 0);
            Assert(api.Field<Guid>(link, "WorldId") == world && api.Field<string>(link, "SourceDigest") == source &&
                api.Field<string>(link, "PublishedDigest") == published && api.Field<object>(link, "State").ToString() == "Publishing" &&
                api.Field<List<Guid>>(link, "CreatedWorlds").SequenceEqual(new[] { world }), "undone fields");
            object other = api.New(2, 0);
            api.Call(other, "Begin", Guid.NewGuid(), source);
            Throws<InvalidOperationException>(() => Rebase(other, prior));
        }));

        Case("the question follows the slot, the link and the hosted world", () => WithVanillaSaveTypes((asm, save) =>
        {
            using var shortRoot = new ShortHostContentRoot();
            var f = new M5SoloFixture(asm, save, shortRoot.Path);
            var cut = M5SoloMakeDeliveryStage(f);
            using (var next = M5SoloPrepareActivation(f, cut)) Assert(f.Deliver(next) == "Delivered", "delivery");
            using (var next = M5SoloPrepareActivation(f, cut)) Assert(M5SoloActivate(f, next) == "Activated", "activation");
            var api = new SlotLinkApi(asm);
            const int native = M5SoloFixture.Slot, number = native + 1, profile = M5SoloFixture.ProfileSlot;
            string linkFile = Path.Combine(f.ConfigPath, "SailwindCoop", "host-links", "slot" + number + "-p" + profile + ".json");
            var type = asm.GetType("SailwindCoop.Runtime.HostedSlotRestore", true);
            var open = type.GetMethod("TryOpen", AnyMember);
            T Of<T>(object restore, string property) => (T)type.GetProperty(property, AnyMember).GetValue(restore);
            string TextOf(object restore, string answer) => (string)type.GetMethod("Text", AnyMember).Invoke(restore, new[] {
                answer == null ? null : Enum.Parse(asm.GetType("SailwindCoop.Runtime.HostedSlotAnswer", true), answer) });
            object Open(int slot = native, int who = profile, int backup = 0)
            {
                object restore = open.Invoke(null, new object[] { f.ConfigPath,
                    Path.GetDirectoryName(f.Primary).Replace(Path.DirectorySeparatorChar, '/'),
                    f.Primary.Replace(Path.DirectorySeparatorChar, '/'), slot, who, backup });
                for (int i = 0; restore != null && Of<bool>(restore, "Checking"); i++)
                {
                    Assert(i < 600, "the world was not read in time");
                    Thread.Sleep(50);
                }
                return restore;
            }
            void Begin()
            {
                object link = api.Read(f.ConfigPath, number, profile) ?? api.New(number, profile);
                api.Call(link, "Begin", cut.World, HostedSlotFixture.Digest(File.ReadAllBytes(f.Primary)));
                api.Call(link, "Write", f.ConfigPath);
            }
            string State() => api.Field<object>(api.Read(f.ConfigPath, number, profile), "State").ToString();

            Assert(Open() == null, "no link, no question");
            Begin();
            object asked = Open();
            Assert(asked != null && Of<bool>(asked, "NeverPlayed") && !Of<bool>(asked, "CanContinue") && Of<string>(asked, "Unavailable") == null,
                "a world nobody entered has nothing to continue: " + Of<string>(asked, "Unavailable"));
            Assert(Open(backup: 1) == null && Open(who: 0) == null && Open(slot: native + 1) == null && Open(slot: 6) == null && Open(slot: -1) == null,
                "a numbered backup, another profile, another slot and the reserved slot never ask");

            using (var host = M5SoloOpenOrdinaryOwner(f, M5SoloPrepareOrdinaryOwner(f, cut)))
            {
                object live = host.GetType().GetProperty("Database", M5SoloInstance).GetValue(host);
                object player = live.GetType().GetMethod("GetOrCreatePlayerWithOptions")
                    .Invoke(live, new object[] { f.Owner, "Owner", "", false, true, Guid.Empty });
                player.GetType().GetField("HasCompletedInitialSpawn").SetValue(player, true);
                object economy = host.GetType().GetProperty("Economy", M5SoloInstance).GetValue(host);
                Assert((bool)economy.GetType().GetMethod("TryCompletePendingVanillaOwnerImport", M5SoloInstance)
                    .Invoke(economy, new object[] { f.Owner, 1000L }), "the owner enters");
                M5SoloFinalizeOwner(host);
            }
            asked = Open();
            Assert(Of<bool>(asked, "CanContinue") && !Of<bool>(asked, "NeverPlayed") && !Of<bool>(asked, "Diverged") &&
                Of<Guid>(asked, "World") == cut.World && Of<int>(asked, "HostedDay") == 9 && Of<int>(asked, "SoloDay") == 0, "a played world");
            Assert(TextOf(asked, null) == "Your last hosted game was not written back to this save.\nReview session settings next. Set your passcode again if needed." &&
                TextOf(asked, "PlayOld") == "Everyone's progress from that hosted game will be left out." &&
                TextOf(asked, "Continue") == "The solo progress will be replaced when you save and stop. A backup is kept.", "exact texts");

            // The solo game went on.
            object solo;
            using (var file = File.OpenRead(f.Primary)) solo = new BinaryFormatter().Deserialize(file);
            save.GetField("day").SetValue(solo, 14);
            using (var file = File.Create(f.Primary)) new BinaryFormatter().Serialize(file, solo);
            asked = Open();
            Assert(Of<bool>(asked, "Diverged") && Of<bool>(asked, "CanContinue") && Of<int>(asked, "SoloDay") == 14 && TextOf(asked, null) ==
                "Your last hosted game was not written back to this save.\nThis save was also played alone since then: day 14 here, day 9 in the hosted game.\nReview session settings next. Set your passcode again if needed.",
                "diverged text: " + TextOf(asked, null));

            // Exercise the real Continue read after the hosting recorder has made two cuts.
            var journalType = asm.GetType("SailwindCoop.Runtime.OwnerPersonalJournal", true);
            object JournalCall(string method, params object[] args) => journalType.GetMethod(method, AnyMember).Invoke(null, args);
            string personalPath = (string)JournalCall("PathFor", f.ConfigPath, number, profile, cut.World);
            object PersonalCut(int quest)
            {
                object p = FormatterServices.GetUninitializedObject(save);
                save.GetField("quests").SetValue(p, new[] { quest });
                return p;
            }
            int ReadQuest() => ((int[])save.GetField("quests").GetValue(type.GetMethod("ReadPersonal", AnyMember).Invoke(asked, null)))?.FirstOrDefault() ?? -1;
            JournalCall("Write", personalPath, cut.World, PersonalCut(20));
            JournalCall("Write", personalPath, cut.World, PersonalCut(30));
            byte[] recentBackup = File.ReadAllBytes(personalPath + ".bak"), recentPrimary = File.ReadAllBytes(personalPath);
            Assert(ReadQuest() == 30, "Continue uses the newest verified cut");
            Assert(System.Text.Encoding.ASCII.GetString(recentPrimary, 0, 5) == "SWOJ1", "existing journal format remains readable");
            Assert(Open(who: 0) == null, "another profile does not adopt this journal");
            // A transient refusal while writing must leave both verified cuts alone.
            using (File.Open(personalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Throws<IOException>(() => JournalCall("Write", personalPath, cut.World, PersonalCut(50)));
            Assert(File.ReadAllBytes(personalPath).SequenceEqual(recentPrimary) &&
                File.ReadAllBytes(personalPath + ".bak").SequenceEqual(recentBackup), "refused replacement changed journal evidence");
            File.WriteAllBytes(personalPath, new byte[] { 1, 2, 3 });
            Assert(ReadQuest() == 20, "a torn owner journal must recover its previous verified cut");
            Assert(File.ReadAllBytes(personalPath + ".bak").SequenceEqual(recentBackup), "reading does not alter recovery evidence");
            File.Delete(personalPath);
            Assert(ReadQuest() == 20, "missing owner journal must recover its previous verified cut");
            // An unrecognized backup must never replace reviewed native data.
            Guid foreignWorld = Guid.NewGuid();
            string otherJournal = (string)JournalCall("PathFor", f.ConfigPath, number, profile, foreignWorld);
            JournalCall("Write", otherJournal, foreignWorld, PersonalCut(400));
            File.Copy(otherJournal, personalPath + ".bak", true);
            int soloQuest = ((int[])save.GetField("quests").GetValue(solo))?.FirstOrDefault() ?? -1;
            Assert(ReadQuest() == soloQuest, "a different world journal must not recover this save");
            File.WriteAllBytes(personalPath + ".bak", new byte[] { 4, 5, 6 });
            Assert(ReadQuest() == soloQuest, "two invalid cuts fall back to the unchanged reviewed slot");
            File.WriteAllBytes(personalPath + ".bak", recentBackup);
            // Healing a torn primary must never overwrite the existing verified backup with a bad cut.
            File.WriteAllBytes(personalPath, new byte[] { 1, 2, 3 });
            JournalCall("Write", personalPath, cut.World, PersonalCut(40));
            Assert(ReadQuest() == 40 && File.ReadAllBytes(personalPath + ".bak").SequenceEqual(recentBackup),
                "a verified replacement preserves the old recovery point");
            File.WriteAllBytes(personalPath, recentPrimary);
            // Only day 14 was reviewed: a replacement while the question is open must never
            // become the target of Save and stop, even if it is also a diverged save.
            object reviewed = type.GetMethod("ReadPersonal", AnyMember).Invoke(asked, null);
            object binding = type.GetMethod("OpenLink", AnyMember).Invoke(asked, null);
            var startLinked = binding.GetType().GetMethod("StartLinked", AnyMember);
            bool started = false;
            Func<object, int, bool> start = (s, n) => { started = true; return true; };
            object callback = Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(reviewed.GetType()), new object[] { start });
            object controller = Activator.CreateInstance(asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true));
            byte[] linkBefore = File.ReadAllBytes(linkFile);
            save.GetField("day").SetValue(solo, 15);
            using (var file = File.Create(f.Primary)) new BinaryFormatter().Serialize(file, solo);
            byte[] replacement = File.ReadAllBytes(f.Primary);
            Throws<InvalidDataException>(() => startLinked.Invoke(binding, new[] { cut.World, true, reviewed, 7,
                Delegate.CreateDelegate(startLinked.GetParameters()[4].ParameterType, callback, "Invoke"), controller }));
            Assert(!started && File.ReadAllBytes(linkFile).SequenceEqual(linkBefore) &&
                File.ReadAllBytes(f.Primary).SequenceEqual(replacement), "stale confirmation changed the slot, link, or host");
            Throws<InvalidDataException>(() => type.GetMethod("ReadPersonal", AnyMember).Invoke(asked, null));
            asked = Open();
            Assert(Of<int>(asked, "SoloDay") == 15, "the newer save needs a new review");

            // An answer which could not be stored must not let the game load.
            var abandon = type.GetMethod("TryAbandon", AnyMember);
            var args = new object[] { null };
            using (File.Open(linkFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert(!(bool)abandon.Invoke(asked, args) && ((string)args[0]).StartsWith("Your answer could not be saved"), "a locked link: " + args[0]);
            Assert(State() == "Open" && Open() != null, "the question stays");
            Assert((bool)abandon.Invoke(asked, args) && State() == "Abandoned" && Open() == null && Directory.Exists(cut.Destination),
                "play the old save: no second question, the world stays");

            // A finished write whose last marker was lost.
            Begin();
            object finished = api.Read(f.ConfigPath, number, profile);
            api.Call(finished, "MarkPublishing", HostedSlotFixture.Digest(File.ReadAllBytes(f.Primary)));
            api.Call(finished, "Write", f.ConfigPath);
            Assert(Open() == null && State() == "Closed", "a published slot closes its link without a question");

            Begin();
            type.GetMethod("AbandonForNewGame", AnyMember).Invoke(null, new object[] { f.ConfigPath, 6, profile });
            Assert(State() == "Open", "the reserved slot has no link");
            type.GetMethod("AbandonForNewGame", AnyMember).Invoke(null, new object[] { f.ConfigPath, native, profile });
            Assert(State() == "Abandoned", "a new vanilla game takes the slot over");

            // Saved and stopped, then a new game in the same slot: its next Host must not bring the friends of the old game.
            Begin();
            finished = api.Read(f.ConfigPath, number, profile);
            api.Call(finished, "MarkPublishing", HostedSlotFixture.Digest(File.ReadAllBytes(f.Primary)));
            api.Call(finished, "MarkPublished");
            api.Call(finished, "Write", f.ConfigPath);
            Guid Source() => api.Field<Guid>(api.Read(f.ConfigPath, number, profile), "WrittenBackWorldId");
            Assert(Open() == null && Source() == cut.World, "an ordinary load keeps the friends");
            type.GetMethod("AbandonForNewGame", AnyMember).Invoke(null, new object[] { f.ConfigPath, native, profile });
            Assert(State() == "Abandoned" && Source() == Guid.Empty && Directory.Exists(cut.Destination) &&
                api.Field<List<Guid>>(api.Read(f.ConfigPath, number, profile), "CreatedWorlds").Contains(cut.World),
                "a new game after Save and stop kept the friends of the old one");

            Begin();
            using (File.Open(f.Primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert(Open() == null, "a slot which cannot be read loads as usual");
            Directory.Move(cut.Destination, cut.Destination + "-away");
            asked = Open();
            Assert(!Of<bool>(asked, "CanContinue") && !Of<bool>(asked, "NeverPlayed") &&
                Of<string>(asked, "Unavailable") == "The hosted world is no longer on this computer." &&
                TextOf(asked, null).Contains("It cannot be continued: The hosted world is no longer"), "a missing world only offers the old save");
            Directory.Move(cut.Destination + "-away", cut.Destination);
            File.WriteAllText(linkFile, "{");
            Assert(Open() == null, "a damaged link loads as usual");
        }));

        Case("Host and Continue share editable session defaults and reject invalid limits", () => WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Runtime.HostThisGameOptions", true);
            object options = Activator.CreateInstance(type, true);
            type.GetField("Port", AnyMember).SetValue(options, 7777);
            object[] args = { null };
            bool Valid() => (bool)type.GetMethod("TryOptions", AnyMember).Invoke(options, args);
            Assert(Valid(), "default options");
            object lan = args[0];
            object Lan(string name) => lan.GetType().GetField(name, AnyMember).GetValue(lan);
            Assert(type.GetField("Audience", AnyMember).GetValue(options).ToString() == "DirectAndSteamFriends" &&
                (int)Lan("ListenPort") == 7777 && (bool)Lan("AdvertiseLan") && (int)Lan("PlayerLimit") == 250, "access");
            type.GetProperty("LimitText", AnyMember).SetValue(options, "1");
            Assert(!Valid(), "invalid player limit cannot silently fall back to the default");
            type.GetProperty("LimitText", AnyMember).SetValue(options, "5");
            type.GetProperty("PortText", AnyMember).SetValue(options, "23456");
            Assert(Valid(), "edited options");
            lan = args[0];
            Assert((int)Lan("ListenPort") == 23456 && (int)Lan("PlayerLimit") == 5, "edited access");
        }));

        Case("the owner's journal survives, refuses damage and is written only when it changed", () => WithVanillaSaveTypes((asm, save) =>
        {
            var type = asm.GetType("SailwindCoop.Runtime.OwnerPersonalJournal", true);
            object Call(string name, params object[] a) => type.GetMethod(name, AnyMember).Invoke(null, a);
            Guid world = Guid.NewGuid();
            string config = Path.Combine(root, Guid.NewGuid().ToString("N"));
            string path = (string)Call("PathFor", config, 3, 2, world);
            Assert(path == Path.Combine(config, "SailwindCoop", "host-links", "slot3-p2." + world.ToString("N") + ".personal"), "path " + path);
            object Personal(params int[] quests)
            {
                object value = FormatterServices.GetUninitializedObject(save);
                save.GetField("quests").SetValue(value, quests);
                return value;
            }
            int[] Quests(object container) => (int[])save.GetField("quests").GetValue(container);
            Assert(Call("TryRead", path, world) == null, "missing");
            Call("Write", path, world, Personal(4, 0, 7));
            Assert(Quests(Call("TryRead", path, world)).SequenceEqual(new[] { 4, 0, 7 }), "round trip");
            Assert(Call("TryRead", path, Guid.NewGuid()) == null, "another world");
            byte[] good = File.ReadAllBytes(path);
            for (int length = 0; length < good.Length; length += 100)
            {
                File.WriteAllBytes(path, good.Take(length).ToArray());
                Assert(Call("TryRead", path, world) == null, "cut at " + length);
                byte[] bad = (byte[])good.Clone();
                bad[length] ^= 1;
                File.WriteAllBytes(path, bad);
                Assert(Call("TryRead", path, world) == null, "changed at " + length);
            }

            // The journal wins; only what it did not read comes from the slot.
            object journal = Personal(1), slot = Personal(2);
            save.GetField("playerKnownPrices").SetValue(slot, Array.CreateInstance(save.GetField("playerKnownPrices").FieldType.GetElementType(), 3));
            object merged = Call("ForContinue", journal, slot);
            Assert(Quests(merged)[0] == 1 && ((Array)save.GetField("playerKnownPrices").GetValue(merged)).Length == 3 &&
                ReferenceEquals(Call("ForContinue", null, slot), slot), "personal data for continuing");

            File.Delete(path);
            var recorder = asm.GetType("SailwindCoop.Runtime.OwnerPersonalRecorder", true);
            object live = Activator.CreateInstance(recorder, AnyMember, null, new object[] { path, world }, null);
            void Offer(object personal, bool now) => recorder.GetMethod("Offer", AnyMember).Invoke(live, new[] { personal, now });
            Offer(null, true);
            Assert(!File.Exists(path), "nothing captured, nothing written");
            Offer(Personal(5), true);
            Assert(Quests(Call("TryRead", path, world))[0] == 5, "written at once");
            File.Delete(path);
            Offer(Personal(5), true);
            Assert(!File.Exists(path), "unchanged bytes are not written again");
            Offer(Personal(6), false);
            for (int i = 0; i < 100 && !File.Exists(path); i++) Thread.Sleep(50);
            Assert(File.Exists(path), "written in the background");
            recorder.GetMethod("Delete", AnyMember).Invoke(live, null);
            Offer(Personal(7), true);
            Assert(!File.Exists(path), "a late write does not bring the file back");
        }));

        void Linked(string name, Action<Assembly, HostedSlotFixture, SlotLinkApi, Func<Guid, bool, Func<object, int, bool>, object, bool>> body) =>
            Case("StartLinked: " + name, () => WithVanillaSaveTypes((asm, save) =>
            {
                using var f = new HostedSlotFixture(asm, save, Path.Combine(root, Guid.NewGuid().ToString("N")));
                var type = asm.GetType("SailwindCoop.Runtime.HostThisGameLink", true);
                body(asm, f, new SlotLinkApi(asm), (world, replace, start, controller) =>
                {
                    object binding = Activator.CreateInstance(type, AnyMember, null, new object[] { f.Config, 3, 0, f.Slot, f.SourceDigest }, null);
                    var method = type.GetMethod("StartLinked", AnyMember);
                    object personal = f.ReadSlot();
                    var box = Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(personal.GetType()), new object[] { start });
                    return (bool)method.Invoke(binding, new[] { world, replace, personal, 7,
                        Delegate.CreateDelegate(method.GetParameters()[4].ParameterType, box, "Invoke"), controller });
                });
            }));
        object Controller(Assembly asm) => Activator.CreateInstance(asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true));
        Guid Open3(HostedSlotFixture f, SlotLinkApi api, string source)
        {
            Guid world = Guid.NewGuid();
            object link = api.New(3, 0);
            api.Call(link, "Begin", world, source);
            api.Call(link, "Write", f.Config);
            return world;
        }
        string Marker(HostedSlotFixture f) => Path.Combine(f.Config, "SailwindCoop", "host-links", "slot3-p0.json");

        Linked("an unchanged slot starts without rewriting the link and can be written back after a lost publication", (asm, f, api, start) =>
        {
            Guid world = Open3(f, api, f.SourceDigest);
            object link = api.Read(f.Config, 3, 0);
            api.Call(link, "MarkPublishing", new string('b', 64)); // the crash came before the replacement
            api.Call(link, "Write", f.Config);
            byte[] marker = File.ReadAllBytes(Marker(f));
            object controller = Controller(asm);
            Throws<InvalidOperationException>(() => start(Guid.NewGuid(), false, (s, n) => true, controller));
            Assert(start(world, false, (personal, count) =>
            {
                Throws<IOException>(() => { try { using (File.Open(f.Slot, FileMode.Open, FileAccess.Write, FileShare.Read)) { } }
                    catch (IOException e) { throw new TargetInvocationException(e); } });
                return count == 7 && f.Get(controller, "SlotTarget") == null;
            }, controller), "started");
            Assert(File.ReadAllBytes(Marker(f)).SequenceEqual(marker), "the link was rewritten");
            object target = f.Get(controller, "SlotTarget");
            Assert((string)f.Get(target, "Path") == f.Slot && (int)f.Get(target, "Slot") == 3 && f.Get(target, "Personal") != null &&
                string.Equals((string)f.Get(target, "SourceDigest"), f.SourceDigest, StringComparison.OrdinalIgnoreCase), "target");
            ((Action<string>)f.Get(target, "Publishing"))(new string('d', 64));
            ((Action)f.Get(target, "Published"))();
            Assert(api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Closed" &&
                api.Field<Guid>(api.Read(f.Config, 3, 0), "WrittenBackWorldId") == world, "save and stop after a lost publication");
        });
        Linked("a changed slot needs the second answer, is stored before the start and restored when it fails", (asm, f, api, start) =>
        {
            Guid world = Open3(f, api, new string('a', 64));
            byte[] marker = File.ReadAllBytes(Marker(f));
            object controller = Controller(asm);
            Throws<InvalidDataException>(() => start(world, false, (s, n) => true, controller));
            Assert(File.ReadAllBytes(Marker(f)).SequenceEqual(marker), "refused without the answer");
            void Rebased() => Assert(string.Equals(api.Field<string>(api.Read(f.Config, 3, 0), "SourceDigest"), f.SourceDigest,
                StringComparison.OrdinalIgnoreCase), "not stored before the start");
            void Restored() => Assert(api.Field<string>(api.Read(f.Config, 3, 0), "SourceDigest") == new string('a', 64) &&
                api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Open" && f.Get(controller, "SlotTarget") == null, "not restored");
            Assert(!start(world, true, (s, n) => { Rebased(); return false; }, controller), "refused start");
            Restored();
            Throws<IOException>(() => start(world, true, (s, n) => throw new IOException("start failed"), controller));
            Restored();
            Assert(start(world, true, (s, n) => true, controller), "started");
            Rebased();
            Assert(f.Get(controller, "SlotTarget") != null && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "target, slot unchanged");
        });
        Linked("a host which holds a world is never started over, and a retained start keeps its new link", (asm, f, api, start) =>
        {
            Guid world = Open3(f, api, new string('a', 64));
            object busy = f.Get(f, "_controller");
            bool called = false;
            Assert(!start(world, true, (s, n) => called = true, busy) && !called, "a live owner");
            object controller = Controller(asm);
            Assert(!start(world, true, (s, n) => { f.Set(controller, "_host", f.Get(f, "_host"));
                f.Set(controller, "_transport", f.Get(f, "_transport")); f.Set(controller, "_running", true); return false; }, controller),
                "failed start");
            Assert(string.Equals(api.Field<string>(api.Read(f.Config, 3, 0), "SourceDigest"), f.SourceDigest, StringComparison.OrdinalIgnoreCase),
                "the world is still held, so its link must keep the present slot");
            f.Set(controller, "_host", null); f.Set(controller, "_transport", null); f.Set(controller, "_running", false);
        });

        Case("Save and stop removes the journal, a refused stop keeps it", () => WithVanillaSaveTypes((asm, save) =>
        {
            using var f = new HostedSlotFixture(asm, save, Path.Combine(root, Guid.NewGuid().ToString("N")));
            Guid world = Guid.NewGuid();
            var journal = asm.GetType("SailwindCoop.Runtime.OwnerPersonalJournal", true);
            string path = (string)journal.GetMethod("PathFor", AnyMember).Invoke(null, new object[] { f.Config, 3, 0, world });
            f.Personal = Activator.CreateInstance(asm.GetType("SailwindCoop.Runtime.OwnerPersonalRecorder", true), AnyMember, null,
                new object[] { path, world }, null);
            object first = f.ReadSlot(), second = f.ReadSlot();
            save.GetField("quests").SetValue(first, new[] { 20 });
            save.GetField("quests").SetValue(second, new[] { 30 });
            f.Personal.GetType().GetMethod("Offer", AnyMember).Invoke(f.Personal, new[] { first, true });
            f.Personal.GetType().GetMethod("Offer", AnyMember).Invoke(f.Personal, new[] { second, true });
            Assert(File.Exists(path + ".bak"), "two changed cuts make an atomic backup");
            f.BuildFailure = new IOException("injected build failure");
            Assert(!f.Stop(out _) && File.Exists(path) && File.Exists(path + ".bak"), "a refused stop lost journal evidence");
            f.BuildFailure = null;
            Assert(f.Stop(out string error) && !File.Exists(path) && !File.Exists(path + ".bak"), "journal left after the write-back: " + error);
        }));

        Case("compiled title menu asks before the load and leaves the slot list to the game", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var menu = plugin.MainModule.GetType("SailwindCoop.Runtime.GameMenuUI");
            var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var before = UiMethod(menu, "BeforeNativeContinue");
            Assert(UiCallIndex(before, "AllowHostThisGameNativeLoad") < UiCallIndex(before, "AskBeforeNativeLoad") &&
                before.Body.ExceptionHandlers.Count == 2, "the question comes after the transition guard, each with its own fallback");
            var ask = UiMethod(menu, "AskBeforeNativeLoad");
            Assert(ask.Body.Instructions[1].OpCode.Code == Code.Ldfld && ((FieldReference)ask.Body.Instructions[1].Operand).Name == "_hostedSlot",
                "a second click while the page is open is refused first");
            Assert(UiCalls(ask, "OpenHostedSlotRestore") && UiCallIndex(ask, "OpenHostedSlotRestore") < UiCallIndex(ask, "ShowPage"), "page order");
            var play = UiMethod(menu, "PlayOldHostedSlot");
            Assert(UiCallIndex(play, "TryAbandon") < UiCallIndex(play, "CloseHostedSlotPrompt") &&
                UiField(play, "LoadNativeSlot", Code.Ldsfld), "the answer is stored before the native load is repeated");
            var next = UiMethod(menu, "AfterNativeNew");
            Assert(UiCalls(next, "CloseHostedSlotForNewGame") && UiCalls(next, "AfterNativeTitleLoad") &&
                next.Body.Instructions[0].OpCode.Code == Code.Ldarg_0, "only an accepted new game closes the link");
            Assert(UiCallIndex(UiMethod(menu, "Back"), "BackFromHostedSlotPrompt") >= 0 && UiCalls(UiMethod(menu, "Refresh"), "HostedSlotPage") &&
                UiCalls(UiMethod(menu, "ResetPageState"), "DropHostedSlotPrompt"), "page wiring");
            var page = UiMethods(menu).Where(m => m.Name.Contains("HostedSlotPage") || m.Name == "HostedSlotPage").ToArray();
            foreach (string label in new[] { "Play the old save", "Continue hosted game", "Cancel" })
                Assert(page.Any(m => UiText(m, label)), "missing " + label);
            var access = coop.NestedTypes.Where(t => t.Name.Contains("DisplayClass")).SelectMany(t => t.Methods)
                .Where(m => m.Name.Contains("TryContinueHostedSlot") && m.HasBody).ToArray();
            Assert(UiCalls(UiMethod(menu, "HostedSlotPage"), "HostThisGameConfirmation") &&
                page.Any(m => UiCalls(m, "ReviewHostedSlotOptions")) && !page.Any(m => UiCalls(m, "ContinueHostedSlot")) &&
                UiCalls(UiMethod(menu, "ContinueHostedSlot"), "ClearRestoreOptions") &&
                UiCalls(UiMethod(menu, "CloseHostedSlotPrompt"), "ClearRestoreOptions"),
                "Continue must review settings before starting and clear the session passcode on exit");
            Assert(UiCalls(UiMethod(coop, "TryContinueHostedSlot"), "TryOptions") &&
                access.Any(m => UiCalls(m, "TryStartContinue") && UiField(m, "Audience", Code.Ldfld) &&
                    UiField(m, "Passcode", Code.Ldfld) && UiField(m, "GuestsStartInHostCrew", Code.Ldfld)),
                "a continued game uses the approved session access and guest mode");
            var guard = UiMethod(coop, "OpenHostedSlotRestore");
            Assert(UiCalls(guard, "get_HostThisGameTransitionVisible") && UiField(guard, "_loadingDedicatedStagedWorld", Code.Ldfld),
                "the co-op's own loads never ask");
            Assert(UiCalls(UiMethod(coop, "OnApplicationQuit"), "FlushOwnerPersonalJournal") && UiCalls(UiMethod(coop, "OnDestroy"), "FlushOwnerPersonalJournal"),
                "a normal exit writes the journal");
            foreach (string capture in new[] { "OfferOwnerPersonalJournal", "TickOwnerPersonalJournal" })
                Assert(!UiCalls(UiMethod(coop, capture), "TryCaptureFromLiveScene"), "the slow capture with hull dirt must not run every minute");
        });
    }
}
