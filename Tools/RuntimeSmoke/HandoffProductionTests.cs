using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static class HandoffProductionTests
{
    private static void AssertLanCartProfileBoundaryForFixture(TypeDefinition entrypoint, TypeDefinition lifecycle,
        TypeDefinition items, Action<bool, string> assert)
    {
        var switched = lifecycle.Methods.Single(m => m.Name == "ApplyActiveClientSlotChanged");
        var active = entrypoint.Methods.Single(m => m.Name == "get_LanCartPair");
        var link = items.NestedTypes.Single(t => t.Name == "LanCartLink");
        assert(Calls(switched, "InvalidateLanCartProfile") && !Calls(switched, "ReloadLanCartPair") &&
            active.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldnull) &&
            entrypoint.Methods.All(m => m.Name != "ReloadLanCartPair") && Calls(link.Methods.Single(m => m.Name == "get_Account"), "MatchesProfile"),
            "profile switch can retain the previous slot's sessions or wallet identity");
    }

    private static bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
    private static Instruction FindCall(MethodDefinition method, string target, string declaringType = null)
        => method.Body.Instructions.FirstOrDefault(i => i.Operand is MethodReference call && call.Name == target &&
            (declaringType == null || call.DeclaringType.Name == declaringType));

    private static bool CallsBefore(MethodDefinition method, string before, string after)
    {
        var gate = FindCall(method, before);
        var use = FindCall(method, after);
        return gate != null && use != null && gate.Offset < use.Offset;
    }

    internal static bool HasWorldServerLegacyItemFence(TypeDefinition items)
    {
        var legacy = items.Methods.Single(m => m.Name == "get_LegacyTransport");
        var world = items.Methods.Single(m => m.Name == "get_HasWorldServerItemContext");
        var check = FindCall(legacy, world.Name, "ItemSync")?.Next;
        var role = FindCall(legacy, "get_Role", "CoopNet");
        return Calls(world, "get_HasDedicatedSceneOrTransition") &&
            check != null && (check.OpCode.Code == Code.Brtrue || check.OpCode.Code == Code.Brtrue_S) &&
            check.Operand is Instruction denied && denied.OpCode == OpCodes.Ldnull &&
            denied.Next?.OpCode == OpCodes.Ret && role != null && check.Offset < role.Offset;
    }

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
                assert(Calls(players.Methods.Single(m => m.Name == "OnPlayerState"), "get_Restarted"),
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
        test("Classic LAN carts require mutual proof and signed frames before entering the checkpoint path", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
                var hook = plugin.MainModule.Types.Single(t => t.Name == "PaidCartNativeHooks");
                var entrypoint = plugin.MainModule.GetType("SailwindCoop.Plugin");
                var lifecycle = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
                AssertLanCartProfileBoundaryForFixture(entrypoint, lifecycle, items, assert);
                var ingress = items.Methods.Single(m => m.Name == "OnClassicLanCart");
                var click = items.Methods.Single(m => m.Name == "HandleClassicCarrierClick");
                assert(Calls(ingress, "TryOpen") && Calls(ingress, "FinishHost") && Calls(ingress, "FinishActor") &&
                    Calls(ingress, "IsHostPeer") && Calls(ingress, "ReceiveClassicCarrierOrder") &&
                    Calls(ingress, "ReceiveClassicCarrierReply") && HasWorldServerLegacyItemFence(items) &&
                    CallsBefore(ingress, "get_LegacyTransport", "TryOpen") &&
                    CallsBefore(ingress, "CanPeerExchangeItems", "ReceiveClassicCarrierOrder") &&
                    CallsBefore(ingress, "IsHostPeer", "ReceiveClassicCarrierReply") &&
                    Calls(items.Methods.Single(m => m.Name == "OnTradeSaleReceipt"), "BeginLanCart"),
                    "handshake or authenticated ingress missing");
                assert(Calls(hook.Methods.Single(m => m.Name == "BeginInsert"), "HandleClassicCarrierClick") &&
                    Calls(click, "get_PairedHost") && Calls(click, "Reserve") && Calls(click, "SendLanCart") &&
                    Calls(items.Methods.Single(m => m.Name == "SendLanCart"), "CanSendClassicLanCart") &&
                    Calls(items.Methods.Single(m => m.Name == "SendLanCart"), "TrySend") &&
                    Calls(items.Methods.Single(m => m.Name == "ClearClassicCarrier"), "ClearLanCart"),
                    "native insert bypasses paired checkout or disconnect does not retire session");
            }
        });
        test("Classic host carrier checkout uses native fees, verified Steam actor, and a saved shared-wallet receipt", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var ingress = items.Methods.Single(m => m.Name == "OnClassicCarrier");
                var quote = items.Methods.Single(m => m.Name == "TryQuoteClassicCarrier");
                var receive = items.Methods.Single(m => m.Name == "ReceiveClassicCarrierOrder");
                var commit = items.Methods.Single(m => m.Name == "CommitClassicCarrier");
                assert(HasWorldServerLegacyItemFence(items) && CallsBefore(ingress, "get_LegacyTransport", "Decode") &&
                    CallsBefore(ingress, "CanPeerExchangeItems", "AuthenticatedClassicSteamId") &&
                    CallsBefore(ingress, "AuthenticatedClassicSteamId", "ReceiveClassicCarrierOrder") &&
                    CallsBefore(ingress, "IsFromServer", "ReceiveClassicCarrierReply") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest"), "AllowsLegacyClassicCarrier") &&
                    Calls(quote, "GetTransportPrice") && Calls(quote, "GetWithdrawPrice") &&
                    Calls(receive, "Find") && Calls(receive, "TryQuoteClassicCarrier") && Calls(receive, "CommitClassicCarrier"),
                    "host could trust supplied client price, identity, or route a Dedicated payment through Classic");
                var stage = items.Methods.Single(m => m.Name == "ValidateClassicCarrierSave");
                assert(Calls(commit, "TryApplyCargoMembership") && !Calls(commit, "Put") && Calls(stage, "Put") &&
                    Calls(stage, "ClassicCarrierSnapshotMatches") &&
                    Calls(items.Methods.Single(m => m.Name == "AfterClassicCarrierSave"), "Find"),
                    "host checkout completion is not tied to placement and the written checkpoint");
            }
        });
        test("Classic private cart reserves the profile before confirm and replays only the bound Steam receipt", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
                var net = plugin.MainModule.GetType("SailwindCoop.Net.CoopNet");
                var tunnel = plugin.MainModule.GetType("SailwindCoop.Net.DatagramTunnel");
                var handle = items.Methods.Single(m => m.Name == "HandleClassicCarrierClick");
                var handleCalls = handle.Body.Instructions.Where(i => i.Operand is MethodReference &&
                    (i.OpCode.Code == Mono.Cecil.Cil.Code.Call || i.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt))
                    .Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(handleCalls.IndexOf("Reserve") >= 0 && handleCalls.IndexOf("Reserve") < handleCalls.IndexOf("SaveFromGame") &&
                    handleCalls.IndexOf("SaveFromGame") < handleCalls.IndexOf("Send"),
                    "client can confirm a private fee without saving both profile copies");
                var clientTick = items.Methods.Single(m => m.Name == "TickClassicCarrier");
                var ingress = items.Methods.Single(m => m.Name == "OnClassicCarrier");
                var reply = items.Methods.Single(m => m.Name == "ReceiveClassicCarrierReply");
                var stage = items.Methods.Single(m => m.Name == "ValidateClassicCarrierSave");
                assert(Calls(ingress, "AuthenticatedClassicSteamId") && Calls(ingress, "IsFromServer") &&
                    Calls(net.Methods.Single(m => m.Name == "get_AuthenticatedClassicSteamHost"), "get_ClientHostAccount") &&
                    tunnel.Methods.Single(m => m.Name == "get_ClientHostAccount").Body.Instructions.Any(i =>
                        i.Operand is FieldReference f && f.Name == "_hostPeer") &&
                    Calls(reply, "get_AuthenticatedClassicSteamHost") && Calls(reply, "Finish") &&
                    Calls(clientTick, "FindPersonalCarrierEscrow"), "receipt validation lost the account, host, or persisted recovery binding");
                assert(Calls(stage, "RecordPersonal") &&
                    Calls(items.Methods.Single(m => m.Name == "AfterClassicCarrierSave"), "SamePayment") &&
                    Calls(items.Methods.Single(m => m.Name == "AfterClassicCarrierSave"), "RecordPersonal"),
                    "an offer/approval/refund can escape the host's checkpoint");
            }
        });
        test("Installed GoPointer sends an empty-hand loose-crate deposit through verified settlement", () =>
        {
            using (var vanilla = AssemblyDefinition.ReadAssembly(gamePath))
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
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

                var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
                var hooks = plugin.MainModule.GetType("SailwindCoop.Sync.PaidCartNativeHooks");
                var runtime = plugin.MainModule.GetType("SailwindCoop.Sync.SavePatches");
                assert(Calls(hooks.Methods.Single(m => m.Name == "BeginInsert"), "HandleClassicCarrierClick") &&
                    Calls(items.Methods.Single(m => m.Name == "TryQuoteClassicCarrier"), "ClassicCarrierDepositSource") &&
                    Calls(items.Methods.Single(m => m.Name == "TryQuoteClassicCarrier"), "TryGetPlacedPlayerRealPos") &&
                    Calls(items.Methods.Single(m => m.Name == "FindClassicCarrierMerchant"), "Merchant") &&
                    Calls(items.Methods.Single(m => m.Name == "ClassicCarrierDepositSource"), "LooseDeposit"),
                    "the native alt-click route is not linked to validated host placement");
                var write = runtime.Methods.Single(m => m.Name == "WriteWorld");
                var writeCalls = write.Body.Instructions.Where(i => i.Operand is MethodReference)
                    .Select(i => ((MethodReference)i.Operand).Name).ToList();
                int validation = writeCalls.IndexOf("ValidateClassicCarrierSave");
                assert(validation >= 0 && validation < writeCalls.IndexOf("Write") &&
                    runtime.NestedTypes.SelectMany(t => t.Methods).Any(m => m.HasBody && Calls(m, "AfterCargoWorldWrite")) &&
                    Calls(items.Methods.Single(m => m.Name == "ClassicCarrierSnapshotMatches"), "ClassicCarrierPrefabRowMatches") &&
                    Calls(items.Methods.Single(m => m.Name == "ClassicCarrierPrefabRowMatches"), "SavedPlacement") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest"),
                        "ClassicCarrierSaveProtects"), "save fence does not verify the exact crate before writing");
                var commit = items.Methods.Single(m => m.Name == "CommitClassicCarrier");
                var quote = items.Methods.Single(m => m.Name == "TryQuoteClassicCarrier");
                var landing = items.Methods.Single(m => m.Name == "TryClassicCarrierLanding");
                var cancel = items.Methods.Single(m => m.Name == "CancelClassicCarrierSave");
                var validationGate = items.Methods.Single(m => m.Name == "ValidateClassicCarrierSave");
                var tick = items.Methods.Single(m => m.Name == "TickClassicCarrier");
                assert(Calls(commit, "CancelClassicCarrierSave") && Calls(cancel, "TryRestore") &&
                    Calls(validationGate, "get_Required") && Calls(tick, "get_Required"),
                    "a failed cart rollback must keep both world save and confirmation behind the restore fence");
                var rollback = new ClassicCarrierRollback();
                int reports = 0;
                assert(!rollback.Required && !rollback.TryRestore(() => throw new InvalidOperationException("carrier not ready"),
                    _ => reports++) && rollback.Required && reports == 1, "failed native restore incorrectly released the order");
                assert(!rollback.TryRestore(() => throw new Exception("physics not ready"), _ => reports++) &&
                    rollback.Required && reports == 2, "repeat failure released the cart restore fence");
                assert(rollback.TryRestore(() => { }, _ => reports++) && !rollback.Required && reports == 2,
                    "a successful retry did not release the cart restore fence");
                var manager = vanilla.MainModule.GetType("SaveLoadManager");
                var getter = manager.Methods.Single(m => m.Name == "GetCurrentPrefabs");
                var registryField = getter.Body.Instructions.Select(i => i.Operand).OfType<FieldReference>().Single();
                assert(manager.NestedTypes.SelectMany(t => t.Methods).Any(m => m.HasBody && Calls(m, "PrepareSaveData") &&
                    m.Body.Instructions.Any(i => i.Operand is FieldReference field && field.FullName == registryField.FullName)) &&
                    Calls(quote, "HasClassicCarrierNativeRegistration") &&
                    Calls(items.Methods.Single(m => m.Name == "HasClassicCarrierNativeRegistration"), "GetCurrentPrefabs"),
                    "host registration preflight does not consult the identical native save registry");
                assert(Calls(quote, "TryClassicCarrierLanding") && Calls(landing, "Raycast") &&
                    Calls(landing, "CheckBox") && Calls(landing, "DrySupport") && Calls(landing, "FootprintFits") &&
                    Calls(landing, "get_MaxVertDisplacement"), "withdrawal lacks a bounded dry support and clearance test");
                assert(Calls(items.Methods.Single(m => m.Name == "IsLeaderManifestReady"), "get_HasClassicCarrierSavePending") &&
                    Calls(items.Methods.Single(m => m.Name == "SendManifest"), "QueueDeferredManifest"),
                    "a new guest can still see the uncommitted item in a complete manifest");
                assert(!Calls(commit, "Put") && !Calls(commit, "BuildState") && Calls(commit, "PrepareSaveData") &&
                    Calls(items.Methods.Single(m => m.Name == "ValidateClassicCarrierSave"), "CancelClassicCarrierSave") &&
                    items.NestedTypes.SelectMany(t => t.Methods).Any(m => m.HasBody &&
                        m.Name.StartsWith("<AfterClassicCarrierSave>", StringComparison.Ordinal) && Calls(m, "BuildState")),
                    "charge can skip probing the native save row or crates can move on replicas before save");
                var eo = plugin.MainModule.GetType("SailwindCoop.Sync.EconomyOverhaulCompat");
                var batch = eo.Methods.Single(m => m.Name == "BatchBegin").Body.Instructions
                    .Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(batch.IndexOf("AllowClassicNonCartBulk") >= 0 &&
                    batch.IndexOf("AllowClassicNonCartBulk") < batch.IndexOf("TradeBegin") &&
                    batch.IndexOf("AllowClassicNonCartBulk") < batch.IndexOf("Invoke"),
                    "EO cart selector must be guarded before either trade execution route");
            }
            assert(ClassicCarrierAccess.LooseDeposit(false, 0, false, 1f) &&
                !ClassicCarrierAccess.LooseDeposit(true, 0, false, 1f) &&
                !ClassicCarrierAccess.LooseDeposit(false, 15, false, 1f) &&
                !ClassicCarrierAccess.LooseDeposit(false, 0, true, 1f) &&
                !ClassicCarrierAccess.LooseDeposit(false, 0, false, 100f) &&
                !ClassicCarrierAccess.LooseDeposit(false, 0, false, float.NaN) &&
                ClassicCarrierAccess.Merchant(4, 4, 32000f) && !ClassicCarrierAccess.Merchant(4, 3, 0f) &&
                !ClassicCarrierAccess.Merchant(4, 4, float.PositiveInfinity),
                "accept ordinary loose crate, not held, contained, distant or wrong cart");
            assert(ClassicCarrierAccess.DrySupport(3f, 0f, .8f, .97f) &&
                !ClassicCarrierAccess.DrySupport(-.1f, 0f, .8f, 1f) &&
                !ClassicCarrierAccess.DrySupport(1f, 0f, 2f, 1f) &&
                !ClassicCarrierAccess.DrySupport(3f, float.NaN, 0f, 1f) &&
                !ClassicCarrierAccess.DrySupport(3f, 0f, 0f, .75f) &&
                ClassicCarrierAccess.FootprintFits(2f, 2.2f) &&
                !ClassicCarrierAccess.FootprintFits(2f, float.PositiveInfinity) &&
                !ClassicCarrierAccess.FootprintFits(2f, 2.8f) &&
                ClassicCarrierAccess.CanPay(0, 7, new[] { 7 }) &&
                !ClassicCarrierAccess.CanPay(0, 8, new[] { 7 }) &&
                !ClassicCarrierAccess.CanPay(1, 0, new[] { 7 }),
                "missing ground, submerged/sloped/uneven ground or changed funds must decline");
            assert(ClassicCarrierAccess.SavedPlacement(24, 4, false, 24, 104, 0, 0, true, false, 1f, -1, 0f) &&
                ClassicCarrierAccess.SavedPlacement(24, 4, true, 24, -1, 0, 0, true, false, 1f, -1, 4f) &&
                !ClassicCarrierAccess.SavedPlacement(24, 4, false, 24, 105, 0, 0, true, false, 1f, -1, 0f) &&
                !ClassicCarrierAccess.SavedPlacement(24, 4, true, 25, -1, 0, 0, true, false, 1f, -1, 4f) &&
                !ClassicCarrierAccess.SavedPlacement(24, 4, true, 24, -1, 0, 42, true, false, 1f, -1, 4f) &&
                !ClassicCarrierAccess.SavedPlacement(24, 4, true, 24, -1, 0, 0, true, false, 1f, -1, 122f),
                "reject wrong prefab, slot or withdrawal support in native save data");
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
