using System;

namespace SailwindCoop.Sync
{
    internal enum HostItemStreamAction : byte
    {
        None = 0,
        SeedRestingBaseline = 1,
        SendUnreliable = 2,
        SendReliableSettle = 3,
        DeferFar = 4,
        SendOceanDriftCheckpoint = 5,
    }

    /// <summary>
    /// Pure-C# host streaming and client Crest-float policy shared by <see cref="ItemSync"/> and <c>RuntimeSmoke</c>.
    /// Suppresses wave-induced micro-rocking on deck, throttles/defers unreliable free-item motion by player distance
    /// (AOI), and offloads vertical/rotational ocean-wave bobbing to each client's synchronized Crest ocean.
    /// </summary>
    internal static class ItemStreamPolicy
    {
        // Host-held item thresholds (1 mm / 0.1 deg at full 15 Hz).
        internal const float HeldPosEpsSq = 1e-6f;
        internal const float HeldRotEpsDeg = 0.1f;

        // Free item physics & hysteresis thresholds.
        internal const float MinMoveSpeedSq = 0.0025f;              // 0.05 m/s
        internal const float MinAngularSpeedSq = 0.08f * 0.08f;     // ~4.6 deg/s: keeps tipping/rolling items streaming
        internal const float ActiveSettleQuietSec = 0.25f;          // quiet debounce before disarming active drop/roll stream
        internal const float ActiveStallSettleSec = 0.50f;          // bounded cap when PhysX micro-jitter stays inside deadband
        internal const float FreeImpactWakeSpeedSq = 0.0625f;       // 0.25 m/s: wake immediately on real drop/bump/fall
        internal const float FreeActivePosEpsSq = 2.5e-5f;          // 5 mm while actively rolling/sliding or in drop grace
        internal const float FreeActiveRotEpsDeg = 1.5f;            // 1.5 deg while actively rolling/sliding
        internal const float FreeWakePosEpsSq = 0.025f * 0.025f;    // 2.5 cm cumulative drift to wake from resting deck rock
        internal const float FreeWakeRotEpsDeg = 18f;               // 18 deg (~1.25 cm roll on r=4 cm fruit) to wake from rest

        // Distance-based AOI tiers for free items (player-held items are never throttled).
        internal const float NearDistSq = 30f * 30f;                // <= 30 m (or on an occupied boat): full 15 Hz
        internal const float FarDistSq = 90f * 90f;                 // > 90 m on unoccupied boat/world: 0 Hz unreliable + defer
        internal const float MidSendIntervalSec = 0.20f;            // 30..90 m: ~5 Hz unreliable, immediate reliable settle
        internal const float FarSettleQuietSec = 1.5f;              // flush 1 reliable settle after 1.5 s continuous rest at >90 m

        // Placid ocean-floating item thresholds (Crest wave bobbing runs locally on clients).
        internal const float OceanDriftPosEpsSq = 0.35f * 0.35f;    // 35 cm horizontal (X,Z) drift before checkpoint
        internal const float OceanCheckpointIntervalSec = 2.5f;     // <= 0.4 Hz horizontal drift checkpoints
        internal const float OceanMaxVertSpeed = 2.2f;              // above this |vy| the item is falling/splashing, not floating
        internal const float OceanMaxHorizSpeedSq = 1.0f;           // above 1 m/s horizontal speed stream normally
        internal const float HostPlacidMinSurfaceOffset = -2.0f;    // below -2 m under local wave surface exit placid float (0.5 m below client cutoff)
        internal const float HostPlacidMaxSurfaceOffset = 1.2f;     // above +1.2 m over local wave surface (e.g. low pier with large _raiseObject) exit placid float

        // Client-side local Crest wave follower bounds.
        internal const float ClientCrestMaxCameraDistSq = 180f * 180f;
        internal const float ClientCrestMinSurfaceOffset = -1.5f;
        internal const float ClientCrestMaxSurfaceOffset = 1.0f;
        internal const float ClientCrestRevalidateBand = 3.5f;

        internal static bool CanRunRestingDriftSweep(
            bool playing,
            bool currentlyLoading,
            bool recovering,
            bool sleeping,
            bool inShipyard,
            float kinematicItemsTimer)
            => playing && !currentlyLoading && !recovering && !sleeping && !inShipyard && kinematicItemsTimer <= 0f;

        internal static bool IsPlacidOceanFloat(
            bool hostHeld,
            uint remoteHolderNetId,
            bool inInventorySlot,
            bool inDropGrace,
            bool onWorldFrame,
            bool floaterInWater,
            bool hasHostSentPose,
            bool sentWorldFrame,
            uint sentHolder,
            float velX,
            float velY,
            float velZ,
            bool outsidePlacidWaterBand = false)
        {
            if (hostHeld || remoteHolderNetId != 0 || inInventorySlot || inDropGrace) return false;
            if (!onWorldFrame || !floaterInWater || outsidePlacidWaterBand) return false;
            if (!hasHostSentPose || !sentWorldFrame || sentHolder != 0) return false;
            if (Math.Abs(velY) >= OceanMaxVertSpeed) return false;
            float horizVelSq = velX * velX + velZ * velZ;
            return horizVelSq < OceanMaxHorizSpeedSq;
        }

