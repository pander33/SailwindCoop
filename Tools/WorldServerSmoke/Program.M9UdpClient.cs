using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static long M9Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);
    private static double M9Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);

    // Frame pacing that does not depend on, or change, the process timer resolution.
    private static void M9WaitUntil(long due)
    {
        for (long left = due - Stopwatch.GetTimestamp(); left > 0; left = due - Stopwatch.GetTimestamp())
        {
            if (left > M9Ticks(20)) Thread.Sleep(1);
            else if (left > M9Ticks(0.1)) Thread.Sleep(0);
            else Thread.SpinWait(20);
        }
    }

    // What the server put into the hand of one connection.
    private sealed class M9UdpHand
    {
        public uint Session;
        public ItemRecord Bottle;
    }

    private sealed class M9UdpDrink
    {
        public Guid Id;
        public long Sent, Replied;
        public int Replies;
        public NativeConsumptionWire.Outcome Outcome;
        public NativeConsumptionWire.ItemProjection Fact;
    }

    // One player identity. Its bottle and the record of every drink outlive its connections.
    private sealed class M9UdpSailor
    {
        public readonly ClientIdentity Identity = IdentityCrypto.GenerateIdentity();
        public readonly string Name;
        public uint BottleId;
        public volatile M9UdpHand Hand; // Written by the server thread.
        public readonly List<M9UdpDrink> Drinks = new List<M9UdpDrink>();
        public M9UdpSailor(string name) { Name = name; }
    }

    // One connection: the scoped join of the game client without Unity, over a real LiteNetLib socket.
    private sealed class M9UdpClient : INetEventListener, IDisposable
    {
        private readonly M9UdpSailor _sailor;
        private readonly string _worldId, _templateSha;
        private readonly long _sceneLoad;
        private readonly NetManager _net;
        private readonly SecureTestHandshake _secure = new SecureTestHandshake();
        private readonly LagRelay _lag;         // The simulated bad link of Tools/BadLink.
        private readonly DatagramTunnel _tunnel;
        private NetPeer _peer;
        private uint _session, _netId, _sequence, _pose;
        private ulong _epoch, _operation;
        private ScopedJoinKey _key;
        private ScopedJoinFence? _fence;
        private SpawnGrantMsg _spawn;
        private readonly HashSet<uint> _barriers = new HashSet<uint>();
        private bool _applied;
        private long _nextPose;
        private M9UdpDrink _pending;
        private ItemRecord _bottle;

        public long BootstrapAt, ReadyAt, PlayingAt;
        public bool Resnapshot, Disconnected;
        public string DisconnectDetail = "";

        public M9UdpClient(M9UdpSailor sailor, int port, string worldId, string templateSha, int sceneLoadMs, bool badLink = false)
        {
            _sailor = sailor;
            _worldId = worldId;
            _templateSha = templateSha;
            _sceneLoad = M9Ticks(sceneLoadMs);
            // The same values as DedicatedClientSession.
            _net = new NetManager(this, _secure.Layer)
            {
                ChannelsCount = PeerExt.ChannelCount, UpdateTime = 15, DisconnectTimeout = 45000,
                AutoRecycle = false, UnconnectedMessagesEnabled = false, EnableStatistics = true,
            };
            Assert(_net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "M9 UDP: client socket");
            if (badLink)
            {
                _lag = LagRelay.Open("127.0.0.1", port, out string error);
                Assert(_lag != null, "M9 UDP: bad link: " + error);
                _tunnel = new DatagramTunnel(_lag);
                port = _tunnel.StartClient(LagRelay.HostPeer);
            }
            _net.Connect("127.0.0.1", port, LiteNetLibWorldTransport.ConnectionKey);
        }

        public bool Playing => PlayingAt != 0 && !Disconnected;
        public bool Busy => _pending != null;
        public NetStatistics Traffic => _net.Statistics;

        private void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered) =>
            _peer?.Send(Protocol.WriteShared(msg), PeerExt.ChannelFor(msg.Type), method);

        // One game frame.
        public void Frame()
        {
            _net.PollEvents();
            if (Disconnected || Resnapshot || _peer == null) return;
            long now = Stopwatch.GetTimestamp();
            if (ReadyAt == 0 && BootstrapAt != 0 && _key.IsValid && now >= BootstrapAt + _sceneLoad)
            {
                ReadyAt = now;
                Send(new ClientBootstrapReadyMsg
                    { SessionId = _key.Session, AppliedBaselineTick = _key.Tick, SceneLoadOk = true });
            }
            if (!_applied && _fence is ScopedJoinFence fence && _spawn != null && _barriers.Contains(fence.Interactive) &&
                _barriers.Contains(fence.Market) && _barriers.Contains(fence.Bulk))
            {
                Assert(fence.Key.Equals(_key) && fence.MatchesSpawn(_spawn.BubbleId, _spawn.BubbleEpoch, _spawn.CatchUpBarrierSeq),
                    "M9 UDP: the fence and the spawn grant must name the same cut");
                _applied = true;
                Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            }
            if (Playing && now >= _nextPose)
            {
                _nextPose = now + M9Ticks(50);
                Send(new PlayerStateMsg
                {
                    NetId = _netId, Tick = ++_pose, PoseSequence = (uint)_pose, Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                    Pos = WorldServerHost.GoldRockHandInCenter, Rot = Quaternion.identity,
                    HeadRot = Quaternion.identity, HasLocalAnim = true,
                }, DeliveryMethod.Unreliable);
            }
        }

        // The game client allows one unanswered drink at a time.
        public void Drink()
        {
            if (!Playing || _pending != null) return;
            if (_bottle == null)
            {
                var hand = _sailor.Hand;
                if (hand == null || hand.Session != _session) return;
                _bottle = hand.Bottle;
            }
            var intent = EatDrink(NativeEatDrinkKind.Drink, _epoch, _session, _operation, ++_sequence, _bottle);
            _pending = new M9UdpDrink { Id = intent.Id, Sent = Stopwatch.GetTimestamp() };
            _sailor.Drinks.Add(_pending);
            Send(ConsumeIntent(intent));
        }

        // sayGoodbye: false is a killed process, the server hears nothing.
        public void Leave(bool sayGoodbye)
        {
            _net.Stop(sayGoodbye);
            _tunnel?.Stop();
            _lag?.Dispose();
        }

        public void Dispose() => Leave(false);

        private void Receive(MsgType type, NetPacketReader reader, byte channel)
        {
            switch (type)
            {
                case MsgType.SecureOffer:
                    _secure.TryHandle(_peer, Protocol.ReadBody(type, reader));
                    break;
                case MsgType.HelloExtAck:
                    var ack = (HelloExtAckMsg)Protocol.ReadBody(type, reader);
                    _secure.TryHandle(_peer, ack);
                    if (ack.Mode == 0) SendSignedHello(ack);
                    else
                    {
                        _session = checked((uint)ack.SessionId);
                        _netId = ack.AssignedNetId;
                        _epoch = ack.WorldEpoch;
                        Send(new TemplateRequestMsg { TemplateSha256 = _templateSha, ResumeChunkIndex = -1 });
                    }
                    break;
                case MsgType.JoinBootstrapEnd:
                    var end = (JoinBootstrapEndMsg)Protocol.ReadBody(type, reader);
                    Assert(end.Ok, "M9 UDP: bootstrap failed: " + end.Error);
                    BootstrapAt = Stopwatch.GetTimestamp();
                    break;
                case MsgType.SpawnGrant:
                    _spawn = (SpawnGrantMsg)Protocol.ReadBody(type, reader);
                    break;
                case MsgType.CatchUpBarrier:
                    var barrier = (CatchUpBarrierMsg)Protocol.ReadBody(type, reader);
                    Assert(barrier.ChannelIndex == channel && _barriers.Add(barrier.Seq), "M9 UDP: one barrier per lane");
                    break;
                case MsgType.BubbleControlEnvelope:
                    Control((BubbleControlEnvelopeMsg)Protocol.ReadBody(type, reader));
                    break;
            }
        }

        private void Control(BubbleControlEnvelopeMsg env)
        {
            if (env.SubType == (ushort)ScopedAuthorityOp.JoinBegin)
                Assert(ScopedAuthorityWire.TryKey(env, out _key) && _key.Session == _session, "M9 UDP: own join key");
            else if (env.SubType == (ushort)ScopedAuthorityOp.JoinFence)
            {
                Assert(ScopedAuthorityWire.TryFence(env, out var fence), "M9 UDP: join fence");
                _fence = fence;
            }
            else if (env.SubType == (ushort)ScopedAuthorityOp.LiveGranted)
            {
                Assert(_applied && PlayingAt == 0 && ScopedAuthorityWire.TryFence(env, out var live) && live.Equals(_fence.Value),
                    "M9 UDP: one live grant for the applied fence");
                PlayingAt = Stopwatch.GetTimestamp();
            }
            else if (env.SubType == (ushort)ScopedAuthorityOp.Resnapshot) Resnapshot = true;
            else if (env.SubType == NativeConsumptionWire.Result)
            {
                Assert(NativeConsumptionWire.TryResult(env.Payload, out var id, out var session, out var outcome, out var fact, out _) &&
                    session == _session, "M9 UDP: a drink reply belongs to this connection");
                var drink = _sailor.Drinks.Find(d => d.Id == id);
                Assert(drink != null, "M9 UDP: a reply to an unknown drink");
                drink.Replies++;
                if (drink != _pending) return; // Counted above; verification reports the duplicate.
                drink.Replied = Stopwatch.GetTimestamp();
                drink.Outcome = outcome;
                drink.Fact = fact;
                if (outcome == NativeConsumptionWire.Outcome.Applied)
                {
                    _operation = fact.Operation;
                    _bottle.ItemRevision = fact.Revision;
                    _bottle.Amount = fact.Amount;
                    _bottle.Health = fact.Health;
                }
                _pending = null;
            }
        }

        private void SendSignedHello(HelloExtAckMsg challenge) => Send(new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = _worldId,
            PlayerName = _sailor.Name, IdentityPubKey = _sailor.Identity.PublicKey, Avatar = "npc:auto|scoped",
            GameBuild = "1.0.6", NativeDomains = NativeDomainContract.All,
            CompleteNativeConsumption = true, SupportsInteractiveSpawn = true, DeckCharts = true,
            NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract,
            CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.ScopedItemStreamsV1 | HelloExtClientFeatures.AtomicNativeWaterV1,
            AuthSignature = IdentityCrypto.Sign(_sailor.Identity.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, _worldId,
                    _sailor.Identity.PublicKey, challenge.ChallengeOrAck)),
            CachedTemplateSha256 = _templateSha,
        });

        void INetEventListener.OnPeerConnected(NetPeer peer)
        {
            _peer = peer;
            Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = _worldId,
                PlayerName = _sailor.Name, IdentityPubKey = _sailor.Identity.PublicKey, Avatar = "npc:auto|scoped",
            });
        }

        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            Disconnected = true;
            DisconnectDetail = info.Reason.ToString();
            if (info.AdditionalData == null || info.AdditionalData.EndOfData) return;
            var type = Protocol.PeekType(info.AdditionalData);
            if (type != MsgType.Reject || !(Protocol.ReadBody(type, info.AdditionalData) is RejectMsg reject)) return;
            DisconnectDetail += " " + reject.Reason + " " + reject.Detail;
        }

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            try { Receive(Protocol.PeekType(reader), reader, channel); }
            finally { reader.Recycle(); }
        }

        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint endPoint, NetPacketReader reader, UnconnectedMessageType type) =>
            reader.Recycle();
    }
}
