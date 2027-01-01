using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

internal static class Program
{
    private static int checkedCount,failed;
    private static void Check(bool ok,string text)
    {checkedCount++;if(!ok)failed++;Console.WriteLine((ok?"PASS ":"FAIL ")+text);}
    private static bool Calls(MethodDefinition m,string type,string method)=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.DeclaringType.Name==type && r.Name==method);
    private static MethodDefinition M(TypeDefinition t,string name)=>t.Methods.Single(x=>x.Name==name);
    public static int Main(string[] args)
    {
        if(args.Length<2){Console.WriteLine("usage: AdminBodyFlightSmoke <game Managed directory> <built plugin> [second edition]");return 2;}
        using(var o=AssemblyDefinition.ReadAssembly(Path.Combine(args[0],"Oculus.VR.dll")))
        {
            var c=o.MainModule.GetType("OVRPlayerController");
            Check(c!=null,"native locomotor type");var update=M(c,"UpdateController");
            Check(!update.IsStatic&&update.Parameters.Count==0&&update.ReturnType.MetadataType==MetadataType.Void,"exact client-only movement prefix");
            Check(Calls(update,"CharacterController","Move"),"hook owns the native capsule movement rather than camera projection");
            Check(M(c,"Stop").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="FallSpeed"),"native Stop resets accumulated descent");
            var scroll=M(o.MainModule.GetType("GameInput"),"GetScrollAxis");
            Check(scroll.IsStatic&&scroll.Parameters.Count==0&&scroll.ReturnType.MetadataType==MetadataType.Single,"native scroll axis hook signature");
        }
        Check(SailwindCoop.Runtime.AdminBodyRecoveryGate.NearbyFreeCollisionCorrection(20f*20f)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.NearbyFreeCollisionCorrection(241f*241f)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.NearbyFreeCollisionCorrection(float.PositiveInfinity),
            "exceptional collision restore cannot raw-jump to a distant last-clear pose");
        var shore=17;
        Check(SailwindCoop.Runtime.AdminBodyRecoveryGate.BothOnOriginalShore(shore,17,17)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.BothOnOriginalShore(shore,21,17)&&!SailwindCoop.Runtime.AdminBodyRecoveryGate.BothOnOriginalShore(shore,17,21)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.BothOnOriginalShore(shore,21,21),"walkCol or observer reparent, including both moving together, rejects captured shore");
        using(var game=AssemblyDefinition.ReadAssembly(Path.Combine(args[0],"Assembly-CSharp.dll")))
        {
            var climb=M(game.MainModule.GetType("PlayerClimb"),"Start").Body.Instructions;
            Check(climb.Any(i=>i.Operand is MethodReference r && r.Name=="set_detectCollisions" && r.DeclaringType.Name=="CharacterController" &&
                i.Previous.OpCode.Code==Mono.Cecil.Cil.Code.Ldc_I4_0),"real Sailwind initializes native controller incoming collisions=false");
            var climbType=game.MainModule.GetType("PlayerClimb");var climbMove=M(climbType,"Update");
            var swimType=game.MainModule.GetType("PlayerSwimming");var swimMove=M(swimType,"LateUpdate");
            Check(Calls(climbMove,"CharacterController","Move")&&Calls(climbMove,"Vector3","get_down")&&
                climbMove.Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="fallMomentum"),
                "native climb applies additional falling motion independently of OVR.UpdateController");
            Check(climbType.Fields.Any(f=>f.Name=="controller"&&f.FieldType.Name=="CharacterController")&&
                swimType.Fields.Any(f=>f.Name=="charController"&&f.FieldType.Name=="CharacterController")&&Calls(swimMove,"CharacterController","Move"),
                "native swim motion has a separate exact local controller binding");
            var embark=game.MainModule.GetType("PlayerEmbarkerNew");
            Check(new[]{"ObserverTriggerEnter","OnTriggerEnter"}.All(n=>M(embark,n).Parameters.Single().ParameterType.FullName=="UnityEngine.Collider")&&
                embark.Fields.Any(f=>f.Name=="embarked"&&f.FieldType.MetadataType==MetadataType.Boolean)&&embark.Fields.Any(f=>f.Name=="currentBoat"&&!f.FieldType.IsValueType),
                "native own embark triggers and pre-GameState staged boat fields verified");
            Check(!M(embark,"PlayerDisembark").Body.Instructions.Any(i=>i.OpCode.Code==Mono.Cecil.Cil.Code.Stfld&&
                i.Operand is FieldReference f&&f.Name=="currentBoat")&&
                M(embark,"LateUpdate").Body.Instructions.Any(i=>i.Operand is MethodReference r&&r.Name=="SyncToWalkCol"),
                "native disembark can retain an old EmbarkBoat shadow frame");
            var nativeItem=game.MainModule.GetType("ShipItem");var nativeProxy=game.MainModule.GetType("ItemRigidbody");
            Check(Calls(M(nativeItem,"EnterBoat"),"ItemRigidbody","EnterBoat")&&
                M(nativeItem,"EnterBoat").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="currentActualBoat")&&
                M(nativeProxy,"EnterBoat").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="currentWalkCol")&&
                M(nativeItem,"ExtraFixedUpdate").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="attached")&&
                M(nativeProxy,"FixedUpdate").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="attached")&&
                Calls(M(nativeProxy,"FixedUpdate"),"Rigidbody","set_isKinematic"),
                "native attached item retains boat parent, exact walk proxy and kinematic physics rather than loose dynamic body");
        }
        foreach(bool oldFlag in new[]{false,true})
        {
            var collision = new SailwindCoop.Runtime.AdminBodyCollisionLease();
            Check(!collision.Begin(false,oldFlag)&&!collision.TryRestore(out _),"solid Move preserves native incoming collision policy "+oldFlag);
            Check(collision.Begin(true,oldFlag)&&collision.TryRestore(out var restored)&&restored==oldFlag&&
                !collision.TryRestore(out _),"noclip restores exact captured incoming collision policy "+oldFlag);
        }
        object residualBoat=new object();
        Check(SailwindCoop.Runtime.AdminBodyRecoveryGate.PassiveShoreFrame(residualBoat,residualBoat,false,false,0)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.PassiveShoreFrame(residualBoat,new object(),false,false,0)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.PassiveShoreFrame(residualBoat,residualBoat,true,false,0)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.PassiveShoreFrame(residualBoat,residualBoat,false,true,0)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.PassiveShoreFrame(residualBoat,residualBoat,false,false,1),
            "unchanged residual shadow allowed only with unembarked, no small trigger and settled native transition");
        int bodyLease=23,otherBody=24;
        Check(SailwindCoop.Runtime.AdminBodyRecoveryGate.NativeMoverOwned(true,bodyLease,bodyLease)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.NativeMoverOwned(false,bodyLease,bodyLease)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.NativeMoverOwned(true,bodyLease,otherBody)&&
            !SailwindCoop.Runtime.AdminBodyRecoveryGate.NativeMoverOwned(true,0,0),"only exact leased avatar suppresses native secondary movement");
        var ackGate=new SailwindCoop.Runtime.AdminBodyRecoveryGate();
        Check(!ackGate.RequiresReleaseAck,"no attempted Apply needs no release receipt");
        foreach(string outcome in new[]{"Unknown","Pending","Partial","Failed","Denied","Conflict","lost reply","send threw after queuing"})
        {
            ackGate.Reset();ackGate.ApplyAttempted();
            Check(ackGate.RequiresReleaseAck,outcome+" cannot prove the server did not commit flight");
            ackGate.AcceptReleaseAck();
            Check(!ackGate.RequiresReleaseAck,"exact release acknowledgment after "+outcome);
        }
        foreach(string edge in new[]{"Home","revoke","disconnect","scene teardown"})
        {
            var g=new SailwindCoop.Runtime.AdminBodyRecoveryGate();int holds=0,exits=0;bool oldGone=false;
            bool Step(bool ground,bool request)=>g.CanRelease(false,oldGone,()=>ground,()=>holds++,request,()=>{exits++;Check(!g.CanRelease(false,false,()=>false,()=>holds++,true,()=>exits++),"nested teardown keeps fence");});
            Check(!Step(false,false)&&holds==1&&exits==0,edge+": blocked departure and backup offsets hold native locomotion");
            Check(!Step(false,true)&&!Step(false,true)&&exits==1,edge+": one title request is not proof of release");
            oldGone=true;Check(Step(false,true),edge+": release only after old scene is actually unloaded");
            g.Reset();oldGone=false;Check(Step(true,false),edge+": verified clear landing can release without a disconnect");
        }
        foreach(string file in args.Skip(1))
        using(var a=AssemblyDefinition.ReadAssembly(file))
        {
            var types=a.MainModule.Types;var body=types.Single(t=>t.Name=="AdminBodyController");var anchor=types.Single(t=>t.Name=="AdminBodyShoreAnchor");
            var coop=types.Single(t=>t.Name=="CoopBehaviour");var ps=types.Single(t=>t.Name=="PlayerSync");var ui=types.Single(t=>t.Name=="GameMenuUI");
            var deck=types.Single(t=>t.Name=="BoatTeleport");
            var deckSurface=M(deck,"TryAdminDeckFloorWitness");var envelope=M(deck,"IsNativeHullPhysicsEnvelope");
            Check(deckSurface.Body.Instructions.Count(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="Physics"&&r.Name=="OverlapCapsuleNonAlloc")==2&&
                deckSurface.Body.Instructions.Count(i=>i.Operand is MethodReference r&&r.Name=="IsNativeHullPhysicsEnvelope")==1&&
                Calls(deckSurface,"PlayerEmbarkGuard","ProvesAdminDeckPoint"),
                "both real hull and walk-copy capsule preserved; physical root exemption only once, exact native embark proof");
            Check(Calls(envelope,"Transform","get_parent")&&Calls(envelope,"Collider","get_attachedRigidbody")&&
                Calls(envelope,"Physics","GetIgnoreLayerCollision")&&Calls(envelope,"LayerMask","NameToLayer")&&
                Calls(envelope,"Component","CompareTag")&&envelope.Body.Instructions.Any(i=>i.Operand is TypeReference r&&r.Name=="CapsuleCollider")&&
                Calls(envelope,"AdminDeckGeometryPolicy","NativePhysicsEnvelope"),
                "actual direct parent BoatCapsule/Rigidbody/tag/ignored layer only; no child or broad layer exclusion");
            var fallback=M(deck,"NativeAdminDeckSupport");
            Check(fallback.Body.Instructions.Count(i=>i.Operand is MethodReference r&&r.Name=="TryAdminDeckFloorWitness")==2&&
                Calls(fallback,"AdminDeckGeometryPolicy","NativeSupportedDeck")&&Calls(fallback,"Vector3","Dot"),
                "unavailable wave fallback independently validates target standing and candidate on same native support plane");
            var client=types.Single(t=>t.Name=="DedicatedClientSession");
            var moveTick=M(client,"TickAdminPlayerMoveCore");
            Check(Calls(moveTick,"AdminPlayerMoveControl","QueryDecision")&&Calls(moveTick,"DedicatedClientSession","MoveUncertain")&&
                Calls(moveTick,"DedicatedClientSession","TryReprojectCommittedMove"),"combined move has bounded exact decision/reproof and enters authoritative reconnect on uncertainty");
            var moveRetry=M(client,"TryReprojectCommittedMove");
            Check(!Calls(moveRetry,"VesselRelocationRunner","StartVesselRelocation")&&
                Calls(moveRetry,"DedicatedClientSession","MoveSettlementContext")&&
                Calls(M(client,"MoveArrivalProved"),"DedicatedClientSession","MoveSettlementContext"),
                "late combined move reproof cannot relocate an already sailing hull and keeps exact current settlement context");
            var riderSupport=M(deck,"TryObserveAdminRiderSupport");var preserved=M(deck,"PreservesAdminRiderSupport");
            Check(Calls(riderSupport,"CharacterController","get_isGrounded")&&Calls(riderSupport,"BoatTeleport","ProvesAdminDeckLanding")&&
                Calls(riderSupport,"Physics","RaycastNonAlloc")&&Calls(riderSupport,"BoatTeleport","Self")&&
                Calls(riderSupport,"AdminDeckGeometryPolicy","ExistingRiderSupport")&&
                Calls(preserved,"BoatTeleport","TryObserveAdminRiderSupport")&&Calls(preserved,"AdminDeckGeometryPolicy","PreservedRiderSupport")&&
                !Calls(riderSupport,"CharacterController","Move")&&!Calls(riderSupport,"Physics","OverlapCapsuleNonAlloc"),
                "existing moved rider uses actual grounded same-walk floor and captured native clearance, never new landing correction");
            Check(Calls(M(client,"HoldMoveParticipant"),"BoatTeleport","TryObserveAdminRiderSupport")&&
                Calls(M(client,"MoveSourceProved"),"BoatTeleport","PreservesAdminRiderSupport")&&
                Calls(M(client,"MoveArrivalProved"),"BoatTeleport","PreservesAdminRiderSupport")&&
                !Calls(M(client,"MoveArrivalProved"),"BoatTeleport","TryAdminDeckFloor")&&
                Calls(moveRetry,"BoatTeleport","TryAdminDeckFloor"),
                "source and postfixed arrival preserve exact native support; corrective placement still requires strict fresh candidate");
            var moveFrame=M(client,"MoveKnownHull");
            Check(Calls(moveFrame,"CoopSessionContext","IsServerBoatFenced")&&Calls(moveFrame,"CoopSessionContext","SimulatesBoat")&&
                Calls(moveFrame,"CoopSessionContext","DrivesRemoteBoat")&&Calls(moveFrame,"BoatTeleport","TryAdminDeckFrame"),
                "combined movement requires an unfenced active native simulator or remote driver, not generation alone");
            var itemSync=types.Single(t=>t.Name=="ItemSync");var boundChart=M(itemSync,"TryObserveAdminBoundChart");
            Check(Calls(boundChart,"DeckChartWire","Native")&&Calls(boundChart,"ItemSync","TryObserveRetainedEmbeddedWall")&&
                Calls(boundChart,"ItemSync","CanPublishRestoredWallPose")&&Calls(boundChart,"ClientItemLedger","TryGet")&&
                Calls(boundChart,"ItemRigidbody","GetBody")&&Calls(boundChart,"SaveablePrefab","PrepareSaveData")&&
                boundChart.Body.Instructions.Any(i=>i.Operand is TypeReference r&&r.Name=="ShipItemFoldable")&&
                !Calls(boundChart,"ItemSync","SetPuppet")&&!Calls(boundChart,"Transform","SetPositionAndRotation"),
                "bound chart cut requires native exact canonical static witness, never fake dynamic pose or puppet");
            Check(Calls(M(client,"MoveSourceProved"),"ItemSync","AdminMoveBoundChartsStillCurrent")&&
                Calls(M(client,"HoldMoveProducer"),"ItemSync","CaptureAdminMoveBoundCharts")&&
                Calls(M(itemSync,"AdminMoveBoundChartsStillCurrent"),"ItemSync","TryObserveAdminBoundChart")&&
                Calls(M(itemSync,"ReleaseAdminMoveDeckItems"),"ItemSync","ApplyHandoverDeckItems")&&
                !M(itemSync,"ReleaseAdminMoveDeckItems").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="_items"),
                "bound chart proof repeated on fixed frame, only explicitly held dynamic cargo released");
            var moveHold=M(client,"HoldMoveProducer");
            var finalAt=moveHold.Body.Instructions.ToList().FindIndex(i=>i.Operand is FieldReference f&&f.Name=="_moveFinal"&&i.OpCode.Code==Mono.Cecil.Cil.Code.Stfld);
            var applyAt=moveHold.Body.Instructions.ToList().FindIndex(i=>i.Operand is MethodReference r&&r.Name=="ApplyHandoverDeckItems");
            Check(finalAt>=0&&applyAt>finalAt,"source cargo facts captured before any partial native puppet apply");
            var releaseDeck=M(itemSync,"ReleaseAdminMoveDeckItems");
            var applyDeck=M(itemSync,"ApplyHandoverDeckItems");
            var releaseCallers=client.Methods.Concat(client.NestedTypes.SelectMany(t=>t.Methods))
                .Where(m=>m.HasBody&&Calls(m,"ItemSync","ReleaseAdminMoveDeckItems")).ToArray();
            Check(applyDeck.ReturnType.MetadataType==MetadataType.Boolean&&applyDeck.Parameters.Any(p=>p.IsOut&&p.ParameterType.FullName=="System.String&")&&
                releaseDeck.ReturnType.MetadataType==MetadataType.Boolean&&releaseDeck.Parameters.Any(p=>p.IsOut&&p.ParameterType.FullName=="System.String&")&&
                releaseCallers.Length==1&&releaseCallers[0].Body.Instructions.Any(i=>i.OpCode.Code==Mono.Cecil.Cil.Code.Throw)&&
                Calls(M(client,"ReceiveAdminPlayerMove"),"DedicatedClientSession","MoveUncertain"),
                "combined move observes current native deck hold/release results and refuses uncertain restoration");
            Check(Calls(M(anchor,"TrySettleMovedShore"),"CharacterController","Move")&&Calls(M(anchor,"TrySettleMovedShore"),"AdminBodyShoreAnchor","TrySurface")&&
                Calls(M(client,"MoveArrivalProved"),"AdminBodyShoreAnchor","MovedShoreStillGrounded"),"actual bounded native shore grounding and later fixed proof");
            var bubbleClient=types.Single(t=>t.Name=="BubbleClientController");
            Check(Calls(M(bubbleClient,"SendFarBoatStatesNow"),"DedicatedClientSession","PlayerMoveHoldsBoat")&&
                Calls(M(bubbleClient,"CaptureCheckpoint"),"DedicatedClientSession","PlayerMoveHoldsBoat"),"held selected hull alone is skipped by far pose and periodic checkpoint capture");
            var deckTick=M(client,"TickAdminDeckTeleport");
            Check(Calls(deckTick,"SampleHeightHelper","Sample")&&Calls(deckTick,"AdminDeckGeometryPolicy","DryBySample")&&
                Calls(deckTick,"DedicatedClientSession","ProvesNativeDeckWithoutSample")&&Calls(deckTick,"BoatTeleport","AdminDeckWaterPoint"),
                "live deck landing checks actual wave result and exact physical floor, never guessed water on no-sample");
            var noWave=M(client,"ProvesNativeDeckWithoutSample");
            Check(Calls(noWave,"PlayerSync","AdminDeckStandingTarget")&&Calls(noWave,"BoatTeleport","NativeAdminDeckSupport")&&
                Calls(M(ps,"AdminDeckStandingTarget"),"AdminDeckGeometryPolicy","TargetGrounded"),
                "no-wave fallback needs fresh native dry grounded standing target, not extrapolated avatar");
            var deckReturn=M(client,"TickDeckReturn");
            Check(Calls(M(client,"BeginDeckReturn"),"AdminDeckReleaseGate","CanReturnSource")&&
                Calls(deckReturn,"DedicatedClientSession","RestoreDeckSource")&&Calls(deckReturn,"DedicatedClientSession","DeckSourceRestored")&&
                Calls(deckReturn,"Time","get_fixedTime")&&Calls(deckReturn,"DedicatedClientSession","SendDeckAck")&&
                Calls(M(client,"FinishDeckRefused"),"AdminDeckReleaseGate","RefusalComplete"),
                "native refusal returns only exact uncommitted source, verifies actual next fixed frame before ACK and exact rejection before thaw");
            Check(Calls(M(anchor,"TryReturnFromDeck"),"AdminBodyNative","DetachForFreeFlight")&&
                Calls(M(anchor,"TryReturnFromDeck"),"AdminBodyShoreAnchor","TryDeckRawSource")&&
                Calls(M(anchor,"ReturnedFromDeck"),"AdminBodyShoreAnchor","TryDeckRawSource"),
                "rollback has no neighbouring shore offsets; actual same native source floor must still be free");
            Check(Calls(M(client,"CaptureDeckSource"),"AdminBodyShoreAnchor","CanReturnDeckSource")&&
                Calls(M(client,"CaptureDeckSource"),"AdminDeckReleaseGate","ExactSource")&&
                Calls(M(anchor,"CanReturnDeckSource"),"AdminBodyShoreAnchor","TryDeckRawSource")&&
                Calls(deckReturn,"AdminDeckReleaseGate","RefusalResultDeadline"),
                "only originally returnable source admitted; remote return waits full scoped cancellation allowance");
            Check(Calls(M(anchor,"TryDeckRawSource"),"AdminBodyShoreAnchor","TrySurface")&&
                Calls(M(anchor,"TryDeckRawSource"),"AdminBodyShoreAnchor","RawShoreCapsuleClear")&&
                Calls(M(anchor,"TryDeckRawSource"),"AdminDeckReleaseGate","RawShoreSource")&&
                Calls(M(anchor,"RawShoreCapsuleClear"),"Physics","OverlapCapsuleNonAlloc"),
                "native grounded raw root and exact corrected static floor both independently proved without repositioning to correction");
            var deckReproof=M(client,"TickDeckCommitted");
            Check(Calls(deckReproof,"BoatTeleport","PlaceAdminDeckExactPose")&&Calls(deckReproof,"Time","get_fixedTime")&&
                Calls(deckReproof,"DedicatedClientSession","CommittedDeckCurrent")&&
                !Calls(deckReproof,"DedicatedClientSession","RestoreDeckSource"),
                "confirmed positive result gets bounded reproof of exact committed destination, never source rollback");
            Check(Calls(M(client,"CommittedDeckCurrent"),"DedicatedClientSession","DeckSettlementContext")&&
                Calls(deckReproof,"DedicatedClientSession","DeckSettlementContext")&&
                Calls(M(client,"RestoreDeckSource"),"DedicatedClientSession","DeckSettlementContext")&&
                Calls(M(client,"DeckSourceRestored"),"DedicatedClientSession","DeckSettlementContext")&&
                Calls(M(client,"DeckSettlementContext"),"AdminDeckReleaseGate","CanSettle"),
                "immediate and delayed settlement recheck own exact actor, playing scene, recovery and competing relocation gates");
            var embarkGuard=types.Single(t=>t.Name=="PlayerEmbarkGuard");
            Check(Calls(M(embarkGuard,"ProvesAdminDeckPoint"),"PlayerEmbarkGuard","GetCurrentSmallCol")&&
                Calls(M(embarkGuard,"ProvesAdminDeckPoint"),"PlayerEmbarkGuard","ColliderContainsPoint")&&
                Calls(M(embarkGuard,"ProvesAdminDeckPoint"),"PlayerEmbarkGuard","IsTriggerAlive"),
                "actual overlapping inner native embark trigger needs exact current strict containment, not arbitrary enumeration first");
            Check(Calls(M(body,"Tick"),"CharacterController","Move"),"collision flight physically moves only the character");
            var free=types.Single(t=>t.Name=="AdminFreeBodyController");
            Check(Calls(M(free,"Tick"),"AdminFreeBodyController","RollbackRejectedApply")&&
                free.Methods.Any(m=>m.Name=="RollbackRejectedApply"&&m.HasBody&&Calls(m,"AdminFreeFlightAttempt`1","TryRejected")),
                "authoritative rejected LIVE Apply retires an unstarted request, while uncertain outcomes remain fenced");
            Check(Calls(M(free,"Stop"),"AdminFreeFlightAttempt`1","RequestCancel")&&
                Calls(M(free,"Tick"),"AdminFreeFlightAttempt`1","TryApplied"),
                "Stop during pending LIVE Apply keeps receipt rollback and cannot start native movement after late success");
            Check(!M(free,"Teardown").Body.Instructions.Any(i=>i.Operand is FieldReference f&&
                (f.Name=="_usedSession"||f.Name=="_usedJoin"))&&Calls(M(free,"NeedsOwnerPose"),"DedicatedClientSession","get_JoinTicket"),
                "same connection relocation teardown retains exact owner final pose requirement");
            Check(M(free,"Recall").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="_recalled"&&
                i.OpCode.Code==Mono.Cecil.Cil.Code.Stfld)&&M(free,"get_Authorized").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="_recalled"),
                "exact authoritative recall invalidates cached permission even during blocked noclip");
            Check(Calls(M(free,"Tick"),"CharacterController","Move")&&Calls(M(free,"Tick"),"Transform","set_position"),
                "LIVE solid and noclip move the actual native controller");
            Check(Calls(M(free,"ReleaseCollision"),"AdminBodyRecoveryGate","NearbyFreeCollisionCorrection"),
                "native collision restore enforces nearby correction without limiting flight");
            Check(!Calls(M(free,"Tick"),"AdminBodyShoreAnchor","Restore")&&
                !M(free,"Tick").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="_deadline"),
                "LIVE movement has no anchored return or deadline");
            var takeoff=M(free,"CaptureAndDetach").Body.Instructions;
            int FirstCall(string name)=>takeoff.First(i=>i.Operand is MethodReference r&&r.Name==name).Offset;
            Check(FirstCall("get_SameBody")<FirstCall("StandUp")&&FirstCall("StandUp")<FirstCall("get_enabled")&&
                FirstCall("get_enabled")<FirstCall("DetachForFreeFlight"),
                "LIVE flight verifies identity, stands up, then requires an enabled capsule before detaching");
            Check(Calls(M(free,"CaptureAndDetach"),"AdminBodyNative","DetachForFreeFlight")&&
                Calls(M(free,"CaptureAndDetach"),"PlayerSync","ForgetLocalBoatForAdminFlight")&&
                Calls(M(ps,"CurrentBoat"),"CoopBehaviour","get_AdminFreeBodyDetached"),
                "takeoff native deck detachment clears stale support and ordinary hull latch");
            Check(Calls(M(ps,"SendLocalPose"),"CoopBehaviour","ObserveFreeBodyPose")&&
                Calls(M(free,"ObservePose"),"AdminFreeBodyFlightWire","Support"),
                "safe support reports use the actual ordinary emitted player pose");
            Check(Calls(M(coop,"Update"),"AdminFreeBodyController","Tick")&&
                Calls(M(coop,"OnGUI"),"AdminFreeBodyController","Draw"),
                "LIVE flight driven and visible through native client frame");
            Check(Calls(M(ui,"ConfirmBody"),"AdminFreeBodyFlightWire","IsAction")&&
                Calls(M(ui,"BuildObserve"),"GameMenuUI","BuildBodyPage"),
                "native Observe & fly Character mode invokes the new LIVE entitlement");
            Check(Calls(M(coop,"get_AdminBodyFlightActive"),"AdminFreeBodyController","get_Active")&&
                !Calls(M(coop,"get_AdminBodyInputBlocked"),"AdminFreeBodyController","get_Active"),
                "camera exclusion without globally blocking LIVE gameplay input");
            Check(Calls(M(free,"Tick"),"AdminObservationBounds","StepSpeedMultiplier")&&
                Calls(M(free,"Tick"),"AdminObservationBounds","ComputeFreeMoveSpeed")&&
                Calls(M(free,"Tick"),"AdminFreeBodyController","get_WheelSpeedActive")&&
                Calls(M(free,"get_WheelInputBlocked"),"CoopBehaviour","get_IsMoneyHandOffering")&&
                Calls(M(free,"get_WheelInputBlocked"),"DiceTableInput","get_BlocksDirectTeleport")&&
                Calls(M(ui,"BuildBodyPage"),"AdminFreeBodyController","get_WheelSpeedEnabled")&&
                ui.NestedTypes.SelectMany(nt=>nt.Methods).Where(m=>m.HasBody).Any(m=>Calls(m,"AdminFreeBodyController","SetWheelSpeedEnabled")),
                "LIVE Character flight wheel speed toggle scales 1x..100x and yields to active overlays/cameras");
            var native=types.Single(t=>t.Name=="AdminBodyNative");
            Check(Calls(M(native,"RunNativeScroll"),"CoopBehaviour","get_AdminFreeBodyWheelSpeedActive"),
                "native scroll is suppressed only while LIVE Character flight wheel speed is enabled and flying");
            Check(Calls(M(native,"MoveSwimmer"),"CoopBehaviour","FreeBodySecondaryMovementLeased")&&
                Calls(M(native,"MoveSwimmer"),"CharacterController","Move"),
                "only exact LIVE mover's buoyancy Move is skipped; native swim status remains live");
            Check(Calls(M(native,"DetachForFreeFlight"),"PlayerEmbarkGuard","SyncAfterScriptedDisembark")&&
                Calls(M(native,"DetachForFreeFlight"),"Transform","SetPositionAndRotation"),
                "native disembark clears shadow and preserves actual observer/controller world point");
            Check(Calls(M(native,"RunNativeClimb"),"CoopBehaviour","BodySecondaryMovementLeased")&&
                Calls(M(native,"RunNativeSwim"),"CoopBehaviour","BodySecondaryMovementLeased")&&
                Calls(M(native,"RunNativeClimb"),"Transform","set_localRotation")&&Calls(M(native,"RunNativeClimb"),"Transform","set_localPosition"),
                "exact native secondary mover fence preserves the local camera mirror");
            Check(Calls(M(body,"Tick"),"AdminBodyNative","ResetClimbMomentum")&&Calls(M(anchor,"Restore"),"AdminBodyNative","ResetClimbMomentum")&&
                Calls(M(anchor,"HoldNativeMotor"),"Behaviour","set_enabled")&&Calls(M(anchor,"ReleaseHeldMotor"),"Behaviour","set_enabled"),
                "lease entry/safe landing reset private native momentum; blocked teardown holds every native mover");
            Check(Calls(M(body,"Tick"),"Transform","set_position"),"noclip moves owned body rather than a detached camera");
            Check(!Calls(M(anchor,"Capture"),"CharacterController","get_detectCollisions")&&
                Calls(M(anchor,"Capture"),"CharacterController","get_isGrounded")&&Calls(M(anchor,"Capture"),"AdminBodyShoreAnchor","TrySurface"),
                "native false is allowed but actual grounded and free-shore capsule remain mandatory");
            Check(Calls(M(body,"Tick"),"AdminBodyCollisionLease","Begin")&&Calls(M(body,"RestoreCollision"),"AdminBodyCollisionLease","TryRestore")&&
                Calls(M(body,"Tick"),"CharacterController","set_detectCollisions")&&Calls(M(body,"RestoreCollision"),"CharacterController","set_detectCollisions"),
                "only noclip owns incoming collision flag and restores exact captured value");
            Check(Calls(M(anchor,"TrySurface"),"Physics","RaycastNonAlloc")&&Calls(M(anchor,"TrySurface"),"Physics","OverlapCapsuleNonAlloc"),"landing requires current floor and empty capsule");
            Check(Calls(M(body,"get_NativeContext"),"CoopBehaviour","get_AdminObservationInputBlocked")&&Calls(M(body,"get_NativeContext"),"VesselRelocationRunner","get_IsRelocating"),"observation, handover/landing excluded");
            Check(Calls(M(ui,"get_AdminPages"),"GameMenuUI","RegisterAdminBodyPages"),"native ESC Admin page registered");
            Check(Calls(M(body,"TryReturn"),"AdminBodyRecoveryGate","CanRelease")&&Calls(M(body,"Teardown"),"AdminBodyRecoveryGate","CanRelease")&&
                Calls(M(coop,"EvacuateAdminBody"),"CoopBehaviour","LeaveTerminatedBorrowedWorld"),"obstructed runtime and teardown paths share gated real borrowed-world exit");
            Check(Calls(M(anchor,"TrySurface"),"AdminBodyShoreAnchor","NoEmbarkVolume")&&Calls(M(anchor,"NoEmbarkVolume"),"Physics","OverlapCapsuleNonAlloc")&&
                Calls(M(anchor,"NoEmbarkVolume"),"Physics","OverlapSphereNonAlloc")&&Calls(M(anchor,"NoEmbarkVolume"),"Collider","get_bounds")&&
                Calls(M(anchor,"Self"),"Transform","IsChildOf")&&Calls(M(anchor,"get_SameShoreFrame"),"AdminBodyNative","IsClearShore"),
                "actual ground entry/landing rejects embark volumes and captured shadow scope changes; ignores exact own observer capsule");
            Check(Calls(M(anchor,"get_SameBody"),"AdminBodyShoreAnchor","get_SameShoreFrame")&&Calls(M(anchor,"Restore"),"AdminBodyShoreAnchor","get_SameBody"),"changed observer/controller parent cannot return to old shore");
            Check(Calls(M(body,"TryReturn"),"AdminBodyController","WaitForRelease"),"controls stay held past safe touchdown until exact actor release acknowledgment");
            Check(Calls(M(body,"Tick"),"AdminBodyRecoveryGate","ApplyAttempted")&&Calls(M(body,"ConfirmControl"),"AdminBodyRecoveryGate","AcceptReleaseAck")&&
                Calls(M(body,"WaitForRelease"),"AdminBodyRecoveryGate","get_RequiresReleaseAck")&&Calls(M(body,"Teardown"),"AdminBodyRecoveryGate","get_RequiresReleaseAck"),"failed or ambiguous Apply always retains exact release fence in runtime and teardown");
            var item=types.Single(t=>t.Name=="ItemSync");var pending=M(item,"get_HasUnsettledAdminBodyFlight");
            Check(Calls(pending,"ItemEntry","get_PendingDrop")&&pending.Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="PendingInteraction")&&
                Calls(pending,"ItemEntry","get_HolderNetId"),"native pointer release cannot hide pending item drop/placement or local hand");
            Check(Calls(M(anchor,"HoldNativeMotor"),"Behaviour","set_enabled"),"native motor fence survives Harmony/plugin teardown until old scene removal");
            Check(Calls(M(coop,"Update"),"AdminBodyController","Tick")&&Calls(M(coop,"OnGUI"),"AdminBodyController","Draw"),"mode serviced & visibly labelled");
            foreach(string m in new[]{"OnDestroy","OnApplicationQuit","TeardownSession"})
                Check(Calls(M(coop,m),"AdminBodyController","Teardown"),"cleanup on "+m);
            Check(Calls(M(ps,"SendLocalPose"),"CoopBehaviour","ProjectAdminBody")&&Calls(M(ps,"OnPlayerState"),"AdminBodyFlightWire","Projected"),"visual pose projection has independent physics fence");
            Check(!body.Methods.Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions).Any(i=>i.Operand is MethodReference r&&r.DeclaringType.Name=="Physics"&&
                (r.Name=="set_gravity"||r.Name=="set_autoSimulation"||r.Name=="IgnoreLayerCollision")),"no global gravity, simulation or collision-layer changes");
        }
        Console.WriteLine("Admin body flight native/offline contracts: "+(checkedCount-failed)+" passed, "+failed+" failed (not a Unity playtest)");
        return failed==0?0:1;
    }
}
