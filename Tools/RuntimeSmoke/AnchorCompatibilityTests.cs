using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using C = HarmonyLib.CodeInstruction;
using R = System.Reflection.Emit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunAnchorCompatibilityTests(string[] args)
    {
        Test("Anchor tension: native hand/drop entry points and passive winch projection", VerifyAnchorTensionEntryPoints);
        Test("Anchor tension: shipped handleless winch consumes 0, 32 and 49 units of native load",
            VerifyNativeAnchorWinchInput);
        Test("Anchor tension: stationary winch load, phase and terminal reliable zero", VerifyAnchorTensionSamples);
        Test("Anchor baseline is reannounced on new grant and reopened deck without resetting pending hand", VerifyAnchorGrantBaseline);
        Test("Anchor roster changes preserve the retained hull pose readiness", VerifyAnchorRosterReadiness);
        Test("Anchor drop retry and stale matching receipts retain their correlation", VerifyAnchorDropRetry);
        Test("Free anchor playback and the deferred game dispatcher use the checked path", VerifyAnchorProductionEntry);
        Test("Deferred anchor requests cannot outlive their requester or writer route", VerifyDeferredAnchorRequests);
        Test("Free anchor playback follows the current hull without rewinding or consuming an unqualified fallback", VerifyFreeAnchorPlayback);
        Test("Shipyard permits only the edited, locally simulated co-op anchor; pier preview preserves all anchors",
            VerifyAnchorShipyardPolicy);
        Test("The shipyard branch suppresses only the rejected anchor's native diagnostic and reset",
            VerifyAnchorShipyardBranch);
        Test("Both dynamic clone paths retain a body-owned anchor attachment through wake-up",
            VerifyClonedAnchorSupport);
        Test("Native Anchor reset shape and exclusive caller match the shipped game snapshot",
            () => VerifyNativeAnchorSnapshot(args));
        string crew = Environment.GetEnvironmentVariable("SAILWIND_VCREW043_PLUGIN");
        if (!string.IsNullOrEmpty(crew))
            Test("Virtual Crew 0.4.3: shipped transpiler and native anchor shipyard gate compose in either order",
                () => VerifyVirtualCrewAnchorChain(crew));
    }

    private static void VerifyAnchorGrantBaseline()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags members=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            Type Get(string name)=>assembly.GetType("SailwindCoop."+name,true);
            object Uninitialized(Type type)=>System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            FieldInfo Field(object o,string name)=>o.GetType().GetField(name,members);
            void Set(object o,string name,object value)=>Field(o,name).SetValue(o,value);
            object Call(object o,string name,params object[] args)=>o.GetType().GetMethods(members)
                .Single(x=>x.Name==name && x.GetParameters().Length==args.Length).Invoke(o,args);
            var anchorType=Get("Sync.AnchorSync");
            var child=Uninitialized(anchorType); var fleetOwner=Uninitialized(anchorType);
            var fleet=Uninitialized(Field(fleetOwner,"_fleet").FieldType);
            var list=(System.Collections.IList)Activator.CreateInstance(Field(fleet,"_existing").FieldType);
            list.Add(child); Set(fleet,"_existing",list);Set(fleetOwner,"_fleet",fleet);
            const ushort boat=101;Set(child,"_boatId",boat);
            var stream=Activator.CreateInstance(Field(child,"_stream").FieldType,true);
            Set(child,"_stream",stream);
            var gate=Activator.CreateInstance(Field(child,"_gate").FieldType,true);
            Set(child,"_gate",gate); Set(child,"_holder",3u);
            Call(gate,"Begin",55u);
            var coopType=Get("Runtime.CoopBehaviour");
            var instance=coopType.GetField("<Instance>k__BackingField",BindingFlags.Static|BindingFlags.NonPublic);
            var previous=instance.GetValue(null);
            var coop=Uninitialized(coopType);Set(coop,"<Anchor>k__BackingField",fleetOwner);
            instance.SetValue(null,coop);
            try
            {
                object NewSession(out object auth)
                {
                    var session=Uninitialized(Get("Runtime.DedicatedClientSession"));
                    auth=Activator.CreateInstance(Field(session,"_authority").FieldType,true);
                    Set(session,"_authority",auth);
                    Set(session,"_anchorTransfers",Activator.CreateInstance(Field(session,"_anchorTransfers").FieldType));
                    Set(coop,"<Authority>k__BackingField",auth);
                    return session;
                }
                object Assign(bool writer,uint transfer,bool fenced)
                {
                    var assign=Activator.CreateInstance(Get("Net.BubbleAssignMsg"));
                    Set(assign,"SimulatedBoatIndices",writer?new[]{boat}:Array.Empty<ushort>());
                    Set(assign,"SlavedBoatIndices",writer?Array.Empty<ushort>():new[]{boat});
                    Set(assign,"AnchorTransfers",new[]{transfer});
                    Set(assign,"FencedBoatIndices",fenced?new[]{boat}:Array.Empty<ushort>());
                    return assign;
                }
                void Install(object session,object auth,bool writer,uint transfer,bool fenced,bool changed)
                {
                    Call(auth,"ApplyBubbleAssign",4u,5u,2u,writer?2u:3u,
                        writer?new[]{boat}:Array.Empty<ushort>(),writer?Array.Empty<ushort>():new[]{boat},true);
                    Call(session,"InstallAnchorAssignment",Assign(writer,transfer,fenced),changed);
                }
                string Next()=>Call(stream,"Next",false).ToString();
                Assert(Next()=="Reliable" && Next()=="None","simulate activation's already-marked baseline before grant installed");
                var nonScoped=NewSession(out var a);
                Install(nonScoped,a,true,7,false,true);
                Assert(Next()=="Reliable","initial non-scoped assignment must reannounce the baseline that activation could not send");
                Install(nonScoped,a,true,7,false,false);
                Assert(Next()=="None","identical assignment must not spam baseline");

                var scoped=NewSession(out var b);
                Set(scoped,"<SupportsScopedAuthorityV1>k__BackingField",true);
                Install(scoped,b,false,0,true,true);
                var retryField=Field(child,"_resyncRetry");
                void Exhaust()
                {
                    object retry=retryField.GetValue(child);Call(retry,"Arm");
                    for(int i=0;i<6;i++)Assert((bool)Call(retry,"ShouldSendNow",1f,.75f,6),"retry budget");
                    Assert(!(bool)Call(retry,"ShouldSendNow",1f,.75f,6),"budget fully exhausted");
                    retryField.SetValue(child,retry);
                }
                int Attempts()=> (int)retryField.FieldType.GetProperty("Attempts").GetValue(retryField.GetValue(child));
                object Fence(uint transfer,bool fenced)=>Activator.CreateInstance(Get("Net.DeckFenceStateFrame"),members,null,
                    new object[]{4u,5u,boat,1u,fenced,transfer},null);
                Exhaust();
                Call(scoped,"ObserveAnchorFence",Fence(77u,true));
                Assert(Attempts()==0,"late scoped grant must rearm exhausted follower");
                Exhaust();
                Call(scoped,"ObserveAnchorFence",Fence(77u,false));
                Assert(Attempts()==0,"same-transfer deck opening must rearm follower");
                Exhaust();
                Call(scoped,"ObserveAnchorFence",Fence(77u,false));
                Assert(Attempts()==6,"duplicate open frame must not reset the retry budget");
                Exhaust();
                Install(scoped,b,false,77,true,false);
                Install(scoped,b,false,77,false,false);
                Assert(Attempts()==0,"assignment can also communicate an actual deck reopening");
                Assert(ReferenceEquals(Field(child,"_gate").GetValue(child),gate) &&
                    (bool)gate.GetType().GetProperty("HasPending").GetValue(gate) &&
                    (uint)Field(child,"_holder").GetValue(child)==3u,
                    "baseline recovery must not replace the exact local hand/ACK");
            }
            finally { instance.SetValue(null,previous); }
        });
    }

    private static void VerifyAnchorRosterReadiness()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags members=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            Type Get(string name)=>assembly.GetType("SailwindCoop."+name,true);
            object Uninitialized(Type type)=>System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            FieldInfo Field(object o,string name)=>o.GetType().GetField(name,members);
            void Set(object o,string name,object value)=>Field(o,name).SetValue(o,value);
            object Call(object o,string name,params object[] args)=>o.GetType().GetMethods(members)
                .Single(x=>x.Name==name && x.GetParameters().Length==args.Length).Invoke(o,args);
            const ushort boat=101, neighbour=102;
            var fleetOwner=Uninitialized(Get("Sync.AnchorSync"));
            var child=Uninitialized(fleetOwner.GetType());
            var fleet=Uninitialized(Field(fleetOwner,"_fleet").FieldType);
            var anchors=(System.Collections.IList)Activator.CreateInstance(Field(fleet,"_existing").FieldType);
            anchors.Add(child);Set(fleet,"_existing",anchors);Set(fleetOwner,"_fleet",fleet);
            Set(child,"_boatId",boat);
            Set(child,"_stream",Activator.CreateInstance(Field(child,"_stream").FieldType,true));
            Set(child,"_slave",Activator.CreateInstance(Field(child,"_slave").FieldType,true));
            var boats=Uninitialized(Get("Sync.BoatSync"));
            var clientBoats=(System.Collections.IDictionary)Activator.CreateInstance(Field(boats,"_clientBoats").FieldType);
            Set(boats,"_clientBoats",clientBoats);
            var hull=Uninitialized(boats.GetType().GetNestedType("ClientBoat",BindingFlags.NonPublic));
            clientBoats.Add(boat,hull);
            var poseField=Field(hull,"RemotePose");
            bool Ready()=>(bool)poseField.FieldType.GetProperty("Ready",members).GetValue(poseField.GetValue(hull));
            void MakeReady()
            {
                var pose=Activator.CreateInstance(poseField.FieldType);
                Call(pose,"Receive",100L);Call(pose,"Receive",101L);Call(pose,"Placed",101d);
                poseField.SetValue(hull,pose);Assert(Ready(),"two placed samples make this exact hull ready");
            }
            var coopType=Get("Runtime.CoopBehaviour");
            var instance=coopType.GetField("<Instance>k__BackingField",BindingFlags.Static|BindingFlags.NonPublic);
            var previous=instance.GetValue(null);
            var coop=Uninitialized(coopType);Set(coop,"<Anchor>k__BackingField",fleetOwner);Set(coop,"<Boats>k__BackingField",boats);
            var session=Uninitialized(Get("Runtime.DedicatedClientSession"));
            var authority=Activator.CreateInstance(Field(session,"_authority").FieldType,true);
            Set(session,"_authority",authority);Set(coop,"<Authority>k__BackingField",authority);
            Set(session,"_anchorTransfers",Activator.CreateInstance(Field(session,"_anchorTransfers").FieldType));
            instance.SetValue(null,coop);
            try
            {
                void Install(uint revision,ushort[] slaved,uint epoch,bool routeChanged)
                {
                    var assign=Activator.CreateInstance(Get("Net.BubbleAssignMsg"));
                    Set(assign,"SimulatedBoatIndices",Array.Empty<ushort>());Set(assign,"SlavedBoatIndices",slaved);
                    Set(assign,"AnchorTransfers",slaved.Select(_=>revision).ToArray());Set(assign,"FencedBoatIndices",Array.Empty<ushort>());
                    Call(authority,"ApplyBubbleAssign",4u,epoch,2u,3u,Array.Empty<ushort>(),slaved,true);
                    Call(session,"InstallAnchorAssignment",assign,routeChanged);
                }
                Install(7,new[]{boat},5,true);MakeReady();
                // The non-scoped grant is the whole roster revision, not this hull's local writer.
                Install(8,new[]{boat,neighbour},5,false);
                Assert(Ready(),"another hull joining must not clear applied remote pose of a retained hull, including a suspended pier preview");
                Install(9,new[]{boat},5,false);
                Assert(Ready(),"another hull leaving must not clear the retained hull pose");
                Install(10,new[]{boat},6,true);
                Assert(!Ready(),"real route replacement invalidates the hull's pose readiness");
                MakeReady();Set(session,"<SupportsScopedAuthorityV1>k__BackingField",true);
                Install(11,new[]{boat},6,false);
                Assert(!Ready(),"actual scoped writer transfer still resets hull pose readiness");
            }
            finally { instance.SetValue(null,previous); }
        });
    }

    private static void VerifyAnchorDropRetry()
    {
        var clock=AnchorStateGate.Clock; long now=1000;
        AnchorStateGate.Clock=()=>now;
        try
        {
            var gate=new AnchorStateGate();
            Assert(gate.Receive(8,0,0,3),"initial owner state");
            gate.Begin(42);
            Assert(!gate.Receive(7,3,42,3) && gate.HasPending,
                "an obsolete revision must not close even a matching pending request");
            Assert(gate.Receive(9,3,42,3) && !gate.HasPending,"the actual reply closes it");
            gate.Begin(43);
            now+=AnchorStateGate.PendingTimeoutMs;
            Assert(gate.ConsumePendingExpiry() && !gate.ConsumePendingExpiry(),"one expiry rearms bounded resync");
            Assert(gate.Receive(10,0,0,3) && gate.NeedsDrop(false,true,3,3),"fresh authoritative own-holder baseline reveals the failed drop");
            Assert(!gate.NeedsDrop(false,true,3,4) && !gate.NeedsDrop(true,true,3,3) &&
                !gate.NeedsDrop(false,false,3,3),"no fabricated drop on another hand, actual hand or lost route");
            gate.Begin(44);
            Assert(!gate.NeedsDrop(false,true,3,3) && !gate.Receive(11,3,43,3),"retry waits only for its own receipt");
            Assert(gate.Receive(12,3,44,3),"fresh correlated release completes");
            Assert(AnchorStateGate.MayApplyRequest(3,3,false) && AnchorStateGate.MayApplyRequest(3,0,true) &&
                !AnchorStateGate.MayApplyRequest(3,0,false) && !AnchorStateGate.MayApplyRequest(3,4,false),
                "only a current hand can release; duplicate drops return current state without rethrow");
        }
        finally { AnchorStateGate.Clock=clock; }
    }

    private static void VerifyAnchorProductionEntry()
    {
        using (var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var types=plugin.MainModule.Types;
            MethodDefinition Find(string type,string method)=>types.Single(t=>t.Name==type).Methods.Single(m=>m.Name==method);
            string[] Calls(string type,string method)=>Find(type,method).Body.Instructions.Where(i=>i.Operand is MethodReference)
                .Select(i=>((MethodReference)i.Operand).Name).ToArray();
            var cap=Calls("AnchorSync","CaptureStateInto");var receive=Calls("AnchorSync","OnAnchorState");
            var playback=Calls("AnchorSync","ApplyRemote");var dispatch=Calls("CoopBehaviour","OnGameMessage");
            int check=Array.IndexOf(dispatch,"IsCurrentAnchorWriter"), def=Array.IndexOf(dispatch,"Defer"),
                generation=Array.IndexOf(dispatch,"IsCurrentAnchorRoute");
            var qualify=Calls("AnchorSync","QualifyFreeState");
            var requests=Calls("AnchorSync","OnAnchorRequest");
            Assert(requests.Contains("MayApplyRequest"),"duplicate drop is guarded before simulator mutates the body");
            Assert(cap.Contains("QualifyFreeState") && requests.Contains("QualifyFreeState") &&
                qualify.Contains("OutsideCable") && qualify.Contains("TryComputeHawseWorldPos") &&
                !receive.Contains("TryComputeHawseWorldPos"),"one simulator-side cable guard covers snapshots AND drop ACKs, not delayed rendered hulls");
            Assert(new[]{"HasAppliedRemotePose","TryGetRenderTick","Select","ApplyAt","PreviewAt","ApplyCarriedPose"}.All(playback.Contains),
                "free display consumes the qualified boat clock; a hand still uses the avatar path");
            Assert(check>=0 && def>check && generation>def && Array.IndexOf(dispatch,"OnAnchorState")>generation,
                "original writer checked before defer, then current generation before application (including replay)");
        }
    }

    private static void VerifyDeferredAnchorRequests()
    {
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags members=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
            const BindingFlags stat=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
            Type Get(string name)=>assembly.GetType("SailwindCoop."+name,true);
            object Stub(Type type)=>System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
            FieldInfo Field(object o,string name)=>o.GetType().GetField(name,members);
            void Set(object o,string name,object value)=>Field(o,name).SetValue(o,value);
            object Call(object o,string name,params object[] args)=>o.GetType().GetMethods(members)
                .Single(x=>x.Name==name && x.GetParameters().Length==args.Length).Invoke(o,args);
            var auth=Activator.CreateInstance(Get("Sync.CoopSessionContext"));
            var session=Stub(Get("Runtime.DedicatedClientSession"));
            Set(session,"_authority",auth);
            Set(session,"_anchorTransfers",Activator.CreateInstance(Field(session,"_anchorTransfers").FieldType));
            Set(session,"_joinAttempt",Activator.CreateInstance(Field(session,"_joinAttempt").FieldType,members,null,
                new object[]{new Func<double>(()=>0d)},null));
            Call(Field(session,"_joinAttempt").GetValue(session),"Begin");
            Set(session,"<State>k__BackingField",Enum.Parse(Get("Runtime.DedicatedClientState"),"Playing"));
            var bubbles=Activator.CreateInstance(Get("Sync.BubbleClientController"),new[]{auth,null});
            Set(session,"<Bubbles>k__BackingField",bubbles);
            var known=Field(bubbles,"_currentMembers").GetValue(bubbles);
            var coopType=Get("Runtime.CoopBehaviour");
            var coop=Stub(coopType);
            Set(coop,"<Dedicated>k__BackingField",session);
            Set(coop,"<Authority>k__BackingField",auth);
            var coopInstance=coopType.GetField("<Instance>k__BackingField",stat);
            var priorCoop=coopInstance.GetValue(null);
            coopInstance.SetValue(null,coop);
            var yardType=Get("Sync.ShipyardSync");
            var yardInstance=yardType.GetProperty("Instance",stat);
            var priorYard=yardInstance.GetValue(null);
            var bookType=Get("Net.BoatGenerationBook");
            var book=bookType.GetField("Session",stat).GetValue(null);
            try
            {
                const ushort boat=601;
                const uint actor=3,other=4;
                var yard=Activator.CreateInstance(yardType);
                var hull=Activator.CreateInstance(yardType.GetNestedType("Hull",BindingFlags.NonPublic),true);
                Set(hull,"Id",boat);Set(hull,"Editing",true);
                ((System.Collections.IDictionary)Field(yard,"_hulls").GetValue(yard)).Add(boat,hull);
                Set(coop,"<Shipyard>k__BackingField",yard);
                var queue=Field(yard,"_waiting").GetValue(yard);
                var anchor=Get("Net.AnchorRequestMsg");
                var kind=Enum.Parse(Get("Net.MsgType"),"AnchorRequest");
                void Assign(uint epoch,uint transfer)
                {
                    Call(auth,"ApplyBubbleAssign",11u,epoch,2u,2u,new[]{boat},Array.Empty<ushort>(),true);
                    var assign=Activator.CreateInstance(Get("Net.BubbleAssignMsg"));
                    Set(assign,"SimulatedBoatIndices",new[]{boat});Set(assign,"SlavedBoatIndices",Array.Empty<ushort>());
                    Set(assign,"AnchorTransfers",new[]{transfer});Set(assign,"FencedBoatIndices",Array.Empty<ushort>());
                    Call(session,"InstallAnchorAssignment",assign,false);
                }
                void Enqueue(uint sender,uint request,bool held=true)
                {
                    // The Windows smoke runner cannot invoke Unity Time.frameCount. Use the same
                    // production Defer queue via its future-layout barrier, then install the layout
                    // while the preview is still open; TakeReady supplies the scene-free thaw.
                    Call(book,"Set",boat,0u);
                    Set(bubbles,"<CurrentEnvelopeSenderNetId>k__BackingField",sender);
                    var message=Activator.CreateInstance(anchor);
                    Set(message,"BoatIndex",boat);Set(message,"Generation",1u);
                    Set(message,"Held",held);Set(message,"RequestId",request);
                    Assert((bool)Call(yard,"Defer",kind,message,null),"preview must defer this command");
                }
                System.Collections.IList Ready()
                {
                    Call(book,"Set",boat,1u);
                    return (System.Collections.IList)Call(queue,"TakeReady",book,new Func<ushort,bool>(_=>false));
                }
                int Count()=> (int)queue.GetType().GetProperty("Count").GetValue(queue);
                Call(known,"Add",actor);Call(known,"Add",other);Assign(5u,7u);
                Enqueue(actor,1);Enqueue(other,2);
                Assert(Count()==2,"both original hand requests have arrived");
                Call(book,"Set",boat,1u);
                Assert(((System.Collections.IList)Call(queue,"TakeReady",book,new Func<ushort,bool>(_=>true))).Count==0 && Count()==2,
                    "both commands remain suspended after layout arrival");
                Call(known,"Remove",actor);
                var forget=yardType.GetMethod("ForgetDeferredAnchorRequests",members);
                forget?.Invoke(yard,new object[]{actor});
                Call(known,"Add",actor); // rejoining a still-open preview cannot revive the old hand.
                Set(hull,"Editing",false);
                var ready=Ready();
                Assert(ready.Count==1 && (uint)Field(ready[0],"EnvelopeSenderNetId").GetValue(ready[0])==other,
                    "same-generation cancel must keep only the current crew's command");
                bool Current(object packet)=>(bool)Call(yard,"IsCurrentDeferredAnchorRequest",packet);
                Assert(Current(ready[0]),"another current member's command still passes");
                Set(hull,"Editing",true);Enqueue(other,3,false);
                Call(known,"Remove",other);
                Assert(!Current(Ready()[0]),"even without callback delivery a departed sender fails revalidation");
                Call(known,"Add",other);Enqueue(other,4,false);Assign(6u,7u);
                Assert(!Current(Ready()[0]),"an epoch turnover invalidates the old route");
                Enqueue(other,5,false);Assign(6u,8u);
                Assert(!Current(Ready()[0]),"same epoch but different writer grant invalidates the old route");
                Enqueue(other,6,false);
                Assert(Current(Ready()[0]),"a fresh current release still uses the normal request path");
                Enqueue(actor,12);
                var control=Activator.CreateInstance(Get("Net.WheelLockRequestMsg"));
                Set(control,"BoatIndex",boat);Set(control,"Generation",1u);
                Assert((bool)Call(yard,"Defer",Enum.Parse(Get("Net.MsgType"),"WheelLockRequest"),control,null),
                    "unrelated layout request also waits");
                forget.Invoke(yard,new object[]{actor});
                var otherPackets=Ready();
                Assert(otherPackets.Count==1 && Field(otherPackets[0],"Message").GetValue(otherPackets[0])==control && Current(otherPackets[0]),
                    "the targeted departure purge does not modify existing non-anchor replay");

                Set(session,"<SupportsScopedAuthorityV1>k__BackingField",true);
                Call(auth,"ConfigureScopedLeases",true,null);
                Enqueue(actor,7);
                Assert(!Current(Ready()[0]),"a pending scoped lease cannot admit deferred physical commands");
                var leaseType=Get("Sync.LocalScopedVesselLease");
                var vessel=Guid.NewGuid();
                void Grant(uint transfer,uint gen)
                {
                    var lease=Activator.CreateInstance(leaseType,members,null,
                        new object[]{vessel,boat,gen,11u,6u,transfer},null);
                    Call(auth,"RecordActivatedScopedLease",lease);
                }
                Grant(9u,1u);Enqueue(actor,8);
                Assert(!Current(Ready()[0]),"a lease for a different cut cannot inherit the queued request");
                Grant(8u,2u);Enqueue(actor,9);
                Assert(!Current(Ready()[0]),"a lease for a different hull generation cannot inherit the queued request");
                Grant(8u,1u);Enqueue(actor,10);
                Assert(Current(Ready()[0]),"the original exact scoped grant admits the current member's command");
                Enqueue(actor,11);
                Set(Field(session,"_joinAttempt").GetValue(session),"<Ticket>k__BackingField",2L);
                Assert(!Current(Ready()[0]),"a retained queue cannot cross a new join attempt");
            }
            finally
            {
                yardInstance.SetValue(null,priorYard);
                coopInstance.SetValue(null,priorCoop);
            }
        });
        using(var plugin=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var yard=plugin.MainModule.Types.Single(t=>t.Name=="ShipyardSync");
            var coop=plugin.MainModule.Types.Single(t=>t.Name=="CoopBehaviour");
            bool Calls(MethodDefinition method,string name)=>method.HasBody && method.Body.Instructions.Any(i=>i.Operand is MethodReference called && called.Name==name);
            IEnumerable<MethodDefinition> Methods(TypeDefinition t)=>t.Methods.Concat(t.NestedTypes.SelectMany(Methods));
            Assert(Calls(yard.Methods.Single(m=>m.Name=="Defer"),"TryCaptureDeferredAnchorRequest") &&
                Calls(yard.Methods.Single(m=>m.Name=="Tick"),"IsCurrentDeferredAnchorRequest") &&
                Methods(coop).Any(m=>Calls(m,"ForgetDeferredAnchorRequests") && Calls(m,"ClearRemoteActor")),
                "the production queue captures, validates and removes the original request, rather than only testing a helper");
            Assert(Calls(coop.Methods.Single(m=>m.Name=="OnGameMessage"),"HasMember"),
                "immediate old anchor requests also require their original actor to be current");
        }
    }

    private static void VerifyFreeAnchorPlayback()
    {
        var cursor=new FreeAnchorPlayback();
        double Pick(bool fresh,double hull,double fallback,out bool prune) =>
            cursor.Select(fresh,hull,fallback,out prune);
        Assert(Pick(false,0,1200,out bool commit)==1200 && !commit,"fallback previews without discard");
        Assert(Pick(true,730,1250,out commit)==1200 && !commit,"lower adaptive clock must neither rewind nor prune");
        Assert(Pick(true,1234.5,1600,out commit)==1234.5 && commit,"follow the precise hull render tick, not fixed 100 ms delay");
        Assert(Pick(false,0,1201,out commit)==1234.5 && !commit,"brief clock loss cannot rewind");
        bool Outside(float separation,float paid,float max) => FreeAnchorPlayback.OutsideCable(separation*separation,paid,max);
        Assert(!Outside(35f,.7f,50f) && Outside(90f,.7f,50f) && Outside(3f,0f,50f),"legal tow vs impossible or stowed anchor");
    }

    private static void VerifyVirtualCrewAnchorChain(string crew)
    {
        WithRuntimeAssembly(plugin =>
        {
            var game = Assembly.LoadFrom(GameAssemblyPath());
            var vendor = Assembly.LoadFrom(crew).GetType("SailwindVirtualCrew.LetShipsUnderOrdersLieAtAnchor", true);
            const BindingFlags members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var anchor = game.GetType("Anchor", true);
            var native = anchor.GetMethod("ExtraFixedUpdate", members);
            var yard = game.GetType("GameState", true).GetField("currentShipyard", members);
            var reset = anchor.GetMethod("ResetAnchor", members);
            var patches = plugin.GetType("SailwindCoop.Sync.AnchorPatches", true);
            var allow = patches.GetMethod("PreShipyardReset", members);
            var gate = patches.GetMethod("GuardShipyardResetBranch", members);
            var heldBy = vendor.GetMethod("HeldBy", members);
            var transpiler = vendor.GetMethod("Transpiler", members);
            List<C> Original() => HarmonyLib.PatchProcessor.GetOriginalInstructions(native).ToList();
            List<C> Crew(IEnumerable<C> code) => ((IEnumerable<C>)transpiler.Invoke(null, new object[]{code})).ToList();
            List<C> Coop(IEnumerable<C> code) => ((IEnumerable<C>)gate.Invoke(null, new object[]{code})).ToList();
            var raw = Original();
            int start = raw.FindIndex(i=>Equals(i.operand, AnchorShipyardBranch.ResetLog));
            var log = (MethodInfo)raw[start+1].operand;
            Assert(start>=11 && Equals(raw[start-11].operand, yard), "installed native anchor branch");
            var withCrew = Crew(raw);
            int index = withCrew.FindIndex(i=>Equals(i.operand, AnchorShipyardBranch.ResetLog));
            Assert(withCrew.Count == raw.Count+2 && index == start+2 &&
                Equals(withCrew[index-13].operand,yard) && withCrew[index-12].opcode==R.OpCodes.Ldarg_0 &&
                withCrew[index-11].opcode==R.OpCodes.Call && Equals(withCrew[index-11].operand,heldBy),
                "real vendor inserts exactly its current-shipyard filter pair");
            void Verify(List<C> chain, List<C> input)
            {
                int guard=chain.FindIndex(i=>Equals(i.operand,allow));
                int nativeLog=chain.FindIndex(i=>Equals(i.operand,AnchorShipyardBranch.ResetLog));
                Assert(chain.Count==input.Count+3 && guard==nativeLog-2 && Equals(chain[guard+1].operand,chain[guard-2].operand) &&
                    chain.Where((i,n)=>n<guard-1 || n>guard+1).SequenceEqual(input) &&
                    chain.Count(i=>Equals(i.operand,heldBy))==1 && chain.Count(i=>Equals(i.operand,reset))==1,
                    "only the new conditional guard changes the vendor-and-native chain");
            }
            var crewFirst = AnchorShipyardBranch.AddGate(withCrew,yard,log,reset,allow);
            Verify(crewFirst,withCrew);
            Verify(Coop(withCrew), withCrew); // shipped plugin's actual Harmony wrapper
            // Prove the same result with Coop's transform scheduled before Virtual Crew.
            var coopFirst = Crew(Coop(raw));
            int coopGuard=coopFirst.FindIndex(i=>Equals(i.operand,allow));
            int crewGuard=crewFirst.FindIndex(i=>Equals(i.operand,allow));
            Assert(coopGuard==crewGuard && coopFirst.Select(i=>i.opcode).SequenceEqual(crewFirst.Select(i=>i.opcode)) &&
                coopFirst.Where(i=>i.operand is MemberInfo).Select(i=>i.operand)
                    .SequenceEqual(crewFirst.Where(i=>i.operand is MemberInfo).Select(i=>i.operand)),
                "supplier and Coop transforms commute without dropping either qualified guard");
            var unknown=withCrew.ToArray();
            unknown[index-11]=new C(R.OpCodes.Call,allow);
            try{ AnchorShipyardBranch.AddGate(unknown,yard,log,reset,allow); }
            catch(InvalidOperationException){ return; }
            throw new InvalidOperationException("unrecognized foreign yard filter accepted");
        });
    }

    private static void VerifyAnchorShipyardPolicy()
    {
        var run = AnchorShipyardResetDecision.RunNative;
        var skip = AnchorShipyardResetDecision.Ignore;
        var unknown = AnchorShipyardResetDecision.UnresolvedHull;
        void Expect(string context, AnchorShipyardResetDecision expected, bool coop, bool yard, bool pier,
            bool? sameBody, bool simulates, bool held = false)
            => Assert(AnchorShipyardPolicy.Decide(coop, yard, pier, sameBody, simulates, held) == expected, context);

        Expect("solo stays vanilla", run, false, true, true, false, false, true);
        Expect("no active yard stays vanilla", run, true, false, false, null, false);
        Expect("ordinary yard, same hull, owner", run, true, true, false, true, true);
        Expect("ordinary yard, same hull, replica", skip, true, true, false, true, false);
        Expect("ordinary yard, other hull, owner", skip, true, true, false, false, true);
        Expect("ordinary yard, other hull, replica", skip, true, true, false, false, false);
        Expect("pier, same hull, owner", skip, true, true, true, true, true);
        Expect("pier, same hull, replica", skip, true, true, true, true, false);
        Expect("pier, other hull, owner", skip, true, true, true, false, true);
        Expect("pier, other hull, replica", skip, true, true, true, false, false);
        Expect("held or attached, ordinary yard, owner", skip, true, true, false, true, true, true);
        Expect("unresolved hull at pier", unknown, true, true, true, null, true);
        Expect("unresolved hull at ordinary yard", unknown, true, true, false, null, true);
    }

    private sealed class AnchorBranchFixture
    {
        internal static bool Yard;
        internal static int ResetLogs, OtherLogs;
        internal bool Allowed;
        internal float Limit = 1;
        internal int Gates, Resets, Physics;
        internal static bool IsPresent(bool value) => value;
        internal static void Log(object value)
        {
            if (Equals(value, AnchorShipyardBranch.ResetLog)) ResetLogs++;
            else OtherLogs++;
        }
        internal static bool Allow(AnchorBranchFixture anchor)
        {
            anchor.Gates++;
            return anchor.Allowed;
        }
        internal float ReadLimit() => Limit;
        internal static float ReadLimitAgain(ref float value) => value;
        internal void Reset() => Resets++;
        internal void ContinuePhysics() => Physics++;
    }

    private static void VerifyAnchorShipyardBranch()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
        var fixture = typeof(AnchorBranchFixture);
        MethodInfo Method(string name) => fixture.GetMethod(name, members);
        var yard = fixture.GetField(nameof(AnchorBranchFixture.Yard), members);
        var log = Method(nameof(AnchorBranchFixture.Log));
        var reset = Method(nameof(AnchorBranchFixture.Reset));
        var allow = Method(nameof(AnchorBranchFixture.Allow));
        var run = new R.DynamicMethod("AnchorBranchRun", typeof(void), new[] { fixture }, typeof(Program), true);
        var emitter = run.GetILGenerator();
        var continuation = emitter.DefineLabel();
        var noYardContinuation = emitter.DefineLabel();
        var local = emitter.DeclareLocal(typeof(float));
        var branch = new[]
        {
            new C(R.OpCodes.Ldsfld, yard),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.IsPresent))),
            new C(R.OpCodes.Brfalse_S, noYardContinuation),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Ldfld, fixture.GetField(nameof(AnchorBranchFixture.Limit), members)),
            new C(R.OpCodes.Callvirt, Method(nameof(AnchorBranchFixture.ReadLimit))),
            new C(R.OpCodes.Stloc_0),
            new C(R.OpCodes.Ldloca_S, local),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.ReadLimitAgain))),
            new C(R.OpCodes.Ldc_R4, 0.01f),
            new C(R.OpCodes.Ble_Un_S, continuation),
            new C(R.OpCodes.Ldstr, AnchorShipyardBranch.ResetLog),
            new C(R.OpCodes.Call, log),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Call, reset),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.ContinuePhysics))),
            new C(R.OpCodes.Ldstr, "unrelated physics diagnostic"),
            new C(R.OpCodes.Call, log),
            new C(R.OpCodes.Ret)
        };
        // HarmonyX's Prepare allocates labels per branch even for the same Cecil target.
        branch[15].labels.Add(continuation);
        branch[15].labels.Add(noYardContinuation);
        var changed = AnchorShipyardBranch.AddGate(branch, yard, log, reset, allow);
        Assert(changed.Count == branch.Length + 3 &&
               changed.Where((instruction, index) => index < 11 || index > 13).SequenceEqual(branch),
            "exactly one branch is inserted; every native instruction and label is preserved");
        foreach (var instruction in changed)
        {
            foreach (var label in instruction.labels) emitter.MarkLabel(label);
            var code = instruction.opcode;
            switch (instruction.operand)
            {
                case FieldInfo field: emitter.Emit(code, field); break;
                case MethodInfo method: emitter.Emit(code, method); break;
                case string label: emitter.Emit(code, label); break;
                case float length: emitter.Emit(code, length); break;
                case R.Label label: emitter.Emit(code, label); break;
                case R.LocalBuilder slot: emitter.Emit(code, slot); break;
                case null: emitter.Emit(code); break;
                default: throw new InvalidOperationException("Unexpected fixture operand.");
            }
        }

        var fixedUpdate = (Action<AnchorBranchFixture>)run.CreateDelegate(typeof(Action<AnchorBranchFixture>));
        AnchorBranchFixture.ResetLogs = AnchorBranchFixture.OtherLogs = 0;
        var anchor = new AnchorBranchFixture();
        AnchorBranchFixture.Yard = true;
        for (int i = 0; i < 10; i++) fixedUpdate(anchor);
        Assert(anchor.Resets == 0 && AnchorBranchFixture.ResetLogs == 0 && anchor.Gates == 10 &&
               anchor.Physics == 10 && AnchorBranchFixture.OtherLogs == 10, "a foreign deployed anchor remains silent without skipping physics");
        anchor.Allowed = true;
        fixedUpdate(anchor);
        Assert(anchor.Resets == 1 && AnchorBranchFixture.ResetLogs == 1 && anchor.Gates == 11 &&
               anchor.Physics == 11 && AnchorBranchFixture.OtherLogs == 11, "permitted reset keeps the native log and physics");
        anchor.Limit = 0;
        fixedUpdate(anchor);
        AnchorBranchFixture.Yard = false;
        anchor.Limit = 1;
        fixedUpdate(anchor);
        Assert(anchor.Resets == 1 && AnchorBranchFixture.ResetLogs == 1 && anchor.Gates == 11 &&
               anchor.Physics == 13 && AnchorBranchFixture.OtherLogs == 13, "no yard or no rope skips the gate and keeps the rest of the step");

        void ExpectRejected(C[] unknown)
        {
            try { AnchorShipyardBranch.AddGate(unknown, yard, log, reset, allow); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Changed native instructions must not be partially patched.");
        }
        ExpectRejected(branch.Take(13).Concat(new[] { new C(R.OpCodes.Nop) }).Concat(branch.Skip(13)).ToArray());
        var wrongTarget = (C[])branch.Clone();
        wrongTarget[10] = new C(R.OpCodes.Ble_Un_S, emitter.DefineLabel());
        ExpectRejected(wrongTarget);
        var wrongYardTarget = (C[])branch.Clone();
        wrongYardTarget[2] = new C(R.OpCodes.Brfalse_S, emitter.DefineLabel());
        ExpectRejected(wrongYardTarget);
        var extraReset = branch.Concat(new[] { new C(R.OpCodes.Call, reset) }).ToArray();
        ExpectRejected(extraReset);
    }

    private static void VerifyClonedAnchorSupport()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var builder = plugin.MainModule.Types.Single(t => t.Name == "DynamicBoatCloneManager");
            var support = builder.Methods.Single(m => m.Name == "CreateClonedAnchorSupport");
            var prepare = builder.Methods.Single(m => m.Name == "PrepareClonedAnchor");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == name);

            Assert(new[] { "get_activeInHierarchy", "get_childCount", "get_name", "GetComponents", "DestroyImmediate",
                           "SetParent", "set_localPosition", "set_localRotation", "set_localScale" }
                       .All(name => Calls(support, name)) &&
                   !Calls(support, "AddComponent") && !Calls(support, "ResetSaveableFlags"),
                "only an empty copied support is pruned; the new support is an identity Transform, not a saveable");
            var setup = prepare.Body.Instructions.ToList();
            int bodyPoint = NativeAnchorCallIndex(setup, "get_connectedAnchor");
            int parent = NativeAnchorCallIndex(setup, "SetParent");
            int point = NativeAnchorCallIndex(setup, "set_localPosition");
            int connect = NativeAnchorCallIndex(setup, "set_connectedBody");
            Assert(Calls(prepare, "get_activeInHierarchy") && parent >= 0 && parent < connect &&
                   connect < bodyPoint && bodyPoint < point && Calls(prepare, "ResetSaveableFlags"),
                "anchor comes from an inactive clone; bind the new body before reading its possibly automatic anchor point");

            foreach (string name in new[] { "CloneFromPrototype", "CloneTemplateCore" })
            {
                var method = builder.Methods.Single(m => m.Name == name);
                var il = method.Body.Instructions.ToList();
                int make = NativeAnchorCallIndex(il, "CreateClonedAnchorSupport");
                int bind = NativeAnchorCallIndex(il, "PrepareClonedAnchor");
                int register = NativeAnchorCallIndex(il, "RegisterHorizonInSwitcher");
                int awake = il.FindLastIndex(register, i => i.Operand is MethodReference c && c.Name == "SetActive");
                int catchStart = method.Body.ExceptionHandlers.Where(h => h.HandlerType == ExceptionHandlerType.Catch)
                    .Max(h => il.IndexOf(h.HandlerStart));
                Assert(make >= 0 && make < bind && bind < awake && awake < register && register < catchStart,
                    name + " prepares and attaches before the hull becomes active");
                Assert(il.Take(catchStart).All(i => !(i.Operand is MethodReference c) || c.Name != "Destroy"),
                    name + " never schedules retained support removal on success; hull/anchor failure cleanup remains");
                Assert(il.Skip(catchStart).Count(i => i.Operand is MethodReference c && c.Name == "Destroy") >= 3,
                    name + " retains cleanup of the possibly detached anchor, any walk mesh, and hull/support");
            }
            var destroyClone = builder.Methods.Single(m => m.Name == "DestroyCloneEntry");
            Assert(destroyClone.Body.Instructions.Count(i => i.Operand is MethodReference c && c.Name == "Destroy") >= 3,
                "normal clone removal retains explicit anchor/walk/root destruction paths");

            var patches = plugin.MainModule.Types.Single(t => t.Name == "AnchorPatches");
            var guard = patches.Methods.Single(m => m.Name == "PreShipyardReset");
            Assert(new[] { "GetCurrentBoat", "get_connectedBody", "get_PierEditor", "SimulatesBoat", "IsCarried", "IsAttached", "Decide" }
                       .All(name => Calls(guard, name)) &&
                   guard.Body.Instructions.All(i => !(i.Operand is FieldReference f && f.Name == "currentShipyard") ||
                       (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda)),
                "guard observes the native yard, attached body, and authority without modifying global simulation state");
            Assert(Calls(patches.Methods.Single(m => m.Name == "PrePhysics"), "SuppressPhysics") &&
                   Calls(patches.Methods.Single(m => m.Name == "GuardShipyardResetBranch"), "AddGate") &&
                   Calls(patches.Methods.Single(m => m.Name == "PostAwake"), "PinHawseConnectedAnchor") &&
                   Calls(patches.Methods.Single(m => m.Name == "PreRopeEnable"), "PinHawseConnectedAnchor"),
                "the exact branch matcher is used; PostAwake and PreRopeEnable pin the hawse connectedAnchor; existing remote/carried physics remains separate");
            var anchorSync = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
            var pinHawse = anchorSync.Methods.Single(m => m.Name == "PinHawseConnectedAnchor");
            Assert(Calls(pinHawse, "set_autoConfigureConnectedAnchor") && Calls(pinHawse, "set_connectedAnchor"),
                "PinHawseConnectedAnchor disables autoConfigureConnectedAnchor and writes back connectedAnchor");
            var boatSync = plugin.MainModule.Types.Single(t => t.Name == "BoatSync");
            Assert(Calls(boatSync.Methods.Single(m => m.Name == "SnapDetachedAnchorIfStretched"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "ApplyVesselPoseAndAnchor"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "EnsurePrototypeCaptured"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "CloneTemplateCore"), "PinHawseConnectedAnchor"),
                "prototype capture, template clone, pose reset, and stretch snap pin connectedAnchor before reading it");
        }
    }

    private static int NativeAnchorCallIndex(List<Instruction> il, string name)
        => il.FindIndex(i => i.Operand is MethodReference call && call.Name == name);

    private static void VerifyNativeAnchorSnapshot(string[] args)
    {
        string selected = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_COMPAT_GAME");
        string path = string.IsNullOrEmpty(selected) || !args.Contains("--anchor-compat-only")
            ? GameAssemblyPath() : selected;
        using (var pack = AssemblyDefinition.ReadAssembly(path))
        {
            var anchor = pack.MainModule.GetType("Anchor");
            var wake = anchor.Methods.Single(m => m.Name == "Awake");
            var fixedStep = anchor.Methods.Single(m => m.Name == "ExtraFixedUpdate");
            Assert(wake.Body.Instructions.Count(i => i.Operand is MethodReference c && c.Name == "get_parent") >= 3,
                "native Anchor.Awake moves out of the three-level hull hierarchy");
            var declaredReset = anchor.Methods.Where(m => m.Name == "ResetAnchor").ToArray();
            if (args.Contains("--legacy-anchor")) Assert(declaredReset.Length == 0, "legacy snapshot unexpectedly declares the new private reset");
            if (args.Contains("--hotfix-anchor")) Assert(declaredReset.Length == 1, "hotfix snapshot is missing the new private reset");
            if (declaredReset.Length == 0)
            {
                Assert(!anchor.Fields.Any(f => f.Name == "initialParent" || f.Name == "initialBoatLocalPos"),
                    "only older anchors without the retained attachment omit the private reset");
                return;
            }

            var reset = declaredReset.Single();
            Assert(reset.IsPrivate && !reset.IsStatic && !reset.HasGenericParameters && reset.Parameters.Count == 0 &&
                   reset.ReturnType.FullName == "System.Void", "Anchor.ResetAnchor is an exact private parameterless void method");
            var callers = NativeAnchorTypes(pack.MainModule.Types).SelectMany(t => t.Methods)
                .Where(m => m.HasBody).SelectMany(m => m.Body.Instructions
                    .Where(i => i.Operand is MethodReference c && c.FullName == reset.FullName).Select(i => m)).ToArray();
            Assert(callers.Length == 1 && callers[0] == fixedStep &&
                   fixedStep.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentShipyard") &&
                   fixedStep.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == "set_connectedMassScale"),
                "the private reset is only invoked by the yard branch of ExtraFixedUpdate");
            var native = fixedStep.Body.Instructions.ToList();
            int start = native.FindIndex(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, AnchorShipyardBranch.ResetLog));
            Assert(start >= 11 && start + 4 < native.Count &&
                   native[start - 11].OpCode == OpCodes.Ldsfld &&
                   native[start - 11].Operand is FieldReference yard && yard.FullName == "Shipyard GameState::currentShipyard" &&
                   (native[start - 9].OpCode == OpCodes.Brfalse || native[start - 9].OpCode == OpCodes.Brfalse_S) &&
                   Equals(native[start - 9].Operand, native[start + 4]) &&
                   native[start - 2].OpCode == OpCodes.Ldc_R4 && Equals(native[start - 2].Operand, 0.01f) &&
                   (native[start - 1].OpCode == OpCodes.Ble_Un || native[start - 1].OpCode == OpCodes.Ble_Un_S) &&
                   Equals(native[start - 1].Operand, native[start + 4]) &&
                   native[start + 1].OpCode == OpCodes.Call && native[start + 1].Operand is MethodReference log &&
                   log.FullName == "System.Void UnityEngine.Debug::Log(System.Object)" &&
                   native[start + 2].OpCode == OpCodes.Ldarg_0 && native[start + 3].OpCode == OpCodes.Call &&
                   native[start + 3].Operand is MethodReference resetCall && resetCall.FullName == reset.FullName,
                "the installed native yard/log/reset branch and its continuation match the exact runtime matcher");
            var wakeIl = wake.Body.Instructions.ToList();
            int parentField = wakeIl.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "initialParent");
            int localField = wakeIl.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "initialBoatLocalPos");
            int reparent = NativeAnchorCallIndex(wakeIl, "set_parent");
            Assert(parentField >= 0 && localField >= 0 && parentField < reparent && localField < reparent &&
                   reset.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "initialParent") &&
                   reset.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "initialBoatLocalPos"),
                "reset uses exactly the Transform and local position captured before Awake detaches the anchor");
        }
    }

    private static IEnumerable<TypeDefinition> NativeAnchorTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition type in types)
        {
            yield return type;
            foreach (TypeDefinition nested in NativeAnchorTypes(type.NestedTypes))
                yield return nested;
        }
    }
}
