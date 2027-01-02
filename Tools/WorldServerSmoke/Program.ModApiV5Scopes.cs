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
        internal readonly uint ModId;
        internal ClientPrefabGroup[] Prefabs = Array.Empty<ClientPrefabGroup>();
        private readonly Dictionary<uint, uint> _nets = new Dictionary<uint, uint>();
        private long _now = 100000L;

        internal V5World(string tempRoot, string name, string modGuid = V5Guid) {
            ModId = ModIdHasher.ComputeModId(modGuid);
            Host = ModId == GalleyScopedItem.ModId ? V5Host(tempRoot,T,null,new ServerConfig {WorldId=name,WorldName=name,Port=0,UseRealStarterWorld=false,ShareMods=false,DurableCommandWorld=true}) : V5Host(tempRoot,name,T,null);
        }

        internal string LastError = ""; // Why the server refused the last write.

        internal uint Net(uint sid) => _nets[sid];
        internal ActiveBubble Group(uint sid) => Host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(_nets[sid]));
        internal uint Leader(params uint[] sids) => sids.Single(s => Group(s).LeaderNetId == _nets[s]);

        internal void Join(uint sid, ClientIdentity id, Vector3 at, params ModRegistrationRecord[] mods)
        {
            uint net = V5Join(Host, T, sid, id, mods.Length == 0 ? new[] { V5ScopeMod() } : mods, null, out string reject, at, Prefabs);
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
            Guid entity = default, ModWritePolicy policy = ModWritePolicy.ScopeAuthorityOnly, ushort key = 1, uint? expected = null, byte[] raw = null)
        {
            Guid request = Guid.NewGuid();
            SendModWireMsg(Host, sid, new ModStateWriteMsg
            {
                ModId = ModId, ClientRequestGuid = request, WriteMode = ModStateWriteMode.DurableWalTransaction,
                Ops = new[] { new ModStateWriteOp { Scope = scope, KeyId = key, EntityUInt = item, EntityGuid = entity, EntitySceneKey = scene,
                    WritePolicy = policy, Value = raw ?? new[] { value }, ExpectedRevision = expected ?? 0u,
                    OpFlags = ModStateOpFlags.Persistent | (expected.HasValue ? ModStateOpFlags.CheckExpectedRevision : 0) } },
            });
            OperationReceiptMsg receipt = T.Sent.Select(p => p.Msg).OfType<OperationReceiptMsg>().Last(r => r.ClientRequestGuid == request);
            LastError = receipt.Status == (byte)OperationReceiptStatus.Rejected ? System.Text.Encoding.UTF8.GetString(receipt.ResultPayload ?? new byte[0]) : "";
            return (OperationReceiptStatus)receipt.Status;
        }

        public void Dispose() => Host.Dispose();
    }

    private static void OnPacketReceived(this WorldServerHost host, uint sid, BubbleControlEnvelopeMsg msg) => SendModWireMsg(host, sid, msg);

    private static void TestModApiV5ScopeAuthority(string tempRoot)
    {
        TestModItemScopeProof(tempRoot);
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
        // The middle item is within reach of each separate group; only the elected
        // leader writes it, even when both native clients have a visible replica.
        using (var w = new V5World(tempRoot, "v5-overlapping-shore"))
        {
            const uint shore = 70006;
            w.Host.Database.Items[shore] = new ItemRecord { ItemId = shore, PrefabIndex = 1, LocalPos = new Vector3(900f, 0f, 0f) };
            w.Join(30, id[0], Vector3.zero);
            w.Join(31, id[1], new Vector3(2000f, 0f, 0f)); w.Step(12);
            Assert(w.Group(30).BubbleId != w.Group(31).BubbleId && w.Leader(30) == 30 && w.Leader(31) == 31,
                "The interacting players lead distinct bubbles");
            Assert(w.Write(31, ModStateScope.Item, 9, item: shore) == rejected && w.Write(30, ModStateScope.Item, 1, item: shore) == applied,
                "Both groups are in reach but only the nearest leader writes the item");
            w.Move(31, new Vector3(1725f, 0f, 0f)); w.Step(2);
            Assert(w.Group(30).BubbleId != w.Group(31).BubbleId &&
                w.Write(30, ModStateScope.Item, 9, item: shore) == rejected && w.Write(31, ModStateScope.Item, 2, item: shore) == applied,
                "Moving within the overlap transfers responsibility without merging groups");
            w.Leave(31); w.Step();
            Assert(w.Write(30, ModStateScope.Item, 3, item: shore) == applied,
                "Leaving releases the overlapping item to the remaining leader");
            // Re-acquiring a scene after the last visitor releases it before Step() re-anchors its position.
            w.Scene(30, "reanchor", Vector3.zero, acquire: true);
            w.Scene(30, "reanchor", Vector3.zero, acquire: false);
            w.Join(32, id[2], far); w.Step(12);
            w.Scene(32, "reanchor", far, acquire: true);
            w.Step();
            Assert(w.Write(32, ModStateScope.Scene, 88, scene: "reanchor") == applied,
                "Scene re-acquired before Step() after last visitor left updates its anchor position");
        }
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

    // Two groups work on different things at the same time, meet, change leaders and part; then the server crashes.
    private static void TestModApiV5TwoGroups(string tempRoot)
    {
        const OperationReceiptStatus applied = OperationReceiptStatus.Applied, rejected = OperationReceiptStatus.Rejected;
        const uint chest = 70001, lamp = 70002;
        ClientIdentity[] id = Enumerable.Range(0, 5).Select(_ => IdentityCrypto.GenerateIdentity()).ToArray();
        Vector3 port = new Vector3(400f, 0f, 0f), farm = new Vector3(100000f, 0f, 0f), side = new Vector3(20f, 0f, 0f);
        using (var setup = new V5World(tempRoot, "v5-groups"))
        {
            setup.Host.Database.Items[chest] = new ItemRecord { ItemId = chest, PrefabIndex = 1, LocalPos = port };
            setup.Host.Database.Items[lamp] = new ItemRecord { ItemId = lamp, PrefabIndex = 1, LocalPos = farm };
        }

        var last = new Dictionary<string, byte>();
        byte counter = 0;
        uint Revision(V5World w, string key, out byte value)
        {
            byte[] stored; uint revision;
            bool found = key == "chest" || key == "lamp" ? w.Host.ModApi.TryGetItem(key == "chest" ? chest : lamp, w.ModId, 1, out stored, out revision)
                : key == "world" ? w.Host.ModApi.TryGetGlobal(w.ModId, 1, out stored, out revision)
                : w.Host.ModApi.TryGetScene(key, w.ModId, 1, out stored, out revision);
            value = found ? stored.Single() : (byte)0;
            return found ? revision : 0u;
        }
        OperationReceiptStatus Put(V5World w, uint sid, string key, uint? expected = null)
        {
            uint current = Revision(w, key, out _);
            ModStateScope scope = key == "chest" || key == "lamp" ? ModStateScope.Item : key == "world" ? ModStateScope.Global : ModStateScope.Scene;
            OperationReceiptStatus status = w.Write(sid, scope, ++counter, scope == ModStateScope.Scene ? key : "",
                key == "chest" ? chest : key == "lamp" ? lamp : 0u, expected: expected ?? current);
            if (status == applied) last[key] = counter;
            return status;
        }
        void Check(V5World w, string when)
        {
            foreach (KeyValuePair<string, byte> kv in last)
            {
                Revision(w, kv.Key, out byte value);
                Assert(value == kv.Value, when + ": " + kv.Key + " holds " + value + ", last accepted " + kv.Value);
            }
        }

        var world = new V5World(tempRoot, "v5-groups");
        try
        {
            world.Join(10, id[0], port); world.Join(11, id[1], port + side);
            world.Join(12, id[2], farm); world.Join(13, id[3], farm + side);
            world.Scene(10, "port", port); world.Scene(12, "farm", farm); world.Ready(12);
            world.Step(12);
            uint a = world.Leader(10, 11), b = world.Leader(12, 13);

            // At the same time, each at their own place.
            for (int round = 0; round < 5; round++)
                foreach (string key in new[] { "chest", "lamp", "port", "farm", "world" })
                {
                    OperationReceiptStatus status = Put(world, key == "world" ? 12u : key == "chest" || key == "port" ? a : b, key);
                    Assert(status == applied, "Both groups save, round " + round + ": " + key + " " + status + " " + world.LastError);
                }
            Assert(Put(world, a, "lamp") == rejected && Put(world, b, "port") == rejected && Put(world, a, "farm") == rejected, "Neither writes for the other");
            Assert(Put(world, a, "chest", Revision(world, "chest", out _) - 1u) == OperationReceiptStatus.Conflict, "An outdated change is a conflict");
            Check(world, "Apart");

            // They meet at the port. The farm is empty, so nobody writes there.
            world.Move(12, port + side * 2); world.Move(13, port + side * 3); world.Step(12);
            uint common = world.Leader(10, 11, 12, 13);
            Assert(world.Group(10).BubbleId == world.Group(13).BubbleId, "One group");
            foreach (uint sid in new uint[] { 10, 11, 12, 13 })
                Assert(Put(world, sid, "chest") == (sid == common ? applied : rejected) && Put(world, sid, "port") == (sid == common ? applied : rejected) &&
                    Put(world, sid, "farm") == rejected && Put(world, sid, "lamp") == rejected, "One leader writes for the common group: " + sid);
            Assert(Put(world, 12, "world") == applied, "Meeting does not move the world's executor");

            // The leader leaves; the next one continues from the stored version.
            world.Leave(common); world.Step(12);
            uint[] rest = new uint[] { 10, 11, 12, 13 }.Where(s => s != common).ToArray();
            uint next = world.Leader(rest);
            if (common == 10) world.Scene(next, "port", port);
            if (common == 12) world.Scene(next, "farm", farm);
            world.Step();
            Assert(Put(world, next, "chest") == applied && Put(world, next, "port") == applied, "The next leader takes over");
            Check(world, "After the leader left");

            // They part: one goes to the farm, the others stay.
            uint traveller = rest.First(s => s != next);
            world.Move(traveller, farm); world.Scene(traveller, "farm", farm); world.Step(12);
            uint home = world.Leader(rest.Where(s => s != traveller).ToArray());
            Assert(Put(world, traveller, "lamp") == applied && Put(world, traveller, "farm") == applied && Put(world, traveller, "chest") == rejected &&
                Put(world, home, "chest") == applied && Put(world, home, "port") == applied && Put(world, home, "lamp") == rejected, "Each group has its own things again");
            Check(world, "Apart again");
        }
        finally { world.Host.SimulateCrashDispose(); }

        using (var again = new V5World(tempRoot, "v5-groups"))
        {
            Assert(again.Host.ReplayedWalRecords > 0, "The log is replayed after the crash");
            Assert(last.Count == 5, "Every key was written");
            Check(again, "After the crash");
            again.Join(14, id[4], port);
            var seen = again.T.Sent.Where(p => p.SessionId == 14).Select(p => p.Msg).OfType<ModStateBaselineMsg>().SelectMany(m => m.Entries)
                .Where(e => e.ModId == again.ModId).ToArray();
            Assert(seen.Length == 5 && seen.Select(e => e.Scope + ":" + e.EntityUInt + ":" + e.EntitySceneKey).Distinct().Count() == 5,
                "A new player gets every entry once: " + seen.Length);
            Assert(seen.Single(e => e.EntitySceneKey == "farm").Value.Single() == last["farm"], "With the last accepted value");
        }
    }
}
