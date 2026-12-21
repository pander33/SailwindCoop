using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class ItemReliabilityTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("food ageing is sent by visible steps and at the marks the game reads", () => {
            // One frame of spoiling is not a change; a whole life of it is about a hundred.
            int sends = 0; float sent = 0f;
            for (float now = 0f; now < 0.85f; now += 0.00003f)
                if (ItemAgeing.Spoiled(sent, now)) { sends++; sent = now; }
            Assert(sends >= 80 && sends <= 90, "spoiling 0 to 0.85 sent " + sends + " times");
            Assert(!ItemAgeing.Spoiled(0.5f, 0.5049f) && ItemAgeing.Spoiled(0.5f, 0.511f), "wrong step");
            Assert(ItemAgeing.Spoiled(0.1999f, 0.2f), "fresh label mark missed");
            Assert(ItemAgeing.Spoiled(0.9f, 0.90001f), "rotten mark missed: the game tests > 0.9");
            Assert(!ItemAgeing.Spoiled(0.95f, 0.9515f) && ItemAgeing.Spoiled(0.95f, 0.9525f), "rotten range needs the finer step");
            Assert(ItemAgeing.Spoiled(0.9995f, 1f), "fully spoiled mark missed");
            Assert(!ItemAgeing.Spoiled(1.2f, 1.25f) && ItemAgeing.Spoiled(1.2f, 1.31f) && ItemAgeing.Spoiled(3f, 3.5f),
                "spoiling past 1 still goes into a soup: sent by a coarse step");
            Assert(!ItemAgeing.Heat(1.5f, 1.49f) && ItemAgeing.Heat(1.5f, 1.47f) && ItemAgeing.Heat(1.001f, 0.999f) &&
                ItemAgeing.Heat(0.501f, 0.5f) && ItemAgeing.Heat(0.001f, 0f) && !ItemAgeing.Heat(0f, 0f), "cooling food and kettle");
            Assert(ItemAgeing.Dried(0.6999f, 0.7001f) && ItemAgeing.Dried(0.985f, 0.99f) && ItemAgeing.Dried(0.999f, 1f), "dried marks missed");
            Assert(ItemAgeing.Dried(0.004f, 0f) && !ItemAgeing.Dried(0.3f, 0.305f) && !ItemAgeing.Dried(1f, 1f), "dried limits");
            Assert(!ItemAgeing.SoupSpoiled(10f, 10.4f, 100f) && ItemAgeing.SoupSpoiled(10f, 11.1f, 100f), "soup spoiling is a share of its energy");
            Assert(ItemAgeing.SoupSpoiled(89.9f, 90.1f, 100f) && !ItemAgeing.SoupSpoiled(0f, 0f, 0f) && ItemAgeing.SoupSpoiled(0f, 1f, 0f), "soup marks");
            Assert(!ItemAgeing.Fuel(200f, 198.5f) && ItemAgeing.Fuel(200f, 197.9f) && ItemAgeing.Fuel(0.5f, 0f), "burning log");
            // A report from a hand: the soup's spoiling is the host's, lowered by the energy that left the pot.
            var hostPot = new ItemDetails { RecipeKind = 1, Energy = 0.6f, UncookedEnergy = 0.2f, SoupSpoiled = 0.5f };
            var handPot = new ItemDetails { RecipeKind = 1, Energy = 0.6f, UncookedEnergy = 0.2f, SoupSpoiled = 0.1f };
            handPot.TakeWorldOwned(hostPot);
            Assert(handPot.SoupSpoiled.Equals(0.5f), "a pot nobody drank from keeps the host's spoiling");
            handPot.Energy = 0.45f; handPot.UncookedEnergy = 0.15f; handPot.TakeWorldOwned(hostPot);
            Assert(Math.Abs(handPot.SoupSpoiled - 0.4f) < 1e-5f, "a sip lowers the host's spoiling by the energy drunk");
            // What is neither a burning log nor a burning lamp is a player's change: exact.
            Assert(ItemAgeing.Health(5f, 4.999f, false, 0f) && !ItemAgeing.Health(5f, 5f, false, 0f), "health of an ordinary item is exact");
            Assert(!ItemAgeing.Health(200f, 198.5f, true, 0f) && ItemAgeing.Health(200f, 197.9f, true, 0f), "health of a burning log goes by steps");
            Assert(!ItemAgeing.Health(50f, 49.8f, false, 100f) && ItemAgeing.Health(50f, 49.4f, false, 100f) &&
                ItemAgeing.Health(50f, 80f, false, 100f), "health of a burning lamp goes by percents; a refill is seen");
            Assert(!ItemAgeing.Lamp(50f, 49.8f, 100f) && ItemAgeing.Lamp(50f, 49.4f, 100f) && ItemAgeing.Lamp(0.2f, 0f, 100f) &&
                !ItemAgeing.Lamp(0f, 0f, 100f) && ItemAgeing.Lamp(5f, 4.9f, 0f), "burning lamp: whole percents of its full fuel");
        });
        test("authored same-prefab results bind by request even when reordered", () => {
            var authoring = new ItemAuthoring<object>(); var first = new object(); var second = new object();
            authoring.Add(41, first, 12); authoring.Add(42, second, 12);
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 42, 12, 902), second), "second result stole first object");
            authoring.Bind(42, 902);
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 41, 12, 901), first), "first result lost after reorder");
            authoring.Bind(41, 901);
            Assert(!authoring.Contains(first) && !authoring.Contains(second), "bound objects still awaiting identity");
        });
        test("unrelated spawn and foreign requester cannot consume authored identity", () => {
            var authoring = new ItemAuthoring<object>(); var item = new object(); authoring.Add(9, item, 12);
            Assert(authoring.Resolve(10, 10, 0, 12, 901) == null, "uncorrelated same-prefab spawn matched");
            Assert(authoring.Resolve(11, 10, 9, 12, 901) == null, "foreign author matched local request");
            Assert(authoring.Resolve(10, 10, 8, 12, 901) == null, "unknown request matched");
            Assert(authoring.Resolve(10, 10, 9, 13, 901) == null && authoring.Contains(item), "wrong prefab consumed pending object");
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 9, 12, 901), item), "valid ack lost after unrelated packets");
        });
        test("authored duplicate acknowledgement retains exact host identity and resets per session", () => {
            var authoring = new ItemAuthoring<object>(); var item = new object(); authoring.Add(9, item, 12);
            authoring.Bind(9, 901);
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 9, 12, 901), item), "duplicate valid ack lost");
            Assert(authoring.Resolve(10, 10, 9, 12, 902) == null, "one request rebound to another host identity");
            authoring.Clear(); Assert(authoring.Resolve(10, 10, 9, 12, 901) == null, "previous session identity leaked");
        });
        test("authored requests of destroyed items are dropped once bound, kept while waiting", () => {
            var authoring = new ItemAuthoring<object>(); var bound = new object(); var waiting = new object(); var alive = new object();
            authoring.Add(1, bound, 12); authoring.Add(2, waiting, 12); authoring.Add(3, alive, 12);
            authoring.Bind(1, 901); authoring.Bind(3, 903);
            authoring.Prune(item => ReferenceEquals(item, alive));
            Assert(authoring.Count == 2, "bound request of a destroyed item kept, or a live one dropped");
            Assert(authoring.Resolve(10, 10, 1, 12, 901) == null, "destroyed item still resolves");
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 2, 12, 902), waiting) && authoring.Contains(waiting), "request awaiting its id was dropped");
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 3, 12, 903), alive), "live bound item lost");
        });
        test("a spawn waits for its own authored item only while the request and the item exist", () => {
            var authoring = new ItemAuthoring<object>(); var item = new object();
            authoring.Add(14, item, 110);
            Assert(authoring.Awaits(14, x => x != null), "held request with a live item did not wait");
            Assert(!authoring.Awaits(14, x => false), "request whose item is gone still waits");
            Assert(!authoring.Awaits(13, x => true), "an author mark this client no longer holds still waits");
            authoring.Clear(); Assert(!authoring.Awaits(14, x => true), "request of an earlier session still waits");
        });
        test("a sold pending purchase consumes only its own host receipt", () => {
            var authoring = new ItemAuthoring<object>(); var sold = new object(); var kept = new object();
            authoring.Add(14, sold, 110); authoring.Add(15, kept, 110);
            Assert(authoring.MarkSoldBeforeBind(sold, 110), "sale did not attach to its pending purchase");
            authoring.Prune(x => ReferenceEquals(x, kept));
            Assert(!authoring.TakeSoldBeforeBind(2, 1, 14, 110, 901), "foreign receipt consumed the sale");
            Assert(!authoring.TakeSoldBeforeBind(1, 1, 14, 111, 901), "wrong prefab consumed the sale");
            Assert(!authoring.TakeSoldBeforeBind(1, 1, 15, 110, 902), "unsold purchase was consumed");
            Assert(authoring.TakeSoldBeforeBind(1, 1, 14, 110, 901), "matching receipt lost the sale after local destruction");
            Assert(!authoring.TakeSoldBeforeBind(1, 1, 14, 110, 901), "duplicate receipt repeated the sale");
            Assert(ReferenceEquals(authoring.Resolve(1, 1, 15, 110, 902), kept), "other purchase lost its receipt");
            authoring.Bind(15, 902);
            Assert(!authoring.MarkSoldBeforeBind(kept, 110), "bound purchase deferred a normal sale");
        });
        test("a host item without a local counterpart is reported once and then retried slowly", () => {
            var wait = new SpawnWait(); bool report; int reports = 0, tries = 0;
            for (float now = 0f; now < SpawnWait.ReportAfter; now += 0.25f)
            { Assert(wait.Due(7, now, out report) && !report, "early wait throttled or reported"); }
            for (float now = SpawnWait.ReportAfter; now < SpawnWait.ReportAfter + 5f; now += 0.25f)
            { if (wait.Due(7, now, out report)) tries++; if (report) reports++; }
            Assert(reports == 1, "long wait reported " + reports + " times");
            Assert(tries >= 4 && tries <= 6, "slow retry ran " + tries + " times in 5 s");
            wait.Remove(7); Assert(wait.Count == 0 && wait.Due(7, 100f, out report) && !report, "a resolved item kept its wait");
            wait.Clear(); Assert(wait.Count == 0, "session reset");
        });
        test("empty item baseline settles only in a loaded playing world", () => {
            Assert(ItemBaseline.Ready(true, false, 0, 4, 4), "valid empty baseline never ready");
            Assert(!ItemBaseline.Ready(false, false, 0, 100, 4), "main menu became a baseline");
            Assert(!ItemBaseline.Ready(true, true, 0, 100, 4), "loading became a baseline");
            Assert(!ItemBaseline.Ready(true, false, -1, 100, 4), "unscanned baseline ready");
            Assert(!ItemBaseline.Ready(true, false, 0, 3.9f, 4), "baseline settled too early");
        });
        test("position matching is restricted to actual unclaimed baseline items", () => {
            Assert(ItemBaseline.CanMatch(true, true, false, false), "actual baseline match rejected");
            Assert(!ItemBaseline.CanMatch(false, true, false, false), "runtime spawn used baseline matching");
            Assert(!ItemBaseline.CanMatch(true, false, false, false), "runtime object used as baseline candidate");
            Assert(!ItemBaseline.CanMatch(true, true, true, false), "already shared identity stolen");
            Assert(!ItemBaseline.CanMatch(true, true, false, true), "pending authored same-prefab object stolen");
        });
        test("compound missing target stays pending and retries only unfinished element", () => {
            var progress = new ItemResultProgress(); int lifecycle = 0, changed = 0; bool available = false;
            Assert(progress.Begin() && !progress.Begin(), "reentrant apply allowed");
            bool complete = progress.TryApply(ItemResultSection.Identity, 0, () => { lifecycle++; return true; }, Fail);
            complete &= progress.TryApply(ItemResultSection.Changed, 0, () => { if (!available) return false; changed++; return true; }, Fail);
            progress.End(complete);
            Assert(!progress.Completed && lifecycle == 1 && changed == 0, "missing target falsely completed");
            available = true; Assert(progress.Begin(), "pending result could not retry");
            complete = progress.TryApply(ItemResultSection.Identity, 0, () => { lifecycle++; return true; }, Fail);
            complete &= progress.TryApply(ItemResultSection.Changed, 0, () => { changed++; return true; }, Fail);
            progress.End(complete);
            Assert(progress.Completed && lifecycle == 1 && changed == 1, "retry duplicated lifecycle or lost missing state");
        });
        test("compound partial fault retains actual progress in every section", () => {
            foreach (ItemResultSection section in Enum.GetValues(typeof(ItemResultSection)))
            {
                var progress = new ItemResultProgress(); int applied = 0, faults = 0, attempts = 0;
                Assert(progress.Begin(), "first apply rejected");
                bool complete = progress.TryApply(section, 0, () => { applied++; return true; }, Fail);
                complete &= progress.TryApply(section, 1, () => { attempts++; throw new InvalidOperationException("injected between elements"); }, error => faults++);
                progress.End(complete);
                Assert(!progress.Completed && applied == 1 && faults == 1, "partial failure discarded progress");
                Assert(progress.Begin(), "partial failure became permanent");
                complete = progress.TryApply(section, 0, () => { applied++; return true; }, Fail);
                complete &= progress.TryApply(section, 1, () => { attempts++; applied++; return true; }, Fail);
                progress.End(complete);
                Assert(progress.Completed && applied == 2 && attempts == 2 && faults == 1, "successful element reapplied");
            }
        });
        test("compound completed result never reapplies lifecycle or benefits", () => {
            var progress = new ItemResultProgress(); int effects = 0;
            Assert(progress.Begin(), "initial result rejected");
            bool complete = true;
            foreach (ItemResultSection section in Enum.GetValues(typeof(ItemResultSection)))
                complete &= progress.TryApply(section, 0, () => { effects++; return true; }, Fail);
            progress.End(complete);
            Assert(progress.Completed && !progress.Begin() && effects == Enum.GetValues(typeof(ItemResultSection)).Length, "completed result accepted again");
            var empty = new ItemResultProgress(); Assert(empty.Begin(), "empty result rejected"); empty.End(true);
            Assert(empty.Completed && !empty.Begin(), "empty result never completed");
        });
        test("host retained partial result is replayed without rerunning effects before client completion", () => {
            var ledger = new OperationLedger<object[]>(); var result = new object[] { new object(), new object() };
            int effects = 0;
            Action applyHost = () => { if (ledger.TryBegin(10, 41, result, out _)) effects++; };
            applyHost(); applyHost();
            Assert(ledger.TryGet(10, 41, out var previous) && ReferenceEquals(previous, result), "host repeated partial effects");
            Assert(ledger.TryGet(10, 41, out previous) && previous.Length == 2 && effects == 1, "partial subset lost");
            var progress = new ItemResultProgress(); int received = 0;
            Assert(progress.Begin(), "client refused retained result");
            bool complete = progress.TryApply(ItemResultSection.Consumed, 0, () => { received++; return true; }, Fail);
            complete &= progress.TryApply(ItemResultSection.CreatedState, 0, () => false, Fail); progress.End(complete);
            Assert(!progress.Completed && progress.Begin(), "missing client target completed");
            complete = progress.TryApply(ItemResultSection.Consumed, 0, () => { received++; return true; }, Fail);
            complete &= progress.TryApply(ItemResultSection.CreatedState, 0, () => true, Fail); progress.End(complete);
            Assert(progress.Completed && received == 1 && effects == 1, "replayed retained result duplicated effects");
        });
        test("item apply fault does not commit ordering and retry cannot restore stale metadata", () => {
            var gate = new ItemStateGate(); bool semantic, pose;
            Assert(gate.Receive(9, 100, 0, 0, 10, out semantic, out pose), "baseline"); gate.Begin(41);
            var attempt = gate.Copy(); Assert(attempt.Receive(10, 100, 10, 41, 10, out semantic, out pose), "result rejected");
            Assert(gate.Pending && gate.Version == 9, "uncommitted failed apply advanced metadata");
            attempt = gate.Copy(); Assert(attempt.Receive(10, 100, 10, 41, 10, out semantic, out pose), "retry rejected after fault"); gate.Commit(attempt);
            Assert(!gate.Pending && gate.HasState && gate.Version == 10, "successful retry not committed");
            Assert(!gate.Copy().Receive(9, 999, 10, 40, 10, out semantic, out pose), "stale result restored metadata");
        });
        test("snapshot save identity includes post-settle fish but not unrelated same-prefab objects", () => {
            var saved = new ItemSaveIdentity(); saved.Add(901, 12);
            Assert(saved.Contains(901, 12), "save-loaded runtime item lost exact identity");
            Assert(!saved.Contains(902, 12) && !saved.Contains(901, 13), "same-prefab or wrong-prefab item matched");
            saved.Clear(); Assert(!saved.Contains(901, 12), "snapshot identity survived session reset");
        });
        test("membership pending and partial insert fault cannot commit a result gate", () => {
            var membership = new ItemMembership<object>(); var item = new object();
            var gate = new ItemStateGate(); bool semantic, pose;
            gate.Receive(9, 100, 0, 0, 10, out semantic, out pose); gate.Begin(41);
            var accepted = gate.Copy(); accepted.Receive(10, 100, 10, 41, 10, out semantic, out pose);
            bool ready = false, listed = false, finished = false; int attempts = 0, faults = 0;
            Func<ItemApplyStatus> apply = () => membership.Apply(item, () => listed, () => ready, () => {
                attempts++; listed = true;
                if (!finished) throw new InvalidOperationException("fault after id/list insertion before visual state");
            }, error => faults++);
            Assert(gate.Apply(accepted, apply) == ItemApplyStatus.Pending && attempts == 0 && gate.Pending, "missing carrier committed");
            ready = true;
            Assert(gate.Apply(accepted, apply) == ItemApplyStatus.Fault && listed && gate.Pending && gate.Version == 9, "partial insert committed");
            finished = true;
            Assert(gate.Apply(accepted, apply) == ItemApplyStatus.Applied && !gate.Pending && gate.Version == 10 && attempts == 2 && faults == 1,
                "partial insert did not finish before commit");
            Assert(gate.Apply(accepted, apply) == ItemApplyStatus.Applied && attempts == 2, "completed insert repeated");
        });
        test("membership id without actual required list membership stays pending", () => {
            var membership = new ItemMembership<object>(); var item = new object(); int attempts = 0;
            bool listed = false;
            Assert(membership.Apply(item, () => listed, () => true, () => attempts++, Fail) == ItemApplyStatus.Pending,
                "silent no-op insert completed");
            Assert(membership.Apply(item, () => listed, () => true, () => { attempts++; listed = true; }, Fail) == ItemApplyStatus.Applied && attempts == 2,
                "no-op insert did not retry");
        });
        test("host cook and fuel readiness waits for addressed components targets and slots", () => {
            Assert(!ItemTargetReadiness.Binding(true, true, true, false, false), "missing stove ready");
            Assert(!ItemTargetReadiness.Binding(true, true, true, true, false), "missing cook slot or fuel trigger ready");
            Assert(!ItemTargetReadiness.Binding(true, false, false, false, false), "missing component ready");
            Assert(ItemTargetReadiness.Binding(true, true, false, false, false), "detached component must not wait for stove");
            Assert(ItemTargetReadiness.Binding(true, true, true, true, true), "loaded slot not ready");
        });
        test("disconnect drops only unstarted actor waits and retains started operation ledger", () => {
            var waiting = new Dictionary<ulong, object> { { ((ulong)10 << 32) | 41, new object() }, { ((ulong)11 << 32) | 41, new object() } };
            var ledger = new OperationLedger<object>(); var retained = new object();
            Assert(ledger.TryBegin(10, 42, retained, out _), "started result missing");
            ItemOperationWaiting.RemoveActor(waiting, 10);
            Assert(waiting.Count == 1 && waiting.ContainsKey(((ulong)11 << 32) | 41), "disconnect kept actor wait or dropped other guest");
            Assert(ledger.TryGet(10, 42, out var previous) && ReferenceEquals(previous, retained), "disconnect discarded started effects");
        });
        test("retained wire reply replaces in-progress marker without reopening an operation", () => {
            var ledger = new OperationLedger<byte[]>();
            Assert(ledger.TryBegin(10, 42, null, out _), "first request did not start");
            Assert(!ledger.TryBegin(10, 42, null, out var pending) && pending == null, "in-progress request reopened");
            var reply = new byte[] { 1, 4, 9 };
            ledger.Replace(10, 42, reply);
            Assert(!ledger.TryBegin(10, 42, null, out var retained) && ReferenceEquals(retained, reply), "exact reply lost");
            Assert(ledger.TryBegin(11, 42, null, out _), "other actor was treated as duplicate");
        });
        test("production T11 snapshot binding membership commit preflight and disconnect paths are wired", VerifyProductionPaths);
        test("production hatchet waits for authoritative consumption and rejects duplicate conversion sources", VerifyHatchetPath);
        test("crate mutations wait for item and crate bodies on both network paths", VerifyCrateReadiness);
        test("superseded crate request can acknowledge a newer host state to its original guest", VerifyCancelledCrateRequest);
        test("save recovery hooks the iterator and guards both join paths", VerifySaveRecovery);
        test("guest world promotion follows load verification and sealed crate setup rolls back on failure", VerifyStagedCommits);
        test("guest-only items bypass co-op hand physics and the host belt is excluded from prefab requirements", VerifyLocalPrefabPaths);
        test("production consumed cleanup retries past tombstone instead of falsely completing", VerifyConsumedCleanup);
        test("trade sale journal bounds stored authors and receipts while reading legacy entries", VerifyTradeSaleJournalBounds);
        test("production item sync reliability and cleanup paths are wired", VerifyItemSyncFixes);
        test("installed HarmonyX honors Priority.First prefixes and suppresses patched mod postfixes", VerifyHarmonyModCompatBehavior);
    }
    internal static string GameDirPath()
    {
        var metadata = (AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .First(value => ((AssemblyMetadataAttribute)value).Key == "GameDir");
        return metadata.Value;
    }

    internal static string PluginPath()
    {
        string candidate = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_PLUGIN");
        if (!string.IsNullOrEmpty(candidate)) return Path.GetFullPath(candidate);
        return Path.Combine(GameDirPath(), "BepInEx", "plugins", "SailwindCoop", "SailwindCoop.dll");
    }
    private static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
    private static bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(instruction =>
        instruction.Operand is MethodReference called && called.Name == name);
    private static IEnumerable<MethodDefinition> Methods(TypeDefinition type)
        => type.Methods.Concat(type.NestedTypes.SelectMany(Methods));
    private static void VerifyHatchetPath()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var types = plugin.MainModule.Types.ToDictionary(type => type.Name);
            var items = types["ItemSync"];
            var capture = types["ItemOperationCapture"];
            var patches = types["ItemOperationPatches"];
            var apply = Method(items, "ApplyOperation").Body.Instructions.ToList();
            int reject = apply.FindIndex(i => i.Operand is MethodReference call && call.Name == "FinishMissingTarget");
            int create = apply.FindIndex(i => i.Operand is MethodReference call && call.Name == "CreateOperationItem");
            Assert(Method(patches, "Apply").Body.Instructions.Any(i => Equals(i.Operand, "ChopItem")) &&
                Method(patches, "PreDestroy").ReturnType.Name == "Boolean" &&
                Method(capture, "Consume").Body.Instructions.Any(i =>
                    i.Operand is FieldReference field && field.Name == "DeferConsumption"), "guest destruction is not deferred at chop completion");
            Assert(reject >= 0 && create > reject && Calls(Method(items, "FinishMissingTarget"), "Replace"),
                "host can create products before rejecting an already consumed source");
            Assert(Calls(Method(items, "SendOperation"), "InverseTransformPoint") &&
                Calls(Method(types["ItemPatches"], "PrePickup"), "IsPendingChopOutput") &&
                Calls(Method(items, "DiscardOperationCreation"), "Unregister") &&
                Calls(Method(items, "DiscardOperationCreation"), "RemoveCachedLocalItem"),
                "firewood placement, pickup or cleanup lost its operation gate");
        }
    }
    private static void VerifyCrateReadiness()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var ready = Method(items, "CrateChangeReady");
            Assert(Calls(ready, "GetBody") && Calls(Method(items, "CrateBodyReady"), "GetBody") &&
                ready.Body.Instructions.Count(instruction => instruction.Operand is MethodReference called &&
                    called.Name == "CrateBodyReady") == 2, "item, target or source body guard missing");
            Assert(Calls(Method(items, "MembershipTargetsReady"), "CrateChangeReady") &&
                Methods(items).Any(method => method.HasBody && method.Name.Contains("TryApplyCrateMembership") &&
                    Calls(method, "CrateChangeReady")), "membership bypassed body readiness");
            Assert(Calls(Method(items, "Tick"), "RetryCrateRequests") &&
                Calls(Method(items, "RetryCrateRequests"), "TryApplyCrateMembership") &&
                Calls(Method(items, "RetryCrateRequests"), "SendCrateResult"), "host does not finish deferred requests");
            var body = Method(items, "ApplyOperation").Body.Instructions.ToList();
            int prepare = body.FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "PrepareCreatedCrateItems");
            int begin = body.FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "TryBegin");
            Assert(prepare >= 0 && prepare < begin && Calls(Method(items, "PrepareCreatedCrateItems"), "GetBody") &&
                Calls(Method(items, "FinishMissingTarget"), "DiscardStagedItems") &&
                Calls(Method(items, "ForgetWaitingOperations"), "DiscardStagedItems"),
                "new crate item is applied before readiness or leaks from abandoned operation");
        }
    }
    private static void VerifyCancelledCrateRequest()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            Assert(Calls(Method(items, "OnItemRequest"), "CancelCrateRequest") &&
                Calls(Method(items, "NotifyPickup"), "CancelCrateRequest") &&
                Calls(Method(items, "Tick"), "SendCancelledCrateResults") &&
                Calls(Method(items, "SendCancelledCrateResults"), "Send"), "cancelled request has no reply path");
        }
        var gate = new ItemStateGate();
        Assert(gate.Receive(4, 10, 0, 0, 10, out _, out _), "baseline missed");
        gate.Begin(41);
        Assert(!gate.Receive(5, 11, 12, 100, 10, out _, out _) && gate.Pending, "new action must await pending acknowledgement");
        Assert(gate.Receive(5, 12, 10, 41, 10, out _, out _) && !gate.Pending && gate.Version == 5,
            "cancel reply failed to carry the new state");
    }
    private static void VerifySaveRecovery()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var save = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SavePatches");
            var hooks = Method(save, "ApplyRecovery");
            Assert(Calls(hooks, "EnumeratorMoveNext") && Calls(hooks, "Patch") &&
                Calls(Method(save, "FinishSave"), "SetValue"), "save recovery did not hook the coroutine or reset busy");
            Assert(Calls(Method(save, "WriteWorld"), "WriteWorld"), "vanilla serialization bypasses staged save writing");
            var runtime = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            Assert(Methods(runtime).Any(method => method.HasBody && Calls(method, "ReadHostSaveBytes") &&
                Calls(method, "get_CurrentSlotSaveFailed")), "host can stream a failed save");
            Assert(Methods(runtime).Any(method => method.HasBody && method.DeclaringType.Name.Contains("CompleteOwnSave") &&
                Calls(method, "get_CurrentSlotSaveFailed")), "save-and-join accepts a failed save");
        }
    }

    private static void VerifyStagedCommits()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var save = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SavePatches");
            var transfer = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SaveTransferSync");
            var load = transfer.NestedTypes.Single(type => type.Name.StartsWith("<LoadRoutine>", StringComparison.Ordinal));
            var moveNext = Method(load, "MoveNext");
            var apply = Method(transfer, "ApplyHostSave");
            Assert(Calls(Method(save, "WorldReadPath"), "GetStagedLoadPath") &&
                Calls(Method(save, "PreSaveGame"), "get_ProtectLocalSlot") &&
                !Calls(apply, "Commit") &&
                Calls(apply, "ClampSaveSlot") &&
                Calls(apply, "IsDedicatedCoopSlot") &&
                Calls(moveNext, "ButtonClick") &&
                Calls(moveNext, "Invoke") &&
                CalledBefore(moveNext, "ValidateLoadedWorld", "Commit") &&
                Methods(load).Any(method => method.HasBody && Calls(method, "RemoveStagedWorld")),
                "guest slot can be committed before verification, bypass dedicated slot guards, or escape an unverified world");

            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var prepare = Method(items, "PrepareSealedCrate");
            var commit = Method(items, "CommitSealedCrate");
            var destroy = Method(items, "DestroySealingInput");
            Assert(CalledBefore(prepare, "ApplyCreatedOperationState", "RegisterOperationItem") &&
                CalledBefore(prepare, "RegisterOperationItem", "BuildState") &&
                Calls(prepare, "Unregister") && Calls(prepare, "Destroy") &&
                prepare.Body.ExceptionHandlers.Any(handler => handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Catch) &&
                CalledBefore(Method(items, "ApplyOperation"), "CommitSealedCrate", "DestroyItem") &&
                CalledBefore(commit, "PrepareSealedCrate", "BuildState"),
                "seal setup can publish an unprepared crate or spend its inputs before setup succeeds");
            var instructions = commit.Body.Instructions.ToList();
            int cleanup = instructions.FindLastIndex(ins => ins.Operand is MethodReference called && called.Name == "DestroySealingInput");
            int tombstone = instructions.FindIndex(ins => ins.Operand is FieldReference field && field.Name == "_tombstones");
            int publish = instructions.FindLastIndex(ins => ins.Operand is MethodReference called && called.Name == "Add");
            Assert(tombstone >= 0 && tombstone < cleanup && cleanup < publish &&
                destroy.Body.ExceptionHandlers.Any(handler => handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Catch) &&
                CalledBefore(destroy, "DestroyItem", "Unregister") && Calls(destroy, "Destroy"),
                "seal cleanup can interrupt the conversion before all inputs are consumed");
        }
    }

    private static void VerifyLocalPrefabPaths()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            foreach (string method in new[] { "NotifyPickup", "StreamLocalPose", "NotifyItemStateChanged" })
                Assert(CalledBefore(Method(items, method), "IsGuestOnlyPrefab", "SetPuppet"),
                    method + " puppets a guest-only item");
            Assert(CalledBefore(Method(items, "OnLocalInventory"), "IsGuestOnlyPrefab", "PrepareLocalWithdrawPickup"),
                "belt withdrawal changes the physics of a guest-only item");
            Assert(CalledBefore(Method(items, "NotifyDrop"), "IsGuestOnlyPrefab", "ClaimItemToBelt"),
                "drop changes ownership of a guest-only item");

            var registry = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SharedPrefabRegistry");
            Assert(CalledBefore(Method(registry, "WorldItemProblem"), "IsPersonalBelt", "ContainsKey"),
                "prefab requirements are checked before excluding the host belt");

            var receiver = Method(registry, "ItemProblem");
            foreach (string name in new[] { "WorldItemProblem", "LiveItemProblem" })
                Assert(Method(registry, name).Body.Instructions.Any(instruction => instruction.Operand is MethodReference called &&
                    called.DeclaringType.FullName == registry.FullName && called.Name == receiver.Name),
                    name + " does not use the same Classic item comparison");
            Assert(CalledBefore(receiver, "Identify", "MatchesOtherMeshNames") &&
                CalledBefore(receiver, "MatchesOtherMeshNames", "Owns172ToolsPrefab") &&
                Calls(Method(registry, "Capture"), "Identify") && !Calls(Method(registry, "Capture"), receiver.Name),
                "the alias changes host wire capture or skips verified local registration");
            Assert(CalledBefore(Method(items, "CanReceiveSharedPrefab"), "IsCandidateSlot", "TryGetValue") &&
                CalledBefore(Method(items, "CanReceiveSharedPrefab"), "TryGetValue", "LiveItemProblem") &&
                CalledBefore(Method(items, "SetHostPrefabCatalog"), "IsCandidateSlot", "Add"),
                "live item introductions can bypass the exact alias recheck by prefab reference");

            var fishing = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.BetterFishingCompat");
            var ownership = Method(fishing, "Owns172ToolsPrefab");
            Assert(CalledBefore(ownership, "get_ModuleVersionId", "GetProperty") &&
                CalledBefore(ownership, "GetValue", "HasStockToolsShape") &&
                CalledBefore(ownership, "HasStockToolsShape", "HasStockToolsPackage") &&
                Calls(Method(fishing, "HasStockToolsPackage"), "MatchesStockFile"),
                "the alias is not bounded by the pinned plugin, live registered prefab, and stock tools package");
        }
    }

    private static bool CalledBefore(MethodDefinition method, string first, string second)
    {
        var calls = method.Body.Instructions.Select(instruction => instruction.Operand as MethodReference).ToList();
        int firstIndex = calls.FindIndex(called => called?.Name == first);
        return firstIndex >= 0 && calls.FindIndex(called => called?.Name == second) > firstIndex;
    }
    private static void VerifyProductionPaths()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var components = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemComponents");
            var gate = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemStateGate");
            var save = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SaveTransferSync");
            var resolve = Method(items, "ResolveClient");
            Assert(resolve.Body.Instructions.Any(instruction => instruction.Operand is MethodReference called &&
                called.DeclaringType.Name == "ItemSaveIdentity" && called.Name == "Contains") &&
                Calls(resolve, "SaveLoaded") && !Calls(resolve, "FindUnclaimedMatch"), "snapshot correlation not used by resolver");
            Assert(Method(components, "SaveLoaded").Body.Instructions.Any(instruction => Equals(instruction.Operand, "loaded")), "resolver accepts objects without proof of save load");
            var transfer = Method(save, "ApplyHostSave").Body.Instructions.Select(instruction => instruction.Operand as MethodReference).Where(value => value != null).ToList();
            Assert(transfer.FindIndex(value => value.Name == "SetSaveBaseline") >= 0 &&
                transfer.FindIndex(value => value.Name == "SetSaveBaseline") < transfer.FindIndex(value => value.Name == "MergeInto"), "snapshot captured after personal belt injection");
            Assert(Calls(Method(items, "TryApplyItemState"), "Apply") && Calls(Method(gate, "Apply"), "Commit"), "production state bypasses success commit helper");
            var callbacks = Methods(items).Where(method => method.HasBody && Calls(method, "TryApplyCrateMembership") && Calls(method, "TryApplyCargoMembership")).ToArray();
            Assert(callbacks.Any(method => method.Name.Contains("TryApplyItemState")), "state does not propagate both membership results");
            foreach (string name in new[] { "TryApplyCrateMembership", "TryApplyCargoMembership" })
                Assert(Calls(Method(items, name), "Apply"), name + " bypasses fault-aware membership helper");
            Assert(Methods(items).Any(method => method.HasBody && Calls(method, "CrateListsMatch")) &&
                Methods(items).Any(method => method.HasBody && Calls(method, "CargoListsMatch")), "membership completion ignores stale list membership");
            var host = Method(items, "ApplyOperation").Body.Instructions;
            int begin = host.ToList().FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "TryBegin");
            foreach (string name in new[] { "BindingsReady", "MembershipTargetsReady", "CreationMembershipTargetsReady" })
                Assert(host.ToList().FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == name) is int at && at >= 0 && at < begin,
                    name + " checked after effects ledger started");
            Assert(Calls(Method(items, "ClearRemoteActor"), "ForgetWaitingOperations") && Calls(Method(items, "ForgetWaitingOperations"), "RemoveActor") &&
                !Calls(Method(items, "ClearRemoteActor"), "ClearOperations"), "disconnect wait cleanup missing or erases ledger");
        }
    }
    private static void VerifyConsumedCleanup()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var despawn = Method(items, "OnDespawnObject");
            Assert(!despawn.Body.Instructions.Any(instruction => instruction.Operand is MethodReference called && called.Name == "Contains"),
                "tombstone became an early-return guard for cleanup");
            // The cleanup body is shared with the manifest-end prune, so it lives in DestroyClientEntry.
            Assert(Calls(despawn, "DestroyClientEntry"), "despawn no longer runs the cleanup");
            var destroy = Method(items, "DestroyClientEntry");
            int cleanup = destroy.Body.Instructions.ToList().FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "RemoveBindings");
            Assert(cleanup >= 0 && destroy.Body.Instructions.Skip(cleanup + 1).Any(instruction => instruction.Operand is MethodReference called && called.Name == "Destroy"),
                "cleanup is missing or no longer precedes destroy");
            Assert(Methods(items).Any(method => method.HasBody && method.Name.Contains("ApplyOperationResult") && Calls(method, "OnDespawnObject")),
                "compound consumed path does not invoke cleanup");
        }
        var progress = new ItemResultProgress(); var tombstones = new HashSet<int>(); int attempts = 0, faults = 0;
        Func<bool> consumed = () => { tombstones.Add(901); attempts++; if (attempts == 1) throw new InvalidOperationException("RemoveBindings fault"); return true; };
        Assert(progress.Begin(), "first cleanup refused");
        bool complete = progress.TryApply(ItemResultSection.Consumed, 0, consumed, error => faults++); progress.End(complete);
        Assert(!progress.Completed && faults == 1 && tombstones.Contains(901) && progress.Begin(), "faulting cleanup falsely completed");
        complete = progress.TryApply(ItemResultSection.Consumed, 0, consumed, Fail); progress.End(complete);
        Assert(progress.Completed && attempts == 2, "tombstoned consumed cleanup not retried");
    }
    private static void VerifyTradeSaleJournalBounds()
    {
        var data = new Dictionary<string, string>();
        var world = Guid.NewGuid();
        var legacyAuthor = Guid.NewGuid();
        var legacyReceipt = Guid.NewGuid();
        data["SailwindCoop.TradeSale." + world.ToString("N") + ".author." + legacyAuthor.ToString("N")] = "42";
        data["SailwindCoop.TradeSale." + world.ToString("N") + ".receipt." + legacyReceipt.ToString("N")] = "1";
        Assert(TradeSaleJournal.FindAuthor(data, world, legacyAuthor) == 42, "legacy author format unreadable");
        Assert(TradeSaleJournal.IsComplete(data, world, legacyReceipt), "legacy receipt format unreadable");

        var authors = new List<Guid>();
        for (int i = 1; i <= TradeSaleJournal.MaxAuthorsPerWorld + 20; i++)
        {
            var id = Guid.NewGuid();
            authors.Add(id);
            TradeSaleJournal.RecordAuthor(data, world, id, i);
        }
        int authorCount = data.Keys.Count(k => k.Contains(".author."));
        Assert(authorCount == TradeSaleJournal.MaxAuthorsPerWorld, "author count unbounded: " + authorCount);
        Assert(TradeSaleJournal.FindAuthor(data, world, legacyAuthor) == 0, "legacy oldest author was not pruned");
        Assert(TradeSaleJournal.FindAuthor(data, world, authors[0]) == 0, "oldest recorded author was not pruned");
        Assert(TradeSaleJournal.FindAuthor(data, world, authors[authors.Count - 1]) == authors.Count, "newest author lost");

        var receipts = new List<Guid>();
        for (int i = 1; i <= TradeSaleJournal.MaxReceiptsPerWorld + 20; i++)
        {
            var id = Guid.NewGuid();
            receipts.Add(id);
            TradeSaleJournal.Complete(data, world, id);
        }
        int receiptCount = data.Keys.Count(k => k.Contains(".receipt."));
        Assert(receiptCount == TradeSaleJournal.MaxReceiptsPerWorld, "receipt count unbounded: " + receiptCount);
        Assert(!TradeSaleJournal.IsComplete(data, world, legacyReceipt), "legacy oldest receipt was not pruned");
        Assert(!TradeSaleJournal.IsComplete(data, world, receipts[0]), "oldest recorded receipt was not pruned");
        Assert(TradeSaleJournal.IsComplete(data, world, receipts[receipts.Count - 1]), "newest receipt lost");
    }

    private static void VerifyItemSyncFixes()
    {
        var resolver = new DefaultAssemblyResolver();
        string gameDir = GameDirPath();
        resolver.AddSearchDirectory(Path.Combine(gameDir, "BepInEx", "core"));
        resolver.AddSearchDirectory(Path.Combine(gameDir, "Sailwind_Data", "Managed"));
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath(), new ReaderParameters { AssemblyResolver = resolver }))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var patches = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemPatches");

            var localBoat = Method(items, "LocalPlayerBoat");
            Assert(!Calls(localBoat, "FindObjectOfType"), "LocalPlayerBoat still calls FindObjectOfType");
            Assert(Calls(localBoat, "get_LocalBoat") && Calls(localBoat, "ResolveLocalBoatNow"),
                "LocalPlayerBoat does not use PlayerSync LocalBoat/ResolveLocalBoatNow");

            var clear = Method(items, "Clear");
            Assert(Calls(clear, "RestoreTeardownItem") && !Calls(clear, "ReleaseRemoteActorItem"),
                "Clear must use RestoreTeardownItem instead of remote-actor release");
            var teardown = Method(items, "RestoreTeardownItem");
            Assert(Calls(teardown, "set_detectCollisions") && Calls(teardown, "RestoreHiddenVisualsOnly"),
                "RestoreTeardownItem must restore detectCollisions and hidden visuals safely");
            var clearRemote = Method(items, "ClearRemoteActor");
            Assert(Calls(clearRemote, "CancelPendingDynamic") && Calls(clearRemote, "ReleaseRemoteActorItem"),
                "ClearRemoteActor must cancel pending dynamic and use ReleaseRemoteActorItem");

            var pendingDynamic = Method(items, "ProcessPendingDynamic");
            Assert(Calls(pendingDynamic, "CanEnterPendingDynamic"),
                "ProcessPendingDynamic missing re-entry guard");

            var tickOps = Method(items, "TickOperations");
            Assert(Calls(tickOps, "FinishMissingTarget") && Calls(tickOps, "get_timeScale"),
                "TickOperations must gate waiting-operation expiration on unpaused time");

            var notifyDrop = Method(items, "NotifyDrop");
            Assert(Calls(notifyDrop, "PreparePendingBeforeBindDrop"),
                "NotifyDrop missing before-bind F-place preparation");

            var warehouseSell = Method(patches, "PreWarehouseSellGood");
            Assert(warehouseSell.Body.Instructions.Any(ins => ins.Operand is MethodReference m &&
                m.Name == "NotifySold" && m.Parameters.Count == 4),
                "PreWarehouseSellGood must pass ShipItem to NotifySold");

            var simPatches = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSimulationPatches");
            var irbStart = Method(patches, "PostItemRigidbodyStart");
            Assert(Calls(irbStart, "OnItemRigidbodyStart"), "PostItemRigidbodyStart must delegate to OnItemRigidbodyStart");
            var onFishCatch = Method(items, "OnFishCatch");
            Assert(Calls(onFishCatch, "DisableTemplateMeshCollider") &&
                   Calls(onFishCatch, "EnterRemoteHeldVisual") &&
                   Calls(onFishCatch, "EnsureBoatParentState"),
                "OnFishCatch must disable template MeshCollider and author held/boat state immediately");
            Assert(Calls(Method(items, "SpawnClientItem"), "DisableTemplateMeshCollider"),
                "SpawnClientItem must disable template concave MeshCollider");
            var createOp = Method(items, "CreateOperationItem");
            Assert(Calls(createOp, "DisableTemplateMeshCollider") && Calls(createOp, "EnsureBoatParentState"),
                "CreateOperationItem must disable template MeshCollider and parent boat-frame items");
            var components = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemComponents");
            Assert(Calls(Method(components, "PlaceFuel"), "SetRootCollider"),
                "PlaceFuel must toggle all root colliders via ItemSync.SetRootCollider");
            Assert(Methods(simPatches).Any(m => m.Name == "PreBoatMassUpdateMass") &&
                   Methods(simPatches).Any(m => m.Name == "FinalBoatMassUpdateMass"),
                "ItemSimulationPatches must guard BoatMass.UpdateMass");

            var bfCompat = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.BetterFishingCompat");
            var bfInit = Method(bfCompat, "Init");
            Assert(Calls(bfInit, "TryInstall") && Calls(bfInit, "TryInstallLureSwapPatch") &&
                   Calls(bfInit, "TryInstallLineTensionGuard"),
                "BetterFishingCompat.Init must wire shop shared-mesh fix, client lure swap sync, and line tension guard");
            Assert(Calls(Method(bfCompat, "PreFishingLineTension"), "SuppressInstrumentSimulation"),
                "BetterFishingCompat.PreFishingLineTension must route through SuppressInstrumentSimulation");
            Assert(Methods(bfCompat).Any(m => m.Name == "MoveNext" && Calls(m, "NotifyConsume") && Calls(m, "NotifyClientAuthored")),
                "BetterFishingCompat.ClientSwapLures must notify consume and author swapped lure");
            Assert(Calls(Method(items, "NotifyConsume"), "MarkSoldBeforeBind"),
                "ItemSync.NotifyConsume must mark pending client-authored items before checking host ids");

            string bfDll = Path.Combine(gameDir, "BepInEx", "plugins", "BetterFishing", "BetterFishing.dll");
            if (File.Exists(bfDll))
            {
                using (var bfAsm = AssemblyDefinition.ReadAssembly(bfDll))
                {
                    var bfRodType = bfAsm.MainModule.GetType("BetterFishing.FishingPatches/FishingRodFishPatches");
                    var tension = bfRodType?.Methods.FirstOrDefault(m => m.Name == "FishingLineTension" && m.IsStatic);
                    Assert(tension != null && tension.ReturnType.Name == "Boolean" && tension.Parameters.Count >= 3 &&
                           tension.Parameters[0].ParameterType.Name == "FishingRodFish" &&
                           tension.Parameters[2].ParameterType.Name == "ShipItemFishingRod",
                        "BetterFishing FishingLineTension signature mismatch");
                }
            }

            Func<MethodDefinition, int, bool> hasHarmonyPriority = (method, expectedPrio) =>
                method.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPriority" &&
                    a.ConstructorArguments.Count > 0 && a.ConstructorArguments[0].Value is int v && v == expectedPrio);
            Assert(hasHarmonyPriority(Method(patches, "PreRodItemClick"), HarmonyLib.Priority.First) &&
                   hasHarmonyPriority(Method(patches, "PostRodItemClick"), HarmonyLib.Priority.Last) &&
                   hasHarmonyPriority(Method(patches, "PostDetachHook"), HarmonyLib.Priority.Last),
                "ItemPatches rod hook callbacks must bracket with Priority.First / Priority.Last so BetterFishing.AttachHookType cannot mask health 0->1");

            var instPatches = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.InstrumentPosePatches");
            var preFishPatch = Methods(instPatches).Single(m => m.Body != null &&
                m.Body.Instructions.Any(i => i.Operand is string s && s == "PreFish"));
            var preFishOps = preFishPatch.Body.Instructions.ToList();
            int preFishStr = preFishOps.FindIndex(i => i.Operand is string s && s == "PreFish");
            Assert(preFishStr >= 0 && preFishStr + 1 < preFishOps.Count &&
                   preFishOps[preFishStr + 1].Operand is int prio && prio == HarmonyLib.Priority.First,
                "InstrumentPosePatches must register PreFish with Priority.First so it runs before BetterFishing.FishingLineTension");

            // BoatDamagePatches: Priority.First prefixes + Priority.Last postfixes (e.g. NANDTweaks bailingTweaks).
            var dmgPatches = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.BoatDamagePatches");
            var dmgTryPatch = Method(dmgPatches, "TryPatch");
            var dmgOps = dmgTryPatch.Body.Instructions;
            bool dmgHasFirst = false, dmgHasLast = false;
            for (int i = 0; i + 1 < dmgOps.Count; i++)
            {
                if (TryReadIntConst(dmgOps[i], out int val) &&
                    dmgOps[i + 1].Operand is FieldReference f && f.Name == "priority")
                {
                    if (val == HarmonyLib.Priority.First) dmgHasFirst = true;
                    if (val == HarmonyLib.Priority.Last) dmgHasLast = true;
                }
            }
            Assert(dmgHasFirst && dmgHasLast,
                "BoatDamagePatches.TryPatch must set Priority.First on prefixes and Priority.Last on postfixes");

            // ItemSimulationPatches: Priority.First prefixes + Priority.Last postfixes/finalizers.
            Func<string, int, bool> simCallbackPriority = (name, expectedPrio) => Methods(simPatches).Any(m =>
            {
                if (m.Body == null) return false;
                var ops = m.Body.Instructions;
                for (int i = 0; i + 1 < ops.Count; i++)
                    if (ops[i].Operand is string s && s == name && TryReadIntConst(ops[i + 1], out int p) && p == expectedPrio)
                        return true;
                return false;
            });
            Assert(simCallbackPriority("PreWorld", HarmonyLib.Priority.First) &&
                   simCallbackPriority("PreSimulation", HarmonyLib.Priority.First) &&
                   simCallbackPriority("PostSimulation", HarmonyLib.Priority.Last) &&
                   simCallbackPriority("PreBoatMembership", HarmonyLib.Priority.First) &&
                   simCallbackPriority("PreBoatMassUpdateMass", HarmonyLib.Priority.First) &&
                   simCallbackPriority("FinalBoatMassUpdateMass", HarmonyLib.Priority.Last),
                "ItemSimulationPatches must bracket simulation prefixes with Priority.First and postfixes/finalizers with Priority.Last");

            // HooksHangMoreCompat: client postfix guards for hooked rods and hanging food drying.
            var hhmCompat = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.HooksHangMoreCompat");
            var hhmInit = Method(hhmCompat, "Init");
            var hhmApply = Method(hhmCompat, "ApplyPatches");
            Assert(Calls(hhmInit, "ResolveHookedRodPostfix") && Calls(hhmInit, "ResolveHookedFoodDry"),
                "HooksHangMoreCompat.Init must resolve hooked-rod and hanging-food postfix targets");
            Assert(Calls(hhmApply, "ApplyClientSimulationGuards"),
                "HooksHangMoreCompat.ApplyPatches must install client simulation guards");
            Assert(Calls(Method(hhmCompat, "PreHookedRodFishUpdate"), "SuppressInstrumentSimulation") &&
                   Calls(Method(hhmCompat, "PreHookedFoodDry"), "IsRemoteSimulationItem"),
                "HooksHangMoreCompat guard prefixes must route through SuppressInstrumentSimulation and IsRemoteSimulationItem");

            // PowerfulOarCompat: reverse rowing in CaptureOarStroke + Bone Island BFO 5000 authoring + SoftDependency.
            var poCompat = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.PowerfulOarCompat");
            var poInit = Method(poCompat, "Init");
            Assert(Calls(poInit, "TryBindReverseRow") && Calls(poInit, "TryPatchBoneIslandBfo"),
                "PowerfulOarCompat.Init must wire reverse-row binding and Bone Island BFO authoring");
            Assert(Calls(Method(poCompat, "PostBfoUpdate"), "NotifyClientAuthored"),
                "PowerfulOarCompat.PostBfoUpdate must call ItemSync.NotifyClientAuthored");
            Assert(Calls(Method(items, "CaptureOarStroke"), "IsReverseRowHeld"),
                "ItemSync.CaptureOarStroke must query PowerfulOarCompat.IsReverseRowHeld");
            Assert(Calls(Method(items, "SpawnClientItem"), "OnSharedItemSpawned") &&
                   Calls(Method(items, "OnFishCatch"), "OnSharedItemSpawned"),
                "ItemSync must notify PowerfulOarCompat.OnSharedItemSpawned on both client spawn and host author");
            var pluginType = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Plugin");
            Assert(pluginType.CustomAttributes.Any(a => a.AttributeType.Name == "BepInDependency" &&
                a.ConstructorArguments.Count > 0 && a.ConstructorArguments[0].Value as string == "DogEggz.PowerfulOar"),
                "Plugin must declare SoftDependency on DogEggz.PowerfulOar");
            var coopBeh = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            Assert(Methods(coopBeh).Any(m => m.Body != null && Calls(m, "Init") &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "SailwindCoop.Sync.PowerfulOarCompat" && mr.Name == "Init")),
                "CoopBehaviour must initialize PowerfulOarCompat");

            // If HooksHangMore.dll is installed locally, verify our reflected target signatures match it.
            string hhmDll = Path.Combine(gameDir, "BepInEx", "plugins", "HooksHangMore", "HooksHangMore.dll");
            if (File.Exists(hhmDll))
            {
                using (var hhmAsm = AssemblyDefinition.ReadAssembly(hhmDll))
                {
                    var rodType = hhmAsm.MainModule.GetType("HooksHangMore.AttachableFishingRodPatches/FishingRodFishPatches");
                    var rodPost = rodType?.Methods.FirstOrDefault(m => m.Name == "Postfix" && m.IsStatic);
                    Assert(rodPost != null && rodPost.Parameters.Count >= 2 &&
                           rodPost.Parameters[0].ParameterType.Name == "FishingRodFish" &&
                           rodPost.Parameters[1].ParameterType.Name == "ShipItemFishingRod",
                        "HooksHangMore hooked-rod Postfix signature mismatch");

                    var foodType = hhmAsm.MainModule.GetType("HooksHangMore.HangableFoodPatches/FoodStatePatches");
                    var foodDry = foodType?.Methods.FirstOrDefault(m => m.Name == "HangDry" && m.IsStatic && m.Parameters.Count == 2);
                    Assert(foodDry != null &&
                           foodDry.Parameters[0].ParameterType.Name == "FoodState" &&
                           foodDry.Parameters[1].ParameterType.Name == "ShipItemFood",
                        "HooksHangMore HangDry signature mismatch");
                }
            }
        }
    }

    private sealed class HarmonyCompatTarget
    {
        public int VanillaRuns;
        public int ModPrefixRuns;
        public int ModPostfixRuns;
        public float FishTimer = 1f;
        public bool SkipVanillaInModPrefix;
        public bool SuppressModPostfix;
        public bool ObservedPreBeforeMod;
        public int ObservedPostRuns;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void Bail() => VanillaRuns++;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void TickFish() => VanillaRuns++;
    }

    private static bool _hcPreRan;

    private static void HcCoopPre(HarmonyCompatTarget __instance, out int __state)
    {
        _hcPreRan = true;
        __state = 42;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool HcModPre(HarmonyCompatTarget __instance)
    {
        __instance.ObservedPreBeforeMod = _hcPreRan;
        __instance.ModPrefixRuns++;
        return !__instance.SkipVanillaInModPrefix;
    }

    private static void HcCoopPost(HarmonyCompatTarget __instance, int __state)
    {
        if (__state == 42) __instance.ObservedPostRuns++;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void HcModPostfix(HarmonyCompatTarget __instance, ref float ___FishTimer)
    {
        __instance.ModPostfixRuns++;
        ___FishTimer -= 0.5f;
    }

    private static bool HcSuppressModPostfix(HarmonyCompatTarget __0)
    {
        return __0 == null || !__0.SuppressModPostfix;
    }

    private static void VerifyHarmonyModCompatBehavior()
    {
        var harmony = new HarmonyLib.Harmony("com.sailwind.coop.smoke.modcompat");
        try
        {
            var bail = typeof(HarmonyCompatTarget).GetMethod(nameof(HarmonyCompatTarget.Bail));
            var modPre = typeof(ItemReliabilityTests).GetMethod(nameof(HcModPre), BindingFlags.Static | BindingFlags.NonPublic);
            var coopPre = typeof(ItemReliabilityTests).GetMethod(nameof(HcCoopPre), BindingFlags.Static | BindingFlags.NonPublic);
            var coopPost = typeof(ItemReliabilityTests).GetMethod(nameof(HcCoopPost), BindingFlags.Static | BindingFlags.NonPublic);
            // Simulate third-party mod patching first (SoftDependency order) at Priority.Normal.
            harmony.Patch(bail, prefix: new HarmonyLib.HarmonyMethod(modPre));
            harmony.Patch(bail,
                prefix: new HarmonyLib.HarmonyMethod(coopPre) { priority = HarmonyLib.Priority.First },
                postfix: new HarmonyLib.HarmonyMethod(coopPost) { priority = HarmonyLib.Priority.Last });

            var bailTarget = new HarmonyCompatTarget { SkipVanillaInModPrefix = true };
            _hcPreRan = false;
            bailTarget.Bail();
            Assert(bailTarget.ObservedPreBeforeMod && bailTarget.ModPrefixRuns == 1 &&
                   bailTarget.VanillaRuns == 0 && bailTarget.ObservedPostRuns == 1,
                "Priority.First prefix must run before a SoftDependency mod prefix that returns false so Priority.Last postfix gets valid state");

            var tickFish = typeof(HarmonyCompatTarget).GetMethod(nameof(HarmonyCompatTarget.TickFish));
            var modPost = typeof(ItemReliabilityTests).GetMethod(nameof(HcModPostfix), BindingFlags.Static | BindingFlags.NonPublic);
            var suppressPre = typeof(ItemReliabilityTests).GetMethod(nameof(HcSuppressModPostfix), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(tickFish, postfix: new HarmonyLib.HarmonyMethod(modPost));
            harmony.Patch(modPost, prefix: new HarmonyLib.HarmonyMethod(suppressPre));

            var fishTarget = new HarmonyCompatTarget { SuppressModPostfix = true };
            fishTarget.TickFish();
            Assert(fishTarget.VanillaRuns == 1 && fishTarget.ModPostfixRuns == 0 && fishTarget.FishTimer.Equals(1f),
                "Patched third-party HarmonyPostfix must be skipped when our guard prefix returns false");

            fishTarget.SuppressModPostfix = false;
            fishTarget.TickFish();
            Assert(fishTarget.VanillaRuns == 2 && fishTarget.ModPostfixRuns == 1 && fishTarget.FishTimer.Equals(0.5f),
                "Patched third-party HarmonyPostfix must still run normally when our guard prefix returns true");

            // Also verify direct guard prefix on a third-party HarmonyPrefix (e.g. BetterFishing.FishingLineTension):
            // HarmonyX still calls Priority.Normal prefixes even after a Priority.First prefix vetoes the original,
            // so patching the third-party prefix directly suppresses its body cleanly.
            var suppressModPre = typeof(ItemReliabilityTests).GetMethod(nameof(HcSuppressModPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(modPre, prefix: new HarmonyLib.HarmonyMethod(suppressModPre));
            var blockedBail = new HarmonyCompatTarget { SkipVanillaInModPrefix = true, SuppressModPostfix = true };
            _hcPreRan = false;
            blockedBail.Bail();
            Assert(blockedBail.ModPrefixRuns == 0 && blockedBail.VanillaRuns == 0,
                "Direct guard prefix on a third-party HarmonyPrefix must suppress its body and keep the original skipped");
        }
        finally
        {
            harmony.UnpatchSelf();
        }
    }

    private static bool HcSuppressModPrefix(HarmonyCompatTarget __0, ref bool __result)
    {
        if (__0 != null && __0.SuppressModPostfix)
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static bool TryReadIntConst(Mono.Cecil.Cil.Instruction ins, out int value)
    {
        switch (ins.OpCode.Code)
        {
            case Mono.Cecil.Cil.Code.Ldc_I4: value = (int)ins.Operand; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_S: value = (sbyte)ins.Operand; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_M1: value = -1; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_0: value = 0; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_1: value = 1; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_2: value = 2; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_3: value = 3; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_4: value = 4; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_5: value = 5; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_6: value = 6; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_7: value = 7; return true;
            case Mono.Cecil.Cil.Code.Ldc_I4_8: value = 8; return true;
            default: value = 0; return false;
        }
    }

    private static void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
    private static void Fail(Exception error) { throw new Exception("unexpected apply fault", error); }
}
