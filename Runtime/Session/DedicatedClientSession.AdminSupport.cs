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
        private float _supportHelloAt, _supportInviteUntil;
        internal bool SupportAvailable {get;private set;}
        internal bool SupportHelpOpen {get;private set;}
        internal Guid SupportInvite => Time.unscaledTime<_supportInviteUntil?_supportInvite:Guid.Empty;
        private Guid _supportInvite;
        internal string SupportMessage {get;private set;}="";
        private void ResetAdminSupport()
        {
            _supportHelloTicket=long.MinValue; _supportHelloAt=0; _supportHelloAttempts=0; SupportAvailable=SupportHelpOpen=false;
            _supportInvite=Guid.Empty;_supportInviteUntil=0;SupportMessage="";
        }
        private void TickAdminSupport()
        {
            if(!SupportsAdminWorkbenchV1||!HasPublishedWorldSession||!IsConnected)return;
            if(!SupportAvailable&&_supportHelloAttempts<3&&Time.realtimeSinceStartup>=_supportHelloAt){
                // Probe via existing AWB1 query. Untouched older servers deny it without seeing a new envelope subtype.
                if(SendWorkbenchEnvelope(AdminSupportWire.Hello())){_supportHelloTicket=JoinTicket;_supportHelloAttempts++;}
                _supportHelloAt=Time.realtimeSinceStartup+2f;
            }
            if(_supportInvite!=Guid.Empty&&Time.unscaledTime>=_supportInviteUntil){
                _supportInvite=Guid.Empty;SupportMessage="Admin invitation expired.";
            }
        }
        internal bool SendSupport(K kind,Guid token=default)
        {
            if(!SupportAvailable||!HasPublishedWorldSession||!IsConnected||
                _serverPeer?.ConnectionState!=ConnectionState.Connected)return false;
            if(kind==K.Accept||kind==K.Decline){
                if(token==Guid.Empty||token!=SupportInvite)return false;
            }else if((kind!=K.Help&&kind!=K.CancelHelp)||token!=Guid.Empty)return false;
            var packet=AdminSupportWire.Pack(kind,token,"");
            if(!CanSendScopedMessage(packet))return false;
            _serverPeer.Send(Protocol.WriteShared(packet),PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(packet.Type,packet.Payload.Length+7);
            if(kind==K.Accept||kind==K.Decline){_supportInvite=Guid.Empty;SupportMessage="Response sent to server.";}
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
            if(frame.Type==K.Invite){
                if(frame.Token==Guid.Empty)return;
                _supportInvite=frame.Token;_supportInviteUntil=Time.unscaledTime+60;
                SupportMessage=frame.Text+" Respond in Co-op.";
            } else {
                if(frame.Token!=Guid.Empty)return;
                switch(frame.Type){
                    case K.HelpOpen: SupportHelpOpen=true;break;
                    case K.HelpClosed: SupportHelpOpen=false;break;
                    case K.Notice:case K.Warning:case K.Result: break;
                    default:return;
                }
                SupportMessage=(frame.Type==K.Warning?"Admin warning: ":"")+frame.Text;
            }
            // Native transient toast, not an inbox or replay history.
            CoopBehaviour.Instance?.ShowToast(SupportMessage,8f);
        }
    }
}
