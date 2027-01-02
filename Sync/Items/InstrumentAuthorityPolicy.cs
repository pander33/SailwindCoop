using System;

namespace SailwindCoop.Sync
{
    internal enum InstrumentMode : byte
    {
        LocalSimulated = 0,
        LocalBelt = 1,
        HiddenStored = 2,
        RemoteSimulated = 3,
    }

    internal enum InstrumentRestoreAction : byte
    {
        DeferWaitCoordSpace = 0,
        ApplyHandoff = 1,
        ResetToAnchor = 2,
        ReleaseInPlace = 3,
    }

    internal readonly struct InstrumentRestorePlan
    {
        internal readonly InstrumentRestoreAction Action;
        internal readonly bool TargetKinematic;
        internal readonly bool TargetBodyActive;
        internal readonly bool TargetStaticBobberActive;
        internal readonly bool ApplyHandoffVelocity;
        internal readonly bool EnsureWorldLayer12;

        internal InstrumentRestorePlan(
            InstrumentRestoreAction action,
            bool targetKinematic,
            bool targetBodyActive,
            bool targetStaticBobberActive,
            bool applyHandoffVelocity,
            bool ensureWorldLayer12)
        {
            Action = action;
            TargetKinematic = targetKinematic;
            TargetBodyActive = targetBodyActive;
            TargetStaticBobberActive = targetStaticBobberActive;
            ApplyHandoffVelocity = applyHandoffVelocity;
            EnsureWorldLayer12 = ensureWorldLayer12;
        }
    }

    /// <summary>
    /// Pure-C# authority and restore policy for instruments with a detached world-space bobber
    /// (<c>ShipItemFishingRod</c> and <c>ShipItemChipLog</c>). Shared by <see cref="ItemSync"/>
    /// and <c>RuntimeSmoke</c>.
    /// </summary>
    internal static class InstrumentAuthorityPolicy
    {
        internal const int WorldBobberLayer = 12;
        internal const int InventoryBobberLayer = 16;
        internal const float DefaultMinLength = 0.5f;
        internal const float DefaultMaxLength = 40f;
        internal const float HandoffMaxRangeMargin = 10f;
        internal const float StrandedRangeMargin = 2f;

        internal static InstrumentMode ResolveMode(
            bool connectedSession,
            bool isBubbleLeader,
            bool isBubbleMember,
            bool isHostTrackedId,
            bool inLocalHand,
            bool inLocalBelt,
            bool pendingLocalBelt,
            bool inRemoteBeltOrHidden,
            bool inContainer,
            uint holderNetId,
            uint localNetId)
        {
            if (!connectedSession) return InstrumentMode.LocalSimulated;
            if (inLocalBelt || pendingLocalBelt) return InstrumentMode.LocalBelt;
            if (inLocalHand) return InstrumentMode.LocalSimulated;
            if (inRemoteBeltOrHidden || inContainer) return InstrumentMode.HiddenStored;
            if (isBubbleMember)
                return isHostTrackedId ? InstrumentMode.RemoteSimulated : InstrumentMode.LocalSimulated;
            if (isBubbleLeader)
                return holderNetId != 0u && holderNetId != localNetId
                    ? InstrumentMode.RemoteSimulated
                    : InstrumentMode.LocalSimulated;
            return InstrumentMode.LocalSimulated;
        }

        internal static bool SuppressesNativeSimulation(InstrumentMode mode)
            => mode == InstrumentMode.RemoteSimulated || mode == InstrumentMode.HiddenStored;

        internal static bool ExpectedBobberActive(bool isFishingRod, bool sold)
            => !isFishingRod || sold;

        // Vanilla ShipItemFishingRod only clears bobberBody.isKinematic in OnLeaveInventory();
        // setting isKinematic = true on a sold rod outside the belt permanently bricks casting/reeling.
        internal static bool SanitizeInboundLeaderKinematic(bool isFishingRod, bool sold, bool incomingKinematic)
            => isFishingRod && sold ? false : incomingKinematic;

        internal static float SanitizeFiniteFloat(float value, float fallback)
            => float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;

        internal static float SanitizeLineLength(float value, float minLength, float maxLength)
        {
            float safeMin = float.IsNaN(minLength) || float.IsInfinity(minLength) || minLength <= 0f
                ? DefaultMinLength
                : minLength;
            float safeMax = float.IsNaN(maxLength) || float.IsInfinity(maxLength) || maxLength < safeMin
                ? DefaultMaxLength
                : maxLength;
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f)
                return safeMin;
            if (value < safeMin) return safeMin;
            if (value > safeMax) return safeMax;
            return value;
        }

