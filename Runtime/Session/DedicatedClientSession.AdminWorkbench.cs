using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private AdminWorkbenchClient _workbench;
        private long _bodyPresentationTicket = long.MinValue;
        private bool _offeredAdminWorkbenchV1, _offeredAdminQuarantine;
        internal bool SupportsAdminQuarantine {get;private set;}
        internal bool SupportsAdminWorkbenchV1 { get; private set; }
        internal string AdminReceiptScopeKey => HasPublishedWorldSession && IsConnected
            ? AdminReceiptScope.Create(WorldId,WorldEpoch,PlayerId,ServerPublicKey) : "";
        internal AdminWorkbenchClient AdminWorkbench => _workbench ??= new AdminWorkbenchClient(
            () => SupportsAdminWorkbenchV1 && HasPublishedWorldSession && IsConnected,
            () => JoinTicket, () => Time.realtimeSinceStartup, SendWorkbenchEnvelope);

        private void ResetAdminWorkbench()
        {
            SupportsAdminWorkbenchV1 = _offeredAdminWorkbenchV1 = SupportsAdminQuarantine = _offeredAdminQuarantine = false;
            _bodyPresentationTicket=long.MinValue;
            _workbench?.Reset();
        }

        internal bool SendWorkbenchEnvelope(WorldAdminEnvelopeMsg msg)
        {
            if (!SupportsAdminWorkbenchV1 || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected ||
                msg?.SubType != AdminWorkbenchWire.RequestSubtype || !CanSendScopedMessage(msg)) return false;
            _serverPeer.Send(Protocol.WriteShared(msg), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, msg.Payload.Length + 7);
            return true;
        }
    }
}
