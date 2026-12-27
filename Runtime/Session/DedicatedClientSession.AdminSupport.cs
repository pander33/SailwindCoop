using System;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _supportHelloTicket=long.MinValue;
        private int _supportHelloAttempts;
        private float _supportHelloAt;
        private readonly AdminSupportPresentation _supportPresentation=new AdminSupportPresentation();
        internal bool SupportAvailable {get;private set;}
        internal bool SupportHelpOpen => _supportPresentation.HelpOpen;
        internal Guid SupportInvite => _supportPresentation.Invitation(Time.unscaledTime);
        internal string SupportInviteText => _supportPresentation.InvitationText(Time.unscaledTime);
        internal bool SupportInviteWaiting => _supportPresentation.WaitingForChoice(Time.unscaledTime);
        internal string SupportMessage => _supportPresentation.LastMessage;
        private void ResetAdminSupport()
        {
            _supportHelloTicket=long.MinValue; _supportHelloAt=0; _supportHelloAttempts=0; SupportAvailable=false;
            _supportPresentation.Reset();
        }
        private void TickAdminSupport()
        {
            if(!SupportsAdminWorkbenchV1||!HasPublishedWorldSession||!IsConnected)return;
            if(!SupportAvailable&&_supportHelloAttempts<3&&Time.realtimeSinceStartup>=_supportHelloAt){
                // Probe via existing AWB1 query. Untouched older servers deny it without seeing a new envelope subtype.
                if(SendWorkbenchEnvelope(AdminSupportWire.Hello())){_supportHelloTicket=JoinTicket;_supportHelloAttempts++;}
                _supportHelloAt=Time.realtimeSinceStartup+2f;
            }
            _supportPresentation.Expire(Time.unscaledTime);
        }
        internal bool SendSupport(K kind,Guid token=default)
        {
            if(!SupportAvailable||!HasPublishedWorldSession||!IsConnected||
                _serverPeer?.ConnectionState!=ConnectionState.Connected)return false;
            bool choice=kind==K.Accept||kind==K.Decline;
            if(choice){
                if(token==Guid.Empty||token!=SupportInvite||SupportInviteWaiting)return false;
            }else if((kind!=K.Help&&kind!=K.CancelHelp)||token!=Guid.Empty)return false;
            var packet=AdminSupportWire.Pack(kind,token,"");
            if(!CanSendScopedMessage(packet))return false;
            _serverPeer.Send(Protocol.WriteShared(packet),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(packet.Type,packet.Payload.Length+7);
            if(choice)_supportPresentation.MarkChoiceSent(token,Time.unscaledTime);
            return true;
        }

        private void ReceiveAdminSupport(WorldAdminEnvelopeMsg packet)
        {
            if(!AdminSupportWire.TryRead(packet,out var frame))return;
            if(frame.Type==K.Ready){
                if(frame.Token==Guid.Empty&&frame.Text.Length==0&&_supportHelloTicket==JoinTicket)SupportAvailable=true;
                return;
            }
            if(!SupportAvailable)return;
            string toast=_supportPresentation.Observe(frame,Time.unscaledTime);
            // Native transient toast, not an inbox or replay history.
            if(!string.IsNullOrEmpty(toast))CoopBehaviour.Instance?.ShowToast(toast,8f);
        }
    }
}
