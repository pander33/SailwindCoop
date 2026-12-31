using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyNativeConsumeCustodyInput()
    {
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(AssemblyDefinition asm, string type, string name) =>
                asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
            int Call(MethodDefinition m, string target, int start = 0)
            {
                for (int i = start; i < m.Body.Instructions.Count; ++i)
                    if (m.Body.Instructions[i].Operand is MethodReference call && call.Name == target) return i;
                return -1;
            }

            var sealProjection = Find(plugin, "ItemSync", "ProjectNativeConsumption");
            Assert(Call(sealProjection, "TryProjectNewerNailDebit") >= 0 && Call(sealProjection, "IsSealCrateNegotiated") >= 0,
                "canonical sealing debit is wired into the live projection even after speculative placement revision advances");
            // A debit the server already gave a revision is not a new local change. Without a refreshed
            // comparison base the leader raises the revision again, and the server refuses the drinker's
            // next quick sip, which still names the revision of the previous one.
            int settledBefore = Call(sealProjection, "Settled");
            int debit = sealProjection.Body.Instructions.ToList().FindLastIndex(i => i.Operand is MethodReference m && m.Name == "ApplyScalarState");
            int rebased = sealProjection.Body.Instructions.ToList().FindIndex(i => i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.Name == "LastSemantic" && f.DeclaringType.Name == "ItemEntry");
            Assert(settledBefore >= 0 && settledBefore < debit && rebased > debit &&
                Call(sealProjection, "BuildStateInto", debit) is int rebuilt && rebuilt > debit && rebuilt < rebased,
                "a confirmed debit becomes the leader's published state only when nothing else was waiting to be published");
            var seal = Find(plugin, "BetterFishingCompat", "PreSealCrate");
            Assert(Call(seal, "BlockNativeDuringTransition") >= 0 && Call(seal, "UseAtomicSealing") >= 0 &&
                Call(seal, "IsSealCrateNegotiated") >= 0 && Call(seal, "TryRequest") >= 0 && Call(seal, "RequestSealFishCrate") >= 0,
                "enabled sealing selects negotiated V1, retains old session path and vetoes borrowed scene transitions");
            var late = Find(game, "GoPointer", "LateUpdate");
            int primary = Call(late, "MainButtonDown"), click = Call(late, "OnItemClick", primary);
            int release = Call(late, "OnDrop"), clear = Call(late, "DropItem", release);
            Assert(primary > clear && release >= 3 && clear == release + 2 && click > Call(late, "OnActivate", primary) &&
                late.Body.Instructions[clear + 5].Operand is Instruction reset && reset.Next.Next.Operand is FieldReference field &&
                field.Name == "currentThrowPower" && late.Body.Instructions[primary + 1].OpCode.FlowControl == FlowControl.Cond_Branch,
                "Sailwind entry points must still expose the checked throw reset and pre-activation click guard sites");
            var crate = game.MainModule.GetType("CrateInventoryButton").Methods.Single(m => m.Name == "OnActivate" && m.Parameters.Count == 1);
            var belt = Find(game, "GPButtonInventorySlot", "OnItemClick");
            Assert(Call(crate, "InsertItem") >= 0 && Call(crate, "OnDrop") > Call(crate, "InsertItem") && Call(belt, "InsertItem") >= 0,
                "container clicks write custody before DropItem; a DropItem prefix alone cannot protect them");

            MethodDefinition Patch(string type, string method) => Find(plugin, type, method);
            var sync = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            var identity = sync.Methods.Single(m => m.Name == "TryNativeConsumptionIdentity" && m.Parameters.Count == 5);
            var consumable = Patch("ItemSync", "IsNativeConsumableItem");
            var consumableTypes = consumable.Body.Instructions
                .Where(i => i.OpCode.Code == Code.Isinst && i.Operand is TypeReference)
                .Select(i => ((TypeReference)i.Operand).Name)
                .ToArray();
            foreach (string typeName in new[] { "ShipItemFood", "ShipItemBottle", "ShipItemElixir", "ShipItemRandomElixir", "ShipItemSoup" })
                Assert(consumableTypes.Contains(typeName),
                    "leader reliable hand publication must cover native consumable " + typeName);
            var capture = Patch("ItemSync", "CaptureOperationState");
            var build = Patch("ItemSync", "BuildStateInto");
            var revisionWrite = build.Body.Instructions.ToList().FindIndex(i => i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.Name == "Revision" && f.DeclaringType.Name == "ItemEntry");
            Assert(Call(Patch("ItemSync", "CaptureOperationItems"), "CaptureOperationState") >= 0 &&
                Call(Patch("ItemSync", "CaptureOperationParticipant"), "CaptureOperationState") >= 0 &&
                Call(Patch("ItemSync", "CaptureOperationItem"), "CaptureOperationState") >= 0 &&
                Call(capture, "get_IsHostSession") >= 0 && Call(capture, "BuildStateInto") > Call(capture, "get_IsHostSession") &&
                Call(build, "GetTrackedRevision") >= 0 && revisionWrite > Call(build, "GetTrackedRevision") &&
                build.Body.Instructions.Skip(Call(build, "GetTrackedRevision")).Take(revisionWrite - Call(build, "GetTrackedRevision"))
                    .Any(i => i.OpCode.Code == Code.Ret),
                "member delta snapshots return before simulator revision authorship, including whole-registry scans");
            int preBuild = Call(identity, "BuildStateInto");
            int deckGate = Enumerable.Range(0, identity.Body.Instructions.Count)
                .FirstOrDefault(i => identity.Body.Instructions[i].Operand is MethodReference mr &&
                    mr.Name == "DeckAuthorityHeld" && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.Name == "UInt16");
            int blockHandover = Call(identity, "BlockHandoverItemMessage");
            int identityRevWrite = identity.Body.Instructions.ToList().FindIndex(i => i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.Name == "Revision" && f.DeclaringType.Name == "ItemEntry");
            int identitySend = Call(identity, "Send");
            Assert(preBuild > 0 &&
                Call(identity, "IsNativeConsumableItem") >= 0 &&
                Call(identity, "get_IsHostSession") >= 0 &&
                Call(identity, "CrateIdOf") >= 0 && Call(identity, "CrateIdOf") < preBuild &&
                Call(identity, "PersonalInventorySlotOf") >= 0 && Call(identity, "PersonalInventorySlotOf") < preBuild &&
                Call(identity, "CargoPortOf") >= 0 && Call(identity, "CargoPortOf") < preBuild &&
                deckGate > preBuild && blockHandover > preBuild &&
                identityRevWrite > deckGate && identityRevWrite > blockHandover &&
                identitySend > identityRevWrite &&
                Call(identity, "GetTrackedRevision", identitySend) > identitySend &&
                Call(Patch("DedicatedClientSession", "HandleNativeConsumptionPacket"), "ReconcileRefusedConsumption") >= 0 &&
                Call(Patch("ItemSync", "ReconcileRefusedConsumption"), "CanReconcileHand") >= 0,
                "leader validates custody before BuildStateInto, checks handover gating before bumping revision/sending, and refused hands can repair downward");
            // The request names the tracked revision (seed, entry or gate). The hand published
            // before it must not carry an older entry revision, or the server refuses one of them.
            bool ReadsHeldRevision(int at) => identity.Body.Instructions[at].OpCode.Code == Code.Ldfld &&
                identity.Body.Instructions[at].Operand is FieldReference f && f.Name == "Revision" && f.DeclaringType.Name == "ItemStateMsg";
            Assert(ReadsHeldRevision(identityRevWrite - 1) && identityRevWrite < Call(identity, "Settled"),
                "leader hand publication first raises a lagging entry to the tracked revision used by its intent");

            var queueSoup = Patch("DedicatedClientSession", "QueueSoupFrame");
            int queueIdCall = Call(queueSoup, "TryNativeConsumptionIdentity");
            Assert(queueIdCall > 0 && queueSoup.Body.Instructions[queueIdCall - 1].OpCode.Code == Code.Ldc_I4_0,
                "QueueSoupFrame never publishes a leader hand snapshot every input frame");
            var flushSoup = Patch("DedicatedClientSession", "FlushSoupFrames");
            int flushCheck = Call(flushSoup, "ShouldFlush");
            int flushIdCall = Call(flushSoup, "TryNativeConsumptionIdentity");
            Assert(flushCheck >= 0 && flushIdCall > flushCheck,
                "FlushSoupFrames checks ShouldFlush before passing publishLeaderHand to TryNativeConsumptionIdentity");

            bool RemovesPendingReassert(MethodDefinition m, int beforeIndex = int.MaxValue)
            {
                var ins = m.Body.Instructions;
                for (int i = 0; i < ins.Count && i < beforeIndex; i++)
                {
                    if (ins[i].OpCode.Code == Code.Ldfld && ins[i].Operand is FieldReference f &&
                        f.Name == "_pendingPickupReassert")
                    {
                        for (int j = i + 1; j < ins.Count && j < i + 6 && j < beforeIndex; j++)
                            if (ins[j].Operand is MethodReference mr && mr.Name == "Remove")
                                return true;
                    }
                }
                return false;
            }
            var claimBelt = Patch("ItemSync", "ClaimItemToBelt");
            Assert(RemovesPendingReassert(Patch("ItemSync", "DestroyClientEntry")) &&
                RemovesPendingReassert(claimBelt, Call(claimBelt, "SyncServerBeltTransition")) &&
                RemovesPendingReassert(Patch("ItemSync", "OnLocalInventory")) &&
                RemovesPendingReassert(Patch("ItemSync", "NotifyDrop")) &&
                RemovesPendingReassert(Patch("ItemSync", "NotifyForcedLocalDrop")),
                "_pendingPickupReassert is cleaned up on destroy and belt/early-return drop paths");
            // State, AltActivate, RodHook and a cargo or belt withdrawal all leave the item in the hand.
            foreach (bool vacant in new[] { true, false })
                Assert(PickupReassertPolicy.Decide(false, false, false, vacant, inHand: true) == PickupReassertChange.Keep &&
                    PickupReassertPolicy.Decide(false, false, false, vacant, inHand: false) == PickupReassertChange.Cancel &&
                    PickupReassertPolicy.Decide(false, false, releases: true, vacant: vacant, inHand: true) == PickupReassertChange.Cancel,
                    "only an action that ends the hand may lose its unacknowledged pickup");
            Assert(PickupReassertPolicy.Decide(true, false, false, vacant: true, inHand: true) == PickupReassertChange.Arm &&
                PickupReassertPolicy.Decide(false, true, false, vacant: true, inHand: true) == PickupReassertChange.Arm &&
                PickupReassertPolicy.Decide(false, true, false, vacant: true, inHand: false) == PickupReassertChange.Cancel &&
                PickupReassertPolicy.Decide(true, false, false, vacant: false, inHand: true) == PickupReassertChange.Cancel,
                "a vacancy arms the pickup replay; a pickup sent to a real leader replaces it");
            var pruneReasserts = Patch("ItemSync", "PruneLocalPickupReasserts");
            Assert(Call(Patch("ItemSync", "BuildRequest"), "Decide") >= 0 &&
                Call(Patch("ItemSync", "SendLocalHeldPose"), "PruneLocalPickupReasserts") >= 0 &&
                RemovesPendingReassert(pruneReasserts),
                "destroyed items and suppressed drops cannot leave a pickup replay that blocks admin flight");
            Assert(Call(Patch("ItemSync", "NotifyBroomActivated"), "BuildRequest") < 0 &&
                Call(pruneReasserts, "get_PendingRequest") >= 0 &&
                Call(pruneReasserts, "set_PendingDrop") >= 0 &&
                pruneReasserts.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
                    i.Operand is FieldReference f && f.Name == "PendingInteraction"),
                "leader broom pulses do not arm member PendingInteraction and expired/rejected interactions cannot lock HasUnsettledAdminBodyFlight");

            var resolveHull = Patch("PlayerEmbarkGuard", "ResolvePlayerColliderHull");
            int getComp = Call(resolveHull, "GetComponent");
            int nullEq = Call(resolveHull, "op_Equality");
            Assert(getComp > 0 && nullEq >= 0 && nullEq < getComp,
                "ResolvePlayerColliderHull guards against null collider before calling GetComponent");
            var stream = Patch("ItemSync", "StreamLocalPose");
            Assert(Call(Patch("ItemSync", "BuildRequest"), "get_LeaderNetId") >= 0 &&
                Call(stream, "get_LeaderNetId") >= 0 && Call(stream, "SendRequest") > Call(stream, "get_LeaderNetId"),
                "a pickup during a vacancy survives until an elected leader can receive it");
            var bind = Patch("ItemPatches", "BindNativeWallRelease");
            var install = Patch("ItemPatches", "InstallNativeWallInputs");
            Assert(bind.Body.Instructions.Any(i => i.Operand as string == "MainButtonDown") &&
                bind.Body.Instructions.Any(i => i.Operand as string == "CheckedHeldItemInteraction") &&
                Call(install, "TryPatch") >= 0 && Call(install, "TryPatch") < install.Body.Instructions.ToList().FindIndex(i =>
                    i.Operand is FieldReference f && f.Name == "NativeWallUnityQualified") &&
                Call(Patch("ItemPatches", "OnNativeWallRelease"), "BlocksPendingItem") >= 0 &&
                Call(Patch("ItemPatches", "CheckedHeldItemInteraction"), "BlocksPendingItem") >= 0 &&
                Call(Patch("NativeConsumptionPatches", "Apply"), "get_NativeConsumeCustodyInputReady") >= 0,
                "vanilla release and activation fences must bind independently of wall placement and qualify native consume use");

            var eat = Patch("ItemPatches", "PreEatFood");
            var ownership = Patch("NativeConsumptionPatches", "OwnsNativeFood");
            Assert(eat.Parameters.Any(p => p.Name == "__runOriginal" && p.ParameterType.Name == "Boolean") &&
                Call(eat, "OwnsNativeFood") >= 0 && Call(eat, "NotifyConsume") > Call(eat, "OwnsNativeFood") &&
                Call(ownership, "ClaimsEatFood") >= 0 &&
                Call(Patch("NativeConsumptionPatches", "BeforeConsume"), "TryBeginNativeConsumption") >
                    Call(Patch("NativeConsumptionPatches", "BeforeConsume"), "ClaimsEatFood"),
                "ownership precedes all native eligibility checks and blocks a second destructive request after an accepted or refused intent");
            var sent = Patch("DedicatedClientSession", "ObserveMushroomSampleSent");
            var projection = Patch("DedicatedClientSession", "ApplyPendingMushroom");
            Assert(Call(Patch("DedicatedClientSession", "SendCharacterStateAndReturn"), "ObserveMushroomSampleSent") >
                Call(Patch("DedicatedClientSession", "SendCharacterStateAndReturn"), "SendNativeConsumptionEnvelope") &&
                Call(Patch("DedicatedClientSession", "PollNativeConsumption"), "ApplyPendingMushroom") >= 0 &&
                projection.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "_mushroomOperation") &&
                sent.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "_mushroomOperation"),
                "confirmed presentation resumes after native Awake; sample retirement follows the reliable send");

            var fall = Patch("PlayerKnockdown", "ReleasePointerOnce");
            var retry = Patch("PlayerKnockdown", "RetryReleaseAfterConsume");
            var handle = Patch("PlayerKnockdown", "HandlePointer");
            var getUp = Patch("PlayerKnockdown", "GetUp");
            bool ReadsField(Instruction i, string name) =>
                i.OpCode.Code == Code.Ldfld && i.Operand is FieldReference f && f.Name == name;
            int downCheck = handle.Body.Instructions.ToList().FindIndex(i => ReadsField(i, "_body"));
            Assert(downCheck >= 0 && downCheck < Call(handle, "RetryReleaseAfterConsume") &&
                getUp.Body.Instructions.Any(i => ReadsField(i, "_releaseAfterConsume") &&
                    i.Next.Operand is MethodReference method && method.Name == "Clear"),
                "standing cancels a stale drop instead of serving it after the drink settles");
            Assert(Call(fall, "BlocksPendingItem") >= 0 && Call(fall, "set_Item") > Call(fall, "BlocksPendingItem") &&
                Call(retry, "GetHeldItem") >= 0 && Call(retry, "BlocksPendingItem") > Call(retry, "GetHeldItem") &&
                Call(retry, "ReleasePointer") > Call(retry, "BlocksPendingItem") &&
                Call(Patch("PlayerKnockdown", "HandlePointer"), "RetryReleaseAfterConsume") >= 0,
                "knockdown remembers an exact pending held item and retries only after its custody fence clears");
        }
        WithRuntimeAssembly(plugin =>
        {
            const BindingFlags priv = BindingFlags.Static | BindingFlags.NonPublic;
            var route = plugin.GetType("SailwindCoop.WorldServer.NativeConsumptionRules", true).GetMethod("ClaimsEatFood", priv);
            bool Owns(bool native, bool complete, int prefab) =>
                (bool)route.Invoke(null, new object[] { native, complete, prefab });
            foreach (int prefab in new[] { 31, 43, 342 })
                Assert(Owns(true, false, prefab) && Owns(true, true, prefab) && !Owns(false, false, prefab),
                    "ordinary pinned food stays on the native path regardless of receipt readiness; no durable capability leaves vanilla");
            Assert(Owns(true, true, 48) && !Owns(true, false, 48) &&
                !Owns(true, true, 156) && !Owns(true, true, -1) && !Owns(true, true, 9000),
                "negotiated mushroom, soup, unknown and modded prefab routes stay distinct");

            var game = Assembly.LoadFrom(GameAssemblyPath());
            var native = game.GetType("GoPointer", true).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic);
            var hooks = plugin.GetType("SailwindCoop.Sync.ItemPatches", true);
            var bind = hooks.GetMethod("BindNativeWallRelease", priv);
            var code = PatchProcessor.GetOriginalInstructions(native);
            var patched = ((IEnumerable<CodeInstruction>)bind.Invoke(null, new object[] {code})).ToList();
            var inserted = patched.Where(i => i.operand is MethodInfo m && m.DeclaringType == hooks)
                .Select(i => ((MethodInfo)i.operand).Name).ToArray();
            Assert(inserted.SequenceEqual(new[]{"OnNativeWallRelease", "CheckedHeldItemInteraction"}) &&
                (bool)hooks.GetProperty("NativeConsumeCustodyInputReady", priv).GetValue(null),
                "actual IL from this exact installed game binds both guards without needing to start Unity");
        });
    }
}
