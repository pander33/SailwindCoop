using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunHostThisGameFlowTests(string root)
    {
        RunHostThisGameWorldContentTests(root);
        RunHostThisGameContentCatalogTests();
        RunHostThisGameCatalogStorageTests(root);
        RunHostThisGamePendingTests(root);
        RunHostThisGameUiTests();
        RunHostThisGameNativeTransitionTests();
        RunHostThisGameBehaviourTests(root);
        RunHostThisGameLinkIntegrationTests(root);
        Test("HostThisGame T08: confirmed solo hosting reaches the update-driven flow", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var update = coop.Methods.Single(m => m.Name == "Update");
            Assert(update.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "TickHostThisGame"),
                "CoopBehaviour.Update does not advance the confirmed Host this game operation");
            foreach (string end in new[] { "OnDestroy", "OnApplicationQuit" })
            {
                var calls = coop.Methods.Single(m => m.Name == end).Body.Instructions.Where(i => i.Operand is MethodReference)
                    .Select(i => (MethodReference)i.Operand).ToArray();
                Assert(calls.Length > 0 && calls[0].Name == "CancelHostThisGameOnShutdown", "pending import outlives " + end);
            }
            Assert(coop.Methods.Any(m => m.Name == "TryHostThisGame" && m.Parameters.Count == 2),
                "No confirmed solo-to-host entry point");
            var run = coop.NestedTypes.Single(t => t.Name == "SoloHostRun");
            var beforeUnload = run.Methods.Single(m => m.Name == "BeforeUnload");
            Assert(beforeUnload.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.Name == "RequireColdHostChartConservation"),
                "marked chart conservation is not checked before the native Solo scene unloads");
            var poll = run.Methods.Single(m => m.Name == "PollOwner");
            var pollCalls = poll.Body.Instructions.Where(i => i.Operand is MethodReference)
                .Select(i => (MethodReference)i.Operand).ToArray();
            Assert(pollCalls.Any(c => c.Name == "get_EmbeddedOwnerPlaying") &&
                pollCalls.Any(c => c.Name == "IsCurrentJoin") && pollCalls.Any(c => c.Name == "get_JoinTicket"),
                "pending connection is not bound to the exact canonical owner attempt through Playing");
            Assert(pollCalls.Any(c => c.Name == "get_State") &&
                pollCalls.Any(c => c.Name == "HandleDedicatedDisconnected"),
                "unexpected owner spawn picker must fail the exact T08 attempt, not get stuck behind progress");
        });
    }
    // The test transport drives the real state machine. Only Unity, native I/O and the
    // asynchronous import worker are replaced; the native-slot fixture is an actual file.
    private sealed class FlowHarness : HostThisGameFlow.IRun, HostThisGameFlow.IImport
    {
        internal readonly HostThisGameFlow Flow = new HostThisGameFlow();
        internal readonly Guid World = Guid.NewGuid();
        internal readonly byte[] Original = { 7, 42, 19 };
        internal readonly string SlotPath;
        internal bool SlotMatches = true, ProfileMatches = true, IdleTitle = true, OnTitle, Started, Closed, SourceSet;
        internal int Reads, Saves, OwnerPolls;
        internal bool? OwnerReady = true;
        internal string OwnerFailure;
        internal string At, OtherDigest;
        internal bool Existing, Recover, PrepareFirst = true, Skipped;
        internal bool? Friends = true;
        internal int FriendPolls;
        internal Func<bool> Saved;
        internal Action Title;
        internal Action<string> Failed;
        internal readonly System.Collections.Generic.List<HostThisGameFlow.ImportStep> Steps = new System.Collections.Generic.List<HostThisGameFlow.ImportStep>();
        private byte[] _bytes;
        private HostThisGameFlow.ImportStep _step = HostThisGameFlow.ImportStep.Inspect;
        internal FlowHarness(string root) { SlotPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".save"); File.WriteAllBytes(SlotPath, Original); }
        private void Fault(string at) { if (At == at) throw new IOException("injected " + at); }
        public bool Current(bool inSolo) => ProfileMatches && (!inSolo || SlotMatches);
        public bool TitleIdle => OnTitle && IdleTitle;
        public void Save(Func<bool> saved, Action title, Action<string> failed) { Saves++; Saved = saved; Title = title; Failed = failed; Fault("save"); }
        public byte[] ReadSlot() { Reads++; Fault("read"); return _bytes = File.ReadAllBytes(SlotPath); }
        public void SetSource(byte[] bytes) { Fault("source"); SourceSet = ReferenceEquals(bytes, _bytes); }
        public HostThisGameFlow.IImport OpenImport() { Fault("open"); return this; }
        public HostThisGameFlow.ImportPage Poll()
        {
            Fault("poll");
            var approved = _step >= HostThisGameFlow.ImportStep.Stage;
            return new HostThisGameFlow.ImportPage(_step, approved ? World : Guid.Empty, !approved ? null :
                OtherDigest ?? HostThisGameFlow.Digest(Original).ToUpperInvariant(), At == "typed-error" ? "injected failed page" : null);
        }
        public void Confirm()
        {
            Steps.Add(_step); Fault(_step.ToString());
            switch (_step)
            {
                case HostThisGameFlow.ImportStep.Inspect:
                    _step = PrepareFirst ? HostThisGameFlow.ImportStep.SetUpProfile : Recover ?
                        HostThisGameFlow.ImportStep.Deliver : HostThisGameFlow.ImportStep.Stage; break;
                case HostThisGameFlow.ImportStep.SetUpProfile: PrepareFirst = false; _step = HostThisGameFlow.ImportStep.Inspect; break;
                default: _step++; break;
            }
        }
        public void Close() { Closed = true; }
        public void CheckNewWorld(Guid id) { Assert(id == World, "wrong world checked"); if (Existing) throw new InvalidDataException("existing world"); }
        public bool? PrepareCarryover(Guid id, out string reason)
        {
            Assert(id == World && Closed && !Started, "friends are read after the import and before the start");
            FriendPolls++; Fault("friends");
            reason = Friends == false ? "The folder is damaged." : null;
            return Friends;
        }
        public void SkipCarryover() { Fault("skip"); Skipped = true; }
        public bool Start(Guid id, string digest)
        {
            Assert(id == World && SourceSet && digest == HostThisGameFlow.Digest(Original), "wrong world, source or digest");
            Fault("link"); Fault("start"); return Started = At != "refused";
        }
        public bool? PollOwner(out string failure)
        {
            OwnerPolls++;
            failure = OwnerFailure;
            if (OwnerReady == false) Started = false; // model the session's terminal teardown
            return OwnerReady;
        }
        internal void GoTitle() { Assert(Saved(), "native save callback refused"); OnTitle = true; Title(); }
        internal void Pump() { for (int i = 0; i < 24 && Flow.Running; i++) Flow.Tick(); }
        internal void Intact() => Assert(File.ReadAllBytes(SlotPath).SequenceEqual(Original) && !Started, "slot modified or server started on failure");
    }

    private static void RunHostThisGameBehaviourTests(string root)
    {
        Test("HostThisGame T08: one consent, first profile, ordered stages and exact slot source", () =>
        {
            var h = new FlowHarness(root);
            Assert(h.Flow.Begin(h, out _) && h.Flow.Stage == HostThisGameStage.Saving, "did not enter Saving");
            Assert(!h.Flow.Begin(h, out _) && h.Saves == 1, "second press saved twice");
            Assert(h.Saved() && h.Flow.Stage == HostThisGameStage.ReturningToTitle, "did not return to title");
            h.OnTitle = true; h.Title();
            Assert(h.Flow.Stage == HostThisGameStage.Importing, "not importing on fresh title");
            for (int i = 0; i < 24 && h.Flow.Stage == HostThisGameStage.Importing; i++) h.Flow.Tick();
            Assert(h.Flow.Stage == HostThisGameStage.Starting && !h.Started, "missing observable Starting stage");
            h.Flow.Tick();
            Assert(h.Flow.Stage.ToString() == "JoiningOwner" && h.Started && h.Reads == 1 && h.Closed,
                "accepted connection must not be reported as completed gameplay");
            h.Flow.Tick();
            Assert(h.Flow.Stage == HostThisGameStage.Idle && h.OwnerPolls == 1, "wrong completion");
            Assert(string.Join(",", h.Steps) == "Inspect,SetUpProfile,Inspect,Stage,Deliver,Activate", "import steps skipped or duplicated");
        });
        Test("HostThisGame T08: accepted connection keeps hosting busy until owner Playing", () =>
        {
            var h = new FlowHarness(root) { OwnerReady = null };
            Assert(h.Flow.Begin(h, out _), "begin");
            h.GoTitle(); h.Pump();
            Assert(h.Started && h.Flow.Running && h.Flow.Stage.ToString() == "JoiningOwner" &&
                h.OwnerPolls > 0 && h.Reads == 1 && h.Closed, "hosting mask outlived neither start nor join");
            h.IdleTitle = false; // The owner's automatic native scene load is now under way.
            h.OnTitle = false;
            h.Failed("late save coroutine result"); h.Title();
            Assert(!h.Saved(), "old save callback consumed the join");
            h.Pump();
            Assert(h.Flow.Running && h.Flow.Stage.ToString() == "JoiningOwner" && h.Started,
                "native scene transition or a stale save callback cancelled the owner's active join");
            Assert(!h.Flow.Begin(h, out _) && h.Saves == 1, "accepted a duplicate Host before JoiningOwner finished");
            h.OwnerReady = true; h.Pump();
            Assert(h.Flow.Stage == HostThisGameStage.Idle && h.Reads == 1 && File.ReadAllBytes(h.SlotPath).SequenceEqual(h.Original),
                "Playing did not release hosting state or source was rewritten");
        });
        Test("HostThisGame T08: accepted owner attempt fails terminally without a second import", () =>
        {
            var h = new FlowHarness(root) { OwnerReady = null };
            Assert(h.Flow.Begin(h, out _), "begin");
            h.GoTitle(); h.Pump();
            Assert(h.Started && h.Flow.Running, "no pending owner attempt");
            int steps = h.Steps.Count;
            h.OwnerReady = false; h.OwnerFailure = "owner bootstrap refused";
            h.Pump(); h.Intact();
            Assert(h.Flow.Stage == HostThisGameStage.Failed && h.Flow.Status == h.OwnerFailure &&
                h.Steps.Count == steps && h.Reads == 1, "terminal owner failure hidden, retried or consumed a second source");
            h.OwnerReady = true; h.Pump();
            Assert(h.Flow.Stage == HostThisGameStage.Failed && !h.Started, "a late success revived the failed attempt");
        });
        Test("HostThisGame T08: only the exact reserved owner Continue may run behind the transition", () =>
        {
            foreach (HostThisGameStage stage in Enum.GetValues(typeof(HostThisGameStage)))
            foreach (bool isContinue in new[] { false, true })
            foreach (int backup in new[] { 0, 1, -1 })
            foreach (bool owns in new[] { false, true })
            {
                bool shouldAllow = stage == HostThisGameStage.Idle || stage == HostThisGameStage.Failed ||
                    stage == HostThisGameStage.JoiningOwner && isContinue && backup == 0 && owns;
                Assert(HostThisGameFlow.AllowsNativeLoad(stage, isContinue, backup, owns) == shouldAllow,
                    "foreign native load behind host progress or blocked canonical Continue: " + stage);
            }
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var main = plugin.MainModule;
            var menu = main.Types.Single(t => t.Name == "GameMenuUI");
            var coop = main.Types.Single(t => t.Name == "CoopBehaviour");
            // Inspect the actual generated hook methods below.
            // The Harmony hook delegates are generated nested methods; check their
            // actual prefix method names are emitted by the compiled menu type.
            var hookMethods = new[] { menu }.Concat(menu.NestedTypes).SelectMany(t => t.Methods)
                .Where(m => m.HasBody).ToArray();
            foreach (string prefix in new[] { "BeforeNativeContinue", "BeforeNativeNew" })
            {
                Assert(hookMethods.Any(m => m.Body.Instructions.Any(i => i.Operand as string == prefix)),
                    "direct native method is not protected: " + prefix);
                Assert(menu.Methods.Single(m => m.Name == prefix).Body.Instructions.Any(i =>
                    i.Operand is MethodReference call && call.Name == "AllowHostThisGameNativeLoad"), "native guard bypassed " + prefix);
            }
            var guard = coop.Methods.Single(m => m.Name == "AllowHostThisGameNativeLoad");
            var calls = guard.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToArray();
            Assert(calls.Contains("OwnsDedicatedAttempt") && calls.Contains("IsCurrentJoin") &&
                calls.Contains("get_PendingSpawnGrant") && calls.Contains("AllowsNativeLoad"),
                "native Continue bypasses exact active owner ticket or spawn grant");
        });
        Test("HostThisGame T08: stale completion cannot own a later run", () =>
        {
            var h = new FlowHarness(root);
            Assert(h.Flow.Begin(h, out _), "first run");
            var staleSave = h.Saved; var staleTitle = h.Title; var staleFail = h.Failed;
            h.Failed("first run cancelled"); Assert(h.Flow.Begin(h, out _), "second run");
            staleFail("late"); Assert(!staleSave(), "accepted an old save"); staleTitle();
            Assert(h.Flow.Stage == HostThisGameStage.Saving && h.Reads == 0, "earlier callbacks consumed the new run");
            h.GoTitle(); h.Pump(); Assert(h.Started && h.Reads == 1, "lost the new run");
        });
        void ToFriends(FlowHarness h)
        {
            Assert(h.Flow.Begin(h, out _), "begin");
            h.GoTitle();
            for (int i = 0; i < 24 && h.FriendPolls < 2 && h.Flow.Running && h.Flow.Stage != HostThisGameStage.AskingCarryover; i++) h.Flow.Tick();
        }
        Test("HostThisGame T12: the start waits until the friends' progress is read", () =>
        {
            var h = new FlowHarness(root) { Friends = null };
            ToFriends(h);
            Assert(h.Flow.Stage == HostThisGameStage.Importing && h.FriendPolls == 2 && !h.Started, "did not wait");
            h.Friends = true; h.Pump();
            Assert(h.Started && !h.Skipped && h.Flow.Stage == HostThisGameStage.Idle, "did not start");
        });
        Test("HostThisGame T12: a failure asks, and only the player's answer goes on", () =>
        {
            var h = new FlowHarness(root) { Friends = false };
            ToFriends(h);
            Assert(h.Flow.Stage == HostThisGameStage.AskingCarryover && h.Flow.Running &&
                h.Flow.Status == "Friends' progress from the last hosted game could not be loaded: The folder is damaged.", h.Flow.Status);
            int polls = h.FriendPolls;
            h.Pump();
            Assert(h.Flow.Stage == HostThisGameStage.AskingCarryover && h.FriendPolls == polls && !h.Started, "went on without an answer");
            h.Flow.AnswerCarryover(true);
            h.Pump();
            Assert(h.Skipped && h.Started && h.Flow.Stage == HostThisGameStage.Idle, "Host without it");
            h.Flow.AnswerCarryover(false);
            Assert(h.Flow.Stage == HostThisGameStage.Idle && h.Started, "a late answer did something");
        });
        foreach (string end in new[] { "Stop", "other title action", "profile changed", "profile changed while reading", "reading throws", "skip throws" })
            Test("HostThisGame T12: " + end + " leaves the slot and starts nothing", () =>
            {
                var h = new FlowHarness(root) { Friends = end == "profile changed while reading" ? (bool?)null : false };
                if (end == "reading throws") h.At = "friends";
                if (end == "skip throws") h.At = "skip";
                ToFriends(h);
                if (end == "Stop") h.Flow.AnswerCarryover(false);
                if (end == "other title action") h.Flow.Cancel("Another title action was selected.");
                if (end.StartsWith("profile")) h.ProfileMatches = false;
                if (end == "skip throws") h.Flow.AnswerCarryover(true);
                h.Pump(); h.Intact();
                Assert(h.Flow.Stage == HostThisGameStage.Failed && !h.Skipped && !string.IsNullOrEmpty(h.Flow.Status), "wrong end " + h.Flow.Stage);
            });
        foreach (string fault in new[] { "save", "save unconfirmed", "exit", "read", "source", "open", "poll", "typed-error", "Inspect",
            "SetUpProfile", "Stage", "Deliver", "Activate", "link", "start", "refused" })
        {
            Test("HostThisGame T08: " + fault + " failure preserves native bytes and starts no server", () =>
            {
                var h = new FlowHarness(root) { At = fault };
                h.Flow.Begin(h, out _);
                if (fault == "save unconfirmed") h.Failed("save not confirmed");
                else if (fault == "exit") { Assert(h.Saved(), "save refused"); h.Failed("title unavailable"); }
                else if (fault != "save") { h.GoTitle(); h.Pump(); }
                h.Intact();
                Assert(h.Flow.Stage == HostThisGameStage.Failed && !string.IsNullOrEmpty(h.Flow.Status), "failure hung or had no reason");
                bool late = fault != "save" && fault != "save unconfirmed" && fault != "exit";
                Assert(h.OnTitle == late, "failure changed scene");
                if (late && fault != "read" && fault != "source" && fault != "open") Assert(h.Closed, "import not closed");
                h.Title(); h.Pump(); h.Intact(); // stale success after a failure must be ignored
            });
        }
        foreach (string changed in new[] { "slot before confirmation", "profile before confirmation", "slot before exit", "profile on title", "manual load", "manual join", "opened Host",
            "wrong approved digest", "already created", "unfinished import" })
        {
            Test("HostThisGame T08: stop on " + changed, () =>
            {
                var h = new FlowHarness(root);
                if (changed == "slot before confirmation") h.SlotMatches = false;
                if (changed == "profile before confirmation") h.ProfileMatches = false;
                bool accepted = h.Flow.Begin(h, out string reason);
                if (!accepted) Assert(h.Saves == 0 && !string.IsNullOrEmpty(reason), "stale confirmation saved");
                else if (changed == "slot before exit") { h.SlotMatches = false; Assert(!h.Saved(), "left wrong slot"); }
                else
                {
                    h.GoTitle(); h.Flow.Tick();
                    if (changed == "profile on title") h.ProfileMatches = false;
                    if (changed == "manual load" || changed == "manual join") h.IdleTitle = false;
                    if (changed == "opened Host") h.Flow.Cancel("Host opened.");
                    if (changed == "wrong approved digest") h.OtherDigest = new string('b', 64);
                    if (changed == "already created") h.Existing = true;
                    if (changed == "unfinished import") h.Recover = true;
                    h.Pump();
                    Assert(h.Closed, "import not closed after losing authorization");
                }
                h.Intact(); Assert(!h.Flow.Running, "flow did not stop");
                if (changed == "already created" || changed == "wrong approved digest" || changed == "unfinished import")
                    Assert(!h.Steps.Contains(HostThisGameFlow.ImportStep.Activate), "activated old or changed world");
            });
        }
        Test("HostThisGame T08: visibility and each solo refusal", () =>
        {
            var p = new HostThisGameFlow.Conditions { Playing = true, Slot = 1, Profile = true, CanSave = true, QuestCount = 0,
                Coop = false, Bed = false, Shipyard = false, Recovering = false, Loading = false, SaveBusy = false, ImportBusy = false };
            bool before = HostThisGameFlow.Offered;
            try
            {
                HostThisGameFlow.Offered = false; Assert(!p.Visible, "feature switch did not hide button");
                HostThisGameFlow.Offered = true; Assert(p.Visible && p.Refusal == null, "healthy solo refused");
                foreach (string field in new[] { "Playing", "Slot", "Coop", "Bed", "Shipyard", "Recovering", "Loading", "SaveBusy", "ImportBusy", "Profile", "CanSave", "QuestCount" })
                {
                    var f = typeof(HostThisGameFlow.Conditions).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    object q = p;
                    f.SetValue(q, f.FieldType == typeof(int) ? (object)(field == "Slot" ? 7 : -1) : !(bool)f.GetValue(q));
                    var blocked = (HostThisGameFlow.Conditions)q;
                    Assert(!string.IsNullOrEmpty(blocked.Refusal), "blocked without reason: " + field);
                    if (field == "Playing" || field == "Coop" || field == "Slot") Assert(!blocked.Visible, "offer visible: " + field);
                }
            }
            finally { HostThisGameFlow.Offered = before; }
        });
    }
    private sealed class T08Continue<T>
    {
        private readonly Func<object, int, bool> _call;
        public T08Continue(Func<object, int, bool> call) { _call = call; }
        public bool Invoke(T source, int count) => _call(source, count);
    }

    private static void RunHostThisGameLinkIntegrationTests(string root)
    {
        void Case(string name, Action<System.Reflection.Assembly, HostedSlotFixture, object, SlotLinkApi> body) =>
            Test("HostThisGame T08: " + name, () => WithVanillaSaveTypes((asm, save) =>
            {
                using var f = new HostedSlotFixture(asm, save, Path.Combine(root, Guid.NewGuid().ToString("N")));
                var type = asm.GetType("SailwindCoop.Runtime.HostThisGameLink", true);
                object binding = Activator.CreateInstance(type, AnyMember, null, new object[] { f.Config, 3, 0, f.Slot }, null);
                body(asm, f, binding, new SlotLinkApi(asm));
            }));
        object Call(object b, string name, params object[] args) => b.GetType().GetMethod(name, AnyMember).Invoke(b, args);
        Case("native indices 0 to 5 keep their physical slot, numbered links 1 to 6 and own house file; reserved index 6 is refused", (asm, f, b, api) =>
        {
            var selectionType = asm.GetType("SailwindCoop.Runtime.HostThisGameSelection", true);
            var leaseType = asm.GetType("SailwindCoop.Runtime.LocalInstanceSlot+Lease", true);
            object lease = Activator.CreateInstance(leaseType, AnyMember, null, new object[] { 2, null, "fixture" }, null);
            var factory = b.GetType().GetMethod("ForSelection", AnyMember);
            Assert(factory != null, "Native slot indices must be mapped once to T05/T09 display numbers.");
            foreach (int i in new[] { 0, 1, 2, 3, 4, 5, 6 })
            {
                object scope = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(selectionType);
                string physical = Path.Combine(Path.GetDirectoryName(f.Slot), "slot" + i + ".save");
                f.Set(scope, "Slot", i); f.Set(scope, "ConfigRoot", f.Config);
                f.Set(scope, "SlotPath", physical); f.Set(scope, "Lease", lease);
                object binding;
                try { binding = factory.Invoke(null, new[] { scope }); }
                catch (System.Reflection.TargetInvocationException ex) when (i == 6 && ex.InnerException is ArgumentOutOfRangeException) { continue; }
                Assert(i != 6, "dedicated slot 7 was admitted to vanilla host");
                File.WriteAllBytes(physical, f.Original);
                object controller = Activator.CreateInstance(asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true));
                var startOwner = binding.GetType().GetMethod("StartOwner", AnyMember);
                object source = f.ReadSlot();
                var box = Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(source.GetType()),
                    new object[] { (Func<object, int, bool>)((sc, n) => ReferenceEquals(sc, source) && n == 7) });
                var gateway = Delegate.CreateDelegate(startOwner.GetParameters()[4].ParameterType, box, "Invoke");
                Guid world = Guid.NewGuid();
                Assert((bool)startOwner.Invoke(binding, new object[] { world, f.SourceDigest, source, 7, gateway, controller }), "start failed");
                var target = f.Get(controller, "SlotTarget");
                Assert((string)f.Get(target, "Path") == physical && (int)f.Get(target, "Slot") == i + 1 &&
                    (string)f.Get(target, "SourceDigest") == f.SourceDigest &&
                    api.Field<Guid>(api.Read(f.Config, i + 1, 2), "WorldId") == world &&
                    File.ReadAllBytes(physical).SequenceEqual(f.Original), "wrong physical path, backup number, link, profile, or digest");
                var hold = controller.GetType().GetMethod("HoldPlayerHomeFile", AnyMember);
                Assert(hold.Invoke(null, new[] { target }) == null, "Save and stop refused an ordinary slot " + i);
                string house = Path.Combine(Path.GetDirectoryName(physical), "slot" + i, "com.yourname.playerhome.save");
                Directory.CreateDirectory(Path.GetDirectoryName(house));
                File.WriteAllBytes(house, new byte[] { 1 });
                bool refused = false;
                try { hold.Invoke(null, new[] { target }); }
                catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { refused = true; }
                Assert(refused, "the house file of this exact slot was not noticed: " + i);
            }
        });
        Case("a native save with quests starts with its exact personal source and pre-exit count", (asm, f, b, api) =>
        {
            object native = f.ReadSlot();
            f.Set(native, "quests", new[] { 5, 0, 3 });
            byte[] written;
            using (var stream = new MemoryStream())
            { new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(stream, native); written = stream.ToArray(); }
            File.WriteAllBytes(f.Slot, written);
            var scope = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(asm.GetType("SailwindCoop.Runtime.HostThisGameSelection", true));
            f.Set(scope, "SlotPath", f.Slot);
            var run = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(asm.GetType("SailwindCoop.Runtime.CoopBehaviour+SoloHostRun", true));
            f.Set(run, "_scope", scope);
            byte[] snapshot = (byte[])Call(run, "ReadSlot");
            Call(run, "SetSource", snapshot);
            object source = f.Get(run, "_personal");
            string digest = HostThisGameFlow.Digest(snapshot);
            Assert(snapshot.SequenceEqual(written) && ((int[])f.Get(source, "quests")).SequenceEqual(new[] { 5, 0, 3 }), "wrong native input");
            object controller = Activator.CreateInstance(asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true));
            var startOwner = b.GetType().GetMethod("StartOwner", AnyMember);
            Assert(startOwner != null, "T08 owner start must bind its exact source, quest count and slot target together");
            Guid world = Guid.NewGuid(); int calls = 0;
            Func<object, int, bool> want = (received, count) => {
                calls++;
                Assert(ReferenceEquals(received, source) && count == 7 && f.Get(controller, "SlotTarget") == null,
                    "source was replaced, count defaulted, or target was armed before a successful start");
                Assert(api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Open", "start before durable Begin");
                bool blocked = false;
                try { using var otherWriter = File.Open(f.Slot, FileMode.Open, FileAccess.Write, FileShare.Read); }
                catch (IOException) { blocked = true; }
                Assert(blocked && File.ReadAllBytes(f.Slot).SequenceEqual(written), "exact native source must remain held during the owner gateway");
                return true;
            };
            var box = Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(source.GetType()), new object[] { want });
            var gateway = Delegate.CreateDelegate(startOwner.GetParameters()[4].ParameterType, box, "Invoke");
            bool Start(int count) => (bool)startOwner.Invoke(b, new object[] { world, digest, source, count, gateway, controller });
            Assert(!Start(0) && calls == 0 && f.Get(controller, "SlotTarget") == null, "quests lost on count zero");
            Assert(Start(7) && calls == 1, "saved quests could not start");
            using (File.Open(f.Slot, FileMode.Open, FileAccess.Write, FileShare.Read)) { } // no lingering source lease
            var target = f.Get(controller, "SlotTarget");
            Assert(target != null && (string)f.Get(target, "Path") == f.Slot && (int)f.Get(target, "Slot") == 3 &&
                (string)f.Get(target, "SourceDigest") == digest && f.Get(target, "Publishing") != null && f.Get(target, "Published") != null,
                "only this successful start should arm a complete target");
        });
        Case("a refused or throwing launch abandons the on-disk link", (asm, f, b, api) =>
        {
            foreach (bool throws in new[] { false, true })
            {
                Guid world = Guid.NewGuid(); Call(b, "CheckNewWorld", world);
                Func<bool> start = () => {
                    var written = api.Read(f.Config, 3, 0);
                    Assert(api.Field<object>(written, "State").ToString() == "Open" && api.Field<Guid>(written, "WorldId") == world,
                        "listener started before persisted Begin");
                    return throws ? throw new IOException("start failed") : false;
                };
                try { Assert(!(bool)Call(b, "Start", world, f.SourceDigest, start), "refused start accepted"); }
                catch (System.Reflection.TargetInvocationException ex) when (throws && ex.InnerException is IOException) { }
                Assert(api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Abandoned" &&
                    File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "wrong final link or native slot");
                bool refused = false;
                try { Call(b, "CheckNewWorld", world); } catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { refused = true; }
                Assert(refused, "silently continued a world in CreatedWorlds");
            }
        });
        Case("stale active retry preserves the prior world, publication, and CAS history", (asm, f, b, api) =>
        {
            Guid first = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
            Assert((bool)Call(b, "Start", first, f.SourceDigest, (Func<bool>)(() => true)), "initial host marker");
            // No actual gateway was started by the fixture's marker callback. Keep its old imported world evidence.
            string previousWorld = Path.Combine(f.Config, "SailwindCoop", "embedded-worlds", first.ToString("N"));
            Directory.CreateDirectory(previousWorld);
            string progress = Path.Combine(previousWorld, "saved-progress.bin"); File.WriteAllBytes(progress, new byte[] { 4, 9 });
            string marker = Path.Combine(f.Config, "SailwindCoop", "host-links", "slot3-p0.json");
            var originalMarker = File.ReadAllBytes(marker);
            object Reader() => Activator.CreateInstance(b.GetType(), AnyMember, null, new object[] { f.Config, 3, 0, f.Slot }, null);
            var nextRun = Reader(); var stale = Reader();
            Call(nextRun, "CheckNoPendingLink"); Call(nextRun, "CheckNewWorld", second);
            Assert(File.ReadAllBytes(marker).SequenceEqual(originalMarker), "preflight/cancel changed the old active record");
            bool started = (bool)Call(nextRun, "Start", second, f.SourceDigest, (Func<bool>)(() => false));
            var afterFailure = api.Read(f.Config, 3, 0);
            Assert(!started && api.Field<Guid>(afterFailure, "WorldId") == first && api.Field<object>(afterFailure, "State").ToString() == "Open" &&
                api.Field<System.Collections.Generic.List<Guid>>(afterFailure, "CreatedWorlds").SequenceEqual(new[] { first, second }),
                "a refused fresh attempt must preserve the prior active link and remember the imported attempt");
            bool called = false, conflict = false;
            try { Call(stale, "Start", Guid.NewGuid(), f.SourceDigest, (Func<bool>)(() => called = true)); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is IOException) { conflict = true; }
            Assert(conflict && !called, "a stale marker reader started a server or overwrote history");
            var latest = Reader();
            Assert((bool)Call(latest, "Start", third, f.SourceDigest, (Func<bool>)(() => true)), "same-digest fresh attempt blocked by old Open");
            var done = api.Read(f.Config, 3, 0);
            Assert(api.Field<Guid>(done, "WorldId") == third && api.Field<object>(done, "State").ToString() == "Open" &&
                api.Field<System.Collections.Generic.List<Guid>>(done, "CreatedWorlds").SequenceEqual(new[] { first, second, third }) &&
                File.ReadAllBytes(progress).SequenceEqual(new byte[] { 4, 9 }) && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original),
                "retry lost the previous copy, history or native source");
        });
        Case("stale active retry never starts over a live embedded owner", (asm, f, b, api) =>
        {
            Guid previous = Guid.NewGuid();
            Assert((bool)Call(b, "Start", previous, f.SourceDigest, (Func<bool>)(() => true)), "initial host marker");
            string marker = Path.Combine(f.Config, "SailwindCoop", "host-links", "slot3-p0.json");
            var old = File.ReadAllBytes(marker);
            object nextRun = Activator.CreateInstance(b.GetType(), AnyMember, null, new object[] { f.Config, 3, 0, f.Slot }, null);
            object source = f.ReadSlot(); bool called = false;
            var startOwner = nextRun.GetType().GetMethod("StartOwner", AnyMember);
            var box = Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(source.GetType()),
                new object[] { (Func<object, int, bool>)((sc, n) => called = true) });
            var gateway = Delegate.CreateDelegate(startOwner.GetParameters()[4].ParameterType, box, "Invoke");
            Assert(!(bool)startOwner.Invoke(nextRun, new object[] { Guid.NewGuid(), f.SourceDigest, source, 7, gateway, f.Get(f, "_controller") }) && !called &&
                File.ReadAllBytes(marker).SequenceEqual(old), "a live owner permitted marker replacement and launch");
        });
        Case("a failed Begin write cannot call the start gateway", (asm, f, b, api) =>
        {
            Directory.CreateDirectory(Path.Combine(f.Config, "SailwindCoop"));
            File.WriteAllText(Path.Combine(f.Config, "SailwindCoop", "host-links"), "occupied");
            bool called = false, refused = false;
            try { Call(b, "Start", Guid.NewGuid(), f.SourceDigest, (Func<bool>)(() => called = true)); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is IOException) { refused = true; }
            Assert(refused && !called && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "listener or slot changed after marker write failed");
        });
        Case("an already replaced native slot closes its Publishing marker before a new launch", (asm, f, b, api) =>
        {
            Guid previous = Guid.NewGuid(), next = Guid.NewGuid();
            Assert((bool)Call(b, "Start", previous, f.SourceDigest, (Func<bool>)(() => true)), "previous start");
            byte[] written = f.Original.Concat(new byte[] { 29 }).ToArray();
            string digest = HostThisGameFlow.Digest(written);
            Call(b, "Publishing", digest);
            File.WriteAllBytes(f.Slot, written); // simulate loss of acknowledgement after an actual replacement
            object nextRun = Activator.CreateInstance(b.GetType(), AnyMember, null, new object[] { f.Config, 3, 0, f.Slot }, null);
            Call(nextRun, "CheckNoPendingLink");
            Assert(api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Closed", "published slot left permanently blocked");
            Assert((bool)Call(nextRun, "Start", next, digest, (Func<bool>)(() => true)), "new world not started");
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(written), "preflight changed native bytes");
        });
        Case("identical proposed bytes and a locked marker still allow the next save and stop", (asm, f, b, api) =>
        {
            Guid world = Guid.NewGuid();
            Assert((bool)Call(b, "Start", world, f.SourceDigest, (Func<bool>)(() => true)), "start");
            string marker = Path.Combine(f.Config, "SailwindCoop", "host-links", "slot3-p0.json");
            var oldMarker = File.ReadAllBytes(marker);
            bool refused = false;
            using (var locked = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Call(b, "Publishing", f.SourceDigest); }
                catch (System.Reflection.TargetInvocationException e) when (e.InnerException is IOException || e.InnerException is UnauthorizedAccessException) { refused = true; }
                Assert(refused && File.ReadAllBytes(marker).SequenceEqual(oldMarker) &&
                    File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Running, "failed marker write changed save/session");
            }
            f.Publishing = digest => Call(b, "Publishing", digest);
            f.AfterPublish = () => Call(b, "Published");
            Assert(f.Stop(out string why), "equal-digest interrupted publication cannot retry: " + why);
            var done = api.Read(f.Config, 3, 0);
            Assert(!f.Running && api.Field<object>(done, "State").ToString() == "Closed" &&
                api.Field<Guid>(done, "WrittenBackWorldId") == world && f.Backups().Length == 1,
                "same live session did not finish its retry");
        });
        Case("real Save and stop retries on a locked slot and writes its marker", (asm, f, b, api) =>
        {
            Guid world = Guid.NewGuid();
            Assert((bool)Call(b, "Start", world, f.SourceDigest, (Func<bool>)(() => true)), "start");
            f.Publishing = digest => Call(b, "Publishing", digest);
            f.AfterPublish = () => Call(b, "Published");
            using (var locked = new FileStream(f.Slot, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert(!f.Stop(out _) && f.Running && !f.Drained && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original),
                    "failed slot replace damaged source or lost running session");
                Assert(api.Field<object>(api.Read(f.Config, 3, 0), "State").ToString() == "Publishing", "interrupted marker missing");
            }
            Assert(f.Stop(out string why) && !f.Running, why);
            var done = api.Read(f.Config, 3, 0);
            Assert(api.Field<object>(done, "State").ToString() == "Closed" && api.Field<Guid>(done, "WrittenBackWorldId") == world &&
                HostedSlotFixture.Digest(File.ReadAllBytes(f.Slot)).Equals(api.Field<string>(done, "PublishedDigest"), StringComparison.OrdinalIgnoreCase) &&
                f.Backups().Length == 1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original),
                "slot, retry, backup or persisted callback mismatch");
        });
        Case("left-behind notice reads counts, never records a stop or mutates the world", (asm, f, b, api) =>
        {
            var sourceType = asm.GetType("SailwindCoop.WorldServer.OwnerExportSource", true);
            object source = Activator.CreateInstance(sourceType, AnyMember, null, new object[] { f.Database, f.Owner, f.Original }, null);
            object[] args = { source, 0, 0 };
            int sidecars = f.Sidecars.Count, players = f.Count(f.Database, "Players");
            Assert((bool)f.Static("SailwindCoop.Runtime.EmbeddedHostController", "TryCountHostedSlotSnapshot", args) &&
                (int)args[1] == 1 && (int)args[2] == 1, "wrong retained boats/items");
            Assert(f.Running && !f.Drained && f.Sidecars.Count == sidecars && !f.HasLeftBehind(f.Database) &&
                f.Count(f.Database, "Players") == players && f.Vessel(f.Database, f.GuestBoat) != null && f.Item(f.Database, 801u) != null &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "opening confirmation mutated the fixture");
            args[0] = null;
            Assert(!(bool)f.Static("SailwindCoop.Runtime.EmbeddedHostController", "TryCountHostedSlotSnapshot", args), "unavailable snapshot fabricated counts");
        });
    }
}
