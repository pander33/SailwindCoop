using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunKemyDedicatedTests()
    {
        Test("KemyFurniture Dedicated: ModFeatures bit 55, published prefabs, and sink transfer math", () =>
        {
            Assert((ulong)ModFeatures.KemyFurnitureInteractions == (1UL << 55), "Expected KemyFurnitureInteractions on bit 55");
            Assert(ModCapabilityMap.FeatureFlagsForGuid("com.kemy.kemyfurniture") == ModFeatures.KemyFurnitureInteractions,
                "ModCapabilityMap must map com.kemy.kemyfurniture to bit 55");
            Assert(ModCapabilityMap.ClampClientFlags("com.kemy.kemyfurniture", ulong.MaxValue) == ModFeatures.KemyFurnitureInteractions,
                "ClampClientFlags must restrict Kemy to its own bit");

            int mask = KemyPublishedContent.PrefabBit(488) |
                       KemyPublishedContent.PrefabBit(496) |
                       KemyPublishedContent.PrefabBit(497) |
                       KemyPublishedContent.PrefabBit(498);
            Assert(mask == KemyPublishedContent.AllPrefabBits, "Expected 4 published Kemy prefabs to cover AllPrefabBits");
            Assert(KemyPublishedContent.PrefabBit(999) == 0, "Unknown prefab must map to 0");
            Assert(KemyPublishedContent.CanAdvertise(true, true, true) && !KemyPublishedContent.CanAdvertise(true, false, true),
                "CanAdvertise must require exact content + sink + portable pump readiness");

            // Bottle deposits water into empty sink
            var emptySink = new KemySinkTransfer.Contents(0f, KemySinkTransfer.CabinetCapacity, 0);
            var fullBottle = new KemySinkTransfer.Contents(10f, 10f, KemySinkTransfer.Water);
            Assert(KemySinkTransfer.TryPlan(emptySink, fullBottle, KemySinkVessel.Bottle, KemySinkInput.Click, out var deposit),
                "Deposit into empty sink must succeed");
            Assert(Math.Abs(deposit.Sink.Volume - 10f) < 0.001f && deposit.Sink.Liquid == KemySinkTransfer.Water &&
                   deposit.Held.Volume == 0f && deposit.Held.Liquid == 0, "Deposit pair volumes mismatch");

            // Full sink tops up half-full bottle
            var fullSink = new KemySinkTransfer.Contents(60f, KemySinkTransfer.CabinetCapacity, KemySinkTransfer.Water);
            var halfBottle = new KemySinkTransfer.Contents(4f, 10f, KemySinkTransfer.Water);
            Assert(KemySinkTransfer.TryPlan(fullSink, halfBottle, KemySinkVessel.Bottle, KemySinkInput.Click, out var topup),
                "Full sink top-up must succeed");
            Assert(Math.Abs(topup.Sink.Volume - 54f) < 0.001f && Math.Abs(topup.Held.Volume - 10f) < 0.001f,
                "Top-up pair volumes mismatch");

            // Kettle receives water and cools proportionally
            var hotKettle = new KemySinkTransfer.Contents(2f, 6f, KemySinkTransfer.Water, 100f);
            Assert(KemySinkTransfer.TryPlan(fullSink, hotKettle, KemySinkVessel.Kettle, KemySinkInput.LookedKettle, out var kettleFill),
                "LookedKettle fill must succeed");
            Assert(Math.Abs(kettleFill.Held.Volume - 6f) < 0.001f && kettleFill.Held.Heat < 100f,
                "Kettle fill must add 4 units and cool heat");

            // Non-kettle cannot use LookedKettle input
            Assert(!KemySinkTransfer.TryPlan(fullSink, halfBottle, KemySinkVessel.Bottle, KemySinkInput.LookedKettle, out _),
                "LookedKettle input must only accept Kettle");

            // FrameInputs deduplicates same pair in same frame, allows next frame
            var dedup = new KemySinkTransfer.FrameInputs();
            Assert(dedup.Take(10, 1, 2) && !dedup.Take(10, 1, 2) && dedup.Take(10, 1, 3) && dedup.Take(11, 1, 2),
                "FrameInputs dedup contract mismatch");
        });
    }
}
