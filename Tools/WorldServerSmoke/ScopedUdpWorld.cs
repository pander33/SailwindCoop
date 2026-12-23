using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // A standard Dedicated world on loopback UDP whose returning players join step by step.
    private sealed class ScopedUdpWorld : IDisposable
    {
        internal readonly WorldServerHost Host;
        internal readonly TestUdpClient[] Clients;
        private readonly LiteNetLibWorldTransport _udp = new LiteNetLibWorldTransport(10, 10000);
        private readonly string _worldId = Guid.NewGuid().ToString("N");

        internal ScopedUdpWorld(string root, int players)
        {
            Assert(_udp.Start("127.0.0.1", 0, 4), "bind Dedicated loopback UDP");
            Host = new WorldServerHost(Path.Combine(root, _worldId), _udp,
                new ServerConfig { WorldId = _worldId, Port = 0, ShareMods = false, UseRealStarterWorld = true },
                prelockedCheckpoints: null, standardStandaloneWorlds: true);
            Clients = Enumerable.Range(0, players).Select(_ => NewReturningClient()).ToArray();
        }

        internal BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
            client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();

        internal void Wait(Func<bool> done) => PumpUntilAll(done, 5000, Host, Clients);
        internal void Pump() => PumpAllClients(Host, Clients, 6);

        internal ScopedJoinKey Begin(TestUdpClient client)
        {
            var p = Host.Database.GetOrCreatePlayer(client.Identity.PlayerId, "Returning skipper", "npc:auto|scoped");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = new Vector3(50f, 0f, 25000f);
            p.HasCompletedInitialSpawn = true;
            client.Connect(_udp.BoundPort, _worldId, "Returning skipper");
            Wait(() => client.Peer.ConnectionState == ConnectionState.Connected);
            client.SendHello(_worldId, "Returning skipper", Host.Checkpoints.TemplateSha256);
            Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1);
            Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "exact join cut");
            return key;
        }

        internal void SendReady(TestUdpClient client, ScopedJoinKey key) =>
            client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });

        internal ScopedJoinFence Fence(TestUdpClient client)
        {
            Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1);
            Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence), "exact join fence");
            return fence;
        }

        internal void Apply(TestUdpClient client, ScopedJoinFence fence)
        {
            client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Wait(() => Events(client, ScopedAuthorityOp.LiveGranted).Length + Events(client, ScopedAuthorityOp.Resnapshot).Length > 0);
        }

        public void Dispose()
        {
            foreach (var client in Clients) client.Dispose();
            Host.Dispose();
            _udp.Dispose();
        }
    }
}
