using System.IO;
using System.Linq;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunHostThisGameTests(string root)
    {
        RunHostThisGameFlowTests(root);
        RunSaveMigrationTests();
        RunOwnerPersonalOverlayTests();
        RunPrintedReceiptTests(root);
        RunLegacyGuestCharacterTests(root);
        M4OwnerControlsTests.RunHostThisGame(Test);
        EmbeddedRelayGuestRouteTests.RunScope(Test);
        RunRouterPortTests();
        RunOpenToInternetTests();
        Test("HostThisGame T01: disposing an unpublished slot preserves the original bytes", () => TestUnpublishedHostSlot(root));
        RunHostedSlotBackupTests(root);
        RunHostedSlotLinkTests(root);
        RunHostedSlotWriteBackTests(root);
        RunHostedSlotPromptTests(root);
        RunHostedWorldRetentionTests(root);
        Test("HostThisGame T17: original native freight stays tracked and published after demotion", VerifyNativeFreightContinuation);
        Test("HostThisGame T17: two native issues survive journal rebuilds, dedup and partial manifests", VerifyNativeFreightIssueState);
        Test("HostThisGame T19: lure outer guard accepts only the native prefix signature", VerifyBetterFishingLureOuterContract);
        Test("HostThisGame T19: delayed hand grant cannot steal a newer item", VerifySwapLureGrantFence);
        Test("HostThisGame T19: fair projection ACK pumping over 64 rods", VerifySwapLureAckFairness);
        Test("Better Fishing deferred patch initialization waits for all async assets", VerifyBetterFishingDeferredAssetReadiness);
        RunJoinRefreshClientTests();
    }

    private static void VerifyNativeFreightContinuation()
    {
        using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        Mono.Cecil.MethodDefinition Find(string name, string method) => plugin.MainModule.Types
            .Single(t => t.Name == name).Methods.Single(m => m.Name == method);
        bool Calls(Mono.Cecil.MethodDefinition m, string name) =>
            m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference call && call.Name == name);
        var postRegister = Find("MissionSync", "OnMissionRegisterGood");
        Assert(Calls(postRegister, "TrackFreight") && !Calls(postRegister, "IsBubbleLeader"),
            "native register-good callback must reach the original issuance after demotion");
        var track = Find("MissionSync", "TrackFreight");
        Assert(Calls(track, "IsBubbleLeader") && Calls(track, "SendCrewMissionSnapshot"),
            "only a leader can start its issue; the already submitted original continues");
        var spawn = Find("ItemSync", "BroadcastSpawn");
        Assert(Calls(spawn, "FreightFor") && Calls(spawn, "FreightSlotFor") && Calls(spawn, "MarkFreightSent"),
            "wire preserves the captured acceptance slot and records actual publication");
        var scan = plugin.MainModule.Types.Single(t => t.Name == "ItemSync").Methods.Single(m =>
            m.Name == "RefreshItems" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.Name == "RefreshBuffers");
        bool AppliesBaselinePolicy(Mono.Cecil.MethodDefinition m) => m.Body.Instructions.Any(i =>
            i.Operand is Mono.Cecil.MethodReference call && call.DeclaringType.Name == "NativeFreightBaseline" && call.Name == "Includes");
        Assert(AppliesBaselinePolicy(scan) && AppliesBaselinePolicy(spawn),
            "initial scan and outgoing spawn must not classify newly issued bound crates as saved baseline items");
        Assert(Calls(scan, "HasUnpublishedFreight") && Calls(Find("ItemSync", "PruneUnsharedItems"), "ProtectNativeFreight"),
            "normal item scan publishes original freight while a member and protects pending crates from peer manifests");
    }

    private static void VerifyNativeFreightIssueState()
    {
        var crew = System.Guid.NewGuid();
        var otherCrew = System.Guid.NewGuid();
        var state = new NativeFreightIssuance<object, object>();
        var original = new object();
        var second = new object();
        state.Begin(original, crew);
        state.Begin(second, crew);
        var issue = state.FindIssue(original, crew);
        var secondIssue = state.FindIssue(second, crew);
        var crate = new object();
        state.Track(issue, crate);
        Assert(state.FindGood(crate, crew) == null, "unsubmitted issue cannot author any cargo");
        issue.Submit(0);
        secondIssue.Submit(1);
        for (int i = 0; i < 3; i++)
            state.Track(issue, new object());
        // The native slot is rebuilt while the original coroutine is alive.
        var rebuilt = new object();
        Assert(state.FindIssue(rebuilt, crew) == null && state.FindIssue(original, crew) == issue,
            "replacement journal row is not the author");
        issue.Submit(4); // the original acceptance slot must not be overwritten
        state.Track(issue, crate);
        state.Track(issue, crate); // repeated callback for the same object
        state.Track(secondIssue, new object());
        for (int i = 4; i < 10; i++) state.Track(issue, new object());
        var tracked = state.FindGood(crate, crew);
        // A mission can be accepted while the initial item scan is still settling.
        // New mission goods are not world baseline items, even if they were seen
        // in that sweep. A genuine old item retains its original classification.
        Assert(!NativeFreightBaseline.Includes(true, tracked.Issue.Id) &&
            NativeFreightBaseline.Includes(true, System.Guid.Empty) &&
            !NativeFreightBaseline.Includes(false, System.Guid.Empty), "native issue is not part of the bootstrap baseline");
        Assert(issue.RegisteredCount == 10 && secondIssue.RegisteredCount == 1 &&
            tracked.Issue.Id != secondIssue.Id && tracked.Issue.Slot == 0 &&
            state.FindGood(crate, otherCrew) == null, "distinct issues count exactly, keep their slot and scope");
        Assert(tracked.ProtectFromPrune(false, false) && tracked.PendingPublication, "unsent crate survives partial manifest");
        tracked.MarkSent();
        Assert(tracked.Sent && !tracked.PendingPublication && tracked.ProtectFromPrune(false, false), "sent is not an authority acknowledgement");
        Assert(!tracked.ProtectFromPrune(true, false) && !tracked.ProtectFromPrune(false, false),
            "acknowledged crate resumes normal manifest rules");
        var extra = new object();
        state.Track(issue, extra);
        Assert(state.FindGood(extra, crew).Issue.Id == issue.Id && issue.RegisteredCount == 11,
            "overflow remains tagged so the server takes it back rather than minting ordinary stock");
        Assert(!state.FindGood(extra, crew).ProtectFromPrune(false, true),
            "explicit retirement/takeback ends manifest protection");
    }
    private static void TestUnpublishedHostSlot(string root)
    {
        string target = Path.Combine(root, "host-t01-slot.save");
        byte[] original = { 0, 17, 255, 42, 0 };
        byte[] replacement = { 8, 9, 10 };
        File.WriteAllBytes(target, original);

        using (var staged = AtomicSaveFile.PreparedSlot.Stage(target, keepPersonalBytes: true, source =>
        {
            Assert(source.SequenceEqual(original), "staging must read the exact slot bytes");
            return replacement;
        }, preserveBackup: true))
        {
            Assert(File.ReadAllBytes(target).SequenceEqual(original), "staging must not publish the slot");
            Assert(Directory.GetFiles(root, "host-t01-slot.save.*.tmp").Length == 1, "the replacement must be staged");
        }

        Assert(File.ReadAllBytes(target).SequenceEqual(original), "disposing without Publish must preserve every byte");
        Assert(!File.Exists(target + ".bak"), "cancelled staging must not publish a backup");
        Assert(Directory.GetFiles(root, "host-t01-slot.save.*.tmp").Length == 0, "disposal must remove the staged file");
    }
}
