using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunJoinRefreshTests(string root)
    {
        Test("HostThisGame T22: writes during load trigger one refresh equal to a fresh snapshot without WAL writes",
            () => TestJoinRefreshWritesDuringLoad(root));
        Test("HostThisGame T22: write at every join point and post-grant live delivery",
            () => TestJoinRefreshWriteAtEveryPoint(root));
        Test("HostThisGame T22: quiet load sends no refresh; two guests, repeated JoinApplied, mid-refresh disconnect",
            () => TestJoinRefreshEdgeCases(root));
        Test("HostThisGame T22: refresh admission never grants boat simulation lease before LeaseReady",
            () => TestJoinRefreshDoesNotGrantLeaseEarly(root));
        Test("HostThisGame T22: route change, world epoch change and queue overflow still restart",
            () => TestJoinRefreshRestartsOnRouteEpochOverflow(root));
        Test("HostThisGame T22: sold or stored boat under loading guest falls back to pier with port items",
            () => TestJoinRefreshGoneSupportBoatFallback(root));
        Test("HostThisGame T22: native lamp sockets updated during load are right after refresh admission",
            () => TestJoinRefreshNativeLampSockets(root));
    }

    private static byte[] ExtractRefreshBootstrapRaw(CapturingTransport wire, uint sessionId, int expectedBootstrapIndex)
    {
        var packets = wire.Sent.Where(p => p.SessionId == sessionId && p.Channel == PeerExt.BulkStateChannel).ToList();
        int seen = 0;
        JoinBootstrapBeginMsg begin = null;
        var chunks = new List<JoinBootstrapChunkMsg>();
        JoinBootstrapEndMsg end = null;
        bool collecting = false;
        foreach (var p in packets)
        {
            if (p.Msg is JoinBootstrapBeginMsg b)
            {
                if (seen == expectedBootstrapIndex)
                {
                    begin = b;
                    chunks.Clear();
                    collecting = true;
                }
                seen++;
            }
            else if (collecting && p.Msg is JoinBootstrapChunkMsg c)
            {
                chunks.Add(c);
            }
            else if (collecting && p.Msg is JoinBootstrapEndMsg e)
            {
                end = e;
                collecting = false;
                break;
            }
        }
        Assert(begin != null && end != null && end.Ok && chunks.Count == begin.ChunkCount,
            "missing or incomplete bootstrap #" + expectedBootstrapIndex + " for session " + sessionId);
        chunks.Sort((a, b) => a.ChunkIndex.CompareTo(b.ChunkIndex));
        byte[] packed = new byte[begin.TotalBytes];
        int offset = 0;
        foreach (var c in chunks)
        {
            Buffer.BlockCopy(c.Data, 0, packed, offset, c.Data.Length);
            offset += c.Data.Length;
        }
        Assert(offset == begin.TotalBytes, "packed bootstrap byte count mismatch");
        byte[] raw = begin.RawBytes == begin.TotalBytes
            ? packed
            : SaveCompression.Unpack(packed, begin.RawBytes);
        Assert(raw != null && raw.Length == begin.RawBytes && Crc32.Compute(raw) == begin.PayloadCrc32,
            "refresh bootstrap decompression or CRC mismatch");
        return raw;
    }

    private static void AssertRefreshAdmissionAndSnapshotMatchesFresh(
        WorldServerHost host, CapturingTransport wire, uint sid, ScopedJoinKey key, ScopedJoinFence initialFence,
        out ScopedJoinFence refreshFence, out JoinBootstrapData refreshDecoded)
    {
        int beforeSentCount = wire.Sent.Count;
        ulong opBeforeApplied = host.Database.LastOperationId;
        uint revBeforeApplied = host.Database.DomainRevision;
        var sessionBefore = host.Sessions.ById[sid];
        byte[] freshAtRefresh = host.Database.BuildJoinBootstrapRaw(sessionBefore.PlayerId, host.Database.ServerTick,
            fullWorldExport: false,
            includeEoConditions: (sessionBefore.ModFeatures & ModFeatures.EconomyCargoCondition124) != 0);

        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, initialFence));

        Assert(host.Database.LastOperationId == opBeforeApplied && host.Database.DomainRevision == revBeforeApplied,
            "refresh must not write to the WAL/journal (op " + opBeforeApplied + "->" + host.Database.LastOperationId + ")");
        Assert(ScopedSent(wire, sid, ScopedAuthorityOp.Resnapshot).Length == 0,
            "refresh path must not send Resnapshot");

        var refreshes = ScopedSent(wire, sid, ScopedAuthorityOp.JoinRefresh);
        ScopedJoinFence rf = default;
        Assert(refreshes.Length == 1 && ScopedAuthorityWire.TryFence(refreshes[0], out rf),
            "expected exactly one valid JoinRefresh, got " + refreshes.Length);
        refreshFence = rf;
        Assert(rf.Key.Equals(key) && rf.Bubble == initialFence.Bubble &&
               rf.Epoch == initialFence.Epoch &&
               rf.Interactive != initialFence.Interactive &&
               rf.Market != initialFence.Market &&
               rf.Bulk != initialFence.Bulk,
            "JoinRefresh must keep key and route with three new barriers");

        // Verify wire order of refresh step 3: JoinRefresh (interactive) -> snapshot (bulk) -> 3 barriers -> LiveGranted (interactive)
        var afterPackets = wire.Sent.Skip(beforeSentCount).Where(p => p.SessionId == sid).ToList();
        int idxRefresh = afterPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Msg is BubbleControlEnvelopeMsg e && e.SubType == (ushort)ScopedAuthorityOp.JoinRefresh);
        int idxSnapBegin = afterPackets.FindIndex(p => p.Channel == PeerExt.BulkStateChannel && p.Msg is JoinBootstrapBeginMsg);
        int idxSnapEnd = afterPackets.FindIndex(p => p.Channel == PeerExt.BulkStateChannel && p.Msg is JoinBootstrapEndMsg);
        int idxB0 = afterPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Msg is CatchUpBarrierMsg b && b.ChannelIndex == PeerExt.InteractiveChannel && b.Seq == rf.Interactive);
        int idxB1 = afterPackets.FindIndex(p => p.Channel == PeerExt.MarketChannel &&
            p.Msg is CatchUpBarrierMsg b && b.ChannelIndex == PeerExt.MarketChannel && b.Seq == rf.Market);
        int idxB2 = afterPackets.FindIndex(p => p.Channel == PeerExt.BulkStateChannel &&
            p.Msg is CatchUpBarrierMsg b && b.ChannelIndex == PeerExt.BulkStateChannel && b.Seq == rf.Bulk);
        int idxGrant = afterPackets.FindIndex(p => p.Channel == PeerExt.InteractiveChannel &&
            p.Msg is BubbleControlEnvelopeMsg e && e.SubType == (ushort)ScopedAuthorityOp.LiveGranted);

        Assert(idxRefresh >= 0 && idxSnapBegin > idxRefresh && idxSnapEnd >= idxSnapBegin &&
               idxB0 > idxSnapEnd && idxB1 > idxSnapEnd && idxB2 > idxSnapEnd &&
               idxGrant > idxB0 && idxGrant > idxB1 && idxGrant > idxB2,
            "refresh send order violated: refresh=" + idxRefresh + " begin=" + idxSnapBegin + " end=" + idxSnapEnd +
            " b0=" + idxB0 + " b1=" + idxB1 + " b2=" + idxB2 + " grant=" + idxGrant);

        var grants = ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted);
        Assert(grants.Length == 1 && ScopedAuthorityWire.TryFence(grants[0], out var grantedFence) &&
               grantedFence.Equals(rf),
            "LiveGranted must match the new refresh fence");
        Assert(host.Sessions.TryGetBySessionId(sid, out var s) && s.Stage == PeerJoinStage.Playing &&
               s.ScopedJoin.Equals(key),
            "guest must be admitted to Playing with immutable join key");

        byte[] refreshRaw = ExtractRefreshBootstrapRaw(wire, sid, expectedBootstrapIndex: 1);
        refreshDecoded = JoinBootstrapCodec.Decode(refreshRaw);
        Assert(refreshRaw.SequenceEqual(freshAtRefresh),
            "refresh snapshot must equal a fresh snapshot taken at the same moment");
    }

    private static void TestJoinRefreshWritesDuringLoad(string root)
    {
        var scenarios = new (string Name, Action<WorldServerHost, CapturingTransport, WorldClientSession, WorldClientSession, long[]> Mutate)[]
        {
            ("buy-item", (host, wire, other, guest, now) =>
            {
                var market = host.Database.Markets.Values.First();
                market.Shelves.Add(new ShopShelfState { MerchantKey = "test-merchant", SlotKey = 0, PrefabIndex = 54, Price = 10, CurrencyIndex = 0 });
                var rec = host.Economy.BuyShopItem(other.PlayerId, Guid.NewGuid(), market.PortId, "test-merchant", 0, now[0], out uint itemId);
                Assert(rec.Status == (byte)OperationReceiptStatus.Applied && itemId != 0, "buy shop item failed: status=" + rec.Status);
            }),
            ("sell-item", (host, wire, other, guest, now) =>
            {
                var market = host.Database.Markets.Values.First();
                uint itemId = host.Database.AllocateItemId();
                host.Database.Items[itemId] = new ItemRecord
                {
                    ItemId = itemId, PrefabIndex = 54, Placement = ItemPlacementKind.WorldShore,
                    LocalPos = guest.Routing.RealPos, OwnerPlayerId = other.PlayerId, IsSold = true,
                };
                var rec = host.Economy.SellTradeCargo(other.PlayerId, Guid.NewGuid(), market.PortId, 0, new[] { itemId }, 25, now[0]);
                Assert(rec.Status == (byte)OperationReceiptStatus.Applied, "sell trade cargo failed: status=" + rec.Status);
            }),
            ("take-and-deliver-mission", (host, wire, other, guest, now) =>
            {
                var ports = host.Database.Markets.Values.Take(2).ToArray();
                int p0 = ports[0].PortId, p1 = ports.Length > 1 ? ports[1].PortId : ports[0].PortId;
                var acc = host.Economy.AcceptMission(other.PlayerId, Guid.NewGuid(), p0, p1, 54, 1, 100, 0, 5,
                    guest.Routing.RealPos, now[0], out Guid contractId, out uint[] cargoIds);
                Assert(acc.Status == (byte)OperationReceiptStatus.Applied && cargoIds.Length == 1, "accept mission failed: status=" + acc.Status);
                var del = host.Economy.DeliverMissionCargo(other.PlayerId, Guid.NewGuid(), contractId, cargoIds[0], p1, now[0] + 100);
                Assert(del.Status == (byte)OperationReceiptStatus.Applied, "deliver mission failed: status=" + del.Status);
            }),
            ("buy-refit-store-transfer-boat", (host, wire, other, guest, now) =>
            {
                ushort cloneIdx = host.Database.AllocateClonedBoatIndex();
                Assert(host.Economy.PurchaseCloneVessel(other.PlayerId, 10, cloneIdx, 50,
                    new Vector3(50, 0, 50), Quaternion.identity, now[0], out var bought, out string buyErr),
                    "purchase clone failed: " + buyErr);
                ushort keepIdx = host.Database.AllocateClonedBoatIndex();
                Assert(host.Economy.PurchaseCloneVessel(other.PlayerId, 10, keepIdx, 50,
                    new Vector3(70, 0, 70), Quaternion.identity, now[0] + 5, out _, out string keepErr),
                    "purchase second clone failed: " + keepErr);
                var refit = host.Economy.RefitVessel(other.PlayerId, Guid.NewGuid(), bought.VesselId, Guid.NewGuid(),
                    10, 0, new[] { 1, 2 }, new[] { 3, 4 }, now[0] + 10, out _);
                Assert(refit.Status == (byte)OperationReceiptStatus.Applied, "refit failed: status=" + refit.Status);

                var starter = host.Database.AddStarterVessel(40, new Vector3(90, 0, 90));
                starter.IsStarterVessel = true;
                starter.HasLeftStarterHarbour = false;
                starter.OwnerCrewId = host.Database.Players[other.PlayerId].CrewId;
                Assert(host.Economy.StoreIdleStarterVessel(starter.VesselId, now[0] + 20, out _), "store idle starter failed");

                var targetCrew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Target Crew" };
                host.Database.Crews[targetCrew.CrewId] = targetCrew;
                Assert(host.Economy.TransferCrewVessel(other.PlayerId, bought.VesselId, bought.BoatIndex,
                    targetCrew.CrewId, Guid.Empty, now[0] + 30, out _, out string trErr), "transfer boat failed: " + trErr);
            }),
            ("buy-house", (host, wire, other, guest, now) =>
            {
                Assert(host.Economy.PurchaseExclusiveHouse(other.PlayerId, 201, 50, now[0], out string err),
                    "buy house failed: " + err);
            }),
            ("shared-crew-money", (host, wire, other, guest, now) =>
            {
                ScopedSend(host, other.SessionId, new WalletDeltaMsg { Seq = 0x80000011u, Delta = new[] { 77, 0, 0, 0 } });
            }),
            ("guest-own-record", (host, wire, other, guest, now) =>
            {
                Assert(host.Economy.SyncPlayerReputation(guest.PlayerId, new[] { 33, 12, 0, 0 }, now[0]),
                    "guest rep write failed");
            }),
            ("over-512-records", (host, wire, other, guest, now) =>
            {
                for (int i = 1; i <= ScopedPrivateJoinJournal.Capacity + 10; i++)
                {
                    Assert(host.Economy.SyncPlayerReputation(other.PlayerId, new[] { i, 0, 0, 0 }, now[0] + i),
                        "private rep write #" + i + " failed");
                }
            }),
        };

        int caseNum = 0;
        foreach (var sc in scenarios)
        {
            caseNum++;
            var wire = new CapturingTransport();
            var cfg = new ServerConfig
            {
                WorldId = "t22-sc-" + caseNum + "-" + sc.Name, Port = 0,
                RequireScopedAuthorityV1 = true,
                CrewMode = sc.Name == "buy-refit-store-transfer-boat"
                    ? ServerConfig.CrewModeSoloTeams
                    : ServerConfig.CrewModeSingleCrew,
            };
            using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
            var now = new long[] { 5000 };
            host.Tick(now[0]);

            var otherKey = ScopedBegin(host, cfg, wire, 10, new Vector3(10, 0, 10));
            ScopedSceneReady(host, otherKey);
            ScopedSend(host, 10, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, otherKey)));
            var other = host.Sessions.ById[10];
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[other.PlayerId], out _);
            for (int c = 0; c < wallet.Length; c++) wallet[c] = 500000;

            var guestKey = ScopedBegin(host, cfg, wire, 11, new Vector3(20, 0, 20));
            var guest = host.Sessions.ById[11];
            ScopedSceneReady(host, guestKey);
            var initialFence = ScopedFence(wire, guestKey);

            ulong opBeforeMutation = host.Database.LastOperationId;
            sc.Mutate(host, wire, other, guest, now);
            Assert(host.Database.LastOperationId > opBeforeMutation, sc.Name + " must commit at least one WAL op");

            AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 11, guestKey, initialFence, out _, out _);
        }
    }

    private static void TestJoinRefreshWriteAtEveryPoint(string root)
    {
        // Point 1: before ready; Point 2: between ready and fence (while deferred behind another joiner);
        // Point 3: between fence and JoinApplied; Point 4: right after grant (arrives as ordinary live change).
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "t22-points", Port = 0, RequireScopedAuthorityV1 = true, CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);

        var otherKey = ScopedBegin(host, cfg, wire, 1, new Vector3(10, 0, 10));
        ScopedSceneReady(host, otherKey);
        ScopedSend(host, 1, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, otherKey)));

        void Mutate(uint seq, int amount) =>
            ScopedSend(host, 1, new WalletDeltaMsg { Seq = seq, Delta = new[] { amount, 0, 0, 0 } });

        // Point 1: write before ClientBootstrapReady
        var k1 = ScopedBegin(host, cfg, wire, 2, new Vector3(20, 0, 20));
        Mutate(0x80000101u, 11);
        ScopedSceneReady(host, k1);
        var f1 = ScopedFence(wire, k1);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 2, k1, f1, out _, out var snap1);
        Assert(snap1.Player.Currencies[0] >= 11, "point 1 refresh must include write before ready");

        // Point 2: write between ClientBootstrapReady (deferred) and JoinFence
        var blockerKey = ScopedBegin(host, cfg, wire, 3, new Vector3(25, 0, 25));
        ScopedSceneReady(host, blockerKey);
        var blockerFence = ScopedFence(wire, blockerKey);
        var k2 = ScopedBegin(host, cfg, wire, 4, new Vector3(30, 0, 30),
            prepare: p => host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 });
        ScopedSceneReady(host, k2); // Deferred behind blocker's unapplied fence!
        Assert(ScopedSent(wire, 4, ScopedAuthorityOp.JoinFence).Length == 0, "guest 4 should be deferred behind blocker");
        Mutate(0x80000102u, 22);
        ScopedSend(host, 3, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, blockerFence));
        host.Tick(100); // Pumps deferred ready -> publishes JoinFence for guest 4!
        var f2 = ScopedFence(wire, k2);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 4, k2, f2, out _, out var snap2);
        Assert(snap2.Player.Currencies[0] >= 33, "point 2 refresh must include write between ready and fence");
        host.Tick(150);

        // Point 3 & 4: write between fence and JoinApplied, then write right after grant
        var k3 = ScopedBegin(host, cfg, wire, 5, new Vector3(35, 0, 35));
        ScopedSceneReady(host, k3);
        var f3 = ScopedFence(wire, k3);
        Mutate(0x80000103u, 33);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 5, k3, f3, out _, out var snap3);
        Assert(snap3.Player.Currencies[0] >= 66, "point 3 refresh must include write between fence and JoinApplied");

        int sentAfterGrant = wire.Sent.Count;
        Mutate(0x80000104u, 44);
        var postGrantFor5 = wire.Sent.Skip(sentAfterGrant).Where(p => p.SessionId == 5).ToList();
        Assert(!postGrantFor5.Any(p => p.Msg is BubbleControlEnvelopeMsg e && e.SubType == (ushort)ScopedAuthorityOp.JoinRefresh),
            "post-grant write must never trigger a second JoinRefresh");
        Assert(postGrantFor5.Any(p => p.Msg is WalletStateMsg w && w.Currency.Length > 0 && w.Currency[0] >= 110),
            "post-grant write must arrive as an ordinary live change");
    }

    // The host dispatches disconnect callbacks on its next poll. Stop delivery immediately
    // inside SendCommittedJoinBootstrap, before the end marker and the live grant.
    private sealed class RefreshDropTransport : IWorldServerTransport
    {
        internal readonly CapturingTransport Wire = new CapturingTransport();
        internal uint DropDuringRefresh;
        internal bool Dropped;
        public void SendToPeer(uint id, byte lane, DeliveryMethod method, INetMessage msg)
        {
            if (Dropped && id == DropDuringRefresh) return;
            Wire.SendToPeer(id, lane, method, msg);
            if (id == DropDuringRefresh && msg is JoinBootstrapChunkMsg) Dropped = true;
        }
        public void SendRawEnvelope(uint id, byte lane, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType type, ArraySegment<byte> payload)
        {
            if (!Dropped || id != DropDuringRefresh) Wire.SendRawEnvelope(id, lane, method, bubble, epoch, sender, type, payload);
        }
        public void SendRawDirect(uint id, byte lane, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        {
            if (!Dropped || id != DropDuringRefresh) Wire.SendRawDirect(id, lane, method, type, payload);
        }
        public void DisconnectPeer(uint id, RejectReason reason, string detail) => Wire.DisconnectPeer(id, reason, detail);
    }

    private static void TestJoinRefreshEdgeCases(string root)
    {
        var link = new RefreshDropTransport();
        var wire = link.Wire;
        var cfg = new ServerConfig
        {
            WorldId = "t22-edge", Port = 0, RequireScopedAuthorityV1 = true, CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), link, cfg);
        host.Tick(50);

        // 1. No relevant change -> no refresh and exact today's messages
        var quietKey = ScopedBegin(host, cfg, wire, 20, new Vector3(10, 0, 10));
        ScopedSceneReady(host, quietKey);
        var quietFence = ScopedFence(wire, quietKey);
        ScopedSend(host, 20, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, quietFence));
        Assert(ScopedSent(wire, 20, ScopedAuthorityOp.JoinRefresh).Length == 0 &&
               ScopedSent(wire, 20, ScopedAuthorityOp.Resnapshot).Length == 0 &&
               ScopedSent(wire, 20, ScopedAuthorityOp.LiveGranted).Length == 1 &&
               wire.Sent.Count(p => p.SessionId == 20 && p.Msg is JoinBootstrapBeginMsg) == 1 &&
               wire.Sent.Count(p => p.SessionId == 20 && p.Msg is CatchUpBarrierMsg) == 3,
            "quiet join must produce no refresh and identical messages to today");

        // 2. Two guests loading at once while world changes
        var g1 = ScopedBegin(host, cfg, wire, 21, new Vector3(15, 0, 15),
            prepare: p => host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 });
        var g2 = ScopedBegin(host, cfg, wire, 22, new Vector3(18, 0, 18),
            prepare: p => host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 });
        ScopedSend(host, 20, new WalletDeltaMsg { Seq = 0x80000201u, Delta = new[] { 55, 0, 0, 0 } });
        ScopedSceneReady(host, g1);
        ScopedSceneReady(host, g2); // Deferred until g1's fence finishes
        var f1 = ScopedFence(wire, g1);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 21, g1, f1, out _, out _);
        host.Tick(100);
        var f2 = ScopedFence(wire, g2);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 22, g2, f2, out _, out _);
        host.Tick(150);

        // 3. Repeated JoinApplied after a refresh: neither second refresh nor double admission
        int beforeRepeat = wire.Sent.Count;
        ScopedSend(host, 21, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, f1));
        Assert(ScopedSent(wire, 21, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
               wire.Sent.Count(p => p.SessionId == 21 && p.Msg is JoinBootstrapBeginMsg) == 2 &&
               !wire.Sent.Skip(beforeRepeat).Any(p => p.SessionId == 21 && p.Msg is WalletStateMsg),
            "repeated JoinApplied must neither send a second refresh nor re-run CompleteJoinAdmission");

        // 4. Disconnect in the middle of loading / refresh -> clean teardown, subsequent join works
        var g3 = ScopedBegin(host, cfg, wire, 23, new Vector3(22, 0, 22));
        ScopedSend(host, 20, new WalletDeltaMsg { Seq = 0x80000202u, Delta = new[] { 5, 0, 0, 0 } });
        ScopedSceneReady(host, g3);
        var f3 = ScopedFence(wire, g3);
        host.OnPeerDisconnected(23, "mid-load-drop");
        ScopedSend(host, 23, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, f3));
        Assert(!host.Sessions.TryGetBySessionId(23, out _), "disconnected session must stay removed");

        var mid = ScopedBegin(host, cfg, wire, 25, new Vector3(23, 0, 23));
        ScopedSend(host, 20, new WalletDeltaMsg { Seq = 0x80000204u, Delta = new[] { 5, 0, 0, 0 } });
        ScopedSceneReady(host, mid);
        var midFence = ScopedFence(wire, mid);
        link.DropDuringRefresh = 25;
        int cut = wire.Sent.Count;
        ScopedSend(host, 25, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, midFence));
        var delivered = wire.Sent.Skip(cut).Where(p => p.SessionId == 25).ToArray();
        Assert(link.Dropped && delivered.Last().Msg is JoinBootstrapChunkMsg &&
               !delivered.Any(p => p.Msg is JoinBootstrapEndMsg) &&
               ScopedSent(wire, 25, ScopedAuthorityOp.LiveGranted).Length == 0,
            "disconnect must interrupt refresh after a chunk and before End or LiveGranted");
        host.OnPeerDisconnected(25, "mid-refresh-drop");
        Assert(!host.Sessions.TryGetBySessionId(25, out _), "mid-refresh disconnect must release the session");

        var g4 = ScopedBegin(host, cfg, wire, 24, new Vector3(25, 0, 25));
        ScopedSend(host, 20, new WalletDeltaMsg { Seq = 0x80000205u, Delta = new[] { 5, 0, 0, 0 } });
        ScopedSceneReady(host, g4);
        var f4 = ScopedFence(wire, g4);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 24, g4, f4, out _, out _);
        host.OnPeerDisconnected(24, "disconnect-right-after-refresh");
        Assert(!host.Sessions.TryGetBySessionId(24, out _), "disconnect after refresh must clean up");
    }

    private static void TestJoinRefreshDoesNotGrantLeaseEarly(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "t22-lease-gate", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);

        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var key = ScopedBegin(host, cfg, wire, 30, ship.RealPos, ship);
        ScopedSceneReady(host, key);
        var fence = ScopedFence(wire, key);

        // Mutate world so JoinApplied triggers JoinRefresh + LiveGranted + CompleteJoinAdmission
        Assert(host.Economy.PurchaseExclusiveHouse(host.Sessions.ById[30].PlayerId, 201, 0, 50, out _), "house write");
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 30, key, fence, out _, out _);

        var session = host.Sessions.ById[30];
        Assert(!host.CanPublishScopedVessel(session, ship.BoatIndex),
            "refresh admission must not allow simulating the boat before LeaseReady");
        host.Tick(100);
        Assert(!host.CanPublishScopedVessel(session, ship.BoatIndex),
            "LeasePrepare alone must not allow simulating the boat before LeaseReady");
        var offer = ScopedSent(wire, 30, ScopedAuthorityOp.LeasePrepare).Last();
        Assert(ScopedAuthorityWire.TryLease(offer, out var lease) && lease.Holder.Equals(key) &&
               lease.Vessel == ship.VesselId, "LeasePrepare must bind the original immutable join key");
        ScopedSend(host, 30, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(session, ship.BoatIndex) &&
               ScopedSent(wire, 30, ScopedAuthorityOp.LeaseGranted).Length == 1,
            "boat simulation opens only after client LeaseReady");
    }

    private static void TestJoinRefreshRestartsOnRouteEpochOverflow(string root)
    {
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "t22-restarts", Port = 0, RequireScopedAuthorityV1 = true };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);

        // 1. Route change at JoinApplied -> Resnapshot, NOT JoinRefresh
        var k1 = ScopedBegin(host, cfg, wire, 40, new Vector3(10, 0, 10));
        ScopedSceneReady(host, k1);
        var f1 = ScopedFence(wire, k1);
        host.Sessions.ById[40].Routing.BubbleEpoch = f1.Epoch + 1;
        ScopedSend(host, 40, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, f1));
        Assert(ScopedSent(wire, 40, ScopedAuthorityOp.Resnapshot).Length == 1 &&
               ScopedSent(wire, 40, ScopedAuthorityOp.JoinRefresh).Length == 0 &&
               ScopedSent(wire, 40, ScopedAuthorityOp.LiveGranted).Length == 0,
            "route change must still restart with Resnapshot");
        host.OnPeerDisconnected(40, "cleanup");

        // 2. WorldEpoch change before ready -> Resnapshot, NOT JoinRefresh
        var k2 = ScopedBegin(host, cfg, wire, 41, new Vector3(10, 0, 10));
        host.Database.WorldEpoch++;
        ScopedSceneReady(host, k2);
        Assert(ScopedSent(wire, 41, ScopedAuthorityOp.Resnapshot).Length == 1 &&
               ScopedSent(wire, 41, ScopedAuthorityOp.JoinRefresh).Length == 0,
            "different world epoch must still restart with Resnapshot");
        host.OnPeerDisconnected(41, "cleanup");

        // 3. Catch-up queue overflow during LoadingBootstrap -> Resnapshot, NOT JoinRefresh
        var ovWire = new CapturingTransport();
        var ovCfg = new ServerConfig
        {
            WorldId = "t22-restarts-overflow", Port = 0, RequireScopedAuthorityV1 = true,
            CatchUpMaxPendingDeltas = 2,
        };
        using var ovHost = new WorldServerHost(Path.Combine(root, ovCfg.WorldId), ovWire, ovCfg);
        ovHost.Tick(50);
        var kOv = ScopedBegin(ovHost, ovCfg, ovWire, 42, new Vector3(10, 0, 10));
        var ovSess = ovHost.Sessions.ById[42];
        var enqueueMethod = typeof(WorldServerHost).GetMethod("EnqueueCatchUp",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert(enqueueMethod != null, "EnqueueCatchUp must exist");
        for (int i = 0; i < 4; i++)
            enqueueMethod.Invoke(ovHost, new object[] { ovSess, PeerExt.InteractiveChannel, new GameplayNoticeMsg { Kind = GameplayNoticeKind.ActionUnavailable, Detail = "overflow-" + i } });
        Assert(ScopedSent(ovWire, 42, ScopedAuthorityOp.Resnapshot).Length == 1 &&
               ScopedSent(ovWire, 42, ScopedAuthorityOp.JoinRefresh).Length == 0 &&
               ScopedSent(ovWire, 42, ScopedAuthorityOp.LiveGranted).Length == 0,
            "overflowing catch-up queue must restart with Resnapshot");
        ScopedSceneReady(ovHost, kOv);
        Assert(ScopedSent(ovWire, 42, ScopedAuthorityOp.JoinFence).Length == 0 &&
               ScopedSent(ovWire, 42, ScopedAuthorityOp.LiveGranted).Length == 0,
            "overflowed session must not proceed to fence or grant");
    }

    private static void TestJoinRefreshGoneSupportBoatFallback(string root)
    {
        // Case A: boat under loading guest is stored during load (StoreIdleStarterVessel does NOT reset pr.SupportKind)
        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "t22-stored-boat", Port = 0, RequireScopedAuthorityV1 = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
        };
        using (var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg))
        {
            host.Tick(50);
            WorldDatabase.GetRegionStarterSpec(1, out _, out _, out _, out Vector3 emeraldDock, out _, out _, out _, out _, out _, out _);
            var starter = host.Database.AddStarterVessel(40, emeraldDock + new Vector3(10f, 0f, 10f));
            starter.IsStarterVessel = true;
            starter.StarterRegion = 1;
            starter.HasLeftStarterHarbour = false;

            // Place a shore item near Emerald dock (far from origin 0,0,0!)
            uint portItemId = host.Database.AllocateItemId();
            host.Database.Items[portItemId] = new ItemRecord
            {
                ItemId = portItemId, PrefabIndex = 54, Placement = ItemPlacementKind.WorldShore,
                LocalPos = emeraldDock + new Vector3(5f, 0f, 5f), IsSold = true,
            };

            var guestKey = ScopedBegin(host, cfg, wire, 51, new Vector3(0f, 1.8f, 0f), starter, prepare: p =>
            {
                starter.OwnerCrewId = p.CrewId;
                p.SupportPos = new Vector3(0f, 1.8f, 0f);
                host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 };
            });
            ScopedSceneReady(host, guestKey);
            var fence = ScopedFence(wire, guestKey);

            var replayDb = host.Database.CloneSnapshot();
            // Store the starter boat while the guest is loading the scene
            Assert(host.Economy.StoreIdleStarterVessel(starter.VesselId, 1000, out var stored) && stored.IsStored,
                "starter vessel must store cleanly during guest load");
            var guestBefore = host.Database.Players[host.Sessions.ById[51].PlayerId];
            // Verify StoreIdleStarterVessel left SupportKind == Vessel so refresh must call EnsurePlayerSupportNotStored
            Assert(guestBefore.SupportKind == SupportAnchorKind.Vessel && guestBefore.SupportVesselId == starter.VesselId,
                "fixture precondition: stored boat leaves SupportKind as Vessel until join fallback");

            ulong opBeforeApplied = host.Database.LastOperationId;
            ScopedSend(host, 51, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(host.Database.LastOperationId == opBeforeApplied, "EnsurePlayerSupportNotStored during refresh must not write WAL");
            Assert(ScopedSent(wire, 51, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
                   ScopedSent(wire, 51, ScopedAuthorityOp.LiveGranted).Length == 1 &&
                   host.Sessions.ById[51].Stage == PeerJoinStage.Playing,
                "stored boat under loading guest must refresh and admit");

            WalJournal.ScanReadOnly(host.Storage.WorldDirectory, replayDb.LastOperationId, out var changes);
            var receipts = new ReceiptCache();
            var replayEconomy = new EconomyEngine(replayDb, host.Wal, receipts);
            var replay = WalTransactionService.CreateStandardReplayRouter(replayDb, host.Wal, receipts, replayEconomy, null);
            Assert(replay.ReplayAll(changes) == 1 && replayDb.Vessels[starter.VesselId].IsStored &&
                   replayDb.BuildJoinBootstrapRaw(guestBefore.PlayerId, host.Database.ServerTick)
                       .SequenceEqual(host.Database.BuildJoinBootstrapRaw(guestBefore.PlayerId, host.Database.ServerTick)),
                "live player and visible items must match WAL replay after storage and refresh");
            Assert(guestBefore.SupportKind == SupportAnchorKind.Vessel && guestBefore.SupportVesselId == starter.VesselId &&
                   host.Sessions.ById[51].AboardBoatIndex == 0 &&
                   (host.Sessions.ById[51].Routing.RealPos - emeraldDock).sqrMagnitude < 1f,
                "only the guest session should move to the fallback pier");

            var refresh = JoinBootstrapCodec.Decode(ExtractRefreshBootstrapRaw(wire, 51, expectedBootstrapIndex: 1));
            Assert(refresh.Player.SupportKind == SupportAnchorKind.Shore &&
                   refresh.Player.SupportVesselId == Guid.Empty &&
                   refresh.Player.SupportBoatIndex == 0 &&
                   (refresh.Player.SupportPos - emeraldDock).sqrMagnitude < 1f,
                "refreshed player record must fall back to the region pier, not boat-local (0,1.8,0)");
            Assert(!refresh.Vessels.Any(v => v.VesselId == starter.VesselId),
                "stored vessel must be absent from refreshed snapshot");
            Assert(refresh.Items.Any(i => i.ItemId == portItemId),
                "refreshed snapshot must include shore items at the fallback pier port");
        }

        // Case B: boat under loading guest is completely deleted during load (0 vessels left -> pier fallback + port items)
        var purgeWire = new CapturingTransport();
        var purgeCfg = new ServerConfig
        {
            WorldId = "t22-purged-boat", Port = 0, RequireScopedAuthorityV1 = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using (var host = new WorldServerHost(Path.Combine(root, purgeCfg.WorldId), purgeWire, purgeCfg))
        {
            host.Tick(50);
            host.Database.Vessels.Clear();
            host.Database.VesselByBoatIndex.Clear();
            WorldDatabase.GetRegionStarterSpec(host.Database.StartRegion, out _, out _, out _, out Vector3 startDock, out _, out _, out _, out _, out _, out _);
            var doomedBoat = host.Database.AddStarterVessel(40, startDock + new Vector3(12f, 0f, 12f));
            uint dockItemId = host.Database.AllocateItemId();
            host.Database.Items[dockItemId] = new ItemRecord
            {
                ItemId = dockItemId, PrefabIndex = 54, Placement = ItemPlacementKind.WorldShore,
                LocalPos = startDock + new Vector3(4f, 0f, 4f), IsSold = true,
            };

            var guestKey = ScopedBegin(host, purgeCfg, purgeWire, 61, new Vector3(0f, 1.8f, 0f), doomedBoat, prepare: p =>
            {
                doomedBoat.OwnerCrewId = p.CrewId;
                p.SupportPos = new Vector3(0f, 1.8f, 0f);
                host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 };
            });
            ScopedSceneReady(host, guestKey);
            var fence = ScopedFence(purgeWire, guestKey);

            // Admin purge deletes the boat under the loading guest without resetting player support
            host.Economy.CommitAdminVesselPurge("op-t22-purge-boat", "fp-t22-purge", 2000L, doomedBoat.VesselId,
                doomedBoat.BoatIndex, Array.Empty<uint>());
            Assert(host.Database.Vessels.Count == 0, "purged boat must leave zero live vessels");

            ulong opBefore = host.Database.LastOperationId;
            ScopedSend(host, 61, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(host.Database.LastOperationId == opBefore, "pier fallback during refresh must not write WAL");
            Assert(ScopedSent(purgeWire, 61, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
                   ScopedSent(purgeWire, 61, ScopedAuthorityOp.LiveGranted).Length == 1 &&
                   host.Sessions.ById[61].Stage == PeerJoinStage.Playing,
                "purged boat under loading guest must refresh and admit");

            var refresh = JoinBootstrapCodec.Decode(ExtractRefreshBootstrapRaw(purgeWire, 61, expectedBootstrapIndex: 1));
            Assert(refresh.Vessels.Count == 0, "refresh must contain zero vessels after purge");
            Assert(refresh.Player.SupportKind == SupportAnchorKind.Shore &&
                   refresh.Player.SupportVesselId == Guid.Empty &&
                   refresh.Player.SupportBoatIndex == 0 &&
                   (refresh.Player.SupportPos - startDock).sqrMagnitude < 1f,
                "deleted standing boat must fall back to region pier");
            Assert(refresh.Items.Any(i => i.ItemId == dockItemId),
                "refresh must include shore items near the fallback pier");
        }

        // Case C: crew sells another vessel near port while guest is loading -> refresh matches fresh snapshot without sold boat
        var sellWire = new CapturingTransport();
        var sellCfg = new ServerConfig
        {
            WorldId = "t22-sold-boat", Port = 0, RequireScopedAuthorityV1 = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using (var host = new WorldServerHost(Path.Combine(root, sellCfg.WorldId), sellWire, sellCfg))
        {
            host.Tick(50);
            WorldDatabase.GetRegionStarterSpec(1, out _, out _, out _, out Vector3 emeraldDock, out _, out _, out _, out _, out _, out _);
            var keepBoat = host.Database.AddStarterVessel(10, emeraldDock + new Vector3(30f, 0f, 30f));
            var soldBoat = host.Database.AddStarterVessel(40, emeraldDock + new Vector3(10f, 0f, 10f));

            var sellerKey = ScopedBegin(host, sellCfg, sellWire, 62, keepBoat.RealPos, keepBoat, prepare: p =>
            {
                keepBoat.OwnerCrewId = p.CrewId;
                soldBoat.OwnerCrewId = p.CrewId;
                host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 };
            });
            ScopedSceneReady(host, sellerKey);
            ScopedSend(host, 62, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(sellWire, sellerKey)));
            var seller = host.Sessions.ById[62];

            var guestKey = ScopedBegin(host, sellCfg, sellWire, 63, new Vector3(0f, 1.8f, 0f), keepBoat, prepare: p =>
            {
                p.SupportPos = new Vector3(0f, 1.8f, 0f);
                host.Database.Sidecars[CoopGuideScrollPolicy.SidecarKey(p.PlayerId)] = new byte[] { 1 };
            });
            ScopedSceneReady(host, guestKey);
            var fence = ScopedFence(sellWire, guestKey);

            // Sell the second crew boat while guest is loading
            Assert(host.Economy.SellCrewVessel(seller.PlayerId, soldBoat.VesselId, soldBoat.BoatIndex,
                _ => false, _ => false, 2000, out _, out _, out string err), "sell boat failed: " + err);

            AssertRefreshAdmissionAndSnapshotMatchesFresh(host, sellWire, 63, guestKey, fence, out _, out var refresh);
            Assert(!refresh.Vessels.Any(v => v.VesselId == soldBoat.VesselId), "sold boat must be gone from refresh");
        }
    }

    private static void TestJoinRefreshNativeLampSockets(string root)
    {
        string worldId = "t22-native-lamps";
        string world = Path.Combine(root, worldId);
        using (var seed = new CheckpointWriter(world))
        {
            seed.AcquireWorldLock();
            seed.CreateFreshDurableCommandLayout(DurableWorldFeatures.NativeLampSocketsV1);
            seed.EnsureTemplate();
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(DurableWorldFeatures.NativeLampSocketsV1);
            seed.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var cfg = new ServerConfig { WorldId = worldId, RequireScopedAuthorityV1 = true, DurableCommandWorld = true, Port = 0 };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg, prelockedCheckpoints: null, qualifyNativeLampLayoutForTests: true);
        host.Tick(50);
        Assert(host.NativeLampSocketRuntime, "native lamp runtime must be active");

        var vessel = host.Database.AddStarterVessel(10, new Vector3(20, 0, 20));
        void AckLatestLamp(uint sid)
        {
            var s = host.Sessions.ById[sid];
            uint b = s.Routing.BubbleId, e = s.Routing.BubbleEpoch;
            var last = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
                .Last(m => NativeLampSocketWire.TryDelivery(m, true, s.ScopedJoin, b, e,
                    out _, out ushort part, out ushort parts, out _) && part + 1 == parts);
            NativeLampSocketWire.TryDelivery(last, true, s.ScopedJoin, b, e, out ulong cut, out _, out _, out _);
            ScopedSend(host, sid, NativeLampSocketWire.BaselineApplied(s.ScopedJoin, b, e, cut), PeerExt.InteractiveChannel);
        }

        ScopedJoinKey StartLampPeer(uint sid, bool writeBeforeModeAck = false, Action writeAction = null)
        {
            var id = IdentityCrypto.GenerateIdentity();
            var p = host.Database.GetOrCreatePlayer(id.PlayerId, "Lamp sailor " + sid, "npc:auto|scoped");
            p.SupportKind = SupportAnchorKind.Vessel;
            p.SupportVesselId = vessel.VesselId;
            p.SupportBoatIndex = vessel.BoatIndex;
            p.SupportPos = Vector3.zero;
            p.HasCompletedInitialSpawn = true;
            ScopedHello(host, cfg, wire, sid, id, ScopedTestFeatures | HelloExtClientFeatures.NativeLampSocketsV1, true);
            ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var key), "join begin");
            if (writeBeforeModeAck) writeAction?.Invoke();
            ScopedSend(host, sid, NativeLampSocketWire.Mode(key, confirmed: true, walls: false), PeerExt.InteractiveChannel);
            Assert(wire.Sent.Any(x => x.SessionId == sid && x.Msg is JoinBootstrapBeginMsg),
                "native-lamp-cut must not resnapshot on unproven journal write");
            return key;
        }

        // Player A joins and acquires vessel lease
        var keyA = StartLampPeer(70);
        ScopedSceneReady(host, keyA);
        var fenceA = ScopedFence(wire, keyA);
        AckLatestLamp(70);
        ScopedSend(host, 70, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fenceA));
        host.Tick(100);
        Assert(ScopedAuthorityWire.TryLease(ScopedSent(wire, 70, ScopedAuthorityOp.LeasePrepare).Last(), out var leaseA), "lease A");
        AckLatestLamp(70);
        ScopedSend(host, 70, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, leaseA));
        var peerA = host.Sessions.ById[70];
        Assert(host.CanPublishScopedVessel(peerA, vessel.BoatIndex), "A owns vessel");

        var hook = new ItemRecord
        {
            ItemId = 4012, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck,
            Nailed = true, VesselId = vessel.VesselId, LocalPos = Vector3.zero,
        };
        var lamp = new ItemRecord
        {
            ItemId = 4013, PrefabIndex = 110, Placement = ItemPlacementKind.PlayerHand, VesselId = vessel.VesselId,
            HolderPlayerId = peerA.PlayerId, OwnerPlayerId = Guid.NewGuid(), Amount = 0.6f,
        };
        host.Database.Items.Add(hook.ItemId, hook);
        host.Database.Items.Add(lamp.ItemId, lamp);

        // Guest B starts loading (also exercises unproven write before ModeAck!)
        var keyB = StartLampPeer(71, writeBeforeModeAck: true, writeAction: () =>
            host.Economy.PurchaseExclusiveHouse(peerA.PlayerId, 201, 0, 120, out _));
        ScopedSceneReady(host, keyB);
        var fenceB = ScopedFence(wire, keyB);
        // Re-acquire A's lease for the new bubble epoch (now containing B in WaitingCatchUpAck)
        var freeze = wire.Sent.Where(p => p.SessionId == 70).Select(p => p.Msg).OfType<VesselHandoverFreezeMsg>().Last();
        ScopedSend(host, 70, new VesselHandoverSnapshotMsg
        {
            HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch,
            BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, Tick = 20000,
            RealPos = vessel.RealPos, Rot = vessel.Rot,
        });
        var nextLeaseEnv = ScopedSent(wire, 70, ScopedAuthorityOp.LeasePrepare).Last();
        Assert(ScopedAuthorityWire.TryLease(nextLeaseEnv, out var leaseA2), "A re-lease in B's epoch");
        AckLatestLamp(70);
        ScopedSend(host, 70, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, leaseA2));
        Assert(host.CanPublishScopedVessel(peerA, vessel.BoatIndex), "A holds lease while B loads");

        // While B is loading scene (between fenceB and JoinApplied), A attaches the lamp to the hook!
        ScopedSend(host, 70, new PlayerStateMsg
        {
            NetId = peerA.NetId, Tick = 1, Frame = CoordFrame.Boat,
            BoatIndex = leaseA2.Boat, Pos = Vector3.zero, Rot = Quaternion.identity,
        });
        var attachIntent = new NativeLampSocketIntent(keyA, Guid.NewGuid(), leaseA2.Vessel,
            NativeLampSocketAction.AttachFromHand, leaseA2.Boat, leaseA2.Generation,
            leaseA2.Bubble, leaseA2.Epoch, lamp.ItemId, hook.ItemId);
        ScopedSend(host, 70, NativeLampSocketWire.Intent(attachIntent), PeerExt.InteractiveChannel);
        var probe = wire.Sent.Where(p => p.SessionId == 70).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Last(e => NativeLampSocketWire.TryProbe(e, out _, out _, out Guid req, out _) && req == attachIntent.Request);
        NativeLampSocketWire.TryProbe(probe, out _, out _, out _, out var change);
        ScopedSend(host, 70, NativeLampSocketWire.Witness(leaseA2, peerA.NetId, attachIntent.Request, change), PeerExt.InteractiveChannel);
        Assert(host.Database.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
               host.Database.Items[lamp.ItemId].ParentItemId == hook.ItemId, "lamp must be attached during B's load");

        // Now B acknowledges initial lamp baseline and sends JoinApplied
        AckLatestLamp(71);
        AssertRefreshAdmissionAndSnapshotMatchesFresh(host, wire, 71, keyB, fenceB, out var refreshFenceB, out var snapB);

        // Verify the refresh included the updated NativeLampSocket baseline containing the attached lamp!
        var latestLampDeliver = wire.Sent.Where(p => p.SessionId == 71).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .LastOrDefault(e => NativeLampSocketWire.TryDelivery(e, true, keyB, refreshFenceB.Bubble, refreshFenceB.Epoch,
                out ulong cut, out _, out _, out var rows) && cut == host.Database.LastOperationId &&
                rows.Any(r => r.Item == lamp.ItemId && r.Hook == hook.ItemId && r.Disposition == NativeSocketDisposition.Attached));
        Assert(latestLampDeliver != null, "refresh must deliver the updated native lamp baseline with the attached lamp");
        Assert(snapB.Items.Any(i => i.ItemId == lamp.ItemId && i.ParentItemId == hook.ItemId),
            "refreshed snapshot must include the attached lamp item bound to the hook");

        // After refresh, B's NativeLampBaselineApplied was cleared for the new cut until B acknowledges the new baseline.
        var peerB = host.Sessions.ById[71];
        Assert(!peerB.NativeLampBaselineApplied && peerB.NativeLampSnapshotCut == host.Database.LastOperationId,
            "server must wait for B's BaselineApplied on the refreshed lamp cut");
        AckLatestLamp(71);
        Assert(peerB.NativeLampBaselineApplied,
            "after B acknowledges the refreshed lamp cut, server must mark HasAppliedNativeLampScope true");

        // Prove B can now issue a live lamp detach intent against the refreshed state
        ScopedSend(host, 71, new PlayerStateMsg
        {
            NetId = peerB.NetId, Tick = 1, Frame = CoordFrame.Boat,
            BoatIndex = leaseA2.Boat, Pos = Vector3.zero, Rot = Quaternion.identity,
        });
        var detachIntent = new NativeLampSocketIntent(keyB, Guid.NewGuid(), leaseA2.Vessel,
            NativeLampSocketAction.DetachToHand, leaseA2.Boat, leaseA2.Generation,
            peerB.Routing.BubbleId, peerB.Routing.BubbleEpoch, lamp.ItemId, hook.ItemId);
        // Ensure A holds the current epoch lease (CompleteJoinAdmission may have kept or bumped epoch)
        if (peerB.Routing.BubbleEpoch != leaseA2.Epoch)
        {
            var freeze2 = wire.Sent.Where(p => p.SessionId == 70).Select(p => p.Msg).OfType<VesselHandoverFreezeMsg>().Last();
            ScopedSend(host, 70, new VesselHandoverSnapshotMsg
            {
                HandoverId = freeze2.HandoverId, NewEpoch = freeze2.NewEpoch,
                BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, Tick = 30000,
                RealPos = vessel.RealPos, Rot = vessel.Rot,
            });
            ScopedAuthorityWire.TryLease(ScopedSent(wire, 70, ScopedAuthorityOp.LeasePrepare).Last(), out leaseA2);
            AckLatestLamp(70);
            AckLatestLamp(71);
            ScopedSend(host, 70, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, leaseA2));
            detachIntent = new NativeLampSocketIntent(keyB, Guid.NewGuid(), leaseA2.Vessel,
                NativeLampSocketAction.DetachToHand, leaseA2.Boat, leaseA2.Generation,
                leaseA2.Bubble, leaseA2.Epoch, lamp.ItemId, hook.ItemId);
        }
        ScopedSend(host, 71, NativeLampSocketWire.Intent(detachIntent), PeerExt.InteractiveChannel);
        bool probeSent = wire.Sent.Where(p => p.SessionId == 70).Select(p => p.Msg).OfType<BubbleControlEnvelopeMsg>()
            .Any(e => NativeLampSocketWire.TryProbe(e, out _, out uint actorNetId, out Guid req, out _) &&
                req == detachIntent.Request && actorNetId == peerB.NetId);
        Assert(probeSent, "B must be able to act on lamps after acknowledging the refreshed native lamp baseline");
    }
}
