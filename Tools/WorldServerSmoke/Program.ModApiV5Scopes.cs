using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static ModRegistrationRecord V5ScopeMod()
    {
        ModRegistrationRecord row = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional);
        row.Flags |= ModScopeWire.ScopeAwareRegistration;
        return row;
    }

    /// <summary>A small world with movable players, driven one clustering step at a time.</summary>
    private sealed class V5World : IDisposable
    {
        internal readonly ModApiSmokeTransport T = new ModApiSmokeTransport();
        internal readonly WorldServerHost Host;
        internal readonly uint ModId = ModIdHasher.ComputeModId(V5Guid);
        private readonly Dictionary<uint, uint> _nets = new Dictionary<uint, uint>();
        private long _now = 100000L;

        internal V5World(string tempRoot, string name) => Host = V5Host(tempRoot, name, T, null);

        internal uint Net(uint sid) => _nets[sid];
        internal ActiveBubble Group(uint sid) => Host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(_nets[sid]));
        internal uint Leader(params uint[] sids) => sids.Single(s => Group(s).LeaderNetId == _nets[s]);

        internal void Join(uint sid, ClientIdentity id, Vector3 at, params ModRegistrationRecord[] mods)
        {
            uint net = V5Join(Host, T, sid, id, mods.Length == 0 ? new[] { V5ScopeMod() } : mods, null, out string reject, at);
            Assert(net != 0, "Player " + sid + " joins: " + reject);
            _nets[sid] = net;
            Move(sid, at);
        }

        internal void Move(uint sid, Vector3 at) => SendModWireMsg(Host, sid, new PlayerStateMsg
            { NetId = _nets[sid], Frame = CoordFrame.World, Pos = at, Rot = Quaternion.identity });

        internal void Step(int seconds = 1)
        {
            for (int i = 0; i < seconds * 4; i++) Host.StepClustering(_now += 250L, forceRun: true);
        }

        internal void Leave(uint sid)
        {
            Host.OnPeerDisconnected(sid, "bye");
            _nets.Remove(sid);
        }

        internal void Ready(uint sid, bool ready = true) => Host.OnPacketReceived(sid, ModScopeWire.WriteExecutorReady(ModId, ready));
        internal void Scene(uint sid, string key, Vector3 at, bool acquire = true) =>
            Host.OnPacketReceived(sid, ModScopeWire.WriteSceneRequest(ModId, key, at.x, at.y, at.z, acquire));

        // Grants in the order the server sent them: "+Global", "-Scene:port".
        internal string[] Grants(uint sid)
        {
            var list = new List<string>();
            foreach (var p in T.Sent)
                if (p.SessionId == sid && p.Msg is BubbleControlEnvelopeMsg e && e.SubType == (ushort)ModBubbleControlSubType.ScopeAuthorityChanged)
                {
                    Assert(ModScopeWire.TryReadAuthorityChanged(e.Payload, out uint mod, out ModStateScope scope, out string scene, out bool granted) &&
                        mod == ModId, "The authority message decodes");
                    list.Add((granted ? "+" : "-") + scope + (scene.Length == 0 ? "" : ":" + scene));
                }
            return list.ToArray();
        }

        internal OperationReceiptStatus Write(uint sid, ModStateScope scope, byte value, string scene = "", uint item = 0,
            Guid entity = default, ModWritePolicy policy = ModWritePolicy.ScopeAuthorityOnly, ushort key = 1, uint? expected = null)
        {
            Guid request = Guid.NewGuid();
            SendModWireMsg(Host, sid, new ModStateWriteMsg
            {
                ModId = ModId, ClientRequestGuid = request, WriteMode = ModStateWriteMode.DurableWalTransaction,
                Ops = new[] { new ModStateWriteOp { Scope = scope, KeyId = key, EntityUInt = item, EntityGuid = entity, EntitySceneKey = scene,
                    WritePolicy = policy, Value = new[] { value }, ExpectedRevision = expected ?? 0u,
                    OpFlags = ModStateOpFlags.Persistent | (expected.HasValue ? ModStateOpFlags.CheckExpectedRevision : 0) } },
            });
            return (OperationReceiptStatus)T.Sent.Select(p => p.Msg).OfType<OperationReceiptMsg>().Last(r => r.ClientRequestGuid == request).Status;
        }

        public void Dispose() => Host.Dispose();
    }

    private static void OnPacketReceived(this WorldServerHost host, uint sid, BubbleControlEnvelopeMsg msg) => SendModWireMsg(host, sid, msg);

    private static void TestModApiV5ScopeAuthority(string tempRoot)
    {
        // Wire bounds.
        byte[] scene = ModScopeWire.WriteSceneRequest(7u, "port", 1f, 2f, 3f, true).Payload;
        Assert(ModScopeWire.TryReadSceneRequest(scene, out uint wm, out string wk, out float wx, out float wy, out float wz, out bool wa) &&
            wm == 7u && wk == "port" && wx == 1f && wy == 2f && wz == 3f && wa, "A scene request round-trips");
        Assert(!ModScopeWire.TryReadSceneRequest(scene.Take(scene.Length - 1).ToArray(), out _, out _, out _, out _, out _, out _) &&
            !ModScopeWire.TryReadSceneRequest(scene.Concat(new byte[1]).ToArray(), out _, out _, out _, out _, out _, out _) &&
            !ModScopeWire.TryReadSceneRequest(ModScopeWire.WriteSceneRequest(7u, "", 0f, 0f, 0f, true).Payload, out _, out _, out _, out _, out _, out _) &&
            !ModScopeWire.TryReadSceneRequest(ModScopeWire.WriteSceneRequest(7u, "port", float.NaN, 0f, 0f, true).Payload, out _, out _, out _, out _, out _, out _),
            "Truncated, padded, unnamed and non-finite scene requests are refused");
        Assert(!ModScopeWire.TryReadExecutorReady(new byte[] { 1 }, out _, out _) && !ModScopeWire.TryReadAuthorityChanged(null, out _, out _, out _, out _),
            "Short envelopes are refused");

        ClientIdentity[] id = Enumerable.Range(0, 5).Select(_ => IdentityCrypto.GenerateIdentity()).ToArray();
        Vector3 near = Vector3.zero, far = new Vector3(100000f, 0f, 0f);
        const OperationReceiptStatus applied = OperationReceiptStatus.Applied, rejected = OperationReceiptStatus.Rejected;
        using (var w = new V5World(tempRoot, "v5-scopes"))
        {
            w.Join(10, id[0], near); w.Join(11, id[1], near + new Vector3(20f, 0f, 0f));
            w.Join(12, id[2], far); w.Join(13, id[3], far + new Vector3(20f, 0f, 0f));
            w.Step(12);
            Assert(w.Group(10).BubbleId == w.Group(11).BubbleId && w.Group(12).BubbleId == w.Group(13).BubbleId &&
                w.Group(10).BubbleId != w.Group(12).BubbleId, "Two separate groups");
            uint nearLead = w.Leader(10, 11), farLead = w.Leader(12, 13), nearMate = nearLead == 10 ? 11u : 10u;

            // 1. The world: exactly one executor, and only a ready one.
            Assert(w.Write(nearLead, ModStateScope.Global, 1) == rejected, "Nobody owns the world before a player is ready");
            w.Ready(13); w.Step();
            w.Ready(10); w.Step();
            Assert(w.Grants(13).SequenceEqual(new[] { "+Global" }) && w.Grants(10).Length == 0, "The current executor stays while it is ready");
            Assert(w.Write(13, ModStateScope.Global, 2) == applied && w.Write(10, ModStateScope.Global, 3) == rejected &&
                w.Write(farLead == 13 ? 12u : farLead, ModStateScope.Global, 3) == rejected, "Only the executor writes world state, leader or not");
            w.Leave(13); w.Step();
            Assert(w.Grants(10).SequenceEqual(new[] { "+Global" }) && w.Write(10, ModStateScope.Global, 4) == applied,
                "The next ready player takes over");
            w.Ready(10, false); w.Step();
            Assert(w.Grants(10).Last() == "-Global" && w.Write(10, ModStateScope.Global, 5) == rejected, "An executor can step down");
            w.Ready(12); w.Ready(11); w.Step();
            Assert(w.Grants(Math.Min(w.Net(11), w.Net(12)) == w.Net(11) ? 11u : 12u).Contains("+Global") &&
                w.Grants(11).Concat(w.Grants(12)).Count(g => g == "+Global") == 1, "The lowest NetId wins among several");
            farLead = 12;

            // 2. A place belongs to the group that is there, a loose item to the group beside it.
            const uint loose = 70001, held = 70002, inBox = 70003, box = 70004;
            Vector3 port = new Vector3(400f, 0f, 0f);
            w.Host.Database.Items[loose] = new ItemRecord { ItemId = loose, PrefabIndex = 1, LocalPos = port };
            w.Host.Database.Items[box] = new ItemRecord { ItemId = box, PrefabIndex = 1, LocalPos = port };
            w.Host.Database.Items[inBox] = new ItemRecord { ItemId = inBox, PrefabIndex = 1, Placement = ItemPlacementKind.Container, ParentItemId = box };
            w.Host.Database.Items[held] = new ItemRecord { ItemId = held, PrefabIndex = 1, Placement = ItemPlacementKind.PlayerHand,
                HolderPlayerId = id[2].PlayerId, LocalPos = port };
            Assert(w.Write(nearLead, ModStateScope.Scene, 1, "port") == rejected, "A place nobody asked for has no owner");
            w.Scene(nearMate, "port", port); w.Step();
            Assert(w.Grants(nearLead).Contains("+Scene:port") && !w.Grants(nearMate).Contains("+Scene:port"), "The leader of the nearby group owns the place");
            Assert(w.Write(farLead, ModStateScope.Scene, 9, "port") == rejected && w.Write(nearMate, ModStateScope.Scene, 9, "port") == rejected &&
                w.Write(nearLead, ModStateScope.Scene, 2, "port") == applied, "Only that leader writes the place");
            foreach (uint item in new[] { loose, inBox })
                Assert(w.Write(farLead, ModStateScope.Item, 9, item: item) == rejected && w.Write(nearLead, ModStateScope.Item, 2, item: item) == applied,
                    "Only the group beside item " + item + " writes it");
            Assert(w.Write(nearLead, ModStateScope.Item, 9, item: held) == rejected && w.Write(farLead, ModStateScope.Item, 2, item: held) == applied,
                "A held item follows its holder");
            Assert(w.Write(nearMate, ModStateScope.Player, 2, entity: id[nearMate - 10].PlayerId) == applied &&
                w.Write(nearLead, ModStateScope.Player, 9, entity: id[nearMate - 10].PlayerId) == rejected, "Everyone writes their own player state");

            // 3. The old policy keeps its meaning for mods built for API 4.
            Assert(w.Write(farLead, ModStateScope.Item, 3, item: loose, policy: ModWritePolicy.BubbleLeaderOnly, key: 2) == applied,
                "BubbleLeaderOnly still accepts any leader");

            // 4. The group sails away and another one arrives. A late write by the former owner changes nothing.
            w.Move(10, near + new Vector3(0f, 0f, 1200f)); w.Move(11, near + new Vector3(0f, 0f, 1220f)); w.Step();
            Assert(w.Grants(nearLead).Count(g => g.EndsWith("Scene:port")) == 1, "The owner keeps the place within the split distance");
            w.Move(10, near + new Vector3(0f, 0f, 9000f)); w.Move(11, near + new Vector3(0f, 0f, 9020f)); w.Step();
            Assert(w.Grants(nearLead).Last() == "-Scene:port" && w.Write(nearLead, ModStateScope.Scene, 8, "port") == rejected &&
                w.Write(nearLead, ModStateScope.Item, 8, item: loose) == rejected, "The group that left loses the place and its items");
            w.Step(30); // The boats at the pier are parked before the next visitors come.
            w.Move(12, port); w.Step();
            Assert(w.Grants(12).Contains("+Scene:port") && w.Write(12, ModStateScope.Scene, 7, "port") == applied &&
                w.Write(12, ModStateScope.Item, 7, item: loose) == applied, "The group that arrived takes over");
            Assert(w.Write(nearLead, ModStateScope.Scene, 8, "port") == rejected &&
                w.Host.ModApi.TryGetScene("port", w.ModId, 1, out byte[] stored, out _) && stored[0] == 7, "The late write is refused and the new value stays");

            // 5. The place ends with its last visitor.
            w.Scene(nearMate, "port", port, acquire: false); w.Step();
            Assert(w.Grants(12).Last() == "-Scene:port" && w.Write(12, ModStateScope.Scene, 8, "port") == rejected, "A released place has no owner");
            int sent = w.Grants(10).Length + w.Grants(11).Length + w.Grants(12).Length;
            w.Step(3);
            Assert(w.Grants(10).Length + w.Grants(11).Length + w.Grants(12).Length == sent, "Nothing is sent while nothing changes");

            // 6. A client that does not know the policy still reads the state.
            w.T.Sent.Clear();
            w.Join(14, id[4], port, MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional));
            var baseline = w.T.Sent.Where(p => p.SessionId == 14).Select(p => p.Msg).OfType<ModStateBaselineMsg>().SelectMany(b => b.Entries)
                .Where(e => e.ModId == w.ModId).ToArray();
            Assert(baseline.Length > 0 && baseline.All(e => e.WritePolicy <= ModWritePolicy.ServerPluginOnly), "An older client gets a policy it can read at join");
            w.Step();
            Assert((V5Ack(w.T, 14).EffectiveModApis.Single(e => e.ModId == w.ModId).NegotiatedFlags & ModScopeWire.ScopesNegotiated) == 0,
                "The server offers ownership only to clients that understand it");
            w.Step(12);
            Assert(w.Leader(12, 14) == 12, "The newcomer follows the player who was there");
            w.T.Sent.Clear();
            Assert(w.Write(12, ModStateScope.Item, 6, item: loose) == applied, "The owner still writes");
            ModStateDeltaEntry Delta(uint sid) => w.T.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<ModStateDeltaMsg>().Single().Entries.Single();
            Assert(Delta(14).WritePolicy == ModWritePolicy.ServerPluginOnly && Delta(12).WritePolicy == ModWritePolicy.ScopeAuthorityOnly,
                "Later changes are translated for the older client only");
            w.Leave(12); w.Step();
            Assert(w.Leader(14) == 14 && w.Write(14, ModStateScope.Item, 5, item: loose) == rejected, "An older client never becomes the owner");
        }
    }
}
