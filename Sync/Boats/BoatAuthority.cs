using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Numeric payload helpers and guest poses for distant boat activity.</summary>
    internal sealed class BoatAuthority
    {
        public static BoatAuthority Instance { get; private set; }
        // The poses are short-lived activity hints, never a vessel lease.
        private readonly struct ActivityCut
        {
            private readonly DedicatedClientSession _client;
            private readonly NetPeer _peer;
            private readonly long _ticket;
            private readonly ulong _session, _world;
            private readonly uint _bubble, _epoch;

            internal ActivityCut(DedicatedClientSession client, NetPeer peer, CoopSessionContext authority)
            {
                _client = client; _peer = peer; _ticket = client.JoinTicket;
                _session = client.SessionId; _world = client.WorldEpoch;
                _bubble = authority.ActiveBubbleId; _epoch = authority.ActiveBubbleEpoch;
            }

            internal bool Current(CoopBehaviour runtime) =>
                _client != null && _ticket > 0 && _session != 0 && _world != 0 && _bubble != 0 && _epoch != 0 &&
                ReferenceEquals(runtime?.Dedicated, _client) &&
                _client.JoinTicket == _ticket && _client.SessionId == _session && _client.WorldEpoch == _world &&
                _client.IsServerPeer(_peer) && runtime.Authority?.ActiveBubbleId == _bubble &&
                runtime.Authority.ActiveBubbleEpoch == _epoch;
        }

        private ActivityCut _cut;
        private struct Pose { public ushort Boat; public CoordFrame Frame; public Vector3 Pos; public float Received; }
        private readonly Dictionary<uint, Pose> _poses = new Dictionary<uint, Pose>();
        internal BoatAuthority() => Instance = this;

        public static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        public static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
        public static bool Rotation(Quaternion value)
        {
            if (!Finite(value.x) || !Finite(value.y) || !Finite(value.z) || !Finite(value.w)) return false;
            float norm = value.x * value.x + value.y * value.y + value.z * value.z + value.w * value.w;
            return norm > 0.5f && norm < 1.5f;
        }

        private static uint ResolvePoseActor(CoopBehaviour runtime, NetPeer peer, uint claimedActor) =>
            runtime?.IsDedicatedPlaying == true && runtime.IsCurrentDedicatedDispatch(peer) ? claimedActor : 0u;

        private bool TryStartActivityCut(CoopBehaviour runtime, NetPeer peer)
        {
            if (runtime?.Dedicated == null || !ReferenceEquals(runtime, CoopBehaviour.Instance) ||
                !SessionGateway.IsBubbleLeader() || !runtime.IsCurrentDedicatedDispatch(peer)) return false;
            if (_cut.Current(runtime)) return true;
            _poses.Clear();
            _cut = new ActivityCut(runtime.Dedicated, peer, runtime.Authority);
            return _cut.Current(runtime);
        }

        private bool CanUseActivity(ushort boat) =>
            boat != BoatLocator.NoBoat && _cut.Current(CoopBehaviour.Instance) && SessionGateway.SimulatesBoat(boat);

        public void Record(PlayerStateMsg msg, NetPeer peer)
        {
            if (msg == null) return;
            var runtime = CoopBehaviour.Instance;
            uint actor = ResolvePoseActor(runtime, peer, msg.NetId);
            if (actor == 0 || !Finite(msg.Pos) || msg.Frame != CoordFrame.Boat && msg.Frame != CoordFrame.World ||
                !TryStartActivityCut(runtime, peer)) return;
            _poses[actor] = new Pose { Boat = msg.BoatIndex, Frame = msg.Frame, Pos = msg.Pos, Received = Time.unscaledTime };
        }

        public bool AnyActorNear(Transform boat, float radius)
        {
            if (boat == null || !Finite(radius) || !CoordSpace.Ready || !CanUseActivity(BoatLocator.IndexOf(boat))) return false;
            foreach (var pose in _poses.Values)
            {
                if (Time.unscaledTime - pose.Received > 5f) continue; // Smooth activity through brief packet loss.
                Vector3 position;
                if (pose.Frame == CoordFrame.Boat)
                {
                    var deck = BoatLocator.FindByIndex(pose.Boat);
                    if (deck == null) continue;
                    if (deck == boat) return true;
                    position = deck.TransformPoint(pose.Pos);
                }
                else position = CoordSpace.RealToLocal(pose.Pos);
                if ((position - boat.position).sqrMagnitude <= radius * radius) return true;
            }
            return false;
        }

        public void ClearActor(uint actor) { _poses.Remove(actor); }
        public void Clear()
        {
            _poses.Clear();
            _cut = default;
        }
    }
}
