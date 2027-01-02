using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunInstrumentAuthorityTests()
    {
        Test("Instrument authority: 4-mode ownership keeps local belt out of remote slaving and hides remote/stored bobbers",
            VerifyInstrumentModeResolution);
        Test("Instrument restore: sold fishing rod never restores kinematic, belt withdrawal resets cleanly, fish handoff survives",
            VerifyInstrumentRestorePolicy);
        Test("Instrument restore: ChipLog retains reeled-in kinematic lock and cast state",
            VerifyChipLogRestorePolicy);
        Test("Instrument authority wiring: belt/container/drop/receive/leader guards are wired in SailwindCoop.dll",
            VerifyInstrumentAuthorityWiring);
    }

    private static void VerifyInstrumentModeResolution()
    {
        // Offline / disconnected always simulates locally.
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: false, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: true,
            inContainer: true, holderNetId: 9, localNetId: 2) == InstrumentMode.LocalSimulated,
            "disconnected session must always resolve LocalSimulated");

        // Akemi + jprice1994 regression: BubbleMember's own belted fishing rod keeps _hostIds,
        // yet MUST stay LocalBelt (never RemoteSimulated) so SlaveInstrument never captures OriginalKinematic = true.
        var peerOwnBelt = InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: true, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: false, holderNetId: 2, localNetId: 2);
        Assert(peerOwnBelt == InstrumentMode.LocalBelt &&
            !InstrumentAuthorityPolicy.SuppressesNativeSimulation(peerOwnBelt),
            "peer own belt must resolve LocalBelt and never suppress vanilla belt ownership");

        // ColdBelt pending projection also stays LocalBelt.
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: true, inRemoteBeltOrHidden: true,
            inContainer: false, holderNetId: 2, localNetId: 2) == InstrumentMode.LocalBelt,
            "pending cold-belt projection must stay LocalBelt even while hidden placeholder stages");

        // Local hand always simulates locally on both member and leader.
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: true, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: false, holderNetId: 2, localNetId: 2) == InstrumentMode.LocalSimulated,
            "peer local hand must resolve LocalSimulated");

        // Remote player's belt, parked hand, hidden visuals, crate, or cart resolve HiddenStored and suppress simulation.
        var remoteBeltOnLeader = InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: true, isBubbleMember: false, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: true,
            inContainer: false, holderNetId: 5, localNetId: 2);
        Assert(remoteBeltOnLeader == InstrumentMode.HiddenStored &&
            InstrumentAuthorityPolicy.SuppressesNativeSimulation(remoteBeltOnLeader),
            "remote player's belted rod must resolve HiddenStored on leader");

        var inCrateOnMember = InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: true, holderNetId: 0, localNetId: 2);
        Assert(inCrateOnMember == InstrumentMode.HiddenStored,
            "instrument inside crate/cart must resolve HiddenStored");

        // Free deck/hook rod on member is RemoteSimulated; on leader is LocalSimulated; in remote hand on leader is RemoteSimulated.
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: false, isBubbleMember: true, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: false, holderNetId: 0, localNetId: 2) == InstrumentMode.RemoteSimulated,
            "free tracked deck rod on member must resolve RemoteSimulated");
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: true, isBubbleMember: false, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: false, holderNetId: 0, localNetId: 2) == InstrumentMode.LocalSimulated,
            "free deck rod on leader must resolve LocalSimulated");
        Assert(InstrumentAuthorityPolicy.ResolveMode(
            connectedSession: true, isBubbleLeader: true, isBubbleMember: false, isHostTrackedId: true,
            inLocalHand: false, inLocalBelt: false, pendingLocalBelt: false, inRemoteBeltOrHidden: false,
            inContainer: false, holderNetId: 7, localNetId: 2) == InstrumentMode.RemoteSimulated,
            "remote-held rod on leader must resolve RemoteSimulated");
    }

    private static void VerifyInstrumentRestorePolicy()
    {
        // Belt withdrawal (forceLocalReset = true) must ALWAYS reset to anchor and ignore stale kinematic handoff.
        var fromBelt = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: true, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 5f, handoffBodyActive: true, handoffKinematic: true,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0.1f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 16, currentChipLogThrown: false);
        Assert(fromBelt.Action == InstrumentRestoreAction.ResetToAnchor &&
            !fromBelt.TargetKinematic && fromBelt.TargetBodyActive && !fromBelt.TargetStaticBobberActive &&
            !fromBelt.ApplyHandoffVelocity && fromBelt.EnsureWorldLayer12,
            "belt withdrawal must reset to anchor, clear kinematic, set layer 12, and never apply stale handoff");

        // Valid live fish handoff (e.g., leader drops cast rod on deck/hook, member picks it up) must apply handoff
        // while still forcing TargetKinematic = false for sold ShipItemFishingRod even if handoff claimed true.
        var fishHandoff = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 25f, handoffBodyActive: true, handoffKinematic: true,
            hasFishComponent: true, handoffHasFish: true, handoffFishPrefabValid: true,
            currentDistFromAnchor: 25f, currentLimit: 26f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(fishHandoff.Action == InstrumentRestoreAction.ApplyHandoff &&
            !fishHandoff.TargetKinematic && fishHandoff.ApplyHandoffVelocity && fishHandoff.TargetBodyActive &&
            fishHandoff.EnsureWorldLayer12,
            "valid live fish handoff must apply full handoff and never brick sold fishing rod kinematic");

        // Stale out-of-range handoff (bobber 250 m behind moving boat) must NOT teleport bobber into space.
        var farHandoff = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 250f, handoffBodyActive: true, handoffKinematic: false,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 250f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(farHandoff.Action == InstrumentRestoreAction.ResetToAnchor && !farHandoff.TargetKinematic,
            "out-of-range handoff must fall back to ResetToAnchor instead of stranding bobber");

        // Hidden/inactive handoff (BodyActive = false from an older client's belt/unsold drop) must reject handoff and reset.
        var hiddenHandoff = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 1f, handoffBodyActive: false, handoffKinematic: true,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 1f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: false, currentLayer: 12, currentChipLogThrown: false);
        Assert(hiddenHandoff.Action == InstrumentRestoreAction.ResetToAnchor &&
            !hiddenHandoff.TargetKinematic && hiddenHandoff.TargetBodyActive,
            "BodyActive=false handoff on sold fishing rod must reset and reactivate bobber");

        // Null handoff after leader failover: stranded bobber (30 m away with limit 0.5 m) snaps back; nearby bobber releases in place.
        var strandedNull = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: false, coordSpaceReady: true,
            handoffPosFinite: false, handoffDistFromAnchor: float.PositiveInfinity, handoffBodyActive: false, handoffKinematic: false,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 30f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(strandedNull.Action == InstrumentRestoreAction.ResetToAnchor && !strandedNull.TargetKinematic,
            "stranded bobber after null-handoff failover must snap back to rod");

        var nearbyNull = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: false, coordSpaceReady: true,
            handoffPosFinite: false, handoffDistFromAnchor: float.PositiveInfinity, handoffBodyActive: false, handoffKinematic: false,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0.4f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(nearbyNull.Action == InstrumentRestoreAction.ReleaseInPlace && !nearbyNull.TargetKinematic,
            "nearby healthy bobber after null-handoff failover must release in place with kinematic=false");

        // Unrecoverable invalid fish prefab or missing fish component must NOT defer forever (no stuck Slaved=true).
        var badFish = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 4f, handoffBodyActive: true, handoffKinematic: false,
            hasFishComponent: true, handoffHasFish: true, handoffFishPrefabValid: false,
            currentDistFromAnchor: 0.4f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(badFish.Action != InstrumentRestoreAction.DeferWaitCoordSpace && !badFish.TargetKinematic,
            "invalid fish prefab must never lock Slaved=true permanently");

        // Transient !CoordSpace.Ready with a non-belt handoff defers until coordinates settle.
        var waitCoord = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: false,
            handoffPosFinite: true, handoffDistFromAnchor: 4f, handoffBodyActive: true, handoffKinematic: false,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0.4f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(waitCoord.Action == InstrumentRestoreAction.DeferWaitCoordSpace,
            "transient !CoordSpace.Ready must defer live handoff");

        // Unsold shop fishing rod keeps staticBobber active and bobberBody inactive.
        var unsoldRod = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: true, sold: false, forceLocalReset: false, hasHandoff: false, coordSpaceReady: true,
            handoffPosFinite: false, handoffDistFromAnchor: 0f, handoffBodyActive: false, handoffKinematic: true,
            hasFishComponent: true, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: false, currentLayer: 12, currentChipLogThrown: false);
        Assert(!unsoldRod.TargetBodyActive && unsoldRod.TargetStaticBobberActive && unsoldRod.TargetKinematic,
            "unsold fishing rod must preserve shop staticBobber state");

        Assert(!InstrumentAuthorityPolicy.SanitizeInboundLeaderKinematic(isFishingRod: true, sold: true, incomingKinematic: true),
            "leader inbound request must never mark sold fishing rod bobber kinematic");

        // Sanitization of malformed/unpatched Protocol 162 floats prevents /0 in UpdateRope and NaN propagation.
        Assert(InstrumentAuthorityPolicy.SanitizeLineLength(float.NaN, 0.5f, 40f) == 0.5f &&
            InstrumentAuthorityPolicy.SanitizeLineLength(0f, 0.5f, 40f) == 0.5f &&
            InstrumentAuthorityPolicy.SanitizeLineLength(-10f, 0.5f, 40f) == 0.5f &&
            InstrumentAuthorityPolicy.SanitizeLineLength(999f, 0.5f, 40f) == 40f &&
            InstrumentAuthorityPolicy.SanitizeLineLength(12.5f, 0.5f, 40f) == 12.5f,
            "SanitizeLineLength must clamp into [minLength, maxLength] and reject NaN/zero/negative");
        Assert(InstrumentAuthorityPolicy.SanitizeUnitScalar(float.NaN) == 0f &&
            InstrumentAuthorityPolicy.SanitizeUnitScalar(-1f) == 0f &&
            InstrumentAuthorityPolicy.SanitizeUnitScalar(2.5f) == 1f &&
            InstrumentAuthorityPolicy.SanitizeUnitScalar(0.4f) == 0.4f,
            "SanitizeUnitScalar must clamp into [0, 1] and reject NaN/Infinity");
        Assert(InstrumentAuthorityPolicy.SanitizeFiniteFloat(float.PositiveInfinity, 0f) == 0f &&
            InstrumentAuthorityPolicy.SanitizeFiniteFloat(3.25f, 0f) == 3.25f,
            "SanitizeFiniteFloat must reject non-finite values");
    }

    private static void VerifyChipLogRestorePolicy()
    {
        // Reeled-in ShipItemChipLog keeps isKinematic = true on handoff and on ResetToAnchor.
        var reeledHandoff = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: false, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 0.1f, handoffBodyActive: true, handoffKinematic: true,
            hasFishComponent: false, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0.1f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: false);
        Assert(reeledHandoff.Action == InstrumentRestoreAction.ApplyHandoff &&
            reeledHandoff.TargetKinematic && !reeledHandoff.ApplyHandoffVelocity && reeledHandoff.TargetBodyActive,
            "reeled-in ChipLog handoff must retain kinematic lock");

        // Thrown ShipItemChipLog restores dynamic with velocity.
        var thrownHandoff = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: false, sold: true, forceLocalReset: false, hasHandoff: true, coordSpaceReady: true,
            handoffPosFinite: true, handoffDistFromAnchor: 12f, handoffBodyActive: true, handoffKinematic: false,
            hasFishComponent: false, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 12f, currentLimit: 15f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 12, currentChipLogThrown: true);
        Assert(thrownHandoff.Action == InstrumentRestoreAction.ApplyHandoff &&
            !thrownHandoff.TargetKinematic && thrownHandoff.ApplyHandoffVelocity,
            "thrown ChipLog handoff must restore dynamic body with velocity");

        // Belt withdrawal / anchor reset parks ChipLog kinematic on its spindle.
        var resetLog = InstrumentAuthorityPolicy.EvaluateRestore(
            isFishingRod: false, sold: true, forceLocalReset: true, hasHandoff: false, coordSpaceReady: true,
            handoffPosFinite: false, handoffDistFromAnchor: 0f, handoffBodyActive: true, handoffKinematic: false,
            hasFishComponent: false, handoffHasFish: false, handoffFishPrefabValid: true,
            currentDistFromAnchor: 0.1f, currentLimit: 0.5f, minLength: 0.5f, maxLength: 40f,
            currentBodyActive: true, currentLayer: 16, currentChipLogThrown: false);
        Assert(resetLog.Action == InstrumentRestoreAction.ResetToAnchor &&
            resetLog.TargetKinematic && resetLog.TargetBodyActive && resetLog.EnsureWorldLayer12,
            "ChipLog anchor reset must leave bobber kinematic on layer 12");

        Assert(InstrumentAuthorityPolicy.SanitizeInboundLeaderKinematic(isFishingRod: false, sold: true, incomingKinematic: true),
            "leader inbound request must preserve ChipLog kinematic state");
    }

    private static void VerifyInstrumentAuthorityWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        static bool Calls(MethodDefinition method, string callee) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == callee);

        var dropped = sync.Methods.Single(m => m.Name == "InstrumentDropped");
        Assert(Calls(dropped, "InPersonalInventory") && Calls(dropped, "OnLocalInstrumentEnteredBelt"),
            "InstrumentDropped must guard personal belt inserts and never send/slave belted rods");

        var receive = sync.Methods.Single(m => m.Name == "ReceiveInstrument");
        Assert(Calls(receive, "ResolveInstrumentMode"),
            "ReceiveInstrument must check ResolveInstrumentMode so local belt and hidden items are never slaved");

        var onInv = sync.Methods.Single(m => m.Name == "OnLocalInventory");
        var claim = sync.Methods.Single(m => m.Name == "ClaimItemToBelt");
        Assert(Calls(onInv, "OnLocalInstrumentEnteredBelt") && Calls(onInv, "OnLocalInstrumentLeftBelt") &&
            Calls(claim, "OnLocalInstrumentEnteredBelt"),
            "local belt insertion and withdrawal paths must notify instrument belt lifecycle hooks");

        var setHidden = sync.Methods.Single(m => m.Name == "SetRemoteInventoryVisual");
        var restoreLocal = sync.Methods.Single(m => m.Name == "RestoreLocalInventoryVisual");
        var applyCont = sync.Methods.Single(m => m.Name == "ApplyNativeContainerReplica");
        var releaseCont = sync.Methods.Single(m => m.Name == "ReleaseNativeContainerReplica");
        Assert(Calls(setHidden, "SyncInstrumentHiddenState") && Calls(restoreLocal, "SyncInstrumentHiddenState") &&
            Calls(applyCont, "SyncInstrumentHiddenState") && Calls(releaseCont, "SyncInstrumentHiddenState"),
            "remote inventory and container visibility transitions must sync detached instrument bobber visibility");
        var restoreLocalCalls = restoreLocal.Body.Instructions.Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name).ToList();
        Assert(restoreLocalCalls.LastIndexOf("SyncInstrumentHiddenState") > restoreLocalCalls.LastIndexOf("set_localScale"),
            "RestoreLocalInventoryVisual must reset localScale to Vector3.one before unhiding/parking detached bobber");

        var setInstHidden = sync.Methods.Single(m => m.Name == "SetInstrumentHidden");
        var applyFields = sync.Methods.Single(m => m.Name == "ApplyInstrumentFields");
        Assert(Calls(setInstHidden, "ClearRemoteFishVisuals") && Calls(applyFields, "SanitizeLineLength"),
            "SetInstrumentHidden must clear stale remote fish visuals and ApplyInstrumentFields must sanitize line length");

        var onReq = sync.Methods.Single(m => m.Name == "OnInstrumentRequest");
        var onReqCalls = onReq.Body.Instructions.Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name).ToList();
        int plausibleIdx = onReqCalls.IndexOf("IsHandoffPositionPlausible");
        int bufferIdx = onReqCalls.IndexOf("BufferInstrument");
        Assert(Calls(onReq, "ResolveInstrumentMode") && Calls(onReq, "SanitizeInboundLeaderKinematic") &&
            Calls(onReq, "SanitizeLineLength") && Calls(onReq, "IsValidQuaternion") &&
            Calls(onReq, "ClearRemoteFishVisuals") && Calls(onReq, "ClearInstrumentSamples") &&
            plausibleIdx >= 0 && bufferIdx > plausibleIdx,
            "leader OnInstrumentRequest must ignore belt/hidden instruments, sanitize sold fishing rod kinematic/floats/quaternions, clear stale fish/samples on local handoff, and validate RealPos before buffering/relaying");

        var applyScalar = sync.Methods.Single(m => m.Name == "ApplyScalarState");
        Assert(Calls(applyScalar, "OnInstrumentSold"),
            "ApplyScalarState must mirror ShipItemFishingRod.OnBuy bobber activation on sold=false->true");

        var restore = sync.Methods.Single(m => m.Name == "RestoreInstrument");
        Assert(Calls(restore, "InPersonalInventory") && Calls(restore, "CargoPortOf") &&
            Calls(restore, "ClearRemoteFishVisuals"),
            "RestoreInstrument must preserve belt/CargoCarrier ownership and clear stale remote fish visuals on reset");

        var pickup = sync.Methods.Single(m => m.Name == "NotifyPickup");
        var pickupCalls = pickup.Body.Instructions.Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name).ToList();
        int prepIdx = pickupCalls.IndexOf("PrepareLocalPickupPose");
        int lastInstIdx = pickupCalls.LastIndexOf("InstrumentPickedUp");
        Assert(prepIdx >= 0 && lastInstIdx > prepIdx && Calls(pickup, "OnLocalInstrumentLeftBelt"),
            "member NotifyPickup must run InstrumentPickedUp after PrepareLocalPickupPose and track pending belt withdrawals");
    }
}
