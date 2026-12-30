using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    [Flags]
    // The first 16 values are frozen in manifests and markers of released worlds. Readers up to plugin 0.20.0
    // refuse a manifest mask above 65535 and any marker line they do not know, so a wider value is also a
    // downgrade fence. Append only; the durable name of a feature is its marker line, not its number.
    public enum DurableWorldFeatures : uint
    {
        None = 0,
        RescueV1 = 1,
        NativeLampSocketsV1 = 2,
        RescueNativeEffectsV1 = 4,
        NativeWallsV1 = 8,
        HandTransfersV1 = 16,
        NativeConsumptionV1 = 32,
        NativeWaterV1 = 64,
        DeckCharts = 128,
        ScopedAuthorityV1 = 256,
        CompleteNativeConsumptionV1 = 512,
        NativeShelfCheckoutV1 = 1024,
        StrangeMushroomDeliveryV1 = 2048,
        AtomicIntentV1 = 4096,
        AtomicCatalogClosureV1 = 8192,
        PaidVesselServiceV1 = 16384,
        ModWorldOperationsV1 = 32768,
        DiceMatchesV1 = 65536,
        SwapLureV1 = 131072,
        SealCrateV1 = 262144,
        AdminWorkbenchV1 = 524288,
        AdminQuarantineV1 = 1048576,
        AdminLabV1 = 2097152, // genesis-only; never promotable into an ordinary world.
        AdminPlayerVesselMoveV1 = 4194304,
        AdminWalletV1 = 8388608,
        GalleyPotV1 = 1u << 24,
        VirtualCrewPayrollV1 = 1u << 25,
        CargoBatchCreditV1 = 1u << 26,
        PlayerHomeDeedsV1 = 1u << 27,
        OpenWorldRentalsV1 = 1u << 28,
        VittlesScopedItemsV1 = 1u << 29,
        RentalReturnBasisV1 = 1u << 30,
        RadKnifeWoodV1 = 1u << 31,
    }

    /// <summary>
    /// Required features must be admitted by the reader before replay. Opcode IDs alone are not
    /// a downgrade guard: older replay routers treated unknown extension kinds as optional.
    /// </summary>
    internal static class DurableWorldLayout
    {
        internal const string FeatureSidecar = "wst8_features";
        // Keep the verified on-disk read bounded as more short optional feature stamps coexist.
        // Historical bytes and feature values do not change; old readers refuse newer stamps.
        internal const int MaxMarkerBytes = 512;
        private const string Baseline = "WST8\n";
        private const string Rescue = "DURABLE-RESCUE-1\n";
        private const string NativeLampSockets = "NATIVE-LAMP-SOCKETS-1\n";
        private const string RescueEffects = "DURABLE-RESCUE-NATIVE-EFFECTS-1\n";
        private const string NativeWalls = "NATIVE-WALLS-1\n";
        private const string HandTransfers = "HAND-TRANSFERS-1\n";
        private const string NativeConsumption = "NATIVE-CONSUMPTION-1\n";
        private readonly struct FeatureStamp
        {
            internal readonly DurableWorldFeatures Feature;
            internal readonly string Marker;
            internal FeatureStamp(DurableWorldFeatures feature, string marker) { Feature = feature; Marker = marker; }
        }

        private static readonly FeatureStamp[] Markers =
        {
            new FeatureStamp(DurableWorldFeatures.RescueV1, Rescue),
            new FeatureStamp(DurableWorldFeatures.NativeLampSocketsV1, NativeLampSockets),
            new FeatureStamp(DurableWorldFeatures.RescueNativeEffectsV1, RescueEffects),
            new FeatureStamp(DurableWorldFeatures.NativeWallsV1, NativeWalls),
            new FeatureStamp(DurableWorldFeatures.HandTransfersV1, HandTransfers),
            new FeatureStamp(DurableWorldFeatures.NativeConsumptionV1, NativeConsumption),
            new FeatureStamp(DurableWorldFeatures.NativeWaterV1, "NATIVE-WATER-1\n"),
            new FeatureStamp(DurableWorldFeatures.DeckCharts, "PUBLIC-DECK-CHARTS-1\n"),
            new FeatureStamp(DurableWorldFeatures.ScopedAuthorityV1, "SCOPED-AUTHORITY-1\n"),
            new FeatureStamp(DurableWorldFeatures.CompleteNativeConsumptionV1, "COMPLETE-NATIVE-CONSUMPTION-1\n"),
            new FeatureStamp(DurableWorldFeatures.NativeShelfCheckoutV1, "NATIVE-SHELF-CHECKOUT-1\n"),
            new FeatureStamp(DurableWorldFeatures.StrangeMushroomDeliveryV1, "STRANGE-MUSHROOM-DELIVERY-1\n"),
            new FeatureStamp(DurableWorldFeatures.AtomicIntentV1, "ATOMIC-INTENT-1\n"),
            new FeatureStamp(DurableWorldFeatures.AtomicCatalogClosureV1, "ATOMIC-CATALOG-CLOSURE-1\n"),
            new FeatureStamp(DurableWorldFeatures.PaidVesselServiceV1, "PAID-VESSEL-SERVICE-1\n"),
            new FeatureStamp(DurableWorldFeatures.ModWorldOperationsV1, "MOD-WORLD-OPERATIONS-1\n"),
            new FeatureStamp(DurableWorldFeatures.DiceMatchesV1, "DICE-MATCHES-1\n"),
            new FeatureStamp(DurableWorldFeatures.SwapLureV1, "SWAP-LURE-1\n"),
            new FeatureStamp(DurableWorldFeatures.SealCrateV1, "BF-SEAL-1\n"),
            new FeatureStamp(DurableWorldFeatures.AdminWorkbenchV1, "ADMIN-WORKBENCH-1\n"),
            new FeatureStamp(DurableWorldFeatures.AdminQuarantineV1, "AWQ1\n"),
            new FeatureStamp(DurableWorldFeatures.AdminLabV1, "LAB-1\n"),
            new FeatureStamp(DurableWorldFeatures.AdminPlayerVesselMoveV1, "APVM1\n"),
            new FeatureStamp(DurableWorldFeatures.AdminWalletV1, "AWL1\n"),
            new FeatureStamp(DurableWorldFeatures.GalleyPotV1, "GAL1\n"),
            new FeatureStamp(DurableWorldFeatures.VirtualCrewPayrollV1, "VCP1\n"),
            new FeatureStamp(DurableWorldFeatures.CargoBatchCreditV1, "CB1\n"),
            new FeatureStamp(DurableWorldFeatures.PlayerHomeDeedsV1, "PHD1\n"),
            new FeatureStamp(DurableWorldFeatures.OpenWorldRentalsV1, "RNT1\n"),
            new FeatureStamp(DurableWorldFeatures.VittlesScopedItemsV1, "VIT1\n"),
            new FeatureStamp(DurableWorldFeatures.RentalReturnBasisV1, "RNB1\n"),
            new FeatureStamp(DurableWorldFeatures.RadKnifeWoodV1, "RKW1\n"),
        };

        // Features that may first be elected on an already playable world, in any order. The disk downgrade
        // fence may lead an older checkpoint by any of them, but never trail a checkpoint.
        internal const DurableWorldFeatures Promotable = DurableWorldFeatures.ModWorldOperationsV1 | DurableWorldFeatures.DiceMatchesV1 | DurableWorldFeatures.SwapLureV1 | DurableWorldFeatures.SealCrateV1 | DurableWorldFeatures.AdminWorkbenchV1 | DurableWorldFeatures.AdminQuarantineV1 | DurableWorldFeatures.AdminPlayerVesselMoveV1 | DurableWorldFeatures.AdminWalletV1 | DurableWorldFeatures.GalleyPotV1 | DurableWorldFeatures.VirtualCrewPayrollV1 | DurableWorldFeatures.CargoBatchCreditV1 | DurableWorldFeatures.PlayerHomeDeedsV1 | DurableWorldFeatures.OpenWorldRentalsV1 | DurableWorldFeatures.VittlesScopedItemsV1 | DurableWorldFeatures.RentalReturnBasisV1 | DurableWorldFeatures.RadKnifeWoodV1;

        internal static bool MarkerCovers(DurableWorldFeatures marker, DurableWorldFeatures checkpoint) =>
            (marker & checkpoint) == checkpoint && (marker & ~checkpoint & ~Promotable) == 0;

        internal static byte[] Encode(DurableWorldFeatures features)
        {
            if ((features & DurableWorldFeatures.VittlesScopedItemsV1) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Vittles item bindings cannot be written in the experimental intent layout.");
            if ((features & DurableWorldFeatures.GalleyPotV1) != 0 && ((features & DurableWorldFeatures.CompleteNativeConsumptionV1) == 0 || (features & DurableWorldFeatures.AtomicIntentV1) != 0))
                throw new InvalidDataException("Galley pot consumption requires complete native consumption.");
            if ((features & DurableWorldFeatures.RentalReturnBasisV1) != 0 && (features & DurableWorldFeatures.OpenWorldRentalsV1) == 0)
                throw new InvalidDataException("A rental return bill requires the modern rental layout.");
            if ((features & DurableWorldFeatures.RadKnifeWoodV1) != 0 && (features & DurableWorldFeatures.ModWorldOperationsV1) == 0)
                throw new InvalidDataException("Container cutting needs durable mod operations.");
            if ((features & DurableWorldFeatures.PlayerHomeDeedsV1) != 0 && (features & DurableWorldFeatures.ModWorldOperationsV1) == 0)
                throw new InvalidDataException("Player Home deeds need durable mod operations.");
            if ((features & DurableWorldFeatures.OpenWorldRentalsV1) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Open World rentals and the experimental intent layout cannot share a writer.");
            if ((features & DurableWorldFeatures.SwapLureV1) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Swap lure and the experimental intent layout cannot share a writer.");
            if ((features & (DurableWorldFeatures.ModWorldOperationsV1 | DurableWorldFeatures.AtomicIntentV1)) ==
                    (DurableWorldFeatures.ModWorldOperationsV1 | DurableWorldFeatures.AtomicIntentV1))
                throw new InvalidDataException("Mod operations and the experimental intent layout cannot share a writer.");
            if ((features & DurableWorldFeatures.SealCrateV1) != 0 && ((features & DurableWorldFeatures.NativeConsumptionV1) == 0 || (features & DurableWorldFeatures.AtomicIntentV1) != 0))
                throw new InvalidDataException("Atomic seal needs the native consumption layout.");
            if ((features & DurableWorldFeatures.DiceMatchesV1) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Durable dice matches and the experimental intent layout cannot share a writer.");
            if ((features & (DurableWorldFeatures.AdminQuarantineV1 | DurableWorldFeatures.AdminPlayerVesselMoveV1)) != 0 && (features & DurableWorldFeatures.AdminWorkbenchV1) == 0)
                throw new InvalidDataException("Quarantine needs workbench provenance.");
            if ((features & (DurableWorldFeatures.AdminWorkbenchV1 | DurableWorldFeatures.AdminWalletV1)) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Admin workbench mutations and the experimental intent layout cannot share a writer.");
            if ((features & (DurableWorldFeatures.AtomicCatalogClosureV1 | DurableWorldFeatures.PaidVesselServiceV1)) != 0 &&
                    (features & DurableWorldFeatures.AtomicIntentV1) == 0 ||
                (features & (DurableWorldFeatures.NativeShelfCheckoutV1 | DurableWorldFeatures.AtomicIntentV1)) != 0 &&
                    (features & DurableWorldFeatures.ScopedAuthorityV1) == 0 ||
                (features & DurableWorldFeatures.StrangeMushroomDeliveryV1) != 0 &&
                    (features & DurableWorldFeatures.CompleteNativeConsumptionV1) == 0 ||
                (features & DurableWorldFeatures.CompleteNativeConsumptionV1) != 0 &&
                    (features & DurableWorldFeatures.NativeConsumptionV1) == 0 ||
                (features & DurableWorldFeatures.NativeWallsV1) != 0 &&
                    (features & DurableWorldFeatures.NativeLampSocketsV1) == 0 ||
                (features & DurableWorldFeatures.RescueNativeEffectsV1) != 0 &&
                    (features & DurableWorldFeatures.RescueV1) == 0)
                throw new InvalidDataException("Incomplete required durable world feature.");
            if ((features & DurableWorldFeatures.NativeConsumptionV1) != 0 && (features & DurableWorldFeatures.RescueV1) != 0)
                throw new InvalidDataException("Native consumption and staged Native Rescue cannot share a character stream.");
            if ((features & DurableWorldFeatures.CargoBatchCreditV1) != 0 && (features & DurableWorldFeatures.AtomicIntentV1) != 0)
                throw new InvalidDataException("Bulk cargo credit and the experimental intent layout cannot share a writer.");
            var stamp = new StringBuilder(Baseline);
            foreach (var marker in Markers)
            {
                if ((features & marker.Feature) == 0) continue;
                stamp.Append(marker.Marker);
                features &= ~marker.Feature;
            }
            if (features != DurableWorldFeatures.None || stamp.Length > MaxMarkerBytes)
                throw new InvalidDataException("Unknown required durable world feature.");
            return Encoding.ASCII.GetBytes(stamp.ToString());
        }

        internal static void RequireRepresentableCrew(DurableWorldFeatures features)
        {
            if ((features & DurableWorldFeatures.VirtualCrewPayrollV1) != 0)
                throw new InvalidDataException("A solo save or partial portable JSON cannot preserve the Virtual Crew roster or payroll. Keep the server world or transfer a full WorldPack.");
        }

        internal static DurableWorldFeatures Decode(byte[] marker)
        {
            string stamp = Encoding.ASCII.GetString(marker ?? Array.Empty<byte>());
            if (stamp.Length > MaxMarkerBytes || !stamp.StartsWith(Baseline, StringComparison.Ordinal))
                throw new InvalidDataException("Invalid required durable world feature header.");
            int offset = Baseline.Length;
            DurableWorldFeatures features = DurableWorldFeatures.None;
            foreach (var candidate in Markers)
            {
                if (candidate.Marker.Length > stamp.Length - offset ||
                    string.CompareOrdinal(stamp, offset, candidate.Marker, 0, candidate.Marker.Length) != 0) continue;
                features |= candidate.Feature;
                offset += candidate.Marker.Length;
            }
            // Encode also enforces feature dependencies. The parser accepts no extra/reordered lines.
            if (offset != stamp.Length || Encoding.ASCII.GetString(Encode(features)) != stamp)
                throw new InvalidDataException("Unsupported or damaged required durable world features.");
            return features;
        }
    }
}
