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
        PendingDropContactTests.Run(test);
        LeaderPromotionPhysicsTests.Run(test);
        RecoveryHandReleaseTests.Run(test);
        VanillaBerthResetTests.Run(test);
        OrphanHandWatchdogTests.Run(test);
        VerifyDepartedRemoteHandParking(test);
        test("legacy candle receipt waits for the paper lantern projection before advancing its gate", () => {
            using var asm = AssemblyDefinition.ReadAssembly(PluginPath());
            var itemSync = asm.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var code = itemSync.Methods.Single(m => m.Name == "ApplyLegacyRefuelAfterImage").Body.Instructions.ToList();
            int apply = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "ApplyState");
            int pending = code.FindIndex(apply + 1, i => i.Operand is MethodReference m && m.Name == "HasPendingProjection");
            int commit = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "Commit");
            Assert(apply >= 0 && pending > apply && commit > pending + 3 &&
                code[pending + 1].OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
                code[pending + 2].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_0 &&
                code[pending + 3].OpCode.Code == Mono.Cecil.Cil.Code.Ret,
                "queued native projection must return incomplete before the revision is committed");
            Assert(code.Take(apply).Count(i => i.Operand is MethodReference m && m.Name == "HasPendingProjection") == 1,
                "a newer revision must not allow candle retirement while its native projection is still pending");
        });
        test("ordinary cargo keeps the sender pending until a delayed cart can load", () => {
            var order = new ItemRequestOrder();
            var ack = new ItemStateGate();
            ack.Begin(51);
            var membership = new ItemMembership<object>();
            var cargo = new object();
            bool carrierReady = false, inCart = false;
            int nativeCalls = 0;
            ItemApplyStatus Apply() => membership.Apply(cargo, () => inCart, () => carrierReady,
                () => { nativeCalls++; inCart = true; }, _ => throw new Exception("unexpected native fault"));
            Assert(order.Accept(7, 51, false) && !order.Accept(7, 51, false), "duplicate request restarted pending cargo");
            var status = Apply();
            Assert(status == ItemApplyStatus.Pending && nativeCalls == 0 &&
                ItemCargoMembershipPolicy.Decide(true, false, status) == CargoMembershipRetryDecision.Retry &&
                ack.Pending, "a missing cart must not apply or acknowledge the placement");
            Assert(!ack.Receive(2, 20, 7, 50, 7, out _, out _), "old host state must not acknowledge pending cargo");
            carrierReady = true;
            status = Apply();
            Assert(ItemCargoMembershipPolicy.Decide(true, false, status) == CargoMembershipRetryDecision.Confirm &&
                inCart && nativeCalls == 1 && ack.Receive(3, 21, 7, 51, 7, out _, out _) && !ack.Pending,
                "cart readiness completes the original item and acknowledgement");
            Assert(Apply() == ItemApplyStatus.Applied && nativeCalls == 1, "same state cannot load the item twice");
        });
        test("only a correlated refused cart withdrawal releases the same local hand", () => {
            bool TryRelease(uint expected, uint pending, uint request, uint actor, uint holder, int port, bool exact)
                => ItemCargoMembershipPolicy.IsRejectedWithdrawal(expected, pending, request, actor, 7, holder, port, -1, 0, exact);
            Assert(TryRelease(30, 30, 30, 7, 0, 4, true), "authoritative return to cart cannot leave the item held");
            Assert(!TryRelease(30, 30, 30, 7, 7, -1, true) && !TryRelease(30, 30, 30, 7, 0, 4, false) &&
                !TryRelease(30, 31, 30, 7, 0, 4, true) && !TryRelease(30, 30, 31, 7, 0, 4, true) &&
                !TryRelease(30, 30, 30, 8, 0, 4, true) && !TryRelease(30, 0, 30, 7, 0, 4, true),
                "success, newer input, a different player, or another pointer can never be rejected by this receipt");
            Assert(ItemCargoMembershipPolicy.CompetingActor(7, 8) &&
                !ItemCargoMembershipPolicy.CompetingActor(7, 7), "another actor may not replace an accepted cargo request");
        });
        test("refused withdrawal follows the latest same-item drop and repick in the same authority lease", () => {
            var intent = new LocalCargoWithdrawalIntent();
            intent.Observe(CargoPredictionInput.BeginWithdrawal, 0, 40, 7, 2, 8);
            intent.Observe(CargoPredictionInput.CompanionMove, 40, 41, 7, 2, 8);
            intent.Observe(CargoPredictionInput.Ignore, 41, 41, 7, 2, 8);
            intent.Observe(CargoPredictionInput.CompanionMove, 41, 42, 7, 2, 8);
            uint exact = intent.Current(42, 7, 2, 8);
            Assert(exact == 42 && ItemCargoMembershipPolicy.IsRejectedWithdrawal(exact, 42, 42, 7, 7, 0, 4, -1, 0, true),
                "a refused withdrawal after a drop/re-pick did not return the same item to its cart");
            Assert(!ItemCargoMembershipPolicy.IsRejectedWithdrawal(exact, 42, 40, 7, 7, 0, 4, -1, 0, true) &&
                intent.Current(42, 7, 2, 9) == 0 && intent.Current(42, 8, 2, 8) == 0 &&
                intent.Current(42, 7, 3, 8) == 0, "earlier acknowledgement, actor or authority change crossed the binding");
            intent.Complete(42, 7, 7, 2, 8);
            Assert(intent.Current(42, 7, 2, 8) == 0, "the completion could release the pointer twice");
            intent.Observe(CargoPredictionInput.BeginWithdrawal, 0, 43, 7, 2, 8);
            intent.Observe(CargoPredictionInput.CompanionMove, 0, 44, 7, 2, 8);
            Assert(intent.Current(44, 7, 2, 8) == 0, "a drop after the local timeout inherited an abandoned request");
            intent.Observe(CargoPredictionInput.BeginWithdrawal, 0, uint.MaxValue, 7, 0, 0);
            intent.Observe(CargoPredictionInput.CompanionMove, uint.MaxValue, 1, 7, 0, 0);
            Assert(intent.Current(1, 7, 0, 0) == 1, "request sequence wrap lost the active companion");
            intent.Observe(CargoPredictionInput.Supersede, 1, 2, 7, 0, 0);
            Assert(intent.Current(2, 7, 0, 0) == 0, "a new deposit inherited a prior withdrawal");
        });
        test("cart companion movement waits for confirmation and replays in accepted order once", () => {
            var pending = new OrderedCargoCompanions<string>();
            var observed = new List<string>();
            Assert(pending.TryQueue("pickup") && pending.TryQueue("drop") && observed.Count == 0,
                "move cannot hide the pre-confirmation carrier state");
            pending.Complete(true, observed.Add);
            pending.Complete(true, observed.Add);
            Assert(observed.SequenceEqual(new[]{"pickup","drop"}), "companions were reordered or applied twice");
            var rejected = new OrderedCargoCompanions<string>();
            rejected.TryQueue("late pickup");
            rejected.Complete(false, observed.Add);
            Assert(observed.Count == 2 && rejected.Last == "late pickup",
                "a refused cart must reconcile the latest request without replaying motion");
            var overflow = new OrderedCargoCompanions<string>();
            for (int move = 0; move < 20; move++) overflow.TryQueue("move " + move);
            overflow.Complete(true, observed.Add);
            Assert(overflow.Overflowed && overflow.Last == "move 19" && observed.Count == 2,
                "over-limit motions must be declined as a group rather than replayed partially");
        });
        test("the captured native cart fee charges only after the actual item placement", () => {
            int[] wallet = { 24, 44 };
            var failed = new LocalCargoFee();
            Assert(failed.Stage(wallet[1], 40, 4) && wallet[1] == 44, "the native early debit must be staged, not paid");
            Assert(!failed.Finish(false, true, wallet, 1) && wallet[1] == 44, "failed placement charged");
            var success = new LocalCargoFee();
            Assert(success.Stage(wallet[1], 40, 4) && success.Finish(true, true, wallet, 1) &&
                !success.Finish(true, true, wallet, 1) && wallet[1] == 40, "confirmed load charged once");
            var stale = new LocalCargoFee();
            Assert(stale.Stage(40, 35, 5) && !stale.Finish(true, false, wallet, 1) && wallet[1] == 40,
                "a switched wallet must not be charged");
            var changed = new LocalCargoFee();
            Assert(!changed.Stage(40, 30, 5) && !changed.Finish(true, true, wallet, 1) && wallet[1] == 40,
                "a native charge mismatching the exact quote must never reach wallet");
            var free = new LocalCargoFee();
            Assert(free.Finish(true, true, wallet, 1) && wallet[1] == 40, "zero fee must still confirm");
        });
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
        test("a new leader takes over only its own unanswered items", () => {
            var authoring = new ItemAuthoring<object>(); var waiting = new object(); var bound = new object(); var sold = new object(); var gone = new object();
            authoring.Add(1, waiting, 12); authoring.Add(2, bound, 12); authoring.Add(3, sold, 12); authoring.Add(4, gone, 12);
            authoring.Bind(2, 902); authoring.MarkSoldBeforeBind(sold, 12);
            var taken = authoring.TakeUnanswered(item => !ReferenceEquals(item, gone));
            Assert(taken.Count == 1 && ReferenceEquals(taken[0], waiting) && !authoring.Contains(waiting), "answered, sold or lost item published again");
            Assert(ReferenceEquals(authoring.Resolve(10, 10, 2, 12, 902), bound) && authoring.TakeSoldBeforeBind(1, 1, 3, 12, 903), "kept request lost");
            Assert(authoring.TakeUnanswered(item => !ReferenceEquals(item, gone)).Count == 0, "item published twice");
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
        Program.RunRadRefinementsTests();
        test("native hatchet publishes no firewood if a hook fails before source consumption", VerifyInterruptedHatchet);
        NativeHatchetReceiverTests.Run(test);
        test("crate mutations wait for item and crate bodies on both network paths", VerifyCrateReadiness);
        test("compiled cargo hooks use the actual native debit and a separate rejection notice", VerifyPaidCartHooks);
        test("superseded crate request can acknowledge a newer host state to its original guest", VerifyCancelledCrateRequest);
        test("save recovery hooks the iterator and guards both join paths", VerifySaveRecovery);
        test("guest world promotion follows load verification and sealed crate setup rolls back on failure", VerifyStagedCommits);
        test("live item routes require tracked entries, session and installed prefab slots", VerifyLocalPrefabPaths);
        test("production consumed cleanup retries past tombstone instead of falsely completing", VerifyConsumedCleanup);
        test("trade sale journal bounds stored authors and receipts while reading legacy entries", VerifyTradeSaleJournalBounds);
        test("production item sync uses the injected session clock and registry", VerifyItemSessionDependencies);
        test("Items reach other players only through the server session", VerifyItemTransport);
        test("detached WorldServer item replica never becomes Solo after its world ID is cleared", Program.VerifyDetachedWorldServerItemContext);
        test("without Classic transport item receipts replay once and only end the addressed actor's state", Program.VerifyItemRoutesWithoutTransport);
        test("unseal needs a ready baseline and exact canonical crate", VerifyUnsealIdentity);
        test("Better Fishing blocks non-atomic lure swaps on WorldServer without starting the vendor coroutine", VerifyDedicatedLureSwapGuard);
        test("production item sync reliability and cleanup paths are wired", VerifyItemSyncFixes);
        test("support removal wakes stacked and sleeping mesh cargo across leader paths", VerifySupportWakePaths);
        test("support wake query bounds and candidate policy handle stacked columns and exclusions", VerifySupportWakePolicy);
        test("installed HarmonyX honors Priority.First prefixes and suppresses patched mod callbacks", VerifyHarmonyModCompatBehavior);
        DedicatedItemTests.Run(test);
    }
    internal static string GameDirPath()
    {
        var metadata = (AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .First(value => ((AssemblyMetadataAttribute)value).Key == "GameDir");
        return metadata.Value;
    }

    private static void VerifyItemSessionDependencies()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(PluginPath());
        var type = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var constructor = type.Methods.Single(m => m.IsConstructor && !m.IsStatic);
        Assert(constructor.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "NetClock", "NetRegistry" }),
            "ItemSync must take only the session clock and registry");
        var composition = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
        var calls = Methods(composition).Where(method => method.HasBody).SelectMany(method => method.Body.Instructions)
            .Select(op => op.Operand as MethodReference).Where(target => target?.DeclaringType.FullName == type.FullName &&
                target.Name == ".ctor").ToArray();
        Assert(calls.Length == 1 && calls[0].FullName == constructor.FullName,
            "The live composition must use the explicit ItemSync constructor");
        var fields = Methods(type).Where(method => method.HasBody)
            .SelectMany(method => method.Body.Instructions.Where(op => op.Operand is FieldReference)
                .Select(op => new { Method = method, Field = (FieldReference)op.Operand })).ToArray();
        foreach (var name in new[] { "Clock", "Registry" })
        {
            var legacy = fields.Where(x => x.Field.DeclaringType.Name == "CoopNet" && x.Field.Name == name).ToArray();
            Assert(legacy.Length == 0,
                "ItemSync runtime still reads a session dependency from Classic networking: " + name);
            string injected = name == "Clock" ? "_clock" : "_registry";
            Assert(fields.Any(x => x.Method == constructor && x.Field.Name == injected) &&
                fields.Any(x => !x.Method.IsConstructor && x.Field.Name == injected),
                "ItemSync must store and consume injected " + name);
        }
    }

    private static void VerifyItemTransport()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(PluginPath());
        var type = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        foreach (var owner in type.NestedTypes.Concat(new[] { type }))
        {
            Assert(owner.Fields.All(f => f.FieldType.Name != "CoopNet"), "items keep a Classic transport: " + owner.Name);
            foreach (var method in owner.Methods)
                Assert(method.Parameters.All(p => p.ParameterType.Name != "CoopNet") && (!method.HasBody ||
                    !method.Body.Instructions.Any(i => i.Operand is MethodReference called &&
                        (called.DeclaringType.Name == "CoopNet" || called.ReturnType.Name == "CoopNet"))),
                    "an item path reaches the Classic transport: " + method.Name);
        }
        var bridge = plugin.MainModule.GetType("SailwindCoop.Sync.ItemDedicatedBridge");
        Assert(Method(bridge, "IsDedicatedServerRestorePush").Parameters.All(p => p.ParameterType.Name != "CoopNet") &&
            Method(type, "IsNearUnsyncedBoatHull").Parameters.All(p => p.ParameterType.Name != "CoopNet"),
            "Dedicated restore and ordinary hull safety must not depend on Classic transport");
        Assert(Calls(Method(type, "ForwardUnseal"), "get_HasWorldServerItemContext") &&
            Calls(Method(type, "ForwardUnseal"), "IsGameplayConnected"),
            "Connecting or detached WorldServer scenes must not run native unseal as Solo");
    }

    private static void VerifyUnsealIdentity()
    {
        object original = new object(), replacement = new object();
        Assert(DedicatedItemPolicy.CanRequestUnseal(true, true, original, original, 91, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(false, true, original, original, 91, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(true, false, original, original, 91, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(true, true, null, null, 91, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(true, true, original, replacement, 91, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(true, true, original, original, 0, 48) &&
            !DedicatedItemPolicy.CanRequestUnseal(true, true, original, original, 91, 0),
            "only a current host-known crate with a real identity can be forwarded once ready");
        using var plugin = AssemblyDefinition.ReadAssembly(PluginPath());
        var type = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var operations = Method(type, "ForwardUnseal").Body.Instructions.ToList();
        int guarded = operations.FindIndex(i => i.Operand is MethodReference call && call.Name == "TryGetCanonicalUnsealIdentity");
        int send = operations.FindIndex(i => i.Operand is MethodReference call && call.Name == "Send");
        Assert(guarded >= 0 && send > guarded + 1 &&
            operations[guarded + 1].OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
            Calls(Method(type, "TryGetCanonicalUnsealIdentity"), "IsCurrentItemEntry") &&
            Calls(Method(type, "TryGetCanonicalUnsealIdentity"), "CanRequestUnseal"),
            "the ready follower must check exact shared identity before dispatch");
    }

    internal static string PluginPath()
    {
        string candidate = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_PLUGIN");
        if (!string.IsNullOrEmpty(candidate)) return Path.GetFullPath(candidate);
        var metadata = (AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .First(value => ((AssemblyMetadataAttribute)value).Key == "PluginBuildPath");
        return Path.GetFullPath(metadata.Value);
    }
    private static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(method => method.Name == name);
    private static bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(instruction =>
        instruction.Operand is MethodReference called && called.Name == name);
    private static IEnumerable<MethodDefinition> Methods(TypeDefinition type)
        => type.Methods.Concat(type.NestedTypes.SelectMany(Methods));
    private static void VerifyInterruptedHatchet()
    {
        // Exercise the same settlement decision the production ChopItem finalizer uses. The
        // new output not yet registered to a save is just as much a prediction as the first.
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var capture = plugin.MainModule.GetType("SailwindCoop.Sync.ItemOperationCapture");
            var scope = capture.NestedTypes.Single(t => t.Name == "Scope");
            var patch = plugin.MainModule.GetType("SailwindCoop.Sync.ItemOperationPatches");
            Assert(patch.Methods.Any(m => m.Name == "CaptureNativeChopCreations") &&
                Calls(Method(capture, "Consume"), "AllAddressable") && Calls(Method(scope, "Dispose"), "CanPublish") && Calls(Method(scope, "Dispose"), "SendOperation"),
                "native ChopItem still publishes partial logs without its consumed source");
        }
        var batch = new NativeChopBatch<string>();
        var removed = new List<string>();
        batch.Track("registered output"); batch.Track("unregistered output");
        Assert(!batch.CanPublish(false, removed.Add) &&
            removed.SequenceEqual(new[] { "registered output", "unregistered output" }), "interrupted conversion leaked products");
        Assert(!batch.AllAddressable(x => x == "registered output" ? 11 : 0) && !batch.AllAddressable(_ => 11) &&
            !batch.AllAddressable(_ => throw new InvalidOperationException("component not ready")) &&
            batch.AllAddressable(x => x == "registered output" ? 11 : 12), "incomplete or duplicated outputs allowed to consume a real source");
        var fresh = new NativeChopBatch<string>(); fresh.Track("exact native product");
        Assert(fresh.CanPublish(true, removed.Add) && fresh.Products.SequenceEqual(new[] { "exact native product" }) &&
            removed.Count == 2, "a completed conversion lost its product");
    }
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
            Assert(Calls(ready, "GetBody") && Calls(ready, "CrateInventoryFor") &&
                Calls(Method(items, "CrateBodyReady"), "GetBody") &&
                ready.Body.Instructions.Count(instruction => instruction.Operand is MethodReference called &&
                    called.Name == "CrateBodyReady") >= 3, "item, target, registered source or duplicate source guard missing");
            Assert(Calls(Method(items, "MembershipTargetsReady"), "CrateChangeReady") &&
                Methods(items).Any(method => method.HasBody && method.Name.Contains("TryApplyCrateMembership") &&
                    Calls(method, "CrateChangeReady")) &&
                Calls(Method(items, "BootstrapSourceMembershipReady"), "CrateChangeReady") &&
                Calls(Method(items, "RetryDeferredBootstrapSpawns"), "BootstrapSourceMembershipReady") &&
                CalledBefore(Method(items, "RetryPendingBootstrapMemberships"), "BootstrapSourceMembershipReady", "TryApplyCrateMembership"),
                "membership bypassed body readiness");
            var retry = Method(items, "RetryCrateRequests");
            Assert(Calls(Method(items, "Tick"), "RetryCrateRequests") &&
                CalledBefore(retry, "CrateActorCurrent", "TryApplyCrateMembership") &&
                CalledBefore(retry, "CrateSourceUnchanged", "TryApplyCrateMembership") &&
                CalledBefore(retry, "Decide", "TryApplyCrateMembership") &&
                Calls(retry, "SendCrateResult") && Calls(retry, "RejectPendingCrate") &&
                Calls(Method(items, "OnBubbleAuthorityChanged"), "ClearPendingCrateRequests"),
                "host does not fence and finish deferred requests");
            var body = Method(items, "ApplyOperation").Body.Instructions.ToList();
            int prepare = body.FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "PrepareCreatedCrateItems");
            int begin = body.FindIndex(instruction => instruction.Operand is MethodReference called && called.Name == "TryBegin");
            Assert(prepare >= 0 && prepare < begin && Calls(Method(items, "PrepareCreatedCrateItems"), "GetBody") &&
                Calls(Method(items, "FinishMissingTarget"), "DiscardStagedItems") &&
                Calls(Method(items, "ForgetWaitingOperations"), "DiscardStagedItems"),
                "new crate item is applied before readiness or leaks from abandoned operation");
        }
    }
    private static void VerifyPaidCartHooks()
    {
        string game = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
            .Cast<AssemblyMetadataAttribute>().First(x => x.Key == "GameDir").Value;
        using (var vanilla = AssemblyDefinition.ReadAssembly(Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll")))
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var carrier = vanilla.MainModule.GetType("CargoCarrier");
            foreach (string method in new[] { "InsertItem", "WithdrawItem" })
            {
                var instr = Method(carrier, method).Body.Instructions.ToList();
                var sites = Enumerable.Range(8, instr.Count - 8).Where(i =>
                    instr[i].OpCode == Mono.Cecil.Cil.OpCodes.Stind_I4 &&
                    instr[i-1].OpCode == Mono.Cecil.Cil.OpCodes.Sub &&
                    instr[i-3].OpCode == Mono.Cecil.Cil.OpCodes.Ldind_I4 &&
                    instr[i-4].OpCode == Mono.Cecil.Cil.OpCodes.Dup &&
                    instr[i-5].OpCode == Mono.Cecil.Cil.OpCodes.Ldelema &&
                    instr[i-6].Operand is FieldReference cart && cart.FullName == "Currency CargoCarrier::currency" &&
                    instr[i-7].OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_0 &&
                    instr[i-8].Operand is FieldReference fund && fund.FullName == "System.Int32[] PlayerGold::currency").ToArray();
                Assert(sites.Length == 1, method + " no longer matches the supported native wallet debit site");
                int MatchSingleCall(string targetName)
                {
                    var hits = Enumerable.Range(0, instr.Count).Where(i =>
                        instr[i].Operand is MethodReference m && m.Name == targetName).ToArray();
                    return hits.Length == 1 ? hits[0] : -1;
                }
                int journal = MatchSingleCall("LogTransaction");
                int sound = MatchSingleCall("PlayGoldSound");
                int notif = MatchSingleCall("PlayNotif");
                Assert(journal > sites[0] && sound > journal && notif > sound,
                    method + " lacks unique ordered native accounting effects (LogTransaction -> PlayGoldSound -> PlayNotif)");
            }

            var hooks = plugin.MainModule.GetType("SailwindCoop.Sync.PaidCartNativeHooks");
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            Assert(Calls(Method(hooks, "End"), "Placed") && Calls(Method(hooks, "End"), "Finish") &&
                Calls(Method(hooks, "End"), "OnLocalCargo"), "native fee finalizer no longer waits for physical verification");
            Assert(Calls(Method(items, "ApplyAcceptedItemRequest"), "BeginCargoRequest") &&
                Calls(Method(items, "ApplyAcceptedItemRequest"), "TryQueue") &&
                Calls(Method(items, "AdvanceCargoRequest"), "TryApplyCargoMembership") &&
                Calls(Method(items, "AdvanceCargoRequest"), "PublishCargoRequest") &&
                Method(items, "RejectCargoRequest").Body.Instructions.Any(i => i.Operand is FieldReference actor &&
                    actor.DeclaringType.Name == "GameplayNoticeMsg" && actor.Name == "ActorNetId") &&
                Method(items, "RejectCargoRequest").Body.Instructions.Any(i => i.Operand is MethodReference notice &&
                    notice.DeclaringType.Name == "SessionGateway" && notice.Name == "Send") &&
                Calls(Method(items, "BeginCargoRequest"), "CompetingActor") &&
                Calls(Method(items, "TryApplyItemState"), "ReleaseRejectedCargoHand") &&
                Calls(Method(items, "ReleaseRejectedCargoHand"), "ReleaseHeldFromPointer") &&
                Calls(Method(items, "BuildRequest"), "Observe") &&
                Calls(Method(items, "TryApplyItemState"), "CompleteCargoWithdrawal"),
                "ordinary cargo is no longer wired through bounded retry, ordered companions, and distinct failure notice");
        }
    }

    private static void VerifyCancelledCrateRequest()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            Assert(Calls(Method(items, "OnItemRequest"), "ApplyAcceptedItemRequest") &&
                Calls(Method(items, "ApplyAcceptedItemRequest"), "CancelCrateRequest") &&
                Calls(Method(items, "NotifyPickup"), "CancelCrateRequest") &&
                Calls(Method(items, "Tick"), "SendCancelledCrateResults") &&
                CalledBefore(Method(items, "SendCancelledCrateResults"), "CrateActorCurrent", "RejectPendingCrate") &&
                Calls(Method(items, "RejectPendingCrate"), "Send"), "cancelled request has no same-authority reply path");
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
            Assert(Methods(runtime).Any(method => method.HasBody && method.DeclaringType.Name.Contains("CompleteOwnSave") &&
                Calls(method, "get_CurrentSlotSaveFailed")), "save-and-join accepts a failed save");
        }
    }

    private static void VerifyStagedCommits()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath()))
        {
            var save = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SavePatches");
            var runtime = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var bootstrap = plugin.MainModule.Types.Single(t => t.Name == "ClientBootstrapSynthesizer");
            var promote = Method(runtime, "CompleteDedicatedJoin");
            Assert(Calls(Method(save, "OpenWorldReadFile"), "GetDedicatedStagedLoadPath") &&
                !Calls(Method(save, "OpenWorldReadFile"), "GetStagedLoadPath") &&
                Calls(Method(save, "PreSaveGame"), "get_BorrowedTitleHoldsSaves") &&
                CalledBefore(promote, "get_IsDedicatedPlaying", "CommitStagedLoadFile") &&
                CalledBefore(promote, "get_SkipDiskStageForLocalHost", "CommitStagedLoadFile") &&
                Calls(promote, "ClearStagedLoadFile") && Calls(Method(bootstrap, "CommitStagedLoadFile"), "CommitVanillaSlot"),
                "only the confirmed WorldServer session can promote its staged slot; the local owner does not overwrite its native slot");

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
                Assert(CalledBefore(Method(items, method), "TryGetValue", "SetPuppet"),
                    method + " puppets an item without a tracked entry");
            Assert(CalledBefore(Method(items, "OnLocalInventory"), "get_IsConnectedSession", "PrepareLocalWithdrawPickup"),
                "belt withdrawal must remain gated on the active session");
            Assert(CalledBefore(Method(items, "NotifyDrop"), "get_IsConnectedSession", "ClaimItemToBelt"),
                "belt claim on drop must remain gated on the active session");

            var spawn = Method(items, "SpawnClientItem");
            var ops = spawn.Body.Instructions.ToList();
            int slots = ops.FindIndex(i => i.Operand is FieldReference f && f.Name == "directory" &&
                f.DeclaringType.Name == "PrefabsDirectory");
            int instantiate = ops.FindIndex(i => i.Operand is MethodReference m && m.Name == "Instantiate");
            Assert(slots >= 0 && instantiate > slots &&
                ops.Take(instantiate).Skip(slots).Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldlen) &&
                CalledBefore(spawn, "Instantiate", "Destroy") && CalledBefore(spawn, "Destroy", "OnSharedItemSpawned"),
                "a shared prefab must have an installed slot and required components before registration");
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
            var resolve = Method(items, "ResolveClient");
            Assert(resolve.Body.Instructions.Any(instruction => instruction.Operand is MethodReference called &&
                called.DeclaringType.Name == "ItemSaveIdentity" && called.Name == "Contains") &&
                Calls(resolve, "SaveLoaded") && !Calls(resolve, "FindUnclaimedMatch"), "snapshot correlation not used by resolver");
            Assert(Method(components, "SaveLoaded").Body.Instructions.Any(instruction => Equals(instruction.Operand, "loaded")), "resolver accepts objects without proof of save load");
            var synth = plugin.MainModule.Types.Single(type => type.Name == "ClientBootstrapSynthesizer");
            var end = synth.Methods.Single(m => m.Name == "OnJoinBootstrapEnd" && m.Parameters.Count == 4);
            Assert(CalledBefore(end, "SynthesizeSaveContainer", "SetSaveBaseline") &&
                CalledBefore(end, "SetSaveBaseline", "SeedBootstrapItemRevisions") && !Calls(end, "MergeInto"),
                "the accepted WorldServer snapshot supplies the item baseline and revisions, not a local Classic profile");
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

    private static void VerifyDedicatedLureSwapGuard()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(PluginPath());
        var type = plugin.MainModule.GetType("SailwindCoop.Sync.BetterFishingCompat");
        var prefix = Method(type, "PreSwappingLures");
        var il = prefix.Body.Instructions.ToList();
        int CallIndex(string name) => il.FindIndex(i => i.Operand is MethodReference call && call.Name == name);
        int worldScope = CallIndex("get_HasDedicatedSceneOrTransition");
        int published = CallIndex("get_HasPublishedWorldSession");
        int feedback = CallIndex("ShowToast");
        int empty = CallIndex("EmptyCoroutine");
        int suppressed = CallIndex("get_Suppressed");
        Assert(worldScope >= 0 && worldScope < published && published < suppressed &&
            suppressed < feedback && feedback < empty,
            "The Dedicated guard must gate HUD feedback on published, unsuppressed local play");
        Assert(!Methods(type).Any(method => method.Name == "ClientSwapLures") &&
            il.Take(empty).Any(op =>
                op.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch &&
                op.Operand is Mono.Cecil.Cil.Instruction target &&
                target.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1 &&
                target.Next?.OpCode.Code == Mono.Cecil.Cil.Code.Ret),
            "Solo must delegate to the vendor, not a local replacement coroutine");
        Assert(il.Skip(empty + 1).Take(3).Select(i => i.OpCode.Code).SequenceEqual(new[]
            {
                Mono.Cecil.Cil.Code.Stind_Ref, Mono.Cecil.Cil.Code.Ldc_I4_0, Mono.Cecil.Cil.Code.Ret,
            }),
            "The Dedicated branch must produce a no-op iterator and skip the vendor method, not run any vendor code");
    }


    private static void VerifyItemSyncFixes()
    {
        var resolver = new DefaultAssemblyResolver();
        string game = GameDirPath();
        resolver.AddSearchDirectory(Path.Combine(game, "BepInEx", "core"));
        resolver.AddSearchDirectory(Path.Combine(game, "Sailwind_Data", "Managed"));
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
            // PendingDrop now distinguishes a missing physical witness (wait) from
            // superseded custody (cancel). Check the actual transitive guard and its
            // result at the final decision rather than requiring the old direct call.
            var ready = Method(items, "DropProjectionReady");
            var retry = Method(items, "RetryAcceptedDropProjection");
            var all = pendingDynamic.Body.Instructions;
            string Called(Mono.Cecil.Cil.Instruction i) => (i?.Operand as MethodReference)?.Name;
            int Local(Mono.Cecil.Cil.Instruction i)
            {
                if (i?.Operand is Mono.Cecil.Cil.VariableDefinition v) return v.Index;
                string op = i?.OpCode.Name ?? "";
                if ((op.StartsWith("ldloc.") || op.StartsWith("stloc.")) && op.Length == 7 &&
                    op[6] >= '0' && op[6] <= '3') return op[6] - '0';
                return -1;
            }
            var decisions = all.Where(i => Called(i) == "Observe").ToArray();
            var checks = all.Where(i => Called(i) == "DropProjectionReady").ToArray();
            var releases = all.Where(i => Called(i) == "EnterFreeDynamic" ||
                Called(i) == "RestoreAcceptedFreeProjection").ToArray();
            Assert(decisions.Length >= 1 && checks.Length >= 2 && releases.Length == 2,
                "pending release must use a gated, checked projection before either release path");
            var finalDecision = decisions.Last();
            int readyLocal = Local(finalDecision.Previous?.Previous); // penultimate argument: projection
            Assert(readyLocal >= 0 && checks.All(i => Local(i.Next) == readyLocal &&
                i.Next.OpCode.Name.StartsWith("stloc") && i.Offset < finalDecision.Offset) &&
                all.Where(i => i.OpCode.Name.StartsWith("stloc") && Local(i) == readyLocal)
                    .All(i => Called(i.Previous) == "DropProjectionReady") &&
                releases.All(i => i.Offset > finalDecision.Offset),
                "ProcessPendingDynamic must pass only the current projection re-entry result into the final release decision");
            int actionLocal = Local(finalDecision.Next);
            int lastRelease = releases.Max(i => i.Offset);
            var waitBranch = finalDecision.Next?.Next?.Next;
            Assert(actionLocal >= 0 && Local(finalDecision.Next?.Next) == actionLocal &&
                waitBranch != null && waitBranch.OpCode.Name.StartsWith("brfalse") &&
                waitBranch.Operand is Mono.Cecil.Cil.Instruction waitTarget && waitTarget.Offset > lastRelease &&
                all.Any(i => i.Offset > finalDecision.Offset && i.Offset < releases.Min(r => r.Offset) &&
                    i.OpCode.Name.StartsWith("beq") && Local(i.Previous?.Previous) == actionLocal &&
                    i.Previous?.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1 &&
                    i.Operand is Mono.Cecil.Cil.Instruction cancelTarget && cancelTarget.Offset > lastRelease),
                "Wait and Cancel decisions must skip both physical release paths");
            var reentry = ready.Body.Instructions.Single(i => Called(i) == "CanEnterPendingDynamic");
            var blocked = reentry.Next?.Operand as Mono.Cecil.Cil.Instruction;
            Assert(blocked != null && reentry.Next.OpCode.Name.StartsWith("brfalse") &&
                blocked.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_0 &&
                blocked.Next?.OpCode == Mono.Cecil.Cil.OpCodes.Ret &&
                Calls(retry, "CanEnterPendingDynamic"),
                "ProcessPendingDynamic re-entry must reject held/nested/attached items, including before positional repair");

            var tickOps = Method(items, "TickOperations");
            Assert(Calls(tickOps, "FinishMissingTarget") && Calls(tickOps, "get_timeScale"),
                "TickOperations must gate waiting-operation expiration on unpaused time");

            var notifyDrop = Method(items, "NotifyDrop");
            Assert(Calls(notifyDrop, "PreparePendingBeforeBindDrop"),
                "NotifyDrop missing before-bind F-place preparation");

            var warehouseSell = Method(patches, "DestroyWarehouseSale");
            var saleCalls = warehouseSell.Body.Instructions
                .Where(ins => ins.Operand is MethodReference).Select(ins => ((MethodReference)ins.Operand).Name).ToList();
            Assert(saleCalls.Contains("DestroyItem") && saleCalls.IndexOf("NotifySold") > saleCalls.IndexOf("DestroyItem") &&
                Method(patches, "BindNativeWarehouseSale").Body.Instructions.Any(i => i.Operand as string == "DestroyWarehouseSale") &&
                Method(patches, "PostWarehouseDestroy").Parameters.Any(p => p.Name == "__runOriginal"),
                "Vanilla warehouse must observe native destruction of the actual item, not predict the selected cargo");
            var modSale = Method(patches, "PreWarehouseSellGood");
            Assert(Calls(modSale, "get_UsesModWarehouseHooks") && Calls(modSale, "NotifySold") &&
                Calls(modSale, "ShowNotification") && modSale.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                    f.Name == "_nativeWarehouseSaleBound"),
                "Keep mod capture separate and block unsupported vanilla guest sales before changing inventory");

            using (var vanilla = AssemblyDefinition.ReadAssembly(Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll")))
            {
                var sell = Method(vanilla.MainModule.Types.Single(t => t.Name == "IslandMarketWarehouseArea"), "SellGood");
                Assert(sell.Body.Instructions.Count(i => i.Operand is MethodReference m && m.Name == "DestroyItem" && m.DeclaringType.Name == "ShipItem") == 1,
                    "Installed native warehouse IL must have exactly one destruction call to replace");
            }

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

            // BetterFishingCompat: shop shared-mesh fix, Dedicated lure swap guard, direct FishingLineTension guard.
            var bfCompat = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.BetterFishingCompat");
            var bfInit = Method(bfCompat, "Init");
            Assert(!Calls(bfInit,"TryInstallLureSwapPatch")&&!Calls(bfInit,"TryInstallLineTensionGuard")&&!Calls(bfInit,"Patch")&&Calls(bfInit,"Bind"),
                "BetterFishingCompat.Init must only bind safe storage and not compile any vendor detour before assets");
            var deferredInit=Method(bfCompat,"TryCompleteInitialization");
            var readyCalls=deferredInit.Body.Instructions.Where(i=>i.Operand is MethodReference).Select(i=>((MethodReference)i.Operand).Name).ToList();
            Assert(readyCalls.IndexOf("TryRead")>=0&&readyCalls.IndexOf("InstallReadyAdapters")>readyCalls.IndexOf("TryRead"),
                "asset readiness proof precedes all adapter detours");
            var readyInstall=Method(bfCompat,"InstallReadyAdapters");
            Assert(Calls(readyInstall,"TryInstall")&&Calls(readyInstall,"TryInstallLureSwapPatch")&&Calls(readyInstall,"TryInstallLineTensionGuard"),
                "deferred Better Fishing installs all existing guards and shop fix");
            var client=plugin.MainModule.Types.Single(t=>t.FullName=="SailwindCoop.Runtime.DedicatedClientSession");
            foreach(string name in new[]{"ConnectCore","PrepareEmbeddedRelayLocalSocket"})
            {
                var calls=Method(client,name).Body.Instructions.Where(i=>i.Operand is MethodReference).Select(i=>((MethodReference)i.Operand).Name).ToList();
                Assert(calls.IndexOf("TryPrepareCoop")>=0&&calls.IndexOf("CollectCapabilitiesWithRuntimeFlags")>calls.IndexOf("TryPrepareCoop"),"BF readiness precedes capability cache on "+name);
            }
            Assert(Calls(Method(bfCompat, "PreFishingLineTension"), "SuppressInstrumentSimulation"),
                "BetterFishingCompat.PreFishingLineTension must route through SuppressInstrumentSimulation");
            Assert(Calls(Method(items, "NotifyConsume"), "MarkSoldBeforeBind"),
                "ItemSync.NotifyConsume must mark pending client-authored items before checking host ids");

            string bfDll = Path.Combine(game, "BepInEx", "plugins", "BetterFishing", "BetterFishing.dll");
            if (File.Exists(bfDll))
            {
                using (var bfAsm = AssemblyDefinition.ReadAssembly(bfDll))
                {
                    var lurePatches = bfAsm.MainModule.GetType("BetterFishing.LurePatches");
                    Assert(lurePatches != null && lurePatches.Methods.Count(m =>
                        m.Name == "SwappingLures" && m.IsStatic && !m.HasGenericParameters &&
                        m.ReturnType.FullName == "System.Collections.IEnumerator" &&
                        m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                            new[] { "UnityEngine.GameObject", "PickupableItem" })) == 1,
                        "BetterFishing must expose exactly one supported static, nongeneric lure-swapping method");

                    var bfRodType = bfAsm.MainModule.GetType("BetterFishing.FishingPatches/FishingRodFishPatches");
                    var tension = bfRodType?.Methods.FirstOrDefault(m => m.Name == "FishingLineTension" && m.IsStatic);
                    Assert(tension != null && tension.ReturnType.Name == "Boolean" && tension.Parameters.Count >= 3 &&
                           tension.Parameters[0].ParameterType.Name == "FishingRodFish" &&
                           tension.Parameters[2].ParameterType.Name == "ShipItemFishingRod",
                        "BetterFishing FishingLineTension signature mismatch");
                }
            }

            // InstrumentPosePatches: PreFish at Priority.First, and ItemPatches rod hook attach/detach bracketed for BetterFishing.AttachHookType.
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
                   TryReadIntConst(preFishOps[preFishStr + 1], out int preFishPrio) && preFishPrio == HarmonyLib.Priority.First,
                "InstrumentPosePatches must register PreFish with Priority.First");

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

            string hhmDll = Path.Combine(game, "BepInEx", "plugins", "HooksHangMore", "HooksHangMore.dll");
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

            // PowerfulOarCompat: reverse rowing in CaptureOarStroke + Bone Island BFO 5000 authoring/cleanup + SoftDependency.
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
        }
    }

    private static void VerifySupportWakePaths()
    {
        var resolver = new DefaultAssemblyResolver();
        string game = GameDirPath();
        resolver.AddSearchDirectory(Path.Combine(game, "BepInEx", "core"));
        resolver.AddSearchDirectory(Path.Combine(game, "Sailwind_Data", "Managed"));
        using (var plugin = AssemblyDefinition.ReadAssembly(PluginPath(), new ReaderParameters { AssemblyResolver = resolver }))
        {
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            var patches = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemPatches");

            var applyReq = Method(items, "ApplyAcceptedItemRequest");
            var applyCalls = applyReq.Body.Instructions
                .Where(i => i.Operand is MethodReference)
                .Select(i => ((MethodReference)i.Operand).Name)
                .ToList();
            int wakeCount = applyCalls.Count(n => n == "WakeSupportedItems");
            Assert(wakeCount >= 5, "ApplyAcceptedItemRequest must call WakeSupportedItems for Pickup, Consume, Inventory, Crate, and Nail (found " + wakeCount + ")");
            Assert(CalledBefore(applyReq, "WakeSupportedItems", "DestroyItem") &&
                   CalledBefore(applyReq, "WakeSupportedItems", "TryApplyCrateMembership") &&
                   CalledBefore(applyReq, "WakeSupportedItems", "EnterRemoteInventoryHidden") &&
                   CalledBefore(applyReq, "WakeSupportedItems", "EnterRemoteHeldVisual"),
                "ApplyAcceptedItemRequest must wake stacked items before mutating or removing the support");

            Assert(Calls(Method(items, "NotifyPickup"), "WakeSupportedItems"),
                "ItemSync.NotifyPickup must call WakeSupportedItems on leader pickup");
            Assert(Calls(Method(items, "OnLocalNail"), "WakeSupportedItems") &&
                   Calls(Method(items, "OnLocalCrate"), "WakeSupportedItems") &&
                   Calls(items.Methods.Single(m => m.Name == "OnLocalCargo" && m.Parameters.Count == 2), "WakeSupportedItems") &&
                   Calls(Method(items, "SyncServerBeltTransition"), "WakeSupportedItems"),
                "Local leader support-removal interactions must call WakeSupportedItems");
            Assert(CalledBefore(Method(items, "AdvanceCargoRequest"), "WakeSupportedItems", "TryApplyCargoMembership") &&
                   CalledBefore(Method(items, "TryProjectManagedCarrier"), "WakeSupportedItems", "TryApplyCargoMembership"),
                "Cargo carrier projections must call WakeSupportedItems before moving the support into the carrier");

            var wakeItems = Method(items, "WakeSupportedItems");
            Assert(Calls(wakeItems, "IsBubbleLeader") && Calls(wakeItems, "OverlapBoxNonAlloc") &&
                   Calls(wakeItems, "OverlapBox") &&
                   Calls(wakeItems, "ComputeQueryBox") && Calls(wakeItems, "WakeSupportedCandidate"),
                "WakeSupportedItems must guard leader, use zero-alloc OverlapBoxNonAlloc with overflow fallback, and dispatch candidates");

            var wakeCandidate = Method(items, "WakeSupportedCandidate");
            Assert(Calls(wakeCandidate, "ShouldWakeCandidate") &&
                   Calls(wakeCandidate, "ShouldDeferWakeForSleep") &&
                   Calls(wakeCandidate, "HoldsSleepingCargo") &&
                   Calls(wakeCandidate, "FreezeCargoBody") &&
                   Calls(wakeCandidate, "EnsureDynamicColTimer") &&
                   Calls(wakeCandidate, "ReadItemRigidbodyKinematicGuards") &&
                   Calls(wakeCandidate, "CanUnlockKinematicBody") &&
                   Calls(wakeCandidate, "IsAttached") &&
                   Calls(wakeCandidate, "IsHung") &&
                   Calls(wakeCandidate, "SetKinematic") &&
                   Calls(wakeCandidate, "WakeUp") &&
                   Calls(wakeCandidate, "InvalidateLooseCache"),
                "WakeSupportedCandidate must handle sleep deferral, mod hang guards, dynamicColTimer lift, vanilla kinematic guards, kinematic unlock, WakeUp, and loose cache invalidation");

            var clear = Method(items, "Clear");
            Assert(clear.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_recentSupportWakeObjectId") &&
                   clear.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_recentSupportWakeFrame"),
                "ItemSync.Clear must reset same-frame support-wake deduplication state");

            Assert(Calls(Method(patches, "PreEnterInventorySlot"), "WakeSupportedItems") &&
                   Calls(Method(patches, "PreDestroy"), "WakeSupportedItems"),
                "PreEnterInventorySlot and PreDestroy must wake stacked items before vanilla ExitBoat or destruction mutates the support");

            var preFixed = Method(patches, "PreItemRigidbodyFixedUpdate");
            Assert(preFixed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "HadDeferredRelease"),
                "PreItemRigidbodyFixedUpdate must record HadDeferredRelease even when dynamicColTimer > 0");

            var postFixed = Method(patches, "PostItemRigidbodyFixedUpdate");
            Assert(postFixed.Parameters.Any(p => p.Name == "__instance" && p.ParameterType.Name == "ItemRigidbody") &&
                   postFixed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "HadDeferredRelease") &&
                   Calls(postFixed, "ShouldKeepDeferredDynamicTimer") &&
                   Calls(postFixed, "OnDeferredMeshReleaseAwake") &&
                   Calls(postFixed, "RestoreCargoCollisionMode"),
                "PostItemRigidbodyFixedUpdate must wake deferred releases (even when dynamicColTimer > 0) instead of immediately re-locking them kinematic");

            var onAwake = Method(items, "OnDeferredMeshReleaseAwake");
            Assert(Calls(onAwake, "WakeUp") && Calls(onAwake, "InvalidateLooseCache"),
                "OnDeferredMeshReleaseAwake must wake the rigidbody and arm host streaming");
        }
    }

    private delegate void ComputeWakeBox(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        out float centerX, out float centerY, out float centerZ,
        out float halfX, out float halfY, out float halfZ);

    private static void VerifySupportWakePolicy()
    {
        Program.WithRuntimeAssembly(asm =>
        {
            var policy = asm.GetType("SailwindCoop.Sync.SupportWakePolicy");
            Assert(policy != null, "SupportWakePolicy helper missing from plugin assembly");

            var computeMethod = policy.GetMethod("ComputeQueryBox", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(computeMethod != null, "SupportWakePolicy.ComputeQueryBox missing");
            var compute = (ComputeWakeBox)Delegate.CreateDelegate(typeof(ComputeWakeBox), computeMethod);

            compute(0f, 0f, 0f, 1f, 1f, 1f, out float cx, out float cy, out float cz, out float hx, out float hy, out float hz);
            Assert(Math.Abs(cx - 0.5f) < 1e-5f && Math.Abs(cy - 1.725f) < 1e-5f && Math.Abs(cz - 0.5f) < 1e-5f &&
                   Math.Abs(hx - 0.65f) < 1e-5f && Math.Abs(hy - 1.775f) < 1e-5f && Math.Abs(hz - 0.65f) < 1e-5f,
                "ComputeQueryBox did not expand stacked column bounds by (-0.15,-0.05,-0.15) .. (+0.15,+2.50,+0.15)");

            compute(2f, 3f, 4f, 2f, 3f, 4f, out cx, out cy, out cz, out hx, out hy, out hz);
            Assert(Math.Abs(cx - 2f) < 1e-5f && Math.Abs(cy - 4.225f) < 1e-5f && Math.Abs(cz - 4f) < 1e-5f &&
                   Math.Abs(hx - 0.15f) < 1e-5f && Math.Abs(hy - 1.275f) < 1e-5f && Math.Abs(hz - 0.15f) < 1e-5f,
                "ComputeQueryBox failed on zero-volume bounds");

            var candidateMethod = policy.GetMethod("ShouldWakeCandidate", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(candidateMethod != null, "SupportWakePolicy.ShouldWakeCandidate missing");
            bool Candidate(
                bool sold = true, bool nailed = false, bool locallyHeld = false, bool active = true,
                bool sameBoatOrSelf = true, bool irbEnabled = true, bool irbAttached = false, bool irbInStove = false,
                bool inBox = false, bool inInvSlot = false, bool hanging = false, bool compInStove = false,
                bool hasEntry = true, bool deckAuthHeld = false, uint holderNetId = 0u,
                int trackedInvSlot = -1, bool trackedInStove = false, int crateId = 0, int cargoPort = -1)
                => (bool)candidateMethod.Invoke(null, new object[]
                {
                    sold, nailed, locallyHeld, active, sameBoatOrSelf, irbEnabled, irbAttached, irbInStove,
                    inBox, inInvSlot, hanging, compInStove, hasEntry, deckAuthHeld, holderNetId,
                    trackedInvSlot, trackedInStove, crateId, cargoPort
                });

            Assert(Candidate(), "valid free tracked item was rejected");
            Assert(Candidate(hasEntry: false, deckAuthHeld: true, holderNetId: 7u, trackedInvSlot: 1, trackedInStove: true, crateId: 9, cargoPort: 2),
                "untracked free item should ignore entry-only flags");
            Assert(!Candidate(sold: false), "unsold item must not wake");
            Assert(!Candidate(nailed: true), "nailed item must not wake");
            Assert(!Candidate(locallyHeld: true), "held item must not wake");
            Assert(!Candidate(active: false), "inactive item must not wake");
            Assert(!Candidate(sameBoatOrSelf: false), "item on a different boat must not wake");
            Assert(!Candidate(irbEnabled: false), "disabled proxy must not wake");
            Assert(!Candidate(irbAttached: true), "wall-attached item must not wake");
            Assert(!Candidate(irbInStove: true), "stove proxy must not wake");
            Assert(!Candidate(inBox: true), "boxed item must not wake");
            Assert(!Candidate(inInvSlot: true), "slotted item must not wake");
            Assert(!Candidate(hanging: true), "hanging item must not wake");
            Assert(!Candidate(compInStove: true), "stove component item must not wake");
            Assert(!Candidate(deckAuthHeld: true), "deck-authority-held item must not wake");
            Assert(!Candidate(holderNetId: 4u), "remotely held item must not wake");
            Assert(!Candidate(trackedInvSlot: 0), "belt item must not wake");
            Assert(!Candidate(trackedInStove: true), "tracked stove item must not wake");
            Assert(!Candidate(crateId: 12), "crated item must not wake");
            Assert(!Candidate(cargoPort: 0), "cargo-carrier item must not wake");

            var deferSleepMethod = policy.GetMethod("ShouldDeferWakeForSleep", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(deferSleepMethod != null, "SupportWakePolicy.ShouldDeferWakeForSleep missing");
            bool DeferSleep(bool gameSleeping, bool holdsSleepingCargo) =>
                (bool)deferSleepMethod.Invoke(null, new object[] { gameSleeping, holdsSleepingCargo });
            Assert(DeferSleep(true, false) && DeferSleep(false, true) && DeferSleep(true, true) && !DeferSleep(false, false),
                "shore or non-cargo items must also defer wake while the leader is sleeping");

            var canUnlockMethod = policy.GetMethod("CanUnlockKinematicBody", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(canUnlockMethod != null, "SupportWakePolicy.CanUnlockKinematicBody missing");
            bool CanUnlock(
                bool playing = true, bool recovering = false, bool inShipyard = false, float kinematicItemsTimer = 0f,
                bool debugForceBoat = false, bool debugForceItem = false, bool outOfRange = false,
                float fixedFrames = 6f, bool hasCollider = true)
                => (bool)canUnlockMethod.Invoke(null, new object[]
                {
                    playing, recovering, inShipyard, kinematicItemsTimer, debugForceBoat, debugForceItem,
                    outOfRange, fixedFrames, hasCollider
                });
            Assert(CanUnlock(), "eligible resting kinematic item must unlock");
            Assert(!CanUnlock(playing: false), "must not unlock when not playing");
            Assert(!CanUnlock(recovering: true), "must not unlock while recovering");
            Assert(!CanUnlock(inShipyard: true), "must not unlock in shipyard");
            Assert(!CanUnlock(kinematicItemsTimer: 0.1f), "must not unlock while kinematicItemsTimer > 0");
            Assert(!CanUnlock(debugForceBoat: true), "must not unlock while debugForceKinematicBoat");
            Assert(!CanUnlock(debugForceItem: true), "must not unlock while debugForceKinematic");
            Assert(!CanUnlock(outOfRange: true), "must not unlock while outOfRange");
            Assert(!CanUnlock(fixedFrames: 5.9f), "must not unlock before vanilla fixedFramesSinceSpawn >= 6");
            Assert(!CanUnlock(hasCollider: false), "must not unlock while waiting for vanilla collider");

            var keepMethod = policy.GetMethod("ShouldKeepDeferredDynamicTimer", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(keepMethod != null, "SupportWakePolicy.ShouldKeepDeferredDynamicTimer missing");
            bool Keep(bool deferred, bool kin) => (bool)keepMethod.Invoke(null, new object[] { deferred, kin });
            Assert(Keep(true, false) && !Keep(true, true) && !Keep(false, false) && !Keep(false, true),
                "deferred dynamic timer should only stay lifted when a deferred release became dynamic");
        });
    }

    private sealed class HarmonyCompatTarget
    {
        public int VanillaRuns;
        public int ModPrefixRuns;
        public int ModPostfixRuns;
        public float FishTimer = 1f;
        public bool SkipVanillaInModPrefix;
        public bool SuppressModCallback;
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
        => __0 == null || !__0.SuppressModCallback;

    private static bool HcSuppressModPrefix(HarmonyCompatTarget __0, ref bool __result)
    {
        if (__0 != null && __0.SuppressModCallback)
        {
            __result = false;
            return false;
        }
        return true;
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

            var fishTarget = new HarmonyCompatTarget { SuppressModCallback = true };
            fishTarget.TickFish();
            Assert(fishTarget.VanillaRuns == 1 && fishTarget.ModPostfixRuns == 0 && fishTarget.FishTimer.Equals(1f),
                "Patched third-party HarmonyPostfix must be skipped when our guard prefix returns false");

            fishTarget.SuppressModCallback = false;
            fishTarget.TickFish();
            Assert(fishTarget.VanillaRuns == 2 && fishTarget.ModPostfixRuns == 1 && fishTarget.FishTimer.Equals(0.5f),
                "Patched third-party HarmonyPostfix must still run normally when our guard prefix returns true");

            var suppressModPre = typeof(ItemReliabilityTests).GetMethod(nameof(HcSuppressModPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(modPre, prefix: new HarmonyLib.HarmonyMethod(suppressModPre));
            var blockedBail = new HarmonyCompatTarget { SkipVanillaInModPrefix = true, SuppressModCallback = true };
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

    private static void VerifyDepartedRemoteHandParking(Action<string, Action> test)
    {
        test("departed remote hand policy parks hands and belts in Dedicated without enabling local physics", () =>
        {
            Assert(DedicatedItemPolicy.ClassifyRemoteActorDeparture(dedicatedActive: true, inventorySlot: -1) ==
                RemoteActorDepartureAction.ParkHand, "dedicated hand departure must park instead of releasing to world");
            Assert(DedicatedItemPolicy.ClassifyRemoteActorDeparture(dedicatedActive: true, inventorySlot: 0) ==
                RemoteActorDepartureAction.ParkBelt, "dedicated belt slot 0 must stay parked");
            Assert(DedicatedItemPolicy.ClassifyRemoteActorDeparture(dedicatedActive: true, inventorySlot: 4) ==
                RemoteActorDepartureAction.ParkBelt, "dedicated belt slot 4 must stay parked");
            Assert(DedicatedItemPolicy.ClassifyRemoteActorDeparture(dedicatedActive: false, inventorySlot: -1) ==
                RemoteActorDepartureAction.ReleaseToWorld, "non-dedicated fallback keeps world release");
        });

        test("ItemStateGate.ForgetPose allows stationary same-revision hand return without rewinding older revisions", () =>
        {
            var gate = new ItemStateGate();
            Assert(gate.Receive(4, 1010, 0, 0, 99, out bool rev0, out bool pose0) && rev0 && pose0,
                "initial hand pose accepted");
            Assert(!gate.Receive(4, 1010, 0, 0, 99, out _, out _),
                "duplicate pose rejected while active");
            gate.ForgetPose();
            Assert(gate.HasState && gate.Version == 4, "ForgetPose must preserve committed revision");
            Assert(!gate.Receive(3, 9999, 0, 0, 99, out _, out _),
                "ForgetPose must still reject strictly older revisions");
            Assert(gate.Receive(4, 1010, 0, 0, 99, out bool rev1, out bool pose1) && !rev1 && pose1,
                "stationary same-revision PublicHandSnapshot re-accepted after departure");
            Assert(gate.Receive(5, 1000, 0, 0, 99, out bool rev2, out bool pose2) && rev2 && pose2,
                "newer authoritative release revision accepted");
        });

        test("ClearRemoteActor parks Dedicated remote hands and gates leader streaming/promotion/requests", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(PluginPath());
            var items = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.ItemSync");
            static bool UsesField(MethodDefinition m, string fieldName) =>
                m.Body.Instructions.Any(ins => ins.Operand is FieldReference f && f.Name == fieldName);

            var clearRemote = Method(items, "ClearRemoteActor");
            Assert(Calls(clearRemote, "ClassifyRemoteActorDeparture") &&
                Calls(clearRemote, "EnterRemoteInventoryHidden") &&
                Calls(clearRemote, "ForgetPose") &&
                Calls(clearRemote, "SyncVisual") &&
                UsesField(clearRemote, "ParkedRemoteHand"),
                "ClearRemoteActor must park Dedicated remote hands cleanly without local pickup/physics or revision bump");

            foreach (string gated in new[]
            {
                "Tick",
                "SendExtraState",
                "SendManifest",
                "CanPublishPassiveSpawn",
                "PreserveStoredItemOnPromotion",
                "ApplyAcceptedItemRequest",
                "TryApplyItemState",
                "ReconcileDedicatedBootstrapItemsInPlace",
                "ReconcileColdWakeupDeckItems",
                "TryApplyNearbyShoreSnapshot",
            })
            {
                Assert(UsesField(Method(items, gated), "ParkedRemoteHand"),
                    "ItemSync." + gated + " must respect ParkedRemoteHand");
            }

            Assert(Calls(Method(items, "TryApplyItemState"), "HasMember"),
                "late hand state cannot unpark an item while its holder is outside this bubble");
            var finishVisual = Method(items, "FinishBootstrapMembershipVisual");
            Assert(finishVisual.Parameters.Any(p => p.Name == "forceRestore") &&
                Calls(finishVisual, "RestoreInteractableLayer") &&
                Calls(finishVisual, "EnsureDynamicColTimer") &&
                Calls(finishVisual, "SyncVisual"),
                "FinishBootstrapMembershipVisual must support forceRestore for parked hands and restore interactable layer, Windicators visual and dynamicColTimer");
        });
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
