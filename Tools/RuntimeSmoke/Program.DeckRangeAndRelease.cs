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
    }
}