        internal static bool IsClientCrestFloatCandidate(
            uint holderNetId,
            int inventorySlot,
            bool worldFrame,
            int crateId,
            int cargoPort,
            bool attached,
            bool nailed,
            bool onBoat,
            bool isBuoyant,
            float surfaceOffsetY,
            bool hasSolidSupportBelow)
        {
            if (holderNetId != 0 || inventorySlot >= 0 || !worldFrame) return false;
            if (crateId != 0 || cargoPort >= 0 || attached || nailed || onBoat) return false;
            if (!isBuoyant || hasSolidSupportBelow) return false;
            return surfaceOffsetY >= ClientCrestMinSurfaceOffset && surfaceOffsetY <= ClientCrestMaxSurfaceOffset;
        }

        internal static HostItemStreamAction EvaluateHostTick(
            bool hostHeld,
            uint remoteHolderNetId,
            bool inInventorySlot,
            bool isPhysicsMoving,
            bool inDropGrace,
            bool isOceanFloating,
            bool hasHostSentPose,
            bool wasActive,
            bool deferredFarSync,
            float farQuietDurationSec,
            float sinceLastUnreliableSec,
            bool onOccupiedBoat,
            float nearestPlayerDistSq,
            byte frame,
            ushort boatIndex,
            uint holder,
            byte sentFrame,
            ushort sentBoatIndex,
            uint sentHolder,
            float posDeltaSq,
            float horizPosDeltaSq,
            float rotDeltaDeg,
            float velSq,
            out bool nextWasActive,
            out bool nextDeferredFar,
            bool checkRestingDrift = false,
            float activeQuietDurationSec = ActiveSettleQuietSec)
        {
            // Remote-held or remote-slot items are driven by OnItemRequest, never by Host's free/local-hand loop.
            if (!hostHeld && (remoteHolderNetId != 0 || inInventorySlot))
            {
                nextWasActive = false;
                nextDeferredFar = false;
                return HostItemStreamAction.None;
            }

            // Host-held item: 1 mm / 0.1 deg precision, never throttled by distance.
            if (hostHeld)
            {
                bool heldChanged = !hasHostSentPose ||
                    holder != sentHolder ||
                    frame != sentFrame ||
                    boatIndex != sentBoatIndex ||
                    posDeltaSq > HeldPosEpsSq ||
                    rotDeltaDeg > HeldRotEpsDeg;
                if (heldChanged)
                {
                    nextWasActive = true;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendUnreliable;
                }
                if (wasActive || deferredFarSync)
                {
                    nextWasActive = false;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendReliableSettle;
                }
                nextWasActive = false;
                nextDeferredFar = false;
                return HostItemStreamAction.None;
            }

            bool holderReleased = hasHostSentPose && sentHolder != 0;
            bool isFar = !inDropGrace && !holderReleased && !onOccupiedBoat && nearestPlayerDistSq > FarDistSq;
            bool isMid = !isFar && !inDropGrace && !holderReleased && !onOccupiedBoat && nearestPlayerDistSq > NearDistSq;

            // Placid ocean-floating item: vertical Y wave bobbing & wave-normal tilt run locally on clients via Crest.
            if (isOceanFloating)
            {
                // Just splashed in and transitioned from active flight/fall into placid floating, or player approached <= 90 m.
                if (wasActive || (!isFar && deferredFarSync))
                {
                    nextWasActive = false;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendReliableSettle;
                }
                if (horizPosDeltaSq > OceanDriftPosEpsSq)
                {
                    if (isFar)
                    {
                        nextWasActive = false;
                        nextDeferredFar = true;
                        return HostItemStreamAction.DeferFar;
                    }
                    if (sinceLastUnreliableSec >= OceanCheckpointIntervalSec)
                    {
                        nextWasActive = false;
                        nextDeferredFar = false;
                        return HostItemStreamAction.SendOceanDriftCheckpoint;
                    }
                }
                nextWasActive = false;
                nextDeferredFar = deferredFarSync;
                return HostItemStreamAction.None;
            }

            // Ordinary free item (on deck, in cabin, falling in air, or on shore).
            if (!hasHostSentPose && !isPhysicsMoving)
            {
                if (wasActive)
                {
                    if (inDropGrace || activeQuietDurationSec < ActiveSettleQuietSec)
                    {
                        nextWasActive = true;
                        nextDeferredFar = deferredFarSync;
                        return HostItemStreamAction.SeedRestingBaseline;
                    }
                    nextWasActive = false;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendReliableSettle;
                }
                if (deferredFarSync && (!isFar || farQuietDurationSec >= FarSettleQuietSec))
                {
                    nextWasActive = false;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendReliableSettle;
                }
                nextWasActive = false;
                nextDeferredFar = deferredFarSync;
                return HostItemStreamAction.SeedRestingBaseline;
            }

            bool frameChanged = !hasHostSentPose ||
                holder != sentHolder ||
                frame != sentFrame ||
                boatIndex != sentBoatIndex;

            bool activeMove = false;
            if (isPhysicsMoving)
            {
                if (frameChanged)
                {
                    activeMove = true;
                }
                else if (wasActive || inDropGrace || velSq >= FreeImpactWakeSpeedSq)
                {
                    float rotEps = inDropGrace ? 0.5f : FreeActiveRotEpsDeg;
                    activeMove = posDeltaSq > FreeActivePosEpsSq || rotDeltaDeg > rotEps;
                }
                else
                {
                    activeMove = posDeltaSq > FreeWakePosEpsSq || rotDeltaDeg > FreeWakeRotEpsDeg;
                }
            }

            // A player entered the <= 90 m AOI of an item whose distant movement was previously deferred.
            if (!isFar && deferredFarSync)
            {
                if (activeMove)
                {
                    nextWasActive = true;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendUnreliable;
                }
                nextWasActive = false;
                nextDeferredFar = false;
                return HostItemStreamAction.SendReliableSettle;
            }

            if (activeMove)
            {
                if (isFar)
                {
                    nextWasActive = false;
                    nextDeferredFar = true;
                    return HostItemStreamAction.DeferFar;
                }
                if (isMid && sinceLastUnreliableSec < MidSendIntervalSec)
                {
                    // Keep WasActive armed so if the item stops before the next 3 Hz slot, ReliableOrdered settle still fires.
                    nextWasActive = true;
                    nextDeferredFar = false;
                    return HostItemStreamAction.None;
                }
                nextWasActive = true;
                nextDeferredFar = false;
                return HostItemStreamAction.SendUnreliable;
            }

            if (wasActive || holderReleased)
            {
                // Keep WasActive armed through brief bounce apexes, corner-tipping pauses, and
                // initial drop grace. If the item moved meaningfully since the last sent pose before
                // pausing/stopping (e.g. abrupt floor impact between 15 Hz ticks), flush that pose
                // immediately instead of holding it behind the quiet debounce window. When PhysX
                // micro-jitter keeps isPhysicsMoving true inside the 5 mm / 1.5 deg deadband, cap
                // silent active time at ActiveStallSettleSec so WasActive always terminates cleanly.
                if (wasActive && !holderReleased)
                {
                    float settleWait = isPhysicsMoving ? ActiveStallSettleSec : ActiveSettleQuietSec;
                    bool pendingDelta = frameChanged ||
                        posDeltaSq > FreeActivePosEpsSq ||
                        rotDeltaDeg > FreeActiveRotEpsDeg;
                    if (pendingDelta)
                    {
                        if (isFar)
                        {
                            nextWasActive = false;
                            nextDeferredFar = true;
                            return HostItemStreamAction.DeferFar;
                        }
                        if (isMid && sinceLastUnreliableSec < MidSendIntervalSec)
                        {
                            if (!inDropGrace && activeQuietDurationSec >= settleWait)
                            {
                                nextWasActive = false;
                                nextDeferredFar = false;
                                return HostItemStreamAction.SendReliableSettle;
                            }
                            nextWasActive = true;
                            nextDeferredFar = false;
                            return HostItemStreamAction.None;
                        }
                        nextWasActive = true;
                        nextDeferredFar = false;
                        return HostItemStreamAction.SendUnreliable;
                    }
                    if (inDropGrace || activeQuietDurationSec < settleWait)
                    {
                        nextWasActive = true;
                        nextDeferredFar = false;
                        return HostItemStreamAction.None;
                    }
                }
                nextWasActive = false;
                nextDeferredFar = false;
                return HostItemStreamAction.SendReliableSettle;
            }

            if (deferredFarSync && !isPhysicsMoving && farQuietDurationSec >= FarSettleQuietSec)
            {
                nextWasActive = false;
                nextDeferredFar = false;
                return HostItemStreamAction.SendReliableSettle;
            }

            if (checkRestingDrift && hasHostSentPose && !isPhysicsMoving)
            {
                bool drifted = frameChanged ||
                    posDeltaSq > FreeWakePosEpsSq ||
                    rotDeltaDeg > FreeWakeRotEpsDeg;
                if (drifted)
                {
                    if (isFar)
                    {
                        nextWasActive = false;
                        nextDeferredFar = true;
                        return HostItemStreamAction.DeferFar;
                    }
                    nextWasActive = false;
                    nextDeferredFar = false;
                    return HostItemStreamAction.SendReliableSettle;
                }
            }

            nextWasActive = false;
            nextDeferredFar = deferredFarSync;
            return HostItemStreamAction.None;
        }
    }
}
