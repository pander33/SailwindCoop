using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // This entitlement only controls the administrator's local native mover. Ordinary
    // pose, gameplay, producer, clustering and vessel lease lanes remain unchanged.
    public readonly struct AdminFlightGuestSupport
    {
        internal readonly SupportAnchorKind Kind;
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly UnityEngine.Vector3 Pos;
        internal AdminFlightGuestSupport(PlayerRecord p)
        {Kind=p.SupportKind;Vessel=p.SupportVesselId;Boat=p.SupportBoatIndex;Pos=p.SupportPos;}
    }

    internal sealed class AdminFreeBodyFlightLease
    {
        internal readonly Guid Token,Player;
        internal readonly uint Link,PoseEpoch;
        internal readonly ulong World;
        internal readonly bool Noclip;
        internal bool Recalled;
        internal AdminFreeFlightSupport? Pending;
        // Bounded transient packet rendezvous: only ordinal/support identity,
        // never pose history/data. No allocation or work for ordinary sessions.
        private readonly AcceptedSupport[] _accepted=new AcceptedSupport[64];
        private int _next,_count;
        private readonly struct AcceptedSupport
        {
            internal readonly uint Sequence,Generation;
            internal readonly ushort Boat;
            internal readonly Guid Vessel;
            internal AcceptedSupport(WorldClientSession s)
            {Sequence=s.LastPlayerPoseSequence;Boat=s.AboardBoatIndex;Vessel=s.MirrorPoseVessel;Generation=s.MirrorPoseGeneration;}
        }
        internal void Remember(WorldClientSession s)
        {
            _accepted[_next]=new AcceptedSupport(s);_next=(_next+1)%_accepted.Length;
            if(_count<_accepted.Length)_count++;
        }
        internal bool Accepted(AdminFreeFlightSupport w,out Guid vessel,out uint generation)
        {
            vessel=Guid.Empty;generation=0;
            for(int i=1;i<=_count;i++)
            {
                var a=_accepted[(_next-i+_accepted.Length)%_accepted.Length];
                if(a.Sequence!=w.Sequence)continue;
                if(a.Boat!=w.Boat)return false;
                vessel=a.Vessel;generation=a.Generation;return true;
            }
            return false;
        }
        // Only a first joining guest may need the old safe point. The actor's
        // real pose, gameplay support, checkpoint, and reconnect stay ordinary.
        internal readonly AdminFlightGuestSupport GuestSupport;
        internal AdminFreeBodyFlightLease(Guid token,WorldClientSession s,ulong world,bool noclip,AdminFlightGuestSupport guestSupport)
        {Token=token;Player=s.PlayerId;Link=s.SessionId;PoseEpoch=s.PlayerPoseEpoch;World=world;Noclip=noclip;GuestSupport=guestSupport;}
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
            internal bool GuestSupportProven;
            internal AdminFlightGuestSupport GuestSupport;
        }

        private AdminWorkbenchPrepared PrepareFreeBodyFlight(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(AdminLabFence.IsLab(Database)||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||
                !AdminFreeBodyFlightWire.IsAction(req.ActionId)||(req.Payload.Length!=0&&req.Payload.Length!=12))
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Administrator flight unavailable."));
            if(s.AdminDirectTeleportPending)
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Wait for your pending admin teleport to finish."));
            bool guestSafe=AdminBodyFlightWire.TryPoint(req.Payload,out var real)&&s.HasPlayerPoseSequence&&s.HasMirrorPose&&
                !s.IsRelocating&&(s.Routing.RealPos-real).sqrMagnitude<=4f&&Database.Players.TryGetValue(s.PlayerId,out var support);
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                req.ActionId==AdminFreeBodyFlightWire.Noclip?"Enable noclip Character flight? Home stops flying where you are.":
                "Enable Character flight with collisions? Home stops flying where you are."),
                new FreeFlightPreview{Actor=s,Player=s.PlayerId,Epoch=s.PlayerPoseEpoch,World=Database.WorldEpoch,Action=req.ActionId,
                    GuestSupportProven=guestSafe,GuestSupport=guestSafe?new AdminFlightGuestSupport(Database.Players[s.PlayerId]):default});
        }
        private AdminWorkbenchReply ApplyFreeBodyFlight(WorldClientSession s,AdminWorkbenchRequest req,object saved)
        {
            if(AdminLabFence.IsLab(Database)||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||
                !AdminFreeBodyFlightWire.IsAction(req.ActionId))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Administrator flight unavailable.");
            if(s.AdminDirectTeleportPending)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Wait for your pending admin teleport to finish.");
            if(!(saved is FreeFlightPreview p)||!ReferenceEquals(p.Actor,s)||p.Player!=s.PlayerId||
                p.World!=Database.WorldEpoch||p.Epoch!=s.PlayerPoseEpoch||p.Action!=req.ActionId||req.OperationId==Guid.Empty)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"The session or native relocation changed.");
            // The new exact operation supersedes another grant on the same actor
            // (including a lost response). Old stop/landing messages cannot clear it.
            if(!Database.Players.TryGetValue(s.PlayerId,out var pRecord))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player record changed.");
            bool sameGround=p.GuestSupportProven&&p.GuestSupport.Kind==pRecord.SupportKind&&
                p.GuestSupport.Vessel==pRecord.SupportVesselId&&p.GuestSupport.Boat==pRecord.SupportBoatIndex&&
                (p.GuestSupport.Pos-pRecord.SupportPos).sqrMagnitude<=4f;
            // Never assume a WORLD record is grounded: reconnecting from a
            // legitimate airborne save is also WORLD. Unknown -> surveyed pier.
            var guestSupport=sameGround?p.GuestSupport:FreeBodySupportHeld(s)?s.AdminFreeBodyFlight.GuestSupport:default;
            s.AdminFreeBodyFlight=new AdminFreeBodyFlightLease(req.OperationId,s,Database.WorldEpoch,
                req.ActionId==AdminFreeBodyFlightWire.Noclip,guestSupport);
            s.AdminFreeBodyUsed=true;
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
                if(!f.Recalled&&(!same||ResolveWorkbenchRole(s)<AdminWorkbenchRole.Operator||IsDraining))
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
            if(!witness.Stop)return; // Only actual native touchdown retires the guest fallback.
            // Pose is normally unreliable and may arrive on either side of this
            // reliable report. Retain at most one exact, newest support witness.
            if(f.Accepted(witness,out _,out _)){CommitFreeBodySupport(s,f,witness);return;}
            if(s.HasPlayerPoseSequence&&unchecked((int)(witness.Sequence-s.LastPlayerPoseSequence))<=0)return;
            if(f.Pending.HasValue&&unchecked((int)(witness.Sequence-f.Pending.Value.Sequence))<0)return;
            f.Pending=witness;
            TryCommitFreeBodySupport(s);
        }

        private void TryCommitFreeBodySupport(WorldClientSession s)
        {
            var f=s.AdminFreeBodyFlight;
            if(f==null||!f.Matches(s,Database.WorldEpoch)||!s.HasPlayerPoseSequence||!s.HasMirrorPose||!f.Pending.HasValue)return;
            var w=f.Pending.Value;
            int order=unchecked((int)(s.LastPlayerPoseSequence-w.Sequence));
            if(order<0)return;
            f.Pending=null;
            CommitFreeBodySupport(s,f,w);
        }
        private void CommitFreeBodySupport(WorldClientSession s,AdminFreeBodyFlightLease f,AdminFreeFlightSupport w)
        {
            // Only match an exact accepted ordinary frame. A delayed reliable
            // report may trail newer poses; this does not replay or write any pose.
            if(!f.Accepted(w,out var vesselId,out var generation))return;
            if(w.Boat!=0&&(!Database.TryGetVesselByBoatIndex(w.Boat,out var vessel)||vessel.IsStored||
                vessel.VesselId!=vesselId||vessel.Generation!=generation))return;
            if(w.Boat==0&&vesselId!=Guid.Empty)return;
            s.AdminFreeBodyFlight=null;_freeBodyPilots.Remove(s);
            s.AdminBodyReleasedOp=w.Token;s.AdminBodyReleasedEpoch=w.Epoch;
            SendFreeBodyReleased(s,w);
        }
        private void SendFreeBodyReleased(WorldClientSession s,AdminFreeFlightSupport w)=>
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.Released,Payload=AdminBodyFlightWire.End(w.Token,w.Link,w.Epoch).Payload});
    }
}
