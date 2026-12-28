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
        private float _directProbeUntil,_directResultUntil;
        private bool _directMoved,_directAckSent;
        internal bool DirectTeleportPoseBlocked => _directProjection!=null||_deckProjection!=null;

        internal bool ExpectDirectTeleport(Guid operation,Guid run)
        {
            var coop=CoopBehaviour.Instance;
            if(DirectTeleportPoseBlocked||operation==Guid.Empty||run==Guid.Empty||coop==null||
                coop.AdminObservationActive||coop.AdminBodyFlightActive||coop.AdminBodyInputBlocked||coop.AdminObservationInputBlocked||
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

        private bool DirectLocalContext(AdminPlayerTeleportWire.Directive d)
        {
            var coop=CoopBehaviour.Instance;
            return d!=null&&coop!=null&&ReferenceEquals(coop.Dedicated,this)&&HasPublishedWorldSession&&IsConnected&&
                d.WorldEpoch==WorldEpoch&&d.OldPoseEpoch==PlayerPoseEpoch&&GameState.playing&&!GameState.currentlyLoading&&
                GameState.loadingScenes==0&&!GameState.recovering&&!GameState.sleeping&&!GameState.inBed&&PlayerSit.Instance?.Sitting!=true&&
                !coop.WorldGameplayPaused&&!coop.ModalOverlayOpen&&!coop.LeavingWorld&&!coop.HostThisGameTransitionVisible&&
                !BoatCamera.on&&!FreeCamCompat.IsFreeCameraOn&&!FreeCamCompat.IsPhotoModeOpen&&!Settings.VRLookEnabled&&Application.isFocused&&
                !coop.AdminObservationActive&&!coop.AdminBodyFlightActive&&!coop.AdminBodyInputBlocked&&!coop.AdminObservationInputBlocked&&
                GameState.currentBoat==null&&PendingPanelLanding==null&&!VesselRelocationRunner.IsRelocating&&CoordSpace.Ready&&
                !HasUnsettledBodyFlightWork&&coop.Players!=null&&coop.Players.TryGetObservationAvatar(d.TargetNetId,out Transform avatar)&&
                (CoordSpace.LocalToReal(avatar.position)-d.Target).sqrMagnitude<=2.25f;
        }

        private void ReceiveDirectTeleport(WorldAdminEnvelopeMsg packet)
        {
            if(packet.SubType==AdminPlayerTeleportWire.ResultSubtype){
                if(!AdminPlayerTeleportWire.ReadResult(packet,out var token,out byte result,out uint epoch)||_directProjection==null||
                    token!=_directProjection.Token)return;
                uint expected=_directProjection.OldPoseEpoch==uint.MaxValue?1u:_directProjection.OldPoseEpoch+1u;
                if(result==1&&_directMoved&&_directAckSent&&epoch==expected&&PlayerPoseEpoch==_directProjection.OldPoseEpoch){
                    PlayerPoseEpoch=epoch;ReleaseDirectTeleport(false);CoopBehaviour.Instance?.ShowToast("Teleported near selected player.",5f);return;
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
                    (_directAnchor.RootReal-d.Source).sqrMagnitude>2.25f||
                    !_directAnchor.TryFindDirectTeleportSurface(d.Target,out _directCandidate)){
                    FailDirectNative("No proven dry shore near the selected player.");return;
                }
                _directAnchor.HoldNativeMotor();
                _directWater=new SampleHeightHelper();
                _directSampleLocal=CoordSpace.RealToLocal(_directCandidate);
                _directProbeUntil=Time.realtimeSinceStartup+1.5f;
            }catch(Exception){FailDirectNative("Native teleport preparation unavailable.");}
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
                if(!DirectLocalContext(d)||_directAnchor==null||!_directAnchor.SameBody||_directWater==null||
                    Time.realtimeSinceStartup>=_directProbeUntil||
                    !_directAnchor.TryDirectTeleportFloor(_directCandidate,out float floorY)){
                    FailDirectNative("The selected shore point changed or is not ready.");return;
                }
                Vector3 local=CoordSpace.RealToLocal(_directCandidate);
                if((local-_directSampleLocal).sqrMagnitude>.01f){FailDirectNative("Floating origin changed before landing.");return;}
                if(OceanRenderer.Instance==null){FailDirectNative("Water height cannot be verified.");return;}
                _directWater.Init(local,.2f);
                if(!_directWater.Sample(out float waterY))return;
                if(float.IsNaN(waterY)||float.IsInfinity(waterY)||floorY<=waterY+.5f){
                    FailDirectNative("Landing is not safely above the water.");return;
                }
                // Place only after a fresh static floor, free capsule and dry
                // water sample. Hold pose/locomotion until the server confirms.
                _directMoved=true; // rollback even if a native move throws midway
                if(!_directAnchor.TryPlaceDirectTeleport(_directCandidate)){
                    FailDirectNative("Native landing refused.");return;
                }
                _directAckSent=true;
                if(!SendDirectAck(d.Token,true,_directCandidate))DirectTeleportUncertain();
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
                    _directAnchor=null;_directWater=null;_directProjection=null;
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
            bool moved=_directMoved;
            if(!ReleaseDirectTeleport(_directProjection!=null&&PlayerPoseEpoch==_directProjection.OldPoseEpoch)||moved)
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
        }
    }
}
