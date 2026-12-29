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
        internal uint AdminBodyNativePoseSequence=>_nativePoseSequence;
        internal bool HasUnsettledBodyFlightWork => _pendingShelf!=null||_approvedShelf!=null||_nativeShelfQuote!=null||_nativeShelfPending.Valid||
            _nativeShelfPurchasedPanel!=null||_pendingHandTicket!=System.Guid.Empty||_acceptedHandTerms.HasValue||_pendingExchange!=null||
            _pendingNativeOnsen.Id!=System.Guid.Empty||_awaitConsume.Id!=System.Guid.Empty||_soupFrames.HasFrames||
            _pendingMushroomOperation!=0||HasUnsettledEmbeddedOwnerMutation||Sync.WalletSync.Instance?.HasUnsettledAdminBodyFlight==true||
            Sync.ItemSync.Instance?.HasUnsettledAdminBodyFlight==true;
        internal string AdminReceiptScopeKey => HasPublishedWorldSession && IsConnected
            ? AdminReceiptScope.Create(WorldId,WorldEpoch,PlayerId,ServerPublicKey) : "";
        internal AdminWorkbenchClient AdminWorkbench => _workbench ??= new AdminWorkbenchClient(
            () => SupportsAdminWorkbenchV1 && HasPublishedWorldSession && IsConnected,
            () => JoinTicket, () => Time.realtimeSinceStartup, SendWorkbenchEnvelope);

        private void ResetAdminWorkbench()
        {
            SupportsAdminWorkbenchV1 = _offeredAdminWorkbenchV1 = SupportsAdminQuarantine = _offeredAdminQuarantine = false;
            _bodyPresentationTicket=long.MinValue;
            ResetAdminWeather();
            _workbench?.Reset();
            ResetAdminSupport();
            ResetAdminDirectTeleport();
            ResetAdminDeckTeleport();
            ResetAdminPlayerMove();_moveHelloTicket=long.MinValue;
            ResetItemTemplates();
            ResetGiveVesselWitness();
        }

        internal bool SendWorkbenchEnvelope(WorldAdminEnvelopeMsg msg)
        {
            if (!SupportsAdminWorkbenchV1 || !HasPublishedWorldSession || !IsConnected ||
                _serverPeer?.ConnectionState != ConnectionState.Connected ||
                (msg==null||msg.SubType!=AdminWorkbenchWire.RequestSubtype&&msg.SubType!=AdminBodyFlightWire.ReleaseRequest&&msg.SubType!=AdminFreeBodyFlightWire.SupportSubtype&&msg.SubType!=ItemTemplateWire.Subtype) || !CanSendScopedMessage(msg)) return false;
            _serverPeer.Send(Protocol.WriteShared(msg), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, msg.Payload.Length + 7);
            return true;
        }
    }
}
