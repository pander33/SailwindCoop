using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private Guid _bodyRequest;
        private string _bodyPageStatus;
        private float _bodyPageUntil;
        private AdminWorkbenchReply _bodyPreview;
        partial void RegisterAdminBodyPages(List<AdminPage> pages) =>
            pages.Add(new AdminPage("Fly body (LAB)",AdminBodyFlightWire.Fly,BuildBodyPage,ResetBodyPage));
        private void ResetBodyPage(){_bodyRequest=Guid.Empty;_bodyPageStatus=null;_bodyPreview=null;}
        private void PreviewBody(string action)
        {
            var c=_coop.Dedicated?.AdminWorkbench;
            bool free=AdminFreeBodyFlightWire.IsAction(action);
            if(_coop.AdminBodyFlightActive||_coop.AdminObservationInputBlocked||_coop.Dedicated?.AdminTeleportInFlight==true||_bodyRequest!=Guid.Empty||c?.Grant==null||
                (!free&&!c.Grant.IsLab)||!c.HasAction(action)||Refs.charController==null||!CoordSpace.Ready)return;
            var req=new AdminWorkbenchRequest{ActionId=action,Phase=AdminWorkbenchPhase.Prepare,
                Payload=free?_coop.FreeBodyAdmin.GuestDepartureProof():AdminBodyFlightWire.Point(CoordSpace.LocalToReal(Refs.charController.transform.position))};
            if(!c.Send(req)){_bodyPageStatus="Not sent. Refresh this page.";return;}
            _bodyPreview=null;_bodyRequest=req.RequestId;_bodyPageUntil=Time.realtimeSinceStartup+9f;_bodyPageStatus=free?"Checking administrator authorization.":"Checking shore, peers and physics leadership.";
            Refresh();
        }
        private void ConfirmBody()
        {
            var p=_bodyPreview;if(p==null)return;_bodyPreview=null;
            if(AdminFreeBodyFlightWire.IsAction(p.ActionId))
            {CloseAdminMenuToGame(()=>_coop.FreeBodyAdmin.Confirm(p));return;}
            if(p.ActionId!=AdminBodyFlightWire.Yield)
            {CloseAdminMenuToGame(()=>_coop.BodyAdmin.Confirm(p));return;}
            var r=new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,RunId=p.RunId,OperationId=p.OperationId,PreviewId=p.PreviewId,ActionId=p.ActionId};
            if(_coop.Dedicated.AdminWorkbench.Send(r)){_bodyRequest=r.RequestId;_bodyPageUntil=Time.realtimeSinceStartup+9f;_bodyPageStatus="Requesting handover.";}
            else _bodyPageStatus="Could not send request.";
            Refresh();
        }
        private string BuildBodyPage(List<Entry> rows,out Entry primary)
        {
            primary=default;var c=_coop.Dedicated?.AdminWorkbench;
            if(_bodyRequest!=Guid.Empty)
            {
                if(c!=null&&c.TryTake(_bodyRequest,out var reply))
                {
                    _bodyRequest=Guid.Empty;_bodyPageStatus=reply.Message;
                    if(reply.Code==AdminWorkbenchCode.Prepared)_bodyPreview=reply;
                }
                else if(Time.realtimeSinceStartup>=_bodyPageUntil)
                {_bodyRequest=Guid.Empty;_bodyPageStatus="Request timed out. Check the current leader before retrying.";}
            }
            if(_bodyPreview!=null)
            {
                rows.Add(AdminEntry("Confirm",_bodyPreview.ActionId,ConfirmBody));
                rows.Add(new Entry("Cancel",()=>{ResetBodyPage();Refresh();}));
                return _bodyPageStatus;
            }
            bool free=c?.HasAction(AdminFreeBodyFlightWire.Fly)==true;
            bool idle=_bodyRequest==Guid.Empty && !_coop.AdminBodyFlightActive && !_coop.AdminObservationInputBlocked &&
                AdminBodyNative.Ready && _coop.Dedicated?.AdminTeleportInFlight!=true && (free||AdminObservationInputPatches.Ready);
            if(free)
            {
                if(_coop.AdminBodyFlightActive)
                    rows.Add(AdminEntry("Stop Character flight",AdminFreeBodyFlightWire.Fly,()=>{_coop.FreeBodyAdmin.Stop("Character flight disabled.");Refresh();}));
                else
                {
                    rows.Add(AdminEntry("Fly with collisions",AdminFreeBodyFlightWire.Fly,()=>PreviewBody(AdminFreeBodyFlightWire.Fly),idle));
                    rows.Add(AdminEntry("Noclip flight",AdminFreeBodyFlightWire.Noclip,()=>PreviewBody(AdminFreeBodyFlightWire.Noclip),idle));
                }
                return _bodyPageStatus??"Administrator Character flight. Other players see your character.\nWASD: move | Space/Ctrl: up/down | Shift: faster | Home: stop";
            }
            rows.Add(AdminEntry("Fly with collisions",AdminBodyFlightWire.Fly,()=>PreviewBody(AdminBodyFlightWire.Fly),idle));
            if(c?.HasAction(AdminBodyFlightWire.Noclip)==true)
                rows.Add(AdminEntry("Noclip flight",AdminBodyFlightWire.Noclip,()=>PreviewBody(AdminBodyFlightWire.Noclip),idle));
            if(c?.HasAction(AdminBodyFlightWire.Yield)==true)
                rows.Add(AdminEntry("Transfer leadership",AdminBodyFlightWire.Yield,()=>PreviewBody(AdminBodyFlightWire.Yield),idle));
            return _bodyPageStatus??"Solid shore only. Others see your character. Home returns here.\nWASD: move | Space/Ctrl: up/down | Shift: faster";
        }
    }
}
