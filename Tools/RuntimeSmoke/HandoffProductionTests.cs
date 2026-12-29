using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static class HandoffProductionTests
{
    private static bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

    internal static void Run(Action<string, Action> test, Action<bool, string> assert, string gamePath)
    {
        test("Dedicated deck freeze covers manifest and its mutating revision builder until ordered commit", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            var takeover = plugin.MainModule.Types.Single(t => t.Name == "VesselHandoverClient");
            var bubbles = plugin.MainModule.Types.Single(t => t.Name == "BubbleClientController");
            MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
            int CallIndex(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference call && call.Name == name);
            var spawn = Find(items, "BroadcastSpawn");
            var build = Find(items, "BuildStateInto");
            var prepare = Find(takeover, "ApplyTakeover");
            var tick = Find(takeover, "TickInWorld");
            assert(Calls(Find(items, "IsLeaderManifestReady"), "HandoverManifestHeld") &&
                Calls(Find(items, "SendManifest"), "HandoverManifestHeld") &&
                CallIndex(spawn, "DeckAuthorityHeld") >= 0 &&
                CallIndex(spawn, "DeckAuthorityHeld") < CallIndex(spawn, "BuildState"),
                "manifest could sample speculative deck pose on epoch 4 before the same-vessel snapshot");
            assert(CallIndex(build, "DeckAuthorityHeld") >= 0 &&
                CallIndex(build, "DeckAuthorityHeld") < CallIndex(build, "Settled"),
                "new leader with LastSemantic=null could increment the same revision before overlay");
            assert(Calls(Find(items, "HandoverDeckReady"), "ConfirmedHandoverRevision") &&
                Calls(Find(items, "ApplyHandoverDeckItems"), "ConfirmedHandoverRevision") &&
                !Calls(Find(items, "ApplyHandoverDeckItems"), "GetTrackedRevision"),
                "a speculative prior leader revision can still out-rank the server's handover");
            assert(CallIndex(tick, "get_UsesDeckFence") >= 0 && CallIndex(tick, "HandoverDeckReady") >= 0 &&
                CallIndex(tick, "HandoverDeckReady") < CallIndex(tick, "ApplyTakeover") &&
                Calls(prepare, "ApplyHandoverDeckItems") && !Calls(prepare, "NotifyHandoverPromoted") &&
                Calls(Find(takeover, "OnCommit"), "FinishDeckTakeover") &&
                Calls(Find(takeover, "FinishDeckTakeover"), "ReleaseHandoverDeckItems"),
                "negotiated authority released before late cargo is bound and a matching commit is received");
            assert(Find(bubbles, "OnBubbleAssign").Body.Instructions.Any(i => i.Operand is FieldReference field &&
                field.Name == "PendingHandoverBoatIndices") && Calls(Find(bubbles, "Tick"), "get_SupportsDeckHandoverFence"),
                "legacy timeout could release a negotiated pending vessel");
        });
        test("Dedicated failover accepts verified stationary attachments without loosening physics", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var ready = Find("HandoverDeckReady");
            var bound = Find("MatchesBoundDeckAttachment");
            assert(Calls(ready, "CanApplyDeckPose") && Calls(ready, "RepeatsStationaryDeckRow") &&
                Calls(ready, "MatchesBoundDeckAttachment") && Calls(bound, "WallProxyAligned") &&
                Calls(bound, "GetBody") && Calls(bound, "get_parent") &&
                bound.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "attached"),
                "an attached native replica can deadlock handover, or an unverified one bypasses the fence");
            assert(Calls(Find("ApplyHandoverDeckItems"), "CanApplyDeckPose") &&
                !Calls(Find("ApplyHandoverDeckItems"), "MatchesBoundDeckAttachment") &&
                !Calls(bound, "SetPuppet") && !Calls(bound, "SetPositionAndRotation"),
                "stationary duplicate must never enter the moving-item overlay");
        });
        test("Brig restart accepts native joint rotation but keeps static wall tolerances and support checks", () =>
        {
            float error = (4.48f - 0.128f) - 4.35f;
            assert(DedicatedItemPolicy.DeckPositionMatches(error * error) &&
                !DedicatedItemPolicy.WallProxyAligned(error * error, 0.95f) &&
                DedicatedItemPolicy.WallProxyAligned(error * error, -1f) &&
                !DedicatedItemPolicy.DeckPositionMatches(0.04f * 0.04f) &&
                !DedicatedItemPolicy.DeckPositionMatches(float.NaN), "joint and fixed wall tolerances conflated");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var bound = Find("MatchesBoundDeckAttachment");
            var cold = Find("ReconcileColdWakeupDeckItems");
            var dynamicGate = Find("CanEnterPendingDynamic");
            assert(Calls(cold, "get_parent") && Calls(cold, "HasVerifiedNativeLampHook") &&
                Calls(bound, "HasVerifiedNativeLampHook") && Calls(bound, "NativeHangPosition") &&
                Calls(bound, "MatchesDeckSupport") && Calls(bound, "DeckPositionMatches") &&
                Calls(bound, "VerifiedHook") && Calls(bound, "MatchesCookSlot") &&
                Calls(Find("MatchesCookSlot"), "GetCurrentCookTrigger") &&
                Calls(Find("MatchesDeckSupport"), "MatchesDeckReplica"),
                "inStove alone must never validate a lamp, stove slot or mod holder");
            assert(Calls(dynamicGate, "IsHanging") && Calls(dynamicGate, "IsAttached") &&
                Calls(dynamicGate, "IsHung") && Calls(dynamicGate, "InStove") &&
                Calls(Find("CanApplyDeckPose"), "CanEnterPendingDynamic") &&
                Calls(Find("ReleaseHandoverDeckItems"), "ShouldSkipPromotionPhysics"),
                "an attached item can enter loose capture, pose or velocity playback");
        });
        test("cold stove fuel requires matching bootstrap roots and a frozen native child before and after reconcile", () =>
        {
            var ledger = new ClientItemLedger();
            bool Matches(uint id) => DedicatedItemPolicy.ColdDeckBaseline(ledger, 10060, id, 4);
            ledger.TryAcceptSnapshot(1, 4, 10060, 0, true);
            ledger.TryAcceptSnapshot(2, 4, 10060, 0, true);
            assert(Matches(1) && Matches(2) && !Matches(3), "missing cold baseline accepted or valid pair lost");
            ledger.TryAcceptSnapshot(2, 4, 10061, 0, true);
            assert(!Matches(2), "stove on another boat accepted");
            ledger.TryAcceptSnapshot(2, 4, 10060, 1, true);
            assert(!Matches(2), "contained stove accepted");
            ledger.TryAcceptSnapshot(2, 4, 10060, 0, false);
            assert(!Matches(2), "peer snapshot treated as cold baseline");
            ledger.TryAcceptSnapshot(2, 5, 10060, 0, true);
            ledger.MarkTombstone(1, 4);
            assert(!Matches(2) && !Matches(1), "changed or tombstoned endpoint accepted");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var fuel = Find("TryMatchDeckFuel");
            assert(Calls(fuel, "TryGetBoundFuelStove") && Calls(fuel, "get_activeSelf") &&
                Calls(fuel, "MatchesAppliedDeckState") && Calls(fuel, "MatchesFuelSocket") &&
                Calls(fuel, "ColdDeckBaseline") && Calls(fuel, "MatchesDeckSupport") &&
                Calls(Find("ReconcileHandoverDeck"), "TryMatchDeckFuel") &&
                Calls(Find("HandoverDeckReady"), "TryMatchDeckFuel") &&
                Calls(Find("HandoverDeckReady"), "MatchesCapturedFuel") &&
                Calls(Find("MatchesCapturedFuel"), "TryMatchDeckFuel"),
                "cold or late insertion bypasses binding proof, or a stale proof survives takeover");
        });
        test("handover warning identifies the blocked item and reports once after grace", () =>
            Program.WithRuntimeAssembly(assembly =>
            {
                const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic;
                var type = assembly.GetType("SailwindCoop.Sync.VesselHandoverClient", true);
                var pending = type.GetNestedType("PendingTakeover", Hidden);
                var report = type.GetMethod("ReportWait", Hidden | System.Reflection.BindingFlags.Static);
                var blocked = assembly.GetType("SailwindCoop.Sync.ItemSync", true)
                    .GetMethod("DeckBlocked", Hidden | System.Reflection.BindingFlags.Static);
                object[] failure = { null, "lamp joint", 1243940405u };
                assert(!(bool)blocked.Invoke(null, failure) && (string)failure[0] == "item #1243940405 lamp joint",
                    "lost deck blocker id or reason");
                var item = Activator.CreateInstance(pending, true);
                var reported = pending.GetField("Reported");
                object[] args = { item, "deck-ready " + failure[0] };
                report.Invoke(null, args);
                assert(!(bool)reported.GetValue(item), "reported during grace");
                pending.GetField("WaitElapsed").SetValue(item, 3f);
                var snapshot = pending.GetField("Snapshot");
                snapshot.SetValue(item, Activator.CreateInstance(snapshot.FieldType));
                report.Invoke(null, args);
                assert((bool)reported.GetValue(item), "did not mark the takeover as reported");
                report.Invoke(null, args);
            }));
        test("Bubble producer negotiation gates live adapter suppression and guest loot", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
            var resolver = Find("DedicatedClientSession", "ResolveLiveRuntimeFeatureFlags");
            foreach (string adapter in new[] { "SeaLifeCompat", "BetterNpcBoatsCompat", "RandomEncountersCompat" })
                assert(resolver.Body.Instructions.Any(i => i.Operand is MethodReference call && call.DeclaringType.Name == adapter &&
                    (call.Name == "get_Enabled" || call.Name == "get_SyncEnabled")), adapter + " advertised by GUID alone");
            var remote = Find("SessionGateway", "HasRemoteModFeature");
            assert(Calls(remote, "FilterRemoteFeatures") && Calls(remote, "get_ProducerFeatures") &&
                Calls(remote, "get_EffectiveModFeatures") && Calls(Find("SeaLifeCompat", "get_IsGuest"), "HasRemoteModFeature") &&
                Calls(Find("BetterNpcBoatsCompat", "get_ClientActive"), "HasRemoteModFeature") &&
                Calls(Find("RandomEncountersCompat", "get_ClientActive"), "HasRemoteModFeature"),
                "native suppression is disconnected from the host or assignment's adapter mask");
            assert(Calls(Find("RandomEncountersCompat", "PreClientSkip"), "get_ClientInSession") &&
                Calls(Find("RandomEncountersCompat", "PreClientLoadEncounter"), "get_ClientInSession") &&
                Calls(Find("RandomEncountersCompat", "PreFlotsamSpawnItem"), "get_ClientInSession"),
                "followers can start mutable native encounters, import guest data or mint loot");
        });
        test("Dedicated vanilla NPC source change releases the old puppets before accepting the next producer", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var npc = plugin.MainModule.Types.Single(t => t.Name == "NpcBoatSync");
            var assign = plugin.MainModule.Types.Single(t => t.Name == "BubblesDedicatedModule");
            var dispatch = assign.Methods.Single(m => m.HasBody && Calls(m, "OnDedicatedProducerChanged"));
            assert(Calls(dispatch, "ProducerChanged") &&
                Calls(npc.Methods.Single(m => m.Name == "OnDedicatedProducerChanged"), "ReleaseSlavedBoats"),
                "legacy nonproducer would leave the last modern writer's native NPCs frozen");
        });
        test("instrument handoff restores the full snapshot before discarding it and before native simulation", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            using (var game = AssemblyDefinition.ReadAssembly(gamePath))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var restore = items.Methods.Single(m => m.Name == "RestoreInstrument");
                var calls = restore.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(calls.IndexOf("ApplyInstrumentFields") >= 0 && calls.IndexOf("ResumeFishSimulation") > calls.IndexOf("ApplyInstrumentFields") &&
                    calls.IndexOf("ClearInstrumentSamples") > calls.IndexOf("ResumeFishSimulation"), "handoff clears the only full fish snapshot before applying it");
                var resume = items.Methods.Single(m => m.Name == "ResumeFishSimulation");
                string[] fields = { "fishTimer", "pullForce", "snapTimer", "lastLineLength" };
                var fish = game.MainModule.Types.Single(t => t.Name == "FishingRodFish");
                foreach (string field in fields)
                    assert(fish.Fields.Any(f => f.Name == field) && resume.Body.Instructions.Any(i => Equals(i.Operand, field)), "missing native handoff field " + field);
                var patches = plugin.MainModule.Types.Single(t => t.Name == "InstrumentPosePatches");
                assert(Calls(patches.Methods.Single(m => m.Name == "PreFish"), "SuppressInstrumentSimulation") &&
                    Calls(patches.Methods.Single(m => m.Name == "PreSimulation"), "SuppressInstrumentSimulation"), "native simulation bypasses authority handoff");
                assert(Calls(items.Methods.Single(m => m.Name == "SuppressInstrumentSimulation"), "RestoreInstrument"), "authority check does not finish restoring the child");
            }
        });
        test("historical held poses have separate ingress and relay without weakening action gates", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                assert(Calls(items.Methods.Single(m => m.Name == "OnItemRequest"), "ApplyAcceptedItemRequest") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest"), "ReceiveHistoricalHeldPose"),
                    "host loses history before it can reach third player");
                var historical = items.Methods.Single(m => m.Name == "ReceiveHistoricalHeldPose");
                var localInsert = historical.Body.Instructions.Single(i => i.Operand is MethodReference call &&
                    call.DeclaringType.Name == "SupportPoseBuffer" && call.Name == "Push");
                assert(localInsert.Next.OpCode.Code == Mono.Cecil.Cil.Code.Pop,
                    "relay is still conditional on the host's local playback accepting the sample");
                assert(historical.Body.Instructions.Any(i => i.Operand is MethodReference send &&
                    send.DeclaringType.Name == "SessionGateway" && send.Name == "Send") && !historical.Body.Instructions.Any(i =>
                    i.Operand is FieldReference f && f.Name == "HeldSample" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld), "relay replaced the newest source pose");
                assert(Calls(items.Methods.Single(m => m.Name == "TryApplyItemState"), "SameHeldAttachment"), "client history bypasses lifecycle identity");
                var players = plugin.MainModule.Types.Single(t => t.Name == "PlayerSync");
                assert(Calls(players.Methods.Single(m => m.Name == "OnPlayerState"), "TryBufferRemotePose") &&
                    Calls(players.Methods.Single(m => m.Name == "TryBufferRemotePose"), "get_Restarted"),
                    "avatar did not discard stale segments when its source history restarted");
                var support = plugin.MainModule.Types.Single(t => t.Name == "SupportPoseBuffer");
                assert(Calls(support.Methods.Single(m => m.Name == "Push"), "get_Restarted"),
                    "held poses did not discard stale segments when their source history restarted");
                assert(Calls(players.Methods.Single(m => m.Name == "InsertReorderedPose"), "EndOfRun"),
                    "avatar does not rebuild support groups from ordered source samples");
                var anchor = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
                var mooring = plugin.MainModule.Types.Single(t => t.Name == "MooringSync").NestedTypes.Single(t => t.Name == "Carry");
                assert(anchor.Fields.Single(f => f.Name == "_slave").FieldType.Name == "SupportPoseBuffer" &&
                    mooring.Fields.Single(f => f.Name == "Pose").FieldType.Name == "SupportPoseBuffer", "specialized carry still clears a single-frame buffer");
            }
        });
        test("real item and anchor receiver paths respect native storage and reject competing hands", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var apply = items.Methods.Single(m => m.Name == "TryApplyItemState");
                var calls = apply.Body.Instructions.Where(i => i.Operand is MethodReference)
                    .Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(calls.IndexOf("TryApplyCargoMembership") >= 0 &&
                    calls.IndexOf("TryApplyCargoMembership") < calls.IndexOf("Apply") &&
                    calls.IndexOf("TryApplyCrateMembership") >= 0 &&
                    calls.IndexOf("TryApplyCrateMembership") < calls.IndexOf("Apply"),
                    "container exits must happen before new native stove and container placement");
                assert(Calls(apply, "ApplyNativeContainerReplica") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyRemote"), "PreserveNativeContainerPose"),
                    "stored items can still be driven by the generic replica loop");
                var container = items.Methods.Single(m => m.Name == "ApplyNativeContainerReplica");
                assert(Calls(container, "RestoreHiddenVisualsOnly") && Calls(container, "SetRootCollider") &&
                    Calls(container, "ToggleCollider") && Calls(container, "ClearHeldPose"),
                    "container transition does not suspend loose visuals and pose");
                var anchor = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
                var receive = anchor.Methods.Single(m => m.Name == "OnAnchorState");
                var cancel = anchor.Methods.Single(m => m.Name == "CancelDeniedPickup");
                assert(Calls(anchor.Methods.Single(m => m.Name == "OnAnchorRequest"), "MayChangeHolder") &&
                    Calls(receive, "IsPickupDenied") && Calls(receive, "CancelDeniedPickup") &&
                    Calls(cancel, "GetHeldItem") && Calls(cancel, "Begin") && Calls(cancel, "DropItem"),
                    "authoritative denial can still leave a ghost hand or echo a drop");
            }
        });
        test("Installed GoPointer sends an empty-hand loose-crate deposit through the native cart call", () =>
        {
            using (var vanilla = AssemblyDefinition.ReadAssembly(gamePath))
            {
                var late = vanilla.MainModule.GetType("GoPointer").Methods.Single(m => m.Name == "LateUpdate").Body.Instructions;
                int insert = late.ToList().FindIndex(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "CargoCarrier" && mr.Name == "InsertItem");
                assert(insert >= 40, "native GoPointer cart insert disappeared");
                var cartPath = late.Skip(insert - 37).Take(38).ToList();
                assert(cartPath.Any(i => i.Operand is FieldReference field && field.Name == "pointedAtButton") &&
                    cartPath.Any(i => i.Operand is FieldReference field && field.Name == "loadingCargoMode") &&
                    late.Take(insert).Where(i => i.Operand is MethodReference mr && mr.Name == "AltButtonDown").Last().Next
                        .Next.Next.Operand is FieldReference f && f.Name == "heldItem",
                    "native deposit no longer targets a loose pointed-at crate while hands are empty");
            }
        });
        test("Dedicated anchor carrier reclaims once after authority handoff; denial and timeout remain fenced", () =>
        {
            var clock = AnchorStateGate.Clock;
            long now = 100;
            AnchorStateGate.Clock = () => now;
            try
            {
                const uint carrier = 3, promoted = 2;
                var gate = new AnchorStateGate();
                gate.ObserveHolder(carrier, carrier);
                assert(!gate.NeedsPickup(true, true), "old host confirmed this hand");
                gate = new AnchorStateGate(); // ResetClientResync on leader change
                assert(!gate.NeedsPickup(true, false), "cannot send before route assignment");
                assert(gate.NeedsPickup(true, true), "first follower tick must send a reliable pickup");
                gate.Begin(71);
                assert(!gate.NeedsPickup(true, true) && !gate.Receive(1, 0, 0, carrier), "cannot repeat or consume an unsolicited pose");
                now += AnchorStateGate.PendingTimeoutMs;
                assert(gate.NeedsPickup(true, true), "recover a request lost before commit");
                gate.Begin(72);
                assert(!gate.Receive(2, carrier, 71, carrier), "old acknowledgement unblocked the retry");
                assert(AnchorStateGate.MayChangeHolder(carrier, 0) && gate.Receive(3, carrier, 72, carrier), "new authority cannot confirm");
                gate.ObserveHolder(carrier, carrier);
                assert(!gate.NeedsPickup(true, true), "confirmed hand must use poses only");
                assert(gate.Receive(4, 0, 0, carrier), "lost authoritative holder snapshot");
                gate.ObserveHolder(carrier, 0);
                assert(gate.NeedsPickup(true, true), "late promotion reset requires re-assertion");
                gate.Begin(73);
                assert(!AnchorStateGate.MayChangeHolder(carrier, promoted) && gate.IsPickupDenied(carrier, 73, carrier, promoted) &&
                    gate.Receive(5, carrier, 73, carrier), "promoted leader's own hand was overridden");
                assert(!gate.NeedsPickup(false, true), "denied hand cannot reattach");
            }
            finally { AnchorStateGate.Clock = clock; }
        });

        test("AnchorStateGate pending request expires after timeout so host updates resume", () =>
        {
            var prevClock = AnchorStateGate.Clock;
            long now = 1000;
            AnchorStateGate.Clock = () => now;
            try
            {
                var gate = new AnchorStateGate();
                gate.Begin(7);
                assert(gate.HasPending, "pending request should be active immediately");
                assert(!gate.Receive(1, requester: 0, request: 0, localPlayer: 2), "unrelated snapshot blocked before timeout");
                now += AnchorStateGate.PendingTimeoutMs - 1;
                assert(gate.HasPending, "pending request should stay active right before timeout");
                assert(!gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "unrelated snapshot still blocked before timeout");
                now += 1;
                assert(!gate.HasPending, "pending request should expire at timeout");
                assert(gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "host snapshot accepted after timeout");
                assert(!gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "duplicate revision still rejected");

                gate.Begin(8);
                assert(gate.Receive(3, requester: 2, request: 8, localPlayer: 2), "matching ack clears pending immediately");
                assert(!gate.HasPending, "pending cleared by ack");
            }
            finally { AnchorStateGate.Clock = prevClock; }
        });
        test("PendingMooringState pending request expires after timeout so host state applies", () =>
        {
            var prevClock = PendingMooringState<string>.Clock;
            long now = 2000;
            PendingMooringState<string>.Clock = () => now;
            try
            {
                var pending = new PendingMooringState<string>();
                pending.BeginRequest(11);
                assert(pending.HasPending, "pending mooring request should be active");
                assert(!pending.Receive(0, 0, localPlayer: 2, state: "stale"), "host state blocked before timeout");
                assert(!pending.Receive(2, 11, localPlayer: 2, state: "wait", waitingTarget: true), "waitingTarget does not clear pending");
                now += PendingMooringState<string>.PendingTimeoutMs - 1;
                assert(pending.HasPending, "still pending before timeout");
                now += 1;
                assert(!pending.HasPending, "expired at timeout");
                assert(pending.Receive(0, 0, localPlayer: 2, state: "host"), "host state accepted after timeout");
                string applied = null;
                pending.TryApply(false, s => { applied = s; return true; });
                assert(applied == "host", "host state applied after timeout");

                pending.BeginRequest(12);
                assert(pending.Receive(2, 12, localPlayer: 2, state: "acked"), "matching ack accepted before timeout");
                assert(!pending.HasPending, "matching ack cleared pending");
            }
            finally { PendingMooringState<string>.Clock = prevClock; }
        });
    }
}
