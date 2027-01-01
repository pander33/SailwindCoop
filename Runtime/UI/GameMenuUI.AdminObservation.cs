using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private enum ObservePage : byte { Root, Map, Inspect }
        private ObservePage _observePage;
        private bool _observeCharacter;
        private AdminObservationKind _observeKind;
        private ushort _observeServerPage;
        private int _observeListPage;
        private readonly AdminObservationReadFence _observePending = new AdminObservationReadFence();
        private Guid _observeRequest => _observePending.Id;
        private AdminObservationMap _observeMap;
        private AdminObservationEntry _observeSelected;
        private AdminObservationEntry _observeDetail;
        private string _observeStatus="";
        private float _observeReceivedAt;

        partial void RegisterAdminObservationPages(List<AdminPage> pages)
        {
            pages.Add(new AdminPage("Observe camera", "observe.camera", BuildObserve, reset:ResetObserve, back:BackObserve,section:AdminWindowSection.Observe));
        }
        private void ResetObserve()
        {
            _observePage=ObservePage.Root;_observeServerPage=0;_observeListPage=0;_observePending.Clear();
            _observeMap=null;_observeSelected=null;_observeDetail=null;_observeStatus="";ResetBodyPage();
        }
        private bool BackObserve()
        {
            if(_observePage==ObservePage.Root)return false;
            if(_observePage==ObservePage.Inspect)
            { _observePage=ObservePage.Map;_observeSelected=null;_observeDetail=null;_observePending.Clear();_observeStatus=""; }
            else ResetObserve();
            return true;
        }
        private void EnterObserveMap(AdminObservationKind kind)
        {
            _observePage=ObservePage.Map;_observeKind=kind;_observeServerPage=0;_observeListPage=0;_observeMap=null;_observePending.Clear();
            RequestObserveMap();
        }
        private void RequestObserveMap()
        {
            if(_observePage!=ObservePage.Map)return;
            _observeMap=null;_observeListPage=0;
            SendObserve("observe.map",AdminObservationWire.EncodeQuery(new AdminObservationQuery { Kind=_observeKind, Page=_observeServerPage }));
        }
        private void EnterObserveDetail(AdminObservationEntry row)
        {
            _observePage=ObservePage.Inspect;_observeSelected=row;_observeDetail=null;_observePending.Clear();
            RequestObserveDetail();
        }
        private void RequestObserveDetail()
        {
            if(_observeSelected==null)return;
            _observeDetail=null;
            SendObserve("observe.inspect",AdminObservationWire.EncodeTarget(_observeSelected));
        }
        private void SendObserve(string action,byte[] payload)
        {
            _observePending.Clear();
            var client=_coop.Dedicated?.AdminWorkbench;
            var id=Guid.NewGuid();
            if(client==null||!client.HasAction(action)||!client.Send(new AdminWorkbenchRequest{RequestId=id,Phase=AdminWorkbenchPhase.Query,ActionId=action,Payload=payload}))
            {_observeStatus="Request unavailable. Refresh to retry.";Refresh();return;}
            _observePending.Begin(id,Time.realtimeSinceStartup);_observeStatus="Reading world snapshot...";Refresh();
        }
        private void TakeObserveReply()
        {
            var client=_coop.Dedicated?.AdminWorkbench;
            if(_observeRequest==Guid.Empty)return;
            if(client==null||!client.TryTake(_observeRequest,out var reply)){
                if(_observePending.Expire(Time.realtimeSinceStartup))_observeStatus="No snapshot reply. Refresh to retry.";
                return;
            }
            _observePending.Clear();
            if(reply.Code!=AdminWorkbenchCode.Ok||!AdminObservationWire.TryReadMap(reply.Payload,out var result))
            {_observeStatus=reply.Code==AdminWorkbenchCode.Conflict?"Target changed. Return and refresh.":"Snapshot unavailable. Refresh to retry.";return;}
            if(_observePage==ObservePage.Map&&reply.ActionId=="observe.map")
            {
                foreach(var e in result.Entries)if(e.Kind!=_observeKind){_observeStatus="Unexpected snapshot kind.";return;}
                _observeMap=result;
            }
            else if(_observePage==ObservePage.Inspect&&reply.ActionId=="observe.inspect"&&result.Entries.Length==1&&MatchesSelected(result.Entries[0]))_observeDetail=result.Entries[0];
            else {_observeStatus="Unexpected snapshot target.";return;}
            _observeReceivedAt=Time.unscaledTime;_observeStatus="";
        }
        private bool MatchesSelected(AdminObservationEntry e)
        {
            var selected=_observeSelected;
            if(selected==null||selected.Kind!=e.Kind)return false;
            if(e.Kind==AdminObservationKind.Player)return selected.Id==e.Id&&selected.NetId==e.NetId;
            if(e.Kind==AdminObservationKind.Vessel)return selected.Id==e.Id&&selected.BoatIndex==e.BoatIndex&&selected.Generation==e.Generation;
            return selected.BubbleId==e.BubbleId&&selected.Epoch==e.Epoch;
        }
        private string BuildObserve(List<Entry> rows,out Entry primary)
        {
            primary=default;
            TakeObserveReply();
            if(_observePage==ObservePage.Root)
            {
                var c=_coop.Dedicated?.AdminWorkbench;
                if(!_adminWindowOpen && c?.HasAction(AdminFreeBodyFlightWire.Fly)==true)
                {
                    if(_coop.AdminFreeBodyDetached)_observeCharacter=true;
                    Entry toggle=AdminEntry("Mode: "+(_observeCharacter?"Character":"Camera")+" (switch)","observe.camera",()=>{
                        if(_coop.AdminBodyFlightActive)_coop.FreeBodyAdmin.Stop("Character flight disabled.");
                        if(_coop.AdminBodyFlightActive||_coop.AdminObservationInputBlocked)return;
                        ResetBodyPage();_observeCharacter=!_observeCharacter;Refresh();
                    });
                    if(_observeCharacter)
                    {
                        string info=BuildBodyPage(rows,out primary);
                        if(!string.IsNullOrEmpty(primary.Label))rows.Insert(0,primary);
                        primary=toggle;
                        return info;
                    }
                    primary=toggle;
                }
                else _observeCharacter=false;
                var camera=_coop.AdminObservation;
                rows.Add(AdminEntry("Start free camera", "observe.camera", ()=>CloseAdminMenuToGame(()=>{
                    if(!camera.TryStartFree())_coop.NotifyAdminObservation(camera.Status);
                }), AdminObservationInputPatches.Ready&&!_coop.AdminBodyFlightActive));
                rows.Add(AdminEntry("Players", "observe.map", ()=>EnterObserveMap(AdminObservationKind.Player)));
                rows.Add(AdminEntry("Vessels", "observe.map", ()=>EnterObserveMap(AdminObservationKind.Vessel)));
                rows.Add(AdminEntry("Bubbles", "observe.map", ()=>EnterObserveMap(AdminObservationKind.Bubble)));
                rows.Add(AdminEntry("Speed " + camera.Speed.ToString("0")+" m/s (change)", "observe.camera", ()=>{
                    float speed=camera.Speed;camera.SetSpeed(speed<10?15:speed<20?30:speed<45?60:6);Refresh();
                }));
                return AdminObservationInputPatches.Ready?"Camera only. Body and voice stay in place.\n500 m local view; extra render pass.\nEsc returns.":"Native camera input is unavailable. World overview still available.";
            }
            if(_observePage==ObservePage.Map)
            {
                var entries=new List<Entry>();
                if(_observeMap!=null)
                {
                    foreach(var row in _observeMap.Entries)
                    {
                        string label=CleanObserveName(row.Name)+" - "+ShortSource(row.Source);
                        entries.Add(AdminWindowRecord(AdminEntry(label,"observe.inspect",()=>EnterObserveDetail(row)),row.Kind.ToString()));
                    }
                    if(_observeMap.More) entries.Add(AdminEntry("Next world page", "observe.map", ()=>{_observeServerPage++;RequestObserveMap();}));
                }
                if(_observeServerPage>0)entries.Add(AdminEntry("Previous world page", "observe.map", ()=>{_observeServerPage--;RequestObserveMap();}));
                entries.Add(AdminEntry("Refresh snapshot", "observe.map", RequestObserveMap,_observeRequest==Guid.Empty));
                PaginateEntries(entries,rows,ref _observeListPage,delta=>{_observeListPage+=delta;Refresh();});
                return _observeKind+" - world page "+(_observeServerPage+1)+"\n"+(_observeMap==null?_observeStatus:"Snapshot "+Age()+"s old. Select to inspect.");
            }
            if(_observeDetail==null)
            {
                rows.Add(AdminEntry("Refresh target", "observe.inspect", RequestObserveDetail,_observeRequest==Guid.Empty));
                return _observeStatus;
            }
            var detail=_observeDetail;
            bool localLive=detail.Source==AdminObservationSource.LocalLive&&detail.Kind!=AdminObservationKind.Bubble;
            bool live=AdminObservationInputPatches.Ready&&localLive;
            // Revalidate the exact ID plus actual loaded target on entry and every camera frame.
            if(live)
            {
                rows.Add(AdminEntry("Follow", "observe.camera", ()=>CloseAdminMenuToGame(()=>{
                    var camera=_coop.AdminObservation;if(!camera.TryObserve(detail,false))_coop.NotifyAdminObservation(camera.Status);
                })));
                rows.Add(AdminEntry("Orbit", "observe.camera", ()=>CloseAdminMenuToGame(()=>{
                    var camera=_coop.AdminObservation;if(!camera.TryObserve(detail,true))_coop.NotifyAdminObservation(camera.Status);
                })));
            }
            if(_coop.Dedicated.AdminWorkbench.HasAction("inspect.target")) primary=AdminEntry("Inspect state","inspect.target",()=>OpenInspectMapTarget(detail));
            else primary=AdminEntry("Refresh target","observe.inspect",RequestObserveDetail,_observeRequest==Guid.Empty);
            string coordinates=string.Format(System.Globalization.CultureInfo.InvariantCulture,"X {0:0} Y {1:0} Z {2:0}",detail.X,detail.Y,detail.Z);
            string id=detail.Kind==AdminObservationKind.Bubble ? "Members "+detail.Count+" / leader #"+detail.NetId :
                detail.Kind==AdminObservationKind.Vessel ? "Hull #"+detail.BoatIndex+" / generation "+detail.Generation : "Peer #"+detail.NetId;
            return CleanObserveName(detail.Name)+"\n"+ShortSource(detail.Source)+" - "+Age()+"s old\n"+coordinates+"\n"+id+"\nBubble #"+detail.BubbleId+" / epoch "+detail.Epoch+(detail.Id==Guid.Empty?"":"\nID "+detail.Id.ToString("N"))+
                "\n"+(live?"Local render must also be loaded.":localLive?"Native camera input unavailable.":"Metadata only; no remote simulation loaded.");
        }
        private string Age()=>Mathf.Max(0,Time.unscaledTime-_observeReceivedAt).ToString("0");
        private static string CleanObserveName(string value)
        {
            string clean=(value??"").Replace("<","").Replace(">","");
            if(clean.Length<=22)return clean;int n=char.IsHighSurrogate(clean[20])?20:21;return clean.Substring(0,n)+"...";
        }
        private static string ShortSource(AdminObservationSource source)
        {
            switch(source){
                case AdminObservationSource.LocalLive:return "Local live";
                case AdminObservationSource.RemoteLive:return "Remote metadata";
                case AdminObservationSource.Horizon:return "Horizon proxy";
                case AdminObservationSource.Prewarm:return "Prewarm";
                default:return "Last known";
            }
        }
    }
}
