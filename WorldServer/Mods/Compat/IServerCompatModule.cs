using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Extensible module contract for server-side mod compatibility adapters.
    /// Allows new mod integrations to register cleanly with <see cref="ServerModCompatCoordinator"/>
    /// without growing the core coordinator class.
    /// </summary>
    public interface IServerCompatModule
    {
        string ModuleId { get; }
        string SidecarKey { get; }
        bool HandlesMsgType(MsgType type);
        void Load(WorldDatabase database);
        void Save(WorldDatabase database);
        void Clear();
        void AppendGlobalBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures);
        void AppendBubbleBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, uint bubbleId);
        bool HandleMessage(
            INetMessage message,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers);
        void OnPeerDisconnected(uint netId, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> activePeers);
    }
}
