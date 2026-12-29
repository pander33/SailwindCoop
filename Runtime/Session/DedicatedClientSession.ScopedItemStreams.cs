using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsScopedItemStreams { get; private set; }
        private bool _offeredScopedItemStreams;
        private NetDataWriter _scopedItemStreamOut;

        private bool TrySendScopedItemStream(INetMessage msg, DeliveryMethod method)
        {
            if (!SupportsScopedItemStreams || !ScopedItemStreams.IsStream(msg.Type)) return false;
            if (State != DedicatedClientState.Playing || !_joinCommitted || !_authority.HasBubbleAssignment ||
                _authority.IsBubbleLeader != ScopedItemStreams.IsState(msg.Type)) return true;
            var writer = _scopedItemStreamOut ?? (_scopedItemStreamOut = new NetDataWriter());
            if (ScopedItemStreams.TryWrite(writer, _authority.ActiveBubbleId, _authority.ActiveBubbleEpoch, AssignedNetId, msg) &&
                _serverPeer.SendWritten(writer, method))
                PeerExt.ReportOversized(MsgType.RelayStampedEnvelope, writer.Length);
            return true;
        }

        private void ResetScopedItemStreams()
        {
            SupportsScopedItemStreams = _offeredScopedItemStreams = false;
            if (_offeredLargeWorldBootstrap) CoopBehaviour.Instance?.Items?.SetWorldSnapshotItemBudget(false);
            _offeredLargeWorldBootstrap = false;
        }
    }
}
