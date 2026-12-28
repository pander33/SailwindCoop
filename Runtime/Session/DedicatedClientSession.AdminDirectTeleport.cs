using System;
using Crest;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private Guid _directExpectedOperation,_directExpectedRun;
        private float _directExpectUntil;
        private AdminPlayerTeleportWire.Directive _directProjection;
        private AdminBodyShoreAnchor _directAnchor;
        private SampleHeightHelper _directWater;
        private Vector3 _directCandidate,_directSampleLocal;
        private AdminDirectLandingSearch _directSearch;
        private float _directResultUntil,_directMovedFixedTime;
        private bool _directMoved,_directAckSent;
        internal bool DirectTeleportPoseBlocked => _directProjection!=null||_deckProjection!=null||PlayerMoveInputBlocked;
        // Requested but not yet projected counts only for other admin actions
        // and terminal saves, not ordinary locomotion/network updates.
        internal bool AdminTeleportInFlight => DirectTeleportPoseBlocked||
            _directExpectedOperation!=Guid.Empty||_deckExpectedOperation!=Guid.Empty;

        internal bool ExpectDirectTeleport(Guid operation,Guid run)
        {
            var coop=CoopBehaviour.Instance;
            if(AdminTeleportInFlight||operation==Guid.Empty||run==Guid.Empty||coop==null||
                coop.AdminObservationActive||coop.AdminBodyFlightActive||coop.AdminFreeBodyRelocationBlocked||coop.AdminBodyInputBlocked||coop.AdminObservationInputBlocked||
                BoatCamera.on||FreeCamCompat.IsFreeCameraOn||FreeCamCompat.IsPhotoModeOpen||Settings.VRLookEnabled||
                coop.WorldGameplayPaused||coop.ModalOverlayOpen||coop.LeavingWorld||coop.HostThisGameTransitionVisible||
                !HasPublishedWorldSession||!GameState.playing||GameState.currentlyLoading||GameState.recovering||
                PendingPanelLanding!=null||VesselRelocationRunner.IsRelocating||HasUnsettledBodyFlightWork)return false;
            _directExpectedOperation=operation;_directExpectedRun=run;_directExpectUntil=Time.realtimeSinceStartup+9f;return true;
        }
        internal void ForgetExpectedDirectTeleport(Guid operation){
            if(_directExpectedOperation!=operation)return;
            _directExpectedOperation=_directExpectedRun=Guid.Empty;_directExpectUntil=0;
        }
        private bool SendDirectAck(Guid token,bool ok,Vector3 pos)
        {
            if(!HasPublishedWorldSession||!IsConnected||_serverPeer?.ConnectionState!=ConnectionState.Connected)return false;
            var msg=AdminPlayerTeleportWire.Ack(token,ok,pos);
            if(!CanSendScopedMessage(msg))return false;
            try{
                _serverPeer.Send(Protocol.WriteShared(msg),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
                NetTrafficStats.RecordSend(msg.Type,msg.Payload.Length+7);return true;
            }catch{return false;}
        }

        private bool DirectActorLocalContext(AdminPlayerTeleportWire.Directive d)
        {
            var coop=CoopBehaviour.Instance;
            return d!=null&&coop!=null&&ReferenceEquals(coop.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                AdminBodyNative.Ready&&AdminObservationInputPatches.Ready&&Refs.charController!=null&&Refs.charController.enabled&&
                d.WorldEpoch==WorldEpoch&&d.OldPoseEpoch==PlayerPoseEpoch&&GameState.playing&&!GameState.currentlyLoading&&
                GameState.loadingScenes==0&&!GameState.recovering&&!GameState.sleeping&&!GameState.inBed&&PlayerSit.Instance?.Sitting!=true&&
                !coop.WorldGameplayPaused&&!coop.ModalOverlayOpen&&!coop.MenuTypingText&&!coop.LeavingWorld&&!coop.HostThisGameTransitionVisible&&
                coop.Knockdown?.Down!=true&&coop.Sit?.Sitting!=true&&coop.Dice?.Input?.BlocksDirectTeleport!=true&&
                coop.Teleport?.JoiningCrewVessel!=true&&!HoldsNativeRescueWallet&&
                !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&Application.isFocused&&
                !coop.AdminObservationActive&&!coop.AdminBodyFlightActive&&!coop.AdminFreeBodyRelocationBlocked&&!coop.AdminBodyInputBlocked&&!coop.AdminObservationInputBlocked&&
                GameState.currentBoat==null&&!PlayerSwimming.swimming&&!PlayerSwimming.observerSwimming&&!PlayerSwimming.inShallowWater&&
                PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&CoordSpace.Ready&&!HasUnsettledBodyFlightWork;
        }
        private bool DirectLocalContext(AdminPlayerTeleportWire.Directive d)
        {
            var coop=CoopBehaviour.Instance;
            return DirectActorLocalContext(d)&&coop.Players!=null&&coop.Players.TryGetObservationAvatar(d.TargetNetId,out Transform avatar)&&
                (CoordSpace.LocalToReal(avatar.position)-d.Target).sqrMagnitude<=2.25f;
        }

        private void ReceiveDirectTeleport(WorldAdminEnvelopeMsg packet)
        {
            if(packet.SubType==AdminPlayerTeleportWire.ResultSubtype){
                if(!AdminPlayerTeleportWire.ReadResult(packet,out var token,out byte result,out uint epoch)||_directProjection==null||
                    token!=_directProjection.Token)return;
                uint expected=_directProjection.OldPoseEpoch==uint.MaxValue?1u:_directProjection.OldPoseEpoch+1u;
                if(result==1&&_directMoved&&_directAckSent&&epoch==expected&&PlayerPoseEpoch==_directProjection.OldPoseEpoch&&DirectLandingCurrent()){
                    if(!ReleaseDirectTeleport(false)){DirectTeleportUncertain();return;}
                    PlayerPoseEpoch=epoch;CoopBehaviour.Instance?.ShowToast("Teleported near selected player.",5f);return;
                }
                if(result==0&&PlayerPoseEpoch==_directProjection.OldPoseEpoch&&ReleaseDirectTeleport(true)){
                    CoopBehaviour.Instance?.ShowToast("Teleport cancelled; original position restored.",5f);return;
                }
                DirectTeleportUncertain();return;
            }
            if(!AdminPlayerTeleportWire.ReadDirective(packet,out var d)||_directProjection!=null||
                d.Operation!=_directExpectedOperation||d.Run!=_directExpectedRun||Time.realtimeSinceStartup>=_directExpectUntil)return;
            ForgetExpectedDirectTeleport(d.Operation);
            _directProjection=d;_directResultUntil=Time.realtimeSinceStartup+8f;
            try{
                if(!DirectLocalContext(d)||!AdminBodyShoreAnchor.Capture(out _directAnchor)||
                    (_directAnchor.RootReal-d.Source).sqrMagnitude>2.25f){
                    FailDirectNative("No proven dry shore near the selected player.");return;
                }
                _directAnchor.HoldNativeMotor();
                _directSearch=new AdminDirectLandingSearch(Time.realtimeSinceStartup);
                if(!NextDirectCandidate())FailDirectNative("No proven dry shore near the selected player.");
            }catch(Exception){FailDirectNative("Native teleport preparation unavailable.");}
        }

        private bool DirectAvatarClear(Vector3 real)=>CoopBehaviour.Instance?.Players?.DirectTeleportAvatarClear(real)==true;

        private bool NextDirectCandidate()
        {
            // Every candidate gets a separate Crest query owner, so a delayed
            // previous height sample cannot validate this candidate.
            while(_directSearch.TryNext(Time.realtimeSinceStartup,out float x,out float z)){
                if(!_directAnchor.TryDirectTeleportCandidate(_directProjection.Target,new Vector3(x,0,z),out _directCandidate)||
                    !DirectAvatarClear(_directCandidate))continue;
                _directWater=new SampleHeightHelper();_directSampleLocal=CoordSpace.RealToLocal(_directCandidate);
                return true;
            }
            _directWater=null;return false;
        }
        private bool DirectLandingCurrent(){
            try{return DirectActorLocalContext(_directProjection)&&_directAnchor!=null&&
                _directAnchor.IsDirectTeleportLandingCurrent(_directCandidate)&&DirectAvatarClear(_directCandidate);}
            catch{return false;}
        }

        private void FailDirectNative(string detail)
        {
            // No mutation is reported unless we proved and moved the body. If
            // any native move occurred, restore before a refusal ACK.
            try{
                if(_directMoved&&(_directAnchor==null||!_directAnchor.Restore())){DirectTeleportUncertain();return;}
                _directMoved=false;
                _directAnchor?.ReleaseHeldMotor();_directAnchor=null;_directWater=null;
            }catch{DirectTeleportUncertain();return;}
            _directAckSent=true;
            if(_directProjection!=null)SendDirectAck(_directProjection.Token,false,Vector3.zero);
            CoopBehaviour.Instance?.ShowToast(detail,5f);
        }

        private void TickAdminDirectTeleport()
        {
            if(_directProjection==null){
                if(_directExpectedOperation!=Guid.Empty&&Time.realtimeSinceStartup>=_directExpectUntil)ForgetExpectedDirectTeleport(_directExpectedOperation);
                return;
            }
            if(Time.realtimeSinceStartup>=_directResultUntil){
                if(_directMoved)DirectTeleportUncertain();
                else{ReleaseDirectTeleport(false);CoopBehaviour.Instance?.ShowToast("No native teleport committed. Check the original operation status.",5f);}
                return;
            }
            if(_directAckSent)return;
            try{
                var d=_directProjection;
                if(!DirectLocalContext(d)||_directAnchor==null||!_directAnchor.SameBody||_directWater==null){
                    FailDirectNative("The selected shore point changed or is not ready.");return;
                }
                // A transform write is not a native physics witness. Wait for
                // the next fixed step, then verify the exact body, scene, root
                // and support again before sending the ACK.
                if(_directMoved){
                    if(Time.fixedTime<=_directMovedFixedTime)return;
                    if(!DirectLandingCurrent()){FailDirectNative("Native landing changed after placement.");return;}
                    _directAckSent=true;
                    if(!SendDirectAck(d.Token,true,_directCandidate))DirectTeleportUncertain();
                    return;
                }
                Vector3 local=CoordSpace.RealToLocal(_directCandidate);
                if((local-_directSampleLocal).sqrMagnitude>.01f){FailDirectNative("Floating origin changed before landing.");return;}
                if(OceanRenderer.Instance==null){FailDirectNative("Water height cannot be verified.");return;}
                bool geometry=_directAnchor.TryDirectTeleportFloor(_directCandidate,out float floorY)&&DirectAvatarClear(_directCandidate);
                float waterY=0;bool gotWater=false;
                if(geometry){_directWater.Init(local,.2f);gotWater=_directWater.Sample(out waterY);}
                var decision=_directSearch.Check(Time.realtimeSinceStartup,geometry,gotWater,floorY,waterY);
                if(decision==AdminDirectLandingSearch.Decision.Wait)return;
                if(decision==AdminDirectLandingSearch.Decision.Next){
                    if(!NextDirectCandidate())FailDirectNative("No free landing safely above the water.");return;
                }
                _directMoved=true; // rollback even if a native move throws midway
                _directMovedFixedTime=Time.fixedTime;
                if(!_directAnchor.TryPlaceDirectTeleport(_directCandidate))FailDirectNative("Native landing refused.");
            }catch(Exception){
                if(_directMoved&&_directAckSent)DirectTeleportUncertain();
                else FailDirectNative("Native landing could not be confirmed.");
            }
        }

        private bool ReleaseDirectTeleport(bool rollback)
        {
            bool restored=true;
            try{if(rollback&&_directMoved)restored=_directAnchor==null?false:_directAnchor.OldBodyGone||_directAnchor.Restore();}
            catch{restored=false;}
            finally{
                try{
                    var anchor=_directAnchor;anchor?.ReleaseHeldMotor();
                    if(anchor!=null&&anchor.Motor!=null&&anchor.Motor.enabled)anchor.Motor.Stop();
                }catch{restored=false;}
                finally{
                    _directAnchor=null;_directWater=null;_directSearch=null;_directProjection=null;
                    _directMoved=_directAckSent=false;_directExpectedOperation=_directExpectedRun=Guid.Empty;_directExpectUntil=0;
                }
            }
            return restored;
        }
        private void DirectTeleportUncertain()
        {
            // An ACK can commit before the final packet reaches the client.
            // Never stamp ambiguous physical state into a later session.
            // A newer authoritative relocation owns the body; never overwrite it
            // with this older local source anchor on a mismatched pose epoch.
            ReleaseDirectTeleport(_directProjection!=null&&PlayerPoseEpoch==_directProjection.OldPoseEpoch);
            CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            EndLink("admin-teleport-uncertain","Teleport outcome uncertain. Reconnect to restore the authoritative character position.");
        }
        private void ResetAdminDirectTeleport()
        {
            // Ordinary Stop/reconnect has no native body lease. Keep this
            // idle teardown pure and avoid touching uninitialised Unity objects.
            if(_directProjection==null){
                _directExpectedOperation=_directExpectedRun=Guid.Empty;_directExpectUntil=0;
                return;
            }
            bool moved=_directMoved;
            if(!ReleaseDirectTeleport(_directProjection!=null&&PlayerPoseEpoch==_directProjection.OldPoseEpoch)||moved)
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
        }
    }
}
