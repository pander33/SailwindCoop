using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Tracks desired state independently of Unity objects. Bodies can be missing on initial join,
    // rebuilt later, or move when their vessel is restored. Never age out a confirmed relationship.
    internal sealed class HookBondTracker
    {
        private const int Capacity = 4096;
        private sealed class Bond
        {
            public HookAttachmentMsg Message;
            public bool AwaitingHostApproval;
            public float Deadline;
        }

        private readonly LinkedList<Bond> _queue = new LinkedList<Bond>();
        private readonly Dictionary<int, LinkedListNode<Bond>> _hooks = new Dictionary<int, LinkedListNode<Bond>>();
        private readonly Dictionary<long, LinkedListNode<Bond>> _targets = new Dictionary<long, LinkedListNode<Bond>>();

        private static long Target(HookAttachmentMsg msg) => msg.Kind == HookAttachmentKind.Anchor
            ? 0x100000000L + msg.BoatIndex : (uint)msg.ItemId;

        public void Clear()
        {
            _queue.Clear();
            _hooks.Clear();
            _targets.Clear();
        }

        public bool TryGetTool(int id, out HookAttachmentMsg msg)
        {
            msg = null;
            if (!_targets.TryGetValue((uint)id, out var node) || node.Value.AwaitingHostApproval) return false;
            msg = node.Value.Message;
            return true;
        }

        public bool TryGetHook(int id, out HookAttachmentMsg msg)
        {
            msg = null;
            if (!_hooks.TryGetValue(id, out var node) || node.Value.AwaitingHostApproval) return false;
            msg = node.Value.Message;
            return true;
        }

        public void CancelPending(HookAttachmentMsg msg)
        {
            if (_hooks.TryGetValue(msg.HookId, out var old) && (msg.Attached || msg.SameBond(old.Value.Message)))
                Remove(old);
            if (msg.Attached && _targets.TryGetValue(Target(msg), out var previous)) Remove(previous);
        }

        private void Remove(LinkedListNode<Bond> node)
        {
            _queue.Remove(node);
            _hooks.Remove(node.Value.Message.HookId);
            _targets.Remove(Target(node.Value.Message));
        }

        public void Observe(HookAttachmentMsg msg, Action<HookAttachmentMsg> release, bool approveOnApply, float now)
        {
            if (msg.HookId == 0 || (msg.Kind != HookAttachmentKind.Item && msg.Kind != HookAttachmentKind.Anchor) ||
                (msg.Kind == HookAttachmentKind.Item && (msg.ItemId == 0 || msg.ItemId == msg.HookId))) return;
            _hooks.TryGetValue(msg.HookId, out var old);
            if (!msg.Attached)
            {
                if (old != null && msg.SameBond(old.Value.Message)) Remove(old);
                release?.Invoke(msg);
                return;
            }
            if (old != null)
            {
                Remove(old);
                if (!msg.SameBond(old.Value.Message)) release?.Invoke(old.Value.Message);
            }
            if (_targets.TryGetValue(Target(msg), out var previous))
            {
                Remove(previous);
                release?.Invoke(previous.Value.Message);
            }
            if (_queue.Count >= Capacity) return;
            var node = _queue.AddLast(new Bond
            {
                Message = msg, AwaitingHostApproval = approveOnApply, Deadline = now + 15f,
            });
            _targets.Add(Target(msg), node);
            _hooks.Add(msg.HookId, node);
        }

        public void Poll(float now, Func<HookAttachmentMsg, bool> apply, Action<HookAttachmentMsg> accepted)
        {
            int budget = Math.Min(32, _queue.Count);
            while (budget-- > 0 && _queue.First != null)
            {
                var node = _queue.First;
                var bond = node.Value;
                if (bond.AwaitingHostApproval && now > bond.Deadline)
                {
                    // Only an unconfirmed Classic guest request can expire, never a server/host baseline.
                    Remove(node);
                    continue;
                }
                _queue.RemoveFirst();
                _queue.AddLast(node);
                if (!apply(bond.Message) || !bond.AwaitingHostApproval) continue;
                Remove(node);
                accepted(bond.Message);
            }
        }
    }
}
