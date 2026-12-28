using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private AdminTargetRef? _inspectTarget;
        private AdminInspectSnapshot _inspectSnapshot;
        private readonly AdminObservationReadFence _inspectPending=new AdminObservationReadFence();
        private string _inspectNotice="";
        private float _inspectReceivedAt, _inspectNextAt;
        private bool _inspectDetail, _inspectMore;
        private string _inspectLocal="";
        private bool _inspectLocalRevisionMatches;

        // Receiver must still perform the domain's Prepare/Apply checks. Never return an
        // unconfirmed local raycast ID or a target from a different admin view.
        private AdminTargetRef? AdminInspectSelection =>
            _inspectSnapshot!=null&&_inspectDetail&&MatchesAdminScope(_adminScope)&&
            Time.realtimeSinceStartup-_inspectReceivedAt<=3f ? _inspectSnapshot.Target : (AdminTargetRef?)null;

        partial void RegisterAdminInspectorPages(List<AdminPage> pages) =>
            pages.Add(new AdminPage("Inspect","inspect.target",BuildInspect,ResetInspect,OpenInspect,BackInspect,AdminWindowSection.Objects));

        private void ResetInspect()
        {
            _inspectTarget=null;_inspectSnapshot=null;_inspectPending.Clear();_inspectDetail=false;_inspectMore=false;
            _inspectNotice="";_inspectLocal="";_inspectLocalRevisionMatches=false;_inspectNextAt=0;
        }
        private void OpenInspect()
        {
            ResetInspect();
            if(_coop.AdminObservation.TakeInspectionSelection(out var t)) {_inspectTarget=t;_inspectDetail=true;}
        }
        private bool BackInspect()
        {
            if(!_inspectDetail)return false;
            ResetInspect();return true;
        }

        private void SelectInspect(AdminTargetRef target)
        {
            _inspectTarget=target;_inspectDetail=true;_inspectSnapshot=null;_inspectPending.Clear();_inspectNextAt=0;
            Refresh();
        }

        private void OpenInspectMapTarget(AdminObservationEntry row)
        {
            var session=AdminWorldSession();
            if(row==null||session==null||!Guid.TryParse(session.WorldId,out var world)||
                !session.AdminWorkbench.HasAction("inspect.target"))return;
            AdminTargetRef t= row.Kind==AdminObservationKind.Vessel
                ?new AdminTargetRef(AdminTargetKind.Vessel,world,session.WorldEpoch,id:row.Id,boatIndex:row.BoatIndex,
                    generation:row.Generation,vesselId:row.Id)
                :row.Kind==AdminObservationKind.Player
                    ?new AdminTargetRef(AdminTargetKind.Player,world,session.WorldEpoch,id:row.Id,numericId:row.NetId)
                    :new AdminTargetRef(AdminTargetKind.Bubble,world,session.WorldEpoch,numericId:row.BubbleId,
                        bubbleId:row.BubbleId,bubbleEpoch:row.Epoch);
            if(!t.IsValid)return;
            var page=AdminPages.Find(p=>p.RequiredActionId=="inspect.target");
            if(page==null)return;
            _coop.AdminObservation.TakeInspectionSelection(out _);
            OpenAdminLeaf(page);
            if(ReferenceEquals(_adminPage,page))SelectInspect(t);
        }

        private void ReadInspect()
        {
            var session=AdminWorldSession();
            if(session==null||!_inspectTarget.HasValue||!session.AdminWorkbench.HasAction("inspect.target"))return;
            float now=Time.realtimeSinceStartup;
            var client=session.AdminWorkbench;
            if(_inspectPending.Id!=Guid.Empty)
            {
                if(client.TryTake(_inspectPending.Id,out var reply))
                {
                    _inspectPending.Clear();
                    if(reply.Code==AdminWorkbenchCode.Ok&&reply.ActionId=="inspect.target"&&
                        AdminInspectWire.TryRead(reply.Payload,out var snap)&&AdminInspectWire.SameTarget(_inspectTarget.Value,snap.Target))
                    {
                        _inspectSnapshot=snap;_inspectTarget=snap.Target;_inspectReceivedAt=now;_inspectNotice="";
                        _inspectLocal=DescribeInspectLocal(snap,session,out _);
                        _inspectLocalRevisionMatches=snap.Target.Kind!=AdminTargetKind.Item || session.ItemLedger.TryGet(snap.Target.NumericId,out var row)&&row.Revision==snap.Target.Revision;
                    }
                    else
                    {
                        _inspectSnapshot=null; _inspectLocal="";_inspectLocalRevisionMatches=false;
                        _inspectNotice=reply.Code==AdminWorkbenchCode.Conflict?"Target changed. Select again.":"Snapshot unavailable.";
                        if(reply.Code==AdminWorkbenchCode.Conflict)_inspectTarget=null;
                    }
                }
                else if(_inspectPending.Expire(now))
                {
                    _inspectSnapshot=null;_inspectLocal="";_inspectLocalRevisionMatches=false;_inspectNotice="No server reply.";
                }
            }
            if(!_inspectTarget.HasValue||_inspectPending.Id!=Guid.Empty||now<_inspectNextAt)return;
            _inspectNextAt=now+1;
            var id=Guid.NewGuid();
            if(client.Send(new AdminWorkbenchRequest{RequestId=id,Phase=AdminWorkbenchPhase.Query,
                ActionId="inspect.target",Payload=_inspectTarget.Value.Encode()}))
            {
                _inspectPending.Begin(id,now);
                if(_inspectSnapshot==null)_inspectNotice="Reading current state...";
            }
            else _inspectNotice="Request unavailable.";
        }

        private string BuildInspect(List<Entry> rows,out Entry primary)
        {
            primary=default;
            if(!_inspectDetail)
            {
                rows.Add(AdminEntry("Select in 3D","inspect.target",()=>CloseAdminMenuToGame(()=>{
                    var camera=_coop.AdminObservation; camera.BeginInspection();
                    if(!camera.IsActive)_coop.NotifyAdminObservation(camera.Status);
                }),AdminObservationInputPatches.Ready&&_coop.Dedicated.AdminWorkbench.HasAction("observe.camera")));
                var a=_coop.Authority;
                rows.Add(AdminEntry("Current bubble","inspect.target",()=>{
                    var s=AdminWorldSession();
                    if(s!=null&&a!=null&&a.HasBubbleAssignment&&Guid.TryParse(s.WorldId,out var world))
                        SelectInspect(new AdminTargetRef(AdminTargetKind.Bubble,world,s.WorldEpoch,numericId:a.ActiveBubbleId,
                            bubbleId:a.ActiveBubbleId,bubbleEpoch:a.ActiveBubbleEpoch));
                },a!=null&&a.HasBubbleAssignment));
                return "Pick with I in the free camera.\nFor distant targets, use Observe & fly / map.\nNo world changes.";
            }
            ReadInspect();
            if(_inspectSnapshot==null)
                return _inspectNotice;
            float age=Time.realtimeSinceStartup-_inspectReceivedAt;
            if(age>3f)return "Snapshot stale. Waiting for the server.";
            var d=_inspectSnapshot; var t=d.Target;
            rows.Add(AdminEntry("Copy snapshot","inspect.target",()=>{
                if(AdminInspectSelection.HasValue&&AdminWorldSession() is DedicatedClientSession live)
                    GUIUtility.systemCopyBuffer=FormatInspectReport(_inspectSnapshot,live,DescribeInspectLocal(_inspectSnapshot,live,out _));
            }));
            if(t.Kind==AdminTargetKind.Item && _coop.Dedicated.AdminWorkbench.HasAction("objects.edit.pose")&&
                (t.PrefabIndex==166||t.PrefabIndex>=115&&t.PrefabIndex<=119)&&d.Frame!=InspectFrame.None&&
                t.LifecycleRevision!=0 && _inspectLocalRevisionMatches && _inspectLocal.StartsWith("My item visual",StringComparison.Ordinal))
                rows.Add(AdminEntry("World editor","objects.edit.pose",()=>{
                    var selection=AdminInspectSelection;
                    if(selection.HasValue) InspectOpenEditor(selection.Value);
                }));
            primary=AdminEntry(_inspectMore?"Summary":"Details","inspect.target",()=>{_inspectMore=!_inspectMore;Refresh();});
            if(_inspectMore)
            {
                if(t.Kind==AdminTargetKind.Bubble)
                    return "Current cluster membership (not a physical boundary).\nPeers "+string.Join(", ",d.Members)+
                        (d.MemberCount>d.Members.Length?" ...":"")+"\nMerge 900-1100m; split >1350m / 10s\nPrewarm 2400/2800m; horizon 6500/7500m\nHard links can change membership.\nRemote areas are map metadata only.";
                string targetId=t.Kind==AdminTargetKind.Vessel||t.Kind==AdminTargetKind.Player?t.Id.ToString("N"):t.NumericId.ToString();
                return "ID "+targetId+"\n"+(d.Owner==Guid.Empty?"Owner unavailable":"Owner "+d.Owner.ToString("N"))+
                    "\n"+(d.Holder==Guid.Empty?"No recorded holder":"Holder "+d.Holder.ToString("N"))+
                    "\nParent #"+d.Parent+" / support #"+t.BoatIndex+"\nProvider "+(string.IsNullOrEmpty(d.Provider)?"n/a":d.Provider)+" / source "+d.Source+
                    "\nRTT "+(d.PingMs<0?"n/a":d.PingMs+"ms")+" / jitter "+(d.JitterMs<0?"n/a":d.JitterMs.ToString("0.0",CultureInfo.InvariantCulture)+"ms");
            }
            // Native detail body supports a compact caption. Exact IDs, owner, revisions,
            // support, current metrics and all details are available on a second local page.
            string identity=t.Kind==AdminTargetKind.Item?"Item #"+t.NumericId+" / prefab "+t.PrefabIndex:
                t.Kind==AdminTargetKind.Vessel?"Hull #"+t.BoatIndex+" / gen "+t.Generation:
                t.Kind==AdminTargetKind.Player?"Player #"+t.NumericId:"Bubble #"+t.BubbleId;
            string authority="Bubble "+t.BubbleId+"/"+t.BubbleEpoch+" leader "+t.LeaderNetId+
                (d.Handover?" | handover":d.Writer!=0?" | writer "+d.Writer:" | writer unknown");
            string frame=d.Frame==InspectFrame.None?"Position unavailable":(t.Kind==AdminTargetKind.Player&&d.Writer==0?"Last known composed "+d.Frame:d.Frame.ToString())+" "+InspectXYZ(d.X,d.Y,d.Z);
            return (string.IsNullOrEmpty(d.Name)?identity:CleanObserveName(d.Name)+" / "+identity)+"\n"+authority+"\nServer "+frame+"\n"+
                (d.AgeMs<0?"Pose age unavailable":(d.AgeBasis+" age "+(d.AgeMs/1000f).ToString("0.0",CultureInfo.InvariantCulture)+"s"+(d.AgeMs>5000?" stale":"")))+
                "\n"+_inspectLocal+"\n"+(t.Kind==AdminTargetKind.Bubble?
                    "Players "+d.MemberCount+" / boats "+d.SimulatedCount+" / prewarm "+d.PrewarmCount+" / horizon "+d.HorizonCount:
                    "Revision "+t.Revision+" / life "+t.LifecycleRevision);
        }

        private static string InspectXYZ(float x,float y,float z)=>string.Format(CultureInfo.InvariantCulture,"{0:0.0}, {1:0.0}, {2:0.0}",x,y,z);

        private string DescribeInspectLocal(AdminInspectSnapshot s,DedicatedClientSession session,out string redacted)
        {
            redacted="My client: not loaded / not measured.";
            if(!CoordSpace.Ready||CoordSpace.ShiftingThisFrame)return redacted;
            var t=s.Target;
            var authority=_coop.Authority;
            if(t.BubbleId!=0&&(authority==null||!authority.HasBubbleAssignment||authority.ActiveBubbleId!=t.BubbleId||authority.ActiveBubbleEpoch!=t.BubbleEpoch))return redacted;
            Transform target=null;
            if(t.Kind==AdminTargetKind.Item)
            {
                if(!session.ItemLedger.IsLive(t.NumericId)||!session.ItemLedger.TryGet(t.NumericId,out var row))return redacted;
                var item=_coop.Items.FindSharedItem((int)t.NumericId,t.PrefabIndex);
                if(item==null||!item.gameObject.activeInHierarchy)return redacted;
                target=item.transform;
                Vector3 p;
                if(s.Frame==InspectFrame.VesselBody&&item.currentActualBoat!=null&&BoatLocator.IndexOf(item.currentActualBoat)==t.BoatIndex&&
                    session.Bubbles.TryGetKnownVesselState(t.BoatIndex,out var v)&&v.VesselId==t.VesselId&&v.Generation==t.Generation&&
                    item.currentActualBoat.parent!=null)
                    p=item.currentActualBoat.parent.InverseTransformPoint(target.position);
                else if(s.Frame==InspectFrame.Real&&item.currentActualBoat==null)p=CoordSpace.LocalToReal(target.position);
                else {redacted="My item loaded; frame differs. Rev "+row.Revision;return redacted;}
                redacted="My item visual "+InspectXYZ(p.x,p.y,p.z)+" / rev "+row.Revision;return redacted;
            }
            if(t.Kind==AdminTargetKind.Player)
            {
                if(session.AssignedNetId==t.NumericId&&session.PlayerId==t.Id)target=_coop.Players.LocalPlayerBody;
                else
                {
                    bool match=false;
                    var online=session.LatestCrewRoster?.OnlinePlayers;
                    if(online!=null)foreach(var p in online)if(p!=null&&p.NetId==t.NumericId&&p.PlayerId==t.Id){match=true;break;}
                    if(match)_coop.Players.TryGetObservationAvatar(t.NumericId,out target);
                }
            }
            else if(t.Kind==AdminTargetKind.Vessel)
            {
                var a=_coop.Authority;
                if(a==null||a.IsServerBoatFenced(t.BoatIndex)||
                    !a.SimulatesBoat(t.BoatIndex)&&!a.DrivesRemoteBoat(t.BoatIndex)||
                    !session.Bubbles.TryGetKnownVesselState(t.BoatIndex,out var v)||v.VesselId!=t.Id||v.Generation!=t.Generation)return redacted;
                var hull=BoatLocator.FindByIndex(t.BoatIndex);
                if(hull!=null)target=hull.parent; // server uses body position
            }
            if(target==null||!target.gameObject.activeInHierarchy)return redacted;
            var real=CoordSpace.LocalToReal(target.position);
            redacted="My visual "+InspectXYZ(real.x,real.y,real.z);return redacted;
        }

        private string FormatInspectReport(AdminInspectSnapshot s,DedicatedClientSession session,string local)
        {
            // Fixed schema, no GUIDs, account names, IDs, private strings or logs. Numeric
            // identifiers needed to compare state and support are represented by kind/revisions only.
            var t=s.Target;
            var probe=session.LinkProbeStatus;
            string rtt=_coop.SessionClock.HasSample?_coop.SessionClock.RttMs.ToString("0.0",CultureInfo.InvariantCulture)+" ms":"unavailable";
            return "SailwindCoop "+Plugin.Version+" / protocol "+Protocol.Version+"\n"+
                "Inspect current state | "+(_coop.EmbeddedHost!=null&&_coop.EmbeddedHost.IsRunning?"Embedded":"WorldServer")+
                "\nTarget "+t.Kind+" // prefab "+t.PrefabIndex+" // generation "+t.Generation+
                "\nRevision "+t.Revision+" / lifecycle "+t.LifecycleRevision+" / pose epoch "+t.PoseEpoch+
                "\nServer source "+s.Source+" / frame "+s.Frame+" / age ms "+s.AgeMs+" / "+s.AgeBasis+
                "\nServer "+(s.Frame==InspectFrame.None?"unavailable":InspectXYZ(s.X,s.Y,s.Z))+
                "\n"+local+"\n"+(t.Kind==AdminTargetKind.Player&&s.Writer==0?"Composed world pose: no shared receipt or single producer.":"Writer known: "+(s.Writer!=0))+"; handover: "+s.Handover+
                "\nRemote leader independent pose: unavailable; server is last accepted record."+
                "\nReader RTT "+rtt+"; timely probes checked "+probe.Checked+", unanswered "+probe.Unanswered+
                " (not UDP loss). Server RTT "+(s.PingMs<0?"unavailable":s.PingMs+" ms")+
                " / jitter "+(s.JitterMs<0?"unavailable":s.JitterMs.ToString("0.0",CultureInfo.InvariantCulture)+" ms")+
                " / link samples "+s.LinkSamples+
                "\nServer configured TPS "+s.ConfiguredTps+"; local current UI frame "+(Time.unscaledDeltaTime*1000f).ToString("0.0",CultureInfo.InvariantCulture)+" ms (not remote FPS)"+
                "\nBubble members "+s.MemberCount+"; simulated "+s.SimulatedCount+
                "; prewarm "+s.PrewarmCount+"; horizon "+s.HorizonCount+
                "\nNo clock alignment or desync verdict. Snapshot only.";
        }
    }
}
