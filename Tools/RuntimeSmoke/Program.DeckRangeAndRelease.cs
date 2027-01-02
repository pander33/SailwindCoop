using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.IO;
using HarmonyLib;

internal static partial class Program
{
    private static void RunDeckRangeAndReleaseTests()
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        Test("Deck release: bind only the native distance branch; preserve jitter and independent eviction", () => WithRuntimeAssembly(plugin =>
        {
            var native = Assembly.LoadFrom(Path.Combine(ResolveGameRootDir(FindRepoRoot()), "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
            var update = AccessTools.DeclaredMethod(native.GetType("ItemRigidbody", true), "FixedUpdate");
            var hooks = plugin.GetType("SailwindCoop.Sync.ItemPatches", true);
            var rewrite = hooks.GetMethod("BindNativeDeckRange", stat);
            Assert(rewrite != null, "no scoped native camera-distance binding");
            var bound = hooks.GetField("_nativeDeckRangeBound", stat);
            List<CodeInstruction> Rewrite(List<CodeInstruction> input) =>
                ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] { input })).ToList();
            var original = PatchProcessor.GetOriginalInstructions(update);
            var rewritten = Rewrite(original);
            var guard = hooks.GetMethod("UseNativeFarRange", stat);
            Assert((bool)bound.GetValue(null) && rewritten.Count(i => i.Calls(guard)) == 1, "installed 1.0.7 FixedUpdate exact site");
            Assert(rewritten.Count(i => Equals(i.operand, 800f)) == original.Count(i => Equals(i.operand, 800f)) &&
                rewritten.Count(i => i.operand is MethodInfo m && m.Name == "Range") == original.Count(i => i.operand is MethodInfo m && m.Name == "Range"),
                "keep camera threshold and randomized native cadence");
            int range = original.FindIndex(i => Equals(i.operand, 800f));
            var drift = PatchProcessor.GetOriginalInstructions(update);
            drift[range] = new CodeInstruction(OpCodes.Ldc_R4, 810f);
            var rejected = Rewrite(drift);
            Assert(!(bool)bound.GetValue(null) && !rejected.Any(i => i.Calls(guard)) && rejected.SequenceEqual(drift), "fail closed on later changed IL");
            var eviction = hooks.GetMethod("BindNativeItemRangeEviction", stat);
            var independent = ((IEnumerable<CodeInstruction>)eviction.Invoke(null, new object[] { rejected })).ToList();
            Assert((bool)hooks.GetField("_nativeItemRangeEvictionBound", stat).GetValue(null) && !(bool)bound.GetValue(null) &&
                independent.Any(i => i.operand is MethodInfo m && m.Name == "EvictNativeItem"), "eviction alone never grants range bypass");
        }));
        Test("Deck release: accepted loose drop is a one-shot, not a held/cart restoration or settled snapshot", () => WithRuntimeAssembly(plugin =>
        {
            var sync = plugin.GetType("SailwindCoop.Sync.ItemSync",true);
            var scope = plugin.GetType("SailwindCoop.Sync.DeckDropScope",true);
            var wake = scope.GetMethod("CanWake",stat);
            bool May(ushort accepted,ushort resolved,bool kinematic=false) =>
                (bool)wake.Invoke(null,new object[]{accepted,resolved,kinematic});
            Assert(May(10001,10001) && !May(10001,ushort.MaxValue) && !May(10001,0) && !May(10001,10002) &&
                !May(10001,10001,true) && !May(ushort.MaxValue,ushort.MaxValue), "positive ordinary zero-drop; no current free support, body guard, different hull, unspecified action");
            using var dll = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var type = dll.MainModule.Types.Single(t=>t.FullName==sync.FullName);
            List<string> Calls(string name) => type.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var free=Calls("MoveProxyToItem");
            Assert(free.IndexOf("CanUnlockDynamicBody")>=0 && free.IndexOf("CanUnlockDynamicBody")<free.IndexOf("CanWake") &&
                free.IndexOf("set_velocity")<free.IndexOf("CanWake") && free.IndexOf("CanWake")<free.LastIndexOf("EnsureDynamicColTimer") &&
                free.LastIndexOf("RestoreCargoCollisionMode")<free.IndexOf("WakeUp") && !free.Contains("IsSleeping"), "normal guards and velocity first; timer, CCD, wake even for sleeping accepted mesh");
            Assert(Calls("CanEnterPendingDynamic").Contains("CrateIdOf") && Calls("CanEnterPendingDynamic").Contains("CargoPortOf") &&
                Calls("LooseSimulatedDeck").Contains("CanEnterPendingDynamic") && Calls("LooseSimulatedDeck").Contains("TryGetSimulatedDeck") &&
                free.Contains("LooseSimulatedDeck"), "actual body revalidates exact sim, excludes hand, nesting, cart and private projections");
            var entry=type.Methods.Single(m=>m.Name=="ApplyAcceptedItemRequest");
            var releases=entry.Body.Instructions.Where(i=>i.Operand is Mono.Cecil.MethodReference m && m.Name=="EnterFreeDynamic").ToList();
            Assert(releases.Count(i=>i.Previous.Operand is Mono.Cecil.FieldReference f && f.Name=="BoatIndex")==1 &&
                releases.Count(i=>i.Previous.Operand is int omitted && omitted==ushort.MaxValue)==releases.Count-1 &&
                Calls("ApplyAcceptedItemRequest").Contains("Accept") && Calls("ProcessPendingDynamic").Contains("Same") &&
                !Calls("ApplyHandoverDeckItems").Contains("WakeUp"), "ordinary Drop carries boat after request dedup; legacy hooks/restores do not; delayed drop revalidates scope");
        }));
        Test("Deck release: transient projection preserves accepted release but permanently retires the old velocity", () => WithRuntimeAssembly(plugin =>
        {
            var gate = plugin.GetType("SailwindCoop.Sync.PendingDeckReleaseGate",true);
            const BindingFlags ins = BindingFlags.Instance | BindingFlags.NonPublic;
            object New(bool witness) => gate.GetConstructors(ins).Single().Invoke(new object[]{witness});
            string Step(object g,bool identity=true,bool superseded=false,bool currentRoute=true,bool projection=true,bool due=true) =>
                gate.GetMethod("Observe",ins).Invoke(g,new object[]{identity,superseded,currentRoute,projection,due}).ToString();
            var unavailable = New(false);
            Assert(Step(unavailable,projection:false)=="Wait" && Step(unavailable)=="ReleaseZero",
                "accepted drop has no proxy/embark at enqueue, restores and safely releases without stale velocity");
            var lost = New(true);
            Assert(Step(lost,projection:false,due:false)=="Wait" && Step(lost)=="ReleaseZero",
                "transient loss while queued still releases, old velocity permanently retired");
            var pickup=New(true);
            Assert(Step(pickup,superseded:true,projection:false,due:false)=="Cancel" && Step(pickup)=="Cancel",
                "pickup before delayed release never reactivates the stale drop");
            var swapped=New(true);
            Assert(Step(swapped,currentRoute:false,projection:false)=="Wait" && Step(swapped,currentRoute:true)=="Reconcile",
                "A-B-A cannot restore a previous lease velocity");
            var normal=New(true);
            Assert(Step(normal,due:false)=="Wait" && Step(normal)=="ReleaseVelocity" && Step(normal)=="Cancel",
                "ordinary same-cut release executes once");
            Assert(Step(New(true),identity:false)=="Cancel", "replacement entry never releases old identity");

            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var enqueue=Calls("ScheduleFreeDynamic");
            var tick=Calls("ProcessPendingDynamic");
            var repair=Calls("RetryAcceptedDropProjection");
            var reconcile=Calls("RestoreAcceptedFreeProjection");
            Assert(enqueue.Contains("TryCaptureDropRoute") && enqueue.Contains("DropProjectionReady") &&
                enqueue.Contains("RetireRoute") && enqueue.Contains("Add") &&
                tick.Contains("SamePendingReleaseItem") && tick.Contains("PendingReleaseSuperseded") &&
                tick.Contains("Observe") && tick.Contains("RetryAcceptedDropProjection") &&
                tick.Contains("RestoreAcceptedFreeProjection") && tick.Contains("EnterFreeDynamic"),
                "both paths wired to actual accepted delayed release queue");
            Assert(repair.Contains("get_OriginalRouteLost") && repair.Contains("TryGetKnownVesselState") &&
                repair.Contains("DeckAuthorityHeld") && repair.Contains("EnsureBoatParentState") &&
                reconcile.Contains("SetRootCollider") && reconcile.Contains("SetPuppet") &&
                !reconcile.Contains("MoveProxyToItem") && !reconcile.Contains("WakeUp"),
                "repair same validated route only; handover reconciliation does not rewrite current snapshot");
            Assert(Calls("ObserveShoreDropRoute").Contains("RetireRoute") &&
                Calls("CancelDeferredDeckVelocity").Contains("RetireRoute") && Calls("NotifyPickup").Contains("CancelPendingDynamic"),
                "assignment, per-vessel transition and local pickup invalidate the accepted actor's old velocity");
        }));
        Test("Deck release: accepted authoritative placement retires old repair; stale or scalar-only does not", () => WithRuntimeAssembly(plugin =>
        {
            var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
            var supersedes=witness.GetMethod("Supersedes",stat);
            bool Replaces(uint pending,uint received,bool placement,bool changed) =>
                (bool)supersedes.Invoke(null,new object[]{pending,received,placement,changed});
            Assert(!Replaces(8,7,true,true) && !Replaces(8,9,false,true) &&
                !Replaces(8,8,true,false) && Replaces(8,8,true,true) && Replaces(8,9,true,false),
                "ignore stale baseline and scalar snapshots; recognize same-cut different pose/boat/shore and newer placement");
            var gate=plugin.GetType("SailwindCoop.Sync.PendingDeckReleaseGate",true);
            const BindingFlags ins=BindingFlags.Instance|BindingFlags.NonPublic;
            object New()=>gate.GetConstructors(ins).Single().Invoke(new object[]{false});
            var replace=gate.GetMethod("RetireRoute",ins);
            var observe=gate.GetMethod("Observe",ins);
            var repaired=New();
            Assert(observe.Invoke(repaired,new object[]{true,false,true,true,true}).ToString()=="ReleaseZero",
                "actual accepted drop's mesh needs a guarded zero release even after missing projection");
            var restored=New(); replace.Invoke(restored,null);
            Assert(observe.Invoke(restored,new object[]{true,false,true,true,true}).ToString()=="Reconcile",
                "a fresh authoritative placement never replays the old drop wake");

            // Exercise the real client ledger path for stale and accepted restore
            // rows plus the pending repair's revision/support witness.
            var ledger=Activator.CreateInstance(plugin.GetType("SailwindCoop.Sync.ClientItemLedger",true));
            var accept=ledger.GetType().GetMethod("TryAcceptSnapshot");
            bool Receive(uint revision,ushort boat,uint parent) => (bool)accept.Invoke(ledger,
                new object[]{441u,revision,boat,parent,true,true});
            var guard=witness.GetMethod("MayReplay",stat);
            bool Repair(uint seen,ushort boat,uint parent,bool retired=false) =>
                (bool)guard.Invoke(null,new object[]{8u,seen,(ushort)10001,boat,parent,retired});
            Assert(Receive(7,10002,99) && Repair(7,10002,99) &&
                Receive(8,10001,0) && Repair(8,10001,0), "old cart/holder row then confirmed drop");
            Assert(!Receive(7,10002,0) && !Replaces(8,7,true,true) &&
                Receive(8,10002,0) && !Repair(8,10002,0) &&
                Receive(9,0,0) && !Repair(9,0,0) && !Repair(9,10001,0) &&
                !Repair(8,10001,0,true), "declined stale restore, same-revision other hull, newer shore/same hull, retired row");

            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var baseline=Calls("ReconcileDedicatedBootstrapItemsInPlace");
            var acceptedCalls=Calls("ApplyAcceptedItemRequest");
            var queue=Calls("ProcessPendingDynamic");
            Assert(Calls("OnSpawnObject").Contains("TryAcceptServerRestore") &&
                Calls("OnSpawnObject").Contains("ApplyDedicatedConsumableSnapshot") &&
                Calls("FlushRestoredItems").Contains("ReconcileDedicatedBootstrapItemsInPlace") &&
                baseline.IndexOf("SupersedePendingDropPlacement")<baseline.IndexOf("ApplyWirePose") &&
                baseline.IndexOf("ApplyWirePose")<baseline.IndexOf("CompleteSupersedingDropPlacement"),
                "retire only at the admitted bootstrap placement, not at scalar-only or stale receipt");
            var reply=Calls("TryBuildAcceptedItemState");
            Assert(acceptedCalls.IndexOf("ScheduleFreeDynamic")<acceptedCalls.LastIndexOf("TryBuildAcceptedItemState") &&
                reply.IndexOf("BuildState")<reply.IndexOf("RecordPublishedDrop") &&
                queue.IndexOf("AwaitingAuthoritativeDropPlacement")<queue.IndexOf("RetryAcceptedDropProjection") &&
                queue.IndexOf("ReadPendingDropLedger")<queue.IndexOf("RetryAcceptedDropProjection") &&
                Calls("CompleteSupersedingDropPlacement").Contains("RestoreAcceptedFreeProjection") &&
                !Calls("RestoreAcceptedFreeProjection").Contains("WakeUp"),
                "accepted revision captured after publication; actual queue guards before retry; restore doesn't re-wake");
        }));
        Test("Deck release: conflicting ledger placement blocks even a zero release; scalar-only compatible state does not", () => WithRuntimeAssembly(plugin =>
        {
            var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
            var classify=witness.GetMethod("ClassifyLedger",stat);
            Assert(classify!=null,"missing ledger disposition for physical release");
            string Disposition(uint rev,ushort boat=10001,uint parent=0,bool found=true,bool floor=false,bool tomb=false,bool scalar=false) =>
                classify.Invoke(null,new object[]{8u,rev,(ushort)10001,boat,parent,found,floor,tomb,scalar,false}).ToString();
            Assert(Disposition(7,10002,71)=="Replay" && Disposition(8)=="Replay", "old holder row and exact confirmed drop");
            Assert(Disposition(8,10002)=="Wait" && Disposition(9,0)=="Wait" && Disposition(9,10001,77)=="Wait",
                "conflicting hull, shore or newly nested canonical state cannot release old local body");
            Assert(Disposition(8,found:false)=="Replay" && Disposition(8,floor:true)=="Wait" && Disposition(8,tomb:true)=="Cancel" &&
                Disposition(8,found:false,tomb:true)=="Cancel", "authenticated floor and tombstones dominate");
            Assert(Disposition(9)=="CurrentOnly" && Disposition(9,0,scalar:true)=="CurrentOnly" &&
                Disposition(9,0,scalar:true,floor:true)=="Wait" && Disposition(9,0,scalar:true,tomb:true)=="Cancel",
                "non-placement scalar receipt can release current drop with zero velocity but never overrides floor or retirement");

            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var process=Calls("ProcessPendingDynamic");
            var scalarCalls=Calls("ApplyDedicatedConsumableSnapshot");
            Assert(process.IndexOf("ReadPendingDropLedger")<process.IndexOf("DropProjectionReady") &&
                process.IndexOf("ReadPendingDropLedger")<process.IndexOf("EnterFreeDynamic") &&
                scalarCalls.IndexOf("ObservePendingDropScalarOnly")>scalarCalls.IndexOf("IsConsumableItem") &&
                Calls("ReadPendingDropLedger").Contains("IsTombstoned") && Calls("ReadPendingDropLedger").Contains("BlocksAdminProjection") &&
                Calls("ObservePendingDropScalarOnly").Contains("RetireThrow"),
                "production queue checks ledger before physical release; only actual existing consumable receipt marks scalar-only");
        }));
        Test("Deck release: ordinary boat throw and scheduled drop preserve the accepted canonical ACK", () => WithRuntimeAssembly(plugin =>
        {
            var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
            var defer=witness.GetMethod("NeedsDelayedRelease",stat);
            Assert(defer!=null,"ordinary throw has no geometry-dependent release gate");
            bool Delay(bool tagged,bool boat,bool ready)=>(bool)defer.Invoke(null,new object[]{tagged,boat,ready});
            Assert(Delay(true,true,true) && Delay(true,false,true) && Delay(false,true,false) &&
                !Delay(false,true,true) && !Delay(false,false,false),"surface/cart delay preserved; ordinary throw waits only for boat projection");

            var msgType=plugin.GetType("SailwindCoop.Net.ItemStateMsg",true);
            var msg=Activator.CreateInstance(msgType);
            var frameField=msgType.GetField("Frame");
            var posField=msgType.GetField("Pos");
            var rotField=msgType.GetField("Rot");
            var velField=msgType.GetField("Vel");
            object boatFrame=Enum.Parse(frameField.FieldType,"Boat");
            object pos=Activator.CreateInstance(posField.FieldType,new object[]{2f,3f,-5f});
            object rot=Activator.CreateInstance(rotField.FieldType,new object[]{0f,0f,0f,1f});
            velField.SetValue(msg,Activator.CreateInstance(posField.FieldType,new object[]{4f,5f,6f}));
            var write=witness.GetMethod("WriteAcceptedPose",stat);
            Assert(write!=null,"pending placement not written to canonical wire reply");
            write.Invoke(null,new object[]{msg,boatFrame,(ushort)10001,pos,rot});
            Assert(Equals(frameField.GetValue(msg),boatFrame) && (ushort)msgType.GetField("BoatIndex").GetValue(msg)==10001 &&
                Equals(posField.GetValue(msg),pos) && Equals(rotField.GetValue(msg),rot) &&
                Equals(velField.GetValue(msg),Activator.CreateInstance(velField.FieldType)),
                "exact accepted boat-local placement overrides stale native pose; deferred throw velocity is not published");

            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var accepted=Calls("ApplyAcceptedItemRequest");
            Assert(accepted.IndexOf("NeedsDelayedRelease")>accepted.IndexOf("DropProjectionReady") &&
                accepted.IndexOf("NeedsDelayedRelease")<accepted.IndexOf("ScheduleFreeDynamic") &&
                accepted.IndexOf("ScheduleFreeDynamic")<accepted.LastIndexOf("TryBuildAcceptedItemState") &&
                Calls("PopulateStatePose").Contains("TryWritePendingDropPose") &&
                Calls("TryWritePendingDropPose").Contains("WriteAcceptedPose") &&
                Calls("CanPublishPendingDropPose").Contains("Same") &&
                Calls("CanPublishPendingDropPose").Contains("ReadPendingDropLedger") &&
                Calls("CanPublishPendingDropPose").Contains("AwaitingAuthoritativeDropPlacement"),
                "first correlated and subsequent semantic ACK share guarded accepted pose, before delayed native release");
        }));
        Test("Deck release: scalar State preserves pending physics, actual replacement does not", () => WithRuntimeAssembly(plugin =>
        {
            var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
            var keep=witness.GetMethod("PreservePendingRelease",stat);
            Assert(keep!=null,"scalar State unconditionally cancels deferred release");
            var action=plugin.GetType("SailwindCoop.Net.ItemAction",true);
            bool Keep(string name,bool pending)=>(bool)keep.Invoke(null,new object[]{Enum.Parse(action,name),pending});
            Assert(Keep("State",true) && !Keep("State",false) && !Keep("Pickup",true) && !Keep("Drop",true) &&
                !Keep("Crate",true) && !Keep("Cargo",true) && !Keep("Inventory",true) && !Keep("LampHook",true) &&
                !Keep("Consume",true) && !Keep("Nail",true) && !Keep("AltHeld",true) && !Keep("AltActivate",true),
                "semantic edits do not change custody; actual replacement/terminal/held action still cancels");
            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var accepted=Calls("ApplyAcceptedItemRequest");
            Assert(accepted.IndexOf("PreservePendingRelease")<accepted.IndexOf("CancelPendingDynamic") &&
                accepted.IndexOf("ApplyScalarState")<accepted.LastIndexOf("TryBuildAcceptedItemState") &&
                Calls("TryBuildAcceptedItemState").IndexOf("BuildState")<Calls("TryBuildAcceptedItemState").IndexOf("RecordPublishedDrop") &&
                Calls("ProcessPendingDynamic").Contains("EnterFreeDynamic"),
                "pending scalar publication keeps revision and release marker alive until physics resumes");
        }));
        foreach(var semanticAction in new[]{"Unseal","RodHook"})
            Test("Deck release: " + semanticAction + " preserves accepted placement and pending physics", () => WithRuntimeAssembly(plugin =>
            {
                var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
                var action=plugin.GetType("SailwindCoop.Net.ItemAction",true);
                var keep=witness.GetMethod("PreservePendingRelease",stat);
                Assert((bool)keep.Invoke(null,new object[]{Enum.Parse(action,semanticAction),true}),
                    semanticAction+" discarded pending release despite unchanged custody/support");
                Assert(!(bool)keep.Invoke(null,new object[]{Enum.Parse(action,semanticAction),false}),"ordinary no-pending interaction remains normal");
                using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
                List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                    .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
                var accepted=Calls("ApplyAcceptedItemRequest");
                var nativeAction=semanticAction=="Unseal" ? "WithoutUiSound" : "InvokeRodUpdateHook";
                int applied=accepted.IndexOf(nativeAction);
                int reply=accepted.IndexOf("TryBuildAcceptedItemState",applied+1);
                Assert(applied>=0 && reply>applied && reply<accepted.IndexOf("Send",applied+1),
                    "native semantic change followed by the shared guarded reply, not stale native placement");
                var prepare=Calls("TryBuildAcceptedItemState");
                Assert(prepare.IndexOf("BlocksPendingBoatDropPublication")<prepare.IndexOf("BuildState") &&
                    prepare.IndexOf("BuildState")<prepare.IndexOf("RecordPublishedDrop") &&
                    Calls("PopulateStatePose").Contains("TryWritePendingDropPose") && Calls("ProcessPendingDynamic").Contains("EnterFreeDynamic"),
                    "canonical reply advances the accepted release revision; normal physics restoration remains queued");
            }));
        Test("Deck release: pre-drop hand row cannot block first ACK; later same-revision restore can", () => WithRuntimeAssembly(plugin =>
        {
            var ledger=Activator.CreateInstance(plugin.GetType("SailwindCoop.Sync.ClientItemLedger",true));
            var accept=ledger.GetType().GetMethod("TryAcceptSnapshot");
            var get=ledger.GetType().GetMethod("TryGet");
            var witness=plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness",true);
            var rowType=plugin.GetType("SailwindCoop.Sync.ClientItemLedgerEntry",true);
            var stamp=rowType.GetField("PlacementObservation",BindingFlags.Instance|BindingFlags.NonPublic);
            Assert(stamp!=null,"ledger cannot distinguish the observed held support from a later same-revision placement");
            bool Receive(uint revision,ushort boat,uint parent) => (bool)accept.Invoke(ledger,new object[]{441u,revision,boat,parent,true,true});
            ulong Observation()
            {
                object[] args={441u,null};
                Assert((bool)get.Invoke(ledger,args),"known item row");
                return (ulong)stamp.GetValue(args[1]);
            }
            var same=witness.GetMethod("SamePlacementObservation",stat);
            var classify=witness.GetMethod("ClassifyLedger",stat);
            Assert(same!=null,"missing exact placement observation comparison");
            bool Same(ulong before,ulong after)=>(bool)same.Invoke(null,new object[]{before,after});
            string Disposition(uint rev,ulong prior,ulong seen, bool floor=false,bool tomb=false) =>
                classify.Invoke(null,new object[]{8u,rev,(ushort)10001,(ushort)10002,0u,true,floor,tomb,false,Same(prior,seen)}).ToString();
            Assert(Receive(8,10002,0),"observed held item row at previous support");
            ulong old=Observation();
            Assert(old!=0 && Disposition(8,old,old)=="Replay" && Disposition(8,0,old)=="Wait" &&
                Disposition(8,old,old,floor:true)=="Wait" && Disposition(8,old,old,tomb:true)=="Cancel" &&
                Disposition(9,old,old)=="Wait","confirmed holder's exact pre-drop observation only; newer revision/floor/tombstone dominate");
            Assert(!Receive(7,10002,0) && Observation()==old,"rejected stale snapshot does not invent a placement observation");
            Assert(Receive(8,10002,0),"later identical-revision restore accepted");
            ulong restored=Observation();
            Assert(restored!=old && Disposition(8,old,restored)=="Wait","later matching bytes are a new authoritative observation, not the pre-drop hand");
            ledger.GetType().GetMethod("TryUpdateOwnership").Invoke(ledger,new object[]{441u,Guid.NewGuid(),(byte)0});
            Assert(Observation()==restored,"ownership metadata alone is not a placement observation");
            Assert(Receive(9,10002,0) && Disposition(9,old,Observation())=="Wait","newer conflicting restore cannot replay old accepted drop");

            using var dll=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(t=>t.Name=="ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m=>m.Name==name).Body.Instructions
                .Where(i=>i.Operand is Mono.Cecil.MethodReference).Select(i=>((Mono.Cecil.MethodReference)i.Operand).Name).ToList();
            var applied=Calls("ApplyAcceptedItemRequest");
            Assert(applied.IndexOf("CapturePreDropPlacementObservation")>=0 &&
                applied.IndexOf("CapturePreDropPlacementObservation")<applied.IndexOf("ScheduleFreeDynamic") &&
                Calls("CapturePreDropPlacementObservation").Contains("TryGet") &&
                sync.Methods.Single(m=>m.Name=="ScheduleFreeDynamic").Body.Instructions.Any(i=>
                    i.Operand is Mono.Cecil.FieldReference f && f.Name=="PreDropPlacementObservation") &&
                Calls("ReadPendingDropLedger").Contains("SamePlacementObservation") &&
                Calls("CanPublishPendingDropPose").Contains("ReadPendingDropLedger") &&
                Calls("ProcessPendingDynamic").Contains("ReadPendingDropLedger"),
                "real first ACK and native projection queue both use the same narrow prior-row witness");
        }));
        Test("Deck release: queued velocity cannot cross item, world, bubble, hull, generation or lease", () => WithRuntimeAssembly(plugin =>
        {
            var type = plugin.GetType("SailwindCoop.Sync.DeckDropScope", true);
            const BindingFlags ins = BindingFlags.Instance | BindingFlags.NonPublic;
            var create = type.GetConstructors(ins).Single();
            var same = type.GetMethod("Same", ins);
            Guid vessel = Guid.NewGuid();
            object Scope(ulong world = 8, uint bubble = 3, uint epoch = 5, uint leader = 7, int item = 441, ushort boat = 10002,
                Guid? id = null, uint generation = 11, uint transfer = 4) =>
                create.Invoke(new object[]{world,bubble,epoch,leader,item,boat,id??vessel,generation,transfer});
            bool Match(object a, object b) => (bool)same.Invoke(a, new object[]{b});
            var valid=Scope();
            Assert(Match(valid,Scope()) && !Match(valid,Scope(world:9)) && !Match(valid,Scope(bubble:7)) && !Match(valid,Scope(epoch:6)) &&
                !Match(valid,Scope(leader:8)) && !Match(valid,Scope(item:442)) && !Match(valid,Scope(boat:10003)) && !Match(valid,Scope(id:Guid.NewGuid())) &&
                !Match(valid,Scope(generation:12)) && !Match(valid,Scope(transfer:6)), "only exact accepted transition on the same live lease");
            Assert(Match(Scope(transfer:0),Scope(transfer:0)) && !Match(Scope(transfer:0),valid), "legacy same scope vs newly negotiated lease");
        }));
        TestRetiredDropProjection();
        TestAcceptedRequestAckLifecycle();
    }

    private struct RetiredDropQueueResult
    {
        public string Action;
        public string WaitReason;
        public bool RetireThrow;
        public bool BlockReplay;
    }

    private static void TestRetiredDropProjection()
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags ins = BindingFlags.Instance | BindingFlags.NonPublic;
        Test("TestRetiredDropProjection: retired drop demotion, placement receipt, re-promotion and Cecil wiring", () => WithRuntimeAssembly(plugin =>
        {
            var decisionType = plugin.GetType("SailwindCoop.Sync.PendingDeckDropDecision", true);
            var gateType = plugin.GetType("SailwindCoop.Sync.PendingDeckReleaseGate", true);
            var witnessType = plugin.GetType("SailwindCoop.Sync.PendingDeckPlacementWitness", true);
            var ledgerType = plugin.GetType("SailwindCoop.Sync.ClientItemLedger", true);
            var dispEnum = plugin.GetType("SailwindCoop.Sync.PendingDeckLedgerDisposition", true);
            var waitEnum = plugin.GetType("SailwindCoop.Sync.PendingDeckWaitReason", true);
            var demotionInputType = plugin.GetType("SailwindCoop.Sync.PendingDropDemotionInput", true);
            var receiptInputType = plugin.GetType("SailwindCoop.Sync.PendingDropReceiptInput", true);
            var queueInputType = plugin.GetType("SailwindCoop.Sync.PendingDropQueueInput", true);
            var routeKeyType = plugin.GetType("SailwindCoop.Sync.PendingDropRouteKey", true);
            var baselineGateType = plugin.GetType("SailwindCoop.Sync.PendingDropBaselineRequestGate", true);

            var decideDemotion = decisionType.GetMethod("DecideDemotion", stat);
            var decideReceipt = decisionType.GetMethod("DecidePlacementReceipt", stat);
            var decideQueue = decisionType.GetMethod("DecideQueueStep", stat);
            var classifyWait = decisionType.GetMethod("ClassifyWaitReason", stat);
            var ledgerConflicts = decisionType.GetMethod("LedgerConflictsWithIncoming", stat);
            var holdOnPromotion = decisionType.GetMethod("ShouldHoldPhysicsOnPromotion", stat);
            var shouldLogWait = decisionType.GetMethod("ShouldLogProlongedWait", stat);

            var demotionCtor = demotionInputType.GetConstructors(ins).Single();
            var receiptCtor = receiptInputType.GetConstructors(ins).Single();
            var queueCtor = queueInputType.GetConstructors(ins).Single();
            var routeCtor = routeKeyType.GetConstructors(ins).Single();
            var gateCtor = gateType.GetConstructors(ins).Single();
            var retireRoute = gateType.GetMethod("RetireRoute", ins);
            var origRouteLost = gateType.GetProperty("OriginalRouteLost", ins);

            string Demote(bool same = true, bool tomb = false, bool superseded = false,
                bool hidden = false, bool awaiting = false, bool floor = false)
            {
                var input = demotionCtor.Invoke(new object[] { same, tomb, superseded, hidden, awaiting, floor });
                return decideDemotion.Invoke(null, new object[] { input }).ToString();
            }

            string Receipt(
                bool same = true, bool tomb = false, bool floor = false,
                uint accepted = 8u, uint incoming = 8u,
                bool placementApplied = true, bool scalarOnly = false, bool loose = true,
                bool routeLost = true, bool supportChanged = false, bool poseChanged = false,
                bool ledgerConflict = false, bool isLeader = false,
                bool leaderSimReady = false, bool followerSupportReady = true)
            {
                var input = receiptCtor.Invoke(new object[]
                {
                    same, tomb, floor, accepted, incoming, placementApplied, scalarOnly, loose,
                    routeLost, supportChanged, poseChanged, ledgerConflict, isLeader, leaderSimReady, followerSupportReady
                });
                return decideReceipt.Invoke(null, new object[] { input }).ToString();
            }

            RetiredDropQueueResult QueueStep(
                object gate,
                bool same = true, bool superseded = false, string ledgerDisp = "Replay",
                bool floor = false, bool pendingRestore = false, bool awaitingSpawn = false,
                bool placementSuperseded = false, bool placementMatchesLedger = false,
                bool blockReplay = false, bool routeLost = true, bool isLeader = true,
                bool currentRoute = false, bool expectedReady = true, bool followerReady = true,
                bool deferFollower = false, bool hidden = false, bool due = true, bool retryDue = false)
            {
                var input = queueCtor.Invoke(new object[]
                {
                    same, superseded, Enum.Parse(dispEnum, ledgerDisp), floor, pendingRestore, awaitingSpawn,
                    placementSuperseded, placementMatchesLedger, blockReplay, routeLost, isLeader,
                    currentRoute, expectedReady, followerReady, deferFollower, hidden, due, retryDue
                });
                var result = decideQueue.Invoke(null, new object[] { input, gate });
                var rt = result.GetType();
                return new RetiredDropQueueResult
                {
                    Action = rt.GetField("Action", ins).GetValue(result).ToString(),
                    WaitReason = rt.GetField("WaitReason", ins).GetValue(result).ToString(),
                    RetireThrow = (bool)rt.GetField("RetireThrow", ins).GetValue(result),
                    BlockReplay = (bool)rt.GetField("BlockPlacementReplay", ins).GetValue(result),
                };
            }

            // 1. Demotion at 50 ms: retire original velocity/repair; follower clickable ONLY when visible loose.
            var dropGate = gateCtor.Invoke(new object[] { true });
            retireRoute.Invoke(dropGate, null);
            Assert((bool)origRouteLost.GetValue(dropGate), "route loss permanently retires original route");
            Assert(Demote() == "RestoreFollowerInteractive", "visible loose item becomes clickable on follower");
            Assert(Demote(hidden: true) == "KeepBlocked", "hidden item stays non-clickable on follower");
            Assert(Demote(awaiting: true) == "KeepBlocked", "item awaiting authoritative placement stays blocked on demotion");
            Assert(Demote(floor: true) == "KeepBlocked", "admin floor stays blocked on demotion");
            Assert(Demote(superseded: true) == "Cancel", "hand/belt/crate/cart/stove/hook/wall cancels without physics");
            Assert(Demote(tomb: true) == "Cancel", "tombstone cancels without physics");
            Assert(Demote(same: false) == "Cancel", "reused ID / wrong world cancels without touching new item");

            // 2. Promotion physics guard holds pending drops until QueueStep validates support.
            Assert((bool)holdOnPromotion.Invoke(null, new object[] { true }), "promotion must not blindly release pending drop");
            Assert(!(bool)holdOnPromotion.Invoke(null, new object[] { false }), "ordinary item without pending drop promotes normally");

            // 3. Demotion with NO packet -> re-promotion: never replays old velocity, never accepts missing geometry.
            var noPacketWait = QueueStep(dropGate, isLeader: true, expectedReady: false, due: true);
            Assert(noPacketWait.Action == "Wait" && noPacketWait.WaitReason == "TimerOrSupport",
                "re-promotion without ready support keeps waiting and never falls back to arbitrary deck");
            var noPacketReconcile = QueueStep(dropGate, isLeader: true, expectedReady: true, due: true);
            Assert(noPacketReconcile.Action == "ReconcileLeader",
                "re-promotion on ready validated support reconciles once without replaying old velocity");
            Assert(QueueStep(dropGate, isLeader: true, expectedReady: true, due: true).Action == "Cancel",
                "repeated observe after reconcile is idempotent and never replays impulse");

            // 4. Placement receipt: older, queued unapplied, scalar-only, floor, same-cut echo never clear.
            Assert(Receipt(incoming: 7) == "Ignore", "older packet does not clear pending drop");
            Assert(Receipt(incoming: 9, placementApplied: false) == "Ignore", "queued unapplied packet does not clear");
            Assert(Receipt(incoming: 9, scalarOnly: true) == "Ignore", "scalar-only receipt does not clear");
            Assert(Receipt(incoming: 9, floor: true) == "Ignore", "admin floor does not clear");
            Assert(Receipt(incoming: 8, routeLost: false, supportChanged: false, poseChanged: false) == "Ignore",
                "same-cut active route echo does not prematurely cancel own drop");

            // 5. Matching accepted snapshot AFTER OriginalRouteLost completes old wait without velocity.
            Assert(Receipt(incoming: 8, routeLost: true, supportChanged: false, poseChanged: false,
                isLeader: false, followerSupportReady: true) == "CompleteFollowerInteractive",
                "matching accepted snapshot after demotion clears follower wait without releasing physics");
            Assert(Receipt(incoming: 8, routeLost: true, supportChanged: false, poseChanged: false,
                isLeader: false, followerSupportReady: false) == "DeferFollowerInteraction",
                "matching snapshot with missing geometry defers follower interaction");
            Assert(Receipt(incoming: 8, routeLost: true, supportChanged: false, poseChanged: false,
                isLeader: true, leaderSimReady: true) == "CompleteLeaderReconcile",
                "matching snapshot on leader reconciles without velocity");

            // 6. Same revision with new support (other boat / shore) and higher revision (state/spawn/bootstrap).
            Assert(Receipt(incoming: 8, routeLost: false, supportChanged: true, isLeader: false, followerSupportReady: true) == "CompleteFollowerInteractive",
                "same revision with new support (other boat / shore) supersedes on follower when support ready");
            Assert(Receipt(incoming: 8, routeLost: true, supportChanged: true, isLeader: false, followerSupportReady: false) == "DeferFollowerInteraction",
                "same revision with new support and missing geometry defers follower interaction");
            Assert(Receipt(incoming: 9, routeLost: true, supportChanged: true, isLeader: true, leaderSimReady: true) == "CompleteLeaderReconcile",
                "higher revision on other boat / shore reconciles on leader when local sim ready");
            Assert(Receipt(incoming: 9, routeLost: true, supportChanged: true, isLeader: true, leaderSimReady: false) == "DeferLeaderReconcile",
                "higher revision on other boat / shore waits when local sim not ready");

            // 7. Crate, hand, attachment, tombstone, reused ID cancel WITHOUT reviving physics.
            Assert(Receipt(incoming: 8, loose: false, isLeader: false) == "CancelWithoutPhysics",
                "crate/hand/attachment at equal rev cancels without physics on follower");
            Assert(Receipt(incoming: 9, loose: false, isLeader: true, leaderSimReady: true) == "CancelWithoutPhysics",
                "crate/hand/attachment at higher rev cancels without physics even on leader");
            Assert(Receipt(tomb: true, isLeader: true, leaderSimReady: true) == "CancelWithoutPhysics",
                "tombstone cancels without physics");
            Assert(Receipt(same: false, isLeader: true, leaderSimReady: true) == "CancelWithoutPhysics",
                "reused ID / wrong world cancels without physics");

            // 8. Real ClientItemLedger + PlacementObservation conflict checks (other boat, shore, crate, scalar, pre-drop).
            var ledger = Activator.CreateInstance(ledgerType);
            var tryAccept = ledgerType.GetMethod("TryAcceptSnapshot");
            var tryGet = ledgerType.GetMethod("TryGet");
            var obsField = plugin.GetType("SailwindCoop.Sync.ClientItemLedgerEntry", true).GetField("PlacementObservation", ins);
            var sameObs = witnessType.GetMethod("SamePlacementObservation", stat);
            bool AcceptRow(uint rev, ushort boat, uint parent) =>
                (bool)tryAccept.Invoke(ledger, new object[] { 441u, rev, boat, parent, true, true });
            ulong CurrentObs()
            {
                object[] args = { 441u, null };
                Assert((bool)tryGet.Invoke(ledger, args), "expected ledger row");
                return (ulong)obsField.GetValue(args[1]);
            }
            bool Conflicts(bool preDrop, bool scalar, uint ledgerRev, ushort ledgerBoat, uint ledgerParent,
                uint inRev, ushort inBoat, uint inParent) =>
                (bool)ledgerConflicts.Invoke(null, new object[]
                {
                    true, false, false, preDrop, scalar, ledgerRev, ledgerBoat, ledgerParent, inRev, inBoat, inParent
                });

            Assert(AcceptRow(8, 10002, 0), "seed pre-drop held row");
            ulong preDropObs = CurrentObs();
            Assert(!Conflicts((bool)sameObs.Invoke(null, new object[] { preDropObs, preDropObs }), false,
                8, 10002, 0, 8, 10001, 0), "pre-drop observation does not conflict with post-drop state");
            Assert(AcceptRow(8, 10002, 0), "new same-revision authoritative restore on other boat");
            ulong newBoatObs = CurrentObs();
            Assert(newBoatObs != preDropObs, "fresh server restore advances PlacementObservation");
            Assert(Conflicts((bool)sameObs.Invoke(null, new object[] { preDropObs, newBoatObs }), false,
                8, 10002, 0, 8, 10001, 0), "fresh conflicting server row blocks outdated peer state on old boat");
            Assert(Receipt(incoming: 8, ledgerConflict: true, isLeader: false) == "Ignore",
                "conflicting ledger blocks outdated peer receipt from clearing pending drop");
            Assert(!Conflicts(false, false, 8, 10002, 0, 8, 10002, 0),
                "matching incoming placement on boat 10002 resolves conflict");
            Assert(!Conflicts(false, true, 9, 0, 0, 8, 10001, 0),
                "scalar-only receipt exemption preserved");

            // 9. ClassifyWaitReason & DecideQueueStep distinguish floor, pending restore, awaiting spawn, conflicting ledger.
            var gConflict = gateCtor.Invoke(new object[] { true });
            var floorStep = QueueStep(gConflict, ledgerDisp: "Wait", floor: true, isLeader: true);
            Assert(floorStep.Action == "WaitWithBaselineRequest" && floorStep.WaitReason == "AdminFloor" &&
                floorStep.RetireThrow && floorStep.BlockReplay, "floor keeps blocking and requests baseline");
            var restoreStep = QueueStep(gConflict, ledgerDisp: "Replay", pendingRestore: true, isLeader: true);
            Assert(restoreStep.Action == "WaitWithBaselineRequest" && restoreStep.WaitReason == "PendingRestore",
                "pending restore keeps blocking and accelerates restore/baseline");
            var spawnStep = QueueStep(gConflict, ledgerDisp: "Replay", awaitingSpawn: true, isLeader: true);
            Assert(spawnStep.Action == "WaitWithBaselineRequest" && spawnStep.WaitReason == "AwaitingDeferredSpawn",
                "awaiting deferred spawn keeps blocking");
            var conflictStep = QueueStep(gConflict, ledgerDisp: "Wait", placementMatchesLedger: false, isLeader: true);
            Assert(conflictStep.Action == "WaitWithBaselineRequest" && conflictStep.WaitReason == "ConflictingLedger",
                "conflicting ledger without applied pose blocks and requests baseline");

            // 10. Follower deferred interaction completes ONLY when support becomes ready and item is visible.
            var gFollower = gateCtor.Invoke(new object[] { true });
            retireRoute.Invoke(gFollower, null);
            var deferMissing = QueueStep(gFollower, isLeader: false, deferFollower: true, followerReady: false, hidden: false);
            Assert(deferMissing.Action == "Wait" && deferMissing.WaitReason == "DeferredFollowerSupport",
                "follower waits while boat geometry is missing");
            var deferHidden = QueueStep(gFollower, isLeader: false, deferFollower: true, followerReady: true, hidden: true);
            Assert(deferHidden.Action == "Wait" && deferHidden.WaitReason == "DeferredFollowerSupport",
                "follower stays non-clickable while hidden even if geometry exists");
            var deferReady = QueueStep(gFollower, isLeader: false, deferFollower: true, followerReady: true, hidden: false);
            Assert(deferReady.Action == "RestoreFollowerInteractive",
                "follower becomes clickable once support is ready and item is visible, without physics release");

            // 11. Proven applied new placement on re-promotion reconciles immediately once local sim is ready (even before old timer).
            var gSuperseded = gateCtor.Invoke(new object[] { true });
            retireRoute.Invoke(gSuperseded, null);
            var supersededWait = QueueStep(gSuperseded, isLeader: true, placementSuperseded: true,
                placementMatchesLedger: true, expectedReady: false, due: false);
            Assert(supersededWait.Action == "Wait", "proven new placement waits while local simulation is not ready");
            var supersededDone = QueueStep(gSuperseded, isLeader: true, placementSuperseded: true,
                placementMatchesLedger: true, expectedReady: true, due: false);
            Assert(supersededDone.Action == "ReconcileLeader",
                "proven applied new placement reconciles once when local sim ready, resuming publication without old impulse");
            Assert(QueueStep(gSuperseded, isLeader: true, placementSuperseded: true,
                placementMatchesLedger: true, expectedReady: true, due: false).Action == "Cancel",
                "post-reconcile step cannot re-run");

            // 12. CurrentOnly (scalar receipt) still releases zero on active same-route leader, never replays throw.
            var gScalar = gateCtor.Invoke(new object[] { true });
            var scalarStep = QueueStep(gScalar, ledgerDisp: "CurrentOnly", routeLost: false, isLeader: true,
                currentRoute: true, expectedReady: true, due: true);
            Assert(scalarStep.Action == "ReleaseZero", "scalar-only CurrentOnly on original route releases zero without throw");

            // 13. Baseline request gate rate-limits and deduplicates per route.
            var bg = Activator.CreateInstance(baselineGateType);
            var tryReq = baselineGateType.GetMethod("TryRequest", ins);
            object Route(ulong w, uint b, uint e, uint l, bool lead) => routeCtor.Invoke(new object[] { w, b, e, l, lead });
            bool Req(object r, float now, bool canSend)
            {
                object[] args = { r, now, canSend };
                bool ok = (bool)tryReq.Invoke(bg, args);
                return ok;
            }
            var followerRoute1 = Route(1, 10, 2, 7, false);
            var followerRoute2 = Route(1, 10, 3, 8, false);
            var leaderRoute = Route(1, 10, 2, 7, true);
            Assert(!Req(leaderRoute, 1f, false), "leader does not send self-manifest ping");
            Assert(Req(followerRoute1, 1f, true), "first request on follower route allowed");
            Assert(!Req(followerRoute1, 2f, true), "duplicate within rate limit suppressed");
            Assert(Req(followerRoute1, 6.5f, true), "second request after 5s allowed");
            Assert(Req(followerRoute1, 12f, true), "third request after 5s allowed");
            Assert(!Req(followerRoute1, 20f, true), "capped at max requests per route");
            Assert(Req(followerRoute2, 20.1f, true), "new epoch/leader route resets deduplication gate");

            // 14. Prolonged wait logging gate.
            object wrFloor = Enum.Parse(waitEnum, "AdminFloor");
            object wrConflict = Enum.Parse(waitEnum, "ConflictingLedger");
            object wrNone = Enum.Parse(waitEnum, "None");
            Assert(!(bool)shouldLogWait.Invoke(null, new object[] { 4f, 0f, 5f, wrFloor, wrNone }), "no prolonged log before 5s");
            Assert((bool)shouldLogWait.Invoke(null, new object[] { 5f, 0f, 5f, wrFloor, wrNone }), "logs at 5s");
            Assert(!(bool)shouldLogWait.Invoke(null, new object[] { 7f, 0f, 15f, wrFloor, wrFloor }), "rate-limited for same reason");
            Assert((bool)shouldLogWait.Invoke(null, new object[] { 7f, 0f, 15f, wrConflict, wrFloor }), "logs immediately when reason changes");

            // 15. Cecil IL verification of all Unity hooks in ItemSync.
            using var dll = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.Types.Single(t => t.Name == "ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m => m.Name == name).Body.Instructions
                .Where(i => i.Operand is Mono.Cecil.MethodReference).Select(i => ((Mono.Cecil.MethodReference)i.Operand).Name).ToList();

            var authorityChanged = Calls("OnBubbleAuthorityChanged");
            Assert(authorityChanged.Contains("RetireRoute") &&
                authorityChanged.Contains("HasPendingDynamicForPromotion") &&
                authorityChanged.Contains("ProcessPendingDynamic") &&
                authorityChanged.Contains("OnPendingDynamicDemoted"),
                "authority change wires promotion hold/re-eval and follower demotion posture");

            var demoted = Calls("OnPendingDynamicDemoted");
            Assert(demoted.Contains("RetireRoute") &&
                demoted.Contains("SamePendingReleaseItem") &&
                demoted.Contains("PendingReleaseSuperseded") &&
                demoted.Contains("IsPendingDropHidden") &&
                demoted.Contains("AwaitingAuthoritativeDropPlacement") &&
                demoted.Contains("BlocksAdminProjection") &&
                demoted.Contains("DecideDemotion") &&
                demoted.Contains("RestoreFollowerPendingDropPosture") &&
                !demoted.Contains("RestoreAcceptedFreeProjection") &&
                !demoted.Contains("EnterFreeDynamic"),
                "demotion restores follower clickability only when visible loose and never releases vanilla physics");

            var followerPosture = Calls("RestoreFollowerPendingDropPosture");
            Assert(followerPosture.Contains("RestoreInteractableLayer") &&
                followerPosture.Contains("SetRootCollider") &&
                followerPosture.Contains("SetPuppet") &&
                followerPosture.Contains("MoveProxyToItem") &&
                !followerPosture.Contains("RestoreAcceptedFreeProjection") &&
                !followerPosture.Contains("EnterFreeDynamic") &&
                !followerPosture.Contains("WakeUp"),
                "follower posture keeps kinematic puppet and never calls RestoreAcceptedFreeProjection");

            var applyState = Calls("TryApplyItemState");
            int lastCommit = applyState.LastIndexOf("Commit");
            int lastApplyPending = applyState.LastIndexOf("ApplyPendingDropPlacementFromState");
            Assert(applyState.Count(c => c == "ApplyPendingDropPlacementFromState") == 2 &&
                lastCommit >= 0 && lastApplyPending > lastCommit &&
                applyState.IndexOf("HasPendingBinding") < lastApplyPending,
                "TryApplyItemState unifies pending drop superseding after binding and Commit on both apply paths");

            var spawnCalls = Calls("OnSpawnObject");
            Assert(spawnCalls.Contains("OnItemState") && spawnCalls.Contains("TryApplyItemState") &&
                spawnCalls.Contains("ApplyPendingDropPlacementFromState") &&
                !Calls("ApplyDedicatedConsumableSnapshot").Contains("SupersedePendingDropPlacement"),
                "peer OnSpawnObject routes through state path; scalar consumable receipt does not supersede");

            var supersedeCalls = Calls("SupersedePendingDropPlacement");
            Assert(supersedeCalls.Contains("SamePendingReleaseItem") &&
                supersedeCalls.Contains("LedgerConflictsWithIncoming") &&
                supersedeCalls.Contains("DecidePlacementReceipt") &&
                supersedeCalls.Contains("RetireRoute"),
                "SupersedePendingDropPlacement delegates to pure receipt decision with identity/world/ledger checks");

            var completeCalls = Calls("CompleteSupersedingDropPlacement");
            Assert(completeCalls.Contains("FollowerSupportReady") &&
                completeCalls.Contains("RestoreFollowerPendingDropPosture") &&
                completeCalls.Contains("DropProjectionReady") &&
                completeCalls.Contains("RestoreAcceptedFreeProjection") &&
                completeCalls.Contains("InvalidateLooseCache") &&
                completeCalls.Contains("CancelPendingDynamic"),
                "CompleteSupersedingDropPlacement splits follower posture from leader reconcile");

            var processLeader = Calls("ProcessPendingDynamic");
            Assert(processLeader.Contains("TryDecideQueuePreGate") &&
                processLeader.Contains("TryRequestPendingDropBaseline") &&
                processLeader.Contains("LogProlongedPendingDropWait") &&
                processLeader.Contains("InvalidateLooseCache") &&
                !processLeader.Contains("TryGetSimulatedDeck"),
                "ProcessPendingDynamic uses pure decision machine, baseline request, wait logging, and never falls back to arbitrary deck on route loss");

            var processFollower = Calls("ProcessFollowerPendingDynamic");
            Assert(processFollower.Contains("DecideQueueStep") &&
                processFollower.Contains("RestoreFollowerPendingDropPosture") &&
                processFollower.Contains("TryRequestPendingDropBaseline") &&
                processFollower.Contains("LogProlongedPendingDropWait") &&
                !processFollower.Contains("RestoreAcceptedFreeProjection") &&
                !processFollower.Contains("EnterFreeDynamic"),
                "follower queue completes deferred interaction and baseline retry without releasing physics");

            Assert(Calls("Tick").Contains("ProcessFollowerPendingDynamic") &&
                Calls("OnServerDeckFenceChanged").Contains("ProcessPendingDynamic") &&
                Calls("OnServerDeckFenceChanged").Contains("ProcessFollowerPendingDynamic") &&
                Calls("OnDespawnObject").Contains("CancelPendingDynamicById") &&
                Calls("DestroyClientEntry").Contains("CancelPendingDynamic"),
                "re-evaluation wired on Tick and fence lift; despawn/destroy cancel pending drop without physics");

            Assert(Calls("PendingBoatDrop").Contains("IsBoatDropEntry") &&
                Calls("BlocksPendingBoatDropPublication").Contains("IsBoatDropEntry"),
                "PendingBoatDrop and BlocksPendingBoatDropPublication stay accurate until resolved");
        }));
    }

    private static void TestAcceptedRequestAckLifecycle()
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;
        const BindingFlags ins = BindingFlags.Instance | BindingFlags.NonPublic;
        Test("TestAcceptedRequestAckLifecycle: preparation, single execution, correlation restore, deferred queue and Cecil wiring", () => WithRuntimeAssembly(plugin =>
        {
            var policyType = plugin.GetType("SailwindCoop.Sync.AcceptedRequestAckPolicy", true);
            var prepInputType = plugin.GetType("SailwindCoop.Sync.AcceptedRequestPrepInput", true);
            var routeType = plugin.GetType("SailwindCoop.Sync.AcceptedRequestRouteKey", true);
            var queueGeneric = plugin.GetType("SailwindCoop.Sync.DeferredAcceptedRequestQueue`3", true);
            var queueType = queueGeneric.MakeGenericType(typeof(object), typeof(object), typeof(object));
            var orderType = plugin.GetType("SailwindCoop.Sync.ItemRequestOrder", true);
            var actionType = plugin.GetType("SailwindCoop.Net.ItemAction", true);
            var frameType = plugin.GetType("SailwindCoop.Net.CoordFrame", true);
            var reqMsgType = plugin.GetType("SailwindCoop.Net.ItemRequestMsg", true);
            var stateMsgType = plugin.GetType("SailwindCoop.Net.ItemStateMsg", true);
            var vec3Type = reqMsgType.GetField("Pos").FieldType;

            var requiresReply = policyType.GetMethod("RequiresReply", stat);
            var decidePrep = policyType.GetMethod("DecidePreparation", stat);
            var shouldAdvance = policyType.GetMethod("ShouldAdvanceCorrelation", stat);
            var stageCorr = policyType.GetMethod("StageCorrelation", stat);
            var restoreCorr = policyType.GetMethod("RestoreCorrelation", stat);
            var applyReplyCorr = policyType.GetMethod("ApplyReplyCorrelation", stat);
            var cloneReq = policyType.GetMethod("CloneRequest", stat);
            var cloneState = policyType.GetMethod("CloneStateForRefusal", stat);

            var prepCtor = prepInputType.GetConstructors(ins).Single();
            var routeCtor = routeType.GetConstructors(ins).Single();

            bool NeedsReply(string actionName) =>
                (bool)requiresReply.Invoke(null, new object[] { Enum.Parse(actionType, actionName) });

            string Prep(
                bool reqReply = true,
                bool validRoute = true,
                bool existingOrder = false,
                bool preservePending = false,
                bool blocksPub = false,
                bool needsBoatScope = false,
                bool validBoatScope = true,
                bool transientBoat = false,
                bool canConfirm = true)
            {
                var input = prepCtor.Invoke(new object[]
                {
                    reqReply, validRoute, existingOrder, preservePending, blocksPub,
                    needsBoatScope, validBoatScope, transientBoat, canConfirm
                });
                return decidePrep.Invoke(null, new object[] { input }).ToString();
            }

            // 1. Action reply classification.
            Assert(!NeedsReply("Pose") && !NeedsReply("AltHeld") && !NeedsReply("Cargo") &&
                !NeedsReply("Crate") && !NeedsReply("Consume"),
                "continuous, cargo/crate queues and consume stay on their dedicated paths");
            Assert(NeedsReply("Drop") && NeedsReply("Pickup") && NeedsReply("State") &&
                NeedsReply("RodHook") && NeedsReply("Unseal") && NeedsReply("Nail") &&
                NeedsReply("Inventory") && NeedsReply("AltActivate") && NeedsReply("LampHook"),
                "discrete reply-requiring actions participate in ACK preparation");

            // 2. Preparation decisions before Requests.Accept and before mutation.
            Assert(Prep(reqReply: false, validRoute: false) == "ExecuteNow",
                "non-reply paths bypass preparation guard");
            Assert(Prep(validRoute: false) == "DropWithoutReply",
                "missing leader route forbids mutation, pending drop creation, and false ACK");
            Assert(Prep(existingOrder: true) == "DeferBeforeApply",
                "existing deferred entry for (actor, item) keeps strict per-(actor, item) FIFO order");
            Assert(Prep(preservePending: true, blocksPub: true) == "DeferBeforeApply",
                "State/RodHook/Unseal over blocked pending boat drop (scalar-only, pending restore, retired route) defers before Accept/mutation");
            Assert(Prep(preservePending: true, blocksPub: false) == "ExecuteNow",
                "State/RodHook/Unseal with publishable pending boat drop executes immediately");
            Assert(Prep(needsBoatScope: true, validBoatScope: true) == "ExecuteNow",
                "free boat drop with valid DeckDropScope (even if geometry missing under valid lease) executes immediately");
            Assert(Prep(needsBoatScope: true, validBoatScope: false, transientBoat: true) == "DeferBeforeApply",
                "free boat drop with transient route obstacle on simulated boat defers without creating lost-scope pending drop");
            Assert(Prep(needsBoatScope: true, validBoatScope: false, transientBoat: false, canConfirm: true) == "RefuseConfirmedState",
                "free boat drop with non-transient lost boat route sends correlated refusal when confirmed state exists");
            Assert(Prep(needsBoatScope: true, validBoatScope: false, transientBoat: false, canConfirm: false) == "DropWithoutReply",
                "never send stale pose just to ACK when confirmed state cannot be built");

            // 3. Correlation staging, restoration on TryBuildAcceptedItemState == false, and zero background leak.
            Assert((bool)shouldAdvance.Invoke(null, new object[] { 2u, 10u, 2u, 11u }) &&
                (bool)shouldAdvance.Invoke(null, new object[] { 2u, 10u, 2u, 10u }) &&
                !(bool)shouldAdvance.Invoke(null, new object[] { 2u, 10u, 2u, 9u }) &&
                (bool)shouldAdvance.Invoke(null, new object[] { 2u, 10u, 3u, 1u }) &&
                !(bool)shouldAdvance.Invoke(null, new object[] { 2u, 10u, 2u, 0u }),
                "monotonic per-actor correlation advancement");

            object[] stageArgs = { 2u, 10u, true, 5u, 42u, true, null };
            stageCorr.Invoke(null, stageArgs);
            Assert((uint)stageArgs[0] == 5u && (uint)stageArgs[1] == 42u,
                "staging updates local correlation for build");
            var snap = stageArgs[6];
            // Simulate Drop setting WasActive = false then TryBuildAcceptedItemState returning false.
            object[] restoreArgs = { stageArgs[0], stageArgs[1], false, snap };
            restoreCorr.Invoke(null, restoreArgs);
            Assert((uint)restoreArgs[0] == 2u && (uint)restoreArgs[1] == 10u && (bool)restoreArgs[2],
                "failed TryBuildAcceptedItemState restores prior AckRequester, AckRequest, AND WasActive so new ACK never leaks into background stream");

            var outState = Activator.CreateInstance(stateMsgType);
            stateMsgType.GetField("Requester").SetValue(outState, 2u);
            stateMsgType.GetField("RequestId").SetValue(outState, 10u);
            var refusalClone = cloneState.Invoke(null, new object[] { outState });
            stateMsgType.GetField("Requester").SetValue(refusalClone, 5u);
            stateMsgType.GetField("RequestId").SetValue(refusalClone, 42u);
            Assert((uint)stateMsgType.GetField("Requester").GetValue(outState) == 2u &&
                (uint)stateMsgType.GetField("RequestId").GetValue(outState) == 10u &&
                (uint)stateMsgType.GetField("Requester").GetValue(refusalClone) == 5u &&
                (uint)stateMsgType.GetField("RequestId").GetValue(refusalClone) == 42u,
                "correlated refusal clone never mutates cached LastSemantic correlation");

            applyReplyCorr.Invoke(null, new object[] { outState, snap });
            Assert((uint)stateMsgType.GetField("Requester").GetValue(outState) == 5u &&
                (uint)stateMsgType.GetField("RequestId").GetValue(outState) == 42u,
                "successful reply stamps exact correlation onto outgoing state");

            // 4. Immutable request cloning (Details.Vittles & Extras isolated from caller mutations).
            var origReq = Activator.CreateInstance(reqMsgType);
            reqMsgType.GetField("Action").SetValue(origReq, Enum.Parse(actionType, "RodHook"));
            reqMsgType.GetField("InstanceId").SetValue(origReq, 700);
            reqMsgType.GetField("RequestId").SetValue(origReq, 19u);
            var origDetails = reqMsgType.GetField("Details").GetValue(origReq);
            origDetails.GetType().GetField("Vittles", ins).SetValue(origDetails, new byte[] { 1, 2, 3 });
            reqMsgType.GetField("Extras").SetValue(origReq, new float[] { 0.5f });
            var clonedReq = cloneReq.Invoke(null, new object[] { origReq });
            ((byte[])origDetails.GetType().GetField("Vittles", ins).GetValue(origDetails))[0] = 99;
            ((float[])reqMsgType.GetField("Extras").GetValue(origReq))[0] = 9.5f;
            var clonedDetails = reqMsgType.GetField("Details").GetValue(clonedReq);
            Assert(((byte[])clonedDetails.GetType().GetField("Vittles", ins).GetValue(clonedDetails))[0] == 1 &&
                ((float[])reqMsgType.GetField("Extras").GetValue(clonedReq))[0] == 0.5f,
                "deferred request stores immutable deep copy");

            // 5. ItemRequestOrder.WouldAccept + companion replayOrdered behavior.
            var order = Activator.CreateInstance(orderType);
            var wouldAccept = orderType.GetMethod("WouldAccept", ins);
            var accept = orderType.GetMethod("Accept", ins);
            Assert((bool)wouldAccept.Invoke(order, new object[] { 5u, 10u, false }) &&
                (bool)wouldAccept.Invoke(order, new object[] { 5u, 10u, false }),
                "WouldAccept checks without advancing gate (safe for deferred retries)");
            Assert((bool)accept.Invoke(order, new object[] { 5u, 10u, false }),
                "first Accept advances gate once");
            Assert(!(bool)wouldAccept.Invoke(order, new object[] { 5u, 10u, false }) &&
                !(bool)accept.Invoke(order, new object[] { 5u, 10u, false }),
                "duplicate request rejected unless replayOrdered companion bypasses re-advance");

            // 6. DeferredAcceptedRequestQueue: dedup, FIFO, replayOrdered, AppliedReply-at-head, bounds, route/epoch/despawn/actor cleanup.
            object Route(ulong w, uint b, uint e, uint l) => routeCtor.Invoke(new object[] { w, b, e, l });
            var route1 = Route(1, 10, 2, 7);
            var routeEpoch2 = Route(1, 10, 3, 8);
            var queue = Activator.CreateInstance(queueType, ins, null, new object[] { 128, 8 }, null);
            var enqBefore = queueType.GetMethod("TryEnqueueBeforeApply", ins);
            var enqApplied = queueType.GetMethod("TryEnqueueAppliedReply", ins);
            var stampType = plugin.GetType("SailwindCoop.Sync.DeferredReplyStamp", true);
            var blankStamp = Activator.CreateInstance(stampType);
            var stampCtor = stampType.GetConstructors(ins).Single();
            var support = new object();
            object Stamp(uint revision, uint actor, uint request, uint holder, ulong placement, object frame) =>
                stampCtor.Invoke(new object[] { revision, actor, request, holder, placement, frame, 0, -1, -1, false, false });
            var stamp = Stamp(3, 5, 11, 0, 7, support);
            var stampEquals = stampType.GetMethod("Equals", new[] { stampType });
            bool SameStamp(object other) => (bool)stampEquals.Invoke(stamp, new[] { other });
            Assert(SameStamp(Stamp(3, 5, 11, 0, 7, support)) && !SameStamp(Stamp(4, 5, 11, 0, 7, support)) &&
                !SameStamp(Stamp(3, 6, 11, 0, 7, support)) && !SameStamp(Stamp(3, 5, 11, 9, 7, support)) &&
                !SameStamp(Stamp(3, 5, 11, 0, 8, support)) && !SameStamp(Stamp(3, 5, 11, 0, 7, new object())),
                "deferred reply cannot correlate a newer revision, requester, custody, placement observation or support");
            var dequeueHead = queueType.GetMethod("TryDequeueHeadForDrain", ins);
            var requeueHead = queueType.GetMethod("RequeueAtHead", ins);
            var removeMismatched = queueType.GetMethod("RemoveMismatchedRoutes", ins);
            var removeItem = queueType.GetMethod("RemoveForItem", ins);
            var removeActor = queueType.GetMethod("RemoveForActor", ins);
            var countProp = queueType.GetProperty("Count", ins);

            object MakeReq(string act, int id, uint reqId)
            {
                var r = Activator.CreateInstance(reqMsgType);
                reqMsgType.GetField("Action").SetValue(r, Enum.Parse(actionType, act));
                reqMsgType.GetField("InstanceId").SetValue(r, id);
                reqMsgType.GetField("PrefabIndex").SetValue(r, 42);
                reqMsgType.GetField("RequestId").SetValue(r, reqId);
                return r;
            }
            var entryObj = new object();
            var itemObj = new object();
            var peerObj = new object();

            // Enqueue crate companion Drop (replayOrdered: true) and subsequent Unseal (replayOrdered: false).
            Assert(enqBefore.Invoke(queue, new object[] { 5u, 100, 42, MakeReq("Drop", 100, 11u), true, route1, entryObj, itemObj, peerObj, 10f }).ToString() == "Enqueued",
                "companion drop enqueued");
            Assert(enqBefore.Invoke(queue, new object[] { 5u, 100, 42, MakeReq("Drop", 100, 11u), true, route1, entryObj, itemObj, peerObj, 10.1f }).ToString() == "Duplicate",
                "duplicate (actor, item, requestId) deduplicated");
            Assert(enqBefore.Invoke(queue, new object[] { 5u, 100, 42, MakeReq("Unseal", 100, 12u), false, route1, entryObj, itemObj, peerObj, 10.2f }).ToString() == "Enqueued",
                "second request for same (actor, item) queued behind first");
            Assert(enqBefore.Invoke(queue, new object[] { 6u, 100, 42, MakeReq("RodHook", 100, 21u), false, route1, entryObj, itemObj, peerObj, 10.3f }).ToString() == "Enqueued",
                "different actor queues independently");

            var actorItemKeyType = plugin.GetType("SailwindCoop.Sync.AcceptedRequestActorItemKey", true);
            var actorItemKeyCtor = actorItemKeyType.GetConstructors(ins).Single();
            var blockedSetType = typeof(HashSet<>).MakeGenericType(actorItemKeyType);
            var blocked = Activator.CreateInstance(blockedSetType);
            var blockedAdd = blockedSetType.GetMethod("Add");
            var blockedClear = blockedSetType.GetMethod("Clear");
            object[] deqArgs = { blocked, null };
            Assert((bool)dequeueHead.Invoke(queue, deqArgs), "dequeue head");
            var head1 = deqArgs[1];
            Assert((uint)head1.GetType().GetField("RequestId", ins).GetValue(head1) == 11u &&
                (bool)head1.GetType().GetField("ReplayOrdered", ins).GetValue(head1),
                "head preserves FIFO order and replayOrdered=true for already-accepted companion");

            // Simulate head1 applied once, then TryBuildAcceptedItemState failed -> AppliedReply queued at HEAD ahead of req 12.
            object zeroVec = Activator.CreateInstance(vec3Type);
            object boatFrame = Enum.Parse(frameType, "Boat");
            Assert(enqApplied.Invoke(queue, new object[] { 5u, 100, 42, 11u, Enum.Parse(actionType, "Drop"), route1, entryObj, itemObj, 1000L, boatFrame, (ushort)10001, zeroVec, false, true, 10.5f, true, blankStamp }).ToString() == "Enqueued",
                "post-apply reply stored without re-execution");
            // When actor 5 is blocked, actor 6 still drains while req 12 stays behind applied reply 11.
            blockedAdd.Invoke(blocked, new object[] { actorItemKeyCtor.Invoke(new object[] { 5u, 100 }) });
            deqArgs = new object[] { blocked, null };
            Assert((bool)dequeueHead.Invoke(queue, deqArgs) &&
                (uint)deqArgs[1].GetType().GetField("Actor", ins).GetValue(deqArgs[1]) == 6u,
                "blocked (actor 5, item 100) does not stall independent actor 6");
            blockedClear.Invoke(blocked, null);
            deqArgs = new object[] { blocked, null };
            Assert((bool)dequeueHead.Invoke(queue, deqArgs), "dequeue actor 5 head again");
            var appliedHead = deqArgs[1];
            Assert((uint)appliedHead.GetType().GetField("RequestId", ins).GetValue(appliedHead) == 11u &&
                appliedHead.GetType().GetField("Kind", ins).GetValue(appliedHead).ToString() == "AppliedReply",
                "AppliedReply stays ahead of req 12 so req 11 replies once without re-applying before req 12 runs");
            // After appliedHead completes, req 12 drains next.
            deqArgs = new object[] { blocked, null };
            Assert((bool)dequeueHead.Invoke(queue, deqArgs) &&
                (uint)deqArgs[1].GetType().GetField("RequestId", ins).GetValue(deqArgs[1]) == 12u &&
                !(bool)deqArgs[1].GetType().GetField("ReplayOrdered", ins).GetValue(deqArgs[1]),
                "req 12 drains next with replayOrdered=false");
            Assert((int)countProp.GetValue(queue) == 0, "queue drained cleanly");

            // Bounds test: per-(actor, item) cap = 8.
            for (uint r = 1; r <= 8; r++)
                Assert(enqBefore.Invoke(queue, new object[] { 5u, 200, 42, MakeReq("State", 200, r), false, route1, entryObj, itemObj, peerObj, 20f }).ToString() == "Enqueued",
                    "within per-(actor,item) bound");
            Assert(enqBefore.Invoke(queue, new object[] { 5u, 200, 42, MakeReq("State", 200, 9u), false, route1, entryObj, itemObj, peerObj, 20f }).ToString() == "Overflow",
                "overflow beyond per-(actor,item) cap");

            // Despawn / actor / epoch cleanup.
            Assert(enqBefore.Invoke(queue, new object[] { 7u, 201, 42, MakeReq("Unseal", 201, 1u), false, route1, entryObj, itemObj, peerObj, 20f }).ToString() == "Enqueued", "seed item 201");
            Assert(enqBefore.Invoke(queue, new object[] { 8u, 202, 42, MakeReq("RodHook", 202, 1u), false, route1, entryObj, itemObj, peerObj, 20f }).ToString() == "Enqueued", "seed item 202");
            removeItem.Invoke(queue, new object[] { 200 });
            Assert((int)countProp.GetValue(queue) == 2, "despawn removes only despawned item entries");
            removeActor.Invoke(queue, new object[] { 7u });
            Assert((int)countProp.GetValue(queue) == 1, "actor departure removes only that actor");
            removeMismatched.Invoke(queue, new object[] { routeEpoch2 });
            Assert((int)countProp.GetValue(queue) == 0, "epoch/writer change clears stale waits without false ACK from new leader");

            // 7. Cecil IL verification of ItemSync wiring for #21.
            using var dll = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.Types.Single(t => t.Name == "ItemSync");
            List<string> Calls(string name) => sync.Methods.Single(m => m.Name == name).Body.Instructions
                .Where(i => i.Operand is Mono.Cecil.MethodReference).Select(i => ((Mono.Cecil.MethodReference)i.Operand).Name).ToList();

            var apply = Calls("ApplyAcceptedItemRequest");
            Assert(apply.IndexOf("WouldAccept") >= 0 &&
                apply.IndexOf("PrepareAcceptedItemRequest") > apply.IndexOf("WouldAccept") &&
                apply.IndexOf("PrepareAcceptedItemRequest") < apply.LastIndexOf("Accept"),
                "preparation runs before main Requests.Accept");
            Assert(apply.Count(c => c == "StageAcceptedAckCorrelation") >= 6 &&
                apply.Count(c => c == "RestoreAcceptedAckCorrelation") == 3 &&
                apply.Count(c => c == "EnqueueDeferredAppliedReply") == 3,
                "RodHook, Unseal, and Drop/State/Pickup all stage locally, restore on failure, and store reply-only deferred entries");
            // Ensure ApplyAcceptedItemRequest no longer directly assigns AckRequester/AckRequest before execution.
            var applyStores = sync.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest").Body.Instructions
                .Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is Mono.Cecil.FieldReference)
                .Select(i => ((Mono.Cecil.FieldReference)i.Operand).Name).ToList();
            Assert(!applyStores.Contains("AckRequester") && !applyStores.Contains("AckRequest"),
                "ApplyAcceptedItemRequest never mutates AckRequester/AckRequest directly before preparation/dispatch");

            var prep = Calls("EvaluateAcceptedRequestPreparation");
            Assert(prep.Contains("RequiresReply") && prep.Contains("HasBlockingPendingBoatDrop") &&
                prep.Contains("PreservePendingRelease") && prep.Contains("TryCaptureDropRoute") &&
                prep.Contains("DecidePreparation"),
                "preparation checks pending drop block, exact DeckDropScope, and pure policy");

            var refuse = Calls("SendCorrelatedRefusalState");
            Assert(refuse.IndexOf("BlocksPendingBoatDropPublication") >= 0 &&
                refuse.IndexOf("BlocksPendingBoatDropPublication") < refuse.IndexOf("BuildState") &&
                refuse.Contains("CloneStateForRefusal") && refuse.Contains("Send"),
                "refusal checks BlocksPendingBoatDropPublication before building and never sends stale pose");

            var dispatchApplied = Calls("TryDispatchDeferredAppliedReply");
            Assert(dispatchApplied.Contains("DeckAuthorityHeld") &&
                dispatchApplied.Contains("TryBuildAcceptedItemState") &&
                dispatchApplied.Contains("StageAcceptedAckCorrelation") &&
                dispatchApplied.Contains("RestoreAcceptedAckCorrelation") &&
                dispatchApplied.Contains("ApplyAcceptedReplyCorrelation") &&
                dispatchApplied.Contains("RecordHostSentPose") &&
                dispatchApplied.Contains("Send") &&
                !dispatchApplied.Contains("InvokeRodUpdateHook") &&
                !dispatchApplied.Contains("WithoutUiSound") &&
                !dispatchApplied.Contains("ApplyScalarState") &&
                !dispatchApplied.Contains("ApplyWirePose") &&
                !dispatchApplied.Contains("ScheduleFreeDynamic") &&
                !dispatchApplied.Contains("EnterFreeDynamic"),
                "deferred applied reply dispatches one reliable state without ever re-executing the action");

            // A deferred response must report the current placement, never replay the earlier throw.
            // Exercise the real gate with a deterministic clock; only an expired pending request
            // (including an expiry noticed by a rejected old state) may request recovery once.
            var gateType = plugin.GetType("SailwindCoop.Sync.ItemStateGate", true);
            var gateClock = gateType.GetField("Clock", stat);
            var oldClock = gateClock.GetValue(null);
            long nowMs = 0;
            try
            {
                gateClock.SetValue(null, (Func<long>)(() => nowMs));
                object gate = Activator.CreateInstance(gateType, nonPublic: true);
                var begin = gateType.GetMethod("Begin", ins);
                var take = gateType.GetMethod("TakeExpiredRequest", ins);
                var cancel = gateType.GetMethod("Cancel", ins);
                var receive = gateType.GetMethod("Receive", ins);
                bool Expired(uint id) => (bool)take.Invoke(gate, new object[] { id });
                begin.Invoke(gate, new object[] { 11u });
                nowMs = 4999;
                Assert(!Expired(11), "no recovery before the real gate timeout");
                nowMs = 5000;
                Assert(!Expired(12) && Expired(11) && !Expired(11), "expired request recovered exactly once by identity");
                begin.Invoke(gate, new object[] { 13u });
                cancel.Invoke(gate, new object[] { 1u, 13u, 1u });
                nowMs = 10000;
                Assert(!Expired(13), "ordinary cancellation is not a timeout");
                begin.Invoke(gate, new object[] { 14u });
                receive.Invoke(gate, new object[] { 10u, 5L, 1u, 14u, 1u, false, false });
                nowMs = 15000;
                Assert(!Expired(14), "accepted response needs no baseline");
                begin.Invoke(gate, new object[] { 15u });
                nowMs = 20000;
                receive.Invoke(gate, new object[] { 9u, 4L, 1u, 15u, 1u, false, false });
                Assert(Expired(15), "rejected old state cannot consume missing-reply recovery");
                // The actual ItemSync receive path stages a copy before committing the native projection.
                begin.Invoke(gate, new object[] { 16u });
                nowMs = 25000;
                var capture = gateType.GetMethod("CaptureSnapshot", ins);
                var snapshot = capture.Invoke(gate, null);
                var snapshotType = snapshot.GetType();
                var snapshotReceive = snapshotType.GetMethod("Receive", ins);
                var commit = gateType.GetMethods(ins).Single(m => m.Name == "Commit" && m.GetParameters()[0].ParameterType.IsByRef);
                Assert((bool)snapshotReceive.Invoke(snapshot, new object[] { 11u, 6L, 1u, 16u, 1u, false, false }), "fresh response stages after timeout");
                commit.Invoke(gate, new object[] { snapshot });
                Assert(!Expired(16), "committed fresh staged state clears timeout recovery");
                begin.Invoke(gate, new object[] { 17u });
                nowMs = 30000;
                snapshot = capture.Invoke(gate, null);
                Assert(!(bool)snapshotReceive.Invoke(snapshot, new object[] { 9u, 4L, 1u, 17u, 1u, false, false }), "old staged response rejected");
                Assert(Expired(17), "discarding a rejected staged response cannot hide the actual timeout");
            }
            finally { gateClock.SetValue(null, oldClock); }
            // Test the production coalescer rather than an arbitrary retry loop: two independent
            // expiries during the cooldown remain queued and no lifetime limit starves later ones.
            var reconcileType = plugin.GetType("SailwindCoop.Sync.ItemMembershipReconcileRequest", true);
            object recovery = Activator.CreateInstance(reconcileType);
            var queueRecovery = reconcileType.GetMethod("Queue", ins);
            var takeRecovery = reconcileType.GetMethod("TakeWhenReady", ins);
            bool TakeRecovery(float now, bool ready) => (bool)takeRecovery.Invoke(recovery, new object[] { now, true, ready });
            queueRecovery.Invoke(recovery, null);
            Assert(!TakeRecovery(0, false) && TakeRecovery(1, true), "queued recovery survives loading and sends once ready");
            queueRecovery.Invoke(recovery, null); queueRecovery.Invoke(recovery, null);
            Assert(!TakeRecovery(5.9f, true) && TakeRecovery(6, true) && !TakeRecovery(6, true), "parallel timeouts coalesce through cooldown");
            for (int i = 0; i < 4; i++)
            {
                queueRecovery.Invoke(recovery, null);
                Assert(TakeRecovery(11 + i * 5, true), "later independent timeout still has a recovery opportunity on the same route");
            }
            var deferredStores = sync.Methods.Single(m => m.Name == "TryDispatchDeferredAppliedReply").Body.Instructions
                .Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is Mono.Cecil.FieldReference)
                .Select(i => ((Mono.Cecil.FieldReference)i.Operand).Name).ToList();
            Assert(!dispatchApplied.Contains("ConvertDropWireVelocity") && !deferredStores.Contains("ReleasedCargoRevision") &&
                !deferredStores.Contains("ReleasedCargoUntil") && !deferredStores.Contains("WasActive") &&
                dispatchApplied.IndexOf("CaptureDeferredReplyStamp") < dispatchApplied.IndexOf("StageAcceptedAckCorrelation") &&
                dispatchApplied.IndexOf("ShouldAdvanceCorrelation") < dispatchApplied.IndexOf("CommitDeferredCargoReleaseWitness"),
                "late applied reply must not publish the prior throw or reset activity/cargo release of a newer placement");
            Assert(Calls("PruneLocalPickupReasserts").Contains("TryRecoverExpiredInteraction") && Calls("PruneLocalPickupReasserts").Contains("FlushExpiredInteractionRecovery") &&
                Calls("FlushExpiredInteractionRecovery").Contains("TakeWhenReady") && Calls("FlushExpiredInteractionRecovery").Contains("SendReadyPing"),
                "a missing applied reply must request bounded current-route baseline recovery after gate timeout");
            var schedMethod = sync.Methods.Single(m => m.Name == "ScheduleFreeDynamic");
            Assert(schedMethod.ReturnType.FullName == "System.Boolean" &&
                schedMethod.Parameters.Any(p => p.Name == "validatedScope") &&
                Calls("ScheduleFreeDynamic").Contains("Same"),
                "ScheduleFreeDynamic validates passed DeckDropScope and forbids lost-scope boat pending drops");

            Assert(Calls("DrainDeferredAcceptedRequests").Contains("RemoveMismatchedRoutes") &&
                Calls("DrainDeferredAcceptedRequests").Contains("TryDispatchDeferredAppliedReply") &&
                Calls("DrainDeferredAcceptedRequests").Contains("SendCorrelatedRefusalState") &&
                Calls("DrainDeferredAcceptedRequests").Contains("ApplyAcceptedItemRequest"),
                "drain handles route mismatch, applied-only reply, refusal, and before-apply replay");

            Assert(Calls("Tick").Contains("DrainDeferredAcceptedRequests") &&
                Calls("OnServerDeckFenceChanged").Contains("DrainDeferredAcceptedRequests") &&
                Calls("OnBubbleAuthorityChanged").Contains("Clear") &&
                Calls("OnDespawnObject").Contains("RemoveForItem") &&
                Calls("DestroyClientEntry").Contains("RemoveForItem") &&
                Calls("ClearRemoteActor").Contains("RemoveForActor"),
                "all lifecycle boundaries drain or clear deferred waits cleanly");
        }));
    }
}
