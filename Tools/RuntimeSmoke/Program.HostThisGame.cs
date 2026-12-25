using System.IO;
using System.Linq;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunHostThisGameTests(string root)
    {
        RunOwnerPersonalOverlayTests();
        M4OwnerControlsTests.RunHostThisGame(Test);
        EmbeddedRelayGuestRouteTests.RunScope(Test);
        RunRouterPortTests();
        RunOpenToInternetTests();
        Test("HostThisGame T01: disposing an unpublished slot preserves the original bytes", () => TestUnpublishedHostSlot(root));
        RunHostedSlotBackupTests(root);
        RunHostedSlotLinkTests(root);
        Test("HostThisGame T19: lure outer guard accepts only the native prefix signature", VerifyBetterFishingLureOuterContract);
        Test("HostThisGame T19: delayed hand grant cannot steal a newer item", VerifySwapLureGrantFence);
        Test("HostThisGame T19: fair projection ACK pumping over 64 rods", VerifySwapLureAckFairness);
        Test("Better Fishing deferred patch initialization waits for all async assets", VerifyBetterFishingDeferredAssetReadiness);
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
