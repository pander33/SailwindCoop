using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunBetterFishingPrefabAliasTests()
    {
        Test("Better Fishing projection wear: shipped adapter orders mesh and scalar independently",
            VerifyBetterFishingProjectionWearWiring);
        Test("Better Fishing projection wear: either arrival order preserves a worn hook and the correct mesh",
            VerifyBetterFishingProjectionWearOrdering);
        Test("Better Fishing projection wear: an older ordinary pose cannot undo a new server-confirmed swap", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var code = sync.Methods.Single(m => m.Name == "TryApplyItemState").Body.Instructions.ToList();
            int mask = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "KeepNewerRodWear");
            int write = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "ApplyScalarState");
            Assert(mask >= 0 && mask < write,
                "a fresh swap accepted ahead of the ordinary gate can be undone by stale pose health");
            var client = plugin.MainModule.GetType("SailwindCoop.Sync.BetterFishingSwapLureClient");
            Assert(client.Methods.Single(m => m.Name == "TryApply").Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.Name == "ObserveLureProjectionWear"), "the authoritative slot scalar advances the same body's wear witness");

            var rod = new RodWearFixture { Tracked = 10 }; // local high-water ahead of accepted ordinary revision
            rod.Ordinary(4, 0f); rod.Projection(1, 7, 1f); rod.Ordinary(6, 0f);
            Assert(rod.Health == 1f && rod.Active && rod.PoseSamples == 2, "stale N6 contributes pose but not health after P7");
            rod.Ordinary(8, 0f);
            Assert(rod.Health == 0f && !rod.Active && rod.PoseSamples == 3 && rod.Attachments == 1,
                "new N8 wear and pose both apply, without reattaching");
            rod.AppliedSlot = rod.AppliedRod = 0; // bubble route change drops visual metadata only
            rod.Ordinary(7, 1f);
            Assert(rod.Health == 0f && !rod.Active && rod.PoseSamples == 4,
                "a surviving native body keeps its newer wear after route renewal");
            var replacement = new RodWearFixture { Tracked = 10 };
            replacement.Ordinary(6, 1f);
            Assert(replacement.Health == 1f && replacement.Confirmed == 6, "a different body does not inherit the previous wear floor");
        });
        Test("Better Fishing projection wear: same-slot refresh and duplicate do not reattach the lure",
            VerifyBetterFishingProjectionWearRenewal);
        Test("Better Fishing projection wear: a leader's speculative pose does not veto a newly fitted hook",
            VerifyBetterFishingProjectionWearLeader);
        Test("Better Fishing projection wear: recycled id, wrong prefab and missing bodies cannot share a revision", () =>
        {
            var body = new FakeRod(); var replacement = new FakeRod();
            Assert(BetterFishingLureContract.MatchesRodBody(23, body, 23, true, body), "exact rod");
            Assert(!BetterFishingLureContract.MatchesRodBody(24, body, 23, true, body), "id does not match");
            Assert(!BetterFishingLureContract.MatchesRodBody(23, body, 23, false, body), "not this prefab");
            Assert(!BetterFishingLureContract.MatchesRodBody(23, replacement, 23, true, body), "previous body, same id");
            Assert(!BetterFishingLureContract.MatchesRodBody(23, null, 23, true, null), "missing body");
        });
        Test("Better Fishing SwapLureV1: readiness fence gates pending member hands and leader reliable hand flush is wired",
            VerifyBetterFishingSwapLureReadiness);
        Test("TestLureFlushAndSlotWait: leader validates both items then flushes rod and held reliably before SwapLure",
            VerifyBetterFishingSwapLureOrderedFlush);
        Test("Better Fishing shop mesh contract rewrites MakeShopItem mesh copy and rejects branch labels",
            VerifyBetterFishingShopMeshContract);
        Test("Better Fishing shared-world settings are tracked in ModCatalog",
            VerifyBetterFishingModCatalogSettings);
        string package = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_BETTERFISHING_DLL");
        if (string.IsNullOrEmpty(package))
        {
            string installed = Path.Combine(ItemReliabilityTests.GameDirPath(), "BepInEx", "plugins", "BetterFishing", "BetterFishing.dll");
            if (File.Exists(installed)) package = installed;
        }
        if (!string.IsNullOrEmpty(package))
            Test("installed Better Fishing DLL, tools bundle, slot registrations and MakeShopItem IL match the pin",
                () => VerifyBetterFishingPinnedPackage(package));
        else Console.WriteLine("SKIP installed Better Fishing package check: DLL not found");
    }

    private static void VerifyBetterFishingProjectionWearWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var client = plugin.MainModule.GetType("SailwindCoop.Sync.BetterFishingSwapLureClient");
        var apply = client.Methods.Single(m => m.Name == "TryApply").Body.Instructions;
        int decision = apply.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == "PlanRodProjection");
        int healthWrite = apply.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
            i.Operand is FieldReference f && f.Name == "health");
        Assert(decision >= 0 && healthWrite > decision &&
            apply.Skip(decision + 1).Take(healthWrite - decision - 1).Any(i => i.OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch),
            "an older slot visual must not overwrite confirmed ordinary wear on the same rod (unchecked rod.health write)");
        var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var identity = sync.Methods.Single(m => m.Name == "TryGetLureRodRevisions").Body.Instructions;
        bool Reads(IEnumerable<Mono.Cecil.Cil.Instruction> code, string name) =>
            code.Any(i => i.Operand is FieldReference f && f.Name == name);
        bool Calls(IEnumerable<Mono.Cecil.Cil.Instruction> code, string name) =>
            code.Any(i => i.Operand is MethodReference m && m.Name == name);
        Assert(Calls(apply.Take(decision), "TryGetLureRodRevisions") && Calls(identity, "IsCurrentItemEntry") && Calls(identity, "MatchesRodBody") &&
            Reads(identity, "_tombstones") && Reads(identity, "_byInstanceId") && Reads(identity, "Item") &&
            Reads(identity, "InstanceId") && Reads(identity, "PrefabIndex") && Reads(identity, "ConfirmedRodWearRevision"),
            "only a current bound body with the exact id/prefab, never a retired object, can contribute wear");
        Assert(Calls(sync.Methods.Single(m => m.Name == "TryApplyItemState").Body.Instructions, "ObserveConfirmedRodWear") &&
            Calls(sync.Methods.Single(m => m.Name == "ProjectNativeConsumption").Body.Instructions, "ObserveConfirmedRodWear") &&
            sync.Methods.SelectMany(m => m.HasBody ? m.Body.Instructions.AsEnumerable() : Enumerable.Empty<Mono.Cecil.Cil.Instruction>()).Any(i =>
                i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == "ConfirmedRodWearRevision" &&
                i.Previous?.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_0) &&
            Calls(client.Methods.Single(m => m.Name == "PumpProjectionAck").Body.Instructions, "TryGetLureRodRevisions"),
            "accepted wear is recorded, rematerialized bodies start without the previous one's wear, and leader ACK rechecks the body");
    }

    private sealed class RodWearFixture
    {
        public uint Tracked, Confirmed, AppliedSlot, AppliedRod;
        public float Health;
        public int Attachments;
        public bool Active;
        public int PoseSamples;
        public void Ordinary(uint revision, float health)
        {
            Tracked = Math.Max(Tracked, revision);
            ++PoseSamples;
            if (BetterFishingLureContract.KeepNewerRodWear(Confirmed, revision, Health, ref health)) return;
            Confirmed = revision; Health = health; Active = Health > 0f; // Native UpdateHook after ordinary apply.
        }
        public void Projection(uint slot, uint revision, float health)
        {
            if (!BetterFishingLureContract.PlanRodProjection(slot, revision, AppliedSlot, AppliedRod,
                Tracked, Confirmed, out bool attach, out bool setHealth)) return;
            if (attach) Attachments++;
            if (setHealth) { Health = health; Confirmed = revision; }
            Active = Health > 0f;
            AppliedSlot = slot; AppliedRod = revision;
        }
    }

    private static void VerifyBetterFishingProjectionWearOrdering()
    {
        foreach (bool wearFirst in new[] {true, false})
        {
            var rod = new RodWearFixture { Tracked = 5, Health = 1f };
            if (wearFirst) rod.Ordinary(6, 0f);
            rod.Projection(1, 5, 1f);
            if (!wearFirst) rod.Ordinary(6, 0f);
            rod.Projection(1, 5, 1f);
            Assert(rod.Attachments == 1 && rod.AppliedSlot == 1 && rod.Health == 0f && !rod.Active,
                "the delayed spoon mesh must remain fitted but invisible after accepted hook wear");
        }
    }

    private static void VerifyBetterFishingProjectionWearRenewal()
    {
        var rod = new RodWearFixture { Tracked = 4 };
        rod.Projection(1, 5, 1f);
        Assert(rod.Attachments == 0 && rod.AppliedSlot == 0, "don't acknowledge before the exact item is ready");
        rod.Tracked = 5; rod.Projection(1, 5, 1f);
        rod.Tracked = 6; rod.Projection(1, 6, 0f);
        Assert(rod.Attachments == 1 && rod.AppliedRod == 6 && rod.Health == 0f && !rod.Active,
            "a same-slot query can correct wear without allocating another native lure");
        rod.Ordinary(8, .25f); rod.Projection(1, 7, 1f); rod.Projection(1, 6, 0f);
        Assert(rod.Attachments == 1 && rod.AppliedRod == 7 && rod.Health == .25f && rod.Active,
            "even a previously unseen same-slot renewal cannot undo a later authoritative ordinary state");
    }

    private static void VerifyBetterFishingProjectionWearLeader()
    {
        var rod = new RodWearFixture { Tracked = 6 };
        rod.Ordinary(6, 0f);
        rod.Projection(1, 5, 1f);
        rod.Tracked = 10; // locally produced pose/report; the server has not accepted its health
        rod.Projection(2, 7, 1f); rod.Projection(2, 7, 1f);
        Assert(rod.AppliedSlot == 2 && rod.AppliedRod == 7 && rod.Attachments == 2 && rod.Health == 1f && rod.Active,
            "a real swap must enable the new hook, even when the leader is publishing poses ahead of the server");
    }

    private static class FakeLurePrefix
    {
        public static bool Exact(FakeHeld heldItem, FakeRod __instance, FakeVisual ___hookVisuals, ref bool __result) => false;
        public static bool Wrong(FakeHeld heldItem, FakeRod __instance, FakeVisual ___hookVisuals, bool __result) => false;
    }
    private sealed class FakeHeld { }
    private sealed class FakeRod { }
    private sealed class FakeVisual { }

    private static void VerifyBetterFishingLureOuterContract()
    {
        Assert(BetterFishingLureContract.IsOuterPrefix(typeof(FakeLurePrefix).GetMethod("Exact"), typeof(FakeHeld), typeof(FakeRod), typeof(FakeVisual)), "exact outer prefix must be recognized");
        Assert(!BetterFishingLureContract.IsOuterPrefix(typeof(FakeLurePrefix).GetMethod("Wrong"), typeof(FakeHeld), typeof(FakeRod), typeof(FakeVisual)), "changed outer prefix must not be patched by signature guesswork");
        Assert(BetterFishingLureContract.BlockMutation(true, true), "Dedicated transition must veto before native side effects");
        Assert(!BetterFishingLureContract.BlockMutation(true, false), "Solo must pass through");
        Assert(!BetterFishingLureContract.BlockMutation(false, true), "mod-owned synchronization must not be overridden");
        Assert(!BetterFishingLureContract.AllowNativeOrFailClosed(()=>throw new InvalidOperationException(), _=>throw new InvalidOperationException()), "recognised Dedicated exception cannot restore vendor mutation");
        bool nativeResult = true, prefixResult = true;
        Assert(!BetterFishingLureContract.SuppressOuterMutation(ref nativeResult, ref prefixResult) && !nativeResult && !prefixResult,
            "both the mutating vendor prefix and vanilla OnItemClick must be skipped, and OnItemClick must return false so GoPointer does not drop the held lure");
    }

    private static void VerifyBetterFishingSwapLureReadiness()
    {
        // Member ready: tracked, settled gates, confirmed local hand.
        Assert(BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: false, isBubbleMember: true, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: false, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: false,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: false,
            sourceConfirmedLocalHand: true, sourceHolderNetId: 7, localNetId: 7),
            "ready member hand and settled rod must be allowed to submit SwapLureV1");

        // Member with pending pickup/crate gate (e.g. just withdrew hook from crate) must wait safely.
        Assert(!BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: false, isBubbleMember: true, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: false, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: false,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: true,
            sourceConfirmedLocalHand: true, sourceHolderNetId: 7, localNetId: 7),
            "pending source gate on member must wait before sending SwapLureV1");

        // Member without confirmed local hand custody must wait safely.
        Assert(!BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: false, isBubbleMember: true, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: false, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: false,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: false,
            sourceConfirmedLocalHand: false, sourceHolderNetId: 7, localNetId: 7),
            "unconfirmed local hand on member must wait before sending SwapLureV1");

        // Bubble leader with local hand (HolderNetId == 0 or localNetId) passes readiness for reliable flush.
        Assert(BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: true, isBubbleMember: false, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: false, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: false,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: false,
            sourceConfirmedLocalHand: false, sourceHolderNetId: 0, localNetId: 3),
            "bubble leader with locally held lure must pass readiness for reliable hand flush");

        // Deck handover freeze, nailed rod, held rod, or belted rod must be rejected cleanly.
        Assert(!BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: true, isBubbleMember: false, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: true, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: false,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: false,
            sourceConfirmedLocalHand: true, sourceHolderNetId: 3, localNetId: 3),
            "nailed rod cannot enter SwapLureV1");
        Assert(!BetterFishingLureContract.CanSubmitSwapLure(
            isBubbleLeader: true, isBubbleMember: false, rodId: 100, sourceId: 200,
            rodSold: true, rodNailed: false, rodHeld: false, rodInBelt: false, rodInContainer: false, rodPendingDrop: false,
            sourceSold: true, sourceLocallyHeld: true, sourceInBelt: false, sourceInContainer: false, deckAuthorityHeld: true,
            rodHostTracked: true, sourceHostTracked: true, rodGatePending: false, sourceGatePending: false,
            sourceConfirmedLocalHand: true, sourceHolderNetId: 3, localNetId: 3),
            "deck handover freeze must block SwapLureV1");

        // Verify Cecil IL wiring in SailwindCoop.dll.
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var client = plugin.MainModule.GetType("SailwindCoop.Sync.BetterFishingSwapLureClient");
        var tryReq = client.Methods.Single(m => m.Name == "TryRequest");
        Assert(tryReq.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "TryPrepareSwapLureInputs"),
            "BetterFishingSwapLureClient.TryRequest must route through ItemSync.TryPrepareSwapLureInputs");

        var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var prepare = sync.Methods.Single(m => m.Name == "TryPrepareSwapLureInputs");
        var commit = sync.Methods.Single(m => m.Name == "CommitSwapLureFlushedState");
        Assert(prepare.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CanSubmitSwapLure") &&
            prepare.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "HasPendingDynamic") &&
            prepare.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "KnownServerItem") &&
            prepare.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CommitSwapLureFlushedState") &&
            commit.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "RecordHostSentPose") &&
            prepare.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.DeclaringType.Name == "SessionGateway" && mr.Name == "TrySendReliableItemState"),
            "ItemSync.TryPrepareSwapLureInputs must check pending dynamic/spawn readiness, evaluate CanSubmitSwapLure, commit flushed leader state, and flush both leader states via SessionGateway.TrySendReliableItemState");
    }

    private static void VerifyBetterFishingSwapLureOrderedFlush()
    {
        // 1. Revision planning: dirty bumps once skipping 0, settled keeps exact revision, tracked wins over lower entry.
        Assert(BetterFishingLureContract.PlanSwapLureFlushRevision(5u, 5u, semanticChanged: true) == 6u,
            "dirty state bumps revision once");
        Assert(BetterFishingLureContract.PlanSwapLureFlushRevision(6u, 6u, semanticChanged: false) == 6u,
            "already-settled state keeps exact revision without extra bump");
        Assert(BetterFishingLureContract.PlanSwapLureFlushRevision(4u, 7u, semanticChanged: false) == 7u,
            "higher tracked revision wins over stale local entry revision");
        Assert(BetterFishingLureContract.PlanSwapLureFlushRevision(uint.MaxValue, uint.MaxValue, semanticChanged: true) == 1u,
            "revision wrap skips zero");

        // 2. Invalid held produces 0 sends and 0 revision mutations on rod.
        var sentOrder = new List<string>();
        var rodState = new SwapLureLeaderItemFlushState { Revision = 5, TrackedRevision = 5, SentRevision = 5, SemanticChanged = true, SemanticActive = false, Valid = true };
        var badHeld = new SwapLureLeaderItemFlushState { Revision = 2, TrackedRevision = 2, SentRevision = 2, SemanticChanged = false, SemanticActive = false, Valid = false };
        var badRes = BetterFishingLureContract.ExecuteLeaderFlush(ref rodState, ref badHeld,
            rev => { sentOrder.Add("rod:" + rev); return true; },
            rev => { sentOrder.Add("held:" + rev); return true; });
        Assert(!badRes.Ready && badRes.SentCount == 0 && sentOrder.Count == 0 && rodState.Revision == 5 && rodState.SentRevision == 5,
            "invalid held must abort before bumping rod revision or sending rodState");

        // 3. Settled rod (after lost unreliable rev 6 with SemanticActive=true) + dirty held -> unconditionally sends BOTH rod(6) then held(3).
        var settledRod = new SwapLureLeaderItemFlushState { Revision = 6, TrackedRevision = 6, SentRevision = 6, SemanticChanged = false, SemanticActive = true, Valid = true };
        var dirtyHeld = new SwapLureLeaderItemFlushState { Revision = 2, TrackedRevision = 2, SentRevision = 2, SemanticChanged = true, SemanticActive = true, Valid = true };
        var okRes = BetterFishingLureContract.ExecuteLeaderFlush(ref settledRod, ref dirtyHeld,
            rev => { sentOrder.Add("rod:" + rev); return true; },
            rev => { sentOrder.Add("held:" + rev); return true; });
        Assert(okRes.Ready && okRes.SentCount == 2 && okRes.RodRevision == 6 && okRes.SourceRevision == 3 &&
            sentOrder.SequenceEqual(new[] { "rod:6", "held:3" }) &&
            settledRod.SentRevision == 6 && !settledRod.SemanticActive &&
            dirtyHeld.Revision == 3 && dirtyHeld.SentRevision == 3 && !dirtyHeld.SemanticActive,
            "settled rod must still flush reliably before held, sync SentRevision, clear SemanticActive, and return exact sent revisions");

        // 4. Failed send keeps SemanticActive=true and aborts transaction without sending subsequent packets.
        sentOrder.Clear();
        var failRod = new SwapLureLeaderItemFlushState { Revision = 5, TrackedRevision = 5, SentRevision = 5, SemanticChanged = true, SemanticActive = false, Valid = true };
        var okHeld = new SwapLureLeaderItemFlushState { Revision = 2, TrackedRevision = 2, SentRevision = 2, SemanticChanged = false, SemanticActive = false, Valid = true };
        var failRodRes = BetterFishingLureContract.ExecuteLeaderFlush(ref failRod, ref okHeld,
            rev => { sentOrder.Add("rod:" + rev); return false; },
            rev => { sentOrder.Add("held:" + rev); return true; });
        Assert(!failRodRes.Ready && failRodRes.SentCount == 0 && sentOrder.SequenceEqual(new[] { "rod:6" }) &&
            failRod.SemanticActive && failRod.Revision == 5 && failRod.SentRevision == 5,
            "failed rod send must keep settle needed, leave rod revision uncommitted, and not send held");

        sentOrder.Clear();
        var okRod2 = new SwapLureLeaderItemFlushState { Revision = 5, TrackedRevision = 5, SentRevision = 5, SemanticChanged = true, SemanticActive = true, Valid = true };
        var failHeld = new SwapLureLeaderItemFlushState { Revision = 2, TrackedRevision = 2, SentRevision = 2, SemanticChanged = true, SemanticActive = false, Valid = true };
        var failHeldRes = BetterFishingLureContract.ExecuteLeaderFlush(ref okRod2, ref failHeld,
            rev => { sentOrder.Add("rod:" + rev); return true; },
            rev => { sentOrder.Add("held:" + rev); return false; });
        Assert(!failHeldRes.Ready && failHeldRes.SentCount == 1 && sentOrder.SequenceEqual(new[] { "rod:6", "held:3" }) &&
            okRod2.Revision == 6 && okRod2.SentRevision == 6 && !okRod2.SemanticActive &&
            failHeld.SemanticActive && failHeld.Revision == 2 && failHeld.SentRevision == 2,
            "failed held send must keep held settle needed and abort transaction after rod committed");

        // 5. Cecil IL verification: both BuildStateInto & both validations precede TryPlanLeaderFlush and BOTH unconditional sends.
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var prepare = sync.Methods.Single(m => m.Name == "TryPrepareSwapLureInputs");
        var calls = prepare.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();

        int firstBuild = calls.IndexOf("BuildStateInto");
        int secondBuild = calls.LastIndexOf("BuildStateInto");
        int firstCanSend = calls.IndexOf("CanSendReliableItemState");
        int secondCanSend = calls.LastIndexOf("CanSendReliableItemState");
        int planIdx = calls.IndexOf("TryPlanLeaderFlush");
        int firstSend = calls.IndexOf("TrySendReliableItemState");
        int secondSend = calls.LastIndexOf("TrySendReliableItemState");
        int firstCommit = calls.IndexOf("CommitSwapLureFlushedState");
        int secondCommit = calls.LastIndexOf("CommitSwapLureFlushedState");

        Assert(firstBuild >= 0 && secondBuild > firstBuild,
            "TryPrepareSwapLureInputs must build both rodState and held via BuildStateInto");
        Assert(firstCanSend > secondBuild && secondCanSend > firstCanSend && planIdx > secondCanSend,
            "both rodState and held must be built and validated before planning revisions or sending anything");
        Assert(firstSend > planIdx && firstCommit > firstSend && secondSend > firstCommit && secondCommit > secondSend,
            "TryPrepareSwapLureInputs must unconditionally send rodState then held reliably and commit each after send");
        Assert(calls.Count(c => c == "HasPendingDynamic") >= 2 &&
            calls.Count(c => c == "BlocksPendingBoatDropPublication") >= 2 &&
            calls.Count(c => c == "BlockHandoverItemMessage") >= 2,
            "both rod and held check delayed drop, pending drop publication block, and handover");

        var commit = sync.Methods.Single(m => m.Name == "CommitSwapLureFlushedState");
        var commitFields = commit.Body.Instructions
            .Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name)
            .ToList();
        var commitCalls = commit.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
        Assert(commitFields.Contains("Revision") && commitFields.Contains("LastSemantic") &&
            commitFields.Contains("SentRevision") && commitFields.Contains("SemanticActive") &&
            commitCalls.Contains("Observe") && commitCalls.Contains("RecordHostSentPose"),
            "CommitSwapLureFlushedState must sync Revision, LastSemantic, InstrumentEpoch, RecordHostSentPose, SentRevision, and clear SemanticActive");

        var session = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
        var trySend = session.Methods.Single(m => m.Name == "TrySendReliableItemState");
        var trySendCalls = trySend.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
        Assert(trySendCalls.Contains("CanSendReliableItemState") &&
            trySendCalls.Contains("TryWrite") &&
            trySendCalls.Contains("SendWritten") &&
            trySendCalls.Contains("Send"),
            "DedicatedClientSession.TrySendReliableItemState must validate the active cut and transmit via Interactive/ReliableOrdered");

        // 6. #28 Slot QueryId wait window: unified SendSlotQuery, monotonic 1s window, no deadline extension,
        // dormant fallback at 1100ms, early projection at 200ms, cut change, despawn, re-register, send failure, 4096 bound.
        var tracker = new SwapLureSlotQueryTracker();
        var queried = new List<uint>();
        var cutA = new SwapLureQueryCut(session: 10, joinTicket: 1, worldEpoch: 5, bubble: 2, bubbleEpoch: 3, rod: 500);

        // 6a. Tick-initiated query at 0ms, clicks at 100ms and 900ms wait silently without extending deadline or re-querying;
        // click at 1100ms falls back to SlotRevision=0 without re-queuing.
        tracker.OnItemRegistered(500);
        Assert(tracker.TryPumpNext(10, 1, 5, 2, 3, 0.0, id => { queried.Add(id); return true; }) &&
            queried.SequenceEqual(new uint[] { 500 }) && tracker.IsWaiting(500),
            "Tick sends initial QueryId and opens 1s wait window");
        Assert(tracker.EvaluateClick(in cutA, rodHasWear: true, hasSlot: false, 0.1, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Waiting,
            "click at 100ms waits silently without sending second QueryId");
        Assert(tracker.EvaluateClick(in cutA, rodHasWear: true, hasSlot: false, 0.9, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Waiting,
            "click at 900ms still waits and does not extend 0ms deadline");
        Assert(queried.Count == 1, "active wait suppresses repeat queries");
        Assert(tracker.EvaluateClick(in cutA, rodHasWear: true, hasSlot: false, 1.1, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Proceed &&
            !tracker.IsWaiting(500) && tracker.QueuedCount == 0 && queried.Count == 1,
            "click at 1100ms falls back to SlotRevision=0 without re-queuing on every click");
        // Subsequent click on dormant rod after timeout still proceeds without re-querying.
        Assert(tracker.EvaluateClick(in cutA, rodHasWear: true, hasSlot: false, 1.2, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Proceed &&
            queried.Count == 1,
            "dormant rod after timeout proceeds without query spam");

        // 6b. Click-initiated query at 0ms -> click at 100ms waits -> projection arrives at 200ms -> click at 250ms proceeds with slot.
        queried.Clear();
        tracker.OnItemRegistered(501);
        var cut501 = new SwapLureQueryCut(10, 1, 5, 2, 3, 501);
        Assert(tracker.EvaluateClick(in cut501, rodHasWear: true, hasSlot: false, 0.0, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Waiting &&
            queried.SequenceEqual(new uint[] { 501 }) && tracker.IsWaiting(501),
            "first click on queued rod sends prioritized QueryId and enters wait");
        Assert(tracker.EvaluateClick(in cut501, rodHasWear: true, hasSlot: false, 0.1, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Waiting &&
            queried.Count == 1,
            "repeat click at 100ms waits silently");
        tracker.OnProjectionReceived(501);
        Assert(!tracker.IsWaiting(501) &&
            tracker.EvaluateClick(in cut501, rodHasWear: true, hasSlot: true, 0.2, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Proceed &&
            queried.Count == 1,
            "valid projection at 200ms clears wait and allows immediate swap with actual slot");

        // 6c. Cut change, despawn, re-register, and send failure all clear wait entries cleanly.
        queried.Clear();
        tracker.OnItemRegistered(502);
        var cut502 = new SwapLureQueryCut(10, 1, 5, 2, 3, 502);
        Assert(tracker.EvaluateClick(in cut502, rodHasWear: true, hasSlot: false, 10.0, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Waiting,
            "initial click on rod 502 enters wait");
        var cut502NewEpoch = new SwapLureQueryCut(10, 1, 5, 2, 4, 502);
        Assert(tracker.EvaluateClick(in cut502NewEpoch, rodHasWear: true, hasSlot: false, 10.1, id => { queried.Add(id); return true; }) == SwapLureSlotWaitOutcome.Proceed &&
            !tracker.IsWaiting(502),
            "cut change invalidates stale in-flight wait");

        tracker.OnItemRegistered(503);
        var cut503 = new SwapLureQueryCut(10, 1, 5, 2, 3, 503);
        Assert(tracker.EvaluateClick(in cut503, rodHasWear: true, hasSlot: false, 20.0, id => true) == SwapLureSlotWaitOutcome.Waiting && tracker.IsWaiting(503),
            "initial click on rod 503 enters wait");
        tracker.OnItemDespawned(503);
        Assert(!tracker.IsWaiting(503) && tracker.QueuedCount == 0, "despawn clears queued and in-flight wait");

        tracker.OnItemRegistered(504);
        var cut504 = new SwapLureQueryCut(10, 1, 5, 2, 3, 504);
        Assert(tracker.EvaluateClick(in cut504, rodHasWear: true, hasSlot: false, 30.0, id => throw new InvalidOperationException("net")) == SwapLureSlotWaitOutcome.SendFailed &&
            !tracker.IsWaiting(504),
            "failed query send clears in-flight entry and reports SendFailed");

        // 6d. Bounded 4096 table limit on both queued and in-flight maps.
        tracker.Clear();
        for (uint id = 1; id <= 4200; id++) tracker.OnItemRegistered(id);
        Assert(tracker.QueuedCount == SwapLureSlotQueryTracker.MaxEntries, "queued map bounded at 4096");
        for (uint id = 1; id <= 4200; id++)
        {
            var c = new SwapLureQueryCut(1, 1, 1, 1, 1, id);
            tracker.SendSlotQuery(in c, 50.0, _ => true);
        }
        Assert(tracker.InFlightCount == SwapLureSlotQueryTracker.MaxEntries, "in-flight map bounded at 4096");

        // 6e. Cecil IL verification: BetterFishingSwapLureClient routes both TryRequest and Tick through unified SendSlotQuery / SlotQueries.
        var clientType = plugin.MainModule.GetType("SailwindCoop.Sync.BetterFishingSwapLureClient");
        var tryReqCalls = clientType.Methods.Single(m => m.Name == "TryRequest").Body.Instructions
            .Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
        var tickCalls = clientType.Methods.Single(m => m.Name == "Tick").Body.Instructions
            .Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
        Assert(tryReqCalls.Contains("EvaluateClick") && tryReqCalls.Contains("MonotonicNowSeconds") &&
            tickCalls.Contains("TryPumpNext") && tickCalls.Contains("MonotonicNowSeconds") &&
            clientType.Methods.Any(m => m.Name == "SendSlotQuery"),
            "BetterFishingSwapLureClient must route both TryRequest and Tick through unified SendSlotQuery and monotonic SwapLureSlotQueryTracker");
        // The tracker can only distinguish a refused send if its real adapter returns the
        // dispatcher result. A void Send followed by true masks a disconnected peer.
        var querySender = clientType.Methods.Single(m => m.Name == "SendSlotQuery");
        Assert(querySender.Body.Instructions.Any(i => i.Operand is MethodReference m &&
            m.Name == "TrySendSwapLureSlotQuery" && m.ReturnType.FullName == "System.Boolean"),
            "QueryId must return actual qualified dispatch result, not unconditional success after void Send");
        var sessionQuery = session.Methods.Single(m => m.Name == "TrySendSwapLureSlotQuery");
        var queryCalls = sessionQuery.Body.Instructions.Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name).ToList();
        Assert(queryCalls.Contains("get_IsConnected") && queryCalls.Contains("get_HasPublishedWorldSession") &&
            queryCalls.Contains("get_SessionId") && queryCalls.Contains("get_JoinTicket") && queryCalls.Contains("get_WorldEpoch") &&
            queryCalls.Contains("get_ActiveBubbleId") && queryCalls.Contains("get_ActiveBubbleEpoch") && queryCalls.Contains("get_Dedicated") &&
            queryCalls.Contains("Equals") && queryCalls.Contains("CanSendScopedMessage") && queryCalls.Contains("Send"),
            "qualified QueryId dispatch must require a connected published session and exact cut before queueing: " + string.Join(", ", queryCalls));
        tracker.Clear();
        var refusedCut = new SwapLureQueryCut(10, 1, 5, 2, 3, 505);
        tracker.OnItemRegistered(505);
        Assert(tracker.EvaluateClick(in refusedCut, true, false, 60.0, _ => false) == SwapLureSlotWaitOutcome.SendFailed &&
            !tracker.IsWaiting(505), "refused dispatch must not open a false wait on click");
        tracker.OnItemRegistered(505);
        Assert(!tracker.TryPumpNext(10, 1, 5, 2, 3, 60.1, _ => false) && !tracker.IsWaiting(505),
            "refused background dispatch must not open a false wait");        Assert(refusedCut.Equals(new SwapLureQueryCut(10, 1, 5, 2, 3, 505)) &&
            !refusedCut.Equals(new SwapLureQueryCut(11, 1, 5, 2, 3, 505)) &&
            !refusedCut.Equals(new SwapLureQueryCut(10, 2, 5, 2, 3, 505)) &&
            !refusedCut.Equals(new SwapLureQueryCut(10, 1, 6, 2, 3, 505)) &&
            !refusedCut.Equals(new SwapLureQueryCut(10, 1, 5, 4, 3, 505)) &&
            !refusedCut.Equals(new SwapLureQueryCut(10, 1, 5, 2, 4, 505)),
            "session, ticket, world, bubble and bubble epoch are all part of an exact query cut");
        tracker.OnItemRegistered(505);
        Assert(tracker.EvaluateClick(in refusedCut, true, false, 70.0, _ => true) == SwapLureSlotWaitOutcome.Waiting &&
            tracker.EvaluateClick(in refusedCut, true, false, 70.9, _ => false) == SwapLureSlotWaitOutcome.Waiting &&
            tracker.EvaluateClick(in refusedCut, true, false, 71.1, _ => false) == SwapLureSlotWaitOutcome.Proceed,
            "after a refused dispatch, a later accepted query opens only its own bounded wait window");
    }
    private static void VerifySwapLureGrantFence()
    {
        Assert(!SwapLureGrantFence.Retire(1,1,false,true,7,7,false), "matching current hand may wait for the local pointer");
        Assert(SwapLureGrantFence.Retire(1,2,false,true,8,7,false), "delayed grant after transfer cannot capture the new holder's item");
        Assert(SwapLureGrantFence.Retire(1,2,false,false,0,7,false), "new revision wins even when no native holder exists yet");
        Assert(SwapLureGrantFence.Retire(1,1,false,true,0,7,false), "equal revision with contradictory placement is not a grant");
        Assert(SwapLureGrantFence.Retire(1,1,false,true,7,7,true), "belt or attachment cannot be moved by delayed grant");
        Assert(SwapLureGrantFence.Retire(1,1,true,false,0,7,false), "tombstone retires the wait permanently");
        var ledger=new ClientItemLedger();
        Assert(ledger.TryAcceptSnapshot(24,1,0,0,true)&&ledger.MarkTombstone(24,1)&&!ledger.TryAcceptSnapshot(24,1,0,0,true,explicitRestore:false)&&ledger.IsTombstoned(24), "delayed grant is a fresh identity, never an explicit tombstone revival");
        Assert(SwapLureGrantFence.WaitForNativeReady(true,false,true)&&SwapLureGrantFence.WaitForNativeReady(true,true,false)&&!SwapLureGrantFence.WaitForNativeReady(true,true,true), "temporary baseline or coordinates must permit later grant application");
        Assert(SwapLureGrantFence.IsPrivateHandGrant(true,true,true,7,7,7,0,true,true)&&!SwapLureGrantFence.IsPrivateHandGrant(true,true,false,7,7,7,0,true,true), "delayed private grant keeps its reserved shape without a pending ACK; observer is not private");
    }
    private static void VerifySwapLureAckFairness()
    {
        uint[] rods=Enumerable.Range(1,64).Select(x=>(uint)x).ToArray();
        var sent=new Dictionary<uint,float>();
        for(int i=0;i<64;i++)
        {
            float now=i/10f;uint next=BetterFishingLureContract.NextProjectionAck(rods,sent,now,3f);
            Assert(next!=0&&!sent.ContainsKey(next),"every unsent rod must precede repeat even after first retries become eligible");
            sent[next]=now;
        }
        uint retry=BetterFishingLureContract.NextProjectionAck(rods,sent,6.4f,3f);
        Assert(retry==rods[0]&&sent.Count==64,"all 64 rods receive a first attempt; then retry oldest");
        Assert(BetterFishingLureContract.NextProjectionAck(new[]{rods[63]},sent,6.4f,3f)==0,"exact per-rod retry delay retained");
    }
    private static class FakeAsyncItems
    {
        public static object EmptyCrate {get;set;} public static object SealingNails {get;set;}
        public static object SpoonLure {get;set;} public static object SwimbaitLure {get;set;} public static object TopwaterLure {get;set;}
        public static object CrateSpoonLures {get;set;} public static object CrateSwimbaitLures {get;set;} public static object CrateTopwaterLures {get;set;}
    }
    private static class PoisonedItems
    {
        static PoisonedItems() { throw new Exception("must never execute while binding readiness"); }
    }
    private static void VerifyBetterFishingDeferredAssetReadiness()
    {
        Assert(BetterFishingAssetReadiness.Bind(typeof(PoisonedItems),typeof(object))==null,"reject cctor-bearing type before field read");
        var fields=BetterFishingAssetReadiness.Bind(typeof(FakeAsyncItems),typeof(object));
        Assert(fields!=null&&fields.Length==8,"bind only cctor-free backing storage");
        foreach(var f in fields)f.SetValue(null,null);
        for(int i=0;i<fields.Length;i++)
        {
            Assert(!BetterFishingAssetReadiness.TryRead(fields,x=>x!=null,out _),"must not install after partial async asset completion");
            fields[i].SetValue(null,new object());
        }
        Assert(BetterFishingAssetReadiness.TryRead(fields,x=>x!=null,out var ready)&&ready.Length==8,"all eight loaded assets enable deferred initialization");
        foreach(var f in fields)f.SetValue(null,null);
    }
    private sealed class FakeBfMesh { }
    private sealed class FakeBfMeshFilter
    {
        public FakeBfMesh mesh { get; set; }
        public FakeBfMesh sharedMesh { get; set; }
    }
    private sealed class FakeBfGameObject
    {
        public FakeBfGameObject(string name) { }
        public T AddComponent<T>() => default;
        public T GetComponent<T>() => default;
    }

    private static List<CodeInstruction> BuildFakeMakeShopItemBody()
    {
        var ctor = typeof(FakeBfGameObject).GetConstructor(new[] { typeof(string) });
        var addFilter = typeof(FakeBfGameObject).GetMethod(nameof(FakeBfGameObject.AddComponent)).MakeGenericMethod(typeof(FakeBfMeshFilter));
        var getFilter = typeof(FakeBfGameObject).GetMethod(nameof(FakeBfGameObject.GetComponent)).MakeGenericMethod(typeof(FakeBfMeshFilter));
        var getMesh = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.mesh)).GetGetMethod();
        var setMesh = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.mesh)).GetSetMethod();
        return new List<CodeInstruction>
        {
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Newobj, ctor),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Stloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, addFilter),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Stloc_1),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_1),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getFilter),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getMesh),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, setMesh),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc_0),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ret),
        };
    }

    private static void VerifyBetterFishingShopMeshContract()
    {
        var getShared = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.sharedMesh)).GetGetMethod();
        var setShared = typeof(FakeBfMeshFilter).GetProperty(nameof(FakeBfMeshFilter.sharedMesh)).GetSetMethod();

        var body = BuildFakeMakeShopItemBody();
        Assert(BetterFishingShopMeshContract.TryUseSharedShopMesh(body, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out var rewritten),
            "valid MakeShopItem body must rewrite");
        Assert(Equals(rewritten[9].operand, getShared) && Equals(rewritten[10].operand, setShared),
            "rewritten MakeShopItem body must swap get_mesh/set_mesh to get_sharedMesh/set_sharedMesh");

        // Reject branch labels landing directly on get_mesh or set_mesh.
        var labeled = BuildFakeMakeShopItemBody();
        labeled[9].labels.Add(new Label());
        Assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(labeled, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out _),
            "branch target on get_mesh must be rejected");
        labeled = BuildFakeMakeShopItemBody();
        labeled[10].labels.Add(new Label());
        Assert(!BetterFishingShopMeshContract.TryUseSharedShopMesh(labeled, typeof(FakeBfGameObject), typeof(FakeBfMeshFilter), out _),
            "branch target on set_mesh must be rejected");

        // Reject wrong version or missing file.
        Assert(!BetterFishingShopMeshContract.IsReleasedBuild(new Version(1, 7, 3), BetterFishingPrefabAliases.Module172, "nonexistent.dll"),
            "wrong version must fail IsReleasedBuild");
    }

    private static void VerifyBetterFishingModCatalogSettings()
    {
        var expected = new[]
        {
            new[] { "Settings", "Remove crateable whole fish from stores" },
            new[] { "Settings", "Adjust salt price" },
            new[] { "Settings", "Adjust stove efficiency" },
            new[] { "Fish Price Multipliers", "templefish" },
            new[] { "Fish Price Multipliers", "sunspot fish" },
            new[] { "Fish Price Multipliers", "tuna" },
            new[] { "Fish Price Multipliers", "blue shimmertail" },
            new[] { "Fish Price Multipliers", "salmon" },
            new[] { "Fish Price Multipliers", "eel" },
            new[] { "Fish Price Multipliers", "blackfin hunter" },
            new[] { "Fish Price Multipliers", "trout" },
            new[] { "Fish Price Multipliers", "north fish" },
            new[] { "Fish Price Multipliers", "swamp snapper" },
            new[] { "Fish Price Multipliers", "blue bubbler" },
            new[] { "Fish Price Multipliers", "fire fish" },
            new[] { "Fish Price Multipliers", "gold albacore" },
        };
        foreach (var entry in expected)
            Assert(ModCatalog.FindRule(ModCatalog.BetterFishingGuid, entry[0], entry[1]) != null,
                "missing Better Fishing ModCatalog setting: [" + entry[0] + "] " + entry[1]);

        var diffs = ModCatalog.CompareSettings(
            new[] { new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "true" } },
            new[] { new ModSetting { Guid = ModCatalog.BetterFishingGuid, Section = "Settings", Key = "Adjust salt price", Value = "false" } });
        Assert(diffs.Count == 1, "Better Fishing setting mismatch must be detected");
    }

    private static void VerifyBetterFishingPinnedPackage(string path)
    {
        using var hash = SHA256.Create();
        string HexHash(string file)
        {
            using var stream = File.OpenRead(file);
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
        }
        Assert(new FileInfo(path).Length == 62976 &&
            HexHash(path) == "21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3",
            "installed Better Fishing DLL hash differs from the pinned stock package");
        string folder = Path.GetDirectoryName(path);
        string bundle = Path.Combine(folder, "Assets", "tools_bundle");
        if (!File.Exists(bundle)) bundle = Path.Combine(folder, "tools_bundle");
        Assert(new FileInfo(bundle).Length == 23089847 &&
            HexHash(bundle) == "456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E",
            "installed Better Fishing tools bundle hash differs from the pinned stock package");
        Assert(BetterFishingLureContract.IsQualifiedToolsBundle(bundle), "production lure qualification checks the pinned tools bundle");
        using var gameMod = AssemblyDefinition.ReadAssembly(path);
        Assert(gameMod.MainModule.Mvid == new Guid("1158c116-ff6f-4aeb-9ac4-af57afcecc8f"), "the pin is for a different native module");
        Assert(BetterFishingShopMeshContract.IsReleasedBuild(BetterFishingPrefabAliases.Version172, gameMod.MainModule.Mvid, path),
            "IsReleasedBuild must accept the official Better Fishing 1.7.2 DLL");
        var serializer = gameMod.MainModule.GetType("BetterFishing.LurePatches").NestedTypes.Single(t => t.Name == "SaveablePrefabPatches");
        bool FieldAccess(string method, Mono.Cecil.Cil.Code instruction) =>
            serializer.Methods.Single(x => x.Name == method).Body.Instructions.Any(i => i.OpCode.Code == instruction &&
                i.Operand is FieldReference f && f.FullName == "System.Single SavePrefabData::extraValue0");
        var lureCtor = gameMod.MainModule.GetType("BetterFishing.Lure").Methods.Single(m => m.Name == ".cctor");
        var ids = lureCtor.Body.Instructions.Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == "Lure").Select(i => (float)i.Previous.Operand).ToArray();
        Assert(FieldAccess("SaveLure", Mono.Cecil.Cil.Code.Stfld) && FieldAccess("LoadLure", Mono.Cecil.Cil.Code.Ldfld) &&
            ids.SequenceEqual(new[] { 1f, 2f, 3f }), "native fitted-lure save representation differs");
        var items = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.Items");
        Assert(!items.Methods.Any(m=>m.Name==".cctor")&&BetterFishingAssetReadiness.Names.All(name=>items.Fields.Any(f=>f.Name=="<"+name+">k__BackingField"&&f.IsStatic&&f.FieldType.FullName=="UnityEngine.GameObject")),
            "verified stock readiness reads only cctor-free direct asset backing fields");
        var loader=gameMod.MainModule.Types.Single(t=>t.FullName=="BetterFishing.AssetLoader").NestedTypes.Single(t=>t.Name.StartsWith("<LoadAssets>"));
        var writes=loader.Methods.Single(m=>m.Name=="MoveNext").Body.Instructions.ToList();
        int initialized=writes.FindIndex(i=>i.Operand is MethodReference m&&m.DeclaringType.FullName=="BetterFishing.Items"&&m.Name=="Initialize");
        Assert(initialized>=0&&BetterFishingAssetReadiness.Names.All(name=>{int write=writes.FindIndex(i=>i.Operand is MethodReference m&&m.Name=="set_"+name);return write>=0&&write<initialized;}),
            "async loader assigns all assets before synchronous native Initialize");
        var lureType=gameMod.MainModule.Types.Single(t=>t.FullName=="BetterFishing.Lure");
        Assert(lureType.Methods.Single(m=>m.Name==".cctor").Body.Instructions.Any(i=>i.Operand is MethodReference m&&m.DeclaringType.FullName=="BetterFishing.Items"&&m.Name=="get_SpoonLure"),
            "real static constructor reads loaded assets; early detour is dangerous");
        var register = gameMod.MainModule.Types.Single(t => t.Name == "PrefabLoadingPatches")
            .NestedTypes.Single(t => t.Name == "PrefabDirectoryPatches").Methods.Single(m => m.Name == "Prefix");
        var slots = new Dictionary<int, string> {
            { 800, "EmptyCrate" }, { 802, "SealingNails" },
            { 803, "SpoonLure" }, { 804, "SwimbaitLure" },
            { 805, "TopwaterLure" }, { 806, "CrateSpoonLures" },
            { 807, "CrateSwimbaitLures" }, { 808, "CrateTopwaterLures" },
        };
        foreach (var row in slots)
        {
            Assert(items.Fields.Any(f => f.IsStatic && f.Name == "<" + row.Value + ">k__BackingField" &&
                f.FieldType.FullName == "UnityEngine.GameObject"), "stock Items field differs: " + row.Value);
            Assert(register.Body.Instructions.Any(i => i.Operand is MethodReference getter &&
                getter.Name == "get_" + row.Value && i.Previous?.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4 &&
                (int)i.Previous.Operand == row.Key && i.Next?.OpCode == Mono.Cecil.Cil.OpCodes.Stelem_Ref),
                "stock directory must store the exact Items reference in slot " + row.Key);
        }
        var outer = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.LurePatches")
            .NestedTypes.Single(t => t.Name == "ShipItemFishingRodPatches").Methods.Single(m => m.Name == "AttachHookType");
        Assert(outer.IsStatic && outer.ReturnType.FullName == "System.Boolean" &&
               outer.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(new[] { "PickupableItem", "ShipItemFishingRod", "UnityEngine.GameObject", "System.Boolean&" }),
            "outer Harmony prefix signature differs from the native guard contract");
        var calls = outer.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToArray();
        Assert(calls.Contains("SwappingLures") && calls.Contains("StartCoroutine") && calls.Contains("AttachLure") && calls.Contains("DestroyItem"),
            "outer method must still own all destructive and visual effects; the coroutine-only guard is insufficient");
        var spawner = gameMod.MainModule.Types.Single(t => t.FullName == "BetterFishing.AddShopItems");
        var makeShop = spawner.Methods.Single(m => m.Name == "MakeShopItem" && m.Parameters.Count == 5);
        Assert(makeShop.Body.Instructions.Count(i => i.Operand is MethodReference mr && mr.Name == "get_mesh") == 1 &&
               makeShop.Body.Instructions.Count(i => i.Operand is MethodReference mr && mr.Name == "set_mesh") == 1,
            "official Better Fishing 1.7.2 MakeShopItem must have the expected single mesh getter/setter pair");
    }
}
