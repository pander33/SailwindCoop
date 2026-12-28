using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // This entitlement only controls the administrator's local native mover. Ordinary
    // pose, gameplay, producer, clustering and vessel lease lanes remain unchanged.
    internal sealed class AdminFreeBodyFlightLease
    {
        internal readonly Guid Token,Player;
        internal readonly uint Link,PoseEpoch;
        internal readonly ulong World;
        internal readonly bool Noclip;
        internal bool Recalled,HasAcceptedPose;
        internal AdminFreeFlightSupport? Pending;
        internal AdminFreeBodyFlightLease(Guid token,WorldClientSession s,ulong world,bool noclip)
        {Token=token;Player=s.PlayerId;Link=s.SessionId;PoseEpoch=s.PlayerPoseEpoch;World=world;Noclip=noclip;}
        internal bool Matches(WorldClientSession s,ulong world)=>s.SessionId==Link&&s.PlayerId==Player&&s.PlayerPoseEpoch==PoseEpoch&&World==world;
    }

    public sealed partial class WorldServerHost
    {
        private readonly HashSet<WorldClientSession> _freeBodyPilots=new HashSet<WorldClientSession>();
        private sealed class FreeFlightPreview
        {
            internal WorldClientSession Actor;
            internal Guid Player;
            internal uint Epoch;
            internal ulong World;
            internal string Action;
        }

        private AdminWorkbenchPrepared PrepareFreeBodyFlight(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(AdminLabFence.IsLab(Database)||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||
                !AdminFreeBodyFlightWire.IsAction(req.ActionId)||req.Payload.Length!=0)
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Administrator flight unavailable."));
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                req.ActionId==AdminFreeBodyFlightWire.Noclip?"Enable noclip Character flight? Home stops flying where you are.":
                "Enable Character flight with collisions? Home stops flying where you are."),
                new FreeFlightPreview{Actor=s,Player=s.PlayerId,Epoch=s.PlayerPoseEpoch,World=Database.WorldEpoch,Action=req.ActionId});
        }
        private AdminWorkbenchReply ApplyFreeBodyFlight(WorldClientSession s,AdminWorkbenchRequest req,object saved)
        {
            if(AdminLabFence.IsLab(Database)||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||
                !AdminFreeBodyFlightWire.IsAction(req.ActionId))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Administrator flight unavailable.");
            if(!(saved is FreeFlightPreview p)||!ReferenceEquals(p.Actor,s)||p.Player!=s.PlayerId||
                p.World!=Database.WorldEpoch||p.Epoch!=s.PlayerPoseEpoch||p.Action!=req.ActionId||req.OperationId==Guid.Empty)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"The session or native relocation changed.");
            // The new exact operation supersedes another grant on the same actor
            // (including a lost response). Old stop/landing messages cannot clear it.
            s.AdminFreeBodyFlight=new AdminFreeBodyFlightLease(req.OperationId,s,Database.WorldEpoch,
                req.ActionId==AdminFreeBodyFlightWire.Noclip);
            _freeBodyPilots.Add(s);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Character flight authorized.",req.OperationId.ToByteArray());
        }

        private bool FreeBodySupportHeld(WorldClientSession s)=>s.AdminFreeBodyFlight?.Matches(s,Database.WorldEpoch)==true;
        private void TickFreeBodyFlights()
        {
            if(_freeBodyPilots.Count==0)return;
            _freeBodyPilots.RemoveWhere(s=>s.AdminFreeBodyFlight==null||!_sessionsById.TryGetValue(s.SessionId,out var live)||!ReferenceEquals(s,live));
            foreach(var s in _freeBodyPilots)
            {
                var f=s.AdminFreeBodyFlight;
                bool same=f.Matches(s,Database.WorldEpoch);
                if(!f.Recalled&&(!same||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||PreparingStop||IsDraining))
                {
                    f.Recalled=true;
                    _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                        new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.ReturnNotice,Payload=f.Token.ToByteArray()});
                }
                // A separate ordinary relocation owns the new epoch, never restore its prior support.
                if(!same)s.AdminFreeBodyFlight=null;
            }
        }

        internal void AuthorizeFreeBodySupport(WorldClientSession s,WorldAdminEnvelopeMsg msg)
        {
            if(s==null||!s.SupportsAdminWorkbenchV1||s.Stage!=PeerJoinStage.Playing||
                !_sessionsById.TryGetValue(s.SessionId,out var live)||!ReferenceEquals(live,s)||
                !AdminFreeBodyFlightWire.TrySupport(msg,out var witness))return;
            var f=s.AdminFreeBodyFlight;
            if(f==null)
            {
                // Idempotent exact release retry. A newer active grant never reaches this branch.
                if(witness.Stop&&witness.Link==s.SessionId&&witness.Epoch==s.PlayerPoseEpoch&&ClockMs>=s.AdminBodyControlNext)
                {
                    // Unknown/denied Apply on the same ordered lane cannot
                    // leave a hidden grant. This is a no-mutation cleanup ACK.
                    s.AdminBodyControlNext=ClockMs+120;
                    SendFreeBodyReleased(s,witness);
                }
                return;
            }
            if(!f.Matches(s,Database.WorldEpoch)||witness.Token!=f.Token||witness.Link!=f.Link||witness.Epoch!=f.PoseEpoch)return;
            if(s.HasPlayerPoseSequence&&unchecked((int)(witness.Sequence-s.LastPlayerPoseSequence))<0)return;
            // Pose is normally unreliable and may arrive on either side of this
            // reliable report. Retain at most one exact, newest support witness.
            if(f.Pending.HasValue&&unchecked((int)(witness.Sequence-f.Pending.Value.Sequence))<0)return;
            f.Pending=witness;
            TryCommitFreeBodySupport(s);
        }

        private void TryCommitFreeBodySupport(WorldClientSession s)
        {
            var f=s.AdminFreeBodyFlight;
            if(f==null||!f.Matches(s,Database.WorldEpoch)||!f.HasAcceptedPose||!s.HasPlayerPoseSequence||!s.HasMirrorPose||!f.Pending.HasValue)return;
            var w=f.Pending.Value;
            int order=unchecked((int)(s.LastPlayerPoseSequence-w.Sequence));
            if(order<0)return;
            f.Pending=null;
            // Reuse only an actually accepted ordinary pose, not coordinates
            // supplied by the control, and never an old frame/route.
            if(order!=0||w.Boat!=s.AboardBoatIndex||!Database.Players.TryGetValue(s.PlayerId,out var p))return;
            if(w.Boat!=0)
            {
                if(!Database.TryGetVesselByBoatIndex(w.Boat,out var vessel)||vessel.IsStored||
                    vessel.VesselId!=s.MirrorPoseVessel||vessel.Generation!=s.MirrorPoseGeneration)return;
                p.SupportKind=SupportAnchorKind.Vessel;p.SupportVesselId=vessel.VesselId;p.SupportBoatIndex=w.Boat;
            }
            else
            {
                if(s.MirrorPoseVessel!=Guid.Empty)return;
                p.SupportKind=SupportAnchorKind.Shore;p.SupportVesselId=Guid.Empty;p.SupportBoatIndex=0;
            }
            p.SupportPos=s.MirrorPose;p.SupportRot=s.AdminLastFreeBodyPoseRot;
            if(!w.Stop)return;
            s.AdminFreeBodyFlight=null;_freeBodyPilots.Remove(s);
            s.AdminBodyReleasedOp=w.Token;s.AdminBodyReleasedEpoch=w.Epoch;
            SendFreeBodyReleased(s,w);
        }
        private void SendFreeBodyReleased(WorldClientSession s,AdminFreeFlightSupport w)=>
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.Released,Payload=AdminBodyFlightWire.End(w.Token,w.Link,w.Epoch).Payload});
    }
}