        internal static float SanitizeUnitScalar(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f) return 0f;
            return value >= 1f ? 1f : value;
        }

        internal static bool IsHandoffPositionPlausible(bool finite, float distFromAnchor, float maxLength)
        {
            if (!finite || float.IsNaN(distFromAnchor) || float.IsInfinity(distFromAnchor) || distFromAnchor < 0f)
                return false;
            float safeMax = float.IsNaN(maxLength) || float.IsInfinity(maxLength) || maxLength < 1f
                ? DefaultMaxLength
                : maxLength;
            return distFromAnchor <= safeMax + HandoffMaxRangeMargin;
        }

        internal static bool IsCurrentBobberStranded(
            float distFromAnchor,
            float currentLimit,
            float minLength,
            float maxLength,
            bool bodyActive,
            bool expectedBodyActive,
            int currentLayer)
        {
            if (bodyActive != expectedBodyActive) return true;
            if (currentLayer == InventoryBobberLayer) return true;
            if (float.IsNaN(distFromAnchor) || float.IsInfinity(distFromAnchor) || distFromAnchor < 0f)
                return true;
            float safeMin = float.IsNaN(minLength) || float.IsInfinity(minLength) || minLength <= 0f
                ? DefaultMinLength
                : minLength;
            float safeMax = float.IsNaN(maxLength) || float.IsInfinity(maxLength) || maxLength < safeMin
                ? DefaultMaxLength
                : maxLength;
            float clampedLimit = float.IsNaN(currentLimit) || float.IsInfinity(currentLimit)
                ? safeMin
                : Math.Min(safeMax, Math.Max(currentLimit, safeMin));
            return distFromAnchor > clampedLimit + StrandedRangeMargin;
        }

        internal static InstrumentRestorePlan EvaluateRestore(
            bool isFishingRod,
            bool sold,
            bool forceLocalReset,
            bool hasHandoff,
            bool coordSpaceReady,
            bool handoffPosFinite,
            float handoffDistFromAnchor,
            bool handoffBodyActive,
            bool handoffKinematic,
            bool hasFishComponent,
            bool handoffHasFish,
            bool handoffFishPrefabValid,
            float currentDistFromAnchor,
            float currentLimit,
            float minLength,
            float maxLength,
            bool currentBodyActive,
            int currentLayer,
            bool currentChipLogThrown)
        {
            bool expectedBodyActive = ExpectedBobberActive(isFishingRod, sold);
            bool expectedStaticBobber = isFishingRod && !sold;

            if (isFishingRod && !sold)
            {
                return new InstrumentRestorePlan(
                    InstrumentRestoreAction.ResetToAnchor,
                    targetKinematic: true,
                    targetBodyActive: false,
                    targetStaticBobberActive: true,
                    applyHandoffVelocity: false,
                    ensureWorldLayer12: false);
            }

            if (hasHandoff && !forceLocalReset && !coordSpaceReady)
            {
                return new InstrumentRestorePlan(
                    InstrumentRestoreAction.DeferWaitCoordSpace,
                    targetKinematic: true,
                    targetBodyActive: expectedBodyActive,
                    targetStaticBobberActive: expectedStaticBobber,
                    applyHandoffVelocity: false,
                    ensureWorldLayer12: false);
            }

            bool handoffValid = hasHandoff && !forceLocalReset && coordSpaceReady &&
                IsHandoffPositionPlausible(handoffPosFinite, handoffDistFromAnchor, maxLength) &&
                (!isFishingRod || (handoffBodyActive && hasFishComponent && (!handoffHasFish || handoffFishPrefabValid)));

            if (handoffValid)
            {
                bool targetKinematic = isFishingRod ? false : handoffKinematic;
                return new InstrumentRestorePlan(
                    InstrumentRestoreAction.ApplyHandoff,
                    targetKinematic: targetKinematic,
                    targetBodyActive: expectedBodyActive,
                    targetStaticBobberActive: expectedStaticBobber,
                    applyHandoffVelocity: !targetKinematic,
                    ensureWorldLayer12: sold);
            }

            bool needsReset = forceLocalReset || IsCurrentBobberStranded(
                currentDistFromAnchor,
                currentLimit,
                minLength,
                maxLength,
                currentBodyActive,
                expectedBodyActive,
                currentLayer);
            var action = needsReset
                ? InstrumentRestoreAction.ResetToAnchor
                : InstrumentRestoreAction.ReleaseInPlace;

            bool fallbackKinematic;
            if (isFishingRod)
            {
                fallbackKinematic = !sold;
            }
            else if (action == InstrumentRestoreAction.ResetToAnchor)
            {
                fallbackKinematic = true;
            }
            else
            {
                float safeMin = float.IsNaN(minLength) || float.IsInfinity(minLength) || minLength <= 0f
                    ? DefaultMinLength
                    : minLength;
                fallbackKinematic = !currentChipLogThrown && currentLimit <= safeMin + 0.01f;
            }

            return new InstrumentRestorePlan(
                action,
                targetKinematic: fallbackKinematic,
                targetBodyActive: expectedBodyActive,
                targetStaticBobberActive: expectedStaticBobber,
                applyHandoffVelocity: false,
                ensureWorldLayer12: sold);
        }
    }
}
