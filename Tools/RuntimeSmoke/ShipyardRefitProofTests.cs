using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static class ShipyardRefitProofTests
{
    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("Shipyard refit proof: installed rows retain their own prefab, mast, order and angle", () => Program.WithRuntimeAssembly(dll =>
        {
            var method = dll.GetType("SailwindCoop.Sync.ShipyardRigRows", true).GetMethod("Project", BindingFlags.NonPublic | BindingFlags.Static);
            string Project(string value, int[] m, int[] p, bool[] selected) =>
                (string)method.Invoke(null, new object[] { value, m, p, selected });
            const string v = "|0.13.1", a = "115,1,1,13,False,-1]", b = "34,1,1,42,True,0]", c = "115,1,1,8,False,4]";
            var all = "0(" + a + b + ")2(" + c + ")" + v;
            assert(Project(all, new[]{0,0,2}, new[]{115,34,115}, new[]{false,true,true}) == "0(" + b + ")2(" + c + ")" + v, "preview row leaked or wrong row survived");
            assert(Project(all, new[]{0,0,2}, new[]{34,115,115}, new[]{true,true,true}) == null, "wrong prefab order was accepted");
            assert(Project(all, new[]{0,0}, new[]{115,34}, new[]{true,true}) == null, "extra vendor mast accepted");
            assert(Project(v, new int[0], new int[0], new bool[0]) == v && Project(v, new[]{2}, new[]{115}, new[]{true}) == null, "bare rig and missing capture conflated");
        }));
        test("Shipyard refit proof: partial failures never adopt or publish a hull generation", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync = dll.GetType("SailwindCoop.Sync.ShipyardSync", true);
            var outcome = dll.GetType("SailwindCoop.Net.RefitOutcome", true);
            var method = sync.GetMethod("MayAdoptRefit", BindingFlags.NonPublic | BindingFlags.Static);
            bool Allow(string s,uint g) => (bool)method.Invoke(null,new object[]{Enum.Parse(outcome,s),g});
            assert(Allow("Applied",1) && !Allow("Applied",0) && !Allow("PartialFault",8) && !Allow("MissingObject",1), "fault installed or an applied state was vetoed");
        }));
        test("Shipyard refit proof: a second debit waits for the exact paid reply even past the generic timeout", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync = dll.GetType("SailwindCoop.Sync.ShipyardSync",true);
            var request = Activator.CreateInstance(dll.GetType("SailwindCoop.Net.RefitRequestMsg",true));
            request.GetType().GetField("RequestId").SetValue(request,(uint)71);
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
            bool MayPay(object pending,bool deferred,bool gate) => (bool)sync.GetMethod("CanStartPaidOrder",flags).Invoke(null,new object[]{pending,deferred,gate});
            bool Match(uint sender,uint id) => (bool)sync.GetMethod("IsPaidReply",flags).Invoke(null,new object[]{request,sender,id,(uint)9});
            assert(!MayPay(request,false,true) && !MayPay(request,false,false), "timer expiry allowed a second payment at the stale generation");
            assert(!Match(8,71) && !Match(9,72) && Match(9,71), "wrong player or order can release the paid proposal");
            assert(!MayPay(null,true,false) && MayPay(null,false,false), "an uninstalled correction or an already settled order had the wrong gate");
            using var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var yard=plugin.MainModule.Types.Single(t=>t.Name=="ShipyardSync");
            string[] Calls(string n) => yard.Methods.Single(m=>m.Name==n).Body.Instructions.Select(i=>(i.Operand as MethodReference)?.Name).ToArray();
            assert(Calls("CanRecordOrder").Contains("CanStartPaidOrder") && Calls("BeginPreview").Contains("CanStartPaidOrder") &&
                Calls("MatchesCommittedLayout").Contains("Restore") && Calls("TryApplyRefitState").Contains("IsPaidReply") &&
                Calls("TryApplyRefitState").Contains("Adopt") && Calls("TryApplyRefitState").Contains("LivePaidReplyMatches") &&
                Calls("LivePaidReplyMatches").Contains("Capture") && Calls("LivePaidReplyMatches").Contains("PaidAndLiveAgree"), "open editor cannot settle its exact receipt");
        }));
        test("Shipyard refit proof: a correlated reply survives a bubble transition without widening ordinary relay authority", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync=dll.GetType("SailwindCoop.Sync.ShipyardSync",true);
            const BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Static;
            var receipt=sync.GetMethod("MayReceiveRefitResult",Flags);
            bool Accept(bool server,bool member,bool direct,bool exact) => (bool)receipt.Invoke(null,new object[]{server,member,direct,exact});
            assert(!Accept(false,true,true,true) && !Accept(true,false,false,true) && !Accept(true,false,true,false) &&
                Accept(true,false,true,true) && Accept(true,true,false,false),"exact direct ACK failed while transitioning or ordinary relay authority widened");
            var cut=sync.GetMethod("RefitScope",Flags);
            Guid original=Guid.NewGuid(), other=Guid.NewGuid();
            int Scope(Guid known,bool sameBody,bool active,bool superseded) => (int)cut.Invoke(null,new object[]{original,known,sameBody,active,superseded});
            assert(Scope(original,true,false,false)==0 && Scope(Guid.Empty,true,true,false)==0 &&
                Scope(original,true,true,false)==1 && Scope(other,true,true,false)==2 &&
                Scope(original,false,true,false)==2 && Scope(original,true,true,true)==2,
                "result could mutate a wrong body or never reach its original hull");
        }));
        test("Shipyard refit proof: server cancellation retires only the exact queued order", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync=dll.GetType("SailwindCoop.Sync.ShipyardSync",true);
            var req=Activator.CreateInstance(dll.GetType("SailwindCoop.Net.RefitRequestMsg",true));
            var state=Activator.CreateInstance(dll.GetType("SailwindCoop.Net.RefitStateMsg",true));
            void Field(object obj,string n,object value)=>obj.GetType().GetField(n).SetValue(obj,value);
            Field(req,"BoatIndex",(ushort)7);Field(req,"RequestId",(uint)15);
            Field(state,"BoatIndex",(ushort)7);Field(state,"Requester",(uint)31);Field(state,"RequestId",(uint)15);
            var outcome=dll.GetType("SailwindCoop.Net.RefitOutcome",true);
            Field(state,"Outcome",Enum.Parse(outcome,"PartialFault"));
            var method=sync.GetMethod("MatchesDelegatedCancellation",BindingFlags.Static|BindingFlags.NonPublic);
            bool Match(uint actor)=>(bool)method.Invoke(null,new object[]{req,actor,state});
            assert(Match(31) && !Match(30),"wrong actor cancelled another order");
            Field(state,"RequestId",(uint)16); assert(!Match(31),"different request cancelled");
            Field(state,"RequestId",(uint)15);Field(state,"BoatIndex",(ushort)8);assert(!Match(31),"another boat cancelled");
            Field(state,"BoatIndex",(ushort)7);Field(state,"Baseline",true);assert(!Match(31),"baseline cancelled order");
            Field(state,"Baseline",false);Field(state,"Generation",(uint)2);Field(state,"Outcome",Enum.Parse(outcome,"Applied"));
            assert(!Match(31),"success was treated as cancellation");
        }));
        test("Shipyard refit proof: server cancellation retires the exact holder queue and provisional generation", () =>
        {
            using var dll=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var yard=dll.MainModule.Types.Single(t=>t.Name=="ShipyardSync");
            string[] Calls(string n) => yard.Methods.Single(m=>m.Name==n).Body.Instructions.Select(i=>(i.Operand as MethodReference)?.Name).ToArray();
            assert(Calls("OnRefitRequest").Contains("StageDelegatedRefit") && !Calls("OnRefitRequest").Contains("Next") &&
                Calls("OnRefitRequest").Contains("UsesRefitReceipts") && Calls("OnRefitRequest").Contains("CommitLegacyDelegatedRefitWithoutReceipt") &&
                Calls("CommitLegacyDelegatedRefitWithoutReceipt").Contains("Next"),
                "new holder claimed generation before its ACK or older servers would leave it waiting");
            var hello = dll.MainModule.Types.Single(type=>type.Name=="HelloExtMsg");
            var marker=hello.Fields.Single(field=>field.Name=="LegacyRefitReceiptOffer");
            assert((ulong)marker.Constant == (1UL<<62),"transport offer no longer fits the existing mask");
            assert(Calls("OnRefitState").Contains("AcceptDirectRefitResult") && Calls("AcceptDirectRefitResult").Contains("CancelQueuedRefit") &&
                Calls("TrySettleDelegatedRefit").Contains("Set") && Calls("TrySettleDelegatedRefit").Contains("RestoreCommitted"),
                "the exact stale queue or provisionally applied body cannot settle a direct server refusal");
        });
        test("Shipyard refit proof: Pay then Cancel before its ACK cannot advance a physically reverted hull", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync=dll.GetType("SailwindCoop.Sync.ShipyardSync",true); var type=dll.GetType("SailwindCoop.Net.RefitStateMsg",true);
            object State(int option) {var s=Activator.CreateInstance(type);type.GetField("Parts").SetValue(s,new[]{option});return s;}
            var method=sync.GetMethod("PaidAndLiveAgree",BindingFlags.NonPublic|BindingFlags.Static);
            bool Agree(object paid,object ack,object live) => (bool)method.Invoke(null,new[]{paid,ack,live});
            assert(!Agree(State(1),State(1),State(0)),"native Cancel reinstalled previous parts; proposal and ACK alone are not proof");
            assert(!Agree(State(1),State(1),State(2)),"a new unpaid draft must not be certified or replaced");
            assert(Agree(State(1),State(1),State(1)),"unchanged paid body cannot settle its ACK");
        }));
        test("Shipyard refit proof: the installed decorations, not the last stored sidecar, determine readiness", () => Program.WithRuntimeAssembly(dll =>
        {
            var rows=dll.GetType("SailwindCoop.Sync.ShipyardRigRows",true);
            var method=rows.GetMethod("Matches",BindingFlags.Static|BindingFlags.NonPublic);
            bool Match(string wanted,string actual) => (bool)method.Invoke(null,new object[]{wanted,actual});
            const string wanted="2(115,1,1,35,True,canvas])|0.13.1";
            assert(Match(wanted,wanted.Replace("35","35.00001")), "equivalent numeric readback refused");
            foreach(string actual in new[]{wanted.Replace("True","False"),wanted.Replace("35","45"),wanted.Replace("canvas","linen"),wanted.Replace("115","114"),
                wanted.Replace("2(","3("),wanted.Replace("35","NaN"),"|0.13.1"}) assert(!Match(wanted,actual),"different live decoration accepted: "+actual);
            assert(Match("2(115,1,1,35])",wanted), "legitimately absent legacy optional fields must not request their removal");
        }));
        test("Shipyard refit proof: native payment is preceded by the unchanged fleet migration policy", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.Types.Single(type => type.Name == "ShipyardSync");
            var record = sync.Methods.Single(method => method.Name == "CanRecordOrder").Body.Instructions.ToArray();
            int Capture = Array.FindIndex(record,i => i.Operand is MethodReference call && call.Name == "CaptureSelection");
            int Policy = Array.FindIndex(record,i => i.Operand is MethodReference call && call.Name == "BlocksLegacyShipyardRefit");
            int Validate = Array.FindIndex(record,i => i.Operand is MethodReference call && call.Name == "ValidateConfiguration");
            assert(Capture>=0 && Policy>Capture && Validate>Policy, "native payment preview bypasses the proven fleet schema");
            assert(record.Skip(Policy).Take(Validate-Policy).Any(i=>i.Operand is string text && text.Contains("You have not been charged.")) &&
                record.Skip(Policy).Take(Validate-Policy).Any(i=>i.OpCode.Name=="stind.ref"), "the rejected migrated fleet is not explained before payment");
            var patches=dll.MainModule.Types.Single(type=>type.Name=="ShipyardRefitPatches");
            var prefix=patches.NestedTypes.SelectMany(type=>type.Methods).Where(method=>method.HasBody).Single(method=>
                method.Body.Instructions.Any(i=>i.Operand is MethodReference call && call.Name=="CanRecordOrder"));
            var order=prefix.Body.Instructions.ToArray();
            int Guard=Array.FindIndex(order,i=>i.Operand is MethodReference call && call.Name=="CanRecordOrder");
            int Authorize=Array.FindIndex(order,i=>i.Operand is MethodReference call && call.DeclaringType.Name=="Order" && call.Name==".ctor");
            assert(Guard>=0 && Authorize>Guard, "ConfirmOrder can debit before the policy proof");
        });
        test("Shipyard refit proof: an old-server repair failure cannot become a committed receipt", () =>
        {
            using var dll=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=dll.MainModule.Types.Single(type=>type.Name=="ShipyardSync");
            var request=sync.Methods.Single(method=>method.Name=="OnRefitRequest").Body.Instructions.Select(i=>(i.Operand as MethodReference)?.Name).ToArray();
            int prepare=Array.IndexOf(request,"StageDelegatedRefit"), immediate=Array.IndexOf(request,"CommitLegacyDelegatedRefitWithoutReceipt");
            int publish=Array.LastIndexOf(request,"Copy"), prove=Array.IndexOf(request,"AppliedLayoutMatches");
            assert(prove>=0 && prepare>prove && immediate>prove && publish>prepare && publish>immediate &&
                !request.Skip(prove).Take(publish-prove).Contains("Copy"),
                "the operation ledger was marked Applied before the selected commit mode completed");
        });
        test("Shipyard refit proof: a second unchanged local order and guest order cannot create a generation", () => Program.WithRuntimeAssembly(dll =>
        {
            var sync=dll.GetType("SailwindCoop.Sync.ShipyardSync",true);
            var body=dll.GetType("SailwindCoop.Net.RefitStateMsg",true);
            var sail=dll.GetType("SailwindCoop.Net.NetSailConfiguration",true);
            const string rig="0(115,1,1,35,False,canvas])|0.13.1";
            object State(int part=1,int paint=3,float height=4,float angle=5,string sidecar=rig)
            {
                object state=Activator.CreateInstance(body), row=Activator.CreateInstance(sail);
                void Field(object obj,string n,object value)=>obj.GetType().GetField(n).SetValue(obj,value);
                Field(state,"Parts",new[]{part});Field(state,"CustomColors",new[]{paint,0,0,0,0});
                var rows=Array.CreateInstance(sail,1);
                Field(row,"Prefab",115);Field(row,"Mast",0);Field(row,"Height",height);Field(row,"MinAngle",angle);
                Field(row,"ScaleY",1f);Field(row,"ScaleZ",1f);Field(row,"Health",100f);rows.SetValue(row,0);
                Field(state,"Sails",rows);Field(state,"ModRig",sidecar);
                return state;
            }
            var predicate=sync.GetMethod("IsUnchangedZeroCostRefit",BindingFlags.Static|BindingFlags.NonPublic);
            var saved=State();
            bool Skip(object proposed,bool canonical=true,int cost=0,bool repair=false,bool clean=false,bool cleaned=false,bool pending=false) =>
                (bool)predicate.Invoke(null,new object[]{saved,proposed,canonical,cost,repair,clean,cleaned,pending});
            assert(Skip(State()),"an exact second empty order could advance G2 to G3");
            foreach(var next in new[]{State(part:2),State(paint:4),State(height:5),State(angle:6),State(sidecar:rig.Replace("35","36")),
                State(sidecar:rig.Replace("False","True")),State(sidecar:rig.Replace("canvas","linen")),State(sidecar:"")})
                assert(!Skip(next),"a legitimate zero-price structural or appearance edit was dropped");
            assert(!Skip(State(),canonical:false) && !Skip(State(),cost:1) && !Skip(State(),cost:-1) &&
                !Skip(State(),repair:true) && !Skip(State(),clean:true) && !Skip(State(),cleaned:true) && !Skip(State(),pending:true),
                "first canonical capture, actual payment, repair, cleaning, or local sail replacement was mistaken for a no-op");
            using var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var yard=plugin.MainModule.Types.Single(type=>type.Name=="ShipyardSync");
            string[] Calls(string n)=>yard.Methods.Single(m=>m.Name==n).Body.Instructions.Select(i=>(i.Operand as MethodReference)?.Name).ToArray();
            int skip=Array.IndexOf(Calls("CommitLocal"),"IsUnchangedZeroCostRefit");
            int advance=Array.IndexOf(Calls("CommitLocal"),"Next"), send=Array.IndexOf(Calls("CommitLocal"),"Send");
            assert(skip>=0 && advance>skip && send>skip && Calls("CanRecordOrder").Contains("IsUnchangedZeroCostRefit") &&
                Calls("CanRecordOrder").Contains("NativeOrderHasPendingGeometry"),"no-op proof comes after a local/guest publication or does not preflight pending geometry");
        }));
        test("Shipyard refit proof: target mast proof precedes destructive detachment and paid order", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.Types.Single(t=>t.Name=="ShipyardSync");
            string[] Calls(string n) => sync.Methods.Single(m=>m.Name==n).Body.Instructions.Select(i=>(i.Operand as MethodReference)?.Name).ToArray();
            var replace=Calls("ReplaceConfiguration");
            assert(Array.IndexOf(replace,"StageTargetParts")>=0 && Array.IndexOf(replace,"StageTargetParts")<Array.IndexOf(replace,"ApplyConfiguration"),"missing reversible pre-detach staging");
            assert(Calls("BeforeCancel").Contains("PrepareCancelData") && Calls("PrepareCancelData").Contains("Restore"),"native cancel still loads preview metadata");
        });
        test("Shipyard refit proof: UpdateOrder reads live hull colors for pricing while preserving SE modData restore", () =>
        {
            Program.WithRuntimeAssembly(dll =>
            {
                var syncType = dll.GetType("SailwindCoop.Sync.ShipyardSync", true);
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var begin = syncType.GetMethod("BeginOrderUpdate", flags);
                var end = syncType.GetMethod("EndOrderUpdate", flags);
                var isUpdating = syncType.GetMethod("IsUpdatingOrderFor", flags);
                var customType = isUpdating.GetParameters()[0].ParameterType;
                var sync = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(syncType);
                var a = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(customType);
                var b = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(customType);
                bool Updating(object target) => (bool)isUpdating.Invoke(sync, new[] { target });
                bool Begin(object target, out object prev)
                {
                    var args = new[] { target, null };
                    bool active = (bool)begin.Invoke(sync, args);
                    prev = args[1];
                    return active;
                }
                void End(object prev) => end.Invoke(sync, new[] { prev });

                assert(!Updating(null) && !Updating(a), "order update scope must be inactive by default");
                assert(!Begin(null, out var prevNull) && prevNull == null && !Updating(a), "null target must not activate order update scope");
                assert(Begin(a, out var prev1) && prev1 == null && Updating(a) && !Updating(b), "order update scope must apply only to the exact edited hull");
                assert(Begin(b, out var prev2) && ReferenceEquals(prev2, a) && Updating(b) && !Updating(a), "nested order update must switch to the inner target and save the outer one");
                End(prev2);
                assert(Updating(a) && !Updating(b), "ending inner order update must restore the outer target");
                End(prev1);
                assert(!Updating(a) && !Updating(b), "ending outer order update must clear the scope");
                End(null);
                assert(!Updating(a) && !Updating(b), "extra EndOrderUpdate must not underflow depth");
            });

            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var patches = dll.MainModule.Types.Single(t => t.Name == "ShipyardRefitPatches");
            var apply = patches.Methods.Single(m => m.Name == "Apply");
            var applyStrings = apply.Body.Instructions.Select(i => i.Operand as string).Where(s => s != null).ToArray();
            var updatePatchLambda = patches.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody)
                .Single(m => m.Body.Instructions.Any(i => i.Operand as string == "PreUpdateOrder"));
            var lambdaIns = updatePatchLambda.Body.Instructions.ToArray();
            int preIdx = Array.FindIndex(lambdaIns, i => i.Operand as string == "PreUpdateOrder");
            int endIdx = Array.FindIndex(lambdaIns, i => i.Operand as string == "EndUpdateOrder");
            int patchIdx = Array.FindIndex(lambdaIns, i => i.Operand is MethodReference mr && mr.Name == "Patch");
            int nullsBetween = preIdx >= 0 && endIdx > preIdx
                ? lambdaIns.Skip(preIdx).Take(endIdx - preIdx).Count(i => i.OpCode.Name == "ldnull") : 0;
            assert(applyStrings.Contains("UpdateOrder") && preIdx >= 0 && endIdx > preIdx && patchIdx > endIdx && nullsBetween >= 2,
                "Shipyard.UpdateOrder(bool) must be patched with prefix and finalizer (not postfix)");

            var patchMethods = patches.Methods.Concat(patches.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody).ToArray();
            string[] AllPatchCalls = patchMethods.SelectMany(m => m.Body.Instructions).Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToArray();
            assert(AllPatchCalls.Contains("BeginOrderUpdate") && AllPatchCalls.Contains("EndOrderUpdate"),
                "ShipyardRefitPatches must bracket UpdateOrder with BeginOrderUpdate and EndOrderUpdate");

            var sync = dll.MainModule.Types.Single(t => t.Name == "ShipyardSync");
            string[] Calls(string n) => sync.Methods.Single(m => m.Name == n).Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).Where(x => x != null).ToArray();
            string[] WrittenFields(string n) => sync.Methods.Single(m => m.Name == n).Body.Instructions
                .Where(i => i.OpCode.Name == "stfld").Select(i => (i.Operand as FieldReference)?.Name).Where(x => x != null).ToArray();
            assert(Calls("SavedPreview").Contains("IsUpdatingOrderFor"),
                "SavedPreview must bypass committed snapshot during UpdateOrder so vanilla computes paint prices");
            assert(!Calls("AfterData").Contains("IsUpdatingOrderFor") && Calls("AfterData").Contains("Restore"),
                "AfterData must still restore Shipyard Expansion modData after UpdateOrder reads live GetData");
            assert(WrittenFields("Clear").Contains("_orderUpdateTarget") && WrittenFields("Clear").Contains("_orderUpdateDepth"),
                "Clear must reset order update tracking state");
        });
    }
}
