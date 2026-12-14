using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        private readonly List<IServerCompatModule> _modules = new List<IServerCompatModule>();

        public IReadOnlyList<IServerCompatModule> RegisteredModules => _modules;

        public void RegisterModule(IServerCompatModule module)
        {
            if (module == null) throw new ArgumentNullException(nameof(module));
            for (int i = 0; i < _modules.Count; i++)
            {
                if (string.Equals(_modules[i].ModuleId, module.ModuleId, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            _modules.Add(module);
            if (_db != null)
                module.Load(_db);
        }

        public bool HandlesCustomMsgType(MsgType type)
        {
            for (int i = 0; i < _modules.Count; i++)
                if (_modules[i].HandlesMsgType(type)) return true;
            return false;
        }

        private void LoadRegisteredModules()
        {
            if (_db == null) return;
            for (int i = 0; i < _modules.Count; i++)
                _modules[i].Load(_db);
        }

        private void ClearRegisteredModules()
        {
            for (int i = 0; i < _modules.Count; i++)
                _modules[i].Clear();
        }

        private void AppendRegisteredModulesGlobalBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures)
        {
            for (int i = 0; i < _modules.Count; i++)
                _modules[i].AppendGlobalBaseline(list, peerFeatures);
        }

        private void AppendRegisteredModulesBubbleBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, uint bubbleId)
        {
            for (int i = 0; i < _modules.Count; i++)
                _modules[i].AppendBubbleBaseline(list, peerFeatures, bubbleId);
        }

        private bool DispatchRegisteredModules(
            INetMessage message,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            if (message == null || _modules.Count == 0) return false;
            for (int i = 0; i < _modules.Count; i++)
            {
                if (_modules[i].HandlesMsgType(message.Type) &&
                    _modules[i].HandleMessage(message, sender, transport, activePeers))
                {
                    return true;
                }
            }
            return false;
        }

        private void NotifyRegisteredModulesPeerDisconnected(
            uint netId,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            for (int i = 0; i < _modules.Count; i++)
                _modules[i].OnPeerDisconnected(netId, transport, activePeers);
        }
    }
}
